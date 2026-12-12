using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// A scripted HTTP stack, so transport behaviour can be tested without a
    /// network.
    /// </summary>
    /// <remarks>
    /// The behaviour under test here — failover order, and reading an outcome
    /// out of a 200 body — is exactly what a live network makes hard to
    /// reproduce: you cannot ask a healthy four-node testnet to have one node
    /// lag a revision behind on demand. So the three measured response shapes
    /// are replayed from fixtures instead.
    /// </remarks>
    internal sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)>? _respond;
        private readonly Func<HttpRequestMessage, string?, (HttpStatusCode, string)>? _respondWithBody;

        /// <summary>Every URL this handler was asked for, in order.</summary>
        internal List<string> Requests { get; } = new List<string>();

        /// <summary>Every request body this handler received, in order.</summary>
        internal List<string> Bodies { get; } = new List<string>();

        /// <summary>
        /// Every request in full - verb, URL, headers, content type, body -
        /// snapshotted as it arrived (the message itself is disposed by the
        /// caller afterwards), for tests that assert on signed headers.
        /// </summary>
        internal List<RecordedRequest> Recorded { get; } = new List<RecordedRequest>();

        /// <summary>One request as <see cref="Recorded"/> keeps it.</summary>
        internal sealed class RecordedRequest
        {
            internal string Method { get; }
            internal string Url { get; }

            /// <summary>Request headers (not content headers), names case-insensitive, values comma-joined.</summary>
            internal Dictionary<string, string> Headers { get; }

            /// <summary>The content's media type without parameters, e.g. <c>application/json</c>.</summary>
            internal string? ContentType { get; }

            internal string? Body { get; }

            internal RecordedRequest(
                string method, string url, Dictionary<string, string> headers, string? contentType, string? body)
            {
                Method = method;
                Url = url;
                Headers = headers;
                ContentType = contentType;
                Body = body;
            }
        }

        internal FakeHttp(Func<HttpRequestMessage, (HttpStatusCode, string)> respond)
        {
            _respond = respond;
        }

        /// <summary>
        /// A handler whose response can depend on the request BODY, not just
        /// the URL - needed to script a different ledger answer per submitted
        /// transaction (e.g. send-routing's recovered-identity fallback,
        /// where the first POST must be refused and the second must succeed).
        /// </summary>
        internal FakeHttp(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> respond)
        {
            _respondWithBody = respond;
        }

        /// <summary>Answers everything with one body.</summary>
        internal static FakeHttp Always(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new FakeHttp(_ => (status, json));

        /// <summary>Fails every host whose URL contains one of <paramref name="downHosts"/>.</summary>
        internal static FakeHttp DownExcept(string json, params string[] downHosts) =>
            new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                if (downHosts.Any(host => url.Contains(host)))
                {
                    throw new HttpRequestException($"simulated failure for {url}");
                }
                return (HttpStatusCode.OK, json);
            });

        /// <summary>
        /// Answers each successive request from a scripted list, one answer per
        /// call: <c>"transport"</c> throws (a connect/timeout failure),
        /// <c>"unreadable"</c> returns a non-JSON 502 body, and <c>"body"</c>
        /// returns the given JSON with <paramref name="Status"/> (default 200) -
        /// a node can answer with a non-2xx status AND a valid, parseable
        /// rejection body, and that must still be read as an answer. Drives the
        /// shared <c>failover.json</c> vectors, whose cases are exactly these
        /// three answer kinds per node.
        /// </summary>
        internal static FakeHttp Sequence(params (string Kind, string? Json, int? Status)[] answers)
        {
            var index = 0;
            return new FakeHttp(_ =>
            {
                var (kind, json, status) = answers[index++];
                return kind switch
                {
                    "transport" => throw new HttpRequestException("simulated transport failure"),
                    "unreadable" => (HttpStatusCode.BadGateway, json ?? "<html>502</html>"),
                    _ => ((HttpStatusCode)(status ?? 200), json!),
                };
            });
        }

        /// <summary>Answers by path fragment, for a client that makes several calls.</summary>
        internal static FakeHttp ByPath(params (string Fragment, string Json)[] routes) =>
            new FakeHttp(request =>
            {
                var url = request.RequestUri!.ToString();
                foreach (var route in routes)
                {
                    if (url.Contains(route.Fragment)) return (HttpStatusCode.OK, route.Json);
                }
                return (HttpStatusCode.OK, "{}");
            });

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            string? body = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                Bodies.Add(body);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers) headers[header.Key] = string.Join(",", header.Value);
            Recorded.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                headers,
                request.Content?.Headers.ContentType?.MediaType,
                body));

            var (status, json) = _respondWithBody != null ? _respondWithBody(request, body) : _respond!(request);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
        }

        /// <summary>A client wired to this handler, pointed at the testnet config.</summary>
        internal VarnirClient Client(string identity = "id0", string? privateKey = null) =>
            new VarnirClient(identity, privateKey: privateKey, http: new HttpClient(this));
    }
}
