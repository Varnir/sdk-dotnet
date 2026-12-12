using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>A trusted address a candidate resembles (<see cref="AddressLookalike.Find"/>).</summary>
    public sealed class Lookalike
    {
        /// <summary>The trusted address (as given) the candidate resembles.</summary>
        public string Of { get; }

        /// <summary><c>strong</c> or <c>weak</c>.</summary>
        public string Level { get; }

        /// <summary>How many leading characters (of the comparable part) match.</summary>
        public int Start { get; }

        /// <summary>How many trailing characters (of the comparable part) match.</summary>
        public int End { get; }

        internal Lookalike(string of, string level, int start, int end)
        {
            Of = of;
            Level = level;
            Start = start;
            End = end;
        }
    }

    /// <summary>
    /// Address poisoning: is a destination a LOOKALIKE of one the user already
    /// pays? The one rule every client uses, so they all agree.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Trusted</b> means addresses the user has PAID or SAVED, plus their own
    /// wallets. NEVER pass addresses that have only sent TO the user: that is
    /// where the attacker's dust address lives.
    /// </para>
    /// <para>
    /// A null result means "no lookalike" ONLY if the address parsed; validate
    /// the exact string with <see cref="L1Address.Problem"/> first and pass that
    /// same string here. Strong: the first 3 and last 4 characters match. Weak:
    /// the first 2 and last 2, or 6 or more at ONE end. EVM and bech32 ignore
    /// case; Tron and legacy Bitcoin base58 compare ends case-folded but equality
    /// stays exact.
    /// </para>
    /// </remarks>
    public static class AddressLookalike
    {
        private const int StrongStart = 3;
        private const int StrongEnd = 4;
        private const int WeakStart = 2;
        private const int WeakEnd = 2;
        private const int OneEnd = 6;

        private const string Base58 = "[1-9A-HJ-NP-Za-km-z]";

        private static readonly Regex EvmShape = new Regex("^0x[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);
        private static readonly Regex TronShape = new Regex("^T" + Base58 + "{33}$", RegexOptions.CultureInvariant);
        private static readonly Regex Bech32Shape =
            new Regex("^(?:bc|tb|bcrt)1[a-z0-9]{10,}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex LegacyShape =
            new Regex("^[123mn]" + Base58 + "{25,34}$", RegexOptions.CultureInvariant);

        private sealed class Comparable
        {
            internal string Kind = string.Empty;
            internal string Part = string.Empty;
            internal string Full = string.Empty;
        }

        private static Comparable? ComparablePart(string network, string? address)
        {
            var family = Networks.NetworkFamily(network);
            if (family is null || address is null) return null;
            var a = address.Trim();
            switch (family)
            {
                case "evm":
                    return EvmShape.IsMatch(a)
                        ? new Comparable { Kind = "evm", Part = a.Substring(2).ToLowerInvariant(), Full = a.ToLowerInvariant() }
                        : null;
                case "tron":
                    return TronShape.IsMatch(a)
                        ? new Comparable { Kind = "tron", Part = a.Substring(1), Full = a }
                        : null;
                case "bitcoin":
                    if (Bech32Shape.IsMatch(a) && (a == a.ToLowerInvariant() || a == a.ToUpperInvariant()))
                    {
                        var lower = a.ToLowerInvariant();
                        var hrp = lower.StartsWith("bcrt", StringComparison.Ordinal) ? 4 : 2;
                        return new Comparable { Kind = "bech32", Part = lower.Substring(hrp + 2), Full = lower };
                    }
                    return LegacyShape.IsMatch(a)
                        ? new Comparable { Kind = "base58", Part = a.Substring(1), Full = a }
                        : null;
                default:
                    return null;
            }
        }

        private static int SharedPrefix(string a, string b)
        {
            var max = Math.Min(a.Length, b.Length);
            var i = 0;
            while (i < max && a[i] == b[i]) i++;
            return i;
        }

        private static int SharedSuffix(string a, string b, int limit)
        {
            var max = Math.Min(Math.Min(a.Length, b.Length), limit);
            var i = 0;
            while (i < max && a[a.Length - 1 - i] == b[b.Length - 1 - i]) i++;
            return i;
        }

        /// <summary>True when both are the same address on this network (case rules above).</summary>
        public static bool SameAddress(string network, string a, string b)
        {
            var x = ComparablePart(network, a);
            var y = ComparablePart(network, b);
            return x != null && y != null && x.Kind == y.Kind && x.Full == y.Full;
        }

        /// <summary>
        /// The trusted address <paramref name="candidate"/> most resembles, or
        /// null. A candidate equal to a trusted address is known, not a lookalike.
        /// </summary>
        public static Lookalike? Find(string network, string candidate, IEnumerable<string> trusted)
        {
            var c = ComparablePart(network, candidate);
            if (c is null || trusted is null) return null;

            // Base58 kinds are matched ignoring case at the ends; equality below stays exact.
            var folded = c.Kind == "tron" || c.Kind == "base58";
            string Cmp(string part) => folded ? part.ToLowerInvariant() : part;
            var cPart = Cmp(c.Part);

            Lookalike? best = null;
            var bestScore = -1;
            foreach (var k in trusted)
            {
                var p = ComparablePart(network, k);
                if (p is null || p.Kind != c.Kind) continue;
                // The very same address (the full normalised string) is known, not a lookalike.
                if (p.Full == c.Full) return null;
                var pPart = Cmp(p.Part);
                // Same compared part but a different prefix, or only a different
                // case on a base58 kind: not the same address, and as close as it gets.
                if (pPart == cPart)
                {
                    var exactScore = 2000 + cPart.Length;
                    if (exactScore > bestScore)
                    {
                        bestScore = exactScore;
                        best = new Lookalike(k, "strong", cPart.Length, 0);
                    }
                    continue;
                }

                var start = SharedPrefix(cPart, pPart);
                var end = SharedSuffix(cPart, pPart, Math.Min(cPart.Length, pPart.Length) - start);
                string? level = null;
                if (start >= StrongStart && end >= StrongEnd)
                {
                    level = "strong";
                }
                else if ((start >= WeakStart && end >= WeakEnd) || start >= OneEnd || end >= OneEnd)
                {
                    level = "weak";
                }
                if (level is null) continue;

                var score = (level == "strong" ? 1000 : 0) + start + end;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new Lookalike(k, level, start, end);
                }
            }
            return best;
        }
    }
}
