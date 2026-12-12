using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;
using static Varnir.Sdk.Tests.InvoiceWorld;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Invoices on the ledger: <c>CreateInvoiceAsync</c> / <c>CancelInvoiceAsync</c> / <c>RegisterInvoiceAsync</c>.
    /// Ported case for case from the Python SDK's <c>tests/test_ledger_invoices.py</c> (the case list the plan
    /// names), against <see cref="InvoiceWorld"/>: the real submit, sign and read helpers run end to end over a
    /// faithful fake ledger, gateways and scanner.
    /// </summary>
    public partial class LedgerInvoiceTests
    {
        private static readonly string Inv = string.Concat(Enumerable.Repeat("d4", 32));
        private const string Full = "Invoices - INVOICE_WALLET_FULL: this wallet already has 20 open invoices; use another wallet, or cancel one";

        private static Task<VarnirInvoice> Create(
            InvoiceWorld w, string name = "x", string amount = "1", string? chain = "niles", string? walletId = null,
            string currency = "native", bool newWallet = false, AmountTakenMode mode = AmountTakenMode.Refuse,
            long? fixedExpireAt = null, long? expiresAt = null, TimeSpan? expiresIn = null, string? reference = null,
            string? description = null, string? callbackUrl = null, string keyMethod = "standard") =>
            w.Client.CreateInvoiceAsync(new CreateInvoiceOptions
            {
                Name = name, Amount = amount, Chain = chain, WalletId = walletId, Currency = currency, NewWallet = newWallet,
                OnAmountTaken = mode, FixedExpireAt = fixedExpireAt, ExpiresAt = expiresAt, ExpiresIn = expiresIn,
                Reference = reference, Description = description, CallbackUrl = callbackUrl, KeyMethod = keyMethod,
            });

        private static async Task<VarnirException> Fails(Task<VarnirInvoice> call)
        {
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => call);
            return e;
        }

        private static string[] Amounts(InvoiceWorld w) => w.Sent.Select(t => t.Amount).ToArray();

        private static string[] Wallets(InvoiceWorld w) => w.Sent.Select(t => t.Wallet).ToArray();

        /// <summary>One wallet W1 listed and readable; returns a retry token (ms) two minutes ahead.</summary>
        private static long RetryEnv(InvoiceWorld w)
        {
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            return RealNow() + 120_000;
        }

        private static InvoiceWorld OneWallet()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            return w;
        }

        private static long DerivedExpiry(long fixedExpireAt) => fixedExpireAt - 180_000 + 30L * 86_400_000 - 3_600_000;

        // -- the happy path ---------------------------------------------------------------------

        [Fact]
        public async Task Reuses_the_accounts_wallet_and_signs_the_ledger_create()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            w.ApiResponse = "{\"id\":\"x\",\"url\":\"/pay/abc\"}";
            var before = RealNow();

            var inv = await Create(
                w, name: "Order 1042", amount: "25.5", reference: "order-1042", description: "Two coffees",
                callbackUrl: "https://shop.example/hook");

            Assert.Empty(w.Claimed);
            Assert.Single(w.Sent);
            var sent = w.Sent[0];
            Assert.Equal(new[] { "$namespace", "$contract", "$entry", "$i", "$o", "$expire" }, sent.Tx.Select(p => p.Key).ToArray());
            Assert.Equal(InvoicesId + "@1", sent.Tx["$contract"]!.GetValue<string>());
            Assert.Equal("create", sent.Tx["$entry"]!.GetValue<string>());
            var owner = sent.Tx["$i"]!["owner"]!.AsObject();
            Assert.Equal(Id, owner["$stream"]!.GetValue<string>());
            Assert.Equal(new[] { "network", "token", "amount", "expires" }, sent.Invoice.Select(p => p.Key).ToArray());
            Assert.Equal("TRX-NILE", sent.Invoice["network"]!.GetValue<string>());
            Assert.Equal("#native", sent.Invoice["token"]!.GetValue<string>());
            Assert.Equal("25500000", sent.Amount);
            var expires = sent.Invoice["expires"]!.GetValue<long>();
            Assert.InRange(expires, before + 29 * 86_400_000L + 1, before + 30 * 86_400_000L);
            Assert.Equal("{\"wallet\":{\"$stream\":\"" + W1 + "\"}}", sent.Tx["$o"]!.ToJsonString());
            Assert.Equal(new[] { Id }, sent.Envelope["$sigs"]!.AsObject().Select(p => p.Key).ToArray());
            // The signature verifies over the canonical bytes of the transaction as sent.
            Assert.True(Signing.VerifyPayload(
                sent.TxRaw, sent.Envelope["$sigs"]![Id]!.GetValue<string>(), Signing.PublicKeyForPrivateKey(Key)));

            // The display copy: only what the ledger does not hold.
            Assert.Single(w.Api);
            Assert.Equal(
                "{\"owner\":\"" + Id + "\",\"ledgerInvoiceId\":\"" + w.InvoiceId(w.Umid(1)) + "\",\"name\":\"Order 1042\","
                + "\"description\":\"Two coffees\",\"reference\":\"order-1042\",\"callbackUrl\":\"https://shop.example/hook\"}",
                w.Api[0].ToJsonString());
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Equal("https://scanner.varnir.site/pay/abc", inv.Url);
            Assert.Equal("/pay/abc", inv.Path);
            Assert.Equal("addr-a1", inv.Address);
            Assert.Equal("niles", inv.Chain);
            Assert.Equal("#native", inv.Token);
            Assert.Equal("25.5", inv.Amount);
            Assert.Equal("25500000", inv.RawAmount);
            Assert.False(inv.AmountAdjusted);
            Assert.Equal(W1, inv.WalletId);
            Assert.Equal(w.Umid(1), inv.Umid);
            Assert.True(inv.Registered);
            Assert.Equal(expires, inv.ExpiresAt);
            Assert.Equal(new[] { W1 }, inv.Wallets!.Select(x => x.Id).ToArray());
        }

        [Fact]
        public async Task A_token_is_found_by_symbol_and_scaled_at_its_decimals()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.Tokens.Add(("SEP", "1c7d", "USDT", 6));
            var inv = await Create(w, amount: "2.5", currency: "usdt");
            Assert.Equal(Usdt, w.Last.Invoice["token"]!.GetValue<string>());
            Assert.Equal("2500000", w.Last.Amount);
            Assert.Equal(Usdt, inv.Token);
        }

        [Fact]
        public async Task A_token_is_found_by_address()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            var inv = await Create(w, amount: "2.5", currency: "0x" + Usdt.ToUpperInvariant());
            Assert.Equal(Usdt, inv.Token);
            Assert.Equal("2500000", inv.RawAmount);
        }

        private const string LiveTbnbUsdt = "4ea636f3ba863577dcced852b749f618951f2cca";
        private const string LiveAmoyUsdc = "41e94eb019c0762f9bfcf9fb1e58725bfb0e7582";

        /// <summary>The testnet registry stream as the nodes served it on 2026-11-27, trimmed to three networks.</summary>
        private const string LiveRegistry =
            "{\"_id\":\"cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0\",\"tokens\":{"
            + "\"POLYGON-AMOY\":{\"" + LiveAmoyUsdc + "\":{\"addedAt\":\"2026-09-29T06:18:27.161Z\",\"addedBy\":\"0e39a69a\","
            + "\"chargeable\":true,\"decimals\":6,\"enabled\":true,\"symbol\":\"USDC\"}},"
            + "\"TBNB\":{\"" + LiveTbnbUsdt + "\":{\"addedAt\":\"2026-09-26T22:58:59.611Z\",\"addedBy\":\"9f215ed7\","
            + "\"chargeable\":true,\"decimals\":18,\"enabled\":true,\"symbol\":\"USDT\"}},"
            + "\"TRX-NILE\":{\"" + Usdt + "\":{\"addedAt\":\"2026-09-05T10:48:46.998Z\",\"addedBy\":\"7dc2c534\","
            + "\"chargeable\":true,\"decimals\":6,\"enabled\":true,\"symbol\":\"USDT\"}}}}";

        /// <summary>A world serving the live registry, with one wallet of this account (W2) on <paramref name="chain"/>.</summary>
        private static InvoiceWorld LiveWorld(string chain)
        {
            var w = new InvoiceWorld();
            w.Streams[W2] = WalletDoc(W2, "{\"network\":\"" + chain + "\"}");
            w.RawRegistry = JsonNode.Parse(LiveRegistry)!.AsObject();
            return w;
        }

        [Fact]
        public async Task The_live_registry_shape_resolves_a_tron_token_by_symbol_hex_and_base58()
        {
            var currencies = new[] { "USDT", Usdt, "0x" + Usdt.ToUpperInvariant(), "41" + Usdt, "TQ7bomqSmsETUNA38cy6knZUAbLfHQUWsL" };
            for (var i = 0; i < currencies.Length; i++)
            {
                var inv = await Create(LiveWorld("niles"), amount: $"{i + 1}", chain: "niles", walletId: W2, currency: currencies[i]);
                Assert.Equal(Usdt, inv.Token);
                Assert.Equal((i + 1) + "000000", inv.RawAmount);
            }
            var tbnb = await Create(LiveWorld("tbnb"), chain: "tbnb", walletId: W2, currency: "USDT");
            Assert.Equal(LiveTbnbUsdt, tbnb.Token);
            Assert.Equal("1000000000000000000", tbnb.RawAmount);
        }

        [Theory]
        [InlineData("0x" + LiveAmoyUsdc)]
        [InlineData(LiveAmoyUsdc)]
        public async Task An_evm_address_starting_41_is_not_stripped(string currency)
        {
            var inv = await Create(LiveWorld("polygon-amoy"), chain: "polygon-amoy", walletId: W2, currency: currency);
            Assert.Equal(LiveAmoyUsdc, inv.Token);
            Assert.Equal("1000000", inv.RawAmount);
        }

        [Theory]
        [InlineData("niles", "TQ7bomqSmsETUNA38cy6knZUAbLfHQUWsM", "not a valid Tron address")] // bad checksum
        [InlineData("niles", "ToTCnt8jV3hLHoJ8A3JREuqFo6bbvvn4sF", "not a valid Tron address")] // version 0x42
        [InlineData("tbnb", "TH94ppRvVP2PobHDUrxB3xiLMMptKCbCd8", "a Tron address is not a token on tbnb")] // 0x41 + TBNB USDT
        public async Task A_bad_or_misplaced_tron_address_is_refused_before_the_registry_is_read(string chain, string currency, string why)
        {
            var w = LiveWorld(chain);
            w.Unreadable.Add(w.Config.TokenRegistryStream);
            var bad = await Fails(Create(w, chain: chain, walletId: W2, currency: currency));
            Assert.Equal(VarnirErrorCode.Validation, bad.Code);
            Assert.Contains(why, bad.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_ambiguous_or_unknown_symbol_is_refused_before_anything_is_signed()
        {
            var w = OneWallet();
            var e = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);

            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.Tokens.Add(("TRX-NILE", "aa" + Usdt.Substring(2), "usdt", 6));
            var ambiguous = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, ambiguous.Code);
            Assert.Contains("ambiguous", ambiguous.Message);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_registry_token_with_missing_decimals_is_refused()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", null));
            var byAddress = await Fails(Create(w, currency: Usdt));
            Assert.Equal(VarnirErrorCode.Validation, byAddress.Code);
            Assert.Contains("no decimals", byAddress.Message);
            var bySymbol = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, bySymbol.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_explicit_wallet_is_read_from_the_ledger_and_must_be_the_accounts()
        {
            var w = new InvoiceWorld();
            w.Streams[W2] = WalletDoc(W2, "{\"owner\":\"" + new string('f', 64) + "\"}");
            var e = await Fails(Create(w, chain: null, walletId: W2));
            Assert.Equal(VarnirErrorCode.NotOwner, e.Code);
            Assert.Empty(w.Sent);

            w.Streams[W2] = WalletDoc(W2);
            var inv = await Create(w, chain: null, walletId: W2);
            Assert.Equal("niles", inv.Chain);
            Assert.Equal(W2, w.Last.Wallet);
        }

        [Fact]
        public async Task An_explicit_wallet_on_another_chain_than_asked_is_refused()
        {
            var w = new InvoiceWorld();
            w.Streams[W2] = WalletDoc(W2);
            var e = await Fails(Create(w, chain: "sep", walletId: W2));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task With_no_wallet_one_is_claimed_once_and_then_reused()
        {
            var w = new InvoiceWorld();
            await Create(w);
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Equal(W3, w.Last.Wallet);

            await Create(w, amount: "2");
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Equal(new[] { W3, W3 }, Wallets(w));
        }

        [Fact]
        public async Task New_wallet_always_claims()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            await Create(w, newWallet: true);
            Assert.Equal(new[] { "niles" }, w.Claimed);
        }

        // -- the same amount twice --------------------------------------------------------------

        [Fact]
        public async Task A_taken_amount_moves_to_the_next_free_one_and_says_so()
        {
            var w = OneWallet();
            w.Open(W1, "1000000", "1000001");
            var inv = await Create(w, mode: AmountTakenMode.NextFree);
            Assert.Equal("1000002", w.Last.Amount);
            Assert.Equal("1.000002", inv.Amount);
            Assert.Equal("1000002", inv.RawAmount);
            Assert.True(inv.AmountAdjusted);
        }

        [Fact]
        public async Task A_taken_amount_is_declined_by_default_and_in_refuse_mode()
        {
            var w = OneWallet();
            w.Open(W1, "1000000");
            var e = await Fails(Create(w));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Empty(w.Sent);
            var explicitRefuse = await Fails(Create(w, mode: AmountTakenMode.Refuse));
            Assert.Equal("1000001", explicitRefuse.NextFreeAmount);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_expired_entry_does_not_clash()
        {
            var w = OneWallet();
            w.OpenAt(W1, RealNow() - 1, "1000000");
            var inv = await Create(w);
            Assert.Equal("1000000", inv.RawAmount);
            Assert.False(inv.AmountAdjusted);
        }

        /// <summary>
        /// The wallet read before signing was stale: by the time of the refusal the amounts are open, and ONE node's
        /// refusal names <paramref name="named"/> as the next free amount (true or not).
        /// </summary>
        private static void NodeSaysTaken(InvoiceWorld w, string wid, string named, params string[] taken)
        {
            if (taken.Length == 0) taken = new[] { "1000000" };
            var done = false;
            w.BeforeSubmit = _ =>
            {
                if (done) return;
                done = true;
                foreach (var a in taken) w.ForeignOpen(wid, a);
                w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN " + named + ": an open invoice on this wallet already asks for 1000000");
            };
        }

        [Fact]
        public async Task A_clash_the_ledger_names_is_followed_by_local_recompute()
        {
            var w = OneWallet();
            NodeSaysTaken(w, W1, "1000001");
            var inv = await Create(w, mode: AmountTakenMode.NextFree);
            Assert.Equal(new[] { "1000000", "1000001" }, Amounts(w));
            Assert.True(inv.AmountAdjusted);
            Assert.Equal("1000001", inv.RawAmount);
        }

        [Fact]
        public async Task A_node_naming_an_inflated_amount_is_not_followed()
        {
            var w = OneWallet();
            NodeSaysTaken(w, W1, "1001000");
            var inv = await Create(w, mode: AmountTakenMode.NextFree);
            Assert.Equal("1000001", inv.RawAmount);
            Assert.Equal(new[] { "1000000", "1000001" }, Amounts(w));
        }

        [Fact]
        public async Task A_node_naming_a_wildly_inflated_amount_in_refuse_mode_gets_the_local_one_back()
        {
            var w = OneWallet();
            NodeSaysTaken(w, W1, "2000000");
            var e = await Fails(Create(w));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.DoesNotContain("2000000", e.Message);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_node_naming_a_lower_amount_is_not_followed()
        {
            var w = OneWallet();
            NodeSaysTaken(w, W1, "500", "1000000", "1000001");
            var inv = await Create(w, mode: AmountTakenMode.NextFree);
            Assert.Equal("1000002", inv.RawAmount);
            Assert.Equal(2, w.Sent.Count);
        }

        [Fact]
        public async Task A_run_beyond_the_bound_follows_nothing()
        {
            var w = OneWallet();
            NodeSaysTaken(w, W1, "1000001", Enumerable.Range(0, 52).Select(n => (1000000 + n).ToString()).ToArray());
            var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.Null(e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData(50, true)]
        [InlineData(51, false)]
        public async Task The_next_free_bound_is_fifty_above_the_asked_amount(int taken, bool ok)
        {
            // The stale-read path: the ledger refuses, the agreed re-read shows `taken` open amounts from the asked one.
            var w = OneWallet();
            w.OpenMax = 100; // the contract's own bound is 50 open entries; this wallet's limit is out of the way
            NodeSaysTaken(w, W1, "1000001", Enumerable.Range(0, taken).Select(n => (1000000 + n).ToString()).ToArray());
            if (ok)
            {
                var inv = await Create(w, mode: AmountTakenMode.NextFree);
                Assert.Equal("1000050", inv.RawAmount);
            }
            else
            {
                var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
                Assert.Null(e.NextFreeAmount);
                Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
                Assert.Single(w.Sent);
            }
        }

        [Fact]
        public async Task Before_signing_a_run_beyond_the_bound_is_refused_in_next_free_mode()
        {
            var w = OneWallet();
            w.Open(W1, Enumerable.Range(0, 51).Select(n => (1000000 + n).ToString()).ToArray());
            var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.Null(e.NextFreeAmount);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task The_refusal_kind_is_anchored_a_stray_mention_is_no_clash()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("something mentioning INVOICE_AMOUNT_TAKEN 7 in passing");
            var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
            Assert.Null(e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        // -- other refusals ---------------------------------------------------------------------

        [Fact]
        public async Task A_full_wallet_moves_to_the_next_then_claims_one()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1);
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue(Full);
            w.Refusals.Enqueue(Full);
            var inv = await Create(w);
            Assert.Equal(new[] { W1, W2, W3 }, Wallets(w));
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Equal(W3, inv.WalletId);
        }

        [Fact]
        public async Task A_full_explicit_wallet_is_an_error_not_a_new_wallet()
        {
            var w = new InvoiceWorld();
            w.Streams[W1] = WalletDoc(W1);
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x");
            var e = await Fails(Create(w, chain: null, walletId: W1));
            Assert.Contains("INVOICE_WALLET_FULL", e.Message);
            Assert.Empty(w.Claimed);
        }

        [Fact]
        public async Task A_wallet_that_cannot_take_invoices_is_skipped_without_a_request()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"retired\":true}");
            w.Streams[W2] = WalletDoc(W2, "{\"depositFeeRule\":{\"tenantId\":\"t\"}}");
            await Create(w);
            Assert.Equal(new[] { W3 }, Wallets(w));
        }

        [Fact]
        public async Task A_tenancy_member_refused_by_the_ledger_is_never_sent_to_a_gateway()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - this identity belongs to a tenancy: its invoices belong to that tenancy and carry its fees, so create them through the tenancy's gateway.");
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.StartsWith("The ledger counts this identity as a tenancy member", e.Message);
            Assert.DoesNotContain("prepare-invoice", e.Message);
            Assert.Empty(w.Api);
        }

        [Fact]
        public async Task A_refusal_for_want_of_a_live_tenancy_key_says_member_signed_invoices_are_not_allowed()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - a tenancy invoice needs a live tenancy key's signature on the shard ($i.tenant): create it through the tenancy's gateway, or, if the tenancy allows member-signed invoices, name the shard in $o.tenant");
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
            Assert.StartsWith("This identity belongs to a tenancy that does not allow member-signed invoices", e.Message);
        }

        [Fact]
        public async Task A_non_owner_key_is_not_owner()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - only the identity's own owner key may create an invoice");
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.NotOwner, e.Code);
        }

        [Fact]
        public async Task No_invoices_contract_configured_points_at_the_scanner_fallback()
        {
            var testnet = VarnirNetworks.Get();
            var contracts = testnet.Contracts.Where(p => p.Key != "invoices").ToDictionary(p => p.Key, p => p.Value);
            var stripped = new NetworkConfig(
                testnet.Name, testnet.Label, testnet.LedgerNodes, testnet.Gateways, testnet.ApiBaseUrl, testnet.Namespace,
                contracts, testnet.TokenRegistryStream, testnet.Chains);
            var w = new InvoiceWorld(stripped);
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("CreateScannerInvoiceAsync", e.Message);
        }

        [Fact]
        public async Task Bad_input_is_refused_before_any_request()
        {
            var cases = new List<Func<InvoiceWorld, Task<VarnirInvoice>>>
            {
                w => Create(w, name: ""),
                w => Create(w, chain: null),
                w => Create(w, amount: "0"),
                w => Create(w, amount: "1.0000001"),
                w => Create(w, expiresIn: TimeSpan.FromSeconds(-5)),
                w => Create(w, expiresIn: TimeSpan.FromDays(91)),
                w => Create(w, expiresIn: TimeSpan.FromSeconds(5), expiresAt: 1),
                w => Create(w, mode: (AmountTakenMode)7),
                w => Create(w, chain: "niles", walletId: W1, newWallet: true),
            };
            foreach (var build in cases)
            {
                var w = new InvoiceWorld();
                var e = await Fails(build(w));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Empty(w.Sent);
                Assert.Empty(w.Api);
                Assert.Empty(w.Reads);
                Assert.Empty(w.Claimed);
            }
        }

        [Fact]
        public async Task A_client_without_a_key_refuses_before_claiming_anything()
        {
            var w = new InvoiceWorld();
            using var reader = new VarnirClient(Id, config: w.Config, http: new System.Net.Http.HttpClient(w));
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => reader.CreateInvoiceAsync(
                new CreateInvoiceOptions { Name = "x", Amount = "1", Chain = "niles" }));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Claimed);
            var c = await Assert.ThrowsAnyAsync<VarnirException>(() => reader.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, c.Code);
        }

        [Fact]
        public async Task Expires_in_sets_the_invoices_expiry()
        {
            var w = OneWallet();
            var now = RealNow();
            var inv = await Create(w, expiresIn: TimeSpan.FromSeconds(3600));
            Assert.True(Math.Abs(inv.ExpiresAt!.Value - (now + 3_600_000)) < 5_000);
            Assert.Equal(inv.ExpiresAt, w.Last.Invoice["expires"]!.GetValue<long>());
        }

        // -- the display copy -------------------------------------------------------------------

        [Fact]
        public async Task A_refused_registration_still_returns_the_invoice_that_exists()
        {
            var w = OneWallet();
            w.ApiRefusals.Enqueue("This reference id is already in use by another invoice.");
            var inv = await Create(w, reference: "dup");
            Assert.Single(w.Sent);
            Assert.False(inv.Registered);
            Assert.Contains("already in use", inv.RegistrationError);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            // Fix the reference and register again: the ledger invoice is not created twice.
            var shown = await w.Client.RegisterInvoiceAsync(inv.Id, "x", reference: "other");
            Assert.Single(w.Sent);
            Assert.Equal(inv.Id, w.Api.Last()["ledgerInvoiceId"]!.GetValue<string>());
            Assert.NotNull(shown);
        }

        [Fact]
        public async Task Registration_waits_for_the_scanner_to_see_the_invoice()
        {
            var w = OneWallet();
            w.ApiRefusals.Enqueue("No such invoice on the ledger. If you have just created it, it may not have reached every node yet; try again.");
            w.ApiRefusals.Enqueue("The ledger could not be read just now; try again.");
            var inv = await Create(w);
            Assert.True(inv.Registered);
            Assert.Single(w.Api);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData("The invoice's wallet is not one of this identity's wallets here.")]
        [InlineData("The transaction that created that stream is not on the ledger.")]
        public async Task Registration_waits_for_a_new_wallet_and_the_creating_transaction(string lag)
        {
            var w = new InvoiceWorld();
            w.ApiRefusals.Enqueue(lag);
            w.ApiRefusals.Enqueue(lag);
            var inv = await Create(w);
            Assert.True(inv.Registered);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_wrong_id_waits_the_whole_bounded_retry_then_returns_unregistered()
        {
            var w = OneWallet();
            for (var i = 0; i < 20; i++) w.ApiRefusals.Enqueue("No such invoice on the ledger.");
            var inv = await Create(w);
            Assert.False(inv.Registered);
            Assert.Equal(11, w.ApiRefusals.Count); // 1 try + 8 retries consumed 9 of the 20 refusals
            Assert.Contains("No such invoice", inv.RegistrationError);
        }

        [Fact]
        public async Task A_200_with_a_non_json_body_is_a_varnir_error_and_never_hides_the_invoice()
        {
            var w = OneWallet();
            w.ApiRaw = "<html>oops</html>";
            var ex = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.RegisterInvoiceAsync(new string('a', 64), "x"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, ex.Code);
            var inv = await Create(w);
            Assert.False(inv.Registered);
            Assert.NotNull(inv.RegistrationError);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task A_scanner_that_cannot_be_reached_is_a_varnir_error_and_never_hides_the_invoice()
        {
            var w = OneWallet();
            w.ApiDown = true;
            var ex = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.RegisterInvoiceAsync(new string('a', 64), "x"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, ex.Code);
            var inv = await Create(w);
            Assert.False(inv.Registered);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task The_default_mode_declines_it_never_adjusts()
        {
            var w = OneWallet();
            w.Open(W1, "1000000");
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CreateInvoiceAsync(
                new CreateInvoiceOptions { Name = "x", Amount = "1", Chain = "niles" }));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Empty(w.Sent);
            Assert.Equal(AmountTakenMode.Refuse, new CreateInvoiceOptions().OnAmountTaken);
        }

        [Fact]
        public async Task A_scanner_that_answers_without_a_path_keeps_the_default_pay_path()
        {
            var w = OneWallet();
            w.ApiResponse = "{}";
            var inv = await Create(w);
            Assert.Equal("/pay/" + inv.Id, inv.Path);
        }

        // -- cancel -----------------------------------------------------------------------------

        private static JsonObject InvoiceDoc(string extra = "{}")
        {
            var doc = Doc("{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + Id + "\",\"wallet\":\"" + W1 + "\"}");
            foreach (var pair in JsonNode.Parse(extra)!.AsObject().ToList())
            {
                doc.Remove(pair.Key);
                doc[pair.Key] = pair.Value?.DeepClone();
            }
            return doc;
        }

        [Fact]
        public async Task Cancel_builds_and_signs_the_ledger_cancel()
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            var result = await w.Client.CancelInvoiceAsync(Inv);
            var tx = w.Last.Tx;
            Assert.Equal(new[] { "$namespace", "$contract", "$entry", "$i", "$o", "$expire" }, tx.Select(p => p.Key).ToArray());
            Assert.Equal("cancel", tx["$entry"]!.GetValue<string>());
            Assert.Equal(InvoicesId + "@1", tx["$contract"]!.GetValue<string>());
            Assert.Equal("{\"owner\":{\"$stream\":\"" + Id + "\"}}", tx["$i"]!.ToJsonString());
            Assert.Equal("{\"invoice\":{\"$stream\":\"" + Inv + "\"},\"wallet\":{\"$stream\":\"" + W1 + "\"}}", tx["$o"]!.ToJsonString());
            Assert.Equal(new[] { Id }, w.Last.Envelope["$sigs"]!.AsObject().Select(p => p.Key).ToArray());
            Assert.Equal(Inv, result.Id);
            Assert.Equal(w.Umid(1), result.Umid);
            Assert.Empty(w.Api);
        }

        public static IEnumerable<object?[]> CancelRefusals() => new[]
        {
            new object?[] { null, VarnirErrorCode.NotFound },
            new object?[] { "{\"kind\":\"varnir.wallet\"}", VarnirErrorCode.NotFound },
            new object?[] { "{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + new string('f', 64) + "\",\"wallet\":\"" + W1 + "\"}", VarnirErrorCode.NotOwner },
            new object?[] { "{\"kind\":\"varnir.invoice\",\"state\":\"paid\",\"creator\":\"" + Id + "\",\"wallet\":\"" + W1 + "\"}", VarnirErrorCode.AlreadySettled },
            new object?[] { "{\"kind\":\"varnir.invoice\",\"state\":\"cancelled\",\"creator\":\"" + Id + "\",\"wallet\":\"" + W1 + "\"}", VarnirErrorCode.AlreadySettled },
        };

        [Theory]
        [MemberData(nameof(CancelRefusals))]
        public async Task Cancel_refuses_before_signing(string? doc, VarnirErrorCode code)
        {
            var w = new InvoiceWorld();
            if (doc != null) w.Streams[Inv] = Doc(doc);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(code, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task Cancel_wants_a_64_hex_id()
        {
            var w = new InvoiceWorld();
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync("INV123"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Reads);
        }

        [Fact]
        public async Task Cancel_with_a_failed_read_is_a_retryable_error_never_not_found()
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            w.Unreadable.Add(Inv);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.True(e.IsRetryable);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task Cancel_of_an_invoice_the_nodes_agree_is_absent_is_not_found()
        {
            var w = new InvoiceWorld();
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NotFound, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task Cancel_after_a_transport_failure_is_done_or_unknown()
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            w.Refusals.Enqueue("Invoices - this invoice is cancelled, not open");
            w.RefusalsAfterTransportFailure = true;
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);

            // The first node did commit the cancel: the fresh read says so.
            w.Refusals.Enqueue("Invoices - this invoice is cancelled, not open");
            w.BeforeSubmit = _ => w.Streams[Inv] = InvoiceDoc("{\"state\":\"cancelled\",\"closedUmid\":\"umid-c\"}");
            var done = await w.Client.CancelInvoiceAsync(Inv);
            Assert.Equal(Inv, done.Id);
            Assert.Equal("umid-c", done.Umid);
        }

        [Fact]
        public async Task A_cancel_refused_after_a_transport_failure_on_a_paid_invoice_is_already_settled()
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            w.BeforeSubmit = _ => w.Streams[Inv] = InvoiceDoc("{\"state\":\"paid\"}");
            w.Refusals.Enqueue("Invoices - this invoice is paid, not open");
            w.RefusalsAfterTransportFailure = true;
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.AlreadySettled, e.Code);
        }

        [Fact]
        public async Task A_cancel_commits_and_frees_the_amount_on_the_faithful_ledger()
        {
            var w = OneWallet();
            var inv = await Create(w);
            await w.Client.CancelInvoiceAsync(inv.Id);
            Assert.Equal("cancelled", w.Streams[inv.Id]["state"]!.GetValue<string>());
            var again = await Create(w);
            Assert.Equal("1000000", again.RawAmount);
        }

        // -- wallets: lazy reads and the contract's own checks ----------------------------------

        [Fact]
        public async Task Wallet_state_is_read_one_wallet_at_a_time()
        {
            var w = new InvoiceWorld();
            foreach (var wid in new[] { W1, W2, W3 })
            {
                w.Wallets.Add(Wallet(wid));
                w.Streams[wid] = WalletDoc(wid);
            }
            await Create(w);
            Assert.DoesNotContain(W2, w.Reads);
            Assert.DoesNotContain(W3, w.Reads);
        }

        [Fact]
        public async Task A_present_field_counts_even_when_null_as_the_contract_reads_it()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"retired\":null}");
            // null is allowed here, as in the contract (depositFeeRule alone is !== undefined && !== null).
            w.Streams[W2] = WalletDoc(W2, "{\"depositFeeRule\":null}");
            await Create(w);
            Assert.Equal(W2, w.Last.Wallet);
        }

        [Theory]
        [InlineData("{\"role\":\"gas\"}")]
        [InlineData("{\"role\":null}")]
        [InlineData("{\"type\":\"utxo\"}")]
        [InlineData("{\"utxoBook\":{}}")]
        [InlineData("{\"signed\":1}")]
        [InlineData("{\"btc\":null}")]
        [InlineData("{\"replacedBy\":\"x\"}")]
        [InlineData("{\"mpcFrozen\":true}")]
        [InlineData("{\"mpcPurged\":true}")]
        [InlineData("{\"mpcProtocol\":\"mpc2\"}")]
        [InlineData("{\"mpcProtocol\":\"mpc2\",\"diffConfirmed\":{\"sig\":\"\"}}")]
        public async Task Other_unusable_wallets_are_skipped(string extra)
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, extra);
            w.Streams[W2] = WalletDoc(W2);
            await Create(w);
            Assert.Equal(W2, w.Last.Wallet);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData("{\"role\":\"deposit\"}")]
        [InlineData("{\"mpcProtocol\":\"mpc2\",\"mpcCanary\":{}}")]
        [InlineData("{\"mpcProtocol\":\"mpc2\",\"diffConfirmed\":{\"sig\":\"abc\"}}")]
        public async Task A_wallet_the_contract_accepts_is_used(string extra)
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1, extra);
            await Create(w);
            Assert.Equal(W1, w.Last.Wallet);
        }

        [Fact]
        public async Task A_ledger_lifecycle_refusal_on_the_reuse_path_tries_the_next_wallet()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1);
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue("Invoices - the wallet cannot take an invoice: the Advanced wallet has no canary signature or signed DiffConsensus proof yet");
            var inv = await Create(w);
            Assert.Equal(W2, inv.WalletId);
            Assert.Equal(2, w.Sent.Count);
        }

        // -- retry safety -----------------------------------------------------------------------

        [Theory]
        [InlineData(AmountTakenMode.Refuse)]
        [InlineData(AmountTakenMode.NextFree)]
        public async Task A_retry_after_a_lost_reply_returns_the_committed_invoice(AmountTakenMode mode)
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.LoseReply = 1;
            var first = await Fails(Create(w, fixedExpireAt: fixedAt, mode: mode));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, first.Code);
            Assert.Single(w.Sent);
            // The fake wallet now records the commit, as the ledger does.
            Assert.Single(w.Streams[W1]["openInvoices"]!.AsObject());

            var inv = await Create(w, fixedExpireAt: fixedAt, mode: mode);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Equal("1000000", inv.RawAmount);
            Assert.False(inv.AmountAdjusted);
            Assert.Equal(inv.Id, w.Api.Last()["ledgerInvoiceId"]!.GetValue<string>());
        }

        [Fact]
        public async Task Without_a_fixed_expiry_a_same_amount_call_is_a_clash_not_a_match()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            await Create(w);
            var e = await Fails(Create(w));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_different_invoice_at_the_amount_is_never_taken_for_the_retry()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, expiresIn: TimeSpan.FromSeconds(3600));
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal("1000001", e.NextFreeAmount);
        }

        public static IEnumerable<object[]> TransportFailureRefusals()
        {
            foreach (var message in new[]
            {
                "Invoices - INVOICE_AMOUNT_TAKEN 1000001: x", "Invoices - INVOICE_WALLET_FULL: x",
                "Invoices - the wallet cannot take an invoice: the wallet is retired",
            })
            {
                foreach (var mode in new[] { AmountTakenMode.Refuse, AmountTakenMode.NextFree }) yield return new object[] { message, mode };
            }
        }

        [Theory]
        [MemberData(nameof(TransportFailureRefusals))]
        public async Task A_refusal_after_a_transport_failure_is_an_unknown_outcome_not_a_resign(string message, AmountTakenMode mode)
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1);
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue(message);
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w, mode: mode));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_refusal_after_a_transport_failure_finds_our_own_commit()
        {
            // The earlier node committed; the next node refused the duplicate as a clash.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.BeforeSubmit = tx =>
            {
                w.ApplyCommit(tx, "umid-9");
                w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN 1000001: x");
                w.RefusalsAfterTransportFailure = true;
            };
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
            Assert.Equal(w.InvoiceId("umid-9"), inv.Id);
            Assert.False(inv.AmountAdjusted);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_node_saying_taken_while_the_agreed_read_says_free_is_not_followed()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN 1000001: x");
            var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
            Assert.Null(e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_committed_create_with_no_umid_is_an_unknown_outcome()
        {
            var w = OneWallet();
            w.NoUmid = true;
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Empty(w.Api);
        }

        // -- re-review probes P1 to P5 ----------------------------------------------------------

        [Fact]
        public async Task P1_a_retry_finds_our_invoice_at_an_adjusted_amount()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.ForeignOpen(W1, "1000000");
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            Assert.Equal("1000001", w.Last.Amount);
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
            Assert.Single(w.Sent);
            Assert.Equal("1000001", inv.RawAmount);
            Assert.True(inv.AmountAdjusted);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task P2_two_unrelated_calls_with_the_same_expiry_never_share_an_invoice()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            var at = RealNow() + 3_600_000;
            var alice = await Create(w, name: "alice", expiresAt: at);
            var e = await Fails(Create(w, name: "bob", expiresAt: at));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Equal(new[] { "alice" }, w.Api.Select(a => a["name"]!.GetValue<string>()).ToArray());
            Assert.Equal(alice.Id, w.Api[0]["ledgerInvoiceId"]!.GetValue<string>());
            // Even in next-free mode bob gets his own invoice at the next amount.
            var bob = await Create(w, name: "bob", expiresAt: at, mode: AmountTakenMode.NextFree);
            Assert.NotEqual(alice.Id, bob.Id);
            Assert.Equal("1000001", bob.RawAmount);
        }

        [Theory]
        [InlineData("{\"creator\":\"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee\"}")]
        [InlineData("{\"state\":\"paid\"}")]
        [InlineData("{\"state\":\"cancelled\"}")]
        [InlineData("{\"wallet\":\"b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2\"}")]
        [InlineData("{\"expires\":5}")]
        [InlineData("{\"network\":\"SEP\"}")]
        [InlineData("{\"token\":\"abcdef0123456789abcdef0123456789abcdef01\"}")]
        [InlineData("{\"kind\":\"varnir.wallet\"}")]
        public async Task A_matching_looking_invoice_with_other_terms_is_not_ours(string change)
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            var iid = w.InvoiceId(w.Umid(1));
            foreach (var pair in JsonNode.Parse(change)!.AsObject().ToList()) w.Streams[iid][pair.Key] = pair.Value!.DeepClone();
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task The_amount_limit_is_30_digits()
        {
            var w = OneWallet();
            await Create(w, amount: new string('9', 24)); // 30 digits raw
            var e = await Fails(Create(w, amount: "1" + new string('0', 24))); // 31 digits raw
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData("Transaction Exists")]
        [InlineData("Stream position stale")]
        [InlineData("Invoices - something else entirely")]
        public async Task P4_any_refusal_after_a_transport_failure_is_unknown_without_our_commit(string message)
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue(message);
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task P4_any_refusal_after_a_transport_failure_returns_our_commit_when_it_is_there()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.CommitThen = "Transaction Exists";
            w.CommitThenAfterTransportFailure = true;
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task P4_without_the_retry_token_there_is_no_lookup_only_unknown()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            w.CommitThen = "Transaction Exists";
            w.CommitThenAfterTransportFailure = true;
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData(AmountTakenMode.Refuse)]
        [InlineData(AmountTakenMode.NextFree)]
        public async Task P3_a_clean_clash_on_a_retry_is_checked_against_a_fresh_read(AmountTakenMode mode)
        {
            // The wallet read before signing was stale; the ledger says taken because of our own commit.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.CommitThen = "Invoices - INVOICE_AMOUNT_TAKEN 1000001: x";
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: mode);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.False(inv.AmountAdjusted);
        }

        [Fact]
        public async Task P3_a_clean_clash_on_a_retry_with_an_unreadable_wallet_is_unknown()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.BeforeSubmit = _ =>
            {
                w.Unreadable.Add(W1);
                w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN 1000001: x");
            };
            var e = await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
        }

        [Fact]
        public async Task A_retry_that_cannot_read_the_wallet_signs_nothing()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Unreadable.Add(W1);
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task P5_a_retry_is_refused_together_with_new_wallet()
        {
            var w = new InvoiceWorld();
            var e = await Fails(Create(w, newWallet: true, fixedExpireAt: RealNow() + 60_000));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
            Assert.Empty(w.Claimed);
        }

        [Fact]
        public async Task P5_a_retry_whose_first_wallet_is_now_full_still_finds_its_invoice()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Wallets.Add(Wallet(W2));
            w.Streams[W2] = WalletDoc(W2);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            var far = RealNow() + 3_600_000;
            for (var n = 0; n < 19; n++)
            {
                w.Index(W1)["niles:#native:" + n] = new JsonObject { ["invoiceId"] = "i" + n, ["expires"] = far };
            }
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x"); // a create at W1 would now be refused clean
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task P5_a_retry_finds_the_invoice_on_a_later_wallet()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Wallets.Add(Wallet(W2));
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x");
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(new[] { W1, W2 }, Wallets(w));
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(2, w.Sent.Count);
            Assert.Equal(W2, inv.WalletId);
        }

        // -- final-check scenarios (one simple rule: scan all open entries) -----------------------

        [Fact]
        public async Task R1_a_neighbour_freed_before_the_retry_does_not_hide_our_invoice()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.ForeignOpen(W1, "1000000");
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            // The foreign invoice below ours is cancelled/paid/expired: 1000000 is free again.
            w.Index(W1).Remove(IndexKey("1000000"));
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Equal("1000001", inv.RawAmount);
            Assert.True(inv.AmountAdjusted);
        }

        [Fact]
        public async Task R1_our_invoice_is_found_whatever_amount_it_was_signed_at()
        {
            // The asked amount is free, our invoice sits far above it: the scan does not walk from the asked amount.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            foreach (var a in new[] { "1000000", "1000001", "1000002" }) w.ForeignOpen(W1, a);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            Assert.Equal("1000003", w.Last.Amount);
            foreach (var gone in new[] { "1000000", "1000001", "1000002" }) w.Index(W1).Remove(IndexKey(gone));
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
            Assert.Single(w.Sent);
            Assert.Equal("1000003", inv.RawAmount);
        }

        [Fact]
        public async Task R2_a_retry_never_claims_a_wallet_and_the_first_call_names_the_one_it_claimed()
        {
            var w = new InvoiceWorld();
            w.ListLag = true;
            w.LoseReply = 1;
            var first = await Fails(Create(w)); // no token: may claim
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Equal(W3, first.WalletId);

            var fixedAt = RealNow() + 120_000;
            var retry = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.Validation, retry.Code); // not retryable: an automated retry would loop
            Assert.Contains("WalletId", retry.Message);
            Assert.Equal(new[] { "niles" }, w.Claimed); // a retry claims nothing
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task R2_a_retry_with_the_wallet_id_reads_that_wallet_even_when_the_index_lags()
        {
            var w = new InvoiceWorld();
            w.ListLag = true;
            w.Streams[W3] = WalletDoc(W3);
            var fixedAt = RealNow() + 120_000;
            w.LoseReply = 1;
            await Fails(Create(w, chain: null, walletId: W3, fixedExpireAt: fixedAt));
            var inv = await Create(w, chain: null, walletId: W3, fixedExpireAt: fixedAt);
            Assert.Single(w.Sent);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
        }

        [Fact]
        public async Task R2_with_the_token_and_every_wallet_full_nothing_is_claimed()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            var far = RealNow() + 3_600_000;
            for (var n = 0; n < 20; n++)
            {
                w.Index(W1)["niles:#native:" + n] = new JsonObject { ["invoiceId"] = "i" + n, ["expires"] = far };
                w.Streams["i" + n] = Doc("{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + new string('e', 64) + "\"}");
            }
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Empty(w.Claimed);
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
        }

        [Fact]
        public async Task R3_an_explicit_expiry_and_the_retry_token_are_refused_together()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            var now = RealNow();
            var e = await Fails(Create(w, expiresAt: now + 3_600_000, fixedExpireAt: now + 60_000));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task R3_a_retry_token_too_far_ahead_is_refused()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            var e = await Fails(Create(w, fixedExpireAt: RealNow() + 31 * 60_000));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_token_at_most_30_minutes_ahead_is_accepted()
        {
            var w = new InvoiceWorld();
            RetryEnv(w);
            var now = RealNow();
            w.SetClock(now);
            var inv = await Create(w, fixedExpireAt: now + 30 * 60_000);
            Assert.Equal(now + 30 * 60_000 - 180_000 + Invoices_DefaultTtl, inv.ExpiresAt);
        }

        private const long Invoices_DefaultTtl = 30L * 86_400_000 - 3_600_000;

        [Fact]
        public async Task M3_a_miss_just_after_the_token_is_unknown_and_names_the_time_to_wait()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.SetClock(fixedAt + 5_000);
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Empty(w.Sent);
            Assert.Contains((fixedAt + 25 * 60_000 + 60_000).ToString(), e.Message);
        }

        [Theory]
        [InlineData(25 * 60_000 + 59_999, VarnirErrorCode.OutcomeUnknown)]
        [InlineData(25 * 60_000 + 60_000, VarnirErrorCode.NotFound)]
        public async Task M3_a_miss_is_definite_only_25_minutes_and_a_skew_margin_after_the_token(long afterMs, VarnirErrorCode code)
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.SetClock(fixedAt + afterMs);
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(code, e.Code);
            Assert.Empty(w.Sent);
            if (code == VarnirErrorCode.OutcomeUnknown)
            {
                Assert.Contains("check ListInvoices", e.Message);
                Assert.DoesNotContain("miss definite", e.Message);
            }
            if (code == VarnirErrorCode.NotFound)
            {
                Assert.Contains("No OPEN invoice", e.Message);
                Assert.DoesNotContain("new FixedExpireAt is safe", e.Message);
                Assert.DoesNotContain("Nothing was committed", e.Message);
            }
        }

        [Fact]
        public async Task M3_a_token_in_the_past_returns_the_invoice_a_late_commit_made()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            // The timed-out node committed late; the token (the transaction's $expire) has passed.
            w.SetClock(fixedAt + 5_000);
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task H1_two_different_requests_sharing_a_token_are_not_taken_for_each_other()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            var alice = await Create(w, name: "alice", reference: "a", fixedExpireAt: fixedAt);
            foreach (var mode in new[] { AmountTakenMode.Refuse, AmountTakenMode.NextFree })
            {
                var e = await Fails(Create(w, name: "bob", amount: "2", reference: "b", fixedExpireAt: fixedAt, mode: mode));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Contains("unique per logical request", e.Message);
            }
            Assert.Single(w.Sent);
            Assert.Equal(new[] { "alice" }, w.Api.Select(a => a["name"]!.GetValue<string>()).ToArray());
            Assert.Equal(alice.Id, w.Api[0]["ledgerInvoiceId"]!.GetValue<string>());
        }

        [Fact]
        public async Task H1_a_lower_asked_amount_is_another_request_in_refuse_mode_too()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, name: "alice", amount: "2", fixedExpireAt: fixedAt);
            var e = await Fails(Create(w, name: "bob", amount: "1", fixedExpireAt: fixedAt, mode: AmountTakenMode.Refuse));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task M1_a_timeout_without_a_token_does_not_advise_a_retry_that_cannot_match()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - something");
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Contains("ListInvoicesAsync", e.Message);
            Assert.DoesNotContain("same FixedExpireAt", e.Message);
        }

        [Fact]
        public async Task M1_a_timeout_with_a_token_advises_the_same_token()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue("Invoices - something");
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Contains("same FixedExpireAt", e.Message);
        }

        [Fact]
        public async Task R3_two_orders_with_equal_amounts_and_expiry_are_two_calls_without_a_shared_token()
        {
            // alice and bob at the same absolute time: bob is a clash, never alice's invoice.
            var w = new InvoiceWorld();
            RetryEnv(w);
            var at = RealNow() + 3_600_000;
            await Create(w, name: "alice", expiresAt: at, reference: "a");
            await Fails(Create(w, name: "bob", expiresAt: at, reference: "b"));
            Assert.Equal(new[] { "alice" }, w.Api.Select(a => a["name"]!.GetValue<string>()).ToArray());
        }

        [Fact]
        public async Task R4_an_unreadable_invoice_stream_is_an_unknown_outcome_not_not_ours()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            w.Unreadable.Add(w.InvoiceId(w.Umid(1)));
            var e = await Fails(Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task R5_in_refuse_mode_a_taken_amount_that_is_ours_is_returned_not_refused()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            var inv = await Create(w, fixedExpireAt: fixedAt, mode: AmountTakenMode.Refuse);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData("paid")]
        [InlineData("cancelled")]
        [InlineData("expired")]
        public async Task A_retry_after_our_invoice_was_settled_is_already_settled_with_its_id(string state)
        {
            // The same token rebuilds the identical create, which the ledger refuses as Transaction Exists: never a
            // second invoice.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            await Create(w, fixedExpireAt: fixedAt);
            var first = w.InvoiceId(w.Umid(1));
            w.Streams[first]["state"] = state;
            w.Index(W1).Remove(IndexKey("1000000"));
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.AlreadySettled, e.Code);
            Assert.Equal(first, e.InvoiceId);
            Assert.Contains("new FixedExpireAt", e.Message);
            Assert.Equal(2, w.Sent.Count); // the rebuilt create was sent and refused as Transaction Exists
            Assert.Single(w.Committed);
        }

        // -- security review: the token-reuse check must not hide our invoice or claim "nothing signed" --

        [Fact]
        public async Task A_mismatching_entry_earlier_in_the_scan_does_not_hide_our_own_invoice()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.LoseReply = 1;
            await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
            var ours = w.Streams[w.InvoiceId(w.Umid(1))];
            // Another request that reused the token, at a LOWER amount: sorts BEFORE ours in the scan.
            w.OtherRequestEntry(W1, "1000000", ours["expires"]!.GetValue<long>());
            Assert.True(string.CompareOrdinal(IndexKey("1000000"), IndexKey("2000000")) < 0);
            var inv = await Create(w, amount: "2", fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task A_mismatch_on_the_first_wallet_does_not_hide_our_invoice_on_the_next()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Wallets.Add(Wallet(W2));
            w.Streams[W2] = WalletDoc(W2);
            w.Refusals.Enqueue("Invoices - INVOICE_WALLET_FULL: x");
            w.LoseReply = 1;
            await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt));
            var ours = w.Streams[w.InvoiceId(w.Umid(1))];
            w.OtherRequestEntry(W1, "1000000", ours["expires"]!.GetValue<long>());
            var inv = await Create(w, amount: "2", fixedExpireAt: fixedAt);
            Assert.Equal(W2, inv.WalletId);
            Assert.Equal(2, w.Sent.Count);
        }

        [Fact]
        public async Task Token_reuse_is_reported_only_when_nothing_acceptable_was_found_before_signing()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.OtherRequestEntry(W1, "1000000", DerivedExpiry(fixedAt));
            var e = await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt, mode: AmountTakenMode.Refuse));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
            Assert.Contains("Nothing was signed", e.Message);
        }

        [Fact]
        public async Task After_a_submit_a_mismatching_entry_is_not_ours_and_the_outcome_is_unknown_never_nothing_signed()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue("Invoices - something else entirely");
            w.RefusalsAfterTransportFailure = true;
            // The conflicting entry appears only after the first (pre-sign) read.
            w.BeforeSubmit = _ => w.OtherRequestEntry(W1, "3000000", DerivedExpiry(fixedAt));
            var e = await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.DoesNotContain("already used by another", e.Message);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task An_unreadable_invoice_after_a_submit_does_not_say_nothing_was_signed()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Refusals.Enqueue("Invoices - something else entirely");
            w.RefusalsAfterTransportFailure = true;
            w.BeforeSubmit = _ =>
            {
                var iid = w.OtherRequestEntry(W1, "3000000", DerivedExpiry(fixedAt));
                w.Unreadable.Add(iid);
            };
            var e = await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.DoesNotContain("Nothing was signed.", e.Message);
            Assert.Contains("Do not create it again", e.Message);
        }

        [Theory]
        [InlineData(-1, false)]
        [InlineData(0, true)]
        [InlineData(1, true)]
        [InlineData(5, true)]
        public async Task The_next_free_hit_boundary_is_asked_and_above(int delta, bool accepted)
        {
            // In next-free mode a hit at asked-1 is another request; asked and anything above may be ours.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            const long asked = 2_000_000;
            var iid = w.OtherRequestEntry(W1, (asked + delta).ToString(), DerivedExpiry(fixedAt));
            if (accepted)
            {
                var inv = await Create(w, amount: "2", fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree);
                Assert.Equal(iid, inv.Id);
                Assert.Empty(w.Sent);
            }
            else
            {
                var e = await Fails(Create(w, amount: "2", fixedExpireAt: fixedAt, mode: AmountTakenMode.NextFree));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Empty(w.Sent);
            }
        }

        // -- the pay-to address comes from the agreed ledger state, never from the gateway -------

        [Fact]
        public async Task A_listed_wallet_whose_address_differs_from_the_ledgers_is_skipped()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(new VarnirWallet(W1, "GATEWAY-LIE", "niles", "TRX", "standard"));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"address\":\"LEDGER-ADDR\"}");
            w.Streams[W2] = WalletDoc(W2);
            var inv = await Create(w);
            Assert.Equal(W2, inv.WalletId);
            Assert.Equal("addr-b2", inv.Address);
            Assert.Equal("addr-b2", inv.Wallets![0].Address);
            Assert.Equal(new[] { W2 }, Wallets(w));
        }

        [Fact]
        public async Task The_returned_address_is_the_ledgers()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(new VarnirWallet(W1, "LEDGER-ADDR", "niles", "TRX", "standard"));
            w.Streams[W1] = WalletDoc(W1, "{\"address\":\"LEDGER-ADDR\"}");
            var inv = await Create(w);
            Assert.Equal("LEDGER-ADDR", inv.Address);
            Assert.Equal("LEDGER-ADDR", inv.Wallets![0].Address);
        }

        [Fact]
        public async Task A_listed_wallet_the_nodes_agree_does_not_exist_is_unusable_not_an_outage()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1)); // listed, but no such stream on the ledger
            var inv = await Create(w);
            Assert.Equal(W3, inv.WalletId);
            Assert.Equal(new[] { "niles" }, w.Claimed);
        }

        [Fact]
        public async Task A_claim_answer_naming_another_address_than_the_ledger_is_refused()
        {
            var w = new InvoiceWorld();
            w.ClaimAddress = "GATEWAY-LIE";
            w.LedgerAddressOfClaim = "LEDGER-NEW";
            var e = await Fails(Create(w));
            Assert.Empty(w.Sent);
            Assert.Equal(W3, e.WalletId);
        }

        [Fact]
        public async Task The_claimed_wallets_address_is_the_ledgers_when_they_agree()
        {
            var w = new InvoiceWorld();
            w.ClaimAddress = "LEDGER-NEW";
            w.LedgerAddressOfClaim = "LEDGER-NEW";
            var inv = await Create(w);
            Assert.Equal("LEDGER-NEW", inv.Address);
        }

        [Fact]
        public async Task M1_a_claimed_wallet_a_node_has_not_applied_yet_is_read_again()
        {
            var w = new InvoiceWorld();
            w.LagOwner[W3] = 3; // three reads show no owner (within the five-read backoff)
            var inv = await Create(w, newWallet: true);
            Assert.Equal(W3, inv.WalletId);
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Single(w.Sent);
        }

        [Fact]
        public async Task M1_a_claimed_wallet_that_stays_invisible_is_retryable_by_wallet_id_never_claimed_again()
        {
            var w = new InvoiceWorld();
            w.LagOwner[W3] = 99;
            var e = await Fails(Create(w, newWallet: true));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Equal(W3, e.WalletId);
            Assert.True(e.IsRetryable);
            Assert.Empty(w.Sent);
            Assert.Equal(new[] { "niles" }, w.Claimed);
            w.LagOwner.Clear();
            var inv = await Create(w, chain: null, walletId: W3);
            Assert.Equal(W3, inv.WalletId);
            Assert.Equal(new[] { "niles" }, w.Claimed);
        }

        [Fact]
        public async Task The_claimed_wallet_is_read_with_the_documented_backoff()
        {
            var w = new InvoiceWorld();
            var client = new VarnirClient(Id, config: w.Config, privateKey: Key, http: new System.Net.Http.HttpClient(w));
            Assert.Equal(
                new[] { 250, 500, 1000, 2000, 4000 },
                client.ClaimedWalletReadDelays.Select(d => (int)d.TotalMilliseconds).ToArray());
            Assert.Equal(8, client.InvoiceRegisterRetries);
            Assert.Equal(1500, (int)client.InvoiceRegisterRetryDelay.TotalMilliseconds);
            await Task.CompletedTask;
        }

        [Fact]
        public async Task The_wallet_id_path_refuses_an_empty_address()
        {
            var w = new InvoiceWorld();
            w.Streams[W2] = WalletDoc(W2, "{\"address\":\"\"}");
            var e = await Fails(Create(w, chain: null, walletId: W2));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_retry_found_invoice_carries_the_ledgers_address()
        {
            var w = new InvoiceWorld();
            var fixedAt = RealNow() + 120_000;
            w.Wallets.Add(new VarnirWallet(W1, "LEDGER-ADDR", "niles", "TRX", "standard"));
            w.Streams[W1] = WalletDoc(W1, "{\"address\":\"LEDGER-ADDR\"}");
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal("LEDGER-ADDR", inv.Address);
            Assert.Single(w.Sent);
        }

        [Theory]
        [InlineData("{\"owner\":\"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff\"}")]
        [InlineData("{\"network\":\"sep\"}")]
        [InlineData("{\"network\":\"nowhere\"}")]
        [InlineData("{\"address\":null}")]
        [InlineData("{\"address\":\"\"}")]
        [InlineData("{\"owner\":null}")]
        public async Task A_listed_wallet_the_ledger_does_not_bind_is_never_signed_for(string change)
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, change);
            w.Streams[W2] = WalletDoc(W2);
            var inv = await Create(w);
            Assert.Equal(W2, inv.WalletId);
            Assert.Equal(new[] { W2 }, Wallets(w));
        }

        [Fact]
        public async Task An_unreadable_listed_wallet_is_never_signed_for_nor_replaced_by_a_claim()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Unreadable.Add(W1);
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.Sent);
            Assert.Empty(w.Claimed);
        }

        [Fact]
        public async Task A_claimed_wallet_the_ledger_does_not_show_as_ours_is_refused_and_named()
        {
            var w = new InvoiceWorld();
            w.AssignedOwner = new string('f', 64);
            var e = await Fails(Create(w));
            Assert.Empty(w.Sent);
            Assert.Equal(W3, e.WalletId);
        }

        // -- NextFreeAmount is only ever set where the SDK computed it --------------------------

        [Fact]
        public void Errors_built_from_node_text_never_carry_a_next_free_amount()
        {
            const string text = "Invoices - INVOICE_AMOUNT_TAKEN 1000001: an open invoice";
            foreach (var code in new[]
            {
                VarnirErrorCode.ContractRejected, VarnirErrorCode.OutcomeUnknown, VarnirErrorCode.NotOwner,
                VarnirErrorCode.TenantNeedsGateway,
            })
            {
                Assert.Null(new VarnirException(code, text).NextFreeAmount);
            }
            Assert.Null(new LedgerRejectionException(text, default).NextFreeAmount);
            Assert.Null(new LedgerRejectionException(text, default, true).NextFreeAmount);
            Assert.Null(new VarnirException(VarnirErrorCode.ContractRejected, text).WalletId);
        }

        [Fact]
        public async Task The_unknown_outcome_and_tenancy_wrappers_carry_none()
        {
            var w = OneWallet();
            w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN 1000001: x");
            w.RefusalsAfterTransportFailure = true;
            var e = await Fails(Create(w, mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Contains("1000001", e.Message);
            Assert.Null(e.NextFreeAmount);

            w.Refusals.Enqueue("Invoices - this identity belongs to a tenancy ... INVOICE_AMOUNT_TAKEN 7");
            w.RefusalsAfterTransportFailure = false;
            var e2 = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.ContractRejected, e2.Code);
            Assert.Null(e2.NextFreeAmount);
        }

        [Fact]
        public async Task Only_the_refuse_mode_clash_carries_the_locally_computed_amount()
        {
            var w = OneWallet();
            w.Open(W1, "1000000");
            var e = await Fails(Create(w));
            Assert.Equal("1000001", e.NextFreeAmount);
            Assert.Equal(VarnirErrorCode.ContractRejected, e.Code);
        }

        [Fact]
        public async Task A_next_free_amount_past_30_digits_is_refused_locally_before_signing()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            var top = new string('9', 30);
            w.Streams[W1] = WalletDoc(W1);
            w.Index(W1)[IndexKey(top)] = new JsonObject { ["invoiceId"] = "i", ["expires"] = RealNow() + 3_600_000 };
            foreach (var mode in new[] { AmountTakenMode.Refuse, AmountTakenMode.NextFree })
            {
                var e = await Fails(Create(w, amount: new string('9', 24) + ".999999", mode: mode));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Null(e.NextFreeAmount);
                Assert.Empty(w.Sent);
            }
        }

        [Fact]
        public async Task A_next_free_amount_past_30_digits_after_a_clash_is_refused_too()
        {
            var w = OneWallet();
            var top = new string('9', 30);
            w.BeforeSubmit = _ =>
            {
                w.Index(W1)[IndexKey(top)] = new JsonObject { ["invoiceId"] = "i", ["expires"] = RealNow() + 3_600_000 };
                w.Refusals.Enqueue("Invoices - INVOICE_AMOUNT_TAKEN 1: x");
            };
            // Asked at the very top, free; the ledger (stale read) says taken; the agreed re-read shows 10^30 free.
            var e = await Fails(Create(w, amount: new string('9', 24) + ".999999", mode: AmountTakenMode.NextFree));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Null(e.NextFreeAmount);
            Assert.Single(w.Sent);
        }

        // -- failed read versus agreed absence --------------------------------------------------

        [Fact]
        public async Task A_past_token_with_wallet_id_and_an_unreadable_wallet_is_unknown_never_not_found()
        {
            var w = new InvoiceWorld();
            var fixedAt = RealNow() + 120_000;
            w.Streams[W1] = WalletDoc(W1);
            w.Unreadable.Add(W1);
            w.SetClock(fixedAt + 30 * 60_000);
            var e = await Fails(Create(w, chain: null, walletId: W1, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task Without_a_token_an_unreadable_named_wallet_is_a_retryable_read_error()
        {
            var w = new InvoiceWorld();
            w.Streams[W1] = WalletDoc(W1);
            w.Unreadable.Add(W1);
            var e = await Fails(Create(w, chain: null, walletId: W1));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.True(e.IsRetryable);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task An_agreed_absence_of_the_named_wallet_is_not_found()
        {
            var w = new InvoiceWorld();
            var e = await Fails(Create(w, chain: null, walletId: W2));
            Assert.Equal(VarnirErrorCode.NotFound, e.Code);
        }

        [Fact]
        public async Task An_unreadable_listed_wallet_never_triggers_a_claim()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"retired\":true}"); // read and unusable
            w.Streams[W2] = WalletDoc(W2);
            w.Unreadable.Add(W2); // a transient outage
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.Claimed);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_claim_happens_only_when_every_listed_wallet_was_read_and_found_unusable()
        {
            var w = new InvoiceWorld();
            w.Wallets.Add(Wallet(W1));
            w.Wallets.Add(Wallet(W2));
            w.Streams[W1] = WalletDoc(W1, "{\"retired\":true}");
            w.Streams[W2] = WalletDoc(W2, "{\"mpcFrozen\":true}");
            var inv = await Create(w);
            Assert.Equal(new[] { "niles" }, w.Claimed);
            Assert.Equal(W3, inv.WalletId);
        }

        [Fact]
        public async Task A_retry_over_a_listed_wallet_the_nodes_say_is_absent_is_unknown_never_signed_past()
        {
            var w = new InvoiceWorld();
            var fixedAt = RealNow() + 120_000;
            w.Wallets.Add(Wallet(W1)); // listed, absent on the ledger
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Empty(w.Claimed);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_resyncing_node_that_says_the_first_wallet_is_absent_does_not_make_a_second_invoice()
        {
            // The first call's invoice is on W1 (reply lost). With quorum 1 one resyncing node may say W1 does not
            // exist; the retry must not go on and sign on W2.
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            w.Wallets.Add(Wallet(W2));
            w.Streams[W2] = WalletDoc(W2);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt));
            var held = w.Streams[W1];
            w.Streams.Remove(W1); // the answering node has not got W1
            var e = await Fails(Create(w, fixedExpireAt: fixedAt));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.Single(w.Sent);
            w.Streams[W1] = held;
            var inv = await Create(w, fixedExpireAt: fixedAt);
            Assert.Equal(w.InvoiceId(w.Umid(1)), inv.Id);
            Assert.Single(w.Sent);
        }

        // -- the token registry is read from the nodes, not a gateway -----------------------------

        [Fact]
        public async Task A_lying_gateway_cannot_change_the_tokens_address_or_decimals()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.GatewayTokens = new List<(string, string, string, int?)>
            {
                ("TRX-NILE", "bb" + Usdt.Substring(2), "USDT", 18),
            };
            var bySymbol = await Create(w, amount: "2.5", currency: "USDT");
            Assert.Equal(Usdt, bySymbol.Token);
            Assert.Equal("2500000", bySymbol.RawAmount);
            var byAddress = await Create(w, amount: "3", currency: Usdt);
            Assert.Equal("3000000", byAddress.RawAmount);
            // The gateway's own token is not in the nodes' registry.
            var e = await Fails(Create(w, amount: "1", currency: "bb" + Usdt.Substring(2)));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Equal(2, w.Sent.Count);
        }

        [Fact]
        public async Task An_unreadable_token_registry_is_a_retryable_error_and_signs_nothing()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.Unreadable.Add(w.Config.TokenRegistryStream);
            var e = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.True(e.IsRetryable);
            Assert.Empty(w.Sent);
            Assert.Empty(w.GatewayStreamReads);
        }

        [Fact]
        public async Task A_disabled_token_is_refused()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.DisabledTokens.Add(Usdt);
            var byAddress = await Fails(Create(w, currency: Usdt));
            Assert.Equal(VarnirErrorCode.Validation, byAddress.Code);
            var bySymbol = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, bySymbol.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_symbol_with_two_matches_is_ambiguous_even_when_one_has_no_decimals()
        {
            var w = OneWallet();
            w.Tokens.Add(("TRX-NILE", Usdt, "USDT", 6));
            w.Tokens.Add(("TRX-NILE", "aa" + Usdt.Substring(2), "USDT", null));
            var e = await Fails(Create(w, currency: "USDT"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("ambiguous", e.Message);
            Assert.Empty(w.Sent);
        }

        // -- no token: every node failing is an unknown outcome, not a blind retry -----------------

        [Theory]
        [InlineData(AmountTakenMode.Refuse)]
        [InlineData(AmountTakenMode.NextFree)]
        public async Task Without_a_token_every_node_failing_on_the_submit_is_an_unknown_outcome(AmountTakenMode mode)
        {
            var w = OneWallet();
            w.LoseReply = 1;
            var e = await Fails(Create(w, mode: mode));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.False(e.IsRetryable);
            Assert.Contains("ListInvoicesAsync", e.Message);
            Assert.DoesNotContain("same FixedExpireAt", e.Message);
            Assert.Single(w.Sent);
        }

        // -- a past token with a short ExpiresIn is still lookup only -----------------------------

        [Fact]
        public async Task A_past_token_with_a_short_expires_in_runs_the_lookup_instead_of_failing_validation()
        {
            var w = new InvoiceWorld();
            var fixedAt = RetryEnv(w);
            var short_ = TimeSpan.FromMinutes(5);
            w.LoseReply = 1;
            await Fails(Create(w, fixedExpireAt: fixedAt, expiresIn: short_));
            // The first invoice's own expiry has passed too, by now: the call must still look, not fail the expiry check.
            w.SetClock(fixedAt + 25 * 60_000 + 60_000);
            var e = await Fails(Create(w, fixedExpireAt: fixedAt, expiresIn: short_));
            Assert.Equal(VarnirErrorCode.NotFound, e.Code);
            Assert.Single(w.Sent);
        }

        // -- reads: quorum, gateway fallback, configuration -------------------------------------

        private static NetworkConfig OtherContract(NetworkConfig? basis = null, IReadOnlyList<string>? nodes = null) =>
            (basis ?? VarnirNetworks.Get()).With(
                ledgerNodes: nodes, contracts: new Dictionary<string, string> { ["invoices"] = new string('7', 64) });

        [Fact]
        public async Task The_testnet_contract_keeps_the_clients_quorum_and_never_uses_the_gateway()
        {
            var w = new InvoiceWorld(nodeReadGatewayFallback: true);
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            await Create(w);
            Assert.NotEmpty(w.ReadNodes);
            Assert.All(w.ReadNodes, n => Assert.Equal(0, n)); // quorum 1: one node, the first
            Assert.Empty(w.GatewayStreamReads);
        }

        [Fact]
        public async Task The_gateway_fallback_is_never_used_for_these_reads_even_when_the_client_has_it_on()
        {
            var w = new InvoiceWorld(nodeReadGatewayFallback: true);
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            w.Unreadable.Add(W1);
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.GatewayStreamReads);
            var c = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(W1));
            Assert.Empty(w.GatewayStreamReads);
            Assert.Equal(VarnirErrorCode.NodeUnreachable, c.Code);
        }

        [Fact]
        public async Task Any_other_invoices_contract_needs_two_agreeing_nodes_whatever_the_setting()
        {
            var w = new InvoiceWorld(OtherContract());
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            await Create(w);
            Assert.True(w.ReadNodes.Distinct().Count() >= 2, "every node is asked at once and two must agree");
            Assert.Empty(w.GatewayStreamReads);
        }

        [Fact]
        public async Task Single_node_invoice_reads_are_an_explicit_opt_in_for_another_contract()
        {
            var w = new InvoiceWorld(OtherContract(), allowSingleNodeInvoiceReads: true);
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            await Create(w);
            Assert.All(w.ReadNodes, n => Assert.Equal(0, n));
        }

        [Fact]
        public async Task A_higher_client_quorum_is_kept_outside_the_testnet()
        {
            var w = new InvoiceWorld(OtherContract(), nodeReadQuorum: 3);
            w.Wallets.Add(Wallet(W1));
            w.Streams[W1] = WalletDoc(W1);
            await Create(w);
            Assert.True(w.ReadNodes.Distinct().Count() >= 3);
        }

        [Fact]
        public async Task Fewer_configured_nodes_than_the_quorum_is_a_validation_up_front()
        {
            var w = new InvoiceWorld(OtherContract(nodes: new[] { "https://node1-testnet.varnir.site" }));
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("at least 2", e.Message);
            Assert.Empty(w.Reads);
            Assert.Empty(w.Sent);
            Assert.Empty(w.Claimed);
            var c = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, c.Code);

            // The testnet contract with one node is fine (quorum 1), and so is the opt-in.
            var ok = new InvoiceWorld(VarnirNetworks.Get().With(ledgerNodes: new[] { "https://node1-testnet.varnir.site" }));
            ok.Wallets.Add(Wallet(W1));
            ok.Streams[W1] = WalletDoc(W1);
            await Create(ok);
            var optIn = new InvoiceWorld(OtherContract(nodes: new[] { "https://node1-testnet.varnir.site" }), allowSingleNodeInvoiceReads: true);
            optIn.Wallets.Add(Wallet(W1));
            optIn.Streams[W1] = WalletDoc(W1);
            await Create(optIn);
        }

        [Fact]
        public async Task No_ledger_nodes_is_a_validation_before_anything_else()
        {
            var testnet = VarnirNetworks.Get();
            var w = new InvoiceWorld(testnet.With(ledgerNodes: new string[0]));
            var e = await Fails(Create(w));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Contains("LedgerNodes", e.Message);
            var c = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.CancelInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.Validation, c.Code);
            Assert.Empty(w.Claimed);
        }

        [Fact]
        public void The_testnet_config_names_the_invoices_contract()
        {
            Assert.Equal(InvoicesId, VarnirNetworks.Get().Contract("invoices"));
            Assert.Equal(InvoicesId, Varnir.Sdk.Invoices.TestnetContractId);
        }

        // -- the clash flow end to end ----------------------------------------------------------

        [Fact]
        public async Task The_ledger_itself_refuses_a_taken_amount_and_a_full_wallet_so_the_fake_is_faithful()
        {
            var w = OneWallet();
            await Create(w);
            var again = await Fails(Create(w));
            Assert.Equal("1000001", again.NextFreeAmount);
            // 20 open invoices fill a wallet: the 21st is refused WALLET_FULL by the ledger and the SDK claims another.
            for (var n = 1; n < 20; n++) await Create(w, amount: (1 + n).ToString());
            Assert.Equal(20, w.Streams[W1]["openInvoices"]!.AsObject().Count);
            var onNext = await Create(w, amount: "50");
            Assert.Equal(W3, onNext.WalletId);
        }
    }
}
