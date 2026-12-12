using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance: what a method RETURNS or throws for a
    /// scripted set of answers, and every request it makes on the way
    /// (<c>results.json</c>, generated FROM <c>@varnir/chain-client</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>requests.json</c> pins what a method SENDS; this pins the half it
    /// cannot see - the parsing. Each case names a client (<c>default</c>, or
    /// <c>tenants</c> with <c>endpoints.contracts.tenants</c> set), the call and
    /// its JSON arguments, the answers to every <c>GET</c> (a queue per path;
    /// the last answer repeats; no entry is a dead gateway) and to each ledger
    /// submit (in order). The issued requests are compared in full, COUNT
    /// INCLUDED - they are not deduplicated, so a failover walk shows as one
    /// request per gateway - and so is the result or the error's <c>code</c>
    /// (plus <c>retry</c>, <c>serverCode</c>, <c>status</c>,
    /// <c>retryAfterMs</c>, <c>reasons</c> where present). Error messages are
    /// not compared byte for byte.
    /// </para>
    /// <para>
    /// A case whose method nothing here drives FAILS: there is no skip list.
    /// </para>
    /// </remarks>
    public class ResultsVectorTests
    {
        private const string PrivateKey = "0xe01fea8a48e2854fdd0255c12b1d704967d9401f11c3f4980006ced8977574dc";

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "results.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        [Fact]
        public async Task Every_recorded_case_returns_and_requests_what_the_reference_does()
        {
            var root = Load();
            var tenantsContract = root.GetProperty("tenantsContract").GetString();
            var cases = root.GetProperty("cases").EnumerateArray().ToList();
            Assert.NotEmpty(cases);

            var failures = new List<string>();
            foreach (var c in cases)
            {
                var name = c.GetProperty("name").GetString()!;
                try
                {
                    await RunCase(c, tenantsContract!, failures);
                }
                catch (Exception e)
                {
                    failures.Add($"{name}: {e.GetType().Name}: {e.Message}");
                }
            }
            Assert.True(failures.Count == 0, string.Join("\n\n", failures));
        }

        private static async Task RunCase(JsonElement c, string tenantsContract, List<string> failures)
        {
            var name = c.GetProperty("name").GetString()!;
            var method = c.GetProperty("method").GetString()!;
            var wire = ScriptedWire.FromCase(c);
            using var client = wire.Client(
                PrivateKey, c.GetProperty("client").GetString() == "tenants", tenantsContract);

            // The vectors write identities as placeholders; the client is given real ones.
            using var argsDocument = JsonDocument.Parse(ScriptedWire.Unsubstitute(c.GetProperty("args").GetRawText()));
            var args = argsDocument.RootElement.EnumerateArray().Select(a => a.Clone()).ToList();
            JsonNode? actualResult = null;
            JsonObject? actualError = null;
            try
            {
                actualResult = await ResultsDispatch.Call(client, method, args);
            }
            catch (VarnirException e)
            {
                actualError = ResultsDispatch.ErrorOf(e);
            }

            // Requests: count and content.
            var expectedRequests = c.GetProperty("requests").EnumerateArray()
                .Select(r => JsonNode.Parse(r.GetRawText())!).ToList();
            if (expectedRequests.Count != wire.Requests.Count ||
                !expectedRequests.Zip(wire.Requests, (e, a) => Same(e, a)).All(x => x))
            {
                failures.Add(
                    $"{name}: requests differ.\n  expected ({expectedRequests.Count}): " +
                    string.Join(" | ", expectedRequests.Select(Brief)) +
                    $"\n  actual   ({wire.Requests.Count}): " + string.Join(" | ", wire.Requests.Select(Brief)));
                return;
            }

            if (c.TryGetProperty("error", out var expectedError))
            {
                if (actualError is null)
                {
                    failures.Add($"{name}: expected error {expectedError.GetProperty("code").GetString()}, got result {actualResult?.ToJsonString()}");
                    return;
                }
                var want = JsonNode.Parse(expectedError.GetRawText())!.AsObject();
                want.Remove("name");
                want.Remove("message");
                var got = (JsonObject)actualError.DeepClone();
                got.Remove("message");
                if (!Same(want, got))
                {
                    failures.Add($"{name}: error differs.\n  expected {want.ToJsonString()}\n  actual   {got.ToJsonString()}\n  message  {actualError["message"]}");
                }
                return;
            }

            if (actualError != null)
            {
                failures.Add($"{name}: unexpected error {actualError.ToJsonString()}");
                return;
            }
            var wantResult = JsonNode.Parse(c.GetProperty("result").GetRawText());
            wantResult = JsonNode.Parse(ScriptedWire.Unsubstitute(wantResult?.ToJsonString() ?? "null"));
            if (!Same(wantResult, actualResult))
            {
                failures.Add($"{name}: result differs.\n  expected {wantResult?.ToJsonString()}\n  actual   {actualResult?.ToJsonString()}");
            }
        }

        private static string Brief(JsonNode? request)
        {
            var o = request!.AsObject();
            return $"{o["verb"]} {o["base"]} {o["path"]}" + (o["body"] != null ? " " + o["body"]!.ToJsonString() : "");
        }

        /// <summary>Structural equality; a property that is null equals one that is absent.</summary>
        internal static bool Same(JsonNode? expected, JsonNode? actual)
        {
            expected = Strip(expected);
            actual = Strip(actual);
            if (expected is null || actual is null) return expected is null && actual is null;
            if (expected is JsonObject eo)
            {
                if (actual is not JsonObject ao) return false;
                if (eo.Count != ao.Count) return false;
                foreach (var pair in eo)
                {
                    if (!ao.ContainsKey(pair.Key) || !Same(pair.Value, ao[pair.Key])) return false;
                }
                return true;
            }
            if (expected is JsonArray ea)
            {
                if (actual is not JsonArray aa || ea.Count != aa.Count) return false;
                for (var i = 0; i < ea.Count; i++) if (!Same(ea[i], aa[i])) return false;
                return true;
            }
            if (actual is JsonObject || actual is JsonArray) return false;
            return expected.ToJsonString() == actual.ToJsonString();
        }

        private static JsonNode? Strip(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                var copy = new JsonObject();
                foreach (var pair in obj)
                {
                    if (pair.Value is null) continue;
                    copy[pair.Key] = Strip(pair.Value);
                }
                return copy;
            }
            if (node is JsonArray array)
            {
                var copy = new JsonArray();
                foreach (var item in array) copy.Add(Strip(item));
                return copy;
            }
            return node?.DeepClone();
        }
    }
}
