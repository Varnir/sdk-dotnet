using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>An L1 wallet assigned to an identity.</summary>
    public sealed class VarnirWallet
    {
        /// <summary>The wallet's ledger stream id.</summary>
        public string Id { get; }

        /// <summary>Its L1 address.</summary>
        public string Address { get; }

        /// <summary>The chain alias it serves.</summary>
        public string Chain { get; }

        /// <summary>The chain's native ticker.</summary>
        public string Symbol { get; }

        /// <summary>How the key was generated.</summary>
        public string KeyMethod { get; }

        internal VarnirWallet(string id, string address, string chain, string symbol, string keyMethod)
        {
            Id = id;
            Address = address;
            Chain = chain;
            Symbol = symbol;
            KeyMethod = keyMethod;
        }
    }

    /// <summary>A wallet's balance as the CHAIN reports it, not as the ledger does.</summary>
    public sealed class VarnirWalletL1Balance
    {
        /// <summary>The wallet.</summary>
        public VarnirWallet Wallet { get; }

        /// <summary>Smallest units, or null when the chain could not be read.</summary>
        public string? Raw { get; }

        /// <summary>Rendered at the chain's native decimals, or null.</summary>
        public string? Amount { get; }

        internal VarnirWalletL1Balance(VarnirWallet wallet, string? raw, string? amount)
        {
            Wallet = wallet;
            Raw = raw;
            Amount = amount;
        }
    }

    public sealed partial class VarnirClient
    {
        /// <summary>Every L1 wallet assigned to this identity.</summary>
        public async Task<IReadOnlyList<VarnirWallet>> ListWalletsAsync(CancellationToken ct = default)
        {
            var rows = await _transport.GatewayGetAsync(
                Config.Gateways.ToArray(), $"/users/{Uri.EscapeDataString(Identity)}/wallets", ct)
                .ConfigureAwait(false);

            var wallets = new List<VarnirWallet>();
            if (rows.ValueKind != JsonValueKind.Array) return wallets;

            foreach (var row in rows.EnumerateArray())
            {
                var network = Json.Str(row, "network");
                var id = Json.Str(row, "id");
                var address = Json.Str(row, "address");
                if (network is null || id is null || address is null) continue;

                // An unknown chain is skipped rather than guessed: a wallet this
                // build does not understand cannot be addressed safely.
                var alias = Networks.ChainFromLedgerCode(network) ?? TryAlias(network);
                if (alias is null) continue;

                wallets.Add(new VarnirWallet(
                    id, address, alias,
                    Networks.ChainConfig(alias).NativeSymbol,
                    Json.Str(row, "key_method") ?? "standard"));
            }
            return wallets;
        }

        private static string? TryAlias(string network)
        {
            try
            {
                return Networks.ChainConfig(network).Alias;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// This identity's wallet on a chain — the existing one if it has one,
        /// a freshly claimed and assigned one if not.
        /// </summary>
        /// <remarks>The usual entry point: calling it repeatedly is safe and cheap.</remarks>
        public async Task<VarnirWallet> GetWalletAsync(
            string chain, string keyMethod = "standard", CancellationToken ct = default)
        {
            var alias = Networks.ChainConfig(chain).Alias;
            var existing = (await ListWalletsAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(w => w.Chain == alias);
            return existing ?? await CreateWalletAsync(chain, keyMethod, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Claim a pregenerated L1 wallet from the pool and assign it to this
        /// identity on-chain.
        /// </summary>
        /// <remarks>
        /// The gateway only hands out which wallet is currently free; it never
        /// signs the assignment. Ownership is established by a
        /// <c>Varnir.AssignOwner</c> transaction signed with this identity's own
        /// key, so nothing server-side decides who owns what. AssignOwner's own
        /// vote rejects an already-owned wallet, which makes a race against
        /// another caller claiming the same id surface as an error to retry
        /// rather than needing any reservation layer.
        /// </remarks>
        public async Task<VarnirWallet> CreateWalletAsync(
            string chain, string keyMethod = "standard", CancellationToken ct = default)
        {
            var wallets = await ClaimAndAssignAsync(new[] { (chain, keyMethod) }, ct).ConfigureAwait(false);
            return wallets[0];
        }

        private const int AssignAttempts = 3;

        /// <summary>
        /// Claims one pool wallet per (chain, keyMethod) spec and assigns them
        /// all to this identity in ONE AssignOwner transaction (the contract
        /// assigns every <c>$o</c> stream), so several wallets cost one ledger
        /// round and lock this identity once rather than once per wallet.
        /// Returns the wallets in spec order.
        /// </summary>
        /// <remarks>
        /// Read-after-write (v5 audit §4.2 #3), tolerates lag: a gateway marks
        /// a pool wallet assigned only when the AssignOwner event reaches it,
        /// so a claim can pick one another caller just took. The contract
        /// refuses the whole transaction ("Key already assigned"); nothing is
        /// assigned twice. The gateway leases a wallet it hands out, so
        /// claiming again gets a different one: that refusal is retried with
        /// fresh claims, up to <see cref="AssignAttempts"/> attempts in all.
        /// Any other error is thrown at once.
        /// </remarks>
        private async Task<IReadOnlyList<VarnirWallet>> ClaimAndAssignAsync(
            IReadOnlyList<(string Chain, string KeyMethod)> specs, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                var claims = new List<PregenClaim>();
                foreach (var spec in specs)
                {
                    claims.Add(await ClaimFromAnyGatewayAsync(Networks.ChainConfig(spec.Chain), spec.KeyMethod, ct)
                        .ConfigureAwait(false));
                }

                var owner = new JsonObject();
                owner.Set("$stream", Identity);
                owner.Set("personal", true);

                var inputs = new JsonObject();
                inputs.Set("owner", owner);

                // One wallet keeps the original `wallet` label; more get wallet2, wallet3...
                var outputs = new JsonObject();
                for (var i = 0; i < claims.Count; i++)
                {
                    var wallet = new JsonObject();
                    wallet.Set("$stream", claims[i].Id);
                    outputs.Set(i == 0 ? "wallet" : $"wallet{i + 1}", wallet);
                }

                var tx = new JsonObject();
                tx.Set("$contract", Config.ContractRef("assignOwner"));
                tx.Set("$namespace", Config.Namespace);
                // The owner is an INPUT, not an output - AssignOwner's vote reads
                // $i.owner, so the owner's own signature is what authorises this.
                tx.Set("$i", inputs);
                tx.Set("$o", outputs);
                // Time-bound and make the tx unique BEFORE signing; the signature
                // is keyed by the identity's STREAM ID (SubmitAsync's sigKey), not
                // by the $i object key - keying it 'owner' fails with "Input
                // Signature Incorrect".
                Transactions.StampExpiry(tx);

                try
                {
                    await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    attempt < AssignAttempts &&
                    exception.Message.IndexOf("key already assigned", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                var wallets = new List<VarnirWallet>(claims.Count);
                for (var i = 0; i < claims.Count; i++)
                {
                    var config = Networks.ChainConfig(specs[i].Chain);
                    wallets.Add(new VarnirWallet(
                        claims[i].Id, claims[i].Address, config.Alias, config.NativeSymbol,
                        claims[i].KeyMethod ?? specs[i].KeyMethod));
                }

                return wallets;
            }
        }

        private sealed class PregenClaim
        {
            internal string Id { get; set; } = string.Empty;
            internal string Address { get; set; } = string.Empty;
            internal string? KeyMethod { get; set; }
        }

        /// <summary>
        /// Claim a pregenerated wallet, trying EVERY gateway rather than only
        /// the first that answers.
        /// </summary>
        /// <remarks>
        /// <see cref="Transport"/> fails over on transport errors alone, which
        /// is right for a read every gateway answers identically. A pool claim
        /// is not one of those: each gateway serves from its own watchlist,
        /// those watchlists drift apart in practice, and a gateway with nothing
        /// left replies 200 with an error body — so the usual failover never
        /// triggers and the claim fails with wallets sitting on the gateway next
        /// door. Seen locally with one gateway on zero while three others held
        /// four each.
        /// <para>
        /// "No wallet here" is a node-local answer rather than a network-wide
        /// truth, which is what makes trying the next one correct instead of
        /// merely hopeful — unlike a ledger rejection, where every node agrees
        /// and moving on is just asking a second time for the same no.
        /// </para>
        /// </remarks>
        private async Task<PregenClaim> ClaimFromAnyGatewayAsync(
            ChainConfig config, string keyMethod, CancellationToken ct)
        {
            var path = $"/pregen-pool/claim/{Uri.EscapeDataString(config.Alias)}" +
                       $"/{Uri.EscapeDataString(config.PoolSymbol)}" +
                       $"/{Uri.EscapeDataString(keyMethod)}" +
                       // ?identity= lets the gateway refuse an account already past its wallet cap.
                       $"?identity={Uri.EscapeDataString(Identity)}";

            string? lastError = null;
            foreach (var gateway in Config.Gateways)
            {
                JsonElement claim;
                try
                {
                    claim = await _transport
                        .GatewayGetAsync(new[] { gateway }, path, ct)
                        .ConfigureAwait(false);
                }
                catch (VarnirException exception)
                {
                    lastError = exception.Message;
                    continue;
                }

                // A plan refusal is the account's, not this gateway's: every
                // gateway would say the same.
                if (Json.Str(claim, "code") == "plan_limit")
                {
                    throw new VarnirException(
                        VarnirErrorCode.PlanLimit,
                        Json.Str(claim, "error") ?? "plan limit reached");
                }

                var error = Json.Str(claim, "error");
                if (error != null)
                {
                    lastError = error;
                    continue;
                }

                var id = Json.Str(claim, "id");
                var address = Json.Str(claim, "address");
                if (id != null && address != null)
                {
                    return new PregenClaim
                    {
                        Id = id,
                        Address = address,
                        KeyMethod = Json.Str(claim, "key_method"),
                    };
                }
                lastError = $"{gateway} returned no wallet for {config.Alias}.";
            }

            throw new VarnirException(
                VarnirErrorCode.NotFound,
                $"no {config.Alias} wallet could be claimed from any of the " +
                $"{Config.Gateways.Count} gateways. Last answer: {lastError ?? "none"}");
        }

        /// <summary>
        /// This identity's wallet balances as the CHAIN reports them.
        /// </summary>
        /// <remarks>
        /// L1, not L2: a live read against the chain rather than the ledger's
        /// own book-keeping. The two disagree whenever a deposit has landed on
        /// chain but not yet been credited, which is exactly when a caller is
        /// most likely to be looking.
        /// </remarks>
        public async Task<IReadOnlyList<VarnirWalletL1Balance>> GetWalletL1BalancesAsync(
            string chain, CancellationToken ct = default)
        {
            var config = Networks.ChainConfig(chain);
            var wallets = (await ListWalletsAsync(ct).ConfigureAwait(false))
                .Where(w => w.Chain == config.Alias).ToList();
            if (wallets.Count == 0) return System.Array.Empty<VarnirWalletL1Balance>();

            var body = JsonBody(
                ("network", config.Alias),
                ("addresses", wallets.Select(w => w.Address).ToList()));

            var response = await _transport
                .GatewayPostAsync(Config.Gateways, "/l1-native-balance", body, ct)
                .ConfigureAwait(false);

            if (Json.Str(response, "status") != "ok")
            {
                var message = Json.Str(response, "error") ?? "reading L1 wallet balances failed.";
                throw new VarnirException(Errors.ClassifyRejectionMessage(message), message);
            }

            var balances = Json.Object(response, "balances");
            return wallets.Select(wallet =>
            {
                var raw = Json.Str(balances, wallet.Address);
                return new VarnirWalletL1Balance(
                    wallet, raw, raw is null ? null : Amounts.FromRaw(raw, config.NativeDecimals));
            }).ToList();
        }
    }
}
