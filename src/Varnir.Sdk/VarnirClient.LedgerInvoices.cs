using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>What <c>CreateInvoiceAsync</c> does when the asked amount is already open on the wallet.</summary>
    public enum AmountTakenMode
    {
        /// <summary>
        /// The default: decline. The error's <see cref="VarnirException.NextFreeAmount"/> is the free one
        /// (decision 2026-11-25 #4: declined, never adjusted).
        /// </summary>
        Refuse = 0,

        /// <summary>
        /// An explicit opt-in: use the next free amount and say so
        /// (<see cref="VarnirInvoice.AmountAdjusted"/>); the payer pays the RETURNED amount.
        /// </summary>
        NextFree = 1,
    }

    /// <summary>An invoice to create ON THE LEDGER, see <see cref="VarnirClient.CreateInvoiceAsync(CreateInvoiceOptions, CancellationToken)"/>.</summary>
    /// <remarks>
    /// What the ledger holds is only the wallet, network, token, amount and the
    /// expiry. <see cref="Name"/>, <see cref="Description"/>, <see cref="Reference"/> and
    /// <see cref="CallbackUrl"/> are the scanner's display copy and stay there;
    /// <see cref="Name"/> is required for that copy.
    /// </remarks>
    public sealed class CreateInvoiceOptions
    {
        /// <summary>Required (the display copy).</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>A human decimal (<c>"25.50"</c>), scaled to raw units at the token's decimals.</summary>
        public string Amount { get; set; } = string.Empty;

        /// <summary>The chain alias or ledger code (<c>"niles"</c>). Give it, or <see cref="WalletId"/>.</summary>
        public string? Chain { get; set; }

        /// <summary>
        /// Names one of this identity's wallets (the chain is then read from it). Null reuses a wallet the
        /// account owns on <see cref="Chain"/>.
        /// </summary>
        public string? WalletId { get; set; }

        /// <summary><c>native</c> (the default), a token address from the registry, or its unambiguous symbol (<c>USDT</c>).</summary>
        public string Currency { get; set; } = "native";

        /// <summary>Always claim a fresh address; it counts towards the plan's wallet allowance. Refused with <see cref="FixedExpireAt"/>.</summary>
        public bool NewWallet { get; set; }

        /// <summary>The kind of key a claimed wallet uses.</summary>
        public string KeyMethod { get; set; } = "standard";

        /// <summary>
        /// The invoice's expiry, ms since the epoch (at most 30 days on the ledger's own clock; the default
        /// leaves a margin under that). Not with <see cref="ExpiresIn"/>, and refused with <see cref="FixedExpireAt"/>.
        /// </summary>
        public long? ExpiresAt { get; set; }

        /// <summary>The invoice stays open this long (from now, or from the retry token's own time).</summary>
        public TimeSpan? ExpiresIn { get; set; }

        /// <summary>What to do when the asked amount is already open on the wallet.</summary>
        public AmountTakenMode OnAmountTaken { get; set; } = AmountTakenMode.Refuse;

        /// <summary>The display copy's description.</summary>
        public string? Description { get; set; }

        /// <summary>The display copy's reference (unique per account on the scanner).</summary>
        public string? Reference { get; set; }

        /// <summary>The webhook URL.</summary>
        public string? CallbackUrl { get; set; }

        /// <summary>
        /// The RETRY TOKEN, and it IS the expiry: with it <see cref="ExpiresAt"/> is refused and the invoice's
        /// expiry is derived from it (ms; a few minutes ahead, at most 30 minutes). See
        /// <see cref="VarnirClient.CreateInvoiceAsync(CreateInvoiceOptions, CancellationToken)"/>.
        /// </summary>
        public long? FixedExpireAt { get; set; }
    }

    /// <summary>What <c>PayInvoiceAsync</c> does for a payer that belongs to a tenancy.</summary>
    public enum PayInvoiceMemberMode
    {
        /// <summary>Pay tagged with the payer's tenancy (the default).</summary>
        Allow,

        /// <summary>
        /// Refuse a payer with a live membership record before signing, with a plain message: for a surface that cannot
        /// name a tenancy or show a member's fee.
        /// </summary>
        Refuse,
    }

    /// <summary>An invoice paid from a ledger balance (<c>PayInvoiceAsync</c>).</summary>
    public sealed class VarnirInvoicePayment
    {
        /// <summary>The invoice id.</summary>
        public string InvoiceId { get; }

        /// <summary>The <c>payinvoice</c> transaction's umid.</summary>
        public string Umid { get; }

        /// <summary>The new-recipient hold that took the payment (debited, the invoice reserved), else null.</summary>
        public TransferHold? Hold { get; }

        /// <summary>Set when the payment was over a co-sign or treasury threshold: nothing moved.</summary>
        public TransferProposal? Proposal { get; }

        /// <summary>True when the new-recipient hold took the payment.</summary>
        public bool Held => Hold != null;

        /// <summary>
        /// About the most the invoice's tenancy takes from the amount (<c>s</c>, from the terms signed into the invoice;
        /// "0" for a hub or malformed invoice). The ledger takes the lower of that and the tenancy's current rule, so
        /// usually less, but it can be 1 smallest unit above a quoted 0 (a minimum). The merchant receives amount - s.
        /// </summary>
        public string ServiceFee { get; }

        /// <summary>The payer's own tenancy fee <c>t</c>, debited on top of the amount (the tag's maxFee; "0" for an untagged payer).</summary>
        public string PayerFee { get; }

        /// <summary>The invoice creator's shard the payment writes (a tenancy invoice), else null.</summary>
        public string? InvoiceShardId { get; }

        /// <summary>The member payer's own shard the payment writes (a tagged payment), else null.</summary>
        public string? PayerShardId { get; }

        internal VarnirInvoicePayment(
            string invoiceId, string umid, TransferHold? hold, TransferProposal? proposal,
            string serviceFee = "0", string payerFee = "0", string? invoiceShardId = null, string? payerShardId = null)
        {
            InvoiceId = invoiceId;
            Umid = umid;
            Hold = hold;
            Proposal = proposal;
            ServiceFee = serviceFee;
            PayerFee = payerFee;
            InvoiceShardId = invoiceShardId;
            PayerShardId = payerShardId;
        }
    }

    /// <summary>A cancelled ledger invoice: its id and the cancel transaction.</summary>
    public sealed class VarnirInvoiceCancel
    {
        /// <summary>The invoice id.</summary>
        public string Id { get; }

        /// <summary>The cancel transaction's umid (null when the answer carried none).</summary>
        public string? Umid { get; }

        internal VarnirInvoiceCancel(string id, string? umid)
        {
            Id = id;
            Umid = umid;
        }
    }

    /// <summary>The scanner's answer to <c>RegisterInvoiceAsync</c>.</summary>
    public sealed class VarnirRegisteredInvoice
    {
        /// <summary>The invoice id.</summary>
        public string Id { get; }

        /// <summary>The hosted page's path on the API origin (<c>/pay/&lt;id&gt;</c>).</summary>
        public string Path { get; }

        internal VarnirRegisteredInvoice(string id, string path)
        {
            Id = id;
            Path = path;
        }
    }

    public sealed partial class VarnirClient
    {
        private static readonly Regex StreamIdPattern = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.Compiled);

        private static readonly Regex InvoiceTokenAddress =
            new Regex(@"\A((0x)?[0-9a-fA-F]{20,}|T[1-9A-HJ-NP-Za-km-z]{33})\z", RegexOptions.Compiled);

        private static readonly Regex RawAmountPattern = new Regex(@"\A[1-9][0-9]{0,29}\z", RegexOptions.Compiled);

        /// <summary>
        /// The scanner's refusals that only mean "not yet": it cannot see the new invoice on its node, or the
        /// ledger could not be read just then, or a just-claimed wallet is not in its wallet table yet, or the
        /// creating transaction is not in its ledger read yet.
        /// </summary>
        private static readonly Regex RegisterLag = new Regex(
            "may not have reached every node|could not be read just now|No such invoice on the ledger"
            + "|is not one of this identity's wallets here|created that stream is not on the ledger",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Varnir.Invoices' own refusals of THIS wallet (walletRefusal): another wallet of the account may do.</summary>
        private static readonly Regex InvoiceWalletRefusal = new Regex(
            @"Invoices - (the wallet (is not a deposit wallet|is a signing record|was replaced|cannot take an invoice)"
            + @"|\$o\.wallet is not a wallet|Bitcoin invoices are not paid)",
            RegexOptions.Compiled);

        /// <summary>
        /// How long after a token's <c>$expire</c> a transaction that a node accepted may still commit: the
        /// node's contract run timeout (20 minutes) plus 5 minutes. Only after this and a clock-skew margin is
        /// "no open invoice under this token" the answer (it can still have been paid or cancelled).
        /// </summary>
        private const long LateCommitWindowMs = 25L * 60 * 1000;

        private const long ClockSkewMarginMs = 60L * 1000;

        /// <summary>The longest a retry token may lie ahead (it is the transaction's own expiry).</summary>
        private const long MaxTokenAheadMs = 30L * 60 * 1000;

        /// <summary>How many create transactions one call may sign for one wallet while it follows the ledger's answers.</summary>
        private const int InvoiceCreateAttempts = 4;

        /// <summary>The most a followed next-free amount may lie above the asked one (the contract's open-entry bound).</summary>
        private const int MaxAmountAdjustment = 50;

        private const int MaxAmountDigits = 30;

        /// <summary>The clock the invoice logic reads (ms since the epoch). Settable so tests can fix it.</summary>
        internal Func<long> InvoiceNowMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>How many times a registration the scanner refused only as "not yet" is retried.</summary>
        internal int InvoiceRegisterRetries { get; set; } = 8;

        /// <summary>The pause between those retries.</summary>
        internal TimeSpan InvoiceRegisterRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

        /// <summary>
        /// The backoff between reads of a wallet this call has just claimed: AssignOwner returns when it
        /// commits, before every node has applied it.
        /// </summary>
        internal IReadOnlyList<TimeSpan> ClaimedWalletReadDelays { get; set; } = new[]
        {
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
        };

        // -- configuration ----------------------------------------------------------------------

        private static VarnirException InvoiceRefusal(string message) =>
            new VarnirException(VarnirErrorCode.Validation, message);

        private string InvoicesContractId()
        {
            if (!Config.Contracts.TryGetValue("invoices", out var id) || string.IsNullOrEmpty(id))
            {
                throw InvoiceRefusal(
                    "Invoices are not on the ledger on this network (the config has no 'invoices' contract). "
                    + "Pass a NetworkConfig whose Contracts name 'invoices' (the Varnir.Invoices id) when the scanner "
                    + "has it switched on, or use CreateScannerInvoiceAsync where it has not.");
            }
            return id;
        }

        private void RequireInvoiceReads(string action)
        {
            if (Config.LedgerNodes.Count == 0)
            {
                throw InvoiceRefusal(
                    action + " reads the wallet and invoice streams straight from the ledger nodes: the config needs "
                    + "LedgerNodes (the public node URLs, in node order).");
            }
        }

        /// <summary>
        /// The number of agreeing nodes an invoice read needs: the client's own quorum when its invoices contract
        /// is the testnet's (or with <c>allowSingleNodeInvoiceReads</c>), else at least 2. An explicit signal,
        /// never a guess from host names.
        /// </summary>
        private int InvoiceQuorum()
        {
            var testnet = Config.Contracts.TryGetValue("invoices", out var id) && id == Invoices.TestnetContractId;
            if (testnet || _allowSingleNodeInvoiceReads) return _nodeReadQuorum;
            return Math.Max(_nodeReadQuorum, 2);
        }

        private void RequireInvoiceQuorum(string action)
        {
            var need = InvoiceQuorum();
            if (Config.LedgerNodes.Count < need)
            {
                throw InvoiceRefusal(
                    $"{action}: outside the testnet, give at least {need} LedgerNodes (invoice reads need {need} agreeing "
                    + "nodes; allowSingleNodeInvoiceReads is only for a private dev/test ledger). Got "
                    + Config.LedgerNodes.Count.ToString(CultureInfo.InvariantCulture) + ".");
            }
        }

        /// <summary>
        /// The ledger read behind the pay-to address, the amount recompute and the retry lookups. Its strength is
        /// <see cref="InvoiceQuorum"/> nodes agreeing, and the gateway fallback is NEVER used here: a gateway must
        /// not be able to name the address a customer pays.
        /// </summary>
        private async Task<(JsonElement? Doc, string Why, bool Absent)> InvoiceReadOneAsync(string id, CancellationToken ct)
        {
            var reads = await ReadAgreedCoreAsync(new[] { id }, InvoiceQuorum(), false, ct).ConfigureAwait(false);
            return reads[id];
        }

        private static string? Text(JsonElement doc, string name) =>
            doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static bool Has(JsonElement doc, string name) =>
            doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty(name, out _);

        private static bool IsTruthy(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.String: return !string.IsNullOrEmpty(value.GetString());
                case JsonValueKind.Number: return !(value.TryGetDouble(out var d) && d == 0);
                case JsonValueKind.Object:
                case JsonValueKind.Array: return true;
                default: return false;
            }
        }

        // -- candidates -------------------------------------------------------------------------

        /// <summary>A wallet an invoice may be paid to, with its ledger state read lazily.</summary>
        private sealed class InvoiceCandidate
        {
            internal string Id = string.Empty;

            /// <summary>The address as listed or claimed; replaced by the ledger's once bound.</summary>
            internal string Address = string.Empty;

            internal VarnirWallet Wallet = null!;

            /// <summary>The agreed ledger state (null when unreadable or agreed absent).</summary>
            internal JsonElement? State;

            internal bool Loaded;

            /// <summary>Why the agreed ledger state does not bind this wallet to this identity and chain ("" when it does).</summary>
            internal string Problem = string.Empty;

            /// <summary>The alias of the chain the invoice is for.</summary>
            internal string Chain = string.Empty;

            /// <summary>The read failed (no agreeing nodes), as opposed to the nodes agreeing it does not exist.</summary>
            internal bool Unreadable;

            internal string Why = string.Empty;

            /// <summary>This call has just claimed it; the ledger may not show it yet.</summary>
            internal bool Claimed;
        }

        private static InvoiceCandidate CandidateOf(VarnirWallet wallet, bool claimed) => new InvoiceCandidate
        {
            Id = wallet.Id,
            Address = wallet.Address,
            Wallet = wallet,
            Chain = Networks.ChainFromLedgerCode(wallet.Chain) ?? string.Empty,
            Claimed = claimed,
        };

        /// <summary>Reads the candidate's ledger state once and binds it to this identity and chain.</summary>
        private async Task ViewAsync(InvoiceCandidate cand, InvoicePlan? plan, CancellationToken ct)
        {
            if (cand.Loaded) return;
            var read = await InvoiceReadOneAsync(cand.Id, ct).ConfigureAwait(false);
            var state = read.Doc;
            var why = read.Why;
            var absent = read.Absent;

            bool Lagging() => state is null || string.IsNullOrEmpty(Text(state.Value, "owner"));
            if (cand.Claimed)
            {
                // Read until the ledger shows the assignment (no owner yet is lag, not a lie). A different
                // owner, or an address other than the claim's, is not retried.
                foreach (var delay in ClaimedWalletReadDelays)
                {
                    if (!Lagging()) break;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                    read = await InvoiceReadOneAsync(cand.Id, ct).ConfigureAwait(false);
                    state = read.Doc;
                    why = read.Why;
                    absent = read.Absent;
                }
                if (Lagging())
                {
                    throw new VarnirException(
                        VarnirErrorCode.OutcomeUnknown,
                        $"The wallet this call claimed ({cand.Id}) is not yet visible as yours on the ledger nodes. "
                        + SignedNote(plan) + " Retry with WalletId set to it: never claim again.")
                    {
                        WalletId = cand.Id,
                    };
                }
            }

            cand.Loaded = true;
            cand.Problem = string.Empty;
            cand.Unreadable = false;
            cand.State = state;
            if (state is null)
            {
                cand.Unreadable = !absent;
                cand.Why = why;
                cand.Problem = cand.Unreadable
                    ? "its ledger state could not be read, so its pay-to address is unverified"
                    : "the ledger nodes agree it does not exist";
                return;
            }

            // The pay-to address always comes from the agreed ledger state of the wallet, never from a gateway's
            // wallet listing: check the binding before anything is signed.
            var doc = state.Value;
            var address = Text(doc, "address");
            var network = Text(doc, "network");
            var alias = network is null ? null : Networks.ChainFromLedgerCode(network);
            if (Text(doc, "owner") != Identity)
            {
                cand.Problem = "the ledger says it belongs to another identity";
            }
            else if (string.IsNullOrEmpty(address))
            {
                cand.Problem = "the ledger state names no address";
            }
            else if (cand.Address.Length > 0 && cand.Address != address)
            {
                cand.Problem = "the wallet listing's address differs from the ledger's";
            }
            else if (alias is null || (cand.Chain.Length > 0 && alias != cand.Chain))
            {
                cand.Problem = "the ledger says it is on another network";
            }
            else
            {
                cand.Address = address!;
                var keyMethod = Text(doc, "keyMethod");
                cand.Wallet = new VarnirWallet(
                    cand.Id, address!, alias, Networks.ChainConfig(alias).NativeSymbol,
                    string.IsNullOrEmpty(keyMethod) ? cand.Wallet.KeyMethod : keyMethod!);
            }
        }

        /// <summary>
        /// What is true about this call's signatures so far: nothing signed, or every signed create refused
        /// (nothing committed). "Nothing was signed" only while it is true.
        /// </summary>
        private static string SignedNote(InvoicePlan? plan) =>
            plan != null && plan.SignedAny
                ? "Every create this call signed was refused, so nothing was committed."
                : "Nothing was signed.";

        private static VarnirException NoUsableWallet(InvoicePlan? plan) => InvoiceRefusal(
            "no usable wallet: claim one with CreateWalletAsync() and pass WalletId (a call with FixedExpireAt "
            + "never claims a wallet, as the first call may have claimed one the wallet list does not show yet: "
            + "its failure carried it as WalletId). " + SignedNote(plan));

        private static VarnirException NextAmountTooLong(InvoicePlan? plan) => InvoiceRefusal(
            "This amount is taken on the wallet and the next free amount would have more than 30 digits, which no "
            + "invoice may have. " + SignedNote(plan) + " Use another amount or wallet.");

        private sealed class InvoiceHit
        {
            internal string Id = string.Empty;
            internal string? Umid;
            internal string Amount = string.Empty;
        }

        /// <summary>Everything one create call has settled before it touches a wallet.</summary>
        private sealed class InvoicePlan
        {
            internal string Contract = string.Empty;
            internal ChainConfig Cfg = null!;
            internal string TokenKey = string.Empty;
            internal int Decimals;
            internal string AskedRaw = string.Empty;
            internal long Expires;
            internal AmountTakenMode Mode;
            internal CreateInvoiceOptions Options = null!;
            internal bool HasToken => Options.FixedExpireAt.HasValue;

            /// <summary>The creator's tenancy on a member-signed invoice (null: a hub invoice).</summary>
            internal MemberTenancy? Tenancy;

            /// <summary>Whether this call has signed a create yet: "nothing was signed" is true only while it has not.</summary>
            internal bool SignedAny;
        }

        /// <summary>The tenancy a member's invoice belongs to, with the terms a member-signed invoice carries.</summary>
        private sealed class MemberTenancy
        {
            internal string Id = string.Empty;
            internal long Version;
            internal string ShardId = string.Empty;
            internal InvoiceFees Fees = null!;
        }

        // -- create -----------------------------------------------------------------------------

        /// <summary>
        /// Creates an invoice ON THE LEDGER (<c>Varnir.Invoices</c> <c>create</c>).
        /// </summary>
        /// <remarks>
        /// <para>
        /// This identity builds and signs the create locally with its own owner key and sends it to the ledger
        /// nodes; the ledger decides, and from then on the ledger alone decides which payment pays it. Then it
        /// registers the display copy with the scanner (<see cref="RegisterInvoiceAsync"/>). The scanner holds no
        /// key and creates nothing. Needs the config's <c>invoices</c> contract and its <c>LedgerNodes</c>.
        /// </para>
        /// <para>
        /// <b>Wallet.</b> One invoice is paid to ONE wallet, on one chain, in one asset. By default this reuses a
        /// wallet the account already owns on <see cref="CreateInvoiceOptions.Chain"/>: the first one that is
        /// usable and not full, and only if there is none, or every one was read and found unusable, is one
        /// claimed. <see cref="CreateInvoiceOptions.WalletId"/> names a wallet yourself.
        /// <see cref="CreateInvoiceOptions.NewWallet"/> always claims a fresh address.
        /// </para>
        /// <para>
        /// <b>Same amount twice.</b> The ledger refuses a second open invoice for the same amount and asset on a
        /// wallet. By default (<see cref="AmountTakenMode.Refuse"/>) this throws and
        /// <see cref="VarnirException.NextFreeAmount"/> is the free one, computed HERE from an agreed read of the
        /// wallet, never taken from node text. <see cref="AmountTakenMode.NextFree"/> is an explicit opt-in: it
        /// uses that amount (at most 50 above the asked one) and <see cref="VarnirInvoice.AmountAdjusted"/> says
        /// so: the payer must pay the returned amount.
        /// </para>
        /// <para>
        /// <b>Errors.</b> <see cref="VarnirErrorCode.Validation"/> for an identity whose tenancy does not
        /// allow member-signed invoices (every invoice is member-signed; there is no gateway path), <see cref="VarnirErrorCode.NotOwner"/> when the key is not the identity's own owner key
        /// (stake 100), and the ledger's own refusal as <see cref="VarnirErrorCode.ContractRejected"/> for
        /// anything else. A network with no invoices contract (production today) is
        /// <see cref="VarnirErrorCode.Validation"/>: use <see cref="CreateScannerInvoiceAsync(IReadOnlyList{string}, string, string, string, string?, string?, string?, CancellationToken)"/>.
        /// </para>
        /// <para>
        /// <b>Retrying after a lost reply.</b> <see cref="CreateInvoiceOptions.FixedExpireAt"/> (ms, a few minutes
        /// ahead, at most 30) is the RETRY TOKEN, and it IS the expiry: with it
        /// <see cref="CreateInvoiceOptions.ExpiresAt"/> is refused and the invoice's expiry is derived from it, so
        /// only calls with the same token are the same logical request. If a call fails with
        /// <see cref="VarnirErrorCode.NodeUnreachable"/> or <see cref="VarnirErrorCode.OutcomeUnknown"/> the create
        /// MAY have committed: call again with the SAME arguments and mode (the same chain or wallet; NewWallet is
        /// refused with a token) and the SAME token. Before signing anything the SDK then scans ALL open entries of
        /// every candidate wallet for this network and asset, one wallet at a time, for this account's own open
        /// invoice with that expiry, whatever amount it was signed at, and returns (and registers) it instead of
        /// creating another. A call with a token NEVER claims a wallet: with no usable wallet it is
        /// <see cref="VarnirErrorCode.Validation"/>; pass <c>WalletId</c> (a failure after a claim carries it as
        /// <see cref="VarnirException.WalletId"/>). An unreadable wallet or invoice is
        /// <see cref="VarnirErrorCode.OutcomeUnknown"/>, never "not ours". A retry with the same token makes no
        /// second invoice when the rebuilt create is identical (same token, wallet and amount; classical keys at any
        /// build, every key at Activeledger build 51103 or more): the ledger refuses it as "Transaction Exists", and the SDK
        /// then reads the invoice its entry's umid names (sha256 of the <c>$tx</c> bytes, or of the whole entry as
        /// sent, both tried): ours and open is returned (and registered); ours and paid, cancelled or expired is
        /// <see cref="VarnirErrorCode.AlreadySettled"/> carrying <see cref="VarnirException.InvoiceId"/> (a new
        /// invoice needs a new token); anything else is OutcomeUnknown. A post-quantum signature is randomised, so
        /// below build 51103 the bytes differ on a resend and only the scan above finds the open invoice; if it was
        /// meanwhile paid, cancelled or expired, that resend (or one that picks another wallet or amount) makes a
        /// new one. Without a token there is
        /// no lookup: two calls are two invoices (or a clash), and a refusal after a node that timed out, or a
        /// "Transaction Exists", is OutcomeUnknown. A call that may need a retry should pass the token from the start.
        /// </para>
        /// <para>
        /// <b>Tenancy members.</b> A member of a tenancy in membership signing whose current invoice fee rule has
        /// <c>memberSigned: true</c> signs a tenancy invoice itself: the tag with the fee terms that apply now
        /// (<see cref="Invoices.InvoiceTermsFor"/>), its shard as an unsigned <c>$o.tenant</c>, <c>$r.tenant</c>, sent
        /// to the tenancy's entry node; the result's <see cref="VarnirInvoice.Tenant"/> says so. The tenancy is read
        /// before any wallet is claimed (without a token) or only after the retry scan missed (with one). Any other
        /// member is <see cref="VarnirErrorCode.Validation"/> (the tenancy does not allow member-signed invoices).
        /// </para>
        /// <para>
        /// <b>Deposit minimum.</b> An amount below its asset's published deposit minimum (a deposit that small is
        /// never registered, so the invoice could never be paid) is <see cref="VarnirErrorCode.Validation"/> before
        /// any wallet is read or anything signed (<see cref="Invoices.LedgerInvoiceMinimumProblem"/>).
        /// </para>
        /// <para>
        /// <b>The token must be unique per logical request</b> (a bare timestamp is not: add random milliseconds).
        /// Two different requests that share a token would be taken for each other: a hit at another amount than
        /// asked (lower, or any different in refuse mode) is <see cref="VarnirErrorCode.Validation"/>, but one at an
        /// equal or higher amount in next-free mode cannot be told from an adjustment, and the display copy of the
        /// invoice found is registered again (last write wins). A retry with a different wallet, expiry, mode or
        /// amount is a NEW request.
        /// </para>
        /// <para>
        /// A node that timed out can still commit the first transaction until the token has passed by 25 minutes
        /// (a node's contract run timeout plus 5 minutes; plus a minute for clock skew). A token in the past runs
        /// the lookup ONLY (nothing is ever signed) and returns the invoice found; a miss is
        /// <see cref="VarnirErrorCode.OutcomeUnknown"/> naming the time to wait until, and only after that time
        /// <see cref="VarnirErrorCode.NotFound"/> ("no OPEN invoice under this token; check ListInvoices before a new token").
        /// </para>
        /// <para>
        /// The reads that decide where a payer pays (the wallet's owner and address, the clash recompute, the retry
        /// lookups) never use the gateway fallback, and an "agreed" read is as strong as the node read quorum; for
        /// any invoices contract other than the testnet's they use at least 2 agreeing nodes.
        /// </para>
        /// <para>
        /// Only the identity's own owner key (stake 100) may create an invoice on the ledger: a scoped offledger
        /// key with <c>invoices:create</c> cannot.
        /// </para>
        /// </remarks>
        public async Task<VarnirInvoice> CreateInvoiceAsync(CreateInvoiceOptions options, CancellationToken ct = default)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            RequireInvoiceReads("CreateInvoiceAsync");
            var contract = InvoicesContractId();
            RequireInvoiceQuorum("CreateInvoiceAsync");
            if (string.IsNullOrWhiteSpace(options.Name)) throw InvoiceRefusal("CreateInvoiceAsync: a name is required.");
            if (options.OnAmountTaken != AmountTakenMode.Refuse && options.OnAmountTaken != AmountTakenMode.NextFree)
            {
                throw InvoiceRefusal("OnAmountTaken must be AmountTakenMode.NextFree or AmountTakenMode.Refuse.");
            }
            var hasWalletId = !string.IsNullOrEmpty(options.WalletId);
            if (hasWalletId && options.NewWallet) throw InvoiceRefusal("Give either WalletId or NewWallet, not both.");
            var hasToken = options.FixedExpireAt.HasValue;
            if (options.NewWallet && hasToken)
            {
                throw InvoiceRefusal(
                    "A retry (FixedExpireAt) must name the wallet the first call used: pass WalletId, not NewWallet "
                    + "(a new call would claim another wallet).");
            }
            if (!hasWalletId && string.IsNullOrEmpty(options.Chain))
            {
                throw InvoiceRefusal("CreateInvoiceAsync: give a Chain, or the WalletId to pay into.");
            }
            if (options.ExpiresAt.HasValue && options.ExpiresIn.HasValue)
            {
                throw InvoiceRefusal("Give either ExpiresAt or ExpiresIn, not both.");
            }
            var now = InvoiceNowMs();
            if (hasToken)
            {
                var token = options.FixedExpireAt!.Value;
                if (options.ExpiresAt.HasValue)
                {
                    throw InvoiceRefusal(
                        "FixedExpireAt (the retry token) already fixes the invoice's expiry: give ExpiresIn, or "
                        + "nothing, with it, not ExpiresAt.");
                }
                if (token <= 0) throw InvoiceRefusal("FixedExpireAt must be a time in ms.");
                if (token > now + MaxTokenAheadMs)
                {
                    throw InvoiceRefusal(
                        "FixedExpireAt is the transaction's expiry and the default invoice expiry derives from it: a "
                        + "few minutes ahead, at most 30 minutes (the ledger allows an invoice 30 days by default).");
                }
            }

            // A token already in the past is LOOKUP ONLY: no node can still commit its transaction, so a miss is
            // a definite "no open invoice under this token".
            var lookupOnly = hasToken && options.FixedExpireAt!.Value <= now;
            var baseTime = hasToken ? options.FixedExpireAt!.Value - Transactions.LedgerTxTtlMs : now;
            var expires = InvoiceExpiry(now, baseTime, options.ExpiresAt, options.ExpiresIn, lookupOnly);
            RequireKey("CreateInvoiceAsync");

            InvoiceCandidate? explicitWallet = null;
            var chain = options.Chain;
            if (hasWalletId)
            {
                explicitWallet = await InvoiceWalletFromLedgerAsync(options.WalletId!, hasToken, ct).ConfigureAwait(false);
                var network = Text(explicitWallet.State!.Value, "network")!;
                var alias = Networks.ChainFromLedgerCode(network);
                if (alias is null)
                {
                    throw InvoiceRefusal($"wallet {options.WalletId} is on '{network}', a network this build does not know.");
                }
                if (!string.IsNullOrEmpty(chain))
                {
                    var asked = Networks.ChainFromLedgerCode(chain!);
                    if (asked is null || asked != alias)
                    {
                        throw InvoiceRefusal($"wallet {options.WalletId} is on {alias}, not {chain}.");
                    }
                }
                chain = alias;
            }

            ChainConfig cfg;
            try
            {
                cfg = Networks.ChainConfig(chain!);
            }
            catch (ArgumentException)
            {
                throw InvoiceRefusal($"unknown chain '{chain}'");
            }
            var (tokenKey, decimals, symbol) = await InvoiceAssetAsync(cfg, options.Currency, ct).ConfigureAwait(false);
            string askedRaw;
            try
            {
                askedRaw = Amounts.ToRaw(options.Amount ?? string.Empty, decimals);
            }
            catch (ArgumentException e)
            {
                throw InvoiceRefusal("CreateInvoiceAsync: " + e.Message);
            }
            if (!RawAmountPattern.IsMatch(askedRaw))
            {
                throw InvoiceRefusal("CreateInvoiceAsync: the amount must be at least one smallest unit and fit 30 digits.");
            }
            var minimumProblem = Invoices.LedgerInvoiceMinimumProblem(cfg.LedgerCode, cfg.Label, tokenKey, symbol, decimals, askedRaw);
            if (minimumProblem != null) throw InvoiceRefusal(minimumProblem);
            var keyMethod = string.IsNullOrEmpty(options.KeyMethod) ? "standard" : options.KeyMethod;

            var plan = new InvoicePlan
            {
                Contract = contract,
                Cfg = cfg,
                TokenKey = tokenKey,
                Decimals = decimals,
                AskedRaw = askedRaw,
                Expires = expires,
                Mode = options.OnAmountTaken,
                Options = options,
            };

            // A tenancy member's invoice carries the tenancy's fees. Read just before signing: without a token now
            // (before a wallet is claimed); with a token only after the retry scan missed, so a first call's invoice
            // is found whatever the tenancy's rule says now (nothing is signed on the lookup-only path).
            if (!hasToken)
            {
                plan.Tenancy = await MemberTenancyAsync(cfg, tokenKey, InvoiceNowMs() + Transactions.LedgerTxTtlMs, ct).ConfigureAwait(false);
            }

            var claimedIds = new List<string>();
            try
            {
                return await RunInvoiceAsync(plan, explicitWallet, keyMethod, lookupOnly, claimedIds, ct).ConfigureAwait(false);
            }
            catch (VarnirException e)
            {
                // This call claimed a wallet: say which, so the caller can look at it (and pass it as WalletId).
                // The same call again would claim another.
                if (claimedIds.Count > 0)
                {
                    e.WalletId ??= claimedIds[claimedIds.Count - 1];
                    e.RetryableOverride = false;
                }
                // The retry token makes the same call safe to repeat: it finds the first call's invoice, and never
                // claims again.
                if (hasToken) e.RepeatSafe(true);
                throw;
            }
            catch (OperationCanceledException cancelled) when (claimedIds.Count > 0)
            {
                throw CancelledAfterClaim(claimedIds[claimedIds.Count - 1], cancelled);
            }
        }

        private async Task<VarnirInvoice> RunInvoiceAsync(
            InvoicePlan plan, InvoiceCandidate? explicitWallet, string keyMethod, bool lookupOnly,
            List<string> claimedIds, CancellationToken ct)
        {
            var options = plan.Options;
            var cfg = plan.Cfg;
            var hasToken = plan.HasToken;

            async Task<InvoiceCandidate> ClaimAsync()
            {
                var wallet = await CreateWalletAsync(cfg.Alias, keyMethod, ct).ConfigureAwait(false);
                claimedIds.Add(wallet.Id);
                return CandidateOf(wallet, true);
            }

            // Wallets to try, in order: the named one, or the account's own on this chain, or (none usable) one
            // claimed. Reading the wallet is what lets the amount be clash-free before anything is signed; the
            // ledger re-checks it all.
            var claimed = false;
            List<InvoiceCandidate> queue;
            if (explicitWallet != null)
            {
                queue = new List<InvoiceCandidate> { explicitWallet };
            }
            else if (options.NewWallet)
            {
                queue = new List<InvoiceCandidate> { await ClaimAsync().ConfigureAwait(false) };
                claimed = true;
            }
            else
            {
                // Listed only: each wallet's ledger state is read when it is tried.
                queue = new List<InvoiceCandidate>();
                foreach (var wallet in await ListWalletsAsync(ct).ConfigureAwait(false))
                {
                    if (wallet.Chain == cfg.Alias && wallet.KeyMethod == keyMethod) queue.Add(CandidateOf(wallet, false));
                }
                if (queue.Count == 0 && hasToken) throw NoUsableWallet(null);
            }

            if (hasToken)
            {
                // A retry (FixedExpireAt is the retry token): before anything is signed, look for this call's own
                // earlier create on EVERY candidate wallet, lazily, stopping at the first hit.
                string? reused = null;
                foreach (var cand in queue)
                {
                    await ViewAsync(cand, plan, ct).ConfigureAwait(false);
                    // Unreadable OR absent: with a quorum of 1 "the nodes agree it is absent" can be one node that
                    // is resyncing, and our first call's invoice may sit on this wallet. Never sign past it.
                    if (cand.State is null)
                    {
                        throw new VarnirException(
                            VarnirErrorCode.OutcomeUnknown,
                            $"A retry could not read wallet {cand.Id} ({(cand.Unreadable ? cand.Why : "a node says it does not exist")}) "
                            + "to see whether the first call's invoice exists. Nothing was signed; try again.");
                    }
                    // A wallet the ledger does not bind to this identity holds none of ours.
                    if (cand.Problem.Length > 0) continue;
                    var (hit, clash) = await PriorInvoiceAsync(cand.State.Value, cand.Id, plan, true, ct).ConfigureAwait(false);
                    if (clash != null && reused is null) reused = clash;
                    if (hit != null) return await FinishInvoiceAsync(hit.Id, hit.Umid, cand, plan, hit.Amount, hit.Amount != plan.AskedRaw, ct).ConfigureAwait(false);
                }
                if (reused != null)
                {
                    // Nothing acceptable on ANY wallet, and an invoice of this identity with this token's expiry
                    // at an amount that cannot be this request's: the token is another request's. Pre-sign only,
                    // so nothing was signed.
                    throw InvoiceRefusal(
                        $"This FixedExpireAt is already used by another invoice request ({reused}, not {plan.AskedRaw}). "
                        + "A retry token must be unique per logical request: use a new one (add random milliseconds, "
                        + "never a bare timestamp). Nothing was signed.");
                }
            }

            if (lookupOnly)
            {
                var safeAt = options.FixedExpireAt!.Value + LateCommitWindowMs + ClockSkewMarginMs;
                if (InvoiceNowMs() >= safeAt)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NotFound,
                        "No OPEN invoice exists under this retry token. The invoice may never have been created, or it "
                        + "may have been created and since paid, cancelled or expired, which the open-invoice index "
                        + "cannot show. Check ListInvoices (and your payments) before creating another with a new "
                        + "FixedExpireAt. Nothing was signed.");
                }
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "No open invoice was found under this retry token yet, but it passed less than 25 minutes ago and a "
                    + "node that timed out may still commit it, so the create may or may not exist. Nothing was signed. "
                    + "Look again with the same FixedExpireAt after "
                    + $"{safeAt.ToString(CultureInfo.InvariantCulture)} (ms since the epoch), then check ListInvoices before creating another.");
            }

            if (hasToken)
            {
                plan.Tenancy = await MemberTenancyAsync(cfg, plan.TokenKey, options.FixedExpireAt!.Value, ct).ConfigureAwait(false);
            }

            VarnirException? last = null;
            var anyUnreadable = false;
            var unreadableWhy = string.Empty;
            while (true)
            {
                foreach (var cand in queue)
                {
                    await ViewAsync(cand, plan, ct).ConfigureAwait(false);
                    if (cand.Unreadable)
                    {
                        anyUnreadable = true;
                        if (unreadableWhy.Length == 0) unreadableWhy = $"wallet {cand.Id}: {cand.Why}";
                    }
                    if (cand.State is null || cand.Problem.Length > 0)
                    {
                        last = new VarnirException(
                            VarnirErrorCode.ContractRejected,
                            $"wallet {cand.Id} is not used: {cand.Problem}. If you just claimed it, retry with WalletId: {cand.Id}");
                        continue;
                    }
                    var problem = InvoiceWalletProblem(cand.State.Value, plan.Tenancy?.Id);
                    if (problem != null)
                    {
                        last = new VarnirException(
                            VarnirErrorCode.ContractRejected, $"wallet {cand.Id} cannot take an invoice: {problem}");
                        continue;
                    }
                    var (created, skip) = await CreateInvoiceOnAsync(plan, cand, ct).ConfigureAwait(false);
                    if (skip != null)
                    {
                        last = skip;
                        continue;
                    }
                    return created!;
                }
                if (explicitWallet != null || claimed)
                {
                    throw last ?? new VarnirException(VarnirErrorCode.ContractRejected, "no wallet could take the invoice.");
                }
                if (anyUnreadable)
                {
                    // A transient read outage is not "unusable": claiming now would burn the plan's wallet
                    // allowance. Claim only when every candidate was read and found unusable.
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        $"A wallet of this account could not be read from the ledger nodes ({unreadableWhy}), so no wallet "
                        + "was claimed. " + SignedNote(plan) + " Try again.");
                }
                // A retry never claims: the first call may have claimed a wallet the (asynchronous) wallet list
                // does not show yet.
                if (hasToken) throw NoUsableWallet(plan);
                // Every wallet of the account on this chain is full or unusable: one fresh address, then it is a
                // wallet like the others.
                queue = new List<InvoiceCandidate> { await ClaimAsync().ConfigureAwait(false) };
                claimed = true;
            }
        }

        /// <summary>
        /// Signs and sends the create for one wallet, following the ledger's next-free-amount answers. A non-null
        /// skip is a refusal another wallet of the account could avoid (full, tenancy-fee wallet).
        /// </summary>
        private async Task<(VarnirInvoice? Created, VarnirException? Skip)> CreateInvoiceOnAsync(
            InvoicePlan plan, InvoiceCandidate cand, CancellationToken ct)
        {
            var options = plan.Options;
            var cfg = plan.Cfg;
            var hasToken = plan.HasToken;
            var state = cand.State;
            var amountRaw = plan.AskedRaw;
            var adjusted = false;

            VarnirException Unknown(string message, Exception? cause)
            {
                var advice = hasToken
                    ? "Call CreateInvoiceAsync again with the same arguments and the same FixedExpireAt to find it. "
                    : "This call had no FixedExpireAt, so it cannot be retried by lookup: check ListInvoicesAsync() and "
                      + "this wallet's open invoices for one at this amount before creating another. (A call that may "
                      + "need a retry should pass FixedExpireAt from the start.) ";
                return new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "An invoice create may have committed. Nothing was signed again. Do not create it again. " + advice + message,
                    innerException: cause);
            }

            // Our own earlier create on this wallet, from a FRESH read (null if absent); OutcomeUnknown when it
            // cannot be read. After a submit: a mismatching entry is simply not ours, and nothing is claimed about
            // what was signed (the caller reports OutcomeUnknown on a miss).
            async Task<InvoiceHit?> LookupFreshAsync(Exception cause)
            {
                var read = await InvoiceReadOneAsync(cand.Id, ct).ConfigureAwait(false);
                if (read.Doc is null) throw Unknown("The wallet could not be read to check.", cause);
                return (await PriorInvoiceAsync(read.Doc.Value, cand.Id, plan, false, ct).ConfigureAwait(false)).Hit;
            }

            for (var attempt = 0; attempt < InvoiceCreateAttempts; attempt++)
            {
                if (state is not null)
                {
                    var free = Invoices.NextFreeAmount(state, cfg.LedgerCode, plan.TokenKey, amountRaw, InvoiceNowMs());
                    if (free != null)
                    {
                        if (free.Length > MaxAmountDigits) throw NextAmountTooLong(plan);
                        if (plan.Mode != AmountTakenMode.NextFree) throw AmountTakenError(amountRaw, free);
                        if (!WithinAdjustment(free, plan.AskedRaw))
                        {
                            throw new VarnirException(
                                VarnirErrorCode.ContractRejected,
                                "Invoices - INVOICE_AMOUNT_TAKEN: the amounts from " + amountRaw
                                + " up are all taken on this wallet (more than 50 units above the asked amount, or past 30 digits). "
                                + "Nothing was adjusted.");
                        }
                        amountRaw = free;
                        adjusted = true;
                    }
                }

                var tenancy = plan.Tenancy;
                var tx = Invoices.CreateTx(
                    plan.Contract, Identity, cand.Id, cfg.LedgerCode, plan.TokenKey, amountRaw, plan.Expires,
                    Config.Namespace, options.FixedExpireAt,
                    tenancy is null ? null : new InvoiceTenantTag(tenancy.Id, tenancy.Version, tenancy.ShardId, tenancy.Fees));
                if (tenancy != null)
                {
                    // The master is read with it, so a shard copy that has lapsed never holds the invoice back.
                    var reads = new JsonObject();
                    reads.Set("tenant", tenancy.Id);
                    tx.Set("$r", reads);
                }
                var (txBytes, body) = SignEntry(tx, Identity, false);
                plan.SignedAny = true;

                string umid;
                try
                {
                    umid = UmidOf(await SendEntryAsync(body, tenancy?.Id, ct).ConfigureAwait(false));
                }
                catch (LedgerRejectionException rejection)
                {
                    var message = rejection.Message;
                    if (rejection.AfterTransportFailure)
                    {
                        // ANY refusal after a node failed to answer: that node may have committed this create, and
                        // the refusal may be caused by it.
                        if (hasToken)
                        {
                            var found = await LookupFreshAsync(rejection).ConfigureAwait(false);
                            if (found != null)
                            {
                                return (await FinishInvoiceAsync(found.Id, found.Umid, cand, plan, found.Amount, found.Amount != plan.AskedRaw, ct).ConfigureAwait(false), null);
                            }
                            // These exact bytes are on the ledger: their umid names the invoice (open, or settled since).
                            if (message.Contains("Transaction Exists"))
                            {
                                return (await InvoiceOfEntryAsync(plan, cand, txBytes, body, rejection, Unknown, ct).ConfigureAwait(false), null);
                            }
                        }
                        throw Unknown("The ledger said: " + message, rejection);
                    }

                    if (message.Contains("Transaction Exists"))
                    {
                        // A clean "already on the ledger": these exact bytes (a rebuilt identical create) were
                        // committed before, by the first call of this token. Never a plain refusal: with the token,
                        // find that invoice; without it, nothing can be matched.
                        if (!hasToken) throw Unknown("The ledger said: " + message, rejection);
                        var found = await LookupFreshAsync(rejection).ConfigureAwait(false);
                        if (found != null)
                        {
                            return (await FinishInvoiceAsync(found.Id, found.Umid, cand, plan, found.Amount, found.Amount != plan.AskedRaw, ct).ConfigureAwait(false), null);
                        }
                        return (await InvoiceOfEntryAsync(plan, cand, txBytes, body, rejection, Unknown, ct).ConfigureAwait(false), null);
                    }

                    // The refusal KIND is read from the message (anchored); the number in it is never trusted: a
                    // single node named it.
                    var taken = Invoices.IsAmountTakenRefusal(message);
                    if (taken && hasToken)
                    {
                        // A clean clash on a retry may be our own lost commit: check, with a fresh read, before
                        // following it.
                        var found = await LookupFreshAsync(rejection).ConfigureAwait(false);
                        if (found != null)
                        {
                            return (await FinishInvoiceAsync(found.Id, found.Umid, cand, plan, found.Amount, found.Amount != plan.AskedRaw, ct).ConfigureAwait(false), null);
                        }
                    }
                    if (taken)
                    {
                        // The next free amount is computed here, from an agreed read of the wallet.
                        var local = await LocalNextFreeAsync(cand.Id, plan, amountRaw, rejection, ct).ConfigureAwait(false);
                        if (plan.Mode != AmountTakenMode.NextFree) throw AmountTakenError(amountRaw, local);
                        amountRaw = local;
                        adjusted = true;
                        state = null;
                        continue;
                    }
                    if (message.Contains("INVOICE_WALLET_FULL")
                        || message.Contains("carries its tenancy's deposit fee")
                        || InvoiceWalletRefusal.IsMatch(message))
                    {
                        return (null, rejection);
                    }
                    if (message.Contains("this tenancy approves each invoice") || message.Contains("needs a live tenancy key's signature"))
                    {
                        throw new VarnirException(
                            VarnirErrorCode.ContractRejected,
                            "This identity belongs to a tenancy that does not allow member-signed invoices, so the ledger "
                            + "refused the invoice: ask the tenancy to allow member-signed invoices. The ledger said: " + message,
                            innerException: rejection);
                    }
                    if (message.Contains("belongs to a tenancy"))
                    {
                        // The ledger read a membership this client did not: nothing about the tenancy's rule.
                        throw new VarnirException(
                            VarnirErrorCode.ContractRejected,
                            "The ledger counts this identity as a tenancy member, so it refused the invoice: try again. "
                            + "The ledger said: " + message,
                            innerException: rejection);
                    }
                    if (message.Contains("own owner key"))
                    {
                        throw new VarnirException(VarnirErrorCode.NotOwner, message, innerException: rejection);
                    }
                    throw;
                }
                catch (VarnirException noAnswer) when (noAnswer.Code == VarnirErrorCode.NodeUnreachable && !hasToken)
                {
                    // Every node failed on the submit: the create may or may not have landed. Without a retry token
                    // there is no lookup, so calling again (in NextFree mode: at the next amount) can make a second
                    // invoice. Not a blind-retry NODE_UNREACHABLE.
                    throw Unknown("No node answered the submit, so it may or may not have landed. " + noAnswer.Message, noAnswer);
                }
                return (await FinishInvoiceAsync(Invoices.IdOf(umid), umid, cand, plan, amountRaw, adjusted, ct).ConfigureAwait(false), null);
            }
            throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                $"the amount was still taken after {InvoiceCreateAttempts} tries: another invoice keeps filling the free amounts on this wallet.");
        }

        private static VarnirException AmountTakenError(string amountRaw, string free) =>
            new VarnirException(
                VarnirErrorCode.ContractRejected,
                $"Invoices - INVOICE_AMOUNT_TAKEN {free}: an open invoice on this wallet already asks for {amountRaw}, and "
                + $"nothing was adjusted. Use {free} (the next free amount), another wallet, or OnAmountTaken = AmountTakenMode.NextFree")
            {
                // Set here, where the SDK computed it from an agreed read: never parsed from node text.
                NextFreeAmount = free,
            };

        /// <summary>
        /// Signs the transaction as this identity (the client's own signing helper) and submits it. A commit
        /// without a umid is OutcomeUnknown, not a rejection.
        /// </summary>
        private async Task<string> SubmitInvoiceTxAsync(JsonObject tx, CancellationToken ct) =>
            UmidOf(await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false));

        /// <summary>The committed answer's umid; a commit without one is OutcomeUnknown, not a rejection.</summary>
        private static string UmidOf(JsonElement response)
        {
            var umid = Json.Str(response, "$umid");
            if (umid is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "The ledger accepted the invoice transaction but returned no transaction id to track it by. It may "
                    + "exist: look at the wallet's open invoices before trying again.");
            }
            return umid;
        }

        /// <summary>
        /// The invoice a "Transaction Exists" create made: the entry's umid (either build rule), its invoice stream
        /// read with the agreed read. Ours and open: returned (and registered). Ours and paid, cancelled or expired:
        /// AlreadySettled with its id (a new invoice needs a new FixedExpireAt). Anything else (absent, unreadable,
        /// not ours): OutcomeUnknown.
        /// </summary>
        private async Task<VarnirInvoice> InvoiceOfEntryAsync(
            InvoicePlan plan, InvoiceCandidate cand, string txBytes, string body, LedgerRejectionException error,
            Func<string, Exception?, VarnirException> unknown, CancellationToken ct)
        {
            var umids = Invoices.EntryUmidCandidates(txBytes, body);
            var ids = umids.Select(Invoices.IdOf).ToArray();
            var reads = await ReadAgreedCoreAsync(ids, InvoiceQuorum(), false, ct).ConfigureAwait(false);
            for (var i = 0; i < ids.Length; i++)
            {
                if (reads[ids[i]].Doc is not { } doc) continue;
                if (Text(doc, "kind") != "varnir.invoice" || Text(doc, "creator") != Identity || Text(doc, "wallet") != cand.Id) continue;
                var state = Text(doc, "state");
                var amount = Text(doc, "amount");
                if (state == "open" && amount != null && InvoiceAmountPattern.IsMatch(amount))
                {
                    return await FinishInvoiceAsync(ids[i], umids[i], cand, plan, amount, amount != plan.AskedRaw, ct).ConfigureAwait(false);
                }
                if (state == "paid" || state == "cancelled" || state == "expired")
                {
                    throw new VarnirException(
                        VarnirErrorCode.AlreadySettled,
                        $"This FixedExpireAt already made invoice {ids[i]}, which is {state} now. The ledger refused the "
                        + "identical create again (Transaction Exists), so nothing new was committed. A new invoice for a "
                        + "new order needs a new FixedExpireAt.",
                        innerException: error)
                    {
                        InvoiceId = ids[i],
                    };
                }
            }
            throw unknown("The ledger said the create exists (" + error.Message + "), but its invoice could not be read as this call's.", error);
        }

        private static readonly Regex InvoiceAmountPattern = new Regex(@"\A[0-9]{1,40}\z", RegexOptions.Compiled);

        /// <summary>
        /// The next free amount above <paramref name="current"/> on the wallet, computed HERE from a fresh agreed
        /// read of it with the SDK's own rule (never the number a node wrote in its refusal). Accepted only if
        /// strictly above <paramref name="current"/> and at most 50 above the asked amount (the contract's
        /// open-entry bound); a result of more than 30 digits is refused locally. Anything else raises the clash
        /// WITHOUT a next amount.
        /// </summary>
        private async Task<string> LocalNextFreeAsync(
            string walletId, InvoicePlan plan, string current, Exception cause, CancellationToken ct)
        {
            var read = await InvoiceReadOneAsync(walletId, ct).ConfigureAwait(false);
            string? free = read.Doc is null
                ? null
                : Invoices.NextFreeAmount(read.Doc, plan.Cfg.LedgerCode, plan.TokenKey, current, InvoiceNowMs());
            if (free != null && free.Length > MaxAmountDigits) throw NextAmountTooLong(plan);
            if (free is null
                || !BigInteger.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out var cur)
                || !BigInteger.TryParse(free, NumberStyles.None, CultureInfo.InvariantCulture, out var next)
                || next <= cur
                || !WithinAdjustment(free, plan.AskedRaw))
            {
                throw new VarnirException(
                    VarnirErrorCode.ContractRejected,
                    "This amount is taken on the wallet, but the next free amount could not be worked out from an agreed "
                    + "read of it (the ledger node's own figure is not followed). Nothing was adjusted; use another "
                    + "amount or wallet.",
                    innerException: cause);
            }
            return free;
        }

        /// <summary>The amount is at most 50 above the asked one and still a valid raw amount (at most 30 digits).</summary>
        private static bool WithinAdjustment(string amount, string asked) =>
            RawAmountPattern.IsMatch(amount)
            && BigInteger.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && BigInteger.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
            && n - a <= MaxAmountAdjustment;

        /// <summary>
        /// The hit and the conflict. The hit is an invoice THIS identity made on this wallet for this network and
        /// token with exactly this expires and an acceptable amount, or null. The conflict describes the first
        /// matching entry whose amount cannot be this request's (or null), for the caller to report as token reuse
        /// only when nothing acceptable was found anywhere.
        /// </summary>
        /// <remarks>
        /// ONE rule, no amount in it: every open entry of the wallet for this network and token whose index expires
        /// equals the token-derived expiry is read, and matches on kind <c>varnir.invoice</c>, state <c>open</c>,
        /// creator, wallet, network, token and expiry. (The amount may have been adjusted by the first call, and its
        /// neighbours freed or taken since.) An entry that cannot be read is an unknown outcome, never "not ours".
        /// Only a RETRY may call this: matching across unrelated calls would hand one caller another's invoice.
        /// </remarks>
        private async Task<(InvoiceHit? Hit, string? Conflict)> PriorInvoiceAsync(
            JsonElement state, string walletId, InvoicePlan plan, bool preSign, CancellationToken ct)
        {
            var prefix = Invoices.IndexKey(plan.Cfg.LedgerCode, plan.TokenKey, string.Empty);
            string? conflict = null;
            foreach (var entry in Invoices.OpenInvoicesOf(state, InvoiceNowMs()))
            {
                if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal) || entry.Expires != plan.Expires) continue;
                var read = await InvoiceReadOneAsync(entry.InvoiceId, ct).ConfigureAwait(false);
                if (read.Doc is null)
                {
                    var why = read.Why.Length == 0 ? "not found" : read.Why;
                    throw new VarnirException(
                        VarnirErrorCode.OutcomeUnknown,
                        $"Invoice {entry.InvoiceId} on the wallet could not be read ({why}), so whether it is this call's own "
                        + "earlier invoice is unknown." + (preSign ? " Nothing was signed." : " Do not create it again."));
                }
                var doc = read.Doc.Value;
                var amount = Text(doc, "amount");
                if (Text(doc, "kind") == "varnir.invoice"
                    && Text(doc, "state") == "open"
                    && Text(doc, "creator") == Identity
                    && Text(doc, "wallet") == walletId
                    && Text(doc, "network") == plan.Cfg.LedgerCode
                    && Text(doc, "token") == Invoices.Token(plan.TokenKey)
                    && doc.TryGetProperty("expires", out var docExpires)
                    && Invoices.TryInt(docExpires, out var exp)
                    && exp == plan.Expires
                    && amount != null)
                {
                    // An adjustment only ever goes UP (next free) and never happens in refuse mode: a lower or
                    // different amount is another request that reused the token.
                    if (!BigInteger.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out var got)
                        || !BigInteger.TryParse(plan.AskedRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var asked))
                    {
                        continue;
                    }
                    if (got != asked && !(plan.Mode == AmountTakenMode.NextFree && got > asked))
                    {
                        if (conflict is null) conflict = $"invoice {entry.InvoiceId}, amount {amount}";
                        continue;
                    }
                    return (new InvoiceHit { Id = entry.InvoiceId, Umid = Text(doc, "umid"), Amount = amount }, conflict);
                }
            }
            return (null, conflict);
        }

        /// <summary>The result for a committed invoice, with the display copy registered.</summary>
        private async Task<VarnirInvoice> FinishInvoiceAsync(
            string id, string? umid, InvoiceCandidate cand, InvoicePlan plan, string amountRaw, bool adjusted,
            CancellationToken ct)
        {
            var options = plan.Options;
            var human = Amounts.FromRaw(amountRaw, plan.Decimals);
            var baseUrl = Config.ApiBaseUrl.TrimEnd('/');
            var path = "/pay/" + id;
            var registered = true;
            string? registrationError = null;
            try
            {
                var shown = await RegisterInvoiceAsync(
                    id, options.Name, options.Description, options.Reference, options.CallbackUrl, ct).ConfigureAwait(false);
                if (shown.Path.Length > 0) path = shown.Path;
            }
            catch (Exception e) when (e is VarnirException || e is OperationCanceledException || e is HttpRequestException)
            {
                // The invoice exists and is payable. Failing here would hide its id and invite a second create, so
                // it is returned unregistered.
                registered = false;
                registrationError = e.Message;
            }
            return new VarnirInvoice(
                id, path, baseUrl + path, new[] { cand.Wallet },
                address: cand.Address, chain: plan.Cfg.Alias, token: plan.TokenKey, amount: human, rawAmount: amountRaw,
                amountAdjusted: adjusted, walletId: cand.Id, expiresAt: plan.Expires, umid: umid,
                registered: registered, registrationError: registrationError,
                tenant: plan.Tenancy is null ? null : new InvoiceTenancy(plan.Tenancy.Id, plan.Tenancy.ShardId, plan.Tenancy.Fees));
        }

        // -- register ---------------------------------------------------------------------------

        /// <summary>
        /// Saves the scanner's display copy of a ledger invoice this identity created.
        /// </summary>
        /// <remarks>
        /// <c>POST /api/invoices</c> with <c>ledgerInvoiceId</c>: the scanner reads the invoice from the ledger,
        /// proves it was made by <c>Varnir.Invoices</c> <c>create</c>, and keeps the name, description, reference and
        /// webhook URL (which the ledger does not hold) beside it. The amount, asset, wallet and expiry are the
        /// ledger's, never this request's. Retried while the scanner has not yet seen a just-created invoice (and
        /// while a just-claimed wallet is not in its wallet table yet). Safe to call again after a refusal (a
        /// reference already in use, a bad callback URL).
        /// </remarks>
        public async Task<VarnirRegisteredInvoice> RegisterInvoiceAsync(
            string invoiceId, string name, string? description = null, string? reference = null,
            string? callbackUrl = null, CancellationToken ct = default)
        {
            var body = JsonBody(
                ("owner", Identity),
                ("ledgerInvoiceId", invoiceId),
                ("name", name),
                ("description", string.IsNullOrEmpty(description) ? null : description),
                ("reference", string.IsNullOrEmpty(reference) ? null : reference),
                ("callbackUrl", string.IsNullOrEmpty(callbackUrl) ? null : callbackUrl));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Signed per attempt: the signature covers a timestamp.
                    var response = await ApiSignedAsync(
                        HttpMethod.Post, "/api/invoices", "POST /api/invoices", body, ct).ConfigureAwait(false);
                    return new VarnirRegisteredInvoice(Json.Str(response, "id") ?? invoiceId, Json.Str(response, "url") ?? string.Empty);
                }
                catch (HttpRequestException e)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable, "POST /api/invoices failed: " + e.Message, innerException: e);
                }
                catch (VarnirException e) when (attempt < InvoiceRegisterRetries && RegisterLag.IsMatch(e.Message))
                {
                    await Task.Delay(InvoiceRegisterRetryDelay, ct).ConfigureAwait(false);
                }
            }
        }

        // -- cancel -----------------------------------------------------------------------------

        /// <summary>
        /// Cancels an open ledger invoice this identity created (<c>Varnir.Invoices</c> <c>cancel</c>).
        /// </summary>
        /// <remarks>
        /// Reads the invoice from the ledger for its wallet, builds and signs the cancel locally and sends it. The
        /// amount is free again at once. A refusal that follows a node that timed out re-reads the invoice:
        /// cancelled by us means done, paid or expired is <see cref="VarnirErrorCode.AlreadySettled"/>, anything else
        /// is <see cref="VarnirErrorCode.OutcomeUnknown"/>. The scanner's display copy follows from the ledger's
        /// <c>invoice-cancelled</c> event; nothing is sent to the scanner. <see cref="VarnirErrorCode.NotFound"/>
        /// (the nodes agree there is no such invoice), <see cref="VarnirErrorCode.NotOwner"/> (another identity made
        /// it) or <see cref="VarnirErrorCode.AlreadySettled"/> (it is paid, cancelled or expired already); a read
        /// that failed is a retryable <see cref="VarnirErrorCode.NodeUnreachable"/>, never "not found".
        /// </remarks>
        public async Task<VarnirInvoiceCancel> CancelInvoiceAsync(
            string invoiceId, long? fixedExpireAt = null, CancellationToken ct = default)
        {
            RequireInvoiceReads("CancelInvoiceAsync");
            var contract = InvoicesContractId();
            RequireInvoiceQuorum("CancelInvoiceAsync");
            if (invoiceId is null || !StreamIdPattern.IsMatch(invoiceId))
            {
                throw InvoiceRefusal("CancelInvoiceAsync: the invoice id is 64 hex characters.");
            }
            RequireKey("CancelInvoiceAsync");

            var read = await InvoiceReadOneAsync(invoiceId, ct).ConfigureAwait(false);
            if (read.Doc is null)
            {
                if (read.Absent)
                {
                    throw new VarnirException(VarnirErrorCode.NotFound, $"invoice {invoiceId} is not on the ledger ({read.Why}).");
                }
                // A failed read is never "not found": the invoice may be open and payable.
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"invoice {invoiceId} could not be read from the ledger nodes ({read.Why}). Nothing was signed. Try again.");
            }
            var doc = read.Doc.Value;
            if (Text(doc, "kind") != "varnir.invoice")
            {
                throw new VarnirException(VarnirErrorCode.NotFound, invoiceId + " is not an invoice.");
            }
            if (Text(doc, "creator") != Identity)
            {
                throw new VarnirException(VarnirErrorCode.NotOwner, "only the identity that created an invoice may cancel it.");
            }
            if (Text(doc, "state") != "open")
            {
                throw new VarnirException(VarnirErrorCode.AlreadySettled, $"this invoice is {Text(doc, "state")}, not open.");
            }
            var wallet = Text(doc, "wallet");
            if (wallet is null || !StreamIdPattern.IsMatch(wallet))
            {
                throw new VarnirException(VarnirErrorCode.NotFound, "the invoice names no wallet.");
            }

            var tx = Invoices.CancelTx(contract, Identity, invoiceId, wallet, Config.Namespace, fixedExpireAt);
            string umid;
            try
            {
                umid = await SubmitInvoiceTxAsync(tx, ct).ConfigureAwait(false);
            }
            catch (LedgerRejectionException rejection) when (rejection.AfterTransportFailure)
            {
                var again = await InvoiceReadOneAsync(invoiceId, ct).ConfigureAwait(false);
                if (again.Doc is { } fresh)
                {
                    var state = Text(fresh, "state");
                    if (state == "cancelled" && Text(fresh, "creator") == Identity)
                    {
                        return new VarnirInvoiceCancel(invoiceId, Text(fresh, "closedUmid"));
                    }
                    if (state == "paid" || state == "expired" || state == "cancelled")
                    {
                        throw new VarnirException(
                            VarnirErrorCode.AlreadySettled, $"this invoice is {state}, not open.", innerException: rejection);
                    }
                }
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "A cancel may have committed: a node did not answer and the next refused it. Read the invoice before "
                    + "trying again. The ledger said: " + rejection.Message,
                    innerException: rejection);
            }
            return new VarnirInvoiceCancel(invoiceId, umid);
        }

        /// <summary>
        /// Pays an open ledger invoice, hub or tenancy, from this identity's balance (<c>Varnir.CryptoTransfer</c>
        /// <c>payinvoice</c>): one transaction, no L1 transfer.
        /// </summary>
        /// <remarks>
        /// Everything signed is read from agreed ledger nodes first (no gateway fallback), and the payment is refused
        /// before signing when it cannot be made: <see cref="VarnirErrorCode.NotFound"/>,
        /// <see cref="VarnirErrorCode.AlreadySettled"/> (not open, expired, or the merchant's wallet no longer lists
        /// it), <see cref="VarnirErrorCode.Validation"/> (own invoice, a held payment already reserves it),
        /// <see cref="VarnirErrorCode.InsufficientBalance"/> (below the amount, plus the payer's own tenancy fee when
        /// tagged; a payment is never split between the balance and L1).
        /// <para>
        /// A tenancy invoice names its creator's shard (<c>$o.invoiceTenant</c>, worked out as the ledger proves it), and
        /// is refused with the retryable <see cref="VarnirErrorCode.NodeUnreachable"/> when that shard cannot be worked out
        /// now or the tenancy cannot price the payment (its fee config copy unusable, or no <c>invoice.service</c>
        /// credit price): the ledger would refuse it too.
        /// </para>
        /// <para>
        /// A tenancy MEMBER always pays tagged (decisions 2026-11-29 Q1, Q2): automatically for a member of the invoice's
        /// own tenancy, otherwise only with <paramref name="tenantId"/> naming its tenancy
        /// (<see cref="VarnirErrorCode.Validation"/> without it). A tenancy that signs every transfer itself (signing
        /// live) is <see cref="VarnirErrorCode.TenantNeedsGateway"/> (Q5); a revoked membership of a named tenancy is
        /// <see cref="VarnirErrorCode.TenantNotMember"/> (no membership lease). A payment that
        /// names a tenancy and would need a co-signer's or the treasury's approval, or a tagged one from a key with a spending
        /// policy, is <see cref="VarnirErrorCode.Validation"/> (Q4), except (M-B) a member's TAGGED payment once tag-free
        /// tenancy fees are on (<see cref="ReadTagFreeFeesOnAsync"/>, read fresh just before signing; any failure reads OFF):
        /// the ledger then enforces the policy, and one that needs approval is raised as a proposal with the payer's tenancy
        /// fee held in escrow (<see cref="TransferProposal.TenantFee"/>; <c>ConfirmTransferAsync</c> confirms it). An
        /// untagged payment of a tenancy invoice that needs approval is refused either way.
        /// <see cref="PayInvoiceMemberMode.Refuse"/> is for a surface
        /// that cannot name a tenancy or show a member's fee: a member is refused before signing.
        /// </para>
        /// A lost reply re-reads the invoice: paid by this identity is <see cref="VarnirErrorCode.AlreadySettled"/>, anything else
        /// <see cref="VarnirErrorCode.OutcomeUnknown"/>. The ledger switch <c>payInvoice.enabled</c> is off for now, so the
        /// ledger refuses. A first payment to this merchant is held 24 hours (<see cref="VarnirInvoicePayment.Hold"/>;
        /// <c>CancelHeldTransferAsync</c> returns it); over a co-sign or treasury threshold on an untagged hub payment nothing
        /// moves and <see cref="VarnirInvoicePayment.Proposal"/> is set. <c>SendAsync</c> never routes here. Not yet proven live.
        /// </remarks>
        public async Task<VarnirInvoicePayment> PayInvoiceAsync(
            string invoiceId, long? fixedExpireAt = null, string? tenantId = null,
            PayInvoiceMemberMode asMember = PayInvoiceMemberMode.Allow, CancellationToken ct = default)
        {
            RequireInvoiceReads("PayInvoiceAsync");
            RequireInvoiceQuorum("PayInvoiceAsync");
            if (invoiceId is null || !StreamIdPattern.IsMatch(invoiceId))
            {
                throw InvoiceRefusal("PayInvoiceAsync: the invoice id is 64 hex characters.");
            }
            if (tenantId != null && !StreamIdPattern.IsMatch(tenantId))
            {
                throw InvoiceRefusal("PayInvoiceAsync: tenantId is the tenancy master's 64-hex stream id.");
            }
            RequireKey("PayInvoiceAsync");
            var contract = Config.Contract("cryptoTransfer");

            var reads = await ReadAgreedCoreAsync(new[] { invoiceId, Identity }, InvoiceQuorum(), false, ct).ConfigureAwait(false);
            var read = reads[invoiceId];
            if (read.Doc is null)
            {
                if (read.Absent)
                {
                    throw new VarnirException(VarnirErrorCode.NotFound, $"invoice {invoiceId} is not on the ledger ({read.Why}).");
                }
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"invoice {invoiceId} could not be read from the ledger nodes ({read.Why}). Nothing was signed. Try again.");
            }
            var now = InvoiceNowMs();
            var invoice = read.Doc.Value;
            var refusal = Invoices.PayInvoiceDocProblem(invoiceId, Identity, invoice, now, out var fields, tenancy: true);
            if (refusal is { } r) throw r.ToException();
            var f = fields!;
            var payerDoc = reads[Identity].Doc;

            // The wallet's index must list this invoice, unreserved: otherwise the ledger refuses.
            var walletDoc = (await InvoiceReadOneAsync(f.Wallet, ct).ConfigureAwait(false)).Doc;
            var funds = Invoices.PayInvoiceFundsProblem(invoiceId, f, walletDoc, payerDoc);
            if (funds is { } fr) throw fr.ToException();
            var expireAt = fixedExpireAt ?? now + Transactions.LedgerTxTtlMs;

            // The payer's tenancy (Q1, Q2): a member always pays tagged. `at`: the latest the payment can reach the ledger.
            var at = Math.Max(now, expireAt);
            if (asMember == PayInvoiceMemberMode.Refuse)
            {
                var here = PayInvoiceTenancy.MemberHereProblem(payerDoc, at);
                if (here is { } hr) throw hr.ToException();
            }
            var who = PayInvoiceTenancy.PayerTenancy(invoice, Identity, payerDoc, at, tenantId);
            if (who.Lookup != null)
            {
                var recordRead = await InvoiceReadOneAsync(who.Lookup, ct).ConfigureAwait(false);
                if (recordRead.Doc is null && !recordRead.Absent)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        $"The tenancy {who.Lookup} this identity's membership record names could not be read from the ledger nodes ({(recordRead.Why.Length == 0 ? "no answer" : recordRead.Why)}). Nothing was signed. Try again.");
                }
                who = PayInvoiceTenancy.PayerTenancy(invoice, Identity, payerDoc, at, tenantId, true, recordRead.Doc);
            }
            if (who.Error is { } we) throw we.ToException();

            JsonElement memberMaster = default;
            JsonElement? memberParent = null;
            string? memberTenant = null;
            if (who.TenantId != null)
            {
                var master = await TenancyMasterAsync(who.TenantId, ct).ConfigureAwait(false);
                var tm = payerDoc is { } pd && pd.TryGetProperty("tm", out var tmValue) && tmValue.ValueKind == JsonValueKind.Object ? tmValue : default;
                double revokedBefore = 0;
                if (master.TryGetProperty("revokedBefore", out var rb) && rb.ValueKind == JsonValueKind.Number && rb.TryGetDouble(out var rbd)
                    && rbd == Math.Floor(rbd) && Math.Abs(rbd) <= 9007199254740991d)
                {
                    revokedBefore = rbd;
                }
                var issuedAfter = tm.ValueKind == JsonValueKind.Object && tm.TryGetProperty("issued", out var issued)
                    && issued.ValueKind == JsonValueKind.Number && issued.TryGetDouble(out var issuedValue)
                    && issuedValue == Math.Floor(issuedValue) && Math.Abs(issuedValue) <= 9007199254740991d && issuedValue > revokedBefore;
                // A member of the invoice's own tenancy whose record that tenancy has revoked is no member: it pays untagged.
                // A named tenancy is checked in full when the payment is built (TenantNotMember).
                if (who.Named || issuedAfter)
                {
                    if (master.TryGetProperty("suspended", out var suspended) && IsTruthy(suspended))
                    {
                        throw new VarnirException(VarnirErrorCode.ContractRejected, PayInvoiceTenancy.SuspendedText(who.TenantId));
                    }
                    string mode;
                    try
                    {
                        mode = TenantTag.SigningMode(master);
                    }
                    catch (FormatException e)
                    {
                        throw new VarnirException(VarnirErrorCode.Validation, e.Message + ". Nothing was signed.");
                    }
                    if (mode != "membership")
                    {
                        throw new VarnirException(
                            VarnirErrorCode.TenantNeedsGateway,
                            $"This identity belongs to tenancy {who.TenantId}, which signs every transfer itself (signing live): a tagged invoice payment needs that tenancy's own signature, and its gateway cannot pay invoices, so this invoice cannot be paid from the balance. Pay its address on L1. Nothing was signed.");
                    }
                    memberTenant = who.TenantId;
                    memberMaster = master;
                    if (master.TryGetProperty("parentId", out var parentId) && parentId.ValueKind == JsonValueKind.String)
                    {
                        memberParent = await TenancyMasterAsync(parentId.GetString()!, ct).ConfigureAwait(false);
                    }
                }
            }

            // The invoice's tenancy: the creator's shard, and whether the ledger can price the payment now.
            string? invoiceTenant = null;
            string? invoiceFamily = null;
            var tenancyInvoice = f.Kind == "tenancy";
            if (tenancyInvoice)
            {
                var shard = await InvoiceShardAsync(f.TenantId!, f.Creator, ct).ConfigureAwait(false);
                var why = PayInvoiceTenancy.InvoiceUnpriceable(shard.State, f.TenantId!, at);
                if (why != null)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        $"The invoice's tenancy cannot price this payment now ({why}): the ledger would refuse it, and a ledger payment cannot wait. Retry after the tenancy's next sync, or pay the invoice's address on L1. Nothing was signed.");
                }
                invoiceTenant = shard.Id;
                // A tenancy's family root enters it: a sub-tenancy's copy names its parent.
                invoiceFamily = f.TenantId;
                if (shard.State.TryGetProperty("copy", out var copy) && copy.ValueKind == JsonValueKind.Object
                    && copy.TryGetProperty("parentId", out var copyParent) && copyParent.ValueKind == JsonValueKind.String
                    && StreamIdPattern.IsMatch(copyParent.GetString()!))
                {
                    invoiceFamily = copyParent.GetString();
                }
            }

            // Q4: a payment that names a tenancy is never raised for approval.
            if (memberTenant != null || tenancyInvoice)
            {
                PayKey? key;
                try
                {
                    var ownWire = OwnWireKey("PayInvoiceAsync");
                    var own = (await ListLedgerKeysAsync(ct).ConfigureAwait(false)).FirstOrDefault(k => Keys.SamePublicKey(k.PublicKey, ownWire));
                    key = own is null ? null : new PayKey(own.Stake, own.Hash, own.Policy);
                }
                catch (VarnirException e)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        "This key's authority on the identity could not be read, so whether the payment needs approval is unknown. Nothing was signed. Try again.",
                        innerException: e);
                }
                var give = new OrderAsset(f.Network, f.Token, f.Amount);
                var approval = PayInvoiceTenancy.ApprovalProblem(payerDoc, key, give, memberTenant != null, tenancyInvoice);
                // M-B: a member's tagged payment the switch-off rule refuses is checked again once the switch reads on
                // (fresh, just before signing; any failure reads off and keeps the refusal). The owner key's direct
                // payment is never refused here, so it never reads the switch.
                if (approval is not null && memberTenant != null && key is not null)
                {
                    bool on;
                    try
                    {
                        on = await ReadTagFreeFeesOnAsync(fresh: true, ct).ConfigureAwait(false);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        on = false;
                    }
                    if (on) approval = PayInvoiceTenancy.ApprovalProblem(payerDoc, key, give, true, tenancyInvoice, tagFreeOn: true);
                }
                if (approval is { } ar) throw ar.ToException();
            }

            JsonObject tx;
            var payerFee = "0";
            string? payerShard = null;
            var entryLabel = invoiceFamily;
            if (memberTenant != null)
            {
                var built = PayInvoiceTenancy.BuildMemberPayInvoice(
                    contract, Config.Namespace, Identity, invoiceId, f.Wallet, f.Creator, f.Network, f.Token, f.Amount, invoiceTenant,
                    memberTenant, memberMaster, memberParent, payerDoc ?? default, expireAt, now);
                tx = built.Tx;
                payerFee = built.Quote.Fee;
                payerShard = built.ShardId;
                // Routed by the payer's tenancy family: the tag writes its shard (the invoice's shard may be another family's).
                entryLabel = built.EntryLabel;
                var feesProblem = Invoices.PayInvoiceFundsProblem(invoiceId, f, walletDoc, payerDoc, payerFee);
                if (feesProblem is { } fe) throw fe.ToException();
            }
            else
            {
                tx = Invoices.PayInvoiceTx(
                    contract, Identity, invoiceId, f.Wallet, f.Creator, f.Network, f.Token, f.Amount, Config.Namespace, expireAt, invoiceTenant);
            }
            var serviceFee = tenancyInvoice ? PayInvoiceTenancy.ServiceFee(f.Fees, f.Amount) : "0";
            JsonElement response;
            try
            {
                response = await SubmitAsync(tx, Identity, false, ct, entryLabel is null ? null : EntryNode.TenantEntryLabel(entryLabel)).ConfigureAwait(false);
            }
            catch (LedgerRejectionException rejection) when (rejection.AfterTransportFailure)
            {
                var again = await InvoiceReadOneAsync(invoiceId, ct).ConfigureAwait(false);
                if (again.Doc is { } fresh && Text(fresh, "state") == "paid" && Text(fresh, "paidBy") == Identity)
                {
                    throw new VarnirException(
                        VarnirErrorCode.AlreadySettled, "this invoice was paid by this identity.", innerException: rejection);
                }
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "A payment may have committed: a node did not answer and the next refused it. Read the invoice before "
                    + "paying again. The ledger said: " + rejection.Message,
                    innerException: rejection);
            }
            var umid = Json.Str(response, "$umid");
            if (string.IsNullOrEmpty(umid))
            {
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown, "The ledger accepted the payment but returned no transaction id to track it by.");
            }
            var sent = await ReadSendResponseAsync(response, "l2", ct).ConfigureAwait(false);
            return new VarnirInvoicePayment(invoiceId, umid!, sent.Hold, sent.Proposal, serviceFee, payerFee, invoiceTenant, payerShard);
        }

        /// <summary>A tenancy master read with the agreed invoice read; nothing is signed when it fails.</summary>
        private async Task<JsonElement> TenancyMasterAsync(string tenantId, CancellationToken ct)
        {
            var read = await InvoiceReadOneAsync(tenantId, ct).ConfigureAwait(false);
            if (read.Doc is null)
            {
                if (read.Absent)
                {
                    throw new VarnirException(VarnirErrorCode.TenantReadFailed, $"The tenancy {tenantId} is not on the ledger nodes ({read.Why}). Nothing was signed.");
                }
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"The tenancy {tenantId} could not be read from the ledger nodes ({(read.Why.Length == 0 ? "no answer" : read.Why)}). Nothing was signed. Try again.");
            }
            var master = read.Doc.Value;
            if (Text(master, "kind") != "varnir.tenant" || Text(master, "tenantId") != tenantId)
            {
                throw new VarnirException(VarnirErrorCode.TenantReadFailed, $"{tenantId} is not a tenancy stream. Nothing was signed.");
            }
            return master;
        }

        /// <summary>
        /// The <c>$o.invoiceTenant</c> a confirm of a <c>payinvoice</c> proposal must name (Varnir.CryptoTransfer re-runs
        /// every invoice check at the confirm): the invoice creator's shard of its tenancy, worked out now from the agreed
        /// read, as <see cref="PayInvoiceAsync"/> works it out; null for a hub invoice, and for a malformed tenancy one.
        /// The proposal does not record it: a reshard since the raise moves it. Nothing is signed; a read that fails is the
        /// retryable <see cref="VarnirErrorCode.NodeUnreachable"/>.
        /// </summary>
        private async Task<string?> ConfirmInvoiceTenantAsync(string? invoiceId, CancellationToken ct)
        {
            if (invoiceId is null || !StreamIdPattern.IsMatch(invoiceId))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "confirmTransfer: the proposal records no valid invoice id.");
            }
            RequireInvoiceReads("ConfirmTransferAsync");
            RequireInvoiceQuorum("confirmTransfer");
            var read = await InvoiceReadOneAsync(invoiceId, ct).ConfigureAwait(false);
            if (read.Doc is not { } doc)
            {
                if (read.Absent)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NotFound, $"invoice {invoiceId} is not on the ledger ({read.Why}). Nothing was signed.");
                }
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"invoice {invoiceId} could not be read from the ledger nodes ({(read.Why.Length == 0 ? "no answer" : read.Why)}). Nothing was signed. Try again.");
            }
            if (PayInvoiceTenancy.InvoiceTenancyOf(doc) != "tenancy") return null;
            var creator = Text(doc, "creator");
            if (creator is null || !StreamIdPattern.IsMatch(creator))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "the invoice names no creator. Nothing was signed.");
            }
            return (await InvoiceShardAsync(Text(doc, "tenantId")!, creator, ct).ConfigureAwait(false)).Id;
        }

        /// <summary>
        /// The invoice creator's shard of <paramref name="tenantId"/> (<see cref="PayInvoiceTenancy.InvoiceCreatorShard"/> over agreed
        /// reads). A stream no agreeing nodes could read, or shard copies that do not settle on one shard (a reshard in
        /// flight), is the retryable <see cref="VarnirErrorCode.NodeUnreachable"/>.
        /// </summary>
        private async Task<(string Id, JsonElement State)> InvoiceShardAsync(string tenantId, string creator, CancellationToken ct)
        {
            string? unreadable = null;
            async Task<JsonElement?> ReadStream(string id)
            {
                var r = await InvoiceReadOneAsync(id, ct).ConfigureAwait(false);
                if (r.Doc is null && !r.Absent) unreadable = r.Why.Length == 0 ? "no answer" : r.Why;
                return r.Doc;
            }
            try
            {
                return await PayInvoiceTenancy.InvoiceCreatorShard(tenantId, creator, ReadStream).ConfigureAwait(false);
            }
            catch (Exception e) when (!(e is VarnirException) && !(e is OperationCanceledException))
            {
                var why = unreadable != null ? "a stream could not be read from the ledger nodes: " + unreadable : e.Message;
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"The invoice's tenancy shard for its creator could not be worked out ({why}), so the payment cannot name it. Nothing was signed. Retry later, or pay the invoice's address on L1.",
                    innerException: e);
            }
        }

        // -- helpers ----------------------------------------------------------------------------

        /// <summary>
        /// The invoice's own expiry (ms): <c>expiresAt</c>, or base + <c>expiresIn</c>, or base + the default;
        /// after now and at most 90 days ahead.
        /// </summary>
        private static long InvoiceExpiry(long now, long baseTime, long? expiresAt, TimeSpan? expiresIn, bool lookupOnly = false)
        {
            if (expiresAt.HasValue && expiresIn.HasValue) throw InvoiceRefusal("Give either ExpiresAt or ExpiresIn, not both.");
            long expires;
            if (expiresAt.HasValue) expires = expiresAt.Value;
            else if (expiresIn.HasValue) expires = baseTime + (long)expiresIn.Value.TotalMilliseconds;
            else expires = baseTime + Invoices.DefaultTtlMs;
            // A lookup-only call (a token already in the past) signs nothing, and the invoice it looks for may be
            // short-lived: its derived expiry is the one the first call used, whatever "now" is.
            if (expires <= now && !lookupOnly) throw InvoiceRefusal("The invoice's expiry must be a time (ms) after now.");
            if (expires > now + 90L * 24 * 60 * 60 * 1000)
            {
                throw InvoiceRefusal("An invoice may stay open at most 90 days on any ledger (30 by default).");
            }
            return expires;
        }

        /// <summary>
        /// The token key and decimals for a currency: native, an address or a symbol. A token's address and
        /// decimals are signed into the invoice, so they come from the token registry stream read through the AGREED
        /// invoice read (quorum rules, never a gateway), not from a gateway's copy.
        /// </summary>
        private async Task<(string TokenKey, int Decimals, string Symbol)> InvoiceAssetAsync(
            ChainConfig cfg, string? currency, CancellationToken ct)
        {
            var text = (currency ?? "native").Trim();
            if (text.Length == 0 || string.Equals(text, "native", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "#native", StringComparison.OrdinalIgnoreCase))
            {
                return (NativeTokenKey, cfg.NativeDecimals, cfg.NativeSymbol);
            }

            var isAddress = InvoiceTokenAddress.IsMatch(text);
            var wanted = NormaliseTokenAddress(text);
            if (isAddress && text.StartsWith("T", StringComparison.Ordinal))
            {
                // The registry keys a Tron token by its hex address without the 41 prefix, not base58.
                // Decoded only on a Tron chain: elsewhere a T... string would alias an EVM token's bytes.
                if (Networks.NetworkFamily(cfg.LedgerCode) != "tron") throw InvoiceRefusal($"a Tron address is not a token on {cfg.Alias}.");
                byte[] payload;
                try { payload = Bitcoin.Base58CheckDecode(text); }
                catch (VarnirException) { payload = Array.Empty<byte>(); }
                // The length check is defensive: 34 base58 characters always decode to 21 bytes.
                if (payload.Length != 21 || payload[0] != 0x41) throw InvoiceRefusal($"{currency} is not a valid Tron address.");
                wanted = string.Concat(payload.Skip(1).Select(b => b.ToString("x2")));
            }

            var read = await InvoiceReadOneAsync(Config.TokenRegistryStream, ct).ConfigureAwait(false);
            if (read.Doc is null)
            {
                // Unreadable (or absent): the token's address and decimals are unverified, so nothing is signed.
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"The token registry could not be read from the ledger nodes ({(read.Why.Length == 0 ? "no answer" : read.Why)}), "
                    + "so the token's address and decimals are unverified. Nothing was signed. Try again.");
            }
            var entries = new List<(string Address, string? Symbol, int? Decimals, bool Enabled)>();
            var wantKey = Networks.ToRegistryNetworkKey(cfg.LedgerCode);
            var registry = Json.Object(read.Doc.Value, "tokens");
            if (registry.ValueKind == JsonValueKind.Object)
            {
                foreach (var network in registry.EnumerateObject())
                {
                    if (network.Value.ValueKind != JsonValueKind.Object
                        || Networks.ToRegistryNetworkKey(network.Name) != wantKey) continue;
                    foreach (var token in network.Value.EnumerateObject())
                    {
                        if (token.Value.ValueKind != JsonValueKind.Object) continue;
                        var enabled = !(token.Value.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.False);
                        int? decimals = null;
                        if (token.Value.TryGetProperty("decimals", out var d) && d.ValueKind == JsonValueKind.Number
                            && d.TryGetInt32(out var n) && n >= 0 && n <= 36) decimals = n;
                        entries.Add((token.Name, Text(token.Value, "symbol"), decimals, enabled));
                    }
                }
            }

            (string Address, string? Symbol, int? Decimals, bool Enabled) chosen;
            if (isAddress)
            {
                var hit = entries.Where(e => string.Equals(NormaliseTokenAddress(e.Address), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hit.Count == 0)
                {
                    throw InvoiceRefusal(
                        $"{currency} is not in the token registry for {cfg.Alias}, so its decimals are unknown and an amount "
                        + "cannot be scaled safely. See ListTokensAsync().");
                }
                chosen = hit[0];
            }
            else
            {
                var named = entries.Where(e => string.Equals(e.Symbol, text, StringComparison.OrdinalIgnoreCase)).ToList();
                var live = named.Where(e => e.Enabled).ToList();
                if (live.Count != 1)
                {
                    var what = live.Count > 1 ? "ambiguous" : named.Count > 0 ? "disabled in the token registry" : "not a token";
                    throw InvoiceRefusal($"'{currency}' is {what} on {cfg.Alias}: give its address (ListTokensAsync() shows them).");
                }
                chosen = live[0];
            }
            if (!chosen.Enabled)
            {
                throw InvoiceRefusal($"{currency} is disabled in the token registry for {cfg.Alias}: no invoice can be made in it.");
            }
            if (chosen.Decimals is null)
            {
                throw InvoiceRefusal(
                    $"{currency} has no decimals in the token registry for {cfg.Alias}, so an amount cannot be scaled safely.");
            }
            return (chosen.Address, chosen.Decimals.Value, chosen.Symbol ?? chosen.Address);
        }

        /// <summary>
        /// A wallet named by id, read from the ledger: it must be this identity's. Only an ABSENCE the read nodes
        /// agree on is NotFound. A read that failed is never "not found": with the retry token it is OutcomeUnknown
        /// (a caller must not take it for "nothing was committed"), without it a retryable NodeUnreachable.
        /// </summary>
        private async Task<InvoiceCandidate> InvoiceWalletFromLedgerAsync(string walletId, bool hasToken, CancellationToken ct)
        {
            if (!StreamIdPattern.IsMatch(walletId)) throw InvoiceRefusal("WalletId is the wallet's 64-hex stream id.");
            var read = await InvoiceReadOneAsync(walletId, ct).ConfigureAwait(false);
            if (read.Doc is null)
            {
                if (read.Absent)
                {
                    throw new VarnirException(VarnirErrorCode.NotFound, $"wallet {walletId} is not on the ledger ({read.Why}).");
                }
                throw new VarnirException(
                    hasToken ? VarnirErrorCode.OutcomeUnknown : VarnirErrorCode.NodeUnreachable,
                    $"wallet {walletId} could not be read from the ledger nodes ({read.Why}): this says nothing about "
                    + "whether an earlier create committed. Nothing was signed. Try again.");
            }
            var doc = read.Doc.Value;
            if (Text(doc, "owner") != Identity)
            {
                throw new VarnirException(VarnirErrorCode.NotOwner, "an invoice is paid to a wallet its creator owns.");
            }
            var network = Text(doc, "network");
            var address = Text(doc, "address");
            if (network is null || string.IsNullOrEmpty(address)) throw InvoiceRefusal(walletId + " is not a wallet.");
            var alias = Networks.ChainFromLedgerCode(network);
            var symbol = alias is null ? string.Empty : Networks.ChainConfig(alias).NativeSymbol;
            var keyMethod = Text(doc, "keyMethod");
            return new InvoiceCandidate
            {
                Id = walletId,
                Address = address!,
                State = doc,
                Loaded = true,
                Chain = alias ?? string.Empty,
                Wallet = new VarnirWallet(
                    walletId, address!, alias ?? network, symbol, string.IsNullOrEmpty(keyMethod) ? "standard" : keyMethod!),
            };
        }

        /// <summary>
        /// The tenancy this identity's invoice belongs to, when it is a member (an unexpired <c>tm</c> record, as
        /// <c>Varnir.Invoices</c> memberRecordOf reads it), with the terms a member-signed invoice carries; null for a
        /// hub invoice. Only a tenancy in membership signing whose CURRENT invoice fee rule has
        /// <c>memberSigned: true</c> takes one: any other is Validation. Read with the agreed invoice read;
        /// nothing is signed when it fails. Port of the TypeScript <c>memberTenancy</c>.
        /// </summary>
        private async Task<MemberTenancy?> MemberTenancyAsync(ChainConfig cfg, string tokenKey, long expireAt, CancellationToken ct)
        {
            var own = await InvoiceReadOneAsync(Identity, ct).ConfigureAwait(false);
            if (own.Doc is null)
            {
                if (own.Absent) return null; // the ledger refuses a create by an identity it does not hold anyway
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"This identity's own stream could not be read from the ledger nodes ({(own.Why.Length == 0 ? "no answer" : own.Why)}), "
                    + "so whether it belongs to a tenancy is unknown. Nothing was signed. Try again.");
            }
            var ownDoc = own.Doc.Value;
            var now = InvoiceNowMs();
            // No membership lease (2026-11-30): any tm record is a membership; expires is not read.
            if (!ownDoc.TryGetProperty("tm", out var tm) || tm.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var tenantId = TenantTag.MembershipMasterOf(tm);
            if (tenantId is null)
            {
                throw InvoiceRefusal(
                    "This identity belongs to a tenancy (an older membership record that does not name it), so the tenancy "
                    + "whose fees its invoice carries can't be found: no invoice can be created for it. Nothing was signed.");
            }
            var read = await InvoiceReadOneAsync(tenantId, ct).ConfigureAwait(false);
            if (read.Doc is null)
            {
                if (read.Absent)
                {
                    throw new VarnirException(
                        VarnirErrorCode.TenantReadFailed,
                        $"The tenancy {tenantId} this identity belongs to is not on the ledger nodes ({read.Why}). Nothing was signed.");
                }
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"The tenancy {tenantId} could not be read from the ledger nodes ({(read.Why.Length == 0 ? "no answer" : read.Why)}). Nothing was signed. Try again.");
            }
            var master = read.Doc.Value;
            if (Text(master, "kind") != "varnir.tenant" || Text(master, "tenantId") != tenantId)
            {
                throw new VarnirException(VarnirErrorCode.TenantReadFailed, $"{tenantId} is not a tenancy stream. Nothing was signed.");
            }
            if (Text(master, "parentId") != null)
            {
                throw InvoiceRefusal(
                    "This identity belongs to a sub-tenancy, which has no invoice fees yet (v1): no invoice can be created for it. Nothing was signed.");
            }
            if (master.TryGetProperty("suspended", out var suspended) && IsTruthy(suspended))
            {
                throw new VarnirException(
                    VarnirErrorCode.ContractRejected, "This identity belongs to a suspended tenancy: its invoices are refused. Nothing was signed.");
            }
            string mode;
            try
            {
                mode = TenantTag.SigningMode(master);
            }
            catch (FormatException e)
            {
                throw InvoiceRefusal(e.Message);
            }
            if (mode != "membership")
            {
                throw InvoiceRefusal(
                    $"This identity belongs to tenancy {tenantId}, which signs every transaction itself (signing mode '{mode}', "
                    + "not membership), so this tenancy does not allow member-signed invoices. Nothing was signed.");
            }
            var fc = master.TryGetProperty("feeConfig", out var feeConfig) ? feeConfig : default;
            var memberSigned = fc.ValueKind == JsonValueKind.Object
                && fc.TryGetProperty("invoiceFee", out var invoiceFee) && invoiceFee.ValueKind == JsonValueKind.Object
                && invoiceFee.TryGetProperty("memberSigned", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (!memberSigned)
            {
                throw InvoiceRefusal(
                    $"This identity belongs to tenancy {tenantId}, and this tenancy does not allow member-signed invoices: "
                    + "ask the tenancy to allow them. Nothing was signed.");
            }
            // The ledger checks the lease at its own clock, at most at $expire.
            var member = TenantTag.MembershipProblem(master, Identity, ownDoc, Math.Max(now, expireAt));
            if (member != null) throw member;
            InvoiceFees fees;
            string shardId;
            long version;
            try
            {
                if (!fc.TryGetProperty("version", out var v) || !Invoices.TryInt(v, out version))
                {
                    throw new FormatException("this tenancy has set no invoice fee: its members cannot create invoices until it does");
                }
                fees = Invoices.InvoiceTermsFor(master, version, cfg.LedgerCode, tokenKey);
                shardId = TenantTag.ShardStreamId(tenantId, TenantTag.ShardIndexFor(Identity, fc));
            }
            catch (Exception e)
            {
                // Any malformed terms are a refusal before signing, whatever the parser threw (as the TypeScript SDK).
                throw InvoiceRefusal(e.Message + ". Nothing was signed.");
            }
            return new MemberTenancy { Id = tenantId, Version = version, ShardId = shardId, Fees = fees };
        }

        /// <summary>
        /// Why <c>Varnir.Invoices</c> would refuse this wallet state (the cheap checks, as its walletRefusal: a
        /// field counts when it is PRESENT, null included), else null. <paramref name="tenantId"/>: the creator's
        /// tenancy on a member-signed invoice, whose own deposit fee rule does not stop the wallet.
        /// </summary>
        private static string? InvoiceWalletProblem(JsonElement state, string? tenantId)
        {
            if (state.ValueKind != JsonValueKind.Object) return null;
            if (state.TryGetProperty("role", out var role) && !(role.ValueKind == JsonValueKind.String && role.GetString() == "deposit"))
            {
                return "it is not a deposit wallet";
            }
            if (Has(state, "type")) return "it is not a wallet";
            var network = (Text(state, "network") ?? string.Empty).ToLowerInvariant();
            if (Has(state, "utxoBook") || network == "btc" || network == "btc-testnet4" || network == "btc-signet" || network == "btc-regtest")
            {
                return "Bitcoin invoices are not paid on the ledger yet";
            }
            foreach (var field in new[] { "signed", "btc", "sender", "umidActual", "preSignedStream" })
            {
                if (Has(state, field)) return "it is a signing record";
            }
            if (Has(state, "replacedBy")) return "it was replaced: use its replacement";
            if (Has(state, "retired")) return "it is retired";
            if (Has(state, "mpcFrozen")) return "it is frozen";
            if (Has(state, "mpcPurged")) return "it is purged";
            if (Has(state, "mpcProtocol"))
            {
                var signed = state.TryGetProperty("diffConfirmed", out var diff)
                    && diff.ValueKind == JsonValueKind.Object
                    && diff.TryGetProperty("sig", out var sig)
                    && IsTruthy(sig);
                if (!Has(state, "mpcCanary") && !signed) return "the Advanced wallet has no canary signature or signed proof yet";
            }
            if (state.TryGetProperty("depositFeeRule", out var rule) && rule.ValueKind != JsonValueKind.Null)
            {
                if (!string.IsNullOrEmpty(tenantId) && rule.ValueKind == JsonValueKind.Object && Text(rule, "tenantId") == tenantId) return null;
                return "it carries a tenancy's deposit fee, so only that tenancy's gateway can invoice on it";
            }
            return null;
        }
    }
}
