using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>A GET answer the wallet-check chain reader needs: a status and, when it was 2xx and JSON, the body.</summary>
    public sealed class WalletCheckFetchResponse
    {
        /// <summary>The HTTP status (0 for none).</summary>
        public int Status { get; }

        /// <summary>The parsed body, or null when the answer was not 2xx or not JSON.</summary>
        public JsonElement? Body { get; }

        /// <summary>A 2xx status.</summary>
        public bool Ok => Status >= 200 && Status < 300;

        /// <summary>Creates a response.</summary>
        public WalletCheckFetchResponse(int status, JsonElement? body)
        {
            Status = status;
            Body = body;
        }
    }

    /// <summary>A GET for the wallet-check chain reader (TronGrid reads). Throw on a network error.</summary>
    public delegate Task<WalletCheckFetchResponse> WalletCheckFetch(string url, CancellationToken ct);

    /// <summary>
    /// Pacing, caps and clocks for the chain read behind <see cref="VarnirClient.CheckWalletAsync"/>.
    /// The defaults suit TronGrid's keyless limit, which held about 1 request a second per IP when
    /// measured on 2026-10-23, then a 2-second suspension (and 403s when hammered).
    /// </summary>
    public sealed class WalletCheckFetchOptions
    {
        /// <summary>Hard cap: never more than this many request starts in any second.</summary>
        public int MaxRps { get; set; } = 3;

        /// <summary>The pace the read starts at (never above <see cref="MaxRps"/>).</summary>
        public double StartRps { get; set; } = 1;

        /// <summary>The pace falls to this after rate-limit answers.</summary>
        public double MinRps { get; set; } = 1;

        /// <summary>Extra spacing on top of the 1 s window, for network jitter.</summary>
        public int RpsMarginMs { get; set; } = 50;

        /// <summary>Time budget for a Basic read, ms.</summary>
        public long BasicBudgetMs { get; set; } = 20000;

        /// <summary>Time budget for a Deep read, ms.</summary>
        public long DeepBudgetMs { get; set; } = 60000;

        /// <summary>Days read by a Basic check.</summary>
        public int BasicWindowDays { get; set; } = 30;

        /// <summary>Days read by a Deep dive.</summary>
        public int DeepWindowDays { get; set; } = 90;

        /// <summary>Transfer page cap, Basic.</summary>
        public int BasicTransferPages { get; set; } = 10;

        /// <summary>Native transaction page cap, Basic.</summary>
        public int BasicTxPages { get; set; } = 3;

        /// <summary>Transfer page cap, Deep.</summary>
        public int DeepTransferPages { get; set; } = 100;

        /// <summary>Native transaction page cap, Deep.</summary>
        public int DeepTxPages { get; set; } = 20;

        /// <summary>Rows per page.</summary>
        public int PageSize { get; set; } = 200;

        /// <summary>Retries of a rate-limited or failed GET.</summary>
        public int MaxRetries { get; set; } = 3;

        /// <summary>First back-off, ms (doubles each retry). TronGrid suspends for 2 s; a retry at exactly 2 s was still refused live.</summary>
        public int BackoffMs { get; set; } = 2500;

        /// <summary>Counterparty accounts read, Basic.</summary>
        public int BasicCounterparties { get; set; } = 5;

        /// <summary>Counterparty accounts read, Deep.</summary>
        public int DeepCounterparties { get; set; } = 20;

        /// <summary>Top counterparties of the 30-day slice, read on both depths so the score matches.</summary>
        public int SliceCounterparties { get; set; } = 5;

        /// <summary>The clock, ms since epoch (default: the system clock). Settable for tests.</summary>
        public Func<long>? Now { get; set; }

        /// <summary>Waits <c>ms</c> (default: <c>Task.Delay</c>). Settable for tests.</summary>
        public Func<int, CancellationToken, Task>? Sleep { get; set; }
    }

    /// <summary>
    /// The chain reader: reads a TRON address's recent history from TronGrid, from the SDK host's own
    /// IP, keyless, and builds the upload <c>POST /api/check</c> takes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A copy of the scanner's browser reader, kept equivalent in what it uploads: the backend validates
    /// the upload strictly and spot-checks it against the chain, so the readers must agree. Token names
    /// and symbols are dropped here and never uploaded (they are a prompt-injection channel). A hard time
    /// budget (20 s Basic, 60 s Deep) returns whatever was read, flagged <c>partial</c>.
    /// </para>
    /// <para>Every request goes through one pacer that never starts more than <c>MaxRps</c> requests in any second; 429/403/5xx answers back off and retry.</para>
    /// </remarks>
    internal static class WalletCheckFetcher
    {
        internal const string TronUsdt = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
        internal const string TronNileUsdt = "TXYZopYRdj2D9XRtbG411XZZ3kM5VkAeBf";
        internal const string TronGridBase = "https://api.trongrid.io";
        internal const string TronGridNileBase = "https://nile.trongrid.io";

        private const long Day = 86400000;
        private const long ScoreWindowMs = 30 * Day;

        internal static string BaseOf(string chain) => chain == "tron-nile" ? TronGridNileBase : TronGridBase;

        private static string UsdtOf(string chain) => chain == "tron-nile" ? TronNileUsdt : TronUsdt;

        private static readonly Regex Hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex TronHex = new Regex("^41[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);
        private static readonly Regex Digits = new Regex("^(0|[1-9][0-9]{0,39})$", RegexOptions.CultureInvariant);
        private static readonly Regex Signature = new Regex("^[0-9a-fA-F]{130}$", RegexOptions.CultureInvariant);
        private static readonly Regex ContractType = new Regex("^[A-Za-z]{1,64}$", RegexOptions.CultureInvariant);

        // ---- addresses --------------------------------------------------------------------

        /// <summary>True for a well-formed TRON base58check address (<c>T...</c>, 34 characters, version byte 0x41, valid checksum).</summary>
        internal static bool IsTronAddress(string? address)
        {
            if (address is null || address.Length != 34 || address[0] != 'T') return false;
            try
            {
                var payload = Bitcoin.Base58CheckDecode(address);
                return payload.Length == 21 && payload[0] == 0x41;
            }
            catch (VarnirException)
            {
                return false;
            }
        }

        private static byte[] HexToBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }

        /// <summary>"41..." hex (42 chars) to base58check.</summary>
        internal static string TronHexToBase58(string hex)
        {
            if (!TronHex.IsMatch(hex)) throw new FormatException("not a TRON hex address");
            return Bitcoin.Base58CheckEncode(HexToBytes(hex.ToLowerInvariant()));
        }

        /// <summary>base58 or 41-hex to base58, or null.</summary>
        private static string? ToTron(JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.String) return null;
            var text = v.GetString()!;
            if (IsTronAddress(text)) return text;
            if (TronHex.IsMatch(text)) return TronHexToBase58(text);
            return null;
        }

        private static string? DigitsOf(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.Number)
            {
                var d = v.GetDouble();
                if (!double.IsNaN(d) && !double.IsInfinity(d) && Math.Floor(d) == d && d >= 0 && d <= 9007199254740991d)
                {
                    return ((long)d).ToString(CultureInfo.InvariantCulture);
                }
                return null;
            }
            return v.ValueKind == JsonValueKind.String && Digits.IsMatch(v.GetString()!) ? v.GetString() : null;
        }

        private static bool SafeInt(JsonElement v, out long value)
        {
            value = 0;
            if (v.ValueKind != JsonValueKind.Number) return false;
            var d = v.GetDouble();
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Floor(d) != d || Math.Abs(d) > 9007199254740991d) return false;
            value = (long)d;
            return true;
        }

        private static JsonElement Prop(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? v : default;

        private static bool IsObj(JsonElement v) => v.ValueKind == JsonValueKind.Object;

        /// <summary>
        /// The proxy's next-page link (<c>meta.links.next</c>, an <c>/api/check/chain/...</c> URL) turned back
        /// into a TronGrid one, so the reader's same-host rule still holds; a link that is not one is removed.
        /// The pairs other than <c>chain</c> and <c>identity</c> keep their original text.
        /// </summary>
        internal static JsonElement RewriteProxyNextLink(JsonElement body, string chain)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(body.GetRawText());
            if (node is System.Text.Json.Nodes.JsonObject root &&
                root["meta"] is System.Text.Json.Nodes.JsonObject meta &&
                meta["links"] is System.Text.Json.Nodes.JsonObject links &&
                links["next"] is System.Text.Json.Nodes.JsonValue nextValue &&
                nextValue.TryGetValue<string>(out var next))
            {
                const string prefix = "/api/check/chain/";
                try
                {
                    var n = new Uri(next);
                    if (n.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        var kept = n.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries)
                            .Where(pair =>
                            {
                                var name = pair.Split('=')[0];
                                return name != "chain" && name != "identity";
                            })
                            .ToList();
                        links["next"] = BaseOf(chain) + "/" + n.AbsolutePath.Substring(prefix.Length) +
                                        (kept.Count > 0 ? "?" + string.Join("&", kept) : string.Empty);
                    }
                    else
                    {
                        links.Remove("next");
                    }
                }
                catch (UriFormatException)
                {
                    links.Remove("next");
                }
            }
            using var document = JsonDocument.Parse(node!.ToJsonString());
            return document.RootElement.Clone();
        }

        // ---- the upload (the shape POST /api/check validates) ------------------------------

        internal sealed class Permission
        {
            internal long Id;
            internal long Threshold;
            internal List<(string Address, long Weight)> Keys = new List<(string, long)>();
        }

        internal sealed class Account
        {
            internal bool Activated;
            internal long? CreateTime;
            internal string BalanceSun = "0";
            internal string UsdtBalance = "0";
            internal Permission? Owner;
            internal List<Permission> Active = new List<Permission>();
            internal long? LastBeforeWindow;
        }

        internal sealed class Transfer
        {
            internal string Txid = string.Empty;
            internal long Ts;
            internal string Token = string.Empty;
            internal string From = string.Empty;
            internal string To = string.Empty;
            internal string Amount = string.Empty;
        }

        internal sealed class OutgoingTx
        {
            internal string Txid = string.Empty;
            internal long Ts;
            internal string Type = string.Empty;
            internal string From = string.Empty;
            internal string? To;
            internal string? AmountSun;
            internal bool Ok;
            internal List<string> Signatures = new List<string>();
        }

        internal sealed class Upload
        {
            internal string Chain = "tron";
            internal string Address = string.Empty;
            internal string Depth = "basic";
            internal long FetchedAt;
            internal long WindowFrom;
            internal long WindowTo;
            internal Account Account = new Account();
            internal List<Transfer> Transfers = new List<Transfer>();
            internal List<OutgoingTx> OutgoingTxs = new List<OutgoingTx>();
            internal List<KeyValuePair<string, (bool Activated, long? CreateTime)>> Counterparties =
                new List<KeyValuePair<string, (bool, long?)>>();
            internal bool Truncated;
            internal bool Partial;
        }

        /// <summary>True when the account has more than one key on its owner or any active permission (the Deep dive signer add-on applies).</summary>
        internal static bool IsMultiKeyAccount(Account account) =>
            (account.Owner?.Keys.Count ?? 0) > 1 || account.Active.Any(p => p.Keys.Count > 1);

        private static JsonObject PermissionJson(Permission p)
        {
            var keys = new JsonArray();
            foreach (var key in p.Keys)
            {
                var k = new JsonObject();
                k.Set("address", key.Address);
                k.Set("weight", key.Weight);
                keys.Add(k);
            }
            var o = new JsonObject();
            o.Set("id", p.Id);
            o.Set("threshold", p.Threshold);
            o.Set("keys", keys);
            return o;
        }

        private static void SetNullable(JsonObject o, string name, long? value)
        {
            if (value.HasValue) o.Set(name, value.Value);
            else o.SetNull(name);
        }

        /// <summary>The upload as the body of <c>POST /api/check</c>, in the reference's field order.</summary>
        internal static JsonObject ToJson(Upload u)
        {
            var window = new JsonObject();
            window.Set("from", u.WindowFrom);
            window.Set("to", u.WindowTo);

            var account = new JsonObject();
            account.Set("activated", u.Account.Activated);
            SetNullable(account, "create_time", u.Account.CreateTime);
            account.Set("balance_sun", u.Account.BalanceSun);
            account.Set("usdt_balance", u.Account.UsdtBalance);
            if (u.Account.Owner != null) account.Set("owner", PermissionJson(u.Account.Owner));
            else account.SetNull("owner");
            var active = new JsonArray();
            foreach (var p in u.Account.Active) active.Add(PermissionJson(p));
            account.Set("active", active);
            SetNullable(account, "last_before_window", u.Account.LastBeforeWindow);

            var transfers = new JsonArray();
            foreach (var t in u.Transfers)
            {
                var o = new JsonObject();
                o.Set("txid", t.Txid);
                o.Set("ts", t.Ts);
                o.Set("token", t.Token);
                o.Set("from", t.From);
                o.Set("to", t.To);
                o.Set("amount", t.Amount);
                transfers.Add(o);
            }

            var txs = new JsonArray();
            foreach (var t in u.OutgoingTxs)
            {
                var o = new JsonObject();
                o.Set("txid", t.Txid);
                o.Set("ts", t.Ts);
                o.Set("type", t.Type);
                o.Set("from", t.From);
                if (t.To != null) o.Set("to", t.To); else o.SetNull("to");
                if (t.AmountSun != null) o.Set("amount_sun", t.AmountSun); else o.SetNull("amount_sun");
                o.Set("ok", t.Ok);
                var signatures = new JsonArray();
                foreach (var s in t.Signatures) signatures.Add(s);
                o.Set("signatures", signatures);
                txs.Add(o);
            }

            var counterparties = new JsonObject();
            foreach (var cp in u.Counterparties)
            {
                var o = new JsonObject();
                o.Set("activated", cp.Value.Activated);
                SetNullable(o, "create_time", cp.Value.CreateTime);
                counterparties.Set(cp.Key, o);
            }

            var upload = new JsonObject();
            upload.Set("v", 1L);
            upload.Set("chain", u.Chain);
            upload.Set("address", u.Address);
            upload.Set("depth", u.Depth);
            upload.Set("fetched_at", u.FetchedAt);
            upload.Set("window", window);
            upload.Set("account", account);
            upload.Set("transfers", transfers);
            upload.Set("outgoing_txs", txs);
            upload.Set("counterparties", counterparties);
            upload.Set("truncated", u.Truncated);
            upload.Set("partial", u.Partial);
            return upload;
        }

        // ---- the reader --------------------------------------------------------------------

        private sealed class OutOfTime : Exception
        {
        }

        /// <summary>Progress callback for the read: phase, requests so far, page.</summary>
        internal delegate void ReadProgress(string phase, int requests, int page);

        /// <summary>Reads <paramref name="address"/>'s history for a <paramref name="depth"/> check and returns the upload. Throws only when the account itself can't be read.</summary>
        internal static async Task<Upload> FetchTronUploadAsync(
            string address, string depth, string chain, WalletCheckFetch fetch, WalletCheckFetchOptions? options,
            ReadProgress? onProgress, CancellationToken ct)
        {
            if (!IsTronAddress(address)) throw new FormatException("Not a TRON address.");
            var opt = options ?? new WalletCheckFetchOptions();
            var now = opt.Now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var sleep = opt.Sleep ?? ((ms, token) => Task.Delay(ms, token));
            var deep = depth == "deep";
            var budgetMs = deep ? opt.DeepBudgetMs : opt.BasicBudgetMs;
            var windowDays = deep ? opt.DeepWindowDays : opt.BasicWindowDays;
            var transferPages = deep ? opt.DeepTransferPages : opt.BasicTransferPages;
            var txPages = deep ? opt.DeepTxPages : opt.BasicTxPages;
            var counterpartyCap = deep ? opt.DeepCounterparties : opt.BasicCounterparties;

            var baseUrl = BaseOf(chain);
            var usdt = UsdtOf(chain);
            var started = now();
            var deadline = started + budgetMs;
            var to = started;
            var from = to - windowDays * Day;
            var starts = new List<long>();
            var requests = 0;
            // Starts at startRps and halves on each 429/403, down to minRps. A 429 costs 2.5 s or
            // more, so starting slow is faster.
            var rate = Math.Min(opt.StartRps, opt.MaxRps);
            var partial = false;
            var truncated = false;

            void CheckAbort()
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            }

            // Waits until a request may start without breaking maxRps, within the budget.
            async Task Pace()
            {
                for (;;)
                {
                    CheckAbort();
                    var t = now();
                    if (t >= deadline) throw new OutOfTime();
                    // Two rules: never maxRps starts in any (1 s + margin) window, and an even gap
                    // between starts (bursting tripped the keyless limiter live).
                    var recent = starts.Where(s => s > t - 1000 - opt.RpsMarginMs).ToList();
                    var gap = 1000 / rate + opt.RpsMarginMs;
                    double waitWindow = recent.Count < opt.MaxRps ? 0 : recent[recent.Count - opt.MaxRps] + 1000 + opt.RpsMarginMs - t;
                    double waitGap = starts.Count == 0 ? 0 : starts[starts.Count - 1] + gap - t;
                    var wait = Math.Max(waitWindow, waitGap);
                    if (wait <= 0)
                    {
                        starts.Add(t);
                        return;
                    }
                    if (t + wait >= deadline) throw new OutOfTime();
                    await sleep((int)Math.Max(1, Math.Ceiling(wait)), ct).ConfigureAwait(false);
                }
            }

            // One GET with pacing and back-off. Null on a non-retryable failure.
            async Task<JsonElement?> Get(string url, string phase, int page)
            {
                for (var attempt = 0; ; attempt++)
                {
                    await Pace().ConfigureAwait(false);
                    var status = 0;
                    JsonElement? body = null;
                    try
                    {
                        var res = await fetch(url, ct).ConfigureAwait(false);
                        status = res.Status;
                        if (res.Ok) body = res.Body;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        status = 0; // network error: retry
                    }
                    requests += 1;
                    onProgress?.Invoke(phase, requests, page);
                    CheckAbort();
                    if (status >= 200 && status < 300) return body.HasValue && IsObj(body.Value) ? body : null;
                    if (status == 429 || status == 403) rate = Math.Max(opt.MinRps, rate / 2);
                    var retryable = status == 0 || status == 429 || status == 403 || status >= 500;
                    if (!retryable || attempt >= opt.MaxRetries) return null;
                    var backoff = opt.BackoffMs * (long)Math.Pow(2, attempt);
                    if (now() + backoff >= deadline) throw new OutOfTime();
                    await sleep((int)backoff, ct).ConfigureAwait(false);
                }
            }

            bool SameHost(JsonElement next)
            {
                if (next.ValueKind != JsonValueKind.String) return false;
                try
                {
                    return new Uri(next.GetString()!).GetLeftPart(UriPartial.Authority) == new Uri(baseUrl).GetLeftPart(UriPartial.Authority);
                }
                catch (UriFormatException)
                {
                    return false;
                }
            }

            JsonElement NextLink(JsonElement body)
            {
                var meta = Prop(body, "meta");
                var links = Prop(meta, "links");
                return Prop(links, "next");
            }

            // 1. The account. Without it nothing can be said, so failure is an error.
            JsonElement? accountBody;
            try
            {
                accountBody = await Get($"{baseUrl}/v1/accounts/{address}", "account", 1).ConfigureAwait(false);
            }
            catch (OutOfTime)
            {
                throw new InvalidOperationException("Couldn't read the account in time.");
            }
            if (accountBody is null || Prop(accountBody.Value, "data").ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Couldn't read the account from TronGrid.");
            }
            var dataRows = Prop(accountBody.Value, "data");
            var account = NormaliseAccount(dataRows.GetArrayLength() > 0 ? dataRows[0] : default, address, usdt);

            var transfers = new List<Transfer>();
            var outgoing = new List<OutgoingTx>();
            var counterparties = new List<KeyValuePair<string, (bool, long?)>>();

            try
            {
                // 2. USDT transfers in the window, newest first.
                string? url = $"{baseUrl}/v1/accounts/{address}/transactions/trc20?limit={opt.PageSize}&contract_address={usdt}&min_timestamp={from}";
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 1; url != null; page++)
                {
                    if (page > transferPages)
                    {
                        truncated = true;
                        break;
                    }
                    var body = await Get(url, "transfers", page).ConfigureAwait(false);
                    if (body is null || Prop(body.Value, "data").ValueKind != JsonValueKind.Array)
                    {
                        partial = true;
                        break;
                    }
                    foreach (var row in Prop(body.Value, "data").EnumerateArray())
                    {
                        var t = NormaliseTransfer(row, address, from, to);
                        if (t is null) continue;
                        var key = $"{t.Txid}|{t.Token}|{t.From}|{t.To}|{t.Amount}";
                        if (!seen.Add(key)) continue;
                        transfers.Add(t);
                    }
                    var next = NextLink(body.Value);
                    if (next.ValueKind == JsonValueKind.Undefined) url = null;
                    else if (SameHost(next)) url = next.GetString();
                    else
                    {
                        partial = true;
                        url = null;
                    }
                }

                // 3. Lifetime fact: the newest USDT transfer before the window.
                var before = await Get(
                    $"{baseUrl}/v1/accounts/{address}/transactions/trc20?limit=1&contract_address={usdt}&max_timestamp={from - 1}",
                    "before-window", 1).ConfigureAwait(false);
                if (before != null && Prop(before.Value, "data").ValueKind == JsonValueKind.Array)
                {
                    var rows = Prop(before.Value, "data");
                    var first = rows.GetArrayLength() > 0 ? rows[0] : default;
                    var ts = Prop(first, "block_timestamp");
                    account.LastBeforeWindow = IsObj(first) && SafeInt(ts, out var tsValue) && tsValue < from ? tsValue : (long?)null;
                }
                else
                {
                    partial = true;
                }

                // 4. Native transactions sent by the address.
                url = $"{baseUrl}/v1/accounts/{address}/transactions?only_from=true&limit={opt.PageSize}&min_timestamp={from}";
                var seenTx = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 1; url != null; page++)
                {
                    if (page > txPages)
                    {
                        truncated = true;
                        break;
                    }
                    var body = await Get(url, "txs", page).ConfigureAwait(false);
                    if (body is null || Prop(body.Value, "data").ValueKind != JsonValueKind.Array)
                    {
                        partial = true;
                        break;
                    }
                    foreach (var row in Prop(body.Value, "data").EnumerateArray())
                    {
                        var t = NormaliseTx(row, address, from, to);
                        if (t is null || !seenTx.Add(t.Txid)) continue;
                        outgoing.Add(t);
                    }
                    var next = NextLink(body.Value);
                    if (next.ValueKind == JsonValueKind.Undefined) url = null;
                    else if (SameHost(next)) url = next.GetString();
                    else
                    {
                        partial = true;
                        url = null;
                    }
                }

                // 5. One level of counterparty accounts.
                transfers = transfers.OrderByDescending(t => t.Ts).ToList();
                foreach (var cp in PickCounterparties(transfers, address, to, deep, opt.SliceCounterparties, counterpartyCap, opt.DeepCounterparties))
                {
                    var body = await Get($"{baseUrl}/v1/accounts/{cp}", "counterparties", 1).ConfigureAwait(false);
                    if (body is null || Prop(body.Value, "data").ValueKind != JsonValueKind.Array)
                    {
                        partial = true;
                        continue;
                    }
                    var rows = Prop(body.Value, "data");
                    var a = rows.GetArrayLength() > 0 ? rows[0] : default;
                    long? createTime = null;
                    if (IsObj(a) && SafeInt(Prop(a, "create_time"), out var ct2) && ct2 > 0 && ct2 <= to) createTime = ct2;
                    counterparties.Add(new KeyValuePair<string, (bool, long?)>(cp, (IsObj(a), createTime)));
                }
            }
            catch (OutOfTime)
            {
                partial = true;
            }

            return new Upload
            {
                Chain = chain,
                Address = address,
                Depth = depth,
                FetchedAt = now(),
                WindowFrom = from,
                WindowTo = to,
                Account = account,
                Transfers = transfers.OrderByDescending(t => t.Ts).ToList(),
                OutgoingTxs = outgoing.OrderByDescending(t => t.Ts).ToList(),
                Counterparties = counterparties,
                Truncated = truncated,
                Partial = partial,
            };
        }

        /// <summary>The engine's top-N counterparties by transfer count, ties by address.</summary>
        private static List<string> TopCounterparties(IEnumerable<Transfer> rows, string address, int n)
        {
            var counts = new List<KeyValuePair<string, int>>();
            foreach (var t in rows)
            {
                var cp = t.From == address ? t.To : t.From;
                if (cp == address) continue;
                var index = counts.FindIndex(c => c.Key == cp);
                if (index < 0) counts.Add(new KeyValuePair<string, int>(cp, 1));
                else counts[index] = new KeyValuePair<string, int>(cp, counts[index].Value + 1);
            }
            return counts
                .OrderByDescending(c => c.Value)
                .ThenBy(c => c.Key, StringComparer.Ordinal)
                .Take(n)
                .Select(c => c.Key)
                .ToList();
        }

        /// <summary>
        /// The top counterparties by transfer count: the 30-day slice's top N on both depths (so the
        /// score's fresh-counterparty input matches), then Deep's top N over the whole window.
        /// </summary>
        private static List<string> PickCounterparties(
            List<Transfer> transfers, string address, long to, bool deep, int slice, int cap, int deepCap)
        {
            var sliceFrom = to - ScoreWindowMs;
            var output = TopCounterparties(transfers.Where(t => t.Ts >= sliceFrom), address, slice);
            if (deep)
            {
                foreach (var cp in TopCounterparties(transfers, address, deepCap))
                {
                    if (!output.Contains(cp)) output.Add(cp);
                }
            }
            return output.Take(Math.Max(slice, cap)).ToList();
        }

        private static Permission? NormalisePermission(JsonElement v, long id)
        {
            if (!IsObj(v) || Prop(v, "keys").ValueKind != JsonValueKind.Array) return null;
            var keys = new List<(string, long)>();
            foreach (var k in Prop(v, "keys").EnumerateArray())
            {
                if (!IsObj(k)) continue;
                var address = ToTron(Prop(k, "address"));
                if (address != null && SafeInt(Prop(k, "weight"), out var weight) && weight >= 1) keys.Add((address, weight));
            }
            var threshold = SafeInt(Prop(v, "threshold"), out var thresholdValue) && thresholdValue >= 1 ? thresholdValue : 1;
            var pid = SafeInt(Prop(v, "id"), out var idValue) ? idValue : id;
            if (keys.Count == 0) return null;
            return new Permission { Id = pid, Threshold = threshold, Keys = keys.Take(5).ToList() };
        }

        private static Account NormaliseAccount(JsonElement a, string address, string usdt)
        {
            if (!IsObj(a))
            {
                return new Account { Activated = false };
            }
            Permission Self(long id) => new Permission { Id = id, Threshold = 1, Keys = new List<(string, long)> { (address, 1) } };

            var owner = NormalisePermission(Prop(a, "owner_permission"), 0) ?? Self(0);
            var active = new List<Permission>();
            var activeRaw = Prop(a, "active_permission");
            if (activeRaw.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var p in activeRaw.EnumerateArray())
                {
                    var normalised = NormalisePermission(p, 2 + i);
                    if (normalised != null) active.Add(normalised);
                    i++;
                }
                active = active.Take(8).ToList();
            }
            var usdtBalance = "0";
            var trc20 = Prop(a, "trc20");
            if (trc20.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in trc20.EnumerateArray())
                {
                    if (IsObj(entry) && entry.TryGetProperty(usdt, out var balance)) usdtBalance = DigitsOf(balance) ?? "0";
                }
            }
            var created = Prop(a, "create_time");
            return new Account
            {
                Activated = true,
                CreateTime = SafeInt(created, out var createdValue) && createdValue > 0 ? createdValue : (long?)null,
                BalanceSun = DigitsOf(Prop(a, "balance")) ?? "0",
                UsdtBalance = usdtBalance,
                Owner = owner,
                Active = active.Count > 0 ? active : new List<Permission> { Self(2) },
                LastBeforeWindow = null,
            };
        }

        private static Transfer? NormaliseTransfer(JsonElement row, string address, long from, long to)
        {
            if (!IsObj(row) || Prop(row, "type").ValueKind != JsonValueKind.String || Prop(row, "type").GetString() != "Transfer") return null;
            var txidRaw = Prop(row, "transaction_id");
            var txid = txidRaw.ValueKind == JsonValueKind.String ? txidRaw.GetString()!.ToLowerInvariant() : string.Empty;
            var tokenInfo = Prop(row, "token_info");
            var token = IsObj(tokenInfo) ? ToTron(Prop(tokenInfo, "address")) : null;
            var f = ToTron(Prop(row, "from"));
            var t = ToTron(Prop(row, "to"));
            var amount = DigitsOf(Prop(row, "value"));
            if (!Hex64.IsMatch(txid) || !SafeInt(Prop(row, "block_timestamp"), out var ts) || ts < from || ts > to) return null;
            if (token is null || f is null || t is null || amount is null || (f != address && t != address)) return null;
            return new Transfer { Txid = txid, Ts = ts, Token = token, From = f, To = t, Amount = amount };
        }

        private static OutgoingTx? NormaliseTx(JsonElement row, string address, long from, long to)
        {
            if (!IsObj(row)) return null;
            var rawData = Prop(row, "raw_data");
            var contracts = Prop(rawData, "contract");
            if (!IsObj(rawData) || contracts.ValueKind != JsonValueKind.Array) return null;
            var c = contracts.GetArrayLength() > 0 ? contracts[0] : default;
            var type = Prop(c, "type");
            if (!IsObj(c) || type.ValueKind != JsonValueKind.String || !ContractType.IsMatch(type.GetString()!)) return null;
            var parameter = Prop(c, "parameter");
            var value = IsObj(parameter) && IsObj(Prop(parameter, "value")) ? Prop(parameter, "value") : default;
            var txidRaw = Prop(row, "txID");
            var txid = txidRaw.ValueKind == JsonValueKind.String ? txidRaw.GetString()!.ToLowerInvariant() : string.Empty;
            if (!Hex64.IsMatch(txid) || !SafeInt(Prop(row, "block_timestamp"), out var ts) || ts < from || ts > to) return null;
            if (ToTron(Prop(value, "owner_address")) != address) return null;
            var typeName = type.GetString()!;
            var dest = typeName == "TransferContract"
                ? ToTron(Prop(value, "to_address"))
                : typeName == "TriggerSmartContract" ? ToTron(Prop(value, "contract_address")) : null;
            var signatures = new List<string>();
            var rawSignatures = Prop(row, "signature");
            if (rawSignatures.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in rawSignatures.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.String && Signature.IsMatch(s.GetString()!)) signatures.Add(s.GetString()!.ToLowerInvariant());
                }
                signatures = signatures.Take(5).ToList();
            }
            var ret = Prop(row, "ret");
            var contractRet = ret.ValueKind == JsonValueKind.Array && ret.GetArrayLength() > 0 && IsObj(ret[0]) ? Prop(ret[0], "contractRet") : default;
            return new OutgoingTx
            {
                Txid = txid,
                Ts = ts,
                Type = typeName,
                From = address,
                To = dest,
                AmountSun = typeName == "TransferContract" ? DigitsOf(Prop(value, "amount")) : null,
                Ok = contractRet.ValueKind == JsonValueKind.String && contractRet.GetString() == "SUCCESS",
                Signatures = signatures,
            };
        }
    }
}
