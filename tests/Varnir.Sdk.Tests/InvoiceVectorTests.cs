using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance for invoices on the ledger: <c>invoices.json</c> is generated FROM
    /// <c>@varnir/chain-client</c> (the TypeScript SDK's <c>src/invoices.ts</c>) by
    /// <c>generate-invoices.ts</c> and copied in at build time (read, never edited).
    /// The key order of the builders IS the signed bytes: each <c>json</c> string is the reference's own
    /// serialisation, and what this client signs and sends must equal it byte for byte.
    /// </summary>
    public class InvoiceVectorTests
    {
        private static readonly JsonElement Root = Load();

        private static JsonElement Load()
        {
            var path = Path.Combine(System.AppContext.BaseDirectory, "invoices.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static IEnumerable<JsonElement> Group(string name) => Root.GetProperty(name).EnumerateArray();

        public static IEnumerable<object[]> Cases(string group) =>
            Root.GetProperty(group).EnumerateArray().Select((_, i) => new object[] { i });

        public static IEnumerable<object[]> Creates() => Cases("creates");

        [Fact]
        public void Every_case_is_driven()
        {
            // Exact guards: a regenerated file with fewer or more cases fails here.
            var counts = new[] { "ids", "indexKeys", "nextFree", "creates", "cancels", "refusals" }
                .Select(g => Root.GetProperty(g).GetArrayLength()).ToArray();
            Assert.Equal(new[] { 3, 11, 16, 3, 1, 8 }, counts);
        }

        [Fact]
        public void Invoice_ids_are_sha256_of_the_umid_and_the_word_invoice()
        {
            foreach (var c in Group("ids"))
            {
                Assert.Equal(c.GetProperty("expected").GetString(), Invoices.IdOf(c.GetProperty("umid").GetString()!));
            }
        }

        [Fact]
        public void Index_keys()
        {
            foreach (var c in Group("indexKeys"))
            {
                Assert.Equal(
                    c.GetProperty("expected").GetString(),
                    Invoices.IndexKey(
                        c.GetProperty("network").GetString()!, TokenOf(c), c.GetProperty("amount").GetString()!));
            }
        }

        /// <summary>A missing <c>token</c> means <c>#native</c>.</summary>
        private static string? TokenOf(JsonElement c) =>
            c.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String ? token.GetString() : null;

        [Fact]
        public void Next_free_amounts_including_2_to_the_128()
        {
            foreach (var c in Group("nextFree"))
            {
                var wallet = c.GetProperty("wallet");
                var got = Invoices.NextFreeAmount(
                    wallet.ValueKind == JsonValueKind.Null ? (JsonElement?)null : wallet,
                    c.GetProperty("network").GetString()!, TokenOf(c),
                    c.GetProperty("amount").GetString()!, c.GetProperty("now").GetInt64());
                var expected = c.GetProperty("expected");
                Assert.Equal(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(), got);
            }
        }

        [Fact]
        public void Create_bytes_equal_the_references_serialisation()
        {
            foreach (var c in Group("creates"))
            {
                var i = c.GetProperty("input");
                var tx = Invoices.CreateTx(
                    i.GetProperty("contract").GetString()!, i.GetProperty("creator").GetString()!, i.GetProperty("wallet").GetString()!,
                    i.GetProperty("network").GetString()!, i.GetProperty("token").GetString()!, i.GetProperty("amount").GetString()!,
                    i.GetProperty("expires").GetInt64(), i.GetProperty("namespace").GetString()!, c.GetProperty("expireAt").GetInt64());
                Assert.Equal(c.GetProperty("json").GetString(), Transactions.Canonical(tx));
            }
        }

        [Fact]
        public void Cancel_bytes_equal_the_references_serialisation()
        {
            foreach (var c in Group("cancels"))
            {
                var i = c.GetProperty("input");
                var tx = Invoices.CancelTx(
                    i.GetProperty("contract").GetString()!, i.GetProperty("creator").GetString()!, i.GetProperty("invoice").GetString()!,
                    i.GetProperty("wallet").GetString()!, i.GetProperty("namespace").GetString()!, c.GetProperty("expireAt").GetInt64());
                Assert.Equal(c.GetProperty("json").GetString(), Transactions.Canonical(tx));
            }
        }

        [Fact]
        public void Amount_taken_refusals_name_the_number_only_for_the_vectors()
        {
            foreach (var c in Group("refusals"))
            {
                var expected = c.GetProperty("expected");
                Assert.Equal(
                    expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(),
                    Invoices.ParseAmountTaken(c.GetProperty("message").GetString()));
            }
        }

        [Fact]
        public void The_token_key_uses_the_whole_string()
        {
            Assert.Equal("0xAB\n", Invoices.Token("0xAB\n"));
            Assert.Equal("0xab", Invoices.Token("0xAB"));
            Assert.Equal("#native", Invoices.Token(null));
        }

        /// <summary>
        /// The SIGNED bytes equal the vector's <c>json</c>: the client, given the vector's inputs, signs and sends
        /// exactly the reference's serialisation (the transaction is read back off the wire, not rebuilt).
        /// </summary>
        [Theory]
        [MemberData(nameof(Creates))]
        public async Task The_clients_signed_create_equals_the_vectors_json(int index)
        {
            var c = Root.GetProperty("creates")[index];
            var input = c.GetProperty("input");
            var expireAt = c.GetProperty("expireAt").GetInt64();
            var wallet = input.GetProperty("wallet").GetString()!;
            var network = input.GetProperty("network").GetString()!;
            var token = input.GetProperty("token").GetString()!;
            var expires = input.GetProperty("expires").GetInt64();
            Assert.Equal(InvoiceWorld.Id, input.GetProperty("creator").GetString());

            var w = new InvoiceWorld();
            // "Now" is the vector's own: the transaction's $expire is the token, three minutes ahead of it.
            w.SetClock(expireAt - Transactions.LedgerTxTtlMs);
            var chain = Networks.ChainFromLedgerCode(network)!;
            w.Streams[wallet] = InvoiceWorld.WalletDoc(wallet, "{\"network\":\"" + chain + "\"}");
            w.Wallets.Add(InvoiceWorld.Wallet(wallet, chain));
            var raw = input.GetProperty("amount").GetString()!;
            var currency = "native";
            var decimals = Networks.ChainConfig(chain).NativeDecimals;
            if (token != "#native")
            {
                w.Tokens.Add((network, token, "USDT", 6));
                currency = "USDT";
                decimals = 6;
            }

            var invoice = await w.Client.CreateInvoiceAsync(new CreateInvoiceOptions
            {
                Name = "Vector",
                Chain = chain,
                Currency = currency,
                Amount = Amounts.FromRaw(raw, decimals),
                FixedExpireAt = expireAt,
                // The vector's expiry is 2,500,000 s after the token's own time.
                ExpiresIn = System.TimeSpan.FromMilliseconds(expires - (expireAt - Transactions.LedgerTxTtlMs)),
            });

            Assert.Equal(c.GetProperty("json").GetString(), w.Last.TxRaw);
            Assert.Equal(raw, invoice.RawAmount);
            Assert.Equal(expires, invoice.ExpiresAt);
        }

        [Fact]
        public async Task The_clients_signed_cancel_equals_the_vectors_json()
        {
            var c = Root.GetProperty("cancels")[0];
            var input = c.GetProperty("input");
            var invoice = input.GetProperty("invoice").GetString()!;
            var wallet = input.GetProperty("wallet").GetString()!;
            var w = new InvoiceWorld();
            w.Streams[invoice] = InvoiceWorld.Doc(
                "{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + InvoiceWorld.Id + "\",\"wallet\":\"" + wallet + "\"}");
            await w.Client.CancelInvoiceAsync(invoice, c.GetProperty("expireAt").GetInt64());
            Assert.Equal(c.GetProperty("json").GetString(), w.Last.TxRaw);
        }
    }
}
