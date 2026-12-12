using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance for read-after-write: reading back the
    /// streams a committed transaction created, through lagging and failing
    /// gateways.
    /// </summary>
    /// <remarks>
    /// <c>readback.json</c> is generated FROM <c>@varnir/chain-client</c> by
    /// <c>generate-readback.ts</c>. Answers go through the HTTP handler, so
    /// the real gateway walk runs: a <c>transport</c> answer throws
    /// <see cref="HttpRequestException"/> and the walk moves to the next
    /// gateway. A stream that never appears must be <c>OutcomeUnknown</c>
    /// carrying the committed umid - never <c>NotFound</c>, which a caller
    /// reads as "nothing happened" and resends.
    /// </remarks>
    public class ReadbackVectorTests
    {
        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private static readonly Regex StreamRead =
            new Regex(@"^http://gate(\d)\.invalid/console/stream/([^/?]+)$", RegexOptions.Compiled);

        public static IEnumerable<object[]> Cases()
        {
            foreach (var c in Vectors.ReadbackCases.EnumerateArray())
            {
                yield return new object[] { c.GetProperty("name").GetString()!, c.Clone() };
            }
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public async Task Matches_TypeScript(string name, JsonElement c)
        {
            var umid = c.GetProperty("umid").GetString()!;
            var created = c.GetProperty("created").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var queues = c.GetProperty("answers").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(a => a.Clone()).ToList());
            var readGateways = new Dictionary<string, List<int>>();
            var sent = 0;

            var commit = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["$umid"] = umid,
                ["$summary"] = new Dictionary<string, int> { ["commit"] = 1 },
                ["$streams"] = new Dictionary<string, object> { ["new"] = created.Select(id => new { id }).ToArray() },
            });
            var http = new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                // Tag-free tenancy fees (plan B7): the transfer first reads this identity's own stream from the
                // ledger node (POST /a/stream); not found here, so it goes untagged as these vectors record.
                if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/a/stream", StringComparison.Ordinal))
                {
                    return (HttpStatusCode.OK, "[]");
                }
                if (request.Method == HttpMethod.Post)
                {
                    sent++;
                    return (HttpStatusCode.OK, commit);
                }
                var match = StreamRead.Match(url);
                if (!match.Success) return (HttpStatusCode.OK, @"{""tokens"":{}}");
                var id = match.Groups[2].Value;
                if (!readGateways.TryGetValue(id, out var list)) readGateways[id] = list = new List<int>();
                list.Add(int.Parse(match.Groups[1].Value));
                var queue = queues.TryGetValue(id, out var q) ? q : new List<JsonElement>();
                JsonElement? answer = queue.Count == 0 ? null : queue[0];
                if (queue.Count > 1) queue.RemoveAt(0);
                var kind = answer?.GetProperty("kind").GetString() ?? "notFound";
                return kind switch
                {
                    "transport" => throw new HttpRequestException("connection refused (simulated)"),
                    "doc" => (HttpStatusCode.OK, answer!.Value.GetProperty("body").GetRawText()),
                    _ => (HttpStatusCode.OK, @"{""error"":""Stream not found""}"),
                };
            });

            var testnet = VarnirNetworks.Get();
            var gateways = Enumerable.Range(0, c.GetProperty("gateways").GetInt32())
                .Select(i => $"http://gate{i}.invalid").ToArray();
            var config = new NetworkConfig(
                testnet.Name, testnet.Label, new[] { "http://node.invalid" }, gateways, testnet.ApiBaseUrl,
                testnet.Namespace, testnet.Contracts, testnet.TokenRegistryStream, testnet.Chains);
            using var client = new VarnirClient("id0", config: config, privateKey: TestKey, http: new HttpClient(http));
            client.CreatedStreamRetryDelays = Enumerable.Repeat(TimeSpan.Zero, 5).ToArray();

            var expected = c.GetProperty("expected");
            SendResult? result = null;
            VarnirException? error = null;
            try
            {
                result = await client.TransferOnLedgerAsync("niles", "1.5", new string('f', 64));
            }
            catch (VarnirException e)
            {
                error = e;
            }

            if (expected.GetProperty("outcome").GetString() == "OUTCOME_UNKNOWN")
            {
                Assert.Null(result);
                Assert.NotNull(error);
                Assert.Equal(VarnirErrorCode.OutcomeUnknown, error!.Code);
                Assert.Equal(expected.GetProperty("committedUmid").GetString(), error.CommittedUmid);
                Assert.False(error.IsRetryable);
            }
            else
            {
                Assert.Null(error);
                var held = expected.GetProperty("outcome").GetString() == "held";
                Assert.Equal(held, result!.Held);
                Assert.Equal(
                    expected.TryGetProperty("proposalId", out var p) ? p.GetString() : null,
                    result.Proposal?.Id);
            }
            foreach (var reads in expected.GetProperty("reads").EnumerateObject())
            {
                Assert.Equal(reads.Value.GetInt32(), readGateways.TryGetValue(reads.Name, out var r) ? r.Count : 0);
            }
            foreach (var want in expected.GetProperty("readGateways").EnumerateObject())
            {
                Assert.Equal(
                    want.Value.EnumerateArray().Select(v => v.GetInt32()).ToArray(),
                    readGateways.TryGetValue(want.Name, out var r) ? r.ToArray() : Array.Empty<int>());
            }
            Assert.Equal(1, sent);
        }

        /// <summary>
        /// A caller's deadline that expires during the read-back must still end
        /// in <see cref="OutcomeUnknownException"/> with the committed umid - never
        /// a bare <see cref="OperationCanceledException"/>, which reads as a
        /// timeout to retry and would pay twice. Driven from the vector case whose
        /// proposal lags, with the backoff lengthened so the deadline lands
        /// mid-read-back.
        /// </summary>
        [Fact]
        public async Task A_deadline_during_the_read_back_is_OutcomeUnknown_not_a_timeout()
        {
            var c = Vectors.ReadbackCases.EnumerateArray()
                .Single(e => e.GetProperty("name").GetString() == "held-behind-two-lagging-reads");
            var umid = c.GetProperty("umid").GetString()!;
            var created = c.GetProperty("created").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var sent = 0;
            var commit = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["$umid"] = umid,
                ["$summary"] = new Dictionary<string, int> { ["commit"] = 1 },
                ["$streams"] = new Dictionary<string, object> { ["new"] = created.Select(id => new { id }).ToArray() },
            });
            var http = new FakeHttp(request =>
            {
                // Tag-free tenancy fees (plan B7): the transfer first reads this identity's own stream from the
                // ledger node (POST /a/stream); not found here, so it goes untagged as these vectors record.
                if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/a/stream", StringComparison.Ordinal))
                {
                    return (HttpStatusCode.OK, "[]");
                }
                if (request.Method == HttpMethod.Post)
                {
                    sent++;
                    return (HttpStatusCode.OK, commit);
                }
                return StreamRead.IsMatch(request.RequestUri!.ToString())
                    ? (HttpStatusCode.OK, @"{""error"":""Stream not found""}")
                    : (HttpStatusCode.OK, @"{""tokens"":{}}");
            });
            var testnet = VarnirNetworks.Get();
            var config = new NetworkConfig(
                testnet.Name, testnet.Label, new[] { "http://node.invalid" },
                new[] { "http://gate0.invalid", "http://gate1.invalid" }, testnet.ApiBaseUrl,
                testnet.Namespace, testnet.Contracts, testnet.TokenRegistryStream, testnet.Chains);
            using var client = new VarnirClient("id0", config: config, privateKey: TestKey, http: new HttpClient(http));
            client.CreatedStreamRetryDelays = Enumerable.Repeat(TimeSpan.FromHours(1), 5).ToArray();

            using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var error = await Assert.ThrowsAsync<OutcomeUnknownException>(
                () => client.TransferOnLedgerAsync("niles", "1.5", new string('f', 64), ct: deadline.Token));

            Assert.Equal(VarnirErrorCode.OutcomeUnknown, error.Code);
            Assert.Equal(umid, error.CommittedUmid);
            Assert.False(error.IsRetryable);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            Assert.Equal(1, sent);
        }
    }
}
