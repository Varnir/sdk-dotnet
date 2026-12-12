using System;
using Varnir.Sdk;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Recovery phrases, gated on values generated in other languages.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The post-quantum identities below are copied from the TypeScript
    /// client's own golden vectors; the secp256k1 key comes from
    /// Activeledger's <b>Go</b> SDK (<c>eckeys.FromPhrase</c>, v2.3.0).
    /// Reproducing them here is the entire point: a port that only agrees
    /// with itself proves nothing, and a recovery derivation that disagrees
    /// with the reference by one byte returns a working key for an identity
    /// nobody owns, with nothing throwing.
    /// </para>
    /// </remarks>
    public class RecoveryTests
    {
        /// <summary>The BIP-39 test vector the TypeScript suite pins against.</summary>
        private const string M1 =
            "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

        private const string M2 =
            "legal winner thank year wave sausage worth useful legal winner thank yellow";

        // The activeledger-seed-v1 identities for M1, as the TypeScript client
        // produces them (chain-client/test/activeledger-phrase-scheme.test.ts).
        // NOT the legacy Varnir values - those are a different scheme and this
        // SDK deliberately does not implement it.
        private const string Falcon1Id = "71d634437de4e5baccbdafa242d275e19886322493b2cb082d55966c95c14f5d";
        private const string MlDsa1Id = "4fbb4b128e8a12f1572196c4a94148c87d7c241b3df7328fec8d3dd46c5921fc";

        // The legacy Varnir identity for the same phrase, here only so the
        // tests can assert this SDK does NOT produce it.
        private const string LegacyFalcon1Id = "555abcb25d9d59eaf3a0903f1fa8936730256cfa0576b25deec08600e192d23e";

        // secp256k1 for M1, from Activeledger's GO SDK - the BIP-32 MASTER
        // key, HMAC-SHA512("Bitcoin seed", bip39Seed)[0..32]. Not taken from
        // another port of ours: two implementations agreeing is weak evidence
        // when the same person wrote both.
        private const string Secp1Private = "0x1837c1be8e2995ec11cda2b066151be2cfb48adf9e47b151d46adab3a21cdf67";
        private const string Secp1Public = "0x03d902f35f560e0470c63313c7369168d9d7df2d49bf295fd9fb7cb109ccee0494";
        private const string Secp1Id = "e2fdb1930d5d880ba71c26049004762ea4e49856b2e43e50ebb9b4b49640098f";

        // The BIP-44 child at m/44'/1'/0'/0/0 - Varnir's own secp256k1 scheme
        // until it was deleted. Pinned so a revert is a failing test rather
        // than a silent change of identity.
        private const string LegacySecp1Private = "0xe01fea8a48e2854fdd0255c12b1d704967d9401f11c3f4980006ced8977574dc";

        [Fact]
        public void Falcon512ReproducesTheTypeScriptIdentity()
        {
            var pair = Recovery.DeriveKeyPairFromPhrase(M1, Keys.Falcon512);
            Assert.Equal(Falcon1Id, Keys.ComputeIdentity(pair.PublicKey));
        }

        [Fact]
        public void MlDsa65ReproducesTheTypeScriptIdentity()
        {
            var pair = Recovery.DeriveKeyPairFromPhrase(M1, Keys.MlDsa65);
            Assert.Equal(MlDsa1Id, Keys.ComputeIdentity(pair.PublicKey));
        }

        [Fact]
        public void ItDoesNotSilentlyProduceTheLegacyVarnirIdentity()
        {
            // If this ever passes, someone has pointed the port at Varnir's old
            // scheme - which would mint identities into the scheme we are
            // retiring, from a language that never had any.
            var pair = Recovery.DeriveKeyPairFromPhrase(M1, Keys.Falcon512);
            Assert.NotEqual(LegacyFalcon1Id, Keys.ComputeIdentity(pair.PublicKey));
        }

        [Fact]
        public void Falcon512IsTheDefault()
        {
            var explicitly = Recovery.DeriveKeyPairFromPhrase(M1, Keys.Falcon512);
            var byDefault = Recovery.DeriveKeyPairFromPhrase(M1);
            Assert.Equal(explicitly.PublicKey, byDefault.PublicKey);
        }

        [Fact]
        public void DerivationIsDeterministic()
        {
            var a = Recovery.DeriveKeyPairFromPhrase(M1);
            var b = Recovery.DeriveKeyPairFromPhrase(M1);
            Assert.Equal(a.PrivateKey, b.PrivateKey);
            Assert.Equal(a.PublicKey, b.PublicKey);
        }

        [Fact]
        public void OnePhraseBacksADifferentIdentityPerScheme()
        {
            // The domain separation carried by the type in the HKDF info
            // string. Without it a user's Falcon and ML-DSA identities would
            // collide.
            Assert.NotEqual(Falcon1Id, MlDsa1Id);
            var falcon = Recovery.DeriveKeyPairFromPhrase(M1, Keys.Falcon512);
            var mldsa = Recovery.DeriveKeyPairFromPhrase(M1, Keys.MlDsa65);
            Assert.NotEqual(falcon.PublicKey, mldsa.PublicKey);
        }

        [Fact]
        public void ADifferentPhraseYieldsADifferentKey()
        {
            var a = Recovery.DeriveKeyPairFromPhrase(M1);
            var b = Recovery.DeriveKeyPairFromPhrase(M2);
            Assert.NotEqual(a.PublicKey, b.PublicKey);
        }

        [Fact]
        public void TheDerivedKeyIsTaggedAndCarriesBothHalves()
        {
            var pair = Recovery.DeriveKeyPairFromPhrase(M1);
            Assert.Equal(Keys.Falcon512, Keys.KeyTypeOf(pair.PublicKey));
            Assert.Equal(3, pair.PrivateKey.Split(':').Length);
        }

        [Fact]
        public void TheDerivedKeySignsAndVerifies()
        {
            // The string encoding has to be accepted UNCHANGED by the rest of
            // the SDK - a derivation that produced a correct key in a shape
            // Signing rejects would be useless.
            var pair = Recovery.DeriveKeyPairFromPhrase(M1);
            const string message = "recovered-and-signing";
            var signature = Signing.SignPayload(message, pair.PrivateKey);
            Assert.True(Signing.VerifyPayload(message, signature, pair.PublicKey));
            Assert.False(Signing.VerifyPayload(message + "!", signature, pair.PublicKey));
        }

        [Fact]
        public void AnInvalidPhraseIsRefused()
        {
            // Upstream validates wordlist AND checksum. A typo must not land
            // quietly on a different valid key.
            Assert.ThrowsAny<Exception>(() =>
                Recovery.DeriveKeyPairFromPhrase(
                    "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon"));
        }

        [Fact]
        public void Secp256k1ReproducesTheGoSdkKey()
        {
            var pair = Recovery.DerivePrivateKeyFromPhrase(M1);

            Assert.Equal(Secp1Private, pair.PrivateKey);
            Assert.Equal(Secp1Public, pair.PublicKey);
            Assert.Equal(Secp1Id, Keys.ComputeIdentity(pair.PublicKey));
            Assert.Equal(Keys.Secp256k1, Keys.KeyTypeOf(pair.PublicKey));
        }

        [Fact]
        public void TheKeyTypeSelectsTheSameClassicalPath()
        {
            // One derivation under two names, so a caller reaching for either
            // cannot land on a different identity.
            var byType = Recovery.DeriveKeyPairFromPhrase(M1, Keys.Secp256k1);
            Assert.Equal(Secp1Private, byType.PrivateKey);
            Assert.Equal(Secp1Public, byType.PublicKey);
        }

        [Fact]
        public void Secp256k1IsNoLongerTheBip44Child()
        {
            Assert.NotEqual(LegacySecp1Private, Recovery.DerivePrivateKeyFromPhrase(M1).PrivateKey);
        }

        [Fact]
        public void ARecoveredClassicalKeySignsAndVerifies()
        {
            var pair = Recovery.DerivePrivateKeyFromPhrase(M1);
            const string message = "recovered-classical";
            var signature = Signing.SignPayload(message, pair.PrivateKey);
            Assert.True(Signing.VerifyPayload(message, signature, pair.PublicKey));
            Assert.False(Signing.VerifyPayload(message + "!", signature, pair.PublicKey));
        }

        [Fact]
        public void AnInvalidPhraseIsRefusedOnTheClassicalPathToo()
        {
            Assert.ThrowsAny<Exception>(() =>
                Recovery.DerivePrivateKeyFromPhrase(
                    "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon"));
        }

        [Fact]
        public void ADifferentPhraseYieldsADifferentClassicalKey()
        {
            Assert.NotEqual(
                Recovery.DerivePrivateKeyFromPhrase(M1).PrivateKey,
                Recovery.DerivePrivateKeyFromPhrase(M2).PrivateKey);
        }
    }
}
