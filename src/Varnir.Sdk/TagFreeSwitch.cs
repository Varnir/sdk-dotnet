using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk
{
    /// <summary>
    /// Whether tag-free tenancy fees (<c>tenantFeeFromIdentity</c> on Varnir.CryptoTransfer) are on, read from the public
    /// ledger nodes. Port of the TypeScript SDK's <c>src/tag-free-switch.ts</c> (shared vectors
    /// <c>pay-invoice-mb.json</c> <c>switchReads</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The switch is contract data: each node serves <c>&lt;CryptoTransfer id&gt;:data</c> to <c>POST /a/stream</c>, the
    /// switch at <c>data.tenantFeeFromIdentity</c>; the contract reads it as on only when <c>enabled</c> is exactly
    /// <c>true</c>. Contract data is node-local and the ledger decides by majority, so this answers ON only when MORE
    /// THAN HALF of the configured nodes each serve a document with <c>enabled</c> true. Anything else is OFF: a node
    /// that does not answer, times out, answers too much, serves no such document, or reads off; no nodes configured; a
    /// contract id that is not 64 hex. A node listed twice (the same URL) is asked and counted once.
    /// </para>
    /// <para>
    /// Never throws (only the caller's own cancellation). Answers are cached per (contract id, node list) for
    /// <see cref="CacheTime"/>, in memory only; a read no node answered is OFF, cached for
    /// <see cref="FailedCacheTime"/> only. <c>fresh</c> skips the cached answer and asks the nodes now (a signer's last
    /// check before signing); it still fails closed and still stores what it read.
    /// </para>
    /// </remarks>
    public static class TagFreeSwitch
    {
        /// <summary>How long an answer (ON or OFF) is reused before the nodes are asked again.</summary>
        public static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(2);

        /// <summary>How long a read that no node answered (OFF) is reused: short, so a recovered node set is read again soon.</summary>
        public static readonly TimeSpan FailedCacheTime = TimeSpan.FromSeconds(30);

        /// <summary>Per-node wait for the switch read; the nodes are asked at once, so this bounds the whole read.</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private static readonly Regex Hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
        private static readonly ConcurrentDictionary<string, (bool On, long Until)> Cache = new ConcurrentDictionary<string, (bool, long)>(StringComparer.Ordinal);

        /// <summary>Forgets every cached answer (tests, or a caller that must read afresh).</summary>
        public static void ClearCache() => Cache.Clear();

        /// <summary>One node's reply (null: no answer): whether it serves the <c>:data</c> document with the switch exactly on.</summary>
        private static bool ReadsOn(JsonElement[]? reply, string dataId)
        {
            if (reply is null) return false;
            try
            {
                foreach (var d in reply)
                {
                    if (d.ValueKind != JsonValueKind.Object) continue;
                    if (!d.TryGetProperty("_id", out var docId) || docId.ValueKind != JsonValueKind.String || docId.GetString() != dataId) continue;
                    return d.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("tenantFeeFromIdentity", out var sw) && sw.ValueKind == JsonValueKind.Object
                        && sw.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True only when more than half of <paramref name="nodes"/> serve <c>&lt;cryptoTransferId&gt;:data</c> with
        /// <c>tenantFeeFromIdentity.enabled</c> exactly true (see the remarks). Cached; never throws; fails closed (false).
        /// </summary>
        public static async Task<bool> ReadFromNodesAsync(
            HttpClient http,
            IReadOnlyList<string> nodes,
            string? cryptoTransferId,
            bool fresh = false,
            TimeSpan? timeout = null,
            Func<long>? now = null,
            CancellationToken ct = default)
        {
            try
            {
                // One vote per node: the same URL listed twice is asked once and counted once.
                var unique = (nodes ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
                if (http is null || cryptoTransferId is null || !Hex64.IsMatch(cryptoTransferId) || unique.Count == 0) return false;
                var clock = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                var key = cryptoTransferId + "|" + string.Join(",", unique);
                if (!fresh && Cache.TryGetValue(key, out var hit) && clock() < hit.Until) return hit.On;

                var dataId = cryptoTransferId + ":data";
                var body = new JsonObject { ["$streams"] = new JsonArray(dataId) }.ToJsonString();
                var perNode = timeout ?? Timeout;
                var replies = await Task.WhenAll(unique.Select(async node =>
                {
                    try { return (await NodeReads.AskNodeAsync(http, node, body, perNode, ct).ConfigureAwait(false)).Reply; }
                    catch (Exception) when (!ct.IsCancellationRequested) { return null; }
                })).ConfigureAwait(false);

                if (replies.All(r => r is null))
                {
                    // No node answered at all: OFF, remembered only briefly.
                    Cache[key] = (false, clock() + (long)FailedCacheTime.TotalMilliseconds);
                    return false;
                }
                var on = replies.Count(r => ReadsOn(r, dataId)) * 2 > unique.Count;
                Cache[key] = (on, clock() + (long)CacheTime.TotalMilliseconds);
                return on;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }
}
