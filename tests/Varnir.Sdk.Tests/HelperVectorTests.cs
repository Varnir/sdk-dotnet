using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The pure helpers pinned by <c>core.json</c>: signed messages, address
    /// lookalikes, payout status, plan-limit refusals, Advanced availability,
    /// markets access text, tenant membership, order approval and the
    /// new-recipient hold parsers. Every case in each section is run.
    /// </summary>
    public class HelperVectorTests
    {
        private static string? S(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // ---- signed messages ------------------------------------------------------

        [Fact]
        public void Signed_messages_sign_verify_and_refuse_like_the_reference()
        {
            var section = Vectors.Section("signedMessages");
            var privateKey = section.GetProperty("privateKey").GetString()!;
            var publicKey = section.GetProperty("publicKey").GetString()!;

            Assert.Equal(SignedMessages.Prefix, section.GetProperty("prefix").GetString());
            Assert.Equal(SignedMessages.MaxBytes, section.GetProperty("maxBytes").GetInt32());

            var signed = 0;
            foreach (var c in section.GetProperty("sign").EnumerateArray())
            {
                var message = c.GetProperty("message").GetString()!;
                Assert.Equal(c.GetProperty("text").GetString(), SignedMessages.Text(message));
                // secp256k1 signatures are deterministic (RFC 6979), so the bytes are pinned.
                Assert.Equal(c.GetProperty("signature").GetString(), SignedMessages.Sign(message, privateKey));
                Assert.True(SignedMessages.Verify(message, c.GetProperty("signature").GetString()!, publicKey));
                signed++;
            }
            Assert.True(signed > 0);

            foreach (var c in section.GetProperty("refuse").EnumerateArray())
            {
                var message = c.GetProperty("message").GetString()!;
                Assert.Equal(c.GetProperty("problem").GetString(), SignedMessages.Problem(message));
                Assert.Throws<ArgumentException>(() => SignedMessages.Sign(message, privateKey));
            }

            foreach (var c in section.GetProperty("verify").EnumerateArray())
            {
                var message = c.GetProperty("message").GetString()!;
                Assert.Equal(
                    c.GetProperty("expected").GetBoolean(),
                    SignedMessages.Verify(message, c.GetProperty("signature").GetString()!, c.GetProperty("publicKey").GetString()!));
            }
        }

        [Theory]
        [InlineData("falcon-512")]
        [InlineData("ml-dsa-65")]
        public void Post_quantum_signed_messages_verify_after_signing(string keyType)
        {
            // Falcon-512 and ML-DSA-65 are hedged in most upstreams, so the bytes are
            // not pinned: sign-then-verify, and a different message must not verify.
            var pair = Signing.GenerateKey(keyType);
            var signature = SignedMessages.Sign("I control this wallet.", pair.PrivateKey);
            Assert.True(SignedMessages.Verify("I control this wallet.", signature, pair.PublicKey));
            Assert.False(SignedMessages.Verify("I control this wallet", signature, pair.PublicKey));
        }

        [Fact]
        public void A_signed_messages_length_is_its_UTF8_byte_length()
        {
            // 683 three-byte characters = 2049 bytes: over the limit though only 683 chars long.
            var tooLong = new string('✓', 683);
            Assert.Equal(SignedMessages.MaxBytes + 1, System.Text.Encoding.UTF8.GetByteCount(tooLong));
            Assert.NotNull(SignedMessages.Problem(tooLong));
            Assert.Null(SignedMessages.Problem(new string('✓', 682)));
        }

        // ---- address lookalikes ---------------------------------------------------

        [Fact]
        public void Lookalikes_match_the_reference()
        {
            var cases = Vectors.Section("findLookalike").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var trusted = c.GetProperty("trusted").EnumerateArray().Select(t => t.GetString()!).ToList();
                var found = AddressLookalike.Find(S(c, "network")!, S(c, "candidate")!, trusted);
                var name = S(c, "name");
                var expected = c.GetProperty("expected");
                if (expected.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(found is null, name);
                    continue;
                }
                Assert.True(found != null, name);
                Assert.Equal(S(expected, "of"), found!.Of);
                Assert.Equal(S(expected, "level"), found.Level);
                Assert.Equal(expected.GetProperty("start").GetInt32(), found.Start);
                Assert.Equal(expected.GetProperty("end").GetInt32(), found.End);
            }
        }

        // ---- payout status --------------------------------------------------------

        [Fact]
        public void Payout_statuses_read_like_the_reference()
        {
            var cases = Vectors.Section("payoutStatus").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var input = c.GetProperty("input");
                var view = PayoutStatus.Of(new PayoutStatusInput
                {
                    Status = S(input, "status")!,
                    Outcome = S(input, "outcome"),
                    Kind = S(input, "kind"),
                    Hold = S(input, "hold"),
                    RefundAt = S(input, "refundAt"),
                });
                var expected = c.GetProperty("expected");
                var label = input.GetRawText();
                Assert.True(S(expected, "tone") == view.Tone, label);
                Assert.True(S(expected, "label") == view.Label, label);
                Assert.True(S(expected, "detail") == view.Detail, label);
                Assert.True(expected.GetProperty("final").GetBoolean() == view.Final, label);
            }
        }

        // ---- plan limits ----------------------------------------------------------

        [Fact]
        public void Plan_limit_refusals_parse_like_the_reference()
        {
            var cases = Vectors.Section("parsePlanLimit").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var refusal = PlanLimits.Parse(c.GetProperty("body"));
                var expected = c.GetProperty("expected");
                var label = c.GetProperty("body").GetRawText();
                if (expected.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(refusal is null, label);
                    continue;
                }
                Assert.True(refusal != null, label);
                Assert.Equal(S(expected, "code"), refusal!.Code);
                Assert.Equal(S(expected, "limit"), refusal.Limit);
                Assert.Equal(S(expected, "planId"), refusal.PlanId);
                Assert.Equal(S(expected, "planName"), refusal.PlanName);
                Assert.Equal(expected.GetProperty("count").GetDouble(), refusal.Count);
                Assert.Equal(expected.GetProperty("cap").GetDouble(), refusal.Cap);
                Assert.Equal(S(expected, "network"), refusal.Network);
                Assert.Equal(expected.TryGetProperty("over", out var over) && over.GetBoolean(), refusal.Over);
                Assert.Equal(expected.TryGetProperty("stale", out var stale) && stale.GetBoolean(), refusal.Stale);
                Assert.Equal(S(expected, "error"), refusal.Error);
            }
        }

        [Fact]
        public void Advanced_wallets_are_offered_where_the_reference_offers_them()
        {
            var cases = Vectors.Section("advancedOfferedOn").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                Assert.Equal(
                    c.GetProperty("expected").GetBoolean(),
                    PlanLimits.AdvancedOfferedOn(S(c, "network")!, S(c, "environment")!));
            }
        }

        // ---- markets access, tenant membership ------------------------------------

        [Fact]
        public void Markets_access_messages_match_the_reference()
        {
            var cases = Vectors.Section("marketsAccessMessage").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var f = c.GetProperty("fields");
                var message = MarketsAccess.Message(
                    new MarketsAccessFields
                    {
                        Operator = S(f, "operator")!,
                        Tenant = S(f, "tenant")!,
                        Identity = S(f, "identity")!,
                        Nonce = S(f, "nonce")!,
                        At = f.GetProperty("at").GetInt64(),
                    },
                    S(c, "action")!);
                Assert.Equal(S(c, "expected"), message);
            }
        }

        [Fact]
        public void A_membership_records_master_is_read_like_the_reference()
        {
            var cases = Vectors.Section("membershipMasterOf").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                Assert.Equal(S(c, "expected"), TenantTag.MembershipMasterOf(c.GetProperty("tm")));
            }
        }

        // ---- order approval -------------------------------------------------------

        [Fact]
        public void Order_approval_is_judged_like_the_reference()
        {
            var cases = Vectors.Section("orderNeedsApproval").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var key = c.GetProperty("key");
                JsonElement? policy = key.TryGetProperty("policy", out var p) ? p : (JsonElement?)null;
                var give = c.GetProperty("give");
                var needs = OrderProposals.OrderNeedsApproval(
                    c.GetProperty("state"), key.GetProperty("stake").GetInt32(), policy,
                    new OrderAsset(S(give, "network")!, S(give, "token")!, S(give, "amount")!));
                Assert.True(c.GetProperty("expected").GetBoolean() == needs, S(c, "name"));
            }
        }

        // ---- the new-recipient hold -----------------------------------------------

        private static long Now() =>
            DateTimeOffset.Parse(
                Vectors.Section("withdrawalHold").GetProperty("now").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

        private static void AssertHold(JsonElement expected, TransferHold? actual, string? label)
        {
            if (expected.ValueKind == JsonValueKind.Null)
            {
                Assert.True(actual is null, label);
                return;
            }
            Assert.True(actual != null, label);
            Assert.Equal(S(expected, "id"), actual!.Id);
            Assert.Equal(S(expected, "until"), actual.Until);
            Assert.Equal(S(expected, "state"), actual.State);
            Assert.Equal(S(expected, "reason"), actual.Reason);
            Assert.Equal(
                expected.GetProperty("emailed").ValueKind == JsonValueKind.Null ? (bool?)null : expected.GetProperty("emailed").GetBoolean(),
                actual.Emailed);
            Assert.Equal(S(expected, "kind"), actual.Kind);
            Assert.Equal(expected.GetProperty("attemptsLeft").GetInt32(), actual.AttemptsLeft);
        }

        [Fact]
        public void Hold_constants_and_keys_match_the_reference()
        {
            var section = Vectors.Section("withdrawalHold");
            var constants = section.GetProperty("constants");
            Assert.Equal(WithdrawalHold.HoldMs, constants.GetProperty("holdMs").GetInt64());
            Assert.Equal(WithdrawalHold.DisableDelayMs, constants.GetProperty("disableDelayMs").GetInt64());
            Assert.Equal(WithdrawalHold.MaxAttempts, constants.GetProperty("maxAttempts").GetInt32());
            Assert.Equal(WithdrawalHold.CodePattern, constants.GetProperty("codePattern").GetString());

            foreach (var c in section.GetProperty("withdrawalHoldKey").EnumerateArray())
            {
                Assert.Equal(S(c, "expected"), WithdrawalHold.Key(S(c, "network")!, S(c, "address")!));
            }
            foreach (var c in section.GetProperty("ledgerHoldKey").EnumerateArray())
            {
                Assert.Equal(S(c, "expected"), WithdrawalHold.LedgerKey(S(c, "identity")!));
            }
            foreach (var c in section.GetProperty("holdKeyNetwork").EnumerateArray())
            {
                Assert.Equal(S(c, "expected"), WithdrawalHold.KeyNetwork(S(c, "network")!));
            }
            foreach (var c in section.GetProperty("code").EnumerateArray())
            {
                Assert.Equal(S(c, "normalised"), WithdrawalHold.NormaliseCode(S(c, "code")));
                Assert.Equal(c.GetProperty("plausible").GetBoolean(), WithdrawalHold.IsPlausibleCode(S(c, "code")));
            }
            foreach (var c in section.GetProperty("holdKindOfDoc").EnumerateArray())
            {
                Assert.Equal(S(c, "expected"), WithdrawalHold.KindOfDoc(c.GetProperty("doc")));
            }
        }

        [Fact]
        public void Holds_parse_like_the_reference()
        {
            var section = Vectors.Section("withdrawalHold");
            var cases = section.GetProperty("parseTransferHold").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var fallback = c.GetProperty("fallback");
                AssertHold(
                    c.GetProperty("expected"),
                    WithdrawalHold.Parse(c.GetProperty("raw"), S(fallback, "id"), S(fallback, "kind"), Now()),
                    S(c, "name"));
            }
        }

        [Fact]
        public void Holds_are_found_in_ledger_responses_like_the_reference()
        {
            var cases = Vectors.Section("withdrawalHold").GetProperty("holdFromResponses").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                AssertHold(
                    c.GetProperty("expected"),
                    WithdrawalHold.FromResponses(c.GetProperty("responses"), S(c, "kind")!, Now()),
                    S(c, "name"));
            }
        }

        [Fact]
        public void The_withdrawal_hold_setting_is_read_like_the_reference()
        {
            var cases = Vectors.Section("withdrawalHold").GetProperty("readWithdrawalHoldSetting").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            foreach (var c in cases)
            {
                var setting = WithdrawalHold.ReadSetting(c.GetProperty("stream"), Now());
                var expected = c.GetProperty("expected");
                var name = S(c, "name");
                Assert.True(expected.GetProperty("enabled").GetBoolean() == setting.Enabled, name);
                Assert.True(S(expected, "disableAt") == setting.DisableAt, name);
                Assert.True(expected.GetProperty("configured").GetBoolean() == setting.Configured, name);
                Assert.True(
                    expected.GetProperty("known").EnumerateArray().Select(k => k.GetString()).SequenceEqual(setting.Known),
                    name);
            }
        }
    }
}
