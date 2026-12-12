using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>
    /// One id's outcome of a quorum node read. Ported from <c>NodeReadResult</c>.
    /// </summary>
    public sealed class NodeReadResult
    {
        /// <summary>
        /// True when at least <c>quorum</c> nodes agreed (and no other group
        /// matched them). A quorum that agrees the stream does not exist is
        /// <c>Ok</c> with a null <see cref="Doc"/>.
        /// </summary>
        public bool Ok { get; }

        /// <summary>
        /// The agreed state document, exactly as the nodes sent it (with
        /// <c>_id</c> and <c>_rev</c>), or null for "agreed absent" and for a
        /// failed read.
        /// </summary>
        public JsonElement? Doc { get; }

        /// <summary>What the nodes answered, when not <see cref="Ok"/>.</summary>
        public string Reason { get; }

        internal NodeReadResult(bool ok, JsonElement? doc, string reason)
        {
            Ok = ok;
            Doc = doc;
            Reason = reason;
        }
    }

    /// <summary>
    /// Stream reads straight from the public ledger nodes, with no gateway: by
    /// default from ONE node (the first in the configured order that gives a
    /// usable answer), or, opt-in (<c>quorum</c> 2 or more), accepted only
    /// when enough nodes agree. Ported from <c>node-read.ts</c>;
    /// the rule is in the tenant-tag and node-reads port spec
    /// section 1, 2 and 5.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Single node (quorum 1, the default): the nodes are asked one at a time
    /// in the order given. The first request names every id; each id the node
    /// answers (a state, or "not held") is settled by that answer and no other
    /// node is asked about it. Only the ids with no answer go to the next
    /// node. A node gives no answer for an id when the request fails, times
    /// out, is not 2xx, is over the body cap or value budget, is not a JSON
    /// array, or (for that id) is a locked marker, has a non-string
    /// <c>_rev</c> or cannot be canonicalised. An id no node answers fails.
    /// The strict-mode text below applies when <c>quorum</c> is 2 or more.
    /// </para>
    /// <para>
    /// <c>POST &lt;node&gt;/a/stream</c> with <c>{"$streams": [id, "id:stream",
    /// ...]}</c> returns an array in no promised order: the state document
    /// (<c>_id</c>, <c>_rev</c>, the contract's fields), the <c>:stream</c>
    /// meta (<c>umid</c> = the last transaction that wrote it), or
    /// <c>{"_id", "locked": true}</c> for a stream being written right now.
    /// An id the node does not hold has no element. <c>GET</c> is 403 and any
    /// <c>:volatile</c> id makes the whole request 403, so a bare-id-only
    /// check is made here before anything is sent.
    /// </para>
    /// <para>
    /// A node's answer for an id is its STATE: <c>_rev</c>, the meta
    /// <c>umid</c> and the state document itself in canonical JSON. Two
    /// answers agree only when all three are equal. A node that times out,
    /// refuses, sends a non-array or reports the stream locked gives no
    /// answer for that id and is never counted for either side. The read
    /// succeeds when the largest group has at least <c>quorum</c> members and
    /// is strictly larger than every other group. The reply is unsigned: this
    /// is a majority over nodes, not a proof.
    /// </para>
    /// </remarks>
    public static class NodeReads
    {
        /// <summary>
        /// Default node-read mode: 1 = read from one node, falling back down the list only when a node gives no
        /// answer. 2 or more = that many nodes must return the same state.
        /// </summary>
        public const int DefaultQuorum = 1;

        /// <summary>Default per-node wait for a <c>POST /a/stream</c> answer.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The product token sent as <c>User-Agent</c>. The testnet nodes sit
        /// behind Cloudflare, which refuses some default client signatures
        /// (error 1010); <see cref="HttpClient"/> sends no agent at all.
        /// </summary>
        internal const string UserAgent = "Varnir.Sdk-dotnet/0.10.0";

        /// <summary>
        /// JSON with object keys sorted (ordinal, i.e. UTF-16 code-unit order,
        /// as JavaScript sorts) at every level, arrays in order, no whitespace:
        /// the same document gives the same string on every node. Ported from
        /// <c>canonicalJson</c>; also the form the shared tenant-tag vectors'
        /// <c>canonicalTx</c> is written in.
        /// </summary>
        public static string CanonicalJson(JsonElement value)
        {
            var sb = new StringBuilder();
            // The value is read as a state document: level 1 (the key array is level 0).
            WriteCanonical(sb, value, 1, new Budget());
            return sb.ToString();
        }

        /// <summary>Bounds the slow name-decoding path so a hostile document cannot make it quadratic.</summary>
        private sealed class Budget
        {
            internal long Chars = 16L * 1024 * 1024;
        }

        /// <summary>
        /// The last property called <paramref name="name"/> (a duplicated key: the last one wins, as
        /// <c>JSON.parse</c> keeps it), or false.
        /// </summary>
        internal static bool TryGetLast(JsonElement obj, string name, out JsonElement value)
        {
            value = default;
            var found = false;
            foreach (var p in obj.EnumerateObject())
            {
                if (p.NameEquals(name)) { value = p.Value; found = true; }
            }
            return found;
        }

        /// <summary>
        /// The state document as <c>JSON.parse</c> would hand it back: the nodes' own key order, numbers reduced to
        /// the double they parse to, a duplicated key's last value. This is what was compared, so it is what a
        /// quorum read returns (a raw element could keep digits past 2^53 that the agreement key had collapsed).
        /// </summary>
        private static JsonElement Normalised(JsonElement state)
        {
            var sb = new StringBuilder();
            WriteCanonical(sb, state, 1, new Budget(), sorted: false);
            using var document = ParseBounded(Encoding.UTF8.GetBytes(sb.ToString()));
            return document.RootElement.Clone();
        }

        private static void WriteCanonical(StringBuilder sb, JsonElement value, int level, Budget budget, bool sorted = true)
        {
            // Spec rule 3: a value at level 513 or deeper is no answer. The parser limit alone cannot tell a
            // scalar at 513 from an empty container at 512, so every value is counted here.
            if (level > MaxDepth) throw new FormatException("nesting deeper than 512");
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    // A key that appears twice: the last one wins (JSON.parse).
                    var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    var order = new List<string>();
                    foreach (var p in value.EnumerateObject())
                    {
                        var key = PropertyName(p, budget);
                        if (!members.ContainsKey(key)) order.Add(key);
                        members[key] = p.Value;
                    }
                    sb.Append('{');
                    var first = true;
                    foreach (var name in sorted ? order.OrderBy(k => k, StringComparer.Ordinal).ToList() : order)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, name);
                        sb.Append(':');
                        WriteCanonical(sb, members[name], level + 1, budget, sorted);
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var firstItem = true;
                    foreach (var item in value.EnumerateArray())
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        WriteCanonical(sb, item, level + 1, budget, sorted);
                    }
                    sb.Append(']');
                    break;
                case JsonValueKind.String:
                    WriteString(sb, StringOf(value));
                    break;
                case JsonValueKind.Number:
                    // A number that overflows is no answer; it is never written as null.
                    var number = value.GetDouble();
                    if (double.IsInfinity(number) || double.IsNaN(number)) throw new FormatException("number out of range");
                    sb.Append(Activeledger.CanonicalJson.JsNumber(number));
                    break;
                case JsonValueKind.True:
                    sb.Append("true");
                    break;
                case JsonValueKind.False:
                    sb.Append("false");
                    break;
                default:
                    sb.Append("null");
                    break;
            }
        }

        /// <summary>
        /// Highest level a value may sit at (spec rule 3): the key array <c>[_rev, umid, state]</c> is level 0 and
        /// the state document level 1. In the reply (an array holding the document) every level is one deeper, so
        /// the parser gets <c>MaxDepth + 1</c> and <c>WriteCanonical</c> counts the exact level.
        /// </summary>
        internal const int MaxDepth = 512;

        /// <summary>
        /// A JSON string value decoded from its raw token. <c>GetString()</c>
        /// throws on a lone surrogate escape (such as backslash-u-d800, which
        /// JavaScript emits for a cut emoji), so honest nodes sending the
        /// same document would not agree; here a lone surrogate decodes to
        /// itself and canonicalises the same on every node.
        /// </summary>
        internal static string StringOf(JsonElement value) => Unescape(value.GetRawText());

        /// <summary>An object property's name, decoded as <see cref="StringOf"/> does.</summary>
        private static string PropertyName(JsonProperty property, Budget budget)
        {
            try
            {
                // Just the name. Throws only for a lone surrogate escape in it.
                return property.Name;
            }
            catch (InvalidOperationException)
            {
                // JsonProperty.ToString() is the raw text "name":value and costs the size of the whole value, so
                // this rare path is metered; a document that spends the budget is no answer.
                var raw = property.ToString();
                budget.Chars -= raw.Length;
                if (budget.Chars < 0) throw new FormatException("too many escaped property names");
                return Unescape(raw);
            }
        }

        /// <summary>Decode the JSON string literal that starts at index 0 of <paramref name="raw"/>.</summary>
        private static string Unescape(string raw)
        {
            var sb = new StringBuilder();
            var i = 1;
            while (i < raw.Length && raw[i] != '"')
            {
                var c = raw[i];
                if (c != '\\')
                {
                    sb.Append(c);
                    i++;
                    continue;
                }
                var e = raw[i + 1];
                i += 2;
                switch (e)
                {
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        sb.Append((char)int.Parse(raw.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break; // quote, backslash, slash
                }
            }
            return sb.ToString();
        }

        /// <summary>A string as <c>JSON.stringify</c> writes it.</summary>
        internal static void WriteString(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                // A lone surrogate is written as an escape, as the well-formed JSON.stringify does.
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c).Append(value[++i]);
                    continue;
                }
                if (char.IsSurrogate(c))
                {
                    sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    continue;
                }
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>Most values (scalars, containers and object keys together) one reply may hold (spec rule 8).</summary>
        internal const int MaxValues = 1_000_000;

        /// <summary>
        /// Counts the values in <paramref name="utf8"/> with a forward-only token scan, which builds nothing, and
        /// fails past <see cref="MaxValues"/>. <c>JsonDocument</c> indexes the whole text (about 12 bytes a value
        /// plus the copy of the text), and <c>1,1,1,...</c> is two bytes a value, so an 8 MB body must be refused
        /// before it is indexed, not after. The scan also enforces the depth limit and the strict grammar.
        /// </summary>
        internal static void CountValues(ReadOnlySpan<byte> utf8)
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth + 1 });
            var values = 0;
            while (reader.Read())
            {
                // Containers count once, at their start; end tokens add nothing; a property name counts as a key.
                if (reader.TokenType == JsonTokenType.EndArray || reader.TokenType == JsonTokenType.EndObject) continue;
                if (++values > MaxValues) throw new FormatException("reply holds more than 1000000 values");
            }
        }

        private static JsonDocument ParseBounded(byte[] utf8)
        {
            CountValues(utf8);
            return JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = MaxDepth + 1 });
        }

        /// <summary>One node's reply array, or a short reason it gave none.</summary>
        internal static async Task<(JsonElement[]? Reply, string? None)> AskNodeAsync(
            HttpClient http, string node, string body, TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, node.TrimEnd('/') + "/a/stream")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return (null, "HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                // The deadline covers the body too, not only the headers.
                var text = await ReadBodyAsync(response.Content, cts.Token).ConfigureAwait(false);
                using var document = ParseBounded(Encoding.UTF8.GetBytes(text));
                if (document.RootElement.ValueKind != JsonValueKind.Array) return (null, "not an array");
                return (document.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray(), null);
            }
            catch (Exception e) when (!(ct.IsCancellationRequested && e is OperationCanceledException))
            {
                // Any failure at all (transport, timeout, junk, hostile JSON)
                // is this one node giving no answer; it never escapes the read.
                // The caller's own cancellation is theirs to see; a node that
                // merely timed out is one node giving no answer.
                if (ct.IsCancellationRequested) throw;
                return (null, cts.IsCancellationRequested
                    ? "timed out after " + ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + " ms"
                    : "unreachable (" + e.Message + ")");
            }
        }

        /// <summary>Longest reply body read from a node (spec rule 2): a longer body is no answer.</summary>
        internal const int MaxBodyBytes = 8 * 1024 * 1024;

        /// <summary>
        /// Reads the body (at most <see cref="MaxBodyBytes"/>), giving up when <paramref name="token"/> fires even
        /// if the stream ignores it. The stream is disposed here whatever happens and the caller disposes the
        /// response, so the connection is closed and nothing keeps reading.
        /// </summary>
        private static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken token)
        {
            var declared = content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > MaxBodyBytes) throw new FormatException("reply too large");

            var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            try
            {
                var read = Task.Run(async () =>
                {
                    using var memory = new System.IO.MemoryStream();
                    var buffer = new byte[8192];
                    int n;
                    while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        if (memory.Length + n > MaxBodyBytes) throw new FormatException("reply too large");
                        memory.Write(buffer, 0, n);
                    }
                    return new UTF8Encoding(false).GetString(memory.GetBuffer(), 0, (int)memory.Length);
                });
                var gone = Task.Delay(Timeout.Infinite, token);
                if (await Task.WhenAny(read, gone).ConfigureAwait(false) != read)
                {
                    _ = read.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    token.ThrowIfCancellationRequested();
                }
                return await read.ConfigureAwait(false);
            }
            finally
            {
                // Closing the stream aborts a read that ignored the token.
                stream.Dispose();
            }
        }

        private sealed class Answer
        {
            internal int Node;
            internal string? Key;      // null = no answer
            internal string Label = string.Empty;
            internal JsonElement? Doc;
        }

        private static Answer AnswerFor(int node, JsonElement[]? reply, string? none, string id)
        {
            if (reply is null) return new Answer { Node = node, Label = none ?? "no answer" };

            JsonElement? state = null;
            JsonElement? meta = null;
            foreach (var d in reply)
            {
                if (d.ValueKind != JsonValueKind.Object) continue;
                if (!TryGetLast(d, "_id", out var docId) || docId.ValueKind != JsonValueKind.String) continue;
                var name = StringOf(docId);
                if (state is null && name == id) state = d;
                else if (meta is null && name == id + ":stream") meta = d;
            }

            if (IsLockedMarker(state) || IsLockedMarker(meta))
            {
                return new Answer { Node = node, Label = "locked" };
            }
            if (state is null) return new Answer { Node = node, Key = "absent", Label = "not found", Doc = null };

            var s = state.Value;
            if (!TryGetLast(s, "_rev", out var rev) || rev.ValueKind != JsonValueKind.String)
            {
                return new Answer { Node = node, Label = "no _rev" };
            }

            string? umid = null;
            if (meta is { } m && TryGetLast(m, "umid", out var umidValue) && umidValue.ValueKind == JsonValueKind.String)
            {
                umid = StringOf(umidValue);
            }

            var sb = new StringBuilder("[");
            WriteString(sb, StringOf(rev));
            sb.Append(',');
            if (umid is null) sb.Append("null"); else WriteString(sb, umid);
            sb.Append(',');
            WriteCanonical(sb, s, 1, new Budget());
            sb.Append(']');
            return new Answer
            {
                Node = node,
                Key = sb.ToString(),
                Label = "_rev " + StringOf(rev) + " umid " + (umid ?? "none"),
                Doc = s,
            };
        }

        private static bool IsLockedMarker(JsonElement? doc) =>
            doc is { } d &&
            TryGetLast(d, "locked", out var locked) && locked.ValueKind == JsonValueKind.True &&
            !TryGetLast(d, "_rev", out _);

        /// <summary>
        /// Reads <paramref name="ids"/> (bare stream ids, no <c>:</c> suffix)
        /// and returns, per id, the answer of the first node that gives one
        /// (<paramref name="quorum"/> 1, the default, nodes asked in order) or
        /// the state at least <paramref name="quorum"/> nodes agree on (2 or
        /// more, every node asked at once). Never throws for a node failure:
        /// a read no node answers (strict: that reaches no quorum) comes back
        /// with <see cref="NodeReadResult.Ok"/> false.
        /// </summary>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.Validation"/> for an id that is empty or
        /// contains a colon (nothing is sent: <c>:volatile</c> ids carry key
        /// material and would 403 the whole request).
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">A quorum below 1.</exception>
        public static async Task<IReadOnlyDictionary<string, NodeReadResult>> ReadStreamsAsync(
            HttpClient http,
            IReadOnlyList<string> nodes,
            IReadOnlyList<string> ids,
            int quorum = DefaultQuorum,
            TimeSpan? timeout = null,
            CancellationToken ct = default)
        {
            if (http is null) throw new ArgumentNullException(nameof(http));
            if (quorum < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(quorum),
                    "nodeReadQuorum must be a whole number of at least 1 (1 = one node, 2 or more = that many nodes must agree); got " +
                    quorum.ToString(CultureInfo.InvariantCulture) + ".");
            }
            foreach (var id in ids)
            {
                if (string.IsNullOrEmpty(id) || id.Contains(":"))
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        "A node read takes bare stream ids (no ':' suffix); got '" + id + "'.");
                }
            }

            var perNode = timeout ?? DefaultTimeout;

            if (quorum == 1)
            {
                var single = new Dictionary<string, NodeReadResult>(StringComparer.Ordinal);
                var seenBy = ids.Distinct(StringComparer.Ordinal).ToDictionary(i => i, i => new List<string>(), StringComparer.Ordinal);
                var pending = seenBy.Keys.ToList();
                for (var n = 0; n < nodes.Count && pending.Count > 0; n++)
                {
                    var (reply, none) = await AskNodeAsync(http, nodes[n], RequestBody(pending), perNode, ct).ConfigureAwait(false);
                    foreach (var id in pending)
                    {
                        Answer a;
                        try { a = AnswerFor(n, reply, none, id); }
                        catch (Exception) { a = new Answer { Node = n, Label = "unreadable reply" }; }
                        if (a.Key != null)
                        {
                            single[id] = new NodeReadResult(true, a.Doc is { } d ? Normalised(d) : (JsonElement?)null, string.Empty);
                        }
                        else
                        {
                            seenBy[id].Add("node " + (n + 1).ToString(CultureInfo.InvariantCulture) + ": " + a.Label);
                        }
                    }
                    pending = pending.Where(id => !single.ContainsKey(id)).ToList();
                }
                foreach (var id in pending)
                {
                    single[id] = new NodeReadResult(
                        false, null,
                        "none of the " + nodes.Count.ToString(CultureInfo.InvariantCulture) +
                        " ledger nodes gave a usable answer (" + string.Join("; ", seenBy[id]) + ")");
                }
                return single;
            }

            var body = RequestBody(ids);
            var replies = await Task.WhenAll(
                nodes.Select(node => AskNodeAsync(http, node, body, perNode, ct))).ConfigureAwait(false);

            var results = new Dictionary<string, NodeReadResult>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var answers = replies.Select((r, i) =>
                {
                    // One node's answer is processed on its own: whatever it
                    // sends, a failure here is that node giving no answer.
                    try { return AnswerFor(i, r.Reply, r.None, id); }
                    catch (Exception) { return new Answer { Node = i, Label = "unreadable reply" }; }
                }).ToList();
                var groups = answers
                    .Where(a => a.Key != null)
                    .GroupBy(a => a.Key!, StringComparer.Ordinal)
                    .Select(g => g.ToList())
                    .OrderByDescending(g => g.Count)
                    .ToList();
                var best = groups.Count > 0 ? groups[0] : null;
                var secondSize = groups.Count > 1 ? groups[1].Count : 0;
                if (best != null && best.Count >= quorum && secondSize < best.Count)
                {
                    results[id] = new NodeReadResult(true, best[0].Doc is { } agreed ? Normalised(agreed) : (JsonElement?)null, string.Empty);
                    continue;
                }

                var seen = string.Join("; ", answers.Select(a =>
                    "node " + (a.Node + 1).ToString(CultureInfo.InvariantCulture) + ": " + a.Label));
                results[id] = new NodeReadResult(
                    false, null,
                    quorum.ToString(CultureInfo.InvariantCulture) + " of " +
                    nodes.Count.ToString(CultureInfo.InvariantCulture) +
                    " ledger nodes must return the same state, and they did not (" + seen + ")");
            }
            return results;
        }

        /// <summary>
        /// The exact request body: every id followed by its <c>:stream</c> id,
        /// in the caller's order.
        /// </summary>
        internal static string RequestBody(IReadOnlyList<string> ids)
        {
            var array = new JsonArray();
            foreach (var id in ids)
            {
                array.Add(id);
                array.Add(id + ":stream");
            }
            var body = new JsonObject();
            body.Set("$streams", array);
            return Activeledger.CanonicalJson.Stringify(body);
        }
    }
}
