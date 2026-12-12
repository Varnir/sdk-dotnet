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
using Varnir.Sdk;
using Xunit;
using Al = Activeledger;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance for social recovery with guardian identities (Varnir.Recovery, <c>identity-v1</c>).
    /// <c>recovery-guardian.json</c> is generated FROM <c>@varnir/chain-client</c> by
    /// <c>generate-recovery-guardian.ts</c> (in the Python SDK's <c>tests/vectors</c>, see <c>README-recovery.md</c>
    /// beside it) and copied in at build time. Every builder serialises to the reference's bytes, and every client flow
    /// posts the reference's exact bodies (signatures included), reads the same streams from the ledger nodes (never a
    /// gateway), and answers or refuses the same.
    /// </summary>
    [Collection("recovery clock")]
    public sealed class RecoveryGuardianVectorTests : IDisposable
    {
        private static readonly JsonElement V = Load();
        private static readonly JsonElement Ctx = V.GetProperty("context");

        /// <summary>Cases whose args a typed port cannot express (README-recovery.md): a fractional number where this port takes an integer.</summary>
        private static readonly HashSet<string> Inexpressible = new HashSet<string> { "setup-threshold-fraction", "bond-fraction" };

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "recovery-guardian.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.Clone();
        }

        public RecoveryGuardianVectorTests()
        {
            var now = Ctx.GetProperty("now").GetInt64();
            SocialRecovery.Now = () => now;
        }

        public void Dispose() => SocialRecovery.Now = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static IEnumerable<JsonElement> Group(string name) => V.GetProperty(name).EnumerateArray();
        private static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;
        private static List<string> Strs(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToList();
        private static JsonElement Party(string name) => Ctx.GetProperty(name);
        private static bool Same(JsonElement a, JsonNode? b) => JsonNode.DeepEquals(JsonNode.Parse(a.GetRawText()), b);

        /// <summary>Decision 2026-12-07, 5: the contract keeps a guardian's <c>withdraw</c>; the SDK does not offer it.</summary>
        [Fact]
        public void A_guardian_withdraw_is_not_offered()
        {
            static bool Offered(string n) => n.Contains("Withdraw", StringComparison.OrdinalIgnoreCase)
                && (n.Contains("Recover", StringComparison.OrdinalIgnoreCase) || n.Contains("Approval", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(typeof(VarnirClient).GetMethods().Select(m => m.Name), Offered);
            Assert.DoesNotContain(typeof(SocialRecovery).GetMethods().Select(m => m.Name), n => n == "WithdrawInput");
        }

        [Fact]
        public void Every_group_is_present_with_its_exact_count()
        {
            var want = new Dictionary<string, int>
            {
                ["refusalTable"] = 40, ["builds"] = 19, ["buildErrors"] = 22, ["configs"] = 24, ["refusals"] = 67, ["flows"] = 71,
            };
            foreach (var pair in want) Assert.Equal(pair.Value, V.GetProperty(pair.Key).GetArrayLength());
        }

        [Fact]
        public void Constants_and_the_refusal_table()
        {
            var c = V.GetProperty("constants");
            var d = c.GetProperty("domains");
            Assert.Equal(SocialRecovery.Scheme, S(c, "scheme"));
            Assert.Equal(
                new[] { SocialRecovery.DomainApprove, SocialRecovery.DomainWithdraw, SocialRecovery.DomainAcknowledge, SocialRecovery.DomainBond },
                new[] { S(d, "approve"), S(d, "withdraw"), S(d, "acknowledge"), S(d, "bond") });
            Assert.Equal(
                new long[]
                {
                    SocialRecovery.MinGuardians, SocialRecovery.MaxGuardians, SocialRecovery.MinThreshold, SocialRecovery.StatementWindowMs,
                    SocialRecovery.StatementTtlMs, SocialRecovery.BondHoldMs, SocialRecovery.WaitMs, SocialRecovery.BondRefundPercent,
                    SocialRecovery.BondMinCredits, SocialRecovery.BondMaxCredits,
                },
                new[] { "minGuardians", "maxGuardians", "minThreshold", "statementWindowMs", "statementTtlMs", "bondHoldMs", "waitMs", "bondRefundPercent", "bondMinCredits", "bondMaxCredits" }
                    .Select(k => c.GetProperty(k).GetInt64()).ToArray());
            var table = Group("refusalTable").ToList();
            Assert.Equal(table.Count, SocialRecovery.Refusals.Count);
            for (var i = 0; i < table.Count; i++)
            {
                Assert.Equal(S(table[i], "kind"), SocialRecovery.Refusals[i].Kind);
                Assert.Equal(Strs(table[i], "match"), SocialRecovery.Refusals[i].Match);
                Assert.Equal(S(table[i], "reason"), SocialRecovery.Refusals[i].Reason);
            }
        }

        [Fact]
        public void Helpers()
        {
            var h = V.GetProperty("helpers");
            foreach (var c in h.GetProperty("sha256").EnumerateArray()) Assert.Equal(S(c, "expected"), SocialRecovery.Sha256(S(c, "input")));
            foreach (var c in h.GetProperty("carryKeysHash").EnumerateArray()) Assert.Equal(S(c, "expected"), SocialRecovery.CarryKeysHash(Strs(c, "carryKeys")));
            foreach (var c in h.GetProperty("epochOf").EnumerateArray())
            {
                var record = c.GetProperty("record");
                Assert.Equal(c.GetProperty("expected").GetInt32(), SocialRecovery.EpochOf(record.ValueKind == JsonValueKind.Object ? record : (JsonElement?)null, S(c, "guardian")));
            }
            foreach (var c in h.GetProperty("bondSplit").EnumerateArray())
            {
                var e = c.GetProperty("expected");
                Assert.Equal(new RecoveryBondSplit(e.GetProperty("refund").GetInt64(), e.GetProperty("burnt").GetInt64()), SocialRecovery.BondSplit(c.GetProperty("credits").GetInt64()));
            }
            foreach (var c in h.GetProperty("recoveryIds").EnumerateArray())
            {
                var ids = VarnirClient.RecoveryIds(S(c, "publicKey"));
                Assert.Equal(S(c.GetProperty("expected"), "recordId"), ids.RecordId);
                Assert.Equal(S(c.GetProperty("expected"), "newIdentity"), ids.NewIdentity);
            }
        }

        /// <summary>A JSON value as an Activeledger one (the txBody case's <c>$i</c>/<c>$o</c>), key order kept.</summary>
        private static Al.IJsonValue ToAl(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var o = new Al.JsonObject();
                    foreach (var p in e.EnumerateObject()) o.Set(p.Name, ToAl(p.Value));
                    return o;
                case JsonValueKind.Array:
                    var a = new Al.JsonArray();
                    foreach (var x in e.EnumerateArray()) a.Add(ToAl(x));
                    return a;
                case JsonValueKind.String: return new Al.JsonString(e.GetString()!);
                case JsonValueKind.Number: return new Al.JsonNumber(e.GetDouble());
                case JsonValueKind.True: return new Al.JsonBool(true);
                case JsonValueKind.False: return new Al.JsonBool(false);
                default: throw new InvalidOperationException("null in a txBody vector");
            }
        }

        private static Al.JsonObject Io(Al.JsonObject i, Al.JsonObject? o)
        {
            var r = new Al.JsonObject();
            r.Set("i", i);
            if (o != null) r.Set("o", o);
            return r;
        }

        private static Al.JsonObject Build(string builder, JsonElement a)
        {
            switch (builder)
            {
                case "setup": return SocialRecovery.SetupInput(S(a, "owner"), Strs(a, "guardians"), a.GetProperty("threshold").GetInt32());
                case "update":
                    return a.TryGetProperty("revert", out _)
                        ? SocialRecovery.UpdateRevertInput(S(a, "owner"))
                        : SocialRecovery.UpdateInput(S(a, "owner"), Strs(a, "guardians"), a.GetProperty("threshold").GetInt32());
                case "disable": return SocialRecovery.DisableInput(S(a, "owner"));
                case "acknowledge":
                {
                    var r = SocialRecovery.AcknowledgeInput(S(a, "guardian"), S(a, "owner"), a.GetProperty("configVersion").GetInt32(), S(a, "setupUmid"));
                    return Io(r.I, r.O);
                }
                case "bond": return SocialRecovery.BondInput(S(a, "payer"), S(a, "newPublicKey"), S(a, "target"), a.GetProperty("credits").GetInt64(), a.GetProperty("now").GetInt64());
                case "releaseBond": return SocialRecovery.ReleaseBondInput(S(a, "payer"));
                case "start":
                {
                    var r = SocialRecovery.StartInput(S(a, "newPublicKey"), S(a, "type"), S(a, "target"), S(a, "payer"), Strs(a, "carryKeys"));
                    return Io(r.I, r.O);
                }
                case "approve":
                {
                    var r = SocialRecovery.ApproveInput(
                        S(a, "guardian"), S(a, "record"), S(a, "newPublicKey"), S(a, "target"), Strs(a, "carryKeys"),
                        a.GetProperty("epoch").GetInt32(), a.GetProperty("now").GetInt64());
                    var io = Io(r.I, r.O);
                    io.Set("body", r.Body);
                    return io;
                }
                case "cancel":
                {
                    var r = SocialRecovery.CancelInput(S(a, "owner"), S(a, "record"));
                    return Io(r.I, r.O);
                }
                case "finalize":
                {
                    var r = SocialRecovery.FinalizeInput(S(a, "record"), S(a, "target"));
                    return Io(r.I, r.O);
                }
                case "expire":
                {
                    var r = SocialRecovery.ExpireInput(S(a, "record"), S(a, "target"));
                    return Io(r.I, r.O);
                }
                case "txBody":
                    return SocialRecovery.TxBody(
                        S(a, "contract"), S(a, "namespace"), S(a, "entry"), (Al.JsonObject)ToAl(a.GetProperty("i")),
                        a.GetProperty("o").ValueKind == JsonValueKind.Object ? (Al.JsonObject)ToAl(a.GetProperty("o")) : null,
                        a.GetProperty("expire").GetInt64());
                default: throw new InvalidOperationException("unknown builder " + builder);
            }
        }

        [Fact]
        public void Builds_serialise_to_exactly_the_references_bytes()
        {
            foreach (var c in Group("builds"))
            {
                var got = Transactions.Canonical(Build(S(c, "builder"), c.GetProperty("args")));
                Assert.True(S(c, "json") == got, S(c, "name") + ": " + got);
            }
        }

        [Fact]
        public void Build_refusals_carry_the_references_message()
        {
            foreach (var c in Group("buildErrors"))
            {
                if (Inexpressible.Contains(S(c, "name"))) continue;
                var e = Assert.Throws<VarnirException>(() => Build(S(c, "builder"), c.GetProperty("args")));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Equal(S(c, "message"), e.Message);
            }
        }

        [Fact]
        public void Configs_effective_configured_acknowledged_protected()
        {
            foreach (var c in Group("configs"))
            {
                var raw = c.GetProperty("config");
                JsonElement? config = raw.ValueKind == JsonValueKind.Object ? raw : (JsonElement?)null;
                var name = S(c, "name");
                var effective = SocialRecovery.EffectiveConfig(config, c.GetProperty("now").GetInt64());
                Assert.True(Same(c.GetProperty("effective"), effective is JsonElement e ? JsonNode.Parse(e.GetRawText()) : null), name);
                Assert.True(c.GetProperty("configured").GetBoolean() == SocialRecovery.IsConfigured(config), name);
                Assert.Equal(Strs(c, "acknowledged"), SocialRecovery.AcknowledgedGuardians(config));
                Assert.True(c.GetProperty("protected").GetBoolean() == SocialRecovery.IsProtected(config), name);
            }
        }

        [Fact]
        public void Refusals_the_first_matching_kind_wins()
        {
            foreach (var c in Group("refusals"))
            {
                var got = SocialRecovery.RecoveryRefusal(S(c, "message"));
                var e = c.GetProperty("expected");
                if (e.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(got);
                    continue;
                }
                Assert.Equal(S(e, "kind"), got?.Kind);
                Assert.Equal(S(e, "reason"), got?.Reason);
                Assert.Equal(got!.Kind, SocialRecovery.RecoveryRefusal(new VarnirException(VarnirErrorCode.ContractRejected, S(c, "message")))?.Kind);
            }
        }

        // ── flows: the client over faked ledger nodes ───────────────────────────

        private sealed class Ledger : HttpMessageHandler
        {
            private readonly JsonElement _case;
            internal readonly List<string> Reads = new List<string>();
            internal readonly List<(string Node, string Body)> Posts = new List<(string, string)>();

            internal Ledger(JsonElement c) => _case = c;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!.ToString();
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                Assert.DoesNotContain(Ctx.GetProperty("gateways").EnumerateArray(), g => url.StartsWith(g.GetString()!, StringComparison.Ordinal));
                if (url.EndsWith("/a/stream", StringComparison.Ordinal))
                {
                    var node = url.Substring(0, url.Length - "/a/stream".Length);
                    var want = JsonDocument.Parse(body).RootElement.GetProperty("$streams").EnumerateArray().Select(x => x.GetString()!).ToList();
                    lock (Reads) foreach (var w in want) if (!Reads.Contains(w)) Reads.Add(w);
                    var served = _case.GetProperty("perNode").TryGetProperty(node, out var p) ? p : _case.GetProperty("docs");
                    if (served.ValueKind == JsonValueKind.String && served.GetString() == "down")
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("down") };
                    }
                    var docs = served.EnumerateArray().Where(d => want.Contains(S(d, "_id"))).Select(d => d.GetRawText());
                    return Json("[" + string.Join(",", docs) + "]");
                }
                lock (Posts) Posts.Add((url, body));
                return Json(Ctx.GetProperty("txReply").GetRawText());
            }

            private static HttpResponseMessage Json(string text) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }

        private static NetworkConfig ConfigFor(JsonElement c)
        {
            var opts = c.GetProperty("options");
            var nodes = opts.TryGetProperty("nodes", out var n) ? n.EnumerateArray().Select(x => x.GetString()!).ToList() : Strs(Ctx, "nodes");
            var t = VarnirNetworks.Get();
            var contracts = t.Contracts.ToDictionary(p => p.Key, p => p.Value);
            if (opts.TryGetProperty("noRecoveryContract", out _)) contracts.Remove("recovery");
            else contracts["recovery"] = S(Ctx, "contract");
            return new NetworkConfig(t.Name, t.Label, nodes, Strs(Ctx, "gateways"), t.ApiBaseUrl, t.Namespace, contracts, t.TokenRegistryStream, t.Chains);
        }

        private static async Task<JsonNode?> Run(JsonElement c, Ledger ledger)
        {
            var a = c.GetProperty("args");
            var cfg = ConfigFor(c);
            if (S(c, "client") == "static")
            {
                using var s = await VarnirClient.StartRecoveryAsync(
                    S(a, "privateKey"), S(a, "target"), S(a, "payer"),
                    a.TryGetProperty("carryKeys", out var ck) ? ck.EnumerateArray().Select(x => x.GetString()!).ToList() : null,
                    config: cfg, http: new HttpClient(ledger));
                return new JsonObject
                {
                    ["recordId"] = s.RecordId, ["newIdentity"] = s.NewIdentity, ["umid"] = s.Umid, ["clientIdentity"] = s.Client.Identity,
                };
            }
            var who = Party(S(c, "client"));
            using var client = new VarnirClient(
                S(who, "identity"), config: cfg, privateKey: S(who, "privateKey"), http: new HttpClient(ledger),
                allowSingleNodeRecoveryReads: c.GetProperty("options").TryGetProperty("allowSingleNodeRecoveryReads", out var one) && one.GetBoolean());
            switch (S(c, "method"))
            {
                case "setupRecovery": return await client.SetupRecoveryAsync(Strs(a, "guardians"), a.GetProperty("threshold").GetInt32());
                case "updateRecovery":
                    return a.TryGetProperty("revert", out _)
                        ? await client.RevertRecoveryUpdateAsync()
                        : await client.UpdateRecoveryAsync(Strs(a, "guardians"), a.GetProperty("threshold").GetInt32());
                case "disableRecovery": return await client.DisableRecoveryAsync();
                case "cancelRecovery": return await client.CancelRecoveryAsync(S(a, "recordId"));
                case "acknowledgeGuardian":
                    return a.TryGetProperty("expected", out var e)
                        ? await client.AcknowledgeGuardianAsync(S(a, "owner"), e.GetProperty("version").GetInt32(), S(e, "setupUmid"))
                        : await client.AcknowledgeGuardianAsync(S(a, "owner"));
                case "getRecoveryBond":
                    var bond = await client.GetRecoveryBondAsync();
                    return bond is long b ? JsonValue.Create(b) : null;
                case "bondRecovery":
                    return await client.BondRecoveryAsync(
                        S(a, "newPublicKey"), S(a, "target"), a.TryGetProperty("credits", out var cr) ? cr.GetInt64() : (long?)null);
                case "releaseRecoveryBond": return await client.ReleaseRecoveryBondAsync();
                case "getRecoveryConfig":
                    var config = await client.GetRecoveryConfigAsync(a.TryGetProperty("identity", out var id) ? id.GetString() : null);
                    return config is null ? null : JsonNode.Parse(config.Raw.GetRawText());
                case "approveRecovery": return await client.ApproveRecoveryAsync(S(a, "recordId"));
                case "finalizeRecovery": return await client.FinalizeRecoveryAsync();
                case "expireRecovery": return await client.ExpireRecoveryAsync();
                case "getRecovery":
                    var record = await client.GetRecoveryAsync(a.TryGetProperty("recordId", out var r) ? r.GetString() : null);
                    if (record is null) return null;
                    var o = JsonNode.Parse(record.Raw.GetRawText())!.AsObject();
                    o["id"] = record.Id;
                    return o;
                default: throw new InvalidOperationException("unknown method " + S(c, "method"));
            }
        }

        [Fact]
        public async Task Flows_the_exact_bodies_the_node_reads_the_answer_or_the_refusal()
        {
            foreach (var c in Group("flows"))
            {
                var name = S(c, "name");
                var ledger = new Ledger(c);
                var expected = c.GetProperty("expected");
                if (expected.TryGetProperty("error", out var err))
                {
                    var e = await Assert.ThrowsAsync<VarnirException>(() => Run(c, ledger));
                    Assert.True(S(err, "code") == ErrorCodes.ToWire(e.Code), name + ": " + e.Message);
                    Assert.True(err.GetProperty("retryable").GetBoolean() == e.IsRetryable, name);
                }
                else
                {
                    var got = await Run(c, ledger);
                    Assert.True(Same(expected.GetProperty("result"), got), name + ": " + got?.ToJsonString());
                }
                Assert.True(Strs(expected, "reads").SequenceEqual(ledger.Reads), name + ": reads " + string.Join(",", ledger.Reads));
                var posts = expected.GetProperty("posts").EnumerateArray().Select(p => (S(p, "node"), S(p, "body"))).ToList();
                Assert.True(posts.Count == ledger.Posts.Count, name + ": " + ledger.Posts.Count + " posts");
                for (var i = 0; i < posts.Count; i++)
                {
                    Assert.Equal(posts[i].Item1, ledger.Posts[i].Node);
                    Assert.Equal(posts[i].Item2, ledger.Posts[i].Body);
                }
            }
        }

        [Fact]
        public async Task Acknowledge_takes_both_expected_values_or_neither()
        {
            var c = Group("flows").First(f => S(f, "name") == "acknowledge");
            var ledger = new Ledger(c);
            var g = Party("guardian");
            using var client = new VarnirClient(S(g, "identity"), config: ConfigFor(c), privateKey: S(g, "privateKey"), http: new HttpClient(ledger));
            var e = await Assert.ThrowsAsync<VarnirException>(() => client.AcknowledgeGuardianAsync(S(Party("owner"), "identity"), 1));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(ledger.Reads);
            Assert.Empty(ledger.Posts);
        }

        [Fact]
        public void The_emailed_code_methods_are_gone()
        {
            var names = typeof(VarnirClient).GetMethods().Select(m => m.Name).ToHashSet();
            Assert.DoesNotContain("SubmitRecoveryCodesAsync", names);
            Assert.DoesNotContain("ResendRecoveryCodeAsync", names);
            Assert.Null(typeof(VarnirClient).Assembly.GetType("Varnir.Sdk.RecoveryGuardian"));
        }
    }
}
