using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance for node failover: <see cref="Transport.SendToAnyNodeAsync"/>
    /// must reach the same outcome as the TypeScript reference for a scripted
    /// sequence of node answers.
    /// </summary>
    /// <remarks>
    /// <c>failover.json</c> is generated FROM <c>@varnir/chain-client</c> by
    /// <c>generate-failover.ts</c>. The point of <c>AfterTransportFailure</c> is
    /// the replay-crash hazard: a rejection that follows a lost reply may mean
    /// an earlier node already committed, so the caller must not treat it as a
    /// clean refusal safe to edit and retry.
    /// </remarks>
    public class FailoverVectorTests
    {
        public static IEnumerable<object[]> Cases()
        {
            foreach (var c in Vectors.FailoverCases.EnumerateArray())
            {
                yield return new object[] { c.GetProperty("name").GetString()!, c.Clone() };
            }
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public async System.Threading.Tasks.Task Matches_TypeScript(string name, JsonElement c)
        {
            Assert.False(string.IsNullOrEmpty(name), "vector case name");
            var answers = c.GetProperty("answers").EnumerateArray()
                .Select(a =>
                {
                    var kind = a.GetProperty("kind").GetString()!;
                    var json = kind == "body" ? a.GetProperty("body").GetRawText()
                        : a.TryGetProperty("text", out var text) ? text.GetString() : null;
                    int? status = kind == "body" && a.TryGetProperty("status", out var s) ? s.GetInt32() : null;
                    return (kind, json, status);
                })
                .ToArray();

            var http = FakeHttp.Sequence(answers);
            using var transport = new Transport(new HttpClient(http));
            var nodes = Enumerable.Range(0, answers.Length).Select(n => $"http://node{n}.test").ToArray();
            var expected = c.GetProperty("expected");

            switch (expected.GetProperty("outcome").GetString())
            {
                case "committed":
                {
                    var result = await transport.SendToAnyNodeAsync(nodes, "{}");
                    var expectedUmid = expected.GetProperty("umid");
                    if (expectedUmid.ValueKind == JsonValueKind.Null)
                    {
                        Assert.False(result.TryGetProperty("$umid", out _));
                    }
                    else
                    {
                        Assert.Equal(expectedUmid.GetString(), result.GetProperty("$umid").GetString());
                    }
                    break;
                }
                case "rejection":
                {
                    var exception = await Assert.ThrowsAsync<LedgerRejectionException>(
                        () => transport.SendToAnyNodeAsync(nodes, "{}"));
                    Assert.Equal(
                        ErrorCodes.FromWire(expected.GetProperty("code").GetString()!),
                        exception.Code);
                    Assert.Equal(
                        expected.GetProperty("afterTransportFailure").GetBoolean(),
                        exception.AfterTransportFailure);
                    var priorUmid = expected.GetProperty("priorUmid");
                    if (priorUmid.ValueKind == JsonValueKind.Null)
                    {
                        Assert.Null(exception.PriorUmid);
                    }
                    else
                    {
                        Assert.Equal(priorUmid.GetString(), exception.PriorUmid);
                    }
                    Assert.Equal(expected.GetProperty("umid").GetString(), exception.Umid);
                    if (expected.TryGetProperty("errors", out var given))
                    {
                        // null: the node gave no error, so the message is this SDK's own.
                        var errors = given.ValueKind == JsonValueKind.Null
                            ? new[] { exception.Message }
                            : given.EnumerateArray().Select(e => e.GetString()!).ToArray();
                        Assert.Equal(errors, exception.LedgerErrors);
                        Assert.Equal(expected.GetProperty("message").GetString() ?? exception.Message, exception.Message);
                    }
                    break;
                }
                default:
                {
                    var exception = await Assert.ThrowsAsync<VarnirException>(
                        () => transport.SendToAnyNodeAsync(nodes, "{}"));
                    Assert.Equal(
                        ErrorCodes.FromWire(expected.GetProperty("code").GetString()!),
                        exception.Code);
                    Assert.Equal(expected.GetProperty("retryable").GetBoolean(), exception.IsRetryable);
                    break;
                }
            }

            // Exactly as many node requests as the reference: a rejection
            // stops the loop, so its bytes are never replayed to another node.
            Assert.Equal(expected.GetProperty("calls").GetInt32(), http.Requests.Count);
        }

        public static IEnumerable<object[]> MarketOrders()
        {
            foreach (var c in Vectors.MarketOrderCases.EnumerateArray())
            {
                yield return new object[] { c.GetProperty("name").GetString()!, c.Clone() };
            }
        }

        /// <summary>
        /// After a lost reply, "already filled" can be about our own fill: a
        /// fill of the next order would pay twice.
        /// </summary>
        [Theory]
        [MemberData(nameof(MarketOrders))]
        public async System.Threading.Tasks.Task A_market_order_matches_TypeScript(string name, JsonElement c)
        {
            Assert.False(string.IsNullOrEmpty(name), "vector case name");
            var answers = c.GetProperty("answers").EnumerateArray().ToArray();
            var book = c.GetProperty("book").GetRawText();
            var expected = c.GetProperty("expected");
            var calls = 0;
            var http = new FakeHttp((_, body) =>
            {
                if (body == null) return (HttpStatusCode.OK, book);
                var answer = answers[calls++];
                if (answer.GetProperty("kind").GetString() == "transport")
                {
                    throw new HttpRequestException("simulated transport failure");
                }
                return (HttpStatusCode.OK, answer.GetProperty("body").GetRawText());
            });
            using var client = http.Client(
                privateKey: "0x" + new string('1', 64));
            var give = new OrderLeg
            {
                Chain = c.GetProperty("give").GetProperty("chain").GetString()!,
                Amount = c.GetProperty("give").GetProperty("amount").GetString()!,
            };
            var wantNetwork = c.GetProperty("wantNetwork").GetString()!;

            if (expected.GetProperty("outcome").GetString() == "committed")
            {
                var result = await client.MarketOrderAsync(give, wantNetwork);
                Assert.Equal(
                    (expected.GetProperty("umid").GetString()!, expected.GetProperty("orderHash").GetString()!),
                    Assert.Single(result.Fills));
            }
            else if (expected.GetProperty("outcome").GetString() == "error")
            {
                var exception = await Assert.ThrowsAsync<VarnirException>(
                    () => client.MarketOrderAsync(give, wantNetwork));
                Assert.Equal(ErrorCodes.FromWire(expected.GetProperty("code").GetString()!), exception.Code);
                Assert.Equal(expected.GetProperty("retryable").GetBoolean(), exception.IsRetryable);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<LedgerRejectionException>(
                    () => client.MarketOrderAsync(give, wantNetwork));
                Assert.Equal(ErrorCodes.FromWire(expected.GetProperty("code").GetString()!), exception.Code);
                Assert.Equal(expected.GetProperty("afterTransportFailure").GetBoolean(), exception.AfterTransportFailure);
                Assert.Equal(expected.GetProperty("message").GetString(), exception.Message);
            }
            Assert.Equal(expected.GetProperty("calls").GetInt32(), calls);
        }
    }
}
