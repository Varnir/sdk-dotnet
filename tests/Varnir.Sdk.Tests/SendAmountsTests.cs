using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="VarnirClient.SendAsync"/> and
    /// <see cref="VarnirClient.TransferOnLedgerAsync"/> take a HUMAN DECIMAL
    /// amount string, exactly like the TypeScript reference
    /// (the TypeScript SDK's <c>src/varnir-client.ts</c>
    /// <c>send</c>/<c>transferOnLedger</c>, and <c>toRawAmount</c> in
    /// <c>networks.ts</c>).
    /// </summary>
    /// <remarks>
    /// Decimals come from the chain's native decimals (for the chain's own
    /// asset) or from the on-ledger token registry (for a token) - never
    /// guessed, and refused outright when the registry does not describe the
    /// token.
    /// <para>
    /// Scaling happens EXACTLY ONCE per call. <see cref="VarnirClient.SendAsync"/>'s
    /// ledger route delegates to <see cref="VarnirClient.TransferOnLedgerAsync"/>
    /// with the caller's original decimal amount untouched - scaling only
    /// inside <see cref="VarnirClient.TransferOnLedgerAsync"/> - so a decimal
    /// amount must not be scaled a second time on that path.
    /// </para>
    /// </remarks>
    public class SendAmountsTests
    {
        private const string OwnIdentity = "id0";
        private static readonly string RecipientIdentity = new string('f', 64);
        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        //: The testnet token registry's own stream id (see NetworkConfig.Testnet).
        private const string Registry = "cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0";
        //: 40 hex chars, no 0x - a registry token address, described at 6 decimals.
        private const string TokenAddress = "9b28202c90af764ffa36279857a6d7cd928bb06c";

        private const string RegistryDoc =
            @"{""tokens"":{""TRX-NILE"":{""" + TokenAddress + @""":{""symbol"":""USDT"",""decimals"":6}}}}";

        /// <summary>Captures every submitted <c>$tx</c> - what actually goes on the wire.</summary>
        private sealed class Capture
        {
            internal FakeHttp Http { get; }
            internal List<JsonElement> Sent { get; } = new List<JsonElement>();

            internal Capture()
            {
                var sent = Sent;
                Http = new FakeHttp((request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (url.Contains(Registry))
                    {
                        return (HttpStatusCode.OK, RegistryDoc);
                    }
                    if (body != null && body.Contains("$tx"))
                    {
                        using var document = JsonDocument.Parse(body);
                        sent.Add(document.RootElement.Clone().GetProperty("$tx"));
                        return (
                            HttpStatusCode.OK,
                            $@"{{""$umid"":""umid-{sent.Count}"",""$summary"":{{""total"":3,""vote"":3,""commit"":1}}}}");
                    }
                    // Any other read (a wallet-by-address lookup, a proposal
                    // check) - benign for these tests, which drive
                    // settlement='l1'/'ledger' or an identity `to` directly.
                    return (HttpStatusCode.OK, "{}");
                });
            }

            internal VarnirClient Client() => Http.Client(OwnIdentity, TestKey);
        }

        [Fact]
        public async Task Native_amount_is_scaled_by_the_chains_own_decimals()
        {
            // '0.001' on Sepolia (18dp) -> raw 1000000000000000, exactly the
            // TS reference's own worked example.
            var cap = new Capture();
            await cap.Client().SendAsync("sep", "0.001", "0x000000000000000000000000000000000000dead", settlement: Settlement.L1);

            Assert.Equal(
                "1000000000000000",
                cap.Sent[0].GetProperty("$i").GetProperty("owner").GetProperty("amount").GetString());
        }

        [Fact]
        public async Task A_registry_token_amount_is_scaled_by_its_own_decimals()
        {
            // A registry token at 6 decimals: '2.5' -> '2500000', not the
            // chain's own native decimals.
            var cap = new Capture();
            await cap.Client().TransferOnLedgerAsync(
                "niles", "2.5", RecipientIdentity, token: $"0x{TokenAddress}");

            var tx = cap.Sent[0];
            Assert.Equal("2500000", tx.GetProperty("$i").GetProperty("owner").GetProperty("amount").GetString());
            Assert.Equal(TokenAddress, tx.GetProperty("$i").GetProperty("owner").GetProperty("token").GetString());
        }

        [Fact]
        public async Task More_fraction_digits_than_the_asset_supports_are_refused()
        {
            // Niles' native asset is 6dp - a 7th fraction digit can't be
            // represented and must not be silently truncated.
            var cap = new Capture();
            var exception = await Assert.ThrowsAsync<ArgumentException>(
                () => cap.Client().SendAsync("niles", "1.1234567", "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH", settlement: Settlement.L1));

            Assert.Contains("decimal places", exception.Message);
            Assert.Empty(cap.Sent);
        }

        [Fact]
        public async Task An_amount_that_rounds_to_zero_is_refused()
        {
            var cap = new Capture();
            var exception = await Assert.ThrowsAsync<ArgumentException>(
                () => cap.Client().TransferOnLedgerAsync(
                    "niles", "0", RecipientIdentity, token: $"0x{TokenAddress}"));

            Assert.Contains("rounds to zero", exception.Message);
            Assert.Empty(cap.Sent);
        }

        [Fact]
        public async Task A_token_absent_from_the_registry_is_refused_rather_than_misscaled()
        {
            var cap = new Capture();
            var unknown = "0x" + new string('a', 40);

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => cap.Client().SendAsync("niles", "1", "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH", token: unknown, settlement: Settlement.L1));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("not in the token registry for niles", exception.Message);
            Assert.Contains("decimals are unknown", exception.Message);
            Assert.Empty(cap.Sent);
        }

        [Fact]
        public async Task Sends_ledger_route_scales_the_decimal_amount_exactly_once()
        {
            // send() routed to TransferOnLedgerAsync() must forward the
            // ORIGINAL decimal amount, not something already scaled - else
            // this would be scaled twice and the raw value would be wildly
            // wrong (or refused outright as 'not a plain decimal').
            var cap = new Capture();
            var result = await cap.Client().SendAsync("sep", "0.001", RecipientIdentity);

            Assert.Single(cap.Sent);
            Assert.Equal(
                "1000000000000000",
                cap.Sent[0].GetProperty("$i").GetProperty("owner").GetProperty("amount").GetString());
            Assert.Equal("ledger", result.SettledOn);
        }
    }
}
