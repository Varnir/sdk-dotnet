using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>One side of an order: a network, a token key and a raw amount.</summary>
    public sealed class OrderAsset
    {
        /// <summary>The ledger network code.</summary>
        public string Network { get; }

        /// <summary>The partition token key (<c>#native</c> for the chain's own coin).</summary>
        public string Token { get; }

        /// <summary>The amount in smallest units.</summary>
        public string Amount { get; }

        /// <summary>Creates an order leg.</summary>
        public OrderAsset(string network, string token, string amount)
        {
            Network = network;
            Token = token;
            Amount = amount;
        }

        internal static OrderAsset? From(JsonElement leg)
        {
            if (leg.ValueKind != JsonValueKind.Object) return null;
            return new OrderAsset(
                Json.Str(leg, "network") ?? string.Empty,
                Json.Str(leg, "token") ?? string.Empty,
                Json.Str(leg, "amount") ?? string.Empty);
        }
    }

    /// <summary>
    /// An order proposal, read off its own <c>swap.order-proposal</c> stream -
    /// the authority on its terms.
    /// </summary>
    public sealed class OrderProposal
    {
        /// <summary>The proposal's stream id - what <c>ApproveOrderAsync</c> and <c>VoidOrderProposalAsync</c> take.</summary>
        public string Id { get; }

        /// <summary>The identity the order is for.</summary>
        public string Identity { get; }

        /// <summary>The signed order the proposal carries (same shape <c>CreateOrderAsync</c> makes).</summary>
        public JsonElement Order { get; }

        /// <summary>The order signature, by the proposing key.</summary>
        public string Sig { get; }

        /// <summary>The order hash.</summary>
        public string OrderHash { get; }

        /// <summary>The hash of the key that raised it. The approver must be a different key.</summary>
        public string? ProposedBy { get; }

        /// <summary>When it was raised (the ledger's consensus time), as stored.</summary>
        public string? At { get; }

        /// <summary>When it stops being approvable, as an absolute ISO instant.</summary>
        public string? ExpiresAt { get; }

        /// <summary>
        /// Whether it can no longer be approved: past <see cref="ExpiresAt"/> (a
        /// missing one reads as expired, as Varnir.Swap reads it) or past the
        /// order's own expiry.
        /// </summary>
        public bool IsExpired { get; }

        /// <summary>The approving transaction's umid, else null.</summary>
        public string? Approved { get; }

        /// <summary>When it was approved.</summary>
        public string? ApprovedAt { get; }

        /// <summary>The hash of the key that approved it, else null.</summary>
        public string? ApprovedBy { get; }

        /// <summary>The voiding transaction's umid, else null.</summary>
        public string? Voided { get; }

        /// <summary>When it was voided.</summary>
        public string? VoidedAt { get; }

        /// <summary>The hash of the key that voided it, else null.</summary>
        public string? VoidedBy { get; }

        /// <summary>The order's give leg.</summary>
        public OrderAsset? Give => OrderAsset.From(Json.Object(Order, "give"));

        /// <summary>The order's want leg.</summary>
        public OrderAsset? Want => OrderAsset.From(Json.Object(Order, "want"));

        internal OrderProposal(
            string id, string identity, JsonElement order, string sig, string orderHash,
            string? proposedBy, string? at, string? expiresAt, bool isExpired,
            string? approved, string? approvedAt, string? approvedBy,
            string? voided, string? voidedAt, string? voidedBy)
        {
            Id = id;
            Identity = identity;
            Order = order;
            Sig = sig;
            OrderHash = orderHash;
            ProposedBy = proposedBy;
            At = at;
            ExpiresAt = expiresAt;
            IsExpired = isExpired;
            Approved = approved;
            ApprovedAt = approvedAt;
            ApprovedBy = approvedBy;
            Voided = voided;
            VoidedAt = voidedAt;
            VoidedBy = voidedBy;
        }
    }

    /// <summary>An order proposal waiting for an approving key, as summarised on the identity's own stream.</summary>
    public sealed class PendingOrderApproval
    {
        /// <summary>The proposal's stream id.</summary>
        public string Id { get; }

        /// <summary>The order hash.</summary>
        public string OrderHash { get; }

        /// <summary>What the order gives.</summary>
        public OrderAsset? Give { get; }

        /// <summary>What the order wants.</summary>
        public OrderAsset? Want { get; }

        /// <summary>The order's own expiry, ms since epoch.</summary>
        public double? Expire { get; }

        /// <summary>The hash of the key that raised it.</summary>
        public string? ProposedBy { get; }

        /// <summary>When it was raised.</summary>
        public string? At { get; }

        /// <summary>When it stops being approvable.</summary>
        public string? ExpiresAt { get; }

        /// <summary>Whether it can no longer be approved.</summary>
        public bool IsExpired { get; }

        internal PendingOrderApproval(
            string id, string orderHash, OrderAsset? give, OrderAsset? want, double? expire,
            string? proposedBy, string? at, string? expiresAt, bool isExpired)
        {
            Id = id;
            OrderHash = orderHash;
            Give = give;
            Want = want;
            Expire = expire;
            ProposedBy = proposedBy;
            At = at;
            ExpiresAt = expiresAt;
            IsExpired = isExpired;
        }
    }

    /// <summary>
    /// Approved exchange orders (treasury trading design): what the client
    /// reads off the ledger for them. Pure functions, testable without a
    /// network.
    /// </summary>
    /// <remarks>
    /// An order that needs a second key's approval is raised with Varnir.Swap
    /// <c>proposeOrder</c>, approved with <c>approveOrder</c> (which moves the
    /// order's whole give out of the balance into <c>orderHold[orderHash]</c> on
    /// the identity's own stream), and then settles from that hold.
    /// </remarks>
    public static class OrderProposals
    {
        /// <summary>
        /// Fail-closed, as the contract reads it: a missing or unreadable
        /// instant is already past.
        /// </summary>
        public static bool IsInstantPast(string? at, long nowMs)
        {
            if (string.IsNullOrEmpty(at)) return true;
            return !TryParseInstantMs(at!, out var ms) || nowMs >= ms;
        }

        /// <summary>Parses an ISO instant to ms since epoch; false when unreadable.</summary>
        internal static bool TryParseInstantMs(string at, out long ms)
        {
            if (DateTimeOffset.TryParse(
                    at, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                ms = parsed.ToUnixTimeMilliseconds();
                return true;
            }
            ms = 0;
            return false;
        }

        /// <summary>
        /// An order proposal from its stream document, or null when the
        /// document is not one (<c>kind: "swap-order"</c>).
        /// </summary>
        public static OrderProposal? FromDoc(string id, JsonElement doc, long? nowMs = null)
        {
            if (doc.ValueKind != JsonValueKind.Object) return null;
            if (Json.StrictStr(doc, "kind") != "swap-order") return null;
            if (!doc.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Object) return null;

            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var expiresAt = Json.StrictStr(doc, "expiresAt");
            var orderExpire = order.TryGetProperty("expire", out var expireValue) ? ToNumber(expireValue) : null;

            return new OrderProposal(
                id,
                Json.StrictStr(doc, "identity") ?? string.Empty,
                order.Clone(),
                Json.StrictStr(doc, "sig") ?? string.Empty,
                Json.StrictStr(doc, "orderHash") ?? string.Empty,
                Json.StrictStr(doc, "proposedBy"),
                Json.StrictStr(doc, "at"),
                expiresAt,
                IsInstantPast(expiresAt, now) || !(orderExpire.HasValue && orderExpire.Value > now),
                Json.StrictStr(doc, "approved"),
                Json.StrictStr(doc, "approvedAt"),
                Json.StrictStr(doc, "approvedBy"),
                Json.StrictStr(doc, "voided"),
                Json.StrictStr(doc, "voidedAt"),
                Json.StrictStr(doc, "voidedBy"));
        }

        /// <summary>JavaScript <c>Number(v)</c> for a JSON scalar; null when NaN.</summary>
        internal static double? ToNumber(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Number:
                    return value.GetDouble();
                case JsonValueKind.String:
                    return double.TryParse(
                        value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : (double?)null;
                case JsonValueKind.True:
                    return 1;
                case JsonValueKind.False:
                    return 0;
                default:
                    return null;
            }
        }

        private static bool TryBigInt(string? text, out BigInteger value) =>
            BigInteger.TryParse(text?.Trim() ?? string.Empty, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

        /// <summary>
        /// Whether an order giving <paramref name="give"/> needs a second key's
        /// approval before it can trade - Varnir.Swap's rule, as far as the
        /// client can judge it from the identity's state and the signing key:
        /// a treasury identity (<c>hasTreasury</c>) and a non-owner key (stake
        /// below 100), with the WHOLE give over <c>requiresTreasury</c>; or the
        /// key's own <c>coSignOver</c>, per asset first and then top-level,
        /// armed at 0 and above, exceeded by the give. The contract stays the
        /// authority; this decides whether to propose.
        /// </summary>
        /// <param name="state">The identity stream document (<c>hasTreasury</c>, <c>requiresTreasury</c>), or default.</param>
        /// <param name="stake">The signing key's stake.</param>
        /// <param name="policy">The signing key's spend policy, or null.</param>
        /// <param name="give">What the order gives.</param>
        public static bool OrderNeedsApproval(JsonElement state, int stake, JsonElement? policy, OrderAsset give)
        {
            if (!TryBigInt(give.Amount, out var amount))
            {
                throw new FormatException("order give amount is not an integer: " + give.Amount);
            }

            if (state.ValueKind == JsonValueKind.Object && stake < 100 &&
                state.TryGetProperty("hasTreasury", out var hasTreasury) && Truthy(hasTreasury))
            {
                state.TryGetProperty("requiresTreasury", out var required);
                string min;
                if (required.ValueKind == JsonValueKind.String)
                {
                    min = required.GetString()!;
                }
                else
                {
                    min = "0";
                    if (required.ValueKind == JsonValueKind.Object &&
                        required.TryGetProperty(give.Network + "." + give.Token, out var perAsset) &&
                        perAsset.ValueKind == JsonValueKind.String)
                    {
                        min = perAsset.GetString()!;
                    }
                }
                if (min != "-1")
                {
                    var threshold = TryBigInt(min, out var parsed) ? parsed : (BigInteger?)null;
                    if (threshold is null || threshold.Value.IsZero || threshold.Value < amount) return true;
                }
            }

            if (policy is { ValueKind: JsonValueKind.Object } p)
            {
                JsonElement rule = default;
                var ruleFound = false;
                if (p.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Object)
                {
                    foreach (var candidate in rules.EnumerateObject())
                    {
                        var sep = candidate.Name.IndexOf(':');
                        var network = sep < 0 ? candidate.Name : candidate.Name.Substring(0, sep);
                        var token = sep < 0 ? string.Empty : candidate.Name.Substring(sep + 1);
                        // JS slice(0, -1) for a missing ':' takes all but the last char; a key
                        // without ':' never names an asset in practice, so it is skipped.
                        if (sep >= 0 &&
                            string.Equals(network, give.Network, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(token, give.Token, StringComparison.OrdinalIgnoreCase))
                        {
                            rule = candidate.Value;
                            ruleFound = true;
                            break;
                        }
                    }
                }

                JsonElement coSignOver = default;
                var armed = false;
                if (ruleFound && rule.ValueKind == JsonValueKind.Object &&
                    rule.TryGetProperty("coSignOver", out var ruleValue) &&
                    ruleValue.ValueKind != JsonValueKind.Null)
                {
                    coSignOver = ruleValue;
                    armed = true;
                }
                else if (p.TryGetProperty("coSignOver", out var topValue) && topValue.ValueKind != JsonValueKind.Null)
                {
                    coSignOver = topValue;
                    armed = true;
                }

                if (armed &&
                    (coSignOver.ValueKind == JsonValueKind.String || coSignOver.ValueKind == JsonValueKind.Number) &&
                    TryBigInt(Json.AsText(coSignOver), out var over) && over >= 0 && amount > over)
                {
                    return true;
                }
            }
            return false;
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

        /// <summary>
        /// What an identity's approved orders hold, per partition key
        /// (<c>&lt;network&gt;:&lt;token&gt;</c>), raw units. Empty for a
        /// recovered identity (<c>recoveredTo</c> set): recovery copies its
        /// state, holds included, to the new identity, which is where they count.
        /// </summary>
        public static IReadOnlyDictionary<string, BigInteger> HeldByPartition(JsonElement state)
        {
            var held = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            if (state.ValueKind != JsonValueKind.Object) return held;
            if (Json.StrictStr(state, "recoveredTo") != null) return held;
            if (!state.TryGetProperty("orderHold", out var orderHold) || orderHold.ValueKind != JsonValueKind.Object)
            {
                return held;
            }

            foreach (var entry in orderHold.EnumerateObject())
            {
                var hold = entry.Value;
                if (hold.ValueKind != JsonValueKind.Object) continue;
                if (!hold.TryGetProperty("network", out var network) || network.ValueKind != JsonValueKind.String) continue;
                var token = Json.StrictStr(hold, "token") ?? "#native";
                var amountText = hold.TryGetProperty("amount", out var amountValue) ? Json.AsText(amountValue) : "undefined";
                if (!TryBigInt(amountText, out var amount)) continue;
                var key = network.GetString() + ":" + token;
                held.TryGetValue(key, out var current);
                held[key] = current + amount;
            }
            return held;
        }

        /// <summary>
        /// The order hashes an identity holds funds for - its approved orders,
        /// which <c>reserved</c> must not count again.
        /// </summary>
        public static ISet<string> HeldOrderHashes(JsonElement state)
        {
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            if (state.ValueKind == JsonValueKind.Object &&
                state.TryGetProperty("orderHold", out var orderHold) &&
                orderHold.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in orderHold.EnumerateObject()) hashes.Add(entry.Name);
            }
            return hashes;
        }
    }
}
