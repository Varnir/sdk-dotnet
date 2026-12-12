using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Activeledger;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance for the ledger-invoice follow-ups: <c>invoices-followups.json</c> is generated FROM
    /// <c>@varnir/chain-client</c> by <c>generate-invoices-followups.ts</c> and copied
    /// in at build time (read, never edited): the entry umid candidates, the tenancy invoice terms, the member-signed
    /// create bytes and the deposit minimum message.
    /// </summary>
    public class InvoiceFollowupVectorTests
    {
        private static readonly JsonElement Root = Load();

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "invoices-followups.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static IEnumerable<JsonElement> Group(string name) => Root.GetProperty(name).EnumerateArray();

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        [Fact]
        public void Every_case_is_driven()
        {
            // Exact guards: a regenerated file with fewer or more cases fails here.
            var counts = new[] { "entryUmids", "invoiceTerms", "tenancyCreates", "depositMinimums" }
                .Select(g => Root.GetProperty(g).GetArrayLength()).ToArray();
            Assert.Equal(new[] { 2, 9, 2, 22 }, counts);
            Assert.Equal(4, Root.EnumerateObject().Count());
        }

        private static JsonObject HubCreate(JsonElement tx)
        {
            var invoice = tx.GetProperty("$i").GetProperty("owner").GetProperty("invoice");
            var contract = tx.GetProperty("$contract").GetString()!;
            return Invoices.CreateTx(
                contract.Substring(0, contract.IndexOf('@')),
                tx.GetProperty("$i").GetProperty("owner").GetProperty("$stream").GetString()!,
                tx.GetProperty("$o").GetProperty("wallet").GetProperty("$stream").GetString()!,
                invoice.GetProperty("network").GetString()!, invoice.GetProperty("token").GetString()!,
                invoice.GetProperty("amount").GetString()!, invoice.GetProperty("expires").GetInt64(),
                tx.GetProperty("$namespace").GetString()!, tx.GetProperty("$expire").GetInt64());
        }

        [Fact]
        public void Entry_umids_are_the_two_build_rules_over_the_bytes_as_sent()
        {
            foreach (var c in Group("entryUmids"))
            {
                var json = c.GetProperty("json").GetString()!;
                using var sent = JsonDocument.Parse(json);
                // This client's own create serialises to the reference's $tx bytes.
                var txBytes = Transactions.Canonical(HubCreate(c.GetProperty("entry").GetProperty("$tx")));
                Assert.Equal(sent.RootElement.GetProperty("$tx").GetRawText(), txBytes);
                var expected = c.GetProperty("expected").EnumerateArray().Select(x => x.GetString()).ToArray();
                Assert.Equal(expected, Invoices.EntryUmidCandidates(txBytes, json).ToArray());
            }
        }

        private static InvoiceFeeTerms? Terms(JsonElement e) =>
            e.ValueKind == JsonValueKind.Null
                ? null
                : new InvoiceFeeTerms(e.GetProperty("bps").GetInt32(), e.GetProperty("min").GetString()!, e.GetProperty("flat").GetString()!);

        private static void SameTerms(JsonElement expected, InvoiceFeeTerms? actual)
        {
            if (expected.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(actual);
                return;
            }
            Assert.NotNull(actual);
            Assert.Equal(expected.GetProperty("bps").GetInt32(), actual!.Bps);
            Assert.Equal(expected.GetProperty("min").GetString(), actual.Min);
            Assert.Equal(expected.GetProperty("flat").GetString(), actual.Flat);
        }

        [Fact]
        public void Invoice_terms_for_a_tenancy()
        {
            foreach (var c in Group("invoiceTerms"))
            {
                var name = c.GetProperty("name").GetString();
                Func<InvoiceFees> call = () => Invoices.InvoiceTermsFor(
                    c.GetProperty("master"), c.GetProperty("version").GetInt64(),
                    c.GetProperty("network").GetString()!, c.GetProperty("token").GetString());
                if (c.TryGetProperty("error", out var error))
                {
                    var e = Assert.Throws<FormatException>(() => call());
                    Assert.True(error.GetString() == e.Message, name + ": " + e.Message);
                    continue;
                }
                var fees = call();
                var expected = c.GetProperty("expected");
                SameTerms(expected.GetProperty("service"), fees.Service);
                SameTerms(expected.GetProperty("deposit"), fees.Deposit);
            }
        }

        [Fact]
        public void Member_signed_tenancy_creates_are_the_reference_bytes()
        {
            foreach (var c in Group("tenancyCreates"))
            {
                var input = c.GetProperty("input");
                var tenant = input.GetProperty("tenant");
                var fees = tenant.GetProperty("fees");
                Assert.True(tenant.GetProperty("memberSigned").GetBoolean());
                var tag = new InvoiceTenantTag(
                    tenant.GetProperty("id").GetString()!, tenant.GetProperty("version").GetInt64(),
                    tenant.GetProperty("shardId").GetString()!,
                    new InvoiceFees(Terms(fees.GetProperty("service"))!, Terms(fees.GetProperty("deposit"))));
                var tx = Invoices.CreateTx(
                    input.GetProperty("contract").GetString()!, input.GetProperty("creator").GetString()!,
                    input.GetProperty("wallet").GetString()!, input.GetProperty("network").GetString()!,
                    input.GetProperty("token").GetString()!, input.GetProperty("amount").GetString()!,
                    input.GetProperty("expires").GetInt64(), input.GetProperty("namespace").GetString()!,
                    c.GetProperty("expireAt").GetInt64(), tag);
                // createInvoice appends $r.tenant after $expire.
                var reads = new JsonObject();
                reads.Set("tenant", tag.Id);
                tx.Set("$r", reads);
                Assert.Equal(c.GetProperty("json").GetString(), Transactions.Canonical(tx));
            }
        }

        [Fact]
        public void Deposit_minimums_on_create()
        {
            foreach (var c in Group("depositMinimums"))
            {
                var chain = c.GetProperty("chain").GetString()!;
                var label = c.GetProperty("label").GetString()!;
                var ledgerCode = c.GetProperty("ledgerCode").GetString()!;
                if (Networks.Chains.ContainsKey(chain))
                {
                    // The label in the message is this SDK's own chain table's.
                    Assert.Equal(label, Networks.ChainConfig(chain).Label);
                    Assert.Equal(ledgerCode, Networks.ChainConfig(chain).LedgerCode);
                }
                var actual = Invoices.LedgerInvoiceMinimumProblem(
                    ledgerCode, label, c.GetProperty("token").GetString()!, c.GetProperty("symbol").GetString()!,
                    c.GetProperty("decimals").GetInt32(), c.GetProperty("amountRaw").GetString()!);
                Assert.True(Str(c, "expected") == actual, c.GetProperty("name").GetString() + ": " + actual);
            }
        }
    }
}
