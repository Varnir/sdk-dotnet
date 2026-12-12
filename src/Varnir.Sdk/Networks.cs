using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>One chain's identity and money-shape facts.</summary>
    public sealed class ChainConfig
    {
        /// <summary>The short name a caller passes, e.g. <c>niles</c>.</summary>
        public string Alias { get; }

        /// <summary>A human-readable name, for display only.</summary>
        public string Label { get; }

        /// <summary>The spelling the ledger stores, e.g. <c>TRX-NILE</c>.</summary>
        public string LedgerCode { get; }

        /// <summary>Which L1 wallet pool serves this chain.</summary>
        public string PoolSymbol { get; }

        /// <summary>The native asset's ticker, e.g. <c>TRX</c>.</summary>
        public string NativeSymbol { get; }

        /// <summary>Decimal places the native asset uses.</summary>
        public int NativeDecimals { get; }

        /// <summary>Raw smallest units held back from a native send to cover L1 gas.</summary>
        public string NativeSendGasReserve { get; }

        internal ChainConfig(
            string alias, string label, string ledgerCode, string poolSymbol,
            string nativeSymbol, int nativeDecimals, string nativeSendGasReserve)
        {
            Alias = alias;
            Label = label;
            LedgerCode = ledgerCode;
            PoolSymbol = poolSymbol;
            NativeSymbol = nativeSymbol;
            NativeDecimals = nativeDecimals;
            NativeSendGasReserve = nativeSendGasReserve;
        }
    }

    /// <summary>
    /// Chain identity: aliases, ledger codes, decimals.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ported from the TypeScript SDK's <c>src/networks.ts</c> and
    /// the network-codes package's <c>index.ts</c>. See the SDK core contract,
    /// section 5.
    /// </para>
    /// <para>A chain is nameable three ways and they are <b>not</b> interchangeable:</para>
    /// <list type="bullet">
    /// <item><description>the <b>alias</b> a caller passes (<c>sep</c>, <c>niles</c>, <c>tbnb</c>)</description></item>
    /// <item><description>the <b>ledger code</b> the ledger stores (<c>SEP</c>, <c>TRX-NILE</c>, <c>tBNB</c>)</description></item>
    /// <item><description>the <b>registry key</b> the on-ledger token registry uses (upper-case)</description></item>
    /// </list>
    /// <para>
    /// Getting this wrong does not throw; it silently addresses a different
    /// asset. So every conversion goes through this class rather than an ad-hoc
    /// <c>ToUpper()</c> at a call site.
    /// </para>
    /// </remarks>
    public static class Networks
    {
        /// <summary>Ethereum Sepolia.</summary>
        public const string Sepolia = "sep";

        /// <summary>Tron Nile.</summary>
        public const string TronNile = "niles";

        /// <summary>BNB Smart Chain testnet.</summary>
        public const string BnbTestnet = "tbnb";

        /// <summary>Base Sepolia. Its ledger code is the same string.</summary>
        public const string BaseSepolia = "base-sepolia";

        /// <summary>Polygon Amoy. Its ledger code is the same string.</summary>
        public const string PolygonAmoy = "polygon-amoy";

        /// <summary>Arbitrum Sepolia. Its ledger code is the same string.</summary>
        public const string ArbSepolia = "arb-sepolia";

        /// <summary>
        /// Every known chain, keyed by alias, in registry order - read from the
        /// embedded network registry (<c>networks.json</c>, the file
        /// <c>generate.ts</c> writes from
        /// <c>@varnir/network-codes</c>), not written out by hand.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, ChainConfig> Chains = LoadChains();

        /// <summary>The embedded network registry, verbatim.</summary>
        internal static string NetworksJson()
        {
            using var stream = typeof(Networks).Assembly.GetManifestResourceStream("Varnir.Sdk.networks.json")
                ?? throw new InvalidOperationException("embedded networks.json is missing");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private static IReadOnlyDictionary<string, ChainConfig> LoadChains() => ChainsFromRegistry(NetworksJson());

        /// <summary>The aliases of the chains in one environment (<c>testnet</c>), in registry order.</summary>
        public static IReadOnlyList<string> ChainsForEnvironment(string environment)
        {
            var environments = new Dictionary<string, string>();
            using (var doc = JsonDocument.Parse(NetworksJson()))
            {
                foreach (var n in doc.RootElement.GetProperty("networks").EnumerateArray())
                {
                    environments[n.GetProperty("canonical").GetString()!] = n.GetProperty("environment").GetString()!;
                }
            }
            return Chains.Keys
                .Where(alias => environments.TryGetValue(alias, out var env) && env == environment)
                .ToArray();
        }

        /// <summary>
        /// The chain table from a networks.json document: every enabled testnet
        /// entry with a pregen pool (generate.ts's rule), keyed by alias, in registry order - the same rule
        /// as the TypeScript reference.
        /// </summary>
        internal static IReadOnlyDictionary<string, ChainConfig> ChainsFromRegistry(string json)
        {
            var chains = new Dictionary<string, ChainConfig>();
            using var doc = JsonDocument.Parse(json);
            foreach (var n in doc.RootElement.GetProperty("networks").EnumerateArray())
            {
                if (!n.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) continue;
                if (!n.TryGetProperty("pool", out var pool) || pool.ValueKind != JsonValueKind.Object) continue;
                if (!n.TryGetProperty("environment", out var env) || env.GetString() != "testnet") continue;
                var alias = n.GetProperty("canonical").GetString()!;
                chains[alias] = new ChainConfig(
                    alias,
                    n.GetProperty("label").GetString()!,
                    n.GetProperty("ledger").GetString()!,
                    pool.GetProperty("symbol").GetString()!,
                    n.GetProperty("nativeSymbol").GetString()!,
                    n.GetProperty("nativeDecimals").GetInt32(),
                    n.GetProperty("nativeGasReserve").GetString()!);
            }
            return chains;
        }

        // Every spelling that resolves to a chain - alias and ledger code, folded.
        private static readonly Dictionary<string, ChainConfig> Index = BuildIndex();

        private static Dictionary<string, ChainConfig> BuildIndex()
        {
            var index = new Dictionary<string, ChainConfig>(StringComparer.Ordinal);
            foreach (var config in Chains.Values)
            {
                index[config.Alias.ToLowerInvariant()] = config;
                index[config.LedgerCode.ToLowerInvariant()] = config;
            }
            return index;
        }

        /// <summary>
        /// ANY registry network, enabled or not, by canonical code, ledger
        /// code or alias (case-insensitive): its entry, or null when the
        /// registry does not carry it.
        /// </summary>
        internal static JsonElement? RegistryEntry(string network)
        {
            if (network is null) throw new ArgumentNullException(nameof(network));
            var want = network.Trim().ToLowerInvariant();
            using var doc = JsonDocument.Parse(NetworksJson());
            foreach (var n in doc.RootElement.GetProperty("networks").EnumerateArray())
            {
                var names = new List<string?> { n.GetProperty("canonical").GetString(), n.GetProperty("ledger").GetString() };
                if (n.TryGetProperty("aliases", out var aliases))
                {
                    names.AddRange(aliases.EnumerateArray().Select(a => a.GetString()));
                }
                if (names.Any(x => x != null && x.ToLowerInvariant() == want)) return n.Clone();
            }
            return null;
        }

        /// <summary>
        /// The family of ANY registry network, enabled or not: <c>evm</c>,
        /// <c>tron</c>, <c>solana</c> or <c>bitcoin</c>; null for a code the
        /// registry does not carry. Unlike <see cref="ChainConfig"/> it reads
        /// the whole registry, so a disabled network such as
        /// <c>btc-testnet4</c> still answers.
        /// </summary>
        public static string? NetworkFamily(string network) =>
            RegistryEntry(network)?.GetProperty("family").GetString();

        /// <summary>
        /// Resolve a chain by alias (<c>"sep"</c>) or ledger code (<c>"SEP"</c>).
        /// </summary>
        /// <remarks>
        /// Throws rather than guessing: an unknown chain resolving to a default
        /// would address the wrong asset silently.
        /// </remarks>
        /// <exception cref="ArgumentException">The chain is not known.</exception>
        public static ChainConfig ChainConfig(string network)
        {
            if (network is null) throw new ArgumentNullException(nameof(network));
            if (Index.TryGetValue(network.Trim().ToLowerInvariant(), out var config)) return config;

            throw new ArgumentException(
                $"unknown chain '{network}' - known aliases: " +
                string.Join(", ", Chains.Values.Select(c => c.Alias)),
                nameof(network));
        }

        /// <summary>
        /// Reverse of <see cref="ChainConfig"/>'s ledger code: <c>"TRX-NILE"</c>
        /// to <c>"niles"</c>. <c>null</c> when unknown.
        /// </summary>
        public static string? ChainFromLedgerCode(string ledgerCode)
        {
            if (ledgerCode is null) return null;
            return Index.TryGetValue(ledgerCode.Trim().ToLowerInvariant(), out var config)
                ? config.Alias
                : null;
        }

        /// <summary>
        /// The ledger's own spelling for a chain.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Returns the code <b>exactly</b> as <see cref="Chains"/> declares it,
        /// including the mixed-case <c>tBNB</c>. An unrecognised value comes back
        /// trimmed and upper-cased, matching the convention the ad-hoc folds used
        /// before this was centralised.
        /// </para>
        /// <para>
        /// <c>tBNB</c> here versus <c>TBNB</c> in the on-ledger registry is a
        /// real, acknowledged inconsistency (core contract section 10.2), not a
        /// bug in this method. A call site that needs <c>TBNB</c> wants
        /// <see cref="ToRegistryNetworkKey"/>; switching one for the other
        /// addresses a different asset.
        /// </para>
        /// </remarks>
        public static string ToLedgerCode(string network)
        {
            if (network is null) throw new ArgumentNullException(nameof(network));
            var trimmed = network.Trim();
            return Index.TryGetValue(trimmed.ToLowerInvariant(), out var config)
                ? config.LedgerCode
                : trimmed.ToUpperInvariant();
        }

        /// <summary>
        /// The upper-case key the on-ledger token registry is keyed by.
        /// </summary>
        /// <remarks>
        /// This is where <c>tBNB</c> becomes <c>TBNB</c>. Deliberately a separate
        /// method so the difference is a decision at the call site rather than a
        /// casing accident.
        /// </remarks>
        public static string ToRegistryNetworkKey(string network) =>
            ToLedgerCode(network).ToUpperInvariant();
    }
}
