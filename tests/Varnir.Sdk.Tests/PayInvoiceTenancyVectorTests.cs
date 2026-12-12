using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Paying a tenancy invoice, or paying as a tenancy member: the shared <c>pay-invoice-tenancy.json</c> vectors
    /// (generated from the TypeScript SDK, documented in <c>README-pay-invoice.md</c>). A separate file from
    /// <c>pay-invoice.json</c>, whose 3 builds / 41 checks guard stays in <see cref="PayInvoiceVectorTests"/>.
    /// </summary>
    public class PayInvoiceTenancyVectorTests
    {
        private static readonly JsonElement Root = Load();

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "pay-invoice-tenancy.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static JsonElement? Doc(JsonElement v) => v.ValueKind == JsonValueKind.Null ? null : v;

        private static string S(JsonElement el, string name) => el.GetProperty(name).GetString()!;

        private static void AssertRefusal(JsonElement expected, Invoices.PayRefusal? refusal, string? name)
        {
            if (expected.ValueKind == JsonValueKind.Null)
            {
                Assert.True(refusal is null, name);
                return;
            }
            Assert.True(refusal is not null, name);
            Assert.Equal(S(expected, "code"), ErrorCodes.ToWire(refusal!.Value.Code));
            Assert.Equal(S(expected, "message"), refusal.Value.Message);
        }

        [Fact]
        public void Every_case_is_driven()
        {
            Assert.Equal(5, Root.GetProperty("builds").GetArrayLength());
            Assert.Equal(9, Root.GetProperty("docChecks").GetArrayLength());
            Assert.Equal(4, Root.GetProperty("funds").GetArrayLength());
            Assert.Equal(20, Root.GetProperty("payerTenancy").GetArrayLength());
            Assert.Equal(5, Root.GetProperty("memberHere").GetArrayLength());
            Assert.Equal(18, Root.GetProperty("approvals").GetArrayLength());
            Assert.Equal(8, Root.GetProperty("creatorShard").GetArrayLength());
            Assert.Equal(12, Root.GetProperty("unpriceable").GetArrayLength());
        }

        [Fact]
        public void Build_bytes_equal_the_references_serialisation()
        {
            foreach (var c in Root.GetProperty("builds").EnumerateArray())
            {
                var name = S(c, "name");
                var i = c.GetProperty("input");
                var expireAt = c.GetProperty("expireAt").GetInt64();
                string? Opt(string key) => i.TryGetProperty(key, out var v) ? v.GetString() : null;
                if (Opt("tenantId") is null)
                {
                    var tx = Invoices.PayInvoiceTx(
                        S(i, "contract"), S(i, "payer"), S(i, "invoice"), S(i, "wallet"), S(i, "creator"), S(i, "network"),
                        S(i, "token"), S(i, "amount"), S(i, "namespace"), expireAt, Opt("invoiceTenant"));
                    Assert.Equal(S(c, "json"), Transactions.Canonical(tx));
                }
                else
                {
                    JsonElement? parent = i.TryGetProperty("parent", out var p) ? p : null;
                    var built = PayInvoiceTenancy.BuildMemberPayInvoice(
                        S(i, "contract"), S(i, "namespace"), S(i, "payer"), S(i, "invoice"), S(i, "wallet"), S(i, "creator"),
                        S(i, "network"), S(i, "token"), S(i, "amount"), Opt("invoiceTenant"), S(i, "tenantId"), i.GetProperty("master"),
                        parent, i.GetProperty("payerState"), expireAt, c.GetProperty("now").GetInt64());
                    Assert.Equal(S(c, "json"), Transactions.Canonical(built.Tx));
                    Assert.Equal(S(c, "payerFee"), built.Quote.Fee);
                    Assert.Equal(S(c, "payerShard"), built.ShardId);
                    Assert.Equal(S(c, "entryLabel"), built.EntryLabel);
                }
            }
        }

        [Fact]
        public void Doc_checks_with_tenancy_invoices_allowed()
        {
            foreach (var c in Root.GetProperty("docChecks").EnumerateArray())
            {
                var name = S(c, "name");
                var refusal = Invoices.PayInvoiceDocProblem(
                    S(c, "invoiceId"), S(c, "payer"), c.GetProperty("invoice"), c.GetProperty("now").GetInt64(), out var fields, tenancy: true);
                AssertRefusal(c.GetProperty("expected"), refusal, name);
                var ef = c.GetProperty("expectedFields");
                if (ef.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(fields);
                    continue;
                }
                Assert.NotNull(fields);
                Assert.Equal(S(ef, "wallet"), fields!.Wallet);
                Assert.Equal(S(ef, "creator"), fields.Creator);
                Assert.Equal(S(ef, "network"), fields.Network);
                Assert.Equal(S(ef, "token"), fields.Token);
                Assert.Equal(S(ef, "amount"), fields.Amount);
                Assert.Equal(S(ef, "kind"), fields.Kind);
                var tenantId = ef.GetProperty("tenantId");
                Assert.Equal(tenantId.ValueKind == JsonValueKind.Null ? null : tenantId.GetString(), fields.TenantId);
                var fees = ef.GetProperty("fees");
                if (fees.ValueKind == JsonValueKind.Null) Assert.Equal(JsonValueKind.Undefined, fields.Fees.ValueKind);
                else Assert.Equal(fees.GetRawText(), fields.Fees.GetRawText());
            }
        }

        [Fact]
        public void Funds_include_the_payers_own_tenancy_fee()
        {
            foreach (var c in Root.GetProperty("funds").EnumerateArray())
            {
                var f = c.GetProperty("fields");
                var fields = new Invoices.PayFields(
                    string.Empty, string.Empty, S(f, "network"), S(f, "token"), S(f, "amount"), f.GetProperty("key"));
                var refusal = Invoices.PayInvoiceFundsProblem(
                    S(c, "invoiceId"), fields, Doc(c.GetProperty("wallet")), Doc(c.GetProperty("payerDoc")), S(c, "payerFee"));
                AssertRefusal(c.GetProperty("expected"), refusal, S(c, "name"));
            }
        }

        [Fact]
        public void The_payers_tenancy()
        {
            foreach (var c in Root.GetProperty("payerTenancy").EnumerateArray())
            {
                var name = S(c, "name");
                var named = c.GetProperty("named");
                var namedId = named.ValueKind == JsonValueKind.Null ? null : named.GetString();
                var invoice = c.GetProperty("invoice");
                var payerDoc = Doc(c.GetProperty("payerDoc"));
                var at = c.GetProperty("at").GetInt64();
                var hasMaster = c.TryGetProperty("recordMaster", out var rm);
                var got = hasMaster
                    ? PayInvoiceTenancy.PayerTenancy(invoice, S(c, "payer"), payerDoc, at, namedId, true, Doc(rm))
                    : PayInvoiceTenancy.PayerTenancy(invoice, S(c, "payer"), payerDoc, at, namedId);
                var expected = c.GetProperty("expected");
                if (expected.TryGetProperty("error", out var error))
                {
                    Assert.True(got.Error is not null, name);
                    Assert.Equal(S(error, "code"), ErrorCodes.ToWire(got.Error!.Value.Code));
                    Assert.Equal(S(error, "message"), got.Error.Value.Message);
                }
                else if (expected.TryGetProperty("lookup", out var lookup))
                {
                    Assert.Null(got.Error);
                    Assert.Equal(lookup.GetString(), got.Lookup);
                }
                else
                {
                    Assert.Null(got.Error);
                    Assert.Null(got.Lookup);
                    var tenantId = expected.GetProperty("tenantId");
                    Assert.Equal(tenantId.ValueKind == JsonValueKind.Null ? null : tenantId.GetString(), got.TenantId);
                    Assert.Equal(expected.GetProperty("named").GetBoolean(), got.Named);
                }
            }
        }

        [Fact]
        public void A_caller_that_cannot_name_a_tenancy_refuses_a_member()
        {
            foreach (var c in Root.GetProperty("memberHere").EnumerateArray())
            {
                var refusal = PayInvoiceTenancy.MemberHereProblem(Doc(c.GetProperty("payerDoc")), c.GetProperty("at").GetInt64());
                AssertRefusal(c.GetProperty("expected"), refusal, S(c, "name"));
            }
        }

        [Fact]
        public void Approvals_and_governed_keys()
        {
            foreach (var c in Root.GetProperty("approvals").EnumerateArray())
            {
                var k = c.GetProperty("key");
                PayKey? key = null;
                if (k.ValueKind != JsonValueKind.Null)
                {
                    var hash = k.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    JsonElement? policy = k.TryGetProperty("policy", out var p) && p.ValueKind != JsonValueKind.Null ? p : null;
                    key = new PayKey(k.GetProperty("stake").GetInt32(), hash, policy);
                }
                var g = c.GetProperty("give");
                var refusal = PayInvoiceTenancy.ApprovalProblem(
                    Doc(c.GetProperty("payerDoc")), key, new OrderAsset(S(g, "network"), S(g, "token"), S(g, "amount")),
                    c.GetProperty("tagged").GetBoolean(), c.GetProperty("tenancyInvoice").GetBoolean());
                AssertRefusal(c.GetProperty("expected"), refusal, S(c, "name"));
            }
        }

        [Fact]
        public async Task The_creators_shard()
        {
            foreach (var c in Root.GetProperty("creatorShard").EnumerateArray())
            {
                var name = S(c, "name");
                var streams = c.GetProperty("streams");
                Task<JsonElement?> Read(string id) =>
                    Task.FromResult<JsonElement?>(streams.TryGetProperty(id, out var v) && v.ValueKind != JsonValueKind.Null ? v : null);
                var expected = c.GetProperty("expected");
                if (expected.TryGetProperty("error", out var error))
                {
                    var e = await Assert.ThrowsAnyAsync<Exception>(() => PayInvoiceTenancy.InvoiceCreatorShard(S(c, "tenantId"), S(c, "creator"), Read));
                    Assert.Equal(error.GetString(), e.Message);
                }
                else
                {
                    var got = await PayInvoiceTenancy.InvoiceCreatorShard(S(c, "tenantId"), S(c, "creator"), Read);
                    Assert.Equal(S(expected, "id"), got.Id);
                }
                Assert.NotNull(name);
            }
        }

        [Fact]
        public void A_tenancy_that_cannot_price_the_payment()
        {
            foreach (var c in Root.GetProperty("unpriceable").EnumerateArray())
            {
                var why = PayInvoiceTenancy.InvoiceUnpriceable(c.GetProperty("state"), S(c, "tenantId"), c.GetProperty("now").GetInt64());
                var expected = c.GetProperty("expected");
                Assert.Equal(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(), why);
            }
        }
    }
}
