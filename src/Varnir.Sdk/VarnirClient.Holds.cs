using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>What <see cref="VarnirClient.SpeedUpTransferAsync"/> reports.</summary>
    public sealed class SpeedUpResult
    {
        /// <summary>The speed-up transaction's umid.</summary>
        public string Umid { get; }

        /// <summary>Whether the code released the payment. A wrong code is not an error: this is false.</summary>
        public bool Released { get; }

        /// <summary>Wrong speed-up codes left before speed-up locks for good.</summary>
        public int AttemptsLeft { get; }

        internal SpeedUpResult(string umid, bool released, int attemptsLeft)
        {
            Umid = umid;
            Released = released;
            AttemptsLeft = attemptsLeft;
        }
    }

    /// <summary>What <see cref="VarnirClient.SetWithdrawalHoldAsync"/> reports.</summary>
    public sealed class WithdrawalHoldChange
    {
        /// <summary>The transaction's umid.</summary>
        public string Umid { get; }

        /// <summary>When the change takes effect (ISO): at once for on, 24 hours later for off.</summary>
        public string EffectiveAt { get; }

        internal WithdrawalHoldChange(string umid, string effectiveAt)
        {
            Umid = umid;
            EffectiveAt = effectiveAt;
        }
    }

    /// <summary>What <see cref="VarnirClient.LearnKnownAddressesAsync"/> reports.</summary>
    public sealed class LearnedAddresses
    {
        /// <summary>The last transaction's umid.</summary>
        public string Umid { get; }

        /// <summary>Every transaction's umid, one per batch of 20.</summary>
        public IReadOnlyList<string> Umids { get; }

        /// <summary>How many new recipients were learned.</summary>
        public int Added { get; }

        internal LearnedAddresses(string umid, IReadOnlyList<string> umids, int added)
        {
            Umid = umid;
            Umids = umids;
            Added = added;
        }
    }

    public sealed partial class VarnirClient
    {
        // New-recipient withdrawal hold (the new-recipient hold design): the
        // holdrelease / holdcancel / holdconfig / holdlearn entries of
        // Varnir.CryptoTransfer, signed by this identity: `$i.owner` first, the
        // acted-on hold stream on `$o.hold`, `$r` last, like `void`. The contract
        // is inert until its kill switch is on.

        /// <summary>
        /// NOT PINNED (no vector sees it): a send that reports a hold remembers it
        /// by umid, so a later <c>WaitForTransferAsync(umid)</c> given only the
        /// string still refuses with WITHDRAWAL_HELD. Speed-up (on release) and
        /// cancel forget it.
        /// <para>
        /// Bounded, for a long-running client: an entry goes when
        /// <c>WaitForTransferAsync</c> sees its hold released, when the hold is
        /// cancelled through this client, once it is older than a hold lasts
        /// (<see cref="WithdrawalHold.HoldMs"/>: the hold has ended by then), and
        /// oldest first past <see cref="KnownHoldsCap"/>. The list is in age order
        /// (oldest first); <see cref="_knownHolds"/> finds a umid's node and
        /// <see cref="_knownHoldUmids"/> maps a hold id back to its umid, so
        /// forgetting one is a direct lookup. All three change together under
        /// <see cref="_knownHoldsLock"/>.
        /// </para>
        /// </summary>
        internal readonly Dictionary<string, LinkedListNode<KnownHold>> _knownHolds =
            new Dictionary<string, LinkedListNode<KnownHold>>(StringComparer.Ordinal);

        internal readonly Dictionary<string, string> _knownHoldUmids = new Dictionary<string, string>(StringComparer.Ordinal);

        private readonly LinkedList<KnownHold> _knownHoldsByAge = new LinkedList<KnownHold>();

        internal readonly object _knownHoldsLock = new object();

        /// <summary>The most holds a client remembers at once; past it the oldest goes first.</summary>
        internal const int KnownHoldsCap = 1000;

        /// <summary>One remembered hold: its umid, the hold, and when it was remembered (ms since the epoch).</summary>
        internal sealed class KnownHold
        {
            internal string Umid { get; }
            internal TransferHold Hold { get; }
            internal long At { get; }

            internal KnownHold(string umid, TransferHold hold, long at)
            {
                Umid = umid;
                Hold = hold;
                At = at;
            }
        }

        /// <summary>Remembers a hold a send reported, by its umid, as the newest entry.</summary>
        internal void RememberHold(string umid, TransferHold hold, long? nowMs = null)
        {
            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_knownHoldsLock)
            {
                // Lazily, from the oldest: an entry older than a hold lasts names a hold that has ended by itself.
                while (_knownHoldsByAge.First is { } oldest && now - oldest.Value.At >= WithdrawalHold.HoldMs)
                {
                    ForgetUmidLocked(oldest.Value.Umid);
                }
                ForgetUmidLocked(umid); // re-inserted at the end, as the newest
                _knownHolds[umid] = _knownHoldsByAge.AddLast(new KnownHold(umid, hold, now));
                _knownHoldUmids[hold.Id] = umid;
                while (_knownHolds.Count > KnownHoldsCap)
                {
                    ForgetUmidLocked(_knownHoldsByAge.First!.Value.Umid);
                }
            }
        }

        /// <summary>The hold remembered for <paramref name="umid"/>, or null.</summary>
        private TransferHold? KnownHoldFor(string umid)
        {
            lock (_knownHoldsLock)
            {
                return _knownHolds.TryGetValue(umid, out var node) ? node.Value.Hold : null;
            }
        }

        /// <summary>Caller holds <see cref="_knownHoldsLock"/>.</summary>
        private void ForgetUmidLocked(string umid)
        {
            if (!_knownHolds.TryGetValue(umid, out var node)) return;
            _knownHolds.Remove(umid);
            _knownHoldsByAge.Remove(node);
            var holdId = node.Value.Hold.Id;
            if (_knownHoldUmids.TryGetValue(holdId, out var mapped) && mapped == umid) _knownHoldUmids.Remove(holdId);
        }

        internal void ForgetHold(string holdId)
        {
            lock (_knownHoldsLock)
            {
                if (_knownHoldUmids.TryGetValue(holdId, out var umid)) ForgetUmidLocked(umid);
            }
        }

        /// <summary>
        /// One stream's document off the gateways, or null for a not-found/error
        /// body or a body that is not JSON. Unlike <see cref="ReadStreamDocAsync"/>
        /// a failure to reach any gateway is THROWN, as the reference's read does.
        /// </summary>
        private async Task<JsonElement?> ReadStreamDocOrThrowAsync(string streamId, CancellationToken ct)
        {
            if (streamId.Contains(":volatile"))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "refusing to read a :volatile stream - those carry key material");
            }

            JsonElement document;
            try
            {
                document = await _transport
                    .GatewayGetAsync(Config.Gateways, "/console/stream/" + Uri.EscapeDataString(streamId), ct)
                    .ConfigureAwait(false);
            }
            catch (VarnirException error) when (error.InnerException is JsonException)
            {
                // A plain-text answer ("Stream not found") is not a document.
                return null;
            }

            if (document.ValueKind != JsonValueKind.Object) return null;
            if (document.TryGetProperty("notFound", out var notFound) && Truthy(notFound)) return null;
            if (document.TryGetProperty("error", out var error2) && Truthy(error2)) return null;
            return document;
        }

        /// <summary>
        /// Reads a held payment by its hold id (<see cref="TransferHold.Id"/>), or
        /// null when that stream carries no hold. <c>State</c> is <c>released</c>
        /// once <c>until</c> has passed, even though the ledger's own record still
        /// says held.
        /// </summary>
        public async Task<TransferHold?> GetTransferHoldAsync(string id, CancellationToken ct = default)
        {
            var doc = await ReadStreamDocOrThrowAsync(id, ct).ConfigureAwait(false);
            // The `hold` block on an `l1.presign` / `l2.hold` stream.
            if (doc is not { } document || !document.TryGetProperty("hold", out var hold) || !Truthy(hold)) return null;
            return WithdrawalHold.Parse(hold, id, WithdrawalHold.KindOfDoc(document));
        }

        /// <summary>Reads a hold for an action on it, refusing a missing or finished one with a typed error before anything is signed.</summary>
        private async Task<TransferHold> RequireActiveHoldAsync(string holdId, string action, CancellationToken ct)
        {
            var hold = await GetTransferHoldAsync(holdId, ct).ConfigureAwait(false);
            if (hold is null)
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"{holdId} is not a held payment on this network.");
            }
            if (hold.State != "held")
            {
                throw new VarnirException(
                    VarnirErrorCode.HoldNotActive,
                    $"{action}: hold {holdId} is no longer active - it was {(hold.State == "cancelled" ? "cancelled" : "released")}.");
            }
            return hold;
        }

        /// <summary>
        /// Whether this client's ledger key is the identity's OWNER key (stake
        /// 100). An owner key hashes to its identity
        /// (<see cref="Keys.ComputeIdentity"/>), which answers without a read;
        /// otherwise the authority list is checked, for an owner key that does
        /// not hash to the id.
        /// </summary>
        /// <remarks>NOT PINNED: the vectors only exercise the read path (their key does not hash to the identity).</remarks>
        private async Task<bool> SignsWithOwnerKeyAsync(string action, CancellationToken ct)
        {
            RequireKey(action);
            var own = OwnKeyPair()!;
            var wire = Keys.OnWirePublicKey(own.PublicKey);
            try
            {
                if (Keys.ComputeIdentity(wire) == Identity.ToLowerInvariant()) return true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Not hashable as a key: fall through to the authority list.
            }

            IReadOnlyList<LedgerKey> keys;
            try
            {
                keys = await ListLedgerKeysAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                keys = System.Array.Empty<LedgerKey>();
            }
            var match = keys.FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, wire));
            return match?.Stake == 100;
        }

        /// <summary>
        /// Signs and submits one hold entry against Varnir.CryptoTransfer as this identity; returns the response.
        /// <paramref name="entryTenant"/>: the entry writes a tenant's shard (a release naming <c>$o.tenant</c>), so it
        /// enters at that tenant family's node like every tenant write.
        /// </summary>
        private async Task<JsonElement> SubmitHoldTxAsync(
            string entry, string action, JsonObject inputs, JsonObject? outputs, JsonObject requests, CancellationToken ct,
            string? entryTenant = null)
        {
            RequireKey(action);
            var tx = new JsonObject();
            tx.Set("$contract", Config.ContractRef("cryptoTransfer"));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", entry);
            tx.Set("$i", inputs);
            if (outputs != null) tx.Set("$o", outputs);
            tx.Set("$r", requests);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(
                tx, Identity, false, ct, entryTenant is null ? null : EntryNode.TenantEntryLabel(entryTenant)).ConfigureAwait(false);
            if (Json.Str(response, "$umid") is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.ContractRejected,
                    $"the ledger accepted the {action} but returned no transaction id to track it by.");
            }
            return response;
        }

        private static readonly System.Text.RegularExpressions.Regex Hex64Lower =
            new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$");

        private static JsonObject StreamRef(string id)
        {
            var reference = new JsonObject();
            reference.Set("$stream", id);
            return reference;
        }

        /// <summary>
        /// Releases a held payment now, with the speed-up code from the hold
        /// email. Needs the identity's OWNER key (stake 100) - an agent or
        /// treasury key is refused (<see cref="VarnirErrorCode.HoldOwnerKeyRequired"/>).
        /// </summary>
        /// <remarks>
        /// A wrong code is not an error: the ledger counts it, and this returns
        /// <c>Released == false</c> with the attempts left. At 0 speed-up is
        /// locked and the hold runs its full 24 hours
        /// (<see cref="VarnirErrorCode.HoldSpeedupLocked"/> on the next try). A code
        /// that is not even the right shape (16 characters, no 0/1/I/L/O) is
        /// refused here with <see cref="VarnirErrorCode.HoldCodeInvalid"/> and costs
        /// no attempt.
        /// </remarks>
        public async Task<SpeedUpResult> SpeedUpTransferAsync(string holdId, string code, CancellationToken ct = default)
        {
            if (!WithdrawalHold.IsPlausibleCode(code))
            {
                throw new VarnirException(
                    VarnirErrorCode.HoldCodeInvalid,
                    "That is not a speed-up code: it is 16 letters and digits (no 0, 1, I, L or O), exactly as in the hold email. Nothing was sent, so no attempt was used.");
            }
            if (!await SignsWithOwnerKeyAsync("speedUpTransfer", ct).ConfigureAwait(false))
            {
                throw new VarnirException(
                    VarnirErrorCode.HoldOwnerKeyRequired,
                    "Speeding up a held payment needs the identity's owner key (stake 100) as well as the code. This client signs with another key. Wait for the hold to end, or use the owner key.");
            }
            var hold = await RequireActiveHoldAsync(holdId, "speedUpTransfer", ct).ConfigureAwait(false);
            if (hold.AttemptsLeft <= 0)
            {
                throw new VarnirException(
                    VarnirErrorCode.HoldSpeedupLocked,
                    $"Speed-up is locked for hold {holdId} after too many wrong codes. It will be released at {hold.Until}, or can still be cancelled.");
            }

            // A ledger hold credits its recipient on release, so the contract needs
            // that identity as an output ($o.recipient) - read off the hold stream.
            string? recipient = null;
            // Decision D3: a hold still holding the payer's tenancy fee (`tenantFee`, state "held") pays it to
            // the payer's shard on release, so the release names that shard as `$o.tenant` and enters at that
            // tenancy family's node (the parent's for a sub-tenancy, read from the shard's copy).
            string? feeShard = null;
            string? entryTenant = null;
            if (hold.Kind == "l2")
            {
                var doc = await ReadStreamDocOrThrowAsync(holdId, ct).ConfigureAwait(false);
                if (doc is { } withFee && withFee.ValueKind == JsonValueKind.Object
                    && withFee.TryGetProperty("tenantFee", out var tf) && tf.ValueKind == JsonValueKind.Object
                    && Json.Str(tf, "state") == "held"
                    && Json.Str(tf, "shard") is { } tfShard && Hex64Lower.IsMatch(tfShard)
                    && Json.Str(tf, "tenantId") is { } tfTenant && Hex64Lower.IsMatch(tfTenant))
                {
                    feeShard = tfShard;
                    entryTenant = tfTenant;
                    try
                    {
                        var shardDoc = await ReadStreamDocOrThrowAsync(tfShard, ct).ConfigureAwait(false);
                        if (shardDoc is { } sd && sd.ValueKind == JsonValueKind.Object
                            && sd.TryGetProperty("copy", out var copy) && copy.ValueKind == JsonValueKind.Object
                            && Json.Str(copy, "parentId") is { } parent
                            && System.Text.RegularExpressions.Regex.IsMatch(parent, "^[0-9a-fA-F]{64}$"))
                        {
                            entryTenant = parent.ToLowerInvariant();
                        }
                    }
                    catch (VarnirException)
                    {
                        // The shard could not be read: the tenancy's own node.
                    }
                }
                // A held payment of an invoice (payinvoice) is released with the invoice's streams as
                // outputs ($o.wallet, $o.invoice, $o.invoiceTenant); this call does not name them, so
                // refuse before an attempt is spent.
                if (doc is { } held && WithdrawalHold.HeldInvoiceWallet(held) != null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"Hold {holdId} is a payment of an invoice, and SpeedUpTransferAsync cannot release one. "
                        + "Nothing was sent, so no attempt was used. Wait for the hold to end, or cancel it with CancelHeldTransferAsync.");
                }
                recipient = doc is { } d ? Json.StrictStr(d, "to") : null;
                if (recipient is null)
                {
                    throw new VarnirException(VarnirErrorCode.NotFound, $"Hold {holdId} does not name its recipient.");
                }
            }

            // The code rides on `$i.owner.code`, normalised the way Varnir.Recovery
            // normalises a guardian code (the contract normalises again).
            var owner = StreamRef(Identity);
            owner.Set("code", WithdrawalHold.NormaliseCode(code));
            var inputs = new JsonObject();
            inputs.Set("owner", owner);
            // The hold stream on `$o.hold`, `{$stream}` like void's `$o.proposal`.
            var outputs = new JsonObject();
            outputs.Set("hold", StreamRef(holdId));
            if (recipient != null) outputs.Set("recipient", StreamRef(recipient));
            if (recipient != null && feeShard != null) outputs.Set("tenant", StreamRef(feeShard));

            var response = await SubmitHoldTxAsync(
                "holdrelease", "speedUpTransfer", inputs, outputs, new JsonObject(), ct, entryTenant).ConfigureAwait(false);
            var umid = Json.Str(response, "$umid")!;

            // The outcome from `$responses` (the contract returns `{hold}` with the
            // new state and failedAttempts, a wrong code included); otherwise read
            // the hold back.
            response.TryGetProperty("$responses", out var responses);
            var after = WithdrawalHold.FromResponses(responses, hold.Kind);
            if (after is null)
            {
                try
                {
                    after = await GetTransferHoldAsync(holdId, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    after = null;
                }
            }
            if (after != null && after.Id == holdId)
            {
                if (after.State == "released-early" || after.State == "released")
                {
                    ForgetHold(holdId);
                    return new SpeedUpResult(umid, true, after.AttemptsLeft);
                }
                return new SpeedUpResult(umid, false, after.AttemptsLeft);
            }
            // The read-back failed: the attempt is on the ledger either way. Report
            // it as not released and assume one attempt was used.
            return new SpeedUpResult(umid, false, Math.Max(0, hold.AttemptsLeft - 1));
        }

        /// <summary>
        /// Cancels a held payment: the amount (and a native withdrawal's gas hold)
        /// goes back to this identity's balance and nothing is sent. Any key of the
        /// identity that can move funds may cancel (not a read-only or off-ledger
        /// key) - cancelling can only ever return money to its owner. Returns the
        /// transaction's umid.
        /// <para>
        /// A held ledger payment of an invoice (<c>payinvoice</c>) reserves the
        /// invoice's wallet entry; the cancel then names that wallet as
        /// <c>$o.wallet</c> (read off the hold stream), which the contract
        /// requires so the reservation is cleared. Not yet proven live.
        /// </para>
        /// </summary>
        public async Task<string> CancelHeldTransferAsync(string holdId, CancellationToken ct = default)
        {
            RequireKey("cancelHeldTransfer");
            var hold = await RequireActiveHoldAsync(holdId, "cancelHeldTransfer", ct).ConfigureAwait(false);
            // No amount/network/token/to - a cancel carries none, like void.
            var inputs = new JsonObject();
            inputs.Set("owner", StreamRef(Identity));
            // `$o.hold`, as for holdrelease, plus `$o.wallet` for a held invoice
            // payment. The refund goes to `$i.owner`.
            var outputs = new JsonObject();
            outputs.Set("hold", StreamRef(holdId));
            if (hold.Kind == "l2")
            {
                var doc = await ReadStreamDocOrThrowAsync(holdId, ct).ConfigureAwait(false);
                var invoiceWallet = doc is { } d ? WithdrawalHold.HeldInvoiceWallet(d) : null;
                if (invoiceWallet != null) outputs.Set("wallet", StreamRef(invoiceWallet));
            }

            var response = await SubmitHoldTxAsync(
                "holdcancel", "cancelHeldTransfer", inputs, outputs, new JsonObject(), ct).ConfigureAwait(false);
            ForgetHold(holdId);
            return Json.Str(response, "$umid")!;
        }

        /// <summary>
        /// This identity's new-recipient protection setting, off its own stream:
        /// whether it is on now, a pending turn-off, and the recipients it already
        /// counts as known.
        /// </summary>
        public async Task<WithdrawalHoldSetting> GetWithdrawalHoldSettingAsync(CancellationToken ct = default)
        {
            var stream = RequireStreamDoc(
                await GetIdentityStreamAsync(ct).ConfigureAwait(false),
                $"getWithdrawalHoldSetting: the stream state for '{Identity}'");
            return WithdrawalHold.ReadSetting(stream);
        }

        /// <summary>
        /// Turns new-recipient protection on or off, and says when that takes
        /// effect. It is off until the owner turns it on. On takes effect at once,
        /// with any fund-authority key (and cancels a pending turn-off). Off needs
        /// the OWNER key and takes effect 24 hours later, with an email to the
        /// owner. Off when it was never on is immediate.
        /// </summary>
        /// <remarks>
        /// NOT PINNED: <c>EffectiveAt</c> for on is the submit time, and for off
        /// has a last fallback of submit time + 24 hours when both
        /// <c>$responses</c> and the read-back fail.
        /// </remarks>
        public async Task<WithdrawalHoldChange> SetWithdrawalHoldAsync(bool enabled, CancellationToken ct = default)
        {
            if (!enabled && !await SignsWithOwnerKeyAsync("setWithdrawalHold", ct).ConfigureAwait(false))
            {
                throw new VarnirException(
                    VarnirErrorCode.HoldOwnerKeyRequired,
                    "Turning new-recipient protection off needs the identity's owner key (stake 100). This client signs with another key.");
            }
            var submittedAt = DateTimeOffset.UtcNow;
            var owner = StreamRef(Identity);
            // `$i.owner.enabled` (a boolean; the contract refuses anything else).
            owner.Set("enabled", enabled);
            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var response = await SubmitHoldTxAsync(
                "holdconfig", "setWithdrawalHold", inputs, null, new JsonObject(), ct).ConfigureAwait(false);
            var umid = Json.Str(response, "$umid")!;
            if (enabled) return new WithdrawalHoldChange(umid, IsoInstant(submittedAt));

            // The pending turn-off's time, from `$responses` (the contract returns
            // `{withdrawHold: {enabled, disableAt}, effectiveAt}`), else read back off
            // the identity stream, else estimated from the 24-hour delay.
            response.TryGetProperty("$responses", out var responses);
            var fromResponses = DisableAtFromResponses(responses);
            if (fromResponses != null) return new WithdrawalHoldChange(umid, fromResponses);

            WithdrawalHoldSetting? setting;
            try
            {
                setting = await GetWithdrawalHoldSettingAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                setting = null;
            }
            return new WithdrawalHoldChange(
                umid,
                setting?.DisableAt ?? IsoInstant(submittedAt.AddMilliseconds(WithdrawalHold.DisableDelayMs)));
        }

        private static string IsoInstant(DateTimeOffset instant) =>
            instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        /// <summary>holdconfig's <c>returnToRemote</c> - <c>{withdrawHold: {enabled, disableAt?}, effectiveAt}</c>. Null when absent.</summary>
        private static string? DisableAtFromResponses(JsonElement responses)
        {
            if (responses.ValueKind != JsonValueKind.Array) return null;
            foreach (var r in responses.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                // `record.effectiveAt ?? record.withdrawHold?.disableAt`
                JsonElement value = default;
                if (r.TryGetProperty("effectiveAt", out var effective) && effective.ValueKind != JsonValueKind.Null)
                {
                    value = effective;
                }
                else if (r.TryGetProperty("withdrawHold", out var block) && block.ValueKind == JsonValueKind.Object &&
                         block.TryGetProperty("disableAt", out var disableAt))
                {
                    value = disableAt;
                }
                if (value.ValueKind == JsonValueKind.String && OrderProposals.TryParseInstantMs(value.GetString()!, out _))
                {
                    return value.GetString();
                }
            }
            return null;
        }

        /// <summary>holdlearn's <c>returnToRemote</c> - an <c>{added: n}</c> object among <c>$responses</c>. Null when absent.</summary>
        private static int? AddedFromResponses(JsonElement responses)
        {
            if (responses.ValueKind != JsonValueKind.Array) return null;
            foreach (var r in responses.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("added", out var added) &&
                    added.ValueKind == JsonValueKind.Number)
                {
                    return (int)added.GetDouble();
                }
            }
            return null;
        }

        private static List<string> CleanHoldIds(IEnumerable<string>? ids, string what)
        {
            var output = new List<string>();
            if (ids is null)
            {
                throw new VarnirException(VarnirErrorCode.Validation, $"learnKnownAddresses: {what} must be an array of ids.");
            }
            foreach (var id in ids)
            {
                if (id is null || id.Length != 64 || !id.All(Uri.IsHexDigit))
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"learnKnownAddresses: \"{id}\" is not a 64-character hex id.");
                }
                var lower = id.ToLowerInvariant();
                if (!output.Contains(lower)) output.Add(lower);
            }
            return output;
        }

        /// <summary>
        /// Teaches the protection the recipients this identity has already paid,
        /// so paying them again isn't held. Pass the <c>l1.sign</c> stream ids of
        /// past successful withdrawals, and optionally the umids of past ledger
        /// transfers. The ledger checks each one itself - that it was this
        /// identity's, and that it succeeded - so a wrong or foreign id is skipped,
        /// never trusted. Sent in batches of 20. Each id must be 64 hex, is
        /// lower-cased and de-duplicated in order; at least one id in total.
        /// </summary>
        public async Task<LearnedAddresses> LearnKnownAddressesAsync(
            IEnumerable<string> signStreamIds, IEnumerable<string>? ledgerTransferUmids = null,
            CancellationToken ct = default)
        {
            var signs = CleanHoldIds(signStreamIds, "signStreamIds");
            var umidsIn = CleanHoldIds(ledgerTransferUmids ?? System.Array.Empty<string>(), "ledgerTransferUmids");
            if (signs.Count + umidsIn.Count == 0)
            {
                throw new VarnirException(VarnirErrorCode.Validation, "learnKnownAddresses: pass at least one id.");
            }
            RequireKey("learnKnownAddresses");

            WithdrawalHoldSetting? before = null;
            try
            {
                before = await GetWithdrawalHoldSettingAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
            }

            var items = signs.Select(id => (Kind: "sign", Id: id))
                .Concat(umidsIn.Select(id => (Kind: "umid", Id: id)))
                .ToList();
            var umids = new List<string>();
            var reported = 0;
            var allReported = true;
            for (var i = 0; i < items.Count; i += WithdrawalHold.LearnBatch)
            {
                var batch = items.Skip(i).Take(WithdrawalHold.LearnBatch).ToList();
                var batchUmids = batch.Where(b => b.Kind == "umid").Select(b => b.Id).ToList();
                var requests = new JsonObject();
                // `$r.sign<N>` for l1.sign streams: the contract reads every `$r` label
                // matching /^sign\d+$/, up to 20 items together with `umids`.
                var n = 0;
                foreach (var b in batch.Where(b => b.Kind == "sign"))
                {
                    requests.Set("sign" + n.ToString(CultureInfo.InvariantCulture), b.Id);
                    n++;
                }
                // Past ledger transfers named by umid on `$i.owner.umids`; absent when there are none.
                var owner = StreamRef(Identity);
                if (batchUmids.Count > 0) owner.Set("umids", ToJsonArray(batchUmids));
                var inputs = new JsonObject();
                inputs.Set("owner", owner);

                var response = await SubmitHoldTxAsync(
                    "holdlearn", "learnKnownAddresses", inputs, null, requests, ct).ConfigureAwait(false);
                umids.Add(Json.Str(response, "$umid")!);
                response.TryGetProperty("$responses", out var responses);
                var added = AddedFromResponses(responses);
                if (added is null) allReported = false;
                else reported += added.Value;
            }

            var total = reported;
            if (!allReported)
            {
                WithdrawalHoldSetting? after = null;
                try
                {
                    after = await GetWithdrawalHoldSettingAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                }
                total = before != null && after != null
                    ? Math.Max(0, after.Known.Count - before.Known.Count)
                    : reported;
            }
            return new LearnedAddresses(umids[umids.Count - 1], umids, total);
        }
    }
}
