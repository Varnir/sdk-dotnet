using System;
using System.Linq;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Post-quantum identities, and key generation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Falcon-512 is the ledger's onboarding DEFAULT, so this is the common
    /// path rather than the exotic one. This port refused it outright until
    /// now, which meant it could not sign for a typical new identity.
    /// </para>
    /// <para>
    /// These cannot be golden-vector tests the way secp256k1 is: post-quantum
    /// signing is HEDGED — fresh entropy on every call, so signing the same
    /// message twice gives different bytes. That is upstream's deliberate
    /// choice and matches the reference implementation. A signature can
    /// therefore only be verified, never compared, and these tests are
    /// sign-then-verify round trips.
    /// </para>
    /// </remarks>
    public class PostQuantumTests
    {
        [Theory]
        [InlineData(Keys.Falcon512)]
        [InlineData(Keys.MlDsa65)]
        public void A_generated_post_quantum_key_signs_and_verifies(string keyType)
        {
            var key = Signing.GenerateKey(keyType);

            // The SDK's own encoding: one opaque string that says what it is.
            Assert.StartsWith(keyType + ":", key.PrivateKey);
            Assert.StartsWith(keyType + ":", key.PublicKey);
            Assert.Equal(keyType, Keys.KeyTypeOf(key.PrivateKey));
            Assert.True(Keys.IsPostQuantum(key.PrivateKey));

            const string message = @"{""$contract"":""c"",""amount"":""1500000""}";
            var signature = Signing.SignPayload(message, key.PrivateKey);

            Assert.True(Signing.VerifyPayload(message, signature, key.PublicKey));
            Assert.False(Signing.VerifyPayload(message + " ", signature, key.PublicKey));
        }

        [Theory]
        [InlineData(Keys.Falcon512)]
        [InlineData(Keys.MlDsa65)]
        public void Post_quantum_signing_is_hedged_and_must_never_be_compared(string keyType)
        {
            // Asserted rather than assumed, because it is the reason there are
            // no byte vectors here. Code that compares two PQ signatures for
            // equality is wrong, and would pass by luck under a deterministic
            // scheme.
            var key = Signing.GenerateKey(keyType);

            var first = Signing.SignPayload("{}", key.PrivateKey);
            var second = Signing.SignPayload("{}", key.PrivateKey);

            Assert.NotEqual(first, second);
            Assert.True(Signing.VerifyPayload("{}", first, key.PublicKey));
            Assert.True(Signing.VerifyPayload("{}", second, key.PublicKey));
        }

        [Fact]
        public void A_generated_classical_key_is_compressed_hex_and_round_trips()
        {
            var key = Signing.GenerateKey(Keys.Secp256k1);

            Assert.StartsWith("0x", key.PrivateKey);
            Assert.StartsWith("0x", key.PublicKey);
            // 0x + 66 hex chars = 33 bytes. The uncompressed form hashes to a
            // DIFFERENT identity id, so emitting it would silently address
            // another identity.
            Assert.Equal(68, key.PublicKey.Length);
            Assert.Equal(key.PublicKey, Signing.PublicKeyForPrivateKey(key.PrivateKey));

            var signature = Signing.SignPayload("{}", key.PrivateKey);
            Assert.True(Signing.VerifyPayload("{}", signature, key.PublicKey));
        }

        [Fact]
        public void Generation_defaults_to_the_type_the_ledger_onboards_with()
        {
            Assert.Equal(Keys.Falcon512, Keys.KeyTypeOf(Signing.GenerateKey().PrivateKey));
        }

        [Fact]
        public void Every_generated_key_is_different()
        {
            // A generator that returned a constant would pass every test above.
            var keys = Enumerable.Range(0, 5).Select(_ => Signing.GenerateKey().PrivateKey).ToList();
            Assert.Equal(keys.Count, keys.Distinct().Count());
        }

        [Fact]
        public void An_identity_derives_from_a_post_quantum_key_without_a_network_call()
        {
            var key = Signing.GenerateKey(Keys.Falcon512);

            // The ON-WIRE public key is hashed, not the tagged form - so the
            // tag must come off first or the id is valid-looking and wrong.
            var identity = Keys.ComputeIdentity(key.PublicKey);
            Assert.Equal(64, identity.Length);
            Assert.Equal(identity, Keys.ComputeIdentity(Keys.OnWirePublicKey(key.PublicKey)));
        }

        [Fact]
        public void Splitting_a_public_key_as_though_it_were_private_is_refused()
        {
            // The two look alike - same tag, base64 body - and differ only by
            // section count. Reading one as the other would hand the signer a
            // public key as its secret.
            var key = Signing.GenerateKey(Keys.Falcon512);

            var exception = Assert.Throws<ArgumentException>(
                () => Keys.SplitPostQuantumPrivateKey(key.PublicKey));
            Assert.Contains("both halves", exception.Message);
        }

        [Fact]
        public void A_classical_key_is_not_a_post_quantum_private_key()
        {
            Assert.Throws<ArgumentException>(
                () => Keys.SplitPostQuantumPrivateKey("0xdeadbeef"));
        }
    }
}
