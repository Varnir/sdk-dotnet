using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Cross-language conformance: the REQUEST bodies this SDK sends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>tests/vectors/requests.json</c> (shared with the Python port, and
    /// copied in the same way <c>core.json</c> is) is generated FROM
    /// <c>@varnir/chain-client</c>. <c>core.json</c> pins what the SDKs
    /// COMPUTE; this pins what they SEND - verb, path and body, byte for byte
    /// after the run-varying fields (<c>$sigs</c>, <c>$expire</c>) are
    /// placeholdered out exactly the way the generator does it.
    /// </para>
    /// <para>
    /// Scoped to the repeat-payment guard's four new records
    /// (<c>send.toIdentity.ref</c>, <c>send.toIdentity.repeat</c>,
    /// <c>send.toExternalAddress.ref</c>, <c>transferOnLedger.ref</c>): this
    /// port has no broader request-recorder test yet, so this drives just
    /// those four through <see cref="FakeHttp"/> and asserts the POST body
    /// matches its named vector exactly, order included. Plus
    /// <c>send.toExternalAddress.speed</c>, the payout-speed case: its
    /// withdrawal and the signed speed record that follows it.
    /// </para>
    /// </remarks>
    public partial class RequestVectorTests
    {
        private const string Identity =
            "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";

        private const string Other =
            "9a1d4c0f7b23e8d6a5c4b3920e1f8d7c6b5a49382716f0e9d8c7b6a5948372f1";

        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private const string ExternalAddress = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
        private const string Chain = "niles";

        private const string Committed =
            @"{""$umid"":""umid-1"",""$summary"":{""vote"":3,""commit"":1},""$streams"":{""new"":[]}}";

        private static JsonElement RequestVectors()
        {
            var path = System.IO.Path.Combine(
                System.AppContext.BaseDirectory, "requests.json");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        /// <summary>The one POST body recorded for <paramref name="method"/>.</summary>
        private static JsonElement VectorBody(string method)
        {
            foreach (var entry in RequestVectors().GetProperty("requests").EnumerateArray())
            {
                if (entry.GetProperty("method").GetString() != method) continue;
                // The transaction body: an on-ledger transfer's own-stream node read (POST /a/stream) also has one.
                if (entry.GetProperty("path").GetString() == "/a/stream") continue;
                if (entry.TryGetProperty("body", out var body)) return body.Clone();
            }
            throw new Xunit.Sdk.XunitException($"no body vector recorded for '{method}'");
        }

        /// <summary>
        /// Every gateway lookup this SDK makes before falling back to L1 is
        /// answered "not found" - the same as the TypeScript recorder's 404
        /// for an address it does not know, which is what routes
        /// <c>send.toExternalAddress.ref</c> to the L1 path. Every POST (the
        /// submission itself) is answered committed.
        /// </summary>
        private static FakeHttp WireWithStatus()
        {
            return new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/wallets/by-address/"))
                {
                    return (System.Net.HttpStatusCode.NotFound, "{\"error\":\"not found\"}");
                }
                return (System.Net.HttpStatusCode.OK, Committed);
            });
        }

        /// <summary>
        /// Mirrors <c>generate-requests.ts</c>'s <c>normalise</c>: substitutes
        /// the identities, and placeholders <c>$sigs</c> values and
        /// <c>$expire</c> - the fields that change every run.
        /// </summary>
        private static string Canonicalise(string rawBody)
        {
            var substituted = rawBody.Replace(Identity, "{identity}").Replace(Other, "{other}");
            using var document = JsonDocument.Parse(substituted);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteCanonical(writer, document.RootElement, null);
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static string Canonicalise(JsonElement element)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteCanonical(writer, element, null);
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, string? propertyName)
        {
            if (propertyName == "$expire")
            {
                writer.WriteStringValue("{expire}");
                return;
            }
            if (propertyName == "$sigs" && element.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    writer.WriteStringValue("{sig}");
                }
                writer.WriteEndObject();
                return;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var prop in element.EnumerateObject())
                    {
                        writer.WritePropertyName(prop.Name);
                        WriteCanonical(writer, prop.Value, prop.Name);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item, null);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    writer.WriteStringValue(element.GetString());
                    break;
                case JsonValueKind.Number:
                    writer.WriteRawValue(element.GetRawText());
                    break;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    writer.WriteBooleanValue(element.GetBoolean());
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
        }

        /// <summary>
        /// Answers a confirm's three reads as <c>generate-requests.ts</c> does
        /// for <c>confirmTransfer.heldTransfer</c>: a held ON-LEDGER transfer,
        /// and this key at stake 80. <paramref name="withRecipient"/> false is
        /// a proposal raised before the ledger stored one. Every POST is
        /// answered committed.
        /// </summary>
        private static FakeHttp HeldTransferWire(bool withRecipient)
        {
            var wire = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(TestKey));
            var recipient = withRecipient
                ? "\"recipient\":{\"stream\":\"" + Other + "\",\"wallet\":\"WALLETSTREAM1\",\"toAddress\":\"TLa2f6VPqDgRE67v1736s7bJ8Ray5wYjU7\"},"
                : "";
            return new FakeHttp(request =>
            {
                if (request.Method == System.Net.Http.HttpMethod.Post)
                {
                    return (System.Net.HttpStatusCode.OK, Committed);
                }
                var url = request.RequestUri!.OriginalString;
                if (url.EndsWith("/console/stream/PROPXFER"))
                {
                    return (System.Net.HttpStatusCode.OK,
                        "{\"requiresTreasury\":true,\"umid\":\"UMIDRAISE\",\"entry\":\"transfer\"," +
                        "\"request\":{\"$stream\":\"" + Identity + "\",\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"1500000\"}," +
                        recipient +
                        "\"proposedBy\":\"" + new string('f', 64) + "\",\"expiresAt\":\"2099-01-01T00:00:00.000Z\"}");
                }
                if (url.EndsWith(Identity + "%3Astream") || url.EndsWith(Identity + ":stream"))
                {
                    return (System.Net.HttpStatusCode.OK,
                        "{\"authorities\":[{\"public\":\"" + wire + "\",\"type\":\"secp256k1\",\"stake\":80,\"label\":\"treasury\"}]}");
                }
                if (url.EndsWith("/console/stream/" + Identity))
                {
                    return (System.Net.HttpStatusCode.OK, "{\"restrictions\":{}}");
                }
                return (System.Net.HttpStatusCode.OK, "{}");
            });
        }

        /// <summary>
        /// <c>confirmTransfer.heldTransfer</c>: the confirm names the stored
        /// recipient stream on <c>$o.to</c> - the contract credits it and
        /// refuses a confirm naming any other stream.
        /// </summary>
        [Fact]
        public async Task Confirm_of_a_held_transfer_matches_TypeScript()
        {
            var http = HeldTransferWire(withRecipient: true);
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            await client.ConfirmTransferAsync("PROPXFER");

            Assert.Single(http.Bodies);
            Assert.Equal(Canonicalise(VectorBody("confirmTransfer.heldTransfer")), Canonicalise(http.Bodies[0]));
        }

        [Fact]
        public async Task Confirm_of_a_legacy_transfer_proposal_is_refused_before_sending()
        {
            var http = HeldTransferWire(withRecipient: false);
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<VarnirException>(() => client.ConfirmTransferAsync("PROPXFER"));

            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Contains("proposal predates recipient storage; void and resubmit", error.Message);
            Assert.Empty(http.Bodies);
        }

        [Fact]
        public async Task Send_to_identity_with_ref_matches_TypeScript()
        {
            var http = WireWithStatus();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            await client.SendAsync(Chain, "1.5", Other, @ref: "inv-42");

            Assert.Equal(Canonicalise(VectorBody("send.toIdentity.ref")), Canonicalise(http.Bodies[^1]));
        }

        [Fact]
        public async Task Send_to_identity_with_repeat_matches_TypeScript()
        {
            var http = WireWithStatus();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            await client.SendAsync(Chain, "1.5", Other, @ref: "inv-42", repeat: true);

            Assert.Equal(Canonicalise(VectorBody("send.toIdentity.repeat")), Canonicalise(http.Bodies[^1]));
        }

        [Fact]
        public async Task Send_to_external_address_with_ref_matches_TypeScript()
        {
            var http = WireWithStatus();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            await client.SendAsync(Chain, "1.5", ExternalAddress, @ref: "inv-42");

            Assert.Equal(
                Canonicalise(VectorBody("send.toExternalAddress.ref")), Canonicalise(http.Bodies[^1]));
        }

        /// <summary>Every recorded request for <paramref name="method"/>, in order.</summary>
        private static List<JsonElement> VectorRequests(string method)
        {
            var found = new List<JsonElement>();
            foreach (var entry in RequestVectors().GetProperty("requests").EnumerateArray())
            {
                if (entry.GetProperty("method").GetString() == method) found.Add(entry.Clone());
            }
            return found;
        }

        /// <summary>The umid <c>generate-requests.ts</c> answers the explicit-speed withdrawal with.</summary>
        private static readonly string SpeedUmid = "c0ffee".PadRight(64, '0');

        /// <summary>
        /// <c>send.toExternalAddress.speed</c>: the one case whose withdrawal
        /// the reference generator ANSWERS (as a plain committed transfer, no
        /// new streams) so the speed record that follows it is reached. The
        /// withdrawal's <c>$tx</c> is identical to an ordinary L1 send - the
        /// speed is never signed into it - and is followed by the signed
        /// <c>POST {apiBaseUrl}/api/withdrawals/speed</c> with body
        /// <c>{"umid","speed"}</c>. Both POST bodies are compared exactly, in
        /// order; the speed record's verb, path, base and signed header names
        /// are checked against the vector too.
        /// </summary>
        [Fact]
        public async Task Send_to_external_address_with_speed_matches_TypeScript()
        {
            var http = new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url.Contains("/wallets/by-address/"))
                {
                    return (System.Net.HttpStatusCode.NotFound, "{\"error\":\"not found\"}");
                }
                if (url.Contains("/api/withdrawals/speed"))
                {
                    return (System.Net.HttpStatusCode.OK, "{\"ok\":true,\"recorded\":true}");
                }
                return (System.Net.HttpStatusCode.OK,
                    "{\"$umid\":\"" + SpeedUmid + "\",\"$summary\":{\"commit\":1},\"$streams\":{\"new\":[],\"updated\":[]}}");
            });
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var result = await client.SendAsync(Chain, "1.5", ExternalAddress, speed: PayoutSpeed.Instant);

            Assert.Equal(SpeedUmid, result.Umid);
            Assert.True(result.SpeedRecorded);

            // The own-stream read before an L1 withdrawal (W2) is a POST too: this
            // fake answers it with nothing usable (a hub sender), so compare the
            // withdrawal and the speed record without it, on both sides.
            var vectorReads = VectorRequests("send.toExternalAddress.speed")
                .Count(entry => entry.GetProperty("path").GetString() == "/a/stream");
            Assert.Equal(1, vectorReads);
            Assert.Contains(http.Recorded, r => r.Method == "POST" && r.Url.EndsWith("/a/stream", System.StringComparison.Ordinal));
            var vectorPosts = VectorRequests("send.toExternalAddress.speed")
                .Where(entry => entry.GetProperty("verb").GetString() == "POST" &&
                                entry.GetProperty("path").GetString() != "/a/stream")
                .ToList();
            var sentPosts = http.Recorded
                .Where(r => r.Method == "POST" && !r.Url.EndsWith("/a/stream", System.StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, vectorPosts.Count);
            Assert.Equal(vectorPosts.Count, sentPosts.Count);

            // The withdrawal: gateway "/", body as every other send's vector.
            Assert.Equal("gateway", vectorPosts[0].GetProperty("base").GetString());
            Assert.Equal(
                Canonicalise(vectorPosts[0].GetProperty("body")), Canonicalise(sentPosts[0].Body!));

            // The speed record: api base, exact path, exact body, signed headers.
            var speedVector = vectorPosts[1];
            Assert.Equal("api", speedVector.GetProperty("base").GetString());
            var path = speedVector.GetProperty("path").GetString();
            Assert.Equal("/api/withdrawals/speed", path);
            Assert.Equal(client.Config.ApiBaseUrl.TrimEnd('/') + path, sentPosts[1].Url);
            Assert.Equal(Canonicalise(speedVector.GetProperty("body")), Canonicalise(sentPosts[1].Body!));
            // Byte-exact too, not just equal after parsing: this string is what was signed.
            Assert.Equal(
                "{\"umid\":\"" + SpeedUmid + "\",\"speed\":\"instant\"}", sentPosts[1].Body);

            foreach (var header in speedVector.GetProperty("headers").EnumerateArray())
            {
                var name = header.GetString()!;
                if (string.Equals(name, "content-type", System.StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Equal("application/json", sentPosts[1].ContentType);
                }
                else
                {
                    Assert.True(sentPosts[1].Headers.ContainsKey(name), $"missing header {name}");
                }
            }
        }

        [Fact]
        public async Task TransferOnLedger_with_ref_matches_TypeScript()
        {
            var http = WireWithStatus();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            await client.TransferOnLedgerAsync(Chain, "1.5", Other, @ref: "inv-42");

            Assert.Equal(Canonicalise(VectorBody("transferOnLedger.ref")), Canonicalise(http.Bodies[^1]));
        }

        [Fact]
        public async Task Ref_outside_1_to_256_chars_raises_validation_before_any_request()
        {
            var http = WireWithStatus();
            using var client = http.Client(identity: Identity, privateKey: TestKey);

            var error = await Assert.ThrowsAsync<VarnirException>(
                () => client.SendAsync(Chain, "1.5", Other, @ref: ""));
            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.Empty(http.Bodies);

            var tooLong = new string('x', 257);
            var error2 = await Assert.ThrowsAsync<VarnirException>(
                () => client.TransferOnLedgerAsync(Chain, "1.5", Other, @ref: tooLong));
            Assert.Equal(VarnirErrorCode.Validation, error2.Code);
            Assert.Empty(http.Bodies);
        }
    }
}
