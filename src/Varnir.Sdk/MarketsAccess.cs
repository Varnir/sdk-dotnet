using System.Globalization;

namespace Varnir.Sdk
{
    /// <summary>The fields of a markets-access request (<see cref="MarketsAccess.Message"/>).</summary>
    public sealed class MarketsAccessFields
    {
        /// <summary>The operator's name as the page showed it.</summary>
        public string Operator { get; set; } = string.Empty;

        /// <summary>The tenant id the request is bound to.</summary>
        public string Tenant { get; set; } = string.Empty;

        /// <summary>The requesting identity.</summary>
        public string Identity { get; set; } = string.Empty;

        /// <summary>A one-time nonce.</summary>
        public string Nonce { get; set; } = string.Empty;

        /// <summary>The request time, ms since epoch.</summary>
        public long At { get; set; }
    }

    /// <summary>
    /// The text a user signs (as a Varnir signed message) to join an operator's
    /// prediction markets, or to leave them. One definition for the tenant
    /// gateway (which rebuilds and checks it) and the scanner (which signs it).
    /// </summary>
    public static class MarketsAccess
    {
        /// <summary>The tag line a join starts with.</summary>
        public const string JoinPrefix = "Markets access: join\n";

        /// <summary>The tag line a leave starts with.</summary>
        public const string LeavePrefix = "Markets access: leave\n";

        /// <summary>The message for <paramref name="action"/> (<c>join</c> or <c>leave</c>).</summary>
        public static string Message(MarketsAccessFields fields, string action = "join")
        {
            var words = action == "leave"
                ? LeavePrefix + "Leave " + fields.Operator + " markets: stop showing my activity on its scanner."
                : JoinPrefix + "Join " + fields.Operator + " markets and show my activity on its scanner.";
            return words + "\ntenant: " + fields.Tenant + "\nidentity: " + fields.Identity +
                   "\nnonce: " + fields.Nonce + "\ntime: " + fields.At.ToString(CultureInfo.InvariantCulture);
        }
    }
}
