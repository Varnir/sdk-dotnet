using System;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>
    /// Building the <c>$tx</c> objects the ledger signs.
    /// </summary>
    /// <remarks>
    /// <para>See the SDK core contract, sections 1.4, 2.8 and 3.</para>
    /// <para>
    /// <b>Key order is the contract, not a style choice.</b> The signature is
    /// over the serialised bytes, and upstream's <see cref="JsonObject"/>
    /// preserves insertion order, so the order these methods <c>Set</c> keys in
    /// IS the order that gets signed. Moving one line produces a transaction the
    /// ledger refuses with 1220 "Signature Incorrect" - a message that says
    /// nothing about field order and sends you looking at your key.
    /// </para>
    /// <para>Three rules a port gets wrong precisely by being reasonable:</para>
    /// <list type="number">
    /// <item><description><b><c>$expire</c> is always appended LAST.</b> In the
    /// reference it is assigned onto an already-built object, which in
    /// JavaScript appends. Never put it in the middle.</description></item>
    /// <item><description><b><c>onboard</c> and key-change omit <c>$entry</c>
    /// ENTIRELY</b> - not null, not <c>""</c>. The key is absent.</description></item>
    /// <item><description><b>An optional field that was not supplied is
    /// absent</b>, never present-and-null. <c>{"to": null}</c> and an omitted
    /// <c>to</c> serialise differently, so two peers disagreeing about which to
    /// send disagree about the bytes for what should be the identical
    /// transaction.</description></item>
    /// </list>
    /// </remarks>
    public static class Transactions
    {
        /// <summary>Three minutes, matching minigate's <c>Chain.getExpire</c>.</summary>
        public const long LedgerTxTtlMs = 3 * 60 * 1000;

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>
        /// Append <c>$expire</c>, last, and return the same object.
        /// </summary>
        /// <remarks>
        /// <para>
        /// It does two jobs: it makes the umid deterministic so the ledger
        /// dedupes network-wide instead of running the transaction twice, and it
        /// stops a captured transaction being replayed later.
        /// </para>
        /// <para>
        /// <paramref name="fixedExpireAt"/> <b>is</b> the idempotency mechanism.
        /// Re-running a failed call with the same value rebuilds identical bytes
        /// and so an identical umid, which the ledger dedupes. Re-running without
        /// it takes a fresh clock, producing a new umid - a different
        /// transaction, which for a payment means sending it twice. See the core
        /// contract, section 7.
        /// </para>
        /// </remarks>
        public static JsonObject StampExpiry(JsonObject tx, long? fixedExpireAt = null)
        {
            if (tx is null) throw new ArgumentNullException(nameof(tx));
            tx.Set("$expire", fixedExpireAt ?? (NowMs() + LedgerTxTtlMs));
            return tx;
        }

        /// <summary>
        /// <c>$contract, $namespace, $i{otk{publicKey,type}}, $expire</c>.
        /// Self-signed, no <c>$entry</c>.
        /// </summary>
        public static JsonObject Onboard(
            string publicKey, string keyType, string contract, string ns, long? fixedExpireAt = null)
        {
            var otk = new JsonObject();
            otk.Set("publicKey", publicKey);
            otk.Set("type", keyType);

            var inputs = new JsonObject();
            inputs.Set("otk", otk);

            var tx = new JsonObject();
            tx.Set("$contract", contract);
            tx.Set("$namespace", ns);
            tx.Set("$i", inputs);
            return StampExpiry(tx, fixedExpireAt);
        }

        /// <summary>
        /// <c>$contract, $namespace, $entry, $i{owner{$stream,network,token,amount[,to]}}, $r{}, $expire</c>.
        /// </summary>
        /// <remarks>
        /// <paramref name="to"/> is <b>omitted entirely</b> when null - an L1
        /// withdrawal names a destination, an L2 credit does not, and the two
        /// must not serialise the same.
        /// </remarks>
        public static JsonObject Send(
            string identity, string network, string token, string amount, string? to,
            string contract, string ns, long? fixedExpireAt = null,
            string? @ref = null, bool repeat = false)
        {
            var owner = new JsonObject();
            owner.Set("$stream", identity);
            owner.Set("network", network);
            owner.Set("token", token);
            owner.Set("amount", amount);
            if (to != null) owner.Set("to", to);
            if (@ref != null) owner.Set("ref", @ref);
            if (repeat) owner.Set("repeat", true);

            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var tx = new JsonObject();
            tx.Set("$contract", contract);
            tx.Set("$namespace", ns);
            tx.Set("$entry", "sign");
            tx.Set("$i", inputs);
            tx.Set("$r", new JsonObject());
            return StampExpiry(tx, fixedExpireAt);
        }

        /// <summary>
        /// <c>$contract, $namespace, $entry, $i{owner{...[,toAddress]}}, $o{to{$stream[,wallet]}}, $expire</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A different shape from <see cref="Send"/>, not a variation of it: no
        /// <c>$r</c>, and the destination is an OUTPUT stream rather than a field
        /// on owner.
        /// </para>
        /// <para>
        /// <paramref name="toAddress"/>, when given, is written LAST inside
        /// <c>$i.owner</c> (after <c>amount</c>) - the L1 address this transfer
        /// stands in for when it was raised on behalf of an address-routed
        /// <see cref="VarnirClient.SendAsync"/>. Audit/display only: the
        /// contract still credits <paramref name="toIdentity"/> (and checks it
        /// against <paramref name="wallet"/>), never this string.
        /// </para>
        /// <para>
        /// <paramref name="wallet"/>, when given, is written inside
        /// <c>$o.to</c> right after <c>$stream</c> - the recipient's own
        /// wallet stream id, when <paramref name="toIdentity"/> was resolved
        /// from an L1 address rather than named directly. The contract checks
        /// it against that wallet's own on-ledger owner and refuses the
        /// credit if they no longer match (e.g. the wallet's owner was since
        /// recovered to a successor identity).
        /// </para>
        /// <para>
        /// Both are OMITTED, not written null, when not supplied - the same
        /// rule every optional field in this file follows.
        /// </para>
        /// </remarks>
        public static JsonObject TransferOnLedger(
            string identity, string network, string token, string amount, string toIdentity,
            string contract, string ns, long? fixedExpireAt = null,
            string? wallet = null, string? toAddress = null,
            string? @ref = null, bool repeat = false)
        {
            var owner = new JsonObject();
            owner.Set("$stream", identity);
            owner.Set("network", network);
            owner.Set("token", token);
            owner.Set("amount", amount);
            if (toAddress != null) owner.Set("toAddress", toAddress);
            if (@ref != null) owner.Set("ref", @ref);
            if (repeat) owner.Set("repeat", true);

            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var destination = new JsonObject();
            destination.Set("$stream", toIdentity);
            if (wallet != null) destination.Set("wallet", wallet);
            var outputs = new JsonObject();
            outputs.Set("to", destination);

            var tx = new JsonObject();
            tx.Set("$contract", contract);
            tx.Set("$namespace", ns);
            tx.Set("$entry", "transfer");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            return StampExpiry(tx, fixedExpireAt);
        }

        /// <summary>
        /// <c>$contract, $namespace, $i{owner{$stream, ...roleInput}}, $expire</c>.
        /// </summary>
        /// <remarks>
        /// <b>No <c>$entry</c></b>, same as onboard.
        /// <paramref name="roleInput"/> is applied after <c>$stream</c>, so its
        /// own key order is part of the signed bytes too.
        /// </remarks>
        public static JsonObject KeyChange(
            string identity, JsonObject roleInput, string contract, string ns, long? fixedExpireAt = null)
        {
            if (roleInput is null) throw new ArgumentNullException(nameof(roleInput));

            var owner = new JsonObject();
            owner.Set("$stream", identity);
            foreach (var key in roleInput.Keys)
            {
                owner.Set(key, roleInput.Get(key));
            }

            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var tx = new JsonObject();
            tx.Set("$contract", contract);
            tx.Set("$namespace", ns);
            tx.Set("$i", inputs);
            return StampExpiry(tx, fixedExpireAt);
        }

        /// <summary>
        /// Wrap a signed <c>$tx</c> for submission.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>$sigs</c> is keyed by <b>the ledger stream id being signed for</b>,
        /// never by the <c>$i</c> object key. Keying it <c>"owner"</c> fails with
        /// "Input Signature Incorrect". The one exception is onboard, which has
        /// no identity yet and uses the literal <c>"otk"</c> - matching the
        /// <c>$i</c> key it set.
        /// </para>
        /// <para>
        /// <c>$sigs</c> is written BEFORE <c>$tx</c> - matching every envelope
        /// object literal in the TypeScript reference (<c>{$sigs, $tx}</c>),
        /// consistently, everywhere it builds one. The envelope's own key order
        /// is not part of what gets signed (only <c>$tx</c>'s bytes are), so
        /// this cannot change verification - but a byte-level request vector
        /// still pins it, the same as every other field order this file writes.
        /// </para>
        /// </remarks>
        public static JsonObject Envelope(
            JsonObject tx, string sigKey, string signature, bool selfSign = false)
        {
            var sigs = new JsonObject();
            sigs.Set(sigKey, signature);

            var envelope = new JsonObject();
            envelope.Set("$sigs", sigs);
            envelope.Set("$tx", tx);
            if (selfSign) envelope.Set("$selfsign", true);
            return envelope;
        }

        /// <summary>
        /// The exact bytes to sign and to send. Serialise once; never re-serialise.
        /// </summary>
        public static string Canonical(JsonObject value) => CanonicalJson.Stringify(value);
    }
}
