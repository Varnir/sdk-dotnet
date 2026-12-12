using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Activeledger;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The shared <c>tenant-tag.json</c> vectors, generated from the
    /// TypeScript reference (<c>generate-tenant-tag.ts</c>): the membership
    /// transfer builder byte for byte, and the quorum node-read cases
    /// through a scripted HTTP stack.
    /// </summary>
    public class TenantTagVectorTests
    {
        public static IEnumerable<object[]> BuildNames() =>
            Vectors.TenantBuildCases.EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

        public static IEnumerable<object[]> NodeReadNames() =>
            Vectors.NodeReadCases.EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

        private static JsonElement Case(JsonElement cases, string name) =>
            cases.EnumerateArray().First(c => c.GetProperty("name").GetString() == name);

        /// <summary>A vector object as an upstream JsonObject, key order kept.</summary>
        internal static JsonObject ToJsonObject(JsonElement element)
        {
            var result = new JsonObject();
            foreach (var property in element.EnumerateObject())
            {
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String: result.Set(property.Name, property.Value.GetString()!); break;
                    case JsonValueKind.True: result.Set(property.Name, true); break;
                    case JsonValueKind.False: result.Set(property.Name, false); break;
                    case JsonValueKind.Number: result.Set(property.Name, property.Value.GetInt64()); break;
                    case JsonValueKind.Object: result.Set(property.Name, ToJsonObject(property.Value)); break;
                    default: throw new InvalidOperationException("unsupported extra " + property.Name);
                }
            }
            return result;
        }

        internal static MembershipTransferInput InputOf(JsonElement input)
        {
            var result = new MembershipTransferInput
            {
                CryptoTransferId = input.GetProperty("cryptoTransferId").GetString()!,
                Namespace = input.GetProperty("namespace").GetString()!,
                From = input.GetProperty("from").GetString()!,
                To = input.GetProperty("to").GetString()!,
                Network = input.GetProperty("network").GetString()!,
                Token = input.GetProperty("token").GetString()!,
                Amount = input.GetProperty("amount").GetString()!,
                TenantId = input.GetProperty("tenantId").GetString()!,
                Master = input.GetProperty("master"),
                SenderState = input.GetProperty("senderState"),
                Expire = input.GetProperty("expire").GetInt64(),
                Now = input.GetProperty("now").GetInt64(),
            };
            if (input.TryGetProperty("parent", out var parent)) result.Parent = parent;
            if (input.TryGetProperty("ownerExtra", out var ownerExtra)) result.OwnerExtra = ToJsonObject(ownerExtra);
            if (input.TryGetProperty("toExtra", out var toExtra)) result.ToExtra = ToJsonObject(toExtra);
            return result;
        }

        [Fact]
        public void The_vector_file_has_every_case_the_spec_names()
        {
            // 69 node-read cases (49 strict, 20 single-node) and 28 builds: a vector file that lost cases would pass
            // the theories below with fewer.
            Assert.Equal(69, Vectors.NodeReadCases.GetArrayLength());
            Assert.Equal(49, Vectors.NodeReadCases.EnumerateArray().Count(c => c.GetProperty("quorum").GetInt32() >= 2));
            Assert.Equal(20, Vectors.NodeReadCases.EnumerateArray().Count(c => c.GetProperty("expected").TryGetProperty("requests", out _)));
            Assert.Equal(20, Vectors.NodeReadCases.EnumerateArray().Count(c => c.GetProperty("quorum").GetInt32() == 1));
            Assert.Equal(28, Vectors.TenantBuildCases.GetArrayLength());
            // And the theories are driven from the same lists: every case, none skipped, none repeated.
            Assert.Equal(69, NodeReadNames().Select(n => (string)n[0]).Distinct().Count());
            Assert.Equal(28, BuildNames().Select(n => (string)n[0]).Distinct().Count());
        }

        [Fact]
        public void Tag_free_fee_vectors_match_the_TypeScript_reference()
        {
            static JsonElement? ObjOrNull(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : (JsonElement?)null;
            static string? StrOrNull(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var identity = Vectors.TenantTagSection("identityTenancy");
            Assert.Equal(28, identity.GetArrayLength());
            var tagged = 0;
            foreach (var c in identity.EnumerateArray())
            {
                var i = c.GetProperty("input");
                var e = c.GetProperty("expected");
                Assert.Equal(StrOrNull(e, "membershipTenancyId"), TenantTag.MembershipTenancyId(ObjOrNull(i, "senderState")));
                var got = TenantTag.IdentityTenancy(i.GetProperty("senderId").GetString()!, ObjOrNull(i, "senderState"), ObjOrNull(i, "master"), ObjOrNull(i, "parent"));
                Assert.Equal(StrOrNull(e, "tenantId"), got);
                if (got != null) tagged++;
            }
            Assert.Equal(4, tagged);

            var refusals = Vectors.TenantTagSection("switchOffRefusals");
            Assert.Equal(8, refusals.GetArrayLength());
            foreach (var c in refusals.EnumerateArray())
            {
                Assert.Equal(c.GetProperty("expected").GetBoolean(), TenantTag.IsSwitchOffTagRefusal(c.GetProperty("message").GetString()!));
            }
            var shards = Vectors.TenantTagSection("escrowShards");
            Assert.Equal(7, shards.GetArrayLength());
            foreach (var c in shards.EnumerateArray())
            {
                Assert.Equal(StrOrNull(c, "expected"), TenantTag.ProposalEscrowShard(c.GetProperty("proposal")));
            }

            var shapes = Vectors.TenantTagSection("feeShapes");
            Assert.Equal(13, shapes.GetArrayLength());
            var refused = 0;
            foreach (var c in shapes.EnumerateArray())
            {
                var build = Case(Vectors.TenantBuildCases, c.GetProperty("build").GetString()!);
                var built = TenantTag.BuildMembershipTransfer(InputOf(build.GetProperty("input")));
                var expected = c.GetProperty("expected");
                var maxFee = StrOrNull(c, "maxFee");
                if (expected.TryGetProperty("error", out var error))
                {
                    var thrown = Assert.Throws<VarnirException>(() => TenantTag.FeeBoundShape(built.Tx, c.GetProperty("quoteFee").GetString()!, maxFee));
                    Assert.Equal(error.GetString(), ErrorCodes.ToWire(thrown.Code));
                    refused++;
                    continue;
                }
                var shaped = TenantTag.FeeBoundShape(built.Tx, c.GetProperty("quoteFee").GetString()!, maxFee);
                Assert.Equal(JsonSerializer.Serialize(expected.GetProperty("tx"), Vectors.Deep), Transactions.Canonical(shaped));
            }
            Assert.Equal(2, refused);
        }

        [Theory]
        [MemberData(nameof(BuildNames))]
        public void BuildMembershipTransfer_matches_the_TypeScript_reference(string name)
        {
            var vector = Case(Vectors.TenantBuildCases, name);
            var input = InputOf(vector.GetProperty("input"));
            var expected = vector.GetProperty("expected");

            if (expected.TryGetProperty("error", out var error))
            {
                var thrown = Assert.Throws<VarnirException>(() => TenantTag.BuildMembershipTransfer(input));
                Assert.Equal(error.GetString(), ErrorCodes.ToWire(thrown.Code));
                return;
            }

            var built = TenantTag.BuildMembershipTransfer(input);

            // The signed bytes: insertion order, as the reference's JSON.stringify writes them.
            Assert.Equal(JsonSerializer.Serialize(expected.GetProperty("tx"), Vectors.Deep), Transactions.Canonical(built.Tx));
            // And the sorted-key form the vector also records.
            using var parsed = JsonDocument.Parse(Transactions.Canonical(built.Tx));
            Assert.Equal(expected.GetProperty("canonicalTx").GetString(), NodeReads.CanonicalJson(parsed.RootElement));

            Assert.Equal(expected.GetProperty("shardId").GetString(), built.ShardId);
            Assert.Equal(expected.GetProperty("entryLabel").GetString(), built.EntryLabel);
            var quote = expected.GetProperty("quote");
            Assert.Equal(quote.GetProperty("fee").GetString(), built.Quote.Fee);
            Assert.Equal(quote.GetProperty("total").GetString(), built.Quote.Total);
            Assert.Equal(
                quote.TryGetProperty("base", out var b) ? b.GetString() : null, built.Quote.Base);
            Assert.Equal(
                quote.TryGetProperty("overlay", out var o) ? o.GetString() : null, built.Quote.Overlay);
        }

        [Theory]
        [MemberData(nameof(NodeReadNames))]
        public async Task ReadStreamsAsync_matches_the_TypeScript_reference(string name)
        {
            var vector = Case(Vectors.NodeReadCases, name);
            var ids = vector.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!).ToList();
            var stub = new NodeStub(vector.GetProperty("answers").EnumerateArray().Select(NodeStub.Answer.FromVector).ToArray());

            var results = await NodeReads.ReadStreamsAsync(
                new HttpClient(stub), NodeStub.Nodes, ids, vector.GetProperty("quorum").GetInt32(),
                TimeSpan.FromMilliseconds(100));

            var reads = stub.StreamReads;
            if (vector.GetProperty("expected").TryGetProperty("requests", out var requests))
            {
                // Single node: the exact ordered requests the reference sent; a node not listed was not asked.
                var want = requests.EnumerateArray().ToList();
                Assert.Equal(want.Count, reads.Count);
                for (var i = 0; i < want.Count; i++)
                {
                    var node = want[i].GetProperty("node").GetInt32();
                    Assert.StartsWith(NodeStub.Nodes[node - 1], reads[i].Url, StringComparison.Ordinal);
                    Assert.Equal(JsonSerializer.Serialize(want[i].GetProperty("body"), Vectors.Deep), reads[i].Body);
                }
            }
            else
            {
                // Strict: every node got the exact request body the reference sent.
                var expectedBody = JsonSerializer.Serialize(vector.GetProperty("expected").GetProperty("requestBody"), Vectors.Deep);
                Assert.Equal(4, reads.Count);
                Assert.All(reads, r => Assert.Equal(expectedBody, r.Body));
            }

            var expectedResult = vector.GetProperty("expected").GetProperty("result");
            foreach (var id in ids)
            {
                var want = expectedResult.GetProperty(id);
                var got = results[id];
                Assert.Equal(want.GetProperty("ok").GetBoolean(), got.Ok);
                if (!got.Ok)
                {
                    Assert.Null(got.Doc);
                    Assert.False(string.IsNullOrEmpty(got.Reason));
                    continue;
                }
                var wantDoc = want.GetProperty("doc");
                if (wantDoc.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(got.Doc);
                }
                else
                {
                    Assert.NotNull(got.Doc);
                    Assert.Equal(NodeReads.CanonicalJson(wantDoc), NodeReads.CanonicalJson(got.Doc!.Value));
                }
            }
        }

        [Fact]
        public async Task A_node_read_sends_a_normal_User_Agent_and_the_JSON_headers()
        {
            // Cloudflare answered Python urllib's default agent with 403 error 1010 (spec section 1); HttpClient sends
            // NO agent unless one is set, so the SDK sets it.
            var vector = Case(Vectors.NodeReadCases, "all-agree");
            var stub = new NodeStub(vector.GetProperty("answers").EnumerateArray().Select(NodeStub.Answer.FromVector).ToArray());
            await NodeReads.ReadStreamsAsync(
                new HttpClient(stub), NodeStub.Nodes,
                vector.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!).ToList());

            Assert.All(stub.StreamReads, r =>
            {
                Assert.StartsWith("Varnir.Sdk-dotnet/", r.Headers["User-Agent"]);
                Assert.Equal("application/json", r.Headers["Accept"]);
            });
        }

        [Fact]
        public async Task A_quorum_below_one_is_refused_and_nothing_is_sent()
        {
            var stub = new NodeStub();
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => NodeReads.ReadStreamsAsync(
                new HttpClient(stub), NodeStub.Nodes, new[] { new string('a', 64) }, quorum: 0));
            Assert.Contains("at least 1", error.Message);
            Assert.Empty(stub.Seen);
        }

        [Theory]
        [InlineData("aaaa:volatile")]
        [InlineData("aaaa:stream")]
        [InlineData("")]
        public async Task An_id_with_a_colon_or_empty_is_refused_before_anything_is_sent(string id)
        {
            // Any :volatile id makes the whole request 403 on the node, and those streams carry key material.
            var stub = new NodeStub();
            var error = await Assert.ThrowsAsync<VarnirException>(() => NodeReads.ReadStreamsAsync(
                new HttpClient(stub), NodeStub.Nodes, new[] { new string('a', 64), id }));
            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Empty(stub.Seen);
        }

        [Fact]
        public async Task A_tie_of_two_and_two_has_no_winner()
        {
            // The strictly-larger rule on its own, not through a vector: 2-2 meets quorum 2 but not "larger than the rest".
            string Node(string rev) =>
                "[{\"_id\":\"aa\",\"_rev\":\"" + rev + "\",\"k\":1},{\"_id\":\"aa:stream\",\"_rev\":\"1-x\",\"umid\":\"u\"}]";
            var stub = new NodeStub(
                NodeStub.Answer.Json(Node("1-a")), NodeStub.Answer.Json(Node("1-a")),
                NodeStub.Answer.Json(Node("2-b")), NodeStub.Answer.Json(Node("2-b")));
            var results = await NodeReads.ReadStreamsAsync(new HttpClient(stub), NodeStub.Nodes, new[] { "aa" }, quorum: 2);
            Assert.False(results["aa"].Ok);
            Assert.Contains("2 of 4 ledger nodes must return the same state", results["aa"].Reason);
        }

        [Fact]
        public async Task A_caller_cancellation_is_not_a_node_timeout()
        {
            var stub = new NodeStub(
                new NodeStub.Answer { Kind = "timeout" }, new NodeStub.Answer { Kind = "timeout" },
                new NodeStub.Answer { Kind = "timeout" }, new NodeStub.Answer { Kind = "timeout" });
            using var cts = new System.Threading.CancellationTokenSource();
            cts.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NodeReads.ReadStreamsAsync(
                new HttpClient(stub), NodeStub.Nodes, new[] { "aa" }, timeout: TimeSpan.FromSeconds(30), ct: cts.Token));
        }
    }
}
