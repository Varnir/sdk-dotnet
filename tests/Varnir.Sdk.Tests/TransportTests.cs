using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Submission outcomes and failover.
    /// </summary>
    /// <remarks>
    /// The single most consequential rule in the SDK lives here: a
    /// transaction's outcome is <c>$summary.commit &gt; 0</c>, NOT the absence
    /// of <c>$summary.errors</c>. Reading the error as the outcome tells a
    /// caller nothing happened when money has moved, and the natural response —
    /// a retry — moves it again. That was measured on a live four-node
    /// network: the same amount and destination, proposed twice 0.7s apart.
    /// </remarks>
    public class TransportTests
    {
        private const string CommitClean =
            @"{""$umid"":""u1"",""$summary"":{""total"":3,""vote"":3,""commit"":1},""$streams"":{""new"":[]}}";

        private const string Rejected =
            @"{""$summary"":{""total"":4,""vote"":0,""commit"":0,""errors"":[""Vote Failure - \""Part-Balance to low : 0 \""""]}}";

        private const string CommittedWithErrors =
            @"{""$umid"":""u3"",""$summary"":{""total"":4,""vote"":3,""commit"":1,""errors"":[""Input Stream Position Incorrect""]},""$streams"":{""new"":[]}}";

        private const string NeitherCommitNorError =
            @"{""$summary"":{""total"":4,""vote"":0,""commit"":0}}";

        private static readonly string[] Nodes =
        {
            "https://node1.example", "https://node2.example",
            "https://node3.example", "https://node4.example",
        };

        [Fact]
        public async Task A_clean_commit_is_a_success()
        {
            var http = FakeHttp.Always(CommitClean);
            using var transport = new Transport(new HttpClient(http));
            var result = await transport.SendToAnyNodeAsync(Nodes, "{}");
            Assert.Equal("u1", result.GetProperty("$umid").GetString());
        }

        [Fact]
        public async Task A_genuine_rejection_throws_with_a_classified_code()
        {
            var http = FakeHttp.Always(Rejected);
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<LedgerRejectionException>(
                () => transport.SendToAnyNodeAsync(Nodes, "{}"));

            Assert.Equal(VarnirErrorCode.InsufficientBalance, exception.Code);
            // A rejection is an ANSWER. Re-sending identical bytes earns the
            // identical refusal, so it is not retryable.
            Assert.False(exception.IsRetryable);
        }

        [Fact]
        public async Task A_commit_carrying_an_error_is_STILL_a_success()
        {
            // THE double-send case. One node lagging a revision votes no while
            // the other three carry the transaction to consensus, so the
            // response holds both an error and a commit. Treating this as a
            // failure is how the same payment goes out twice.
            var http = FakeHttp.Always(CommittedWithErrors);
            using var transport = new Transport(new HttpClient(http));

            var result = await transport.SendToAnyNodeAsync(Nodes, "{}");

            Assert.Equal("u3", result.GetProperty("$umid").GetString());
            // The error is left in place rather than swallowed: it is a signal
            // about node health, not about whether the transaction happened.
            Assert.True(result.GetProperty("$summary").TryGetProperty("errors", out _));
        }

        [Fact]
        public async Task Neither_committed_nor_errored_refuses_to_guess()
        {
            var http = FakeHttp.Always(NeitherCommitNorError);
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<LedgerRejectionException>(
                () => transport.SendToAnyNodeAsync(Nodes, "{}"));
            Assert.Equal(VarnirErrorCode.ContractRejected, exception.Code);
            Assert.True(exception.AfterTransportFailure);
        }

        [Fact]
        public async Task Failover_walks_the_list_and_never_retries_a_dead_host()
        {
            // A host that is down stays down for the length of a call. Trying
            // it twice spends the timeout budget the next, working host needs.
            var http = FakeHttp.DownExcept(CommitClean, "node1", "node2");
            using var transport = new Transport(new HttpClient(http));

            await transport.SendToAnyNodeAsync(Nodes, "{}");

            Assert.Equal(3, http.Requests.Count);
            Assert.Contains("node1", http.Requests[0]);
            Assert.Contains("node2", http.Requests[1]);
            Assert.Contains("node3", http.Requests[2]);
            Assert.Equal(http.Requests.Count, http.Requests.Distinct().Count());
        }

        [Fact]
        public async Task Failover_offers_the_IDENTICAL_bytes_to_every_host()
        {
            // This is what makes failover safe at all. The same signed bytes
            // mean the same umid, so the ledger's own deduplication sees ONE
            // transaction however many nodes heard it. Re-signing per host
            // would make each attempt a separate payment.
            var http = FakeHttp.DownExcept(CommitClean, "node1", "node2");
            using var transport = new Transport(new HttpClient(http));

            const string signed = @"{""$tx"":{""$contract"":""c""},""$sigs"":{""id0"":""sig""}}";
            await transport.SendToAnyNodeAsync(Nodes, signed);

            Assert.Equal(3, http.Bodies.Count);
            Assert.All(http.Bodies, body => Assert.Equal(signed, body));
        }

        [Fact]
        public async Task Every_host_down_on_a_submit_is_NODE_UNREACHABLE_and_not_retryable()
        {
            var http = FakeHttp.DownExcept(CommitClean, "node");
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => transport.SendToAnyNodeAsync(Nodes, "{}"));

            Assert.Equal(VarnirErrorCode.NodeUnreachable, exception.Code);
            // A node may have committed it and lost the reply: calling again
            // signs a new transaction, which is a second payment.
            Assert.False(exception.IsRetryable);
        }

        [Fact]
        public async Task No_hosts_configured_is_a_clear_error_not_an_index_crash()
        {
            using var transport = new Transport(new HttpClient(FakeHttp.Always("{}")));
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => transport.SendToAnyNodeAsync(new string[0], "{}"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, exception.Code);
        }

        [Fact]
        public async Task A_host_answering_with_HTML_is_unreachable_not_a_rejection()
        {
            // A proxy error page must not be classified as a ledger answer -
            // that would report a payment refused when nothing reached a node.
            var http = FakeHttp.Always("<html>502 Bad Gateway</html>");
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => transport.SendToAnyNodeAsync(Nodes, "{}"));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, exception.Code);
        }

        // --- GatewayGetCheckedAsync: the status-aware GET behind send()'s
        // wallet-by-address routing lookup. Unlike GatewayGetAsync/WalkAsync
        // above (which never look at the status, because Activeledger reports
        // a refusal inside a 200 body), this one advances to the NEXT gateway
        // on a non-2xx too - matching gateway-get.ts's gatewayGet exactly - and
        // surfaces the LAST status seen once every gateway has failed. ---

        [Fact]
        public async Task GatewayGetChecked_reports_an_HTTP_404_as_a_GatewayHttpException()
        {
            var http = FakeHttp.Always(@"{""status"":404,""error"":""not found""}", HttpStatusCode.NotFound);
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<GatewayHttpException>(
                () => transport.GatewayGetCheckedAsync(Nodes, "/wallets/by-address/TRX-NILE/0xdead"));

            Assert.Equal(404, exception.Status);
        }

        [Fact]
        public async Task GatewayGetChecked_advances_past_a_404_and_resolves_from_the_second_gateway()
        {
            // A port that stopped at the first non-2xx failed review: one
            // gateway's transient 404 must not short-circuit the whole lookup
            // when the next gateway actually has the answer.
            var calls = 0;
            var http = new FakeHttp((request, _) =>
            {
                calls++;
                return calls == 1
                    ? (HttpStatusCode.NotFound, @"{""status"":404,""error"":""not found""}")
                    : (HttpStatusCode.OK, @"{""id"":""W"",""owner"":""B""}");
            });
            using var transport = new Transport(new HttpClient(http));

            var result = await transport.GatewayGetCheckedAsync(Nodes, "/wallets/by-address/TRX-NILE/0xresolvable");

            Assert.Equal(2, calls);
            Assert.Equal("W", result.GetProperty("id").GetString());
        }

        [Fact]
        public async Task GatewayGetChecked_after_every_gateway_fails_reports_the_LAST_status_seen()
        {
            // 500 then 404: not-found, not "the first gateway's outage" -
            // matching gateway-get.ts's gatewayGet, which discards every
            // earlier failure and reports only the last.
            var calls = 0;
            var http = new FakeHttp((request, _) =>
            {
                calls++;
                return calls == 1
                    ? (HttpStatusCode.InternalServerError, @"{""error"":""boom""}")
                    : (HttpStatusCode.NotFound, @"{""status"":404,""error"":""not found""}");
            });
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<GatewayHttpException>(
                () => transport.GatewayGetCheckedAsync(
                    new[] { "https://node1.example", "https://node2.example" },
                    "/wallets/by-address/TRX-NILE/0xdead"));

            Assert.Equal(404, exception.Status);
            Assert.Equal(2, calls);
        }

        // --- GatewayGetAsync on a 5xx. The gateway answers a fast 503
        // {status:503, error:"Store unavailable"} when its store fails. A GET
        // must move on to the next gateway rather than read that body (its
        // `error` would make a record look missing and a balance empty). A
        // POST, and a ledger submit, must never be sent again because of a
        // status: the gateway or node may have acted on it. ---

        private const string StoreDown = @"{""status"":503,""error"":""Store unavailable""}";
        private const string Record = @"{""_id"":""X"",""layer2"":{""TRX-NILE"":{""#native"":{""balance"":""2500000""}}}}";

        private static FakeHttp FirstThen(HttpStatusCode first, string firstBody)
        {
            var calls = 0;
            return new FakeHttp((request, _) =>
                ++calls == 1 ? (first, firstBody) : (HttpStatusCode.OK, Record));
        }

        [Fact]
        public async Task GatewayGet_moves_past_a_503_to_the_next_gateway()
        {
            var http = FirstThen(HttpStatusCode.ServiceUnavailable, StoreDown);
            using var transport = new Transport(new HttpClient(http));

            var doc = await transport.GatewayGetAsync(Nodes, "/console/stream/X");

            Assert.Equal("X", doc.GetProperty("_id").GetString());
            Assert.Equal(2, http.Requests.Count);
            Assert.Contains("node1", http.Requests[0]);
            Assert.Contains("node2", http.Requests[1]);
        }

        [Fact]
        public async Task GatewayGet_with_every_gateway_503_is_NODE_UNREACHABLE_not_an_answer()
        {
            var http = FakeHttp.Always(StoreDown, HttpStatusCode.ServiceUnavailable);
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => transport.GatewayGetAsync(Nodes, "/console/stream/X"));

            Assert.Equal(VarnirErrorCode.NodeUnreachable, exception.Code);
            Assert.Equal(4, http.Requests.Count);
        }

        [Fact]
        public async Task GatewayGet_still_reads_a_4xx_as_the_answer()
        {
            var http = FirstThen(HttpStatusCode.NotFound, @"{""error"":""not found""}");
            using var transport = new Transport(new HttpClient(http));

            var doc = await transport.GatewayGetAsync(Nodes, "/console/stream/X");

            Assert.Equal("not found", doc.GetProperty("error").GetString());
            Assert.Single(http.Requests);
        }

        [Fact]
        public async Task GetBalances_reads_past_a_503_rather_than_reporting_an_empty_balance()
        {
            var http = FirstThen(HttpStatusCode.ServiceUnavailable, StoreDown);
            using var client = new VarnirClient(
                "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256", http: new HttpClient(http));

            var balances = await client.GetBalancesAsync();

            Assert.Equal(new[] { "2500000" }, balances.Select(b => b.Raw).ToArray());
            Assert.Contains("/console/stream/3518", http.Requests[1]);
        }

        [Fact]
        public async Task GatewayPost_never_walks_on_a_503()
        {
            var http = FirstThen(HttpStatusCode.ServiceUnavailable, StoreDown);
            using var transport = new Transport(new HttpClient(http));

            var answer = await transport.GatewayPostAsync(Nodes, "/order", @"{""x"":1}");

            Assert.Equal("Store unavailable", answer.GetProperty("error").GetString());
            Assert.Single(http.Requests);
        }

        [Fact]
        public async Task A_ledger_submit_never_walks_on_a_503()
        {
            var http = FirstThen(HttpStatusCode.ServiceUnavailable, StoreDown);
            using var transport = new Transport(new HttpClient(http));

            var exception = await Assert.ThrowsAsync<LedgerRejectionException>(() => transport.SendToAnyNodeAsync(Nodes, "{}"));

            Assert.True(exception.AfterTransportFailure);
            Assert.Single(http.Requests);
        }
    }
}
