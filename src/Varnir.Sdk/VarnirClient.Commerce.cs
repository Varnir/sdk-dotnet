using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk
{
    /// <summary>A freshly raised invoice.</summary>
    /// <remarks>
    /// From <see cref="VarnirClient.CreateInvoiceAsync(CreateInvoiceOptions, System.Threading.CancellationToken)"/>
    /// every property is set. From the scanner-only call
    /// (<see cref="VarnirClient.CreateScannerInvoiceAsync(IReadOnlyList{string}, string, string, string, string?, string?, string?, System.Threading.CancellationToken)"/>)
    /// only <see cref="Id"/>, <see cref="Path"/>, <see cref="Url"/> and (for new wallets)
    /// <see cref="Wallets"/> are, and <see cref="Registered"/> is true.
    /// </remarks>
    public sealed class VarnirInvoice
    {
        /// <summary>The invoice id.</summary>
        public string Id { get; }

        /// <summary>Its path on the scanner.</summary>
        public string Path { get; }

        /// <summary>The full payable URL.</summary>
        public string Url { get; }

        /// <summary>
        /// The wallet the invoice is paid to (with the ledger's own address), or, for the scanner-only call with
        /// <see cref="NewInvoiceWallets"/>, the wallets created for it. <c>null</c> otherwise.
        /// </summary>
        public IReadOnlyList<VarnirWallet>? Wallets { get; }

        /// <summary>The address the payer pays, from the agreed ledger state of the wallet. Null from the scanner-only call.</summary>
        public string? Address { get; }

        /// <summary>The chain alias. Null from the scanner-only call.</summary>
        public string? Chain { get; }

        /// <summary>The token key (<c>#native</c> or the registry address). Null from the scanner-only call.</summary>
        public string? Token { get; }

        /// <summary>The amount the payer pays, a human decimal. Null from the scanner-only call.</summary>
        public string? Amount { get; }

        /// <summary>The amount in raw smallest units. Null from the scanner-only call.</summary>
        public string? RawAmount { get; }

        /// <summary>
        /// True when the ledger's amount is not the asked one (<see cref="AmountTakenMode.NextFree"/>): the payer
        /// pays <see cref="Amount"/>, not the amount that was asked for.
        /// </summary>
        public bool AmountAdjusted { get; }

        /// <summary>The wallet's ledger stream id. Null from the scanner-only call.</summary>
        public string? WalletId { get; }

        /// <summary>The invoice's expiry, ms since the epoch. Null from the scanner-only call.</summary>
        public long? ExpiresAt { get; }

        /// <summary>The create transaction's umid (null when a retry found the invoice and the stream named none).</summary>
        public string? Umid { get; }

        /// <summary>
        /// False when the ledger invoice exists but the scanner refused its display copy
        /// (<see cref="RegistrationError"/>); call <see cref="VarnirClient.RegisterInvoiceAsync"/> to retry. The
        /// invoice is payable either way.
        /// </summary>
        public bool Registered { get; }

        /// <summary>Why the scanner refused the display copy, when <see cref="Registered"/> is false.</summary>
        public string? RegistrationError { get; }

        /// <summary>
        /// A tenancy (member-signed) invoice: the tenancy, the member's shard and the fee terms signed into it.
        /// Null for a hub invoice and from the scanner-only call.
        /// </summary>
        public InvoiceTenancy? Tenant { get; }

        internal VarnirInvoice(string id, string path, string url, IReadOnlyList<VarnirWallet>? wallets = null)
        {
            Id = id;
            Path = path;
            Url = url;
            Wallets = wallets;
            Registered = true;
        }

        internal VarnirInvoice(
            string id, string path, string url, IReadOnlyList<VarnirWallet> wallets,
            string address, string chain, string token, string amount, string rawAmount, bool amountAdjusted,
            string walletId, long expiresAt, string? umid, bool registered, string? registrationError,
            InvoiceTenancy? tenant = null)
        {
            Id = id;
            Path = path;
            Url = url;
            Wallets = wallets;
            Address = address;
            Chain = chain;
            Token = token;
            Amount = amount;
            RawAmount = rawAmount;
            AmountAdjusted = amountAdjusted;
            WalletId = walletId;
            ExpiresAt = expiresAt;
            Umid = umid;
            Registered = registered;
            RegistrationError = registrationError;
            Tenant = tenant;
        }
    }

    /// <summary>
    /// Brand-new wallets for one invoice - see
    /// <see cref="VarnirClient.CreateScannerInvoiceAsync(NewInvoiceWallets, string, string, string, string?, string?, string?, CancellationToken)"/>.
    /// </summary>
    public sealed class NewInvoiceWallets
    {
        /// <summary>
        /// One chain per new wallet, e.g. <c>["sep", "niles"]</c>. A chain
        /// named twice (by alias or ledger code) gets one wallet.
        /// </summary>
        public IReadOnlyList<string> Chains { get; }

        /// <summary>The kind of key the new wallets use, as in <c>CreateWalletAsync</c>.</summary>
        public string KeyMethod { get; }

        /// <summary>Creates the spec.</summary>
        public NewInvoiceWallets(IReadOnlyList<string> chains, string keyMethod = "standard")
        {
            Chains = chains;
            KeyMethod = keyMethod;
        }
    }

    /// <summary>An invoice as the scanner stores it, with its paid state.</summary>
    public sealed class VarnirInvoiceRecord
    {
        /// <summary>The invoice id.</summary>
        public string Id { get; }

        /// <summary>What it is for.</summary>
        public string? Name { get; }

        /// <summary>The amount asked for.</summary>
        public string? Amount { get; }

        /// <summary>The asset.</summary>
        public string? Currency { get; }

        /// <summary>Whether it has been paid.</summary>
        public bool Paid { get; }

        /// <summary>When it was raised.</summary>
        public string? CreatedAt { get; }

        /// <summary>The caller's own reference, when one was set.</summary>
        public string? Reference { get; }

        internal VarnirInvoiceRecord(
            string id, string? name, string? amount, string? currency,
            bool paid, string? createdAt, string? reference)
        {
            Id = id;
            Name = name;
            Amount = amount;
            Currency = currency;
            Paid = paid;
            CreatedAt = createdAt;
            Reference = reference;
        }
    }

    /// <summary>This identity's webhook configuration.</summary>
    public sealed class VarnirWebhookSettings
    {
        /// <summary>Where callbacks are posted, or null when none is set.</summary>
        public string? CallbackUrl { get; }

        /// <summary>
        /// The signing secret callbacks are signed with.
        /// </summary>
        /// <remarks>
        /// Generated once, the first time any callback URL is set for this
        /// identity, and then kept indefinitely: changing the URL later does
        /// NOT rotate it, so a receiver's verification code does not have to
        /// change every time the URL does.
        /// </remarks>
        public string? Secret { get; }

        internal VarnirWebhookSettings(string? callbackUrl, string? secret)
        {
            CallbackUrl = callbackUrl;
            Secret = secret;
        }
    }

    /// <summary>What is known about an L1 deposit.</summary>
    public sealed class VarnirDepositStatus
    {
        /// <summary>The chain alias.</summary>
        public string Chain { get; }

        /// <summary>The L1 transaction hash.</summary>
        public string TxHash { get; }

        /// <summary>
        /// <c>confirmed</c>, <c>pending</c> or <c>unknown</c>.
        /// </summary>
        /// <remarks>
        /// <b><c>unknown</c> is not proof the deposit never happened.</b> It
        /// means neither signal answered yes: Varnir has not credited it AND no
        /// configured pull provider could find it. A chain with no provider
        /// configured always lands here.
        /// </remarks>
        public string Status { get; }

        /// <summary>The ledger transaction that credited it, when it has been.</summary>
        public string? Umid { get; }

        /// <summary>The identity credited.</summary>
        public string? UserStream { get; }

        internal VarnirDepositStatus(
            string chain, string txHash, string status, string? umid, string? userStream)
        {
            Chain = chain;
            TxHash = txHash;
            Status = status;
            Umid = umid;
            UserStream = userStream;
        }
    }

    public sealed partial class VarnirClient
    {
        /// <summary>
        /// Raise an invoice payable to this identity's wallets, through the SCANNER only (<c>POST /api/invoices</c>).
        /// </summary>
        /// <remarks>
        /// <para>
        /// This was <c>CreateInvoiceAsync</c> before invoices moved onto the ledger; it is the explicit fallback
        /// for a network with no <c>invoices</c> contract (production today). No silent fallback:
        /// <see cref="CreateInvoiceAsync(CreateInvoiceOptions, CancellationToken)"/> never calls it. The testnet scanner refuses
        /// it with <c>409 INVOICE_ON_LEDGER</c>.
        /// </para>
        /// <para>
        /// Scope-gated on <c>invoices:create</c>, so a key lacking it surfaces
        /// as <see cref="VarnirErrorCode.ScopeDenied"/>.
        /// </para>
        /// </remarks>
        public Task<VarnirInvoice> CreateScannerInvoiceAsync(
            IReadOnlyList<string> walletIds,
            string name,
            string amount,
            string currency = "native",
            string? description = null,
            string? reference = null,
            string? callbackUrl = null,
            CancellationToken ct = default) =>
            CreateInvoiceCoreAsync(
                walletIds, null, name, amount, currency, description, reference, callbackUrl, ct);

        /// <summary>
        /// Raise a scanner-only invoice on brand-new wallets of its own: one per distinct
        /// chain, all claimed and assigned to this identity first in one
        /// AssignOwner transaction, and returned on
        /// <see cref="VarnirInvoice.Wallets"/>.
        /// </summary>
        /// <remarks>
        /// Because a payment only matches its own wallet's invoices, two open
        /// invoices for the same amount never get mixed up. The wallets stay
        /// yours and count towards your plan's wallet allowance even if the
        /// invoice is then refused. With currency <c>native</c> only one chain
        /// is allowed, and that is checked before any wallet is created.
        /// </remarks>
        public Task<VarnirInvoice> CreateScannerInvoiceAsync(
            NewInvoiceWallets newWallets,
            string name,
            string amount,
            string currency = "native",
            string? description = null,
            string? reference = null,
            string? callbackUrl = null,
            CancellationToken ct = default)
        {
            if (newWallets is null) throw new ArgumentNullException(nameof(newWallets));
            return CreateInvoiceCoreAsync(
                null, newWallets, name, amount, currency, description, reference, callbackUrl, ct);
        }

        /// <summary>
        /// How long an invoice on new wallets waits before re-sending a POST
        /// refused because a just-created wallet is not in the API's wallet
        /// index yet. Settable so tests stay fast.
        /// </summary>
        internal TimeSpan InvoiceWalletRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

        private const int InvoiceWalletRetries = 10;

        private async Task<VarnirInvoice> CreateInvoiceCoreAsync(
            IReadOnlyList<string>? walletIds,
            NewInvoiceWallets? newWallets,
            string name,
            string amount,
            string currency,
            string? description,
            string? reference,
            string? callbackUrl,
            CancellationToken ct)
        {
            if (walletIds != null && walletIds.Count > 0 && newWallets != null)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation, "Give either wallets or newWallets, not both.");
            }

            var created = newWallets is null
                ? null
                : await CreateInvoiceWalletsAsync(newWallets, currency, ct).ConfigureAwait(false);
            if (created != null) walletIds = created.Select(w => w.Id).ToList();

            if (walletIds is null || walletIds.Count == 0)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation, "createInvoice: at least one wallet is required.");
            }

            // `owner` lets the server recognise a signature from this identity's
            // OWN key without any ledger read. It is REQUIRED, not merely
            // harmless: with the D1 api_keys store retired there is no
            // lookup-by-public-key left, so a request naming no owner has
            // nothing to check the signature against and is refused.
            var body = JsonBody(
                ("owner", Identity),
                ("walletIds", walletIds),
                ("name", name),
                ("amount", amount),
                ("currency", currency),
                ("description", description),
                ("reference", reference),
                ("callbackUrl", callbackUrl),
                // Marks the wallets as this invoice's own (the scanner records
                // them as invoice wallets, and refuses one any other invoice
                // already uses). Absent - so the body is unchanged - otherwise.
                ("newWallets", created is null ? null : (object)true));

            // Each attempt is signed afresh by ApiSignedAsync: the signature
            // covers a timestamp. Only wallets created just now are retried:
            // the API checks ownership in its wallet index, which is fed
            // asynchronously, so a brand-new wallet can be refused for a few
            // seconds. Existing wallets never retry.
            JsonElement response;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    response = await ApiSignedAsync(
                        HttpMethod.Post, "/api/invoices", "POST /api/invoices", body, ct).ConfigureAwait(false);
                    break;
                }
                catch (VarnirException exception) when (
                    created != null && attempt < InvoiceWalletRetries
                    && exception.Message.IndexOf(
                        "every wallet must belong to this identity", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    try
                    {
                        await Task.Delay(InvoiceWalletRetryDelay, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException cancelled)
                    {
                        throw CancelledAfterClaim(created[0].Id, cancelled);
                    }
                }
                catch (VarnirException exception)
                {
                    // It may have been created; the same call again creates a second one.
                    exception.RepeatSafe(false);
                    if (created != null) exception.WalletId = created[0].Id;
                    throw;
                }
                catch (Exception exception) when (
                    (exception is HttpRequestException || exception is OperationCanceledException)
                    && !ct.IsCancellationRequested)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        $"POST /api/invoices did not answer: {exception.Message}",
                        innerException: exception)
                    {
                        WalletId = created?[0].Id,
                        RetryableOverride = false,
                    };
                }
                catch (OperationCanceledException cancelled) when (created != null)
                {
                    throw CancelledAfterClaim(created[0].Id, cancelled);
                }
            }

            var id = Json.Str(response, "id");
            var path = Json.Str(response, "url");
            if (id is null || path is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.ContractRejected,
                    "the invoice was accepted but came back without an id or URL.")
                {
                    WalletId = created?[0].Id,
                };
            }

            return new VarnirInvoice(id, path, Config.ApiBaseUrl.TrimEnd('/') + path, created);
        }

        /// <summary>
        /// A cancellation after the call had claimed a wallet. Not a bare
        /// <see cref="OperationCanceledException"/>, which could not name the wallet;
        /// the cancellation is the inner exception.
        /// </summary>
        private static VarnirException CancelledAfterClaim(string walletId, OperationCanceledException cancelled) =>
            new VarnirException(
                VarnirErrorCode.OutcomeUnknown,
                $"Cancelled after wallet {walletId} was assigned; the invoice may or may not have been created. "
                + "The wallet is yours: use it, do not claim another.",
                innerException: cancelled)
            {
                WalletId = walletId,
            };

        /// <summary>
        /// The fresh wallets for an invoice: one per distinct chain, all
        /// assigned in one AssignOwner transaction signed by this identity
        /// (<see cref="ClaimAndAssignAsync"/>). The shape is checked before
        /// anything is claimed, so an obviously invalid request uses up no
        /// wallets. The API's wallet index catching up is handled by the
        /// invoice POST's own retry.
        /// </summary>
        private async Task<IReadOnlyList<VarnirWallet>> CreateInvoiceWalletsAsync(
            NewInvoiceWallets spec, string currency, CancellationToken ct)
        {
            if (spec.Chains is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation, "newWallets.chains must be a list of chains.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var chains = new List<string>();
            foreach (var chain in spec.Chains)
            {
                if (seen.Add(Networks.ChainConfig(chain).LedgerCode)) chains.Add(chain);
            }

            if (chains.Count == 0)
            {
                throw new VarnirException(VarnirErrorCode.Validation, "newWallets needs at least one chain.");
            }

            if (currency == "native" && chains.Count > 1)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "A native-coin invoice belongs to one network - give one chain, or use currency 'USDT'.");
            }

            var keyMethod = spec.KeyMethod ?? "standard";
            return await ClaimAndAssignAsync(chains.Select(chain => (chain, keyMethod)).ToList(), ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Every invoice this identity has raised, each carrying its own
        /// paid/unpaid status.
        /// </summary>
        /// <remarks>
        /// What a selling agent polls to learn it got paid, since
        /// <c>CreateInvoiceAsync</c> alone only ever returns the
        /// freshly-created, always-unpaid state.
        /// <para>
        /// Signed: identity ids are public, so the route authenticates the read
        /// rather than hand any caller a merchant's invoices. The key must be
        /// the identity's own or an attached key granted
        /// <c>invoices:create</c>; a refusal surfaces classified, e.g.
        /// <see cref="VarnirErrorCode.ScopeDenied"/>.
        /// </para>
        /// </remarks>
        public async Task<IReadOnlyList<VarnirInvoiceRecord>> ListInvoicesAsync(
            CancellationToken ct = default)
        {
            var rows = await ApiSignedAsync(
                HttpMethod.Get,
                $"/api/users/{Uri.EscapeDataString(Identity)}/invoices",
                "GET /api/users/:id/invoices", null, ct).ConfigureAwait(false);

            if (rows.ValueKind != JsonValueKind.Array)
            {
                var message = (rows.ValueKind == JsonValueKind.Object ? Json.Str(rows, "error") : null)
                    ?? "Listing invoices failed: the route did not answer with a list.";
                throw new VarnirException(Errors.ClassifyRejectionMessage(message), message);
            }

            var invoices = new List<VarnirInvoiceRecord>();

            foreach (var row in rows.EnumerateArray())
            {
                var id = Json.Str(row, "id");
                if (id is null) continue;

                invoices.Add(new VarnirInvoiceRecord(
                    id,
                    Json.Str(row, "name"),
                    Json.Str(row, "amount"),
                    Json.Str(row, "currency"),
                    IsTruthy(row, "paid"),
                    Json.Str(row, "created_at") ?? Json.Str(row, "createdAt"),
                    Json.Str(row, "reference")));
            }
            return invoices;
        }

        /// <summary>
        /// One invoice by id, or null when this identity has none with that id.
        /// </summary>
        /// <remarks>
        /// There is no dedicated single-invoice route, so this is
        /// <see cref="ListInvoicesAsync"/> filtered client-side — the same one
        /// request a caller doing it themselves would make.
        /// </remarks>
        public async Task<VarnirInvoiceRecord?> GetInvoiceAsync(
            string id, CancellationToken ct = default) =>
            (await ListInvoicesAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(invoice => invoice.Id == id);

        private static bool IsTruthy(JsonElement parent, string name)
        {
            if (parent.ValueKind != JsonValueKind.Object ||
                !parent.TryGetProperty(name, out var value))
            {
                return false;
            }
            // SQLite has no boolean, so this arrives as 0/1 from some routes and
            // as a real boolean from others.
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => value.TryGetInt32(out var number) && number != 0,
                JsonValueKind.String => value.GetString() == "1" || value.GetString() == "true",
                _ => false,
            };
        }

        /// <summary>
        /// This identity's webhook settings.
        /// </summary>
        /// <remarks>
        /// Signed: the response carries the signing secret, so the route
        /// authenticates every method.
        /// Scope-gated on <c>webhooks:manage</c>.
        /// </remarks>
        public async Task<VarnirWebhookSettings> GetWebhookSettingsAsync(CancellationToken ct = default)
        {
            var response = await ApiSignedAsync(
                HttpMethod.Get,
                $"/api/users/{Uri.EscapeDataString(Identity)}/webhook",
                "GET /api/users/:id/webhook", null, ct).ConfigureAwait(false);

            return new VarnirWebhookSettings(
                Json.Str(response, "callback_url"), Json.Str(response, "secret"));
        }

        /// <summary>Set or replace this identity's default callback URL.</summary>
        public async Task<VarnirWebhookSettings> SetWebhookUrlAsync(
            string callbackUrl, CancellationToken ct = default)
        {
            var body = JsonBody(("callbackUrl", callbackUrl));
            var response = await ApiSignedAsync(
                HttpMethod.Put,
                $"/api/users/{Uri.EscapeDataString(Identity)}/webhook",
                "PUT /api/users/:id/webhook", body, ct).ConfigureAwait(false);

            return new VarnirWebhookSettings(
                Json.Str(response, "callback_url"), Json.Str(response, "secret"));
        }

        /// <summary>
        /// Remove the default callback.
        /// </summary>
        /// <remarks>
        /// Per-invoice callbacks already set are unaffected — each is its own
        /// row, not derived from this.
        /// </remarks>
        public Task DeleteWebhookUrlAsync(CancellationToken ct = default) =>
            ApiSignedAsync(
                HttpMethod.Delete,
                $"/api/users/{Uri.EscapeDataString(Identity)}/webhook",
                "DELETE /api/users/:id/webhook", null, ct);

        /// <summary>
        /// A single L1 deposit's status, from two independent best-effort
        /// signals.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item><description><b>Has Varnir credited it?</b> Resolved only once
        /// <c>Varnir.Deposit</c>'s commit has actually run. That route talks to
        /// one gateway at a time, so every configured gateway is tried in
        /// turn.</description></item>
        /// <item><description><b>Has the chain even seen it?</b> An independent
        /// RPC cross-check, read-only and needing no signature.</description></item>
        /// </list>
        /// <para>
        /// The status is <c>unknown</c> rather than a hard "not found" when
        /// neither answers yes — see <see cref="VarnirDepositStatus.Status"/>.
        /// </para>
        /// </remarks>
        public async Task<VarnirDepositStatus> GetDepositAsync(
            string chain, string txHash, CancellationToken ct = default)
        {
            var alias = Networks.ChainConfig(chain).Alias;

            foreach (var gateway in Config.Gateways)
            {
                try
                {
                    var credited = await _transport
                        .GatewayGetAsync(new[] { gateway }, $"/d/{Uri.EscapeDataString(txHash)}", ct)
                        .ConfigureAwait(false);

                    var umid = Json.Str(credited, "umid");
                    if (umid != null)
                    {
                        return new VarnirDepositStatus(
                            alias, txHash, "confirmed", umid, Json.Str(credited, "userStream"));
                    }
                }
                catch (VarnirException)
                {
                    // This gateway has not seen it. Another may have.
                }
            }

            try
            {
                var verified = await _transport.GatewayGetAsync(
                    Config.Gateways,
                    $"/pull-verify/{Uri.EscapeDataString(alias)}/{Uri.EscapeDataString(txHash)}",
                    ct).ConfigureAwait(false);

                var lookup = Json.Object(verified, "lookup");
                if (lookup.ValueKind == JsonValueKind.Object)
                {
                    return new VarnirDepositStatus(alias, txHash, "pending", null, null);
                }
            }
            catch (VarnirException)
            {
                // No configured pull provider covers this chain, or none could
                // find it right now. That reports 'unknown', NOT a hard
                // not-found - see the status field's own note.
            }

            return new VarnirDepositStatus(alias, txHash, "unknown", null, null);
        }

        /// <summary>
        /// A transaction's receipt, or null when the ledger has no record of it.
        /// </summary>
        public async Task<JsonElement?> GetTransferAsync(string umid, CancellationToken ct = default)
        {
            try
            {
                var receipt = await _transport
                    .GatewayGetAsync(Config.Gateways, $"/receipt/{Uri.EscapeDataString(umid)}", ct)
                    .ConfigureAwait(false);

                // The gateway answers a miss with a bare string rather than a
                // 404, so the shape is the signal.
                return receipt.ValueKind == JsonValueKind.Object ? receipt : (JsonElement?)null;
            }
            catch (VarnirException)
            {
                return null;
            }
        }

        /// <summary>
        /// Polls <see cref="GetTransferAsync"/> until the transfer reaches a
        /// terminal state, and returns its receipt.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A receipt reporting <c>success: false</c> is terminal too (Varnir.ConfirmWithdraw
        /// writes one for a withdrawal that failed on L1 and was refunded back onto L2):
        /// this throws <see cref="VarnirErrorCode.ContractRejected"/> at once instead
        /// of resolving as if the withdrawal had gone through.
        /// </para>
        /// <para>
        /// A payment held by the new-recipient protection will not produce a receipt
        /// for up to 24 hours, so it is refused at once with
        /// <see cref="VarnirErrorCode.WithdrawalHeld"/> (naming the hold) instead of
        /// polled - but only a hold this call can SEE: one remembered from this
        /// client's own send, or the one passed to
        /// <see cref="WaitForTransferAsync(string, TransferHold?, int, int, CancellationToken)"/>.
        /// </para>
        /// </remarks>
        /// <exception cref="VarnirException">It did not appear in time (<see cref="VarnirErrorCode.NotFound"/>), failed on chain, or is held.</exception>
        public Task<JsonElement> WaitForTransferAsync(
            string umid, int timeoutMs = 120000, int intervalMs = 2000, CancellationToken ct = default) =>
            WaitForTransferAsync(umid, null, timeoutMs, intervalMs, ct);

        /// <summary>
        /// <see cref="WaitForTransferAsync(string, int, int, CancellationToken)"/> for a transfer whose
        /// <paramref name="hold"/> (<see cref="SendResult.Hold"/>) is already in hand. Its state is
        /// re-read first (it may have been sped up or cancelled since); a read that
        /// fails falls back to the hold passed in.
        /// </summary>
        public async Task<JsonElement> WaitForTransferAsync(
            string umid, TransferHold? hold, int timeoutMs = 120000, int intervalMs = 2000,
            CancellationToken ct = default)
        {
            var knownHold = hold ?? KnownHoldFor(umid);
            if (knownHold != null)
            {
                TransferHold? current = null;
                try
                {
                    current = await GetTransferHoldAsync(knownHold.Id, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                }
                var latest = current ?? knownHold;
                // Released is final (a released hold cannot be cancelled), so there is nothing left to remember.
                if (latest.State == "released" || latest.State == "released-early") ForgetHold(latest.Id);
                if (latest.State == "held")
                {
                    throw new VarnirException(
                        VarnirErrorCode.WithdrawalHeld,
                        $"Transfer {umid} is held until {latest.Until}: it is the first payment to this recipient, and new-recipient protection holds it for 24 hours. " +
                        $"Nothing has gone out yet. The owner can cancel it or speed it up with the emailed code (CancelHeldTransferAsync / SpeedUpTransferAsync on hold {latest.Id}).",
                        holdId: latest.Id, holdUntil: latest.Until);
                }
                if (latest.State == "cancelled")
                {
                    throw new VarnirException(
                        VarnirErrorCode.ContractRejected,
                        $"Transfer {umid} was held and then cancelled (hold {latest.Id}); the full amount went back to the sender's balance.");
                }
                // released / released-early: it now goes through the normal queue.
            }

            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var receipt = await GetTransferAsync(umid, ct).ConfigureAwait(false);
                if (receipt.HasValue)
                {
                    if (receipt.Value.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                    {
                        string? gasFee = null;
                        if (receipt.Value.TryGetProperty("confirmed", out var confirmed))
                        {
                            gasFee = Json.StrictStr(confirmed, "gasFee");
                        }
                        throw new VarnirException(
                            VarnirErrorCode.ContractRejected,
                            $"Transfer {umid} failed on-chain and was refunded" +
                            (gasFee != null ? $" (gas fee {gasFee} charged)" : string.Empty) + ".");
                    }
                    return receipt.Value;
                }
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            }

            throw new VarnirException(
                VarnirErrorCode.NotFound,
                $"transaction {umid} had not appeared after {timeoutMs}ms. That is a timeout on " +
                "the READ, not evidence the transaction failed - the ledger may still be " +
                "indexing it.");
        }

        /// <summary>
        /// Recent ledger transactions.
        /// </summary>
        /// <remarks>
        /// <c>limit</c> is capped at 100 server-side regardless of what is
        /// passed. The result is an array on an indexed network, but a freshly
        /// reset one answers with an object instead — so the
        /// <see cref="JsonElement.ValueKind"/> is checked rather than assumed.
        /// </remarks>
        public async Task<IReadOnlyList<JsonElement>> ListTransactionsAsync(
            int from = 0, int limit = 25, string? identity = null, CancellationToken ct = default)
        {
            // Absent an override this reads this client's own identity, which
            // is what the recorded vectors pin. A supplied value is a filter
            // (the feed is public), not a credential swap - identical to the
            // other five SDKs, where the default is always own.
            var who = identity ?? Identity;
            var response = await _transport
                .GatewayGetAsync(
                    Config.Gateways,
                    $"/transactions?identity={Uri.EscapeDataString(who)}&from={from}&limit={limit}",
                    ct)
                .ConfigureAwait(false);

            if (response.ValueKind != JsonValueKind.Array)
            {
                // An unindexed network answers {"unknown":1} rather than an
                // empty array. Reporting that as "no transactions" would be a
                // different claim from "nothing is indexed here yet".
                return System.Array.Empty<JsonElement>();
            }

            return response.EnumerateArray().ToList();
        }
    }
}
