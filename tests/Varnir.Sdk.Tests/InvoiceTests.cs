using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <c>CreateScannerInvoiceAsync(NewInvoiceWallets, ...)</c>: an invoice on
    /// brand-new wallets of its own, mirroring the TypeScript reference's
    /// <c>createInvoice({newWallets})</c>.
    /// </summary>
    public class InvoiceTests
    {
        private const string Identity = "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";

        private const string TestKey =
            "0xe01fea8a48e2854fdd0255c12b1d704967d9401f11c3f4980006ced8977574dc";

        private const string Committed =
            @"{""$umid"":""u1"",""$summary"":{""total"":3,""vote"":3,""commit"":1},""$streams"":{""new"":[]}}";

        /// <summary>A wallet per pool claim, a committed AssignOwner, and the invoice.</summary>
        private static FakeHttp Http() => new FakeHttp(Answer);

        private static (HttpStatusCode, string) Answer(System.Net.Http.HttpRequestMessage request)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/pregen-pool/claim/sep/"))
            {
                return (HttpStatusCode.OK,
                    @"{""id"":""WSEP"",""address"":""0x52908400098527886E0F7030069857D2E4169EE7"",""key_method"":""standard""}");
            }
            if (url.Contains("/pregen-pool/claim/niles/"))
            {
                return (HttpStatusCode.OK,
                    @"{""id"":""WNILE"",""address"":""TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH"",""key_method"":""standard""}");
            }
            if (url.Contains("/api/invoices")) return (HttpStatusCode.OK, @"{""id"":""INV1"",""url"":""/pay/INV1""}");
            return (HttpStatusCode.OK, Committed);
        }

        [Fact]
        public async Task New_wallets_get_one_wallet_per_distinct_chain_and_mark_the_body_last()
        {
            var http = Http();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            // "SEP" is sep's ledger code: the same chain, so one wallet.
            var invoice = await client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "sep", "niles", "SEP" }), "Invoice 1", "1.5", currency: "USDT");

            var claims = http.Requests.Where(u => u.Contains("/pregen-pool/claim/")).ToList();
            Assert.Equal(2, claims.Count);
            Assert.Contains("/pregen-pool/claim/sep/", claims[0]);
            Assert.EndsWith("/standard?identity=" + Identity, claims[0]);
            Assert.Contains("/pregen-pool/claim/niles/", claims[1]);
            // One AssignOwner for both wallets, in chain order.
            var assigns = http.Bodies.Where(b => b.Contains("$tx")).ToList();
            Assert.Single(assigns);
            Assert.Contains(@"""$o"":{""wallet"":{""$stream"":""WSEP""},""wallet2"":{""$stream"":""WNILE""}}", assigns[0]);

            var last = http.Recorded.Last();
            Assert.EndsWith("/api/invoices", last.Url);
            Assert.Equal(
                "{\"owner\":\"" + Identity + "\",\"walletIds\":[\"WSEP\",\"WNILE\"],"
                + "\"name\":\"Invoice 1\",\"amount\":\"1.5\",\"currency\":\"USDT\",\"newWallets\":true}",
                last.Body);
            Assert.Equal(new[] { "WSEP", "WNILE" }, invoice.Wallets!.Select(w => w.Id).ToArray());
        }

        private static string Rejected(string error) =>
            @"{""$summary"":{""total"":4,""vote"":0,""commit"":0,""errors"":[""" + error + @"""]}}";

        /// <summary>
        /// Each claim hands out a fresh id (<c>WSEP1</c>, <c>WNILE2</c>...), as
        /// the gateway's lease does; the first <paramref name="refusals"/>
        /// AssignOwner submits are refused with <paramref name="error"/>.
        /// </summary>
        private static FakeHttp LeasingHttp(int refusals, string error = "Key already assigned")
        {
            var claims = 0;
            var sends = 0;
            return new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/pregen-pool/claim/sep/"))
                {
                    return (HttpStatusCode.OK,
                        @"{""id"":""WSEP" + ++claims + @""",""address"":""0x52908400098527886E0F7030069857D2E4169EE7""}");
                }
                if (url.Contains("/pregen-pool/claim/niles/"))
                {
                    return (HttpStatusCode.OK,
                        @"{""id"":""WNILE" + ++claims + @""",""address"":""TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH""}");
                }
                if (url.Contains("/api/invoices")) return (HttpStatusCode.OK, @"{""id"":""INV1"",""url"":""/pay/INV1""}");
                return (HttpStatusCode.OK, ++sends <= refusals ? Rejected(error) : Committed);
            });
        }

        [Fact]
        public async Task A_key_already_assigned_refusal_is_retried_with_fresh_claims()
        {
            var http = LeasingHttp(refusals: 1);
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var invoice = await client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "sep", "niles" }), "Invoice 1", "1.5", currency: "USDT");

            Assert.Equal(4, http.Requests.Count(u => u.Contains("/pregen-pool/claim/")));
            var assigns = http.Bodies.Where(b => b.Contains("$tx")).ToList();
            Assert.Equal(2, assigns.Count);
            Assert.Contains(@"""wallet"":{""$stream"":""WSEP3""},""wallet2"":{""$stream"":""WNILE4""}", assigns[1]);
            Assert.Equal(new[] { "WSEP3", "WNILE4" }, invoice.Wallets!.Select(w => w.Id).ToArray());
            Assert.Contains(@"""walletIds"":[""WSEP3"",""WNILE4""]", http.Recorded.Last().Body);
        }

        [Fact]
        public async Task Three_key_already_assigned_refusals_give_up_with_the_error()
        {
            var http = LeasingHttp(refusals: 3);
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() => client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "sep", "niles" }), "Invoice 1", "1.5", currency: "USDT"));
            Assert.Equal("Key already assigned", error.Message);
            Assert.Equal(3, http.Bodies.Count(b => b.Contains("$tx")));
            Assert.DoesNotContain(http.Requests, u => u.Contains("/api/invoices"));
        }

        [Fact]
        public async Task Any_other_refusal_is_not_retried()
        {
            var http = LeasingHttp(refusals: 3, error: "Input Signature Incorrect");
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() => client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "sep", "niles" }), "Invoice 1", "1.5", currency: "USDT"));
            Assert.Equal("Input Signature Incorrect", error.Message);
            Assert.Single(http.Bodies, b => b.Contains("$tx"));
            Assert.DoesNotContain(http.Requests, u => u.Contains("/api/invoices"));
        }

        private const string NotIndexed = @"{""error"":""Every wallet must belong to this identity.""}";

        [Fact]
        public async Task An_invoice_refused_for_an_unindexed_new_wallet_is_re_signed_and_retried()
        {
            var posts = 0;
            var http = new FakeHttp(request =>
            {
                if (request.RequestUri!.ToString().Contains("/api/invoices") && ++posts == 1)
                {
                    return (HttpStatusCode.BadRequest, NotIndexed);
                }
                return Answer(request);
            });
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            client.InvoiceWalletRetryDelay = System.TimeSpan.Zero;

            var invoice = await client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "niles" }), "Invoice 1", "1.5");

            var sent = http.Recorded.Where(r => r.Url.EndsWith("/api/invoices")).ToList();
            Assert.Equal(2, sent.Count);
            Assert.Equal(sent[0].Body, sent[1].Body);
            Assert.Equal("INV1", invoice.Id);
            Assert.Equal(new[] { "WNILE" }, invoice.Wallets!.Select(w => w.Id).ToArray());
        }

        [Fact]
        public async Task An_invoice_request_lost_after_the_wallets_were_assigned_names_the_wallet()
        {
            var http = new FakeHttp(request => request.RequestUri!.ToString().Contains("/api/invoices")
                ? throw new HttpRequestException("simulated transport failure")
                : Answer(request));
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            var e = await Assert.ThrowsAsync<VarnirException>(
                () => client.CreateScannerInvoiceAsync(new NewInvoiceWallets(new[] { "niles" }), "x", "1"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.False(e.IsRetryable);
            Assert.Equal("WNILE", e.WalletId);
        }

        [Fact]
        public async Task An_answer_with_no_invoice_in_it_names_the_wallet()
        {
            var http = new FakeHttp(request => request.RequestUri!.ToString().Contains("/api/invoices")
                ? (HttpStatusCode.OK, "{}")
                : Answer(request));
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            var e = await Assert.ThrowsAsync<VarnirException>(
                () => client.CreateScannerInvoiceAsync(new NewInvoiceWallets(new[] { "niles" }), "x", "1"));
            Assert.False(e.IsRetryable);
            Assert.Equal("WNILE", e.WalletId);
        }

        [Fact]
        public async Task Cancelling_while_the_wallet_index_lags_names_the_wallet()
        {
            using var cancel = new System.Threading.CancellationTokenSource();
            var http = new FakeHttp(request =>
            {
                if (!request.RequestUri!.ToString().Contains("/api/invoices")) return Answer(request);
                cancel.CancelAfter(50);
                return (HttpStatusCode.BadRequest, NotIndexed);
            });
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            client.InvoiceWalletRetryDelay = System.TimeSpan.FromSeconds(30);
            var e = await Assert.ThrowsAsync<VarnirException>(
                () => client.CreateScannerInvoiceAsync(new NewInvoiceWallets(new[] { "niles" }), "x", "1", ct: cancel.Token));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, e.Code);
            Assert.False(e.IsRetryable);
            Assert.Equal("WNILE", e.WalletId);
            Assert.IsAssignableFrom<System.OperationCanceledException>(e.InnerException);
        }

        [Fact]
        public async Task Existing_wallets_are_never_retried()
        {
            var http = new FakeHttp(_ => (HttpStatusCode.BadRequest, NotIndexed));
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            await Assert.ThrowsAsync<VarnirException>(() => client.CreateScannerInvoiceAsync(new[] { "W1" }, "Invoice 1", "1.5"));
            Assert.Single(http.Recorded);
        }

        [Fact]
        public async Task The_key_method_reaches_the_claim()
        {
            var http = Http();
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            await client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "niles" }, keyMethod: "mpc-tss"), "Invoice 1", "1.5");
            Assert.EndsWith("/mpc-tss?identity=" + Identity, http.Requests.First());
        }

        [Fact]
        public async Task A_plan_refusal_stops_the_claim_at_the_first_gateway()
        {
            const string refusal = "The Free plan allows 1 Standard wallet on SEP.";
            var http = FakeHttp.Always(@"{""code"":""plan_limit"",""over"":true,""error"":""" + refusal + @"""}");
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<VarnirException>(() => client.CreateWalletAsync("niles"));
            Assert.Equal(VarnirErrorCode.PlanLimit, error.Code);
            Assert.Equal(refusal, error.Message);
            Assert.Single(http.Requests);
        }

        [Fact]
        public async Task Existing_wallets_send_no_newWallets_key()
        {
            var http = Http();
            using var client = http.Client(identity: Identity, privateKey: TestKey);
            var invoice = await client.CreateScannerInvoiceAsync(new[] { "W1" }, "Invoice 1", "1.5");

            Assert.Single(http.Recorded);
            Assert.Equal(
                "{\"owner\":\"" + Identity + "\",\"walletIds\":[\"W1\"],"
                + "\"name\":\"Invoice 1\",\"amount\":\"1.5\",\"currency\":\"native\"}",
                http.Recorded[0].Body);
            Assert.Null(invoice.Wallets);
        }

        [Fact]
        public async Task Native_with_two_chains_is_refused_before_any_wallet_is_created()
        {
            var http = Http();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<VarnirException>(() => client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new[] { "sep", "niles" }), "Invoice 1", "1.5"));
            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Contains("A native-coin invoice belongs to one network", error.Message);

            var empty = await Assert.ThrowsAsync<VarnirException>(() => client.CreateScannerInvoiceAsync(
                new NewInvoiceWallets(new string[0]), "Invoice 1", "1.5"));
            Assert.Equal(VarnirErrorCode.Validation, empty.Code);

            Assert.Empty(http.Requests);
        }
    }
}
