using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>
    /// A payment the ledger accepted and debited, but is holding for 24 hours
    /// because it is this identity's first payment to that recipient.
    /// </summary>
    public sealed class TransferHold
    {
        /// <summary>
        /// The hold's own stream id: the <c>l1.presign</c> for a withdrawal, the
        /// <c>l2.hold</c> for a ledger transfer. What <c>SpeedUpTransferAsync</c>
        /// and <c>CancelHeldTransferAsync</c> take.
        /// </summary>
        public string Id { get; }

        /// <summary>ISO instant the hold ends by itself, judged on the ledger's consensus clock.</summary>
        public string Until { get; }

        /// <summary><c>held</c>, <c>released-early</c>, <c>cancelled</c> or <c>released</c>.</summary>
        public string State { get; }

        /// <summary>Always <c>new-address</c>.</summary>
        public string Reason => "new-address";

        /// <summary>
        /// Whether the owner was emailed the cancel link and speed-up code:
        /// <c>true</c> once the gateway recorded the send, <c>false</c> when
        /// there is no email on file, <c>null</c> when not known yet.
        /// </summary>
        public bool? Emailed { get; }

        /// <summary><c>l1</c> for an on-chain withdrawal, <c>l2</c> for a transfer on the Varnir ledger.</summary>
        public string Kind { get; }

        /// <summary>Wrong speed-up codes left before speed-up locks for good (5 in all).</summary>
        public int AttemptsLeft { get; }

        /// <summary>Creates a hold description.</summary>
        public TransferHold(string id, string until, string state, bool? emailed, string kind, int attemptsLeft)
        {
            Id = id;
            Until = until;
            State = state;
            Emailed = emailed;
            Kind = kind;
            AttemptsLeft = attemptsLeft;
        }
    }

    /// <summary>The protection setting as read off the identity stream (<c>withdrawHold</c>).</summary>
    public sealed class WithdrawalHoldSetting
    {
        /// <summary>Whether new recipients are held right now.</summary>
        public bool Enabled { get; }

        /// <summary>When a turn-off takes effect, while it is still pending (in the future); else null.</summary>
        public string? DisableAt { get; }

        /// <summary>Whether the identity has ever written a setting. False means the default applies: off.</summary>
        public bool Configured { get; }

        /// <summary>The known-recipient keys that are settled - not a pending entry still inside its own hold.</summary>
        public IReadOnlyList<string> Known { get; }

        internal WithdrawalHoldSetting(bool enabled, string? disableAt, bool configured, IReadOnlyList<string> known)
        {
            Enabled = enabled;
            DisableAt = disableAt;
            Configured = configured;
            Known = known;
        }
    }

    /// <summary>
    /// The new-recipient withdrawal hold: the pure parsing and key rules behind
    /// <see cref="TransferHold"/>. No I/O here - <see cref="VarnirClient"/> does
    /// the reads and writes and calls into this.
    /// </summary>
    /// <remarks>
    /// Every shape here is the one <c>Varnir.CryptoTransfer</c> writes. The
    /// contract is inert until its kill switch is turned on; until then nothing
    /// on the ledger carries a <c>hold</c>, so every parser answers null.
    /// </remarks>
    public static class WithdrawalHold
    {
        /// <summary>Hold length: the contract's HOLDMS (24 hours).</summary>
        public const long HoldMs = 24L * 60 * 60 * 1000;

        /// <summary>How long turning the protection off takes: the contract's HOLDDISABLEDELAYMS.</summary>
        public const long DisableDelayMs = 24L * 60 * 60 * 1000;

        /// <summary>Wrong speed-up codes before speed-up locks: the contract's HOLDMAXATTEMPTS.</summary>
        public const int MaxAttempts = 5;

        /// <summary>Items per <c>holdlearn</c> transaction: the contract's HOLDLEARNMAX.</summary>
        public const int LearnBatch = 20;

        /// <summary>
        /// The speed-up code's shape: 16 characters from Varnir.Recovery's
        /// alphabet (no 0/1/I/L/O).
        /// </summary>
        public const string CodePattern = "^[23456789ABCDEFGHJKMNPQRSTUVWXYZ]{16}$";

        private static readonly Regex CodeShape = new Regex(CodePattern, RegexOptions.CultureInvariant);
        private static readonly Regex EvmAddress = new Regex("^0x[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);

        /// <summary>Upper-cased, spaces and dashes removed - the normalisation Varnir.Recovery applies to a guardian code.</summary>
        public static string NormaliseCode(string? code) =>
            code is null ? string.Empty : Regex.Replace(code.ToUpperInvariant(), @"[\s-]", string.Empty);

        /// <summary>Whether a code could possibly be right, after normalising. A code that fails this is never sent.</summary>
        public static bool IsPlausibleCode(string? code) => CodeShape.IsMatch(NormaliseCode(code));

        /// <summary>
        /// The network half of a known-recipient key: Varnir.CryptoTransfer's own
        /// <c>canonicalNetwork()</c> (TRX-NILE and niles are one network).
        /// </summary>
        public static string KeyNetwork(string network)
        {
            var lower = (network ?? string.Empty).ToLowerInvariant();
            switch (lower)
            {
                case "trx-nile":
                case "niles":
                    return "niles";
                case "trx-shasta":
                case "shasta":
                    return "shasta";
                default:
                    return lower;
            }
        }

        /// <summary>
        /// The <c>withdrawHold.known</c> key for an L1 address:
        /// <c>network:address</c>, with an EVM address lower-cased and anything
        /// else kept exactly (the address is trimmed first).
        /// </summary>
        public static string Key(string network, string address)
        {
            var trimmed = (address ?? string.Empty).Trim();
            var addr = EvmAddress.IsMatch(trimmed) ? trimmed.ToLowerInvariant() : trimmed;
            return KeyNetwork(network) + ":" + addr;
        }

        /// <summary>The <c>withdrawHold.known</c> key for a Varnir identity paid on the ledger.</summary>
        public static string LedgerKey(string identity) => "ledger:" + (identity ?? string.Empty).ToLowerInvariant();

        private static string? IsoOrNull(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String) return null;
            var text = value.GetString();
            if (string.IsNullOrEmpty(text)) return null;
            return OrderProposals.TryParseInstantMs(text!, out _) ? text : null;
        }

        /// <summary>
        /// Which kind of hold a stream document is: an <c>l1.presign</c> carries
        /// the withdrawal's <c>toAddress</c>/<c>wallet</c>; an <c>l2.hold</c>
        /// carries neither.
        /// </summary>
        public static string KindOfDoc(JsonElement doc) =>
            Json.IsString(doc, "toAddress") || Json.IsString(doc, "wallet") || Json.IsString(doc, "preSignedStream")
                ? "l1"
                : "l2";

        /// <summary>
        /// The invoice wallet a held ledger payment of an invoice reserves, or
        /// null for any other hold. A held <c>payinvoice</c> (Varnir.CryptoTransfer)
        /// records <c>invoice: {id, wallet, key, tenantId}</c> on its <c>l2.hold</c>
        /// stream, and the contract refuses a cancel or release of that hold unless
        /// it names this wallet as <c>$o.wallet</c>. Ported from
        /// <c>heldInvoiceWallet</c> in withdrawal-hold.ts.
        /// </summary>
        /// <param name="doc">The hold stream's document.</param>
        public static string? HeldInvoiceWallet(JsonElement doc) =>
            doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty("invoice", out var invoice)
                ? Json.StrictStr(invoice, "wallet")
                : null;

        /// <summary>
        /// Reads a raw <c>hold</c> block into a <see cref="TransferHold"/>, or
        /// null when it is not one. Fails safe: an unknown <c>state</c> reads as
        /// <c>held</c>, never as released.
        /// </summary>
        /// <param name="raw">The <c>hold</c> block.</param>
        /// <param name="fallbackId">The stream id to use when the block names none.</param>
        /// <param name="fallbackKind">The kind to use when the block names none (default <c>l1</c>).</param>
        /// <param name="nowMs">The clock, ms since epoch (default now).</param>
        public static TransferHold? Parse(
            JsonElement raw, string? fallbackId = null, string? fallbackKind = null, long? nowMs = null)
        {
            if (raw.ValueKind != JsonValueKind.Object) return null;
            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            raw.TryGetProperty("until", out var untilValue);
            var until = IsoOrNull(untilValue);
            if (until is null) return null;

            var id = Json.StrictStr(raw, "id") ?? Json.StrictStr(raw, "stream") ?? fallbackId;
            if (string.IsNullOrEmpty(id)) return null;

            string state;
            switch (Json.StrictStr(raw, "state"))
            {
                case "cancelled":
                    state = "cancelled";
                    break;
                case "released-early":
                    state = "released-early";
                    break;
                case "released":
                    state = "released";
                    break;
                default:
                    // "released" is implicit on the ledger: the state stays "held" and
                    // the consensus clock passing `until` is what lets the release through.
                    OrderProposals.TryParseInstantMs(until, out var untilMs);
                    state = untilMs <= now ? "released" : "held";
                    break;
            }

            var emailed = raw.TryGetProperty("notify", out var notify) &&
                          notify.ValueKind == JsonValueKind.Object &&
                          Json.StrictStr(notify, "sentAt") != null
                ? true
                : (bool?)null;

            double failed = 0;
            if (raw.TryGetProperty("failedAttempts", out var failedValue) && failedValue.ValueKind == JsonValueKind.Number)
            {
                failed = failedValue.GetDouble();
            }

            var rawKind = Json.StrictStr(raw, "kind");
            var kind = rawKind == "l1" || rawKind == "l2" ? rawKind : (fallbackKind ?? "l1");

            var attemptsLeft = (int)Math.Max(0, MaxAttempts - Math.Max(0, Math.Floor(failed)));
            return new TransferHold(id!, until, state, emailed, kind!, attemptsLeft);
        }

        /// <summary>
        /// The hold a transaction's <c>$responses</c> report, if any: a held
        /// withdrawal's <c>{hex, layer2, hold}</c>, a held transfer's
        /// <c>[{id, partitions}, {id: holdId, hold}]</c>, and <c>{hold}</c> from
        /// holdrelease (a wrong code too) and holdcancel. Looks one level into
        /// each response, and into arrays, for an object with a <c>hold</c> block.
        /// </summary>
        public static TransferHold? FromResponses(JsonElement responses, string kind, long? nowMs = null)
        {
            if (responses.ValueKind != JsonValueKind.Array) return null;
            foreach (var response in responses.EnumerateArray())
            {
                var found = Visit(response, 0, kind, nowMs);
                if (found != null) return found;
            }
            return null;
        }

        private static TransferHold? Visit(JsonElement value, int depth, string kind, long? nowMs)
        {
            if (depth > 2) return null;
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    var found = Visit(item, depth + 1, kind, nowMs);
                    if (found != null) return found;
                }
                return null;
            }
            if (value.ValueKind != JsonValueKind.Object) return null;
            if (value.TryGetProperty("hold", out var hold) && hold.ValueKind == JsonValueKind.Object)
            {
                var parsed = Parse(hold, Json.StrictStr(value, "id"), kind, nowMs);
                if (parsed != null) return parsed;
            }
            return null;
        }

        /// <summary>
        /// Reads <c>withdrawHold</c> off an identity stream document. A turn-off
        /// is written as <c>{enabled: false, disableAt}</c> and applies only from
        /// <c>disableAt</c>. Off until turned on: an absent block, or one without
        /// <c>enabled: true</c>, reads as off.
        /// </summary>
        public static WithdrawalHoldSetting ReadSetting(JsonElement stream, long? nowMs = null)
        {
            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var block = Json.Object(stream, "withdrawHold");
            var hasBlock = block.ValueKind == JsonValueKind.Object;

            var known = new List<string>();
            var knownMap = hasBlock ? Json.Object(block, "known") : default;
            if (knownMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in knownMap.EnumerateObject())
                {
                    string? until = null;
                    if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("until", out var untilValue))
                    {
                        until = IsoOrNull(untilValue);
                    }
                    // A pending entry becomes known only once its own hold has run out.
                    if (until is null || (OrderProposals.TryParseInstantMs(until, out var untilMs) && untilMs <= now))
                    {
                        known.Add(entry.Name);
                    }
                }
            }

            if (!hasBlock) return new WithdrawalHoldSetting(false, null, false, known);

            block.TryGetProperty("disableAt", out var disableValue);
            var disableAt = IsoOrNull(disableValue);
            if (disableAt != null)
            {
                OrderProposals.TryParseInstantMs(disableAt, out var disableMs);
                var pending = disableMs > now;
                return new WithdrawalHoldSetting(pending, pending ? disableAt : null, true, known);
            }
            var enabled = block.TryGetProperty("enabled", out var enabledValue) && enabledValue.ValueKind == JsonValueKind.True;
            return new WithdrawalHoldSetting(enabled, null, true, known);
        }
    }
}
