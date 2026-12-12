using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The four testnet ledger nodes as a scripted HTTP stack: what each node
    /// answers to <c>POST /a/stream</c>, by node position, using the answer
    /// kinds of the shared <c>tenant-tag.json</c> vectors.
    /// </summary>
    /// <remarks>
    /// A <c>timeout</c> answer never completes (it waits for the request's
    /// cancellation, which the per-node timeout fires), and a
    /// <c>transport</c> answer throws, as a refused connection does. Every
    /// other request (a transaction POST to a node, a gateway GET) goes to
    /// <see cref="Other"/>.
    /// </remarks>
    internal sealed class NodeStub : HttpMessageHandler
    {
        internal static readonly IReadOnlyList<string> Nodes = VarnirNetworks.Get().LedgerNodes;

        /// <summary>One node's scripted answer to <c>POST /a/stream</c>.</summary>
        internal sealed class Answer
        {
            internal string Kind = "body";
            internal int Status = 200;
            internal string Body = "[]";

            internal static Answer FromVector(JsonElement answer)
            {
                var kind = answer.GetProperty("kind").GetString()!;
                if (kind == "raw")
                {
                    // The response text byte for byte: key order, 1.0, 1e999 survive.
                    return new Answer { Kind = "body", Status = answer.GetProperty("status").GetInt32(), Body = answer.GetProperty("text").GetString()! };
                }
                if (kind != "body") return new Answer { Kind = kind };
                return new Answer
                {
                    Kind = kind,
                    Status = answer.GetProperty("status").GetInt32(),
                    // Serialised again, in the vector's own order.
                    Body = JsonSerializer.Serialize(answer.GetProperty("body"), Vectors.Deep),
                };
            }

            internal static Answer Json(string body) => new Answer { Body = body };
        }

        private readonly Answer[] _answers;

        /// <summary>Every request that arrived, in order.</summary>
        internal List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Seen { get; } =
            new List<(string, string, string?, Dictionary<string, string>)>();

        /// <summary>Answers anything that is not a <c>POST /a/stream</c>.</summary>
        internal Func<HttpRequestMessage, string?, (HttpStatusCode, string)> Other { get; set; } =
            (_, __) => (HttpStatusCode.OK, "{}");

        internal NodeStub(params Answer[] answers)
        {
            _answers = answers;
        }

        /// <summary>The <c>POST /a/stream</c> requests, in arrival order.</summary>
        internal List<(string Url, string Body, Dictionary<string, string> Headers)> StreamReads
        {
            get
            {
                var list = new List<(string, string, Dictionary<string, string>)>();
                lock (Seen)
                {
                    foreach (var s in Seen)
                    {
                        if (s.Method == "POST" && s.Url.EndsWith("/a/stream", StringComparison.Ordinal))
                        {
                            list.Add((s.Url, s.Body ?? string.Empty, s.Headers));
                        }
                    }
                }
                return list;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? body = request.Content == null ? null : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers) headers[header.Key] = string.Join(",", header.Value);
            var url = request.RequestUri!.ToString();
            lock (Seen) Seen.Add((request.Method.Method, url, body, headers));

            if (request.Method == HttpMethod.Post && url.EndsWith("/a/stream", StringComparison.Ordinal))
            {
                var index = -1;
                for (var i = 0; i < Nodes.Count; i++)
                {
                    if (url.StartsWith(Nodes[i], StringComparison.Ordinal)) index = i;
                }
                if (index < 0 || index >= _answers.Length) throw new HttpRequestException("no such node " + url);

                var answer = _answers[index];
                switch (answer.Kind)
                {
                    case "transport":
                        throw new HttpRequestException("simulated connection refused");
                    case "timeout":
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        break;
                }
                return new HttpResponseMessage((HttpStatusCode)answer.Status)
                {
                    Content = new StringContent(answer.Body, Encoding.UTF8, "application/json"),
                };
            }

            var (status, json) = Other(request, body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }
}
