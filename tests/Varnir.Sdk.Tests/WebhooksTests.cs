using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// <see cref="Webhooks.VerifySignature(string, string, string, string, int, Nullable{DateTimeOffset})"/>
    /// and <c>VerifyRequest</c> - the receiver's half of the
    /// <c>X-Varnir-Signature</c> scheme (the scanner's webhook-security.ts).
    /// </summary>
    /// <remarks>
    /// Ported from the reference's <c>webhook-verify.test.ts</c>. The expected
    /// signatures are NOT produced by the code under test: they were computed
    /// once with Python's <c>hmac</c> module, and the headline vector was
    /// cross-checked with <c>openssl dgst -sha256 -hmac</c>, then hard-coded
    /// here. A verifier that agreed only with itself would prove nothing.
    /// <code>
    /// hmac.new(SECRET, f"{ts}.".encode() + BODY_UTF8, hashlib.sha256).hexdigest()
    /// </code>
    /// </remarks>
    public class WebhooksTests
    {
        private const string Secret = "whsec_3f9a1c2e7b4d6a8f0e1d2c3b4a5f6e7d";
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_767_225_600); // 2026-01-01T00:00:00Z
        private const string Timestamp = "1767225600";

        // Non-ASCII on purpose: the message is BYTES, and a UTF-8 slip shows up here.
        private const string Body =
            "{\"event\":\"invoice.paid\",\"invoiceId\":\"inv_42\",\"amount\":\"1.5\",\"memo\":\"café ☕\"}";

        /// <summary>HMAC for (timestamp offset from <see cref="Timestamp"/>, <see cref="Body"/>), computed with Python.</summary>
        private static readonly Dictionary<int, string> Vectors = new Dictionary<int, string>
        {
            [0] = "f829d9ba9182c3277dcab44d9f2fefe9ce3e6d56e7fa8e3b61b355d289e3c065",
            [-300] = "942346097358a77ce11f958d7bbefac4b2f64507e676c5d7f3563ceb83988f9a",
            [300] = "5513fa0b680bb4dda05c26335e1cdfd64462cff9567cd47c4667ff93764f2d66",
            [-301] = "030072f64df07c8fe4454744c06ca7efcf503c8a865943e95850c031997dbafa",
            [301] = "0a9b25c5576886a300b559c112d839acb9a5ff889e87f0fd50a2c03024a4a13f",
            [-600] = "0975d5da5fbf197cd29b00a892c22a065d5861ef535b7799801d6afbf94d0d2e",
            [-10] = "701c90bc3643cef94b5f29e7b872b8598bf6b96a9b9d891846260f2c0acdba96",
            [-86_400] = "4d756df483d8f2f8bbab50224401609f62b82967f55c490bc1ef4f86d0331857",
        };

        /// <summary>HMAC over <c>"1767225600."</c> + bytes 7b ff fe 00 7d (not valid UTF-8), computed with Python.</summary>
        private const string RawBytesVector = "5f2694c19543b21bc9de52fae563d0bcf8bc1a6bb2202b7544599a7f681aa2ce";

        private static readonly string Good = "v1=" + Vectors[0];

        private static string Stamp(int offset) => (1_767_225_600L + offset).ToString();

        private static bool Verify(
            string? secret = Secret,
            string? body = Body,
            string? timestamp = Timestamp,
            string? signature = null,
            int toleranceSeconds = Webhooks.ToleranceSeconds) =>
            Webhooks.VerifySignature(secret, body, timestamp, signature ?? Good, toleranceSeconds, Now);

        private static bool At(int offset) =>
            Verify(timestamp: Stamp(offset), signature: "v1=" + Vectors[offset]);

        [Fact]
        public void Constants_match_the_sender()
        {
            Assert.Equal("x-varnir-timestamp", Webhooks.TimestampHeader);
            Assert.Equal("x-varnir-signature", Webhooks.SignatureHeader);
            Assert.Equal(300, Webhooks.ToleranceSeconds);
        }

        // --- The independent vector verifies. ---

        [Fact]
        public void An_independent_vector_verifies()
        {
            Assert.True(Verify());
        }

        [Fact]
        public void Uppercase_hex_from_a_lenient_sender_still_verifies()
        {
            Assert.True(Verify(signature: "v1=" + Vectors[0].ToUpperInvariant()));
        }

        // --- Tampering. ---

        [Fact]
        public void Tampering_fails()
        {
            Assert.False(Verify(body: Body.Replace("1.5", "15")));
            Assert.False(Verify(body: Body + "\n"));
            using (var parsed = JsonDocument.Parse(Body))
            {
                var reserialised = JsonSerializer.Serialize(parsed.RootElement, new JsonSerializerOptions { WriteIndented = true });
                Assert.False(Verify(body: reserialised));
            }
            Assert.False(Verify(timestamp: Stamp(1)));
            Assert.False(Verify(signature: Good.Substring(0, Good.Length - 1) + (Good.EndsWith("0") ? "1" : "0")));
            Assert.False(Verify(secret: Secret + "x"));
            Assert.False(Verify(secret: ""));
            Assert.False(Verify(secret: null));
        }

        // --- Tolerance, both directions. ---

        [Fact]
        public void The_tolerance_boundary_is_inclusive_both_ways()
        {
            Assert.True(At(-300));
            Assert.True(At(300));
            Assert.False(At(-301));
            Assert.False(At(301));
            Assert.False(At(-86_400));
        }

        [Fact]
        public void ToleranceSeconds_widens_and_narrows_the_window()
        {
            Assert.True(Verify(timestamp: Stamp(-600), signature: "v1=" + Vectors[-600], toleranceSeconds: 900));
            Assert.True(At(-10));
            Assert.False(Verify(timestamp: Stamp(-10), signature: "v1=" + Vectors[-10], toleranceSeconds: 5));
        }

        [Fact]
        public void The_default_clock_is_the_real_one()
        {
            // The vector is stamped 2026-01-01, far outside 300 s of any real
            // clock this runs on - so without `now` it must be stale.
            Assert.False(Webhooks.VerifySignature(Secret, Body, Timestamp, Good));
        }

        // --- Malformed headers: false, never a throw. ---

        [Fact]
        public void Malformed_signatures_fail()
        {
            Assert.False(Verify(signature: Vectors[0]));            // bare hex, the old scheme
            Assert.False(Verify(signature: "v2=" + Vectors[0]));
            Assert.False(Verify(signature: "V1=" + Vectors[0]));
            Assert.False(Verify(signature: Good.Substring(0, 20)));
            Assert.False(Verify(signature: ""));
            Assert.False(Webhooks.VerifySignature(Secret, Body, Timestamp, null, now: Now));
            Assert.False(Webhooks.VerifySignature(Secret, Body, null, Good, now: Now));
        }

        [Theory]
        [InlineData("")]
        [InlineData("abc")]
        [InlineData("1767225600.5")]
        [InlineData("-1767225600")]
        [InlineData("+1767225600")]
        [InlineData("1.7672256e9")]
        [InlineData(" ")]
        [InlineData("0x69559b00")]
        [InlineData("1767225600\n1")]
        [InlineData("١٧٦٧٢٢٥٦٠٠")] // Arabic-Indic digits
        public void Non_integer_timestamps_fail(string timestamp)
        {
            Assert.False(Verify(timestamp: timestamp));
        }

        [Fact]
        public void Null_bodies_fail_without_throwing()
        {
            Assert.False(Webhooks.VerifySignature(Secret, (string?)null, Timestamp, Good, now: Now));
            Assert.False(Webhooks.VerifySignature(Secret, (byte[]?)null, Timestamp, Good, now: Now));
        }

        // --- Bytes. ---

        [Fact]
        public void A_byte_body_verifies()
        {
            Assert.True(Webhooks.VerifySignature(Secret, Encoding.UTF8.GetBytes(Body), Timestamp, Good, now: Now));
        }

        [Fact]
        public void A_non_UTF8_byte_body_verifies_byte_for_byte()
        {
            var raw = new byte[] { 0x7b, 0xff, 0xfe, 0x00, 0x7d };
            var signature = "v1=" + RawBytesVector;
            Assert.True(Webhooks.VerifySignature(Secret, raw, Timestamp, signature, now: Now));

            var flipped = new byte[] { 0x7b, 0xff, 0xfe, 0x01, 0x7d };
            Assert.False(Webhooks.VerifySignature(Secret, flipped, Timestamp, signature, now: Now));
        }

        // --- VerifyRequest: header lookup. ---

        [Fact]
        public void HttpHeaders_are_read_case_insensitively()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://receiver.invalid/hook");
            request.Headers.TryAddWithoutValidation("X-Varnir-Timestamp", Timestamp);
            request.Headers.TryAddWithoutValidation("X-Varnir-Signature", Good);

            Assert.True(Webhooks.VerifyRequest(Secret, Body, request.Headers, now: Now));
            Assert.True(Webhooks.VerifyRequest(Secret, Encoding.UTF8.GetBytes(Body), request.Headers, now: Now));
        }

        [Fact]
        public void An_HttpHeaders_header_sent_twice_is_treated_as_missing()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://receiver.invalid/hook");
            request.Headers.TryAddWithoutValidation("X-Varnir-Timestamp", Timestamp);
            request.Headers.TryAddWithoutValidation("X-Varnir-Signature", Good);
            request.Headers.TryAddWithoutValidation("X-Varnir-Signature", Good);

            Assert.False(Webhooks.VerifyRequest(Secret, Body, request.Headers, now: Now));
        }

        [Fact]
        public void Empty_HttpHeaders_fail()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://receiver.invalid/hook");
            Assert.False(Webhooks.VerifyRequest(Secret, Body, request.Headers, now: Now));
            Assert.False(Webhooks.VerifyRequest(Secret, Body, (System.Net.Http.Headers.HttpHeaders?)null, now: Now));
        }

        [Fact]
        public void Dictionaries_are_read_case_insensitively()
        {
            var lower = new Dictionary<string, string>
            {
                ["x-varnir-timestamp"] = Timestamp,
                ["x-varnir-signature"] = Good,
                ["host"] = "example.test",
            };
            Assert.True(Webhooks.VerifyRequest(Secret, Body, lower, now: Now));

            var mixed = new Dictionary<string, string>
            {
                ["X-VARNIR-TIMESTAMP"] = Timestamp,
                ["X-Varnir-Signature"] = Good,
            };
            Assert.True(Webhooks.VerifyRequest(Secret, Encoding.UTF8.GetBytes(Body), mixed, now: Now));
        }

        [Fact]
        public void A_dictionary_name_present_twice_in_different_casing_is_treated_as_missing()
        {
            var twice = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("x-varnir-timestamp", Timestamp),
                new KeyValuePair<string, string>("x-varnir-signature", Good),
                new KeyValuePair<string, string>("X-Varnir-Signature", Good),
            };
            Assert.False(Webhooks.VerifyRequest(Secret, Body, twice, now: Now));
        }

        [Fact]
        public void Missing_or_stale_via_VerifyRequest_fails()
        {
            var missing = new Dictionary<string, string> { ["x-varnir-signature"] = Good };
            Assert.False(Webhooks.VerifyRequest(Secret, Body, missing, now: Now));

            var headers = new Dictionary<string, string>
            {
                ["x-varnir-timestamp"] = Timestamp,
                ["x-varnir-signature"] = Good,
            };
            Assert.False(Webhooks.VerifyRequest(Secret, Body, headers, now: Now.AddSeconds(301)));
            Assert.False(Webhooks.VerifyRequest(
                Secret, Body, (IEnumerable<KeyValuePair<string, string>>?)null, now: Now));
        }
    }
}
