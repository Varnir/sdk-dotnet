using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="VarnirClient.TransferOnLedgerAsync"/> with <c>tenantId</c>:
    /// the membership-mode tagged transfer built and submitted by the SDK
    /// itself, with the tenant master, a sub-tenant's parent and the member's
    /// <c>tm</c> read from the ledger nodes by quorum. Ported from
    /// the TypeScript SDK's <c>test/tenant-tag.test.ts</c> (client paths).
    /// </summary>
    public class TenantTransferTests
    {
        private const string TestKey = "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";
        private static readonly string Tenant = new string('a', 64);
        private static readonly string Parent = new string('e', 64);
        private static readonly string Identity = new string('1', 64);
        private static readonly string Recipient = new string('c', 64);
        private const string Chain = "niles";

        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static string MasterJson(string id, string? parentId = null, string signing = "\"signing\":{\"mode\":\"membership\"},") =>
            "{\"_id\":\"" + id + "\",\"_rev\":\"5-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + id + "\"," +
            (parentId is null ? "" : "\"parentId\":\"" + parentId + "\",") +
            "\"suspended\":false," + signing +
            "\"feeConfig\":{\"version\":2,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":100,\"flat\":\"5\"}}}}";

        private static string ParentJson() =>
            "{\"_id\":\"" + Parent + "\",\"_rev\":\"2-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + Parent + "\"," +
            "\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," +
            "\"feeConfig\":{\"version\":7,\"shards\":4,\"rates\":{\"transfer\":{\"bps\":50,\"flat\":\"0\"}}}}";

        /// <summary>The member's own stream, holding a live <c>tm</c> for <paramref name="masterJson"/>.</summary>
        private static string MemberJson(string masterJson, bool withTm = true, long? expires = null)
        {
            using var master = JsonDocument.Parse(masterJson);
            var hash = TenantTag.TenantMemberHash(master.RootElement, Identity);
            var tm = withTm
                ? ",\"tm\":{\"h\":\"" + hash + "\",\"issued\":" + (Now - 1000) + ",\"expires\":" + (expires ?? Expire + 86_400_000) + "}"
                : "";
            return "{\"_id\":\"" + Identity + "\",\"_rev\":\"9-0\"" + tm + "}";
        }

        private static string Meta(string id) => "{\"_id\":\"" + id + ":stream\",\"_rev\":\"1-m\",\"umid\":\"" + new string('f', 64) + "\"}";

        /// <summary>What one honest node holds: each given state document and its meta.</summary>
        private static string NodeHolding(params (string Id, string Json)[] docs) =>
            "[" + string.Join(",", docs.SelectMany(d => new[] { d.Json, Meta(d.Id) })) + "]";

        private sealed class Wired
        {
            internal NodeStub Stub { get; }
            internal List<string> TxBodies { get; } = new List<string>();
            internal Func<string, string?>? Gateway { get; set; }
            internal Func<int, (HttpStatusCode, string)>? Submit { get; set; }

            internal Wired(params NodeStub.Answer[] answers)
            {
                Stub = new NodeStub(answers);
                Stub.Other = (request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (request.Method == HttpMethod.Post && body != null && body.Contains("$tx"))
                    {
                        TxBodies.Add(body);
                        if (Submit != null) return Submit(TxBodies.Count);
                        return (HttpStatusCode.OK, "{\"$umid\":\"" + new string('9', 64) + "\",\"$summary\":{\"total\":4,\"vote\":4,\"commit\":1}}");
                    }
                    var json = url.Contains("/console/stream/") ? Gateway?.Invoke(url) : null;
                    return (HttpStatusCode.OK, json ?? "{\"notFound\":true}");
                };
            }

            internal static Wired AllHonest(params (string Id, string Json)[] docs)
            {
                var answer = NodeStub.Answer.Json(NodeHolding(docs));
                return new Wired(answer, answer, answer, answer);
            }

            internal VarnirClient Client(string? key = TestKey, int quorum = 2, bool fallback = false) =>
                new VarnirClient(Identity, privateKey: key, http: new HttpClient(Stub),
                    nodeReadQuorum: quorum, nodeReadGatewayFallback: fallback);

            // The advisory reserved guard reads the order book from a gateway
            // (/book/orders, then /orders) before every transfer, as the reference
            // does; what these tests pin is that the TENANT reads never use one.
            internal bool TouchedAGateway => Stub.Seen.Any(s =>
                s.Url.Contains("gate") && s.Url.Contains("-testnet") &&
                !s.Url.EndsWith("/book/orders", StringComparison.Ordinal) &&
                !s.Url.EndsWith("/orders", StringComparison.Ordinal));
            internal List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Posted =>
                Stub.Seen.Where(s => s.Method == "POST" && !s.Url.EndsWith("/a/stream", StringComparison.Ordinal)).ToList();
        }

        private const long Expire = 4_000_000_000_000; // fixed: far in the future, so a retry rebuilds the same bytes

        [Fact]
        public async Task A_tagged_transfer_is_built_from_node_reads_and_sent_to_the_tenants_entry_node_with_one_signature()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberJson(master)));
            using var client = wired.Client();

            var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire);

            Assert.Equal(new string('9', 64), result.Umid);
            // fee = 1_000_000 * 100 / 10_000 + 5
            Assert.Equal("10005", result.Tenant!.Quote.Fee);
            Assert.Equal("1010005", result.Tenant.Quote.Total);
            Assert.Equal(TenantTag.ShardStreamId(Tenant, TenantTag.ShardIndex(Identity, 4)), result.Tenant.ShardId);

            // No gateway at all on the happy path: the reads went to the ledger nodes.
            Assert.False(wired.TouchedAGateway);
            var reads = wired.Stub.StreamReads;
            Assert.Equal(4, reads.Count);
            Assert.All(reads, r => Assert.Equal(
                "{\"$streams\":[\"" + Tenant + "\",\"" + Tenant + ":stream\",\"" + Identity + "\",\"" + Identity + ":stream\"]}", r.Body));

            // One POST, to the entry node for the tenant's label, and signed by the sender alone.
            var posted = Assert.Single(wired.Posted);
            Assert.Equal(EntryNode.Order(NodeStub.Nodes, Tenant)[0] + "/", posted.Url);
            using var envelope = JsonDocument.Parse(posted.Body!);
            var sigs = envelope.RootElement.GetProperty("$sigs").EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(new[] { Identity }, sigs);

            // The bytes are the builder's bytes (key order is the signature).
            using var parsedMaster = JsonDocument.Parse(master);
            using var parsedSender = JsonDocument.Parse(MemberJson(master));
            var expected = TenantTag.BuildMembershipTransfer(new MembershipTransferInput
            {
                CryptoTransferId = client.Config.Contract("cryptoTransfer"),
                Namespace = client.Config.Namespace,
                From = Identity,
                To = Recipient,
                Network = "TRX-NILE",
                Token = "#native",
                Amount = "1000000",
                TenantId = Tenant,
                Master = parsedMaster.RootElement,
                SenderState = parsedSender.RootElement,
                Expire = Expire,
                OwnerExtra = new Activeledger.JsonObject(),
            });
            Assert.Contains("\"$tx\":" + Transactions.Canonical(expected.Tx), posted.Body);
        }

        [Fact]
        public async Task A_sub_tenants_parent_is_read_too_and_the_transfer_enters_at_the_parents_node()
        {
            var sub = MasterJson(Tenant, parentId: Parent);
            var wired = Wired.AllHonest((Tenant, sub), (Identity, MemberJson(sub)), (Parent, ParentJson()));
            using var client = wired.Client();

            var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire);

            // Second round of reads: the parent alone.
            var reads = wired.Stub.StreamReads;
            Assert.Equal(8, reads.Count);
            Assert.Equal("{\"$streams\":[\"" + Parent + "\",\"" + Parent + ":stream\"]}", reads[^1].Body);
            // base 1_000_000*50/10_000 = 5000 (adjust 0) + overlay 10005
            Assert.Equal("5000", result.Tenant!.Quote.Base);
            Assert.Equal("10005", result.Tenant.Quote.Overlay);
            Assert.Equal("15005", result.Tenant.Quote.Fee);
            Assert.Equal(EntryNode.Order(NodeStub.Nodes, Parent)[0] + "/", Assert.Single(wired.Posted).Url);
            Assert.Contains("\"parentVersion\":7", wired.Posted[0].Body);
            Assert.Contains("\"parent\":\"" + Parent + "\"", wired.Posted[0].Body);
        }

        [Fact]
        public async Task A_read_that_reaches_no_quorum_is_TENANT_READ_FAILED_and_nothing_is_signed_or_sent_or_asked_of_a_gateway()
        {
            var master = MasterJson(Tenant);
            var holding = NodeStub.Answer.Json(NodeHolding((Tenant, master), (Identity, MemberJson(master))));
            var down = new NodeStub.Answer { Kind = "transport" };
            var wired = new Wired(holding, down, down, down);
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.StartsWith("Could not read the tenant master " + Tenant + " from the ledger nodes (", error.Message);
            Assert.Empty(wired.Posted);
            Assert.False(wired.TouchedAGateway);
        }

        [Fact]
        public async Task A_tenant_the_nodes_agree_is_absent_is_TENANT_READ_FAILED_never_not_a_member()
        {
            var wired = Wired.AllHonest((Identity, MemberJson(MasterJson(Tenant))));
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.Contains("not found on 2 agreeing nodes", error.Message);
            Assert.Empty(wired.Posted);
        }

        [Fact]
        public async Task An_unreadable_own_stream_is_TENANT_READ_FAILED_with_its_own_message()
        {
            var wired = Wired.AllHonest((Tenant, MasterJson(Tenant)));
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.StartsWith("Could not read this identity's own stream (" + Identity + ") from the ledger nodes (", error.Message);
            Assert.EndsWith("so its membership is unknown. Retry shortly.", error.Message);
        }

        [Fact]
        public async Task An_unreadable_parent_is_TENANT_READ_FAILED_with_its_own_message()
        {
            var sub = MasterJson(Tenant, parentId: Parent);
            var wired = Wired.AllHonest((Tenant, sub), (Identity, MemberJson(sub)));
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.StartsWith("Could not read the sub-tenant's parent master " + Parent + " from the ledger nodes (", error.Message);
        }

        [Fact]
        public async Task The_gateway_fallback_is_off_by_default_and_reads_only_what_the_nodes_could_not_when_on()
        {
            var master = MasterJson(Tenant);
            var member = MemberJson(master);
            var down = new NodeStub.Answer { Kind = "transport" };

            // Off: nothing asked of a gateway, even though one would have answered.
            var off = new Wired(down, down, down, down)
            {
                Gateway = url => url.Contains(Tenant) ? master : url.Contains(Identity) ? member : null,
            };
            using (var client = off.Client())
            {
                var error = await Assert.ThrowsAsync<VarnirException>(() =>
                    client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));
                Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
                Assert.False(off.TouchedAGateway);
            }

            // On: the failed reads go to the gateways' /console/stream, and the transfer proceeds.
            var on = new Wired(down, down, down, down)
            {
                Gateway = url => url.Contains(Tenant) ? master : url.Contains(Identity) ? member : null,
            };
            using (var client = on.Client(fallback: true))
            {
                var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire);
                Assert.Equal("10005", result.Tenant!.Quote.Fee);
                Assert.True(on.TouchedAGateway);
                Assert.Single(on.Posted);
            }
        }

        [Fact]
        public async Task A_fallback_that_finds_nothing_either_is_still_TENANT_READ_FAILED()
        {
            var down = new NodeStub.Answer { Kind = "transport" };
            var wired = new Wired(down, down, down, down);
            using var client = wired.Client(fallback: true);

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.Contains("the gateway fallback found nothing either", error.Message);
        }

        [Fact]
        public async Task A_live_tenant_needs_its_gateway()
        {
            var live = MasterJson(Tenant, signing: "");
            var wired = Wired.AllHonest((Tenant, live), (Identity, MemberJson(live)));
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantNeedsGateway, error.Code);
            Assert.Empty(wired.Posted);
        }

        [Fact]
        public async Task No_membership_record_is_TENANT_NOT_MEMBER()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberJson(master, withTm: false)));
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));

            Assert.Equal(VarnirErrorCode.TenantNotMember, error.Code);
            Assert.Empty(wired.Posted);
        }

        [Fact]
        public async Task No_membership_lease_a_record_past_expires_is_still_a_member()
        {
            // No membership lease (2026-11-30): tm.expires is not read, as the ledger reads it not.
            foreach (var expires in new[] { Now + 60_000, Now - 86_400_000 })
            {
                var master = MasterJson(Tenant);
                var wired = Wired.AllHonest((Tenant, master), (Identity, MemberJson(master, expires: expires)));
                using var client = wired.Client();

                await client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire);

                Assert.Single(wired.Posted);
            }
        }

        [Fact]
        public async Task A_malformed_tenant_id_is_VALIDATION_and_nothing_is_read()
        {
            var wired = Wired.AllHonest();
            using var client = wired.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: "not-hex"));

            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Empty(wired.Stub.StreamReads);
            Assert.Empty(wired.Posted);
        }

        [Fact]
        public async Task A_client_without_a_key_refuses_before_reading()
        {
            var wired = Wired.AllHonest();
            using var client = wired.Client(key: null);

            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                client.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant));

            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Empty(wired.Stub.StreamReads);
        }

        [Fact]
        public async Task A_plain_transfer_reads_nothing_from_the_nodes_and_carries_no_tenant()
        {
            var wired = Wired.AllHonest();
            using var client = wired.Client();

            var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient);

            Assert.Null(result.Tenant);
            // Tag-free fees (B7): this identity's own stream is read (a member would be tagged); no node holds it,
            // so nothing else is read and the transfer goes untagged.
            Assert.All(wired.Stub.StreamReads, r => Assert.DoesNotContain(Tenant, r.Body));
            Assert.DoesNotContain("tenant", wired.Posted.Single().Body);
        }

        [Fact]
        public async Task A_quorum_of_three_needs_three_agreeing_nodes()
        {
            var master = MasterJson(Tenant);
            var holding = NodeStub.Answer.Json(NodeHolding((Tenant, master), (Identity, MemberJson(master))));
            var down = new NodeStub.Answer { Kind = "transport" };

            using (var enough = new Wired(holding, holding, holding, down).Client(quorum: 3))
            {
                var result = await enough.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire);
                Assert.Equal("10005", result.Tenant!.Quote.Fee);
            }

            var two = new Wired(holding, holding, down, down);
            using var short3 = two.Client(quorum: 3);
            var error = await Assert.ThrowsAsync<VarnirException>(() =>
                short3.TransferOnLedgerAsync(Chain, "1", Recipient, tenantId: Tenant, fixedExpireAt: Expire));
            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-3)]
        public void A_node_read_quorum_below_one_is_refused_when_the_client_is_built(int quorum)
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => new VarnirClient(Identity, nodeReadQuorum: quorum));
            Assert.Contains("at least 1", error.Message);
        }

        [Fact]
        public void The_defaults_are_one_node_and_no_gateway_fallback()
        {
            Assert.Equal(1, NodeReads.DefaultQuorum);
            // Constructing with the defaults must not throw.
            using var client = new VarnirClient(Identity);
            Assert.NotNull(client);
        }
    
        private static string MemberWithMJson(string masterJson) =>
            MemberJson(masterJson).Replace("\"tm\":{", "\"tm\":{\"m\":\"" + Tenant + "\",");

        [Fact]
        public async Task No_tenant_a_member_with_no_cap_sends_the_tag_free_form()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberWithMJson(master)));
            using var client = wired.Client();
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            using var sent = JsonDocument.Parse(wired.TxBodies.Single());
            var tx = sent.RootElement.GetProperty("$tx");
            // No cap: no id and no bound filled in (the ledger refuses a fee above 3% of the amount), no $r.tenant.
            Assert.Equal("{\"version\":2}", tx.GetProperty("$i").GetProperty("owner").GetProperty("tenant").GetRawText());
            Assert.True(tx.GetProperty("$o").TryGetProperty("tenant", out _));
            Assert.False(tx.TryGetProperty("$r", out _));
        }

        [Fact]
        public async Task No_tenant_a_cap_goes_through_as_maxFee_and_below_the_quote_is_refused()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberWithMJson(master)));
            using var client = wired.Client();
            var refused = await Assert.ThrowsAsync<VarnirException>(() => client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire, maxTenantFee: "10004"));
            Assert.Equal(VarnirErrorCode.Validation, refused.Code);
            Assert.Empty(wired.TxBodies);
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire, maxTenantFee: "20000");
            using var sent = JsonDocument.Parse(wired.TxBodies.Single());
            var tx = sent.RootElement.GetProperty("$tx");
            Assert.Equal("{\"id\":\"" + Tenant + "\",\"version\":2,\"maxFee\":\"20000\"}", tx.GetProperty("$i").GetProperty("owner").GetProperty("tenant").GetRawText());
            Assert.Equal("{\"tenant\":\"" + Tenant + "\"}", tx.GetProperty("$r").GetRawText());
        }

        [Fact]
        public async Task No_tenant_no_m_or_a_stopped_tenancy_sends_untagged()
        {
            foreach (var (master, member) in new[]
            {
                (MasterJson(Tenant), MemberJson(MasterJson(Tenant))),
                (MasterJson(Tenant).Replace("\"suspended\":false", "\"suspended\":true"), MemberWithMJson(MasterJson(Tenant))),
            })
            {
                var wired = Wired.AllHonest((Tenant, master), (Identity, member));
                using var client = wired.Client();
                await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
                using var sent = JsonDocument.Parse(wired.TxBodies.Single());
                var tx = sent.RootElement.GetProperty("$tx");
                Assert.False(tx.GetProperty("$i").GetProperty("owner").TryGetProperty("tenant", out _));
                Assert.False(tx.GetProperty("$o").TryGetProperty("tenant", out _));
            }
        }
    
        private static (HttpStatusCode, string) Reject(string message) =>
            (HttpStatusCode.OK, "{\"$umid\":\"" + new string('8', 64) + "\",\"$summary\":{\"total\":4,\"vote\":0,\"commit\":0,\"errors\":[\"" + message + "\"]}}");

        private static (HttpStatusCode, string) Committed() =>
            (HttpStatusCode.OK, "{\"$umid\":\"" + new string('9', 64) + "\",\"$summary\":{\"total\":4,\"vote\":4,\"commit\":1}}");

        [Fact]
        public async Task No_tenant_a_switch_off_refusal_is_sent_once_more_untagged_then_remembered()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberWithMJson(master)));
            const string off = "Tenants - a shard named without a tenant id needs tag-free fees (tenantFeeFromIdentity), which are not on";
            wired.Submit = call => call == 1 ? Reject(off) : Committed();
            using var client = wired.Client();
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.Equal(2, wired.TxBodies.Count);
            Assert.Contains("\"tenant\":{\"version\"", wired.TxBodies[0]);
            Assert.DoesNotContain("tenant", wired.TxBodies[1]);
            var readsBefore = wired.Stub.StreamReads.Count;
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.Equal(3, wired.TxBodies.Count);
            Assert.DoesNotContain("tenant", wired.TxBodies[2]);
            Assert.All(wired.Stub.StreamReads.Skip(readsBefore), r => Assert.DoesNotContain(Tenant, r.Body));
        }

        [Fact]
        public async Task No_tenant_the_switch_turned_on_during_the_memory_is_sent_tagged_in_the_same_call()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberWithMJson(master)));
            const string off = "Tenants - a shard named without a tenant id needs tag-free fees (tenantFeeFromIdentity), which are not on";
            const string on = "Tenants - this identity belongs to a tenancy: name its shard ($o.tenant)";
            var switchOn = false;
            bool Tagged(string body) => body.Contains("\"tenant\":{\"$stream\"");
            wired.Submit = call =>
            {
                var tagged = Tagged(wired.TxBodies[call - 1]);
                if (!switchOn) return tagged ? Reject(off) : Committed();
                return tagged ? Committed() : Reject(on);
            };
            using var client = wired.Client();
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.Equal(2, wired.TxBodies.Count);
            switchOn = true;
            var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.Equal(4, wired.TxBodies.Count);
            Assert.False(Tagged(wired.TxBodies[2]));
            Assert.True(Tagged(wired.TxBodies[3]), "the in-call retry is tagged");
            Assert.NotNull(result.Tenant);
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.True(Tagged(wired.TxBodies[4]), "the memory is cleared: the next send is tagged");
        }

        private const string ShardRefusal = "Tenants - this identity belongs to a tenancy: name its shard ($o.tenant)";

        private static bool IsTagged(string body) => body.Contains("\"tenant\":{\"$stream\"");

        /// <summary>
        /// A member client whose switch-off refusal is remembered (tagged refused with the switch off, untagged
        /// accepted); after that every transaction POST is answered by <paramref name="then"/> (n counts from 1).
        /// </summary>
        private static async Task<(Wired Wired, VarnirClient Client, NodeStub.Answer Answer)> Remembering(Func<int, (HttpStatusCode, string)> then)
        {
            var master = MasterJson(Tenant);
            var answer = NodeStub.Answer.Json(NodeHolding((Tenant, master), (Identity, MemberWithMJson(master))));
            var wired = new Wired(answer, answer, answer, answer);
            const string off = "Tenants - a shard named without a tenant id needs tag-free fees (tenantFeeFromIdentity), which are not on";
            var after = -1;
            wired.Submit = call =>
            {
                if (after >= 0) return then(call - after);
                return IsTagged(wired.TxBodies[call - 1]) ? Reject(off) : Committed();
            };
            var client = wired.Client();
            await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
            Assert.Equal(2, wired.TxBodies.Count);
            after = 2;
            return (wired, client, answer);
        }

        [Fact]
        public async Task No_tenant_a_cap_skips_the_switch_off_memory()
        {
            var (wired, client, _) = await Remembering(_ => Committed());
            using (client)
            {
                var result = await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire, maxTenantFee: "20000");
                Assert.Equal(3, wired.TxBodies.Count);
                Assert.True(IsTagged(wired.TxBodies[2]), "the capped send is tagged");
                Assert.Contains("\"tenant\":{\"id\"", wired.TxBodies[2]);
                Assert.NotNull(result.Tenant);
            }
        }

        [Fact]
        public async Task No_tenant_the_double_send_guard_under_the_memory()
        {
            var (wired, client, _) = await Remembering(n => n == 1
                ? throw new HttpRequestException("connection reset (simulated)")
                : Reject(ShardRefusal));
            using (client)
            {
                var e = await Assert.ThrowsAsync<LedgerRejectionException>(() => client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire));
                Assert.True(e.AfterTransportFailure);
                Assert.Contains("name its shard", e.Message);
                var later = wired.TxBodies.Skip(2).ToList();
                Assert.Single(later.Distinct());
                Assert.All(later, b => Assert.False(IsTagged(b), "no tagged send"));
                // The memory is cleared: the next send reads the tenancy and is tagged.
                wired.Submit = _ => Committed();
                await client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire);
                Assert.True(IsTagged(wired.TxBodies.Last()));
            }
        }

        [Fact]
        public async Task No_tenant_the_fresh_read_after_a_stale_memory_finding_no_tenancy_throws_the_refusal()
        {
            NodeStub.Answer? held = null;
            var (wired, client, answer) = await Remembering(_ =>
            {
                // The member left meanwhile: its record no longer names a tenancy.
                held!.Body = NodeHolding((Tenant, MasterJson(Tenant)), (Identity, MemberJson(MasterJson(Tenant))));
                return Reject(ShardRefusal);
            });
            held = answer;
            using (client)
            {
                var e = await Assert.ThrowsAsync<LedgerRejectionException>(() => client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire));
                Assert.Contains("name its shard", e.Message);
                Assert.Equal(3, wired.TxBodies.Count);
            }
        }

        [Fact]
        public async Task No_tenant_a_switch_off_refusal_after_a_transport_failure_is_never_retried_untagged()
        {
            var master = MasterJson(Tenant);
            var wired = Wired.AllHonest((Tenant, master), (Identity, MemberWithMJson(master)));
            wired.Submit = call => call == 1
                ? throw new HttpRequestException("connection reset (simulated)")
                : Reject("Tenants - a key with a spending policy cannot send a tenant-tagged transfer");
            using var client = wired.Client();
            var e = await Assert.ThrowsAsync<LedgerRejectionException>(() => client.TransferOnLedgerAsync(Chain, "1", Recipient, fixedExpireAt: Expire, maxTenantFee: "20000"));
            Assert.True(e.AfterTransportFailure);
            Assert.All(wired.TxBodies, b => Assert.Contains("\"tenant\":{\"id\"", b));
        }
    }
}
