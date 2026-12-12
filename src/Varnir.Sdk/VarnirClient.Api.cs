using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk
{
    /// <summary>A key pair, both halves, as this SDK encodes them.</summary>
    public sealed class KeyPairHex
    {
        /// <summary>The private half.</summary>
        public string PrivateKey { get; }

        /// <summary>The public half.</summary>
        public string PublicKey { get; }

        /// <summary>Creates a key pair from both halves.</summary>
        public KeyPairHex(string privateKey, string publicKey)
        {
            if (string.IsNullOrEmpty(privateKey) || string.IsNullOrEmpty(publicKey))
            {
                throw new ArgumentException(
                    "a key pair needs both halves - a client left holding only one " +
                    "cannot sign and cannot be repaired.");
            }
            PrivateKey = privateKey;
            PublicKey = publicKey;
        }
    }

    public sealed partial class VarnirClient
    {
        private KeyPairHex? _apiKey;

        /// <summary>
        /// Sign REST calls with an already-attached key instead of this
        /// identity's own onboarding key.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Attach the key once with
        /// <see cref="AddKeyAsync"/> using <see cref="KeyRole.OffLedger"/>,
        /// keep the private half somewhere of your own, and pass both halves
        /// back here every time you construct a client. Nothing is generated or
        /// registered by this call; it only chooses which key signs.
        /// </para>
        /// <para>
        /// <b>That cuts both ways.</b> The attached key is scoped — that is the
        /// point of it — so every LATER call on this client is scoped too,
        /// including ones that have nothing to do with why you attached it. A
        /// key with only <c>invoices:create</c> then calling
        /// <see cref="SetWebhookUrlAsync"/> fails with "does not have the
        /// 'webhooks:manage' permission", even while you are still holding the
        /// onboarding key that would have been allowed. Call
        /// <see cref="UseOwnKey"/> to switch back.
        /// </para>
        /// </remarks>
        public void UseApiKey(KeyPairHex keyPair)
        {
            // Validated, because the unvalidated version reached the exact
            // state UseOwnKey refuses to create: a client left with no signing
            // key at all and no way back.
            _apiKey = keyPair ?? throw new ArgumentNullException(nameof(keyPair));
        }

        /// <summary>Sign REST calls with this identity's own key again.</summary>
        public void UseOwnKey()
        {
            if (string.IsNullOrEmpty(_privateKey))
            {
                throw new VarnirException(
                    VarnirErrorCode.Validation,
                    "useOwnKey: this client was constructed without the identity's own key, " +
                    "so there is nothing to switch back to. Construct it with privateKey.");
            }
            _apiKey = null;
        }

        /// <summary>Which key signs a REST call right now.</summary>
        private KeyPairHex SigningKeyForApi()
        {
            if (_apiKey != null) return _apiKey;
            if (!string.IsNullOrEmpty(_privateKey))
            {
                return new KeyPairHex(_privateKey!, Signing.PublicKeyForPrivateKey(_privateKey!));
            }
            throw new VarnirException(
                VarnirErrorCode.Validation,
                "this client has no signing key at all - construct it with privateKey, " +
                "or call UseApiKey.");
        }

        /// <summary>
        /// A signed call against the scanner API.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The signature covers <c>"{routeTag}\n{timestamp}\n{body}"</c>, and
        /// the body is signed and sent as the <b>same string</b> — re-encoding
        /// a parsed object is not guaranteed to round-trip identically, and a
        /// different key order is a different signature.
        /// </para>
        /// <para>
        /// These routes are scope-gated, so a refusal is classified rather than
        /// thrown as a generic failure: a key lacking a permission must surface
        /// as <see cref="VarnirErrorCode.ScopeDenied"/>.
        /// </para>
        /// </remarks>
        private async Task<JsonElement> ApiSignedAsync(
            HttpMethod method, string path, string routeTag, string? bodyText, CancellationToken ct)
        {
            using var request = SignedApiRequest(method, path, routeTag, bodyText, SigningKeyForApi());
            using var response = await RawHttp.SendAsync(request, ct).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var message = TryReadError(responseBody)
                    ?? $"{routeTag} failed (HTTP {(int)response.StatusCode}).";
                throw new VarnirException(Errors.ClassifyRejectionMessage(message), message);
            }

            return string.IsNullOrWhiteSpace(responseBody)
                ? default
                : ParseOrThrow(responseBody, routeTag);
        }

        /// <summary>
        /// Builds a scanner API request signed by <paramref name="signingKey"/>:
        /// <c>X-Varnir-Api-Key</c> / <c>X-Varnir-Timestamp</c> (ms since the
        /// epoch) / <c>X-Varnir-Signature</c> over
        /// <c>"{routeTag}\n{timestamp}\n{body}"</c>, with
        /// <paramref name="bodyText"/> sent as exactly the string that was
        /// signed. Built fresh per attempt: the timestamp is part of the
        /// signed message, and the API refuses one far off its clock.
        /// </summary>
        private HttpRequestMessage SignedApiRequest(
            HttpMethod method, string path, string routeTag, string? bodyText, KeyPairHex signingKey)
        {
            var payload = bodyText ?? string.Empty;
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                .ToString(CultureInfo.InvariantCulture);
            var signature = Signing.SignPayload(
                $"{routeTag}\n{timestamp}\n{payload}", signingKey.PrivateKey);

            var request = new HttpRequestMessage(
                method, Config.ApiBaseUrl.TrimEnd('/') + path);
            request.Headers.TryAddWithoutValidation("X-Varnir-Api-Key", signingKey.PublicKey);
            request.Headers.TryAddWithoutValidation("X-Varnir-Timestamp", timestamp);
            request.Headers.TryAddWithoutValidation("X-Varnir-Signature", signature);

            if (bodyText != null)
            {
                request.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");
            }
            return request;
        }

        /// <summary>
        /// The route tag the scanner's <c>POST /api/withdrawals/speed</c>
        /// verifies. A fixed literal, like every other signed route's, never
        /// derived from a URL.
        /// </summary>
        private const string WithdrawalSpeedRouteTag = "POST /api/withdrawals/speed";

        /// <summary>Per-attempt timeout on the speed record, so a hung API cannot hang a send.</summary>
        private static readonly TimeSpan WithdrawalSpeedTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long <see cref="RecordWithdrawalSpeedAsync"/> waits before its
        /// one retry. Settable only so tests can shorten it; not public API.
        /// </summary>
        internal TimeSpan WithdrawalSpeedRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// This identity's OWN key pair (the one the client was constructed
        /// with), never an attached API key; null for a read-only client.
        /// </summary>
        private KeyPairHex? OwnKeyPair()
        {
            if (string.IsNullOrEmpty(_privateKey)) return null;
            var publicKey = Keys.IsPostQuantum(_privateKey!)
                ? Keys.PublicKeyOfPostQuantumPrivateKey(_privateKey!)
                : Signing.PublicKeyForPrivateKey(_privateKey!);
            return new KeyPairHex(_privateKey!, publicKey);
        }

        /// <summary>
        /// Records the payout speed chosen for an L1 withdrawal that went out,
        /// with Varnir's API: <c>POST /api/withdrawals/speed</c>, body exactly
        /// <c>{"umid":"…","speed":"…"}</c> (built once; that string is what is
        /// signed and sent), route tag <c>"POST /api/withdrawals/speed"</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>Best-effort, and never throws.</b> It runs after the ledger
        /// accepted the withdrawal, so the money has already moved; failing
        /// the send here would invite the caller to send again. True on any
        /// 2xx (the API keeps the first choice for a umid and answers 200 to a
        /// repeat too), false on anything else. A 503 (the API could not read
        /// the identity yet) or a network error / timeout is retried ONCE
        /// after <see cref="WithdrawalSpeedRetryDelay"/>; 429, 401, 400 and
        /// everything else give up at once.
        /// </para>
        /// <para>
        /// <b>Which key signs.</b> The route derives the identity from the
        /// signing public key and accepts only the identity's OWN onboarding
        /// key. So this signs with the ledger key that just signed the
        /// withdrawal, never with <see cref="SigningKeyForApi"/> - an attached
        /// API key (<see cref="UseApiKey"/>) hashes to no identity and the
        /// route would refuse it. A client whose key is a secondary ledger
        /// authority rather than the onboarding key cannot satisfy the route
        /// either; the request is still attempted (the route, not this client,
        /// decides who may record) and reports false.
        /// </para>
        /// </remarks>
        private async Task<bool> RecordWithdrawalSpeedAsync(
            string umid, PayoutSpeed speed, CancellationToken ct)
        {
            try
            {
                // Unreachable after a send (which needs the ledger key), but never throw here.
                var ownKey = OwnKeyPair();
                if (ownKey is null) return false;

                var bodyText = JsonBody(("umid", umid), ("speed", PayoutSpeeds.ToWire(speed)));
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (attempt > 0)
                    {
                        await Task.Delay(WithdrawalSpeedRetryDelay, ct).ConfigureAwait(false);
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(WithdrawalSpeedTimeout);
                    try
                    {
                        using var request = SignedApiRequest(
                            HttpMethod.Post, "/api/withdrawals/speed", WithdrawalSpeedRouteTag,
                            bodyText, ownKey);
                        using var response = await RawHttp.SendAsync(request, timeout.Token)
                            .ConfigureAwait(false);
                        if (response.IsSuccessStatusCode) return true;
                        if ((int)response.StatusCode != 503) return false;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // Network error or per-attempt timeout: fall through to the one retry.
                    }
                }
                return false;
            }
            catch (Exception)
            {
                // Including the caller cancelling: the send itself already succeeded.
                return false;
            }
        }

        private static string? TryReadError(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? Json.Str(document.RootElement, "error")
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static JsonElement ParseOrThrow(string body, string what)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    $"{what} answered with something that is not JSON.",
                    innerException: exception);
            }
        }

        /// <summary>
        /// A minimal JSON object writer that preserves the order fields are
        /// added in.
        /// </summary>
        /// <remarks>
        /// The scanner routes sign the request body as a string, so the bytes
        /// matter here for the same reason they matter in a <c>$tx</c>. This
        /// builds that string once, and the identical string is what gets sent.
        /// </remarks>
        internal static string JsonBody(params (string Key, object? Value)[] fields)
        {
            var builder = new StringBuilder("{");
            var first = true;

            foreach (var (key, value) in fields)
            {
                // An unsupplied optional field is ABSENT, never present-and-null
                // - the same rule the transaction builders follow.
                if (value is null) continue;

                if (!first) builder.Append(',');
                first = false;

                AppendString(builder, key);
                builder.Append(':');

                switch (value)
                {
                    case string text:
                        AppendString(builder, text);
                        break;
                    case bool flag:
                        builder.Append(flag ? "true" : "false");
                        break;
                    case IReadOnlyList<string> list:
                        builder.Append('[');
                        for (var i = 0; i < list.Count; i++)
                        {
                            if (i > 0) builder.Append(',');
                            AppendString(builder, list[i]);
                        }
                        builder.Append(']');
                        break;
                    default:
                        builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                        break;
                }
            }

            return builder.Append('}').ToString();
        }

        /// <summary>
        /// Writes a JSON string the way <c>JSON.stringify</c> does.
        /// </summary>
        /// <remarks>
        /// Escapes the two characters JSON requires plus control characters
        /// below <c>0x20</c>, and passes everything else — including all
        /// non-ASCII — through as raw UTF-8. <see cref="JsonEncodedText"/> is
        /// deliberately not used: it escapes non-ASCII and HTML-sensitive
        /// characters by default, which would make the body this SDK signs
        /// differ from the body the reference client sends for the same
        /// invoice. Both are valid JSON; only one matches the signature.
        /// </remarks>
        private static void AppendString(StringBuilder builder, string value)
        {
            builder.Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else builder.Append(c);
                        break;
                }
            }
            builder.Append('"');
        }
    }
}
