using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>
    /// Which settlement path <see cref="VarnirClient.SendAsync"/> should
    /// take. Default <see cref="Auto"/>.
    /// </summary>
    public enum Settlement
    {
        /// <summary>
        /// Settle on the ledger (no L1 gas) when the recipient is a Varnir
        /// identity, or an address of a Varnir wallet whose owner can still
        /// be credited; otherwise fall back to the L1 path. A lookup outage,
        /// or a wallet whose owner was recovered to a successor identity,
        /// also falls back here - <see cref="Auto"/> never blocks a payment
        /// on the ledger route not being available.
        /// </summary>
        Auto,

        /// <summary>
        /// Always withdraw over the chain, exactly as
        /// <see cref="VarnirClient.SendAsync"/> always did before this
        /// existed. The address lookup is never attempted.
        /// </summary>
        L1,

        /// <summary>
        /// Only ever settle on the ledger; refuses
        /// (<see cref="VarnirErrorCode.Validation"/>, nothing sent) rather
        /// than fall back to L1, including on a lookup failure or a
        /// recovered-identity refusal.
        /// </summary>
        Ledger,
    }

    /// <summary>
    /// How quickly an L1 withdrawal should go out -
    /// <see cref="VarnirClient.SendAsync"/>'s <c>speed</c>. Applies only to L1
    /// withdrawals; a send that settles on the ledger ignores it. Declared in
    /// the order a picker should show them, slowest and cheapest first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Payout speeds are not built on the network yet</b>: every withdrawal
    /// still goes out immediately and is charged at the Standard rate. The
    /// choice is recorded for when batching ships - see
    /// <see cref="SendResult.Speed"/> and <see cref="SendResult.SpeedRecorded"/>
    /// for what a result says about it.
    /// </para>
    /// <para>
    /// Never part of the signed transaction: it does not change the
    /// <c>$tx</c>, the umid or the repeat-payment fingerprint.
    /// </para>
    /// </remarks>
    public enum PayoutSpeed
    {
        /// <summary>Out within 24 hours. The default when omitted (<see cref="PayoutSpeeds.Default"/>).</summary>
        Economy,

        /// <summary>Out within an hour.</summary>
        Standard,

        /// <summary>Out straight away, on its own.</summary>
        Instant,
    }

    /// <summary>
    /// The <see cref="PayoutSpeed"/> values and their wire spellings - the
    /// reference client's <c>PAYOUT_SPEEDS</c>.
    /// </summary>
    /// <remarks>
    /// The wire spellings (<c>"economy"</c>, <c>"standard"</c>,
    /// <c>"instant"</c>) are written out rather than derived from the enum
    /// names, for the same reason <see cref="ErrorCodes"/> writes its codes
    /// out: a C# rename must not silently change a value Varnir's API and the
    /// other SDKs match on.
    /// </remarks>
    public static class PayoutSpeeds
    {
        /// <summary>What an L1 withdrawal gets when no speed is passed.</summary>
        public const PayoutSpeed Default = PayoutSpeed.Economy;

        /// <summary>Every speed, slowest and cheapest first.</summary>
        public static IReadOnlyList<PayoutSpeed> All { get; } =
            new[] { PayoutSpeed.Economy, PayoutSpeed.Standard, PayoutSpeed.Instant };

        /// <summary>Whether <paramref name="speed"/> is one of <see cref="All"/> (an out-of-range cast is not).</summary>
        public static bool IsDefined(PayoutSpeed speed) =>
            speed == PayoutSpeed.Economy || speed == PayoutSpeed.Standard || speed == PayoutSpeed.Instant;

        /// <summary>The speed as every other Varnir SDK and the API spell it.</summary>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.Validation"/> for a value outside
        /// <see cref="All"/>, such as <c>(PayoutSpeed)7</c>.
        /// </exception>
        public static string ToWire(PayoutSpeed speed)
        {
            switch (speed)
            {
                case PayoutSpeed.Economy: return "economy";
                case PayoutSpeed.Standard: return "standard";
                case PayoutSpeed.Instant: return "instant";
                default: throw Invalid(((int)speed).ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// The speed named by its wire spelling - for a speed that arrives as
        /// a string (a form field, a config file, another service's JSON).
        /// Exact and case-sensitive, like the reference: <c>"ECONOMY"</c> is
        /// refused.
        /// </summary>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.Validation"/> for anything else.
        /// </exception>
        public static PayoutSpeed FromWire(string? wire)
        {
            foreach (var speed in All)
            {
                if (string.Equals(ToWire(speed), wire, StringComparison.Ordinal)) return speed;
            }
            throw Invalid(wire is null ? "null" : "\"" + wire + "\"");
        }

        internal static VarnirException Invalid(string got) =>
            new VarnirException(
                VarnirErrorCode.Validation,
                $"speed must be one of: economy, standard, instant (got {got}). Nothing was sent.");
    }

    /// <summary>A token the network credits, from the on-ledger registry.</summary>
    public sealed class VarnirToken
    {
        /// <summary>The ledger code this token lives under.</summary>
        public string Network { get; }

        /// <summary>The token's L1 contract address.</summary>
        public string Address { get; }

        /// <summary>The ticker, or null when the registry does not carry one.</summary>
        public string? Symbol { get; }

        /// <summary>Decimal places, or null when unknown.</summary>
        public int? Decimals { get; }

        internal VarnirToken(string network, string address, string? symbol, int? decimals)
        {
            Network = network;
            Address = address;
            Symbol = symbol;
            Decimals = decimals;
        }
    }

    /// <summary>One partition's balance.</summary>
    /// <remarks>
    /// <see cref="Raw"/> is authoritative: it is exactly what the ledger
    /// stores, in smallest units. <see cref="Amount"/> is a convenience
    /// rendering at the token's decimals and is <c>null</c> when the decimals
    /// are unknown — which is deliberate. Guessing a scale would display a
    /// number wrong by orders of magnitude, and a balance is exactly the place
    /// that must not happen.
    /// </remarks>
    public sealed class VarnirBalance
    {
        /// <summary>The ledger code for this partition's chain.</summary>
        public string Network { get; }

        /// <summary>The token key, or <c>#native</c> for the chain's own coin.</summary>
        public string Token { get; }

        /// <summary>The balance in smallest units. Always exact.</summary>
        public string Raw { get; }

        /// <summary>The ticker, falling back to the token key (or the ledger code) when none is known.</summary>
        public string? Symbol { get; }

        /// <summary>Decimal places, or null when unknown.</summary>
        public int? Decimals { get; }

        /// <summary>The balance rendered at <see cref="Decimals"/>, or null when unknown.</summary>
        public string? Amount { get; }

        /// <summary>Whether this is the chain's own coin rather than a token.</summary>
        public bool IsNative => Token == VarnirClient.NativeTokenKey;

        /// <summary>The chain alias (<c>niles</c>), or null for a network this SDK does not know.</summary>
        public string? Chain { get; }

        /// <summary>
        /// What this identity's own open resting orders have committed on this
        /// partition, in smallest units. Orders already approved (held) are not
        /// counted again. "0" when the book could not be read - see
        /// <see cref="ReservedKnown"/>.
        /// </summary>
        public string Reserved { get; }

        /// <summary><see cref="Raw"/> minus <see cref="Reserved"/> (never negative): what a new order or send may use.</summary>
        public string Available { get; }

        /// <summary>False when the order book could not be read (or the raw balance is not a plain integer), so <see cref="Reserved"/> is a guess of zero.</summary>
        public bool ReservedKnown { get; }

        /// <summary>What this identity's approved orders hold on this partition (already out of <see cref="Raw"/>).</summary>
        public string Held { get; }

        internal VarnirBalance(
            string network, string token, string raw,
            string? symbol, int? decimals, string? amount,
            string? chain = null, string? reserved = null, string? available = null,
            bool reservedKnown = false, string? held = null)
        {
            Network = network;
            Token = token;
            Raw = raw;
            Symbol = symbol;
            Decimals = decimals;
            Amount = amount;
            Chain = chain;
            Reserved = reserved ?? "0";
            Available = available ?? raw;
            ReservedKnown = reservedKnown;
            Held = held ?? "0";
        }
    }

    /// <summary>An authority on an identity, as the ledger stores it.</summary>
    public sealed class LedgerKey
    {
        /// <summary>The public key, in the on-wire form the ledger stores.</summary>
        public string PublicKey { get; }

        /// <summary>The key's primitive: <c>secp256k1</c>, <c>falcon-512</c>, <c>ml-dsa-65</c>.</summary>
        public string KeyType { get; }

        /// <summary>Consensus weight. Exactly 100 is an owner.</summary>
        public int Stake { get; }

        /// <summary>The key's role label, when it has one.</summary>
        public string? Label { get; }

        /// <summary>The transaction that added this key.</summary>
        public string? Umid { get; }

        /// <summary>Absolute ISO instant this key stops being able to sign, or null.</summary>
        public string? Expire { get; }

        /// <summary>The scopes this key may act within.</summary>
        public IReadOnlyList<string> Scopes { get; }

        /// <summary>The raw spend policy, when one is attached.</summary>
        public JsonElement? Policy { get; }

        /// <summary>Whether this key owns the identity.</summary>
        /// <remarks>
        /// Exact 100, not <c>&gt;=</c>. A legacy read-only key carries stake
        /// 9000 and is emphatically not an owner.
        /// </remarks>
        public bool IsOwner => Stake == 100;

        /// <summary>
        /// Whether this key has lapsed.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>A key with no <see cref="Expire"/> NEVER expires</b> — it fails
        /// OPEN, matching the Activeledger engine, because almost every
        /// authority on every network predates the field and failing closed
        /// would report every identity as locked out.
        /// </para>
        /// <para>
        /// This is the exact OPPOSITE of
        /// <see cref="TransferProposal.IsExpired"/>, where a missing
        /// <c>expiresAt</c> means already expired (fail CLOSED), because an
        /// undated proposal is precisely the unbounded pre-authorisation that
        /// control exists to stop.
        /// </para>
        /// <para>
        /// Both are correct. <b>Do not reconcile them.</b> Copying either onto
        /// the other silently disarms a security control, and the result looks
        /// like working code.
        /// </para>
        /// </remarks>
        public bool IsExpired
        {
            get
            {
                if (string.IsNullOrEmpty(Expire)) return false;
                if (!TryParseInstant(Expire!, out var when))
                {
                    // Unparseable. The engine treats this as not-expired (NaN
                    // loses every comparison), so this does too - being
                    // stricter here than the thing that actually enforces would
                    // report a key dead that still signs.
                    return false;
                }
                // `<=`, not `<`: an expiry equal to now is already past,
                // matching the engine's own comparison.
                return when <= DateTimeOffset.UtcNow;
            }
        }

        /// <summary>The hash the identity's <c>restrictions</c> are kept under (the authority's own, else sha256 of its public key).</summary>
        internal string? Hash { get; }

        internal LedgerKey(
            string publicKey, string keyType, int stake, string? label, string? umid,
            string? expire, IReadOnlyList<string> scopes, JsonElement? policy, string? hash = null)
        {
            Hash = hash;
            PublicKey = publicKey;
            KeyType = keyType;
            Stake = stake;
            Label = label;
            Umid = umid;
            Expire = expire;
            Scopes = scopes;
            Policy = policy;
        }

        internal static bool TryParseInstant(string value, out DateTimeOffset when) =>
            DateTimeOffset.TryParse(
                value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out when);
    }

    /// <summary>The stored recipient of a held on-ledger transfer.</summary>
    public sealed class ProposalRecipient
    {
        /// <summary>The recipient identity stream.</summary>
        public string Stream { get; }

        /// <summary>The recipient's wallet stream, when the transfer named one.</summary>
        public string? Wallet { get; }

        /// <summary>The paid L1 address, when the transfer named one.</summary>
        public string? ToAddress { get; }

        internal ProposalRecipient(string stream, string? wallet, string? toAddress)
        {
            Stream = stream;
            Wallet = wallet;
            ToAddress = toAddress;
        }
    }

    /// <summary>The invoice a <c>payinvoice</c> proposal pays: its id and the wallet it is paid to, as stored at the raise.</summary>
    public sealed class ProposalInvoice
    {
        /// <summary>The invoice's stream id.</summary>
        public string Id { get; }

        /// <summary>The wallet stream the invoice is paid to.</summary>
        public string Wallet { get; }

        internal ProposalInvoice(string id, string wallet)
        {
            Id = id;
            Wallet = wallet;
        }
    }

    /// <summary>A proposal's escrowed tenancy fee, as stored at the raise (<c>tenantFee</c>).</summary>
    public sealed class ProposalTenantFee
    {
        /// <summary><c>"held"</c> until the confirm pays it (<c>"paid"</c>) or a void or expiry refunds it.</summary>
        public string State { get; }

        /// <summary>The shard the fee is paid to at the confirm.</summary>
        public string Shard { get; }

        /// <summary>The tenancy the fee is for, when recorded.</summary>
        public string? TenantId { get; }

        /// <summary>The fee, in the smallest unit of <see cref="Asset"/>, when recorded.</summary>
        public string? Fee { get; }

        /// <summary>The asset the fee is held in (<c>network:token</c>), when recorded.</summary>
        public string? Asset { get; }

        internal ProposalTenantFee(string state, string shard, string? tenantId, string? fee, string? asset)
        {
            State = state;
            Shard = shard;
            TenantId = tenantId;
            Fee = fee;
            Asset = asset;
        }
    }

    /// <summary>A transfer held for a co-signature. <b>No money has moved.</b></summary>
    public sealed class TransferProposal
    {
        /// <summary>The proposal's stream id.</summary>
        public string Id { get; }

        /// <summary>The transaction that raised it.</summary>
        public string? Umid { get; }

        /// <summary>The original request: amount, destination, asset.</summary>
        public JsonElement Request { get; }

        /// <summary>The key that confirmed it, when one has.</summary>
        public string? ApprovedBy { get; }

        /// <summary>When it was confirmed.</summary>
        public string? ApprovedAt { get; }

        /// <summary>The key that raised it.</summary>
        public string? ProposedBy { get; }

        /// <summary>The key that voided it, when one has.</summary>
        public string? VoidedBy { get; }

        /// <summary>When it was voided.</summary>
        public string? VoidedAt { get; }

        /// <summary>When it stops being confirmable.</summary>
        public string? ExpiresAt { get; }

        /// <summary>
        /// <c>"transfer"</c> for an on-ledger transfer, <c>"payinvoice"</c> for an invoice paid from the balance
        /// (PayInvoiceAsync), <c>"sign"</c> for an L1 withdrawal.
        /// </summary>
        public string? Entry { get; }

        /// <summary>
        /// Who an on-ledger transfer credits, as stored at the raise. The
        /// contract restores it on confirm. Null on a withdrawal, and on a
        /// transfer proposal raised before the ledger stored a recipient —
        /// void and resubmit that one.
        /// </summary>
        public ProposalRecipient? Recipient { get; }

        /// <summary>
        /// The shard a co-sign raise holds this proposal's tenancy fee for, in
        /// escrow (<c>tenantFee.state</c> "held"): ConfirmTransferAsync names it
        /// as <c>$o.tenant</c>, as the ledger requires. Null when none is held.
        /// </summary>
        public string? TenantFeeShard { get; internal set; }

        /// <summary>
        /// The tenancy fee a co-sign raise holds in escrow (tag-free tenancy fees on): <c>State</c> "held" until the
        /// confirm pays it to <c>Shard</c> ("paid") or a void or expiry refunds it. For an invoice payment (M-B, a
        /// member's tagged payment) it is the payer's own tenancy fee. Null when the proposal records none.
        /// </summary>
        public ProposalTenantFee? TenantFee { get; internal set; }

        /// <summary>
        /// The invoice an invoice-payment (<c>payinvoice</c>) proposal pays, as the ledger stored it at the raise.
        /// ConfirmTransferAsync names both again (<c>$o.invoice</c>, <c>$o.wallet</c>), as the ledger requires. Null on
        /// any other entry; a <c>payinvoice</c> proposal without it cannot be confirmed (void it and pay again).
        /// </summary>
        public ProposalInvoice? Invoice { get; internal set; }

        /// <summary>
        /// Whether this proposal can still be confirmed.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>A proposal with no <see cref="ExpiresAt"/> is ALREADY
        /// EXPIRED</b> — it fails CLOSED. An undated proposal is precisely the
        /// unbounded pre-authorisation this control exists to stop: confirming
        /// a proposal SKIPS the spending-policy check, so a stale one is a
        /// pre-approved payment at the original amount and recipient that
        /// ignores whatever limits the key has now.
        /// </para>
        /// <para>
        /// This is the OPPOSITE of <see cref="LedgerKey.IsExpired"/>, which
        /// fails OPEN. Both are correct. Do not reconcile them.
        /// </para>
        /// </remarks>
        public bool IsExpired
        {
            get
            {
                if (string.IsNullOrEmpty(ExpiresAt)) return true;
                // Unparseable is not evidence it is live, and this guards a
                // payment. Fail closed.
                if (!LedgerKey.TryParseInstant(ExpiresAt!, out var when)) return true;
                return when <= DateTimeOffset.UtcNow;
            }
        }

        /// <summary>Single-use: consumed by being confirmed, or retired by being voided.</summary>
        public bool IsSettled => !string.IsNullOrEmpty(ApprovedBy) || !string.IsNullOrEmpty(VoidedBy);

        internal TransferProposal(
            string id, string? umid, JsonElement request, string? approvedBy,
            string? approvedAt, string? proposedBy, string? voidedBy,
            string? voidedAt, string? expiresAt,
            string? entry = null, ProposalRecipient? recipient = null)
        {
            Entry = entry;
            Recipient = recipient;
            Id = id;
            Umid = umid;
            Request = request;
            ApprovedBy = approvedBy;
            ApprovedAt = approvedAt;
            ProposedBy = proposedBy;
            VoidedBy = voidedBy;
            VoidedAt = voidedAt;
            ExpiresAt = expiresAt;
        }
    }

    /// <summary>
    /// What a send did — and it did not necessarily move money.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Over the key's co-sign threshold the ledger records a PROPOSAL instead
    /// of executing. That is a SUCCESS carrying a hold, not an error: no
    /// exception is raised and a umid comes back, so code that treats "did not
    /// throw" as "money moved" reports a payment that has not happened.
    /// </para>
    /// <para>
    /// That is not hypothetical — it is a bug this project shipped once, in
    /// the agent server, and it is why <see cref="Settled"/> exists rather
    /// than leaving callers to check <see cref="Proposal"/> for themselves.
    /// </para>
    /// </remarks>
    public sealed class SendResult
    {
        /// <summary>The transaction id. Present whether or not money moved.</summary>
        public string Umid { get; }

        /// <summary>The hold, when there is one.</summary>
        public TransferProposal? Proposal { get; }

        /// <summary>True only when the money actually moved.</summary>
        public bool Settled => Proposal is null;

        /// <summary>True when it is waiting for a co-signature. NOTHING HAS MOVED.</summary>
        public bool Held => Proposal != null;

        /// <summary>
        /// Which settlement path <see cref="VarnirClient.SendAsync"/>
        /// actually took: <c>"ledger"</c> when the recipient was a Varnir
        /// identity or an address of a Varnir wallet (moved by
        /// <see cref="VarnirClient.TransferOnLedgerAsync"/>, no L1 gas),
        /// <c>"l1"</c> when it went out over the chain (the pre-existing
        /// withdrawal path). Null when <see cref="VarnirClient.TransferOnLedgerAsync"/>
        /// was called directly - only <see cref="VarnirClient.SendAsync"/>'s
        /// own result is guaranteed to carry this.
        /// </summary>
        public string? SettledOn { get; }

        /// <summary>
        /// The payout speed this L1 withdrawal asked for: the <c>speed</c>
        /// passed to <see cref="VarnirClient.SendAsync"/>, or
        /// <see cref="PayoutSpeed.Economy"/> when it was omitted. Set only on
        /// an L1 withdrawal that actually went out - null on a ledger
        /// settlement (no payout to speed up) and on a held
        /// <see cref="Proposal"/> (nothing went out; the speed is not carried
        /// into the proposal, and confirming it records none).
        /// </summary>
        /// <remarks>
        /// Not acted on yet: every withdrawal goes out immediately and is
        /// charged at the Standard rate whatever this says.
        /// </remarks>
        public PayoutSpeed? Speed { get; }

        /// <summary>
        /// Whether Varnir's API stored the speed choice - set only when the
        /// caller passed <c>speed</c> explicitly (an omitted speed is the
        /// default and is not sent anywhere, so this stays null).
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>true</c> when the API answered 2xx - including "already
        /// recorded", since the first choice for a umid wins. <c>false</c>
        /// when it could not be recorded: the API was unreachable or refused
        /// it, or this client's key is not the identity's own onboarding key
        /// (the route accepts only that key).
        /// </para>
        /// <para>
        /// <c>false</c> never means the send failed. The money already moved;
        /// only the record of a preference nothing charges on yet is missing.
        /// </para>
        /// </remarks>
        public bool? SpeedRecorded { get; }

        /// <summary>
        /// The shard and fee quote of a tenant-tagged
        /// <see cref="VarnirClient.TransferOnLedgerAsync"/> (its
        /// <c>tenantId</c> argument, or a member's own tenancy), or of a
        /// member's L1 withdrawal that named its shard (W2). Null for every
        /// other send.
        /// </summary>
        public TenantTransferInfo? Tenant { get; }

        /// <summary>
        /// The new-recipient hold, when the ledger accepted and DEBITED this
        /// payment but is holding it for 24 hours because it is the first to
        /// that recipient. Null otherwise. A held payment is not a failure and
        /// <see cref="Settled"/> stays true (nothing needs co-signing), but
        /// nothing has been delivered yet: <c>WaitForTransferAsync</c>
        /// refuses it with <see cref="VarnirErrorCode.WithdrawalHeld"/> instead of
        /// polling for a day, and the owner can cancel it
        /// (<see cref="VarnirClient.CancelHeldTransferAsync"/>) or speed it up with
        /// the emailed code (<see cref="VarnirClient.SpeedUpTransferAsync"/>).
        /// </summary>
        public TransferHold? Hold { get; }

        internal SendResult(
            string umid,
            TransferProposal? proposal = null,
            string? settledOn = null,
            PayoutSpeed? speed = null,
            bool? speedRecorded = null,
            TenantTransferInfo? tenant = null,
            TransferHold? hold = null)
        {
            Umid = umid;
            Proposal = proposal;
            SettledOn = settledOn;
            Speed = speed;
            SpeedRecorded = speedRecorded;
            Tenant = tenant;
            Hold = hold;
        }

        /// <summary>The same result, carrying a settlement path.</summary>
        internal SendResult WithSettledOn(string settledOn) =>
            new SendResult(Umid, Proposal, settledOn, Speed, SpeedRecorded, Tenant, Hold);

        /// <summary>The same result, carrying a payout speed and whether it was recorded.</summary>
        internal SendResult WithSpeed(PayoutSpeed speed, bool? speedRecorded) =>
            new SendResult(Umid, Proposal, SettledOn, speed, speedRecorded, Tenant, Hold);

        /// <summary>The same result, carrying a tenant-tagged transfer's shard and quote.</summary>
        internal SendResult WithTenant(TenantTransferInfo tenant) =>
            new SendResult(Umid, Proposal, SettledOn, Speed, SpeedRecorded, tenant, Hold);
    }

    /// <summary>What a tenant-tagged transfer was charged and where it was written.</summary>
    public sealed class TenantTransferInfo
    {
        /// <summary>The sender's shard stream id (<c>$o.tenant.$stream</c>).</summary>
        public string ShardId { get; }

        /// <summary>The fee (the signed <c>maxFee</c>) and the amount plus fee.</summary>
        public TenantQuote Quote { get; }

        internal TenantTransferInfo(string shardId, TenantQuote quote)
        {
            ShardId = shardId;
            Quote = quote;
        }
    }

    /// <summary>
    /// The tenancy fee a member's send pays, per route, as
    /// <see cref="VarnirClient.QuoteTenantFeeAsync"/> returns it. Amounts are raw, in the
    /// smallest unit of the asset sent.
    /// </summary>
    public sealed class TenantFeeQuote
    {
        /// <summary>The tenancy the sender's own membership record names (<c>tm.m</c>).</summary>
        public string TenantId { get; }

        /// <summary>The sender's one valid shard of it.</summary>
        public string ShardId { get; }

        /// <summary>A send that settles on the ledger (and an invoice payment).</summary>
        public TenantFee Transfer { get; }

        /// <summary>An L1 withdrawal (W2).</summary>
        public TenantFee Withdrawal { get; }

        internal TenantFeeQuote(string tenantId, string shardId, TenantFee transfer, TenantFee withdrawal)
        {
            TenantId = tenantId;
            ShardId = shardId;
            Transfer = transfer;
            Withdrawal = withdrawal;
        }
    }
}
