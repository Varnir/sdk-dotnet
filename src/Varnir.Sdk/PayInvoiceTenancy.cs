using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>What <see cref="PayInvoiceTenancy.PayerTenancy"/> decided: a refusal, the tenancy the payment is tagged with, or a master to read.</summary>
    internal sealed class PayerTenancyResult
    {
        internal Invoices.PayRefusal? Error { get; set; }

        /// <summary>The tenancy to tag with, or null for an untagged payer.</summary>
        internal string? TenantId { get; set; }

        /// <summary>True when the caller named the tenancy (its membership is checked when the payment is built).</summary>
        internal bool Named { get; set; }

        /// <summary>The master <c>tm.m</c> names, to read with agreed reads and pass back in.</summary>
        internal string? Lookup { get; set; }
    }

    /// <summary>The signing key's stake and the hash its restrictions are kept under, as the approval check reads them.</summary>
    internal sealed class PayKey
    {
        internal PayKey(int stake, string? hash, JsonElement? policy)
        {
            Stake = stake;
            Hash = hash;
            Policy = policy;
        }

        internal int Stake { get; }

        internal string? Hash { get; }

        internal JsonElement? Policy { get; }
    }

    /// <summary>
    /// The tenancy side of paying a ledger invoice (<c>Varnir.CryptoTransfer</c> <c>payinvoice</c>; decisions
    /// the tenancy invoice-payment decisions): which invoices name a shard, which shard is the
    /// creator's, whether the tenancy can price the payment now, whether the payer pays as a member, and the approval
    /// refusals. Ported from <c>invoice-tenancy.ts</c> and <c>ledger-invoices.ts</c> of <c>@varnir/chain-client</c>;
    /// pinned by the shared <c>pay-invoice-tenancy.json</c> vectors.
    /// </summary>
    internal static class PayInvoiceTenancy
    {
        private static readonly Regex Hex64 = new Regex(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);
        private static readonly Regex Digits = new Regex(@"^[0-9]{1,30}\z", RegexOptions.Compiled);
        private const double MaxSafe = 9007199254740991d;

        // -- JSON, the way the reference reads JavaScript values --------------------------------

        private static JsonElement Prop(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && NodeReads.TryGetLast(el, name, out var value) ? value : default;

        private static string? Str(JsonElement el) => el.ValueKind == JsonValueKind.String ? NodeReads.StringOf(el) : null;

        private static bool IsInteger(JsonElement el) =>
            el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && !double.IsInfinity(d) && !double.IsNaN(d) && d == Math.Floor(d);

        private static bool IsSafeInteger(JsonElement el) => IsInteger(el) && Math.Abs(el.GetDouble()) <= MaxSafe;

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

        private static bool IsObjectLike(JsonElement el) => el.ValueKind == JsonValueKind.Object || el.ValueKind == JsonValueKind.Array;

        // -- which invoices name a shard --------------------------------------------------------

        /// <summary>
        /// Whether <paramref name="inv"/> (tenantId not null) is a tenancy invoice that must name
        /// <c>$o.invoiceTenant</c>: <c>tenancy</c>, or <c>malformed</c> (no fee terms or a bad tenancy id: the ledger
        /// pays it fee-free, naming no shard).
        /// </summary>
        internal static string InvoiceTenancyOf(JsonElement inv)
        {
            var tenantId = Str(Prop(inv, "tenantId"));
            var fees = Prop(inv, "fees");
            if (tenantId is null || !Hex64.IsMatch(tenantId) || !Truthy(fees) || !IsObjectLike(fees)
                || !Truthy(Prop(fees, "service")) || !IsObjectLike(Prop(fees, "service")))
            {
                return "malformed";
            }
            return "tenancy";
        }

        // -- the creator's shard ----------------------------------------------------------------

        private static JsonElement CopyFeeConfig(JsonElement st, string tenantId)
        {
            var copy = Prop(st, "copy");
            if (copy.ValueKind == JsonValueKind.Object && Str(Prop(copy, "tenantId")) == tenantId)
            {
                var fc = Prop(copy, "feeConfig");
                if (IsObjectLike(fc)) return fc;
            }
            return default;
        }

        private static bool IsShardOf(JsonElement st, string tenantId, int index) =>
            st.ValueKind == JsonValueKind.Object && Str(Prop(st, "kind")) == "varnir.tenant.shard"
            && Str(Prop(st, "tenantId")) == tenantId
            && Prop(st, "index").ValueKind == JsonValueKind.Number && Prop(st, "index").TryGetDouble(out var i) && i == index;

        private static async Task<(string Id, JsonElement State)> FollowCopies(
            string tenantId, string creator, int index, Func<string, Task<JsonElement?>> readStream)
        {
            var tried = new List<int>();
            for (; ; )
            {
                tried.Add(index);
                var id = TenantTag.ShardStreamId(tenantId, index);
                var st = await readStream(id).ConfigureAwait(false);
                if (st is null || !IsShardOf(st.Value, tenantId, index))
                {
                    throw new InvalidOperationException("the creator shard is not a shard of the tenancy");
                }
                var fc = CopyFeeConfig(st.Value, tenantId);
                if (fc.ValueKind == JsonValueKind.Undefined) return (id, st.Value);
                int next;
                try
                {
                    next = TenantTag.ShardIndexFor(creator, fc);
                }
                catch (Exception)
                {
                    // The copy cannot place anyone: the contract reads it as malformed and pays fee-free from any shard of the tenancy.
                    return (id, st.Value);
                }
                if (next == index) return (id, st.Value);
                if (tried.Contains(next) || tried.Count >= 3)
                {
                    throw new InvalidOperationException("the tenancy's shard copies disagree on the creator's shard");
                }
                index = next;
            }
        }

        /// <summary>
        /// The creator's shard of the invoice's tenancy, as the contract proves it (a copy of minigate's
        /// <c>invoiceCreatorShard</c>): the shard whose own copy's fee config places the creator on it. Starts from the
        /// master's fee config, then follows the shard's copy; when the master cannot be read or cannot place the creator,
        /// starts again from shard 0's copy. <paramref name="readStream"/> returns null for a stream that is absent.
        /// </summary>
        internal static async Task<(string Id, JsonElement State)> InvoiceCreatorShard(
            string tenantId, string creator, Func<string, Task<JsonElement?>> readStream)
        {
            Exception first;
            try
            {
                var master = await readStream(tenantId).ConfigureAwait(false);
                if (master is null || Str(Prop(master.Value, "kind")) != "varnir.tenant" || Str(Prop(master.Value, "tenantId")) != tenantId)
                {
                    throw new InvalidOperationException("not the tenant master");
                }
                return await FollowCopies(tenantId, creator, TenantTag.ShardIndexFor(creator, Prop(master.Value, "feeConfig")), readStream)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                first = e;
            }
            int start;
            try
            {
                var s0 = await readStream(TenantTag.ShardStreamId(tenantId, 0)).ConfigureAwait(false);
                var fc = s0 is not null && IsShardOf(s0.Value, tenantId, 0) ? CopyFeeConfig(s0.Value, tenantId) : default;
                if (fc.ValueKind == JsonValueKind.Undefined) throw first;
                start = TenantTag.ShardIndexFor(creator, fc);
            }
            catch (Exception)
            {
                throw first;
            }
            return await FollowCopies(tenantId, creator, start, readStream).ConfigureAwait(false);
        }

        /// <summary>
        /// Why the contract would refuse a payment of an open invoice priced from shard state <paramref name="st"/> as
        /// "retry later", or null (<c>invoiceUnpriceable</c>): a usable fee config copy, and an <c>invoice.service</c>
        /// credit price of 1 to 1,000,000 unless the tenancy is off (suspended, a sub-tenant).
        /// </summary>
        internal static string? InvoiceUnpriceable(JsonElement st, string tenantId, long nowMs)
        {
            var copy = Prop(st, "copy");
            if (copy.ValueKind != JsonValueKind.Object) return "the shard holds no fee config copy yet";
            var epoch = Prop(copy, "epoch");
            if (!(epoch.ValueKind == JsonValueKind.Number && epoch.GetDouble() == TenantTag.CopyEpoch))
            {
                return "the shard's fee config copy is from another contract epoch";
            }
            var validUntil = Prop(copy, "validUntil");
            if (!IsSafeInteger(validUntil) || !(nowMs <= validUntil.GetDouble())) return "the shard's fee config copy has lapsed";
            var fc = Prop(copy, "feeConfig");
            if (Str(Prop(copy, "tenantId")) != tenantId || !IsSafeInteger(Prop(copy, "seq")) || !Truthy(fc) || !IsObjectLike(fc)
                || !IsInteger(Prop(fc, "version")))
            {
                return "the shard's fee config copy is malformed";
            }
            if (Prop(copy, "suspended").ValueKind != JsonValueKind.False || Prop(copy, "parentId").ValueKind == JsonValueKind.String) return null;
            var prices = Prop(copy, "creditPrices");
            var cp = prices.ValueKind == JsonValueKind.Object ? Prop(prices, "invoice.service") : default;
            if (!IsInteger(cp) || cp.GetDouble() < 1 || cp.GetDouble() > 1000000) return "the tenancy has no invoice.service credit price";
            return null;
        }

        // -- the payer's tenancy ----------------------------------------------------------------

        /// <summary>
        /// The payer's membership record (<c>tm</c>), or default. No lease (2026-11-30): any record counts, as the ledger
        /// counts it; <c>tm.expires</c> is not read. <paramref name="at"/> is kept for callers.
        /// </summary>
        private static JsonElement LiveRecord(JsonElement? payerDoc, long at)
        {
            _ = at;
            if (payerDoc is not { } doc) return default;
            var tm = Prop(doc, "tm");
            return tm.ValueKind == JsonValueKind.Object ? tm : default;
        }

        private static Invoices.PayRefusal Refuse(VarnirErrorCode code, string message) => new Invoices.PayRefusal(code, message);

        private static string SuspendedMessage(string tenantId) =>
            $"This identity's tenancy {tenantId} is suspended, so a payment tagged with it is refused (revoked or suspended): leave the tenancy, or pay the invoice's address on L1. Nothing was signed.";

        /// <summary>
        /// Whether the payer pays as a tenancy member (decisions Q1, Q2): <c>payInvoicePayerTenancy</c>. <paramref name="at"/> is
        /// max(now, $expire). <paramref name="recordMaster"/> is the master <c>tm.m</c> names, read with agreed reads
        /// (<paramref name="recordMasterRead"/> true with a null value: the nodes agree it is absent); pass
        /// <paramref name="recordMasterRead"/> false until the result asks for a <see cref="PayerTenancyResult.Lookup"/>.
        /// </summary>
        internal static PayerTenancyResult PayerTenancy(
            JsonElement invoice, string payer, JsonElement? payerDoc, long at, string? named,
            bool recordMasterRead = false, JsonElement? recordMaster = null)
        {
            if (named is not null) return new PayerTenancyResult { TenantId = named, Named = true };
            var tm = LiveRecord(payerDoc, at);
            if (tm.ValueKind != JsonValueKind.Object) return new PayerTenancyResult();
            var ownText = Str(Prop(invoice, "tenantId"));
            var own = ownText is not null && Hex64.IsMatch(ownText) ? ownText : null;
            var h = Str(Prop(tm, "h"));
            if (own is not null && h is not null && h == HashFor(own, string.Empty, payer))
            {
                return new PayerTenancyResult { TenantId = own };
            }
            var m = TenantTag.MembershipMasterOf(tm);
            if (m is null)
            {
                return new PayerTenancyResult
                {
                    Error = Refuse(
                        VarnirErrorCode.Validation,
                        "This identity belongs to a tenancy that its membership record does not name, and a member's payment carries its tenancy's tag: pass tenant: {id} naming that tenancy. Nothing was signed."),
                };
            }
            if (!recordMasterRead) return new PayerTenancyResult { Lookup = m };
            if (recordMaster is not { } master || Str(Prop(master, "kind")) != "varnir.tenant" || Str(Prop(master, "tenantId")) != m)
            {
                return new PayerTenancyResult();
            }
            if (h != TenantTag.TenantMemberHash(master, payer))
            {
                return new PayerTenancyResult
                {
                    Error = Refuse(
                        VarnirErrorCode.Validation,
                        m == own
                            ? "This identity's membership record names this invoice's tenancy but does not match it (it may be out of date): join the tenancy again, or pay the invoice's address on L1. Nothing was signed."
                            : $"This identity's membership record names tenancy {m} but does not match it (it may be out of date): join the tenancy again, or pay the invoice's address on L1. Nothing was signed."),
                };
            }
            var revoked = Prop(master, "revokedBefore");
            var revokedBefore = IsSafeInteger(revoked) ? revoked.GetDouble() : 0;
            var issued = Prop(tm, "issued");
            if (!(IsSafeInteger(issued) && issued.GetDouble() > revokedBefore)) return new PayerTenancyResult();
            if (Truthy(Prop(master, "suspended")))
            {
                return new PayerTenancyResult { Error = Refuse(VarnirErrorCode.ContractRejected, SuspendedMessage(m)) };
            }
            var parent = Str(Prop(master, "parentId"));
            return new PayerTenancyResult
            {
                Error = Refuse(
                    VarnirErrorCode.Validation,
                    $"This identity belongs to tenancy {m}{(parent is not null ? $" (a sub-tenancy of {parent})" : string.Empty)}, not the invoice's, and a member's payment carries its own tenancy's tag: pass tenant: {{id: '{m}'}} to pay as its member. Nothing was signed."),
            };
        }

        /// <summary>sha256(tenantId|subId|payer|varnir.tenant.member): the record's hash for a tenancy with no parent.</summary>
        private static string HashFor(string tenantId, string subId, string payer)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var digest = sha.ComputeHash(new System.Text.UTF8Encoding(false).GetBytes(tenantId + "|" + subId + "|" + payer + "|varnir.tenant.member"));
            var hex = new System.Text.StringBuilder(digest.Length * 2);
            foreach (var b in digest) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        internal static string SuspendedText(string tenantId) => SuspendedMessage(tenantId);

        /// <summary>
        /// The refusal for a caller that cannot name a tenancy or show a member's fee
        /// (<c>PayInvoiceMemberMode.Refuse</c>): a payer with a live membership record at <paramref name="at"/>, else null.
        /// </summary>
        internal static Invoices.PayRefusal? MemberHereProblem(JsonElement? payerDoc, long at)
        {
            var tm = LiveRecord(payerDoc, at);
            if (tm.ValueKind != JsonValueKind.Object) return null;
            var m = TenantTag.MembershipMasterOf(tm);
            return Refuse(
                VarnirErrorCode.Validation,
                $"This identity belongs to {(m is not null ? "tenancy " + m : "a tenancy")}; paying invoices from the balance as a tenancy member is not available here yet. Pay the invoice's address on L1. Nothing was signed.");
        }

        // -- approvals (decision Q4) ------------------------------------------------------------

        /// <summary>
        /// The key and approval refusals of paying an invoice (<c>payInvoiceApprovalProblem</c>), or null: a payment that
        /// names a tenancy is never raised for approval, so it is refused before signing when it would be.
        /// <paramref name="key"/> null: the signing key was not found, the retryable <c>NodeUnreachable</c>.
        /// <para>
        /// <paramref name="tagFreeOn"/> (M-B, the held-fee decision for policy members): with tag-free
        /// tenancy fees on, the ledger takes a member's TAGGED payment from a key with a spending policy (the policy
        /// measures amount plus fee) and raises one that needs approval with the payer's tenancy fee held in escrow on the
        /// proposal, so neither is refused here. Off (the default, and whenever the switch could not be read), both are
        /// refused as before. An untagged payment of a tenancy invoice is refused either way.
        /// </para>
        /// </summary>
        internal static Invoices.PayRefusal? ApprovalProblem(
            JsonElement? payerDoc, PayKey? key, OrderAsset give, bool tagged, bool tenancyInvoice, bool tagFreeOn = false)
        {
            if (!tagged && !tenancyInvoice) return null;
            if (key is null)
            {
                return Refuse(
                    VarnirErrorCode.NodeUnreachable,
                    "this client's key was not found among the identity's ledger keys, so whether the payment needs approval is unknown. Nothing was signed. Try again.");
            }
            JsonElement? policy = null;
            if (payerDoc is { } doc && key.Hash is not null)
            {
                var restrictions = Prop(doc, "restrictions");
                var entry = restrictions.ValueKind == JsonValueKind.Object ? Prop(restrictions, key.Hash) : default;
                var fromEntry = entry.ValueKind == JsonValueKind.Object ? Prop(entry, "policy") : default;
                if (Truthy(fromEntry)) policy = fromEntry;
            }
            if (policy is null && key.Policy is { } listed && Truthy(listed)) policy = listed;
            var held = tagged && tagFreeOn;
            if (tagged && policy is not null && !held)
            {
                return Refuse(
                    VarnirErrorCode.Validation,
                    "a key with a spending policy cannot send a payment tagged with its tenancy (the ledger refuses it): pay with the identity's owner key, or pay the invoice's address on L1. Nothing was signed.");
            }
            if (!held && OrderProposals.OrderNeedsApproval(payerDoc ?? default, key.Stake, policy, give))
            {
                return Refuse(
                    VarnirErrorCode.Validation,
                    $"this payment needs a co-signer's or the treasury's approval, and a payment that names a tenancy ({(tenancyInvoice ? "a tenancy invoice" : "the payer's tenancy tag")}) cannot be raised for approval: pay with the identity's owner key, or pay the invoice's address on L1. Nothing was signed.");
            }
            return null;
        }

        // -- the member's payment ---------------------------------------------------------------

        /// <summary>
        /// The <c>payinvoice</c> a tenancy MEMBER signs (<c>buildMemberPayInvoice</c>): its tagged transfer to the invoice's
        /// creator with <c>invoiceId</c> and <c>ref</c> on <c>$i.owner</c>, <c>$entry: payinvoice</c>, and the invoice, its
        /// wallet and (a tenancy invoice) the creator's shard as <c>$o.invoiceTenant</c>. The payer is debited the amount
        /// plus <c>Quote.Fee</c> (its own tenancy's transfer fee, <c>t</c>).
        /// </summary>
        internal static MembershipTransfer BuildMemberPayInvoice(
            string contract, string ns, string payer, string invoice, string wallet, string creator, string network, string token,
            string amount, string? invoiceTenant, string tenantId, JsonElement master, JsonElement? parent, JsonElement payerState,
            long expireAt, long? now)
        {
            var ownerExtra = new JsonObject();
            ownerExtra.Set("invoiceId", invoice);
            ownerExtra.Set("ref", invoice);
            var built = TenantTag.BuildMembershipTransfer(new MembershipTransferInput
            {
                CryptoTransferId = contract,
                Namespace = ns,
                From = payer,
                To = creator,
                Network = network,
                Token = token,
                Amount = amount,
                TenantId = tenantId,
                Master = master,
                Parent = parent,
                SenderState = payerState,
                Expire = expireAt,
                Now = now,
                OwnerExtra = ownerExtra,
            });
            var tx = built.Tx;
            tx.Set("$entry", "payinvoice");
            var outputs = (JsonObject)tx.Get("$o")!;
            var invoiceRef = new JsonObject();
            invoiceRef.Set("$stream", invoice);
            outputs.Set("invoice", invoiceRef);
            var walletRef = new JsonObject();
            walletRef.Set("$stream", wallet);
            outputs.Set("wallet", walletRef);
            if (!string.IsNullOrEmpty(invoiceTenant))
            {
                var shardRef = new JsonObject();
                shardRef.Set("$stream", invoiceTenant!);
                outputs.Set("invoiceTenant", shardRef);
            }
            return built;
        }

        // -- what the tenancy takes -------------------------------------------------------------

        /// <summary>
        /// About the most the invoice's tenancy takes from <paramref name="amount"/> (<c>invoiceQuote(...).serviceFee</c>
        /// on the invoice's snapshot terms): bps of the gross rounded down, at least the minimum, plus the flat part, at most
        /// half the gross. "0" for terms that do not parse.
        /// </summary>
        internal static string ServiceFee(JsonElement fees, string amount)
        {
            var service = Prop(fees, "service");
            var bps = Prop(service, "bps");
            var min = Str(Prop(service, "min"));
            var flat = Str(Prop(service, "flat"));
            if (!IsInteger(bps) || min is null || flat is null || !Digits.IsMatch(min) || !Digits.IsMatch(flat)) return "0";
            var a = BigInteger.Parse(amount, NumberStyles.None, CultureInfo.InvariantCulture);
            var basis = a * new BigInteger(bps.GetDouble()) / 10000;
            var minimum = BigInteger.Parse(min, NumberStyles.None, CultureInfo.InvariantCulture);
            if (basis < minimum) basis = minimum;
            var fee = basis + BigInteger.Parse(flat, NumberStyles.None, CultureInfo.InvariantCulture);
            var half = a / 2;
            return (fee < half ? fee : half).ToString(CultureInfo.InvariantCulture);
        }
    }
}
