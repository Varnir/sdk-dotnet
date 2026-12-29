using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>
    /// What to do after a <see cref="WalletCheckException"/> (the strings the other SDKs spell too).
    /// </summary>
    public static class WalletCheckRetry
    {
        /// <summary>Retry with the same <c>ref</c>; never charges twice.</summary>
        public const string SameRef = "same-ref";

        /// <summary>Start again without a ref (nothing was charged).</summary>
        public const string NewQuote = "new-quote";

        /// <summary>Wait (<see cref="WalletCheckException.RetryAfterMs"/> when known), then retry.</summary>
        public const string Later = "later";

        /// <summary>Not retryable as is (fund the account, change plan, fix the request).</summary>
        public const string Never = "never";
    }

    /// <summary>
    /// The base of every wallet-check error. Its <see cref="VarnirException.Code"/> branches as
    /// usual (<c>CHECK_NOT_ENABLED</c>, <c>INSUFFICIENT_CREDITS</c>, <c>QUOTE_EXPIRED</c>,
    /// <c>HOLD_REJECTED</c>, <c>PRICE_TOO_HIGH</c>, <c>UPLOAD_REJECTED</c>, <c>RATE_LIMITED</c>,
    /// <c>CHARGE_PENDING</c>, <c>CHECK_UNAVAILABLE</c>), and the extras say what to do next.
    /// </summary>
    public class WalletCheckException : VarnirException
    {
        /// <summary>The HTTP status, when the backend answered.</summary>
        public int? Status { get; }

        /// <summary>The backend's own <c>error</c> code (e.g. <c>quote_expired</c>), or a client-side one (<c>malformed_response</c>, <c>ledger</c>, <c>network</c>).</summary>
        public string? ServerCode { get; }

        /// <summary>The idempotency key of the attempt, once a quote was issued.</summary>
        public string? Ref { get; }

        /// <summary>One of <see cref="WalletCheckRetry"/>.</summary>
        public string Retry { get; }

        /// <summary>How long to wait, when the backend said (<c>Retry-After</c>).</summary>
        public long? RetryAfterMs { get; }

        /// <summary>The backend's validation errors or spot-check reasons (an upload refusal), when given.</summary>
        public IReadOnlyList<string> Reasons { get; }

        /// <summary>
        /// Retryable here means "retry with the same ref (or after the wait)": the ref makes the
        /// resend safe. <see cref="VarnirException.IsRetryable"/>'s own rule is about calls that carry no ref.
        /// </summary>
        public override bool IsRetryable => Retry == WalletCheckRetry.SameRef || Retry == WalletCheckRetry.Later;

        internal WalletCheckException(
            VarnirErrorCode code, string message, string retry = WalletCheckRetry.Never,
            int? status = null, string? serverCode = null, string? @ref = null,
            long? retryAfterMs = null, IReadOnlyList<string>? reasons = null)
            : base(code, message)
        {
            Status = status;
            ServerCode = serverCode;
            Ref = @ref;
            Retry = retry;
            RetryAfterMs = retryAfterMs;
            Reasons = reasons ?? System.Array.Empty<string>();
        }
    }

    /// <summary>The quote is above <c>maxPrice</c>. Refused before anything was held or charged.</summary>
    public sealed class PriceTooHighException : WalletCheckException
    {
        /// <summary>The quoted price, in credits.</summary>
        public long Price { get; }

        /// <summary>The caller's limit.</summary>
        public long MaxPrice { get; }

        internal PriceTooHighException(long price, long maxPrice, string? @ref)
            : base(
                VarnirErrorCode.PriceTooHigh,
                $"This check costs {price} credits, above your maxPrice of {maxPrice}. Nothing was charged.",
                @ref: @ref)
        {
            Price = price;
            MaxPrice = maxPrice;
        }
    }

    /// <summary>
    /// The report is stored but the charge is still being taken (HTTP 202). The report is in
    /// <see cref="Result"/>. Retry with the same <see cref="WalletCheckException.Ref"/>: the backend
    /// retries the capture and answers the same result, never charging twice.
    /// </summary>
    public sealed class ChargePendingException : WalletCheckException
    {
        /// <summary>The check's id.</summary>
        public string Id { get; }

        /// <summary>The stored result.</summary>
        public WalletCheckResult Result { get; }

        internal ChargePendingException(WalletCheckResult result, int status, string? @ref)
            : base(
                VarnirErrorCode.ChargePending,
                $"The check {result.Id} is done, but the charge is still being taken. Retry with the same ref.",
                WalletCheckRetry.SameRef, status: status, @ref: @ref)
        {
            Id = result.Id;
            Result = result;
        }
    }

    /// <summary>A check cancelled through its <see cref="System.Threading.CancellationToken"/>; <see cref="Ref"/> is set once a quote was issued.</summary>
    public sealed class WalletCheckCancelledException : OperationCanceledException
    {
        /// <summary>The idempotency key, once quoted: after the hold it may be worth resuming with.</summary>
        public string? Ref { get; }

        internal WalletCheckCancelledException(string? @ref)
            : base("The check was cancelled.")
        {
            Ref = @ref;
        }
    }

    /// <summary>A price for one check, and the ref to sign into its hold.</summary>
    public sealed class WalletCheckQuote
    {
        /// <summary><c>basic</c> or <c>deep</c>.</summary>
        public string Depth { get; }

        /// <summary><c>small</c>, <c>medium</c> or <c>large</c>.</summary>
        public string Size { get; }

        /// <summary>The signer-recovery add-on (multi-key accounts).</summary>
        public bool Multisig { get; }

        /// <summary>The premium-model add-on.</summary>
        public bool Premium { get; }

        /// <summary>Always <c>check</c>.</summary>
        public string Service => "check";

        /// <summary>The Varnir.Plans price keys, in the order the hold signs them.</summary>
        public IReadOnlyList<string> PriceKeys { get; }

        /// <summary>Credits per price key.</summary>
        public IReadOnlyList<KeyValuePair<string, long>> Breakdown { get; }

        /// <summary>Credits.</summary>
        public long Price { get; }

        /// <summary>The most one check may cost (<c>check.maxCredits</c>).</summary>
        public long Cap { get; }

        /// <summary>The idempotency key; see <see cref="CheckWalletOptions.Ref"/>.</summary>
        public string Ref { get; }

        /// <summary>The latest ms the hold may be placed (the hold's signed <c>notAfter</c>).</summary>
        public long NotAfter { get; }

        /// <summary>How long a hold stays open, ms.</summary>
        public long HoldMs { get; }

        /// <summary>Whether this check would be free (no hold); null when unknown.</summary>
        public bool? FreeEligible { get; }

        /// <summary>Why it is not free: basic-only, plan, locked, used, busy or ip.</summary>
        public string? FreeReason { get; }

        /// <summary>When <c>used</c>: the first ms of next month.</summary>
        public long? FreeNextAt { get; }

        /// <summary>Shown under every score.</summary>
        public string Disclaimer { get; }

        internal WalletCheckQuote(
            string depth, string size, bool multisig, bool premium, IReadOnlyList<string> priceKeys,
            IReadOnlyList<KeyValuePair<string, long>> breakdown, long price, long cap, string @ref, long notAfter,
            long holdMs, bool? freeEligible, string? freeReason, long? freeNextAt, string disclaimer)
        {
            Depth = depth;
            Size = size;
            Multisig = multisig;
            Premium = premium;
            PriceKeys = priceKeys;
            Breakdown = breakdown;
            Price = price;
            Cap = cap;
            Ref = @ref;
            NotAfter = notAfter;
            HoldMs = holdMs;
            FreeEligible = freeEligible;
            FreeReason = freeReason;
            FreeNextAt = freeNextAt;
            Disclaimer = disclaimer;
        }
    }

    /// <summary>
    /// One wallet check's result. <see cref="Score"/> is the Safety Score, 0-100 (null when there is
    /// not enough history), worked out by the backend. <b>It is an internal indicator, not a regulated
    /// risk rating or financial advice</b>: it comes from public chain data this host read, and it can
    /// be incomplete or wrong. Show <see cref="Disclaimer"/> wherever you show the score.
    /// </summary>
    public sealed class WalletCheckResult
    {
        /// <summary>The report id (32 hex): what <c>GetWalletCheckAsync</c> / <c>ShareWalletCheckAsync</c> take.</summary>
        public string Id { get; }

        /// <summary>The report the backend wrote (score, writer sections, verification), exactly as served.</summary>
        public JsonElement Report { get; }

        /// <summary>The Safety Score, 0-100, or null.</summary>
        public int? Score { get; }

        /// <summary>established | normal | unusual | caution, or null.</summary>
        public string? Band { get; }

        /// <summary>Served from a stored result for the same address (still charged the quoted price).</summary>
        public bool Cached { get; }

        /// <summary>A stored result past the fresh window (shown with an "older result" note).</summary>
        public bool Older { get; }

        /// <summary>When the chain data behind the report was read (ms).</summary>
        public long? CheckedAt { get; }

        /// <summary>The report's depth (a Deep result may answer a Basic request).</summary>
        public string Depth { get; }

        /// <summary>The depth that was asked for.</summary>
        public string RequestedDepth { get; }

        /// <summary>Credits charged (0 when free).</summary>
        public long Price { get; }

        /// <summary>Whether a charge was taken.</summary>
        public bool Charged { get; }

        /// <summary>Whether the check was free.</summary>
        public bool Free { get; }

        /// <summary>Whether the charge is still being taken.</summary>
        public bool ChargePending { get; }

        /// <summary>The spot checks against the chain all passed (current balance, newest transfer and permissions only).</summary>
        public bool Verified { get; }

        /// <summary>The backend's wording of what <see cref="Verified"/> covers, when sent.</summary>
        public string? VerificationNote { get; }

        /// <summary>Always null on a fresh result; use <c>ShareWalletCheckAsync</c> for a link.</summary>
        public object? Share => null;

        /// <summary>Shown with the score.</summary>
        public string Disclaimer { get; }

        /// <summary>The ref this check ran under (its idempotency key). Null on <c>GetWalletCheckAsync</c>.</summary>
        public string? Ref { get; }

        /// <summary><c>GetWalletCheckAsync</c> only: whether a share link is on.</summary>
        public bool? Shared { get; }

        internal WalletCheckResult(
            string id, JsonElement report, int? score, string? band, bool cached, bool older, long? checkedAt,
            string depth, string requestedDepth, long price, bool charged, bool free, bool chargePending,
            bool verified, string? verificationNote, string disclaimer, string? @ref, bool? shared)
        {
            Id = id;
            Report = report;
            Score = score;
            Band = band;
            Cached = cached;
            Older = older;
            CheckedAt = checkedAt;
            Depth = depth;
            RequestedDepth = requestedDepth;
            Price = price;
            Charged = charged;
            Free = free;
            ChargePending = chargePending;
            Verified = verified;
            VerificationNote = verificationNote;
            Disclaimer = disclaimer;
            Ref = @ref;
            Shared = shared;
        }
    }

    /// <summary>One line of "my checks" (no report body).</summary>
    public sealed class WalletCheckSummary
    {
        /// <summary>The report id.</summary>
        public string Id { get; }

        /// <summary><c>tron</c> or <c>tron-nile</c>.</summary>
        public string Chain { get; }

        /// <summary>The checked address.</summary>
        public string Address { get; }

        /// <summary>The report's depth.</summary>
        public string Depth { get; }

        /// <summary>The depth that was asked for.</summary>
        public string RequestedDepth { get; }

        /// <summary>The Safety Score, or null.</summary>
        public int? Score { get; }

        /// <summary>The band, or null.</summary>
        public string? Band { get; }

        /// <summary>Credits charged.</summary>
        public long Credits { get; }

        /// <summary>Whether the check was free.</summary>
        public bool Free { get; }

        /// <summary>Whether it was served from a stored result.</summary>
        public bool Cached { get; }

        /// <summary>Whether a share link is on.</summary>
        public bool Shared { get; }

        /// <summary><c>charged</c>, <c>free</c> or <c>charge_pending</c>.</summary>
        public string Status { get; }

        /// <summary>When the chain data was read (ms).</summary>
        public long? CheckedAt { get; }

        /// <summary>When the check was created (ms).</summary>
        public long CreatedAt { get; }

        internal WalletCheckSummary(
            string id, string chain, string address, string depth, string requestedDepth, int? score, string? band,
            long credits, bool free, bool cached, bool shared, string status, long? checkedAt, long createdAt)
        {
            Id = id;
            Chain = chain;
            Address = address;
            Depth = depth;
            RequestedDepth = requestedDepth;
            Score = score;
            Band = band;
            Credits = credits;
            Free = free;
            Cached = cached;
            Shared = shared;
            Status = status;
            CheckedAt = checkedAt;
            CreatedAt = createdAt;
        }
    }

    /// <summary>A page of "my checks", newest first.</summary>
    public sealed class WalletCheckPage
    {
        /// <summary>The checks.</summary>
        public IReadOnlyList<WalletCheckSummary> Items { get; }

        /// <summary>Pass to <c>ListWalletChecksAsync(cursor:)</c> for the next page; null on the last.</summary>
        public string? NextCursor { get; }

        internal WalletCheckPage(IReadOnlyList<WalletCheckSummary> items, string? nextCursor)
        {
            Items = items;
            NextCursor = nextCursor;
        }
    }

    /// <summary>A report's share link.</summary>
    public sealed class WalletCheckShare
    {
        /// <summary>The report id.</summary>
        public string Id { get; }

        /// <summary>Shown once: only its hash is stored. A new share replaces the old link.</summary>
        public string Token { get; }

        /// <summary>The public link.</summary>
        public string Url { get; }

        /// <summary>When it was shared (ms).</summary>
        public long SharedAt { get; }

        internal WalletCheckShare(string id, string token, string url, long sharedAt)
        {
            Id = id;
            Token = token;
            Url = url;
            SharedAt = sharedAt;
        }
    }

    /// <summary>The size/option parts of a quote request.</summary>
    public sealed class QuoteWalletCheckOptions
    {
        /// <summary><c>basic</c> (default) or <c>deep</c>.</summary>
        public string Depth { get; set; } = "basic";

        /// <summary>Deep only; <c>small</c> (default), <c>medium</c> or <c>large</c>.</summary>
        public string Size { get; set; } = "small";

        /// <summary>Deep only: the signer-recovery add-on (multi-key accounts).</summary>
        public bool Multisig { get; set; }

        /// <summary>Deep only: the premium-model add-on.</summary>
        public bool Premium { get; set; }
    }

    /// <summary>Progress of a <see cref="VarnirClient.CheckWalletAsync"/> call.</summary>
    public sealed class CheckWalletProgress
    {
        /// <summary><c>quote</c>, <c>read</c>, <c>hold</c> or <c>check</c>.</summary>
        public string Stage { get; }

        /// <summary>The ref, from <c>hold</c> on.</summary>
        public string? Ref { get; }

        /// <summary>The credits being held (stage <c>hold</c>).</summary>
        public long? Credits { get; }

        /// <summary>The read phase (stage <c>read</c>): account, transfers, before-window, txs, counterparties.</summary>
        public string? Phase { get; }

        /// <summary>Requests made so far (stage <c>read</c>).</summary>
        public int? Requests { get; }

        /// <summary>The page being read (stage <c>read</c>).</summary>
        public int? Page { get; }

        internal CheckWalletProgress(string stage, string? @ref = null, long? credits = null, string? phase = null, int? requests = null, int? page = null)
        {
            Stage = stage;
            Ref = @ref;
            Credits = credits;
            Phase = phase;
            Requests = requests;
            Page = page;
        }
    }

    /// <summary>What <see cref="VarnirClient.CheckWalletAsync"/> checks and how.</summary>
    public sealed class CheckWalletOptions
    {
        /// <summary>The TRON address to check (base58check, <c>T...</c>). Validated before anything is sent.</summary>
        public string Address { get; set; } = string.Empty;

        /// <summary><c>tron</c> (default) or <c>tron-nile</c> (Tron's testnet, drills).</summary>
        public string? Chain { get; set; }

        /// <summary><c>basic</c> (default; 30 days) or <c>deep</c> (90 days; needs a paid plan).</summary>
        public string? Depth { get; set; }

        /// <summary>Deep dive only: write the report with the premium model (an add-on price).</summary>
        public bool? Premium { get; set; }

        /// <summary>Skip any stored result and write a new report.</summary>
        public bool? Refresh { get; set; }

        /// <summary>
        /// The most credits this check may cost. Refused with <see cref="PriceTooHighException"/> before the
        /// chain is read (and again before the hold, after a Deep dive's re-quote), so nothing is held or
        /// charged. Null for no limit.
        /// </summary>
        public long? MaxPrice { get; set; }

        /// <summary>
        /// The idempotency key: the <c>Ref</c> of an earlier attempt (every error after the quote carries it).
        /// Retrying with it never charges twice. Null for a new check.
        /// </summary>
        public string? Ref { get; set; }

        /// <summary>Called as the check moves through its stages.</summary>
        public Action<CheckWalletProgress>? OnProgress { get; set; }

        /// <summary>The GET used for TronGrid reads (default: this client's HTTP stack).</summary>
        public WalletCheckFetch? Fetch { get; set; }

        /// <summary>Pacing and page caps for the chain read; the defaults suit TronGrid's keyless limit.</summary>
        public WalletCheckFetchOptions? FetchOptions { get; set; }
    }

    /// <summary>
    /// Wallet check ("Check this wallet"): strict parsing of every answer, the typed refusals, and
    /// the ref format. The score is never computed here. The backend computes it; the SDK checks only
    /// that the answer agrees with itself and carries it.
    /// </summary>
    /// <remarks>
    /// Spec: the check-wallet design. The wire contract is
    /// documented in https://docs.varnir.site/sdk/wallet-check.
    /// </remarks>
    internal static class WalletChecks
    {
        internal const string Disclaimer =
            "The Safety Score is an internal indicator, not a regulated risk rating or financial advice. " +
            "It is worked out automatically from public blockchain data that your device read, and it can be " +
            "incomplete or wrong. Check for yourself before you send money.";

        private static readonly Regex Hex32 = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex Hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex Ref = new Regex(
            @"^c1\.([bd])([sml])([01])([01])\.([0-9a-z]{1,11})\.([A-Za-z0-9_-]{22})\.([A-Za-z0-9_-]{22})$",
            RegexOptions.CultureInvariant);
        internal static readonly Regex Cursor = new Regex(@"^[0-9]{1,16}\.[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex PriceKey = new Regex(@"^check\.[a-z0-9.]{1,40}$", RegexOptions.CultureInvariant);
        private static readonly Regex Band = new Regex(@"^[a-z][a-z-]{0,31}$", RegexOptions.CultureInvariant);
        private static readonly Regex ShareToken = new Regex(@"^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant);

        internal static readonly string[] Chains = { "tron", "tron-nile" };
        internal static readonly string[] Depths = { "basic", "deep" };
        internal static readonly string[] Sizes = { "small", "medium", "large" };

        internal static bool IsHex32(string value) => Hex32.IsMatch(value);

        internal static bool PlansConfigured(string? plans, string? plansConfig) =>
            plans != null && Hex64.IsMatch(plans) && plansConfig != null && Hex64.IsMatch(plansConfig);

        // ---- errors -----------------------------------------------------------------------

        private static WalletCheckException Unavailable(string message, string retry = WalletCheckRetry.SameRef,
            int? status = null, string? serverCode = null, string? @ref = null) =>
            new WalletCheckException(VarnirErrorCode.CheckUnavailable, message, retry, status, serverCode, @ref);

        internal static WalletCheckException Malformed(string what, string? @ref = null) =>
            Unavailable($"The server answered {what} in an unexpected shape.", serverCode: "malformed_response", @ref: @ref);

        /// <summary>The typed error for a backend refusal.</summary>
        internal static Exception Failure(int status, JsonElement body, string? @ref = null, long? retryAfterMs = null)
        {
            var obj = body.ValueKind == JsonValueKind.Object;
            var code = obj && body.TryGetProperty("error", out var codeValue) && codeValue.ValueKind == JsonValueKind.String
                ? codeValue.GetString()!
                : "unknown";
            var message = obj && body.TryGetProperty("message", out var messageValue) && messageValue.ValueKind == JsonValueKind.String
                ? messageValue.GetString()!
                : obj && body.TryGetProperty("error", out var errorValue) && errorValue.ValueKind == JsonValueKind.String
                    ? errorValue.GetString()!
                    : $"The check service answered HTTP {status}.";

            WalletCheckException Make(VarnirErrorCode c, string retry, IReadOnlyList<string>? reasons = null, long? after = null) =>
                new WalletCheckException(c, message, retry, status, code, @ref, after, reasons);

            if (status == 429)
            {
                return Make(VarnirErrorCode.RateLimited, @ref != null ? WalletCheckRetry.SameRef : WalletCheckRetry.Later, null, retryAfterMs);
            }
            switch (code)
            {
                case "paused":
                    return Make(VarnirErrorCode.CheckNotEnabled, WalletCheckRetry.Later);
                case "not_enabled":
                case "not_allowed":
                case "plan_not_allowed":
                    return Make(VarnirErrorCode.CheckNotEnabled, WalletCheckRetry.Never);
                case "busy":
                    return Make(VarnirErrorCode.CheckUnavailable, WalletCheckRetry.Later);
                case "quote_expired":
                case "hold_expired":
                case "hold_settled":
                case "ref_used":
                case "bad_ref":
                    return Make(VarnirErrorCode.QuoteExpired, WalletCheckRetry.NewQuote);
                case "hold_missing":
                    return Make(VarnirErrorCode.HoldRejected, WalletCheckRetry.SameRef);
                case "hold_mismatch":
                case "payment_failed":
                    return Make(VarnirErrorCode.HoldRejected, WalletCheckRetry.NewQuote);
                case "invalid_upload":
                case "data_mismatch":
                case "too_large":
                {
                    JsonElement list = default;
                    if (obj && body.TryGetProperty("reasons", out var reasons) && reasons.ValueKind == JsonValueKind.Array) list = reasons;
                    else if (obj && body.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array) list = errors;
                    var strings = list.ValueKind == JsonValueKind.Array
                        ? list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!).Take(10).ToList()
                        : new List<string>();
                    return Make(VarnirErrorCode.UploadRejected, WalletCheckRetry.NewQuote, strings);
                }
                case "in_progress":
                    return Make(VarnirErrorCode.CheckUnavailable, WalletCheckRetry.SameRef);
            }
            if (status == 400 || code == "bad_price") return new VarnirException(VarnirErrorCode.Validation, message);
            if (status == 401) return new VarnirException(VarnirErrorCode.NotOwner, message);
            if (status == 404) return new VarnirException(VarnirErrorCode.NotFound, message);
            if (status == 409 && code == "not_shareable") return new VarnirException(VarnirErrorCode.Validation, message);
            return Make(VarnirErrorCode.CheckUnavailable, WalletCheckRetry.SameRef);
        }

        /// <summary>The typed error for a Varnir.Plans holdService refusal (or a ledger outage).</summary>
        internal static Exception HoldFailure(Exception error, string @ref)
        {
            if (!(error is VarnirException e)) return error;
            if (e.Code == VarnirErrorCode.NodeUnreachable)
            {
                // The hold may or may not have landed; the same ref is a no-op if it did.
                return Unavailable(e.Message, WalletCheckRetry.SameRef, serverCode: "ledger", @ref: @ref);
            }
            var m = e.Message.ToLowerInvariant();
            WalletCheckException Make(VarnirErrorCode c, string retry) =>
                new WalletCheckException(c, e.Message, retry, serverCode: "ledger", @ref: @ref);

            if (m.Contains("not enough credits")) return Make(VarnirErrorCode.InsufficientCredits, WalletCheckRetry.Never);
            if (m.Contains("is switched off") || m.Contains("is not open to the")) return Make(VarnirErrorCode.CheckNotEnabled, WalletCheckRetry.Never);
            if (m.Contains("hold request expired") || m.Contains("too far ahead") || m.Contains("do not match the current price"))
            {
                return Make(VarnirErrorCode.QuoteExpired, WalletCheckRetry.NewQuote);
            }
            if (m.Contains("holds may be open at once")) return Make(VarnirErrorCode.RateLimited, WalletCheckRetry.Later);
            return Make(VarnirErrorCode.HoldRejected, WalletCheckRetry.NewQuote);
        }

        // ---- strict parsing ---------------------------------------------------------------

        private static bool IsObj(JsonElement v) => v.ValueKind == JsonValueKind.Object;

        private static bool Get(JsonElement obj, string name, out JsonElement value)
        {
            value = default;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value);
        }

        /// <summary>JavaScript <c>Number.isSafeInteger</c> for a JSON number.</summary>
        private static bool IsSafeInteger(JsonElement v, out long value)
        {
            value = 0;
            if (v.ValueKind != JsonValueKind.Number) return false;
            var d = v.GetDouble();
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Floor(d) != d || Math.Abs(d) > 9007199254740991d) return false;
            value = (long)d;
            return true;
        }

        private static bool IsCount(JsonElement v, out long value) => IsSafeInteger(v, out value) && value >= 0;

        private static bool IsMs(JsonElement v, out long value) => IsCount(v, out value) && value > 0;

        private static bool IsStr(JsonElement v, int max = 2000) =>
            v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= max;

        private static bool IsBool(JsonElement v) => v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False;

        private static bool IsScore(JsonElement v, out int value)
        {
            value = 0;
            if (!IsSafeInteger(v, out var n) || n < 0 || n > 100) return false;
            value = (int)n;
            return true;
        }

        private static bool IsBand(JsonElement v) => v.ValueKind == JsonValueKind.String && Band.IsMatch(v.GetString()!);

        private static bool IsDepth(JsonElement v) => v.ValueKind == JsonValueKind.String && Depths.Contains(v.GetString()!);

        private static bool IsChain(JsonElement v) => v.ValueKind == JsonValueKind.String && Chains.Contains(v.GetString()!);

        private static bool IsNull(JsonElement v) => v.ValueKind == JsonValueKind.Null;

        /// <summary>A required property that may be null; "absent" fails (JavaScript <c>undefined</c> is neither null nor valid).</summary>
        private static bool NullableOk(JsonElement obj, string name, Func<JsonElement, bool> test)
        {
            return Get(obj, name, out var v) && (IsNull(v) || test(v));
        }

        private static string? StringOrNull(JsonElement obj, string name) =>
            Get(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static long ParseBase36(string text)
        {
            long value = 0;
            foreach (var c in text)
            {
                var digit = c >= '0' && c <= '9' ? c - '0' : c - 'a' + 10;
                value = value * 36 + digit;
            }
            return value;
        }

        /// <summary>What a backend-issued ref prices, read from its public part (<c>c1.&lt;code&gt;.&lt;notAfter base36&gt;.&lt;nonce&gt;.&lt;mac&gt;</c>), or null.</summary>
        internal static (string Depth, string Size, bool Multisig, bool Premium, long NotAfter)? ParseRef(string? text)
        {
            if (text is null) return null;
            var m = Ref.Match(text);
            if (!m.Success) return null;
            var notAfter = ParseBase36(m.Groups[5].Value);
            if (notAfter > 9007199254740991L) return null;
            var size = m.Groups[2].Value == "s" ? "small" : m.Groups[2].Value == "m" ? "medium" : "large";
            return (m.Groups[1].Value == "b" ? "basic" : "deep", size, m.Groups[3].Value == "1", m.Groups[4].Value == "1", notAfter);
        }

        internal static WalletCheckQuote ParseQuote(JsonElement b, QuoteWalletCheckOptions asked)
        {
            if (!IsObj(b)) throw Malformed("the quote");

            bool Eq(string name, string expected) => Get(b, name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == expected;
            bool EqBool(string name, bool expected) => Get(b, name, out var v) && (expected ? v.ValueKind == JsonValueKind.True : v.ValueKind == JsonValueKind.False);

            var keys = new List<string>();
            var breakdown = new List<KeyValuePair<string, long>>();
            long price = 0, cap = 0, notAfter = 0, holdMs = 0;
            JsonElement priceKeys = default, disclaimer = default;
            var ok =
                Eq("depth", asked.Depth) && Eq("size", asked.Size) &&
                EqBool("multisig", asked.Multisig) && EqBool("premium", asked.Premium) &&
                Eq("service", "check") &&
                Get(b, "priceKeys", out priceKeys) && priceKeys.ValueKind == JsonValueKind.Array &&
                priceKeys.GetArrayLength() >= 1 && priceKeys.GetArrayLength() <= 8 &&
                priceKeys.EnumerateArray().All(k => k.ValueKind == JsonValueKind.String && PriceKey.IsMatch(k.GetString()!));
            if (ok)
            {
                keys = priceKeys.EnumerateArray().Select(k => k.GetString()!).ToList();
                ok = Get(b, "breakdown", out var rows) && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == keys.Count;
                if (ok)
                {
                    var i = 0;
                    foreach (var row in rows.EnumerateArray())
                    {
                        if (!IsObj(row) || StringOrNull(row, "key") != keys[i] ||
                            !Get(row, "credits", out var credits) || !IsCount(credits, out var creditsValue))
                        {
                            ok = false;
                            break;
                        }
                        breakdown.Add(new KeyValuePair<string, long>(keys[i], creditsValue));
                        i++;
                    }
                }
            }
            ok = ok &&
                 Get(b, "price", out var priceValue) && IsCount(priceValue, out price) && price >= 1 &&
                 breakdown.Sum(x => x.Value) == price &&
                 Get(b, "cap", out var capValue) && IsCount(capValue, out cap) && price <= cap &&
                 Get(b, "ref", out var refValue) && refValue.ValueKind == JsonValueKind.String && Ref.IsMatch(refValue.GetString()!) &&
                 Get(b, "notAfter", out var notAfterValue) && IsMs(notAfterValue, out notAfter) &&
                 Get(b, "holdMs", out var holdValue) && IsMs(holdValue, out holdMs) &&
                 NullableOk(b, "freeEligible", IsBool) &&
                 NullableOk(b, "freeReason", v => IsStr(v, 32)) &&
                 NullableOk(b, "freeNextAt", v => IsMs(v, out _)) &&
                 Get(b, "disclaimer", out disclaimer) && IsStr(disclaimer) && disclaimer.GetString()!.Length > 0;
            if (!ok) throw Malformed("the quote");

            var refText = b.GetProperty("ref").GetString()!;
            var parsed = ParseRef(refText);
            // The ref must price what the quote says it prices.
            if (parsed is null || parsed.Value.Depth != asked.Depth || parsed.Value.Size != asked.Size ||
                parsed.Value.Multisig != asked.Multisig || parsed.Value.Premium != asked.Premium)
            {
                throw Malformed("the quote");
            }
            if (asked.Depth == "basic" && !(keys.Count == 1 && keys[0] == "check.basic")) throw Malformed("the quote");
            if (asked.Depth == "deep" && keys[0] != "check.deep." + asked.Size[0]) throw Malformed("the quote");

            bool? freeEligible = b.GetProperty("freeEligible").ValueKind == JsonValueKind.Null ? (bool?)null : b.GetProperty("freeEligible").GetBoolean();
            long? freeNextAt = b.GetProperty("freeNextAt").ValueKind == JsonValueKind.Null ? (long?)null : (long)b.GetProperty("freeNextAt").GetDouble();
            return new WalletCheckQuote(
                asked.Depth, asked.Size, asked.Multisig, asked.Premium, keys, breakdown, price, cap, refText, notAfter, holdMs,
                freeEligible, StringOrNull(b, "freeReason"), freeNextAt, disclaimer.GetString()!);
        }

        private static bool IsSignals(JsonElement v) => v.ValueKind == JsonValueKind.Array;

        private static bool IsReport(JsonElement r)
        {
            if (!IsObj(r)) return false;
            return Get(r, "v", out var v) && v.ValueKind == JsonValueKind.Number && v.GetDouble() == 1 &&
                   Get(r, "chain", out var chain) && IsChain(chain) &&
                   Get(r, "address", out var address) && address.ValueKind == JsonValueKind.String && WalletCheckFetcher.IsTronAddress(address.GetString()) &&
                   Get(r, "depth", out var depth) && IsDepth(depth) &&
                   Get(r, "generatedAt", out var generatedAt) && IsMs(generatedAt, out _) &&
                   Get(r, "engineVersion", out var engine) && IsCount(engine, out _) &&
                   Get(r, "score", out var s) && IsObj(s) &&
                   NullableOk(s, "value", x => IsScore(x, out _)) &&
                   Get(s, "band", out var band) && (IsNull(band) || (IsObj(band) && Get(band, "id", out var bandId) && IsBand(bandId))) &&
                   Get(s, "signals", out var signals) && IsSignals(signals) &&
                   Get(s, "top3", out var top3) && IsSignals(top3) &&
                   Get(r, "writer", out var w) && IsObj(w) &&
                   Get(w, "walletType", out var walletType) && IsObj(walletType) &&
                   Get(w, "headline", out var headline) && IsStr(headline, 400) &&
                   Get(w, "facts", out var facts) && facts.ValueKind == JsonValueKind.Array &&
                   Get(w, "patterns", out var patterns) && patterns.ValueKind == JsonValueKind.Array &&
                   Get(w, "changes", out var changes) && changes.ValueKind == JsonValueKind.Array &&
                   Get(w, "caveats", out var caveats) && caveats.ValueKind == JsonValueKind.Array &&
                   Get(r, "verification", out var verification) && IsObj(verification) &&
                   Get(verification, "spotChecks", out var spot) && IsCount(spot, out _) &&
                   Get(verification, "passed", out var passed) && IsCount(passed, out _) &&
                   Get(verification, "verified", out var verified) && IsBool(verified) &&
                   Get(r, "disclaimer", out var disclaimer) && IsStr(disclaimer) && disclaimer.GetString()!.Length > 0;
        }

        /// <summary>
        /// Parses a check answer (<c>POST /api/check</c>, <c>GET /api/check/report/:id</c>).
        /// <paramref name="address"/> pins which address the report must be about.
        /// </summary>
        internal static WalletCheckResult ParseResult(JsonElement b, string? address = null, string? @ref = null, bool owner = false)
        {
            Exception Bad() => Malformed("the check", @ref);
            if (!IsObj(b)) throw Bad();

            long checkedAtValue = 0, priceValue = 0;
            int scoreValue = 0;
            var ok =
                Get(b, "id", out var id) && id.ValueKind == JsonValueKind.String && Hex32.IsMatch(id.GetString()!) &&
                Get(b, "report", out var report) && IsReport(report) &&
                NullableOk(b, "score", x => IsScore(x, out scoreValue)) &&
                NullableOk(b, "band", IsBand) &&
                Get(b, "cached", out var cached) && IsBool(cached) &&
                Get(b, "older", out var older) && IsBool(older) &&
                NullableOk(b, "checkedAt", x => IsMs(x, out checkedAtValue)) &&
                Get(b, "depth", out var depth) && IsDepth(depth) &&
                Get(b, "requestedDepth", out var requestedDepth) && IsDepth(requestedDepth) &&
                Get(b, "price", out var price) && IsCount(price, out priceValue) &&
                Get(b, "charged", out var charged) && IsBool(charged) &&
                Get(b, "free", out var free) && IsBool(free) &&
                Get(b, "chargePending", out var chargePending) && IsBool(chargePending) &&
                Get(b, "verified", out var verified) && IsBool(verified) &&
                (!b.TryGetProperty("verificationNote", out var note) || note.ValueKind != JsonValueKind.Undefined && IsStr(note, 400)) &&
                Get(b, "share", out var share) && IsNull(share) &&
                Get(b, "disclaimer", out var disclaimer) && IsStr(disclaimer) && disclaimer.GetString()!.Length > 0 &&
                (!owner || (Get(b, "shared", out var shared) && IsBool(shared)));
            if (!ok) throw Bad();

            // Every property below was proven present and well-typed by the check above.
            bool Flag(string name) => b.GetProperty(name).ValueKind == JsonValueKind.True;
            var reportElement = b.GetProperty("report");

            // The answer must agree with itself: the score and band the backend put in the
            // report are the ones it serves, and the report is about this address.
            var rs = reportElement.GetProperty("score");
            var reportValue = rs.GetProperty("value");
            var served = b.GetProperty("score");
            var scoresAgree = (IsNull(reportValue) && IsNull(served)) ||
                              (!IsNull(reportValue) && !IsNull(served) && reportValue.GetDouble() == served.GetDouble());
            var reportBand = rs.GetProperty("band");
            var servedBand = b.GetProperty("band");
            var bandsAgree = IsNull(reportBand)
                ? IsNull(servedBand)
                : !IsNull(servedBand) && reportBand.GetProperty("id").GetString() == servedBand.GetString();
            var depthText = b.GetProperty("depth").GetString()!;
            if (!scoresAgree || !bandsAgree || reportElement.GetProperty("depth").GetString() != depthText) throw Bad();
            if (address != null && reportElement.GetProperty("address").GetString() != address) throw Bad();
            if ((Flag("free") && priceValue != 0) || (Flag("charged") && Flag("free")))
            {
                throw Bad();
            }

            return new WalletCheckResult(
                b.GetProperty("id").GetString()!, reportElement.Clone(),
                IsNull(served) ? (int?)null : scoreValue,
                IsNull(servedBand) ? null : servedBand.GetString(),
                Flag("cached"), Flag("older"),
                IsNull(b.GetProperty("checkedAt")) ? (long?)null : checkedAtValue,
                depthText, b.GetProperty("requestedDepth").GetString()!, priceValue,
                Flag("charged"), Flag("free"), Flag("chargePending"), Flag("verified"),
                b.TryGetProperty("verificationNote", out var noteValue) && noteValue.ValueKind == JsonValueKind.String ? noteValue.GetString() : null,
                b.GetProperty("disclaimer").GetString()!, @ref,
                owner ? Flag("shared") : (bool?)null);
        }

        internal static WalletCheckPage ParsePage(JsonElement body, long limit)
        {
            if (!IsObj(body) || !Get(body, "items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > limit)
            {
                throw Malformed("the list");
            }
            if (!NullableOk(body, "nextCursor", v => v.ValueKind == JsonValueKind.String && Cursor.IsMatch(v.GetString()!)))
            {
                throw Malformed("the list");
            }

            var summaries = new List<WalletCheckSummary>();
            foreach (var it in items.EnumerateArray())
            {
                long creditsValue = 0, createdAtValue = 0, checkedAtValue = 0;
                int scoreValue = 0;
                var ok =
                    IsObj(it) &&
                    Get(it, "id", out var id) && id.ValueKind == JsonValueKind.String && Hex32.IsMatch(id.GetString()!) &&
                    Get(it, "chain", out var chain) && IsChain(chain) &&
                    Get(it, "address", out var address) && address.ValueKind == JsonValueKind.String && WalletCheckFetcher.IsTronAddress(address.GetString()) &&
                    Get(it, "depth", out var depth) && IsDepth(depth) &&
                    Get(it, "requestedDepth", out var requestedDepth) && IsDepth(requestedDepth) &&
                    NullableOk(it, "score", x => IsScore(x, out scoreValue)) &&
                    NullableOk(it, "band", IsBand) &&
                    Get(it, "credits", out var credits) && IsCount(credits, out creditsValue) &&
                    Get(it, "free", out var free) && IsBool(free) &&
                    Get(it, "cached", out var cached) && IsBool(cached) &&
                    Get(it, "shared", out var shared) && IsBool(shared) &&
                    Get(it, "status", out var status) && status.ValueKind == JsonValueKind.String &&
                    (status.GetString() == "charged" || status.GetString() == "free" || status.GetString() == "charge_pending") &&
                    NullableOk(it, "checkedAt", x => IsMs(x, out checkedAtValue)) &&
                    Get(it, "createdAt", out var createdAt) && IsMs(createdAt, out createdAtValue);
                if (!ok) throw Malformed("the list");

                string Text(string name) => it.GetProperty(name).GetString()!;
                bool Flag(string name) => it.GetProperty(name).ValueKind == JsonValueKind.True;
                summaries.Add(new WalletCheckSummary(
                    Text("id"), Text("chain"), Text("address"), Text("depth"), Text("requestedDepth"),
                    IsNull(it.GetProperty("score")) ? (int?)null : scoreValue,
                    IsNull(it.GetProperty("band")) ? null : it.GetProperty("band").GetString(),
                    creditsValue, Flag("free"), Flag("cached"), Flag("shared"), Text("status"),
                    IsNull(it.GetProperty("checkedAt")) ? (long?)null : checkedAtValue, createdAtValue));
            }
            return new WalletCheckPage(summaries, IsNull(body.GetProperty("nextCursor")) ? null : body.GetProperty("nextCursor").GetString());
        }

        internal static WalletCheckShare ParseShare(JsonElement body, string id)
        {
            long sharedAt = 0;
            var ok =
                IsObj(body) &&
                StringOrNull(body, "id") == id &&
                Get(body, "token", out var token) && token.ValueKind == JsonValueKind.String && ShareToken.IsMatch(token.GetString()!) &&
                Get(body, "url", out var url) && IsStr(url, 512) && Regex.IsMatch(url.GetString()!, "^https?://") &&
                Get(body, "sharedAt", out var sharedAtValue) && IsMs(sharedAtValue, out sharedAt);
            if (!ok) throw Malformed("the share link");
            return new WalletCheckShare(id, body.GetProperty("token").GetString()!, body.GetProperty("url").GetString()!, sharedAt);
        }

        // ---- sizes ------------------------------------------------------------------------

        /// <summary>A Deep dive's price size for the transfers the read found: up to 1,000 small, 5,000 medium, else large.</summary>
        internal static string SizeFor(int transfers) => transfers <= 1000 ? "small" : transfers <= 5000 ? "medium" : "large";

        internal static string FormatQuery(IEnumerable<KeyValuePair<string, string>> pairs) =>
            string.Join("&", pairs.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    }
}
