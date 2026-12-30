using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;
using Org.BouncyCastle.Crypto.Digests;

namespace Varnir.Sdk
{
    /// <summary>
    /// Key management and the treasury confirm/void path.
    /// </summary>
    /// <remarks>
    /// Every guard in this file is <b>a convenience, not the enforcement</b>.
    /// <c>Varnir.Keys</c> and <c>Varnir.CryptoTransfer</c> re-check all of it
    /// against the consensus clock and their own read of the authorities, and
    /// that is what actually protects an identity. These exist so the ordinary
    /// mistakes come back naming the problem, rather than as a ledger rejection
    /// that says something less useful.
    /// </remarks>
    public sealed partial class VarnirClient
    {
        /// <summary>The co-sign stake gate the money contracts enforce.</summary>
        private const int TreasuryStake = 80;

        /// <summary>The legacy read-only stake. Emphatically not an owner.</summary>
        private const int ReadOnlyStake = 9000;

        /// <summary>
        /// Attach an authority to this identity.
        /// </summary>
        /// <remarks>
        /// Signed with the identity's own stake-100 key: <c>Varnir.Keys</c>
        /// reads <c>$i.owner</c> and requires an owner signature on it, so the
        /// owner authorises its own key changes and no other role can.
        /// </remarks>
        /// <returns>The transaction id.</returns>
        public async Task<string> AddKeyAsync(AddKeyOptions options, CancellationToken ct = default)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(options.PublicKey))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "addKey: a public key is required.");
            }
            if (options.Role == KeyRole.Owner)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "addKey: the owner role is the onboarding key and cannot be attached. " +
                    "An identity has exactly one, created when it was onboarded.");
            }

            // The authority the ledger stores carries the UNTAGGED public key
            // and its type separately, exactly like the onboard `$i` input - so
            // a post-quantum key added as an authority is verified with the
            // right primitive later.
            var type = Keys.KeyTypeOf(options.PublicKey);
            var wireKey = Keys.OnWirePublicKey(options.PublicKey);

            if (options.Type != null && options.Type != type)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"addKey: type '{options.Type}' does not match the key's actual type '{type}'.");
            }

            var add = new JsonObject();
            add.Set("public", wireKey);
            add.Set("type", type);

            if (options.Expire != null)
            {
                await CheckKeyExpireAsync(options.Expire, wireKey, ct).ConfigureAwait(false);
                add.Set("expire", options.Expire);
            }

            // Adding a key that is already attached REPLACES it. Only the owner
            // key can sign a key change, so the key signing this one is the
            // owner's too.
            if (Keys.ComputeIdentity(wireKey) == Identity ||
                Keys.SamePublicKey(OwnKeyPair()?.PublicKey, wireKey))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "addKey: that is this identity's own stake-100 owner key. Adding it would " +
                    "replace it with a lesser key, and nothing could re-key the identity again.");
            }

            ValidatePolicy(options.Policy);

            var input = new JsonObject();

            switch (options.Role)
            {
                case KeyRole.OffLedger:
                    RefuseThreshold(options, "an offledger key");
                    input.Set("add", add);
                    input.Set("offledger", true);
                    input.Set("scopes", ToJsonArray(options.Scopes ?? System.Array.Empty<string>()));
                    AttachRestrictions(input, options);
                    break;

                case KeyRole.Verifier:
                case KeyRole.Dual:
                    // ALWAYS a string: Varnir.Keys gates on the value's
                    // truthiness, so a numeric 0 is silently ignored and leaves
                    // the identity ungated - the exact opposite of what asking
                    // for a zero threshold means.
                    SetThreshold(input, options);
                    // Same stake either way - both clear the same gate to
                    // confirm. The LABEL is what separates confirming from
                    // confirming-and-raising, and the contract reads it back.
                    if (options.Role == KeyRole.Verifier) input.Set("verifyOnly", true);
                    input.Set("add", add);
                    AttachRestrictions(input, options);
                    break;

                case KeyRole.ReadOnly:
                    RefuseThreshold(options, "a read-only key");
                    input.Set("read", true);
                    input.Set("add", add);
                    AttachRestrictions(input, options);
                    break;

                case KeyRole.Proposer:
                    RefuseThreshold(
                        options,
                        "a proposer. The threshold is a property of the identity, " +
                        "set when a confirming key is added");
                    input.Set("add", add);
                    AttachRestrictions(input, options);
                    break;

                default:
                    throw new VarnirException(
                        VarnirErrorCode.Validation, $"addKey: unknown role '{options.Role}'.");
            }

            return await SubmitKeyChangeAsync(input, ct).ConfigureAwait(false);
        }

        private static void RefuseThreshold(AddKeyOptions options, string what)
        {
            if (options.ApprovalThreshold is null && options.ApprovalThresholds is null) return;
            throw new VarnirException(
                VarnirErrorCode.Validation,
                $"addKey: approvalThreshold applies to a key that can confirm (verifier or dual), not {what}.");
        }

        private static void SetThreshold(JsonObject input, AddKeyOptions options)
        {
            if (options.ApprovalThresholds != null)
            {
                var perAsset = new JsonObject();
                foreach (var pair in options.ApprovalThresholds) perAsset.Set(pair.Key, pair.Value);
                input.Set("treasury", perAsset);
                return;
            }
            input.Set("treasury", options.ApprovalThreshold ?? "0");
        }

        private static void ValidatePolicy(SpendPolicy? policy)
        {
            if (policy is null) return;
            foreach (var pair in policy.Rules)
            {
                // `periodCap` without `windowMs` is a cap with no window to be
                // a cap OVER. The contract stores restrictions verbatim, so
                // such a rule is written on-ledger and then never rate-limits
                // anything - a spend policy that reads as enforcing and is not.
                // Refuse it here rather than sign it.
                if (pair.Value.PeriodCap != null && pair.Value.WindowMs is null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"addKey: policy rule '{pair.Key}' sets periodCap without windowMs. " +
                        "A rolling-window cap needs its window length, or the rule is stored " +
                        "on-ledger and never limits anything.");
                }
            }
        }

        private static void AttachRestrictions(JsonObject input, AddKeyOptions options)
        {
            if (options.Scopes is null && options.Policy is null) return;

            var restrictions = new JsonObject();
            restrictions.Set("version", 1L);
            if (options.Scopes != null) restrictions.Set("scopes", ToJsonArray(options.Scopes));
            if (options.Policy != null) restrictions.Set("policy", ToJson(options.Policy));
            input.Set("restrictions", restrictions);
        }

        private static JsonArray ToJsonArray(IReadOnlyList<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values) array.Add(value);
            return array;
        }

        private static JsonObject ToJson(SpendPolicy policy)
        {
            var rules = new JsonObject();
            foreach (var pair in policy.Rules)
            {
                var rule = new JsonObject();
                if (pair.Value.PerTxMax != null) rule.Set("perTxMax", pair.Value.PerTxMax);
                if (pair.Value.PeriodCap != null) rule.Set("periodCap", pair.Value.PeriodCap);
                if (pair.Value.WindowMs.HasValue) rule.Set("windowMs", pair.Value.WindowMs.Value);
                if (pair.Value.CoSignOver != null) rule.Set("coSignOver", pair.Value.CoSignOver);
                if (pair.Value.Recipients != null) rule.Set("recipients", ToJsonArray(pair.Value.Recipients));
                rules.Set(pair.Key, rule);
            }

            // The reference's policy shape and field order: version, coSignOver, rules,
            // recipients, assetsAllowlisted (each present only when set).
            var out_ = new JsonObject();
            out_.Set("version", 1L);
            if (policy.CoSignOver != null) out_.Set("coSignOver", policy.CoSignOver);
            if (policy.Rules.Count > 0) out_.Set("rules", rules);
            if (policy.Recipients != null) out_.Set("recipients", ToJsonArray(policy.Recipients));
            if (policy.AssetsAllowlisted.HasValue) out_.Set("assetsAllowlisted", policy.AssetsAllowlisted.Value);
            return out_;
        }

        /// <summary>
        /// Client-side fail-fast for <see cref="AddKeyOptions.Expire"/>,
        /// mirroring <c>Varnir.Keys</c>' own check.
        /// </summary>
        private async Task CheckKeyExpireAsync(string expire, string wireKey, CancellationToken ct)
        {
            // An instant with no zone parses as the READER's local time, so two
            // nodes in different timezones would lapse the key at different
            // moments and vote differently on one signature - a consensus split
            // on a timer, not a display quirk.
            if (!HasExplicitZone(expire) || !LedgerKey.TryParseInstant(expire, out var when))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"addKey: expire '{expire}' must be an absolute ISO 8601 instant with an " +
                    "explicit zone, e.g. '2030-01-01T00:00:00Z'. It is a deadline, not a TTL, " +
                    "and a zone-less value would be read as each node's own local time.");
            }

            // Wall clock here, consensus clock in the contract. A key dated
            // within the gap between the two is refused by whichever notices
            // first, which is the right outcome either way - it could never
            // sign anything.
            if (when <= DateTimeOffset.UtcNow)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"addKey: expire '{expire}' is already in the past. " +
                    "A key that expires on arrival can never sign anything.");
            }

            // The owner key. Recomputing the identity from the key is the
            // precise test for the stake-100 authority - an identity IS
            // sha256(publicKey + "identity") of its onboarding key - and needs
            // no network read.
            if (Keys.ComputeIdentity(wireKey) == Identity)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "addKey: that is this identity's own stake-100 owner key, which cannot be " +
                    "given an expiry. Re-keying is owner-signed, so once the owner key lapsed " +
                    "nothing could ever re-key the identity.");
            }

            // The lockout invariant: at least one authority must keep NO
            // `expire` field at all.
            IReadOnlyList<LedgerKey> keys;
            try
            {
                keys = await ListLedgerKeysAsync(ct).ConfigureAwait(false);
            }
            catch (VarnirException)
            {
                // A gateway that could not answer is not evidence of a lockout.
                // The contract makes this same check against its own
                // authoritative read, so deferring to it is safe; refusing here
                // on a failed read would break legitimate calls whenever a node
                // is having a bad day.
                return;
            }

            // Likewise: an empty list is a read that told us nothing (every
            // onboarded identity has at least its owner authority), not an
            // identity with no keys.
            if (keys.Count == 0) return;

            // An add whose key is already attached REPLACES that authority -
            // Activeledger dedupes by key hash - so the surviving authorities
            // are the only place a permanent key can come from. PERMANENT means
            // `expire` is absent entirely; a far-future expiry does not count.
            var surviving = keys.Where(k => !Keys.SamePublicKey(k.PublicKey, wireKey)).ToList();
            if (!surviving.Any(k => k.Expire is null))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    $"addKey: this is the only key on '{Identity}' with no expiry, so giving it " +
                    "one would leave every authority expiring and lock the identity out on a " +
                    "timer. At least one key must have no expiry at all - a far-future date " +
                    "does not count.");
            }
        }

        private static bool HasExplicitZone(string instant)
        {
            if (instant.EndsWith("Z", StringComparison.Ordinal)) return true;
            // Look past the date part so the date's own hyphens do not count.
            return instant.Length > 10 &&
                   (instant.IndexOf('+', 10) >= 0 || instant.IndexOf('-', 10) >= 0);
        }

        /// <summary>
        /// Remove an added key, and its restrictions, from this identity.
        /// </summary>
        public async Task<string> RemoveKeyAsync(string publicKey, CancellationToken ct = default)
        {
            var wireKey = Keys.OnWirePublicKey(publicKey);

            // The owner's own key cannot be removed, and the contract says so
            // BY DOING NOTHING rather than by rejecting: Varnir.Keys' remove
            // branch only matches authorities with stake != 100, so passing the
            // owner key deletes no authority and the transaction still
            // RESOLVES. Without this guard removeKey hands back a real umid for
            // a transaction that changed no state, and the caller believes the
            // owner key is gone.
            if (Keys.ComputeIdentity(wireKey) == Identity)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "removeKey: that is this identity's own stake-100 owner key, which " +
                    "Varnir.Keys will not remove - the transaction would resolve without " +
                    "changing anything. An identity cannot remove the key that owns it.");
            }

            var input = new JsonObject();
            input.Set("remove", wireKey);
            return await SubmitKeyChangeAsync(input, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Change when approval is required, leaving the treasury key itself
        /// alone.
        /// </summary>
        /// <remarks>
        /// <c>"-1"</c> is the way to suspend approval without removing the key:
        /// the key keeps its authority, so it can be armed again with one call
        /// rather than re-provisioned.
        /// </remarks>
        public Task<string> SetApprovalThresholdAsync(string threshold, CancellationToken ct = default)
        {
            var input = new JsonObject();
            input.Set("treasury", threshold);
            return SubmitKeyChangeAsync(input, ct);
        }

        /// <summary>Per-asset form of <see cref="SetApprovalThresholdAsync(string, CancellationToken)"/>.</summary>
        public Task<string> SetApprovalThresholdAsync(
            IReadOnlyDictionary<string, string> thresholds, CancellationToken ct = default)
        {
            var perAsset = new JsonObject();
            foreach (var pair in thresholds) perAsset.Set(pair.Key, pair.Value);

            var input = new JsonObject();
            input.Set("treasury", perAsset);
            return SubmitKeyChangeAsync(input, ct);
        }

        private async Task<string> SubmitKeyChangeAsync(JsonObject input, CancellationToken ct)
        {
            var tx = Transactions.KeyChange(
                Identity, input, Config.ContractRef("keys"), Config.Namespace);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            var umid = Json.Str(response, "$umid");

            return umid ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the key change but returned no transaction id to track it by.");
        }

        // -- treasury ---------------------------------------------------------

        /// <summary>
        /// Every proposal on this identity still waiting for a co-signature.
        /// </summary>
        /// <remarks>
        /// The identity's summary is a list of what was raised; the proposal
        /// stream is the truth. A confirmation or void that landed but could
        /// not clear the summary would otherwise show up here forever as work
        /// to do, so each entry is checked against its own stream.
        /// </remarks>
        public async Task<IReadOnlyList<PendingApproval>> ListPendingApprovalsAsync(
            CancellationToken ct = default)
        {
            var stream = await GetIdentityStreamAsync(ct).ConfigureAwait(false);
            var pending = Json.Object(stream, "pendingTreasury");
            var approvals = new List<PendingApproval>();
            if (pending.ValueKind != JsonValueKind.Object) return approvals;

            foreach (var entry in pending.EnumerateObject())
            {
                var proposal = await GetTransferProposalAsync(entry.Name, ct).ConfigureAwait(false);
                if (proposal is null || proposal.IsSettled) continue;

                approvals.Add(new PendingApproval(
                    id: entry.Name,
                    umid: Json.Str(entry.Value, "umid") ?? string.Empty,
                    network: Json.Str(entry.Value, "network"),
                    token: Json.Str(entry.Value, "token"),
                    amount: Json.Str(entry.Value, "amount"),
                    to: Json.Str(entry.Value, "to"),
                    at: Json.Str(entry.Value, "at"),
                    // Off the proposal stream, the authority on the terms - not
                    // the identity's own summary - so this is not a second read.
                    expiresAt: proposal.ExpiresAt,
                    isExpired: proposal.IsExpired));
            }
            return approvals;
        }

        /// <summary>
        /// Confirm a held proposal, releasing the payment.
        /// </summary>
        /// <remarks>
        /// <b>Confirming SKIPS the spending-policy check</b> — the policy was
        /// evaluated when the proposal was raised. That is why a proposal
        /// expires, and why an undated one is treated as already expired.
        /// </remarks>
        public Task<string> ConfirmTransferAsync(string proposalId, CancellationToken ct = default) =>
            ResolveProposalAsync(proposalId, "confirm", ct);

        /// <summary>
        /// Void a held proposal, so it can never be confirmed.
        /// </summary>
        /// <remarks>
        /// Needs either the key that raised it or a key with treasury
        /// authority. Single-use, the same as confirming.
        /// </remarks>
        public Task<string> VoidTransferAsync(string proposalId, CancellationToken ct = default) =>
            ResolveProposalAsync(proposalId, "void", ct);

        private async Task<string> ResolveProposalAsync(
            string proposalId, string entry, CancellationToken ct)
        {
            var privateKey = RequireKey(entry + "Transfer");

            var proposal = await GetTransferProposalAsync(proposalId, ct).ConfigureAwait(false);
            if (proposal is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotFound,
                    $"{proposalId} is not a treasury proposal on this network.");
            }
            if (proposal.ApprovedBy != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled,
                    $"Proposal {proposalId} was already confirmed by {proposal.ApprovedBy}.");
            }
            if (proposal.VoidedBy != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled,
                    $"Proposal {proposalId} was already voided by {proposal.VoidedBy}. " +
                    "Voiding is single-use, the same as confirming.");
            }

            // MUST use the on-wire, UNTAGGED public key: for a post-quantum key
            // the held form carries the SDK's own `<type>:<base64>` tag, but the
            // ledger's authorities and the contract's own proposedBy both work
            // off the untagged value.
            var ownWireKey = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(privateKey));
            var ownKeyHash = KeyHashHex(ownWireKey);

            var keys = await ListLedgerKeysAsync(ct).ConfigureAwait(false);
            var ownKey = keys.FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, ownWireKey));
            var hasAuthority = HasTreasuryAuthority(ownKey);

            if (entry == "void")
            {
                var isProposer = proposal.ProposedBy != null && proposal.ProposedBy == ownKeyHash;
                if (!isProposer && !hasAuthority)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NotOwner,
                        $"This key cannot void proposal {proposalId}: voiding needs either the " +
                        "key that raised it or a key with treasury authority (stake >= 80, " +
                        "excluding read-only and off-ledger), and this key " +
                        (ownKey is null
                            ? "is not attached to this identity at all."
                            : $"has role '{RoleOf(ownKey)}' at stake {ownKey.Stake}."));
                }
            }
            else if (!hasAuthority)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotOwner,
                    $"This key cannot confirm proposal {proposalId}: confirming needs treasury " +
                    "authority (stake >= 80, excluding read-only and off-ledger), and this key " +
                    (ownKey is null
                        ? "is not attached to this identity at all."
                        : $"has role '{RoleOf(ownKey)}' at stake {ownKey.Stake}."));
            }

            var owner = new JsonObject();
            owner.Set("$stream", Identity);

            var target = new JsonObject();
            target.Set("$stream", proposalId);

            var outputs = new JsonObject();
            if (entry == "void")
            {
                // Named on $o.proposal, NOT $o.approved - the contract
                // branches on WHICH output key carries the stream.
                outputs.Set("proposal", target);
            }
            else
            {
                // A transfer raised before the ledger stored its recipient has
                // nobody to credit; the contract refuses it in the vote with
                // this same message.
                if (proposal.Entry == "transfer" && proposal.Recipient is null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"Proposal {proposalId}: proposal predates recipient storage; void and resubmit.");
                }
                // A payinvoice proposal is confirmed by naming its own recipient, invoice and wallet again; the ledger
                // refuses it with this same message when it recorded none of them.
                if (proposal.Entry == "payinvoice" && (proposal.Recipient is null || proposal.Invoice is null))
                {
                    throw new VarnirException(
                        VarnirErrorCode.Validation,
                        $"Proposal {proposalId}: PayInvoice - the proposal does not record its invoice; void it and pay again.");
                }
                // The reference's shape (requests.json
                // confirmTransfer.heldTransfer): $entry "sign" and the stored
                // terms restated on $i.owner - the contract overwrites all of
                // them from the proposal. An on-ledger transfer also names its
                // stored recipient stream on $o.to: only a stream the
                // transaction names is loaded for writing, and the contract
                // refuses any other one.
                foreach (var term in new[] { "network", "token", "amount", "to" })
                {
                    var value = Json.Str(proposal.Request, term);
                    if (value != null) owner.Set(term, value);
                }
                outputs.Set("approved", target);
                if (proposal.Recipient is not null)
                {
                    var recipient = new JsonObject();
                    recipient.Set("$stream", proposal.Recipient.Stream);
                    outputs.Set("to", recipient);
                }
                // R2: a proposal holding its tenancy fee in escrow names that
                // shard, which the confirm pays; the ledger refuses a confirm
                // without it.
                if (proposal.TenantFeeShard is not null)
                {
                    var shard = new JsonObject();
                    shard.Set("$stream", proposal.TenantFeeShard);
                    outputs.Set("tenant", shard);
                }
                // A payinvoice proposal (M-B) is paid on the ledger: no L1 wallet. The confirm names the invoice and
                // its wallet as stored and, for a tenancy invoice, the creator's shard as $o.invoiceTenant, worked out
                // now from the agreed node read (the ledger re-runs every invoice check at the confirm).
                if (proposal.Entry == "payinvoice")
                {
                    var stored = proposal.Invoice!;
                    var invoiceTenant = await ConfirmInvoiceTenantAsync(stored.Id, ct).ConfigureAwait(false);
                    var invoice = new JsonObject();
                    invoice.Set("$stream", stored.Id);
                    outputs.Set("invoice", invoice);
                    var wallet = new JsonObject();
                    wallet.Set("$stream", stored.Wallet);
                    outputs.Set("wallet", wallet);
                    if (invoiceTenant is not null)
                    {
                        var tenant = new JsonObject();
                        tenant.Set("$stream", invoiceTenant);
                        outputs.Set("invoiceTenant", tenant);
                    }
                }
            }

            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var tx = new JsonObject();
            tx.Set("$contract", Config.ContractRef("cryptoTransfer"));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", entry == "void" ? "void" : "sign");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            tx.Set("$r", new JsonObject());
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                $"the ledger accepted the {entry} but returned no transaction id to track it by.");
        }

        /// <summary>The hash the ledger identifies an authority by.</summary>
        private static string KeyHashHex(string publicKey)
        {
            var bytes = Encoding.UTF8.GetBytes(publicKey);
            var digest = new Sha256Digest();
            digest.BlockUpdate(bytes, 0, bytes.Length);
            var output = new byte[digest.GetDigestSize()];
            digest.DoFinal(output, 0);

            var hex = new StringBuilder(output.Length * 2);
            foreach (var b in output) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        /// <summary>
        /// Whether a key could CONFIRM a treasury proposal.
        /// </summary>
        /// <remarks>
        /// Keyed off role, not a bare stake comparison: a legacy read-only key
        /// still carries stake 9000 (which is &gt;= 80), and
        /// <c>Varnir.CryptoTransfer</c> refuses a read-only or off-ledger key
        /// unconditionally BY ROLE before the confirm/void branches are ever
        /// reached. A stake-only check would admit exactly that key — which was
        /// reproduced live, as a scanner Confirm button that failed at the
        /// contract.
        /// </remarks>
        private static bool HasTreasuryAuthority(LedgerKey? key)
        {
            if (key is null || key.Stake < TreasuryStake) return false;
            var role = RoleOf(key);
            return role != KeyRole.ReadOnly && role != KeyRole.OffLedger;
        }

        /// <summary>
        /// A key's role: label first, stake bands underneath as a fail-safe.
        /// </summary>
        /// <remarks>
        /// Authorities attached before the label scheme carry no label, so a
        /// purely label-driven derivation would report a legacy treasury
        /// (stake 80) or read-only (stake 9000) key as a plain non-signing
        /// proposer — understating what it can still do.
        /// </remarks>
        public static KeyRole RoleOf(LedgerKey key)
        {
            if (key is null) throw new ArgumentNullException(nameof(key));

            // Exact 100, never >=: the contract writes the read role at stake
            // 9000, so a >= would call every read-only key the owner.
            if (key.Stake == 100) return KeyRole.Owner;

            switch (key.Label)
            {
                case "offledger": return KeyRole.OffLedger;
                case "treasury": return KeyRole.Dual;
                case "verifier": return KeyRole.Verifier;
                case "read": return KeyRole.ReadOnly;
            }

            if (key.Stake >= ReadOnlyStake) return KeyRole.ReadOnly;
            // An unlabelled stake-80 key really can move funds, so it is
            // reported Dual rather than Verifier - without a label nothing
            // narrows it to confirm-only.
            if (key.Stake >= TreasuryStake) return KeyRole.Dual;
            return KeyRole.Proposer;
        }
    }
}
