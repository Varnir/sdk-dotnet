using System;
using System.Globalization;
using System.Text;

namespace Varnir.Sdk
{
    /// <summary>
    /// Signed messages: a person signs a short text with one of their
    /// identity's keys, off-ledger, to prove they hold it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Modelled on EIP-191's <c>personal_sign</c>, with Varnir's name in the
    /// prefix. The prefix is the point: nothing signed as a message can also
    /// parse as a ledger transaction (always starts with <c>{</c>) or an API
    /// request (starts with an HTTP verb), so a signature collected here
    /// cannot be replayed as either. The length is the message's UTF-8
    /// <b>byte</b> length, as EIP-191's is.
    /// </para>
    /// <para>
    /// <b>No cryptography here.</b> Signing and verifying go through
    /// <see cref="Signing.SignPayload"/> / <see cref="Signing.VerifyPayload"/>,
    /// which are Activeledger's; every key type an identity can hold signs.
    /// </para>
    /// </remarks>
    public static class SignedMessages
    {
        /// <summary>The prefix every signed message carries: <c>"\x19Varnir Signed Message:\n"</c>.</summary>
        public const string Prefix = "\u0019Varnir Signed Message:\n";

        /// <summary>The longest message, in UTF-8 bytes.</summary>
        public const int MaxBytes = 2048;

        private static int Utf8Length(string value) => Encoding.UTF8.GetByteCount(value);

        /// <summary>The exact text a signed message's signature covers.</summary>
        public static string Text(string message) =>
            Prefix + Utf8Length(message).ToString(CultureInfo.InvariantCulture) + message;

        /// <summary>Why a message can't be signed, or null when it can.</summary>
        public static string? Problem(string? message)
        {
            if (message is null || message.Trim().Length == 0) return "Enter a message to sign.";
            if (Utf8Length(message) > MaxBytes) return $"A signed message can be at most {MaxBytes} bytes.";
            return null;
        }

        /// <summary>Signs <paramref name="message"/> as a Varnir signed message. Returns the base64 signature.</summary>
        /// <exception cref="ArgumentException">If the message is empty or over <see cref="MaxBytes"/>.</exception>
        public static string Sign(string message, string privateKeyHex)
        {
            var problem = Problem(message);
            if (problem != null) throw new ArgumentException(problem, nameof(message));
            return Signing.SignPayload(Text(message), privateKeyHex);
        }

        /// <summary>
        /// True when <paramref name="signatureBase64"/> is a Varnir signed-message
        /// signature over <paramref name="message"/> by <paramref name="publicKey"/>.
        /// Never throws: anything malformed is false. It says the key signed the
        /// message, nothing more; which identity owns the key is a ledger question.
        /// </summary>
        public static bool Verify(string message, string signatureBase64, string publicKey)
        {
            if (Problem(message) != null || signatureBase64 is null || publicKey is null) return false;
            return Signing.VerifyPayload(Text(message), signatureBase64.Trim(), publicKey.Trim());
        }
    }
}
