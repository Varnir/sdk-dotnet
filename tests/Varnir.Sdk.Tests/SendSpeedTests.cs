using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="VarnirClient.SendAsync"/>'s payout speed: validated before
    /// anything goes out, reported on an L1 withdrawal's result, and - only
    /// when the caller chose one explicitly - recorded with Varnir's API by a
    /// signed, best-effort <c>POST /api/withdrawals/speed</c> that can never
    /// fail the send.
    /// </summary>
    /// <remarks>
    /// Ported from the TypeScript reference's
    /// the TypeScript SDK's <c>test/send-speed.test.ts</c>, case for case.
    /// No network: every request is answered by <see cref="Capture"/>. The
    /// signature check uses <see cref="Signing.VerifyPayload"/> over
    /// <c>"{routeTag}\n{timestamp}\n{body}"</c>, the same message the
    /// scanner's <c>requireIdentityOwner</c> verifies, and the identity check
    /// is the same <see cref="Keys.ComputeIdentity"/> comparison it makes.
    /// </remarks>
    public class SendSpeedTests
    {
        private const string OwnKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private const string OtherKey =
            "0x1111111111111111111111111111111111111111111111111111111111111111";

        private static readonly string OwnPublicKey = Signing.PublicKeyForPrivateKey(OwnKey);
        private static readonly string OwnIdentity = Keys.ComputeIdentity(OwnPublicKey);
        private static readonly string RecipientIdentity = new string('f', 64);
        private const string ExternalAddress = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
        private const string Chain = "niles";
        private static readonly string Umid = new string('a', 64);
        private static readonly string ProposalStream = new string('b', 64);
        private const string RouteTag = "POST /api/withdrawals/speed";

        /// <summary>What the speed route answers: a status, or a simulated network error (null).</summary>
        private sealed class Capture
        {
            internal FakeHttp Http { get; }
            internal List<string> Sent { get; } = new List<string>();

            internal List<FakeHttp.RecordedRequest> SpeedCalls =>
                Http.Recorded.Where(r => r.Url.Contains("/api/withdrawals/speed")).ToList();

            /// <param name="speedReplies">
            /// Answers to the speed route, in order (the last repeats); a null
            /// entry throws a network error. Default: one 200.
            /// </param>
            /// <param name="proposal">Answer the withdrawal with a new proposal stream (held for co-sign).</param>
            internal Capture(int?[]? speedReplies = null, bool proposal = false)
            {
                speedReplies ??= new int?[] { 200 };
                var speedCount = 0;
                var sent = Sent;

                Http = new FakeHttp((request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (url.Contains("/api/withdrawals/speed"))
                    {
                        var reply = speedReplies[Math.Min(speedCount, speedReplies.Length - 1)];
                        speedCount++;
                        if (reply is null) throw new HttpRequestException("scanner down (simulated)");
                        return ((HttpStatusCode)reply.Value, @"{""ok"":true,""recorded"":true}");
                    }
                    if (url.Contains("/wallets/by-address/"))
                    {
                        return (HttpStatusCode.NotFound, @"{""status"":404,""error"":""not found""}");
                    }
                    if (body != null && body.Contains("$tx"))
                    {
                        sent.Add(body);
                        var created = proposal ? $@"[{{""id"":""{ProposalStream}"",""name"":""proposal""}}]" : "[]";
                        return (HttpStatusCode.OK,
                            $@"{{""$umid"":""{Umid}"",""$summary"":{{""commit"":1}},""$streams"":{{""new"":{created},""updated"":[]}}}}");
                    }
                    if (url.Contains($"/console/stream/{ProposalStream}"))
                    {
                        return (HttpStatusCode.OK,
                            $@"{{""requiresTreasury"":true,""umid"":""{Umid}"",""request"":{{""network"":""TRX-NILE"",""token"":""#native"",""amount"":""1000000"",""to"":""{ExternalAddress}""}},""approved"":null,""expiresAt"":""2999-01-01T00:00:00Z""}}");
                    }
                    return (HttpStatusCode.OK, @"{""tokens"":{}}");
                });
            }

            internal VarnirClient Client()
            {
                var client = new VarnirClient(OwnIdentity, privateKey: OwnKey, http: new HttpClient(Http));
                // The 2s production retry delay would make the 503 cases slow.
                client.WithdrawalSpeedRetryDelay = TimeSpan.FromMilliseconds(5);
                return client;
            }
        }

        private static string ExpectedBody(PayoutSpeed speed) =>
            $@"{{""umid"":""{Umid}"",""speed"":""{PayoutSpeeds.ToWire(speed)}""}}";

        // --- An unknown speed is refused before anything goes out - even the lookup. ---

        [Theory]
        [InlineData(7)]
        [InlineData(-1)]
        [InlineData(3)]
        public async Task An_out_of_range_speed_is_a_validation_error_and_nothing_is_sent(int raw)
        {
            var cap = new Capture();
            using var client = cap.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(
                () => client.SendAsync(Chain, "1", ExternalAddress, speed: (PayoutSpeed)raw));

            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Contains("speed", error.Message);
            Assert.Empty(cap.Http.Requests);
        }

        [Fact]
        public async Task A_bad_speed_on_a_ledger_bound_send_is_refused_too()
        {
            var cap = new Capture();
            using var client = cap.Client();

            var error = await Assert.ThrowsAsync<VarnirException>(
                () => client.SendAsync(Chain, "1", RecipientIdentity, speed: (PayoutSpeed)42));

            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Empty(cap.Http.Requests);
        }

        [Theory]
        [InlineData("fast")]
        [InlineData("ECONOMY")]
        [InlineData("")]
        [InlineData(null)]
        public void FromWire_refuses_anything_but_the_exact_wire_spellings(string? wire)
        {
            var error = Assert.Throws<VarnirException>(() => PayoutSpeeds.FromWire(wire));
            Assert.Equal(VarnirErrorCode.Validation, error.Code);
        }

        [Fact]
        public void The_speeds_and_their_wire_spellings_match_the_reference()
        {
            Assert.Equal(
                new[] { "economy", "standard", "instant" },
                PayoutSpeeds.All.Select(PayoutSpeeds.ToWire).ToArray());
            Assert.Equal(PayoutSpeed.Economy, PayoutSpeeds.Default);
            foreach (var speed in PayoutSpeeds.All)
            {
                Assert.Equal(speed, PayoutSpeeds.FromWire(PayoutSpeeds.ToWire(speed)));
            }
        }

        // --- Omitted: no extra request, speed defaults to economy, SpeedRecorded unset. ---

        [Fact]
        public async Task An_omitted_speed_defaults_to_economy_and_sends_nothing_extra()
        {
            var cap = new Capture();
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress);

            Assert.Equal("l1", result.SettledOn);
            Assert.Equal(Umid, result.Umid);
            Assert.Equal(PayoutSpeed.Economy, result.Speed);
            Assert.Empty(cap.SpeedCalls);
            Assert.Null(result.SpeedRecorded);
        }

        // --- Explicit: exactly one signed POST, body {umid, speed}. ---

        [Theory]
        [InlineData(PayoutSpeed.Economy)]
        [InlineData(PayoutSpeed.Standard)]
        [InlineData(PayoutSpeed.Instant)]
        public async Task An_explicit_speed_is_recorded_by_one_signed_POST(PayoutSpeed speed)
        {
            var cap = new Capture();
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: speed);

            Assert.Equal(Umid, result.Umid);
            Assert.Equal(speed, result.Speed);
            Assert.True(result.SpeedRecorded);

            var call = Assert.Single(cap.SpeedCalls);
            Assert.Equal("POST", call.Method);
            Assert.Equal(client.Config.ApiBaseUrl.TrimEnd('/') + "/api/withdrawals/speed", call.Url);
            Assert.Equal(ExpectedBody(speed), call.Body);
            Assert.Equal("application/json", call.ContentType);

            var publicKey = call.Headers["X-Varnir-Api-Key"];
            var timestamp = call.Headers["X-Varnir-Timestamp"];
            var signature = call.Headers["X-Varnir-Signature"];

            // Signed with the identity's own onboarding key.
            Assert.Equal(OwnPublicKey, publicKey);
            Assert.Equal(OwnIdentity, Keys.ComputeIdentity(publicKey));

            // Timestamp is ms since the epoch, current.
            Assert.Matches("^[0-9]+$", timestamp);
            Assert.True(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - long.Parse(timestamp)) < 60_000);

            Assert.True(Signing.VerifyPayload($"{RouteTag}\n{timestamp}\n{call.Body}", signature, publicKey));
            Assert.False(Signing.VerifyPayload($"POST /api/invoices\n{timestamp}\n{call.Body}", signature, publicKey));

            // Not part of the signed withdrawal.
            var tx = Assert.Single(cap.Sent);
            Assert.DoesNotContain("speed", tx);
        }

        // --- 503 then 200: retried once, recorded. ---

        [Fact]
        public async Task A_503_then_200_is_retried_once_and_recorded()
        {
            var cap = new Capture(new int?[] { 503, 200 });
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Instant);

            Assert.Equal(Umid, result.Umid);
            Assert.Equal(2, cap.SpeedCalls.Count);
            Assert.True(result.SpeedRecorded);
            Assert.Equal(cap.SpeedCalls[0].Body, cap.SpeedCalls[1].Body);
        }

        [Fact]
        public async Task A_503_twice_gives_up_after_one_retry()
        {
            var cap = new Capture(new int?[] { 503 });
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Instant);

            Assert.Equal(2, cap.SpeedCalls.Count);
            Assert.False(result.SpeedRecorded);
            Assert.Equal(PayoutSpeed.Instant, result.Speed);
        }

        // --- 429, 401, 400: given up at once. ---

        [Theory]
        [InlineData(429)]
        [InlineData(401)]
        [InlineData(400)]
        public async Task Any_other_refusal_is_not_retried(int status)
        {
            var cap = new Capture(new int?[] { status });
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Standard);

            Assert.Single(cap.SpeedCalls);
            Assert.False(result.SpeedRecorded);
            Assert.Equal(Umid, result.Umid);
        }

        // --- A network error never fails the send. ---

        [Fact]
        public async Task A_network_error_never_fails_the_send()
        {
            var cap = new Capture(new int?[] { null });
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Standard);

            Assert.Equal(Umid, result.Umid);
            Assert.Equal("l1", result.SettledOn);
            Assert.False(result.SpeedRecorded);
            Assert.Equal(2, cap.SpeedCalls.Count);
        }

        [Fact]
        public async Task A_network_error_then_200_is_recorded()
        {
            var cap = new Capture(new int?[] { null, 200 });
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Standard);

            Assert.True(result.SpeedRecorded);
        }

        // --- Held for co-sign: nothing went out, so no speed and no request. ---

        [Fact]
        public async Task A_proposal_carries_no_speed_and_records_nothing()
        {
            var cap = new Capture(proposal: true);
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Instant);

            Assert.True(result.Held);
            Assert.Equal(ProposalStream, result.Proposal!.Id);
            Assert.Empty(cap.SpeedCalls);
            Assert.Null(result.Speed);
            Assert.Null(result.SpeedRecorded);
        }

        // --- Ledger settlement ignores speed entirely. ---

        [Fact]
        public async Task A_ledger_settlement_ignores_speed()
        {
            var cap = new Capture();
            using var client = cap.Client();

            var result = await client.SendAsync(Chain, "1", RecipientIdentity, speed: PayoutSpeed.Instant);

            Assert.Equal("ledger", result.SettledOn);
            Assert.Empty(cap.SpeedCalls);
            Assert.Null(result.Speed);
            Assert.Null(result.SpeedRecorded);
        }

        // --- An attached API key does not replace the ledger key for the record. ---

        [Fact]
        public async Task An_attached_api_key_does_not_sign_the_record()
        {
            var cap = new Capture();
            using var client = cap.Client();
            client.UseApiKey(new KeyPairHex(OtherKey, Signing.PublicKeyForPrivateKey(OtherKey)));

            var result = await client.SendAsync(Chain, "1", ExternalAddress, speed: PayoutSpeed.Economy);

            var call = Assert.Single(cap.SpeedCalls);
            Assert.Equal(OwnPublicKey, call.Headers["X-Varnir-Api-Key"]);
            Assert.True(result.SpeedRecorded);
        }
    }
}
