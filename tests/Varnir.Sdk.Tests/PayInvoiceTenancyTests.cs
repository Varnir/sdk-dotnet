using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <c>PayInvoiceAsync</c> for tenancy invoices and tenancy members, end to end over <see cref="InvoiceWorld"/>
    /// (the tenancy invoice-payment decisions). The pure rules are pinned by the shared vectors in
    /// <see cref="PayInvoiceTenancyVectorTests"/>; these tests pin what the client does with them, above all that every
    /// refusal happens BEFORE anything is signed (<c>w.Sent</c> stays empty).
    /// </summary>
    public class PayInvoiceTenancyTests
    {
        private static readonly string Merchant = InvoiceWorld.Id.Replace('3', '4');
        private static readonly string Inv = string.Concat(Enumerable.Repeat("d4", 32));
        private static readonly string T = new string('b', 64);
        private static readonly string U = new string('c', 64);
        private static readonly string Wallet = InvoiceWorld.W1;
        private const string Key = "trx-nile:#native:2500000";

        private static JsonObject Doc(string json) => InvoiceWorld.Doc(json);

        private static long Now => InvoiceWorld.RealNow();

        private static string MasterJson(string id, string extra = "") =>
            "{\"kind\":\"varnir.tenant\",\"tenantId\":\"" + id + "\",\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," + extra
            + "\"feeConfig\":{\"version\":3,\"shards\":1,\"rates\":{\"transfer\":{\"bps\":10,\"flat\":\"1000\"}}}}";

        private static JsonObject ShardDoc(string id, string copyExtra = "\"creditPrices\":{\"invoice.service\":5}") =>
            Doc("{\"kind\":\"varnir.tenant.shard\",\"tenantId\":\"" + id + "\",\"index\":0,\"copy\":{\"epoch\":1,\"validUntil\":" + (Now + 3_600_000)
                + ",\"tenantId\":\"" + id + "\",\"seq\":1,\"feeConfig\":{\"version\":3,\"shards\":1,\"rates\":{\"transfer\":{\"bps\":10,\"flat\":\"1000\"}}},"
                + "\"suspended\":false," + copyExtra + "}}");

        private static string MemberHash(string masterJson)
        {
            using var master = JsonDocument.Parse(masterJson);
            return TenantTag.TenantMemberHash(master.RootElement, InvoiceWorld.Id);
        }

        private static string PayerJson(string balance, string? tmOf = null, string? tmMasterJson = null, long issued = -1000, string extra = "")
        {
            var tm = tmOf is null
                ? string.Empty
                : ",\"tm\":{\"h\":\"" + MemberHash(tmMasterJson ?? MasterJson(tmOf)) + "\",\"issued\":" + (Now + issued) + ",\"expires\":" + (Now + 86_400_000)
                    + ",\"m\":\"" + tmOf + "\"}";
            return "{\"layer2\":{\"TRX-NILE\":{\"#native\":{\"balance\":\"" + balance + "\"}}}" + tm + extra + "}";
        }

        private static JsonObject InvoiceDoc(string tenantId = "T", string extra = "{}")
        {
            var tenant = tenantId == "T" ? "\"" + T + "\"" : tenantId == "null" ? "null" : "\"" + tenantId + "\"";
            var doc = Doc(
                "{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + Merchant + "\",\"wallet\":\"" + Wallet + "\",\"key\":\"" + Key
                + "\",\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"2500000\",\"expires\":" + (Now + 3_600_000)
                + ",\"tenantId\":" + tenant + ",\"fees\":{\"service\":{\"bps\":100,\"min\":\"250000\",\"flat\":\"0\"},\"deposit\":null}}");
            foreach (var pair in JsonNode.Parse(extra)!.AsObject().ToList())
            {
                doc.Remove(pair.Key);
                doc[pair.Key] = pair.Value?.DeepClone();
            }
            return doc;
        }

        /// <summary>The world: tenancy T with its invoice, the creator's shard, an owner key and a payer (a member of T when asked).</summary>
        private static InvoiceWorld World(string balance = "9000000", string? memberOf = "T", string authority = "100")
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            w.Streams[Wallet] = Doc("{\"openInvoices\":{\"" + Key + "\":{\"invoiceId\":\"" + Inv + "\",\"expires\":" + (Now + 3_600_000) + "}}}");
            w.Streams[T] = Doc(MasterJson(T));
            w.Streams[Merchant] = Doc("{}");
            var shardId = TenantTag.ShardStreamId(T, 0);
            w.Streams[shardId] = ShardDoc(T);
            w.Streams[InvoiceWorld.Id] = Doc(PayerJson(balance, memberOf == "T" ? T : memberOf));
            var wire = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(InvoiceWorld.Key));
            w.Authorities = new JsonArray(new JsonObject { ["public"] = wire, ["type"] = "secp256k1", ["stake"] = int.Parse(authority) });
            return w;
        }

        private static string ShardOf(string tenant) => TenantTag.ShardStreamId(tenant, 0);

        [Fact]
        public async Task A_non_member_pays_a_tenancy_invoice_naming_the_creators_shard_last()
        {
            var w = World(memberOf: null);
            var paid = await w.Client.PayInvoiceAsync(Inv);
            var tx = w.Last.Tx;
            Assert.Equal(new[] { "invoice", "wallet", "to", "invoiceTenant" }, tx["$o"]!.AsObject().Select(p => p.Key).ToArray());
            Assert.Equal(ShardOf(T), tx["$o"]!["invoiceTenant"]!["$stream"]!.GetValue<string>());
            Assert.Null(tx["$i"]!["owner"]!["tenant"]);
            Assert.Equal("250000", paid.ServiceFee);
            Assert.Equal("0", paid.PayerFee);
            Assert.Equal(ShardOf(T), paid.InvoiceShardId);
            Assert.Null(paid.PayerShardId);
        }

        [Fact]
        public async Task A_member_of_the_invoices_own_tenancy_pays_tagged_without_naming_it()
        {
            var w = World();
            var paid = await w.Client.PayInvoiceAsync(Inv);
            var tx = w.Last.Tx;
            Assert.Equal("payinvoice", tx["$entry"]!.GetValue<string>());
            var tag = tx["$i"]!["owner"]!["tenant"]!;
            Assert.Equal(T, tag["id"]!.GetValue<string>());
            Assert.Equal("3500", tag["maxFee"]!.GetValue<string>());
            Assert.Equal(Inv, tx["$i"]!["owner"]!["invoiceId"]!.GetValue<string>());
            Assert.Equal(ShardOf(T), tx["$o"]!["invoiceTenant"]!["$stream"]!.GetValue<string>());
            Assert.Equal("3500", paid.PayerFee);
            Assert.Equal("250000", paid.ServiceFee);
            Assert.Equal(ShardOf(T), paid.PayerShardId);
        }

        [Fact]
        public async Task A_member_always_pays_a_hub_invoice_tagged_naming_its_tenancy()
        {
            var w = World();
            w.Streams[Inv] = InvoiceDoc("null", "{\"fees\":null}");
            // A hub invoice has no tenancy of its own to match: the member must name its tenancy, never pays untagged.
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
            var paid = await w.Client.PayInvoiceAsync(Inv, tenantId: T);
            Assert.Equal(T, w.Last.Tx["$i"]!["owner"]!["tenant"]!["id"]!.GetValue<string>());
            Assert.Null(w.Last.Tx["$o"]!["invoiceTenant"]);
            Assert.Equal("0", paid.ServiceFee);
            Assert.Equal("3500", paid.PayerFee);
        }

        [Fact]
        public async Task A_member_of_another_tenancy_must_name_it()
        {
            var w = World(memberOf: U);
            w.Streams[U] = Doc(MasterJson(U));
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("pass tenant", e.Message);
            Assert.Empty(w.Sent);

            await w.Client.PayInvoiceAsync(Inv, tenantId: U);
            Assert.Equal(U, w.Last.Tx["$i"]!["owner"]!["tenant"]!["id"]!.GetValue<string>());
            // The invoice's shard is still the invoice's tenancy's.
            Assert.Equal(ShardOf(T), w.Last.Tx["$o"]!["invoiceTenant"]!["$stream"]!.GetValue<string>());
        }

        [Fact]
        public async Task A_revoked_member_pays_untagged_and_a_suspended_tenancy_is_refused()
        {
            var w = World(memberOf: U);
            w.Streams[U] = Doc(MasterJson(U, "\"revokedBefore\":" + (Now + 5000) + ","));
            await w.Client.PayInvoiceAsync(Inv);
            Assert.Null(w.Last.Tx["$i"]!["owner"]!["tenant"]);

            var s = World(memberOf: U);
            s.Streams[U] = Doc(MasterJson(U).Replace("\"suspended\":false", "\"suspended\":true"));
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => s.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.Contains("Nothing was signed", e.Message);
            Assert.Empty(s.Sent);
        }

        [Fact]
        public async Task A_live_signing_tenancy_is_refused_before_signing()
        {
            var w = World();
            w.Streams[T] = Doc(MasterJson(T).Replace("{\"mode\":\"membership\"}", "{\"mode\":\"live\"}"));
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.TenantNeedsGateway, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_unreadable_record_tenancy_is_retryable_and_signs_nothing()
        {
            var w = World(memberOf: U);
            w.Unreadable.Add(U);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task The_balance_must_cover_the_amount_and_the_members_fee()
        {
            var w = World(balance: "2500000");
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.InsufficientBalance, e.Code);
            Assert.Contains("3500", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_tenancy_that_cannot_price_the_payment_is_retryable_and_signs_nothing()
        {
            var w = World(memberOf: null);
            w.Streams[ShardOf(T)] = ShardDoc(T, "\"creditPrices\":{}");
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Contains("invoice.service", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_shard_that_cannot_be_worked_out_is_retryable_and_signs_nothing()
        {
            var w = World(memberOf: null);
            w.Streams.Remove(T);
            w.Streams.Remove(ShardOf(T));
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_malformed_tenancy_invoice_is_paid_naming_no_shard()
        {
            var w = World(memberOf: null);
            w.Streams[Inv] = InvoiceDoc("T", "{\"fees\":null}");
            var paid = await w.Client.PayInvoiceAsync(Inv);
            Assert.Null(w.Last.Tx["$o"]!["invoiceTenant"]);
            Assert.Equal("0", paid.ServiceFee);
        }

        [Fact]
        public async Task A_key_that_would_need_approval_or_has_a_policy_is_refused_before_signing()
        {
            // A governed key paying a tenancy invoice over its co-sign limit.
            var w = World(memberOf: null);
            w.Streams[InvoiceWorld.Id] = Doc(PayerJson("9000000", extra: ",\"hasTreasury\":true,\"requiresTreasury\":\"0\""));
            w.Authorities = new JsonArray(new JsonObject
            {
                ["public"] = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(InvoiceWorld.Key)), ["type"] = "secp256k1", ["stake"] = 0,
            });
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("approval", e.Message);
            Assert.Empty(w.Sent);

            // The key is not among the identity's keys: unknown, so retryable.
            var none = World(memberOf: null);
            none.Authorities = new JsonArray();
            var u = await Assert.ThrowsAnyAsync<VarnirException>(() => none.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, u.Code);
            Assert.Empty(none.Sent);

            // An untagged payment of a HUB invoice is not checked: it may still be proposed.
            var hub = World(memberOf: null);
            hub.Streams[Inv] = InvoiceDoc("null", "{\"fees\":null}");
            hub.Authorities = null;
            await hub.Client.PayInvoiceAsync(Inv);
            Assert.Single(hub.Sent);
        }

        [Fact]
        public async Task A_surface_that_cannot_name_a_tenancy_refuses_a_member_before_signing()
        {
            var w = World();
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv, asMember: PayInvoiceMemberMode.Refuse));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("not available here yet", e.Message);
            Assert.Contains("Nothing was signed", e.Message);
            Assert.Empty(w.Sent);

            // A payer with no membership is not refused.
            var plain = World(memberOf: null);
            await plain.Client.PayInvoiceAsync(Inv, asMember: PayInvoiceMemberMode.Refuse);
            Assert.Single(plain.Sent);
        }

        // -- M-B: tag-free fees on, a member's tagged payment is held, not refused ------------------------------
        // the held-fee decision for policy members; the TypeScript SDK first.

        private static readonly string SwitchData = VarnirNetworks.Get().Contracts["cryptoTransfer"] + ":data";

        /// <summary>The tag-free switch as every ledger node serves it (Varnir.CryptoTransfer's contract data).</summary>
        private static void TagFree(InvoiceWorld w, bool on) =>
            w.Streams[SwitchData] = Doc("{\"data\":{\"tenantFeeFromIdentity\":{\"enabled\":" + (on ? "true" : "false") + "}}}");

        private static int SwitchReads(InvoiceWorld w) => w.Reads.Count(id => id == SwitchData);

        /// <summary>A member of T whose key carries a spending policy (on the identity's restrictions, as the contract reads it).</summary>
        private static InvoiceWorld PolicyMember(string policy)
        {
            var w = World();
            var hash = InvoiceWorld.Sha256Hex(Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(InvoiceWorld.Key)));
            w.Streams[InvoiceWorld.Id]["restrictions"] = Doc("{\"" + hash + "\":{\"policy\":" + policy + "}}");
            return w;
        }

        [Fact]
        public async Task MB_a_policy_key_pays_tagged_with_the_switch_on_and_is_refused_with_it_off()
        {
            var w = PolicyMember("{\"coSignOver\":\"-1\"}");
            TagFree(w, false);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("spending policy", e.Message);
            Assert.Empty(w.Sent);
            Assert.True(SwitchReads(w) > 0, "the switch is read before the refusal stands");

            TagFree(w, true);
            var paid = await w.Client.PayInvoiceAsync(Inv);
            Assert.Equal(T, w.Last.Tx["$i"]!["owner"]!["tenant"]!["id"]!.GetValue<string>());
            Assert.Equal("3500", paid.PayerFee);
        }

        [Theory]
        [InlineData("treasury")]
        [InlineData("cosign")]
        public async Task MB_a_tagged_payment_over_a_treasury_or_co_sign_threshold_is_sent_with_the_switch_on(string how)
        {
            InvoiceWorld w;
            if (how == "cosign")
            {
                w = PolicyMember("{\"coSignOver\":\"1000\"}");
            }
            else
            {
                w = World(authority: "0");
                w.Streams[InvoiceWorld.Id]["hasTreasury"] = true;
                w.Streams[InvoiceWorld.Id]["requiresTreasury"] = "1000";
            }
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
            TagFree(w, true);
            await w.Client.PayInvoiceAsync(Inv);
            Assert.Equal(T, w.Last.Tx["$i"]!["owner"]!["tenant"]!["id"]!.GetValue<string>());
        }

        [Fact]
        public async Task MB_a_switch_read_that_fails_is_off()
        {
            var w = PolicyMember("{\"coSignOver\":\"-1\"}");
            TagFree(w, true);
            w.Unreadable.Add(SwitchData);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Contains("spending policy", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task MB_an_untagged_tenancy_invoice_payment_that_needs_approval_stays_refused_and_reads_no_switch()
        {
            var w = World(memberOf: null, authority: "0");
            w.Streams[InvoiceWorld.Id]["hasTreasury"] = true;
            w.Streams[InvoiceWorld.Id]["requiresTreasury"] = "1000";
            TagFree(w, true);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Contains("a tenancy invoice", e.Message);
            Assert.Empty(w.Sent);
            Assert.Equal(0, SwitchReads(w));
        }

        [Fact]
        public async Task MB_the_owner_keys_member_payment_never_reads_the_switch()
        {
            var w = World();
            TagFree(w, true);
            await w.Client.PayInvoiceAsync(Inv);
            Assert.Single(w.Sent);
            Assert.Equal(0, SwitchReads(w));
        }

        [Fact]
        public async Task The_tenancy_id_is_64_hex()
        {
            var w = World();
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv, tenantId: "nope"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Reads);
        }
    }
}
