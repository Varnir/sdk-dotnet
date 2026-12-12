using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>
    /// One entry node per shared stream: which ledger node a tenant-scoped
    /// write enters through. Ported from <c>entry-node.ts</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Measured on a four-node Activeledger network: when several
    /// transactions that write the SAME stream enter through DIFFERENT nodes
    /// at once, none commits (each node locks the stream for its own entry
    /// transaction and votes the others down), and the stream stays locked
    /// for about 70 s. Through one node the same load runs in order. So every
    /// writer of a tenant's shard enters through the node chosen from the
    /// tenant's label, the same node on every gateway, minigate and SDK.
    /// </para>
    /// <para>
    /// The choice is rendezvous hashing over node POSITIONS in the configured
    /// list, not their URLs (the gateways name the same node differently), so
    /// the list must be in the network's order. The golden vectors in
    /// <c>EntryNodeTests</c> are the same five the TypeScript, minigate and
    /// tenant-gateway suites assert.
    /// </para>
    /// </remarks>
    public static class EntryNode
    {
        private static readonly Regex LockRefusal = new Regex("Busy Locks|IBL01", RegexOptions.Compiled);

        /// <summary>
        /// The ONE label every tenant-scoped write is routed by: the tenant id,
        /// lower case. A sub-tenant's transfer is routed by its PARENT's id
        /// (<see cref="MembershipTransfer.EntryLabel"/>).
        /// </summary>
        public static string TenantEntryLabel(string tenantId) => tenantId.ToLowerInvariant();

        /// <summary>
        /// <paramref name="nodes"/> in rendezvous order for
        /// <paramref name="streamId"/>: the first is the stream's entry node,
        /// and each next one is where every writer goes when the ones before
        /// it are unreachable.
        /// </summary>
        public static IReadOnlyList<T> Order<T>(IReadOnlyList<T> nodes, string streamId)
        {
            if (nodes is null) throw new ArgumentNullException(nameof(nodes));
            using var sha = SHA256.Create();
            return nodes
                .Select((node, i) => (Node: node, Index: i, Score: Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(streamId + "#" + i.ToString(CultureInfo.InvariantCulture))))))
                // Highest score first (lower-case hex compares as the TS
                // string comparison does); equal scores keep list order.
                .OrderByDescending(s => s.Score, StringComparer.Ordinal)
                .ThenBy(s => s.Index)
                .Select(s => s.Node)
                .ToList();
        }

        /// <summary>
        /// A refusal because the stream was locked by another transaction
        /// ("Busy Locks", status 100, or a peer's IBL01).
        /// </summary>
        public static bool IsLockRefusal(string message) => LockRefusal.IsMatch(message ?? string.Empty);

        /// <summary>
        /// The wait before retry <paramref name="attempt"/> (1-based) after a
        /// lock refusal: doubling from <paramref name="baseMs"/>, jittered to
        /// 50-100%.
        /// </summary>
        public static long LockRetryDelayMs(int attempt, long baseMs, Func<double> random) =>
            (long)Math.Round(baseMs * Math.Pow(2, attempt - 1) * (0.5 + random() / 2), MidpointRounding.AwayFromZero);

        private static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
