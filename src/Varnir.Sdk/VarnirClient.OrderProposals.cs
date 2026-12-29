using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>
    /// An order placed by <see cref="VarnirClient.PlaceOrderAsync"/> or raised for
    /// approval by <see cref="VarnirClient.ProposeOrderAsync"/>. Check
    /// <see cref="Status"/>.
    /// </summary>
    public sealed class PlacedOrder
    {
        /// <summary>The signed order (the exact object that was signed).</summary>
        public SignedOrder Signed { get; }

        /// <summary><c>posted</c> (on every gateway's book) or <c>awaiting_approval</c> (raised for a second key's approval).</summary>
        public string Status { get; }

        /// <summary>The proposal's stream id - what <c>ApproveOrderAsync</c> takes. Set only when awaiting approval.</summary>
        public string? Proposal { get; }

        /// <summary>The proposing transaction's umid. Set only when awaiting approval.</summary>
        public string? Umid { get; }

        /// <summary>When the proposal stops being approvable (ISO), when the ledger said. Set only when awaiting approval.</summary>
        public string? ExpiresAt { get; }

        /// <summary>True when the order is waiting for an approving key. NOTHING IS ON THE BOOK.</summary>
        public bool AwaitingApproval => Status == "awaiting_approval";

        /// <summary>The order hash.</summary>
        public string OrderHash => Signed.OrderHash;

        internal PlacedOrder(SignedOrder signed, string status, string? proposal = null, string? umid = null, string? expiresAt = null)
        {
            Signed = signed;
            Status = status;
            Proposal = proposal;
            Umid = umid;
            ExpiresAt = expiresAt;
        }
    }

    /// <summary>What <see cref="VarnirClient.ApproveOrderAsync"/> reports.</summary>
    public sealed class OrderApproval
    {
        /// <summary>The proposal's stream id.</summary>
        public string Proposal { get; }

        /// <summary>The approved order's hash.</summary>
        public string OrderHash { get; }

        /// <summary>The approving transaction's umid.</summary>
        public string Umid { get; }

        internal OrderApproval(string proposal, string orderHash, string umid)
        {
            Proposal = proposal;
            OrderHash = orderHash;
            Umid = umid;
        }
    }

    public sealed partial class VarnirClient
    {
        // Order proposals: approval and hold (treasury trading design, 5.14).
        // An order that needs a second key's approval - a treasury identity's
        // non-owner key over `requiresTreasury`, or a key over its own `coSignOver` -
        // is raised on the ledger with Varnir.Swap `proposeOrder`. A different key
        // with stake 80 or more approves it with `approveOrder`, which moves the
        // whole give out of the balance into a hold on this identity's own stream;
        // the gateways then book it and it settles from the hold, in parts, up to
        // its signed maximum, price and expiry.

        /// <summary>
        /// Sign an order and place it: posted to every gateway's book when it can
        /// trade on this key's own signature, or raised for approval
        /// (<see cref="ProposeOrderAsync"/>) when it needs a second key's - the way
        /// <c>SendAsync</c> returns a proposal for a held transfer. Check
        /// <see cref="PlacedOrder.Status"/>.
        /// </summary>
        /// <remarks>
        /// Whether approval is needed is read from this identity's state and this
        /// key's policy; the contract stays the authority. When this client judged
        /// that no approval was needed but the gateways refuse the order with
        /// APPROVAL_REQUIRED (state changed between the read and the post, say), it
        /// raises THAT signed order for approval once and returns
        /// <c>awaiting_approval</c>. It does not retry again after that.
        /// </remarks>
        public async Task<PlacedOrder> PlaceOrderAsync(
            OrderLeg give, OrderLeg want, long expireMs, string? salt = null, CancellationToken ct = default)
        {
            if (await OrderNeedsApprovalForAsync(give, ct).ConfigureAwait(false))
            {
                return await ProposeOrderAsync(give, want, expireMs, salt, ct).ConfigureAwait(false);
            }
            var signed = await CreateOrderAsync(give, want, expireMs, salt, ct).ConfigureAwait(false);
            try
            {
                await PostOrderAsync(signed, ct).ConfigureAwait(false);
            }
            catch (VarnirException error) when (error.Code == VarnirErrorCode.TreasuryGated)
            {
                return await SubmitOrderProposalAsync(signed, ct).ConfigureAwait(false);
            }
            catch (VarnirException error) when (error.InnerException is VarnirException { Code: VarnirErrorCode.TreasuryGated })
            {
                // One gateway asked for approval and another did not answer. The proposal names the
                // same order, so it settles once whatever that one booked.
                try
                {
                    return await SubmitOrderProposalAsync(signed, ct).ConfigureAwait(false);
                }
                catch (VarnirException proposal) when (proposal.Code != VarnirErrorCode.OutcomeUnknown)
                {
                    // A refused proposal does not settle whether the order is on a book.
                    ExceptionDispatchInfo.Capture(error).Throw();
                    throw;
                }
            }
            return new PlacedOrder(signed, "posted");
        }

        /// <summary>Whether this key's order giving <paramref name="give"/> needs a second key's approval (<see cref="OrderProposals.OrderNeedsApproval"/>).</summary>
        private async Task<bool> OrderNeedsApprovalForAsync(OrderLeg give, CancellationToken ct)
        {
            var giveLeg = await ResolveAssetLegAsync(give.Chain, give.Token, give.Amount, "order give", ct).ConfigureAwait(false);
            var ownWireKey = OwnWireKey("placeOrder");
            var keys = await ListLedgerKeysAsync(ct).ConfigureAwait(false);
            var stream = await GetIdentityStreamAsync(ct).ConfigureAwait(false);
            var own = keys.FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, ownWireKey));
            if (own is null) return false;

            using var legDoc = JsonDocument.Parse(Transactions.Canonical(giveLeg));
            var leg = legDoc.RootElement;
            return OrderProposals.OrderNeedsApproval(
                stream, own.Stake, own.Policy,
                new OrderAsset(Json.Str(leg, "network") ?? string.Empty, Json.Str(leg, "token") ?? string.Empty, Json.Str(leg, "amount") ?? string.Empty));
        }

        /// <summary>This client's own public key, in the on-wire (untagged) form the ledger stores; needs a key.</summary>
        private string OwnWireKey(string action)
        {
            RequireKey(action);
            return Keys.OnWirePublicKey(OwnKeyPair()!.PublicKey);
        }

        /// <summary>
        /// Raise an order for approval (Varnir.Swap <c>proposeOrder</c>): sign it as
        /// <see cref="CreateOrderAsync"/> does and record it on the ledger as a
        /// proposal. Moves and holds nothing. The order's <paramref name="expireMs"/>
        /// must be at most 7 days away; the proposal itself can be approved for 24
        /// hours.
        /// </summary>
        public async Task<PlacedOrder> ProposeOrderAsync(
            OrderLeg give, OrderLeg want, long expireMs, string? salt = null, CancellationToken ct = default)
        {
            RequireSwapContract("proposing orders");
            var signed = await CreateOrderAsync(give, want, expireMs, salt, ct).ConfigureAwait(false);
            return await SubmitOrderProposalAsync(signed, ct).ConfigureAwait(false);
        }

        /// <summary>Submits Varnir.Swap <c>proposeOrder</c> for an order this client has already signed.</summary>
        private async Task<PlacedOrder> SubmitOrderProposalAsync(SignedOrder signed, CancellationToken ct)
        {
            var swapContract = RequireSwapContract("proposing orders");
            RequireKey("proposeOrder");

            // The proposing key signs both the order and this transaction; the
            // contract requires the two to be the same key.
            var maker = new JsonObject();
            maker.Set("$stream", Identity);
            maker.Set("order", signed.Order);
            maker.Set("sig", signed.Sig);
            var inputs = new JsonObject();
            inputs.Set("maker", maker);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "proposeOrder");
            tx.Set("$i", inputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            var umid = Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the order proposal but returned no transaction id to track it by.");

            string? proposal = null;
            string? expiresAt = null;
            if (response.TryGetProperty("$responses", out var responses) && responses.ValueKind == JsonValueKind.Array)
            {
                foreach (var reply in responses.EnumerateArray())
                {
                    if (reply.ValueKind == JsonValueKind.Object && Json.IsString(reply, "proposal"))
                    {
                        proposal = Json.StrictStr(reply, "proposal");
                        expiresAt = Json.StrictStr(reply, "expiresAt");
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(proposal))
            {
                proposal = Json.Array(Json.Object(response, "$streams"), "new")
                    .Select(created => Json.Str(created, "id")).FirstOrDefault();
            }
            if (string.IsNullOrEmpty(proposal))
            {
                throw new OutcomeUnknownException(
                    umid,
                    $"Order proposal {umid} COMMITTED, but the ledger named no proposal stream. Do NOT resend: " +
                    "check ListPendingOrderApprovalsAsync() once the gateways catch up.");
            }
            return new PlacedOrder(signed, "awaiting_approval", proposal, umid, expiresAt);
        }

        /// <summary>An order proposal by its stream id, or null when that stream is not one.</summary>
        public async Task<OrderProposal?> GetOrderProposalAsync(string id, CancellationToken ct = default)
        {
            var doc = await ReadStreamDocOrThrowAsync(id, ct).ConfigureAwait(false);
            return doc is { } document ? OrderProposals.FromDoc(id, document) : null;
        }

        /// <summary>
        /// Order proposals on this identity waiting for an approving key. Read off
        /// the identity's own <c>pendingOrderApprovals</c> and checked against each
        /// proposal stream, so one already approved or voided is not reported.
        /// </summary>
        public async Task<IReadOnlyList<PendingOrderApproval>> ListPendingOrderApprovalsAsync(CancellationToken ct = default)
        {
            var stream = await GetIdentityStreamAsync(ct).ConfigureAwait(false);
            var pending = Json.Object(stream, "pendingOrderApprovals");
            var approvals = new List<PendingOrderApproval>();
            if (pending.ValueKind != JsonValueKind.Object) return approvals;

            foreach (var entry in pending.EnumerateObject())
            {
                OrderProposal? proposal;
                try
                {
                    proposal = await GetOrderProposalAsync(entry.Name, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    proposal = null;
                }
                if (proposal is null || proposal.Approved != null || proposal.Voided != null) continue;

                var summary = entry.Value;
                var give = summary.ValueKind == JsonValueKind.Object ? OrderAsset.From(Json.Object(summary, "give")) : null;
                var want = summary.ValueKind == JsonValueKind.Object ? OrderAsset.From(Json.Object(summary, "want")) : null;
                double? expire = null;
                if (proposal.Order.TryGetProperty("expire", out var expireValue))
                {
                    var number = OrderProposals.ToNumber(expireValue);
                    if (number.HasValue && !double.IsNaN(number.Value) && !double.IsInfinity(number.Value)) expire = number;
                }
                approvals.Add(new PendingOrderApproval(
                    entry.Name, proposal.OrderHash, give ?? proposal.Give, want ?? proposal.Want, expire,
                    proposal.ProposedBy, proposal.At, proposal.ExpiresAt, proposal.IsExpired));
            }
            return approvals;
        }

        /// <summary>
        /// Approve an order proposal (Varnir.Swap <c>approveOrder</c>). This moves
        /// the order's whole give from the balance into a hold on this identity's
        /// stream and lets the gateways book it. Needs a key with stake 80 or more
        /// that is not read-only or off-ledger and did not raise the proposal, and
        /// the transaction is signed by that one key alone. Checked here first; the
        /// contract is the enforcement.
        /// </summary>
        public async Task<OrderApproval> ApproveOrderAsync(string proposalId, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("approving orders");
            var proposal = await GetOrderProposalAsync(proposalId, ct).ConfigureAwait(false);
            if (proposal is null)
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"{proposalId} is not an order proposal on this network.");
            }
            if (proposal.Approved != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled, $"Order proposal {proposalId} was already approved by {proposal.ApprovedBy}.");
            }
            if (proposal.Voided != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled,
                    $"Order proposal {proposalId} was voided by {proposal.VoidedBy} and cannot be approved.");
            }
            if (proposal.IsExpired)
            {
                throw new VarnirException(
                    VarnirErrorCode.Expired,
                    OrderProposals.IsInstantPast(proposal.ExpiresAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                        ? $"Order proposal {proposalId} can no longer be approved: its approval window ended" +
                          (proposal.ExpiresAt != null ? $" at {proposal.ExpiresAt}" : string.Empty) + ". Void it, or raise it again."
                        : $"Order proposal {proposalId} can no longer be approved: the order itself has expired. Void it.");
            }

            var ownWireKey = OwnWireKey("approveOrder");
            var ownKey = (await ListLedgerKeysAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, ownWireKey));
            if (!HasTreasuryAuthority(ownKey) || ownKey!.IsExpired)
            {
                throw new VarnirException(
                    VarnirErrorCode.NotOwner,
                    $"This key cannot approve order proposal {proposalId}: approving needs a live key with stake >= 80 that is not read-only or off-ledger, and this key " +
                    (ownKey != null
                        ? $"has role '{RoleOf(ownKey)}' at stake {ownKey.Stake}{(ownKey.IsExpired ? " and has expired" : string.Empty)}"
                        : "is not attached to this identity at all") + ".");
            }
            if (proposal.ProposedBy != null && proposal.ProposedBy == KeyHashHex(ownWireKey))
            {
                throw new VarnirException(
                    VarnirErrorCode.TreasuryGated,
                    $"Cannot verify your own proposal: {proposalId} was raised by this same key. Approve it with a different key.");
            }

            var umid = await SubmitProposalActionAsync(swapContract, "approveOrder", proposalId, "approval", ct).ConfigureAwait(false);
            return new OrderApproval(proposalId, proposal.OrderHash, umid);
        }

        /// <summary>
        /// Retire an unapproved order proposal (Varnir.Swap <c>voidOrder</c>). Open
        /// to the key that raised it, or any key with stake 80 or more that is not
        /// read-only or off-ledger; allowed after it expires. Moves nothing. An
        /// approved order is cancelled with <see cref="CancelOrderAsync"/> instead,
        /// which also returns what is left in its hold. Returns the voiding umid.
        /// </summary>
        public async Task<string> VoidOrderProposalAsync(string proposalId, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("voiding order proposals");
            var proposal = await GetOrderProposalAsync(proposalId, ct).ConfigureAwait(false);
            if (proposal is null)
            {
                throw new VarnirException(VarnirErrorCode.NotFound, $"{proposalId} is not an order proposal on this network.");
            }
            if (proposal.Approved != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled,
                    $"Order proposal {proposalId} was already approved. Cancel the order with CancelOrderAsync('{proposal.OrderHash}') instead.");
            }
            if (proposal.Voided != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.AlreadySettled, $"Order proposal {proposalId} was already voided by {proposal.VoidedBy}.");
            }

            var ownWireKey = OwnWireKey("voidOrderProposal");
            var isProposer = proposal.ProposedBy != null && proposal.ProposedBy == KeyHashHex(ownWireKey);
            var ownKey = (await ListLedgerKeysAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, ownWireKey));
            var readOrOffledger = ownKey != null && (RoleOf(ownKey) == KeyRole.ReadOnly || RoleOf(ownKey) == KeyRole.OffLedger);
            if (readOrOffledger || (!isProposer && !HasTreasuryAuthority(ownKey)))
            {
                throw new VarnirException(
                    VarnirErrorCode.NotOwner,
                    $"This key cannot void order proposal {proposalId}: voiding needs the key that raised it or a key with stake >= 80, never a read-only or off-ledger key, and this key " +
                    (ownKey != null
                        ? $"has role '{RoleOf(ownKey)}' at stake {ownKey.Stake}"
                        : "is not attached to this identity at all") + ".");
            }

            return await SubmitProposalActionAsync(swapContract, "voidOrder", proposalId, "void", ct).ConfigureAwait(false);
        }

        /// <summary>The approve / void transaction: <c>$i.maker</c> this identity, <c>$o.proposal</c> the proposal stream.</summary>
        private async Task<string> SubmitProposalActionAsync(
            string swapContract, string entry, string proposalId, string what, CancellationToken ct)
        {
            var inputs = new JsonObject();
            inputs.Set("maker", StreamRef(Identity));
            // The terms are re-read by the contract from this stream; nothing about them is sent.
            var outputs = new JsonObject();
            outputs.Set("proposal", StreamRef(proposalId));

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", entry);
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                $"the ledger accepted the {what} but returned no transaction id to track it by.");
        }

        /// <summary>
        /// Return an approved order's hold to its owner's balance (Varnir.Swap
        /// <c>release</c>), once the order can no longer settle: closed, expired,
        /// its proposing key gone, or moved by social recovery. Permissionless -
        /// this client only submits it, and the contract credits nobody but
        /// <paramref name="owner"/> (this identity by default). The gateways sweep
        /// these themselves; this is for not waiting on them. Returns the umid.
        /// </summary>
        public async Task<string> ReleaseOrderHoldAsync(string orderHash, string? owner = null, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("releasing order holds");
            RequireKey("releaseOrderHold");

            var ownerRef = StreamRef(owner ?? Identity);
            ownerRef.Set("orderHash", orderHash);
            var inputs = new JsonObject();
            inputs.Set("submitter", StreamRef(Identity));
            var outputs = new JsonObject();
            outputs.Set("owner", ownerRef);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "release");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the release but returned no transaction id to track it by.");
        }
    }
}
