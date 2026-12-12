using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance against the TypeScript client.
    /// </summary>
    /// <remarks>
    /// A failure here means this port and the reference disagree. In every area
    /// these vectors cover, a disagreement is a real defect: a wrong raw amount
    /// moves the wrong money, a wrong ledger code addresses a different asset,
    /// and a wrong error code makes a caller branch the wrong way.
    /// </remarks>
    public class VectorConformanceTests
    {
        [Fact]
        public void ToRawAmount_matches_TypeScript()
        {
            var cases = Vectors.Section("toRawAmount");
            Assert.True(cases.GetArrayLength() > 0, "vectors present");

            foreach (var c in cases.EnumerateArray())
            {
                var amount = c.GetProperty("amount").GetString()!;
                var decimals = c.GetProperty("decimals").GetInt32();
                Assert.Equal(c.GetProperty("expected").GetString(), Amounts.ToRaw(amount, decimals));
            }
        }

        [Fact]
        public void FromRawAmount_matches_TypeScript()
        {
            foreach (var c in Vectors.Section("fromRawAmount").EnumerateArray())
            {
                var raw = c.GetProperty("raw").GetString()!;
                var decimals = c.GetProperty("decimals").GetInt32();
                Assert.Equal(c.GetProperty("expected").GetString(), Amounts.FromRaw(raw, decimals));
            }
        }

        [Fact]
        public void Chain_config_matches_TypeScript()
        {
            foreach (var c in Vectors.Section("chains").EnumerateArray())
            {
                var config = Networks.ChainConfig(c.GetProperty("alias").GetString()!);
                Assert.Equal(c.GetProperty("ledgerCode").GetString(), config.LedgerCode);
                Assert.Equal(c.GetProperty("nativeDecimals").GetInt32(), config.NativeDecimals);
                Assert.Equal(c.GetProperty("nativeSymbol").GetString(), config.NativeSymbol);
                Assert.Equal(
                    c.GetProperty("nativeSendGasReserve").GetString(),
                    config.NativeSendGasReserve);
            }
        }

        [Fact]
        public void Chain_table_is_networks_json()
        {
            // The embedded registry is the file generate.ts wrote from
            // @varnir/network-codes, byte for byte, and the table holds exactly
            // what it says - and what the old hand table said, in its order.
            var generated = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "networks.json"));
            Assert.Equal(generated, Networks.NetworksJson());
            var fromJson = Networks.ChainsFromRegistry(generated);
            string Row(ChainConfig c) =>
                $"{c.Alias}|{c.Label}|{c.LedgerCode}|{c.PoolSymbol}|{c.NativeSymbol}|{c.NativeDecimals}|{c.NativeSendGasReserve}";
            Assert.Equal(fromJson.Values.Select(Row), Networks.Chains.Values.Select(Row));
            Assert.Equal(
                new[]
                {
                    "sep|Ethereum Sepolia|SEP|eth|ETH|18|100000000000000",
                    "niles|Tron Nile|TRX-NILE|trx|TRX|6|1100000",
                    "tbnb|BNB Smart Chain Testnet|tBNB|eth|BNB|18|500000000000000",
                    "base-sepolia|Base Sepolia|base-sepolia|eth|ETH|18|720000000000000",
                    "arb-sepolia|Arbitrum Sepolia|arb-sepolia|eth|ETH|18|1800000000000000",
                    "polygon-amoy|Polygon Amoy|polygon-amoy|eth|POL|18|24000000000000000",
                    // Bitcoin Signet. Testnet4 is on hold (disabled) since 2026-10-02, so it is not a chain.
                    "btc-signet|Bitcoin Signet|btc-signet|btc|BTC|8|0",
                },
                Networks.Chains.Values.Select(Row));
            Assert.Equal(new[] { "sep", "niles", "tbnb", "base-sepolia", "arb-sepolia", "polygon-amoy", "btc-signet" }, Networks.ChainsForEnvironment("testnet"));
        }

        [Fact]
        public void Base_Sepolia_is_a_named_chain_with_its_own_code_on_the_ledger()
        {
            // Gate G5 (2026-09-29): the first Phase C pool.
            Assert.Equal("base-sepolia", Networks.BaseSepolia);
            Assert.Equal("base-sepolia", Networks.ToLedgerCode("BASE-SEPOLIA"));
            Assert.Equal("BASE-SEPOLIA", Networks.ToRegistryNetworkKey(Networks.BaseSepolia));
            Assert.Equal("eth", Networks.Chains[Networks.BaseSepolia].PoolSymbol);
        }

        [Fact]
        public void Arb_Sepolia_is_a_named_chain_with_its_own_code_on_the_ledger()
        {
            Assert.Equal("arb-sepolia", Networks.ArbSepolia);
            Assert.Equal("arb-sepolia", Networks.ToLedgerCode("ARB-SEPOLIA"));
            Assert.Equal("eth", Networks.Chains[Networks.ArbSepolia].PoolSymbol);
        }

        [Fact]
        public void Polygon_Amoy_is_a_named_chain_with_its_own_code_on_the_ledger()
        {
            Assert.Equal("polygon-amoy", Networks.PolygonAmoy);
            Assert.Equal("polygon-amoy", Networks.ToLedgerCode("POLYGON-AMOY"));
            Assert.Equal("POL", Networks.Chains[Networks.PolygonAmoy].NativeSymbol);
        }

        [Fact]
        public void An_enabled_production_entry_is_not_a_chain()
        {
            // generate.ts lists enabled TESTNET entries with a pool; the port must too.
            var node = System.Text.Json.Nodes.JsonNode.Parse(Networks.NetworksJson())!;
            foreach (var n in node["networks"]!.AsArray())
            {
                if ((string?)n!["canonical"] == "eth") n["enabled"] = true;
            }
            Assert.False(Networks.ChainsFromRegistry(node.ToJsonString()).ContainsKey("eth"));
        }

        [Fact]
        public void ToLedgerCode_matches_TypeScript_including_the_mixed_case_tBNB()
        {
            // If this ever "tidies" to TBNB it is addressing a different asset.
            foreach (var c in Vectors.Section("toLedgerCode").EnumerateArray())
            {
                var input = c.GetProperty("input").GetString()!;
                Assert.Equal(c.GetProperty("expected").GetString(), Networks.ToLedgerCode(input));
            }
        }

        [Fact]
        public void Identity_derivation_matches_TypeScript()
        {
            // The Python port hashed the bare public key rather than
            // key + "identity", producing entirely plausible ids for identities
            // that did not exist. Only these vectors caught it.
            var cases = Vectors.Section("keyTypeAndIdentity");
            Assert.True(cases.GetArrayLength() > 0, "vectors present");

            foreach (var c in cases.EnumerateArray())
            {
                var publicKey = c.GetProperty("publicKey").GetString()!;
                Assert.Equal(c.GetProperty("onWire").GetString(), Keys.OnWirePublicKey(publicKey));
                Assert.Equal(c.GetProperty("identity").GetString(), Keys.ComputeIdentity(publicKey));
            }
        }

        [Fact]
        public void Error_classification_matches_TypeScript_branch_order_included()
        {
            foreach (var c in Vectors.Section("classifyRejectionMessage").EnumerateArray())
            {
                var message = c.GetProperty("message").GetString();
                var actual = ErrorCodes.ToWire(Errors.ClassifyRejectionMessage(message));
                Assert.Equal(c.GetProperty("expected").GetString(), actual);
            }
        }

        [Fact]
        public void RepeatRefusalsParseLikeTypeScript()
        {
            foreach (var c in Vectors.Section("repeatRefusals").EnumerateArray())
            {
                var message = c.GetProperty("message").GetString()!;
                var got = Errors.ParseRepeatRefusal(message);
                var prior = c.GetProperty("prior");

                if (prior.ValueKind == System.Text.Json.JsonValueKind.Null)
                {
                    Assert.Null(got);
                    continue;
                }

                Assert.NotNull(got);
                Assert.Equal(prior.GetProperty("priorUmid").GetString(), got!.Value.PriorUmid);
                Assert.Equal(prior.GetProperty("priorAt").GetString(), got.Value.PriorAt);

                var err = new VarnirException(Errors.ClassifyRejectionMessage(message), message);
                Assert.Equal(VarnirErrorCode.RepeatPayment, err.Code);
                Assert.Equal(prior.GetProperty("priorUmid").GetString(), err.PriorUmid);
                Assert.Equal(prior.GetProperty("priorAt").GetString(), err.PriorAt);
            }
        }

        [Fact]
        public void Every_code_has_a_wire_spelling_and_round_trips()
        {
            // ToWire is a hand-written table, so a new enum member added without
            // a table entry is exactly the kind of omission that would otherwise
            // surface as a runtime throw in a caller's log.
            foreach (VarnirErrorCode code in Enum.GetValues(typeof(VarnirErrorCode)))
            {
                Assert.Equal(code, ErrorCodes.FromWire(ErrorCodes.ToWire(code)));
            }
        }

        [Fact]
        public void Only_NodeUnreachable_is_blindly_retryable()
        {
            // Retrying anything else unchanged just repeats the rejection - and
            // retrying a send rebuilds with a fresh expiry, which is a second
            // payment rather than a retry.
            Assert.True(new VarnirException(VarnirErrorCode.NodeUnreachable, "x").IsRetryable);
            Assert.False(new VarnirException(VarnirErrorCode.InsufficientBalance, "x").IsRetryable);
        }

        [Fact]
        public void An_amount_that_rounds_to_zero_is_refused()
        {
            // A transfer of nothing that looks like it succeeded is worse than an
            // error, so this throws rather than returning "0".
            Assert.Throws<ArgumentException>(() => Amounts.ToRaw("0.1", 0));
        }

        [Fact]
        public void Excess_precision_is_refused_even_when_the_extra_digits_are_zeros()
        {
            Assert.Throws<ArgumentException>(() => Amounts.ToRaw("1.0000001", 6));
        }

        [Fact]
        public void A_negative_amount_is_refused()
        {
            // Direction is which way a transfer goes, not a sign on the number.
            Assert.Throws<ArgumentException>(() => Amounts.ToRaw("-1", 6));
        }

        [Fact]
        public void FromRaw_passes_a_non_numeric_value_through_rather_than_throwing()
        {
            // Display-side: a caller rendering a balance would rather show what
            // the ledger said than crash a page over one unexpected field.
            Assert.Equal("unexpected", Amounts.FromRaw("unexpected", 6));
        }

        [Fact]
        public void An_unknown_chain_throws_rather_than_defaulting()
        {
            Assert.Throws<ArgumentException>(() => Networks.ChainConfig("not-a-chain"));
        }

        [Fact]
        public void The_registry_key_is_upper_case_where_the_ledger_code_is_not()
        {
            // tBNB vs TBNB is the acknowledged inconsistency of core contract
            // 10.2. Both spellings are correct for their own consumer, and
            // swapping one for the other addresses a different asset.
            Assert.Equal("tBNB", Networks.ToLedgerCode("tbnb"));
            Assert.Equal("TBNB", Networks.ToRegistryNetworkKey("tbnb"));
        }

        [Fact]
        public void SamePublicKey_tolerates_hex_case_but_never_folds_base64()
        {
            const string hex = "0x02A1633CAFCC01EBFB6D78E39F687A1F0995C62FC95F51EAD10A02EE0BE551B5DC";
            Assert.True(Keys.SamePublicKey(hex, hex.ToLowerInvariant()));
            Assert.True(Keys.SamePublicKey(hex, hex.Substring(2)));

            // Two post-quantum keys differing only in case are DIFFERENT keys:
            // base64 is case-sensitive. Folding here would report a key as an
            // authority when it is not.
            Assert.False(Keys.SamePublicKey("falcon-512:AAaa", "falcon-512:aaAA"));
        }

        [Fact]
        public void An_untagged_key_is_classical_and_a_tagged_one_is_not()
        {
            Assert.Equal(Keys.Secp256k1, Keys.KeyTypeOf("0xdeadbeef"));
            Assert.Equal(Keys.Falcon512, Keys.KeyTypeOf("falcon-512:AAAA:BBBB"));
            Assert.True(Keys.IsPostQuantum("ml-dsa-65:AAAA"));
            Assert.False(Keys.IsPostQuantum("0xdeadbeef"));
        }
    }
}
