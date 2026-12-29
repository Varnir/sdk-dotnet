using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk
{
    /// <summary>
    /// An HTTP-level failure from a single gateway GET (a non-2xx status),
    /// carrying that status so a caller can tell "this gateway said 404" from
    /// any other failure without inspecting <see cref="Exception.Message"/>.
    /// Ported from <c>gateway-get.ts</c>'s <c>GatewayHttpError</c>.
    /// </summary>
    /// <remarks>
    /// Thrown only by <see cref="Transport.GatewayGetCheckedAsync"/> -
    /// <see cref="Transport.GatewayGetAsync"/> moves on to the next gateway
    /// on a 5xx but reads a 4xx body as the answer, because Activeledger
    /// reports a refusal inside the body for everything else this SDK reads. Added
    /// for <see cref="VarnirClient.SendAsync"/>'s address-lookup routing,
    /// which needs to distinguish "not a Varnir address" (404) from a real
    /// outage.
    /// </remarks>
    public sealed class GatewayHttpException : VarnirException
    {
        /// <summary>The HTTP status the gateway answered with.</summary>
        public int Status { get; }

        internal GatewayHttpException(int status, string message)
            : base(status == 404 ? VarnirErrorCode.NotFound : VarnirErrorCode.NodeUnreachable, message)
        {
            Status = status;
        }
    }

    /// <summary>
    /// The ledger received the transaction, understood it, and refused it.
    /// </summary>
    /// <remarks>
    /// Distinct from a transport failure on purpose: a rejection is an
    /// <b>answer</b>, and re-sending the identical bytes will earn the
    /// identical refusal. Only transport failures are worth another host.
    /// </remarks>
    public sealed class LedgerRejectionException : VarnirException
    {
        /// <summary>The full ledger response, for a caller that wants to inspect it.</summary>
        public JsonElement Raw { get; }

        /// <summary>
        /// True when, within the same <see cref="Transport.SendToAnyNodeAsync"/>
        /// call, an earlier node failed at the transport level (timeout,
        /// dropped connection, unreadable reply) before this node said no.
        /// That earlier node may have COMMITTED the transaction and only lost
        /// the reply, in which case this "rejection" is the next node
        /// refusing a duplicate or a now-stale stream position - the money
        /// may already have moved. A caller must then treat the outcome as
        /// unknown, not as a clean refusal it can edit and retry.
        /// Also true, with no transport failure, for an answer that does not
        /// say whether the transaction committed: "Result not confirmed",
        /// "Transaction Expired", "Transaction Exists", "Could not check
        /// whether ...", no commits with no errors, or a reply with no
        /// <c>$summary</c>.
        /// </summary>
        public bool AfterTransportFailure { get; }

        /// <summary>
        /// The transaction to look up, when an undecided answer names it (the
        /// new umid when the node resent it under one). Not finding it does
        /// not prove that nothing committed.
        /// </summary>
        public string? Umid { get; }

        /// <summary>
        /// Every error the node gave, in its order. The message is one of them.
        /// </summary>
        public IReadOnlyList<string> LedgerErrors { get; }

        internal LedgerRejectionException(
            string message, JsonElement raw, bool afterTransportFailure = false,
            string? umid = null, IReadOnlyList<string>? ledgerErrors = null)
            : base(Errors.ClassifyRejectionMessage(message), message)
        {
            Raw = raw;
            AfterTransportFailure = afterTransportFailure;
            Umid = umid;
            LedgerErrors = ledgerErrors ?? new[] { message };
        }

        // The entry node's own answers that do not decide the transaction.
        // Anchored: a contract's refusal that merely quotes one of them is
        // still a refusal.
        private static readonly Regex NotConfirmed = new Regex(@"^Result not confirmed\b");
        private static readonly Regex Undecided = new Regex(
            @"^(Transaction (Expired|Exists)\b|Could not check whether [0-9a-f]{64} was already accepted\b)");
        private static readonly Regex StreamNameExists = new Regex(
            "Stream Name Exists", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// The umid an undecided answer names: the one the node resent the
        /// transaction under when it says so.
        /// </summary>
        private static string? UmidNamed(string error)
        {
            var resent = Regex.Match(error, @"\(resent as ([0-9a-f]{64})\)\z");
            if (resent.Success) return resent.Groups[1].Value;
            var named = Regex.Match(error, "[0-9a-f]{64}");
            return named.Success ? named.Value : null;
        }

        /// <summary>The rejection for a node's answer in which nothing committed.</summary>
        /// <remarks>
        /// Every error is read: an undecided one is the message wherever it is
        /// in the list, so the code is never that of the refusal beside it (a
        /// caller would act on that). The one exception is onboarding's "Stream
        /// Name Exists": that name is taken whatever became of this transaction.
        /// </remarks>
        internal static LedgerRejectionException Of(JsonElement answer, bool hadTransportFailure)
        {
            var summary = Json.Object(answer, "$summary");
            var errors = Json.Array(summary, "errors").Select(Json.AsText).ToList();
            var undecided = errors.Find(NotConfirmed.IsMatch) ?? errors.Find(Undecided.IsMatch);
            if (undecided != null)
            {
                return new LedgerRejectionException(
                    errors.Find(StreamNameExists.IsMatch) ?? undecided, answer, true, UmidNamed(undecided), errors);
            }

            if (errors.Count > 0)
            {
                return new LedgerRejectionException(errors[0], answer, hadTransportFailure, null, errors);
            }

            var text = answer.GetRawText();
            var said = summary.ValueKind == JsonValueKind.Object
                ? "the ledger answered no commits and no errors"
                : $"the node answered without a result ({(text.Length > 200 ? text.Substring(0, 200) : text)})";
            return new LedgerRejectionException(said + ": the outcome is unknown", answer, true);
        }
    }

    /// <summary>
    /// HTTP to the gateways and the consensus nodes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ported from <c>gateway-get.ts</c> and <c>send-to-any-node.ts</c>. See
    /// the SDK core contract, section 8.
    /// </para>
    /// <para>
    /// <b>Failover walks the list, it does not retry the same host.</b> A
    /// gateway that is down stays down for the length of a call; trying it
    /// twice wastes the timeout budget the next, working host needs.
    /// </para>
    /// <para>
    /// <b>Failover is only safe because the signed bytes do not change.</b> A
    /// transaction is signed once and the same bytes are offered to each node,
    /// so the ledger's own deduplication sees one transaction however many
    /// nodes heard it. That is NOT true of a caller-level retry, which rebuilds
    /// with a fresh expiry and so a fresh umid — a different transaction, i.e.
    /// a double send. See core contract section 7.
    /// </para>
    /// </remarks>
    public sealed class Transport : IDisposable
    {
        private readonly HttpClient _http;
        private readonly bool _ownsClient;

        /// <summary>The default per-request timeout.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

        /// <summary>Creates a transport, optionally over a caller-supplied client.</summary>
        /// <remarks>
        /// A supplied <see cref="HttpClient"/> is NOT disposed with this
        /// instance: it is the caller's, and .NET's socket-exhaustion guidance
        /// is to share one for the life of the process.
        /// </remarks>
        public Transport(HttpClient? http = null, TimeSpan? timeout = null)
        {
            _ownsClient = http is null;
            _http = http ?? new HttpClient();
            if (_ownsClient) _http.Timeout = timeout ?? DefaultTimeout;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_ownsClient) _http.Dispose();
        }

        /// <summary>
        /// Try each host in turn; return the first answer.
        /// </summary>
        /// <remarks>
        /// A GET moves on to the next host on a transport failure <b>or a
        /// 5xx</b>: the gateway answers a fast 503 <c>{error: "Store
        /// unavailable"}</c> when its store fails, and read as the answer that
        /// <c>error</c> would make a record look missing and a balance look
        /// empty. A 4xx is still the answer, as before. A POST never moves on
        /// because of a status, only on a transport failure: a gateway that
        /// answered a POST with an error may have acted on it, and sending it
        /// again could act twice.
        /// </remarks>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.NodeUnreachable"/> when nobody answered.
        /// </exception>
        private async Task<string> WalkAsync(
            IReadOnlyList<string> baseUrls, string path, string? body, CancellationToken ct)
        {
            if (baseUrls is null || baseUrls.Count == 0)
            {
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable, "no hosts configured for this network");
            }

            var suffix = path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
            Exception? last = null;

            foreach (var baseUrl in baseUrls)
            {
                try
                {
                    var url = baseUrl.TrimEnd('/') + suffix;
                    using var request = new HttpRequestMessage(
                        body is null ? HttpMethod.Get : HttpMethod.Post, url);
                    if (body != null)
                    {
                        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    }

                    using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (body is null && status >= 500)
                    {
                        last = new HttpRequestException($"{baseUrl} responded {status}");
                        continue;
                    }
                    // Otherwise the status is deliberately NOT checked.
                    // Activeledger reports a refusal inside a 200 body, and a
                    // 4xx carrying an answer is the caller's to read.
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException ||
                    exception is TaskCanceledException ||
                    exception is OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    last = exception;
                }
            }

            throw new VarnirException(
                VarnirErrorCode.NodeUnreachable,
                $"none of the {baseUrls.Count} hosts answered {suffix}: {last?.Message}",
                innerException: last);
        }

        /// <summary>GET from the first gateway that answers, parsed as JSON.</summary>
        public async Task<JsonElement> GatewayGetAsync(
            IReadOnlyList<string> gateways, string path, CancellationToken ct = default)
        {
            var body = await WalkAsync(gateways, path, null, ct).ConfigureAwait(false);
            return Parse(body);
        }

        /// <summary>
        /// Try each GET host in turn, advancing to the NEXT one on a non-2xx
        /// response too - unlike <see cref="WalkAsync"/>, which only advances
        /// on a transport failure and otherwise returns whatever the first
        /// host answered, status ignored.
        /// </summary>
        /// <remarks>
        /// Ported from <c>gateway-get.ts</c>'s <c>gatewayGet</c>: a 2xx from
        /// any host wins immediately; once every host has failed, the LAST
        /// one's outcome is what gets reported - a status when that attempt
        /// got an HTTP answer, a transport exception when it did not. Used
        /// only where the status IS the answer, currently
        /// <see cref="GatewayGetCheckedAsync"/>.
        /// </remarks>
        /// <exception cref="GatewayHttpException">
        /// Every host answered, but none with a 2xx - carries the LAST status
        /// seen.
        /// </exception>
        /// <exception cref="VarnirException">
        /// <see cref="VarnirErrorCode.NodeUnreachable"/> - nobody answered at
        /// all, or no hosts were configured.
        /// </exception>
        private async Task<string> WalkCheckedAsync(
            IReadOnlyList<string> baseUrls, string path, CancellationToken ct)
        {
            if (baseUrls is null || baseUrls.Count == 0)
            {
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable, "no hosts configured for this network");
            }

            var suffix = path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
            int? lastStatus = null;
            Exception? lastTransportError = null;

            foreach (var baseUrl in baseUrls)
            {
                try
                {
                    var url = baseUrl.TrimEnd('/') + suffix;
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                    var status = (int)response.StatusCode;
                    if (status >= 200 && status < 300) return body;

                    lastStatus = status;
                    lastTransportError = null;
                }
                catch (Exception exception) when (
                    exception is HttpRequestException ||
                    exception is TaskCanceledException ||
                    exception is OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    lastTransportError = exception;
                    lastStatus = null;
                }
            }

            if (lastStatus.HasValue)
            {
                throw new GatewayHttpException(lastStatus.Value, $"gateway {suffix} responded {lastStatus.Value}");
            }

            throw new VarnirException(
                VarnirErrorCode.NodeUnreachable,
                $"none of the {baseUrls.Count} hosts answered {suffix}: {lastTransportError?.Message}",
                innerException: lastTransportError);
        }

        /// <summary>
        /// GET from the first gateway that answers, throwing
        /// <see cref="GatewayHttpException"/> on a non-2xx response instead of
        /// reading it as ordinary content. Only used where a caller needs to
        /// tell a specific status apart from the body - currently
        /// <see cref="VarnirClient.SendAsync"/>'s 404-means-not-Varnir-address
        /// routing lookup. Every other read in this SDK keeps using
        /// <see cref="GatewayGetAsync"/>.
        /// </summary>
        public async Task<JsonElement> GatewayGetCheckedAsync(
            IReadOnlyList<string> gateways, string path, CancellationToken ct = default)
        {
            var body = await WalkCheckedAsync(gateways, path, ct).ConfigureAwait(false);
            return Parse(body);
        }

        /// <summary>POST to the first gateway that answers, parsed as JSON.</summary>
        public async Task<JsonElement> GatewayPostAsync(
            IReadOnlyList<string> gateways, string path, string jsonBody,
            CancellationToken ct = default)
        {
            var body = await WalkAsync(gateways, path, jsonBody, ct).ConfigureAwait(false);
            return Parse(body);
        }

        /// <summary>
        /// Offer one already-signed transaction to each node until one answers.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <paramref name="signedBody"/> is the exact serialised envelope that
        /// was signed. It is passed as a string rather than re-serialised from
        /// an object, because re-serialising is not guaranteed to reproduce the
        /// same bytes — and the bytes ARE the signed message.
        /// </para>
        /// </remarks>
        /// <exception cref="LedgerRejectionException">The ledger refused (an answer).</exception>
        /// <exception cref="VarnirException">Nobody answered (not an answer).</exception>
        public async Task<JsonElement> SendToAnyNodeAsync(
            IReadOnlyList<string> nodes, string signedBody, CancellationToken ct = default)
        {
            // Walks `nodes` itself rather than going through WalkAsync, because
            // a later node's rejection must know whether an EARLIER node in
            // this same call failed at the transport level - a plain
            // retry-the-list helper has nowhere to carry that. A parsed answer
            // (rejection or commit) stops the loop immediately, exactly as
            // before - it is never retried against the next node, because
            // every node in a Varnir network reaches the same consensus, and
            // resending a rejected transaction's bytes is a known crash hazard
            // on the live network. Only a transport-level failure (connect
            // error, timeout, or an unreadable/non-JSON reply) moves on to the
            // next node.
            Exception? lastTransportError = null;
            var hadTransportFailure = false;

            foreach (var node in nodes)
            {
                JsonElement parsed;
                try
                {
                    var url = node.TrimEnd('/') + "/";
                    using var request = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(signedBody, Encoding.UTF8, "application/json"),
                    };
                    using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                    var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    parsed = ParseOrThrow(raw);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException ||
                    exception is TaskCanceledException ||
                    exception is OperationCanceledException ||
                    exception is JsonException)
                {
                    if (ct.IsCancellationRequested) throw;
                    lastTransportError = exception;
                    hadTransportFailure = true;
                    continue;
                }

                // Activeledger reports a refusal inside a 200 body, so the HTTP
                // status is not the outcome. But the outcome is `$summary.commit`,
                // NOT the presence of `$summary.errors`, and confusing the two is a
                // double-send bug that has already been observed on a live
                // four-node network.
                //
                // A node lagging one revision behind votes no with "Input Stream
                // Position Incorrect" while the other three carry the transaction
                // to consensus. The response then contains BOTH an error and a
                // commit. Reading the error as a failure tells the caller nothing
                // happened when money HAS moved - and the natural response, a
                // retry, moves it again. Measured: same amount and destination,
                // proposed twice 0.7s apart.
                //
                // The three shapes, measured rather than assumed:
                //   clean success     {total:3, vote:3, commit:1}            streams created
                //   genuine rejection {total:4, vote:0, commit:0, errors:4}  no streams
                //   committed anyway  {total:4, vote:3, commit:1, errors:1}  streams created
                //
                // `commit` counts nodes that committed and is 1 even on a clean
                // success - the response returns once the origin node commits
                // rather than waiting for the rest - so the test is `commit > 0`,
                // never `commit == total`.
                var summary = Json.Object(parsed, "$summary");
                if (Json.Int(summary, "commit") <= 0)
                {
                    throw LedgerRejectionException.Of(parsed, hadTransportFailure);
                }

                // Errors on a COMMITTED transaction are left in place for a
                // caller that wants them. They are a signal about node health,
                // not about whether the transaction happened.
                return parsed;
            }

            throw new VarnirException(
                VarnirErrorCode.NodeUnreachable,
                $"none of the {nodes.Count} chain nodes answered. Last transport error: {lastTransportError?.Message}",
                innerException: lastTransportError)
            {
                // Any of them may have committed it and lost the reply.
                RetryableOverride = !hadTransportFailure,
            };
        }

        /// <summary>
        /// <see cref="SendToAnyNodeAsync"/>, entering at the node chosen by
        /// <paramref name="entryLabel"/> (<see cref="EntryNode.Order{T}"/>).
        /// Ported from <c>sendToStreamNode</c>.
        /// </summary>
        /// <remarks>
        /// Failover is <see cref="SendToAnyNodeAsync"/>'s own: only a node that
        /// did not answer moves on, here to the next node in the label's
        /// order. A LOCK refusal is the one rejection retried: the identical
        /// signed bytes are sent again after a jittered wait, at most
        /// <paramref name="attempts"/> times in all, then the refusal is thrown
        /// as it is. Resending is safe: a refused transaction did not commit,
        /// and the ledger dedupes a resend of one that did by umid. An unknown
        /// outcome (<see cref="LedgerRejectionException.AfterTransportFailure"/>,
        /// which includes "Transaction Exists") is never retried: a node may
        /// have committed it.
        /// </remarks>
        public async Task<JsonElement> SendToStreamNodeAsync(
            IReadOnlyList<string> nodes, string signedBody, string entryLabel,
            CancellationToken ct = default, int attempts = 4, long baseDelayMs = 250,
            Func<double>? random = null, Func<TimeSpan, CancellationToken, Task>? sleep = null)
        {
            var ordered = EntryNode.Order(nodes, entryLabel);
            var rng = random ?? NextRandom;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await SendToAnyNodeAsync(ordered, signedBody, ct).ConfigureAwait(false);
                }
                catch (LedgerRejectionException e)
                {
                    var retry = !e.AfterTransportFailure && EntryNode.IsLockRefusal(e.Message) && attempt < attempts;
                    if (!retry) throw;

                    var wait = TimeSpan.FromMilliseconds(EntryNode.LockRetryDelayMs(attempt, baseDelayMs, rng));
                    if (sleep != null) await sleep(wait, ct).ConfigureAwait(false);
                    else await Task.Delay(wait, ct).ConfigureAwait(false);
                }
            }
        }

        private static readonly Random SharedRandom = new Random();

        private static double NextRandom()
        {
            lock (SharedRandom) return SharedRandom.NextDouble();
        }

        /// <summary>Parses a node's body, throwing (not converting to NodeUnreachable) on bad JSON.</summary>
        /// <remarks>
        /// Distinct from <see cref="Parse"/>: that one is used by the gateway
        /// reads, which have no further host to fall back to once
        /// <see cref="WalkAsync"/> has already returned. Here, an unreadable
        /// reply is a transport failure that the node loop above must be able
        /// to catch and move past, not a terminal NodeUnreachable thrown from
        /// deep inside a single node's parse step.
        /// </remarks>
        private static JsonElement ParseOrThrow(string body)
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Clone();
        }

        private static JsonElement Parse(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException exception)
            {
                // A host that answers with HTML (a proxy error page, a captive
                // portal) is not a ledger rejection and must not be classified
                // as one.
                throw new VarnirException(
                    VarnirErrorCode.NodeUnreachable,
                    "a host answered with something that is not JSON",
                    innerException: exception);
            }
        }
    }
}
