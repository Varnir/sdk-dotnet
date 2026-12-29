using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;
using Org.BouncyCastle.Crypto.Digests;

namespace Varnir.Sdk
{
    /// <summary>
    /// A client for one identity on one network.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reads need no key. Writes need the private half, and a client
    /// constructed without one refuses them by saying so rather than failing
    /// somewhere less informative.
    /// </para>
    /// <para>
    /// Every method is async because every method is a network call; there are
    /// deliberately no blocking wrappers, since a synchronous facade over
    /// HTTP is how a UI thread deadlocks.
    /// </para>
    /// </remarks>
    public sealed partial class VarnirClient : IDisposable
    {
        /// <summary>The partition key a chain's own coin lives under, as opposed to a token.</summary>
        public const string NativeTokenKey = "#native";

        private readonly Transport _transport;
        private readonly bool _ownsTransport;
        private readonly string? _privateKey;
        private readonly int _nodeReadQuorum;
        private readonly bool _nodeReadGatewayFallback;
        private readonly bool _allowSingleNodeInvoiceReads;
        private readonly bool _allowSingleNodeRecoveryReads;
        private readonly bool _strictReservedGuard;
        private readonly Action<string>? _onWarning;

        /// <summary>
        /// Per-node wait for a node read. Settable only so tests can shorten
        /// it; not public API.
        /// </summary>
        internal TimeSpan NodeReadTimeout { get; set; } = NodeReads.DefaultTimeout;

        /// <summary>
        /// The HTTP stack the scanner REST calls use directly.
        /// </summary>
        /// <remarks>
        /// The gateway and node calls go through <see cref="Transport"/>, which
        /// exists to fail over across hosts. The scanner API is a single origin
        /// with nothing to fail over to, so those calls use this instead of
        /// pretending a one-element host list is failover.
        /// </remarks>
        private readonly HttpClient RawHttp;

        /// <summary>This client's identity stream id.</summary>
        public string Identity { get; }

        /// <summary>The deployment this client talks to.</summary>
        public NetworkConfig Config { get; }

        /// <summary>Creates a client for an identity.</summary>
        /// <param name="identity">The identity stream id.</param>
        /// <param name="network">A known network name. Ignored when <paramref name="config"/> is given.</param>
        /// <param name="config">An explicit deployment, for local-dev and private testnets.</param>
        /// <param name="privateKey">Only needed for writes. A read client holds no key material.</param>
        /// <param name="http">An existing HttpClient to share. Not disposed with this client.</param>
        /// <param name="nodeReadQuorum">
        /// Reads made straight from the ledger nodes (the tenant master, a
        /// sub-tenant's parent and this identity's <c>tm</c> for a tenant-tagged
        /// <see cref="TransferOnLedgerAsync"/>, via <c>POST /a/stream</c>) are
        /// come from ONE node by default (1: the first node, in the configured
        /// order, that gives a usable answer; the ledger re-checks everything
        /// when it runs the transfer). 2 or more: accepted only when at least
        /// this many nodes return the same state. A whole number, at least 1.
        /// </param>
        /// <param name="nodeReadGatewayFallback">
        /// When a node read cannot reach <paramref name="nodeReadQuorum"/>,
        /// read that stream through the gateways' <c>/console/stream</c>
        /// instead (one gateway's word). Default false: no gateway is asked and
        /// the read fails with <see cref="VarnirErrorCode.TenantReadFailed"/>.
        /// </param>
        /// <param name="strictReservedGuard">
        /// The advisory reserved-balance guard (a send, order or swap that would
        /// strand this identity's own open orders) is best-effort by default: a
        /// failure reading the order book lets the operation proceed. When set,
        /// that failure throws <see cref="VarnirErrorCode.NodeUnreachable"/>
        /// instead. The Varnir.Swap contract guarantees fund safety either way.
        /// </param>
        /// <param name="onWarning">
        /// Receives a message when the advisory reserved/available guard could not read the open orders and
        /// the operation proceeded without it (the reference's <c>console.warn</c>). Null = silent.
        /// </param>
        /// <param name="allowSingleNodeInvoiceReads">
        /// The reads behind an invoice's pay-to address, the next-free-amount recompute and the retry
        /// lookups use at least 2 agreeing ledger nodes whatever <paramref name="nodeReadQuorum"/> says,
        /// except for the testnet's own invoices contract id, which keeps the client's quorum. Set this
        /// ONLY for a private dev/test ledger to keep a single-node quorum with another contract id.
        /// The gateway fallback is never used for these reads either way.
        /// </param>
        /// <param name="allowSingleNodeRecoveryReads">
        /// Social recovery reads (a guardian config, a record's approvals and withdraw counts, the bond in force) need 2
        /// agreeing ledger nodes whatever <paramref name="nodeReadQuorum"/> says, testnet included, and never use the
        /// gateway fallback. Set this to read them with <paramref name="nodeReadQuorum"/> alone: ONLY for a private
        /// dev/test ledger with one node.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="nodeReadQuorum"/> is below 1.</exception>
        public VarnirClient(
            string identity,
            string network = VarnirNetworks.Testnet,
            NetworkConfig? config = null,
            string? privateKey = null,
            HttpClient? http = null,
            int nodeReadQuorum = NodeReads.DefaultQuorum,
            bool nodeReadGatewayFallback = false,
            bool strictReservedGuard = false,
            Action<string>? onWarning = null,
            bool allowSingleNodeInvoiceReads = false,
            bool allowSingleNodeRecoveryReads = false)
        {
            _onWarning = onWarning;
            _allowSingleNodeInvoiceReads = allowSingleNodeInvoiceReads;
            _allowSingleNodeRecoveryReads = allowSingleNodeRecoveryReads;
            if (string.IsNullOrEmpty(identity))
            {
                throw new ArgumentException("an identity is required", nameof(identity));
            }
            if (nodeReadQuorum < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(nodeReadQuorum),
                    "nodeReadQuorum must be a whole number of at least 1 (1 = one node, 2 or more = that many nodes must agree); got " +
                    nodeReadQuorum.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
            }

            _nodeReadQuorum = nodeReadQuorum;
            _nodeReadGatewayFallback = nodeReadGatewayFallback;
            _strictReservedGuard = strictReservedGuard;
            Identity = identity;
            Config = config ?? VarnirNetworks.Get(network);
            _privateKey = privateKey;
            RawHttp = http ?? new HttpClient { Timeout = Transport.DefaultTimeout };
            _transport = new Transport(RawHttp);
            _ownsTransport = http is null;
        }

        /// <summary>
        /// A client for the identity a public key owns.
        /// </summary>
        /// <remarks>
        /// The identity id is DERIVED, not looked up — see
        /// <see cref="Keys.ComputeIdentity"/> — so this needs no network call
        /// and works before the identity has ever been onboarded.
        /// </remarks>
        public static VarnirClient ForPublicKey(
            string publicKey,
            string network = VarnirNetworks.Testnet,
            NetworkConfig? config = null,
            HttpClient? http = null,
            int nodeReadQuorum = NodeReads.DefaultQuorum,
            bool nodeReadGatewayFallback = false) =>
            new VarnirClient(
                Keys.ComputeIdentity(publicKey), network, config, http: http,
                nodeReadQuorum: nodeReadQuorum, nodeReadGatewayFallback: nodeReadGatewayFallback);

        /// <summary>
        /// A client that can sign, for the identity a generated key pair owns.
        /// </summary>
        /// <remarks>
        /// The pairing for <see cref="Signing.GenerateKey"/>, and the one to
        /// reach for by default. Unlike <see cref="ForPrivateKey"/> it works
        /// for every key type, because it is handed the public half rather
        /// than having to derive it — and deriving it is impossible for the
        /// post-quantum schemes, which are what the ledger onboards with.
        /// </remarks>
        public static VarnirClient ForKeyPair(
            KeyPairHex keyPair,
            string network = VarnirNetworks.Testnet,
            NetworkConfig? config = null,
            HttpClient? http = null,
            int nodeReadQuorum = NodeReads.DefaultQuorum,
            bool nodeReadGatewayFallback = false)
        {
            if (keyPair is null) throw new ArgumentNullException(nameof(keyPair));
            return new VarnirClient(
                Keys.ComputeIdentity(keyPair.PublicKey), network, config,
                keyPair.PrivateKey, http, nodeReadQuorum, nodeReadGatewayFallback);
        }

        /// <summary>
        /// A client that can sign, for the identity a private key owns.
        /// </summary>
        /// <remarks>
        /// Classical keys only: the public half is derived from the private
        /// one, which secp256k1 allows and the post-quantum schemes do not. A
        /// post-quantum caller knows both halves already and should use the
        /// constructor with an explicit identity.
        /// </remarks>
        public static VarnirClient ForPrivateKey(
            string privateKey,
            string network = VarnirNetworks.Testnet,
            NetworkConfig? config = null,
            HttpClient? http = null,
            int nodeReadQuorum = NodeReads.DefaultQuorum,
            bool nodeReadGatewayFallback = false)
        {
            if (Keys.IsPostQuantum(privateKey))
            {
                throw new ArgumentException(
                    "a post-quantum private key cannot derive its own public half - " +
                    "construct the client with an explicit identity and pass privateKey",
                    nameof(privateKey));
            }

            var publicKey = Signing.PublicKeyForPrivateKey(privateKey);
            return new VarnirClient(
                Keys.ComputeIdentity(publicKey), network, config, privateKey, http,
                nodeReadQuorum, nodeReadGatewayFallback);
        }

        /// <inheritdoc />
        /// <remarks>
        /// An <see cref="HttpClient"/> the caller supplied is NOT disposed: it
        /// is theirs, and .NET's socket-exhaustion guidance is to share one for
        /// the life of the process.
        /// </remarks>
        public void Dispose()
        {
            _transport.Dispose();
            if (_ownsTransport) RawHttp.Dispose();
        }

        // -- raw state --------------------------------------------------------

        /// <summary>The identity's ledger stream document, exactly as stored.</summary>
        public Task<JsonElement> GetIdentityStreamAsync(CancellationToken ct = default) =>
            _transport.GatewayGetAsync(Config.Gateways, $"/console/stream/{Identity}", ct);

        /// <summary>
        /// The identity's meta document - authorities live here, not on the
        /// plain stream document <see cref="GetIdentityStreamAsync"/> reads -
        /// read straight off the ledger via a gateway, not through any
        /// scanner-side index.
        /// </summary>
        private Task<JsonElement> GetIdentityMetaAsync(CancellationToken ct) =>
            _transport.GatewayGetAsync(
                // The reference sends encodeURIComponent(`${id}:stream`): the colon is escaped.
                Config.Gateways, "/console/stream/" + Uri.EscapeDataString(Identity + ":stream"), ct);

        /// <summary>
        /// gatewayGet answers with whatever the node sent: minigate's
        /// not-found and error paths reply with an <c>{error}</c> (or
        /// <c>{notFound}</c>) object even on a 200. Reading a field off either
        /// silently yields nothing, which would make a transient node failure
        /// indistinguishable from "this identity has no keys". Every caller
        /// of <see cref="GetIdentityMetaAsync"/>/<see cref="GetIdentityStreamAsync"/>
        /// that needs the read to be real, not just present, checks here
        /// first.
        /// </summary>
        private static JsonElement RequireStreamDoc(JsonElement doc, string what)
        {
            if (doc.ValueKind != JsonValueKind.Object)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotFound,
                    $"{what} could not be read: the gateway answered {Json.AsText(doc)}.");
            }

            var notFound = doc.TryGetProperty("notFound", out var notFoundValue) &&
                            notFoundValue.ValueKind == JsonValueKind.True;
            var error = Json.Str(doc, "error");
            if (notFound || error != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotFound,
                    $"{what} could not be read: {error ?? "the gateway reported it as not found"}.");
            }

            return doc;
        }

        /// <summary>
        /// Whether this identity is on the ledger. A ground-truth read via a
        /// gateway, not of any index or cache.
        /// </summary>
        /// <remarks>
        /// Ported from the TypeScript reference's <c>identityExistsOn</c>
        /// (the TypeScript SDK's <c>src/varnir-client.ts</c>): reads
        /// <c>GET /identity/&lt;id&gt;/exists</c>, not the stream document.
        /// <para>
        /// <b>Not <see cref="GetIdentityStreamAsync"/>.</b> minigate's
        /// <c>/console/stream/*</c> route answers a genuinely missing stream
        /// with <c>{notFound:true,code:'LEVEL_NOT_FOUND'}</c> - an object
        /// with no <c>error</c> property - so a check for <c>error</c> alone
        /// reports a non-existent identity as existing, which would make an
        /// onboarding flow built on this silently skip creating the
        /// identity.
        /// </para>
        /// </remarks>
        public async Task<bool> IdentityExistsAsync(CancellationToken ct = default)
        {
            try
            {
                var document = await _transport
                    .GatewayGetAsync(
                        Config.Gateways, $"/identity/{Uri.EscapeDataString(Identity)}/exists", ct)
                    .ConfigureAwait(false);
                return document.ValueKind == JsonValueKind.Object &&
                       document.TryGetProperty("exists", out var exists) &&
                       exists.ValueKind == JsonValueKind.True;
            }
            catch (VarnirException)
            {
                return false;
            }
        }

        // -- tokens -----------------------------------------------------------

        /// <summary>Every token this network credits, from the on-ledger registry.</summary>
        public async Task<IReadOnlyList<VarnirToken>> ListTokensAsync(CancellationToken ct = default)
        {
            var document = await _transport
                .GatewayGetAsync(Config.Gateways, $"/console/stream/{Config.TokenRegistryStream}", ct)
                .ConfigureAwait(false);

            var tokens = new List<VarnirToken>();
            var registry = Json.Object(document, "tokens");
            if (registry.ValueKind != JsonValueKind.Object) return tokens;

            foreach (var network in registry.EnumerateObject())
            {
                if (network.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var token in network.Value.EnumerateObject())
                {
                    tokens.Add(new VarnirToken(
                        network.Name,
                        token.Name,
                        Json.Str(token.Value, "symbol"),
                        Json.NullableInt(token.Value, "decimals")));
                }
            }
            return tokens;
        }

        /// <summary>One token from the registry, or null when it is not listed.</summary>
        public async Task<VarnirToken?> GetTokenAsync(
            string network, string address, CancellationToken ct = default)
        {
            var key = Networks.ToRegistryNetworkKey(network);
            foreach (var token in await ListTokensAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(Networks.ToRegistryNetworkKey(token.Network), key,
                        StringComparison.Ordinal) &&
                    string.Equals(token.Address, address, StringComparison.OrdinalIgnoreCase))
                {
                    return token;
                }
            }
            return null;
        }

        // -- balances ---------------------------------------------------------

        /// <summary>
        /// Every partition this identity holds.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="VarnirBalance.Raw"/> is always exact. A failure to read
        /// the token registry degrades symbol and decimals to unknown rather
        /// than failing the call — the amounts are still correct without it,
        /// and a caller would rather see an exact raw balance than an
        /// exception.
        /// </para>
        /// <para>
        /// <b>Reserved / available / held</b> are advisory and derived: reserved is
        /// what this identity's own open resting orders have committed on the
        /// partition (read from the order book, <c>GET /book/orders</c> first and
        /// <c>/orders</c> when that is not a list), held is what its approved
        /// orders hold. A book that cannot be read leaves
        /// <see cref="VarnirBalance.ReservedKnown"/> false rather than failing
        /// the balances - the raw amounts are still exact.
        /// </para>
        /// </remarks>
        public async Task<IReadOnlyList<VarnirBalance>> GetBalancesAsync(CancellationToken ct = default)
        {
            var stream = await GetIdentityStreamAsync(ct).ConfigureAwait(false);

            IReadOnlyList<VarnirToken> registry;
            try
            {
                registry = await ListTokensAsync(ct).ConfigureAwait(false);
            }
            catch (VarnirException)
            {
                registry = System.Array.Empty<VarnirToken>();
            }

            // Advisory reserved map: what THIS identity has committed to its own open
            // resting orders, per partition. Best-effort - a failed book fetch must
            // not fail the balances (raw is still exact), so reserved falls back to
            // unknown. An approved order's give is already out of the balance (in
            // its hold), so it is not reserved a second time.
            Dictionary<string, BigInteger>? reservedMap;
            try
            {
                reservedMap = await ReservedByPartitionAsync(OrderProposals.HeldOrderHashes(stream), ct)
                    .ConfigureAwait(false);
            }
            catch (VarnirException error)
            {
                reservedMap = null;
                WarnAdvisoryReserved("getBalances", error);
            }
            var heldMap = OrderProposals.HeldByPartition(stream);

            // Every partition with a balance, plus any that is only held (insertion order kept).
            var partitions = new List<KeyValuePair<string, List<KeyValuePair<string, string>>>>();
            var layer2 = Json.Object(stream, "layer2");
            if (layer2.ValueKind == JsonValueKind.Object)
            {
                foreach (var chain in layer2.EnumerateObject())
                {
                    var tokens = new List<KeyValuePair<string, string>>();
                    if (chain.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var partition in chain.Value.EnumerateObject())
                        {
                            tokens.Add(new KeyValuePair<string, string>(
                                partition.Name,
                                partition.Value.ValueKind == JsonValueKind.Object
                                    ? Json.StrictStr(partition.Value, "balance") ?? "0"
                                    : "0"));
                        }
                    }
                    partitions.Add(new KeyValuePair<string, List<KeyValuePair<string, string>>>(chain.Name, tokens));
                }
            }
            foreach (var key in heldMap.Keys)
            {
                var sep = key.IndexOf(':');
                var heldCode = key.Substring(0, sep);
                var heldToken = key.Substring(sep + 1);
                var chainEntry = partitions.FindIndex(p => p.Key == heldCode);
                if (chainEntry < 0)
                {
                    partitions.Add(new KeyValuePair<string, List<KeyValuePair<string, string>>>(
                        heldCode, new List<KeyValuePair<string, string>>()));
                    chainEntry = partitions.Count - 1;
                }
                var list = partitions[chainEntry].Value;
                if (!list.Exists(t => t.Key == heldToken))
                {
                    list.Add(new KeyValuePair<string, string>(heldToken, "0"));
                }
            }

            var balances = new List<VarnirBalance>();
            foreach (var chainEntry in partitions)
            {
                var ledgerCode = chainEntry.Key;
                var alias = Networks.ChainFromLedgerCode(ledgerCode);
                var info = alias is null ? null : Networks.ChainConfig(alias);

                foreach (var partition in chainEntry.Value)
                {
                    var token = partition.Key;
                    var raw = partition.Value;
                    var partitionKey = $"{ledgerCode}:{token}";

                    heldMap.TryGetValue(partitionKey, out var heldAmount);
                    BigInteger reservedRaw = BigInteger.Zero;
                    if (reservedMap != null) reservedMap.TryGetValue(partitionKey, out reservedRaw);
                    var rawBig = SafeBigInt(raw);
                    var availableBig = rawBig.HasValue && rawBig.Value > reservedRaw
                        ? rawBig.Value - reservedRaw
                        : BigInteger.Zero;
                    var reserved = (rawBig.HasValue ? reservedRaw : BigInteger.Zero).ToString(CultureInfo.InvariantCulture);
                    var available = rawBig.HasValue ? availableBig.ToString(CultureInfo.InvariantCulture) : raw;
                    var reservedKnown = reservedMap != null && rawBig.HasValue;
                    var held = heldAmount.ToString(CultureInfo.InvariantCulture);

                    if (token == NativeTokenKey)
                    {
                        balances.Add(new VarnirBalance(
                            ledgerCode, token, raw,
                            info?.NativeSymbol ?? ledgerCode, info?.NativeDecimals,
                            info != null ? Amounts.FromRaw(raw, info.NativeDecimals) : null,
                            alias, reserved, available, reservedKnown, held));
                        continue;
                    }

                    // The registry is the only correct source for a token's scale.
                    VarnirToken? meta = null;
                    foreach (var entry in registry)
                    {
                        if (string.Equals(entry.Network, ledgerCode, StringComparison.OrdinalIgnoreCase) &&
                            NormaliseTokenAddress(entry.Address) == NormaliseTokenAddress(token))
                        {
                            meta = entry;
                            break;
                        }
                    }
                    string? legacySymbol = null;
                    int? legacyDecimals = null;
                    if (meta is null)
                    {
                        var upper = token.ToUpperInvariant();
                        if (upper == "USDT" || upper == "TETHER")
                        {
                            legacySymbol = "USDT";
                            legacyDecimals = 6;
                        }
                    }
                    var decimals = meta?.Decimals ?? legacyDecimals;
                    balances.Add(new VarnirBalance(
                        ledgerCode, token, raw,
                        meta?.Symbol ?? legacySymbol ?? token, decimals,
                        decimals.HasValue ? Amounts.FromRaw(raw, decimals.Value) : null,
                        alias, reserved, available, reservedKnown, held));
                }
            }
            return balances;
        }

        // -- keys -------------------------------------------------------------

        /// <summary>
        /// Every authority on this identity, with its scopes, policy and
        /// expiry.
        /// </summary>
        /// <remarks>
        /// Two independent gateway reads, joined on the key hash: the
        /// authorities come from the identity's <c>:stream</c> meta document
        /// (<see cref="GetIdentityMetaAsync"/>), the <c>restrictions</c>
        /// (scopes/policy) from its plain stream state
        /// (<see cref="GetIdentityStreamAsync"/>). Each may be served by a
        /// different node and reflect a different point in time, so a read
        /// taken immediately after a key mutation can come back with the key
        /// present but its scopes/policy still empty - a stale read, not a
        /// key attached without its restrictions.
        /// </remarks>
        public async Task<IReadOnlyList<LedgerKey>> ListLedgerKeysAsync(CancellationToken ct = default)
        {
            var metaTask = GetIdentityMetaAsync(ct);
            var stateTask = GetIdentityStreamAsync(ct);
            await Task.WhenAll(metaTask, stateTask).ConfigureAwait(false);

            var meta = RequireStreamDoc(
                await metaTask.ConfigureAwait(false), $"listLedgerKeys: the authorities for '{Identity}'");
            var state = RequireStreamDoc(
                await stateTask.ConfigureAwait(false), $"listLedgerKeys: the stream state for '{Identity}'");

            var restrictions = Json.Object(state, "restrictions");

            var keys = new List<LedgerKey>();
            foreach (var authority in Json.Array(meta, "authorities"))
            {
                // An authority whose `public` isn't a string can't be matched to
                // a caller's key or hashed for its restrictions lookup - skip it
                // rather than emit a LedgerKey with PublicKey "" (matches the
                // reference's `.filter((a) => typeof a.public === 'string')`).
                if (authority.ValueKind != JsonValueKind.Object ||
                    !authority.TryGetProperty("public", out var publicValue) ||
                    publicValue.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var entry = default(JsonElement);
                if (restrictions.ValueKind == JsonValueKind.Object)
                {
                    restrictions.TryGetProperty(KeyHashHex(authority), out entry);
                }

                JsonElement? policy = null;
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("policy", out var policyValue) &&
                    policyValue.ValueKind == JsonValueKind.Object)
                {
                    policy = policyValue.Clone();
                }

                keys.Add(new LedgerKey(
                    publicKey: publicValue.GetString() ?? string.Empty,
                    keyType: Json.Str(authority, "type") ?? string.Empty,
                    stake: Json.Int(authority, "stake"),
                    label: Json.Str(authority, "label"),
                    umid: Json.Str(authority, "umid"),
                    expire: Json.Str(authority, "expire"),
                    scopes: Json.StringArray(entry, "scopes"),
                    policy: policy,
                    hash: KeyHashHex(authority)));
            }
            return keys;
        }

        /// <summary>
        /// Prefers the authority's own <c>hash</c> (present on real ledger
        /// authorities); falls back to <c>sha256(public)</c> hex, matching
        /// <c>ActiveCrypto.Hash.getHash(public)</c>'s default algorithm/encoding
        /// - the key <c>Varnir.Keys</c>' <c>commit()</c> writes
        /// <c>state.restrictions</c> under. An authority with no <c>hash</c>
        /// would otherwise never match a restrictions entry, which reads as
        /// unrestricted rather than "not yet looked up".
        /// </summary>
        /// <remarks>
        /// Ported from the TypeScript reference's <c>keyHashHex</c>
        /// (the TypeScript SDK's <c>src/varnir-client.ts</c>).
        /// </remarks>
        private static string KeyHashHex(JsonElement authority)
        {
            var hash = Json.Str(authority, "hash");
            if (hash != null) return hash;

            var preimage = Encoding.UTF8.GetBytes(Json.Str(authority, "public") ?? string.Empty);
            var digest = new Sha256Digest();
            digest.BlockUpdate(preimage, 0, preimage.Length);
            var output = new byte[digest.GetDigestSize()];
            digest.DoFinal(output, 0);

            var hex = new StringBuilder(output.Length * 2);
            foreach (var b in output) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }

        /// <summary>
        /// The authority matching a public key, across representations.
        /// </summary>
        /// <remarks>
        /// Uses <see cref="Keys.SamePublicKey"/>, which is the only correct way
        /// to compare: the ledger stores the on-wire form, a caller usually
        /// holds the tagged one, and base64 must never be case-folded.
        /// </remarks>
        public async Task<LedgerKey?> FindLedgerKeyAsync(
            string publicKey, CancellationToken ct = default)
        {
            foreach (var key in await ListLedgerKeysAsync(ct).ConfigureAwait(false))
            {
                if (Keys.SamePublicKey(key.PublicKey, publicKey)) return key;
            }
            return null;
        }

        // -- writes -----------------------------------------------------------

        private string RequireKey(string what) =>
            string.IsNullOrEmpty(_privateKey)
                ? throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{what} needs a private key: construct the client with privateKey. " +
                    "A read client deliberately holds none.")
                : _privateKey!;

        /// <summary>
        /// Serialise once, sign those exact bytes, submit them unchanged.
        /// </summary>
        /// <remarks>
        /// The serialised string is what gets signed AND what gets sent.
        /// Re-serialising between the two is not guaranteed to reproduce the
        /// same bytes, and the bytes are the signed message.
        /// </remarks>
        private async Task<JsonElement> SubmitAsync(
            JsonObject tx, string sigKey, bool selfSign, CancellationToken ct, string? entryLabel = null)
        {
            // Key check FIRST. A read client has no key and no business being
            // here, and "you need a private key" is a far better answer than
            // anything that surfaces further down.
            var (_, body) = SignEntry(tx, sigKey, selfSign);
            return await SendEntryAsync(body, entryLabel, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The signed entry's exact bytes: the <c>$tx</c> as signed, and the whole body as it is sent (the two
        /// things a ledger umid can be the sha256 of).
        /// </summary>
        private (string TxBytes, string Body) SignEntry(JsonObject tx, string sigKey, bool selfSign)
        {
            var privateKey = RequireKey("this call");
            var message = Transactions.Canonical(tx);
            var signature = Signing.SignPayload(message, privateKey);
            var body = Transactions.Canonical(
                Transactions.Envelope(tx, sigKey, signature, selfSign));
            return (message, body);
        }

        /// <summary>Sends a signed body to the ledger nodes unchanged.</summary>
        private async Task<JsonElement> SendEntryAsync(string body, string? entryLabel, CancellationToken ct)
        {
            // A write that touches a tenant's shard enters at the tenant
            // family's node (EntryNode), with the lock-refusal retry.
            return entryLabel != null
                ? await _transport
                    .SendToStreamNodeAsync(Config.LedgerNodes, body, entryLabel, ct)
                    .ConfigureAwait(false)
                : await _transport
                    .SendToAnyNodeAsync(Config.LedgerNodes, body, ct)
                    .ConfigureAwait(false);
        }

        /// <summary>
        /// Sends <paramref name="amount"/> to <paramref name="to"/>, choosing
        /// where it settles per <paramref name="settlement"/> (default
        /// <see cref="Settlement.Auto"/>). <b>Check
        /// <see cref="SendResult.Settled"/> before reporting success</b>, on
        /// EITHER path: over the signing key's co-sign threshold this returns
        /// a HELD proposal rather than moving anything, and does so WITHOUT
        /// throwing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// In short:
        /// </para>
        /// <list type="bullet">
        /// <item><description>
        /// <paramref name="to"/> a Varnir identity (<see cref="IsIdentityId"/>):
        /// always settles on the ledger via <see cref="TransferOnLedgerAsync"/>
        /// - no lookup needed, no L1 gas.
        /// </description></item>
        /// <item><description>
        /// <paramref name="to"/> an L1 address: <see cref="Settlement.Auto"/>/
        /// <see cref="Settlement.Ledger"/> look it up first
        /// (<c>GET /wallets/by-address/&lt;ledgerCode&gt;/&lt;to&gt;</c>). A
        /// resolved Varnir wallet with a live owner settles on the ledger
        /// too, carrying the wallet id and the address so the contract can
        /// confirm the owner still matches before crediting it. A 404, an
        /// unowned pool wallet, a non-404 lookup failure (under
        /// <see cref="Settlement.Auto"/> only), or <see cref="Settlement.L1"/>
        /// (which skips the lookup entirely) all fall back to
        /// <see cref="SendOnL1Async"/> instead.
        /// </description></item>
        /// <item><description>
        /// A wallet owner recovered to a successor identity refuses the
        /// ledger credit outright; <see cref="Settlement.Auto"/> falls back
        /// to L1 for this case too (the deposit lands there and is later
        /// swept to the new identity), while <see cref="Settlement.Ledger"/>
        /// rethrows.
        /// </description></item>
        /// <item><description>
        /// <see cref="Settlement.Ledger"/> with no ledger route available
        /// throws <see cref="VarnirException"/>
        /// (<see cref="VarnirErrorCode.Validation"/>) and sends nothing.
        /// </description></item>
        /// </list>
        /// <para>
        /// Every result carries <see cref="SendResult.SettledOn"/> so a
        /// caller can tell which path was actually taken.
        /// </para>
        /// <para>
        /// <paramref name="fixedExpireAt"/> makes a retry safe: the same value
        /// rebuilds identical bytes and so an identical umid, which the ledger
        /// dedupes. Retrying without it produces a new umid — a second payment.
        /// </para>
        /// </remarks>
        /// <param name="chain">A chain alias or ledger code.</param>
        /// <param name="amount">
        /// A HUMAN DECIMAL string, e.g. <c>"0.001"</c> - never raw smallest
        /// units, and never a float. Scaled to raw exactly once, inside
        /// whichever settlement path actually sends: see
        /// <see cref="SendOnL1Async"/> and <see cref="TransferOnLedgerAsync"/>.
        /// This method itself forwards the caller's amount unchanged, so it is
        /// not scaled twice when the ledger route delegates to
        /// <see cref="TransferOnLedgerAsync"/>.
        /// </param>
        /// <param name="to">An L1 destination, a Varnir identity, or null for an L2 credit.</param>
        /// <param name="token">The token key, or <c>#native</c>.</param>
        /// <param name="fixedExpireAt">Pin the expiry to make a retry idempotent.</param>
        /// <param name="settlement">Which settlement path to take.</param>
        /// <param name="ref">
        /// Distinguishes an otherwise-identical payment for the repeat-payment
        /// guard's fingerprint - two sends that differ only in
        /// <paramref name="ref"/> are not a repeat. Any key may set it.
        /// Outside 1-256 characters this throws
        /// <see cref="VarnirErrorCode.Validation"/> before any request is made.
        /// </param>
        /// <param name="repeat">
        /// Deliberately resend an identical payment made in the last 10
        /// minutes. Only the stake-100 owner key may set this; the ledger
        /// refuses any other key with <see cref="VarnirErrorCode.NotOwner"/>.
        /// </param>
        /// <param name="speed">
        /// How quickly an L1 withdrawal should go out (see
        /// <see cref="PayoutSpeed"/>); a send that settles on the ledger
        /// ignores it. Omitted means <see cref="PayoutSpeeds.Default"/>
        /// (Economy). <b>Not built on the network yet</b> - every withdrawal
        /// still goes out immediately at the Standard rate - so the choice is
        /// only recorded: an L1 result carries <see cref="SendResult.Speed"/>,
        /// and an EXPLICIT speed is also posted, best-effort, to Varnir's API
        /// after the withdrawal is accepted (<see cref="SendResult.SpeedRecorded"/>
        /// says whether it was stored; that request can never fail the send).
        /// Never signed into the <c>$tx</c>. A value outside
        /// <see cref="PayoutSpeeds.All"/> (an out-of-range cast) throws
        /// <see cref="VarnirErrorCode.Validation"/> before anything is sent,
        /// whichever route the send would have taken.
        /// </param>
        /// <param name="ct">Cancellation.</param>
        /// <param name="maxTenantFee">OPTIONAL, HIGHLY RECOMMENDED: the most tenancy fee this send may carry (smallest unit, the fee the user saw). On the ledger it bounds the tenancy's <c>transfer</c> fee (see <see cref="TransferOnLedgerAsync"/>); on L1 (<see cref="Settlement.L1"/>, the <see cref="Settlement.Auto"/> fallback and the recovered-owner fallback) it bounds a member's <c>withdrawal</c> fee, signed as <c>maxFee</c> (W2), and is ignored for a non-member. The two fees differ: quote both with <see cref="QuoteTenantFeeAsync"/> and pass the one for the route, or the larger when the route is not known. No cap: it processes (refused if the fee is above 3% of the amount, refused right after a fee rise); fee &lt;= cap: it processes; fee &gt; cap: it fails (one below the quote is refused before signing, Validation).</param>
        public async Task<SendResult> SendAsync(
            string chain,
            string amount,
            string? to = null,
            string token = NativeTokenKey,
            long? fixedExpireAt = null,
            Settlement settlement = Settlement.Auto,
            string? @ref = null,
            bool repeat = false,
            PayoutSpeed? speed = null,
            CancellationToken ct = default,
            string? maxTenantFee = null)
        {
            // Checked before anything - including the address lookup - goes out.
            if (speed.HasValue && !PayoutSpeeds.IsDefined(speed.Value))
            {
                throw PayoutSpeeds.Invalid(((int)speed.Value).ToString(CultureInfo.InvariantCulture));
            }
            ValidateRef(@ref, "send");

            // The destination must be a well-formed address for THIS network before
            // the by-address lookup, the ledger or a signature sees it (core
            // contract 5.2). An identity id is a ledger target, not an L1 address,
            // unless the caller pinned L1.
            // A send with no destination is refused outright: there is nothing to
            // validate, and it must never reach a broadcast.
            if (to == null) throw new VarnirException(VarnirErrorCode.Validation, "send() needs a destination (to)");
            if (settlement == Settlement.L1 || !IsIdentityId(to)) L1Address.AssertValid(chain, to);

            if (settlement == Settlement.L1)
            {
                return await SendOnL1Async(chain, amount, to, token, fixedExpireAt, ct, @ref, repeat, speed, maxTenantFee).ConfigureAwait(false);
            }

            if (to != null && IsIdentityId(to))
            {
                var moved = await TransferOnLedgerAsync(
                    chain, amount, to, token, fixedExpireAt, ct: ct, @ref: @ref, repeat: repeat, maxTenantFee: maxTenantFee).ConfigureAwait(false);
                return moved.WithSettledOn("ledger");
            }

            var config = Networks.ChainConfig(chain);
            string? owner = null;
            string? walletId = null;
            if (to != null)
            {
                try
                {
                    var found = await _transport.GatewayGetCheckedAsync(
                        Config.Gateways,
                        $"/wallets/by-address/{Uri.EscapeDataString(config.LedgerCode)}/{Uri.EscapeDataString(to)}",
                        ct).ConfigureAwait(false);
                    owner = Json.Str(found, "owner");
                    walletId = Json.Str(found, "id");
                }
                catch (VarnirException error)
                {
                    // 404 = not a Varnir address. Any other failure: AUTO must
                    // not block a payment on a lookup outage, but LEDGER must
                    // never fall back to L1.
                    if (settlement == Settlement.Ledger && !IsNotFound(error)) throw;
                }
            }

            if (owner != null && walletId != null)
            {
                try
                {
                    var moved = await TransferOnLedgerAsync(
                        chain, amount, owner, token, fixedExpireAt,
                        wallet: walletId, toAddress: to, ct: ct, @ref: @ref, repeat: repeat, maxTenantFee: maxTenantFee).ConfigureAwait(false);
                    return moved.WithSettledOn("ledger");
                }
                catch (Exception error)
                {
                    // The wallet's owner has been recovered to a new
                    // identity. On L1 the deposit lands and is swept to the
                    // new identity, so AUTO goes there.
                    var recovered = (error.Message ?? string.Empty).Contains("Identity recovered");
                    if (settlement == Settlement.Ledger || !recovered) throw;
                    return await SendOnL1Async(chain, amount, to, token, fixedExpireAt, ct, @ref, repeat, speed, maxTenantFee).ConfigureAwait(false);
                }
            }

            if (settlement == Settlement.Ledger)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{to} is not a Varnir identity or wallet on {chain}, and settlement 'ledger' does not allow L1");
            }
            return await SendOnL1Async(chain, amount, to, token, fixedExpireAt, ct, @ref, repeat, speed, maxTenantFee).ConfigureAwait(false);
        }

        /// <summary>
        /// The pre-existing L1 withdrawal path - <c>$entry: "sign"</c> (the
        /// contract's own <c>vote()</c> rewrites it to <c>"presign"</c>
        /// server-side for every network it forces that on, which is both of
        /// Varnir's; this SDK sends <c>"sign"</c>, matching what it is
        /// actually asked to sign).
        /// </summary>
        /// <remarks>
        /// Called directly when <see cref="Settlement.L1"/> is requested, and
        /// as the fallback from <see cref="SendAsync"/>'s ledger-routing logic
        /// in every other case - this is what <see cref="SendAsync"/> alone
        /// used to do, before <see cref="Settlement"/> existed.
        /// <paramref name="amount"/> is a HUMAN DECIMAL string, scaled to raw
        /// smallest units here, once, via <see cref="ScaleSendAmountAsync"/>.
        /// <para>
        /// A MEMBER of a tenancy (<see cref="TenantTag.IdentityTenancy"/>, the
        /// rule a transfer tags by) names its shard UNSIGNED in <c>$o.tenant</c>
        /// with the fee bound <c>$i.owner.tenant = {version, [parentVersion,]
        /// [maxFee]}</c> (<see cref="TenantTag.BuildMemberWithdrawal"/>, W2) and
        /// enters at the tenant family's node; <see cref="SendResult.Tenant"/>
        /// then carries the shard and the <c>withdrawal</c> fee. With tag-free
        /// fees off the ledger refuses the shard (a switch-off refusal): the
        /// plain withdrawal is sent once more, to any node, and that is
        /// remembered for <see cref="TagFreeOffMemory"/> (with a cap too: the
        /// capped form names no id either). <paramref name="retryOf"/> is set on
        /// the one rebuild that names the shard after a remembered switch-off
        /// went stale: the refusal that started it, thrown as is (no second
        /// send) when the fresh reads find no usable tenancy.
        /// </para>
        /// </remarks>
        private async Task<SendResult> SendOnL1Async(
            string chain,
            string amount,
            string? to,
            string token,
            long? fixedExpireAt,
            CancellationToken ct,
            string? @ref = null,
            bool repeat = false,
            PayoutSpeed? speed = null,
            string? maxTenantFee = null,
            VarnirException? retryOf = null)
        {
            var config = Networks.ChainConfig(chain);
            var (tokenKey, rawAmount) =
                await ScaleSendAmountAsync(config, chain, token, amount, ct).ConfigureAwait(false);
            // Rebuilt for each send: with a fixed expiry, the same bytes.
            JsonObject PlainTx() => Transactions.Send(
                Identity, config.LedgerCode, tokenKey, rawAmount, to,
                Config.ContractRef("cryptoTransfer"), Config.Namespace, fixedExpireAt,
                @ref, repeat);

            // A member names its shard (W2); everyone else sends the plain withdrawal.
            var (member, remembered, tmKey) =
                await BuildOwnWithdrawalAsync(PlainTx(), rawAmount, maxTenantFee, ct).ConfigureAwait(false);
            if (retryOf != null && member == null) throw retryOf;
            // Advisory phantom-order guard: don't let a withdrawal strand this
            // identity's own open resting orders. Best-effort. A member's
            // withdrawal also debits the tenancy fee, in the same asset.
            await AssertWithinAvailableAsync(
                config.LedgerCode, tokenKey,
                member == null
                    ? rawAmount
                    : (BigInteger.Parse(rawAmount, CultureInfo.InvariantCulture) +
                       BigInteger.Parse(member.Quote.Fee, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
                "send", ct).ConfigureAwait(false);

            var sent = member;
            JsonElement response;
            try
            {
                // A member's withdrawal writes the tenancy's shard: it enters at
                // the tenant family's node, as a tagged transfer does.
                response = member != null
                    ? await SubmitAsync(member.Tx, Identity, false, ct, EntryNode.TenantEntryLabel(member.EntryLabel)).ConfigureAwait(false)
                    : await SubmitAsync(PlainTx(), Identity, false, ct).ConfigureAwait(false);
            }
            catch (VarnirException e) when (member == null && remembered && e.Message.Contains(TenantTag.NameItsShard))
            {
                // Plain only because a switch-off refusal was remembered, and
                // refused "name its shard": the switch has since been turned on.
                // Forget it and build the withdrawal again, naming the shard
                // (fresh reads), once.
                _tagFreeOff = null;
                if (retryOf != null || (e is LedgerRejectionException { AfterTransportFailure: true })) throw;
                return await SendOnL1Async(chain, amount, to, token, fixedExpireAt, ct, @ref, repeat, speed, maxTenantFee, e)
                    .ConfigureAwait(false);
            }
            catch (LedgerRejectionException first) when (member != null && !first.AfterTransportFailure && TenantTag.IsSwitchOffTagRefusal(first.Message))
            {
                // Refused only because tag-free fees are off: the plain
                // withdrawal, once, to any node. Refused again (the switch is
                // on): the first refusal is thrown.
                try
                {
                    response = await SubmitAsync(PlainTx(), Identity, false, ct).ConfigureAwait(false);
                }
                catch (VarnirException second) when (second.Message.Contains(TenantTag.NameItsShard))
                {
                    throw first;
                }
                // Nothing was charged; skip naming the shard for a while (in memory only).
                sent = null;
                _tagFreeOff = new TagFreeOff(DateTimeOffset.UtcNow.Add(TagFreeOffMemory), tmKey!);
            }
            var result = (await ReadSendResponseAsync(response, "l1", ct).ConfigureAwait(false))
                .WithSettledOn("l1");
            if (sent != null) result = result.WithTenant(new TenantTransferInfo(sent.ShardId, sent.Quote));

            // Held for co-sign: nothing went out, so there is no payout to
            // speed up and nothing is recorded. The proposal does not carry
            // the speed either.
            if (result.Proposal != null) return result;

            // Only an EXPLICIT choice is recorded. An omitted speed is the
            // default and sends no extra request, so existing callers'
            // traffic is unchanged.
            bool? recorded = null;
            if (speed.HasValue)
            {
                recorded = await RecordWithdrawalSpeedAsync(result.Umid, speed.Value, ct)
                    .ConfigureAwait(false);
            }
            return result.WithSpeed(speed ?? PayoutSpeeds.Default, recorded);
        }

        /// <summary>
        /// An L2 credit to another identity. Same hold semantics as
        /// <see cref="SendAsync"/>.
        /// </summary>
        /// <param name="chain">A chain alias or ledger code.</param>
        /// <param name="amount">
        /// A HUMAN DECIMAL string, e.g. <c>"0.001"</c> - never raw smallest
        /// units, and never a float. Scaled to raw exactly once here, against
        /// the chain's native decimals or (for a token) the on-ledger
        /// registry's decimals for it - see <see cref="ScaleSendAmountAsync"/>.
        /// An unknown token is refused rather than scaled against a guess.
        /// </param>
        /// <param name="toIdentity">The recipient identity stream id.</param>
        /// <param name="token">The token key, or <c>#native</c>.</param>
        /// <param name="fixedExpireAt">Pin the expiry to make a retry idempotent.</param>
        /// <param name="wallet">
        /// The recipient's own WALLET stream id, when <paramref name="toIdentity"/>
        /// was resolved from an L1 address rather than named directly -
        /// written as <c>$o.to.wallet</c>. The contract checks it against
        /// that wallet's own on-ledger owner and refuses the credit if they
        /// no longer match. Omit when <paramref name="toIdentity"/> is the
        /// identity itself.
        /// </param>
        /// <param name="toAddress">
        /// The L1 address this transfer is standing in for, when it was
        /// raised on behalf of an address-routed <see cref="SendAsync"/> -
        /// written as <c>$i.owner.toAddress</c>. Recorded for audit/display
        /// only: the contract still credits <paramref name="toIdentity"/>
        /// (and checks it against <paramref name="wallet"/>), never this
        /// string.
        /// </param>
        /// <param name="ref">
        /// See <see cref="SendAsync"/>'s doc comment for exactly what this
        /// does; validated before any request is made, the same way.
        /// </param>
        /// <param name="repeat">See <see cref="SendAsync"/>'s doc comment.</param>
        /// <param name="tenantId">
        /// Tag this transfer for a tenant this identity is a MEMBER of, in the
        /// tenant's <c>membership</c> signing mode (TypeScript:
        /// <c>transferOnLedger({tenant: {id}})</c>): the 64-hex master stream
        /// id of the tenant (or sub-tenant) the identity joined. The SDK reads
        /// that master (and a sub-tenant's parent) and this identity's own
        /// <c>tm</c> record straight from the ledger nodes
        /// (<c>POST /a/stream</c>, from one node by default; when
        /// <c>nodeReadQuorum</c> is 2 or more, accepted only when that many nodes agree), refuses early when the
        /// membership would be refused, then builds the tagged transfer
        /// exactly as the tenant gateway's <c>/v1/prepare</c> would and
        /// submits it to the ledger nodes itself - no tenant gateway, no
        /// tenant signature; <c>$sigs</c> holds only this identity's key. The
        /// tenant fee is charged ON TOP of the amount, in the same asset;
        /// <see cref="SendResult.Tenant"/> says how much.
        /// The transfer enters through the tenant family's entry node
        /// (<see cref="EntryNode"/>), so it does not race the tenant's other
        /// writers to the same shard. Refused before anything is signed:
        /// <see cref="VarnirErrorCode.TenantNotMember"/>
        /// (no record or revoked; there is no membership lease),
        /// <see cref="VarnirErrorCode.TenantNeedsGateway"/> (a <c>live</c>
        /// tenant), <see cref="VarnirErrorCode.TenantReadFailed"/> (retry;
        /// never a "not a member" verdict), <see cref="VarnirErrorCode.NotFound"/>,
        /// <see cref="VarnirErrorCode.ContractRejected"/> (suspended) and
        /// <see cref="VarnirErrorCode.Validation"/>.
        /// <para>
        /// NULL (the usual case): the SDK reads this identity's own stream and,
        /// when its membership record names a tenancy (<c>tm.m</c>) that is
        /// live, not stopped, in <c>membership</c> signing and still counts it a
        /// member (<see cref="TenantTag.IdentityTenancy"/>, the ledger's rule),
        /// names that tenancy's one valid shard: with
        /// <paramref name="maxTenantFee"/> the tagged form with that cap as
        /// <c>maxFee</c>, without it the tag-free form (<c>{version}</c>, no id,
        /// no bound; <see cref="TenantTag.FeeBoundShape"/>). Anyone else sends
        /// untagged, as before. A self-added tag the ledger refuses only because
        /// tag-free fees are off is sent once more untagged. Own stream
        /// unreadable: untagged; tenancy unreadable: TenantReadFailed.
        /// </para>
        /// </param>
        /// <param name="ct">Cancellation.</param>
        /// <param name="maxTenantFee">
        /// OPTIONAL, HIGHLY RECOMMENDED: the most tenancy fee, in the asset's
        /// smallest unit (pass the fee the user saw), signed as <c>maxFee</c>;
        /// one below the quoted fee is refused before signing (Validation). The
        /// ledger: no cap, the send processes (refused if the fee is above 3% of the amount, and refused right after a fee rise until a cap is signed);
        /// fee &lt;= cap, it processes; fee &gt; cap, it fails.
        /// </param>
        public Task<SendResult> TransferOnLedgerAsync(
            string chain,
            string amount,
            string toIdentity,
            string token = NativeTokenKey,
            long? fixedExpireAt = null,
            string? wallet = null,
            string? toAddress = null,
            string? @ref = null,
            bool repeat = false,
            string? tenantId = null,
            CancellationToken ct = default,
            string? maxTenantFee = null) =>
            TransferOnLedgerOnceAsync(
                chain, amount, toIdentity, token, fixedExpireAt, wallet, toAddress, @ref, repeat, tenantId, ct, maxTenantFee, null);

        /// <summary><see cref="TransferOnLedgerAsync"/>; <paramref name="retryOf"/> is set on the one tagged rebuild after a remembered switch-off went stale: the refusal that started it, thrown as is (no second send) when the fresh reads find no usable tenancy.</summary>
        private async Task<SendResult> TransferOnLedgerOnceAsync(
            string chain,
            string amount,
            string toIdentity,
            string token,
            long? fixedExpireAt,
            string? wallet,
            string? toAddress,
            string? @ref,
            bool repeat,
            string? tenantId,
            CancellationToken ct,
            string? maxTenantFee,
            VarnirException? retryOf)
        {
            ValidateRef(@ref, "transferOnLedger");
            var config = Networks.ChainConfig(chain);
            var (tokenKey, rawAmount) =
                await ScaleSendAmountAsync(config, chain, token, amount, ct).ConfigureAwait(false);

            // Tag-free tenancy fees (plan B7): with no tenantId, a member of a
            // live tenancy names its one valid shard on its own (OwnTenancyAsync).
            var (own, remembered) = tenantId == null ? await OwnTenancyAsync(maxTenantFee != null, ct).ConfigureAwait(false) : (null, false);
            MembershipTransfer? built = null;
            if (tenantId != null || own != null)
            {
                try
                {
                    built = await BuildTenantTaggedAsync(
                        config, tokenKey, rawAmount, toIdentity, tenantId ?? own!.TenantId, fixedExpireAt, wallet, toAddress, @ref, repeat, ct, own)
                        .ConfigureAwait(false);
                }
                catch (VarnirException) when (own != null)
                {
                    // A tenancy the ledger counts this identity a member of but whose
                    // config the builder cannot use is sent untagged (the ledger decides).
                    built = null;
                }
            }
            if (built == null && retryOf != null) throw retryOf;
            if (built != null)
            {
                var tagged = built;
                // A tagged transfer also debits the tenant fee, in the same asset, so it
                // is checked against amount + fee. Advisory and best-effort.
                await AssertWithinAvailableAsync(
                    config.LedgerCode, tokenKey,
                    (BigInteger.Parse(rawAmount, CultureInfo.InvariantCulture) +
                     BigInteger.Parse(tagged.Quote.Fee, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
                    "transferOnLedger", ct).ConfigureAwait(false);
                // A tagged transfer writes the tenant's shard: it enters at the
                // tenant family's node, as the tenant gateway and the minigates
                // send every tenant write, so it does not race their writes.
                // A self-added tag carries the caller's cap as maxFee (refused here
                // below the quote), or with no cap the tag-free form (FeeBoundShape).
                var taggedTx = own != null || maxTenantFee != null
                    ? TenantTag.FeeBoundShape(tagged.Tx, tagged.Quote.Fee, maxTenantFee)
                    : tagged.Tx;
                JsonElement taggedResponse;
                try
                {
                    taggedResponse = await SubmitAsync(taggedTx, Identity, false, ct, EntryNode.TenantEntryLabel(tagged.EntryLabel))
                        .ConfigureAwait(false);
                }
                catch (LedgerRejectionException first) when (own != null && !first.AfterTransportFailure && TenantTag.IsSwitchOffTagRefusal(first.Message))
                {
                    // Refused only because tag-free fees are off: the same
                    // transfer untagged, once (a tag this SDK added on its own only).
                    var plain = Transactions.TransferOnLedger(
                        Identity, config.LedgerCode, tokenKey, rawAmount, toIdentity,
                        Config.ContractRef("cryptoTransfer"), Config.Namespace, fixedExpireAt,
                        wallet, toAddress, @ref, repeat);
                    try
                    {
                        var plainResponse = await SubmitAsync(plain, Identity, false, ct).ConfigureAwait(false);
                        var plainResult = await ReadSendResponseAsync(plainResponse, "l2", ct).ConfigureAwait(false);
                        // The switch is off: skip self-tagging for a while (in memory only).
                        _tagFreeOff = new TagFreeOff(DateTimeOffset.UtcNow.Add(TagFreeOffMemory), own!.TmKey);
                        return plainResult;
                    }
                    catch (VarnirException second) when (second.Message.Contains(TenantTag.NameItsShard))
                    {
                        throw first;
                    }
                }
                var taggedResult = await ReadSendResponseAsync(taggedResponse, "l2", ct).ConfigureAwait(false);
                return taggedResult.WithTenant(new TenantTransferInfo(tagged.ShardId, tagged.Quote));
            }

            // Advisory phantom-order guard (best-effort): see AssertWithinAvailableAsync.
            await AssertWithinAvailableAsync(config.LedgerCode, tokenKey, rawAmount, "transferOnLedger", ct)
                .ConfigureAwait(false);
            var tx = Transactions.TransferOnLedger(
                Identity, config.LedgerCode, tokenKey, rawAmount, toIdentity,
                Config.ContractRef("cryptoTransfer"), Config.Namespace, fixedExpireAt,
                wallet, toAddress, @ref, repeat);

            JsonElement response;
            try
            {
                response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            }
            catch (VarnirException e) when (remembered && e.Message.Contains(TenantTag.NameItsShard))
            {
                // Untagged only because a switch-off refusal was remembered, and
                // refused "name its shard": the switch has since been turned on.
                // Forget it and build the transfer again, tagged (fresh reads), once.
                _tagFreeOff = null;
                if (retryOf != null || (e is LedgerRejectionException { AfterTransportFailure: true })) throw;
                return await TransferOnLedgerOnceAsync(
                    chain, amount, toIdentity, token, fixedExpireAt, wallet, toAddress, @ref, repeat, null, ct, maxTenantFee, e)
                    .ConfigureAwait(false);
            }
            return await ReadSendResponseAsync(response, "l2", ct).ConfigureAwait(false);
        }

        /// <summary>How long a switch-off refusal of a self-added tenancy tag is remembered (in memory, per client).</summary>
        public static readonly TimeSpan TagFreeOffMemory = TimeSpan.FromMinutes(5);

        /// <summary>A remembered switch-off refusal and the membership record (<c>tm</c>) it was seen with; in memory only.</summary>
        private volatile TagFreeOff? _tagFreeOff;

        /// <summary>Immutable, so a reader never sees a half-written pair.</summary>
        private sealed class TagFreeOff
        {
            public TagFreeOff(DateTimeOffset until, string tm)
            {
                Until = until;
                Tm = tm;
            }

            public DateTimeOffset Until { get; }
            public string Tm { get; }
        }

        /// <summary>What <see cref="OwnTenancyAsync"/> read: the tenancy this identity's own record makes it a member of, and the documents the tag is built from.</summary>
        private sealed class OwnTenancy
        {
            public OwnTenancy(string tenantId, JsonElement? master, JsonElement? parent, JsonElement? state, string tmKey)
            {
                TmKey = tmKey;
                TenantId = tenantId;
                Master = master;
                Parent = parent;
                State = state;
            }

            public string TenantId { get; }
            public JsonElement? Master { get; }
            public JsonElement? Parent { get; }
            public JsonElement? State { get; }
            public string TmKey { get; }
        }

        /// <summary>
        /// The tenancy this identity's own record makes it a member of
        /// (<see cref="TenantTag.IdentityTenancy"/>), or null (untagged). Own
        /// stream unreadable or absent: null (the ledger decides). The tenancy
        /// unreadable: TenantReadFailed. <c>Remembered</c> is true when it is
        /// null only because a switch-off refusal is remembered for this record.
        /// <paramref name="capped"/> skips that memory (a capped transfer, and the
        /// quote); <paramref name="kind"/> (<c>transfer</c>, <c>withdrawal</c>,
        /// <c>send</c>) names the operation in the TenantReadFailed message.
        /// </summary>
        private async Task<(OwnTenancy? Own, bool Remembered)> OwnTenancyAsync(bool capped, CancellationToken ct, string kind = "transfer")
        {
            JsonElement? state;
            try
            {
                state = (await ReadAgreedStreamsAsync(new[] { Identity }, ct).ConfigureAwait(false))[Identity].Doc;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return (null, false);
            }
            var tenantId = TenantTag.MembershipTenancyId(state);
            if (tenantId == null) return (null, false);
            // A switch-off refusal remembered for this same membership record:
            // send untagged without reading the tenancy (in memory, per client).
            var tmKey = state!.Value.TryGetProperty("tm", out var tmEl) ? tmEl.GetRawText() : "null";
            // Not with a cap: the capped form names the tenancy id, which the ledger accepts with the switch off too.
            if (!capped && _tagFreeOff is { } off)
            {
                if (DateTimeOffset.UtcNow < off.Until && off.Tm == tmKey) return (null, true);
                _tagFreeOff = null;
            }
            async Task<JsonElement?> ReadOrNull(string id, string what)
            {
                var r = (await ReadAgreedStreamsAsync(new[] { id }, ct).ConfigureAwait(false))[id];
                if (r.Doc is not null) return r.Doc;
                if (r.Why.StartsWith("not found", StringComparison.Ordinal)) return null;
                throw new VarnirException(
                    VarnirErrorCode.TenantReadFailed,
                    $"Could not read {what} {id} from the ledger nodes ({r.Why}), so whether this {kind} carries its tenancy fee is unknown. Nothing was signed. Retry shortly.");
            }
            var master = await ReadOrNull(tenantId, "this identity's tenancy").ConfigureAwait(false);
            JsonElement? parent = null;
            if (master is not null && master.Value.TryGetProperty("parentId", out var pid) &&
                pid.ValueKind == JsonValueKind.String && pid.GetString()!.Length > 0)
            {
                parent = await ReadOrNull(pid.GetString()!, "this identity's tenancy's parent").ConfigureAwait(false);
            }
            if (TenantTag.IdentityTenancy(Identity, state, master, parent) == null) return (null, false);
            return (new OwnTenancy(tenantId, master, parent, state, tmKey), false);
        }

        /// <summary>
        /// <see cref="SendOnL1Async"/>'s member-paid withdrawal (W2) for the tenancy
        /// this identity's own record names. <c>Built</c> null sends the plain
        /// withdrawal: not a member the ledger counts, a remembered switch-off
        /// refusal for the same record (<c>Remembered</c>; the memory applies with
        /// a cap too), or a tenancy the builder cannot use (the ledger decides).
        /// The caller's own amount or cap, malformed or below the quote, is
        /// refused (Validation, nothing signed).
        /// </summary>
        private async Task<(MembershipTransfer? Built, bool Remembered, string? TmKey)> BuildOwnWithdrawalAsync(
            JsonObject tx, string rawAmount, string? maxFee, CancellationToken ct)
        {
            var (own, remembered) = await OwnTenancyAsync(false, ct, "withdrawal").ConfigureAwait(false);
            if (own == null) return (null, remembered, null);
            try
            {
                var built = TenantTag.BuildMemberWithdrawal(new MemberWithdrawalInput
                {
                    Tx = tx,
                    From = Identity,
                    Amount = rawAmount,
                    TenantId = own.TenantId,
                    Master = own.Master!.Value,
                    Parent = own.Parent,
                    SenderState = own.State!.Value,
                    MaxFee = maxFee,
                });
                return (built, false, own.TmKey);
            }
            catch (VarnirException e) when (!(
                e.Message.StartsWith("amount must", StringComparison.Ordinal) ||
                e.Message.StartsWith("maxTenantFee must", StringComparison.Ordinal) ||
                e.Message.StartsWith("This identity's tenancy now charges", StringComparison.Ordinal)))
            {
                return (null, false, own.TmKey);
            }
        }

        /// <summary>
        /// The tenancy fee a send of <paramref name="amountRaw"/> (smallest unit
        /// of the asset sent) from this identity would carry, for the review a
        /// wallet shows before signing, or null when this identity sends as the
        /// hub (no membership record, a record without <c>m</c>, revoked, a
        /// stopped or <c>live</c> tenancy: <see cref="TenantTag.IdentityTenancy"/>,
        /// the rule <see cref="SendAsync"/> tags by). Priced with the functions
        /// the send is built with (<see cref="TenantTag.QuoteMemberFee"/>) from
        /// the master's current fee config: <see cref="TenantFeeQuote.Transfer"/>
        /// for a send that settles on the ledger,
        /// <see cref="TenantFeeQuote.Withdrawal"/> for an L1 withdrawal (W2).
        /// Pass the one shown to <see cref="SendAsync"/> as <c>maxTenantFee</c>,
        /// so a fee that rose in between is refused before signing.
        /// </summary>
        /// <remarks>
        /// Reads only (this identity's stream, its tenancy and a sub-tenancy's
        /// parent, from the ledger nodes); signs nothing, so a read client may
        /// call it. Throws <see cref="VarnirErrorCode.TenantReadFailed"/> when
        /// the tenancy cannot be read, and <see cref="VarnirErrorCode.Validation"/>
        /// for an amount that is not a whole-number string (before any read) or
        /// a fee config the quote cannot use.
        /// </remarks>
        public async Task<TenantFeeQuote?> QuoteTenantFeeAsync(string amountRaw, CancellationToken ct = default)
        {
            if (amountRaw == null || !Regex.IsMatch(amountRaw, @"^[0-9]{1,40}\z"))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "amountRaw must be a whole-number string in the smallest unit of the asset sent.");
            }
            var (own, _) = await OwnTenancyAsync(true, ct, "send").ConfigureAwait(false);
            if (own == null) return null;
            var master = own.Master!.Value;
            try
            {
                var feeConfig = master.TryGetProperty("feeConfig", out var cfg) ? cfg : default;
                return new TenantFeeQuote(
                    own.TenantId,
                    TenantTag.ShardStreamId(own.TenantId, TenantTag.ShardIndexFor(Identity, feeConfig)),
                    TenantTag.QuoteMemberFee(master, own.Parent, "transfer", amountRaw),
                    TenantTag.QuoteMemberFee(master, own.Parent, "withdrawal", amountRaw));
            }
            catch (Exception e) when (e is FormatException || e is ArgumentOutOfRangeException || e is VarnirException)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation, $"This identity's tenancy fee cannot be quoted: {e.Message}");
            }
        }

        /// <summary>
        /// The tenant-tagged body for <see cref="TransferOnLedgerAsync"/>'s
        /// <c>tenantId</c>: reads the tenant master, a sub-tenant's parent and
        /// this identity's own stream (for its <c>tm</c> record) straight from
        /// the ledger nodes, then builds it with
        /// <see cref="TenantTag.BuildMembershipTransfer"/>, which refuses early
        /// with a tenant error code. No gateway is asked unless
        /// <c>nodeReadGatewayFallback</c> is set.
        /// </summary>
        private async Task<MembershipTransfer> BuildTenantTaggedAsync(
            ChainConfig config, string tokenKey, string rawAmount, string toIdentity, string tenantId,
            long? fixedExpireAt, string? wallet, string? toAddress, string? @ref, bool repeat,
            CancellationToken ct, OwnTenancy? own = null)
        {
            if (!IdentityIdPattern.IsMatch(tenantId))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "tenant.id must be the 64-character hex id of the tenant master this identity joined.");
            }
            // Fail on a read client before reading: nothing below can be signed.
            RequireKey("transferOnLedger");

            var first = own != null
                ? new Dictionary<string, (JsonElement? Doc, string Why)>(StringComparer.Ordinal)
                {
                    [tenantId] = (own.Master, ""),
                    [Identity] = (own.State, ""),
                }
                : await ReadAgreedStreamsAsync(new[] { tenantId, Identity }, ct).ConfigureAwait(false);
            var master = first[tenantId];
            var senderState = first[Identity];
            // An empty read is not found OR nodes that did not agree: neither proves "not a member".
            if (master.Doc is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.TenantReadFailed,
                    $"Could not read the tenant master {tenantId} from the ledger nodes ({master.Why}). Check the id, or retry.");
            }
            if (senderState.Doc is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.TenantReadFailed,
                    $"Could not read this identity's own stream ({Identity}) from the ledger nodes ({senderState.Why}), so its membership is unknown. Retry shortly.");
            }

            (JsonElement? Doc, string Why)? parentRead = null;
            if (master.Doc.Value.TryGetProperty("parentId", out var parentValue) &&
                parentValue.ValueKind == JsonValueKind.String)
            {
                var parentId = parentValue.GetString()!;
                if (own != null)
                {
                    parentRead = (own.Parent, "");
                }
                else
                {
                    var read = await ReadAgreedStreamsAsync(new[] { parentId }, ct).ConfigureAwait(false);
                    parentRead = read[parentId];
                }
                if (parentRead.Value.Doc is null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.TenantReadFailed,
                        $"Could not read the sub-tenant's parent master {parentId} from the ledger nodes ({parentRead.Value.Why}). Retry shortly.");
                }
            }

            // `$i.owner` extras in the order a plain transfer writes them.
            var ownerExtra = new JsonObject();
            if (toAddress != null) ownerExtra.Set("toAddress", toAddress);
            if (@ref != null) ownerExtra.Set("ref", @ref);
            if (repeat) ownerExtra.Set("repeat", true);
            JsonObject? toExtra = null;
            if (wallet != null)
            {
                toExtra = new JsonObject();
                toExtra.Set("wallet", wallet);
            }

            return TenantTag.BuildMembershipTransfer(new MembershipTransferInput
            {
                CryptoTransferId = Config.Contract("cryptoTransfer"),
                Namespace = Config.Namespace,
                From = Identity,
                To = toIdentity,
                Network = config.LedgerCode,
                Token = tokenKey,
                Amount = rawAmount,
                TenantId = tenantId,
                Master = master.Doc.Value,
                Parent = parentRead?.Doc,
                SenderState = senderState.Doc.Value,
                Expire = fixedExpireAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Transactions.LedgerTxTtlMs,
                OwnerExtra = ownerExtra,
                ToExtra = toExtra,
            });
        }

        /// <summary>
        /// Stream documents read straight from the ledger nodes with
        /// <c>nodeReadQuorum</c> agreeing: per id, the agreed document, or null
        /// with a reason (not found on a quorum, or no quorum). Only when
        /// <c>nodeReadGatewayFallback</c> is set is a stream that reached no
        /// quorum read through the gateways instead.
        /// </summary>
        private async Task<Dictionary<string, (JsonElement? Doc, string Why)>> ReadAgreedStreamsAsync(
            IReadOnlyList<string> ids, CancellationToken ct)
        {
            var reads = await ReadAgreedCoreAsync(ids, _nodeReadQuorum, _nodeReadGatewayFallback, ct).ConfigureAwait(false);
            var output = new Dictionary<string, (JsonElement? Doc, string Why)>(StringComparer.Ordinal);
            foreach (var pair in reads) output[pair.Key] = (pair.Value.Doc, pair.Value.Why);
            return output;
        }

        /// <summary>
        /// The one agreed-read implementation: <paramref name="quorum"/> nodes
        /// agreeing, the gateway fallback only when <paramref name="gatewayFallback"/>.
        /// <c>Absent</c> is true only when the read nodes AGREE the stream does
        /// not exist, as opposed to a read that failed.
        /// </summary>
        private async Task<Dictionary<string, (JsonElement? Doc, string Why, bool Absent)>> ReadAgreedCoreAsync(
            IReadOnlyList<string> ids, int quorum, bool gatewayFallback, CancellationToken ct)
        {
            var reads = await NodeReads
                .ReadStreamsAsync(RawHttp, Config.LedgerNodes, ids, quorum, NodeReadTimeout, ct)
                .ConfigureAwait(false);
            var output = new Dictionary<string, (JsonElement? Doc, string Why, bool Absent)>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var read = reads[id];
                if (read.Ok)
                {
                    output[id] = (read.Doc, read.Doc is null ? $"not found on {(quorum == 1 ? "the answering node" : quorum + " agreeing nodes")}" : string.Empty, read.Doc is null);
                }
                else if (gatewayFallback)
                {
                    JsonElement? doc;
                    try
                    {
                        doc = await ReadStreamDocAsync(id, ct).ConfigureAwait(false);
                    }
                    catch (VarnirException)
                    {
                        doc = null;
                    }
                    output[id] = (doc, read.Reason + "; the gateway fallback found nothing either", false);
                }
                else
                {
                    output[id] = (null, read.Reason, false);
                }
            }
            return output;
        }

        /// <summary>
        /// Resolve <paramref name="token"/> to the key the ledger stores and
        /// scale <paramref name="amount"/> - a HUMAN DECIMAL string - to raw
        /// smallest units against its decimals: the chain's own native
        /// decimals for <see cref="NativeTokenKey"/>, or the on-ledger token
        /// registry's decimals for anything else (matching the TypeScript
        /// reference's <c>toRawAmount</c> call in <c>send</c>/
        /// <c>transferOnLedger</c>). Shared by <see cref="SendOnL1Async"/> and
        /// <see cref="TransferOnLedgerAsync"/> so a decimal amount is scaled
        /// exactly once per settlement path.
        /// </summary>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.Validation"/> when <paramref name="token"/>
        /// is not described by the token registry - its decimals are then
        /// unknown, and scaling against a guess would misscale silently.
        /// </exception>
        private async Task<(string TokenKey, string RawAmount)> ScaleSendAmountAsync(
            ChainConfig config, string chain, string token, string amount, CancellationToken ct)
        {
            if (token == NativeTokenKey)
            {
                return (token, Amounts.ToRaw(amount, config.NativeDecimals));
            }

            var normalised = NormaliseTokenAddress(token);
            var described = await GetTokenAsync(config.LedgerCode, normalised, ct).ConfigureAwait(false);
            if (described?.Decimals is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{token} is not in the token registry for {chain}, so its decimals are " +
                    "unknown and an amount cannot be scaled safely. Use ListTokensAsync to " +
                    "see what this network credits.");
            }
            return (normalised, Amounts.ToRaw(amount, described.Decimals.Value));
        }

        private static readonly Regex IdentityIdPattern =
            new Regex(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);

        /// <summary>
        /// Whether <paramref name="value"/> is a Varnir identity id - exactly
        /// 64 lowercase hex characters, no <c>0x</c> - as opposed to an L1
        /// address. <see cref="SendAsync"/> uses this to decide whether
        /// <c>to</c> names an identity directly (settle on the ledger, no
        /// lookup needed) or might instead be an address of a Varnir wallet
        /// (needs a <c>GET /wallets/by-address/...</c> lookup to find out).
        /// </summary>
        public static bool IsIdentityId(string value) => IdentityIdPattern.IsMatch(value);

        /// <summary>
        /// Fail fast, before any request, on a <c>ref</c> outside 1-256
        /// characters. Matches the TypeScript reference's <c>repeatFields</c>
        /// validation exactly - same bound, same message shape.
        /// </summary>
        private static void ValidateRef(string? @ref, string method)
        {
            if (@ref != null && (@ref.Length < 1 || @ref.Length > 256))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{method}: ref must be a string of 1-256 characters");
            }
        }

        /// <summary>
        /// Whether <paramref name="error"/> is
        /// <see cref="Transport.GatewayGetCheckedAsync"/> reporting an HTTP
        /// 404 - "not a Varnir address" for <see cref="SendAsync"/>'s routing
        /// lookup, as opposed to any other failure (a genuine outage, a
        /// timeout, a 5xx). See <see cref="GatewayHttpException"/>.
        /// </summary>
        private static bool IsNotFound(Exception error) =>
            error is GatewayHttpException gatewayError && gatewayError.Status == 404;

        /// <summary>
        /// What a send's transaction produced besides moving money: a treasury
        /// proposal (nothing moved) or a new-recipient hold (debited, not yet
        /// delivered). The two are exclusive - a proposal returns before the
        /// presign/credit step where a hold is decided.
        /// </summary>
        /// <remarks>
        /// The hold is read from <c>$responses</c> first (no extra request).
        /// Otherwise each stream the transaction created is read ONCE and checked
        /// for both, so a send with no hold makes exactly the reads it made before
        /// the hold existed - one per created stream, stopping at a proposal.
        /// </remarks>
        private async Task<SendResult> ReadSendResponseAsync(
            JsonElement response, string kind, CancellationToken ct)
        {
            var umid = Json.Str(response, "$umid") ?? string.Empty;

            response.TryGetProperty("$responses", out var responses);
            var hold = WithdrawalHold.FromResponses(responses, kind);

            // EVERY created stream is read until visible, not just the first:
            // reads go to whichever gateway answers, so a failover between two
            // reads can land on a node that has not written this commit yet.
            var streams = Json.Object(response, "$streams");
            foreach (var created in Json.Array(streams, "new"))
            {
                var streamId = Json.Str(created, "id");
                if (streamId is null) continue;

                var document = await ReadCreatedStreamAsync(streamId, umid, ct).ConfigureAwait(false);
                var proposal = ProposalFromDoc(streamId, document);
                if (proposal != null) return new SendResult(umid, proposal);
                // The hold lives on the new `l1.presign` or `l2.hold` stream as a `hold` block.
                if (hold is null && document.TryGetProperty("hold", out var holdBlock) && Truthy(holdBlock))
                {
                    hold = WithdrawalHold.Parse(holdBlock, streamId, kind);
                }
            }
            if (hold != null) RememberHold(umid, hold);
            return new SendResult(umid, hold: hold);
        }

        /// <summary>
        /// Backoff between reads in <see cref="ReadCreatedStreamAsync"/>: six
        /// reads over ~7.75 s. Settable only so tests can shorten it; not
        /// public API.
        /// </summary>
        internal TimeSpan[] CreatedStreamRetryDelays { get; set; } =
        {
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
        };

        /// <summary>
        /// A stream the transaction just created, read until it is visible.
        /// </summary>
        /// <remarks>
        /// Read-after-write: the gateway may read a node that has not yet
        /// written this commit (Activeledger v5's P2P commit replies before
        /// every peer has written). A not-found read used to mean "not a
        /// proposal", which reported a treasury-held send as settled. Every id
        /// in <c>$streams.new</c> exists once the commit has landed, so
        /// not-found here is lag: retry with backoff, and if it never appears,
        /// throw OutcomeUnknown carrying the committed umid rather than guess.
        /// It is not a resend signal.
        /// </remarks>
        private async Task<JsonElement> ReadCreatedStreamAsync(string streamId, string umid, CancellationToken ct)
        {
            // A cancelled token ends the read-back early but still as
            // OutcomeUnknown: the transaction already committed, and a bare
            // OperationCanceledException reads as a timeout a caller retries.
            var delays = CreatedStreamRetryDelays;
            OperationCanceledException? cancelled = null;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var document = await ReadStreamDocAsync(streamId, ct).ConfigureAwait(false);
                    if (document is { } doc) return doc;
                    if (attempt >= delays.Length) break;
                    await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException e)
            {
                cancelled = e;
            }
            throw new OutcomeUnknownException(
                umid,
                $"Transaction {umid} COMMITTED, but the stream it created ({streamId}) could not be read back, " +
                "so whether it was held for co-sign is unknown. Do NOT resend: check " +
                $"GetTransferProposalAsync(\"{streamId}\") once the gateways catch up.",
                cancelled);
        }

        /// <summary>
        /// Read a held proposal, or null if that stream is not one.
        /// </summary>
        /// <remarks>
        /// The ordinary send path creates streams too, so "a stream was
        /// created" is not evidence of a hold — <c>requiresTreasury</c> is.
        /// </remarks>
        public async Task<TransferProposal?> GetTransferProposalAsync(
            string streamId, CancellationToken ct = default)
        {
            var document = await ReadStreamDocAsync(streamId, ct).ConfigureAwait(false);
            return document is { } doc ? ProposalFromDoc(streamId, doc) : null;
        }

        /// <summary>
        /// Whether tag-free tenancy fees (<c>tenantFeeFromIdentity</c>) are on, as more than half of this network's
        /// ledger nodes serve Varnir.CryptoTransfer's contract data (<see cref="TagFreeSwitch.ReadFromNodesAsync"/>).
        /// Cached a few minutes; never throws (only the caller's cancellation); anything it cannot read is false (OFF).
        /// <paramref name="fresh"/> asks the nodes now (the last check before signing); it still fails closed. Reads
        /// only; signs nothing.
        /// </summary>
        public Task<bool> ReadTagFreeFeesOnAsync(bool fresh = false, CancellationToken ct = default) =>
            TagFreeSwitch.ReadFromNodesAsync(
                RawHttp, Config.LedgerNodes, Config.Contracts.TryGetValue("cryptoTransfer", out var id) ? id : null, fresh, ct: ct);

        /// <summary>
        /// One stream's document off the gateways, or null for a not-found or
        /// error body (or a gateway failure). Throws only for a volatile id.
        /// </summary>
        private async Task<JsonElement?> ReadStreamDocAsync(string streamId, CancellationToken ct)
        {
            if (streamId.Contains(":volatile"))
            {
                // Refuse to even ASK for a volatile document: a bug that fed
                // one of these into a read would put a key share on the wire.
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "refusing to read a :volatile stream - those carry key material");
            }

            JsonElement document;
            try
            {
                document = await _transport
                    .GatewayGetAsync(Config.Gateways, "/console/stream/" + Uri.EscapeDataString(streamId), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A VarnirException or a body that is not JSON: no document,
                // as the TypeScript read swallows both.
                return null;
            }

            if (document.ValueKind != JsonValueKind.Object) return null;
            // JavaScript truthiness: any non-empty `error` (object included)
            // or truthy `notFound` is a not-found/error body, never state.
            if (document.TryGetProperty("notFound", out var notFound) && Truthy(notFound)) return null;
            if (document.TryGetProperty("error", out var error) && Truthy(error)) return null;
            return document;
        }

        private static bool Truthy(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    return true;
                case JsonValueKind.String:
                    return value.GetString()!.Length > 0;
                case JsonValueKind.Number:
                    return value.GetDouble() != 0;
                default:
                    return false;
            }
        }

        /// <summary>A treasury proposal read off its stream document, or null when it is not one.</summary>
        internal static TransferProposal? ProposalFromDoc(string streamId, JsonElement document)
        {
            if (!document.TryGetProperty("requiresTreasury", out _)) return null;

            return new TransferProposal(
                id: streamId,
                umid: Json.Str(document, "umid"),
                request: Json.Object(document, "request"),
                // `approved` and `voided`, NOT `approvedBy`/`voidedBy`. The
                // contract's terminal marker is the umid of the confirming or
                // voiding transaction, stored under the short name - and
                // `approvedBy` simply does not exist on the document. Reading
                // it returns null forever, so IsSettled never sees a confirmed
                // proposal and ListPendingApprovals reports it as outstanding
                // work indefinitely. The Python port had this right; the third
                // port is what caught the other two.
                approvedBy: Json.Str(document, "approved"),
                approvedAt: Json.Str(document, "approvedAt"),
                proposedBy: Json.Str(document, "proposedBy"),
                voidedBy: Json.Str(document, "voided"),
                voidedAt: Json.Str(document, "voidedAt"),
                expiresAt: Json.Str(document, "expiresAt"),
                entry: Json.Str(document, "entry"),
                recipient: RecipientOf(Json.Object(document, "recipient")))
            {
                TenantFeeShard = TenantTag.ProposalEscrowShard(document),
                TenantFee = TenantFeeOf(document),
                Invoice = InvoiceOf(document),
            };
        }

        /// <summary>A field only when its JSON value really is a string (a number or boolean is not one).</summary>
        private static string? StringField(JsonElement doc, string name) =>
            doc.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        /// <summary>A proposal's escrowed tenancy fee (<c>state</c> and <c>shard</c> strings), or null.</summary>
        private static ProposalTenantFee? TenantFeeOf(JsonElement document)
        {
            if (!document.TryGetProperty("tenantFee", out var fee) || fee.ValueKind != JsonValueKind.Object) return null;
            var state = StringField(fee, "state");
            var shard = StringField(fee, "shard");
            return state is null || shard is null
                ? null
                : new ProposalTenantFee(state, shard, StringField(fee, "tenantId"), StringField(fee, "fee"), StringField(fee, "asset"));
        }

        /// <summary>An invoice-payment proposal's stored invoice: both <c>id</c> and <c>wallet</c> strings, else null.</summary>
        private static ProposalInvoice? InvoiceOf(JsonElement document)
        {
            if (!document.TryGetProperty("invoice", out var invoice) || invoice.ValueKind != JsonValueKind.Object) return null;
            var id = StringField(invoice, "id");
            var wallet = StringField(invoice, "wallet");
            return id is null || wallet is null ? null : new ProposalInvoice(id, wallet);
        }

        /// <summary>A proposal's stored recipient, or null when absent or malformed.</summary>
        private static ProposalRecipient? RecipientOf(JsonElement stored)
        {
            var stream = Json.Str(stored, "stream");
            return stream is null
                ? null
                : new ProposalRecipient(stream, Json.Str(stored, "wallet"), Json.Str(stored, "toAddress"));
        }

        /// <summary>
        /// Onboard this identity. Idempotent.
        /// </summary>
        /// <remarks>
        /// An identity that already exists is a success, not an error: the
        /// ledger answers "Stream Name Exists", which classifies as
        /// <see cref="VarnirErrorCode.AlreadySettled"/> and is swallowed here.
        /// That is what makes the derived identity id usable before onboarding
        /// has happened.
        /// </remarks>
        public async Task<string> OnboardAsync(
            string keyType = Keys.Secp256k1, CancellationToken ct = default)
        {
            var privateKey = RequireKey("onboard");

            // The key's own tag decides, not the argument: a caller holding a
            // Falcon key should not also have to say so, and a disagreement
            // between the two is a bug rather than a choice.
            var actualType = Keys.KeyTypeOf(privateKey);
            if (keyType != Keys.Secp256k1 && keyType != actualType)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"onboard: keyType '{keyType}' does not match the private key's actual " +
                    $"type '{actualType}'.");
            }

            // The ledger stores the UNTAGGED public key and its type in
            // separate fields, so what goes on the wire is the bare value
            // whichever primitive this is.
            var publicKey = Keys.OnWirePublicKey(
                actualType == Keys.Secp256k1
                    ? Signing.PublicKeyForPrivateKey(privateKey)
                    : Keys.PublicKeyOfPostQuantumPrivateKey(privateKey));

            var tx = Transactions.Onboard(
                publicKey, actualType, Config.ContractRef("onboard"), Config.Namespace);

            try
            {
                await SubmitAsync(tx, "otk", true, ct).ConfigureAwait(false);
            }
            catch (VarnirException exception) when (exception.Code == VarnirErrorCode.AlreadySettled)
            {
                // Already onboarded. The id was derivable all along.
            }
            catch (VarnirException exception)
            {
                // Onboarding the same key again returns the identity it already made.
                exception.RepeatSafe(true);
                throw;
            }
            return Identity;
        }
    }
}
