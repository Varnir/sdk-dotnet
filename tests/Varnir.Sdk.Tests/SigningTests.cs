using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Byte-for-byte signature parity with the TypeScript client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the strongest conformance check in the package. Everything else
    /// can be right while this is wrong, and the result is a transaction the
    /// ledger refuses with 1220 "Signature Incorrect" - a message that points at
    /// the key rather than at the cause.
    /// </para>
    /// <para>
    /// Comparison is possible at all because classical signing is RFC 6979
    /// deterministic: the same (message, key) reproduces the same bytes in any
    /// correct implementation.
    /// </para>
    /// <para>
    /// These same vectors caught <b>low-S normalisation</b> in the Python port,
    /// where three of five cases passed without it. That is the failure mode
    /// worth naming: an implementation missing it works most of the time.
    /// </para>
    /// </remarks>
    public class SigningTests
    {
        private static string PrivateKey => Vectors.Section("signing").GetProperty("privateKey").GetString()!;
        private static string PublicKey => Vectors.Section("signing").GetProperty("publicKey").GetString()!;

        [Fact]
        public void Public_key_derivation_matches_TypeScript_and_is_compressed()
        {
            var derived = Signing.PublicKeyForPrivateKey(PrivateKey);
            Assert.Equal(PublicKey, derived);
            // 0x + 66 hex chars = 33 bytes. The uncompressed form is supported
            // nowhere in this system.
            Assert.Equal(68, derived.Length);
        }

        [Fact]
        public void Signatures_are_byte_identical_to_TypeScript()
        {
            var cases = Vectors.Section("signing").GetProperty("cases");
            Assert.True(cases.GetArrayLength() > 0, "vectors present");

            foreach (var c in cases.EnumerateArray())
            {
                var message = c.GetProperty("message").GetString()!;
                Assert.Equal(c.GetProperty("signature").GetString(), Signing.SignPayload(message, PrivateKey));
            }
        }

        [Fact]
        public void Signatures_produced_by_TypeScript_verify_here()
        {
            foreach (var c in Vectors.Section("signing").GetProperty("cases").EnumerateArray())
            {
                Assert.True(Signing.VerifyPayload(
                    c.GetProperty("message").GetString()!,
                    c.GetProperty("signature").GetString()!,
                    PublicKey));
            }
        }

        [Fact]
        public void Every_signature_is_low_S()
        {
            // The property the vectors pin implicitly, asserted directly so the
            // reason a failure happens is visible rather than inferred from a
            // base64 diff. A high-S signature is still VALID - it just is not the
            // one the reference produces, and it is what any verifier enforcing
            // BIP-62 rejects.
            foreach (var c in Vectors.Section("signing").GetProperty("cases").EnumerateArray())
            {
                var signature = Signing.SignPayload(c.GetProperty("message").GetString()!, PrivateKey);
                Assert.True(IsLowS(signature), "signature is not in canonical low-S form");
            }
        }

        private static bool IsLowS(string signatureBase64)
        {
            var der = System.Convert.FromBase64String(signatureBase64);
            var sequence = (Org.BouncyCastle.Asn1.Asn1Sequence)
                Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(der);
            var s = ((Org.BouncyCastle.Asn1.DerInteger)sequence[1]).Value;

            var n = Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256k1").N;
            return s.CompareTo(n.ShiftRight(1)) <= 0;
        }

        [Fact]
        public void A_high_S_signature_still_verifies()
        {
            // The opposite mistake to the one above, and the more dangerous of
            // the pair. The ledger verifies through OpenSSL, which accepts
            // either form, and it PRODUCES high-S signatures freely - seven of
            // the twelve published cross-language vectors are high-S. A verifier
            // that enforces low-S therefore refuses signatures the chain itself
            // honours, on roughly half of traffic, which presents as
            // intermittent auth failure rather than a signature-format problem.
            //
            // This SDK made exactly that mistake once, in chain-client's
            // manual-sign.ts. It was invisible until a signer that does not
            // normalise appeared, so the high form is constructed here rather
            // than waited for.
            var c = Vectors.Section("signing").GetProperty("cases")[0];
            var message = c.GetProperty("message").GetString()!;
            var canonical = c.GetProperty("signature").GetString()!;

            var highS = ToHighS(canonical);
            Assert.NotEqual(canonical, highS);
            Assert.False(IsLowS(highS), "the fixture must actually be high-S");

            Assert.True(
                Signing.VerifyPayload(message, highS, PublicKey),
                "verification must stay permissive about s - the ledger produces high-S");
        }

        /// <summary>The same signature with <c>s</c> negated: valid, and non-canonical.</summary>
        private static string ToHighS(string signatureBase64)
        {
            var sequence = (Org.BouncyCastle.Asn1.Asn1Sequence)
                Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(System.Convert.FromBase64String(signatureBase64));
            var r = ((Org.BouncyCastle.Asn1.DerInteger)sequence[0]).Value;
            var s = ((Org.BouncyCastle.Asn1.DerInteger)sequence[1]).Value;

            var n = Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256k1").N;
            var flipped = new Org.BouncyCastle.Asn1.DerSequence(
                new Org.BouncyCastle.Asn1.DerInteger(r),
                new Org.BouncyCastle.Asn1.DerInteger(n.Subtract(s)));

            return System.Convert.ToBase64String(flipped.GetDerEncoded());
        }

        [Fact]
        public void A_tampered_message_does_not_verify()
        {
            var c = Vectors.Section("signing").GetProperty("cases")[0];
            Assert.False(Signing.VerifyPayload(
                c.GetProperty("message").GetString() + " ",
                c.GetProperty("signature").GetString()!,
                PublicKey));
        }

        [Fact]
        public void A_malformed_signature_is_false_rather_than_an_exception()
        {
            Assert.False(Signing.VerifyPayload("{}", "not-base64!!", PublicKey));
        }

        [Fact]
        public void Bare_and_0x_prefixed_private_keys_sign_identically()
        {
            Assert.Equal(
                Signing.SignPayload("{}", PrivateKey),
                Signing.SignPayload("{}", PrivateKey.Substring(2)));
        }

        [Fact]
        public void Signing_is_deterministic()
        {
            // RFC 6979. Without it these vectors could not exist at all, and a
            // port could only ever check "is this a valid signature", never "is
            // this the same signature".
            Assert.Equal(
                Signing.SignPayload("{\"a\":1}", PrivateKey),
                Signing.SignPayload("{\"a\":1}", PrivateKey));
        }
    }
}
