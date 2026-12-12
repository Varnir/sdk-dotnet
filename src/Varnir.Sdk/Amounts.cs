using System;
using System.Text.RegularExpressions;

namespace Varnir.Sdk
{
    /// <summary>
    /// Amount encoding: decimal strings in, raw integer strings out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A faithful port of <c>toRawAmount</c> / <c>fromRawAmount</c> in
    /// the TypeScript SDK's <c>src/networks.ts</c>. See the SDK core contract,
    /// section 4.
    /// </para>
    /// <para>
    /// <b>No floating point appears anywhere in this file, and none ever
    /// should.</b> A <see cref="double"/> cannot hold 18 decimal places - at wei
    /// scale the rounding error is whole tokens - so the money path is
    /// <see cref="string"/> only. There is deliberately no overload taking a
    /// <see cref="double"/> or a <see cref="decimal"/>: an API that accepts one
    /// invites a caller to lose precision before this code is ever reached.
    /// </para>
    /// <para>
    /// Three behaviours look like strictness for its own sake and are not. Each
    /// is copied from the reference implementation, and the shared golden
    /// vectors pin all three:
    /// </para>
    /// <list type="number">
    /// <item><description><b>Amounts are non-negative.</b> A negative amount is
    /// a direction, and direction is which way a transfer goes, never a sign on
    /// the number.</description></item>
    /// <item><description><b>Excess precision is an error, even when the extra
    /// digits are zeros.</b> <c>"1.0000001"</c> at 6 decimals is refused rather
    /// than truncated, because truncating moves a different amount than the
    /// caller wrote.</description></item>
    /// <item><description><b>An amount that rounds to zero is refused.</b>
    /// <c>"0.1"</c> at 0 decimals would otherwise become a transfer of nothing
    /// that looks like it succeeded.</description></item>
    /// </list>
    /// </remarks>
    public static class Amounts
    {
        private static readonly Regex PlainDecimal = new Regex(@"^\d*(\.\d*)?$", RegexOptions.Compiled);
        private static readonly Regex Digits = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex LeadingZeros = new Regex(@"^0+(?=\d)", RegexOptions.Compiled);

        /// <summary>
        /// <c>"1.5"</c> at 6 decimals becomes <c>"1500000"</c>.
        /// </summary>
        /// <remarks>
        /// Pure string arithmetic: the point is removed and the fraction padded,
        /// never multiplied by <c>10^decimals</c> as a floating-point value.
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// For a negative or malformed amount, for more precision than the asset
        /// can represent, or for an amount that would round to zero.
        /// </exception>
        public static string ToRaw(string amount, int decimals)
        {
            if (amount is null) throw new ArgumentNullException(nameof(amount));

            var trimmed = amount.Trim();
            if (trimmed.Length == 0 || trimmed == "." || !PlainDecimal.IsMatch(trimmed))
            {
                throw new ArgumentException(
                    $"'{trimmed}' is not a plain non-negative decimal amount.", nameof(amount));
            }

            var point = trimmed.IndexOf('.');
            var whole = point >= 0 ? trimmed.Substring(0, point) : trimmed;
            var fraction = point >= 0 ? trimmed.Substring(point + 1) : string.Empty;

            if (fraction.Length > decimals)
            {
                throw new ArgumentException(
                    $"Amount '{trimmed}' has more than {decimals} decimal places, " +
                    "which this asset can't represent.", nameof(amount));
            }

            var padded = (whole.Length == 0 ? "0" : whole) + fraction.PadRight(decimals, '0');
            var raw = LeadingZeros.Replace(padded, string.Empty);

            if (raw == "0")
            {
                throw new ArgumentException($"Amount '{trimmed}' rounds to zero.", nameof(amount));
            }

            return raw;
        }

        /// <summary>
        /// <c>"1500000"</c> at 6 decimals becomes <c>"1.5"</c>.
        /// </summary>
        /// <remarks>
        /// The inverse of <see cref="ToRaw"/>, with one deliberate asymmetry: a
        /// value that is not a plain digit string is <b>returned unchanged</b>
        /// rather than throwing. This is display-side, and a caller rendering a
        /// balance would rather show whatever the ledger said than crash a page
        /// over one unexpected field.
        /// </remarks>
        public static string FromRaw(string raw, int decimals)
        {
            if (raw is null) throw new ArgumentNullException(nameof(raw));
            if (!Digits.IsMatch(raw)) return raw;

            if (decimals == 0)
            {
                var stripped = raw.TrimStart('0');
                return stripped.Length == 0 ? "0" : stripped;
            }

            var padded = raw.PadLeft(decimals + 1, '0');
            var whole = padded.Substring(0, padded.Length - decimals);
            if (whole.Length == 0) whole = "0";
            var fraction = padded.Substring(padded.Length - decimals).TrimEnd('0');

            return fraction.Length == 0 ? whole : whole + "." + fraction;
        }
    }
}
