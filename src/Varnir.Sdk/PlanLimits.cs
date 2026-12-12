using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Varnir.Sdk
{
    /// <summary>A plan-limit refusal, as every gate answers it (HTTP 403, <c>code: plan_limit</c>).</summary>
    public sealed class PlanLimitRefusal
    {
        /// <summary>Always <c>plan_limit</c>.</summary>
        public string Code => "plan_limit";

        /// <summary>The limit: <c>standardWallets</c>, <c>advancedWallets</c>, <c>pendingInvoices</c>, <c>openOrders</c> or <c>csvExport</c>.</summary>
        public string Limit { get; }

        /// <summary>The plan's registry id.</summary>
        public string PlanId { get; }

        /// <summary>The plan's display name, at most 60 characters ("current" for an unknown plan with no name).</summary>
        public string PlanName { get; }

        /// <summary>How many the identity already has.</summary>
        public double Count { get; }

        /// <summary>The cap.</summary>
        public double Cap { get; }

        /// <summary>Set for a per-network wallet cap.</summary>
        public string? Network { get; }

        /// <summary>The account is already PAST the wallet cap, not at it.</summary>
        public bool Over { get; }

        /// <summary>The plan couldn't be read, so Free's limits were applied.</summary>
        public bool Stale { get; }

        /// <summary>A neutral sentence (no prices, no upgrade wording), rebuilt locally rather than trusting the server's words.</summary>
        public string Error { get; }

        internal PlanLimitRefusal(
            string limit, string planId, string planName, double count, double cap,
            string? network, bool over, bool stale)
        {
            Limit = limit;
            PlanId = planId;
            PlanName = planName;
            Count = count;
            Cap = cap;
            Network = network;
            Over = over;
            Stale = stale;
            Error = PlanLimits.Message(this);
        }
    }

    /// <summary>
    /// Plan limits as the SDK needs them: reading a refusal and the one
    /// network-aware Advanced-wallet check. The plan table itself lives in
    /// <c>@varnir/plan-limits</c> and is not duplicated here.
    /// </summary>
    public static class PlanLimits
    {
        private static readonly string[] LimitNames =
            { "standardWallets", "advancedWallets", "pendingInvoices", "openOrders", "csvExport" };

        private static readonly Dictionary<string, string> BuiltInNames = new Dictionary<string, string>
        {
            ["free"] = "Free",
            ["lite"] = "Lite",
            ["hobbyist"] = "Hobbyist",
            ["trader"] = "Trader",
            ["enterprise"] = "Enterprise",
        };

        // @varnir/plan-limits MPC_ENABLED and ADVANCED_FAMILIES. Data, not
        // logic: change them with the reference.
        private static bool MpcEnabled(string environment) => environment == "testnet";

        private static bool AdvancedFamilyOffered(string? family) =>
            family == "evm" || family == "tron" || family == "bitcoin";

        /// <summary>
        /// Whether Advanced (MPC) wallets are offered on <paramref name="networkCode"/>
        /// in <paramref name="environment"/> (<c>testnet</c> or <c>production</c>).
        /// A network the registry does not know is refused.
        /// </summary>
        public static bool AdvancedOfferedOn(string networkCode, string environment) =>
            (environment == "testnet" || environment == "production") && MpcEnabled(environment) &&
            AdvancedFamilyOffered(Networks.NetworkFamily(networkCode));

        private static string Plural(double n, string one, string many) =>
            n.ToString("0.##########", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

        internal static string Message(PlanLimitRefusal refusal)
        {
            if (refusal.Stale)
            {
                return "This account's plan couldn't be checked just now, so the Free plan's limits were applied. Try again shortly.";
            }
            var plan = "The " + refusal.PlanName + " plan";
            var where = refusal.Network != null ? " on " + refusal.Network.ToUpperInvariant() : string.Empty;
            var count = refusal.Count.ToString("0.##########", CultureInfo.InvariantCulture);
            if (refusal.Over && (refusal.Limit == "standardWallets" || refusal.Limit == "advancedWallets"))
            {
                var kind = refusal.Limit == "standardWallets" ? "Standard" : "Advanced";
                return plan + " allows " + Plural(refusal.Cap, kind + " wallet", kind + " wallets") + where +
                       ", and this account has " + count +
                       ". New wallets, invoices and orders are paused while it has more than that. Deposits and withdrawals keep working.";
            }
            switch (refusal.Limit)
            {
                case "pendingInvoices":
                    return plan + " allows " + Plural(refusal.Cap, "pending invoice", "pending invoices") +
                           ", and this account has " + count +
                           ". An invoice stops counting once it is paid, cancelled or expired.";
                case "openOrders":
                    return plan + " allows " + Plural(refusal.Cap, "open order", "open orders") +
                           " on the book, and this account has " + count +
                           ". Cancel one, or wait for one to fill or expire.";
                case "standardWallets":
                    return plan + " allows " + Plural(refusal.Cap, "Standard wallet", "Standard wallets") + where +
                           ", and this account has " + count + ".";
                case "advancedWallets":
                    return refusal.Cap == 0
                        ? "Advanced (MPC-TSS) wallets are not included in the " + refusal.PlanName + " plan."
                        : plan + " allows " + Plural(refusal.Cap, "Advanced wallet", "Advanced wallets") + where +
                          ", and this account has " + count + ".";
                default:
                    return "CSV export is not included in the " + refusal.PlanName + " plan.";
            }
        }

        /// <summary>A <c>plan_limit</c> refusal out of any parsed response body, or null.</summary>
        public static PlanLimitRefusal? Parse(JsonElement body)
        {
            if (body.ValueKind != JsonValueKind.Object) return null;
            if (Json.StrictStr(body, "code") != "plan_limit") return null;
            var limit = Json.StrictStr(body, "limit");
            if (limit is null || Array.IndexOf(LimitNames, limit) < 0) return null;
            var planId = Json.StrictStr(body, "planId");
            if (planId is null) return null;
            if (!body.TryGetProperty("count", out var count) || count.ValueKind != JsonValueKind.Number) return null;
            if (!body.TryGetProperty("cap", out var cap) || cap.ValueKind != JsonValueKind.Number) return null;

            var name = Json.StrictStr(body, "planName");
            if (name != null && name.Length > 60) name = name.Substring(0, 60);
            if (name is null) BuiltInNames.TryGetValue(planId, out name);

            return new PlanLimitRefusal(
                limit, planId, name ?? "current", count.GetDouble(), cap.GetDouble(),
                Json.StrictStr(body, "network"),
                body.TryGetProperty("over", out var over) && over.ValueKind == JsonValueKind.True,
                body.TryGetProperty("stale", out var stale) && stale.ValueKind == JsonValueKind.True);
        }
    }
}
