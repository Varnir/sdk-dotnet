using System;
using System.Linq;
using System.Threading.Tasks;
using Activeledger;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Orders: the signed bytes, the dust rule, and price-time ranking.
    /// </summary>
    /// <remarks>
    /// An order's signature is verified <b>in-contract</b> against the maker's
    /// authorities, so the order object's field order is as load-bearing as a
    /// transaction's. Unlike a transaction, though, an order is read back off a
    /// gateway before it is filled — so the round trip through JSON has to
    /// reproduce the maker's bytes exactly, or no order read from a book could
    /// ever be filled.
    /// </remarks>
    public class OrderTests
    {
        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private const string Registry = @"{""tokens"":{}}";

        private static FakeHttp Reads() => FakeHttp.ByPath(
            ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", Registry),
            ("/console/stream/", "{}"));

        private static async Task<SignedOrder> MakeOrderAsync(
            VarnirClient client, string giveAmount = "10", string wantAmount = "5",
            string salt = "0xabcd")
        {
            return await client.CreateOrderAsync(
                new OrderLeg { Chain = "niles", Amount = giveAmount },
                new OrderLeg { Chain = "sep", Amount = wantAmount },
                expireMs: 1800000000000L,
                salt: salt);
        }

        [Fact]
        public async Task An_order_signs_its_own_canonical_bytes_in_a_fixed_field_order()
        {
            using var client = Reads().Client(privateKey: TestKey);
            var order = await MakeOrderAsync(client);

            // The contract re-serialises this exact object to verify the
            // signature and recompute the hash. Reordering is a rejected trade.
            Assert.Equal(
                new[] { "maker", "give", "want", "expire", "salt", "domain" },
                order.Order.Keys.ToArray());

            Assert.True(Signing.VerifyPayload(
                order.Canonical(), order.Sig, Signing.PublicKeyForPrivateKey(TestKey)));
        }

        [Fact]
        public async Task The_same_salt_reproduces_the_same_order_and_hash()
        {
            // The idempotency handle: a retry rebuilds identical bytes, so it is
            // the same order rather than a second one resting alongside the first.
            using var client = Reads().Client(privateKey: TestKey);

            var a = await MakeOrderAsync(client, salt: "0xfeed");
            var b = await MakeOrderAsync(client, salt: "0xfeed");

            Assert.Equal(a.Canonical(), b.Canonical());
            Assert.Equal(a.OrderHash, b.OrderHash);
            Assert.Equal(a.Sig, b.Sig);
        }

        [Fact]
        public async Task A_different_salt_is_a_different_order()
        {
            using var client = Reads().Client(privateKey: TestKey);
            var a = await MakeOrderAsync(client, salt: "0xaaaa");
            var b = await MakeOrderAsync(client, salt: "0xbbbb");
            Assert.NotEqual(a.OrderHash, b.OrderHash);
        }

        [Fact]
        public async Task A_non_hex_salt_is_refused()
        {
            using var client = Reads().Client(privateKey: TestKey);
            await Assert.ThrowsAsync<VarnirException>(() => MakeOrderAsync(client, salt: "not-hex"));
        }

        [Fact]
        public async Task The_order_hash_is_sha256_of_the_canonical_bytes()
        {
            using var client = Reads().Client(privateKey: TestKey);
            var order = await MakeOrderAsync(client);

            using var sha = System.Security.Cryptography.SHA256.Create();
            var expected = BitConverter
                .ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(order.Canonical())))
                .Replace("-", string.Empty).ToLowerInvariant();

            Assert.Equal(expected, order.OrderHash);
        }

        [Fact]
        public async Task An_order_read_back_from_a_book_reproduces_the_signed_bytes()
        {
            // THE round trip that has to hold. A taker fills an order it read
            // from a gateway, and the contract verifies the MAKER's signature
            // over bytes this client rebuilt from JSON. A key reordered or a
            // number retyped on the way through is a fill that cannot settle.
            using var client = Reads().Client(privateKey: TestKey);
            var original = await MakeOrderAsync(client);

            var book = $@"[{{""order"":{original.Canonical()},
                            ""sig"":""{original.Sig}"",
                            ""orderHash"":""{original.OrderHash}"",
                            ""receivedAt"":1}}]";

            var http = FakeHttp.ByPath(("/orders", book));
            using var reader = http.Client();
            var entries = await reader.GetOrderBookAsync();

            Assert.Single(entries);
            Assert.Equal(original.Canonical(), Transactions.Canonical(entries[0].Order));
            Assert.True(Signing.VerifyPayload(
                Transactions.Canonical(entries[0].Order),
                entries[0].Sig!,
                Signing.PublicKeyForPrivateKey(TestKey)));
        }

        // -- fill guards ------------------------------------------------------

        [Fact]
        public async Task A_maker_cannot_fill_its_own_order()
        {
            using var client = Reads().Client(privateKey: TestKey);
            var order = await client.CreateOrderAsync(
                new OrderLeg { Chain = "niles", Amount = "10" },
                new OrderLeg { Chain = "sep", Amount = "5" },
                1800000000000L, "0xabcd");

            // Same client, so maker == taker. The contract rejects this too;
            // refusing up front says so more clearly.
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.FillOrderAsync(order));
            Assert.Contains("your own order", exception.Message);
        }

        [Fact]
        public async Task A_partial_fill_that_would_leave_dust_is_refused()
        {
            // give 10 / want 3: a fill of 1 would pay out 10/3 of a smallest
            // unit. The contract refuses it; so does this, with the arithmetic
            // named rather than a bare rejection.
            var order = OrderOf(maker: "someoneelse", give: "10", want: "3");
            using var client = Reads().Client(privateKey: TestKey);

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.FillOrderAsync(order, fillAmount: "1"));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("dust", exception.Message);
        }

        [Fact]
        public async Task A_partial_fill_that_divides_evenly_is_allowed()
        {
            // give 10 / want 4: a fill of 2 pays out exactly 5.
            var order = OrderOf(maker: "someoneelse", give: "10", want: "4");
            var http = FakeHttp.ByPath(
                ("/console/stream/", "{}"),
                ("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1},""$streams"":{""new"":[]}}"));

            using var client = http.Client(privateKey: TestKey);
            Assert.Equal("u1", await client.FillOrderAsync(order, fillAmount: "2"));
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-5")]
        [InlineData("1.5")]
        [InlineData("abc")]
        public async Task A_malformed_fill_amount_is_refused(string fillAmount)
        {
            var order = OrderOf(maker: "someoneelse", give: "10", want: "4");
            using var client = Reads().Client(privateKey: TestKey);
            await Assert.ThrowsAsync<VarnirException>(
                () => client.FillOrderAsync(order, fillAmount: fillAmount));
        }

        [Fact]
        public async Task A_fill_larger_than_the_order_is_refused()
        {
            var order = OrderOf(maker: "someoneelse", give: "10", want: "4");
            using var client = Reads().Client(privateKey: TestKey);

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.FillOrderAsync(order, fillAmount: "5"));
            Assert.Contains("exceeds", exception.Message);
        }

        [Fact]
        public async Task An_omitted_minReceive_leaves_the_taker_input_unchanged()
        {
            // minReceive is appended only when supplied, so a fill without one
            // is byte-for-byte what a build from before the option existed
            // produced. Asserted on the wire, since that is what gets signed.
            var order = OrderOf(maker: "someoneelse", give: "10", want: "4");
            var http = FakeHttp.ByPath(
                ("/console/stream/", "{}"),
                ("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1},""$streams"":{""new"":[]}}"));

            using var client = http.Client(privateKey: TestKey);
            await client.FillOrderAsync(order, fillAmount: "2");

            var submitted = http.Bodies.Single();
            Assert.DoesNotContain("minReceive", submitted);

            http.Bodies.Clear();
            await client.FillOrderAsync(order, fillAmount: "2", minReceive: "5");
            Assert.Contains("minReceive", http.Bodies.Single());
        }

        [Fact]
        public async Task Two_orders_from_the_same_identity_cannot_be_matched()
        {
            var a = OrderOf(maker: "same", give: "10", want: "4");
            var b = OrderOf(maker: "same", give: "4", want: "10");

            using var client = Reads().Client(privateKey: TestKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.MatchOrdersAsync(a, b));
            Assert.Contains("self-trade", exception.Message);
        }

        // -- market order -----------------------------------------------------

        [Fact]
        public async Task A_market_order_takes_the_best_rate_not_the_first_seen()
        {
            // Two crossing makers. The second gives more per unit spent, so it
            // must be chosen despite resting later - price beats time, and time
            // only breaks ties.
            var book = Book(
                (maker: "m1", give: "100", want: "100", receivedAt: 1),
                (maker: "m2", give: "300", want: "100", receivedAt: 2));

            var http = FakeHttp.ByPath(
                ("/orders", book),
                ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", Registry),
                ("/console/stream/", "{}"),
                ("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1},""$streams"":{""new"":[]}}"));

            using var client = http.Client(privateKey: TestKey);
            var result = await client.MarketOrderAsync(
                new OrderLeg { Chain = "sep", Amount = "0.0000000000000001" },
                wantNetwork: "niles");

            Assert.Single(result.Fills);
            // 300 back for 100 spent - the better maker.
            Assert.Equal("300", result.ReceivedWant);
            Assert.Equal("100", result.SpentGive);
        }

        [Fact]
        public async Task A_market_order_with_no_crossing_liquidity_says_so()
        {
            var http = FakeHttp.ByPath(
                ("/orders", "[]"),
                ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", Registry),
                ("/console/stream/", "{}"));

            using var client = http.Client(privateKey: TestKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.MarketOrderAsync(
                    new OrderLeg { Chain = "sep", Amount = "0.0000000000000001" }, "niles"));

            Assert.Equal(VarnirErrorCode.NotFound, exception.Code);
            Assert.Contains("no crossing liquidity", exception.Message);
        }

        [Fact]
        public async Task An_unsigned_book_entry_cannot_be_filled_and_says_why()
        {
            // A gateway that carries an order without the maker's signature has
            // given us something unfillable. Reporting "no liquidity" would send
            // a caller looking in the wrong place.
            var book = Book((maker: "m1", give: "100", want: "100", receivedAt: 1))
                .Replace("\"sig\":\"deadbeef\"", "\"sig\":null");

            var http = FakeHttp.ByPath(
                ("/orders", book),
                ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", Registry),
                ("/console/stream/", "{}"));

            using var client = http.Client(privateKey: TestKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.MarketOrderAsync(
                    new OrderLeg { Chain = "sep", Amount = "0.0000000000000001" }, "niles"));

            Assert.Contains("no maker signature", exception.Message);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(10000)]
        [InlineData(20000)]
        public async Task An_out_of_range_slippage_is_refused(int bps)
        {
            using var client = Reads().Client(privateKey: TestKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.MarketOrderAsync(
                    new OrderLeg { Chain = "sep", Amount = "1" }, "niles", null, bps));
            Assert.Contains("maxSlippageBps", exception.Message);
        }

        [Fact]
        public void A_token_address_normalises_the_same_way_the_registry_keys_it()
        {
            // If this disagreed with minigate, every deposit of that token would
            // miss its registry entry in silence.
            Assert.Equal("abcdef", VarnirClient.NormaliseTokenAddress("0xABCDEF"));
            Assert.Equal("abcdef", VarnirClient.NormaliseTokenAddress("  0xabcdef  "));
            // A Tron hex address: the 41 prefix goes only at the full length.
            Assert.Equal(
                new string('a', 40),
                VarnirClient.NormaliseTokenAddress("41" + new string('A', 40)));
            Assert.Equal("41abc", VarnirClient.NormaliseTokenAddress("41abc"));
        }

        // -- fixtures ---------------------------------------------------------

        private static SignedOrder OrderOf(string maker, string give, string want)
        {
            var giveLeg = new JsonObject();
            giveLeg.Set("network", "TRX-NILE");
            giveLeg.Set("token", "#native");
            giveLeg.Set("amount", give);

            var wantLeg = new JsonObject();
            wantLeg.Set("network", "SEP");
            wantLeg.Set("token", "#native");
            wantLeg.Set("amount", want);

            var domain = new JsonObject();
            domain.Set("namespace", "varnir");
            domain.Set("contract", "swapcontract");

            var order = new JsonObject();
            order.Set("maker", maker);
            order.Set("give", giveLeg);
            order.Set("want", wantLeg);
            order.Set("expire", 1800000000000L);
            order.Set("salt", "0xabcd");
            order.Set("domain", domain);

            return new SignedOrder(order, "deadbeef", "hash-" + maker + give + want);
        }

        private static string Book(
            params (string Maker, string Give, string Want, long ReceivedAt)[] orders)
        {
            var rows = orders.Select(o =>
            {
                var order = OrderOf(o.Maker, o.Give, o.Want);
                return $@"{{""order"":{order.Canonical()},""sig"":""deadbeef"",
                           ""orderHash"":""{order.OrderHash}"",""receivedAt"":{o.ReceivedAt}}}";
            });
            return "[" + string.Join(",", rows) + "]";
        }
    }
}
