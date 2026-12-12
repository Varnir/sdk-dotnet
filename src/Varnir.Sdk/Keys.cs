using System;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;

namespace Varnir.Sdk
{
    /// <summary>
    /// How a key is encoded as a string, and which primitive that encoding selects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This class deliberately implements no cryptography.</b> Post-quantum
    /// signing comes from Activeledger's <c>KeyPair</c>; the classical half is
    /// <see cref="Signing"/>. What lives here is only the Varnir-specific part.
    /// </para>
    /// <para>Key strings, from the TypeScript SDK's <c>src/pq-keys.ts</c>:</para>
    /// <list type="bullet">
    /// <item><description>classical - <c>0x</c>-prefixed hex, and the default when
    /// nothing else matches</description></item>
    /// <item><description>post-quantum -
    /// <c>&lt;type&gt;:&lt;base64 secretKey&gt;:&lt;base64 publicKey&gt;</c></description></item>
    /// </list>
    /// <para>
    /// The tag prefix is load-bearing: it is how a key announces its own
    /// primitive, so a key can be stored and passed around as one opaque string
    /// without a second field saying what it is. An untagged key is secp256k1 by
    /// definition, which is what keeps every pre-existing <c>0x</c> key working
    /// unchanged.
    /// </para>
    /// </remarks>
    public static class Keys
    {
        /// <summary>The wire string for classical keys.</summary>
        public const string Secp256k1 = "secp256k1";

        /// <summary>The wire string for Falcon-512 keys.</summary>
        public const string Falcon512 = "falcon-512";

        /// <summary>The wire string for ML-DSA-65 keys.</summary>
        public const string MlDsa65 = "ml-dsa-65";

        /// <summary>The tagged post-quantum types, in the order a key string is tested against.</summary>
        public static readonly string[] PostQuantumKeyTypes = { Falcon512, MlDsa65 };

        /// <summary>
        /// Appended to the public key before hashing. It is the stream LABEL the
        /// onboarding transaction uses, and it is part of the preimage - hashing
        /// the bare key gives a different, wrong id.
        /// </summary>
        public const string IdentityStreamName = "identity";

        /// <summary>
        /// Which primitive a key string selects.
        /// </summary>
        /// <remarks>
        /// Works on either half - a private or a public key - because both carry
        /// the same tag. Anything untagged is <see cref="Secp256k1"/>, which is
        /// what keeps a pre-existing <c>0x</c> hex key resolving correctly.
        /// </remarks>
        public static string KeyTypeOf(string key)
        {
            if (key is null) throw new ArgumentNullException(nameof(key));
            foreach (var candidate in PostQuantumKeyTypes)
            {
                if (key.StartsWith(candidate + ":", StringComparison.Ordinal)) return candidate;
            }
            return Secp256k1;
        }

        /// <summary>Whether a key string names a post-quantum primitive.</summary>
        public static bool IsPostQuantum(string key) => KeyTypeOf(key) != Secp256k1;

        /// <summary>
        /// The two halves carried inside a post-quantum private key.
        /// </summary>
        /// <remarks>
        /// A post-quantum private key is encoded
        /// <c>&lt;type&gt;:&lt;base64 secret&gt;:&lt;base64 public&gt;</c> and carries BOTH
        /// halves precisely so this is possible without re-deriving the public
        /// one — which for Falcon is not a cheap operation, and for a key
        /// restored from backup is not possible at all.
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// The value is not a post-quantum private key carrying both halves —
        /// most often because it is a public key, which looks similar and has
        /// one section fewer.
        /// </exception>
        public static (string Type, string Secret, string Public) SplitPostQuantumPrivateKey(string privateKey)
        {
            var type = KeyTypeOf(privateKey);
            if (type == Secp256k1)
            {
                throw new ArgumentException(
                    "not a post-quantum private key - it carries no type tag.", nameof(privateKey));
            }

            var parts = privateKey.Substring(type.Length + 1).Split(':');
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                throw new ArgumentException(
                    $"a {type} private key must be encoded " +
                    $"'{type}:<base64 secretKey>:<base64 publicKey>'. Got a value that does " +
                    "not carry both halves - it may be a public key, or a key from an older " +
                    "encoding.", nameof(privateKey));
            }

            return (type, parts[0], parts[1]);
        }

        /// <summary>
        /// The public half of a post-quantum private key, tagged as this SDK
        /// passes it around.
        /// </summary>
        public static string PublicKeyOfPostQuantumPrivateKey(string privateKey)
        {
            var (type, _, publicKey) = SplitPostQuantumPrivateKey(privateKey);
            return $"{type}:{publicKey}";
        }

        /// <summary>
        /// The form the LEDGER stores, which is not always the form you hold.
        /// </summary>
        /// <remarks>
        /// A post-quantum public key is handled tagged
        /// (<c>falcon-512:AAAA...</c>) so a single string says what it is, but the
        /// ledger's <c>meta.authorities[]</c> stores the bare base64. Comparing
        /// one against the other finds nothing, and "this key is not an
        /// authority" is a confusing way to be told you compared the wrong
        /// representations.
        /// </remarks>
        public static string OnWirePublicKey(string publicKey)
        {
            var tag = KeyTypeOf(publicKey);
            return tag == Secp256k1 ? publicKey : publicKey.Substring(tag.Length + 1);
        }

        /// <summary>
        /// Whether two public keys are the same key, across representations.
        /// </summary>
        /// <remarks>
        /// Exact match first, then a tolerance for hex case and a <c>0x</c>
        /// prefix - and <b>never</b> a case-fold of base64, because base64 is
        /// case-sensitive and two different post-quantum keys can differ only in
        /// case. This project made that mistake in four separate files before the
        /// comparison was centralised.
        /// </remarks>
        public static bool SamePublicKey(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;

            var left = OnWirePublicKey(a!);
            var right = OnWirePublicKey(b!);
            if (string.Equals(left, right, StringComparison.Ordinal)) return true;

            // Hex-only tolerance. If either side is post-quantum, stop here: the
            // comparison below would be a case-fold of base64.
            if (KeyTypeOf(a!) != Secp256k1 || KeyTypeOf(b!) != Secp256k1) return false;

            return string.Equals(NormaliseHex(left), NormaliseHex(right), StringComparison.Ordinal);
        }

        private static string NormaliseHex(string value)
        {
            var stripped = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? value.Substring(2)
                : value;
            return stripped.ToLowerInvariant();
        }

        /// <summary>
        /// The identity stream id derived from a public key.
        /// </summary>
        /// <remarks>
        /// <para>
        /// An identity's id IS <c>sha256(onWirePublicKey + "identity")</c> - which
        /// is why a caller can prove ownership by signing with that key alone,
        /// with no lookup, and why onboarding is idempotent: the id is computable
        /// before any transaction exists.
        /// </para>
        /// <para>
        /// Two details that are easy to get wrong and silently produce a
        /// valid-looking id for an identity that does not exist:
        /// </para>
        /// <list type="bullet">
        /// <item><description>the ON-WIRE public key is hashed, not the tagged
        /// form a caller holds</description></item>
        /// <item><description><c>"identity"</c> is part of the
        /// preimage</description></item>
        /// </list>
        /// <para>
        /// The Python port hashed the bare key and produced ids that looked
        /// entirely plausible. Only the shared vectors caught it.
        /// </para>
        /// </remarks>
        public static string ComputeIdentity(string publicKey)
        {
            var preimage = Encoding.UTF8.GetBytes(OnWirePublicKey(publicKey) + IdentityStreamName);
            var digest = new Sha256Digest();
            digest.BlockUpdate(preimage, 0, preimage.Length);
            var output = new byte[digest.GetDigestSize()];
            digest.DoFinal(output, 0);

            var hex = new StringBuilder(output.Length * 2);
            foreach (var b in output) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }
    }
}
