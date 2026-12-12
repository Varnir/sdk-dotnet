using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Direct co-signed swaps: both legs settle, or neither does.
    /// </summary>
    public class SwapTests
    {
        private const string MakerKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private const string TakerKey =
            "0x0000000000000000000000000000000000000000000000000000000000000002";

        private static FakeHttp Reads() => FakeHttp.ByPath(
            ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", @"{""tokens"":{}}"),
            ("/console/stream/", "{}"),
            ("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1},""$streams"":{""new"":[]}}"));

        private static SwapLeg Leg(string identity, string chain, string amount) =>
            new SwapLeg { Identity = identity, Chain = chain, Amount = amount };

        [Fact]
        public async Task A_swap_carries_both_legs_as_inputs()
        {
            using var client = Reads().Client(identity: "maker1", privateKey: MakerKey);
            var swap = await client.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));

            Assert.Equal(
                new[] { "$contract", "$namespace", "$entry", "$i", "$expire" },
                swap.Body.Keys.ToArray());

            var canonical = swap.Canonical();
            Assert.Contains("\"maker\"", canonical);
            Assert.Contains("\"taker\"", canonical);
            // Amounts are scaled to the chain's own decimals: TRX at 6, ETH at 18.
            Assert.Contains("1500000", canonical);
            Assert.Contains("1000000000000000", canonical);
        }

        [Fact]
        public async Task A_swap_between_one_identity_and_itself_is_refused()
        {
            using var client = Reads().Client(identity: "same", privateKey: MakerKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.BuildSwapAsync(
                    Leg("same", "niles", "1"), Leg("same", "sep", "1")));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("two different identities", exception.Message);
        }

        [Fact]
        public async Task A_leg_without_an_identity_is_refused()
        {
            using var client = Reads().Client(privateKey: MakerKey);
            await Assert.ThrowsAsync<VarnirException>(
                () => client.BuildSwapAsync(
                    Leg("", "niles", "1"), Leg("taker1", "sep", "1")));
        }

        [Fact]
        public async Task Both_parties_sign_the_SAME_bytes()
        {
            // The whole basis of a co-signed swap. If the two signed different
            // bytes the ledger would reject one of them, and the failure would
            // name a key rather than the divergence that caused it.
            using var makerClient = Reads().Client(identity: "maker1", privateKey: MakerKey);
            var swap = await makerClient.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));

            var bytesBefore = swap.Canonical();
            makerClient.SignSwap(swap);

            using var takerClient = Reads().Client(identity: "taker1", privateKey: TakerKey);
            takerClient.SignSwap(swap);

            Assert.Equal(bytesBefore, swap.Canonical());
            Assert.Equal(2, swap.Sigs.Count);

            Assert.True(Signing.VerifyPayload(
                bytesBefore, swap.Sigs["maker1"], Signing.PublicKeyForPrivateKey(MakerKey)));
            Assert.True(Signing.VerifyPayload(
                bytesBefore, swap.Sigs["taker1"], Signing.PublicKeyForPrivateKey(TakerKey)));
        }

        [Fact]
        public async Task A_half_signed_swap_is_sent_and_left_to_the_ledger_to_refuse()
        {
            // As the reference does (the submitSwap request vector carries one signature).
            var http = FakeHttp.Always("{\"$umid\":\"u1\",\"$summary\":{\"commit\":1}}");
            using var client = http.Client(identity: "maker1", privateKey: MakerKey);
            var swap = await client.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));
            client.SignSwap(swap);

            Assert.Equal("u1", await client.SubmitSwapAsync(swap));
            Assert.Contains(http.Bodies, b => b.Contains("\"swap\""));
        }

        [Fact]
        public async Task A_fully_signed_swap_submits_the_signed_bytes_unchanged()
        {
            var http = Reads();
            using var makerClient = http.Client(identity: "maker1", privateKey: MakerKey);
            var swap = await makerClient.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));

            var signedBytes = swap.Canonical();
            makerClient.SignSwap(swap);

            using var takerClient = http.Client(identity: "taker1", privateKey: TakerKey);
            takerClient.SignSwap(swap);

            http.Bodies.Clear();
            Assert.Equal("u1", await makerClient.SubmitSwapAsync(swap));

            // The envelope carries the $tx exactly as signed - re-serialising it
            // between signing and sending is how a valid signature becomes an
            // invalid one.
            var submitted = http.Bodies.Single();
            Assert.Contains(signedBytes, submitted);
            Assert.Contains("maker1", submitted);
            Assert.Contains("taker1", submitted);
        }

        [Fact]
        public async Task A_read_client_cannot_sign_a_swap()
        {
            using var client = Reads().Client(identity: "maker1");
            var swap = await client.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));

            var exception = Assert.Throws<VarnirException>(() => client.SignSwap(swap));
            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("private key", exception.Message);
        }

        [Fact]
        public async Task A_swap_envelope_orders_sigs_before_tx_matching_TypeScript()
        {
            // Same rule as Transactions.Envelope - see
            // TransactionsTests.Envelope_orders_sigs_before_tx_matching_TypeScript
            // for why order is pinned here despite not affecting verification.
            // $selfsign never appears on a swap envelope, so there is nothing
            // to (deliberately) leave unasserted here.
            using var client = Reads().Client(identity: "maker1", privateKey: MakerKey);
            var swap = await client.BuildSwapAsync(
                Leg("maker1", "niles", "1.5"), Leg("taker1", "sep", "0.001"));
            client.SignSwap(swap);

            var envelope = swap.Envelope();
            var keys = envelope.Keys.ToArray();
            Assert.True(
                System.Array.IndexOf(keys, "$sigs") < System.Array.IndexOf(keys, "$tx"),
                $"expected $sigs before $tx, got [{string.Join(", ", keys)}]");
        }
    }
}
