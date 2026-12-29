using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Security;

namespace Varnir.Sdk
{
    /// <summary>One side of a trade: an asset and how much of it.</summary>
    public sealed class OrderLeg
    {
        /// <summary>A chain alias or ledger code.</summary>
        public string Chain { get; set; } = string.Empty;

        /// <summary>An L1 token address, or null for the chain's own coin.</summary>
        public string? Token { get; set; }

        /// <summary>A decimal string. Never a float.</summary>
        public string Amount { get; set; } = string.Empty;
    }

    /// <summary>An order and the maker's signature over it.</summary>
    /// <remarks>
    /// <see cref="Order"/> is kept as the exact object that was signed. The
    /// contract re-serialises it to verify the signature and recompute the
    /// hash, so it must never be rebuilt from parts — a different key order is
    /// a different signature.
    /// </remarks>
    public sealed class SignedOrder
    {
        /// <summary>The signed order object. Do not rebuild it.</summary>
        public JsonObject Order { get; }

        /// <summary>The maker's signature over the order's canonical bytes.</summary>
        public string Sig { get; }

        /// <summary>SHA-256 of the order's canonical JSON, hex. The contract's own marker key.</summary>
        public string OrderHash { get; }

        internal SignedOrder(JsonObject order, string sig, string orderHash)
        {
            Order = order;
            Sig = sig;
            OrderHash = orderHash;
        }

        /// <summary>The order's canonical bytes — what was signed and hashed.</summary>
        public string Canonical() => Transactions.Canonical(Order);
    }

    /// <summary>A resting order as the gateway's book holds it.</summary>
    public sealed class OrderBookEntry
    {
        /// <summary>The order object.</summary>
        public JsonObject Order { get; }

        /// <summary>The maker's signature, when the gateway carries one.</summary>
        public string? Sig { get; }

        /// <summary>The order hash.</summary>
        public string OrderHash { get; }

        /// <summary>When the gateway first saw it. Used for price-time priority.</summary>
        public long ReceivedAt { get; }

        internal OrderBookEntry(JsonObject order, string? sig, string orderHash, long receivedAt)
        {
            Order = order;
            Sig = sig;
            OrderHash = orderHash;
            ReceivedAt = receivedAt;
        }
    }

    /// <summary>What a market order actually did.</summary>
    public sealed class MarketOrderResult
    {
        /// <summary>The settlement transaction ids, with the orders they took.</summary>
        public IReadOnlyList<(string Umid, string OrderHash)> Fills { get; }

        /// <summary>How much of the give asset was spent, in smallest units.</summary>
        public string SpentGive { get; }

        /// <summary>How much of the want asset came back.</summary>
        public string ReceivedWant { get; }

        /// <summary>How much of the budget went unspent.</summary>
        public string UnfilledGive { get; }

        internal MarketOrderResult(
            IReadOnlyList<(string, string)> fills, string spentGive,
            string receivedWant, string unfilledGive)
        {
            Fills = fills;
            SpentGive = spentGive;
            ReceivedWant = receivedWant;
            UnfilledGive = unfilledGive;
        }
    }

    public sealed partial class VarnirClient
    {
        /// <summary>Basis-point denominator. 1 bps = 1/10000 = 0.01%.</summary>
        private const int BpsDenominator = 10000;

        /// <summary>A market order's default tolerance below the best crossing rate: 0.5%.</summary>
        private const int DefaultMarketSlippageBps = 50;

        private string RequireSwapContract(string what)
        {
            try
            {
                return Config.Contract("swap");
            }
            catch (ArgumentException)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{what}: this network has no Varnir.Swap contract configured. " +
                    "Deploy it and set its id before trading.");
            }
        }

        /// <summary>Resolve an asset leg to the network, partition key and raw amount the book stores.</summary>
        private async Task<JsonObject> ResolveAssetLegAsync(
            string chain, string? token, string amount, string label, CancellationToken ct)
        {
            var config = Networks.ChainConfig(chain);
            var tokenKey = NativeTokenKey;
            var decimals = config.NativeDecimals;

            if (token != null)
            {
                var normalised = NormaliseTokenAddress(token);
                var described = await GetTokenAsync(config.LedgerCode, normalised, ct).ConfigureAwait(false);
                if (described?.Decimals is null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"{token} is not in the token registry for {chain}, so its decimals are " +
                        $"unknown and the {label} amount cannot be scaled safely.");
                }
                tokenKey = normalised;
                decimals = described.Decimals.Value;
            }

            var leg = new JsonObject();
            leg.Set("network", config.LedgerCode);
            leg.Set("token", tokenKey);
            leg.Set("amount", Amounts.ToRaw(amount, decimals));
            return leg;
        }

        /// <summary>
        /// An L1 contract address as the registry and the L2 partition key store
        /// it: lowercase, no <c>0x</c> or Tron <c>41</c> prefix.
        /// </summary>
        /// <remarks>
        /// Mirrors minigate's own normalisation — if the two ever disagreed,
        /// every deposit of that token would miss its registry entry in silence.
        /// </remarks>
        public static string NormaliseTokenAddress(string address)
        {
            var normalised = address.Trim().ToLowerInvariant();
            if (normalised.StartsWith("0x", StringComparison.Ordinal)) return normalised.Substring(2);
            if (normalised.StartsWith("41", StringComparison.Ordinal) && normalised.Length == 42)
            {
                return normalised.Substring(2);
            }
            return normalised;
        }

        /// <summary>
        /// Sign a resting order, off-ledger. Nothing is submitted.
        /// </summary>
        /// <remarks>
        /// <b>Field order here IS the signed message.</b> The contract
        /// re-serialises this exact object to verify the signature and recompute
        /// the hash, so it must not be reordered. <c>domain</c> binds the order
        /// to this deployment.
        /// </remarks>
        /// <param name="give">What the maker is offering.</param>
        /// <param name="want">What the maker wants for it.</param>
        /// <param name="expireMs">When the order stops being fillable, as a Unix millisecond instant.</param>
        /// <param name="salt">
        /// An idempotency handle: the same salt reproduces the same signed bytes
        /// and the same order hash on a retry. A fresh random one by default.
        /// </param>
        /// <param name="ct">Cancellation.</param>
        public async Task<SignedOrder> CreateOrderAsync(
            OrderLeg give, OrderLeg want, long expireMs,
            string? salt = null, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("createOrder");
            var privateKey = RequireKey("createOrder");

            var giveLeg = await ResolveAssetLegAsync(
                give.Chain, give.Token, give.Amount, "order give", ct).ConfigureAwait(false);
            var wantLeg = await ResolveAssetLegAsync(
                want.Chain, want.Token, want.Amount, "order want", ct).ConfigureAwait(false);

            // Advisory phantom-order guard: a new order's `give` cannot exceed what is
            // still AVAILABLE (total minus what other open orders already reserve), or
            // one of them would be left unfillable. Best-effort.
            using (var giveDoc = JsonDocument.Parse(Transactions.Canonical(giveLeg)))
            {
                var guardLeg = giveDoc.RootElement;
                await AssertWithinAvailableAsync(
                    Json.Str(guardLeg, "network") ?? string.Empty, Json.Str(guardLeg, "token") ?? string.Empty,
                    Json.Str(guardLeg, "amount") ?? string.Empty, "createOrder", ct).ConfigureAwait(false);
            }

            string saltHex;
            if (salt != null)
            {
                var candidate = salt.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? salt.Substring(2) : salt;
                if (candidate.Length == 0 || !candidate.All(Uri.IsHexDigit))
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        "createOrder: salt must be a hex string when supplied.");
                }
                saltHex = salt;
            }
            else
            {
                var random = new byte[32];
                new SecureRandom().NextBytes(random);
                saltHex = ToHex(random);
            }

            var domain = new JsonObject();
            domain.Set("namespace", Config.Namespace);
            domain.Set("contract", swapContract);

            var order = new JsonObject();
            order.Set("maker", Identity);
            order.Set("give", giveLeg);
            order.Set("want", wantLeg);
            order.Set("expire", expireMs);
            order.Set("salt", saltHex);
            order.Set("domain", domain);

            var canonical = Transactions.Canonical(order);
            var sig = Signing.SignPayload(canonical, privateKey);
            return new SignedOrder(order, sig, ComputeOrderHash(canonical));
        }

        /// <summary>
        /// The order hash exactly as <c>Varnir.Swap</c> computes it: hex SHA-256
        /// of the order's canonical JSON.
        /// </summary>
        private static string ComputeOrderHash(string canonical)
        {
            var bytes = Encoding.UTF8.GetBytes(canonical);
            var digest = new Sha256Digest();
            digest.BlockUpdate(bytes, 0, bytes.Length);
            var output = new byte[digest.GetDigestSize()];
            digest.DoFinal(output, 0);
            return ToHex(output);
        }

        private static string ToHex(byte[] bytes)
        {
            var hex = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        /// <summary>
        /// Fill a maker's resting order. THIS client is the taker.
        /// </summary>
        /// <remarks>
        /// <para>
        /// One ledger transaction settles both legs or neither.
        /// </para>
        /// <para>
        /// <b>Partial fills:</b> pass <paramref name="fillAmount"/> — a portion
        /// of the order's <c>want</c>, in smallest units — to take only part of
        /// it. The maker's give is pro-rata at the order's OWN signed rate, and
        /// that must divide evenly: a fill leaving a fractional smallest unit is
        /// rejected here and by the contract, so no dust is ever created. The
        /// fill amount is NOT part of the maker's signature, so a partial fill
        /// needs no new signature from them.
        /// </para>
        /// <para>
        /// <b>Taker limit:</b> <paramref name="minReceive"/> is this fill's own
        /// floor. A fill always settles at the maker's signed rate, never worse
        /// for the taker, so this only ever rejects a fill paying out LESS than
        /// the floor — it never changes the settled rate.
        /// </para>
        /// </remarks>
        public async Task<string> FillOrderAsync(
            SignedOrder signed, string? fillAmount = null, string? minReceive = null,
            CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("fillOrder");

            var maker = ((JsonString)signed.Order.Get("maker")!).Value;
            if (maker == Identity)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "you cannot fill your own order (maker and taker are the same identity).");
            }

            var want = (JsonObject)signed.Order.Get("want")!;
            var give = (JsonObject)signed.Order.Get("give")!;
            var wantAmount = System.Numerics.BigInteger.Parse(((JsonString)want.Get("amount")!).Value);
            var giveAmount = System.Numerics.BigInteger.Parse(((JsonString)give.Get("amount")!).Value);

            var fillWant = wantAmount;
            if (fillAmount != null)
            {
                if (!fillAmount.All(char.IsDigit) || fillAmount.Length == 0)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        "fillAmount must be a decimal integer string in smallest units.");
                }
                fillWant = System.Numerics.BigInteger.Parse(fillAmount);
                if (fillWant <= 0)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation, "fillAmount must be greater than 0.");
                }
                if (fillWant > wantAmount)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"fillAmount {fillAmount} exceeds the order's want of {wantAmount}.");
                }
                if ((giveAmount * fillWant) % wantAmount != 0)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"a partial fill of {fillAmount} does not divide the order evenly " +
                        $"(give {giveAmount} / want {wantAmount}) - it would leave " +
                        "fractional-unit dust. Pick a fill amount where give x fill is " +
                        "divisible by want.");
                }
            }

            if (minReceive != null)
            {
                if (!minReceive.All(char.IsDigit) || minReceive.Length == 0)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        "minReceive must be a decimal integer string in smallest units.");
                }
                if (System.Numerics.BigInteger.Parse(minReceive) <= 0)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation, "minReceive must be greater than 0.");
                }
            }

            var taker = new JsonObject();
            taker.Set("$stream", Identity);
            taker.Set("network", ((JsonString)want.Get("network")!).Value);
            taker.Set("token", ((JsonString)want.Get("token")!).Value);
            taker.Set("amount", fillWant.ToString(CultureInfo.InvariantCulture));
            // Appended only when supplied, so an omitted minReceive leaves the
            // signed bytes identical to a build from before the option existed.
            if (minReceive != null) taker.Set("minReceive", minReceive);

            var inputs = new JsonObject();
            inputs.Set("taker", taker);

            var makerOutput = new JsonObject();
            makerOutput.Set("$stream", maker);
            makerOutput.Set("order", signed.Order);
            makerOutput.Set("sig", signed.Sig);

            var outputs = new JsonObject();
            outputs.Set("maker", makerOutput);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "fill");
            // The taker GIVES this fill's portion of the order's want leg, and
            // signs. The maker rides in $o - writable without the maker signing
            // - carrying its signed order for the contract to verify.
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.OutcomeUnknown,
                "The ledger accepted the fill but returned no transaction id to track it by.");
        }

        /// <summary>
        /// Settle an auto-match: BOTH parties rest as signed orders and this
        /// client is the neutral submitter.
        /// </summary>
        /// <remarks>
        /// Neither party is live, so both ride in <c>$o</c> and
        /// <c>Varnir.Swap</c> verifies both order signatures in-contract. Funds
        /// move ONLY by those two verified signatures; this client authorises
        /// the submission, never any fund movement, so the settlement stays
        /// on the traders' signatures alone.
        /// <para>Full-fill only: the two orders must be exact counterparts.</para>
        /// </remarks>
        public async Task<string> MatchOrdersAsync(
            SignedOrder a, SignedOrder b, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("matchOrders");

            var makerA = ((JsonString)a.Order.Get("maker")!).Value;
            var makerB = ((JsonString)b.Order.Get("maker")!).Value;
            if (makerA == makerB)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "cannot match two orders from the same identity (self-trade).");
            }

            var outA = new JsonObject();
            outA.Set("$stream", makerA);
            outA.Set("order", a.Order);
            outA.Set("sig", a.Sig);

            var outB = new JsonObject();
            outB.Set("$stream", makerB);
            outB.Set("order", b.Order);
            outB.Set("sig", b.Sig);

            var outputs = new JsonObject();
            outputs.Set("a", outA);
            outputs.Set("b", outB);

            var submitter = new JsonObject();
            submitter.Set("$stream", Identity);

            // "submitter", NOT "matcher". Varnir.Swap reads
            // this.transactions.$i.submitter and throws "Match needs a
            // submitter ($i.submitter)" when it is absent, so every match this
            // port ever sent was refused outright. All three of the first
            // ports shared the wrong name; the Rust port caught it against the
            // recorded request vectors, which is the only reason anyone looked.
            var inputs = new JsonObject();
            inputs.Set("submitter", submitter);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "match");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the match but returned no transaction id to track it by.");
        }

        /// <summary>
        /// Cancel a resting order. The maker signs its own cancel.
        /// </summary>
        public async Task<string> CancelOrderAsync(string orderHash, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("cancelOrder");

            var maker = new JsonObject();
            maker.Set("$stream", Identity);
            maker.Set("orderHash", orderHash);

            var inputs = new JsonObject();
            inputs.Set("maker", maker);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "cancel");
            tx.Set("$i", inputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            var umid = Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the cancel but returned no transaction id to track it by.");

            // Best-effort fan-out. The cancel above already committed the
            // terminal marker ON-LEDGER, so the order can never be filled from
            // this point on - this only tells each gateway to drop it from its
            // in-memory book NOW rather than waiting for its own periodic sweep.
            // A gateway that is down or slow does not fail the cancel.
            try
            {
                await PruneOrderAsync(orderHash, ct).ConfigureAwait(false);
            }
            catch (VarnirException)
            {
                // The sweep remains the backstop, and the cancel already succeeded.
            }

            return umid;
        }

        /// <summary>
        /// Ask every gateway to drop an order from its in-memory book now.
        /// </summary>
        /// <remarks>
        /// A propagation speed-up, never the authority: the on-ledger marker is
        /// what makes an order unfillable.
        /// </remarks>
        public async Task PruneOrderAsync(string orderHash, CancellationToken ct = default)
        {
            var body = JsonBody(("orderHash", orderHash));
            await _transport
                .GatewayPostAsync(Config.Gateways, "/order/prune", body, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Publish a signed order to every gateway's book.
        /// </summary>
        /// <remarks>
        /// Each gateway keeps its own book, so this fans out rather than failing
        /// over — an order posted to one gateway is invisible to takers reading
        /// another. One gateway succeeding is enough to be tradeable.
        /// </remarks>
        public async Task PostOrderAsync(SignedOrder signed, CancellationToken ct = default)
        {
            var body = "{\"order\":" + signed.Canonical() +
                       ",\"sig\":\"" + signed.Sig +
                       "\",\"orderHash\":\"" + signed.OrderHash + "\"}";

            var failures = new List<string>();
            var posted = 0;
            var unanswered = false;
            VarnirException? planLimited = null;
            VarnirException? gated = null;

            foreach (var gateway in Config.Gateways)
            {
                try
                {
                    var answer = await _transport
                        .GatewayPostAsync(new[] { gateway }, "/order", body, ct)
                        .ConfigureAwait(false);
                    var status = answer.ValueKind == JsonValueKind.Object ? Json.StrictStr(answer, "status") : null;
                    if (status == "fail")
                    {
                        // The gateway's open-orders plan cap (minigate order-plan-gate.ts).
                        var planRefusal = PlanLimits.Parse(answer);
                        if (planRefusal != null)
                        {
                            throw new VarnirException(VarnirErrorCode.PlanLimit, planRefusal.Error, planLimit: planRefusal);
                        }
                        // The gateway's approval gate (treasury trading 5.13): this order
                        // needs a second key's approval before it can rest. See PlaceOrderAsync.
                        if (Json.StrictStr(answer, "code") == "APPROVAL_REQUIRED")
                        {
                            throw new VarnirException(
                                VarnirErrorCode.TreasuryGated,
                                Json.StrictStr(answer, "error") ?? "Order needs approval");
                        }
                        throw new VarnirException(
                            VarnirErrorCode.ContractRejected, Json.StrictStr(answer, "error") ?? "order rejected");
                    }
                    if (status != "ok")
                    {
                        // A 5xx with a JSON body, say: the gateway behind it may have booked the order.
                        throw new VarnirException(
                            VarnirErrorCode.NodeUnreachable, "the gateway gave no readable answer");
                    }
                    posted++;
                }
                catch (VarnirException exception)
                {
                    failures.Add($"{gateway}: {exception.Message}");
                    if (exception.Code == VarnirErrorCode.NodeUnreachable) unanswered = true;
                    if (exception.Code == VarnirErrorCode.PlanLimit && planLimited is null) planLimited = exception;
                    if (exception.Code == VarnirErrorCode.TreasuryGated && gated is null) gated = exception;
                }
            }

            if (posted == 0)
            {
                // A gateway that did not answer may have booked the order, so a
                // refusal from another is the answer only when every one refused.
                var refusal = planLimited ?? gated;
                if (!unanswered && refusal != null) throw refusal;
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    (unanswered
                        ? "the order may be resting: not every gateway answered. Check your open orders before placing it again. "
                        : "no gateway accepted the order: ") + string.Join("; ", failures),
                    innerException: refusal)
                {
                    // One of them may have booked it; placing it again signs a second order.
                    RetryableOverride = failures.Count == 0,
                };
            }
        }

        /// <summary>
        /// Every resting order the gateways are carrying, from the first gateway
        /// that answers: <c>GET /book/orders</c> first, then the older
        /// <c>/orders</c> when that does not answer a list.
        /// </summary>
        public async Task<IReadOnlyList<OrderBookEntry>> GetOrderBookAsync(CancellationToken ct = default)
        {
            var book = await ReadBookRowsAsync(ct).ConfigureAwait(false);

            var entries = new List<OrderBookEntry>();
            if (book.ValueKind != JsonValueKind.Array) return entries;

            foreach (var row in book.EnumerateArray())
            {
                if (!row.TryGetProperty("order", out var orderElement)) continue;
                var orderHash = Json.Str(row, "orderHash");
                if (orderHash is null) continue;

                var order = ToJsonObject(orderElement);
                if (order is null) continue;

                entries.Add(new OrderBookEntry(
                    order, Json.Str(row, "sig"), orderHash,
                    Json.Int(row, "receivedAt")));
            }
            return entries;
        }

        /// <summary>
        /// Rebuild a <see cref="JsonObject"/> from a read document, preserving
        /// key order.
        /// </summary>
        /// <remarks>
        /// <see cref="JsonElement"/> enumerates an object in document order, and
        /// upstream's <see cref="JsonObject"/> preserves insertion order, so the
        /// round trip reproduces the maker's signed bytes. That is what lets a
        /// taker verify and fill an order it read from a gateway.
        /// </remarks>
        private static JsonObject? ToJsonObject(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object) return null;

            var target = new JsonObject();
            foreach (var property in element.EnumerateObject())
            {
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        target.Set(property.Name, property.Value.GetString()!);
                        break;
                    case JsonValueKind.Number:
                        if (property.Value.TryGetInt64(out var integer)) target.Set(property.Name, integer);
                        else target.Set(property.Name, property.Value.GetDouble());
                        break;
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        target.Set(property.Name, property.Value.GetBoolean());
                        break;
                    case JsonValueKind.Object:
                        var nested = ToJsonObject(property.Value);
                        if (nested != null) target.Set(property.Name, nested);
                        break;
                    case JsonValueKind.Null:
                        target.SetNull(property.Name);
                        break;
                    default:
                        // An array in an order is not a shape this contract
                        // produces; refusing beats silently dropping a field
                        // that the signature covers.
                        return null;
                }
            }
            return target;
        }

        /// <summary>
        /// Fill immediately against the best-priced resting orders that cross
        /// this taker, rather than resting a new order and waiting.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Crossing:</b> a market order sets NO floor on what it wants back,
        /// so every resting order on the matching asset pair crosses it. Only
        /// the RATE differs, which is what the ranking is for.
        /// </para>
        /// <para>
        /// <b>Ranking:</b> by the maker's own signed rate — most want-asset per
        /// unit spent — comparing cross-multiplied so there is no division and
        /// no rounding. Ties break by earliest seen: price-time priority.
        /// </para>
        /// <para>
        /// <b>Slippage:</b> <paramref name="maxSlippageBps"/> sets the floor
        /// carried into the fill as <c>minReceive</c>, so the contract enforces
        /// it rather than this client trusting the book it read.
        /// </para>
        /// </remarks>
        public async Task<MarketOrderResult> MarketOrderAsync(
            OrderLeg give, string wantNetwork, string? wantToken = null,
            int maxSlippageBps = DefaultMarketSlippageBps, CancellationToken ct = default)
        {
            RequireSwapContract("marketOrder");

            if (maxSlippageBps < 0 || maxSlippageBps >= BpsDenominator)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "maxSlippageBps must be an integer in [0, 10000) " +
                    "(basis points, 10000 = 100%).");
            }

            var giveLeg = await ResolveAssetLegAsync(
                give.Chain, give.Token, give.Amount, "market order give", ct).ConfigureAwait(false);

            var giveNetwork = ((JsonString)giveLeg.Get("network")!).Value;
            var giveToken = ((JsonString)giveLeg.Get("token")!).Value;
            var budget = System.Numerics.BigInteger.Parse(((JsonString)giveLeg.Get("amount")!).Value);

            // Accepts either the alias or the ledger code, matching give.Chain.
            var wantCode = Networks.ToLedgerCode(wantNetwork);
            var wantKey = wantToken != null ? NormaliseTokenAddress(wantToken) : NativeTokenKey;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var candidates = (await GetOrderBookAsync(ct).ConfigureAwait(false))
                .Where(entry =>
                {
                    var order = entry.Order;
                    if (order.Get("maker") is not JsonString maker || maker.Value == Identity) return false;
                    if (order.Get("expire") is JsonNumber expire && expire.Value <= now) return false;

                    return order.Get("want") is JsonObject want &&
                           order.Get("give") is JsonObject orderGive &&
                           ((JsonString)want.Get("network")!).Value == giveNetwork &&
                           ((JsonString)want.Get("token")!).Value == giveToken &&
                           ((JsonString)orderGive.Get("network")!).Value == wantCode &&
                           ((JsonString)orderGive.Get("token")!).Value == wantKey;
                })
                .ToList();

            if (candidates.Count == 0)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotFound,
                    $"no crossing liquidity available: no resting order gives " +
                    $"{wantCode}/{wantKey} for {giveNetwork}/{giveToken}.");
            }

            // Best price first: A.give * B.want > B.give * A.want ranks A above
            // B. Cross-multiplied, so no division and no rounding. Ties break by
            // earliest receivedAt - price-time priority.
            candidates.Sort((a, b) =>
            {
                var cross = AmountOf(a.Order, "give") * AmountOf(b.Order, "want") -
                            AmountOf(b.Order, "give") * AmountOf(a.Order, "want");
                if (cross > 0) return -1;
                if (cross < 0) return 1;
                return a.ReceivedAt.CompareTo(b.ReceivedAt);
            });

            var sawUnsigned = false;
            var sawRaced = false;

            foreach (var candidate in candidates)
            {
                if (candidate.Sig is null)
                {
                    sawUnsigned = true;
                    continue;
                }

                var orderGive = AmountOf(candidate.Order, "give");
                var orderWant = AmountOf(candidate.Order, "want");

                // Round the fill DOWN to a multiple of the order's smallest
                // dust-free step, so a partial fill never leaves a fractional
                // smallest unit.
                var step = orderWant / System.Numerics.BigInteger.GreatestCommonDivisor(orderGive, orderWant);
                var capped = budget < orderWant ? budget : orderWant;
                var fillWant = (capped / step) * step;
                if (fillWant <= 0) continue;

                var fillGive = orderGive * fillWant / orderWant;
                var minReceive = fillGive * (BpsDenominator - maxSlippageBps) / BpsDenominator;

                try
                {
                    var umid = await FillOrderAsync(
                        new SignedOrder(candidate.Order, candidate.Sig, candidate.OrderHash),
                        fillWant.ToString(CultureInfo.InvariantCulture),
                        minReceive.ToString(CultureInfo.InvariantCulture),
                        ct).ConfigureAwait(false);

                    return new MarketOrderResult(
                        new[] { (umid, candidate.OrderHash) },
                        fillWant.ToString(CultureInfo.InvariantCulture),
                        fillGive.ToString(CultureInfo.InvariantCulture),
                        (budget - fillWant).ToString(CultureInfo.InvariantCulture));
                }
                catch (VarnirException exception) when (
                    exception.Code == VarnirErrorCode.AlreadySettled
                    && !(exception is LedgerRejectionException { AfterTransportFailure: true }))
                {
                    // This order was consumed between the book read and the fill
                    // - the gateway's book can lag the on-ledger marker, and the
                    // live matcher may settle a resting maker first. Try the next
                    // best crossing maker rather than failing the whole market
                    // order. Any OTHER error is real and propagates, and so does
                    // this one after a lost reply: it can be OUR fill that settled
                    // the order, and the next order would be a second payment.
                    sawRaced = true;
                }
            }

            if (sawRaced)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled,
                    $"crossing liquidity for {wantCode}/{wantKey} existed, but every fillable " +
                    "order was consumed before this market order could take it - the book raced " +
                    "us. Retry against the refreshed book.");
            }
            if (sawUnsigned)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotFound,
                    $"crossing liquidity exists for {wantCode}/{wantKey}, but the gateway's book " +
                    "carried no maker signature for any of it, so it cannot be filled directly.");
            }
            throw new VarnirException(
                VarnirErrorCode.Validation,
                $"crossing orders exist for {wantCode}/{wantKey}, but none can accept a fill of " +
                $"{give.Amount} without leaving fractional-unit dust.");
        }

        private static System.Numerics.BigInteger AmountOf(JsonObject order, string leg) =>
            System.Numerics.BigInteger.Parse(
                ((JsonString)((JsonObject)order.Get(leg)!).Get("amount")!).Value);
    }
}
