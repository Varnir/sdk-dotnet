using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="VarnirClient.SendAsync"/> routes by <see cref="Settlement"/>:
    /// it settles on the ledger (no L1 gas) when <c>to</c> is a Varnir
    /// identity, or an address of a Varnir wallet the ledger can still
    /// credit; otherwise it takes (or, under <see cref="Settlement.Ledger"/>,
    /// always takes) the pre-existing L1 withdrawal path.
    /// </summary>
    /// <remarks>
    /// Ported from the TypeScript reference's
    /// the TypeScript SDK's <c>test/send-routing.test.ts</c> - these are the
    /// same 8 cases the task brief enumerates, stubbing HTTP the way this
    /// SDK's other client tests do (<see cref="FakeHttp"/>).
    /// <para>
    /// One deliberate deviation from the brief's literal text, same as the
    /// reference: the L1 path's transaction carries <c>$entry: "sign"</c>, not
    /// <c>"presign"</c> - the contract's own <c>vote()</c> rewrites it to
    /// <c>presign</c> server-side, and this asserts what the client actually
    /// sends.
    /// </para>
    /// </remarks>
    public class SendRoutingTests
    {
        private const string OwnIdentity = "id0";
        private static readonly string RecipientIdentity = new string('f', 64);
        private const string Chain = "niles";

        /// <summary>
        /// Routes fetches the same way the TypeScript reference's own
        /// <c>capture()</c> stub does:
        ///  - <c>GET .../wallets/by-address/...</c> -&gt; the configured lookup
        ///    (default: a 404, "not a Varnir address").
        ///  - Any other GET (registry, <c>/orders</c>, <c>/console/stream/...</c>)
        ///    -&gt; a benign empty object, so a proposal check or token lookup
        ///    steps aside without throwing.
        ///  - A POST carrying <c>$tx</c> -&gt; captured in <see cref="Sent"/>;
        ///    answered by <paramref name="postResponder"/> when given, else a
        ///    fresh <c>$umid</c>.
        /// </summary>
        private sealed class Capture
        {
            internal FakeHttp Http { get; }
            internal List<JsonElement> Sent { get; } = new List<JsonElement>();
            private int _lookupCalls;
            internal int LookupCalls => _lookupCalls;

            internal Capture(
                int lookupStatus = 404,
                string? lookupBody = null,
                bool lookupNetworkError = false,
                Func<JsonElement, int, (int Commit, string[]? Errors)?>? postResponder = null)
            {
                lookupBody ??= @"{""status"":404,""error"":""not found""}";
                var sent = Sent;

                Http = new FakeHttp((request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (url.Contains("/wallets/by-address/"))
                    {
                        _lookupCalls++;
                        if (lookupNetworkError)
                        {
                            throw new HttpRequestException("gateway down (simulated)");
                        }
                        return ((HttpStatusCode)lookupStatus, lookupBody);
                    }

                    if (body != null && body.Contains("$tx"))
                    {
                        using var document = JsonDocument.Parse(body);
                        var tx = document.RootElement.Clone();
                        sent.Add(tx);
                        var rejected = postResponder?.Invoke(tx, sent.Count);
                        if (rejected != null)
                        {
                            var errorsJson = rejected.Value.Errors is null
                                ? "null"
                                : JsonSerializer.Serialize(rejected.Value.Errors);
                            return (
                                HttpStatusCode.OK,
                                $@"{{""$umid"":""u-{sent.Count}"",""$summary"":{{""commit"":{rejected.Value.Commit},""errors"":{errorsJson}}}}}");
                        }
                        return (
                            HttpStatusCode.OK,
                            $@"{{""$umid"":""umid-{sent.Count}"",""$summary"":{{""total"":3,""vote"":3,""commit"":1}}}}");
                    }

                    return (HttpStatusCode.OK, @"{""tokens"":{}}");
                });
            }

            internal VarnirClient Client() => Http.Client(OwnIdentity, TestKey);
        }

        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private static JsonElement? TxOf(Capture cap, int index) =>
            cap.Sent.Count > index ? cap.Sent[index].GetProperty("$tx") : (JsonElement?)null;

        // --- Case 1: `to` is a 64-hex identity - settles on the ledger, no lookup. ---
        [Fact]
        public async Task Case1_An_identity_recipient_settles_on_the_ledger_without_a_lookup()
        {
            var cap = new Capture();
            var result = await cap.Client().SendAsync(Chain, "1", RecipientIdentity);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("transfer", tx.GetProperty("$entry").GetString());
            Assert.Equal(RecipientIdentity, tx.GetProperty("$o").GetProperty("to").GetProperty("$stream").GetString());
            Assert.False(tx.GetProperty("$o").GetProperty("to").TryGetProperty("wallet", out _));
            Assert.Equal(0, cap.LookupCalls);
            Assert.Equal("ledger", result.SettledOn);
        }

        // --- Case 2: `to` is an address that resolves to a Varnir wallet. ---
        [Fact]
        public async Task Case2_A_resolvable_address_settles_on_the_ledger()
        {
            var cap = new Capture(lookupStatus: 200, lookupBody: @"{""id"":""W"",""owner"":""B""}");
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
            var result = await cap.Client().SendAsync(Chain, "1", address);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("transfer", tx.GetProperty("$entry").GetString());
            var to = tx.GetProperty("$o").GetProperty("to");
            Assert.Equal("B", to.GetProperty("$stream").GetString());
            Assert.Equal("W", to.GetProperty("wallet").GetString());
            Assert.Equal(address, tx.GetProperty("$i").GetProperty("owner").GetProperty("toAddress").GetString());
            Assert.Equal("ledger", result.SettledOn);
        }

        // --- Case 3: the lookup 404s - falls back to the pre-existing L1 path. ---
        [Fact]
        public async Task Case3_A_404_lookup_takes_the_L1_path()
        {
            var cap = new Capture(lookupStatus: 404);
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
            var result = await cap.Client().SendAsync(Chain, "1", address);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("sign", tx.GetProperty("$entry").GetString());
            Assert.Equal(address, tx.GetProperty("$i").GetProperty("owner").GetProperty("to").GetString());
            Assert.Equal("l1", result.SettledOn);
        }

        // --- Case 4: the lookup resolves to an unassigned pool wallet (owner: null) - L1 path. ---
        [Fact]
        public async Task Case4_An_unassigned_pool_wallet_takes_the_L1_path()
        {
            var cap = new Capture(lookupStatus: 200, lookupBody: @"{""owner"":null}");
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
            var result = await cap.Client().SendAsync(Chain, "1", address);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("sign", tx.GetProperty("$entry").GetString());
            Assert.Equal("l1", result.SettledOn);
        }

        // --- Case 5: settlement L1 skips the lookup entirely, even for a resolvable address. ---
        [Fact]
        public async Task Case5_Settlement_L1_skips_the_lookup_even_for_a_resolvable_address()
        {
            var cap = new Capture(lookupStatus: 200, lookupBody: @"{""id"":""W"",""owner"":""B""}");
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
            var result = await cap.Client().SendAsync(
                Chain, "1", address, settlement: Settlement.L1);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("sign", tx.GetProperty("$entry").GetString());
            Assert.Equal(0, cap.LookupCalls);
            Assert.Equal("l1", result.SettledOn);
        }

        // --- Case 6: settlement Ledger with a 404 lookup - refuses, sends nothing. ---
        [Fact]
        public async Task Case6_Settlement_Ledger_with_no_route_refuses_and_sends_nothing()
        {
            var cap = new Capture(lookupStatus: 404);
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => cap.Client().SendAsync(Chain, "1", address, settlement: Settlement.Ledger));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Equal(
                $"{address} is not a Varnir identity or wallet on {Chain}, and settlement 'ledger' does not allow L1",
                exception.Message);
            Assert.Empty(cap.Sent);
        }

        // --- Case 7: the lookup itself fails (network error, not a 404). ---
        [Fact]
        public async Task Case7a_Auto_falls_back_to_L1_when_the_lookup_itself_fails()
        {
            var cap = new Capture(lookupNetworkError: true);
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
            var result = await cap.Client().SendAsync(Chain, "1", address);

            var tx = TxOf(cap, 0)!.Value;
            Assert.Equal("sign", tx.GetProperty("$entry").GetString());
            Assert.Equal("l1", result.SettledOn);
        }

        [Fact]
        public async Task Case7b_Settlement_Ledger_rethrows_a_lookup_outage_instead_of_falling_back()
        {
            var cap = new Capture(lookupNetworkError: true);
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";

            await Assert.ThrowsAnyAsync<Exception>(
                () => cap.Client().SendAsync(Chain, "1", address, settlement: Settlement.Ledger));

            Assert.Empty(cap.Sent);
        }

        // --- Case 8: the address resolves, but the wallet's owner was recovered. ---
        [Fact]
        public async Task Case8a_Auto_falls_back_to_L1_when_the_owner_was_recovered()
        {
            var newIdentity = new string('c', 64);
            var cap = new Capture(
                lookupStatus: 200,
                lookupBody: @"{""id"":""W"",""owner"":""B""}",
                postResponder: (tx, callIndex) => callIndex == 1
                    ? (0, new[] { $"Identity recovered - new identity is {newIdentity}" })
                    : ((int, string[]?)?)null);
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";

            var result = await cap.Client().SendAsync(Chain, "1", address);

            Assert.Equal(2, cap.Sent.Count);
            Assert.Equal("transfer", TxOf(cap, 0)!.Value.GetProperty("$entry").GetString());
            Assert.Equal("sign", TxOf(cap, 1)!.Value.GetProperty("$entry").GetString());
            Assert.Equal("l1", result.SettledOn);
        }

        [Fact]
        public async Task Case8b_Settlement_Ledger_rethrows_the_recovered_identity_refusal()
        {
            var newIdentity = new string('c', 64);
            var cap = new Capture(
                lookupStatus: 200,
                lookupBody: @"{""id"":""W"",""owner"":""B""}",
                postResponder: (tx, callIndex) =>
                    (0, new[] { $"Identity recovered - new identity is {newIdentity}" }));
            const string address = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";

            var exception = await Assert.ThrowsAnyAsync<Exception>(
                () => cap.Client().SendAsync(Chain, "1", address, settlement: Settlement.Ledger));

            Assert.Contains("Identity recovered", exception.Message);
            Assert.Single(cap.Sent);
        }
    }
}
