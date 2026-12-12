using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Activeledger;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>What a tenant-tagged transfer charges, in the transfer's own asset.</summary>
    public sealed class TenantQuote
    {
        /// <summary>The tenant fee: the most the sender signs (<c>maxFee</c>).</summary>
        public string Fee { get; }

        /// <summary>The amount plus <see cref="Fee"/>: what the sender needs.</summary>
        public string Total { get; }

        /// <summary>A sub-tenant's parent share of <see cref="Fee"/>, else null.</summary>
        public string? Base { get; }

        /// <summary>A sub-tenant's own share of <see cref="Fee"/>, else null.</summary>
        public string? Overlay { get; }

        internal TenantQuote(string fee, string total, string? @base = null, string? overlay = null)
        {
            Fee = fee;
            Total = total;
            Base = @base;
            Overlay = overlay;
        }
    }

    /// <summary>
    /// The tenancy fee one route carries (<see cref="TenantTag.QuoteMemberFee"/>), in the
    /// smallest unit of the asset sent: <see cref="Fee"/>, plus <see cref="Base"/> and
    /// <see cref="Overlay"/> for a sub-tenancy.
    /// </summary>
    public sealed class TenantFee
    {
        /// <summary>The fee.</summary>
        public string Fee { get; }

        /// <summary>A sub-tenancy's parent share of <see cref="Fee"/> (its adjusted rate), else null.</summary>
        public string? Base { get; }

        /// <summary>A sub-tenancy's own share of <see cref="Fee"/>, else null.</summary>
        public string? Overlay { get; }

        internal TenantFee(string fee, string? @base = null, string? overlay = null)
        {
            Fee = fee;
            Base = @base;
            Overlay = overlay;
        }
    }

    /// <summary>The input to <see cref="TenantTag.BuildMemberWithdrawal"/> (chain-client <c>MemberWithdrawalInput</c>).</summary>
    public sealed class MemberWithdrawalInput
    {
        /// <summary>The plain (untagged) withdrawal <c>$tx</c> (<c>$entry</c> <c>"sign"</c>), as <see cref="Transactions.Send"/> builds it; not changed.</summary>
        public JsonObject Tx { get; set; } = new JsonObject();

        /// <summary>The sender identity (the member).</summary>
        public string From { get; set; } = string.Empty;

        /// <summary>Raw smallest-unit amount, a whole-number string (<c>$i.owner.amount</c>).</summary>
        public string Amount { get; set; } = string.Empty;

        /// <summary>The tenancy the sender's membership record names (<c>tm.m</c>).</summary>
        public string TenantId { get; set; } = string.Empty;

        /// <summary>That tenancy's master stream state, read off the ledger.</summary>
        public JsonElement Master { get; set; }

        /// <summary>The parent's master state, when <see cref="Master"/> is a sub-tenancy.</summary>
        public JsonElement? Parent { get; set; }

        /// <summary>The sender's own stream state (its <c>tm</c> record).</summary>
        public JsonElement SenderState { get; set; }

        /// <summary>OPTIONAL cap on the <c>withdrawal</c> fee (smallest unit), signed as <c>maxFee</c>.</summary>
        public string? MaxFee { get; set; }
    }

    /// <summary>The input to <see cref="TenantTag.BuildMembershipTransfer"/>.</summary>
    public sealed class MembershipTransferInput
    {
        /// <summary>Varnir.CryptoTransfer's contract id.</summary>
        public string CryptoTransferId { get; set; } = string.Empty;

        /// <summary>The ledger namespace.</summary>
        public string Namespace { get; set; } = string.Empty;

        /// <summary>The sender identity (the member).</summary>
        public string From { get; set; } = string.Empty;

        /// <summary>The recipient identity.</summary>
        public string To { get; set; } = string.Empty;

        /// <summary>Ledger network code (<c>SEP</c>, <c>TRX-NILE</c>, ...), as <c>$i.owner.network</c>.</summary>
        public string Network { get; set; } = string.Empty;

        /// <summary>L2 partition token key (<c>#native</c> or the normalised contract address).</summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>Raw smallest-unit amount, a whole-number string.</summary>
        public string Amount { get; set; } = string.Empty;

        /// <summary>The id the tag names: the tenant (or sub-tenant) the sender joined.</summary>
        public string TenantId { get; set; } = string.Empty;

        /// <summary>That tenant's master stream state, read off the ledger.</summary>
        public JsonElement Master { get; set; }

        /// <summary>The parent's master state, when <see cref="Master"/> is a sub-tenant.</summary>
        public JsonElement? Parent { get; set; }

        /// <summary>The sender's own stream state (its <c>tm</c> record).</summary>
        public JsonElement SenderState { get; set; }

        /// <summary><c>$expire</c> (ms since epoch), signed with the rest.</summary>
        public long Expire { get; set; }

        /// <summary>Clock for the shard-copy and membership checks (ms); default now.</summary>
        public long? Now { get; set; }

        /// <summary>Extra <c>$i.owner</c> fields (ref, repeat, toAddress), written after the tag.</summary>
        public JsonObject? OwnerExtra { get; set; }

        /// <summary>Extra <c>$o.to</c> fields (<c>wallet</c>), written after <c>$stream</c>.</summary>
        public JsonObject? ToExtra { get; set; }
    }

    /// <summary>A built, UNSIGNED tenant-tagged transfer, or a member's withdrawal naming its shard (<see cref="TenantTag.BuildMemberWithdrawal"/>).</summary>
    public sealed class MembershipTransfer
    {
        /// <summary>The unsigned <c>$tx</c>, keys in the order they are signed.</summary>
        public JsonObject Tx { get; }

        /// <summary>The sender's shard stream id (<c>$o.tenant.$stream</c>).</summary>
        public string ShardId { get; }

        /// <summary>The fee and the amount-plus-fee.</summary>
        public TenantQuote Quote { get; }

        /// <summary>
        /// The entry-node label: the tenant family root (the parent's id for a
        /// sub-tenant), as the tenant gateway routes.
        /// </summary>
        public string EntryLabel { get; }

        internal MembershipTransfer(JsonObject tx, string shardId, TenantQuote quote, string entryLabel)
        {
            Tx = tx;
            ShardId = shardId;
            Quote = quote;
            EntryLabel = entryLabel;
        }
    }

    /// <summary>
    /// Tenant-tagged transfers (the sub-tenancy design
    /// section 4.5) and the pure functions they need. Ported from
    /// <c>tenant-tag.ts</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shard and fee functions mirror the <c>tenant-fee</c> block every
    /// fee-taking contract carries. The ledger recomputes every one of them
    /// when it runs the transfer, so these exist to build the exact
    /// transaction it expects and to refuse early with a clear reason. A wrong
    /// read ends in a ledger refusal or a fee no higher than the signed
    /// <c>maxFee</c>.
    /// </para>
    /// <para>
    /// <see cref="BuildMembershipTransfer"/> builds a member's tagged transfer
    /// in <c>membership</c> signing: the shard goes in <c>$o.tenant</c>
    /// unsigned, so no tenant-gateway signature is needed. A <c>live</c>
    /// tenant signs every transfer with a key only its gateway holds; that is
    /// refused here (<see cref="VarnirErrorCode.TenantNeedsGateway"/>).
    /// </para>
    /// </remarks>
    public static class TenantTag
    {
        private static readonly Regex Hex64 = new Regex(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);
        private static readonly Regex Digits = new Regex(@"^[0-9]{1,40}\z", RegexOptions.Compiled);
        private static readonly BigInteger TenThousand = new BigInteger(10000);
        private const double MaxSafeInteger = 9007199254740991d;

        /// <summary>Reserved (priority) shards start here (<c>RESERVED_BASE</c> in Varnir.Tenants).</summary>
        public const int ReservedBase = 256;

        /// <summary>The most reserved shards a tenant may have.</summary>
        public const int PriorityShardsMax = 8;

        /// <summary>The shard-copy epoch Varnir.Tenants writes and trusts.</summary>
        public const int CopyEpoch = 1;

        /// <summary>How long before a copy's lease ends a builder goes back to the master read (15 minutes).</summary>
        public const long CopyLeaseMarginMs = 15 * 60_000;

        private static string Sha256Hex(string value)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // -- JSON reading the way the reference reads JavaScript values ------------

        private static JsonElement Prop(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && NodeReads.TryGetLast(el, name, out var value) ? value : default;

        /// <summary>
        /// A string value decoded without throwing on a lone surrogate escape (as the reference's
        /// <c>JSON.parse</c> keeps it); null for a value that is not a string.
        /// </summary>
        private static string? Str(JsonElement el) =>
            el.ValueKind == JsonValueKind.String ? NodeReads.StringOf(el) : null;

        private static bool IsInteger(JsonElement el) =>
            el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) &&
            !double.IsInfinity(d) && !double.IsNaN(d) && d == Math.Floor(d);

        private static bool IsSafeInteger(JsonElement el) =>
            IsInteger(el) && Math.Abs(el.GetDouble()) <= MaxSafeInteger;

        private static long Int(JsonElement el) => (long)el.GetDouble();

        /// <summary>JavaScript truthiness of a parsed JSON value.</summary>
        private static bool Truthy(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    return true;
                case JsonValueKind.Number:
                    return el.GetDouble() != 0;
                case JsonValueKind.String:
                    return Str(el)!.Length > 0;
                default:
                    return false;
            }
        }

        private static bool IsString(JsonElement el, string value) =>
            el.ValueKind == JsonValueKind.String && Str(el) == value;

        private static BigInteger ToBig(JsonElement el)
        {
            if (IsInteger(el)) return new BigInteger(el.GetDouble());
            if (el.ValueKind == JsonValueKind.String &&
                BigInteger.TryParse(Str(el), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
            throw new FormatException("a fee rate is malformed");
        }

        private static VarnirException Refuse(string message) => new VarnirException(VarnirErrorCode.Validation, message);

        // -- shards ------------------------------------------------------------------

        /// <summary>
        /// Which shard a sender uses: the first 8 hex chars of
        /// sha256(sender stream id), mod the shard count. Mirrors
        /// <c>tenantShardIndex</c>.
        /// </summary>
        public static int ShardIndex(string senderStreamId, long shards)
        {
            if (shards < 1) throw new ArgumentOutOfRangeException(nameof(shards), "shards must be a positive whole number");
            var first8 = Sha256Hex(senderStreamId).Substring(0, 8);
            return (int)(long.Parse(first8, NumberStyles.HexNumber, CultureInfo.InvariantCulture) % shards);
        }

        /// <summary>The id of a tenant's shard stream: sha256(tenantId + "tenant.shard." + index).</summary>
        public static string ShardStreamId(string tenantId, int index) =>
            Sha256Hex(tenantId + "tenant.shard." + index.ToString(CultureInfo.InvariantCulture));

        /// <summary>
        /// Which shard a sender uses under <paramref name="feeConfig"/>: its
        /// reserved shard when <c>feeConfig.priority</c> names it, otherwise
        /// <see cref="ShardIndex"/>. Mirrors <c>tenantShardFor</c>, including
        /// the refusal of a malformed map.
        /// </summary>
        public static int ShardIndexFor(string senderStreamId, JsonElement feeConfig)
        {
            var priority = Prop(feeConfig, "priority");
            if (priority.ValueKind == JsonValueKind.Object && priority.TryGetProperty(senderStreamId, out var slot))
            {
                if (!IsInteger(slot) || slot.GetDouble() < ReservedBase || slot.GetDouble() >= ReservedBase + PriorityShardsMax)
                {
                    throw new FormatException("the tenant's priority shard map is malformed");
                }
                return (int)slot.GetDouble();
            }

            var shards = Prop(feeConfig, "shards");
            if (!IsInteger(shards)) throw new FormatException("shards must be a positive whole number");
            return ShardIndex(senderStreamId, Int(shards));
        }

        /// <summary>Every shard index a tenant ever created, hashed then reserved.</summary>
        public static IReadOnlyList<int> AllShardIndexes(JsonElement master)
        {
            var created = Prop(master, "shardsCreated");
            var reserved = Prop(master, "reservedCreated");
            var n = IsInteger(created) && created.GetDouble() > 0 ? (int)created.GetDouble() : 0;
            var r = IsInteger(reserved) && reserved.GetDouble() > 0 ? (int)reserved.GetDouble() : 0;
            var all = new List<int>(n + r);
            for (var i = 0; i < n; i++) all.Add(i);
            for (var k = 0; k < r; k++) all.Add(ReservedBase + k);
            return all;
        }

        /// <summary>
        /// Whether the master records that EVERY shard holds its current copy
        /// of the fee config, so a transfer can leave out <c>$r.tenant</c>: a
        /// <c>copySeq</c>, <c>copyEpoch</c> 1, a <c>copyValidUntil</c> more
        /// than 15 minutes away, and <c>copySynced</c> listing every shard
        /// index. Anything less keeps the master read.
        /// </summary>
        public static bool ShardsSynced(JsonElement master, long now)
        {
            var copySeq = Prop(master, "copySeq");
            var copySynced = Prop(master, "copySynced");
            if (!IsSafeInteger(copySeq) || copySeq.GetDouble() < 1 || copySynced.ValueKind != JsonValueKind.Array) return false;
            var epoch = Prop(master, "copyEpoch");
            if (!(epoch.ValueKind == JsonValueKind.Number && epoch.GetDouble() == CopyEpoch)) return false;
            var validUntil = Prop(master, "copyValidUntil");
            if (!IsSafeInteger(validUntil) || Int(validUntil) <= now + CopyLeaseMarginMs) return false;

            var listed = new HashSet<double>();
            foreach (var item in copySynced.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number) listed.Add(item.GetDouble());
            }
            var all = AllShardIndexes(master);
            if (all.Count == 0) return false;
            foreach (var i in all)
            {
                if (!listed.Contains(i)) return false;
            }
            return true;
        }

        // -- fees --------------------------------------------------------------------

        private static BigInteger ParseAmount(string amount)
        {
            if (!Digits.IsMatch(amount ?? string.Empty)) throw Refuse("amount must be a whole-number string");
            return BigInteger.Parse(amount!, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The fee for <paramref name="amount"/> under <paramref name="op"/>:
        /// bps of the amount rounded down, plus the flat part ("0" with no
        /// rate). Mirrors <c>tenantComputeFee</c>.
        /// </summary>
        public static string QuoteFee(JsonElement feeConfig, string op, string amount) =>
            QuoteFeeBig(feeConfig, op, ParseAmount(amount)).ToString(CultureInfo.InvariantCulture);

        private static BigInteger QuoteFeeBig(JsonElement feeConfig, string op, BigInteger amount)
        {
            var rate = Prop(Prop(feeConfig, "rates"), op);
            if (!Truthy(rate)) return BigInteger.Zero;
            return amount * ToBig(Prop(rate, "bps")) / TenThousand + ToBig(Prop(rate, "flat"));
        }

        // -- tenant deposit fee (the tenant deposit-fee decision) -----

        /// <summary>The hard maximum of a deposit fee's percentage part, 3% (DEPOSIT_FEE_BPS_MAX in Varnir.Tenants).</summary>
        public const int DepositFeeBpsMax = 300;

        /// <summary>Varnir's ceiling bps on a tenant it has set none for: 1%, no asset caps.</summary>
        public const int DepositFeeCeilingDefaultBps = 100;

        private static readonly Regex RowDigits = new Regex(@"^[0-9]{1,30}\z", RegexOptions.Compiled);

        private static readonly Regex HexToken = new Regex(@"^(0x)?[0-9A-Fa-f]+\z", RegexOptions.Compiled);

        private static BigInteger? RowValue(JsonElement el)
        {
            var s = Str(el);
            return s != null && RowDigits.IsMatch(s) ? BigInteger.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture) : (BigInteger?)null;
        }

        private static BigInteger Lower(BigInteger a, BigInteger b) => a < b ? a : b;

        /// <summary>
        /// The key a rule row is looked up under (Varnir.Deposit <c>tdAssetKey</c>):
        /// "&lt;network&gt;:&lt;token&gt;", a hex token in lower case, no token "#native".
        /// </summary>
        private static string DepositFeeKey(string assetKey)
        {
            var i = assetKey.IndexOf(':');
            if (i < 0) return assetKey;
            var token = assetKey.Substring(i + 1);
            if (token.Length == 0) token = "#native";
            if (HexToken.IsMatch(token)) token = token.ToLowerInvariant();
            return assetKey.Substring(0, i) + ":" + token;
        }

        /// <summary>A rule's row for a key as (min, activation), or null for none or a malformed one (Varnir.Deposit <c>tdRow</c>).</summary>
        private static (BigInteger Min, BigInteger Activation)? DepositFeeRow(JsonElement assets, string key)
        {
            var row = Prop(assets, key);
            if (row.ValueKind != JsonValueKind.Object) return null;
            var min = RowValue(Prop(row, "min"));
            var activation = RowValue(Prop(row, "activation"));
            if (min == null || activation == null) return null;
            return (min.Value, activation.Value);
        }

        /// <summary>The fee on an amount under bps and a row (Varnir.Deposit <c>tdFee</c>).</summary>
        private static BigInteger DepositFeeOn(double bps, (BigInteger Min, BigInteger Activation) row, BigInteger a, bool first)
        {
            if (a <= BigInteger.Zero) return BigInteger.Zero;
            var fee = a * new BigInteger(Math.Min(bps, DepositFeeBpsMax)) / TenThousand;
            if (fee < row.Min) fee = row.Min;
            if (first) fee += row.Activation;
            return Lower(fee, a * 5000 / TenThousand);
        }

        /// <summary><c>Number.isInteger(v) &amp;&amp; v &gt;= 0</c>.</summary>
        private static bool WholeBps(JsonElement el) => IsInteger(el) && el.GetDouble() >= 0;

        /// <summary>
        /// The tenant deposit fee on one credited amount under one rule (a fee
        /// config's <c>depositFee</c> or a wallet's <c>depositFeeRule</c>), in the
        /// asset's smallest unit: max(floor(amount x min(bps, 300) / 10000), min),
        /// plus the activation when <paramref name="first"/>, never more than half
        /// the amount. A hex token in <paramref name="assetKey"/>
        /// ("&lt;network&gt;:&lt;token&gt;") is looked up in lower case. No rule, a
        /// bps that is not a whole number &gt;= 0, no row (or a malformed row) for
        /// the asset, or a zero amount: "0". Mirrors Varnir.Deposit <c>tdFee</c>;
        /// for what a deposit to a wallet is actually charged, use
        /// <see cref="DepositFeeCharged"/>.
        /// </summary>
        public static string QuoteDepositFee(JsonElement rule, string assetKey, string amount, bool first)
        {
            var a = ParseAmount(amount);
            var bps = Prop(rule, "bps");
            if (rule.ValueKind != JsonValueKind.Object || !WholeBps(bps)) return "0";
            var row = DepositFeeRow(Prop(rule, "assets"), DepositFeeKey(assetKey));
            if (row == null) return "0";
            return DepositFeeOn(bps.GetDouble(), row.Value, a, first).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// What the ledger charges on one deposit of <paramref name="amount"/> in
        /// <paramref name="assetKey"/> to a tenant deposit wallet, from the wallet's
        /// stream state (<c>tenant</c>, <c>depositFeeRule</c>,
        /// <c>depositFeeActivated</c>), the tenant's current rule
        /// (<c>feeConfig.depositFee</c>) and Varnir's ceiling (the master's
        /// <c>depositFeeCeiling</c>; not an object is the 1% default, no asset
        /// caps). Mirrors Varnir.Deposit <c>tdRuleOf</c>, <c>tdAssetKey</c>,
        /// <c>tdRow</c>, <c>tdFee</c> and <c>tdTake</c>: the snapshot counts only on
        /// a wallet whose <c>tenant</c> is the snapshot's <c>tenantId</c>; the
        /// activation only when the snapshot row has one and the wallet has no
        /// <c>depositFeeActivated</c>; the fee is the lower of the snapshot's and
        /// the current rule's clamped to the ceiling (a malformed current row is no
        /// row). A second deposit to a new wallet in the same ledger transaction
        /// pays no activation: pass the wallet with <c>depositFeeActivated</c> set
        /// for it.
        /// </summary>
        public static string DepositFeeCharged(JsonElement walletState, JsonElement current, JsonElement ceiling, string assetKey, string amount)
        {
            var a = ParseAmount(amount);
            var tenant = Str(Prop(walletState, "tenant"));
            if (tenant == null || !Hex64.IsMatch(tenant)) return "0";
            var r = Prop(walletState, "depositFeeRule");
            if (r.ValueKind != JsonValueKind.Object || !IsString(Prop(r, "tenantId"), tenant)) return "0";
            var snapBps = Prop(r, "bps");
            if (!WholeBps(snapBps) || snapBps.GetDouble() > DepositFeeBpsMax || Prop(r, "assets").ValueKind != JsonValueKind.Object) return "0";
            var key = DepositFeeKey(assetKey);
            var snapRow = DepositFeeRow(Prop(r, "assets"), key);
            if (snapRow == null || a <= BigInteger.Zero) return "0";
            var first = snapRow.Value.Activation > BigInteger.Zero && !Truthy(Prop(walletState, "depositFeeActivated"));
            var hasCeiling = ceiling.ValueKind == JsonValueKind.Object;
            var ceilBps = Prop(ceiling, "bps");
            var curFee = BigInteger.Zero;
            var curBps = Prop(current, "bps");
            if (current.ValueKind == JsonValueKind.Object && WholeBps(curBps) && (!hasCeiling || WholeBps(ceilBps)))
            {
                var curRow = DepositFeeRow(Prop(current, "assets"), key);
                if (curRow != null)
                {
                    var capRow = (hasCeiling ? DepositFeeRow(Prop(ceiling, "assets"), key) : null) ?? (BigInteger.Zero, BigInteger.Zero);
                    var bps = Math.Min(curBps.GetDouble(), hasCeiling ? ceilBps.GetDouble() : DepositFeeCeilingDefaultBps);
                    curFee = DepositFeeOn(bps, (Lower(curRow.Value.Min, capRow.Min), Lower(curRow.Value.Activation, capRow.Activation)), a, first);
                }
            }
            return Lower(DepositFeeOn(snapBps.GetDouble(), snapRow.Value, a, first), curFee).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The <c>depositFeeRule</c> snapshot a tenant deposit wallet carries, read
        /// from its stream state as <c>{tenantId, version, bps, assets}</c>, or null
        /// when it is absent, not for the wallet's tenant (the wallet's
        /// <c>tenant</c> not a tenant id or not the rule's <c>tenantId</c>: the
        /// ledger charges nothing then) or malformed: version not a whole number
        /// &gt;= 0, bps not a whole number 0..300, assets not an object, or a
        /// row's min or activation not a whole-number string.
        /// </summary>
        public static JsonElement? ParseDepositFeeRule(JsonElement walletState)
        {
            var r = Prop(walletState, "depositFeeRule");
            if (r.ValueKind != JsonValueKind.Object) return null;
            var tenant = Str(Prop(walletState, "tenant"));
            var tenantId = Str(Prop(r, "tenantId"));
            var version = Prop(r, "version");
            var bps = Prop(r, "bps");
            var assets = Prop(r, "assets");
            if (tenant == null || !Hex64.IsMatch(tenant) || tenantId != tenant) return null;
            if (!IsSafeInteger(version) || version.GetDouble() < 0) return null;
            if (!IsInteger(bps) || bps.GetDouble() < 0 || bps.GetDouble() > DepositFeeBpsMax) return null;
            if (assets.ValueKind != JsonValueKind.Object) return null;
            using var buffer = new System.IO.MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("tenantId", tenantId);
                w.WriteNumber("version", Int(version));
                w.WriteNumber("bps", Int(bps));
                w.WriteStartObject("assets");
                foreach (var asset in assets.EnumerateObject())
                {
                    if (asset.Value.ValueKind != JsonValueKind.Object) return null;
                    var min = Str(Prop(asset.Value, "min"));
                    var activation = Str(Prop(asset.Value, "activation"));
                    if (min == null || !RowDigits.IsMatch(min) || activation == null || !RowDigits.IsMatch(activation)) return null;
                    w.WriteStartObject(asset.Name);
                    w.WriteString("min", min);
                    w.WriteString("activation", activation);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(buffer.ToArray());
            return doc.RootElement.Clone();
        }

        /// <summary>
        /// A parent's fee for <paramref name="op"/> adjusted for one partner:
        /// bps and flat each scaled by (10000 + adjust) / 10000, rounded down,
        /// the factor never below 0 and bps never above 10000. Mirrors
        /// <c>tenantAdjustedBase</c>.
        /// </summary>
        private static BigInteger AdjustedBaseFee(JsonElement parentRates, string op, JsonElement adjustValue, BigInteger amount)
        {
            // `terms.baseAdjustBps ?? 0`
            var adjust = adjustValue.ValueKind == JsonValueKind.Undefined || adjustValue.ValueKind == JsonValueKind.Null
                ? 0d
                : (IsInteger(adjustValue) ? adjustValue.GetDouble() : double.NaN);
            if (double.IsNaN(adjust) || adjust < -10000 || adjust > 10000)
            {
                throw new FormatException("the partner's baseAdjustBps is malformed");
            }

            var rate = Prop(parentRates, op);
            if (!Truthy(rate)) return BigInteger.Zero;
            var factor = new BigInteger(Math.Max(0, 10000 + adjust));
            var bps = ToBig(Prop(rate, "bps")) * factor / TenThousand;
            if (bps > TenThousand) bps = TenThousand;
            var flat = ToBig(Prop(rate, "flat")) * factor / TenThousand;
            return amount * bps / TenThousand + flat;
        }

        /// <summary>
        /// What a sender under a sub-tenant pays for <paramref name="amount"/>
        /// (spec section 4.2): <c>base</c> from the parent's current rates
        /// adjusted by the sub's terms, <c>overlay</c> from the sub's own rates,
        /// each rounded down on its own; <c>fee</c> is the two together.
        /// </summary>
        public static TenantQuote QuoteSplit(JsonElement sub, JsonElement parent, string op, string amount)
        {
            var raw = ParseAmount(amount);
            var subConfig = Prop(sub, "feeConfig");
            var terms = Prop(subConfig, "terms");
            var baseFee = AdjustedBaseFee(Prop(Prop(parent, "feeConfig"), "rates"), op, Prop(terms, "baseAdjustBps"), raw);
            var overlay = QuoteFeeBig(subConfig, op, raw);
            var fee = baseFee + overlay;
            return new TenantQuote(
                fee.ToString(CultureInfo.InvariantCulture),
                (raw + fee).ToString(CultureInfo.InvariantCulture),
                baseFee.ToString(CultureInfo.InvariantCulture),
                overlay.ToString(CultureInfo.InvariantCulture));
        }

        // -- membership --------------------------------------------------------------

        /// <summary>
        /// The tenant master a membership record (<c>tm</c> on an identity
        /// stream) belongs to, or null for an older record without one, a
        /// malformed value, or no record. Pass the <c>tm</c> field of an
        /// identity stream, not the whole stream.
        /// </summary>
        public static string? MembershipMasterOf(JsonElement tm)
        {
            if (tm.ValueKind != JsonValueKind.Object) return null;
            if (!tm.TryGetProperty("m", out var m) || m.ValueKind != JsonValueKind.String) return null;
            var master = m.GetString()!;
            return Hex64.IsMatch(master) ? master : null;
        }

        /// <summary>
        /// How a tenant (or sub-tenant) proves a sender belongs to it: absent
        /// is <c>live</c>, as on the ledger (<c>tenantSigningOf</c>).
        /// </summary>
        /// <exception cref="FormatException">The signing mode is malformed.</exception>
        public static string SigningMode(JsonElement master)
        {
            var s = Prop(master, "signing");
            if (s.ValueKind == JsonValueKind.Undefined || s.ValueKind == JsonValueKind.Null) return "live";
            var mode = Prop(s, "mode");
            if (s.ValueKind != JsonValueKind.Object || !(IsString(mode, "live") || IsString(mode, "membership")))
            {
                throw new FormatException("the tenant's signing mode is malformed");
            }
            return Str(mode)!;
        }

        /// <summary>
        /// The membership record's hash <c>join</c> writes for
        /// <paramref name="senderId"/> under <paramref name="master"/>:
        /// sha256(tenantId|subId|senderId|"varnir.tenant.member"), where a sub
        /// names its parent and itself and a tenant with no parent names
        /// itself and "".
        /// </summary>
        public static string TenantMemberHash(JsonElement master, string senderId)
        {
            var parentId = Prop(master, "parentId");
            var isSub = parentId.ValueKind == JsonValueKind.String;
            var tenantId = isSub ? Str(parentId) : Str(Prop(master, "tenantId")) ?? string.Empty;
            var subId = isSub ? Str(Prop(master, "tenantId")) ?? string.Empty : string.Empty;
            return Sha256Hex(tenantId + "|" + subId + "|" + senderId + "|varnir.tenant.member");
        }

        /// <summary>
        /// Why <paramref name="senderState"/> (the sender's own stream state)
        /// holds no usable membership of <paramref name="master"/>, or null.
        /// The same checks as <c>tenantAssertMember</c>, in its order: the
        /// record (its hash), then the tenant's <c>revokedBefore</c>. There is
        /// no membership lease (2026-11-30): <c>tm.expires</c> is not read.
        /// <paramref name="at"/> is kept for callers.
        /// </summary>
        public static VarnirException? MembershipProblem(JsonElement master, string senderId, JsonElement senderState, long at)
        {
            _ = at;
            var tenantName = Prop(master, "tenantId").ValueKind == JsonValueKind.String
                ? Str(Prop(master, "tenantId"))
                : "undefined";
            var tm = Prop(senderState, "tm");
            if (tm.ValueKind != JsonValueKind.Object || !IsString(Prop(tm, "h"), TenantMemberHash(master, senderId)))
            {
                return new VarnirException(
                    VarnirErrorCode.TenantNotMember,
                    $"This identity is not a member of tenant {tenantName}: join it first (through the tenant's own app or gateway).");
            }

            // No membership lease (2026-11-30): tm.expires is not read.
            var revokedBefore = Prop(master, "revokedBefore");
            var before = IsSafeInteger(revokedBefore) ? Int(revokedBefore) : 0;
            var issued = Prop(tm, "issued");
            if (!IsSafeInteger(issued) || !(Int(issued) > before))
            {
                return new VarnirException(
                    VarnirErrorCode.TenantNotMember,
                    $"This identity's membership of tenant {tenantName} was revoked: join again.");
            }

            return null;
        }

        // -- the builder -------------------------------------------------------------

        /// <summary>
        /// The unsigned tagged transfer a member signs in <c>membership</c>
        /// signing, shaped exactly as the tenant gateway's <c>/v1/prepare</c>
        /// builds it: the tag <c>$i.owner.tenant = {id, version,
        /// [parentVersion,] maxFee}</c> with <c>maxFee</c> the fee quoted now,
        /// the sender's shard as an unsigned <c>$o.tenant</c>,
        /// <c>$r.tenant</c> (the master) unless every shard holds a current
        /// copy (<see cref="ShardsSynced"/>), and <c>$r.parent</c> for a
        /// sub-tenant.
        /// </summary>
        /// <remarks>
        /// <b>Key order is the signature.</b> The tx is built in the gateway's
        /// order, including where <c>$r</c> lands when it is dropped and
        /// re-added for a synced sub-tenant (after <c>$expire</c>).
        /// <para>
        /// Check order, the first failure wins: tenant id format, from/to
        /// format, amount; master kind and id (NOT_FOUND); suspended
        /// (CONTRACT_REJECTED); fee config; signing mode; parent checks;
        /// membership at <c>max(now, expire)</c>; fee and shard.
        /// </para>
        /// </remarks>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.TenantNeedsGateway"/> for a live tenant,
        /// <see cref="VarnirErrorCode.TenantNotMember"/> (no record, another
        /// hash, or revoked; no membership lease) when the
        /// sender's <c>tm</c> would be refused,
        /// <see cref="VarnirErrorCode.Validation"/> for anything else.
        /// </exception>
        public static MembershipTransfer BuildMembershipTransfer(MembershipTransferInput input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            var now = input.Now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var master = input.Master;
            var tenantId = input.TenantId;

            if (!Hex64.IsMatch(tenantId ?? string.Empty)) throw Refuse("tenant.id must be the 64-character hex id of a tenant master");
            if (!Hex64.IsMatch(input.From ?? string.Empty) || !Hex64.IsMatch(input.To ?? string.Empty))
            {
                throw Refuse("from and to must be 64-character hex identity ids");
            }
            if (!Digits.IsMatch(input.Amount ?? string.Empty) || BigInteger.Parse(input.Amount!, NumberStyles.None, CultureInfo.InvariantCulture) < BigInteger.One)
            {
                throw Refuse("amount must be a positive whole-number string");
            }

            if (!IsString(Prop(master, "kind"), "varnir.tenant") || !IsString(Prop(master, "tenantId"), tenantId!))
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"{tenantId} is not a tenant stream");
            }
            if (Truthy(Prop(master, "suspended")))
            {
                throw new VarnirException(VarnirErrorCode.ContractRejected, "This tenant is suspended: its tagged transfers are refused.");
            }
            var cfg = Prop(master, "feeConfig");
            if (!Truthy(cfg) || !IsInteger(Prop(cfg, "version")) || !IsInteger(Prop(cfg, "shards")))
            {
                throw Refuse("The tenant has no usable fee config.");
            }
            string mode;
            try
            {
                mode = SigningMode(master);
            }
            catch (FormatException e)
            {
                throw Refuse(e.Message);
            }
            if (mode != "membership")
            {
                throw new VarnirException(
                    VarnirErrorCode.TenantNeedsGateway,
                    "This tenant signs every transfer (signing live): its tenant key must sign the shard, so send through the tenant gateway (/v1/prepare and /v1/submit).");
            }

            var parentIdValue = Prop(master, "parentId");
            var isSub = parentIdValue.ValueKind == JsonValueKind.String;
            if (parentIdValue.ValueKind != JsonValueKind.Undefined && parentIdValue.ValueKind != JsonValueKind.Null && !isSub)
            {
                throw Refuse("the tenant's parentId is malformed");
            }
            var parent = default(JsonElement);
            if (isSub)
            {
                parent = input.Parent ?? default;
                if (!Truthy(parent) ||
                    !IsString(Prop(parent, "kind"), "varnir.tenant") ||
                    !IsString(Prop(parent, "tenantId"), Str(parentIdValue)!) ||
                    !Truthy(Prop(parent, "feeConfig")))
                {
                    throw new VarnirException(VarnirErrorCode.NotFound, "The sub-tenant's parent master could not be read.");
                }
                var grand = Prop(parent, "parentId");
                if (grand.ValueKind != JsonValueKind.Undefined && grand.ValueKind != JsonValueKind.Null)
                {
                    throw Refuse("A sub-tenant's parent cannot itself be a sub-tenant.");
                }
                // `parent.suspended !== false`: an absent flag refuses too.
                if (Prop(parent, "suspended").ValueKind != JsonValueKind.False)
                {
                    throw new VarnirException(VarnirErrorCode.ContractRejected, "This sub-tenant's parent is suspended: its tagged transfers are refused.");
                }
                if (!IsInteger(Prop(Prop(parent, "feeConfig"), "version")))
                {
                    throw Refuse("The parent has no usable fee config.");
                }
            }

            // The ledger checks the lease at its own clock, at most at $expire: refuse a lease that ends before then.
            var member = MembershipProblem(master, input.From!, input.SenderState, Math.Max(now, input.Expire));
            if (member != null) throw member;

            TenantQuote quote;
            int index;
            try
            {
                quote = isSub
                    ? QuoteSplit(master, parent, "transfer", input.Amount!)
                    : FlatQuote(cfg, input.Amount!);
                index = ShardIndexFor(input.From!, cfg);
            }
            catch (FormatException e)
            {
                throw Refuse(e.Message);
            }
            catch (ArgumentOutOfRangeException e)
            {
                throw Refuse(e.Message);
            }

            var shardId = ShardStreamId(tenantId!, index);

            var tag = new JsonObject();
            tag.Set("id", tenantId!);
            tag.Set("version", Int(Prop(cfg, "version")));
            if (isSub) tag.Set("parentVersion", Int(Prop(Prop(parent, "feeConfig"), "version")));
            tag.Set("maxFee", quote.Fee);

            var owner = new JsonObject();
            owner.Set("$stream", input.From!);
            owner.Set("network", input.Network);
            owner.Set("token", input.Token);
            owner.Set("amount", input.Amount!);
            owner.Set("tenant", tag);
            CopyInto(owner, input.OwnerExtra);
            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var to = new JsonObject();
            to.Set("$stream", input.To!);
            CopyInto(to, input.ToExtra);
            var shard = new JsonObject();
            shard.Set("$stream", shardId);
            var outputs = new JsonObject();
            outputs.Set("to", to);
            outputs.Set("tenant", shard);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(input.CryptoTransferId));
            tx.Set("$namespace", input.Namespace);
            tx.Set("$entry", "transfer");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);

            // `$r` is built as {tenant}, deleted when every shard holds a current copy, and for a sub-tenant (re)set to
            // {...previous, parent}: an assignment onto a key that is still there keeps its place (before $expire), one
            // onto a deleted key appends (after $expire).
            var synced = ShardsSynced(master, now);
            var parentId = isSub ? Str(parentIdValue)! : null;
            if (!synced)
            {
                var r = new JsonObject();
                r.Set("tenant", tenantId!);
                if (isSub) r.Set("parent", parentId!);
                tx.Set("$r", r);
            }
            tx.Set("$expire", input.Expire);
            if (synced && isSub)
            {
                var r = new JsonObject();
                r.Set("parent", parentId!);
                tx.Set("$r", r);
            }

            return new MembershipTransfer(tx, shardId, quote, isSub ? parentId! : tenantId!);
        }

        private static TenantQuote FlatQuote(JsonElement cfg, string amount)
        {
            var raw = ParseAmount(amount);
            var fee = QuoteFeeBig(cfg, "transfer", raw);
            return new TenantQuote(
                fee.ToString(CultureInfo.InvariantCulture),
                (raw + fee).ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The fee <paramref name="op"/> (<c>"transfer"</c> or <c>"withdrawal"</c>) carries for
        /// <paramref name="amount"/> under <paramref name="master"/> (and <paramref name="parent"/> for a
        /// sub-tenancy): <see cref="QuoteSplit"/> for a sub, <see cref="QuoteFee"/> otherwise
        /// (chain-client <c>quoteMemberFee</c>).
        /// </summary>
        /// <exception cref="FormatException">A fee config the quote cannot use.</exception>
        /// <exception cref="VarnirException">An amount that is not a whole-number string (Validation).</exception>
        public static TenantFee QuoteMemberFee(JsonElement master, JsonElement? parent, string op, string amount)
        {
            if (Prop(master, "parentId").ValueKind == JsonValueKind.String)
            {
                var split = QuoteSplit(master, parent ?? default, op, amount);
                return new TenantFee(split.Fee, split.Base, split.Overlay);
            }
            return new TenantFee(QuoteFee(Prop(master, "feeConfig"), op, amount));
        }

        /// <summary>
        /// W2, the member-paid L1 withdrawal (chain-client <c>buildMemberWithdrawal</c>; B6 of
        /// the tenancy-leave and tag-free-fees design). A copy of the plain
        /// withdrawal that names the member's shard UNSIGNED in <c>$o.tenant</c> with the fee bound
        /// <c>$i.owner.tenant = {version, [parentVersion,] [maxFee]}</c>: never an <c>id</c> and never
        /// <c>$r.tenant</c>. A sub-tenancy adds <c>parentVersion</c> and <c>$r.parent</c>. <c>$expire</c> stays
        /// last (key order is the signed bytes). Priced from <c>rates.withdrawal</c>; the quote's
        /// <see cref="TenantQuote.Total"/> is the amount plus the fee.
        /// </summary>
        /// <remarks>
        /// Check order, the first failure wins: tenancy id, amount, master kind and id (NotFound), fee config,
        /// signing mode (TenantNeedsGateway), a sub's parent (NotFound), membership (TenantNotMember), fee and
        /// shard, then the cap. No <c>suspended</c> check: <see cref="IdentityTenancy"/> has ruled that out.
        /// </remarks>
        public static MembershipTransfer BuildMemberWithdrawal(MemberWithdrawalInput input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            var master = input.Master;
            var tenantId = input.TenantId;
            if (!Hex64.IsMatch(tenantId ?? string.Empty)) throw Refuse("the tenancy id must be the 64-character hex id of a tenant master");
            if (!Digits.IsMatch(input.Amount ?? string.Empty) || BigInteger.Parse(input.Amount!, NumberStyles.None, CultureInfo.InvariantCulture) < BigInteger.One)
            {
                throw Refuse("amount must be a positive whole-number string");
            }
            if (!IsString(Prop(master, "kind"), "varnir.tenant") || !IsString(Prop(master, "tenantId"), tenantId!))
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"{tenantId} is not a tenant stream");
            }
            var cfg = Prop(master, "feeConfig");
            if (!Truthy(cfg) || !IsInteger(Prop(cfg, "version")) || !IsInteger(Prop(cfg, "shards")))
            {
                throw Refuse("The tenant has no usable fee config.");
            }
            string mode;
            try
            {
                mode = SigningMode(master);
            }
            catch (FormatException e)
            {
                throw Refuse(e.Message);
            }
            if (mode != "membership")
            {
                throw new VarnirException(
                    VarnirErrorCode.TenantNeedsGateway,
                    "This tenant signs every operation (signing live): withdraw through the tenant gateway.");
            }
            var parentIdValue = Prop(master, "parentId");
            var isSub = parentIdValue.ValueKind == JsonValueKind.String;
            var parentId = isSub ? Str(parentIdValue)! : null;
            var parent = input.Parent ?? default;
            if (isSub &&
                (!IsString(Prop(parent, "kind"), "varnir.tenant") ||
                 !IsString(Prop(parent, "tenantId"), parentId!) ||
                 !Truthy(Prop(parent, "feeConfig")) ||
                 !IsInteger(Prop(Prop(parent, "feeConfig"), "version"))))
            {
                throw new VarnirException(VarnirErrorCode.NotFound, "The sub-tenant's parent master could not be read.");
            }
            var member = MembershipProblem(master, input.From, input.SenderState, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (member != null) throw member;

            TenantFee fee;
            int index;
            try
            {
                fee = QuoteMemberFee(master, parent, "withdrawal", input.Amount!);
                index = ShardIndexFor(input.From, cfg);
            }
            catch (FormatException e)
            {
                throw Refuse(e.Message);
            }
            catch (ArgumentOutOfRangeException e)
            {
                throw Refuse(e.Message);
            }
            if (input.MaxFee != null)
            {
                if (!Digits.IsMatch(input.MaxFee)) throw Refuse("maxTenantFee must be a whole-number string in the asset's smallest unit");
                if (BigInteger.Parse(fee.Fee, CultureInfo.InvariantCulture) > BigInteger.Parse(input.MaxFee, CultureInfo.InvariantCulture))
                {
                    throw Refuse($"This identity's tenancy now charges a fee of {fee.Fee} on this withdrawal, above the {input.MaxFee} agreed. Nothing was signed; review the fee and send again.");
                }
            }

            var shardId = ShardStreamId(tenantId!, index);
            var tag = new JsonObject();
            tag.Set("version", Int(Prop(cfg, "version")));
            if (isSub) tag.Set("parentVersion", Int(Prop(Prop(parent, "feeConfig"), "version")));
            if (input.MaxFee != null) tag.Set("maxFee", input.MaxFee);
            var shard = new JsonObject();
            shard.Set("$stream", shardId);

            // A copy in the plain withdrawal's key order: $o (new) after $r, $r.tenant dropped, $r.parent for a
            // sub, and $expire moved back to the end (the reference stamps it when signing, after $o).
            static JsonObject Copy(JsonObject o, string? drop = null)
            {
                var output = new JsonObject();
                foreach (var key in o.Keys)
                {
                    if (key != drop) output.Set(key, o.Get(key)!);
                }
                return output;
            }
            var tx = new JsonObject();
            foreach (var key in input.Tx.Keys)
            {
                if (key == "$expire") continue;
                var value = input.Tx.Get(key)!;
                if (key == "$i")
                {
                    var inputs = Copy((JsonObject)value);
                    var owner = Copy((JsonObject)inputs.Get("owner")!);
                    owner.Set("tenant", tag);
                    inputs.Set("owner", owner);
                    tx.Set(key, inputs);
                }
                else if (key == "$r")
                {
                    var r = Copy((JsonObject)value, "tenant");
                    if (isSub) r.Set("parent", parentId!);
                    tx.Set(key, r);
                }
                else if (key == "$o")
                {
                    var o = Copy((JsonObject)value);
                    o.Set("tenant", shard);
                    tx.Set(key, o);
                }
                else
                {
                    tx.Set(key, value);
                }
            }
            if (!input.Tx.Keys.Contains("$o"))
            {
                var o = new JsonObject();
                o.Set("tenant", shard);
                tx.Set("$o", o);
            }
            if (isSub && !input.Tx.Keys.Contains("$r"))
            {
                var r = new JsonObject();
                r.Set("parent", parentId!);
                tx.Set("$r", r);
            }
            if (input.Tx.Keys.Contains("$expire")) tx.Set("$expire", input.Tx.Get("$expire")!);

            var amount = BigInteger.Parse(input.Amount!, NumberStyles.None, CultureInfo.InvariantCulture);
            var total = (amount + BigInteger.Parse(fee.Fee, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);
            return new MembershipTransfer(tx, shardId, new TenantQuote(fee.Fee, total, fee.Base, fee.Overlay), isSub ? parentId! : tenantId!);
        }

        private static void CopyInto(JsonObject target, JsonObject? extra)
        {
            if (extra is null) return;
            foreach (var key in extra.Keys) target.Set(key, extra.Get(key));
        }

        // ---- tag-free tenancy fees, client side (plan
        // the tenancy-leave and tag-free-fees design B7;
        // review M3/M4/R2 in the backlog). Mirrors chain-client tenant-tag.ts. ----

        /// <summary>The ledger's refusals of a tagged transfer that mean tag-free fees are off: a self-added tag is then sent once more untagged.</summary>
        public static readonly IReadOnlyList<string> SwitchOffTagRefusals = new[]
        {
            "a shard named without a tenant id needs tag-free fees",
            "a tenant-tagged transfer cannot be held for co-signing yet",
            "a key with a spending policy cannot send a tenant-tagged transfer",
            "this tenant is out of credits",
        };

        /// <summary>The untagged retry's refusal once tag-free fees are on: the first refusal is then the one thrown.</summary>
        public const string NameItsShard = "belongs to a tenancy: name its shard";

        /// <summary>The tenancy the sender's own membership record names (<c>tm.m</c>, 64 lowercase hex), or null.</summary>
        public static string? MembershipTenancyId(JsonElement? senderState)
        {
            if (senderState is null) return null;
            var m = Str(Prop(Prop(senderState.Value, "tm"), "m"));
            return m != null && Hex64.IsMatch(m) ? m : null;
        }

        /// <summary>
        /// The tenancy whose shard a send with no caller-named tenancy must name,
        /// or null to send untagged as before. Mirrors Varnir.CryptoTransfer's
        /// <c>tenantOfIdentity</c>: the record names <c>tm.m</c>; the master is
        /// the tenant master there; <c>tm.h</c> hashes to it; <c>tm.issued</c>
        /// is after its <c>revokedBefore</c>; <c>suspended</c> is exactly false;
        /// a sub's parent is a tenant master at its <c>parentId</c> that is not
        /// suspended; and it signs in <c>membership</c> mode. Never names a
        /// tenancy the sender is not a member of.
        /// </summary>
        public static string? IdentityTenancy(string senderId, JsonElement? senderState, JsonElement? master, JsonElement? parent)
        {
            var m = MembershipTenancyId(senderState);
            if (m == null || master is null) return null;
            var tm = Prop(senderState!.Value, "tm");
            var mst = master.Value;
            if (!IsString(Prop(mst, "kind"), "varnir.tenant") || !IsString(Prop(mst, "tenantId"), m)) return null;
            if (Str(Prop(tm, "h")) != TenantMemberHash(mst, senderId)) return null;
            var revoked = Prop(mst, "revokedBefore");
            var before = IsSafeInteger(revoked) ? Int(revoked) : 0;
            var issued = Prop(tm, "issued");
            if (!IsSafeInteger(issued) || !(Int(issued) > before)) return null;
            if (Prop(mst, "suspended").ValueKind != JsonValueKind.False) return null;
            var parentId = Str(Prop(mst, "parentId"));
            if (parentId != null)
            {
                if (parent is null) return null;
                var p = parent.Value;
                if (!IsString(Prop(p, "kind"), "varnir.tenant") || !IsString(Prop(p, "tenantId"), parentId)) return null;
                if (Prop(p, "suspended").ValueKind != JsonValueKind.False) return null;
            }
            try
            {
                if (SigningMode(mst) != "membership") return null;
            }
            catch (Exception e) when (e is VarnirException || e is FormatException)
            {
                return null;
            }
            return m;
        }

        /// <summary>Whether a ledger refusal is one of <see cref="SwitchOffTagRefusals"/>.</summary>
        public static bool IsSwitchOffTagRefusal(string message)
        {
            foreach (var r in SwitchOffTagRefusals)
            {
                if (message.Contains(r)) return true;
            }
            return false;
        }

        /// <summary>R2: the shard a confirm of a co-sign proposal must name as <c>$o.tenant</c> (its tenancy fee is held in escrow), or null.</summary>
        public static string? ProposalEscrowShard(JsonElement proposalDoc)
        {
            var e = Prop(proposalDoc, "tenantFee");
            if (!IsString(Prop(e, "state"), "held")) return null;
            var shard = Str(Prop(e, "shard"));
            return shard != null && Hex64.IsMatch(shard) ? shard : null;
        }

        /// <summary>
        /// The shape a member's self-tagged transfer is sent in (chain-client
        /// <c>feeBoundShape</c>), from the gateway-shape tx
        /// <see cref="BuildMembershipTransfer"/> returns, the fee quoted at build
        /// time and the caller's OPTIONAL cap (smallest unit; optional by Adam's
        /// decision of 2026-11-30, HIGHLY RECOMMENDED: pass the fee the user was
        /// shown). The ledger: no cap, the send processes (refused if the fee is above 3% of the amount, and refused right after a fee rise until a cap is
        /// signed); fee &lt;= cap, it processes; fee &gt; cap, it fails. A cap:
        /// the tagged form, <c>maxFee</c> = the cap; below the quote, or not a
        /// whole-number string: Validation, nothing signed. No cap: the tag-free
        /// form, no <c>id</c>, no <c>maxFee</c>, no <c>$r.tenant</c>. Returns a
        /// new object.
        /// </summary>
        public static JsonObject FeeBoundShape(JsonObject tx, string quoteFee, string? maxFee)
        {
            static JsonObject Copy(JsonObject o, params string[] drop)
            {
                var output = new JsonObject();
                foreach (var key in o.Keys)
                {
                    if (Array.IndexOf(drop, key) < 0) output.Set(key, o.Get(key)!);
                }
                return output;
            }
            var inputs = (JsonObject)tx.Get("$i")!;
            var owner = (JsonObject)inputs.Get("owner")!;
            var tag = (JsonObject)owner.Get("tenant")!;
            JsonObject newTag;
            if (maxFee != null)
            {
                if (!Digits.IsMatch(maxFee)) throw Refuse("maxTenantFee must be a whole-number string in the asset's smallest unit");
                if (BigInteger.Parse(quoteFee, CultureInfo.InvariantCulture) > BigInteger.Parse(maxFee, CultureInfo.InvariantCulture))
                {
                    throw Refuse($"This identity's tenancy now charges a fee of {quoteFee} on this transfer, above the {maxFee} agreed. Nothing was signed; review the fee and send again.");
                }
                newTag = Copy(tag);
                newTag.Set("maxFee", maxFee);
            }
            else
            {
                newTag = Copy(tag, "id", "maxFee");
            }
            var newOwner = Copy(owner);
            newOwner.Set("tenant", newTag);
            var result = new JsonObject();
            foreach (var key in tx.Keys)
            {
                var value = tx.Get(key);
                if (key == "$i")
                {
                    var newInputs = Copy(inputs);
                    newInputs.Set("owner", newOwner);
                    result.Set(key, newInputs);
                }
                else if (key == "$r" && maxFee == null)
                {
                    var r = Copy((JsonObject)value!, "tenant");
                    if (r.Count > 0) result.Set(key, r);
                }
                else
                {
                    result.Set(key, value!);
                }
            }
            return result;
        }
    }
}
