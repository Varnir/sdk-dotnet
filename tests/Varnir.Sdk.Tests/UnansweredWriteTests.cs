using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="VarnirException.IsRetryable"/> when nobody answers. A read is
    /// safe to call again. A submitted write is not: a node may have committed
    /// it and lost the reply, and calling again signs a NEW transaction, which
    /// can pay twice. The code stays NodeUnreachable either way. The calls whose
    /// repeat the SDK makes safe itself (OnboardAsync, LeaveTenantAsync,
    /// CreateInvoiceAsync with a retry token) stay retryable.
    /// </summary>
    public class UnansweredWriteTests
    {
        private static readonly string TestKey = "0x" + new string('1', 64);
        private static readonly string Other = new string('e', 64);

        /// <summary>Answers every read with an empty document and loses every POST.</summary>
        private static VarnirClient Client(string? identity = null) =>
            new VarnirClient(
                identity ?? new string('f', 64),
                config: VarnirNetworks.Get().With(
                    contracts: new Dictionary<string, string> { ["tenants"] = new string('d', 64) }),
                privateKey: TestKey,
                http: new HttpClient(new FakeHttp((_, body) => body == null
                    ? (HttpStatusCode.OK, "{}")
                    : throw new HttpRequestException("simulated transport failure"))));

        private static Task<SignedOrder> Order(string maker) => Client(maker).CreateOrderAsync(
            new OrderLeg { Chain = "sep", Amount = "1" }, new OrderLeg { Chain = "niles", Amount = "1" }, 9_999_999_999_999);

        public static IEnumerable<object[]> Calls()
        {
            yield return new object[] { "cancelOrder", false };
            yield return new object[] { "postOrder", false };
            yield return new object[] { "fillOrder", false };
            yield return new object[] { "createScannerInvoice", false };
            yield return new object[] { "leaveTenant", true };
            yield return new object[] { "onboard", true };
        }

        [Theory]
        [MemberData(nameof(Calls))]
        public async Task Only_a_call_that_is_safe_to_repeat_is_retryable(string call, bool retryable)
        {
            using var client = Client();
            var mine = await Order(client.Identity);
            var theirs = await Order(Other);
            var e = await Assert.ThrowsAnyAsync<VarnirException>(() => call switch
            {
                "cancelOrder" => client.CancelOrderAsync(Other),
                "postOrder" => client.PostOrderAsync(mine),
                "fillOrder" => client.FillOrderAsync(theirs),
                "createScannerInvoice" => client.CreateScannerInvoiceAsync(new[] { Other }, "x", "1"),
                "leaveTenant" => client.LeaveTenantAsync(),
                _ => (Task)client.OnboardAsync(),
            });
            Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
            Assert.Equal(retryable, e.IsRetryable);
        }

        /// <summary>
        /// The gateway that did not answer may have booked the order, so the
        /// other one's refusal does not settle it. A 5xx with a JSON body is
        /// no answer either.
        /// </summary>
        [Theory]
        [InlineData("{\"status\":\"fail\",\"error\":\"Malformed order\"}")]
        [InlineData("{\"status\":\"fail\",\"code\":\"plan_limit\",\"limit\":\"openOrders\",\"planId\":\"free\",\"count\":5,\"cap\":5}")]
        [InlineData("{\"status\":\"fail\",\"code\":\"APPROVAL_REQUIRED\",\"error\":\"Order needs approval\"}")]
        public async Task An_order_one_gateway_refused_and_another_did_not_answer_is_unknown(string refusal)
        {
            var order = await Order(new string('f', 64));
            var gateways = VarnirNetworks.Get().Gateways;
            foreach (var lost in new[] { true, false })
            {
                using var client = new VarnirClient(
                    new string('f', 64),
                    config: VarnirNetworks.Get(),
                    privateKey: TestKey,
                    http: new HttpClient(new FakeHttp((request, _) =>
                        request.RequestUri!.ToString().StartsWith(gateways[0]) ? (HttpStatusCode.OK, refusal)
                        : lost ? throw new HttpRequestException("simulated transport failure")
                        : (HttpStatusCode.ServiceUnavailable, "{\"error\":\"upstream\"}"))));
                var e = await Assert.ThrowsAnyAsync<VarnirException>(() => client.PostOrderAsync(order));
                Assert.Equal(VarnirErrorCode.NodeUnreachable, e.Code);
                Assert.False(e.IsRetryable);
                Assert.Contains("may be resting", e.Message);
                // The plan cap and the approval gate stay visible, without deciding the outcome.
                Assert.Equal(
                    refusal.Contains("plan_limit") ? VarnirErrorCode.PlanLimit
                    : refusal.Contains("APPROVAL_REQUIRED") ? VarnirErrorCode.TreasuryGated
                    : (VarnirErrorCode?)null,
                    (e.InnerException as VarnirException)?.Code);
            }
        }

        /// <summary>The proposal names the same order; a refused one leaves the outcome unknown.</summary>
        [Fact]
        public async Task An_order_one_gateway_gates_and_another_loses_is_proposed()
        {
            var first = VarnirNetworks.Get().Gateways[0];
            async Task<(PlacedOrder?, VarnirException?, FakeHttp)> Place(string ledger)
            {
                var http = new FakeHttp((request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (body != null && body.Contains("\"$tx\"")) return (HttpStatusCode.OK, ledger);
                    if (request.RequestUri.AbsolutePath != "/order") return (HttpStatusCode.OK, url.Contains("orders") ? "[]" : "{}");
                    if (!url.StartsWith(first)) throw new HttpRequestException("simulated transport failure");
                    return (HttpStatusCode.OK, "{\"status\":\"fail\",\"code\":\"APPROVAL_REQUIRED\",\"error\":\"Order needs approval\"}");
                });
                using var client = new VarnirClient(
                    new string('f', 64), config: VarnirNetworks.Get(), privateKey: TestKey, http: new HttpClient(http));
                var leg = new OrderLeg { Chain = "niles", Amount = "1" };
                try
                {
                    return (await client.PlaceOrderAsync(leg, leg, 4000000000000), null, http);
                }
                catch (VarnirException e)
                {
                    return (null, e, http);
                }
            }

            var (placed, _, sent) = await Place("{\"$umid\":\"U\",\"$summary\":{\"commit\":1},\"$responses\":[{\"proposal\":\"PROP1\"}]}");
            Assert.Equal("PROP1", placed?.Proposal);
            var proposal = Assert.Single(sent.Bodies, b => b.Contains("\"$tx\""));
            using var tx = JsonDocument.Parse(proposal);
            Assert.Equal("proposeOrder", tx.RootElement.GetProperty("$tx").GetProperty("$entry").GetString());
            Assert.Equal(
                placed!.Signed.Sig,
                tx.RootElement.GetProperty("$tx").GetProperty("$i").GetProperty("maker").GetProperty("sig").GetString());

            var (_, refused, _) = await Place("{\"$umid\":\"U\",\"$summary\":{\"commit\":0,\"errors\":[\"Order already filled or cancelled\"]}}");
            Assert.Equal(VarnirErrorCode.NodeUnreachable, refused?.Code);
            Assert.Contains("may be resting", refused!.Message);
        }
    }
}
