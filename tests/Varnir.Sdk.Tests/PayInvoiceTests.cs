using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <c>PayInvoiceAsync</c> (<c>Varnir.CryptoTransfer</c> <c>payinvoice</c>): the shared <c>pay-invoice.json</c>
    /// vectors (generated from the TypeScript SDK), then the call end to end over <see cref="InvoiceWorld"/>.
    /// </summary>
    public class PayInvoiceVectorTests
    {
        private static readonly JsonElement Root = Load();

        private static JsonElement Load()
        {
            var path = Path.Combine(System.AppContext.BaseDirectory, "pay-invoice.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        [Fact]
        public void Every_case_is_driven()
        {
            Assert.Equal(3, Root.GetProperty("builds").GetArrayLength());
            Assert.Equal(41, Root.GetProperty("checks").GetArrayLength());
        }

        [Fact]
        public void Build_bytes_equal_the_references_serialisation()
        {
            foreach (var c in Root.GetProperty("builds").EnumerateArray())
            {
                var i = c.GetProperty("input");
                var tx = Invoices.PayInvoiceTx(
                    i.GetProperty("contract").GetString()!, i.GetProperty("payer").GetString()!, i.GetProperty("invoice").GetString()!,
                    i.GetProperty("wallet").GetString()!, i.GetProperty("creator").GetString()!, i.GetProperty("network").GetString()!,
                    i.GetProperty("token").GetString()!, i.GetProperty("amount").GetString()!, i.GetProperty("namespace").GetString()!,
                    c.GetProperty("expireAt").GetInt64());
                Assert.Equal(c.GetProperty("json").GetString(), Transactions.Canonical(tx));
            }
        }

        private static JsonElement? Doc(JsonElement v) => v.ValueKind == JsonValueKind.Null ? null : v;

        [Fact]
        public void Refusals_before_signing()
        {
            foreach (var c in Root.GetProperty("checks").EnumerateArray())
            {
                var name = c.GetProperty("name").GetString();
                var id = c.GetProperty("invoiceId").GetString()!;
                var refusal = Invoices.PayInvoiceDocProblem(
                    id, c.GetProperty("payer").GetString()!, c.GetProperty("invoice"), c.GetProperty("now").GetInt64(), out var fields);
                if (refusal is null)
                {
                    refusal = Invoices.PayInvoiceFundsProblem(id, fields!, Doc(c.GetProperty("wallet")), Doc(c.GetProperty("payerDoc")));
                }
                var expected = c.GetProperty("expected");
                if (expected.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(refusal is null, name);
                }
                else
                {
                    Assert.True(refusal is not null, name);
                    Assert.Equal(expected.GetProperty("code").GetString(), ErrorCodes.ToWire(refusal!.Value.Code));
                    Assert.Equal(expected.GetProperty("message").GetString(), refusal.Value.Message);
                }
                var ef = c.GetProperty("expectedFields");
                if (ef.ValueKind != JsonValueKind.Null)
                {
                    Assert.NotNull(fields);
                    Assert.Equal(ef.GetProperty("wallet").GetString(), fields!.Wallet);
                    Assert.Equal(ef.GetProperty("creator").GetString(), fields.Creator);
                    Assert.Equal(ef.GetProperty("network").GetString(), fields.Network);
                    Assert.Equal(ef.GetProperty("token").GetString(), fields.Token);
                    Assert.Equal(ef.GetProperty("amount").GetString(), fields.Amount);
                }
            }
        }
    }

    public class PayInvoiceTests
    {
        private const string Merchant = "e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5";
        private static readonly string Inv = string.Concat(Enumerable.Repeat("d4", 32));
        private static readonly string Wallet = InvoiceWorld.W1;
        private const string Key = "trx-nile:#native:2500000";

        private static JsonObject Doc(string json) => InvoiceWorld.Doc(json);

        private static JsonObject InvoiceDoc(string extra = "{}")
        {
            var doc = Doc(
                "{\"kind\":\"varnir.invoice\",\"state\":\"open\",\"creator\":\"" + Merchant.Substring(0, 64) + "\",\"wallet\":\"" + Wallet
                + "\",\"key\":\"" + Key + "\",\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"2500000\",\"expires\":"
                + (InvoiceWorld.RealNow() + 3_600_000) + ",\"tenantId\":null}");
            foreach (var pair in JsonNode.Parse(extra)!.AsObject().ToList())
            {
                doc.Remove(pair.Key);
                doc[pair.Key] = pair.Value?.DeepClone();
            }
            return doc;
        }

        private static InvoiceWorld World(string balance = "2500000")
        {
            var w = new InvoiceWorld();
            w.Streams[Inv] = InvoiceDoc();
            w.Streams[Wallet] = Doc(
                "{\"openInvoices\":{\"" + Key + "\":{\"invoiceId\":\"" + Inv + "\",\"expires\":" + (InvoiceWorld.RealNow() + 3_600_000) + "}}}");
            w.Streams[InvoiceWorld.Id] = Doc("{\"layer2\":{\"TRX-NILE\":{\"#native\":{\"balance\":\"" + balance + "\"}}}}");
            return w;
        }

        [Fact]
        public async Task Pays_an_open_hub_invoice()
        {
            var w = World();
            var paid = await w.Client.PayInvoiceAsync(Inv);
            var tx = w.Last.Tx;
            Assert.Equal(new[] { "$namespace", "$contract", "$entry", "$i", "$o", "$expire" }, tx.Select(p => p.Key).ToArray());
            Assert.Equal("payinvoice", tx["$entry"]!.GetValue<string>());
            Assert.Equal(w.Config.ContractRef("cryptoTransfer"), tx["$contract"]!.GetValue<string>());
            Assert.Equal(
                "{\"owner\":{\"$stream\":\"" + InvoiceWorld.Id + "\",\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"2500000\",\"invoiceId\":\""
                + Inv + "\",\"ref\":\"" + Inv + "\"}}",
                tx["$i"]!.ToJsonString());
            Assert.Equal(
                "{\"invoice\":{\"$stream\":\"" + Inv + "\"},\"wallet\":{\"$stream\":\"" + Wallet + "\"},\"to\":{\"$stream\":\"" + Merchant.Substring(0, 64) + "\"}}",
                tx["$o"]!.ToJsonString());
            Assert.Equal(new[] { InvoiceWorld.Id }, w.Last.Envelope["$sigs"]!.AsObject().Select(p => p.Key).ToArray());
            Assert.Equal(Inv, paid.InvoiceId);
            Assert.Equal(w.Umid(1), paid.Umid);
            Assert.False(paid.Held);
            Assert.Null(paid.Proposal);
        }

        public static TheoryData<string, VarnirErrorCode> Refusals => new TheoryData<string, VarnirErrorCode>
        {
            { "paid", VarnirErrorCode.AlreadySettled },
            { "own", VarnirErrorCode.Validation },
            { "not-an-invoice", VarnirErrorCode.NotFound },
            { "absent", VarnirErrorCode.NotFound },
            { "unlisted", VarnirErrorCode.AlreadySettled },
            { "reserved", VarnirErrorCode.Validation },
            { "short", VarnirErrorCode.InsufficientBalance },
        };

        [Theory]
        [MemberData(nameof(Refusals))]
        public async Task Refuses_before_signing(string what, VarnirErrorCode code)
        {
            var w = World();
            switch (what)
            {
                case "paid": w.Streams[Inv] = InvoiceDoc("{\"state\":\"paid\"}"); break;
                case "own": w.Streams[Inv] = InvoiceDoc("{\"creator\":\"" + InvoiceWorld.Id + "\"}"); break;
                case "not-an-invoice": w.Streams[Inv] = Doc("{\"kind\":\"varnir.wallet\"}"); break;
                case "absent": w.Streams.Remove(Inv); break;
                case "unlisted": w.Streams[Wallet] = Doc("{\"openInvoices\":{}}"); break;
                case "reserved":
                    w.Streams[Wallet] = Doc("{\"openInvoices\":{\"" + Key + "\":{\"invoiceId\":\"" + Inv + "\",\"expires\":9999999999999,\"reserved\":\"h1\"}}}");
                    break;
                case "short": w.Streams[InvoiceWorld.Id] = Doc("{\"layer2\":{\"TRX-NILE\":{\"#native\":{\"balance\":\"2499999\"}}}}"); break;
            }
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(code, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task A_failed_read_is_a_retryable_error_never_not_found()
        {
            var w = World();
            w.Unreadable.Add(Inv);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Empty(w.Sent);
        }

        [Fact]
        public async Task Wants_a_64_hex_id()
        {
            var w = World();
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync("INV123"));
            Assert.Equal(VarnirErrorCode.Validation, e.Code);
            Assert.Empty(w.Reads);
        }

        [Fact]
        public async Task A_lost_reply_is_paid_by_us_or_unknown()
        {
            var w = World();
            w.Refusals.Enqueue("CryptoTransfer - invoice is paid");
            w.RefusalsAfterTransportFailure = true;
            var unknown = await Assert.ThrowsAnyAsync<VarnirException>(() => w.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.OutcomeUnknown, unknown.Code);

            var w2 = World();
            w2.Refusals.Enqueue("CryptoTransfer - invoice is paid");
            w2.RefusalsAfterTransportFailure = true;
            w2.BeforeSubmit = _ => w2.Streams[Inv] = InvoiceDoc("{\"state\":\"paid\",\"paidBy\":\"" + InvoiceWorld.Id + "\"}");
            var settled = await Assert.ThrowsAnyAsync<VarnirException>(() => w2.Client.PayInvoiceAsync(Inv));
            Assert.Equal(VarnirErrorCode.AlreadySettled, settled.Code);
        }
    }
}
