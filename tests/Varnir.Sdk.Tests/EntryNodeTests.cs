using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="EntryNode"/> and <see cref="Transport.SendToStreamNodeAsync"/>:
    /// the rendezvous order a tenant's writes enter the ledger by, and the
    /// lock-refusal retry. Ported from <c>entry-node.test.ts</c>.
    /// </summary>
    public class EntryNodeTests
    {
        private static string Id(char c) => new string(c, 64);

        // Shared with the minigate's test/entry-node.test.ts, the TypeScript SDK's test/entry-node.test.ts and
        // the tenant gateway's test/entry-node.test.ts: stream id -> rendezvous order of node positions 0-3. The
        // four minigates, the tenant gateway and every SDK must choose the same node for a tenant.
        private static readonly Dictionary<char, int[]> Golden = new Dictionary<char, int[]>
        {
            ['a'] = new[] { 2, 0, 1, 3 },
            ['b'] = new[] { 3, 1, 2, 0 },
            ['c'] = new[] { 0, 1, 3, 2 },
            ['d'] = new[] { 1, 3, 2, 0 },
            ['e'] = new[] { 0, 3, 1, 2 },
        };

        [Fact]
        public void The_golden_vectors_pick_the_same_rendezvous_order_as_every_other_implementation()
        {
            foreach (var pair in Golden)
            {
                Assert.Equal(pair.Value, EntryNode.Order(new[] { 0, 1, 2, 3 }, Id(pair.Key)));
            }
        }

        [Fact]
        public void The_order_follows_positions_not_urls()
        {
            var urls = EntryNode.Order(NodeStub.Nodes, Id('a'));
            Assert.Equal(new[] { NodeStub.Nodes[2], NodeStub.Nodes[0], NodeStub.Nodes[1], NodeStub.Nodes[3] }, urls);
        }

        [Fact]
        public void A_tenant_label_is_the_lower_case_id()
        {
            Assert.Equal(Id('a'), EntryNode.TenantEntryLabel(Id('a').ToUpperInvariant()));
        }

        [Fact]
        public void Lock_refusals_are_recognised()
        {
            Assert.True(EntryNode.IsLockRefusal("Busy Locks"));
            Assert.True(EntryNode.IsLockRefusal("something IBL01 happened"));
            Assert.False(EntryNode.IsLockRefusal("Input Stream Position Incorrect"));
        }

        [Fact]
        public void The_retry_delay_doubles_and_is_jittered_to_half_to_full()
        {
            Assert.Equal(125, EntryNode.LockRetryDelayMs(1, 250, () => 0));
            Assert.Equal(250, EntryNode.LockRetryDelayMs(1, 250, () => 1));
            Assert.Equal(250, EntryNode.LockRetryDelayMs(2, 250, () => 0));
            Assert.Equal(1000, EntryNode.LockRetryDelayMs(3, 250, () => 1));
        }

        private const string Committed = "{\"$umid\":\"u\",\"$summary\":{\"total\":4,\"vote\":4,\"commit\":1}}";

        private static string Refusal(string error) =>
            "{\"$umid\":\"\",\"$summary\":{\"total\":1,\"vote\":0,\"commit\":0,\"errors\":[\"" + error + "\"]}}";

        /// <summary>A transport whose node POSTs are answered by <paramref name="answer"/> (hit number, url).</summary>
        private static (Transport Transport, NodeStub Stub, List<string> Hits) Wire(
            Func<int, string, (HttpStatusCode, string)?> answer)
        {
            var hits = new List<string>();
            var stub = new NodeStub();
            stub.Other = (request, _) =>
            {
                hits.Add(request.RequestUri!.ToString());
                var scripted = answer(hits.Count, request.RequestUri!.ToString());
                if (scripted is null) throw new HttpRequestException("simulated transport failure");
                return scripted.Value;
            };
            return (new Transport(new HttpClient(stub)), stub, hits);
        }

        private static readonly Func<TimeSpan, System.Threading.CancellationToken, Task> NoSleep =
            (_, __) => Task.CompletedTask;

        [Fact]
        public async Task A_signed_transaction_enters_at_the_labels_first_node()
        {
            var (transport, _, hits) = Wire((_, __) => (HttpStatusCode.OK, Committed));
            await transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'));
            Assert.Equal(new[] { NodeStub.Nodes[2] + "/" }, hits);
        }

        [Fact]
        public async Task An_unreachable_entry_node_moves_on_to_the_next_in_the_labels_order()
        {
            var (transport, _, hits) = Wire((n, __) => n == 1 ? ((HttpStatusCode, string)?)null : (HttpStatusCode.OK, Committed));
            await transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'));
            Assert.Equal(new[] { NodeStub.Nodes[2] + "/", NodeStub.Nodes[0] + "/" }, hits);
        }

        [Fact]
        public async Task A_lock_refusal_is_retried_with_the_same_bytes_after_a_jittered_wait()
        {
            var bodies = new List<string?>();
            var stub = new NodeStub();
            stub.Other = (request, body) =>
            {
                bodies.Add(body);
                return (HttpStatusCode.OK, bodies.Count < 3 ? Refusal("Busy Locks") : Committed);
            };
            var transport = new Transport(new HttpClient(stub));
            var waits = new List<double>();

            await transport.SendToStreamNodeAsync(
                NodeStub.Nodes, "{\"signed\":1}", Id('a'), random: () => 0,
                sleep: (wait, _) => { waits.Add(wait.TotalMilliseconds); return Task.CompletedTask; });

            Assert.Equal(new[] { "{\"signed\":1}", "{\"signed\":1}", "{\"signed\":1}" }, bodies);
            Assert.Equal(new[] { 125d, 250d }, waits);
        }

        [Fact]
        public async Task A_lock_refusal_is_thrown_after_the_fourth_send()
        {
            var (transport, _, hits) = Wire((_, __) => (HttpStatusCode.OK, Refusal("Busy Locks")));
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() =>
                transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'), sleep: NoSleep));
            Assert.Contains("Busy Locks", error.Message);
            Assert.Equal(4, hits.Count);
        }

        [Fact]
        public async Task Any_other_refusal_is_final_and_is_not_resent()
        {
            var (transport, _, hits) = Wire((_, __) => (HttpStatusCode.OK, Refusal("part-balance")));
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() =>
                transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'), sleep: NoSleep));
            Assert.Equal(VarnirErrorCode.InsufficientBalance, error.Code);
            Assert.Single(hits);
        }

        [Fact]
        public async Task A_lock_refusal_after_a_transport_failure_is_never_retried()
        {
            // The first node may have committed the transaction and only lost the reply.
            var (transport, _, hits) = Wire((n, __) => n == 1 ? ((HttpStatusCode, string)?)null : (HttpStatusCode.OK, Refusal("Busy Locks")));
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() =>
                transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'), sleep: NoSleep));
            Assert.True(error.AfterTransportFailure);
            Assert.Equal(2, hits.Count);
        }

        [Fact]
        public async Task Transaction_Exists_on_a_resend_is_an_unknown_outcome_not_a_clean_refusal()
        {
            // The first send was refused as locked; the resend finds the transaction already on the ledger: it may have
            // committed after all, so a caller must not edit and send it again (it could pay twice).
            var (transport, _, _) = Wire((n, __) => (HttpStatusCode.OK, n == 1 ? Refusal("Busy Locks") : Refusal("Transaction Exists")));
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() =>
                transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'), sleep: NoSleep));
            Assert.True(error.AfterTransportFailure);
            Assert.Contains("Transaction Exists", error.Message);
        }

        [Fact]
        public async Task Transaction_Exists_on_a_first_send_is_an_unknown_outcome_too()
        {
            var (transport, _, _) = Wire((_, __) => (HttpStatusCode.OK, Refusal("Transaction Exists")));
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() =>
                transport.SendToStreamNodeAsync(NodeStub.Nodes, "{}", Id('a'), sleep: NoSleep));
            Assert.True(error.AfterTransportFailure);
        }
    }
}
