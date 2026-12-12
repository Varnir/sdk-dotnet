using System.Collections.Generic;

namespace Varnir.Sdk
{
    /// <summary>What a key attached to an identity is allowed to do.</summary>
    public enum KeyRole
    {
        /// <summary>REST-only. The money contracts refuse it any fund movement.</summary>
        OffLedger,

        /// <summary>Can raise a transfer, cannot confirm one.</summary>
        Proposer,

        /// <summary>Can confirm a proposal but not raise one.</summary>
        Verifier,

        /// <summary>Can both raise and confirm.</summary>
        Dual,

        /// <summary>Can read, and nothing else.</summary>
        ReadOnly,

        /// <summary>The stake-100 onboarding key. Never passed to <c>AddKey</c>.</summary>
        Owner,
    }

    /// <summary>
    /// One asset's spend rule, keyed in <see cref="SpendPolicy.Rules"/> by
    /// <c>"&lt;network&gt;:&lt;token&gt;"</c>. Raw on-chain-unit strings.
    /// </summary>
    public sealed class AssetRule
    {
        /// <summary>Raw units; null = no per-transaction ceiling.</summary>
        public string? PerTxMax { get; set; }

        /// <summary>Raw units spendable per rolling window; null = no cap.</summary>
        public string? PeriodCap { get; set; }

        /// <summary>Rolling window length in ms. REQUIRED when <see cref="PeriodCap"/> is set.</summary>
        public long? WindowMs { get; set; }

        /// <summary>
        /// Raw units; spends over this route to co-sign. <c>"-1"</c> = never require.
        /// </summary>
        /// <remarks>
        /// <b>THIS is where a co-sign threshold belongs</b>, not on the policy
        /// as a whole. Amounts are raw units, so a threshold only means
        /// anything next to the asset whose decimals it is denominated in:
        /// <c>"1000000"</c> is 1 TRX (6dp) AND 0.000000000001 ETH (18dp) at the
        /// same time. A single global threshold compares one integer against
        /// every asset, so it can only ever be right for one of them.
        /// </remarks>
        public string? CoSignOver { get; set; }

        /// <summary>Allowed destinations. Null or empty = unrestricted.</summary>
        public IReadOnlyList<string>? Recipients { get; set; }
    }

    /// <summary>An on-ledger spend policy, enforced by the money contracts.</summary>
    public sealed class SpendPolicy
    {
        /// <summary>
        /// DEPRECATED, scale-ambiguous: prefer <see cref="AssetRule.CoSignOver"/>. Raw units; spends over
        /// this route to co-sign (<c>"-1"</c> = never require). Retained because policies written before
        /// per-asset thresholds carry it, and Varnir.CryptoTransfer still falls back to it when the
        /// matched asset rule has none of its own. Only unambiguous for a policy governing one asset.
        /// </summary>
        public string? CoSignOver { get; set; }

        /// <summary>Per-asset rules, keyed <c>"&lt;network&gt;:&lt;token&gt;"</c>.</summary>
        public Dictionary<string, AssetRule> Rules { get; set; } = new Dictionary<string, AssetRule>();

        /// <summary>Recipient allowlist (identity or address). Null or empty = no restriction.</summary>
        public IReadOnlyList<string>? Recipients { get; set; }

        /// <summary>True = only assets present in <see cref="Rules"/> may be moved (the rules double as the allowlist).</summary>
        public bool? AssetsAllowlisted { get; set; }
    }

    /// <summary>Everything needed to attach an authority to an identity.</summary>
    public sealed class AddKeyOptions
    {
        /// <summary>The new key's public half. Compressed secp256k1 hex, or a tagged post-quantum key.</summary>
        public string PublicKey { get; set; } = string.Empty;

        /// <summary>What the key may do.</summary>
        public KeyRole Role { get; set; } = KeyRole.Proposer;

        /// <summary>Optional assertion: must equal the type inferred from the key, else a validation error.</summary>
        public string? Type { get; set; }

        /// <summary>Off-ledger REST scopes, written into the key's restrictions.</summary>
        public IReadOnlyList<string>? Scopes { get; set; }

        /// <summary>
        /// On-ledger spend policy.
        /// </summary>
        /// <remarks>
        /// A policy on an <see cref="KeyRole.OffLedger"/> key is stored but
        /// <b>inert</b>: the money contracts refuse off-ledger keys any fund
        /// movement regardless of policy, so no contract path ever reads it
        /// there. Allowed for uniform storage, not because it does anything.
        /// </remarks>
        public SpendPolicy? Policy { get; set; }

        /// <summary>
        /// <see cref="KeyRole.Verifier"/> and <see cref="KeyRole.Dual"/> only:
        /// when approval becomes required.
        /// </summary>
        /// <remarks>
        /// <c>"0"</c> requires it for every send, <c>"-1"</c> never does, and
        /// any other raw smallest-unit amount requires it above that value.
        /// <para>
        /// Setting this is what ARMS the control: until an identity carries a
        /// key that can confirm, a proposer's send is not diverted — it simply
        /// fails.
        /// </para>
        /// </remarks>
        public string? ApprovalThreshold { get; set; }

        /// <summary>Per-asset thresholds, keyed <c>"&lt;network&gt;.&lt;token&gt;"</c>.</summary>
        public Dictionary<string, string>? ApprovalThresholds { get; set; }

        /// <summary>
        /// An absolute ISO 8601 instant this key stops being able to sign.
        /// </summary>
        /// <remarks>
        /// It is a <b>deadline, not a TTL</b>, and it must carry an explicit
        /// zone. Null means the key never expires.
        /// </remarks>
        public string? Expire { get; set; }
    }

    /// <summary>A transfer waiting for a co-signature.</summary>
    public sealed class PendingApproval
    {
        /// <summary>The proposal's stream id.</summary>
        public string Id { get; }

        /// <summary>The transaction that raised it.</summary>
        public string Umid { get; }

        /// <summary>The chain, as the identity's summary recorded it.</summary>
        public string? Network { get; }

        /// <summary>The asset.</summary>
        public string? Token { get; }

        /// <summary>The amount, in raw units.</summary>
        public string? Amount { get; }

        /// <summary>The destination.</summary>
        public string? To { get; }

        /// <summary>When it was raised.</summary>
        public string? At { get; }

        /// <summary>When it stops being confirmable, read off the proposal itself.</summary>
        public string? ExpiresAt { get; }

        /// <summary>Whether it has already lapsed. Fails CLOSED when undated.</summary>
        public bool IsExpired { get; }

        internal PendingApproval(
            string id, string umid, string? network, string? token, string? amount,
            string? to, string? at, string? expiresAt, bool isExpired)
        {
            Id = id;
            Umid = umid;
            Network = network;
            Token = token;
            Amount = amount;
            To = to;
            At = at;
            ExpiresAt = expiresAt;
            IsExpired = isExpired;
        }
    }
}
