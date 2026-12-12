using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Activeledger;

namespace Varnir.Sdk
{
    public sealed partial class VarnirClient
    {
        // Wallet check ("Check this wallet"). The flow:
        //   validate -> quote (owner-signed GET /api/check/quote) -> maxPrice guard ->
        //   read the chain here, from this host's IP (the signed /api/check/chain proxy when
        //   TronGrid rate-limits) -> Deep: quote again at the size the read found -> maxPrice
        //   guard -> sign and submit the Varnir.Plans holdService hold with the identity's own
        //   key (skipped while the check is free) -> POST /api/check -> the typed result.
        //
        // Every request is signed with the OWNER's onboarding key, never an attached API key
        // (requests useApiKey.quoteWalletCheck pins that). The signed route tag is
        // "<METHOD> <path with query>".
        //
        // The ref is the idempotency key. The quote issues it; the hold and the run both carry
        // it. The ledger treats the same hold for the same ref as a no-op, and the backend
        // answers a repeat of a ref with the stored result (retrying a pending capture), never a
        // second charge. So a call that failed after the quote (a timeout, a 202, an outage) is
        // retried by passing its Ref back.

        /// <summary>
        /// How long <see cref="CheckWalletAsync"/> waits between "hold placed" and "the backend sees
        /// it" retries. Settable only so tests can shorten it; not public API.
        /// </summary>
        internal TimeSpan WalletCheckRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

        private KeyPairHex WalletCheckKey(string method)
        {
            RequireKey(method);
            return OwnKeyPair()!;
        }

        private sealed class CheckApiAnswer
        {
            internal int Status;
            internal JsonElement Body;
            internal long? RetryAfterMs;
        }

        /// <summary>One call to the check API. A network failure becomes a CHECK_UNAVAILABLE carrying <paramref name="ref"/>.</summary>
        private async Task<CheckApiAnswer> CheckApiAsync(
            HttpMethod method, string path, string? body, string? @ref, string action, CancellationToken ct)
        {
            var key = WalletCheckKey(action);
            try
            {
                // Signed over this request's own method, path and query, exactly as sent
                // (the backend recomputes it), so a signature can't be replayed against
                // another report or read.
                using var request = SignedApiRequest(method, path, $"{method.Method} {path}", body, key);
                using var response = await RawHttp.SendAsync(request, ct).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                JsonElement parsed = default;
                try
                {
                    using var document = JsonDocument.Parse(text);
                    parsed = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // An unreadable body is a null body.
                }

                long? retryAfterMs = null;
                if (response.Headers.TryGetValues("Retry-After", out var values) &&
                    double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                    seconds > 0)
                {
                    retryAfterMs = (long)(seconds * 1000);
                }
                return new CheckApiAnswer { Status = (int)response.StatusCode, Body = parsed, RetryAfterMs = retryAfterMs };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new WalletCheckCancelledException(@ref);
            }
            catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException)
            {
                throw new WalletCheckException(
                    VarnirErrorCode.CheckUnavailable,
                    $"Couldn't reach the check service: {error.Message}",
                    WalletCheckRetry.SameRef, serverCode: "network", @ref: @ref);
            }
        }

        /// <summary>Refuses before anything is sent when this network has no Plans ids to sign a hold against.</summary>
        private void RequirePlans()
        {
            Config.Contracts.TryGetValue("plans", out var plans);
            Config.Contracts.TryGetValue("plansConfig", out var plansConfig);
            if (!WalletChecks.PlansConfigured(plans, plansConfig))
            {
                throw new WalletCheckException(
                    VarnirErrorCode.CheckNotEnabled,
                    "Wallet checks are not set up for this network: the config's contracts 'plans' and 'plansConfig' (Varnir.Plans and its config stream) are needed.");
            }
        }

        /// <summary>
        /// The price of a check and its ref, without reading the chain or holding anything.
        /// Owner-signed, so it says whether the check would be free.
        /// </summary>
        public async Task<WalletCheckQuote> QuoteWalletCheckAsync(
            QuoteWalletCheckOptions? options = null, CancellationToken ct = default)
        {
            var asked = new QuoteWalletCheckOptions
            {
                Depth = options?.Depth ?? "basic",
                Size = options?.Size ?? "small",
                Multisig = options?.Multisig ?? false,
                Premium = options?.Premium ?? false,
            };
            if (!WalletChecks.Depths.Contains(asked.Depth))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "depth must be 'basic' or 'deep'.");
            }
            if (!WalletChecks.Sizes.Contains(asked.Size))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "size must be 'small', 'medium' or 'large'.");
            }
            if (asked.Depth == "basic" && (asked.Multisig || asked.Premium || asked.Size != "small"))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "Size, signer recovery and the premium model are Deep dive options.");
            }

            var query = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("depth", asked.Depth) };
            if (asked.Depth == "deep")
            {
                query.Add(new KeyValuePair<string, string>("size", asked.Size));
                query.Add(new KeyValuePair<string, string>("multisig", asked.Multisig ? "1" : "0"));
                query.Add(new KeyValuePair<string, string>("premium", asked.Premium ? "1" : "0"));
            }
            query.Add(new KeyValuePair<string, string>("identity", Identity));

            var answer = await CheckApiAsync(
                HttpMethod.Get, "/api/check/quote?" + WalletChecks.FormatQuery(query), null, null, "quoteWalletCheck", ct)
                .ConfigureAwait(false);
            if (answer.Status != 200) throw WalletChecks.Failure(answer.Status, answer.Body, null, answer.RetryAfterMs);
            return WalletChecks.ParseQuote(answer.Body, asked);
        }

        /// <summary>"My checks", newest first, without report bodies. Page with <see cref="WalletCheckPage.NextCursor"/>.</summary>
        public async Task<WalletCheckPage> ListWalletChecksAsync(
            int limit = 20, string? cursor = null, CancellationToken ct = default)
        {
            if (limit < 1 || limit > 50)
            {
                throw new VarnirException(VarnirErrorCode.Validation, "listWalletChecks: limit must be 1 to 50.");
            }
            if (cursor != null && !WalletChecks.Cursor.IsMatch(cursor))
            {
                throw new VarnirException(VarnirErrorCode.Validation, "listWalletChecks: cursor must be a nextCursor from an earlier page.");
            }
            var query = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("identity", Identity),
                new KeyValuePair<string, string>("limit", limit.ToString(CultureInfo.InvariantCulture)),
            };
            if (cursor != null) query.Add(new KeyValuePair<string, string>("cursor", cursor));

            var answer = await CheckApiAsync(
                HttpMethod.Get, "/api/check/reports?" + WalletChecks.FormatQuery(query), null, null, "listWalletChecks", ct)
                .ConfigureAwait(false);
            if (answer.Status != 200) throw WalletChecks.Failure(answer.Status, answer.Body, null, answer.RetryAfterMs);
            return WalletChecks.ParsePage(answer.Body, limit);
        }

        private static void RequireCheckId(string id, string method)
        {
            if (id is null || !WalletChecks.IsHex32(id))
            {
                throw new VarnirException(VarnirErrorCode.Validation, $"{method}: id must be a check id (32 hex).");
            }
        }

        /// <summary>One of this identity's checks with its report, or null when there is none (another identity's check is null too).</summary>
        public async Task<WalletCheckResult?> GetWalletCheckAsync(string id, CancellationToken ct = default)
        {
            RequireCheckId(id, "getWalletCheck");
            var answer = await CheckApiAsync(
                HttpMethod.Get,
                "/api/check/report/" + id + "?" + WalletChecks.FormatQuery(new[] { new KeyValuePair<string, string>("identity", Identity) }),
                null, null, "getWalletCheck", ct).ConfigureAwait(false);
            if (answer.Status == 404) return null;
            if (answer.Status != 200) throw WalletChecks.Failure(answer.Status, answer.Body, null, answer.RetryAfterMs);
            var result = WalletChecks.ParseResult(answer.Body, owner: true);
            if (result.Id != id) throw WalletChecks.Malformed("the check");
            return result;
        }

        /// <summary>Turns a check's share link on (a new link replaces the old). The token is returned once. Only verified, complete reports can be shared.</summary>
        public async Task<WalletCheckShare> ShareWalletCheckAsync(string id, CancellationToken ct = default)
        {
            RequireCheckId(id, "shareWalletCheck");
            var body = JsonBody(("owner", Identity));
            var answer = await CheckApiAsync(
                HttpMethod.Post, "/api/check/report/" + id + "/share", body, null, "shareWalletCheck", ct).ConfigureAwait(false);
            if (answer.Status != 200) throw WalletChecks.Failure(answer.Status, answer.Body, null, answer.RetryAfterMs);
            return WalletChecks.ParseShare(answer.Body, id);
        }

        /// <summary>Turns a check's share link off.</summary>
        public async Task RevokeWalletCheckShareAsync(string id, CancellationToken ct = default)
        {
            RequireCheckId(id, "revokeWalletCheckShare");
            var answer = await CheckApiAsync(
                HttpMethod.Delete,
                "/api/check/report/" + id + "/share?" + WalletChecks.FormatQuery(new[] { new KeyValuePair<string, string>("identity", Identity) }),
                null, null, "revokeWalletCheckShare", ct).ConfigureAwait(false);
            if (answer.Status != 200) throw WalletChecks.Failure(answer.Status, answer.Body, null, answer.RetryAfterMs);
            if (answer.Body.ValueKind != JsonValueKind.Object ||
                Json.StrictStr(answer.Body, "id") != id ||
                !answer.Body.TryGetProperty("shared", out var shared) || shared.ValueKind != JsonValueKind.False)
            {
                throw WalletChecks.Malformed("the share change");
            }
        }

        /// <summary>Signs and submits the Varnir.Plans <c>holdService</c> hold for a quote with this identity's own key; returns the umid.</summary>
        private async Task<string> SubmitWalletCheckHoldAsync(WalletCheckQuote quote, string @ref, long notAfter, CancellationToken ct)
        {
            var privateKey = RequireKey("checkWallet");
            _ = privateKey;
            var owner = StreamRef(Identity);
            // Exactly what Varnir.Plans runHoldService reads off `$i.owner`.
            owner.Set("service", "check");
            owner.Set("priceKeys", ToJsonArray(quote.PriceKeys.ToList()));
            owner.Set("credits", quote.Price);
            owner.Set("ref", @ref);
            owner.Set("notAfter", notAfter);
            var inputs = new JsonObject();
            inputs.Set("owner", owner);
            var requests = new JsonObject();
            requests.Set("config", Config.Contract("plansConfig"));

            var tx = new JsonObject();
            tx.Set("$contract", Config.ContractRef("plans"));
            tx.Set("$namespace", Config.Namespace);
            tx.Set("$entry", "holdService");
            tx.Set("$i", inputs);
            tx.Set("$o", new JsonObject());
            tx.Set("$r", requests);
            Transactions.StampExpiry(tx);

            var response = await SubmitAsync(tx, Identity, false, ct).ConfigureAwait(false);
            return Json.Str(response, "$umid")
                   ?? throw new InvalidOperationException("The ledger accepted the credit hold but returned no transaction id.");
        }

        private static void ValidateCheckOptions(CheckWalletOptions? opts)
        {
            void Fail(string message) => throw new VarnirException(VarnirErrorCode.Validation, $"checkWallet: {message}");

            if (opts is null) Fail("options are required.");
            if (!WalletCheckFetcher.IsTronAddress(opts!.Address)) Fail("address must be a TRON address (base58check, starts with T).");
            if (opts.Chain != null && !WalletChecks.Chains.Contains(opts.Chain)) Fail("chain must be 'tron' or 'tron-nile'.");
            if (opts.Depth != null && !WalletChecks.Depths.Contains(opts.Depth)) Fail("depth must be 'basic' or 'deep'.");
            if (opts.MaxPrice.HasValue && opts.MaxPrice.Value < 1) Fail("maxPrice must be a whole number of credits, 1 or more.");
            if (opts.Ref != null)
            {
                var r = WalletChecks.ParseRef(opts.Ref);
                if (r is null) Fail("ref must be the ref of an earlier check (err.ref or result.ref).");
                if (opts.Depth != null && r!.Value.Depth != opts.Depth) Fail($"ref was quoted for a {r.Value.Depth} check, not {opts.Depth}.");
                if (opts.Premium.HasValue && r!.Value.Premium != opts.Premium.Value) Fail("ref was quoted with a different premium option.");
            }
            if (opts.Premium == true && (opts.Depth ?? "basic") != "deep") Fail("premium is a Deep dive option.");
        }

        /// <summary>
        /// Checks a TRON wallet before you pay it: reads its recent history from this host (TronGrid,
        /// keyless, paced; the scanner's signed proxy when TronGrid rate-limits), pays for the check
        /// with a Varnir.Plans credit hold signed by this identity's own key, and returns the report the
        /// backend writes, with its Safety Score.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Steps: validate the address (base58check) -> quote -> refuse if above
        /// <see cref="CheckWalletOptions.MaxPrice"/> -> read the chain -> (Deep) re-quote at the size
        /// found -> refuse if above <c>MaxPrice</c> -> sign and submit the hold (not for a free check) ->
        /// <c>POST /api/check</c> -> the result. Nothing is charged unless the report is stored; a
        /// failed check releases its hold.
        /// </para>
        /// <para>
        /// <b>Idempotent by <c>Ref</c>.</b> Every error after the quote carries
        /// <see cref="WalletCheckException.Ref"/>; <c>CheckWalletAsync(new CheckWalletOptions { Address = ..., Ref = err.Ref })</c>
        /// resumes that same check and never charges twice (the ledger ignores a repeat hold for a ref,
        /// the backend answers a repeat ref with the stored result).
        /// </para>
        /// <para>
        /// Errors are <see cref="WalletCheckException"/>s (codes <c>CHECK_NOT_ENABLED</c>,
        /// <c>INSUFFICIENT_CREDITS</c>, <c>QUOTE_EXPIRED</c>, <c>HOLD_REJECTED</c>, <c>PRICE_TOO_HIGH</c>,
        /// <c>UPLOAD_REJECTED</c>, <c>RATE_LIMITED</c>, <c>CHARGE_PENDING</c> carrying the result,
        /// <c>CHECK_UNAVAILABLE</c>), each with <see cref="WalletCheckException.Retry"/> guidance;
        /// <see cref="VarnirErrorCode.Validation"/> for bad options, before anything is sent. A cancelled
        /// check throws <see cref="WalletCheckCancelledException"/> (with <c>Ref</c> once quoted).
        /// </para>
        /// <para>
        /// The Safety Score is an internal indicator, not a regulated risk rating or financial advice;
        /// show <see cref="WalletCheckResult.Disclaimer"/> with it.
        /// </para>
        /// <para>
        /// NOT PINNED (the vectors see only the first quote request): validation, the maxPrice guard,
        /// the TronGrid read and its proxy fallback, the Deep re-quote, the hold, the 409 hold_missing
        /// retry loop, the 202 charge-pending path and cancellation. They are transcribed from the
        /// reference and covered by this port's own tests.
        /// </para>
        /// </remarks>
        public async Task<WalletCheckResult> CheckWalletAsync(CheckWalletOptions options, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) throw new WalletCheckCancelledException(null);
            RequirePlans();
            ValidateCheckOptions(options);
            var chain = options.Chain ?? "tron";
            var fromRef = options.Ref != null ? WalletChecks.ParseRef(options.Ref) : null;
            var depth = fromRef?.Depth ?? options.Depth ?? "basic";
            var premium = fromRef?.Premium ?? options.Premium ?? false;
            void Progress(CheckWalletProgress p) => options.OnProgress?.Invoke(p);
            void CheckAbort(string? @ref = null)
            {
                if (ct.IsCancellationRequested) throw new WalletCheckCancelledException(@ref);
            }
            void Guard(long price, string? @ref = null)
            {
                if (options.MaxPrice.HasValue && price > options.MaxPrice.Value)
                {
                    throw new PriceTooHighException(price, options.MaxPrice.Value, @ref);
                }
            }
            CheckAbort();

            // 1. Quote. A retry prices its own ref's request; a new Deep dive guesses small and
            //    single-key first, so an obviously-too-expensive check is refused before the chain is read.
            Progress(new CheckWalletProgress("quote"));
            var first = fromRef.HasValue
                ? new QuoteWalletCheckOptions
                {
                    Depth = fromRef.Value.Depth, Size = fromRef.Value.Size,
                    Multisig = fromRef.Value.Multisig, Premium = fromRef.Value.Premium,
                }
                : new QuoteWalletCheckOptions { Depth = depth, Size = "small", Multisig = false, Premium = premium };
            var quote = await QuoteWalletCheckAsync(first, ct).ConfigureAwait(false);
            if (!fromRef.HasValue && quote.FreeEligible != true) Guard(quote.Price);
            CheckAbort();

            // 2. Read the chain from this host.
            WalletCheckFetcher.Upload upload;
            try
            {
                upload = await WalletCheckFetcher.FetchTronUploadAsync(
                    options.Address, depth, chain, WithProxyFallback(options.Fetch ?? DefaultCheckFetch, chain),
                    options.FetchOptions,
                    (phase, requests, page) => Progress(new CheckWalletProgress("read", phase: phase, requests: requests, page: page)),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new WalletCheckCancelledException(options.Ref);
            }
            catch (Exception error)
            {
                throw new WalletCheckException(
                    VarnirErrorCode.CheckUnavailable, error.Message.Length > 0 ? error.Message : "Couldn't read the chain.",
                    WalletCheckRetry.SameRef, serverCode: "chain_read", @ref: options.Ref);
            }
            CheckAbort(options.Ref);

            // 3. A new Deep dive is priced by what the read found.
            if (!fromRef.HasValue && depth == "deep")
            {
                var size = WalletChecks.SizeFor(upload.Transfers.Count);
                var multisig = WalletCheckFetcher.IsMultiKeyAccount(upload.Account);
                if (size != quote.Size || multisig != quote.Multisig)
                {
                    quote = await QuoteWalletCheckAsync(
                        new QuoteWalletCheckOptions { Depth = depth, Size = size, Multisig = multisig, Premium = premium }, ct)
                        .ConfigureAwait(false);
                }
            }
            var checkRef = options.Ref ?? quote.Ref;
            var notAfter = fromRef?.NotAfter ?? quote.NotAfter;

            var held = false;
            async Task Hold()
            {
                Guard(quote.Price, checkRef);
                CheckAbort(checkRef);
                Progress(new CheckWalletProgress("hold", checkRef, quote.Price));
                try
                {
                    await SubmitWalletCheckHoldAsync(quote, checkRef, notAfter, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (!(error is OperationCanceledException))
                {
                    var mapped = WalletChecks.HoldFailure(error, checkRef);
                    // A retry whose ref was already captured or released: the run's stored answer
                    // (or its refusal) is the backend's to give.
                    if (!(fromRef.HasValue && error is VarnirException &&
                          error.Message.IndexOf("was already settled", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        throw mapped;
                    }
                }
                held = true;
            }

            // 4. The hold (skipped while free; a retry posts first and holds only if it must).
            if (!fromRef.HasValue && quote.FreeEligible != true) await Hold().ConfigureAwait(false);

            // 5. Run. A missing hold is placed once; a just-placed hold may take a moment to be
            //    visible to the backend's ledger read.
            var run = new JsonObject();
            run.Set("owner", Identity);
            run.Set("depth", depth);
            run.Set("ref", checkRef);
            run.Set("upload", WalletCheckFetcher.ToJson(upload));
            if (options.Refresh.HasValue) run.Set("refresh", options.Refresh.Value);
            var bodyText = Transactions.Canonical(run);

            for (var attempt = 0; ; attempt++)
            {
                CheckAbort(checkRef);
                Progress(new CheckWalletProgress("check", checkRef));
                var answer = await CheckApiAsync(HttpMethod.Post, "/api/check", bodyText, checkRef, "checkWallet", ct).ConfigureAwait(false);
                if (answer.Status == 200 || answer.Status == 202)
                {
                    var result = WalletChecks.ParseResult(answer.Body, options.Address, checkRef);
                    if (answer.Status == 202 || result.ChargePending) throw new ChargePendingException(result, answer.Status, checkRef);
                    return result;
                }
                var missing = answer.Status == 409 && Json.StrictStr(answer.Body, "error") == "hold_missing";
                if (missing && !held)
                {
                    await Hold().ConfigureAwait(false);
                    continue;
                }
                if (missing && attempt < 3)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromTicks(WalletCheckRetryDelay.Ticks * (attempt + 1)), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw new WalletCheckCancelledException(checkRef);
                    }
                    continue;
                }
                throw WalletChecks.Failure(answer.Status, answer.Body, checkRef, answer.RetryAfterMs);
            }
        }

        /// <summary>The default TronGrid GET: this client's HTTP stack.</summary>
        private async Task<WalletCheckFetchResponse> DefaultCheckFetch(string url, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await RawHttp.SendAsync(request, ct).ConfigureAwait(false);
            JsonElement? body = null;
            if (response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                try
                {
                    using var document = JsonDocument.Parse(text);
                    body = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    body = null;
                }
            }
            return new WalletCheckFetchResponse((int)response.StatusCode, body);
        }

        /// <summary>
        /// Wraps the TronGrid fetch: on a 429/403 or a network error from TronGrid, this and every
        /// later read go through the backend's signed proxy (<c>GET /api/check/chain/...</c>), whose
        /// next-page links are turned back into TronGrid ones so the reader's same-host rule still holds.
        /// </summary>
        private WalletCheckFetch WithProxyFallback(WalletCheckFetch direct, string chain)
        {
            var viaProxy = false;
            var key = WalletCheckKey("checkWallet");

            async Task<WalletCheckFetchResponse> Proxy(string url, CancellationToken ct)
            {
                var u = new Uri(url);
                var query = u.Query.TrimStart('?');
                var extra = "identity=" + Uri.EscapeDataString(Identity) +
                            (chain != "tron" ? "&chain=" + Uri.EscapeDataString(chain) : string.Empty);
                // Signed over this read's own path and query, like every check route.
                var path = "/api/check/chain" + u.AbsolutePath + "?" + (query.Length > 0 ? query + "&" : string.Empty) + extra;
                using var request = SignedApiRequest(HttpMethod.Get, path, $"GET {path}", null, key);
                using var response = await RawHttp.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return new WalletCheckFetchResponse((int)response.StatusCode, null);
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JsonElement? body = null;
                try
                {
                    using var document = JsonDocument.Parse(text);
                    body = WalletCheckFetcher.RewriteProxyNextLink(document.RootElement, chain);
                }
                catch (JsonException)
                {
                    body = null;
                }
                return new WalletCheckFetchResponse((int)response.StatusCode, body);
            }

            return async (url, ct) =>
            {
                if (!viaProxy)
                {
                    try
                    {
                        var res = await direct(url, ct).ConfigureAwait(false);
                        if (res.Status != 429 && res.Status != 403) return res;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // A network error from TronGrid: use the proxy from now on.
                    }
                    viaProxy = true;
                }
                return await Proxy(url, ct).ConfigureAwait(false);
            };
        }
    }
}
