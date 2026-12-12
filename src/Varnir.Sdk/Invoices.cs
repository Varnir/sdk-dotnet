using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Activeledger;

namespace Varnir.Sdk
{
    /// <summary>One entry of a wallet's open-invoice index.</summary>
    public sealed class OpenInvoice
    {
        /// <summary>The index key, <c>"&lt;network&gt;:&lt;token&gt;:&lt;amount&gt;"</c>.</summary>
        public string Key { get; }

        /// <summary>The invoice stream's id.</summary>
        public string InvoiceId { get; }

        /// <summary>The invoice's expiry, ms since the epoch.</summary>
        public long Expires { get; }

        /// <summary>The <c>l2.hold</c> id of the held ledger payment (payinvoice) reserving this invoice, else null.</summary>
        public string? Reserved { get; }

        internal OpenInvoice(string key, string invoiceId, long expires, string? reserved = null)
        {
            Key = key;
            InvoiceId = invoiceId;
            Expires = expires;
            Reserved = reserved;
        }
    }

    /// <summary>One fee's terms for one asset, as a tenancy invoice snapshots them (raw units, bps).</summary>
    public sealed class InvoiceFeeTerms
    {
        /// <summary>Basis points of the gross.</summary>
        public int Bps { get; }

        /// <summary>The minimum, raw units.</summary>
        public string Min { get; }

        /// <summary>The flat part, raw units.</summary>
        public string Flat { get; }

        internal InvoiceFeeTerms(int bps, string min, string flat)
        {
            Bps = bps;
            Min = min;
            Flat = flat;
        }
    }

    /// <summary>A tenancy invoice's two fees: the service fee (never 0) and the optional invoice deposit fee.</summary>
    public sealed class InvoiceFees
    {
        /// <summary>The service fee.</summary>
        public InvoiceFeeTerms Service { get; }

        /// <summary>The invoice deposit fee, or null for none.</summary>
        public InvoiceFeeTerms? Deposit { get; }

        internal InvoiceFees(InvoiceFeeTerms service, InvoiceFeeTerms? deposit)
        {
            Service = service;
            Deposit = deposit;
        }
    }

    /// <summary>A member-signed tenancy invoice's tenancy: its id, the member's shard and the fee terms signed into it.</summary>
    public sealed class InvoiceTenancy
    {
        /// <summary>The tenancy (master stream) id.</summary>
        public string Id { get; }

        /// <summary>The member's shard stream id.</summary>
        public string ShardId { get; }

        /// <summary>The fee terms the invoice carries.</summary>
        public InvoiceFees Fees { get; }

        internal InvoiceTenancy(string id, string shardId, InvoiceFees fees)
        {
            Id = id;
            ShardId = shardId;
            Fees = fees;
        }
    }

    /// <summary>
    /// The tag of a member-signed tenancy <c>create</c> (see <see cref="Invoices.CreateTx"/>): the creator's
    /// tenancy, its fee config version, the creator's shard and the terms that apply.
    /// </summary>
    public sealed class InvoiceTenantTag
    {
        /// <summary>The tenancy id.</summary>
        public string Id { get; }

        /// <summary>The tenancy's fee config version the terms are from.</summary>
        public long Version { get; }

        /// <summary>The creator's shard stream id, named as an unsigned <c>$o.tenant</c>.</summary>
        public string ShardId { get; }

        /// <summary>The fee terms.</summary>
        public InvoiceFees Fees { get; }

        /// <summary>Creates the tag.</summary>
        public InvoiceTenantTag(string id, long version, string shardId, InvoiceFees fees)
        {
            Id = id;
            Version = version;
            ShardId = shardId;
            Fees = fees ?? throw new ArgumentNullException(nameof(fees));
        }
    }

    /// <summary>
    /// Invoices on the ledger: the pure helpers (<c>Varnir.Invoices</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ported from the TypeScript SDK's <c>src/invoices.ts</c>, by way of the
    /// Python reference port; the shared vectors
    /// (<c>sdk-python/tests/vectors/invoices.json</c>, generated from that file)
    /// pin every answer here, so every language port is checked against the same
    /// bytes.
    /// </para>
    /// <para>
    /// The ledger (<c>Varnir.Invoices</c>) is the authority. These mirror it so a
    /// client can build the unsigned create / cancel, name the invoice's id and
    /// see a clash before anything is signed. What the ledger holds for an
    /// invoice is exactly network, token, amount and expires (plus the wallet it
    /// is paid to and its creator); the name, description, reference and webhook
    /// URL are the scanner's display copy.
    /// </para>
    /// <para>
    /// <b>Key order is the contract</b> (see <see cref="Transactions"/>):
    /// <c>$namespace</c> first, <c>$expire</c> last.
    /// </para>
    /// </remarks>
    public static class Invoices
    {
        private const long DayMs = 24L * 60 * 60 * 1000;

        /// <summary>
        /// How long an invoice stays open when the caller names no expiry. The
        /// ledger allows at most 30 days (on the CONSENSUS clock), so the default
        /// leaves an hour for this machine's clock to be ahead.
        /// </summary>
        public const long DefaultTtlMs = 30 * DayMs - 60 * 60 * 1000;

        /// <summary>
        /// The testnet's <c>Varnir.Invoices</c> id. Single-node invoice reads are
        /// allowed only for a client configured with it (or by explicit opt-in).
        /// </summary>
        public const string TestnetContractId = "6957783681f591c5c85421bc778c483d9ffbdfb6cd4e8150adf3f61a0606a32e";

        private static readonly Regex Hex = new Regex(@"\A(0x)?[0-9A-Fa-f]+\z", RegexOptions.Compiled);

        private static readonly Regex AmountTaken =
            new Regex(@"INVOICE_AMOUNT_TAKEN ([1-9][0-9]{0,29})\b", RegexOptions.Compiled);

        /// <summary>
        /// The refusal KIND the contract writes (anchored). Its number is never
        /// followed: one node wrote it, unauthenticated.
        /// </summary>
        private static readonly Regex AmountTakenKind =
            new Regex(@"Invoices - INVOICE_AMOUNT_TAKEN \d", RegexOptions.Compiled);

        /// <summary>The contracts' <c>canonicalNetwork</c>: lower case, the Tron spellings folded.</summary>
        private static string CanonicalNetwork(string network)
        {
            var n = (network ?? string.Empty).ToLowerInvariant();
            if (n == "trx-nile") return "niles";
            if (n == "trx-shasta") return "shasta";
            return n;
        }

        /// <summary>
        /// A token as invoices key it: a hex address in lower case (the <c>0x</c>
        /// kept), anything else exactly as given. Empty means <c>#native</c>.
        /// </summary>
        public static string Token(string? token)
        {
            var t = string.IsNullOrEmpty(token) ? "#native" : token!;
            return Hex.IsMatch(t) ? t.ToLowerInvariant() : t;
        }

        /// <summary>
        /// <c>Varnir.Invoices</c>' index key: <c>"&lt;canonical network&gt;:&lt;token&gt;:&lt;amount&gt;"</c>,
        /// a hex token in lower case without its <c>0x</c>.
        /// </summary>
        public static string IndexKey(string network, string? token, string amount)
        {
            var t = Token(token);
            if (Hex.IsMatch(t) && t.StartsWith("0x", StringComparison.Ordinal)) t = t.Substring(2);
            return CanonicalNetwork(network) + ":" + t + ":" + amount;
        }

        /// <summary>The ledger id of the invoice a create makes: <c>sha256(umid + "invoice")</c>, hex.</summary>
        public static string IdOf(string umid)
        {
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(new UTF8Encoding(false).GetBytes(umid + "invoice"));
            var hex = new StringBuilder(digest.Length * 2);
            foreach (var b in digest) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        /// <summary>A JSON number that is a whole number which fits a long.</summary>
        internal static bool TryInt(JsonElement value, out long result)
        {
            result = 0;
            if (value.ValueKind != JsonValueKind.Number) return false;
            if (value.TryGetInt64(out result)) return true;
            if (!value.TryGetDouble(out var d)) return false;
            if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d) || Math.Abs(d) >= 9.2e18) return false;
            result = (long)d;
            return true;
        }

        private static bool TryIndex(JsonElement? wallet, out JsonElement index)
        {
            index = default;
            return wallet is { ValueKind: JsonValueKind.Object } w
                && w.TryGetProperty("openInvoices", out index)
                && index.ValueKind == JsonValueKind.Object;
        }

        /// <summary>
        /// Varnir.Invoices openIndexOf's keep rule for one index entry: unexpired, or reserved by a held ledger
        /// payment.
        /// </summary>
        private static bool IsOpenEntry(JsonElement entry, long now, out string id, out long exp)
        {
            id = "";
            exp = 0;
            if (entry.ValueKind != JsonValueKind.Object) return false;
            if (!entry.TryGetProperty("invoiceId", out var idElement) || idElement.ValueKind != JsonValueKind.String) return false;
            if (!entry.TryGetProperty("expires", out var expires) || !TryInt(expires, out exp)) return false;
            id = idElement.GetString()!;
            return exp > now || entry.TryGetProperty("reserved", out _);
        }

        /// <summary>
        /// The wallet's open invoices, sorted by key: unexpired entries, and entries a held ledger payment
        /// reserves (<c>reserved: &lt;l2.hold id&gt;</c>, payinvoice) also past their expiry.
        /// <paramref name="wallet"/> is the wallet's decoded ledger state.
        /// </summary>
        public static IReadOnlyList<OpenInvoice> OpenInvoicesOf(JsonElement? wallet, long now)
        {
            var output = new List<OpenInvoice>();
            if (!TryIndex(wallet, out var index)) return output;
            var keys = new List<string>();
            foreach (var property in index.EnumerateObject()) keys.Add(property.Name);
            keys.Sort(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var entry = index.GetProperty(key);
                if (!IsOpenEntry(entry, now, out var id, out var exp)) continue;
                string? reserved = entry.TryGetProperty("reserved", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                output.Add(new OpenInvoice(key, id, exp, reserved));
            }
            return output;
        }

        /// <summary>
        /// Null when <paramref name="amount"/> is free on the wallet for this
        /// asset, else the next free amount: the amount plus one smallest unit,
        /// then plus two, and so on, the one the ledger's clash refusal names.
        /// Expired entries do not count, unless a held ledger payment reserves them: a reserved entry stays
        /// taken past its expiry, as Varnir.Invoices openIndexOf keeps it. Arbitrary precision (2^128 appears).
        /// </summary>
        public static string? NextFreeAmount(JsonElement? wallet, string network, string? token, string amount, long now)
        {
            var hasIndex = TryIndex(wallet, out var index);
            bool Taken(string a)
            {
                if (!hasIndex) return false;
                if (!index.TryGetProperty(IndexKey(network, token, a), out var entry)) return false;
                return IsOpenEntry(entry, now, out _, out _);
            }

            if (!Taken(amount)) return null;
            if (!BigInteger.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            while (true)
            {
                n += BigInteger.One;
                var text = n.ToString(CultureInfo.InvariantCulture);
                if (!Taken(text)) return text;
            }
        }

        /// <summary>
        /// The next free amount an <c>INVOICE_AMOUNT_TAKEN &lt;n&gt;</c> refusal
        /// names, or null. <b>For the shared vectors only:</b> the client never
        /// follows this number (one node wrote it); see
        /// <see cref="IsAmountTakenRefusal"/>.
        /// </summary>
        public static string? ParseAmountTaken(string? message)
        {
            var match = AmountTaken.Match(message ?? string.Empty);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Whether a ledger refusal is the contract's own
        /// <c>Invoices - INVOICE_AMOUNT_TAKEN &lt;digits&gt;</c> (anchored, anywhere
        /// in the text). A flag only: the number in it is never used.
        /// </summary>
        public static bool IsAmountTakenRefusal(string? message) =>
            AmountTakenKind.IsMatch(message ?? string.Empty);

        /// <summary>
        /// The unsigned <c>Varnir.Invoices</c> <c>create</c> for a hub invoice (no
        /// tenancy tag): <c>$namespace, $contract, $entry, $i{owner{$stream,
        /// invoice{network, token, amount, expires}}}, $o{wallet{$stream}},
        /// $expire</c>. <paramref name="expires"/> is the invoice's own expiry
        /// (ms); <c>$expire</c> is the transaction's (three minutes, or
        /// <paramref name="fixedExpireAt"/>). <paramref name="network"/> is the
        /// ledger code (<c>TRX-NILE</c>), <paramref name="amount"/> raw units.
        /// </summary>
        /// <remarks>
        /// With <paramref name="tenant"/> it is a MEMBER-SIGNED tenancy invoice: <c>$i.owner.tenant = {id, version,
        /// maxFee "0", invoiceFee}</c> and the creator's shard named as an unsigned <c>$o.tenant</c> (the ledger takes
        /// that only from a tenancy whose current invoice fee rule has <c>memberSigned: true</c>, the creator's own
        /// membership record being the proof). <c>$r.tenant</c> is NOT added here: the client appends it after
        /// <c>$expire</c>, as the TypeScript reference does.
        /// </remarks>
        public static JsonObject CreateTx(
            string contract, string creator, string wallet, string network, string token, string amount,
            long expires, string ns = "varnir", long? fixedExpireAt = null, InvoiceTenantTag? tenant = null)
        {
            var invoice = new JsonObject();
            invoice.Set("network", network);
            invoice.Set("token", token);
            invoice.Set("amount", amount);
            invoice.Set("expires", expires);

            var owner = new JsonObject();
            owner.Set("$stream", creator);
            owner.Set("invoice", invoice);
            if (tenant != null)
            {
                var tag = new JsonObject();
                tag.Set("id", tenant.Id);
                tag.Set("version", tenant.Version);
                tag.Set("maxFee", "0");
                tag.Set("invoiceFee", FeesJson(tenant.Fees));
                owner.Set("tenant", tag);
            }

            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var walletRef = new JsonObject();
            walletRef.Set("$stream", wallet);
            var outputs = new JsonObject();
            outputs.Set("wallet", walletRef);
            if (tenant != null)
            {
                var shard = new JsonObject();
                shard.Set("$stream", tenant.ShardId);
                outputs.Set("tenant", shard);
            }

            var tx = new JsonObject();
            tx.Set("$namespace", ns);
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(contract));
            tx.Set("$entry", "create");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            return Transactions.StampExpiry(tx, fixedExpireAt);
        }

        private static JsonObject TermsJson(InvoiceFeeTerms terms)
        {
            var o = new JsonObject();
            o.Set("bps", terms.Bps);
            o.Set("min", terms.Min);
            o.Set("flat", terms.Flat);
            return o;
        }

        private static JsonObject FeesJson(InvoiceFees fees)
        {
            var o = new JsonObject();
            o.Set("service", TermsJson(fees.Service));
            if (fees.Deposit is null) o.SetNull("deposit");
            else o.Set("deposit", TermsJson(fees.Deposit));
            return o;
        }

        // -- member-signed tenancy invoices: the fee terms ---------------------------------------

        private static readonly Regex FeeDigits = new Regex(@"\A[0-9]{1,30}\z", RegexOptions.Compiled);

        /// <summary>JavaScript's <c>DIGITS.test(value)</c>: a string, or a whole number written the same way.</summary>
        private static string? FeeDigitsOf(JsonElement value)
        {
            string? text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number when TryInt(value, out var n) && n >= 0 => n.ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            return text != null && FeeDigits.IsMatch(text) ? text : null;
        }

        private static bool IsObject(JsonElement value) => value.ValueKind == JsonValueKind.Object;

        private static JsonElement Field(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

        private static bool IsWhole(JsonElement value, out long n)
        {
            n = 0;
            return value.ValueKind == JsonValueKind.Number && TryInt(value, out n);
        }

        private static InvoiceFeeTerms? Clamp(JsonElement part, JsonElement cap, string assetKey)
        {
            const string malformed = "the tenancy's invoice fee is malformed";
            if (!IsObject(part) || !IsWhole(Field(part, "bps"), out var bps) || bps < 0 || bps > 300 || !IsObject(Field(part, "assets")))
            {
                throw new FormatException(malformed);
            }
            var row = Field(Field(part, "assets"), assetKey);
            if (row.ValueKind == JsonValueKind.Undefined || row.ValueKind == JsonValueKind.Null) return null;
            var min = FeeDigitsOf(Field(row, "min"));
            var flat = FeeDigitsOf(Field(row, "flat"));
            if (!IsObject(row) || min is null || flat is null) throw new FormatException(malformed);
            var c = IsObject(cap) && IsObject(Field(cap, "assets")) ? Field(Field(cap, "assets"), assetKey) : default;
            BigInteger CapOf(string f) =>
                IsObject(c) && FeeDigitsOf(Field(c, f)) is { } t ? BigInteger.Parse(t, CultureInfo.InvariantCulture) : BigInteger.Zero;
            var capBps = IsObject(cap) && IsWhole(Field(cap, "bps"), out var cb) ? cb : 0;
            var lowMin = BigInteger.Min(BigInteger.Parse(min, CultureInfo.InvariantCulture), CapOf("min"));
            var lowFlat = BigInteger.Min(BigInteger.Parse(flat, CultureInfo.InvariantCulture), CapOf("flat"));
            return new InvoiceFeeTerms(
                (int)Math.Min(bps, capBps), lowMin.ToString(CultureInfo.InvariantCulture), lowFlat.ToString(CultureInfo.InvariantCulture));
        }

        private const string DefaultInvoiceFeeCeiling = "{\"service\":{\"bps\":120,\"assets\":{}},\"deposit\":{\"bps\":100,\"assets\":{}}}";

        /// <summary>
        /// The fees a tenancy invoice snapshots now (<c>Varnir.Invoices</c> tenancyTerms): the tenancy's
        /// <c>invoiceFee</c> at fee config <paramref name="version"/> (the master's current or previous config) for
        /// <c>network:token</c> (the wallet's ledger network code), clamped to Varnir's <c>invoiceFeeCeiling</c>
        /// (default: 1.2% service, 1% deposit, no asset caps). Port of <c>invoiceTermsFor</c>.
        /// </summary>
        /// <exception cref="FormatException">
        /// With the ledger's reason: the tenancy has no invoice fee, does not invoice this asset, would charge a
        /// service fee minimum of 0, or its fee is malformed.
        /// </exception>
        public static InvoiceFees InvoiceTermsFor(JsonElement master, long version, string network, string? token)
        {
            if (!IsObject(master)) throw new FormatException("the tenancy could not be read");
            var feeConfig = Field(master, "feeConfig");
            var previous = Field(master, "previousFeeConfig");
            JsonElement fc = default;
            if (IsObject(feeConfig) && IsWhole(Field(feeConfig, "version"), out var v1) && v1 == version) fc = feeConfig;
            else if (IsObject(previous) && IsWhole(Field(previous, "version"), out var v2) && v2 == version) fc = previous;
            var rule = Field(fc, "invoiceFee");
            if (!IsObject(rule) || !IsObject(Field(rule, "service")))
            {
                throw new FormatException("this tenancy has set no invoice fee: its members cannot create invoices until it does");
            }
            var ceiling = Field(master, "invoiceFeeCeiling");
            if (ceiling.ValueKind == JsonValueKind.Undefined || ceiling.ValueKind == JsonValueKind.Null)
            {
                using var fallback = JsonDocument.Parse(DefaultInvoiceFeeCeiling);
                ceiling = fallback.RootElement.Clone();
            }
            var assetKey = network + ":" + Token(token);
            var service = Clamp(Field(rule, "service"), Field(ceiling, "service"), assetKey);
            if (service is null) throw new FormatException("this tenancy does not invoice " + assetKey);
            if (service.Min == "0")
            {
                throw new FormatException(
                    $"Varnir's ceiling for this tenancy allows no service fee minimum on {assetKey}: no invoice in it until Varnir lists it");
            }
            var depositRule = Field(rule, "deposit");
            var deposit = depositRule.ValueKind == JsonValueKind.Undefined || depositRule.ValueKind == JsonValueKind.Null
                ? null
                : Clamp(depositRule, Field(ceiling, "deposit"), assetKey);
            if (deposit != null && deposit.Bps == 0 && deposit.Min == "0" && deposit.Flat == "0") deposit = null;
            return new InvoiceFees(service, deposit);
        }

        // -- the entry's umid --------------------------------------------------------------------

        private static string Sha256Hex(string text)
        {
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(new UTF8Encoding(false).GetBytes(text));
            var hex = new StringBuilder(digest.Length * 2);
            foreach (var b in digest) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        /// <summary>
        /// The umids a signed entry can have on the ledger (Activeledger TransactionId.of): at network build 51103 or
        /// more sha256 of the serialised <c>$tx</c> alone, below it sha256 of the whole entry as sent
        /// (<c>$sigs</c> included). Both are tried: the client does not know the nodes' build. Pass the EXACT bytes
        /// this SDK signed and sent.
        /// </summary>
        public static IReadOnlyList<string> EntryUmidCandidates(string txBytes, string entryBytes) =>
            new[] { Sha256Hex(txBytes), Sha256Hex(entryBytes) };

        // -- the deposit minimum ----------------------------------------------------------------

        /// <summary>Rough US$1 of each native coin in whole units, by native symbol (@varnir/network-codes NATIVE_DEPOSIT_MINIMUMS).</summary>
        private static readonly Dictionary<string, string> NativeDepositMinimums = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ETH"] = "0.0003",
            ["BNB"] = "0.0015",
            ["TRX"] = "3",
            ["POL"] = "4",
        };

        /// <summary>Testnet native minimums in whole units, by canonical code (TESTNET_NATIVE_DEPOSIT_MINIMUMS).</summary>
        private static readonly Dictionary<string, string> TestnetNativeDepositMinimums = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sep"] = "0.00001",
            ["base-sepolia"] = "0.00001",
            ["arb-sepolia"] = "0.00001",
            ["tbnb"] = "0.0001",
            ["niles"] = "0.1",
            ["shasta"] = "0.1",
            ["polygon-amoy"] = "0.01",
        };

        /// <summary>Dollar stablecoins by upper-case registry symbol: one whole unit at the token's own decimals.</summary>
        private static readonly HashSet<string> DepositMinimumStablecoins = new HashSet<string>(StringComparer.Ordinal)
        {
            "USDT", "TETHER", "USDC", "VUSDC",
        };

        private static readonly Regex WholeUnits = new Regex(@"\A\d+(\.\d+)?\z", RegexOptions.Compiled);

        /// <summary>A whole-unit decimal as raw units, exactly; null when malformed or finer than <paramref name="decimals"/>.</summary>
        private static BigInteger? WholeToRaw(string whole, int decimals)
        {
            if (!WholeUnits.IsMatch(whole) || decimals < 0) return null;
            var dot = whole.IndexOf('.');
            var integer = dot < 0 ? whole : whole.Substring(0, dot);
            var fraction = dot < 0 ? string.Empty : whole.Substring(dot + 1);
            if (fraction.Length > decimals) return null;
            return BigInteger.Parse(integer + fraction.PadRight(decimals, '0'), CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Why an invoice of <paramref name="amountRaw"/> cannot be paid on this chain, or null (port of
        /// <c>ledgerInvoiceMinimumProblem</c>). Invoices are paid by ONE deposit of the exact amount, and a deposit
        /// below its asset's deposit minimum is never registered (@varnir/network-codes deposit-minimum.ts, owner
        /// ruling 2026-11-10), so the ledger would hold an invoice nobody can pay. The ledger's <c>create</c> does not
        /// check it. These are the published defaults only: a gateway's override is server config this client cannot
        /// see. Natives: the testnet figure by canonical code on a network the registry marks <c>testnet</c>, else
        /// the production figure by native symbol; stablecoins (USDT, TETHER, USDC, VUSDC, any case): 1 whole unit at
        /// the token's decimals; any other token, and any network that is not EVM or Tron: not gated.
        /// </summary>
        /// <param name="ledgerCode">The chain's ledger code.</param>
        /// <param name="label">The chain's label, for the message.</param>
        /// <param name="tokenKey"><c>#native</c> or the token's registry address.</param>
        /// <param name="symbol">The registry's symbol for a token, the chain's native symbol for native.</param>
        /// <param name="decimals">The token's decimals (ignored for native: the network's own are used).</param>
        /// <param name="amountRaw">The amount, raw units.</param>
        public static string? LedgerInvoiceMinimumProblem(
            string ledgerCode, string label, string tokenKey, string symbol, int decimals, string amountRaw)
        {
            var facts = Networks.RegistryEntry(ledgerCode);
            if (facts is null) return null;
            var f = facts.Value;
            var family = f.GetProperty("family").GetString();
            if (family != "evm" && family != "tron") return null;
            string? whole;
            int scale;
            if (tokenKey == "#native")
            {
                scale = f.GetProperty("nativeDecimals").GetInt32();
                var canonical = f.GetProperty("canonical").GetString()!;
                var environment = f.TryGetProperty("environment", out var env) ? env.GetString() : null;
                string? testnet = null;
                if (environment == "testnet") TestnetNativeDepositMinimums.TryGetValue(canonical, out testnet);
                whole = testnet;
                if (whole is null)
                {
                    NativeDepositMinimums.TryGetValue(f.GetProperty("nativeSymbol").GetString()!.ToUpperInvariant(), out whole);
                }
            }
            else
            {
                scale = decimals;
                whole = DepositMinimumStablecoins.Contains((symbol ?? string.Empty).Trim().ToUpperInvariant()) ? "1" : null;
            }
            if (whole is null) return null;
            var raw = WholeToRaw(whole, scale);
            if (raw is null) return null;
            if (BigInteger.Parse(amountRaw, NumberStyles.None, CultureInfo.InvariantCulture) >= raw.Value) return null;
            return $"The minimum payment on {label} is {whole} {symbol}. Smaller deposits are not registered, so this invoice could never be paid. Nothing was signed.";
        }

        /// <summary>
        /// The unsigned <c>cancel</c>: the creator closes its open invoice and
        /// frees the amount.
        /// </summary>
        public static JsonObject CancelTx(
            string contract, string creator, string invoice, string wallet,
            string ns = "varnir", long? fixedExpireAt = null)
        {
            var owner = new JsonObject();
            owner.Set("$stream", creator);
            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            var invoiceRef = new JsonObject();
            invoiceRef.Set("$stream", invoice);
            var walletRef = new JsonObject();
            walletRef.Set("$stream", wallet);
            var outputs = new JsonObject();
            outputs.Set("invoice", invoiceRef);
            outputs.Set("wallet", walletRef);

            var tx = new JsonObject();
            tx.Set("$namespace", ns);
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(contract));
            tx.Set("$entry", "cancel");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            return Transactions.StampExpiry(tx, fixedExpireAt);
        }

        // -- paying an invoice from a balance -----------------------------------------------------

        /// <summary>A refusal before anything is signed: the SDK error code and its exact text.</summary>
        internal readonly struct PayRefusal
        {
            internal PayRefusal(VarnirErrorCode code, string message)
            {
                Code = code;
                Message = message;
            }

            internal VarnirErrorCode Code { get; }

            internal string Message { get; }

            internal VarnirException ToException() => new VarnirException(Code, Message);
        }

        /// <summary>What a payment of an invoice is built from, as the invoice document names it.</summary>
        internal sealed class PayFields
        {
            internal PayFields(
                string wallet, string creator, string network, string token, string amount, JsonElement key,
                string kind = "hub", string? tenantId = null, JsonElement fees = default)
            {
                Wallet = wallet;
                Creator = creator;
                Network = network;
                Token = token;
                Amount = amount;
                Key = key;
                Kind = kind;
                TenantId = tenantId;
                Fees = fees;
            }

            /// <summary><c>hub</c>, <c>tenancy</c> (names the creator's shard) or <c>malformed</c> (paid fee-free, naming no shard).</summary>
            internal string Kind { get; }

            /// <summary>The invoice's tenancy (<c>tenancy</c> only).</summary>
            internal string? TenantId { get; }

            /// <summary>The fee terms the invoice snapshotted (<c>tenancy</c> only; default otherwise).</summary>
            internal JsonElement Fees { get; }

            internal string Wallet { get; }

            internal string Creator { get; }

            internal string Network { get; }

            internal string Token { get; }

            internal string Amount { get; }

            internal JsonElement Key { get; }
        }

        private static bool IsLowerHex64(string? text)
        {
            if (text is null || text.Length != 64) return false;
            foreach (var c in text)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static string? StringProp(JsonElement doc, string name) =>
            doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        /// <summary>
        /// The checks of paying an invoice that depend only on the invoice document (shared vectors
        /// <c>pay-invoice.json</c>, checks 1-7): the refusal, or the fields the payment is built from.
        /// </summary>
        internal static PayRefusal? PayInvoiceDocProblem(
            string invoiceId, string payer, JsonElement doc, long now, out PayFields? fields, bool tenancy = false)
        {
            fields = null;
            if (StringProp(doc, "kind") != "varnir.invoice") return new PayRefusal(VarnirErrorCode.NotFound, invoiceId + " is not an invoice.");
            if (StringProp(doc, "creator") == payer) return new PayRefusal(VarnirErrorCode.Validation, "an invoice cannot be paid by its own creator.");
            if (StringProp(doc, "state") != "open")
            {
                var state = doc.TryGetProperty("state", out var s) ? (s.ValueKind == JsonValueKind.String ? s.GetString() : s.GetRawText()) : "undefined";
                return new PayRefusal(VarnirErrorCode.AlreadySettled, $"this invoice is {state}, not open.");
            }
            if (!doc.TryGetProperty("expires", out var expires) || expires.ValueKind != JsonValueKind.Number
                || !expires.TryGetDouble(out var expiresAt) || expiresAt <= now)
            {
                return new PayRefusal(VarnirErrorCode.AlreadySettled, "this invoice has expired.");
            }
            var hasTenantId = doc.TryGetProperty("tenantId", out var tenantIdValue) && tenantIdValue.ValueKind != JsonValueKind.Null;
            var kind = hasTenantId ? PayInvoiceTenancy.InvoiceTenancyOf(doc) : "hub";
            if (kind != "hub" && !tenancy)
            {
                return new PayRefusal(
                    VarnirErrorCode.Validation,
                    "this invoice belongs to a tenancy: paying it from a balance is not supported yet, pay its address on L1. Nothing was signed.");
            }
            var wallet = StringProp(doc, "wallet");
            var creator = StringProp(doc, "creator");
            if (!IsLowerHex64(wallet) || !IsLowerHex64(creator))
            {
                return new PayRefusal(VarnirErrorCode.Validation, "the invoice names no wallet or creator.");
            }
            var network = StringProp(doc, "network");
            var token = StringProp(doc, "token");
            var amount = StringProp(doc, "amount");
            if (network is null || token is null || amount is null || amount.Length == 0 || amount[0] < '1' || amount[0] > '9'
                || !amount.All(c => c >= '0' && c <= '9'))
            {
                return new PayRefusal(VarnirErrorCode.Validation, "the invoice has no readable asset or amount.");
            }
            doc.TryGetProperty("key", out var key);
            var isTenancy = kind == "tenancy";
            doc.TryGetProperty("fees", out var invoiceFees);
            fields = new PayFields(
                wallet!, creator!, network, token, amount, key, kind,
                isTenancy ? StringProp(doc, "tenantId") : null, isTenancy ? invoiceFees : default);
            return null;
        }

        /// <summary>
        /// The wallet-index and balance checks after <see cref="PayInvoiceDocProblem"/> (checks 8-10). A null
        /// <paramref name="walletDoc"/> or <paramref name="payerDoc"/> is an unreadable document.
        /// </summary>
        internal static PayRefusal? PayInvoiceFundsProblem(
            string invoiceId, PayFields fields, JsonElement? walletDoc, JsonElement? payerDoc, string payerFee = "0")
        {
            JsonElement entry = default;
            var found = false;
            if (walletDoc is { } w && w.ValueKind == JsonValueKind.Object && w.TryGetProperty("openInvoices", out var index)
                && index.ValueKind == JsonValueKind.Object && fields.Key.ValueKind == JsonValueKind.String)
            {
                found = index.TryGetProperty(fields.Key.GetString()!, out entry);
            }
            if (!found || entry.ValueKind != JsonValueKind.Object || StringProp(entry, "invoiceId") != invoiceId)
            {
                return new PayRefusal(VarnirErrorCode.AlreadySettled, "the merchant's wallet no longer lists this invoice as open.");
            }
            if (entry.TryGetProperty("reserved", out _))
            {
                return new PayRefusal(VarnirErrorCode.Validation, "a payment of this invoice is already held; it is paid or returned when that hold ends.");
            }
            var balance = BigInteger.Zero;
            if (payerDoc is { } p && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("layer2", out var l2)
                && l2.ValueKind == JsonValueKind.Object && l2.TryGetProperty(fields.Network, out var net)
                && net.ValueKind == JsonValueKind.Object && net.TryGetProperty(fields.Token, out var asset)
                && asset.ValueKind == JsonValueKind.Object)
            {
                var text = StringProp(asset, "balance");
                if (text is { Length: > 0 } && text.All(c => c >= '0' && c <= '9')) balance = BigInteger.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            if (balance < BigInteger.Parse(fields.Amount, NumberStyles.None, CultureInfo.InvariantCulture))
            {
                return new PayRefusal(
                    VarnirErrorCode.InsufficientBalance,
                    "the balance is below the invoice amount (a payment is never split between the balance and L1). Nothing was signed.");
            }
            if (balance < BigInteger.Parse(fields.Amount, NumberStyles.None, CultureInfo.InvariantCulture) + BigInteger.Parse(payerFee, NumberStyles.None, CultureInfo.InvariantCulture))
            {
                return new PayRefusal(
                    VarnirErrorCode.InsufficientBalance,
                    $"the balance is below the invoice amount plus this identity's tenancy fee of {payerFee} (a payment is never split between the balance and L1). Nothing was signed.");
            }
            return null;
        }

        /// <summary>
        /// The unsigned <c>Varnir.CryptoTransfer</c> <c>payinvoice</c>, signed by the payer. KEY ORDER IS THE SIGNED
        /// BYTES (the reference's): <c>$namespace, $contract, $entry, $i{owner{$stream, network, token, amount,
        /// invoiceId, ref}}, $o{invoice, wallet, to[, invoiceTenant]}, $expire</c>. An untagged payer; a tenancy invoice also
        /// names the creator's shard as <c>$o.invoiceTenant</c> (last).
        /// </summary>
        public static JsonObject PayInvoiceTx(
            string contract, string payer, string invoice, string wallet, string creator,
            string network, string token, string amount, string ns = "varnir", long? fixedExpireAt = null,
            string? invoiceTenant = null)
        {
            var owner = new JsonObject();
            owner.Set("$stream", payer);
            owner.Set("network", network);
            owner.Set("token", token);
            owner.Set("amount", amount);
            owner.Set("invoiceId", invoice);
            owner.Set("ref", invoice);
            var inputs = new JsonObject();
            inputs.Set("owner", owner);

            JsonObject Stream(string id)
            {
                var o = new JsonObject();
                o.Set("$stream", id);
                return o;
            }
            var outputs = new JsonObject();
            outputs.Set("invoice", Stream(invoice));
            outputs.Set("wallet", Stream(wallet));
            outputs.Set("to", Stream(creator));
            if (!string.IsNullOrEmpty(invoiceTenant)) outputs.Set("invoiceTenant", Stream(invoiceTenant!));

            var tx = new JsonObject();
            tx.Set("$namespace", ns);
            tx.Set("$contract", NetworkConfig.WithVersionWildcard(contract));
            tx.Set("$entry", "payinvoice");
            tx.Set("$i", inputs);
            tx.Set("$o", outputs);
            return Transactions.StampExpiry(tx, fixedExpireAt);
        }
    }
}
