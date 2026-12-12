using System;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>
    /// Recovering a Varnir identity from its 12-word BIP-39 phrase.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This SDK implements no part of the derivation.</b>
    /// <c>KeyPair.FromPhrase</c> does the whole job — the phrase validated
    /// against the wordlist AND its checksum, the seed, and the key
    /// generation — so what is left here is a call and Varnir's string
    /// encoding. An earlier draft carried an HKDF in this file, and the same
    /// HKDF again in the Kotlin and Python ports: three copies of one
    /// derivation, in three languages, none of which was Varnir's business to
    /// own.
    /// </para>
    /// <para>
    /// <b>Varnir carries no phrase derivation of its own any more.</b> Every
    /// key type goes through upstream's — whatever upstream's is for that
    /// type, and it is not one scheme. Post-quantum keys use
    /// <c>HKDF-SHA512(bip39Seed, info = "activeledger-seed-v1:&lt;type&gt;")</c>;
    /// secp256k1 uses <c>HMAC-SHA512("Bitcoin seed", bip39Seed)[0..32]</c>,
    /// the ordinary BIP-32 <b>master</b> scalar, with no HKDF and no
    /// <c>activeledger-seed-v1</c> anywhere near it — secp phrases predate the
    /// post-quantum ones and upstream would not break them. What is unified is
    /// the RESULT: every SDK now agrees on what a phrase derives. Not the
    /// scheme name.
    /// </para>
    /// <para>
    /// secp256k1 was refused here until recently, and the reason was real at the
    /// time: Varnir took the BIP-44 child at <c>m/44'/1'/0'/0/0</c>, so
    /// upstream's <c>FromPhrase</c> returned a different key for the same
    /// words, silently. That child step has been deleted from
    /// <c>@varnir/signing</c> — one scheme across seven ports — so upstream's
    /// call is now the correct answer rather than a trap.
    /// </para>
    /// <para>
    /// <b>It does NOT recover an identity created before those switches.</b>
    /// Varnir's browser wallet derived post-quantum keys by its own older
    /// scheme (<c>HKDF-SHA256</c>, info
    /// <c>varnir/pq-keygen/v1:&lt;type&gt;</c>) and secp256k1 keys at the
    /// BIP-44 child, and the same twelve words give a different key under
    /// each. Nothing throws — you would simply hold a working key for an
    /// identity nobody owns. No legacy reader was kept anywhere,
    /// deliberately: keeping one is how a retired scheme survives long enough
    /// to be depended on again. Anyone holding a private key is unaffected;
    /// only a words-only backup is.
    /// </para>
    /// <para>
    /// Gated on the identities other languages produce for the same phrase —
    /// the TypeScript client for the post-quantum schemes, Activeledger's Go
    /// SDK for secp256k1. A port that agrees only with itself proves nothing.
    /// </para>
    /// </remarks>
    public static class Recovery
    {
        /// <summary>
        /// The key pair a Varnir recovery phrase derives, in this SDK's own
        /// encoding.
        /// </summary>
        /// <remarks>
        /// Post-quantum keys come back as
        /// <c>&lt;type&gt;:&lt;b64 sk&gt;:&lt;b64 pk&gt;</c> so a single
        /// string says what it is; a secp256k1 key comes back as
        /// <c>0x</c>-hex, both halves, with the public one <b>compressed</b> —
        /// the uncompressed form of the same key hashes to a different
        /// identity id.
        /// </remarks>
        /// <param name="phrase">The 12-word BIP-39 phrase.</param>
        /// <param name="keyType">
        /// <see cref="Keys.Falcon512"/> (the default, matching what a new
        /// identity onboards with), <see cref="Keys.MlDsa65"/> or
        /// <see cref="Keys.Secp256k1"/>.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// If <paramref name="phrase"/> is null.
        /// </exception>
        /// <exception cref="ArgumentException">
        /// If the phrase fails wordlist or checksum validation, which is
        /// upstream's check rather than ours.
        /// </exception>
        public static KeyPairHex DeriveKeyPairFromPhrase(string phrase, string keyType = Keys.Falcon512)
        {
            if (phrase == null) throw new ArgumentNullException(nameof(phrase));
            if (keyType == Keys.Secp256k1) return DerivePrivateKeyFromPhrase(phrase);

            var type = KeyTypes.FromWire(keyType);

            // The whole derivation, upstream's: validated BIP-39 (wordlist AND
            // checksum), the seed, and the key generation. This SDK implements
            // none of it and holds no KDF of its own - an earlier draft carried
            // an HKDF here, in all three ports, which was three copies of one
            // derivation and the thing this replaces.
            var pair = KeyPair.FromPhrase(type, phrase, string.Empty, true);

            return new KeyPairHex(
                $"{keyType}:{pair.PrivateKey}:{pair.PublicKey}",
                $"{keyType}:{pair.PublicKey}");
        }

        /// <summary>
        /// The classical secp256k1 key pair a recovery phrase derives, as
        /// <c>0x</c>-prefixed hex.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The same call <see cref="DeriveKeyPairFromPhrase"/> makes for
        /// <see cref="Keys.Secp256k1"/>, kept as its own name because the
        /// classical path takes no key type and returns an untagged pair —
        /// which is what the rest of this SDK expects for a classical key.
        /// </para>
        /// <para>
        /// Verified against upstream rather than reasoned about:
        /// Activeledger's Go SDK derives <c>0x1837c1be…</c> from the standard
        /// <c>abandon … about</c> phrase, and so does this.
        /// </para>
        /// </remarks>
        /// <param name="phrase">The 12-word BIP-39 phrase.</param>
        /// <exception cref="ArgumentNullException">
        /// If <paramref name="phrase"/> is null.
        /// </exception>
        public static KeyPairHex DerivePrivateKeyFromPhrase(string phrase)
        {
            if (phrase == null) throw new ArgumentNullException(nameof(phrase));

            var pair = KeyPair.FromPhrase(KeyType.Secp256k1, phrase, string.Empty, true);
            return new KeyPairHex(pair.PrivateKey, pair.PublicKey);
        }

    }
}
