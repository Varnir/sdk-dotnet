using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Varnir.Sdk.Tests
{
    /// <summary>One transaction a node was offered, as the world saw it.</summary>
    internal sealed class SentTx
    {
        /// <summary>The whole envelope (<c>$sigs</c>, <c>$tx</c>).</summary>
        internal JsonObject Envelope = null!;

        /// <summary>The <c>$tx</c> exactly as the bytes that were signed and sent.</summary>
        internal string TxRaw = string.Empty;

        internal JsonObject Tx => Envelope["$tx"]!.AsObject();

        internal JsonObject Invoice => Tx["$i"]!["owner"]!["invoice"]!.AsObject();

        internal string Amount => Invoice["amount"]!.GetValue<string>();

        internal string Wallet => Tx["$o"]!["wallet"]!["$stream"]!.GetValue<string>();
    }

    /// <summary>
    /// A faithful fake of what the client talks to: four ledger nodes (transactions and stream reads), the gateways
    /// (wallet list, pool claim, token registry) and the scanner. Everything goes through ONE <see cref="HttpClient"/>,
    /// so the SDK's real submit, sign and read helpers run end to end; only the network is fake.
    /// </summary>
    /// <remarks>
    /// Faithful where a stale-read bug would otherwise pass unseen: every claim hands out a NEW wallet id, a switch
    /// keeps the claimed wallet out of the wallet list (the index is asynchronous), the contract's own
    /// <c>INVOICE_AMOUNT_TAKEN &lt;n&gt;</c> and <c>INVOICE_WALLET_FULL</c> are enforced on commit, the wallet's owner is
    /// enforced, every read is a FRESH copy of the stream, and a commit changes the world only when the fake ledger
    /// commits (a refusal changes nothing).
    /// </remarks>
    internal sealed class InvoiceWorld : HttpMessageHandler
    {
        internal const string Id = "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";
        internal const string Key = "0xe01fea8a48e2854fdd0255c12b1d704967d9401f11c3f4980006ced8977574dc";
        internal static readonly string W1 = string.Concat(Enumerable.Repeat("a1", 32));
        internal static readonly string W2 = string.Concat(Enumerable.Repeat("b2", 32));
        internal static readonly string W3 = string.Concat(Enumerable.Repeat("c3", 32));
        internal const string InvoicesId = "6957783681f591c5c85421bc778c483d9ffbdfb6cd4e8150adf3f61a0606a32e";
        internal const string Usdt = "9b28202c90af764ffa36279857a6d7cd928bb06c";

        internal readonly NetworkConfig Config;
        internal readonly VarnirClient Client;

        /// <summary>The ledger's streams (wallets, invoices). A read is a fresh copy.</summary>
        internal readonly Dictionary<string, JsonObject> Streams = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        /// <summary>Every invoices-contract transaction a node was offered (also the refused ones), in order.</summary>
        internal readonly List<SentTx> Sent = new List<SentTx>();

        /// <summary>One ledger refusal per submit, then commit.</summary>
        internal readonly Queue<string> Refusals = new Queue<string>();

        /// <summary>The refusal comes with an earlier node's transport failure (AfterTransportFailure).</summary>
        internal bool RefusalsAfterTransportFailure;

        /// <summary>Commit the create and then fail the call at the transport level: the reply was lost.</summary>
        internal int LoseReply;

        /// <summary>The node commits but its answer carries no <c>$umid</c>.</summary>
        internal bool NoUmid;

        /// <summary>Commit the create, then refuse it with this message (another node's answer to our own commit).</summary>
        internal string? CommitThen;

        internal bool CommitThenAfterTransportFailure;

        /// <summary>Stream ids that cannot be read from now on (no node answers for them).</summary>
        internal readonly HashSet<string> Unreadable = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>A claimed wallet is not in the wallet list yet (the wallet index is asynchronous).</summary>
        internal bool ListLag;

        /// <summary>Reads of these wallets return the document WITHOUT its owner this many more times.</summary>
        internal readonly Dictionary<string, int> LagOwner = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// The identity's authorities, as the gateway's <c>:stream</c> meta read serves them (null: the gateway knows no
        /// keys). With it set, the gateway also serves this identity's own stream document.
        /// </summary>
        internal JsonArray? Authorities;

        /// <summary>The wallet list the gateways answer.</summary>
        internal readonly List<VarnirWallet> Wallets = new List<VarnirWallet>();

        /// <summary>The chain alias of each claim, in order.</summary>
        internal readonly List<string> Claimed = new List<string>();

        internal readonly List<string> ClaimIds = new List<string> { W3, string.Concat(Enumerable.Repeat("c4", 32)), string.Concat(Enumerable.Repeat("c5", 32)) };

        /// <summary>What the gateway SAYS the claimed wallet's address is (null: <c>addr-xx</c>).</summary>
        internal string? ClaimAddress;

        /// <summary>The address the ledger shows once the claim is assigned (null: <c>addr-xx</c>).</summary>
        internal string? LedgerAddressOfClaim;

        /// <summary>Who the ledger says owns a claimed wallet after AssignOwner (default: this identity).</summary>
        internal string AssignedOwner = Id;

        /// <summary>The scanner calls, parsed.</summary>
        internal readonly List<JsonObject> Api = new List<JsonObject>();

        internal readonly Queue<string> ApiRefusals = new Queue<string>();
        internal string ApiResponse = "{\"id\":\"x\",\"url\":\"/pay/x\"}";

        /// <summary>When set, the scanner answers 200 with this body verbatim (not JSON).</summary>
        internal string? ApiRaw;

        /// <summary>The scanner cannot be reached at all (a transport failure).</summary>
        internal bool ApiDown;

        /// <summary>Every stream id a node was asked for, in order.</summary>
        internal readonly List<string> Reads = new List<string>();

        /// <summary>The node (by position) of each read request.</summary>
        internal readonly List<int> ReadNodes = new List<int>();

        /// <summary>Gateway reads of a stream (the fallback path), by id.</summary>
        internal readonly List<string> GatewayStreamReads = new List<string>();

        /// <summary>The token registry: (ledger network, address, symbol, decimals or null).</summary>
        internal readonly List<(string Network, string Address, string Symbol, int? Decimals)> Tokens =
            new List<(string, string, string, int?)>();

        /// <summary>How many open invoices a wallet takes before the ledger refuses with INVOICE_WALLET_FULL.</summary>
        internal int OpenMax = 20;

        /// <summary>Token addresses the registry marks <c>enabled:false</c>.</summary>
        internal readonly HashSet<string> DisabledTokens = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The registry document the NODES serve verbatim (null: built from <see cref="Tokens"/>).</summary>
        internal JsonObject? RawRegistry;

        /// <summary>What the GATEWAYS serve as the token registry (null: the same as the nodes). A lying gateway.</summary>
        internal List<(string Network, string Address, string Symbol, int? Decimals)>? GatewayTokens;

        /// <summary>Runs first on every submit, with the <c>$tx</c>: a test changes the world under the call.</summary>
        internal Action<JsonObject>? BeforeSubmit;

        /// <summary>The ledger's clock (the SDK's is <see cref="VarnirClient.InvoiceNowMs"/>).</summary>
        internal Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>
        /// The umids of the committed invoices-contract transactions, in order. A umid is sha256 of the <c>$tx</c>
        /// bytes as sent (network build 51103 or more), or with <see cref="UmidOfWholeEntry"/> of the whole entry as
        /// sent (below it), so an identical resend has the same umid and is refused "Transaction Exists", as a node does.
        /// </summary>
        internal readonly List<string> Committed = new List<string>();

        /// <summary>The ledger names a transaction by the sha256 of the whole entry (a node below build 51103).</summary>
        internal bool UmidOfWholeEntry;

        /// <summary>The umid of the n-th committed transaction (1-based).</summary>
        internal string Umid(int n) => Committed[n - 1];

        private int _assigns;

        internal InvoiceWorld(
            NetworkConfig? config = null, int nodeReadQuorum = 1, bool nodeReadGatewayFallback = false,
            bool allowSingleNodeInvoiceReads = false)
        {
            Config = config ?? VarnirNetworks.Get();
            Client = new VarnirClient(
                Id, config: Config, privateKey: Key, http: new HttpClient(this),
                nodeReadQuorum: nodeReadQuorum, nodeReadGatewayFallback: nodeReadGatewayFallback,
                allowSingleNodeInvoiceReads: allowSingleNodeInvoiceReads);
            Client.InvoiceRegisterRetryDelay = TimeSpan.Zero;
            Client.ClaimedWalletReadDelays = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero };
            Client.NodeReadTimeout = TimeSpan.FromSeconds(5);
        }

        /// <summary>Fixes both clocks (the SDK's and the ledger's).</summary>
        internal void SetClock(long nowMs)
        {
            Clock = () => nowMs;
            Client.InvoiceNowMs = () => nowMs;
        }

        internal static long RealNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // -- documents --------------------------------------------------------------------------

        internal static VarnirWallet Wallet(string wid, string chain = "niles", string keyMethod = "standard") =>
            new VarnirWallet(wid, "addr-" + wid.Substring(0, 2), chain, "TRX", keyMethod);

        /// <summary>A wallet document, with extra fields given as JSON (<c>{"retired":true}</c>); <c>null</c> removes a field.</summary>
        internal static JsonObject WalletDoc(string wid, string extra = "{}")
        {
            var doc = new JsonObject
            {
                ["owner"] = Id,
                ["network"] = "niles",
                ["address"] = "addr-" + wid.Substring(0, 2),
            };
            foreach (var pair in JsonNode.Parse(extra)!.AsObject().ToList())
            {
                doc.Remove(pair.Key);
                doc[pair.Key] = pair.Value?.DeepClone();
            }
            return doc;
        }

        internal static JsonObject Doc(string json) => JsonNode.Parse(json)!.AsObject();

        internal static string IndexKey(string amount, string token = "#native") =>
            Varnir.Sdk.Invoices.IndexKey("TRX-NILE", token, amount);

        /// <summary>Opens (index entries only) amounts on a wallet, as the wallet's own entries (no invoice streams).</summary>
        internal void Open(string wid, params string[] amounts) => OpenAt(wid, null, amounts);

        /// <summary><see cref="Open"/> with an explicit expiry.</summary>
        internal void OpenAt(string wid, long? expires, params string[] amounts)
        {
            var exp = expires ?? RealNow() + 3_600_000;
            var index = new JsonObject();
            foreach (var a in amounts)
            {
                index[IndexKey(a)] = new JsonObject { ["invoiceId"] = "i" + a, ["expires"] = exp };
            }
            Streams[wid] = WalletDoc(wid);
            Streams[wid]["openInvoices"] = index;
        }

        /// <summary>An open invoice of ANOTHER identity: an index entry and its stream.</summary>
        internal void ForeignOpen(string wid, string amount, long? expires = null)
        {
            var exp = expires ?? RealNow() + 3_600_000;
            var foreign = string.Concat(Enumerable.Repeat("f0", 32)) + amount;
            if (!Streams.ContainsKey(wid)) Streams[wid] = WalletDoc(wid);
            Index(wid)[IndexKey(amount)] = new JsonObject { ["invoiceId"] = foreign, ["expires"] = exp };
            Streams[foreign] = new JsonObject
            {
                ["kind"] = "varnir.invoice", ["state"] = "open", ["creator"] = new string('e', 64), ["wallet"] = wid,
                ["network"] = "TRX-NILE", ["token"] = "#native", ["amount"] = amount, ["expires"] = exp,
            };
        }

        /// <summary>An open invoice of THIS identity with the same expiry but another request's amount.</summary>
        internal string OtherRequestEntry(string wid, string amount, long expires)
        {
            var iid = string.Concat(Enumerable.Repeat("ab", 31)) + "01";
            Index(wid)[IndexKey(amount)] = new JsonObject { ["invoiceId"] = iid, ["expires"] = expires };
            Streams[iid] = new JsonObject
            {
                ["kind"] = "varnir.invoice", ["state"] = "open", ["creator"] = Id, ["wallet"] = wid,
                ["network"] = "TRX-NILE", ["token"] = "#native", ["amount"] = amount, ["expires"] = expires,
            };
            return iid;
        }

        internal JsonObject Index(string wid)
        {
            var wallet = Streams[wid];
            if (wallet["openInvoices"] is not JsonObject index)
            {
                index = new JsonObject();
                wallet["openInvoices"] = index;
            }
            return index;
        }

        internal string InvoiceId(string umid) => Varnir.Sdk.Invoices.IdOf(umid);

        internal SentTx Last => Sent[Sent.Count - 1];

        internal static string SentWallet(SentTx tx) => tx.Wallet;

        // -- the ledger -------------------------------------------------------------------------

        private int NodeIndex(string url)
        {
            for (var i = 0; i < Config.LedgerNodes.Count; i++)
            {
                if (url.StartsWith(Config.LedgerNodes[i].TrimEnd('/') + "/", StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private static string Rejection(string message) =>
            new JsonObject
            {
                ["$summary"] = new JsonObject
                {
                    ["total"] = 4, ["vote"] = 0, ["commit"] = 0, ["errors"] = new JsonArray(JsonValue.Create(message)),
                },
            }.ToJsonString();

        private sealed class Plan
        {
            internal string? Refuse;
            internal bool RefuseAfterTransport;
            internal bool Lost;
            internal string? Body;
            internal string CallBody = string.Empty;
            internal readonly HashSet<int> Nodes = new HashSet<int>();
        }

        private Plan _plan = new Plan();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            var node = NodeIndex(url);

            if (node >= 0)
            {
                if (request.Method == HttpMethod.Post && url.EndsWith("/a/stream", StringComparison.Ordinal))
                {
                    return ReadStreams(node, body!);
                }
                if (request.Method == HttpMethod.Post)
                {
                    return Submit(node, body!);
                }
            }
            if (url.Contains("/pregen-pool/claim/")) return Claim(url);
            if (url.Contains("/users/") && url.EndsWith("/wallets", StringComparison.Ordinal)) return ListWallets();
            if (url.Contains("/console/stream/" + Config.TokenRegistryStream)) return TokenRegistry();
            if (Authorities != null && (url.EndsWith(Id + "%3Astream", StringComparison.Ordinal) || url.EndsWith(Id + ":stream", StringComparison.Ordinal)))
            {
                return Json(new JsonObject { ["authorities"] = Authorities.DeepClone() }.ToJsonString());
            }
            if (Authorities != null && url.EndsWith("/console/stream/" + Id, StringComparison.Ordinal) && Streams.TryGetValue(Id, out var own))
            {
                return Json(own.ToJsonString());
            }
            if (url.Contains("/console/stream/"))
            {
                GatewayStreamReads.Add(url);
                return Json("{\"notFound\":true}");
            }
            if (url.EndsWith("/api/invoices", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                return Scanner(request, body!);
            }
            throw new HttpRequestException("the fake world does not serve " + request.Method + " " + url);
        }

        // -- reads ------------------------------------------------------------------------------

        private HttpResponseMessage ReadStreams(int node, string body)
        {
            var ids = JsonNode.Parse(body)!["$streams"]!.AsArray()
                .Select(n => n!.GetValue<string>()).Where(s => !s.EndsWith(":stream", StringComparison.Ordinal)).ToList();
            var output = new JsonArray();
            foreach (var id in ids)
            {
                Reads.Add(id);
                ReadNodes.Add(node);
                if (Unreadable.Contains(id)) return Json("{\"error\":\"unavailable\"}", HttpStatusCode.ServiceUnavailable);
                if (id == Config.TokenRegistryStream) Streams[id] = RawRegistry ?? RegistryDoc(Tokens);
                if (!Streams.TryGetValue(id, out var stream)) continue;
                // A fresh copy each time, as a read is: a held reference never sees later commits.
                var copy = stream.DeepClone().AsObject();
                if (LagOwner.TryGetValue(id, out var lag) && lag > 0)
                {
                    LagOwner[id] = lag - 1;
                    copy.Remove("owner");
                }
                var doc = new JsonObject { ["_id"] = id, ["_rev"] = "1" };
                foreach (var pair in copy.ToList()) doc[pair.Key] = pair.Value?.DeepClone();
                output.Add(doc);
            }
            return Json(output.ToJsonString());
        }

        private HttpResponseMessage ListWallets()
        {
            var rows = new JsonArray();
            foreach (var w in Wallets)
            {
                rows.Add(new JsonObject
                {
                    ["id"] = w.Id, ["address"] = w.Address, ["network"] = w.Chain, ["key_method"] = w.KeyMethod,
                });
            }
            return Json(rows.ToJsonString());
        }

        private HttpResponseMessage TokenRegistry() =>
            Json(RegistryDoc(GatewayTokens ?? Tokens).ToJsonString());

        private JsonObject RegistryDoc(List<(string Network, string Address, string Symbol, int? Decimals)> list)
        {
            var tokens = new JsonObject();
            foreach (var t in list)
            {
                if (tokens[t.Network] is not JsonObject network)
                {
                    network = new JsonObject();
                    tokens[t.Network] = network;
                }
                var entry = new JsonObject { ["symbol"] = t.Symbol };
                if (t.Decimals.HasValue) entry["decimals"] = t.Decimals.Value;
                entry["enabled"] = !DisabledTokens.Contains(t.Address);
                network[t.Address] = entry;
            }
            return new JsonObject { ["tokens"] = tokens };
        }

        private HttpResponseMessage Claim(string url)
        {
            var wid = ClaimIds[Claimed.Count];
            var alias = Uri.UnescapeDataString(url.Substring(url.IndexOf("/pregen-pool/claim/", StringComparison.Ordinal) + "/pregen-pool/claim/".Length).Split('/')[0]);
            Claimed.Add(alias);
            // Before AssignOwner a pool wallet has no owner.
            Streams[wid] = new JsonObject
            {
                ["network"] = alias,
                ["address"] = LedgerAddressOfClaim ?? "addr-" + wid.Substring(0, 2),
            };
            return Json(new JsonObject
            {
                ["id"] = wid, ["address"] = ClaimAddress ?? "addr-" + wid.Substring(0, 2), ["key_method"] = "standard",
            }.ToJsonString());
        }

        private HttpResponseMessage Scanner(HttpRequestMessage request, string body)
        {
            if (ApiDown) throw new HttpRequestException("simulated: the scanner is down");
            // The scanner checks the signed call: "<route>\n<timestamp>\n<body>", the same helper as list_invoices.
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var signed = "POST /api/invoices\n" + headers["X-Varnir-Timestamp"] + "\n" + body;
            if (!Signing.VerifyPayload(signed, headers["X-Varnir-Signature"], Signing.PublicKeyForPrivateKey(Key)))
            {
                return Json("{\"error\":\"bad signature\"}", HttpStatusCode.Unauthorized);
            }
            if (ApiRefusals.Count > 0)
            {
                return Json(new JsonObject { ["error"] = ApiRefusals.Dequeue() }.ToJsonString(), HttpStatusCode.BadRequest);
            }
            Api.Add(JsonNode.Parse(body)!.AsObject());
            return Json(ApiRaw ?? ApiResponse);
        }

        // -- submits ----------------------------------------------------------------------------

        private HttpResponseMessage Submit(int node, string body)
        {
            // A new submit call: other bytes, or these bytes offered again to a node this call already tried (a
            // resend). One call offers its body to each node at most once.
            if (body != _plan.CallBody || _plan.Nodes.Contains(node))
            {
                _plan = Decide(body);
                _plan.CallBody = body;
            }
            var plan = _plan;
            var first = plan.Nodes.Count == 0;
            plan.Nodes.Add(node);
            if (plan.Lost) throw new HttpRequestException("simulated: the reply was lost");
            if (plan.Refuse != null)
            {
                if (plan.RefuseAfterTransport && first) throw new HttpRequestException("simulated: node 1 timed out");
                return Json(Rejection(plan.Refuse));
            }
            return Json(plan.Body!);
        }

        private Plan Decide(string body)
        {
            var envelope = JsonNode.Parse(body)!.AsObject();
            var txRaw = JsonDocument.Parse(body).RootElement.GetProperty("$tx").GetRawText();
            var tx = envelope["$tx"]!.AsObject();
            var contract = tx["$contract"]!.GetValue<string>();

            // The signature verifies over the exact bytes sent, whatever the key type.
            var sigs = envelope["$sigs"]!.AsObject();
            var publicKey = Signing.PublicKeyForPrivateKey(Key);
            if (!sigs.TryGetPropertyValue(Id, out var sig) || !Signing.VerifyPayload(txRaw, sig!.GetValue<string>(), publicKey))
            {
                return new Plan { Refuse = "Signature Incorrect (the fake ledger could not verify $sigs[" + Id + "])" };
            }

            if (contract.StartsWith(Config.Contract("assignOwner"), StringComparison.Ordinal))
            {
                foreach (var pair in tx["$o"]!.AsObject())
                {
                    var wid = pair.Value!["$stream"]!.GetValue<string>();
                    if (Streams.TryGetValue(wid, out var doc))
                    {
                        doc["owner"] = AssignedOwner;
                        if (!ListLag) Wallets.Add(new VarnirWallet(wid, doc["address"]!.GetValue<string>(), "niles", "TRX", "standard"));
                    }
                }
                _assigns++;
                return Ok(Commit("assign-" + _assigns, false));
            }

            var sent = new SentTx { Envelope = envelope, TxRaw = txRaw };
            Sent.Add(sent);
            BeforeSubmit?.Invoke(tx);

            if (Refusals.Count > 0)
            {
                return new Plan { Refuse = Refusals.Dequeue(), RefuseAfterTransport = RefusalsAfterTransportFailure };
            }
            // The engine's own duplicate check comes before any contract runs: the same signed bytes again are refused.
            var umid = Sha256Hex(UmidOfWholeEntry ? body : txRaw);
            if (Committed.Contains(umid)) return new Plan { Refuse = "Transaction Exists : " + umid };
            var refusal = Enforce(tx);
            if (refusal != null) return new Plan { Refuse = refusal };

            Committed.Add(umid);
            ApplyCommit(tx, umid);
            if (CommitThen != null)
            {
                var message = CommitThen;
                CommitThen = null;
                return new Plan { Refuse = message, RefuseAfterTransport = CommitThenAfterTransportFailure };
            }
            if (LoseReply > 0)
            {
                LoseReply--;
                return new Plan { Lost = true };
            }
            return Ok(Commit(umid, NoUmid));
        }

        private static Plan Ok(string body) => new Plan { Body = body };

        internal static string Sha256Hex(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return string.Concat(sha.ComputeHash(new UTF8Encoding(false).GetBytes(text)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static string Commit(string umid, bool withoutUmid) =>
            withoutUmid
                ? "{\"$summary\":{\"vote\":3,\"commit\":1}}"
                : "{\"$umid\":\"" + umid + "\",\"$summary\":{\"total\":3,\"vote\":3,\"commit\":1},\"$streams\":{\"new\":[]}}";

        /// <summary>The contract's own refusals, so a test cannot sign what the ledger would refuse.</summary>
        private string? Enforce(JsonObject tx)
        {
            var entry = tx["$entry"]!.GetValue<string>();
            if (entry == "cancel")
            {
                var iid = tx["$o"]!["invoice"]!["$stream"]!.GetValue<string>();
                if (!Streams.TryGetValue(iid, out var inv)) return "Invoices - $o.invoice is not an invoice";
                if (inv["creator"]?.GetValue<string>() != Id) return "Invoices - only the creator may cancel an invoice";
                if (inv["state"]?.GetValue<string>() != "open") return "Invoices - this invoice is " + inv["state"] + ", not open";
                return null;
            }
            if (entry != "create") return null;

            var wid = tx["$o"]!["wallet"]!["$stream"]!.GetValue<string>();
            var invoice = tx["$i"]!["owner"]!["invoice"]!.AsObject();
            if (!Streams.TryGetValue(wid, out var wallet)) return "Invoices - $o.wallet is not a wallet";
            if (wallet["owner"]?.GetValue<string>() != Id)
            {
                return "Invoices - the wallet is not the creator's: an invoice is paid to a wallet its creator owns";
            }
            foreach (var field in new[] { "retired", "mpcFrozen", "mpcPurged" })
            {
                if (wallet.ContainsKey(field)) return "Invoices - the wallet cannot take an invoice: the wallet is " + field;
            }
            // A member-signed create (the shard in $o.tenant) may use a wallet carrying its own tenancy's deposit fee.
            var tenantTag = tx["$i"]!["owner"]!["tenant"];
            var ownTenancy = tx["$o"]!["tenant"] != null && tenantTag != null
                && wallet["depositFeeRule"] is JsonObject feeRule
                && feeRule["tenantId"]?.GetValue<string>() == tenantTag["id"]!.GetValue<string>();
            if (wallet["depositFeeRule"] != null && !ownTenancy)
            {
                return "Invoices - this wallet carries its tenancy's deposit fee: create the invoice through that tenancy's gateway";
            }

            var now = Clock();
            var open = new Dictionary<string, JsonNode>();
            if (wallet["openInvoices"] is JsonObject index)
            {
                foreach (var pair in index)
                {
                    if (pair.Value!["expires"]!.GetValue<long>() > now) open[pair.Key] = pair.Value;
                }
            }
            var network = invoice["network"]!.GetValue<string>();
            var token = invoice["token"]!.GetValue<string>();
            var amount = invoice["amount"]!.GetValue<string>();
            if (open.ContainsKey(Varnir.Sdk.Invoices.IndexKey(network, token, amount)))
            {
                var next = System.Numerics.BigInteger.Parse(amount, CultureInfo.InvariantCulture) + 1;
                while (open.ContainsKey(Varnir.Sdk.Invoices.IndexKey(network, token, next.ToString(CultureInfo.InvariantCulture)))) next += 1;
                return "Invoices - INVOICE_AMOUNT_TAKEN " + next.ToString(CultureInfo.InvariantCulture)
                    + ": an open invoice on this wallet already asks for " + amount;
            }
            if (open.Count >= OpenMax) return "Invoices - INVOICE_WALLET_FULL: this wallet already has " + OpenMax + " open invoices";
            return null;
        }

        /// <summary>What a committed transaction does to the wallet and the invoice stream.</summary>
        internal void ApplyCommit(JsonObject tx, string umid)
        {
            var entry = tx["$entry"]!.GetValue<string>();
            if (entry == "create")
            {
                var wid = tx["$o"]!["wallet"]!["$stream"]!.GetValue<string>();
                var invoice = tx["$i"]!["owner"]!["invoice"]!.AsObject();
                var iid = Varnir.Sdk.Invoices.IdOf(umid);
                if (!Streams.ContainsKey(wid)) Streams[wid] = WalletDoc(wid);
                Index(wid)[Varnir.Sdk.Invoices.IndexKey(
                    invoice["network"]!.GetValue<string>(), invoice["token"]!.GetValue<string>(), invoice["amount"]!.GetValue<string>())] =
                    new JsonObject { ["invoiceId"] = iid, ["expires"] = invoice["expires"]!.GetValue<long>() };
                var record = new JsonObject
                {
                    ["kind"] = "varnir.invoice", ["state"] = "open", ["creator"] = Id, ["wallet"] = wid, ["umid"] = umid,
                };
                foreach (var pair in invoice.ToList()) record[pair.Key] = pair.Value?.DeepClone();
                Streams[iid] = record;
            }
            else if (entry == "cancel")
            {
                var iid = tx["$o"]!["invoice"]!["$stream"]!.GetValue<string>();
                var wid = tx["$o"]!["wallet"]!["$stream"]!.GetValue<string>();
                var inv = Streams[iid];
                inv["state"] = "cancelled";
                inv["closedUmid"] = umid;
                if (Streams.TryGetValue(wid, out var wallet) && wallet["openInvoices"] is JsonObject index
                    && inv["network"] != null && inv["token"] != null && inv["amount"] != null)
                {
                    index.Remove(Varnir.Sdk.Invoices.IndexKey(
                        inv["network"]!.GetValue<string>(), inv["token"]!.GetValue<string>(), inv["amount"]!.GetValue<string>()));
                }
            }
        }
    }
}
