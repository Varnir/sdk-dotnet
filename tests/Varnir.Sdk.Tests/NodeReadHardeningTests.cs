using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Regression tests for the node-read hardening: a node (or an honest
    /// document) must never throw out of the read, hang it past the per-node
    /// timeout, or stop honest identical documents agreeing. Mirrors
    /// <c>node-read.ts</c>, where one node's trouble is only "no answer".
    /// </summary>
    public class NodeReadHardeningTests
    {
        private static readonly string Id = new string('a', 64);
        private static readonly string Tenant = new string('a', 64);
        private static readonly string Identity = new string('1', 64);
        private static readonly string Recipient = new string('c', 64);
        private const string TestKey = "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private static string Holding(string docJson) =>
            "[" + docJson + ",{\"_id\":\"" + Id + ":stream\",\"_rev\":\"1-m\",\"umid\":\"" + new string('f', 64) + "\"}]";

        private static string Doc(string extra) =>
            "{\"_id\":\"" + Id + "\",\"_rev\":\"3-x\"," + extra + "}";

        // JSON text holding a lone-surrogate escape, as JavaScript emits for a cut emoji.
        private const string Lone = "\"cut \\ud83d end\",\"k\\ud800\":1";

        private static async Task<NodeReadResult> Read(NodeStub stub, TimeSpan? timeout = null)
        {
            using var http = new HttpClient(stub);
            var reads = await NodeReads.ReadStreamsAsync(http, NodeStub.Nodes, new[] { Id }, 2, timeout);
            return reads[Id];
        }

        [Fact]
        public async Task Four_honest_nodes_sending_a_lone_surrogate_still_reach_quorum()
        {
            var honest = NodeStub.Answer.Json(Holding(Doc("\"note\":" + Lone)));
            var result = await Read(new NodeStub(honest, honest, honest, honest));

            Assert.True(result.Ok, result.Reason);
            Assert.NotNull(result.Doc);
        }

        [Fact]
        public async Task Three_honest_nodes_beat_one_hostile_node_whose_documents_hold_lone_surrogates()
        {
            var honest = NodeStub.Answer.Json(Holding(Doc("\"note\":\"fine\"")));
            // _id, umid, _rev and a key are all lone surrogates: nothing may throw.
            var hostile = NodeStub.Answer.Json(
                "[{\"_id\":\"\\ud800\",\"_rev\":\"\\udc00\"}," +
                "{\"_id\":\"" + Id + "\",\"_rev\":\"\\ud800\",\"k\\udc00\":\"\\ud800\"}," +
                "{\"_id\":\"" + Id + ":stream\",\"umid\":\"\\ud800\"}]");
            var result = await Read(new NodeStub(honest, hostile, honest, honest));

            Assert.True(result.Ok, result.Reason);
            Assert.Contains("fine", result.Doc!.Value.GetRawText());
        }

        [Fact]
        public async Task Deep_nesting_is_one_nodes_no_answer_and_ordinary_depth_is_not_refused()
        {
            string Nest(int depth) => new string('[', depth) + new string(']', depth);
            var honest = NodeStub.Answer.Json(Holding(Doc("\"n\":" + Nest(100))));
            var hostile = NodeStub.Answer.Json("[{\"_id\":\"" + Id + "\",\"_rev\":\"1\",\"n\":" + Nest(600) + "}]");

            // Depth 100 is fine (the .NET default limit of 64 would refuse it).
            Assert.True((await Read(new NodeStub(honest, honest, honest, honest))).Ok);
            // Depth 600 is beyond the limit: that node gives no answer, the others agree.
            Assert.True((await Read(new NodeStub(honest, hostile, honest, honest))).Ok);
        }

        private sealed class HangingBody : HttpMessageHandler
        {
            private readonly NodeStub _inner;
            internal HangingBody(NodeStub inner) { _inner = inner; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                // Node 2 sends its headers at once, then a body that never finishes.
                if (request.RequestUri!.ToString().StartsWith(NodeStub.Nodes[1], StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEnds()) };
                }
                var invoker = new HttpMessageInvoker(_inner);
                return await invoker.SendAsync(request, ct).ConfigureAwait(false);
            }
        }

        private sealed class NeverEnds : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            // Ignores the token on purpose: the read's own deadline must still win.
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public async Task The_per_node_deadline_covers_the_body_not_only_the_headers()
        {
            var honest = NodeStub.Answer.Json(Holding(Doc("\"note\":\"fine\"")));
            using var http = new HttpClient(new HangingBody(new NodeStub(honest, honest, honest, honest)));
            var clock = Stopwatch.StartNew();

            var task = NodeReads.ReadStreamsAsync(http, NodeStub.Nodes, new[] { Id }, 2, TimeSpan.FromMilliseconds(300));
            var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));

            Assert.Same(task, finished);
            Assert.True((await task)[Id].Ok);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        }

        // ---- regex anchors ----

        private static string MasterJson() =>
            "{\"_id\":\"" + Tenant + "\",\"_rev\":\"5-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + Tenant + "\"," +
            "\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," +
            "\"feeConfig\":{\"version\":2,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":100,\"flat\":\"5\"}}}}";

        private static string MemberJson()
        {
            using var master = System.Text.Json.JsonDocument.Parse(MasterJson());
            var hash = TenantTag.TenantMemberHash(master.RootElement, Identity);
            return "{\"_id\":\"" + Identity + "\",\"_rev\":\"9-0\",\"tm\":{\"h\":\"" + hash +
                "\",\"issued\":1000,\"expires\":4000086400000}}";
        }

        private static string Meta(string id) =>
            "{\"_id\":\"" + id + ":stream\",\"_rev\":\"1-m\",\"umid\":\"" + new string('f', 64) + "\"}";

        [Theory]
        [InlineData("tenant")]
        [InlineData("to")]
        public async Task A_trailing_newline_is_VALIDATION_not_accepted_or_a_FormatException(string which)
        {
            // Honest nodes that hold the tenant and the member, so only the input is wrong.
            var honest = NodeStub.Answer.Json("[" + MasterJson() + "," + Meta(Tenant) + "," + MemberJson() + "," + Meta(Identity) + "]");
            using var client = new VarnirClient(Identity, privateKey: TestKey,
                http: new HttpClient(new NodeStub(honest, honest, honest, honest)));
            var tenant = which == "tenant" ? Tenant + "\n" : Tenant;
            var to = which == "to" ? Recipient + "\n" : Recipient;

            var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                client.TransferOnLedgerAsync("niles", "1", to, tenantId: tenant, fixedExpireAt: 4_000_000_000_000));

            var v = Assert.IsAssignableFrom<VarnirException>(error);
            Assert.Equal(VarnirErrorCode.Validation, v.Code);
        }

        [Fact]
        public void A_64_hex_identity_with_a_trailing_newline_is_not_an_identity_id()
        {
            Assert.True(VarnirClient.IsIdentityId(Id));
            Assert.False(VarnirClient.IsIdentityId(Id + "\n"));
        }

        [Fact]
        public void A_fee_amount_with_a_trailing_newline_is_VALIDATION_not_FormatException()
        {
            using var feeConfig = System.Text.Json.JsonDocument.Parse(
                "{\"version\":2,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":100,\"flat\":\"5\"}}}");
            var error = Assert.ThrowsAny<Exception>(() => TenantTag.QuoteFee(feeConfig.RootElement, "transfer", "5\n"));
            Assert.Equal(VarnirErrorCode.Validation, Assert.IsAssignableFrom<VarnirException>(error).Code);
        }

        // ---- entry label ----

        [Fact]
        public async Task An_upper_case_parent_id_picks_the_same_entry_node_as_lower_case()
        {
            // A parent id whose two cases hash to different entry nodes, or this test proves nothing.
            var parentLower = Enumerable.Range(0, 200)
                .Select(i => ("e" + i.ToString("x")).PadRight(64, 'e'))
                .First(p => EntryNode.Order(NodeStub.Nodes, p)[0] != EntryNode.Order(NodeStub.Nodes, p.ToUpperInvariant())[0]);
            var parentUpper = parentLower.ToUpperInvariant();
            var expected = EntryNode.Order(NodeStub.Nodes, parentLower)[0];

            var sub = "{\"_id\":\"" + Tenant + "\",\"_rev\":\"5-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + Tenant + "\"," +
                "\"parentId\":\"" + parentUpper + "\",\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," +
                "\"feeConfig\":{\"version\":2,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":100,\"flat\":\"5\"}}}}";
            var parent = "{\"_id\":\"" + parentUpper + "\",\"_rev\":\"2-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + parentUpper + "\"," +
                "\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," +
                "\"feeConfig\":{\"version\":7,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":50,\"flat\":\"0\"}}}}";
            using var subDoc = System.Text.Json.JsonDocument.Parse(sub);
            var member = "{\"_id\":\"" + Identity + "\",\"_rev\":\"9-0\",\"tm\":{\"h\":\"" +
                TenantTag.TenantMemberHash(subDoc.RootElement, Identity) + "\",\"issued\":1000,\"expires\":4000086400000}}";
            var holding = NodeStub.Answer.Json("[" + sub + "," + Meta(Tenant) + "," + member + "," + Meta(Identity) + "," +
                parent + "," + Meta(parentUpper) + "]");

            var urls = new List<string>();
            var stub = new NodeStub(holding, holding, holding, holding);
            stub.Other = (request, body) =>
            {
                // The reserved guard's order-book read is a gateway GET, not the node POST under test.
                if (request.Method == HttpMethod.Post) urls.Add(request.RequestUri!.ToString());
                return (HttpStatusCode.OK, "{\"$umid\":\"" + new string('9', 64) + "\",\"$summary\":{\"total\":4,\"vote\":4,\"commit\":1}}");
            };
            using var client = new VarnirClient(Identity, privateKey: TestKey, http: new HttpClient(stub));

            await client.TransferOnLedgerAsync("niles", "1", Recipient, tenantId: Tenant, fixedExpireAt: 4_000_000_000_000);

            Assert.Equal(expected + "/", urls[0]);
        }

        // ---- gateway fallback ----

        private static (VarnirClient Client, List<string> Urls) FallbackClient(string gatewayBody)
        {
            var down = new NodeStub.Answer { Kind = "transport" };
            var stub = new NodeStub(down, down, down, down);
            var urls = new List<string>();
            stub.Other = (request, body) =>
            {
                urls.Add(request.RequestUri!.AbsoluteUri);
                return (HttpStatusCode.OK, gatewayBody);
            };
            return (new VarnirClient(Identity, privateKey: TestKey, http: new HttpClient(stub), nodeReadGatewayFallback: true), urls);
        }

        [Theory]
        [InlineData("{\"error\":{\"code\":500,\"message\":\"boom\"}}")]
        [InlineData("{\"error\":\"boom\"}")]
        [InlineData("{\"notFound\":1}")]
        [InlineData("Internal Server Error (not JSON)")]
        public async Task A_gateway_error_body_is_never_taken_for_state_so_the_read_is_TENANT_READ_FAILED(string gatewayBody)
        {
            var (client, urls) = FallbackClient(gatewayBody);
            using (client)
            {
                var error = await Assert.ThrowsAsync<VarnirException>(() =>
                    client.TransferOnLedgerAsync("niles", "1", Recipient, tenantId: Tenant, fixedExpireAt: 4_000_000_000_000));

                Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
                Assert.Contains(urls, u => u.Contains("/console/stream/"));
            }
        }

        [Fact]
        public async Task The_stream_id_is_URL_encoded_in_the_gateway_path()
        {
            var (client, urls) = FallbackClient("{\"notFound\":true}");
            using (client)
            {
                await client.GetTransferProposalAsync("a/b?c d");
                Assert.Contains(urls, u => u.EndsWith("/console/stream/a%2Fb%3Fc%20d", StringComparison.Ordinal));
            }
        }
    }
}
