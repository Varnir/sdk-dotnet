using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Varnir.Sdk
{
    /// <summary>
    /// Verifying a Varnir webhook delivery - for the RECEIVER, which holds
    /// only the webhook signing secret (<see cref="VarnirClient.GetWebhookSettingsAsync"/>),
    /// not a client or a key. Nothing here needs a <see cref="VarnirClient"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scheme (the sender is the scanner's <c>webhook-security.ts</c>):
    /// </para>
    /// <code>
    /// X-Varnir-Timestamp: &lt;unix seconds&gt;
    /// X-Varnir-Signature: v1=&lt;lowercase hex HMAC-SHA256&gt;
    /// </code>
    /// <para>
    /// The HMAC is over the bytes of <c>"{timestamp}."</c> followed by the raw
    /// body, keyed with the secret's UTF-8 bytes. Signing the timestamp is
    /// what stops replay: a captured delivery re-sent later has a stale
    /// timestamp, and changing the timestamp breaks the signature. Receivers
    /// allow <see cref="ToleranceSeconds"/> either side of their own clock.
    /// </para>
    /// <para>
    /// <c>v1=</c> versions the scheme. The pre-timestamp scheme sent a bare
    /// hex HMAC of the body alone; this verifier refuses it rather than
    /// accepting an unstamped (replayable) delivery.
    /// </para>
    /// <para>
    /// HMAC-SHA256 is the platform's own
    /// (<see cref="HMACSHA256"/>); Varnir implements no cryptography here.
    /// </para>
    /// </remarks>
    public static class Webhooks
    {
        /// <summary>The delivery's unix-seconds timestamp header (lowercase; HTTP header names are case-insensitive).</summary>
        public const string TimestampHeader = "x-varnir-timestamp";

        /// <summary>The delivery's <c>v1=&lt;hex&gt;</c> signature header (lowercase; HTTP header names are case-insensitive).</summary>
        public const string SignatureHeader = "x-varnir-signature";

        /// <summary>How far, in seconds, a delivery's timestamp may be from the receiver's clock, either way.</summary>
        public const int ToleranceSeconds = 300;

        private const string SignaturePrefix = "v1=";

        /// <summary>
        /// Whether a webhook delivery really came from Varnir, recently.
        /// <b>Verify against the RAW body exactly as received, before parsing
        /// any JSON</b> - a re-serialised parse will not match - and reject the
        /// delivery (do not process it) when this returns false.
        /// </summary>
        /// <remarks>
        /// Returns false, never throws, for: a missing secret, timestamp or
        /// signature; a signature without the <c>v1=</c> prefix; a timestamp
        /// that is not a whole number of seconds (digits only); a timestamp
        /// more than <paramref name="toleranceSeconds"/> in the past OR the
        /// future (the boundary itself is allowed); and a signature that does
        /// not match. The comparison is constant-time, and accepts upper-case
        /// hex from a lenient sender.
        /// </remarks>
        /// <param name="secret">The webhook signing secret, exactly as Varnir issued it.</param>
        /// <param name="body">The request body EXACTLY as received, as text. Prefer the byte overload when you have the bytes.</param>
        /// <param name="timestamp">The <c>X-Varnir-Timestamp</c> header value.</param>
        /// <param name="signature">The <c>X-Varnir-Signature</c> header value.</param>
        /// <param name="toleranceSeconds">Allowed clock difference either way. Default <see cref="ToleranceSeconds"/> (300).</param>
        /// <param name="now">The receiver's current time. Default <see cref="DateTimeOffset.UtcNow"/>; injectable for tests.</param>
        public static bool VerifySignature(
            string? secret,
            string? body,
            string? timestamp,
            string? signature,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null)
        {
            if (body is null) return false;
            return Verify(secret, Encoding.UTF8.GetBytes(body), timestamp, signature, toleranceSeconds, now);
        }

        /// <summary>
        /// <see cref="VerifySignature(string, string, string, string, int, Nullable{DateTimeOffset})"/>
        /// over the raw body BYTES, which are hashed as-is and never decoded -
        /// decoding would silently rewrite bytes that are not valid UTF-8, and
        /// the HMAC would stop matching.
        /// </summary>
        /// <param name="secret">The webhook signing secret, exactly as Varnir issued it.</param>
        /// <param name="body">The request body EXACTLY as received, before any JSON parsing.</param>
        /// <param name="timestamp">The <c>X-Varnir-Timestamp</c> header value.</param>
        /// <param name="signature">The <c>X-Varnir-Signature</c> header value.</param>
        /// <param name="toleranceSeconds">Allowed clock difference either way. Default <see cref="ToleranceSeconds"/> (300).</param>
        /// <param name="now">The receiver's current time. Default <see cref="DateTimeOffset.UtcNow"/>; injectable for tests.</param>
        public static bool VerifySignature(
            string? secret,
            byte[]? body,
            string? timestamp,
            string? signature,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null) =>
            Verify(secret, body, timestamp, signature, toleranceSeconds, now);

        /// <summary>
        /// <see cref="VerifySignature(string, byte[], string, string, int, Nullable{DateTimeOffset})"/>,
        /// reading <c>X-Varnir-Timestamp</c> and <c>X-Varnir-Signature</c> out
        /// of <see cref="HttpHeaders"/> (case-insensitive). A header that
        /// arrives more than once is treated as missing. Pass the RAW body,
        /// before any JSON parsing, and reject the delivery on false.
        /// </summary>
        /// <remarks>
        /// In ASP.NET Core, read the two values from <c>Request.Headers</c>
        /// yourself and call <see cref="VerifySignature(string, byte[], string, string, int, Nullable{DateTimeOffset})"/>,
        /// or pass the headers as a dictionary to the other overload.
        /// </remarks>
        public static bool VerifyRequest(
            string? secret,
            byte[]? rawBody,
            HttpHeaders? headers,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null) =>
            Verify(secret, rawBody, HeaderValue(headers, TimestampHeader),
                HeaderValue(headers, SignatureHeader), toleranceSeconds, now);

        /// <summary>The text-body form of <see cref="VerifyRequest(string, byte[], HttpHeaders, int, Nullable{DateTimeOffset})"/>.</summary>
        public static bool VerifyRequest(
            string? secret,
            string? rawBody,
            HttpHeaders? headers,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null) =>
            VerifySignature(secret, rawBody, HeaderValue(headers, TimestampHeader),
                HeaderValue(headers, SignatureHeader), toleranceSeconds, now);

        /// <summary>
        /// <see cref="VerifySignature(string, byte[], string, string, int, Nullable{DateTimeOffset})"/>,
        /// reading the two headers out of name/value pairs (a
        /// <c>Dictionary&lt;string, string&gt;</c>, say), matching names
        /// case-insensitively. A name present more than once (in any casing) is
        /// treated as missing. Pass the RAW body, before any JSON parsing, and
        /// reject the delivery on false.
        /// </summary>
        public static bool VerifyRequest(
            string? secret,
            byte[]? rawBody,
            IEnumerable<KeyValuePair<string, string>>? headers,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null) =>
            Verify(secret, rawBody, HeaderValue(headers, TimestampHeader),
                HeaderValue(headers, SignatureHeader), toleranceSeconds, now);

        /// <summary>The text-body form of <see cref="VerifyRequest(string, byte[], IEnumerable{KeyValuePair{string, string}}, int, Nullable{DateTimeOffset})"/>.</summary>
        public static bool VerifyRequest(
            string? secret,
            string? rawBody,
            IEnumerable<KeyValuePair<string, string>>? headers,
            int toleranceSeconds = ToleranceSeconds,
            DateTimeOffset? now = null) =>
            VerifySignature(secret, rawBody, HeaderValue(headers, TimestampHeader),
                HeaderValue(headers, SignatureHeader), toleranceSeconds, now);

        private static bool Verify(
            string? secret,
            byte[]? body,
            string? timestamp,
            string? signature,
            int toleranceSeconds,
            DateTimeOffset? now)
        {
            try
            {
                if (secret is null || secret.Length == 0 || body is null) return false;
                if (timestamp is null || signature is null) return false;

                // Unix seconds: ASCII digits only - no sign, fraction, exponent
                // or inner whitespace. (Not \d, which in .NET matches every
                // Unicode digit.)
                var stamp = timestamp.Trim();
                if (stamp.Length == 0 || stamp.Length > 15) return false;
                foreach (var c in stamp)
                {
                    if (c < '0' || c > '9') return false;
                }
                var stampSeconds = long.Parse(stamp, NumberStyles.None, CultureInfo.InvariantCulture);
                var nowSeconds = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
                if (Math.Abs(nowSeconds - stampSeconds) > toleranceSeconds) return false;

                var presented = signature.Trim();
                if (!presented.StartsWith(SignaturePrefix, StringComparison.Ordinal)) return false;
                var presentedHex = presented.Substring(SignaturePrefix.Length).ToLowerInvariant();
                if (presentedHex.Length != 64) return false;
                foreach (var c in presentedHex)
                {
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
                }

                // `{timestamp}.` followed by the body's own bytes, as-is.
                var prefix = Encoding.UTF8.GetBytes(stamp + ".");
                var message = new byte[prefix.Length + body.Length];
                Buffer.BlockCopy(prefix, 0, message, 0, prefix.Length);
                Buffer.BlockCopy(body, 0, message, prefix.Length, body.Length);

                byte[] mac;
                using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)))
                {
                    mac = hmac.ComputeHash(message);
                }

                var expected = new StringBuilder(mac.Length * 2);
                foreach (var b in mac) expected.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return ConstantTimeEquals(expected.ToString(), presentedHex);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string? HeaderValue(HttpHeaders? headers, string name)
        {
            if (headers is null) return null;
            try
            {
                if (!headers.TryGetValues(name, out var values)) return null;
                var list = values.ToList();
                return list.Count == 1 ? list[0] : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string? HeaderValue(IEnumerable<KeyValuePair<string, string>>? headers, string name)
        {
            if (headers is null) return null;
            string? found = null;
            var count = 0;
            foreach (var pair in headers)
            {
                if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
                found = pair.Value;
                count++;
            }
            return count == 1 ? found : null;
        }

        /// <summary>
        /// Compares two equal-length strings without an early exit, so the
        /// time taken says nothing about how many leading characters matched.
        /// The length is not secret (a SHA-256 hex digest is always 64
        /// characters), so a length mismatch may return early.
        /// </summary>
        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            var difference = 0;
            for (var i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }
    }
}
