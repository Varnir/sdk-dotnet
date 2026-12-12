using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;
using static Varnir.Sdk.Tests.InvoiceWorld;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The ledger-invoice follow-ups (the SDK ledger-invoices design section 6b), ported from
    /// the TypeScript SDK's <c>test/ledger-invoices.test.ts</c>: a clean "Transaction Exists" on a create, "nothing
    /// was signed" only where true, member-signed tenancy invoices, and the deposit minimum on create.
    /// </summary>
    public partial class LedgerInvoiceTests
    {
        // -- Transaction Exists ---------------------------------------------------------------------

        [Fact]
        public async Task A_clean_transaction_exists_with_the_token_returns_the_open_invoice_it_names_and_registers_it()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            // The wallet's index no longer shows it (a stale read), so only the umid finds it.
            w.Streams[W1]["openInvoices"] = new JsonObject();
            w.Api.Clear();
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Equal(w.Umid(1), inv.Umid);
            Assert.Single(w.Committed);
            Assert.Equal(2, w.Sent.Count);
            Assert.Equal(inv.Id, w.Api.Last()["ledgerInvoiceId"]!.GetValue<string>());
        }

        [Fact]
        public async Task Below_build_51103_the_whole_entry_umid_names_the_invoice()
        {
            var w = new InvoiceWorld { UmidOfWholeEntry = true };
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            w.Streams[W1]["openInvoices"] = new JsonObject();
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Committed);
        }

        [Fact]
        public async Task A_clean_transaction_exists_without_the_token_is_outcome_unknown_never_contract_rejected()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Transaction Exists : abc");
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Contains("ListInvoices", e.Message);
        }

        [Fact]
        public async Task A_clean_transaction_exists_whose_invoice_is_not_readable_as_ours_is_outcome_unknown()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue("Transaction Exists : abc");
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Null(e.InvoiceId);
        }

        [Theory]
        [InlineData("creator", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")]
        [InlineData("wallet", "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2")]
        [InlineData("kind", "varnir.wallet")]
        [InlineData("amount", "1e6")]
        [InlineData("state", "frozen")]
        public async Task A_transaction_exists_whose_invoice_is_not_ours_and_usable_is_outcome_unknown_never_returned(string field, string value)
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            w.Streams[w.InvoiceId(w.Umid(1))][field] = value;
            w.Streams[W1]["openInvoices"] = new JsonObject();
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Committed);
        }

        [Fact]
        public async Task A_transaction_exists_after_a_transport_failure_also_finds_the_invoice_by_its_umid()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            w.Streams[W1]["openInvoices"] = new JsonObject();
            w.Refusals.Enqueue("Transaction Exists : " + w.Umid(1));
            w.RefusalsAfterTransportFailure = true;
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task A_settled_transaction_exists_after_a_transport_failure_is_already_settled()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            var first = w.InvoiceId(w.Umid(1));
            w.Streams[first]["state"] = "cancelled";
            w.Streams[W1]["openInvoices"] = new JsonObject();
            w.Refusals.Enqueue("Transaction Exists : " + w.Umid(1));
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.AlreadySettled, e.Code);
            Assert.Equal(first, e.InvoiceId);
        }

        // -- "nothing was signed" only where true -------------------------------------------------

        [Fact]
        public async Task After_signed_creates_were_refused_the_error_never_says_nothing_was_signed()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1);
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x");
            w.BeforeSubmit = _ => w.Unreadable.Add(W2);
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Contains("Every create this call signed was refused, so nothing was committed.", e.Message);
            Assert.DoesNotContain("Nothing was signed", e.Message);
        }

        [Fact]
        public async Task A_retry_with_no_usable_wallet_after_a_signed_refusal_says_what_was_signed()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x");
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.StartsWith("no usable wallet", e.Message);
            Assert.Contains("Every create this call signed was refused, so nothing was committed.", e.Message);
            Assert.DoesNotContain("Nothing was signed", e.Message);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_retry_with_no_wallet_listed_signed_nothing_and_says_so()
        {
            var w = new InvoiceWorld();
            var e = await Fails(Create(w, fixedExpireAt: RealNow() + 120_000));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.EndsWith("Nothing was signed.", e.Message);
            Assert.Empty(w.Sent);
        }

        // -- member-signed tenancy invoices -------------------------------------------------------

        private static readonly string Tenant = string.Concat(Enumerable.Repeat("7e", 32));
        private const long Day = 86_400_000;
        private static readonly string AssetKey = "TRX-NILE:" + Usdt;

        private static JsonObject TenantMaster(string extra = "{}", string rule = "{\"memberSigned\":true}")
        {
            var invoiceFee = Doc(
                "{\"service\":{\"bps\":100,\"assets\":{\"" + AssetKey + "\":{\"min\":\"250000\",\"flat\":\"0\"}}},"
                + "\"deposit\":{\"bps\":50,\"assets\":{\"" + AssetKey + "\":{\"min\":\"100000\",\"flat\":\"0\"}}}}");
            foreach (var pair in Doc(rule).ToList()) invoiceFee[pair.Key] = pair.Value?.DeepClone();
            var master = new JsonObject
            {
                ["kind"] = "varnir.tenant",
                ["tenantId"] = Tenant,
                ["signing"] = new JsonObject { ["mode"] = "membership", ["leaseMs"] = 30 * Day },
                ["suspended"] = false,
                ["feeConfig"] = new JsonObject { ["version"] = 3, ["shards"] = 4, ["rates"] = new JsonObject(), ["invoiceFee"] = invoiceFee },
                ["invoiceFeeCeiling"] = Doc(
                    "{\"service\":{\"bps\":120,\"assets\":{\"" + AssetKey + "\":{\"min\":\"500000\",\"flat\":\"100000\"}}},"
                    + "\"deposit\":{\"bps\":100,\"assets\":{\"" + AssetKey + "\":{\"min\":\"500000\",\"flat\":\"0\"}}},\"version\":1}"),
            };
            foreach (var pair in Doc(extra).ToList())
            {
                master.Remove(pair.Key);
                if (pair.Value != null) master[pair.Key] = pair.Value.DeepClone();
            }
            return master;
        }

        private static JsonElement El(JsonNode node)
        {
            using var doc = JsonDocument.Parse(node.ToJsonString());
            return doc.RootElement.Clone();
        }

        /// <summary>This identity a member of <see cref="Tenant"/>, W1 listed, USDT in the registry.</summary>
        private static InvoiceWorld Member(JsonObject? master = null, string tm = "{}")
        {
            var w = OneWallet();
            master ??= TenantMaster();
            w.Streams[Tenant] = master;
            var record = new JsonObject
            {
                ["h"] = TenantTag.TenantMemberHash(El(master), Id), ["issued"] = 10, ["expires"] = RealNow() + 10 * Day, ["m"] = Tenant,
            };
            foreach (var pair in Doc(tm).ToList())
            {
                record.Remove(pair.Key);
                if (pair.Value != null) record[pair.Key] = pair.Value.DeepClone();
            }
            w.Streams[Id] = new JsonObject { ["tm"] = record };
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            return w;
        }

        private static Task<VarnirInvoice> CreateUsdt(InvoiceWorld w, long? fixedExpireAt = null, bool newWallet = false) =>
            Create(w, amount: "100", currency: "USDT", fixedExpireAt: fixedExpireAt, newWallet: newWallet);

        [Fact]
        public async Task A_member_of_a_tenancy_that_allows_member_signed_invoices_signs_a_tenancy_invoice_itself()
        {
            var w = Member();
            var inv = await CreateUsdt(w);
            var tx = w.Last.Tx;
            Assert.Equal(new[] { "$namespace", "$contract", "$entry", "$i", "$o", "$expire", "$r" }, tx.Select(p => p.Key).ToArray());
            var fees = Invoices.InvoiceTermsFor(El(TenantMaster()), 3, "TRX-NILE", Usdt);
            var shard = TenantTag.ShardStreamId(Tenant, TenantTag.ShardIndexFor(Id, El(TenantMaster()["feeConfig"]!)));
            Assert.Equal(
                "{\"owner\":{\"$stream\":\"" + Id + "\",\"invoice\":" + tx["$i"]!["owner"]!["invoice"]!.ToJsonString()
                + ",\"tenant\":{\"id\":\"" + Tenant + "\",\"version\":3,\"maxFee\":\"0\",\"invoiceFee\":"
                + "{\"service\":{\"bps\":100,\"min\":\"250000\",\"flat\":\"0\"},\"deposit\":{\"bps\":50,\"min\":\"100000\",\"flat\":\"0\"}}}}}",
                tx["$i"]!.ToJsonString()); // no $i.tenant: nothing for the tenancy to sign
            Assert.Equal("{\"wallet\":{\"$stream\":\"" + W1 + "\"},\"tenant\":{\"$stream\":\"" + shard + "\"}}", tx["$o"]!.ToJsonString());
            Assert.Equal("{\"tenant\":\"" + Tenant + "\"}", tx["$r"]!.ToJsonString());
            Assert.True(tx["$expire"]!.GetValue<long>() <= RealNow() + 60 * 60_000, "a member-signed create carries $expire within the hour");
            Assert.Equal(new[] { Id }, w.Last.Envelope["$sigs"]!.AsObject().Select(p => p.Key).ToArray());
            Assert.True(Signing.VerifyPayload(w.Last.TxRaw, w.Last.Envelope["$sigs"]![Id]!.GetValue<string>(), Signing.PublicKeyForPrivateKey(Key)));
            Assert.NotNull(inv.Tenant);
            Assert.Equal(Tenant, inv.Tenant!.Id);
            Assert.Equal(shard, inv.Tenant.ShardId);
            Assert.Equal(fees.Service.Min, inv.Tenant.Fees.Service.Min);
            Assert.Equal(fees.Deposit!.Bps, inv.Tenant.Fees.Deposit!.Bps);
            Assert.Equal("100000000", inv.RawAmount);
        }

        [Fact]
        public async Task A_member_signed_retry_with_the_token_is_looked_up_like_a_hub_one()
        {
            var w = Member();
            var fixedAt = RealNow() + 120_000;
            w.LoseReply = 1;
            await Fails(CreateUsdt(w, fixedAt));
            var inv = await CreateUsdt(w, fixedAt);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Equal(fixedAt, w.Sent[0].Tx["$expire"]!.GetValue<long>());
        }

        [Theory]
        [InlineData("{}", "{\"memberSigned\":null}")]
        [InlineData("{\"signing\":{\"mode\":\"live\"}}", "{\"memberSigned\":true}")]
        [InlineData("{\"signing\":null}", "{\"memberSigned\":true}")]
        public async Task A_member_whose_tenancy_does_not_allow_member_signed_invoices_is_validation_before_signing(string extra, string rule)
        {
            var master = TenantMaster(extra, rule);
            if (rule.Contains("null")) master["feeConfig"]!["invoiceFee"]!.AsObject().Remove("memberSigned");
            var w = Member(master);
            var e = await Fails(CreateUsdt(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("does not allow member-signed invoices", e.Message);
            Assert.DoesNotContain("gateway", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_member_whose_membership_was_revoked_is_tenant_not_member_before_signing()
        {
            var w = Member(TenantMaster("{\"revokedBefore\":50}"));
            Assert.Equal(VarnirErrorCode.TenantNotMember, (await Fails(CreateUsdt(w))).Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task No_membership_lease_a_record_ending_before_expire_is_still_a_member()
        {
            var w = Member(tm: "{\"expires\":" + (RealNow() + 60_000) + "}");
            var inv = await CreateUsdt(w);
            Assert.NotNull(w.Last.Tx["$i"]!["owner"]!["tenant"]);
            Assert.NotNull(inv.Tenant);
        }

        [Fact]
        public async Task No_membership_lease_a_record_past_expires_is_still_a_member_a_tenancy_invoice()
        {
            var w = Member(tm: "{\"expires\":" + (RealNow() - 1) + "}");
            var inv = await CreateUsdt(w);
            Assert.NotNull(w.Last.Tx["$i"]!["owner"]!["tenant"]);
            Assert.NotNull(inv.Tenant);
        }

        [Fact]
        public async Task An_asset_the_tenancy_does_not_invoice_is_validation_before_signing()
        {
            var w = Member();
            var e = await Fails(Create(w, amount: "1"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("does not invoice TRX-NILE:#native", e.Message);
            Assert.EndsWith("Nothing was signed.", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_sub_tenancy_member_is_refused()
        {
            var w = Member(TenantMaster("{\"parentId\":\"" + string.Concat(Enumerable.Repeat("99", 32)) + "\"}"));
            Assert.Equal(VarnirErrorCode.Validation, (await Fails(CreateUsdt(w))).Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_tenancy_whose_fee_terms_do_not_parse_is_a_validation_refusal_before_signing()
        {
            // Pins the refusal contract: a fee rule the parser cannot read is VALIDATION and nothing signed,
            // never a raw exception. The input here (a string bps) throws FormatException; no input that
            // throws any other exception type is known (the backlog).
            var master = TenantMaster();
            master["feeConfig"]!["invoiceFee"]!["service"] = Doc("{\"bps\":\"abc\",\"assets\":{\"" + AssetKey + "\":{\"min\":5,\"flat\":{}}}}");
            var w = Member(master);
            var e = await Fails(CreateUsdt(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.EndsWith("Nothing was signed.", e.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_older_membership_record_that_names_no_tenancy_is_validation()
        {
            var w = Member(tm: "{\"m\":null}");
            Assert.Equal(VarnirErrorCode.Validation, (await Fails(CreateUsdt(w))).Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_absent_tenancy_is_tenant_read_failed()
        {
            var w = Member();
            w.Streams.Remove(Tenant);
            Assert.Equal(VarnirErrorCode.TenantReadFailed, (await Fails(CreateUsdt(w))).Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_unreadable_identity_or_tenancy_signs_nothing_retryable()
        {
            var w = Member();
            w.Unreadable.Add(Id);
            Assert.Equal(VarnirErrorCode.NodeUnreachable, (await Fails(CreateUsdt(w))).Code);
            w.Unreadable.Remove(Id);
            w.Unreadable.Add(Tenant);
            Assert.Equal(VarnirErrorCode.NodeUnreachable, (await Fails(CreateUsdt(w))).Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_members_wallet_carrying_its_own_tenancys_deposit_fee_takes_the_invoice_another_tenancys_does_not()
        {
            var w = Member();
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"depositFeeRule\":{\"tenantId\":\"other\"}}");
            w.Streams[W2] = WalletDoc(W2, "{\"depositFeeRule\":{\"tenantId\":\"" + Tenant + "\"}}");
            var inv = await CreateUsdt(w);
            Assert.Equal(W2, inv.WalletId);
            Assert.Equal(new[] { W2 }, Wallets(w));
        }

        [Fact]
        public async Task A_hub_invoice_never_uses_a_wallet_carrying_a_tenancys_deposit_fee()
        {
            var w = OneWallet();
            w.Streams[W1] = WalletDoc(W1, "{\"depositFeeRule\":{\"tenantId\":\"" + Tenant + "\"}}");
            var e = await Fails(Create(w, walletId: W1));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task The_ledger_refusing_a_member_signed_create_is_contract_rejected()
        {
            var w = Member();
            w.Refusals.Enqueue("Invoices - this tenancy approves each invoice: name your shard in $i.tenant, signed by the tenancy's key (its gateway), or ask the tenancy to allow member-signed invoices");
            var e = await Fails(CreateUsdt(w));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.Contains("This identity belongs to a tenancy that does not allow member-signed invoices", e.Message);
        }

        [Fact]
        public async Task A_member_signed_retry_finds_its_first_invoice_even_after_the_tenancy_turned_member_signed_off()
        {
            var w = Member();
            var fixedAt = RealNow() + 120_000;
            w.LoseReply = 1;
            await Fails(CreateUsdt(w, fixedAt));
            var off = TenantMaster();
            off["feeConfig"]!["invoiceFee"]!.AsObject().Remove("memberSigned");
            w.Streams[Tenant] = off;
            var inv = await CreateUsdt(w, fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task With_a_token_the_tenancy_is_read_only_after_the_retry_scan_missed()
        {
            var w = Member();
            var fixedAt = RealNow() + 120_000;
            w.LoseReply = 1;
            await Fails(CreateUsdt(w, fixedAt));
            w.Reads.Clear();
            await CreateUsdt(w, fixedAt);
            Assert.DoesNotContain(Id, w.Reads);
            Assert.DoesNotContain(Tenant, w.Reads);
        }

        [Fact]
        public async Task Without_a_token_the_tenancy_is_read_before_any_wallet()
        {
            var w = Member();
            await CreateUsdt(w);
            Assert.True(w.Reads.IndexOf(Tenant) >= 0 && w.Reads.IndexOf(Tenant) < w.Reads.IndexOf(W1));
            Assert.True(w.Reads.IndexOf(Id) < w.Reads.IndexOf(Tenant));
        }

        [Fact]
        public async Task A_tenancy_not_in_membership_signing_gets_its_own_wording()
        {
            var w = Member(TenantMaster("{\"signing\":{\"mode\":\"live\"}}"));
            var e = await Fails(CreateUsdt(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("signs every transaction itself", e.Message);
        }

        [Fact]
        public async Task Without_a_token_a_member_refusal_comes_before_any_wallet_is_claimed()
        {
            var master = TenantMaster();
            master["feeConfig"]!["invoiceFee"]!.AsObject().Remove("memberSigned");
            var w = Member(master);
            w.Wallets.Clear();
            Assert.Equal(VarnirErrorCode.Validation, (await Fails(CreateUsdt(w, newWallet: true))).Code);
            Assert.Empty(w.Claimed);
        }

        // -- the deposit minimum ----------------------------------------------------------------

        [Fact]
        public async Task An_amount_below_the_native_deposit_minimum_is_validation_before_any_wallet_is_read_or_anything_signed()
        {
            var w = OneWallet();
            // Tron Nile's testnet native minimum is 0.1 TRX (network-codes TESTNET_NATIVE_DEPOSIT_MINIMUMS).
            var e = await Fails(Create(w, amount: "0.099999"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Equal(
                "The minimum payment on Tron Nile is 0.1 TRX. Smaller deposits are not registered, so this invoice could never be paid. Nothing was signed.",
                e.Message);
            Assert.Empty(w.Sent);
            Assert.Empty(w.Claimed);
            Assert.DoesNotContain(W1, w.Reads);
        }

        [Fact]
        public async Task An_amount_exactly_at_the_deposit_minimum_is_invoiced()
        {
            var w = OneWallet();
            await Create(w, amount: "0.1");
            Assert.Equal("100000", w.Last.Amount);
        }

        [Fact]
        public async Task A_stablecoin_below_one_whole_unit_is_refused_a_token_with_no_known_value_is_not_gated()
        {
            var w = OneWallet();
            var other = string.Concat(Enumerable.Repeat("77", 20));
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.Tokens.Add(("TRX-NILE", other, "ZZZ", 6));
            var e = await Fails(Create(w, amount: "0.5", currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.StartsWith("The minimum payment on Tron Nile is 1 USDT.", e.Message);
            Assert.Empty(w.Sent);
            await Create(w, amount: "0.000001", currency: "ZZZ");
            Assert.Equal("1", w.Last.Amount);
        }
    }
}
