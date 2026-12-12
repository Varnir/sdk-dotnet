using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// M-B: a tenancy member's invoice payment with tag-free tenancy fees on
    /// (the held-fee decision for policy members). The shared <c>pay-invoice-mb.json</c> vectors are
    /// generated from the TypeScript SDK by <c>generate-pay-invoice-mb.ts</c> and documented in
    /// <c>README-pay-invoice.md</c>. A separate file, so the guards in <see cref="PayInvoiceTenancyVectorTests"/> stay.
    /// </summary>
    [Collection("TagFreeSwitch")]
    public class PayInvoiceMbVectorTests
    {
        private static readonly JsonElement Root = Load();
        private static readonly JsonElement Ctx = Root.GetProperty("context");

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "pay-invoice-mb.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static string S(JsonElement el, string name) => el.GetProperty(name).GetString()!;

        private static IEnumerable<JsonElement> Group(string name) => Root.GetProperty(name).EnumerateArray();

        [Fact]
        public void Every_case_is_driven()
        {
            var groups = Root.EnumerateObject().Where(p => p.Name != "context").ToDictionary(p => p.Name, p => p.Value.GetArrayLength());
            Assert.Equal(new Dictionary<string, int> { ["approvals"] = 15, ["switchReads"] = 17, ["proposals"] = 8, ["confirms"] = 14 }, groups);
        }

        [Fact]
        public void Approvals_a_members_tagged_payment_is_not_refused_with_tag_free_fees_on()
        {
            foreach (var c in Group("approvals"))
            {
                var name = S(c, "name");
                var k = c.GetProperty("key");
                PayKey? key = null;
                if (k.ValueKind != JsonValueKind.Null)
                {
                    var hash = k.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    JsonElement? policy = k.TryGetProperty("policy", out var p) && p.ValueKind != JsonValueKind.Null ? p : null;
                    key = new PayKey(k.GetProperty("stake").GetInt32(), hash, policy);
                }
                var g = c.GetProperty("give");
                var doc = c.GetProperty("payerDoc");
                JsonElement? payerDoc = doc.ValueKind == JsonValueKind.Null ? null : doc;
                var give = new OrderAsset(S(g, "network"), S(g, "token"), S(g, "amount"));
                var tagged = c.GetProperty("tagged").GetBoolean();
                var tenancyInvoice = c.GetProperty("tenancyInvoice").GetBoolean();
                var refusal = c.TryGetProperty("tagFreeOn", out var on)
                    ? PayInvoiceTenancy.ApprovalProblem(payerDoc, key, give, tagged, tenancyInvoice, on.GetBoolean())
                    : PayInvoiceTenancy.ApprovalProblem(payerDoc, key, give, tagged, tenancyInvoice);
                var expected = c.GetProperty("expected");
                if (expected.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(refusal is null, name);
                    continue;
                }
                Assert.True(refusal is not null, name);
                Assert.Equal(S(expected, "code"), ErrorCodes.ToWire(refusal!.Value.Code));
                Assert.Equal(S(expected, "message"), refusal.Value.Message);
            }
        }

        /// <summary>Answers each node's <c>POST /a/stream</c> as a <c>switchReads</c> case scripts it.</summary>
        private sealed class SwitchNodes : HttpMessageHandler
        {
            private readonly Func<string, (HttpStatusCode, string)?> _answer;
            internal readonly List<string> Asked = new List<string>();
            internal readonly List<string> Bodies = new List<string>();

            internal SwitchNodes(Func<string, (HttpStatusCode, string)?> answer) => _answer = answer;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!.ToString();
                lock (Asked)
                {
                    Asked.Add(url);
                }
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                lock (Bodies)
                {
                    Bodies.Add(body);
                }
                var reply = _answer(url.Substring(0, url.Length - "/a/stream".Length));
                if (reply is null) throw new HttpRequestException("ECONNREFUSED");
                return new HttpResponseMessage(reply.Value.Item1) { Content = new StringContent(reply.Value.Item2, Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task Switch_reads_are_on_only_when_more_than_half_of_the_distinct_nodes_serve_enabled_exactly_true()
        {
            foreach (var c in Group("switchReads"))
            {
                var name = S(c, "name");
                var replies = c.GetProperty("replies");
                var nodes = new SwitchNodes(node =>
                {
                    if (!replies.TryGetProperty(node, out var r) || r.ValueKind == JsonValueKind.String) return null;
                    return ((HttpStatusCode)r.GetProperty("status").GetInt32(), S(r, "body"));
                });
                TagFreeSwitch.ClearCache();
                var list = c.GetProperty("nodes").EnumerateArray().Select(n => n.GetString()!).ToList();
                var on = await TagFreeSwitch.ReadFromNodesAsync(new HttpClient(nodes), list, S(c, "cryptoTransferId"), fresh: true);
                Assert.True(c.GetProperty("expected").GetBoolean() == on, name);
                Assert.Equal(c.GetProperty("asked").EnumerateArray().Select(a => a.GetString()!).ToList(), nodes.Asked.OrderBy(a => a, StringComparer.Ordinal).ToList());
                var wantBody = JsonNode.Parse(c.GetProperty("body").GetRawText());
                Assert.All(nodes.Bodies, b => Assert.True(JsonNode.DeepEquals(wantBody, JsonNode.Parse(b)), name));
            }
            TagFreeSwitch.ClearCache();
        }

        [Fact]
        public async Task Switch_reads_are_cached_unless_fresh_and_a_read_no_node_answered_briefly()
        {
            var on = Group("switchReads").First(c => S(c, "name") == "all-four-on");
            var down = false;
            var nodes = new SwitchNodes(node => down ? null : (HttpStatusCode.OK, S(on.GetProperty("replies").GetProperty(node), "body")));
            var http = new HttpClient(nodes);
            var list = on.GetProperty("nodes").EnumerateArray().Select(n => n.GetString()!).ToList();
            var id = S(on, "cryptoTransferId");
            long clock = 1_000;
            TagFreeSwitch.ClearCache();
            try
            {
                Assert.True(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, now: () => clock));
                Assert.True(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, now: () => clock));
                Assert.Equal(4, nodes.Asked.Count); // the second read is the cached answer
                Assert.True(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, fresh: true, now: () => clock));
                Assert.Equal(8, nodes.Asked.Count); // fresh asks the nodes again
                down = true;
                clock += (long)TagFreeSwitch.CacheTime.TotalMilliseconds;
                Assert.False(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, now: () => clock));
                Assert.Equal(12, nodes.Asked.Count); // the cached answer lapses after 2 minutes
                down = false;
                clock += (long)TagFreeSwitch.FailedCacheTime.TotalMilliseconds - 1;
                Assert.False(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, now: () => clock));
                Assert.Equal(12, nodes.Asked.Count); // a read no node answered is kept 30 s
                clock += 1;
                Assert.True(await TagFreeSwitch.ReadFromNodesAsync(http, list, id, now: () => clock));
            }
            finally
            {
                TagFreeSwitch.ClearCache();
            }
        }

        [Fact]
        public void Proposals_expose_the_invoice_and_the_escrowed_tenancy_fee()
        {
            foreach (var c in Group("proposals"))
            {
                var p = VarnirClient.ProposalFromDoc(S(c, "id"), c.GetProperty("doc"))!;
                JsonObject? recipient = null;
                if (p.Recipient is { } r)
                {
                    recipient = new JsonObject { ["stream"] = r.Stream };
                    if (r.Wallet is not null) recipient["wallet"] = r.Wallet;
                    if (r.ToAddress is not null) recipient["toAddress"] = r.ToAddress;
                }
                JsonObject? fee = null;
                if (p.TenantFee is { } f)
                {
                    fee = new JsonObject { ["state"] = f.State, ["shard"] = f.Shard };
                    if (f.TenantId is not null) fee["tenantId"] = f.TenantId;
                    if (f.Fee is not null) fee["fee"] = f.Fee;
                    if (f.Asset is not null) fee["asset"] = f.Asset;
                }
                var got = new JsonObject
                {
                    ["entry"] = p.Entry,
                    ["recipient"] = recipient,
                    ["invoice"] = p.Invoice is { } i ? new JsonObject { ["id"] = i.Id, ["wallet"] = i.Wallet } : null,
                    ["tenantFee"] = fee,
                };
                var expected = JsonNode.Parse(c.GetProperty("expected").GetRawText());
                Assert.True(JsonNode.DeepEquals(expected, got), S(c, "name") + ": " + got.ToJsonString());
            }
        }

        /// <summary>
        /// The world a confirm talks to: the gateways serve the proposal and the identity's keys, the ledger nodes the
        /// agreed invoice reads (<c>"unreadable"</c>: a 503 from every node), and a submit commits and is kept.
        /// </summary>
        private sealed class ConfirmWorld : HttpMessageHandler
        {
            private readonly string _identity;
            private readonly string _wire;
            private readonly Dictionary<string, JsonElement> _gateway;
            private readonly JsonElement _streams;
            internal readonly List<JsonObject> Sent = new List<JsonObject>();
            private readonly IReadOnlyList<string> _nodes = VarnirNetworks.Get().LedgerNodes;

            internal ConfirmWorld(string identity, string wire, Dictionary<string, JsonElement> gateway, JsonElement streams)
            {
                _identity = identity;
                _wire = wire;
                _gateway = gateway;
                _streams = streams;
            }

            private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
                new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!.ToString();
                var body = request.Content == null ? null : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                var node = _nodes.Any(n => url.StartsWith(n.TrimEnd('/') + "/", StringComparison.Ordinal));
                if (node && request.Method == HttpMethod.Post && url.EndsWith("/a/stream", StringComparison.Ordinal))
                {
                    var output = new JsonArray();
                    foreach (var id in JsonNode.Parse(body!)!["$streams"]!.AsArray().Select(n => n!.GetValue<string>()))
                    {
                        if (id.EndsWith(":stream", StringComparison.Ordinal) || !_streams.TryGetProperty(id, out var doc)) continue;
                        if (doc.ValueKind == JsonValueKind.String) return Json("{\"error\":\"unavailable\"}", HttpStatusCode.ServiceUnavailable);
                        var copy = new JsonObject { ["_id"] = id, ["_rev"] = "1" };
                        foreach (var pair in JsonNode.Parse(doc.GetRawText())!.AsObject().ToList()) copy[pair.Key] = pair.Value?.DeepClone();
                        output.Add(copy);
                    }
                    return Json(output.ToJsonString());
                }
                if (node && request.Method == HttpMethod.Post)
                {
                    lock (Sent)
                    {
                        Sent.Add(JsonNode.Parse(body!)!.AsObject());
                    }
                    return Json("{\"$umid\":\"" + new string('c', 64) + "\",\"$summary\":{\"total\":3,\"vote\":3,\"commit\":1},\"$streams\":{\"new\":[]}}");
                }
                const string prefix = "/console/stream/";
                var at = url.IndexOf(prefix, StringComparison.Ordinal);
                if (at >= 0)
                {
                    var id = Uri.UnescapeDataString(url.Substring(at + prefix.Length));
                    if (id == _identity + ":stream")
                    {
                        return Json(new JsonObject
                        {
                            ["authorities"] = new JsonArray(new JsonObject { ["public"] = _wire, ["type"] = "secp256k1", ["stake"] = 100 }),
                        }.ToJsonString());
                    }
                    if (id == _identity) return Json("{}");
                    return _gateway.TryGetValue(id, out var doc) ? Json(doc.GetRawText()) : Json("{\"notFound\":true}");
                }
                throw new HttpRequestException("the confirm world does not serve " + request.Method + " " + url);
            }
        }

        [Fact]
        public async Task Confirms_name_the_invoice_its_wallet_and_the_creator_shard_in_the_reference_order()
        {
            var identity = S(Ctx, "identity");
            var privateKey = S(Ctx, "privateKey");
            var wire = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(privateKey));
            Assert.Equal(Keys.OnWirePublicKey(S(Ctx, "publicKey")), wire);
            foreach (var c in Group("confirms"))
            {
                var name = S(c, "name");
                var proposalId = S(c, "proposalId");
                var world = new ConfirmWorld(
                    identity, wire, new Dictionary<string, JsonElement> { [proposalId] = c.GetProperty("proposal") }, c.GetProperty("streams"));
                var client = new VarnirClient(identity, privateKey: privateKey, http: new HttpClient(world), nodeReadQuorum: 2);
                var expected = c.GetProperty("expected");
                if (expected.TryGetProperty("error", out var want))
                {
                    var e = await Assert.ThrowsAsync<VarnirException>(() => client.ConfirmTransferAsync(proposalId));
                    Assert.True(S(want, "code") == ErrorCodes.ToWire(e.Code), name + ": " + e.Code);
                    var message = S(want, "message");
                    // The reason a read failed is the read layer's own text ("no quorum of nodes answered" in the
                    // reference's fake): everything around it is compared exactly.
                    const string why = "no quorum of nodes answered";
                    var cut = message.IndexOf(why, StringComparison.Ordinal);
                    if (cut >= 0)
                    {
                        Assert.True(
                            e.Message.StartsWith(message.Substring(0, cut), StringComparison.Ordinal)
                            && e.Message.EndsWith(message.Substring(cut + why.Length), StringComparison.Ordinal),
                            name + ": " + e.Message);
                    }
                    else
                    {
                        Assert.True(message == e.Message, name + ": " + e.Message);
                    }
                    Assert.Empty(world.Sent);
                    continue;
                }
                await client.ConfirmTransferAsync(proposalId);
                var tx = Assert.Single(world.Sent)["$tx"]!.AsObject().DeepClone().AsObject();
                Assert.True(tx.Remove("$expire"), name);
                var wantTx = JsonNode.Parse(expected.GetProperty("tx").GetRawText())!.AsObject();
                Assert.True(JsonNode.DeepEquals(wantTx, tx), name + ": " + tx.ToJsonString());
                // Key order is the signed bytes' order: $o names the outputs in the reference's order.
                Assert.Equal(wantTx["$o"]!.AsObject().Select(p => p.Key).ToList(), tx["$o"]!.AsObject().Select(p => p.Key).ToList());
            }
        }
    }
}
