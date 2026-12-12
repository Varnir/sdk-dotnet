using System.Collections.Generic;
using System.Linq;
using Activeledger;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Transaction bytes must match TypeScript exactly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Key ORDER is the contract: the signature is over the serialised bytes, so
    /// a reordered field is a transaction the ledger refuses with 1220
    /// "Signature Incorrect" - pointing at the key rather than at the field order
    /// that caused it.
    /// </para>
    /// <para>
    /// Serialisation goes through Activeledger's own <c>CanonicalJson</c>, so
    /// what is compared is genuinely end to end: upstream's serialiser, this
    /// port's field order, TypeScript's expected bytes.
    /// </para>
    /// </remarks>
    public class TransactionsTests
    {
        private static readonly Dictionary<string, string> Shapes =
            Vectors.Section("txShapes").EnumerateArray().ToDictionary(
                e => e.GetProperty("name").GetString()!,
                e => e.GetProperty("canonical").GetString()!);

        private const long FixedExpire = 1800000000000L;
        private const string Ns = "varnir";
        private const string Id = "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";

        [Fact]
        public void Onboard_matches_and_omits_entry()
        {
            var tx = Transactions.Onboard("0xabc", "secp256k1", "onboardcontract", Ns, FixedExpire);
            Assert.Equal(Shapes["onboard"], Transactions.Canonical(tx));
            // Absent, not null and not "". Sending `$entry: null` is a different tx.
            Assert.False(tx.Has("$entry"));
        }

        [Fact]
        public void Send_with_a_destination_matches()
        {
            var tx = Transactions.Send(
                Id, "TRX-NILE", "#native", "1000000", "TSC9KBw",
                "transfercontract", Ns, FixedExpire);
            Assert.Equal(Shapes["send-with-to"], Transactions.Canonical(tx));
        }

        [Fact]
        public void Send_without_a_destination_omits_to_entirely()
        {
            // Emitting `"to": null` here produces a transaction that disagrees
            // with every other implementation about what the same payment is.
            var tx = Transactions.Send(
                Id, "TRX-NILE", "#native", "1000000", null,
                "transfercontract", Ns, FixedExpire);
            Assert.Equal(Shapes["send-without-to"], Transactions.Canonical(tx));
        }

        [Fact]
        public void Transfer_on_ledger_is_a_different_shape_not_a_variation()
        {
            var tx = Transactions.TransferOnLedger(
                Id, "TRX-NILE", "#native", "1000000", "deadbeef",
                "transfercontract", Ns, FixedExpire);
            Assert.Equal(Shapes["transfer-on-ledger"], Transactions.Canonical(tx));
            Assert.False(tx.Has("$r"));
        }

        [Fact]
        public void Transfer_on_ledger_with_wallet_and_toAddress_matches_the_shared_vector()
        {
            // toAddress is written LAST inside $i.owner (after amount); wallet
            // is written inside $o.to right after $stream - field order pinned
            // against the transfer-on-ledger-with-wallet golden vector, shared
            // with every other SDK.
            var tx = Transactions.TransferOnLedger(
                Id, "TRX-NILE", "#native", "1000000", "deadbeef",
                "transfercontract", Ns, FixedExpire, wallet: "W", toAddress: "0xresolvable");
            Assert.Equal(Shapes["transfer-on-ledger-with-wallet"], Transactions.Canonical(tx));
        }

        [Fact]
        public void Key_change_matches_and_omits_entry()
        {
            var add = new JsonObject();
            add.Set("public", "0xabc");
            add.Set("type", "secp256k1");
            var roleInput = new JsonObject();
            roleInput.Set("add", add);

            var tx = Transactions.KeyChange(Id, roleInput, "keyscontract", Ns, FixedExpire);
            Assert.Equal(Shapes["key-change"], Transactions.Canonical(tx));
            Assert.False(tx.Has("$entry"));
        }

        [Fact]
        public void Expire_is_always_the_last_key()
        {
            // Assigned last in the reference, so it appends. Never written inline.
            var roleInput = new JsonObject();
            roleInput.Set("add", new JsonObject());

            var transactions = new[]
            {
                Transactions.Onboard("0xabc", "secp256k1", "c", Ns),
                Transactions.Send(Id, "n", "t", "1", null, "c", Ns),
                Transactions.KeyChange(Id, roleInput, "c", Ns),
            };

            foreach (var tx in transactions)
            {
                Assert.Equal("$expire", tx.Keys.Last());
            }
        }

        [Fact]
        public void A_fixed_expiry_reproduces_identical_bytes()
        {
            // This IS the idempotency contract: same bytes, same umid, deduped by
            // the ledger instead of sent twice.
            var a = Transactions.Send(Id, "n", "t", "1", null, "c", Ns, FixedExpire);
            var b = Transactions.Send(Id, "n", "t", "1", null, "c", Ns, FixedExpire);
            Assert.Equal(Transactions.Canonical(a), Transactions.Canonical(b));
        }

        [Fact]
        public void Sigs_are_keyed_by_stream_id_not_by_the_i_key()
        {
            // Keying `$sigs` "owner" fails with "Input Signature Incorrect".
            var tx = new JsonObject();
            tx.Set("$contract", "c");

            var envelope = Transactions.Envelope(tx, Id, "sigbytes");
            var sigs = (JsonObject)envelope.Get("$sigs")!;
            Assert.Equal("sigbytes", ((JsonString)sigs.Get(Id)!).Value);
            Assert.False(envelope.Has("$selfsign"));

            var onboardEnvelope = Transactions.Envelope(tx, "otk", "sig", selfSign: true);
            Assert.True(onboardEnvelope.Has("$selfsign"));
        }

        [Fact]
        public void Envelope_orders_sigs_before_tx_matching_TypeScript()
        {
            // $sigs before $tx everywhere the TypeScript reference builds an
            // envelope ({$sigs, $tx} object literals, consistently). Envelope
            // order is not part of what gets signed (only $tx's bytes are),
            // but a byte-level request vector still pins it.
            //
            // NOTE: $selfsign is deliberately NOT asserted here. TS writes it
            // FIRST ({$selfsign, $sigs, $tx}, onboard's own literal); this
            // port's Envelope() writes it LAST. That mismatch is pre-existing,
            // out of scope for this fix, and left unchanged.
            var tx = new JsonObject();
            tx.Set("$contract", "c");

            var envelope = Transactions.Envelope(tx, "id", "sig");
            var keys = envelope.Keys.ToArray();
            Assert.True(
                System.Array.IndexOf(keys, "$sigs") < System.Array.IndexOf(keys, "$tx"),
                $"expected $sigs before $tx, got [{string.Join(", ", keys)}]");
        }
    }
}
