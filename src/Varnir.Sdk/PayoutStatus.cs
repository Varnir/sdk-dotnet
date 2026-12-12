namespace Varnir.Sdk
{
    /// <summary>What <see cref="PayoutStatus.Of"/> reads.</summary>
    public sealed class PayoutStatusInput
    {
        /// <summary><c>pending</c>, <c>confirmed</c> or <c>failed</c>: did the ledger transaction commit?</summary>
        public string Status { get; set; } = "pending";

        /// <summary>A withdrawal's recorded outcome (<c>sent</c>, <c>failed-on-chain</c>, <c>failed-before-inclusion</c>); unknown values read as absent.</summary>
        public string? Outcome { get; set; }

        /// <summary><c>withdrawal</c> makes a bare failure read "Failed - refunded".</summary>
        public string? Kind { get; set; }

        /// <summary>The new-recipient hold state (<c>held</c>, <c>released</c>, <c>released-early</c>, <c>cancelled</c>), if any.</summary>
        public string? Hold { get; set; }

        /// <summary>Set when the network refused the payout at the gas estimate: when it is refunded, as the reader should see it.</summary>
        public string? RefundAt { get; set; }
    }

    /// <summary>How a payout reads: a tone, a label, a sentence and whether it can still change.</summary>
    public sealed class PayoutStatusView
    {
        /// <summary><c>pending</c>, <c>confirmed</c>, <c>failed</c>, <c>held</c> or <c>cancelled</c>.</summary>
        public string Tone { get; }

        /// <summary>The headline badge text.</summary>
        public string Label { get; }

        /// <summary>One plain sentence for a detail page, or null.</summary>
        public string? Detail { get; }

        /// <summary>Nothing about it will change any more (stop polling).</summary>
        public bool Final { get; }

        internal PayoutStatusView(string tone, string label, string? detail, bool final)
        {
            Tone = tone;
            Label = label;
            Detail = detail;
            Final = final;
        }
    }

    /// <summary>
    /// THE ONE place a transaction's status is turned into words. Two separate
    /// ideas, deliberately not merged: the row's <c>status</c> says whether the
    /// LEDGER transaction committed; a withdrawal's <c>outcome</c> says what
    /// happened to the L1 payout. A failed outcome is always refunded in full.
    /// </summary>
    public static class PayoutStatus
    {
        /// <summary>The label of a failed, refunded payout (with an em dash).</summary>
        public const string FailedRefundedLabel = "Failed — refunded";

        /// <summary>The label of a payout the network refused, waiting out its refund delay.</summary>
        public const string AwaitingRefundLabel = "Awaiting refund";

        private const string Refused = "The network refused this send to the recipient address (for example, a contract that does not accept coin sends)";

        /// <summary>The view for <paramref name="input"/>.</summary>
        public static PayoutStatusView Of(PayoutStatusInput input)
        {
            if (input.Hold == "held")
            {
                return new PayoutStatusView(
                    "held", "Held",
                    "The first payment to a new recipient waits 24 hours. Nothing has been sent yet.", false);
            }
            if (input.Hold == "cancelled")
            {
                return new PayoutStatusView("cancelled", "Cancelled", "Cancelled while held. Nothing was sent.", true);
            }
            if (!string.IsNullOrEmpty(input.RefundAt))
            {
                if (input.Outcome == "failed-on-chain" || input.Outcome == "failed-before-inclusion" || input.Status == "failed")
                {
                    return new PayoutStatusView(
                        "failed", FailedRefundedLabel,
                        Refused + ", so the full amount was refunded to your balance and Varnir covered any network fee. Recorded on the ledger.",
                        true);
                }
                if (input.Status == "confirmed" || input.Outcome == "sent")
                {
                    return new PayoutStatusView("confirmed", "Confirmed", null, true);
                }
                return new PayoutStatusView(
                    "held", AwaitingRefundLabel,
                    Refused + ". Varnir keeps re-checking it; if it is still refused at " + input.RefundAt + ", the full amount is refunded to your balance automatically.",
                    false);
            }
            if (input.Outcome == "failed-on-chain")
            {
                return new PayoutStatusView(
                    "failed", FailedRefundedLabel,
                    "The payout was included on chain but failed. The full amount was refunded to your balance and Varnir covered the network fee. Recorded on the ledger.",
                    true);
            }
            if (input.Outcome == "failed-before-inclusion")
            {
                return new PayoutStatusView(
                    "failed", FailedRefundedLabel,
                    "The payout never made it into a block (cancelled or expired). The full amount was refunded to your balance. Recorded on the ledger.",
                    true);
            }
            if (input.Status == "failed")
            {
                return input.Kind == "withdrawal"
                    ? new PayoutStatusView(
                        "failed", FailedRefundedLabel, "The payout failed and the full amount was refunded.", true)
                    : new PayoutStatusView("failed", "Failed", null, true);
            }
            if (input.Status == "confirmed" || input.Outcome == "sent")
            {
                return new PayoutStatusView("confirmed", "Confirmed", null, true);
            }
            return new PayoutStatusView("pending", "Pending", null, false);
        }
    }
}
