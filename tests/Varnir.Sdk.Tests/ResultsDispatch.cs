using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Maps a <c>results.json</c> case's <c>method</c> and JSON <c>args</c> onto
    /// this SDK's call, and its return value (or exception) back onto the JSON
    /// shape the reference serialised. A method with no entry here fails its
    /// case: there is no skip list.
    /// </summary>
    internal static class ResultsDispatch
    {
        internal static async Task<JsonNode?> Call(VarnirClient client, string method, List<JsonElement> args)
        {
            switch (method)
            {
                case "getBalances":
                    return new JsonArray(
                        (await client.GetBalancesAsync()).Select(b => (JsonNode?)BalanceJson(b)).ToArray());

                case "transferOnLedger":
                {
                    var o = args[0];
                    return SendJson(await client.TransferOnLedgerAsync(
                        Str(o, "chain")!, Str(o, "amount")!, Str(o, "to")!));
                }

                case "send":
                {
                    var o = args[0];
                    return SendJson(await client.SendAsync(Str(o, "chain")!, Str(o, "amount")!, Str(o, "to")));
                }

                case "getTransferHold":
                    return HoldJson(await client.GetTransferHoldAsync(args[0].GetString()!));

                case "getWithdrawalHoldSetting":
                {
                    var s = await client.GetWithdrawalHoldSettingAsync();
                    return new JsonObject
                    {
                        ["enabled"] = s.Enabled,
                        ["disableAt"] = s.DisableAt,
                        ["configured"] = s.Configured,
                        ["known"] = new JsonArray(s.Known.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
                    };
                }

                case "speedUpTransfer":
                {
                    var r = await client.SpeedUpTransferAsync(args[0].GetString()!, args[1].GetString()!);
                    return new JsonObject { ["umid"] = r.Umid, ["released"] = r.Released, ["attemptsLeft"] = r.AttemptsLeft };
                }

                case "cancelHeldTransfer":
                    return new JsonObject { ["umid"] = await client.CancelHeldTransferAsync(args[0].GetString()!) };

                case "setWithdrawalHold":
                {
                    var r = await client.SetWithdrawalHoldAsync(args[0].GetBoolean());
                    return new JsonObject { ["umid"] = r.Umid, ["effectiveAt"] = r.EffectiveAt };
                }

                case "learnKnownAddresses":
                {
                    var signs = args[0].EnumerateArray().Select(a => a.GetString()!).ToList();
                    List<string>? umids = null;
                    if (args.Count > 1 && args[1].TryGetProperty("ledgerTransferUmids", out var u))
                    {
                        umids = u.EnumerateArray().Select(a => a.GetString()!).ToList();
                    }
                    var r = await client.LearnKnownAddressesAsync(signs, umids);
                    return new JsonObject
                    {
                        ["umid"] = r.Umid,
                        ["umids"] = new JsonArray(r.Umids.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                        ["added"] = r.Added,
                    };
                }

                case "waitForTransfer":
                {
                    var interval = args[1].GetProperty("intervalMs").GetInt32();
                    JsonElement receipt;
                    if (args[0].ValueKind == JsonValueKind.String)
                    {
                        receipt = await client.WaitForTransferAsync(args[0].GetString()!, intervalMs: interval);
                    }
                    else
                    {
                        TransferHold? hold = null;
                        if (args[0].TryGetProperty("hold", out var h)) hold = WithdrawalHold.Parse(h);
                        receipt = await client.WaitForTransferAsync(
                            args[0].GetProperty("umid").GetString()!, hold, intervalMs: interval);
                    }
                    return JsonNode.Parse(receipt.GetRawText());
                }

                case "leaveTenant":
                {
                    var tenantId = args.Count > 0 ? Str(args[0], "tenantId") : null;
                    var left = await client.LeaveTenantAsync(tenantId);
                    return new JsonObject { ["umid"] = left.Umid, ["alreadyLeft"] = left.AlreadyLeft };
                }

                case "quoteWalletCheck":
                {
                    var o = args.Count > 0 ? args[0] : default;
                    var options = new QuoteWalletCheckOptions();
                    if (Str(o, "depth") != null) options.Depth = Str(o, "depth")!;
                    if (Str(o, "size") != null) options.Size = Str(o, "size")!;
                    options.Multisig = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("multisig", out var m) && m.GetBoolean();
                    options.Premium = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("premium", out var p) && p.GetBoolean();
                    return QuoteJson(await client.QuoteWalletCheckAsync(options));
                }

                case "listWalletChecks":
                {
                    var o = args.Count > 0 ? args[0] : default;
                    var limit = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("limit", out var l) ? l.GetInt32() : 20;
                    var page = await client.ListWalletChecksAsync(limit, Str(o, "cursor"));
                    return new JsonObject
                    {
                        ["items"] = new JsonArray(page.Items.Select(i => (JsonNode?)new JsonObject
                        {
                            ["id"] = i.Id, ["chain"] = i.Chain, ["address"] = i.Address, ["depth"] = i.Depth,
                            ["requestedDepth"] = i.RequestedDepth, ["score"] = i.Score, ["band"] = i.Band,
                            ["credits"] = i.Credits, ["free"] = i.Free, ["cached"] = i.Cached, ["shared"] = i.Shared,
                            ["status"] = i.Status, ["checkedAt"] = i.CheckedAt, ["createdAt"] = i.CreatedAt,
                        }).ToArray()),
                        ["nextCursor"] = page.NextCursor,
                    };
                }

                case "getWalletCheck":
                {
                    var result = await client.GetWalletCheckAsync(args[0].GetString()!);
                    return result is null ? null : new JsonObject
                    {
                        ["id"] = result.Id, ["score"] = result.Score, ["band"] = result.Band, ["cached"] = result.Cached,
                        ["older"] = result.Older, ["checkedAt"] = result.CheckedAt, ["depth"] = result.Depth,
                        ["requestedDepth"] = result.RequestedDepth, ["price"] = result.Price, ["charged"] = result.Charged,
                        ["free"] = result.Free, ["chargePending"] = result.ChargePending, ["verified"] = result.Verified,
                        ["disclaimer"] = result.Disclaimer, ["shared"] = result.Shared,
                    };
                }

                case "shareWalletCheck":
                {
                    var share = await client.ShareWalletCheckAsync(args[0].GetString()!);
                    return new JsonObject { ["id"] = share.Id, ["token"] = share.Token, ["url"] = share.Url, ["sharedAt"] = share.SharedAt };
                }

                case "revokeWalletCheckShare":
                    await client.RevokeWalletCheckShareAsync(args[0].GetString()!);
                    return null;

                default:
                    throw new InvalidOperationException(
                        $"results.json records '{method}' and nothing in ResultsDispatch drives it.");
            }
        }

        private static string? Str(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        internal static JsonNode? HoldJson(TransferHold? hold) =>
            hold is null
                ? null
                : new JsonObject
                {
                    ["id"] = hold.Id,
                    ["until"] = hold.Until,
                    ["state"] = hold.State,
                    ["reason"] = hold.Reason,
                    ["emailed"] = hold.Emailed,
                    ["kind"] = hold.Kind,
                    ["attemptsLeft"] = hold.AttemptsLeft,
                };

        private static JsonNode SendJson(SendResult r)
        {
            var o = new JsonObject { ["umid"] = r.Umid };
            if (r.SettledOn != null) o["settledOn"] = r.SettledOn;
            if (r.Speed.HasValue) o["speed"] = PayoutSpeeds.ToWire(r.Speed.Value);
            if (r.SpeedRecorded.HasValue) o["speedRecorded"] = r.SpeedRecorded.Value;
            if (r.Hold != null) o["hold"] = HoldJson(r.Hold);
            return o;
        }

        private static JsonNode BalanceJson(VarnirBalance b) => new JsonObject
        {
            ["chain"] = b.Chain,
            ["token"] = b.IsNative ? null : b.Token,
            ["symbol"] = b.Symbol,
            ["raw"] = b.Raw,
            ["amount"] = b.Amount,
            ["decimals"] = b.Decimals,
            ["reserved"] = b.Reserved,
            ["available"] = b.Available,
            ["reservedKnown"] = b.ReservedKnown,
            ["held"] = b.Held,
        };

        internal static JsonNode QuoteJson(WalletCheckQuote q) => new JsonObject
        {
            ["depth"] = q.Depth, ["size"] = q.Size, ["multisig"] = q.Multisig, ["premium"] = q.Premium,
            ["service"] = q.Service,
            ["priceKeys"] = new JsonArray(q.PriceKeys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
            ["breakdown"] = new JsonArray(q.Breakdown.Select(b => (JsonNode?)new JsonObject { ["key"] = b.Key, ["credits"] = b.Value }).ToArray()),
            ["price"] = q.Price, ["cap"] = q.Cap, ["ref"] = q.Ref, ["notAfter"] = q.NotAfter, ["holdMs"] = q.HoldMs,
            ["freeEligible"] = q.FreeEligible, ["freeReason"] = q.FreeReason, ["freeNextAt"] = q.FreeNextAt,
            ["disclaimer"] = q.Disclaimer,
        };

        internal static JsonObject ErrorOf(VarnirException e)
        {
            var o = new JsonObject
            {
                ["code"] = ErrorCodes.ToWire(e.Code),
                ["message"] = e.Message,
            };
            if (e is WalletCheckException w)
            {
                o["retry"] = w.Retry;
                if (w.ServerCode != null) o["serverCode"] = w.ServerCode;
                if (w.Status.HasValue) o["status"] = w.Status.Value;
                if (w.RetryAfterMs.HasValue) o["retryAfterMs"] = w.RetryAfterMs.Value;
                if (w.Reasons.Count > 0 || w.Code == VarnirErrorCode.UploadRejected)
                {
                    o["reasons"] = new JsonArray(w.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
                }
            }
            return o;
        }
    }
}
