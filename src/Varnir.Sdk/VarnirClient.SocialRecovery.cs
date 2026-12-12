using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;
using Nodes = System.Text.Json.Nodes;

// Social recovery with guardian identities (Varnir.Recovery, scheme `identity-v1`). Port of
// the TypeScript SDK's src/recovery.ts and the VarnirClient recovery methods; shared vectors
// recovery-guardian.json (the Python SDK's tests/vectors, format README-recovery.md). The contract,
// Varnir.Recovery, is the source of truth. Every request goes straight to the ledger nodes
// and every read comes from them (never a gateway); every body is byte-identical to the TypeScript client's.

namespace Varnir.Sdk
{
    /// <summary>One refusal kind: the contract texts that identify it and the reason to show a person.</summary>
    public sealed class RecoveryRefusalKind
    {
        /// <summary>The kind, as recovery.ts names it.</summary>
        public string Kind { get; }
        /// <summary>Contract texts that identify this kind (any one is enough).</summary>
        public IReadOnlyList<string> Match { get; }
        /// <summary>The reason to show a person.</summary>
        public string Reason { get; }

        internal RecoveryRefusalKind(string kind, string[] match, string reason)
        {
            Kind = kind;
            Match = match;
            Reason = reason;
        }
    }

    /// <summary>What <see cref="SocialRecovery.RecoveryRefusal(string?)"/> finds: the kind, the plain reason and the message it matched.</summary>
    public sealed class RecoveryRefusal
    {
        /// <summary>The kind that matched.</summary>
        public string Kind { get; }
        /// <summary>The reason to show a person.</summary>
        public string Reason { get; }
        /// <summary>The message it matched.</summary>
        public string Message { get; }

        internal RecoveryRefusal(string kind, string reason, string message)
        {
            Kind = kind;
            Reason = reason;
            Message = message;
        }
    }

    /// <summary>A transaction's <c>$i</c> and, when the entry has one, <c>$o</c>.</summary>
    public sealed class RecoveryIo
    {
        /// <summary>The <c>$i</c> inputs.</summary>
        public JsonObject I { get; }
        /// <summary>The <c>$o</c> outputs, or null when the entry has none.</summary>
        public JsonObject? O { get; }

        internal RecoveryIo(JsonObject i, JsonObject? o)
        {
            I = i;
            O = o;
        }
    }

    /// <summary>An approval: its <c>$i</c>/<c>$o</c>, and <see cref="Body"/>, the hash the contract stores for it.</summary>
    public sealed class RecoveryApproval
    {
        /// <summary>The <c>$i</c> inputs: the signed statement.</summary>
        public JsonObject I { get; }
        /// <summary>The <c>$o</c> outputs: the record and the target.</summary>
        public JsonObject O { get; }
        /// <summary>sha256 of the statement, as the contract stores it.</summary>
        public string Body { get; }

        internal RecoveryApproval(JsonObject i, JsonObject o, string body)
        {
            I = i;
            O = o;
            Body = body;
        }
    }

    /// <summary>How a bond is split when the recovery completes: <see cref="Refund"/> to the recovered account, <see cref="Burnt"/> destroyed.</summary>
    public readonly struct RecoveryBondSplit : IEquatable<RecoveryBondSplit>
    {
        /// <summary>Credits added to the recovered account.</summary>
        public long Refund { get; }
        /// <summary>Credits destroyed.</summary>
        public long Burnt { get; }

        /// <summary>A split of <paramref name="refund"/> and <paramref name="burnt"/> credits.</summary>
        /// <param name="refund">Credits added to the recovered account.</param>
        /// <param name="burnt">Credits destroyed.</param>
        public RecoveryBondSplit(long refund, long burnt)
        {
            Refund = refund;
            Burnt = burnt;
        }

        /// <summary>Value equality.</summary>
        public bool Equals(RecoveryBondSplit other) => Refund == other.Refund && Burnt == other.Burnt;
        /// <summary>Value equality.</summary>
        public override bool Equals(object? obj) => obj is RecoveryBondSplit other && Equals(other);
        /// <summary>A hash of both amounts.</summary>
        public override int GetHashCode() => Refund.GetHashCode() * 31 + Burnt.GetHashCode();
    }

    /// <summary>
    /// The <c>recovery</c> block on an identity's state, as stored (<see cref="Raw"/>).
    /// <see cref="SocialRecovery.EffectiveConfig"/> applies a due staged change; <see cref="SocialRecovery.IsProtected"/>
    /// says whether enough guardians acknowledged.
    /// </summary>
    public sealed class RecoveryConfig
    {
        /// <summary>The block as stored.</summary>
        public JsonElement Raw { get; }

        /// <summary><c>identity-v1</c> for a configuration of the current contract; null for an old emailed-code one or a disabled one.</summary>
        public string? Scheme => Json.StrictStr(Raw, "scheme");

        /// <summary>Guardian identity ids.</summary>
        public IReadOnlyList<string> Guardians => SocialRecovery.Strings(Raw, "guardians");

        /// <summary>Approvals a recovery needs.</summary>
        public int? Threshold => SocialRecovery.WholeNumber(Raw, "threshold") is long t ? (int)t : (int?)null;
        /// <summary>The configuration version; an acknowledgement names it.</summary>
        public int Version => SocialRecovery.WholeNumber(Raw, "version") is long v ? (int)v : 0;

        /// <summary>The umid of the setup or update that made this version: an acknowledgement names it.</summary>
        public string? SetupUmid => Json.StrictStr(Raw, "setupUmid");

        /// <summary>A change staged by <c>UpdateRecoveryAsync</c> or <c>DisableRecoveryAsync</c>, applied once its <c>effectiveAt</c> passes.</summary>
        public JsonElement? Pending => Raw.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;

        /// <summary>The open recovery record's id.</summary>
        public string? Active => Json.StrictStr(Raw, "active");

        /// <summary>True while a recovery has met its threshold and is in its 48-hour wait.</summary>
        public bool Frozen => Raw.TryGetProperty("frozen", out var f) && f.ValueKind == JsonValueKind.True;

        /// <summary>When the last recovery closed.</summary>
        public string? LastClosedAt => Json.StrictStr(Raw, "lastClosedAt");

        /// <summary>Whether this is a guardian configuration the current contract accepts.</summary>
        public bool IsConfigured => SocialRecovery.IsConfigured(Raw);

        internal RecoveryConfig(JsonElement raw) => Raw = raw.Clone();
    }

    /// <summary>A recovery record: the stream <see cref="VarnirClient.StartRecoveryAsync"/> creates, owned by the new key.</summary>
    public sealed class RecoveryRecord
    {
        /// <summary>The record (stream) id.</summary>
        public string Id { get; }

        /// <summary>The state without <c>_id</c>/<c>_rev</c>.</summary>
        public JsonElement Raw { get; }

        /// <summary>The identity being recovered.</summary>
        public string Target => Json.StrictStr(Raw, "target")!;

        /// <summary><c>awaiting-approvals</c>, <c>waiting</c>, <c>completed</c>, <c>cancelled</c> or <c>expired</c>.</summary>
        public string? Status => Json.StrictStr(Raw, "status");

        /// <summary>The new key's public key, as stored (<c>newKey.public</c>).</summary>
        public string? NewPublicKey =>
            Raw.TryGetProperty("newKey", out var k) && k.ValueKind == JsonValueKind.Object ? Json.StrictStr(k, "public") : null;

        /// <summary>The identity the recovered account moves to.</summary>
        public string? NewIdentity => Json.StrictStr(Raw, "newIdentity");
        /// <summary>The guardian identity ids, as at the start.</summary>
        public IReadOnlyList<string> Guardians => SocialRecovery.Strings(Raw, "guardians");
        /// <summary>Hashes of the target keys the recovered identity keeps.</summary>
        public IReadOnlyList<string> CarryKeys => SocialRecovery.Strings(Raw, "carryKeys");
        /// <summary>Approvals this recovery needs.</summary>
        public int? Threshold => SocialRecovery.WholeNumber(Raw, "threshold") is long t ? (int)t : (int?)null;
        /// <summary>When the recovery started.</summary>
        public string? StartedAt => Json.StrictStr(Raw, "startedAt");
        /// <summary>When the recovery expires without enough approvals.</summary>
        public string? ExpiresAt => Json.StrictStr(Raw, "expiresAt");
        /// <summary>When enough guardians approved.</summary>
        public string? ThresholdMetAt => Json.StrictStr(Raw, "thresholdMetAt");

        /// <summary>When the 48-hour wait ends and <c>FinalizeRecoveryAsync</c> may run.</summary>
        public string? FinalAt => Json.StrictStr(Raw, "finalAt");

        /// <summary>Guardian id to its approval (<c>at</c>, <c>umid</c>, <c>key</c>, <c>body</c>, <c>expiresAt</c>); null when none.</summary>
        public JsonElement? Approvals =>
            Raw.TryGetProperty("approvals", out var a) && a.ValueKind == JsonValueKind.Object ? a : (JsonElement?)null;

        internal RecoveryRecord(string id, JsonElement raw)
        {
            Id = id;
            Raw = raw.Clone();
        }
    }

    /// <summary>What <see cref="VarnirClient.StartRecoveryAsync"/> returns. Disposing it disposes <see cref="Client"/>.</summary>
    public sealed class RecoveryStart : IDisposable
    {
        /// <summary>A client whose identity IS the record: the one <c>FinalizeRecoveryAsync</c> and <c>ExpireRecoveryAsync</c> are called from.</summary>
        public VarnirClient Client { get; }

        /// <summary>The recovery record id.</summary>
        public string RecordId { get; }
        /// <summary>The identity the account moves to on finalize.</summary>
        public string NewIdentity { get; }
        /// <summary>The start transaction umid.</summary>
        public string Umid { get; }

        internal RecoveryStart(VarnirClient client, string recordId, string newIdentity, string umid)
        {
            Client = client;
            RecordId = recordId;
            NewIdentity = newIdentity;
            Umid = umid;
        }

        /// <summary>Disposes <see cref="Client"/>.</summary>
        public void Dispose() => Client.Dispose();
    }

    /// <summary>The record id and new identity id a public key would get (<see cref="VarnirClient.RecoveryIds"/>).</summary>
    public sealed class RecoveryIdsResult
    {
        /// <summary>The recovery record id.</summary>
        public string RecordId { get; }
        /// <summary>The identity the account moves to on finalize.</summary>
        public string NewIdentity { get; }

        internal RecoveryIdsResult(string recordId, string newIdentity)
        {
            RecordId = recordId;
            NewIdentity = newIdentity;
        }
    }

    /// <summary>Pure parts of social recovery (recovery.ts): constants, input builders, the effective config, refusals.</summary>
    public static class SocialRecovery
    {
        /// <summary>The only configuration scheme the contract accepts: guardians are Varnir identity ids.</summary>
        public const string Scheme = "identity-v1";
        /// <summary>The domain an approve statement signs.</summary>
        public const string DomainApprove = "varnir.recovery.approve.v1";
        /// <summary>The domain a withdraw statement signs.</summary>
        public const string DomainWithdraw = "varnir.recovery.withdraw.v1";
        /// <summary>The domain an acknowledgement signs.</summary>
        public const string DomainAcknowledge = "varnir.recovery.acknowledge.v1";
        /// <summary>The domain a bond hold signs.</summary>
        public const string DomainBond = "varnir.recovery.bond.v1";
        /// <summary>The fewest guardians a configuration may have.</summary>
        public const int MinGuardians = 3;
        /// <summary>The most guardians a configuration may have.</summary>
        public const int MaxGuardians = 10;
        /// <summary>The lowest threshold a configuration may have.</summary>
        public const int MinThreshold = 2;

        /// <summary>A signed approve or withdraw statement's <c>expiresAt</c> must be at most this far ahead of the ledger's clock.</summary>
        public const long StatementWindowMs = 60 * 60 * 1000;

        /// <summary>What this client signs: 50 minutes, inside the window so node clock skew does not refuse it.</summary>
        public const long StatementTtlMs = 50 * 60 * 1000;

        /// <summary>A bond hold lasts this long; <c>start</c> must take it before then.</summary>
        public const long BondHoldMs = 60 * 60 * 1000;

        /// <summary>From the threshold being met to <c>finalAt</c>: the owner's window to cancel.</summary>
        public const long WaitMs = 48L * 60 * 60 * 1000;

        /// <summary>On a completed recovery this share of the bond is added to the recovered account; the rest is burnt.</summary>
        public const int BondRefundPercent = 90;

        /// <summary>The bounds the contract puts on the bond amount (credits). The amount in force is contract data.</summary>
        public const long BondMinCredits = 10_000;
        /// <summary>The largest bond the contract accepts (credits).</summary>
        public const long BondMaxCredits = 100_000;

        /// <summary>The clock recovery statements and <c>$expire</c> are stamped from (tests pin it).</summary>
        internal static Func<long> Now = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static readonly Regex Id = new Regex("^[0-9a-f]{64}$", RegexOptions.Compiled);

        /// <summary>sha256 hex of a UTF-8 string, as the contract's <c>this.sha256</c>.</summary>
        public static string Sha256(string text)
        {
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(64);
            foreach (var b in digest) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string Iso(long ms) =>
            DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static JsonArray StrArray(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var v in values) array.Add(v);
            return array;
        }

        private static JsonObject Stream(string id)
        {
            var o = new JsonObject();
            o.Set("$stream", id);
            return o;
        }

        private static JsonObject Obj(string key, IJsonValue value)
        {
            var o = new JsonObject();
            o.Set(key, value);
            return o;
        }

        /// <summary>What a guardian signs for the carried keys: sha256 of the JSON of the list, sorted (UTF-16 order, as JS).</summary>
        public static string CarryKeysHash(IEnumerable<string> carryKeys) =>
            Sha256(CanonicalJson.Stringify(StrArray(carryKeys.OrderBy(k => k, StringComparer.Ordinal))));

        private static VarnirException Refuse(string message) => new VarnirException(VarnirErrorCode.Validation, message);

        private static void RequireId(string value, string what)
        {
            if (value is null || !Id.IsMatch(value)) throw Refuse($"{what} must be a Varnir identity or stream id (64 lower-case hex).");
        }

        private static void GuardianSet(string method, string owner, IReadOnlyList<string> guardians, int threshold)
        {
            if (guardians.Count < MinGuardians || guardians.Count > MaxGuardians)
            {
                throw Refuse($"{method} needs {MinGuardians} to {MaxGuardians} guardians.");
            }
            for (var i = 0; i < guardians.Count; i++)
            {
                var g = guardians[i];
                RequireId(g, $"{method}: each guardian");
                if (IndexOf(guardians, g) != i) throw Refuse($"{method}: guardian {g} is listed twice.");
                if (g == owner) throw Refuse($"{method}: an identity cannot be its own guardian.");
            }
            if (threshold < MinThreshold || threshold > guardians.Count - 1)
            {
                throw Refuse($"{method}: the threshold must be a whole number from {MinThreshold} to {guardians.Count - 1} (the guardian count minus 1).");
            }
        }

        private static int IndexOf(IReadOnlyList<string> list, string value)
        {
            for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
            return -1;
        }

        private static void RequirePayerAndTarget(string method, string payer, string target)
        {
            RequireId(target, $"{method}: the identity being recovered");
            RequireId(payer, $"{method}: the payer");
            if (payer == target) throw Refuse($"{method}: the payer must be a different identity from the one being recovered.");
        }

        private static JsonObject GuardianSetInput(string owner, IReadOnlyList<string> guardians, int threshold)
        {
            var o = Stream(owner);
            o.Set("scheme", Scheme);
            o.Set("guardians", StrArray(guardians));
            o.Set("threshold", (long)threshold);
            return Obj("owner", o);
        }

        // ── inputs, one per entry ─────────────────────────────────────────────

        /// <summary><c>setup</c>, signed by the owner's single stake-100 key.</summary>
        public static JsonObject SetupInput(string owner, IEnumerable<string> guardians, int threshold)
        {
            var list = guardians.ToList();
            GuardianSet("setupRecovery", owner, list, threshold);
            return GuardianSetInput(owner, list, threshold);
        }

        /// <summary><c>update</c>, signed by the owner: a new guardian set, applied after 48 hours.</summary>
        public static JsonObject UpdateInput(string owner, IEnumerable<string> guardians, int threshold)
        {
            var list = guardians.ToList();
            GuardianSet("updateRecovery", owner, list, threshold);
            return GuardianSetInput(owner, list, threshold);
        }

        /// <summary><c>update</c> with <c>revert: true</c>: drops a staged change.</summary>
        public static JsonObject UpdateRevertInput(string owner)
        {
            var o = Stream(owner);
            o.Set("revert", true);
            return Obj("owner", o);
        }

        /// <summary><c>disable</c>, signed by the owner: turns recovery off after 48 hours.</summary>
        public static JsonObject DisableInput(string owner) => Obj("owner", Stream(owner));

        /// <summary><c>acknowledge</c>, signed by the guardian: bound to the owner's config version and the umid that made it.</summary>
        public static RecoveryIo AcknowledgeInput(string guardian, string owner, int configVersion, string setupUmid)
        {
            var g = Stream(guardian);
            g.Set("domain", DomainAcknowledge);
            g.Set("owner", owner);
            g.Set("configVersion", (long)configVersion);
            g.Set("setupUmid", setupUmid);
            return new RecoveryIo(Obj("guardian", g), Obj("owner", Stream(owner)));
        }

        /// <summary>
        /// <c>bond</c>, signed by the payer: holds <paramref name="credits"/> for a recovery of <paramref name="target"/> by
        /// the key <paramref name="newPublicKey"/> (on-wire form; the hold is bound to its sha256). <c>notAfter</c> is 55
        /// minutes from <paramref name="now"/>.
        /// </summary>
        public static JsonObject BondInput(string payer, string newPublicKey, string target, long credits, long now)
        {
            RequirePayerAndTarget("bondRecovery", payer, target);
            if (credits < BondMinCredits || credits > BondMaxCredits)
            {
                throw Refuse($"bondRecovery: the bond must be a whole number of credits from {BondMinCredits} to {BondMaxCredits}; got {credits.ToString(CultureInfo.InvariantCulture)}.");
            }
            if (string.IsNullOrEmpty(newPublicKey)) throw Refuse("bondRecovery: give the recovery's new public key.");
            var p = Stream(payer);
            p.Set("domain", DomainBond);
            p.Set("keyHash", Sha256(newPublicKey));
            p.Set("target", target);
            p.Set("credits", credits);
            p.Set("notAfter", now + BondHoldMs - 5 * 60 * 1000);
            return Obj("payer", p);
        }

        /// <summary><c>releaseBond</c>, signed by the payer: gives an untaken bond hold back.</summary>
        public static JsonObject ReleaseBondInput(string payer) => Obj("payer", Stream(payer));

        /// <summary><c>start</c>, self-signed by the new key (<c>$selfsign</c>, signature under <c>otk</c>), naming the payer whose hold it takes.</summary>
        public static RecoveryIo StartInput(string newPublicKey, string type, string target, string payer, IEnumerable<string>? carryKeys = null)
        {
            RequirePayerAndTarget("startRecovery", payer, target);
            var otk = new JsonObject();
            otk.Set("publicKey", newPublicKey);
            otk.Set("type", type);
            otk.Set("target", target);
            otk.Set("carryKeys", StrArray(carryKeys ?? Array.Empty<string>()));
            var o = Obj("target", Stream(target));
            o.Set("payer", Stream(payer));
            return new RecoveryIo(Obj("otk", otk), o);
        }

        /// <summary>
        /// <c>approve</c>, signed by the guardian. <paramref name="newPublicKey"/> is the record's <c>newKey.public</c>,
        /// <paramref name="epoch"/> the guardian's withdraw count on the record (<see cref="EpochOf"/>); the statement
        /// expires <see cref="StatementTtlMs"/> after <paramref name="now"/>.
        /// </summary>
        public static RecoveryApproval ApproveInput(
            string guardian, string record, string newPublicKey, string target, IEnumerable<string> carryKeys, int epoch, long now)
        {
            var newKey = Sha256(newPublicKey);
            var carry = CarryKeysHash(carryKeys);
            var expiresAt = Iso(now + StatementTtlMs);
            var g = Stream(guardian);
            g.Set("domain", DomainApprove);
            g.Set("record", record);
            g.Set("newKey", newKey);
            g.Set("target", target);
            g.Set("carryKeys", carry);
            g.Set("epoch", (long)epoch);
            g.Set("expiresAt", expiresAt);
            var signed = new JsonArray();
            signed.Add(guardian);
            signed.Add(DomainApprove);
            signed.Add(record);
            signed.Add(newKey);
            signed.Add(target);
            signed.Add(carry);
            signed.Add((long)epoch);
            signed.Add(expiresAt);
            var o = Obj("record", Stream(record));
            o.Set("target", Stream(target));
            return new RecoveryApproval(Obj("guardian", g), o, Sha256(CanonicalJson.Stringify(signed)));
        }

        /// <summary><c>cancel</c> (the owner's veto), signed by the target's single stake-100 key.</summary>
        public static RecoveryIo CancelInput(string owner, string record) =>
            new RecoveryIo(Obj("owner", Stream(owner)), Obj("record", Stream(record)));

        /// <summary><c>finalize</c>, signed by the new key on the record stream, once <c>finalAt</c> has passed.</summary>
        public static RecoveryIo FinalizeInput(string record, string target) =>
            new RecoveryIo(Obj("record", Stream(record)), Obj("target", Stream(target)));

        /// <summary><c>expire</c>, signed by the new key on the record stream, once a record awaiting approvals is past <c>expiresAt</c>.</summary>
        public static RecoveryIo ExpireInput(string record, string target) => FinalizeInput(record, target);

        /// <summary>One unsigned Varnir.Recovery transaction body, fields in the order the drill sends them. <paramref name="contract"/> is <c>&lt;id&gt;@&lt;version&gt;</c>.</summary>
        public static JsonObject TxBody(string contract, string ns, string entry, JsonObject i, JsonObject? o, long expire)
        {
            var tx = new JsonObject();
            tx.Set("$namespace", ns);
            tx.Set("$contract", contract);
            tx.Set("$entry", entry);
            tx.Set("$expire", expire);
            tx.Set("$i", i);
            if (o != null) tx.Set("$o", o);
            return tx;
        }

        // ── what the ledger stores ─────────────────────────────────────────────

        internal static IReadOnlyList<string> Strings(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : (IReadOnlyList<string>)Array.Empty<string>();

        /// <summary>JavaScript's <c>Number.isInteger</c>: the whole value, or null.</summary>
        internal static long? WholeNumber(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Number) return null;
            var d = value.GetDouble();
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Floor(d) != d) return null;
            return value.TryGetInt64(out var l) ? l : (long)d;
        }

        internal static long? WholeNumber(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) ? WholeNumber(v) : null;

        /// <summary>JavaScript truthiness of a JSON value: an object or array is always true.</summary>
        private static bool Truthy(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var v)) return false;
            switch (v.ValueKind)
            {
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.Number:
                    var d = v.GetDouble();
                    return d != 0 && !double.IsNaN(d);
                case JsonValueKind.String:
                    return v.GetString()!.Length > 0;
                default:
                    return false;
            }
        }

        /// <summary>Whether <paramref name="config"/> (an identity's <c>recovery</c> block) is a guardian configuration the current contract accepts.</summary>
        public static bool IsConfigured(JsonElement? config) =>
            config is JsonElement c && c.ValueKind == JsonValueKind.Object && Json.StrictStr(c, "scheme") == Scheme &&
            c.TryGetProperty("guardians", out var g) && g.ValueKind == JsonValueKind.Array;

        /// <summary>
        /// The configuration in force at <paramref name="now"/>, as the contract's <c>effective()</c> reads it: a staged
        /// change whose <c>effectiveAt</c> has passed is applied (unless a recovery is active), starting a new version
        /// with no acknowledgements. An acknowledgement must name this version and its <c>setupUmid</c>.
        /// </summary>
        public static JsonElement? EffectiveConfig(JsonElement? config, long now)
        {
            if (config is not JsonElement c || c.ValueKind == JsonValueKind.Null || c.ValueKind == JsonValueKind.Undefined) return null;
            if (!IsConfigured(c) || !Truthy(c, "pending") || Truthy(c, "active")) return c;
            var pending = c.GetProperty("pending");
            if (pending.ValueKind == JsonValueKind.Object && Json.StrictStr(pending, "effectiveAt") is string at &&
                DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) &&
                now < when.ToUnixTimeMilliseconds())
            {
                return c;
            }
            var basis = new Nodes.JsonObject
            {
                ["version"] = (WholeNumber(c, "version") ?? 0) + 1,
            };
            if (Truthy(c, "lastClosedAt")) basis["lastClosedAt"] = Nodes.JsonNode.Parse(c.GetProperty("lastClosedAt").GetRawText());
            if (pending.ValueKind == JsonValueKind.Object && pending.TryGetProperty("disable", out var disable) && disable.ValueKind == JsonValueKind.True)
            {
                return ToElement(basis);
            }
            if (pending.ValueKind != JsonValueKind.Object || !pending.TryGetProperty("guardians", out var guardians) ||
                guardians.ValueKind != JsonValueKind.Array || WholeNumber(pending, "threshold") is null)
            {
                var copy = (Nodes.JsonObject)Nodes.JsonNode.Parse(c.GetRawText())!;
                copy.Remove("pending");
                return ToElement(copy);
            }
            basis["scheme"] = Scheme;
            basis["guardians"] = Nodes.JsonNode.Parse(guardians.GetRawText());
            basis["threshold"] = Nodes.JsonNode.Parse(pending.GetProperty("threshold").GetRawText());
            basis["guardianCount"] = guardians.GetArrayLength();
            if (pending.TryGetProperty("umid", out var umid)) basis["setupUmid"] = Nodes.JsonNode.Parse(umid.GetRawText());
            basis["acks"] = new Nodes.JsonObject();
            return ToElement(basis);
        }

        private static JsonElement ToElement(Nodes.JsonNode node)
        {
            using var doc = JsonDocument.Parse(node.ToJsonString());
            return doc.RootElement.Clone();
        }

        /// <summary>Guardians that acknowledged the configuration's current version (a wallet shows "protected" only at threshold).</summary>
        public static IReadOnlyList<string> AcknowledgedGuardians(JsonElement? config)
        {
            if (!IsConfigured(config)) return Array.Empty<string>();
            var c = config!.Value;
            var hasAcks = c.TryGetProperty("acks", out var acks) && acks.ValueKind == JsonValueKind.Object;
            var hasVersion = c.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number;
            return Strings(c, "guardians").Where(g =>
                hasAcks && hasVersion && acks.TryGetProperty(g, out var a) && a.ValueKind == JsonValueKind.Number &&
                a.GetDouble() == version.GetDouble()).ToList();
        }

        /// <summary>Whether at least <c>threshold</c> guardians acknowledged the current version.</summary>
        public static bool IsProtected(JsonElement? config)
        {
            if (!IsConfigured(config)) return false;
            var c = config!.Value;
            if (!c.TryGetProperty("threshold", out var t) || t.ValueKind != JsonValueKind.Number) return false;
            return AcknowledgedGuardians(c).Count >= t.GetDouble();
        }

        /// <summary>The epoch a guardian's next approval must name: its withdraw count on the record, absent or malformed = 0.</summary>
        public static int EpochOf(JsonElement? record, string guardian)
        {
            if (record is not JsonElement r || r.ValueKind != JsonValueKind.Object) return 0;
            if (!r.TryGetProperty("withdrawals", out var w) || w.ValueKind != JsonValueKind.Object) return 0;
            var n = WholeNumber(w, guardian);
            return n is long v && v > 0 ? (int)v : 0;
        }

        /// <summary>How a bond of <paramref name="credits"/> is split when the recovery completes.</summary>
        public static RecoveryBondSplit BondSplit(long credits)
        {
            var refund = credits * BondRefundPercent / 100;
            return new RecoveryBondSplit(refund, credits - refund);
        }

        // ── the contract's refusals, in plain words ────────────────────────────

        /// <summary>In recovery.ts RECOVERY_REFUSALS order; the first matching kind wins. Pinned by the vectors' <c>refusalTable</c>.</summary>
        public static readonly IReadOnlyList<RecoveryRefusalKind> Refusals = new[]
        {
            new RecoveryRefusalKind("alreadySetUp", new[] { "Recovery setup - already set up" }, "Recovery is already set up on this identity. Change the guardians with an update instead."),
            new RecoveryRefusalKind("notSetUp", new[] { "recovery is not set up" }, "Recovery is not set up on this identity."),
            new RecoveryRefusalKind("emailedCodeConfig", new[] { "emailed-code guardians are no longer supported" }, "This identity still has the old email guardians, which no longer work. The owner must set up guardian identities."),
            new RecoveryRefusalKind("emailRefused", new[] { "email fields are refused" }, "Guardians are Varnir identities. An email address is never accepted."),
            new RecoveryRefusalKind("invalidGuardianSet", new[] { "Recovery setup - between", "Recovery setup - each guardian", "Recovery setup - duplicate guardian", "Recovery setup - the owner cannot guard itself", "Recovery setup - threshold must be", "Recovery setup - scheme must be", "Recovery setup - unknown field" }, "Choose 3 to 10 different guardian identities, not your own, and a threshold from 2 to the number of guardians minus 1."),
            new RecoveryRefusalKind("guardianNotEligible", new[] { "Recovery - guardian " }, "One of the guardians cannot act as a guardian (not an ordinary identity with one owner key, recovered, frozen or a Varnir service). Choose another."),
            new RecoveryRefusalKind("guardianKey", new[] { "a guardian signs with its single stake-100 owner key alone" }, "A guardian must sign with its own owner key. Agent, scoped and co-sign keys can't."),
            new RecoveryRefusalKind("ownerKey", new[] { "Recovery cancel - requires the identity's single live stake-100 owner key", "Recovery - requires the identity's stake-100 owner key" }, "Only the identity's owner key can do this."),
            new RecoveryRefusalKind("recoveryActive", new[] { "a recovery is already active on this identity", "refused while a recovery is active" }, "A recovery is already in progress on this identity."),
            new RecoveryRefusalKind("cooldown", new[] { "cooldown: wait 24h" }, "A recovery closed less than 24 hours ago. Try again after the 24-hour cooldown."),
            new RecoveryRefusalKind("frozen", new[] { "Identity frozen - a social recovery is in its 48h waiting period" }, "This identity is frozen while a recovery is in its 48-hour wait."),
            new RecoveryRefusalKind("configChanged", new[] { "Recovery acknowledge - the configuration is now version", "Recovery acknowledge - setupUmid does not name" }, "The owner's guardian list has changed. Read it again and acknowledge the current version."),
            new RecoveryRefusalKind("alreadyAcknowledged", new[] { "already acknowledged at this version" }, "You have already acknowledged this guardian list."),
            new RecoveryRefusalKind("notGuardian", new[] { "Recovery approve - not a guardian of this recovery", "Recovery acknowledge - not a guardian of this identity" }, "This identity is not one of the guardians."),
            new RecoveryRefusalKind("noBondConfigured", new[] { "Recovery bond - no bond amount is configured", "Recovery start - recovery is not configured (no bond amount)" }, "Recovery is not open on this network yet: no bond amount is set."),
            new RecoveryRefusalKind("bondAmountChanged", new[] { "Recovery bond - the bond in force is", "Recovery start - the payer's bond is not the" }, "The bond amount has changed. Read it again; release the old hold if there is one, then bond again."),
            new RecoveryRefusalKind("bondRequestExpired", new[] { "Recovery bond - the signed request has expired", "Recovery bond - notAfter is too far ahead" }, "The bond request expired before it reached the ledger. Sign it again."),
            new RecoveryRefusalKind("bondHoldOpen", new[] { "a bond hold is already open" }, "The payer already holds a bond. Release it before holding another."),
            new RecoveryRefusalKind("bondKeyUsed", new[] { "a recovery already took a bond for that key" }, "A recovery already used a bond for this key. Make a fresh key."),
            new RecoveryRefusalKind("noBondHold", new[] { "the payer holds no recovery bond", "Recovery releaseBond - no bond hold is open" }, "The payer holds no bond. The payer must hold the bond before the recovery starts."),
            new RecoveryRefusalKind("bondMismatch", new[] { "the payer's bond is bound to another key", "the payer's bond is bound to another target" }, "The payer's bond is for another key or another identity. Release it and bond again."),
            new RecoveryRefusalKind("bondHoldExpired", new[] { "the payer's bond hold has expired" }, "The payer's bond hold has expired (it lasts one hour). Release it and bond again."),
            new RecoveryRefusalKind("payerIsTarget", new[] { "the payer cannot be the identity being recovered" }, "The payer must be a different identity from the one being recovered."),
            new RecoveryRefusalKind("memberPayer", new[] { "the payer belongs to a tenancy; only a hub identity can pay a recovery bond" }, "The payer belongs to a tenancy. Only a Varnir identity outside a tenancy can pay a recovery bond."),
            new RecoveryRefusalKind("notEnoughCredits", new[] { "Credits - not enough credits" }, "The payer does not have enough credits for the bond."),
            new RecoveryRefusalKind("keyHasIdentity", new[] { "that key already has an identity" }, "This key already has an identity. Make a fresh key for the recovery and never onboard it."),
            new RecoveryRefusalKind("carryKeys", new[] { "Recovery start - carryKeys" }, "The keys to carry over are not valid: name only the identity's own non-owner keys, including every co-sign key and the treasury key."),
            new RecoveryRefusalKind("statementExpired", new[] { "the signed statement has expired", "expiresAt is more than 1 hour ahead", "expiresAt must be an ISO time" }, "The signed statement expired before it reached the ledger. Sign it again."),
            new RecoveryRefusalKind("alreadyApproved", new[] { "Recovery approve - this guardian already approved" }, "This guardian has already approved this recovery."),
            new RecoveryRefusalKind("sameSigningKey", new[] { "that signing key already approved for another guardian" }, "The same key already approved as another guardian. Each guardian must use its own key."),
            new RecoveryRefusalKind("oldEpoch", new[] { "Recovery approve - the statement names epoch" }, "This approval was signed before the guardian withdrew. Sign a new approval."),
            new RecoveryRefusalKind("statementMismatch", new[] { "the statement names another record", "the statement or $o.target names another target", "the statement names another new key", "the statement names other carried keys", "the statement names another approval", "$o.owner is not the identity named in the statement" }, "The signed statement does not match the recovery on the ledger. Read the recovery again and sign afresh."),
            new RecoveryRefusalKind("notAwaiting", new[] { "the threshold is met; only the owner's cancel can stop this recovery now" }, "Enough guardians have approved. Only the owner can stop this recovery now."),
            new RecoveryRefusalKind("noApproval", new[] { "this guardian has no approval to withdraw" }, "This guardian has no approval to withdraw."),
            new RecoveryRefusalKind("sessionExpired", new[] { "session expired; submit an expire transaction" }, "This recovery has passed its 7 days and can only be closed as expired."),
            new RecoveryRefusalKind("notExpired", new[] { "Recovery expire - not expired" }, "This recovery has not expired yet."),
            new RecoveryRefusalKind("notWaiting", new[] { "Recovery finalize - record is not waiting" }, "This recovery is not in its waiting period, so it cannot be completed."),
            new RecoveryRefusalKind("finalAtNotReached", new[] { "Recovery finalize - finalAt has not been reached" }, "The 48-hour wait has not ended yet."),
            new RecoveryRefusalKind("recordNotOpen", new[] { "record is not open", "is not a guardian-key recovery record", "Recovery - not this identity's active recovery" }, "This recovery is closed or is not the active recovery of that identity."),
            new RecoveryRefusalKind("removedEntry", new[] { "was removed with the emailed codes" }, "Emailed recovery codes are gone. Guardians approve with their own Varnir keys."),
        };

        /// <summary>The plain reason for a Varnir.Recovery refusal, or null when <paramref name="message"/> is not one.</summary>
        public static RecoveryRefusal? RecoveryRefusal(string? message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            var r = Refusals.FirstOrDefault(k => k.Match.Any(m => message!.Contains(m)));
            return r is null ? null : new RecoveryRefusal(r.Kind, r.Reason, message!);
        }

        /// <summary><see cref="RecoveryRefusal(string?)"/> of the error the client threw.</summary>
        public static RecoveryRefusal? RecoveryRefusal(Exception? error) => RecoveryRefusal(error?.Message);
    }

    public sealed partial class VarnirClient
    {
        private const string RecoveryRecordStreamName = "recovery";

        private static string RequireRecoveryContract(NetworkConfig config, string action)
        {
            if (!config.Contracts.TryGetValue("recovery", out var id) || string.IsNullOrEmpty(id))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{action} needs the Varnir.Recovery contract id, which this network's config does not carry. " +
                    "Pass it in the config's contracts as 'recovery' when constructing the client.");
            }
            return id;
        }

        /// <summary>
        /// Signs a Varnir.Recovery transaction with this client's key, keyed by <paramref name="sigKey"/>, and sends it to
        /// the ledger nodes as <c>{$tx, $sigs}</c> (or <c>{$selfsign, $tx, $sigs}</c>), the reference's order.
        /// </summary>
        private async Task<string> SendRecoveryTxAsync(
            string action, string entry, JsonObject i, JsonObject? o, CancellationToken ct, string? sigKey = null, bool selfSign = false)
        {
            var contract = NetworkConfig.WithVersionWildcard(RequireRecoveryContract(Config, action));
            var key = RequireKey(action);
            var tx = SocialRecovery.TxBody(contract, Config.Namespace, entry, i, o, SocialRecovery.Now() + Transactions.LedgerTxTtlMs);
            var signature = Signing.SignPayload(Transactions.Canonical(tx), key);
            var sigs = new JsonObject();
            sigs.Set(sigKey ?? Identity, signature);
            var envelope = new JsonObject();
            if (selfSign) envelope.Set("$selfsign", true);
            envelope.Set("$tx", tx);
            envelope.Set("$sigs", sigs);
            var response = await SendEntryAsync(Transactions.Canonical(envelope), null, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                $"The ledger accepted the {action} but returned no transaction id to track it by.");
        }

        /// <summary>
        /// Agreeing ledger nodes a recovery read needs: at least 2, with no testnet exception and never the gateway
        /// fallback. Only <c>allowSingleNodeRecoveryReads</c> (a private dev/test ledger) lowers it to the client's quorum.
        /// </summary>
        private int RecoveryQuorum => _allowSingleNodeRecoveryReads ? _nodeReadQuorum : Math.Max(_nodeReadQuorum, 2);

        /// <summary>
        /// One stream's state from <see cref="RecoveryQuorum"/> agreeing ledger nodes, or null when they agree it does not
        /// exist. Throws a retryable NodeUnreachable when the nodes cannot be read or do not agree, and Validation when
        /// fewer nodes are configured than the agreement needs.
        /// </summary>
        private async Task<JsonElement?> ReadRecoveryStreamAsync(string action, string id, CancellationToken ct)
        {
            var need = RecoveryQuorum;
            var have = Config.LedgerNodes.Count;
            if (have < need)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"{action}: give at least {need} ledger nodes (recovery reads need {need} agreeing nodes; " +
                    $"allowSingleNodeRecoveryReads = true is only for a private dev/test ledger). Got {have}.");
            }
            var reads = await NodeReads.ReadStreamsAsync(RawHttp, Config.LedgerNodes, new[] { id }, need, NodeReadTimeout, ct)
                .ConfigureAwait(false);
            var read = reads[id];
            if (!read.Ok)
            {
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"{action} could not read {id} from {need} agreeing ledger nodes, so nothing was sent: {read.Reason}");
            }
            return read.Doc;
        }

        /// <summary>A recovery record of the current contract, or null for anything else (a missing stream, an emailed-code record, no target).</summary>
        private static RecoveryRecord? AsRecoveryRecord(string id, JsonElement? doc)
        {
            if (doc is not JsonElement d || d.ValueKind != JsonValueKind.Object || Json.StrictStr(d, "scheme") != SocialRecovery.Scheme) return null;
            if (string.IsNullOrEmpty(Json.StrictStr(d, "target"))) return null;
            if (!d.TryGetProperty("guardians", out var g) || g.ValueKind != JsonValueKind.Array) return null;
            var state = (Nodes.JsonObject)Nodes.JsonNode.Parse(d.GetRawText())!;
            state.Remove("_id");
            state.Remove("_rev");
            using var parsed = JsonDocument.Parse(state.ToJsonString());
            return new RecoveryRecord(id, parsed.RootElement);
        }

        private async Task<RecoveryRecord> RequireRecoveryRecordAsync(string action, string recordId, CancellationToken ct) =>
            AsRecoveryRecord(recordId, await ReadRecoveryStreamAsync(action, recordId, ct).ConfigureAwait(false))
            ?? throw new VarnirException(VarnirErrorCode.NotFound, $"{action}: {recordId} is not a guardian-key recovery record on the ledger.");

        private async Task<RecoveryRecord> RequireOwnRecoveryAsync(string action, CancellationToken ct) =>
            AsRecoveryRecord(Identity, await ReadRecoveryStreamAsync(action, Identity, ct).ConfigureAwait(false))
            ?? throw new VarnirException(VarnirErrorCode.NotFound, $"No recovery record found for {Identity} - was this client built from StartRecoveryAsync?");

        /// <summary>
        /// Turns social recovery on for this identity, at once: 3 to 10 guardian identity ids and a threshold from 2 to
        /// the guardian count minus 1. Signed with this identity's owner key. Refused by the contract when recovery is
        /// already set up (use <see cref="UpdateRecoveryAsync"/>) or a recovery is active. Each guardian should then
        /// <see cref="AcknowledgeGuardianAsync"/>; a wallet shows the identity as protected only once <c>threshold</c> of
        /// them have (<see cref="SocialRecovery.IsProtected"/>). Returns the umid.
        /// </summary>
        public Task<string> SetupRecoveryAsync(IEnumerable<string> guardians, int threshold, CancellationToken ct = default) =>
            SendRecoveryTxAsync("setupRecovery", "setup", SocialRecovery.SetupInput(Identity, guardians, threshold), null, ct);

        /// <summary>Stages a new guardian set, applied 48 hours later. The new version needs fresh acknowledgements. Refused while a recovery is active. Returns the umid.</summary>
        public Task<string> UpdateRecoveryAsync(IEnumerable<string> guardians, int threshold, CancellationToken ct = default) =>
            SendRecoveryTxAsync("updateRecovery", "update", SocialRecovery.UpdateInput(Identity, guardians, threshold), null, ct);

        /// <summary>Drops a staged <see cref="UpdateRecoveryAsync"/> change (the reference's <c>updateRecovery({revert: true})</c>). Returns the umid.</summary>
        public Task<string> RevertRecoveryUpdateAsync(CancellationToken ct = default) =>
            SendRecoveryTxAsync("updateRecovery", "update", SocialRecovery.UpdateRevertInput(Identity), null, ct);

        /// <summary>Stages turning recovery off, applied 48 hours later. Refused while a recovery is active. Returns the umid.</summary>
        public Task<string> DisableRecoveryAsync(CancellationToken ct = default) =>
            SendRecoveryTxAsync("disableRecovery", "disable", SocialRecovery.DisableInput(Identity), null, ct);

        /// <summary>
        /// The owner's veto: cancels this identity's active recovery at any point while it is open, during the 48-hour
        /// wait too. The bond is burnt. Needs this identity's single live owner key. Returns the umid.
        /// </summary>
        public Task<string> CancelRecoveryAsync(string recordId, CancellationToken ct = default)
        {
            var c = SocialRecovery.CancelInput(Identity, recordId);
            return SendRecoveryTxAsync("cancelRecovery", "cancel", c.I, c.O, ct);
        }

        /// <summary>
        /// As a guardian of <paramref name="owner"/>: "I agree to guard this identity at its current guardian list". Reads
        /// the owner's configuration in force from the ledger nodes and signs its version and the umid of the setup or
        /// update that made it. NotFound when <paramref name="owner"/> has no guardian configuration, Validation when this
        /// identity is not one of its guardians. <paramref name="expectedVersion"/> / <paramref name="expectedSetupUmid"/>
        /// (both or neither): the version a person was shown; a list that changed since is refused (Validation) rather
        /// than acknowledged unseen.
        /// </summary>
        public async Task<string> AcknowledgeGuardianAsync(
            string owner, int? expectedVersion = null, string? expectedSetupUmid = null, CancellationToken ct = default)
        {
            if ((expectedVersion is null) != (expectedSetupUmid is null))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "acknowledgeGuardian: give expectedVersion and expectedSetupUmid together, or neither.");
            }
            var doc = await ReadRecoveryStreamAsync("acknowledgeGuardian", owner, ct).ConfigureAwait(false);
            JsonElement? block = doc is JsonElement d && d.ValueKind == JsonValueKind.Object &&
                d.TryGetProperty("recovery", out var r) && r.ValueKind == JsonValueKind.Object ? r : (JsonElement?)null;
            var config = SocialRecovery.EffectiveConfig(block, SocialRecovery.Now());
            var setupUmid = config is JsonElement cfg && cfg.ValueKind == JsonValueKind.Object ? Json.StrictStr(cfg, "setupUmid") : null;
            if (!SocialRecovery.IsConfigured(config) || setupUmid is null)
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"acknowledgeGuardian: {owner} has no guardian configuration on the ledger.");
            }
            if (!SocialRecovery.Strings(config!.Value, "guardians").Contains(Identity))
            {
                throw new VarnirException(VarnirErrorCode.Validation, $"acknowledgeGuardian: {Identity} is not a guardian of {owner}.");
            }
            var version = (int)(SocialRecovery.WholeNumber(config.Value, "version") ?? 0);
            if (expectedVersion is int ev && (ev != version || expectedSetupUmid != setupUmid))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"acknowledgeGuardian: {owner}'s guardian list changed since it was shown (now version {version}); nothing was sent. Review it again.");
            }
            var a = SocialRecovery.AcknowledgeInput(Identity, owner, version, setupUmid);
            return await SendRecoveryTxAsync("acknowledgeGuardian", "acknowledge", a.I, a.O, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The bond in force (credits) from Varnir.Recovery's contract data, read from every configured ledger node: the
        /// answer MORE THAN HALF of them give (an amount, or "none set"). null means more than half agree no amount is set
        /// (recovery not open on this network). When no answer has that majority it throws a retryable NodeUnreachable;
        /// one node's answer is never enough on its own.
        /// </summary>
        public async Task<long?> GetRecoveryBondAsync(CancellationToken ct = default)
        {
            var dataId = RequireRecoveryContract(Config, "getRecoveryBond") + ":data";
            var body = new Nodes.JsonObject { ["$streams"] = new Nodes.JsonArray(dataId) }.ToJsonString();
            var nodes = Config.LedgerNodes;
            var replies = await Task.WhenAll(nodes.Select(async node =>
            {
                try { return (await NodeReads.AskNodeAsync(RawHttp, node, body, NodeReadTimeout, ct).ConfigureAwait(false)).Reply; }
                catch (Exception) when (!ct.IsCancellationRequested) { return null; }
            })).ConfigureAwait(false);
            var votes = new List<(long? Answer, int Count)>();
            foreach (var reply in replies)
            {
                if (reply is null) continue;
                long? answer = null;
                foreach (var d in reply)
                {
                    if (d.ValueKind != JsonValueKind.Object || Json.StrictStr(d, "_id") != dataId) continue;
                    if (d.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) answer = SocialRecovery.WholeNumber(data, "bondCredits");
                    break;
                }
                var at = votes.FindIndex(v => v.Answer == answer);
                if (at < 0) votes.Add((answer, 1));
                else votes[at] = (answer, votes[at].Count + 1);
            }
            foreach (var (answer, count) in votes) if (count * 2 > nodes.Count) return answer;
            throw new VarnirException(
                VarnirErrorCode.NodeUnreachable,
                $"getRecoveryBond: no answer from more than half of the {nodes.Count} ledger nodes.");
        }

        /// <summary>
        /// As the PAYER (this identity, a hub identity holding the credits): holds the bond for a recovery of
        /// <paramref name="target"/> by the key <paramref name="newPublicKey"/> (the hold is bound to its hash).
        /// <paramref name="credits"/> defaults to the bond in force (<see cref="GetRecoveryBondAsync"/>). The hold lasts one
        /// hour; <see cref="StartRecoveryAsync"/> naming this payer takes it. The whole bond is lost if the owner cancels or
        /// the recovery expires; 90% comes back to the recovered account if it completes. Returns the umid.
        /// </summary>
        public async Task<string> BondRecoveryAsync(string newPublicKey, string target, long? credits = null, CancellationToken ct = default)
        {
            var amount = credits ?? await GetRecoveryBondAsync(ct).ConfigureAwait(false)
                ?? throw new VarnirException(VarnirErrorCode.NotFound, "bondRecovery: no recovery bond amount is set on this network, so nothing was sent.");
            var wire = Keys.OnWirePublicKey(newPublicKey);
            return await SendRecoveryTxAsync(
                "bondRecovery", "bond", SocialRecovery.BondInput(Identity, wire, target, amount, SocialRecovery.Now()), null, ct).ConfigureAwait(false);
        }

        /// <summary>As the payer: gives an untaken bond hold back to this identity's credits. Returns the umid.</summary>
        public Task<string> ReleaseRecoveryBondAsync(CancellationToken ct = default) =>
            SendRecoveryTxAsync("releaseRecoveryBond", "releaseBond", SocialRecovery.ReleaseBondInput(Identity), null, ct);

        /// <summary>
        /// As a guardian (this identity): approves recovery <paramref name="recordId"/>. Reads the record from the ledger
        /// nodes and signs a statement naming the record, the hash of its new key, the target, the carried keys and this
        /// guardian's epoch; the statement expires 50 minutes after signing. Only approve after checking the new key's
        /// fingerprint with the person by phone or in person. Returns the umid.
        /// </summary>
        public async Task<string> ApproveRecoveryAsync(string recordId, CancellationToken ct = default)
        {
            var record = await RequireRecoveryRecordAsync("approveRecovery", recordId, ct).ConfigureAwait(false);
            if (!record.Guardians.Contains(Identity))
            {
                throw new VarnirException(VarnirErrorCode.Validation, $"approveRecovery: {Identity} is not a guardian of recovery {recordId}.");
            }
            var a = SocialRecovery.ApproveInput(
                Identity, recordId, record.NewPublicKey ?? "", record.Target, record.CarryKeys,
                SocialRecovery.EpochOf(record.Raw, Identity), SocialRecovery.Now());
            return await SendRecoveryTxAsync("approveRecovery", "approve", a.I, a.O, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The recovery record id and the new identity id a given public key would get, computed locally - no
        /// transaction, no network call. Mirrors <c>runStart</c>'s <c>newActivityStream("recovery", publicKey)</c> and
        /// <c>sha256(publicKey + "identity")</c> exactly.
        /// </summary>
        public static RecoveryIdsResult RecoveryIds(string publicKey)
        {
            var wire = Keys.OnWirePublicKey(publicKey);
            return new RecoveryIdsResult(SocialRecovery.Sha256(wire + RecoveryRecordStreamName), SocialRecovery.Sha256(wire + "identity"));
        }

        /// <summary>
        /// Starts a recovery of <paramref name="target"/> with a brand-new key (<paramref name="privateKey"/>), self-signed
        /// (<c>$selfsign</c>), taking the bond the <paramref name="payer"/> identity holds for this key
        /// (<see cref="BondRecoveryAsync"/>, first). Never onboard the recovery key: the contract refuses a key that already
        /// has an identity. Returns a client whose identity IS the record, the one <see cref="FinalizeRecoveryAsync"/> and
        /// <see cref="ExpireRecoveryAsync"/> are called from.
        /// </summary>
        /// <param name="privateKey">The NEW key's private half.</param>
        /// <param name="target">The identity being recovered.</param>
        /// <param name="payer">The identity holding the bond for this key.</param>
        /// <param name="carryKeys">
        /// Non-owner keys of <paramref name="target"/> (their <c>hash</c>, from <c>ListLedgerKeysAsync</c>) to keep on the
        /// recovered identity; every co-sign (stake-80) key and the treasury key must be included.
        /// </param>
        /// <param name="network">A known network name. Ignored when <paramref name="config"/> is given.</param>
        /// <param name="config">An explicit deployment.</param>
        /// <param name="http">An existing HttpClient to share.</param>
        /// <param name="ct">Cancellation.</param>
        public static async Task<RecoveryStart> StartRecoveryAsync(
            string privateKey, string target, string payer, IEnumerable<string>? carryKeys = null,
            string network = VarnirNetworks.Testnet, NetworkConfig? config = null, HttpClient? http = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(privateKey)) throw new ArgumentException("a private key is required", nameof(privateKey));
            var resolved = config ?? VarnirNetworks.Get(network);
            var keyType = Keys.KeyTypeOf(privateKey);
            var wire = Keys.OnWirePublicKey(Keys.IsPostQuantum(privateKey)
                ? Keys.PublicKeyOfPostQuantumPrivateKey(privateKey)
                : Signing.PublicKeyForPrivateKey(privateKey));
            var ids = RecoveryIds(wire);
            RequireRecoveryContract(resolved, "startRecovery");
            var s = SocialRecovery.StartInput(wire, keyType, target, payer, carryKeys);

            // Nothing on the ledger vouches for this key yet, so the transaction carries the public key inline and signs
            // for itself, as onboard does. The client below is the record's own.
            var client = new VarnirClient(ids.RecordId, config: resolved, privateKey: privateKey, http: http);
            try
            {
                var umid = await client.SendRecoveryTxAsync("startRecovery", "start", s.I, s.O, ct, sigKey: "otk", selfSign: true)
                    .ConfigureAwait(false);
                return new RecoveryStart(client, ids.RecordId, ids.NewIdentity, umid);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Completes the recovery once the 48-hour wait (<see cref="RecoveryRecord.FinalAt"/>) has passed: the account
        /// moves to the new identity derived from the new key, which also gets 90% of the bond, and the old identity is
        /// tombstoned. Called on the client <see cref="StartRecoveryAsync"/> returned. Work then continues from
        /// <c>NewIdentity</c>. Returns the umid.
        /// </summary>
        public async Task<string> FinalizeRecoveryAsync(CancellationToken ct = default)
        {
            var record = await RequireOwnRecoveryAsync("finalizeRecovery", ct).ConfigureAwait(false);
            var f = SocialRecovery.FinalizeInput(Identity, record.Target);
            return await SendRecoveryTxAsync("finalizeRecovery", "finalize", f.I, f.O, ct).ConfigureAwait(false);
        }

        /// <summary>Closes this recovery as expired once its 7-day session has passed without enough approvals. The bond is burnt. Returns the umid.</summary>
        public async Task<string> ExpireRecoveryAsync(CancellationToken ct = default)
        {
            var record = await RequireOwnRecoveryAsync("expireRecovery", ct).ConfigureAwait(false);
            var e = SocialRecovery.ExpireInput(Identity, record.Target);
            return await SendRecoveryTxAsync("expireRecovery", "expire", e.I, e.O, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The <c>recovery</c> block on an identity's state, as stored (<see cref="SocialRecovery.EffectiveConfig"/>
        /// applies a due staged change), read from 2 agreeing ledger nodes. Defaults to this client's own identity. null
        /// means the nodes agree there is none. A read that failed or on which the nodes disagree THROWS a retryable
        /// NodeUnreachable: "could not read" is never reported as "no recovery", so an owner cannot miss an active recovery.
        /// </summary>
        public async Task<RecoveryConfig?> GetRecoveryConfigAsync(string? identity = null, CancellationToken ct = default)
        {
            var doc = await ReadRecoveryStreamAsync("getRecoveryConfig", identity ?? Identity, ct).ConfigureAwait(false);
            return doc is JsonElement d && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("recovery", out var r) &&
                   r.ValueKind == JsonValueKind.Object
                ? new RecoveryConfig(r)
                : null;
        }

        /// <summary>
        /// A recovery record from 2 agreeing ledger nodes. null means the nodes agree <paramref name="recordId"/> is not a
        /// guardian-key recovery record. A read that failed or on which the nodes disagree THROWS a retryable
        /// NodeUnreachable, never null. Defaults to this client's own identity, the record id for a client built by
        /// <see cref="StartRecoveryAsync"/>.
        /// </summary>
        public async Task<RecoveryRecord?> GetRecoveryAsync(string? recordId = null, CancellationToken ct = default)
        {
            var id = recordId ?? Identity;
            return AsRecoveryRecord(id, await ReadRecoveryStreamAsync("getRecovery", id, ct).ConfigureAwait(false));
        }
    }
}
