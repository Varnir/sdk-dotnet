using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Spec "Hostile replies" rule 8: a body inside the 8 MB cap must not cost far more than 8 MB to parse.
    /// `1,1,1,...` is two bytes a value, and JsonDocument indexes every value, so without a count taken by a
    /// token scan before the index is built, four such bodies read at once are hundreds of MB.
    /// </summary>
    [Collection("memory")]
    public class NodeReadAmplificationTests
    {
        private static readonly string Id = new string('a', 64);
        private const int Mb = 1024 * 1024;

        private static string Reply(string n) =>
            "[{\"_id\":\"" + Id + "\",\"_rev\":\"3-aa\",\"n\":" + n + "},{\"_id\":\"" + Id + ":stream\",\"_rev\":\"1-m\",\"umid\":\"u\"}]";

        private static string Repeat(string unit, int times) => new StringBuilder(unit.Length * times).Insert(0, unit, times).ToString();

        // Peak managed heap above the starting point, sampled while the read runs.
        private static async Task<(NodeReadResult Result, long PeakBytes)> Measured(string body)
        {
            var answer = NodeStub.Answer.Json(body);
            var stub = new NodeStub(answer, answer, answer, answer);
            GC.Collect();
            var baseline = GC.GetTotalMemory(true);
            long peak = baseline;
            var stop = false;
            var sampler = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    var now = GC.GetTotalMemory(false);
                    if (now > peak) peak = now;
                    Thread.Sleep(1);
                }
            }) { IsBackground = true };
            sampler.Start();
            using var http = new HttpClient(stub);
            var reads = await NodeReads.ReadStreamsAsync(http, NodeStub.Nodes, new[] { Id }, 2, TimeSpan.FromSeconds(60));
            Volatile.Write(ref stop, true);
            sampler.Join();
            return (reads[Id], peak - baseline);
        }

        // Each node holds the body as a string and as bytes, and the stub holds one copy: 4 x about 3 x the body.
        private static long Bound(long bodyBytes) => 4 * (3 * bodyBytes + 64L * Mb) + bodyBytes;

        [Theory]
        [InlineData("numbers")]
        [InlineData("empty arrays")]
        [InlineData("object keys")]
        public async Task A_body_of_tiny_values_inside_the_cap_gives_no_answer_and_bounded_memory(string shape)
        {
            string filler;
            switch (shape)
            {
                case "numbers": filler = "[" + Repeat("1,", 4 * Mb - 500) + "1]"; break;
                case "empty arrays": filler = "[" + Repeat("[],", 2 * Mb) + "[]]"; break;
                default:
                    var sb = new StringBuilder("{");
                    for (var i = 0; i < 600_000; i++) sb.Append("\"k").Append(i).Append("\":1,");
                    filler = sb.Append("\"z\":1}").ToString();
                    break;
            }
            var body = Reply(filler);
            Assert.True(body.Length <= NodeReads.MaxBodyBytes, "body " + body.Length);

            var (result, peak) = await Measured(body);

            Assert.False(result.Ok);
            Assert.Contains("more than 1000000 values", result.Reason);
            Assert.True(peak < Bound(body.Length), shape + ": peak " + peak / Mb + " MB");
        }

        [Fact]
        public async Task An_honest_state_of_200000_values_is_still_agreed()
        {
            var body = Reply("[" + Repeat("1,", 199_000) + "1]");
            var (result, _) = await Measured(body);
            Assert.True(result.Ok, result.Reason);
        }

        [Fact]
        public void The_budget_counts_scalars_containers_and_keys_together()
        {
            NodeReads.CountValues(Encoding.UTF8.GetBytes("[" + Repeat("1,", NodeReads.MaxValues - 2) + "1]"));
            Assert.Throws<FormatException>(() =>
                NodeReads.CountValues(Encoding.UTF8.GetBytes("[" + Repeat("1,", NodeReads.MaxValues - 1) + "1]")));
            // 500,001 keys and 500,001 values and the object itself are over: keys count.
            var sb = new StringBuilder("{");
            for (var i = 0; i < 500_000; i++) sb.Append("\"k").Append(i).Append("\":1,");
            Assert.Throws<FormatException>(() => NodeReads.CountValues(Encoding.UTF8.GetBytes(sb.Append("\"z\":1}").ToString())));
        }
    }

    [CollectionDefinition("memory", DisableParallelization = true)]
    public class MemoryCollection { }
}
