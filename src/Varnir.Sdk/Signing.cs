using System;
using System.Text;
using Activeledger;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;

namespace Varnir.Sdk
{
    /// <summary>
    /// Classical secp256k1 signing.
    /// </summary>
    /// <remarks>
    /// <para>See the SDK core contract, section 2.</para>
    /// <para>
    /// <b>Signing and verification are Activeledger's, not ours.</b> Upstream's
    /// <see cref="KeyPair"/> covers both post-quantum and classical schemes, and
    /// is conformance-tested on every release against the twelve cross-language
    /// vectors <c>SDK-JS</c> publishes. Delegating means there is ONE byte-exact
    /// signer in this system rather than two that can drift apart.
    /// </para>
    /// <para>
    /// That was not always true. Upstream shipped secp256k1 with a random
    /// <c>k</c> and no low-S normalisation, which this SDK could not have used;
    /// it now does RFC 6979 and normalises, and our own golden vectors are the
    /// gate that says so. <b>If those vectors ever stop matching, this
    /// delegation is what broke</b> — not the transaction builders.
    /// </para>
    /// <para>
    /// <b>What is still ours:</b> deriving a public key from a private one.
    /// Upstream's <c>FromKeys</c> requires both halves and offers no derivation,
    /// so the point multiply below stays. It carries none of the hazards the
    /// signing path does — no nonce, no malleability, no encoding choice — which
    /// is exactly why it is the part that was safe to keep.
    /// </para>
    /// <para>
    /// <b>The message is the canonical JSON bytes, and nothing else</b> — no
    /// hash prefix, no length prefix, no domain separator. Upstream hashes with
    /// SHA-256 internally; a caller passes the message, not a digest.
    /// </para>
    /// </remarks>
    public static class Signing
    {
        private static readonly ECDomainParameters Curve = BuildCurve();

        private static ECDomainParameters BuildCurve()
        {
            var p = SecNamedCurves.GetByName("secp256k1");
            return new ECDomainParameters(p.Curve, p.G, p.N, p.H);
        }

        /// <summary>
        /// The <c>0x</c>-prefixed lower-case hex upstream requires.
        /// </summary>
        /// <remarks>
        /// Upstream refuses a bare hex key, and says why: the prefix is part of
        /// what the ledger stores rather than decoration, and hex without it can
        /// decode as base64 into plausible bytes of the wrong length. This SDK
        /// has always accepted either spelling from a caller, so the
        /// normalisation happens here instead of becoming a breaking change.
        /// </remarks>
        private static string Prefixed(string key)
        {
            if (key is null) throw new ArgumentNullException(nameof(key));
            return key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? key : "0x" + key;
        }

        private static byte[] HexToBytes(string hex)
        {
            var clean = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex.Substring(2) : hex;
            if (clean.Length % 2 != 0) throw new ArgumentException("hex string has an odd length", nameof(hex));

            var bytes = new byte[clean.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
            }
            return bytes;
        }

        /// <summary>
        /// SHA-256 over the message, then ECDSA secp256k1, DER, base64.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Two properties of upstream's implementation are what make this usable
        /// at all, and both were absent from its first secp256k1 release:
        /// </para>
        /// <para>
        /// <b>RFC 6979 deterministic k.</b> The same (message, key) reproduces
        /// the same signature, which is what allows differential testing against
        /// the TypeScript client. A random-k signer still produces valid
        /// signatures but cannot be compared to a golden vector — so the defect
        /// below would be undetectable.
        /// </para>
        /// <para>
        /// <b>Low-S normalisation.</b> For any valid <c>(r, s)</c>,
        /// <c>(r, n - s)</c> signs the same message. <c>@noble/curves</c>, which
        /// the reference signs with, always returns the LOWER of the two;
        /// BouncyCastle returns whichever the maths produced, and anything
        /// verifying with noble's defaults rejects the high form. Roughly half
        /// of all signatures already agree without it, so an implementation
        /// missing it <b>works most of the time</b>.
        /// </para>
        /// </remarks>
        /// <param name="message">The canonical JSON to sign. These exact bytes.</param>
        /// <param name="privateKeyHex">The private key, hex, with or without <c>0x</c>.</param>
        /// <returns>The DER signature, base64, ready for <c>$sigs</c>.</returns>
        public static string SignPayload(string message, string privateKeyHex)
        {
            if (message is null) throw new ArgumentNullException(nameof(message));

            // A key announces its own primitive through its tag, so a caller
            // signs without choosing an algorithm - which is what lets an
            // identity be post-quantum or classical without any calling code
            // knowing. Falcon-512 is the onboarding DEFAULT, so this branch is
            // the common case rather than the exotic one.
            if (Keys.IsPostQuantum(privateKeyHex))
            {
                var (type, secret, publicKey) = Keys.SplitPostQuantumPrivateKey(privateKeyHex);
                var pqPair = KeyPair.FromKeys(KeyTypes.FromWire(type), publicKey, secret);
                return Convert.ToBase64String(pqPair.Sign(Encoding.UTF8.GetBytes(message)));
            }

            // FromKeys takes both halves - upstream cannot derive one from the
            // other - so the public key is computed here first. The multiply
            // costs microseconds and keeps this method's signature unchanged for
            // callers, who hold only the private half.
            var pair = KeyPair.FromKeys(
                KeyType.Secp256k1,
                PublicKeyForPrivateKey(privateKeyHex),
                Prefixed(privateKeyHex));

            return Convert.ToBase64String(pair.Sign(Encoding.UTF8.GetBytes(message)));
        }

        /// <summary>
        /// Generate a fresh key pair, using the platform's secure random source.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Defaults to <b>Falcon-512</b>, matching what the ledger onboards new
        /// identities with. Pass <see cref="Keys.Secp256k1"/> for a classical
        /// key — smaller and hardware-wallet compatible, but not what an
        /// identity created today uses.
        /// </para>
        /// <para>
        /// The returned strings are this SDK's own encoding, which is what
        /// every other method here takes: <c>0x</c>-hex for classical, and
        /// <c>&lt;type&gt;:&lt;secret&gt;:&lt;public&gt;</c> for post-quantum so a single
        /// string says what it is. Upstream returns the halves untagged; the
        /// tagging happens here.
        /// </para>
        /// <para>
        /// <b>This is not a recovery phrase.</b> A key generated here exists
        /// only in the value returned — there is no phrase that reproduces it,
        /// and losing it loses the identity. No Varnir SDK mints a phrase; to
        /// recover from twelve words you already hold, see
        /// <see cref="Recovery"/>.
        /// </para>
        /// </remarks>
        public static KeyPairHex GenerateKey(string keyType = Keys.Falcon512)
        {
            if (keyType == Keys.Secp256k1)
            {
                var classical = KeyPair.Generate(KeyType.Secp256k1, true);
                return new KeyPairHex(classical.PrivateKey, classical.PublicKey);
            }

            var pair = KeyPair.Generate(KeyTypes.FromWire(keyType));
            return new KeyPairHex(
                $"{keyType}:{pair.PrivateKey}:{pair.PublicKey}",
                $"{keyType}:{pair.PublicKey}");
        }

        /// <summary>
        /// Whether <paramref name="signatureBase64"/> is a valid signature over
        /// <paramref name="message"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Permissive about <c>s</c>, deliberately.</b> The ledger verifies
        /// through OpenSSL and accepts either form, and it PRODUCES high-S
        /// signatures freely — so rejecting them here would refuse signatures
        /// the chain itself honours. Upstream's verification is permissive for
        /// the same reason. This SDK made the opposite mistake once, in
        /// <c>manual-sign.ts</c>, where it presented as intermittent auth
        /// failure rather than as a signature-format problem.
        /// </para>
        /// <para>
        /// Returns <c>false</c> for a malformed signature rather than throwing:
        /// the caller asked a yes/no question, and "this signature is the wrong
        /// shape" and "this signature is invalid" mean the same thing at the
        /// call site.
        /// </para>
        /// </remarks>
        public static bool VerifyPayload(string message, string signatureBase64, string publicKeyHex)
        {
            try
            {
                // Dispatches on the tag, same as signing. A post-quantum public
                // key is handled tagged so one string says what it is, but
                // upstream wants the bare base64 the ledger stores.
                var type = Keys.KeyTypeOf(publicKeyHex);
                var pair = type == Keys.Secp256k1
                    ? KeyPair.FromPublic(KeyType.Secp256k1, Prefixed(publicKeyHex))
                    : KeyPair.FromPublic(KeyTypes.FromWire(type), Keys.OnWirePublicKey(publicKeyHex));

                return pair.Verify(
                    Encoding.UTF8.GetBytes(message), Convert.FromBase64String(signatureBase64));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The public half of a classical private key, <b>compressed</b> (33 bytes).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Ours rather than upstream's, because upstream has no derivation from
        /// a private key alone: <c>FromKeys</c> requires both halves and
        /// <c>Generate</c> makes a fresh pair.
        /// </para>
        /// <para>
        /// The uncompressed 65-byte form is valid on the ledger and upstream can
        /// emit it, but it is not produced anywhere in this system — and the
        /// two forms of the same key hash to DIFFERENT identity ids, so a port
        /// that switched would silently address a different identity.
        /// </para>
        /// </remarks>
        public static string PublicKeyForPrivateKey(string privateKeyHex)
        {
            var d = new BigInteger(1, HexToBytes(privateKeyHex));
            var point = Curve.G.Multiply(d).Normalize();

            var hex = new StringBuilder("0x");
            foreach (var b in point.GetEncoded(true)) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }
    }
}
