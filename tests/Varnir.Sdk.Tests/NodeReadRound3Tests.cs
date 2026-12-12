using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Round-3 regressions for the node read (spec "Hostile replies" rules 2, 3 and 7): cost of a deep document,
    /// the 8 MB body cap, tearing the exchange down at the deadline, and lone surrogates in a master document.
    /// </summary>
    public class NodeReadRound3Tests
    {
        private static readonly string Id = new string('a', 64);

        private static string Holding(string docJson) =>
            "[" + docJson + ",{\"_id\":\"" + Id + ":stream\",\"_rev\":\"1-m\",\"umid\":\"" + new string('f', 64) + "\"}]";

        private static async Task<NodeReadResult> Read(NodeStub stub, TimeSpan? timeout = null)
        {
            using var http = new HttpClient(stub);
            var reads = await NodeReads.ReadStreamsAsync(http, NodeStub.Nodes, new[] { Id }, 2, timeout ?? TimeSpan.FromSeconds(20));
            return reads[Id];
        }

        // A 4 MB state document: `depth` nested objects around one long string.
        private static string BigDoc(int depth, int megabytes)
        {
            var sb = new StringBuilder("{\"_id\":\"" + Id + "\",\"_rev\":\"1-x\",\"d\":");
            for (var i = 0; i < depth; i++) sb.Append("{\"k\":");
            sb.Append('"').Append('x', megabytes * 1024 * 1024).Append('"');
            for (var i = 0; i < depth; i++) sb.Append('}');
            return sb.Append('}').ToString();
        }

        [Fact]
        public async Task A_deep_4_MB_document_costs_about_the_same_as_a_shallow_one()
        {
            // JsonProperty.ToString() built the text of the property AND its value at every level just to read the name:
            // depth x size. Measured before the fix: 81 ms at depth 1, 303 ms at 100, 1221 ms at 500.
            var shallow = NodeStub.Answer.Json(Holding(BigDoc(1, 4)));
            var deep = NodeStub.Answer.Json(Holding(BigDoc(500, 4)));
            await Read(new NodeStub(shallow, shallow, shallow, shallow)); // warm up

            var sw = Stopwatch.StartNew();
            var first = await Read(new NodeStub(shallow, shallow, shallow, shallow));
            var shallowMs = sw.ElapsedMilliseconds;
            sw.Restart();
            var second = await Read(new NodeStub(deep, deep, deep, deep));
            var deepMs = sw.ElapsedMilliseconds;

            Assert.True(first.Ok, first.Reason);
            Assert.True(second.Ok, second.Reason);
            Assert.True(deepMs < shallowMs * 4 + 250, "deep " + deepMs + " ms vs shallow " + shallowMs + " ms");
        }

        [Fact]
        public async Task A_body_over_8_MB_is_no_answer_whether_or_not_it_declares_its_length()
        {
            var honest = NodeStub.Answer.Json(Holding("{\"_id\":\"" + Id + "\",\"_rev\":\"1-x\",\"k\":1}"));
            var huge = NodeStub.Answer.Json("[\"" + new string('x', NodeReads.MaxBodyBytes) + "\"]");

            // Declared length (StringContent): refused before reading.
            var result = await Read(new NodeStub(honest, huge, honest, honest));
            Assert.True(result.Ok, result.Reason);

            // Everyone sends it: no quorum, and the reason names a failure rather than a document.
            Assert.False((await Read(new NodeStub(huge, huge, huge, huge))).Ok);

            // No declared length (a stream that just keeps going): read only up to the cap.
            var counted = new CountingServer(chunk: 64 * 1024, bytesBeforeEnd: 3 * NodeReads.MaxBodyBytes);
            using var http = new HttpClient();
            var nodes = Enumerable.Repeat(counted.Url, 4).ToList();
            var reads = await NodeReads.ReadStreamsAsync(http, nodes, new[] { Id }, 2, TimeSpan.FromSeconds(20));
            Assert.False(reads[Id].Ok);
            await counted.WaitAllClosed(TimeSpan.FromSeconds(10));
            Assert.True(counted.MaxSent <= NodeReads.MaxBodyBytes + 6 * 1024 * 1024, "server managed to send " + counted.MaxSent);
            counted.Dispose();
        }

        [Fact]
        public async Task A_node_streaming_forever_is_cut_off_at_the_deadline_and_cannot_grow_threads_across_reads()
        {
            using var server = new CountingServer(chunk: 16 * 1024, bytesBeforeEnd: long.MaxValue);
            using var http = new HttpClient();
            var nodes = Enumerable.Repeat(server.Url, 4).ToList();
            var timeout = TimeSpan.FromMilliseconds(150);

            await NodeReads.ReadStreamsAsync(http, nodes, new[] { Id }, 2, timeout); // warm up pools
            await server.WaitAllClosed(TimeSpan.FromSeconds(10));
            var threadsBefore = Process.GetCurrentProcess().Threads.Count;
            var workingBefore = GC.GetTotalMemory(true);

            const int reads = 60;
            var slowest = TimeSpan.Zero;
            for (var i = 0; i < reads; i++)
            {
                var sw = Stopwatch.StartNew();
                var result = (await NodeReads.ReadStreamsAsync(http, nodes, new[] { Id }, 2, timeout))[Id];
                if (sw.Elapsed > slowest) slowest = sw.Elapsed;
                Assert.False(result.Ok);
            }

            // Every connection the hostile node got is closed from the client side (not left streaming).
            await server.WaitAllClosed(TimeSpan.FromSeconds(10));
            Assert.Equal(server.Accepted, server.Closed);
            Assert.True(server.Accepted >= reads * 4, "accepted " + server.Accepted);

            Assert.True(slowest < timeout + TimeSpan.FromSeconds(2), "slowest read " + slowest);
            var threadsAfter = Process.GetCurrentProcess().Threads.Count;
            Assert.True(threadsAfter - threadsBefore < 40, "threads " + threadsBefore + " -> " + threadsAfter + " over " + reads + " reads");
            var memoryAfter = GC.GetTotalMemory(true);
            Assert.True(memoryAfter - workingBefore < 64L * 1024 * 1024, "managed memory grew " + (memoryAfter - workingBefore) + " bytes");
        }

        [Fact]
        public async Task Nesting_of_a_hundred_thousand_levels_is_no_answer_not_a_crash()
        {
            var honest = NodeStub.Answer.Json(Holding("{\"_id\":\"" + Id + "\",\"_rev\":\"1-x\",\"k\":1}"));
            var bomb = NodeStub.Answer.Json("[{\"_id\":\"" + Id + "\",\"_rev\":\"1-x\",\"n\":" + new string('[', 100000) + new string(']', 100000) + "}]");
            Assert.True((await Read(new NodeStub(honest, bomb, honest, honest))).Ok);
            Assert.False((await Read(new NodeStub(bomb, bomb, bomb, bomb))).Ok);
        }

        [Fact]
        public async Task The_returned_document_is_the_agreed_form_not_the_first_nodes_raw_digits()
        {
            NodeStub.Answer Node(string n) => NodeStub.Answer.Json(Holding("{\"_id\":\"" + Id + "\",\"_rev\":\"1-x\",\"n\":" + n + ",\"a\":1.0}"));
            // Node 1 sends 2^53+1 first; nodes 2-3 send 2^53: one double, so they agree, and the doc is that double.
            var result = await Read(new NodeStub(Node("9007199254740993"), Node("9007199254740992"), Node("9007199254740992"), NodeStub.Answer.Json("[]")));

            Assert.True(result.Ok, result.Reason);
            Assert.Equal("9007199254740992", result.Doc!.Value.GetProperty("n").GetRawText());
            Assert.Equal("1", result.Doc!.Value.GetProperty("a").GetRawText());
            Assert.Equal("1-x", result.Doc!.Value.GetProperty("_rev").GetString());
        }

        [Fact]
        public void A_lone_surrogate_in_a_master_documents_parentId_does_not_throw()
        {
            JsonElement Master(string parentId) => JsonDocument.Parse(
                "{\"kind\":\"varnir.tenant\",\"tenantId\":\"sub1\",\"parentId\":\"" + parentId + "\"}").RootElement;
            var sender = new string('1', 64);

            var a = TenantTag.TenantMemberHash(Master("\\ud800"), sender);
            // Hashing the string encodes it as UTF-8, where a lone surrogate becomes U+FFFD (as Node's sha256 does).
            var replacement = TenantTag.TenantMemberHash(Master("\\ufffd"), sender);

            Assert.Equal(64, a.Length);
            Assert.Equal(replacement, a);
        }

        [Fact]
        public void A_duplicated_key_in_a_master_document_reads_the_last_one()
        {
            using var doc = JsonDocument.Parse("{\"tenantId\":\"first\",\"tenantId\":\"second\"}");
            using var plain = JsonDocument.Parse("{\"tenantId\":\"second\"}");
            var sender = new string('1', 64);
            Assert.Equal(
                TenantTag.TenantMemberHash(plain.RootElement, sender),
                TenantTag.TenantMemberHash(doc.RootElement, sender));
        }

        /// <summary>
        /// A raw TCP "node": answers every request with headers and then <c>bytesBeforeEnd</c> bytes of filler, and
        /// records how many connections it accepted, how many the client closed, and the most it managed to send.
        /// </summary>
        private sealed class CountingServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private int _accepted;
            private int _closed;
            private long _maxSent;

            internal string Url { get; }
            internal int Accepted => Volatile.Read(ref _accepted);
            internal int Closed => Volatile.Read(ref _closed);
            internal long MaxSent => Interlocked.Read(ref _maxSent);

            internal CountingServer(int chunk, long bytesBeforeEnd)
            {
                _listener.Start();
                Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                _ = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                        catch { return; }
                        Interlocked.Increment(ref _accepted);
                        _ = Task.Run(() => Serve(client, chunk, bytesBeforeEnd));
                    }
                });
            }

            private async Task Serve(TcpClient client, int chunk, long bytesBeforeEnd)
            {
                try
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        // Read the request (headers and the small body) then answer.
                        var buffer = new byte[4096];
                        await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                        var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n[");
                        await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                        var filler = Enumerable.Repeat((byte)' ', chunk).ToArray();
                        long sent = 0;
                        while (sent < bytesBeforeEnd && !_stop.IsCancellationRequested)
                        {
                            await stream.WriteAsync(filler, 0, filler.Length).ConfigureAwait(false);
                            sent += filler.Length;
                            long seen;
                            while ((seen = Interlocked.Read(ref _maxSent)) < sent && Interlocked.CompareExchange(ref _maxSent, sent, seen) != seen) { }
                        }
                    }
                }
                catch (Exception)
                {
                    // The client went away: the write failed. That is the expected end.
                }
                finally
                {
                    Interlocked.Increment(ref _closed);
                }
            }

            internal async Task WaitAllClosed(TimeSpan within)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < within && Closed < Accepted) await Task.Delay(20).ConfigureAwait(false);
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }
        }
    }
}
