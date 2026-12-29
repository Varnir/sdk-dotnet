using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>What <see cref="VarnirClient.LeaveTenantAsync"/> reports.</summary>
    public sealed class TenantLeave
    {
        /// <summary>The leave transaction's umid, or null when there was nothing to leave.</summary>
        public string? Umid { get; }

        /// <summary>True when the ledger said this identity holds no membership record (a resend after a lost reply, or it never joined).</summary>
        public bool AlreadyLeft { get; }

        internal TenantLeave(string? umid, bool alreadyLeft)
        {
            Umid = umid;
            AlreadyLeft = alreadyLeft;
        }
    }

    public sealed partial class VarnirClient
    {
        private static readonly Regex NothingToLeave = new Regex(
            "holds no membership record: there is nothing to leave", RegexOptions.CultureInvariant);

        private static readonly Regex LowerHex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Leaves the tenant this identity joined: clears its membership record
        /// (<c>tm</c>) with Varnir.Tenants <c>leave</c>, signed by this identity's
        /// own live stake-100 owner key and nothing from the tenant, so a user never
        /// needs the tenant's help to leave. Needs the Varnir.Tenants contract id
        /// (<c>tenants</c> in the network config's contracts), which the testnet
        /// config does not carry.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <paramref name="tenantId"/> (optional, 64 lowercase hex) names the tenant as
        /// <c>$r.tenant</c> (read-only): the ledger then refuses unless the record is
        /// that tenant's.
        /// </para>
        /// <para>
        /// Returns <c>AlreadyLeft == false</c> with the umid when the record was
        /// cleared. When the ledger answers that this identity holds no membership
        /// record it returns <c>Umid == null, AlreadyLeft == true</c>: the outcome of a
        /// resend after a lost reply (the first leave committed), and of an identity
        /// that never joined; either way it is not a member now. Any other refusal
        /// throws the usual <see cref="LedgerRejectionException"/>. A committed answer
        /// with no umid is <see cref="VarnirErrorCode.OutcomeUnknown"/>. Bad input and
        /// a missing contract id throw <see cref="VarnirErrorCode.Validation"/> before
        /// anything is signed.
        /// </para>
        /// <para>
        /// Leaving ends the membership record only. It does not clear markets
        /// eligibility, and the tenant's gateway may let the identity join again.
        /// </para>
        /// </remarks>
        public async Task<TenantLeave> LeaveTenantAsync(string? tenantId = null, CancellationToken ct = default)
        {
            if (tenantId != null && !LowerHex64.IsMatch(tenantId))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "leaveTenant: tenantId must be the 64-character lowercase hex id of the tenant master stream.");
            }
            if (tenantId == Identity)
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "leaveTenant: tenantId names this identity, not a tenant master.");
            }
            if (!Config.Contracts.TryGetValue("tenants", out var contract) || string.IsNullOrEmpty(contract))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "leaveTenant needs the Varnir.Tenants contract id, which this network's config does not carry. " +
                    "Pass it in the config's contracts as 'tenants' when constructing the client.");
            }
            RequireKey("leaveTenant");

            // The only input: the contract refuses any other $i or $o, so leaving
            // locks this identity's stream and nothing shared.
            var inputs = new JsonObject();
            inputs.Set("owner", StreamRef(Identity));
            // Read-only (never locked); only when the caller names the tenant.
            var requests = new JsonObject();
            if (tenantId != null) requests.Set("tenant", tenantId);

            var tx = new JsonObject();
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(contract));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "leave");
            tx.Set("$i", inputs);
            tx.Set("$r", requests);
            Transactions.StampExpiry(tx);

            System.Text.Json.JsonElement response;
            try
            {
                response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            }
            catch (LedgerRejectionException rejection) when (NothingToLeave.IsMatch(rejection.Message))
            {
                // Varnir.Tenants runLeave's exact words for "no record at all".
                return new TenantLeave(null, true);
            }
            catch (VarnirException exception)
            {
                // Leaving again after a leave that did land answers AlreadyLeft.
                exception.RepeatSafe(true);
                throw;
            }

            var umid = Json.Str(response, "$umid");
            if (umid is null)
            {
                throw new VarnirException(
                    VarnirErrorCode.OutcomeUnknown,
                    "The ledger accepted the leave but returned no transaction id to track it by.");
            }
            return new TenantLeave(umid, false);
        }
    }
}
