using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>
    /// The stable error taxonomy, ported from <c>chain-client</c>'s
    /// <c>errors.ts</c>. See the SDK core contract, section 6.
    /// </summary>
    /// <remarks>
    /// <b>The codes are the portable contract; the English strings are not.</b>
    /// The ledger rejects with prose, and that prose is matched exactly once, in
    /// <see cref="Errors.ClassifyRejectionMessage"/>, so callers in any language
    /// branch on this enum rather than on text.
    /// </remarks>
    public enum VarnirErrorCode
    {
        /// <summary>The identity does not hold enough of the asset.</summary>
        InsufficientBalance,

        /// <summary>The signing key has no authority over this stream.</summary>
        NotOwner,

        /// <summary>A terminal state was already reached. Onboarding is idempotent and lands here.</summary>
        AlreadySettled,

        /// <summary>A key, order or proposal has lapsed.</summary>
        Expired,

        /// <summary>The treasury's approval rules refused this.</summary>
        TreasuryGated,

        /// <summary>The contract refused for a reason with no more specific code.</summary>
        ContractRejected,

        /// <summary>The account's plan refused this (a gateway's plan_limit answer, e.g. past its wallet cap).</summary>
        PlanLimit,

        /// <summary>The named stream, order or proposal does not exist.</summary>
        NotFound,

        /// <summary>The request was malformed.</summary>
        Validation,

        /// <summary>
        /// No node answered. Safe to call again only when
        /// <see cref="VarnirException.IsRetryable"/> is true: a submitted write may have committed.
        /// </summary>
        NodeUnreachable,

        /// <summary>A key's per-transaction cap was exceeded.</summary>
        PolicyPerTxExceeded,

        /// <summary>A key's asset allowlist refused this asset.</summary>
        PolicyAssetDenied,

        /// <summary>A key's recipient allowlist refused this destination.</summary>
        PolicyRecipientDenied,

        /// <summary>A key's rolling-period cap was exceeded.</summary>
        PolicyPeriodCapExceeded,

        /// <summary>Over the key's co-sign threshold. See the core contract, section 6.1.</summary>
        PolicyCosignRequired,

        /// <summary>The key lacks the scope this operation needs.</summary>
        ScopeDenied,

        /// <summary>
        /// An identical payment (same sender, asset, raw amount, recipient and
        /// ref) committed within the last 10 minutes. Not blindly retryable:
        /// resend with <c>repeat: true</c> (owner key only) or a different ref.
        /// See <see cref="VarnirException.PriorUmid"/> and
        /// <see cref="VarnirException.PriorAt"/>.
        /// </summary>
        RepeatPayment,

        /// <summary>
        /// The transaction COMMITTED (<see cref="VarnirException.CommittedUmid"/>)
        /// but what it created could not be read back in time, so whether it
        /// moved money or is held for co-sign is not known yet. Never resend:
        /// confirm first.
        /// </summary>
        OutcomeUnknown,

        /// <summary>
        /// A tenant-tagged transfer was refused before signing: this identity
        /// holds no usable membership record (<c>tm</c>) for that tenant, or it
        /// was revoked. Client-side, never from the ledger's prose.
        /// </summary>
        TenantNotMember,

        /// <summary>
        /// No longer raised: there is no membership lease (2026-11-30). Kept for
        /// code that matches on it.
        /// </summary>
        TenantMembershipExpired,

        /// <summary>
        /// The tenant signs every transfer (<c>signing</c> absent or
        /// <c>live</c>), so its own gateway must be used. Not retryable here.
        /// </summary>
        TenantNeedsGateway,

        /// <summary>
        /// The tenant master, a sub-tenant's parent, or this identity's own
        /// stream could not be read from the ledger nodes with the required
        /// agreement. NOT a "not a member" verdict. Retry shortly.
        /// </summary>
        TenantReadFailed,

        /// <summary>
        /// An outgoing transaction named a tombstoned identity (Varnir.Recovery moved it);
        /// <see cref="VarnirException.NewIdentity"/> is the successor.
        /// </summary>
        IdentityRecovered,

        /// <summary>
        /// The payment is held by new-recipient protection until
        /// <see cref="VarnirException.HoldUntil"/>; nothing has gone out. Cancel
        /// it or speed it up (<see cref="VarnirException.HoldId"/>).
        /// </summary>
        WithdrawalHeld,

        /// <summary>The speed-up code is not even the right shape; no attempt was used.</summary>
        HoldCodeInvalid,

        /// <summary>Speed-up is locked after too many wrong codes.</summary>
        HoldSpeedupLocked,

        /// <summary>Speeding up (or turning protection off) needs the identity's owner key.</summary>
        HoldOwnerKeyRequired,

        /// <summary>The hold was already cancelled or released.</summary>
        HoldNotActive,

        /// <summary>Wallet checks are off: paused, not on this network or plan, or no Plans ids configured.</summary>
        CheckNotEnabled,

        /// <summary>The credit balance cannot cover the check's hold. Nothing was charged.</summary>
        InsufficientCredits,

        /// <summary>The quote (its ref or its hold) is past its window, or the price moved.</summary>
        QuoteExpired,

        /// <summary>The check's hold was refused or does not match, or payment failed. Nothing was charged.</summary>
        HoldRejected,

        /// <summary>The quote is above <c>maxPrice</c>. Refused before anything was held or charged.</summary>
        PriceTooHigh,

        /// <summary>The backend refused the chain data this host read. Nothing was charged.</summary>
        UploadRejected,

        /// <summary>Too many requests to the check service.</summary>
        RateLimited,

        /// <summary>The check is stored but its charge is still being taken (HTTP 202). Retry with the same ref.</summary>
        ChargePending,

        /// <summary>The check service, the ledger or the network failed or answered something malformed.</summary>
        CheckUnavailable,
    }

    /// <summary>
    /// The portable spelling of a <see cref="VarnirErrorCode"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// C# names enum members in PascalCase; every other Varnir SDK and the
    /// reference client spell these codes <c>UPPER_SNAKE</c>. That string is
    /// what crosses a process boundary - a log line, an API response, a
    /// cross-language test - so it is written out here rather than derived from
    /// the member name at runtime.
    /// </para>
    /// <para>
    /// Deriving it would mean a C# rename silently changed a value that other
    /// languages match on, and the breakage would appear as a caller branching
    /// the wrong way rather than as a compile error.
    /// </para>
    /// </remarks>
    public static class ErrorCodes
    {
        private static readonly Dictionary<VarnirErrorCode, string> Wire =
            new Dictionary<VarnirErrorCode, string>
            {
                [VarnirErrorCode.InsufficientBalance] = "INSUFFICIENT_BALANCE",
                [VarnirErrorCode.NotOwner] = "NOT_OWNER",
                [VarnirErrorCode.AlreadySettled] = "ALREADY_SETTLED",
                [VarnirErrorCode.Expired] = "EXPIRED",
                [VarnirErrorCode.TreasuryGated] = "TREASURY_GATED",
                [VarnirErrorCode.ContractRejected] = "CONTRACT_REJECTED",
                [VarnirErrorCode.NotFound] = "NOT_FOUND",
                [VarnirErrorCode.Validation] = "VALIDATION",
                [VarnirErrorCode.NodeUnreachable] = "NODE_UNREACHABLE",
                [VarnirErrorCode.PolicyPerTxExceeded] = "POLICY_PER_TX_EXCEEDED",
                [VarnirErrorCode.PolicyAssetDenied] = "POLICY_ASSET_DENIED",
                [VarnirErrorCode.PolicyRecipientDenied] = "POLICY_RECIPIENT_DENIED",
                [VarnirErrorCode.PolicyPeriodCapExceeded] = "POLICY_PERIOD_CAP_EXCEEDED",
                [VarnirErrorCode.PolicyCosignRequired] = "POLICY_COSIGN_REQUIRED",
                [VarnirErrorCode.ScopeDenied] = "SCOPE_DENIED",
                [VarnirErrorCode.RepeatPayment] = "REPEAT_PAYMENT",
                [VarnirErrorCode.OutcomeUnknown] = "OUTCOME_UNKNOWN",
                [VarnirErrorCode.PlanLimit] = "PLAN_LIMIT",
                [VarnirErrorCode.TenantNotMember] = "TENANT_NOT_MEMBER",
                [VarnirErrorCode.TenantMembershipExpired] = "TENANT_MEMBERSHIP_EXPIRED",
                [VarnirErrorCode.TenantNeedsGateway] = "TENANT_NEEDS_GATEWAY",
                [VarnirErrorCode.TenantReadFailed] = "TENANT_READ_FAILED",
                [VarnirErrorCode.IdentityRecovered] = "IDENTITY_RECOVERED",
                [VarnirErrorCode.WithdrawalHeld] = "WITHDRAWAL_HELD",
                [VarnirErrorCode.HoldCodeInvalid] = "HOLD_CODE_INVALID",
                [VarnirErrorCode.HoldSpeedupLocked] = "HOLD_SPEEDUP_LOCKED",
                [VarnirErrorCode.HoldOwnerKeyRequired] = "HOLD_OWNER_KEY_REQUIRED",
                [VarnirErrorCode.HoldNotActive] = "HOLD_NOT_ACTIVE",
                [VarnirErrorCode.CheckNotEnabled] = "CHECK_NOT_ENABLED",
                [VarnirErrorCode.InsufficientCredits] = "INSUFFICIENT_CREDITS",
                [VarnirErrorCode.QuoteExpired] = "QUOTE_EXPIRED",
                [VarnirErrorCode.HoldRejected] = "HOLD_REJECTED",
                [VarnirErrorCode.PriceTooHigh] = "PRICE_TOO_HIGH",
                [VarnirErrorCode.UploadRejected] = "UPLOAD_REJECTED",
                [VarnirErrorCode.RateLimited] = "RATE_LIMITED",
                [VarnirErrorCode.ChargePending] = "CHARGE_PENDING",
                [VarnirErrorCode.CheckUnavailable] = "CHECK_UNAVAILABLE",
            };

        /// <summary>The code as every other Varnir SDK spells it.</summary>
        public static string ToWire(VarnirErrorCode code) =>
            Wire.TryGetValue(code, out var wire)
                ? wire
                : throw new ArgumentOutOfRangeException(nameof(code), code, "no wire spelling for this code");

        /// <summary>
        /// Parse a portable code. Strict and case-sensitive: an unrecognised
        /// value is a disagreement between implementations, and quietly folding
        /// it into a default would hide that.
        /// </summary>
        public static VarnirErrorCode FromWire(string wire)
        {
            foreach (var pair in Wire)
            {
                if (string.Equals(pair.Value, wire, StringComparison.Ordinal)) return pair.Key;
            }
            throw new ArgumentException($"unknown error code '{wire}'", nameof(wire));
        }
    }

    /// <summary>An error carrying a stable <see cref="VarnirErrorCode"/>.</summary>
    public class VarnirException : Exception
    {
        /// <summary>The stable code. Branch on this, never on <see cref="Exception.Message"/>.</summary>
        public VarnirErrorCode Code { get; }

        /// <summary>
        /// True when the ledger refused because of a key's spend policy rather
        /// than for a balance or authority reason - which lets a caller tell
        /// "you are not allowed to move this much" from "you do not have this
        /// much".
        /// </summary>
        public bool IsPolicy { get; }

        /// <summary>
        /// True when the same call may be made again without checking anything:
        /// <see cref="VarnirErrorCode.NodeUnreachable"/> from a read, or before
        /// anything was sent. Everything else is either terminal or needs the
        /// caller to change something first.
        /// </summary>
        /// <remarks>
        /// False on <see cref="VarnirErrorCode.NodeUnreachable"/> from a submitted
        /// write: a node may have committed it and lost the reply, and calling
        /// again signs a new transaction, which can pay twice - see the core
        /// contract, section 7.
        /// </remarks>
        public virtual bool IsRetryable => RetryableOverride ?? Code == VarnirErrorCode.NodeUnreachable;

        /// <summary>
        /// Set by the SDK where the code alone does not decide
        /// <see cref="IsRetryable"/>: false for a write nobody answered or a call
        /// that has already claimed a wallet.
        /// </summary>
        internal bool? RetryableOverride { get; set; }

        /// <summary>
        /// Sets <see cref="IsRetryable"/> on a transport failure, for the callers
        /// that know whether repeating the call is safe. Any other error is unchanged.
        /// </summary>
        internal void RepeatSafe(bool safe)
        {
            if (Code == VarnirErrorCode.NodeUnreachable) RetryableOverride = safe;
        }

        /// <summary>
        /// The next free invoice amount (raw units), set ONLY by the SDK where it
        /// computed it itself from an agreed ledger read (the refuse-mode clash of
        /// <c>CreateInvoiceAsync</c>). Never parsed from node or scanner text, and
        /// never set by this class's constructors: unknown-outcome, tenancy,
        /// owner-key and scanner errors carry null.
        /// </summary>
        public string? NextFreeAmount { get; internal set; }

        /// <summary>
        /// The wallet a failed <c>CreateInvoiceAsync</c> claimed (or was just
        /// handed), so the caller can pass it as <c>WalletId</c> on the retry
        /// instead of claiming another. Null otherwise.
        /// </summary>
        public string? WalletId { get; internal set; }

        /// <summary>
        /// The invoice an <see cref="VarnirErrorCode.AlreadySettled"/> from <c>CreateInvoiceAsync</c> names: the
        /// retry token already made it, and it is paid, cancelled or expired now (a new invoice needs a new
        /// <c>FixedExpireAt</c>). Set only by the SDK, from an agreed ledger read. Null otherwise.
        /// </summary>
        public string? InvoiceId { get; internal set; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.RepeatPayment"/>:
        /// the prior payment's umid, as named in the refusal message. Null otherwise.
        /// </summary>
        public string? PriorUmid { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.RepeatPayment"/>:
        /// the prior payment's ISO time, kept verbatim. Null otherwise.
        /// </summary>
        public string? PriorAt { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.OutcomeUnknown"/>:
        /// the transaction that committed but whose result was not yet readable.
        /// </summary>
        public string? CommittedUmid { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.WithdrawalHeld"/>:
        /// when the hold ends by itself (ISO), from the ledger's message or the hold read.
        /// </summary>
        public string? HoldUntil { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.WithdrawalHeld"/> and
        /// the hold's id is known: what <c>SpeedUpTransferAsync</c> / <c>CancelHeldTransferAsync</c> take.
        /// </summary>
        public string? HoldId { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.PlanLimit"/>: which
        /// cap refused, the plan, and the count against the cap.
        /// </summary>
        public PlanLimitRefusal? PlanLimit { get; }

        /// <summary>
        /// Set only when <see cref="Code"/> is <see cref="VarnirErrorCode.IdentityRecovered"/>: the
        /// successor identity id parsed out of the rejection message.
        /// </summary>
        public string? NewIdentity { get; }

        /// <summary>Creates an exception carrying a stable code.</summary>
        public VarnirException(
            VarnirErrorCode code, string message, bool isPolicy = false, Exception? innerException = null,
            string? committedUmid = null, string? holdId = null, string? holdUntil = null,
            PlanLimitRefusal? planLimit = null)
            : base(message, innerException)
        {
            Code = code;
            IsPolicy = isPolicy;
            if (code == VarnirErrorCode.PlanLimit) PlanLimit = planLimit;
            if (code == VarnirErrorCode.IdentityRecovered)
            {
                var recovered = Errors.IdentityRecoveredPattern.Match(message);
                if (recovered.Success) NewIdentity = recovered.Groups[1].Value;
            }
            if (code == VarnirErrorCode.WithdrawalHeld)
            {
                var until = holdUntil ?? Errors.ParseHeldUntil(message);
                if (until != null) HoldUntil = until;
                if (holdId != null) HoldId = holdId;
            }
            if (code == VarnirErrorCode.OutcomeUnknown) CommittedUmid = committedUmid;
            if (code == VarnirErrorCode.RepeatPayment)
            {
                var prior = Errors.ParseRepeatRefusal(message);
                if (prior.HasValue)
                {
                    PriorUmid = prior.Value.PriorUmid;
                    PriorAt = prior.Value.PriorAt;
                }
            }
        }

        /// <inheritdoc />
        public override string ToString() => $"{Code}: {Message}";
    }

    /// <summary>
    /// <see cref="VarnirErrorCode.OutcomeUnknown"/>: the transaction COMMITTED
    /// (<see cref="VarnirException.CommittedUmid"/>) but its result could not be
    /// read back. When a cancelled or expired <see cref="System.Threading.CancellationToken"/>
    /// ended the read-back, the <see cref="OperationCanceledException"/> is the
    /// <see cref="Exception.InnerException"/> - wrapped, not rethrown, because a
    /// bare cancellation reads as a timeout to retry, and a retry would pay twice.
    /// </summary>
    public sealed class OutcomeUnknownException : VarnirException
    {
        /// <summary>Creates the exception for a committed transaction.</summary>
        public OutcomeUnknownException(string committedUmid, string message, Exception? innerException = null)
            : base(VarnirErrorCode.OutcomeUnknown, message, innerException: innerException, committedUmid: committedUmid)
        {
        }
    }

    /// <summary>Maps ledger rejection prose onto <see cref="VarnirErrorCode"/>.</summary>
    /// <remarks>
    /// <b>Branch order is load-bearing.</b> Several messages would match more
    /// than one rule, so the first match wins by design and the sequence below
    /// is copied from the reference deliberately. Reordering it is a behaviour
    /// change, not a tidy-up, and the shared vectors pin it.
    /// </remarks>
    public static class Errors
    {
        /// <summary>
        /// Varnir.Recovery's outgoing rejection for a tombstoned identity; captures the successor id.
        /// </summary>
        internal static readonly Regex IdentityRecoveredPattern = new Regex(
            @"identity recovered\s*-\s*new identity is ([0-9a-f]{64})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex Permission =
            new Regex(@"does not have the '.*' permission", RegexOptions.Compiled);

        private static readonly Regex Already =
            new Regex(@"already\s+(filled|settled|cancel)", RegexOptions.Compiled);

        private static readonly Regex UnknownToken =
            new Regex(@"unknown token .* network", RegexOptions.Compiled);

        /// <summary>
        /// Varnir.CryptoTransfer's repeat-guard refusal; captures the prior
        /// umid and its ISO time. Matches the TypeScript reference's
        /// <c>REPEAT_PAYMENT_PATTERN</c> exactly.
        /// </summary>
        private static readonly Regex RepeatPayment = new Regex(
            @"repeat payment: identical to (\S+) at (\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// The prior payment a REPEAT_PAYMENT refusal names, or null for any
        /// other message.
        /// </summary>
        public static (string PriorUmid, string PriorAt)? ParseRepeatRefusal(string? message)
        {
            var match = RepeatPayment.Match(message ?? string.Empty);
            return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : ((string, string)?)null;
        }

        /// <summary>
        /// The new-recipient hold's "held until" wording, as
        /// Varnir.CryptoTransfer writes it (<c>WITHDRAWAL_HELD: withdrawal held
        /// until &lt;ISO&gt;</c>).
        /// </summary>
        private static readonly Regex WithdrawalHeldUntil = new Regex(
            @"(?:withdrawal|transfer|payment)\s+held\s+until\s+(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HoldOwnerKeyWording = new Regex(
            @"(speed-?up|holdrelease|release|turn\w* (?:it )?off|disabl\w*|holdconfig)[^.]{0,60}needs? the owner key",
            RegexOptions.Compiled);

        private static readonly Regex HoldInvalidWording1 = new Regex(@"invalid (?:hold|speed-?up) code", RegexOptions.Compiled);
        private static readonly Regex HoldInvalidWording2 = new Regex(@"(?:hold|speed-?up) code (?:is )?invalid", RegexOptions.Compiled);
        private static readonly Regex HoldNotActiveWording1 = new Regex(@"hold (?:is )?not active", RegexOptions.Compiled);
        private static readonly Regex HoldNotActiveWording2 = new Regex(@"hold (?:already|was already) (?:released|cancel)", RegexOptions.Compiled);
        private static readonly Regex SpeedupLockedWording = new Regex(@"speed-?up (?:is )?locked", RegexOptions.Compiled);
        private static readonly Regex WithdrawalHeldWording = new Regex(@"withdrawal (?:is )?held", RegexOptions.Compiled);

        /// <summary>The ISO release time a <c>WITHDRAWAL_HELD</c> refusal names, or null.</summary>
        public static string? ParseHeldUntil(string? message)
        {
            var match = WithdrawalHeldUntil.Match(message ?? string.Empty);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Which hold code a (lower-cased) message names, or null. Checked before every broader bucket.</summary>
        private static VarnirErrorCode? ClassifyHoldMessage(string m, string original)
        {
            if (m.Contains("hold_owner_key_required") || HoldOwnerKeyWording.IsMatch(m))
            {
                return VarnirErrorCode.HoldOwnerKeyRequired;
            }
            if (m.Contains("hold_speedup_locked") || SpeedupLockedWording.IsMatch(m)) return VarnirErrorCode.HoldSpeedupLocked;
            if (m.Contains("hold_code_invalid") || HoldInvalidWording1.IsMatch(m) || HoldInvalidWording2.IsMatch(m))
            {
                return VarnirErrorCode.HoldCodeInvalid;
            }
            if (m.Contains("hold_not_active") || HoldNotActiveWording1.IsMatch(m) || HoldNotActiveWording2.IsMatch(m))
            {
                return VarnirErrorCode.HoldNotActive;
            }
            if (m.Contains("withdrawal_held") || WithdrawalHeldUntil.IsMatch(original) || WithdrawalHeldWording.IsMatch(m))
            {
                return VarnirErrorCode.WithdrawalHeld;
            }
            return null;
        }

        /// <summary>
        /// Map a ledger rejection string to a stable code.
        /// </summary>
        /// <remarks>
        /// Anything unrecognised becomes
        /// <see cref="VarnirErrorCode.ContractRejected"/> - the honest answer,
        /// rather than a guess that sends a caller to fix the wrong thing.
        /// </remarks>
        public static VarnirErrorCode ClassifyRejectionMessage(string? message)
        {
            var m = (message ?? string.Empty).ToLowerInvariant();

            // IdentityRecovered: an outgoing transaction named a tombstoned identity. Checked
            // first - the phrasing is specific enough that there is no ambiguity to resolve.
            if (IdentityRecoveredPattern.IsMatch(message ?? string.Empty))
            {
                return VarnirErrorCode.IdentityRecovered;
            }

            // RepeatPayment: the repeat-payment guard. Its sentence contains no
            // other bucket's phrase, so it is checked first and pinned -
            // matching the TypeScript reference's ordering.
            if (RepeatPayment.IsMatch(message ?? string.Empty))
            {
                return VarnirErrorCode.RepeatPayment;
            }

            // The new-recipient hold. Before AlreadySettled ("hold already
            // cancelled" would otherwise land in its `already cancel` match) and
            // before NotOwner (the owner-key refusal is more specific than
            // "stake permission").
            var hold = ClassifyHoldMessage(m, message ?? string.Empty);
            if (hold.HasValue) return hold.Value;

            // TreasuryGated before AlreadySettled: 'approval mismatched' would
            // otherwise read as a settled state when it is an authority problem.
            if ((m.Contains("treasury") && m.Contains("gated")) ||
                m.Contains("approval mismatched") ||
                m.Contains("cannot verify your own proposal") ||
                m.Contains("verifier key cannot raise"))
            {
                return VarnirErrorCode.TreasuryGated;
            }

            if (m.Contains("already filled") ||
                m.Contains("already fully filled") ||
                m.Contains("order already") ||
                m.Contains("approved already") ||
                // The void lifecycle: a second void, and a confirm of a voided
                // proposal. Terminal in the same way 'approved already' is.
                m.Contains("voided already") ||
                m.Contains("proposal voided") ||
                m.Contains("already signed") ||
                m.Contains("already settled") ||
                Already.IsMatch(m) ||
                // onboard is idempotent: an existing stream name is a success.
                m.Contains("stream name exists"))
            {
                return VarnirErrorCode.AlreadySettled;
            }

            // Note the contract's own "to low" typo - matched as written.
            if (m.Contains("part-balance") || m.Contains("balance to low") || m.Contains("balance too low"))
            {
                return VarnirErrorCode.InsufficientBalance;
            }

            // Policy rejections carry the code verbatim as the reject string, so
            // they are checked before the generic authority and fallback buckets.
            if (m.Contains("policy_per_tx_exceeded")) return VarnirErrorCode.PolicyPerTxExceeded;
            if (m.Contains("policy_asset_denied")) return VarnirErrorCode.PolicyAssetDenied;
            if (m.Contains("policy_recipient_denied")) return VarnirErrorCode.PolicyRecipientDenied;
            if (m.Contains("policy_period_cap_exceeded")) return VarnirErrorCode.PolicyPeriodCapExceeded;
            if (m.Contains("policy_cosign_required")) return VarnirErrorCode.PolicyCosignRequired;

            if (m.Contains("off-ledger key")) return VarnirErrorCode.NotOwner;

            if (m.Contains("scope_denied") || Permission.IsMatch(m)) return VarnirErrorCode.ScopeDenied;

            // BEFORE the NotOwner block, and that placement is the point.
            // Activeledger 4.8.0 rejects a lapsed AUTHORITY with 1235 "Signature
            // Expired", distinct from the 1220 "Signature Incorrect" it raises
            // for a key that is not yours. Bucketing them together would tell a
            // caller "that is not your key" about a key that IS theirs and
            // worked yesterday - sending them to re-provision when they need to
            // re-date.
            if (m.Contains("signature expired")) return VarnirErrorCode.Expired;

            if (m.Contains("stake permission") ||
                m.Contains("incorrect signing key") ||
                m.Contains("afx missing") ||
                m.Contains("read-only and cannot") ||
                m.Contains("no owner found") ||
                m.Contains("no contract authority") ||
                m.Contains("no authority to void") ||
                // The repeat-payment guard's override: only the stake-100
                // owner key may set repeat:true.
                m.Contains("repeat override needs the owner key"))
            {
                return VarnirErrorCode.NotOwner;
            }

            if (m.Contains("has expired") ||
                m.Contains("order expired") ||
                m.Contains("proposal expired") ||
                // scanner-web's REST refusal for an authority whose expiry is
                // present but unparseable. It is ABOUT expiry, so the generic
                // bucket would tell a caller nothing about why a key they
                // believe is live was refused.
                m.Contains("expiry could not be read"))
            {
                return VarnirErrorCode.Expired;
            }

            if (m.Contains("is not a treasury proposal") ||
                m.Contains("not a proposal") ||
                m.Contains("proposal mismatched") ||
                UnknownToken.IsMatch(m))
            {
                return VarnirErrorCode.NotFound;
            }

            if (m.Contains("is not in the token registry") ||
                m.Contains("is missing $stream") ||
                m.Contains("must be a decimal integer") ||
                m.Contains("decimal integer string") ||
                m.Contains("missing proposal to void") ||
                // The repeat-payment guard's own malformed-input checks.
                m.Contains("invalid repeat flag") ||
                m.Contains("invalid payment ref"))
            {
                return VarnirErrorCode.Validation;
            }

            return VarnirErrorCode.ContractRejected;
        }
    }
}
