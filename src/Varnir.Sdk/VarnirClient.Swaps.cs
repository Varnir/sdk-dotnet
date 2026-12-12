using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>One side of a direct swap: who, and what they put in.</summary>
    public sealed class SwapLeg
    {
        /// <summary>The identity putting this leg in.</summary>
        public string Identity { get; set; } = string.Empty;

        /// <summary>A chain alias or ledger code.</summary>
        public string Chain { get; set; } = string.Empty;

        /// <summary>An L1 token address, or null for the chain's own coin.</summary>
        public string? Token { get; set; }

        /// <summary>A decimal string. Never a float.</summary>
        public string Amount { get; set; } = string.Empty;
    }

    /// <summary>
    /// A co-signed swap, part-built.
    /// </summary>
    /// <remarks>
    /// Both parties sign the SAME transaction, so this is passed between them
    /// gathering signatures. <see cref="Body"/> must not be rebuilt once
    /// anyone has signed: each signature covers the exact bytes as they stood.
    /// </remarks>
    public sealed class SwapTx
    {
        /// <summary>The <c>$tx</c> both parties sign.</summary>
        public JsonObject Body { get; }

        /// <summary>Signatures gathered so far, keyed by identity stream id.</summary>
        public Dictionary<string, string> Sigs { get; }

        internal SwapTx(JsonObject body)
        {
            Body = body;
            Sigs = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        /// <summary>The exact bytes each party signs.</summary>
        public string Canonical() => Transactions.Canonical(Body);

        /// <summary>The full envelope, as submitted.</summary>
        internal JsonObject Envelope()
        {
            var sigs = new JsonObject();
            foreach (var pair in Sigs) sigs.Set(pair.Key, pair.Value);

            // $sigs before $tx, matching the TypeScript reference's own
            // {$sigs, $tx} object literal order (SwapTx there declares $sigs
            // first too) - see the note on Transactions.Envelope.
            var envelope = new JsonObject();
            envelope.Set("$sigs", sigs);
            envelope.Set("$tx", Body);
            return envelope;
        }
    }

    public sealed partial class VarnirClient
    {
        /// <summary>
        /// Build a direct, co-signed swap between two identities.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Both legs settle in one transaction or neither does. Unlike an order,
        /// nothing rests: both parties are expected to be live, and both sign
        /// the same transaction before it is submitted.
        /// </para>
        /// <para>
        /// Because both assets are L2 balances on the same ledger, the two legs
        /// may be on DIFFERENT chains — Tron USDT one way and Sepolia ETH the
        /// other is the same operation twice, not a bridge.
        /// </para>
        /// </remarks>
        public async Task<SwapTx> BuildSwapAsync(
            SwapLeg maker, SwapLeg taker, CancellationToken ct = default)
        {
            var swapContract = RequireSwapContract("buildSwap");

            if (string.IsNullOrEmpty(maker.Identity) || string.IsNullOrEmpty(taker.Identity))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation, "a swap leg is missing an identity.");
            }
            if (maker.Identity == taker.Identity)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "a swap needs two different identities (maker and taker cannot be the same).");
            }

            var makerInput = await ResolveSwapLegAsync(maker, "maker", ct).ConfigureAwait(false);
            var takerInput = await ResolveSwapLegAsync(taker, "taker", ct).ConfigureAwait(false);

            // Advisory phantom-order guard on the maker leg, but only when the maker
            // is THIS identity (reserved is computed for this identity's own resting
            // orders). Best-effort.
            if (maker.Identity == Identity)
            {
                using var makerDoc = JsonDocument.Parse(Transactions.Canonical(makerInput));
                var leg = makerDoc.RootElement;
                await AssertWithinAvailableAsync(
                    Json.Str(leg, "network") ?? string.Empty, Json.Str(leg, "token") ?? string.Empty,
                    Json.Str(leg, "amount") ?? string.Empty, "buildSwap", ct).ConfigureAwait(false);
            }

            var inputs = new JsonObject();
            inputs.Set("maker", makerInput);
            inputs.Set("taker", takerInput);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(swapContract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "swap");
            tx.Set("$i", inputs);
            // Time-bound the co-signed tx: the maker's leg cannot rest
            // indefinitely while waiting for the other signature.
            Transactions.StampExpiry(tx);

            return new SwapTx(tx);
        }

        private async Task<JsonObject> ResolveSwapLegAsync(
            SwapLeg leg, string label, CancellationToken ct)
        {
            var resolved = await ResolveAssetLegAsync(
                leg.Chain, leg.Token, leg.Amount, $"swap {label}", ct).ConfigureAwait(false);

            // $stream first, then the resolved fields in their own order - this
            // is the input shape the contract reads.
            var input = new JsonObject();
            input.Set("$stream", leg.Identity);
            foreach (var key in resolved.Keys) input.Set(key, resolved.Get(key));
            return input;
        }

        /// <summary>
        /// Add this client's signature to a swap.
        /// </summary>
        /// <remarks>
        /// Each party signs on their own client, over the <b>same</b> bytes. The
        /// returned object carries one more signature, ready to be threaded to
        /// the other party and then submitted.
        /// </remarks>
        public SwapTx SignSwap(SwapTx tx)
        {
            if (tx is null) throw new ArgumentNullException(nameof(tx));
            var privateKey = RequireKey("signSwap");
            tx.Sigs[Identity] = Signing.SignPayload(tx.Canonical(), privateKey);
            return tx;
        }

        /// <summary>
        /// Submit a swap both parties have signed.
        /// </summary>
        /// <remarks>
        /// Sends the swap as it stands, as the reference does: a swap missing the
        /// other party's signature is refused by the ledger, not here.
        /// </remarks>
        public async Task<string> SubmitSwapAsync(SwapTx tx, CancellationToken ct = default)
        {
            if (tx is null) throw new ArgumentNullException(nameof(tx));
            // No client-side signature count: the reference lets the ledger refuse a half-signed swap,
            // and the submitSwap request vector (one signature) is the contract.
            var response = await _transport
                .SendToAnyNodeAsync(Config.LedgerNodes, Transactions.Canonical(tx.Envelope()), ct)
                .ConfigureAwait(false);

            return Json.Str(response, "$umid") ?? throw new VarnirException(
                VarnirErrorCode.ContractRejected,
                "the ledger accepted the swap but returned no transaction id to track it by.");
        }

        /// <summary>
        /// Poll for proposals awaiting a co-signature, calling
        /// <paramref name="onPending"/> for each one not already reported.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Polling, not a live subscription — deliberately, and the shape is the
        /// point. An approver is usually an automated process that can neither
        /// host a callback URL nor be relied on to hold a connection open, and
        /// the identity stream is consensus state rather than a cache, so asking
        /// it is the one approach that always works.
        /// </para>
        /// <para>
        /// A read that fails is skipped rather than ending the watch: a gateway
        /// having a bad minute is not a reason to stop watching for payments
        /// awaiting approval.
        /// </para>
        /// </remarks>
        /// <param name="onPending">Called once per newly-seen proposal.</param>
        /// <param name="intervalMs">How often to poll.</param>
        /// <param name="ct">Cancel this to stop watching.</param>
        /// <param name="onError">
        /// Receives any error from a poll (or thrown by <paramref name="onPending"/>); swallowed when null.
        /// It never ends the watch.
        /// </param>
        public async Task WatchPendingApprovalsAsync(
            Action<PendingApproval> onPending,
            int intervalMs = 15000,
            CancellationToken ct = default,
            Action<Exception>? onError = null)
        {
            if (onPending is null) throw new ArgumentNullException(nameof(onPending));

            // The reference's rules: the first poll runs immediately; an id is reported at most
            // once per watcher; the next poll is scheduled only after this one finishes (so a slow
            // read never stacks polls); stopping lets a poll in flight finish but report nothing more.
            var seen = new HashSet<string>(StringComparer.Ordinal);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    foreach (var approval in await ListPendingApprovalsAsync(ct).ConfigureAwait(false))
                    {
                        if (ct.IsCancellationRequested) break;
                        if (seen.Add(approval.Id)) onPending(approval);
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    try
                    {
                        onError?.Invoke(error);
                    }
                    catch (Exception)
                    {
                        // A failing error handler must not end the watch either.
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
