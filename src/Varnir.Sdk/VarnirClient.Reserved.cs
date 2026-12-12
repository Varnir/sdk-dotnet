using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk
{
    public sealed partial class VarnirClient
    {
        /// <summary>
        /// The order book's rows as the gateway sent them: <c>GET /book/orders</c>
        /// first, then the older <c>/orders</c> when that is not a list.
        /// </summary>
        /// <remarks>
        /// On 2026-10-20 the one-segment <c>/orders</c> answered the ledger's
        /// <c>LEVEL_NOT_FOUND</c> without reaching the gateway's handler, so the
        /// two-segment route is asked first. An older gateway has no
        /// <c>/book/orders</c>. The result is an array, empty when neither route
        /// answered a list; a failure of the <c>/orders</c> read itself throws.
        /// </remarks>
        private async Task<JsonElement> ReadBookRowsAsync(CancellationToken ct)
        {
            try
            {
                var book = await _transport
                    .GatewayGetAsync(Config.Gateways, "/book/orders", ct)
                    .ConfigureAwait(false);
                if (book.ValueKind == JsonValueKind.Array) return book;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Fall through to the legacy route, as the reference's .catch(() => null).
            }

            var legacy = await _transport
                .GatewayGetAsync(Config.Gateways, "/orders", ct)
                .ConfigureAwait(false);
            if (legacy.ValueKind == JsonValueKind.Array) return legacy;
            using var empty = JsonDocument.Parse("[]");
            return empty.RootElement.Clone();
        }

        /// <summary>A plain non-negative integer string as a BigInteger, else null (a malformed row is not evidence of a reservation).</summary>
        private static BigInteger? SafeBigInt(string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            foreach (var c in value!)
            {
                if (c < '0' || c > '9') return null;
            }
            return BigInteger.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        /// <summary>Surfaces a best-effort reserved/available failure without failing the operation (see the <c>onWarning</c> option).</summary>
        private void WarnAdvisoryReserved(string action, Exception error)
        {
            try
            {
                _onWarning?.Invoke(
                    $"[varnir] {action}: could not read open orders for the advisory reserved/available guard; " +
                    $"proceeding without it (fund safety is enforced by the contract). {error.Message}");
            }
            catch (Exception)
            {
                // A failing warning hook must not fail the operation either.
            }
        }

        /// <summary>
        /// Sums THIS identity's OWN open resting orders' <c>give</c> amounts, per
        /// asset partition (<c>network:token</c>), exactly. The <c>reserved</c>
        /// half of the advisory reserved/available guard. Reads the public order
        /// book, so it can throw (gateway down) - every caller treats that as
        /// best-effort. <paramref name="held"/> names this identity's APPROVED
        /// orders: their give already left the balance at approval, so counting
        /// them here as well would subtract the same funds twice.
        /// </summary>
        private async Task<Dictionary<string, BigInteger>> ReservedByPartitionAsync(
            ISet<string>? held, CancellationToken ct)
        {
            var book = await ReadBookRowsAsync(ct).ConfigureAwait(false);
            var map = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var entry in book.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Object) continue;
                if (Json.StrictStr(order, "maker") != Identity) continue;
                var orderHash = Json.StrictStr(entry, "orderHash");
                if (orderHash != null && held != null && held.Contains(orderHash)) continue;
                if (!order.TryGetProperty("give", out var give) || give.ValueKind != JsonValueKind.Object) continue;
                var amount = SafeBigInt(Json.StrictStr(give, "amount"));
                if (amount is null) continue;
                var key = (Json.StrictStr(give, "network") ?? "undefined") + ":" + (Json.StrictStr(give, "token") ?? "undefined");
                map.TryGetValue(key, out var current);
                map[key] = current + amount.Value;
            }
            return map;
        }

        /// <summary>
        /// ADVISORY, BEST-EFFORT phantom-order guard for a debit of
        /// <paramref name="amountRaw"/> (raw smallest units) from
        /// <paramref name="network"/>/<paramref name="tokenKey"/>. Throws
        /// <see cref="VarnirErrorCode.InsufficientBalance"/> only when it can
        /// POSITIVELY prove the debit would strand one of THIS identity's own open
        /// resting orders - the amount exceeds <c>available</c> (total balance
        /// minus reserved).
        /// </summary>
        /// <remarks>
        /// NOT PINNED beyond the book reads the vectors count: the refusal itself, the second balance read
        /// and the strict mode are transcribed from the reference and tested here.
        /// Fund safety is guaranteed by the contract regardless, so this is
        /// deliberately conservative: any failure reading the open orders leaves
        /// the operation to PROCEED, never hard-blocking a send when the gateway
        /// is flaky - unless the client was built with
        /// <c>strictReservedGuard</c>, in which case a fetch failure throws. It
        /// also only reads the identity's balance (an extra gateway read) when
        /// there actually IS something reserved on this partition.
        /// </remarks>
        private async Task AssertWithinAvailableAsync(
            string network, string tokenKey, string amountRaw, string action, CancellationToken ct)
        {
            BigInteger reserved;
            var key = network + ":" + tokenKey;
            try
            {
                var map = await ReservedByPartitionAsync(null, ct).ConfigureAwait(false);
                map.TryGetValue(key, out reserved);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                if (_strictReservedGuard)
                {
                    throw new VarnirException(
                        VarnirErrorCode.NodeUnreachable,
                        $"{action}: could not read open orders to check available balance, and strictReservedGuard is set. {error.Message}");
                }
                WarnAdvisoryReserved(action, error);
                return;
            }
            if (reserved <= BigInteger.Zero) return; // nothing committed - nothing to strand

            // There IS a reservation; now the total is needed to compute available.
            // The same read names the approved orders, whose give is already out of
            // the balance (in a hold) and so reserves nothing more.
            BigInteger total;
            try
            {
                var stream = await GetIdentityStreamAsync(ct).ConfigureAwait(false);
                var balance = Json.Object(Json.Object(Json.Object(stream, "layer2"), network), tokenKey);
                total = SafeBigInt(Json.StrictStr(balance, "balance") ?? "0") ?? BigInteger.Zero;
                var held = OrderProposals.HeldOrderHashes(stream);
                if (held.Count > 0)
                {
                    var map = await ReservedByPartitionAsync(held, ct).ConfigureAwait(false);
                    map.TryGetValue(key, out reserved);
                    if (reserved <= BigInteger.Zero) return;
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                WarnAdvisoryReserved(action, error);
                return; // can't compute available -> the advisory guard steps aside
            }

            var available = total > reserved ? total - reserved : BigInteger.Zero;
            var amount = SafeBigInt(amountRaw);
            if (amount.HasValue && amount.Value > available)
            {
                throw new VarnirException(
                    VarnirErrorCode.InsufficientBalance,
                    $"{action}: amount {amountRaw} exceeds the available balance of {available} on {network}/{tokenKey}. " +
                    $"Your total is {total}, but {reserved} is committed to your own open resting orders, " +
                    "which would be left unfillable. Cancel an order or reduce the amount. " +
                    "(Advisory: the Varnir.Swap contract still guarantees fund safety regardless.)");
            }
        }
    }
}
