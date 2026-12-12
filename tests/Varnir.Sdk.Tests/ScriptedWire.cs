using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// A scripted HTTP stack for the shared <c>results.json</c> vectors: every
    /// <c>GET</c> is answered from a per-path queue (the next answer, the last
    /// one repeating; no entry = a dead gateway), every ledger submit from an
    /// ordered list, and every request is recorded in the form the vectors
    /// record them.
    /// </summary>
    internal sealed class ScriptedWire : HttpMessageHandler
    {
        internal const string Identity = "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";
        internal const string Other = "9a1d4c0f7b23e8d6a5c4b3920e1f8d7c6b5a49382716f0e9d8c7b6a5948372f1";

        private readonly Dictionary<string, List<JsonElement>> _reads;
        private readonly Dictionary<string, JsonElement> _posts;
        private readonly Queue<JsonElement> _ledger;
        private readonly Dictionary<string, int> _cursor = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly bool _requestVectors;

        /// <summary>Every request issued, in order, as <c>{verb, base, path, body?}</c>.</summary>
        internal List<JsonObject> Requests { get; } = new List<JsonObject>();

        /// <summary>Unnormalised request headers, parallel to <see cref="Requests"/>.</summary>
        internal List<Dictionary<string, string>> RequestHeaders { get; } = new List<Dictionary<string, string>>();

        internal ScriptedWire(
            Dictionary<string, List<JsonElement>> reads, IEnumerable<JsonElement> ledger,
            Dictionary<string, JsonElement>? posts = null, bool requestVectors = false)
        {
            _reads = reads;
            _posts = posts ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            _ledger = new Queue<JsonElement>(ledger);
            _requestVectors = requestVectors;
        }

        /// <summary>Builds a wire from one <c>results.json</c> case.</summary>
        internal static ScriptedWire FromCase(JsonElement c)
        {
            var reads = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
            if (c.TryGetProperty("reads", out var readsElement))
            {
                foreach (var entry in readsElement.EnumerateObject())
                {
                    reads[Unsubstitute(entry.Name)] = entry.Value.EnumerateArray().Select(a => a.Clone()).ToList();
                }
            }
            var ledger = c.TryGetProperty("ledger", out var ledgerElement)
                ? ledgerElement.EnumerateArray().Select(a => a.Clone()).ToList()
                : new List<JsonElement>();
            Dictionary<string, JsonElement>? posts = null;
            if (c.TryGetProperty("posts", out var postsElement))
            {
                posts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var entry in postsElement.EnumerateObject()) posts[entry.Name] = entry.Value.Clone();
            }
            return new ScriptedWire(reads, ledger, posts);
        }

        /// <summary>Vectors write identities as placeholders; the wire speaks real ones.</summary>
        internal static string Unsubstitute(string text) =>
            text.Replace("{identity}", Identity).Replace("{other}", Other);

        /// <summary>The reverse: real identities back to the vectors' placeholders.</summary>
        internal static string Substitute(string text) =>
            text.Replace(Identity, "{identity}").Replace(Other, "{other}");

        internal VarnirClient Client(string privateKey, bool tenants, string? tenantsContract)
        {
            var config = VarnirNetworks.Get();
            if (tenants)
            {
                config = config.With(contracts: new Dictionary<string, string> { ["tenants"] = tenantsContract! });
            }
            return new VarnirClient(Identity, config: config, privateKey: privateKey, http: new HttpClient(this));
        }

        private static string PathOf(HttpRequestMessage request)
        {
            var text = request.RequestUri!.OriginalString;
            var scheme = text.IndexOf("://", StringComparison.Ordinal);
            var slash = scheme < 0 ? text.IndexOf('/') : text.IndexOf('/', scheme + 3);
            var path = slash < 0 ? "/" : text.Substring(slash);
            // The vectors spell a path as the reference sent it; a reserved ':' is escaped there.
            return path.Replace("%3a", "%3A");
        }

        private static JsonNode? Normalise(JsonNode? node, string? key, bool requestVectors)
        {
            if (key == "$sigs" && node is JsonObject sigs)
            {
                var replaced = new JsonObject();
                foreach (var pair in sigs) replaced[pair.Key] = "{sig}";
                return replaced;
            }
            if (key == "$expire") return "{expire}";
            if (requestVectors)
            {
                switch (key)
                {
                    case "expire":
                    case "expireMs":
                        return "{expire}";
                    case "salt":
                        return "{salt}";
                    case "sig":
                        return "{sig}";
                    case "orderHash":
                        return "{orderHash}";
                }
            }
            switch (node)
            {
                case JsonObject obj:
                    var copy = new JsonObject();
                    foreach (var pair in obj) copy[pair.Key] = Normalise(pair.Value, pair.Key, requestVectors);
                    return copy;
                case JsonArray array:
                    var items = new JsonArray();
                    foreach (var item in array) items.Add(Normalise(item, null, requestVectors));
                    return items;
                default:
                    return node?.DeepClone();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var verb = request.Method.Method;
            var path = PathOf(request);
            string? body = request.Content != null
                ? await request.Content.ReadAsStringAsync().ConfigureAwait(false)
                : null;

            var isLedger = verb == "POST" && body != null && body.Contains("$tx");
            var isApi = path.StartsWith("/api/", StringComparison.Ordinal);

            var record = new JsonObject
            {
                ["verb"] = verb,
                // results.json calls a ledger submit "ledger"; requests.json records it as the gateway it went to.
                ["base"] = isApi ? "api" : isLedger && !_requestVectors ? "ledger" : "gateway",
                ["path"] = Substitute(path),
            };
            if (body != null)
            {
                var substituted = Substitute(body);
                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(substituted);
                }
                catch (JsonException)
                {
                    parsed = substituted;
                }
                record["body"] = Normalise(parsed, null, _requestVectors);
            }
            Requests.Add(record);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers) headers[header.Key] = string.Join(",", header.Value);
            if (request.Content?.Headers.ContentType != null) headers["content-type"] = request.Content.Headers.ContentType.MediaType!;
            RequestHeaders.Add(headers);

            // A node read (an on-ledger transfer's own-stream read, tag-free fees B7): recorded above as the
            // reference's fetch stub records it, then no answer from that node, as the reference's recorder answers it.
            if (verb == "POST" && path.EndsWith("/a/stream", StringComparison.Ordinal))
            {
                throw new HttpRequestException("recorded");
            }

            if (isLedger)
            {
                if (_ledger.Count == 0) throw new HttpRequestException("connect ECONNREFUSED (scripted dead node)");
                var next = _ledger.Dequeue();
                return Reply(HttpStatusCode.OK, next.GetRawText(), null);
            }

            if (verb == "POST" && _posts.TryGetValue(path.Split('?')[0], out var post))
            {
                return Answer(post);
            }

            // GET (and the unscripted verbs the check API uses): the queue for this exact path.
            var lookup = path;
            if (!_reads.TryGetValue(lookup, out var queue) || queue.Count == 0)
            {
                throw new HttpRequestException("connect ECONNREFUSED (scripted dead gateway)");
            }
            _cursor.TryGetValue(lookup, out var position);
            var answer = queue[Math.Min(position, queue.Count - 1)];
            if (position < queue.Count - 1) _cursor[lookup] = position + 1;
            return Answer(answer);
        }

        private static HttpResponseMessage Answer(JsonElement answer)
        {
            var status = (HttpStatusCode)answer.GetProperty("status").GetInt32();
            var text = answer.TryGetProperty("text", out var textValue)
                ? textValue.GetString()!
                : answer.GetProperty("body").GetRawText();
            Dictionary<string, string>? headers = null;
            if (answer.TryGetProperty("headers", out var headerElement))
            {
                headers = headerElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
            }
            return Reply(status, Unsubstitute(text), headers);
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string text, Dictionary<string, string>? headers)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(Unsubstitute(text), Encoding.UTF8, "application/json"),
            };
            if (headers != null)
            {
                foreach (var pair in headers) response.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
            return response;
        }
    }
}
