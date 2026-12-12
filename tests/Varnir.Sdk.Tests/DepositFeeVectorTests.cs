using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The shared <c>deposit-fee.json</c> vectors, generated from the TypeScript
    /// reference (<c>generate-deposit-fee.ts</c>): the tenant deposit fee on one
    /// rule, what the ledger charges (snapshot vs current rule clamped to the
    /// ceiling), and reading a wallet's <c>depositFeeRule</c>.
    /// </summary>
    public class DepositFeeVectorTests
    {
        public static IEnumerable<object[]> Quotes() => Names("quotes");

        public static IEnumerable<object[]> Charged() => Names("charged");

        public static IEnumerable<object[]> Parses() => Names("parses");

        private static IEnumerable<object[]> Names(string group) =>
            Vectors.DepositFee(group).EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

        private static JsonElement Case(string group, string name) =>
            Vectors.DepositFee(group).EnumerateArray().First(c => c.GetProperty("name").GetString() == name);

        [Fact]
        public void EveryVectorCaseIsDriven()
        {
            Assert.Equal(33, Vectors.DepositFee("quotes").GetArrayLength());
            Assert.Equal(43, Vectors.DepositFee("charged").GetArrayLength());
            Assert.Equal(32, Vectors.DepositFee("parses").GetArrayLength());
        }

        [Theory]
        [MemberData(nameof(Quotes))]
        public void Quote(string name)
        {
            var c = Case("quotes", name);
            string Run() => TenantTag.QuoteDepositFee(c.GetProperty("rule"), c.GetProperty("assetKey").GetString()!, c.GetProperty("amount").GetString()!, c.GetProperty("first").GetBoolean());
            var expected = c.GetProperty("expected");
            if (expected.ValueKind == JsonValueKind.String) Assert.Equal(expected.GetString(), Run());
            else Assert.ThrowsAny<Exception>(() => Run());
        }

        [Theory]
        [MemberData(nameof(Charged))]
        public void ChargedCase(string name)
        {
            var c = Case("charged", name);
            var got = TenantTag.DepositFeeCharged(c.GetProperty("wallet"), c.GetProperty("current"), c.GetProperty("ceiling"),
                c.GetProperty("assetKey").GetString()!, c.GetProperty("amount").GetString()!);
            Assert.Equal(c.GetProperty("expected").GetString(), got);
        }

        [Theory]
        [MemberData(nameof(Parses))]
        public void Parse(string name)
        {
            var c = Case("parses", name);
            var got = TenantTag.ParseDepositFeeRule(c.GetProperty("state"));
            var expected = c.GetProperty("expected");
            if (expected.ValueKind == JsonValueKind.Null) Assert.Null(got);
            else Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(got!.Value));
        }
    }
}
