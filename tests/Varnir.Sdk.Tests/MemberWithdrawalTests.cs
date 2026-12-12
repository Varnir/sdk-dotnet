using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// W2, the member-paid L1 withdrawal (<see cref="TenantTag.BuildMemberWithdrawal"/>, the
    /// L1 path of <see cref="VarnirClient.SendAsync"/>), and
    /// <see cref="VarnirClient.QuoteTenantFeeAsync"/>. Ported from chain-client
    /// <c>test/tenant-tag.test.ts</c> (the W2 block) and the Python port's
    /// <c>tests/test_member_withdrawal.py</c>. Expected values are computed independently of the
    /// SDK: shard id = sha256(tenantId + "tenant.shard." + index), index = the priority map's entry
    /// else the first 8 hex of sha256(sender id) mod shards, fee = floor(amount * bps / 10000) + flat,
    /// and a sub-tenancy pays the parent's base plus its own overlay.
    /// </summary>
    public class MemberWithdrawalTests
    {
        private const string TestKey = "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";
        private const string Id = "3518a21e0e856e212dd79ab6e381d598388794c9b76f05258845fd2f07b4d256";
        private static readonly string Tenant = new string('a', 64);
        private static readonly string Sub = new string('d', 64);
        private static readonly string Ct = new string('0', 64);
        private const string L1To = "0xabababababababababababababababababababab";
        private const string Chain = "niles";
        private const string NileTo = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
        private const long Expire = 1_800_000_000_000;
        private const string Off = "Tenants - a shard named without a tenant id needs tag-free fees (tenantFeeFromIdentity), which are not on";
        private const string NameShard = "Tenants - this identity belongs to a tenancy: name its shard ($o.tenant)";
        private const string WRates = "{\"transfer\":{\"bps\":100,\"flat\":\"5\"},\"withdrawal\":{\"bps\":200,\"flat\":\"7\"}}";

        private static string H(string text)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static string Shard(string tenantId, string sender, uint shards) =>
            H(tenantId + "tenant.shard." + (uint.Parse(H(sender).Substring(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture) % shards));

        /// <summary>A tenancy master; <paramref name="edit"/> changes it before it is serialised.</summary>
        private static string MasterJson(string tenantId = null!, Action<JsonNode>? edit = null)
        {
            tenantId ??= Tenant;
            var doc = JsonNode.Parse(
                "{\"_id\":\"" + tenantId + "\",\"_rev\":\"5-0\",\"kind\":\"varnir.tenant\",\"tenantId\":\"" + tenantId + "\"," +
                "\"suspended\":false,\"signing\":{\"mode\":\"membership\"}," +
                "\"feeConfig\":{\"version\":2,\"shards\":4,\"rates\":" + WRates + "}}")!;
            edit?.Invoke(doc);
            return doc.ToJsonString();
        }

        private static string SubJson(string rates = "{\"withdrawal\":{\"bps\":30,\"flat\":\"1\"}}") =>
            MasterJson(Sub, d =>
            {
                d["parentId"] = Tenant;
                d["feeConfig"] = JsonNode.Parse("{\"version\":7,\"shards\":2,\"rates\":" + rates + "}");
            });

        private static string MemberJson(string masterJson, bool withM = true)
        {
            using var master = JsonDocument.Parse(masterJson);
            var tenantId = master.RootElement.GetProperty("tenantId").GetString();
            var m = withM ? "\"m\":\"" + tenantId + "\"," : "";
            return "{\"_id\":\"" + Id + "\",\"_rev\":\"9-0\",\"tm\":{" + m + "\"h\":\"" +
                   TenantTag.TenantMemberHash(master.RootElement, Id) + "\",\"issued\":1}}";
        }

        private static Activeledger.JsonObject Plain() =>
            Transactions.Send(Id, "SEP", "#native", "10000", L1To, Ct, "varnir", Expire);

        private static MemberWithdrawalInput Input(string? master = null, string? member = null, string? parent = null,
            string tenantId = null!, string amount = "10000", string? maxFee = null)
        {
            master ??= MasterJson();
            return new MemberWithdrawalInput
            {
                Tx = Plain(),
                From = Id,
                Amount = amount,
                TenantId = tenantId ?? Tenant,
                Master = JsonDocument.Parse(master).RootElement,
                SenderState = JsonDocument.Parse(member ?? MemberJson(master)).RootElement,
                Parent = parent == null ? null : JsonDocument.Parse(parent).RootElement,
                MaxFee = maxFee,
            };
        }

        private static JsonElement Parse(Activeledger.JsonObject tx) =>
            JsonDocument.Parse(Transactions.Canonical(tx)).RootElement;

        private static string TagOf(Activeledger.JsonObject tx) =>
            Parse(tx).GetProperty("$i").GetProperty("owner").GetProperty("tenant").GetRawText();

        private static VarnirErrorCode CodeOf(Func<object> build) => Assert.Throws<VarnirException>(build).Code;

        // ---- the builder ----

        [Fact]
        public void The_shard_is_named_unsigned_with_a_bound_and_no_id_and_the_withdrawal_fee_is_quoted()
        {
            var input = Input();
            var before = Transactions.Canonical(input.Tx);
            var built = TenantTag.BuildMemberWithdrawal(input);
            var shard = Shard(Tenant, Id, 4);

            // Key order is the signed bytes: $o after $r, $expire last, tenant last inside $i.owner.
            Assert.Equal(
                "{\"$contract\":\"" + Ct + "\",\"$namespace\":\"varnir\",\"$entry\":\"sign\"," +
                "\"$i\":{\"owner\":{\"$stream\":\"" + Id + "\",\"network\":\"SEP\",\"token\":\"#native\",\"amount\":\"10000\",\"to\":\"" + L1To + "\"," +
                "\"tenant\":{\"version\":2}}},\"$r\":{},\"$o\":{\"tenant\":{\"$stream\":\"" + shard + "\"}},\"$expire\":" + Expire + "}",
                Transactions.Canonical(built.Tx));
            // rates.withdrawal: floor(10000 * 200 / 10000) + 7 = 207 (not the transfer rate's 105).
            Assert.Equal("207", built.Quote.Fee);
            Assert.Equal("10207", built.Quote.Total);
            Assert.Null(built.Quote.Base);
            Assert.Null(built.Quote.Overlay);
            Assert.Equal(shard, built.ShardId);
            Assert.Equal(Tenant, built.EntryLabel);
            Assert.Equal(before, Transactions.Canonical(input.Tx));
        }

        [Fact]
        public void The_fee_rounds_down_and_a_priority_shard_is_used()
        {
            var master = MasterJson(edit: d => d["feeConfig"] = JsonNode.Parse(
                "{\"version\":3,\"shards\":4,\"priority\":{\"" + Id + "\":257},\"rates\":{\"withdrawal\":{\"bps\":33,\"flat\":\"2\"}}}"));
            var built = TenantTag.BuildMemberWithdrawal(Input(master, amount: "12345"));
            // floor(12345 * 33 / 10000) = floor(40.7385) = 40, + 2 flat.
            Assert.Equal("42", built.Quote.Fee);
            Assert.Equal("12387", built.Quote.Total);
            Assert.Equal(H(Tenant + "tenant.shard.257"), built.ShardId);
            Assert.Equal("{\"version\":3}", TagOf(built.Tx));
        }

        [Fact]
        public void A_cap_is_signed_as_maxFee_and_one_below_the_quote_or_malformed_is_refused()
        {
            Assert.Equal("{\"version\":2,\"maxFee\":\"207\"}", TagOf(TenantTag.BuildMemberWithdrawal(Input(maxFee: "207")).Tx));
            var below = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(maxFee: "206")));
            Assert.Equal(VarnirErrorCode.Validation, below.Code);
            Assert.Equal(
                "This identity's tenancy now charges a fee of 207 on this withdrawal, above the 206 agreed. Nothing was signed; review the fee and send again.",
                below.Message);
            var malformed = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(maxFee: "2.5")));
            Assert.Equal(VarnirErrorCode.Validation, malformed.Code);
            Assert.Equal("maxTenantFee must be a whole-number string in the asset's smallest unit", malformed.Message);
        }

        [Fact]
        public void No_withdrawal_rate_is_fee_zero_still_names_the_shard_and_a_cap_of_zero_is_valid()
        {
            var master = MasterJson(edit: d => d["feeConfig"]!["rates"] = JsonNode.Parse("{\"transfer\":{\"bps\":100,\"flat\":\"5\"}}"));
            var free = TenantTag.BuildMemberWithdrawal(Input(master));
            Assert.Equal("0", free.Quote.Fee);
            Assert.Equal("10000", free.Quote.Total);
            Assert.Equal(Shard(Tenant, Id, 4), Parse(free.Tx).GetProperty("$o").GetProperty("tenant").GetProperty("$stream").GetString());
            var zero = TenantTag.BuildMemberWithdrawal(Input(master, maxFee: "0"));
            Assert.Equal("{\"version\":2,\"maxFee\":\"0\"}", TagOf(zero.Tx));
            // A fee that rose above a cap of 0.
            Assert.Equal(VarnirErrorCode.Validation, CodeOf(() => TenantTag.BuildMemberWithdrawal(Input(maxFee: "0"))));
        }

        [Fact]
        public void A_sub_tenancy_signs_parentVersion_and_r_parent_and_pays_base_plus_overlay()
        {
            var sub = SubJson();
            var built = TenantTag.BuildMemberWithdrawal(Input(sub, parent: MasterJson(), tenantId: Sub));
            Assert.Equal("{\"version\":7,\"parentVersion\":2}", TagOf(built.Tx));
            Assert.Equal("{\"parent\":\"" + Tenant + "\"}", Parse(built.Tx).GetProperty("$r").GetRawText());
            // base: the parent's withdrawal rate floor(10000 * 200 / 10000) + 7 = 207; overlay: 30 bps of 10000 = 30, + 1 = 31.
            Assert.Equal("207", built.Quote.Base);
            Assert.Equal("31", built.Quote.Overlay);
            Assert.Equal("238", built.Quote.Fee);
            Assert.Equal("10238", built.Quote.Total);
            Assert.Equal(Shard(Sub, Id, 2), built.ShardId);
            Assert.Equal(Tenant, built.EntryLabel);
            Assert.Equal(
                new[] { "$contract", "$namespace", "$entry", "$i", "$r", "$o", "$expire" },
                Parse(built.Tx).EnumerateObject().Select(p => p.Name).ToArray());
        }

        [Fact]
        public void The_builder_refuses_with_the_spec_codes_and_messages()
        {
            var sub = SubJson();
            var noParent = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(sub, tenantId: Sub)));
            Assert.Equal(VarnirErrorCode.NotFound, noParent.Code);
            Assert.Equal("The sub-tenant's parent master could not be read.", noParent.Message);

            var live = MasterJson(edit: d => d["signing"] = JsonNode.Parse("{\"mode\":\"live\"}"));
            var gateway = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(live)));
            Assert.Equal(VarnirErrorCode.TenantNeedsGateway, gateway.Code);
            Assert.Equal("This tenant signs every operation (signing live): withdraw through the tenant gateway.", gateway.Message);

            Assert.Equal(VarnirErrorCode.TenantNotMember,
                CodeOf(() => TenantTag.BuildMemberWithdrawal(Input(member: "{\"_id\":\"" + Id + "\"}"))));
            var revoked = MasterJson(edit: d => d["revokedBefore"] = 5);
            Assert.Equal(VarnirErrorCode.TenantNotMember,
                CodeOf(() => TenantTag.BuildMemberWithdrawal(Input(revoked, member: MemberJson(revoked)))));

            var zero = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(amount: "0")));
            Assert.Equal(VarnirErrorCode.Validation, zero.Code);
            Assert.Equal("amount must be a positive whole-number string", zero.Message);

            var badId = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(tenantId: "nope")));
            Assert.Equal(VarnirErrorCode.Validation, badId.Code);
            Assert.Equal("the tenancy id must be the 64-character hex id of a tenant master", badId.Message);

            var other = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(MasterJson(edit: d => d["kind"] = "other"))));
            Assert.Equal(VarnirErrorCode.NotFound, other.Code);
            Assert.Equal(Tenant + " is not a tenant stream", other.Message);

            var noConfig = Assert.Throws<VarnirException>(() => TenantTag.BuildMemberWithdrawal(Input(MasterJson(edit: d => d["feeConfig"]!["shards"] = "4"))));
            Assert.Equal(VarnirErrorCode.Validation, noConfig.Code);
            Assert.Equal("The tenant has no usable fee config.", noConfig.Message);

            // No suspended check here: IdentityTenancy has already ruled a stopped tenancy out.
            var suspended = MasterJson(edit: d => d["suspended"] = true);
            Assert.Equal("207", TenantTag.BuildMemberWithdrawal(Input(suspended, member: MemberJson(suspended))).Quote.Fee);
        }

        [Fact]
        public void QuoteMemberFee_prices_either_op()
        {
            using var master = JsonDocument.Parse(MasterJson());
            using var sub = JsonDocument.Parse(SubJson());
            var transfer = TenantTag.QuoteMemberFee(master.RootElement, null, "transfer", "10000");
            Assert.Equal(("105", (string?)null, (string?)null), (transfer.Fee, transfer.Base, transfer.Overlay));
            var withdrawal = TenantTag.QuoteMemberFee(master.RootElement, null, "withdrawal", "10000");
            Assert.Equal(("207", (string?)null, (string?)null), (withdrawal.Fee, withdrawal.Base, withdrawal.Overlay));
            var split = TenantTag.QuoteMemberFee(sub.RootElement, master.RootElement, "withdrawal", "10000");
            Assert.Equal(("238", "207", "31"), (split.Fee, split.Base, split.Overlay));
        }

        // ---- SendAsync to L1 against stubbed nodes ----

        private static string Meta(string id) => "{\"_id\":\"" + id + ":stream\",\"_rev\":\"1-m\"}";

        private static string Holding(Dictionary<string, string> streams) =>
            "[" + string.Join(",", streams.SelectMany(kv => new[] { kv.Value, Meta(kv.Key) })) + "]";

        private static (HttpStatusCode, string) Reject(string message) =>
            (HttpStatusCode.OK, "{\"$umid\":\"" + new string('8', 64) + "\",\"$summary\":{\"total\":4,\"vote\":0,\"commit\":0,\"errors\":[\"" + message + "\"]}}");

        private static (HttpStatusCode, string) Committed(int n) =>
            (HttpStatusCode.OK, "{\"$umid\":\"" + n.ToString("x64", CultureInfo.InvariantCulture) + "\",\"$summary\":{\"total\":4,\"vote\":4,\"commit\":1}}");

        private static bool NamesShard(string body) => body.Contains("\"$o\":");

        /// <summary>Four ledger nodes holding <see cref="Streams"/>; <see cref="Reply"/> answers the n-th write (null: committed).</summary>
        private sealed class Network
        {
            internal NodeStub Stub { get; }
            internal Dictionary<string, string> Streams { get; }
            internal List<(string Url, string Body)> Writes { get; } = new List<(string, string)>();
            internal Func<int, string, (HttpStatusCode, string)?> Reply { get; set; } = (_, __) => null;
            internal string? Book { get; set; }
            internal string? Balance { get; set; }
            private readonly NodeStub.Answer _answer;

            internal Network(Dictionary<string, string> streams)
            {
                Streams = streams;
                _answer = NodeStub.Answer.Json(Holding(streams));
                Stub = new NodeStub(_answer, _answer, _answer, _answer);
                Stub.Other = (request, body) =>
                {
                    var url = request.RequestUri!.ToString();
                    if (request.Method == HttpMethod.Post && body != null && body.Contains("\"$tx\""))
                    {
                        Writes.Add((url, body));
                        return Reply(Writes.Count, body) ?? Committed(Writes.Count);
                    }
                    if (url.EndsWith("/book/orders", StringComparison.Ordinal) && Book != null) return (HttpStatusCode.OK, Book);
                    if (url.EndsWith("/console/stream/" + Id, StringComparison.Ordinal) && Balance != null) return (HttpStatusCode.OK, Balance);
                    return (HttpStatusCode.OK, url.EndsWith("/book/orders", StringComparison.Ordinal) ? "[]" : "{\"notFound\":true}");
                };
            }

            /// <summary>Serve <see cref="Streams"/> again after a change.</summary>
            internal void Refresh() => _answer.Body = Holding(Streams);

            internal VarnirClient Client(string? key = TestKey) =>
                new VarnirClient(Id, privateKey: key, http: new HttpClient(Stub));

            internal static Network Member(string? master = null)
            {
                master ??= MasterJson();
                return new Network(new Dictionary<string, string> { [Tenant] = master, [Id] = MemberJson(master) });
            }

            /// <summary>The tx a write carried.</summary>
            internal JsonElement Tx(int index) => JsonDocument.Parse(Writes[index].Body).RootElement.GetProperty("$tx");
        }

        private static Task<SendResult> Withdraw(VarnirClient client, string? maxTenantFee = null) =>
            // 0.01 of Nile's 6-decimals native coin = 10000 raw.
            client.SendAsync(Chain, "0.01", NileTo, fixedExpireAt: Expire, settlement: Settlement.L1, maxTenantFee: maxTenantFee);

        private static string OwnRead => "{\"$streams\":[\"" + Id + "\",\"" + Id + ":stream\"]}";

        [Fact]
        public async Task A_member_names_its_shard_enters_at_the_tenant_node_and_reports_the_quote()
        {
            var net = Network.Member();
            using var client = net.Client();

            var result = await Withdraw(client);

            var shard = Shard(Tenant, Id, 4);
            Assert.Single(net.Writes);
            var tx = net.Tx(0);
            Assert.Equal("sign", tx.GetProperty("$entry").GetString());
            Assert.Equal("{\"version\":2}", tx.GetProperty("$i").GetProperty("owner").GetProperty("tenant").GetRawText());
            Assert.Equal("{\"tenant\":{\"$stream\":\"" + shard + "\"}}", tx.GetProperty("$o").GetRawText());
            Assert.Equal("{}", tx.GetProperty("$r").GetRawText());
            Assert.Equal(Expire, tx.GetProperty("$expire").GetInt64());
            Assert.Equal(EntryNode.Order(NodeStub.Nodes, Tenant)[0] + "/", net.Writes[0].Url);
            Assert.Equal(OwnRead, net.Stub.StreamReads[0].Body);
            Assert.Equal("l1", result.SettledOn);
            Assert.NotNull(result.Tenant);
            Assert.Equal(shard, result.Tenant!.ShardId);
            Assert.Equal("207", result.Tenant.Quote.Fee);
            Assert.Equal("10207", result.Tenant.Quote.Total);
        }

        [Fact]
        public async Task The_advisory_balance_check_counts_a_members_tenancy_fee_and_only_a_members()
        {
            // One open order of 1 reserved out of 10001: 10000 available.
            const string book = "[{\"orderHash\":\"h1\",\"order\":{\"maker\":\"" + Id + "\",\"give\":{\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"1\"}}}]";
            const string balance = "{\"layer2\":{\"TRX-NILE\":{\"#native\":{\"balance\":\"10001\"}}}}";

            var member = Network.Member();
            member.Book = book;
            member.Balance = balance;
            using (var client = member.Client())
            {
                var refused = await Assert.ThrowsAsync<VarnirException>(() => Withdraw(client));
                Assert.Equal(VarnirErrorCode.InsufficientBalance, refused.Code);
                Assert.StartsWith("send: amount 10207 exceeds the available balance of 10000", refused.Message);
                Assert.Empty(member.Writes);
            }

            var hub = new Network(new Dictionary<string, string> { [Id] = "{\"_id\":\"" + Id + "\",\"_rev\":\"1-0\"}" })
            {
                Book = book,
                Balance = balance,
            };
            using (var client = hub.Client())
            {
                await Withdraw(client);
                Assert.Single(hub.Writes);
            }
        }

        [Fact]
        public async Task MaxTenantFee_bounds_the_withdrawal_fee_and_a_transfer_sized_cap_is_refused_before_signing()
        {
            var net = Network.Member();
            using var client = net.Client();

            await Withdraw(client, "300");
            Assert.Equal("{\"version\":2,\"maxFee\":\"300\"}", net.Tx(0).GetProperty("$i").GetProperty("owner").GetProperty("tenant").GetRawText());

            // 105 is the transfer quote: it does not cover this withdrawal's 207.
            var refused = await Assert.ThrowsAsync<VarnirException>(() => Withdraw(client, "105"));
            Assert.Equal(VarnirErrorCode.Validation, refused.Code);
            Assert.Contains("fee of 207 on this withdrawal, above the 105 agreed", refused.Message);
            var malformed = await Assert.ThrowsAsync<VarnirException>(() => Withdraw(client, "1e3"));
            Assert.Equal(VarnirErrorCode.Validation, malformed.Code);
            Assert.Single(net.Writes);
        }

        [Fact]
        public async Task A_cap_on_an_l1_send_by_a_hub_user_is_ignored()
        {
            var net = new Network(new Dictionary<string, string> { [Id] = "{\"_id\":\"" + Id + "\",\"_rev\":\"1-0\"}" });
            using var client = net.Client();

            var result = await Withdraw(client, "0");

            Assert.Single(net.Writes);
            Assert.False(net.Tx(0).TryGetProperty("$o", out _));
            Assert.Null(result.Tenant);
        }

        [Theory]
        [InlineData("no-record")]
        [InlineData("no-m")]
        [InlineData("stopped")]
        [InlineData("live")]
        [InlineData("own-stream-absent")]
        public async Task Not_a_member_the_ledger_counts_sends_the_plain_withdrawal(string name)
        {
            var master = MasterJson();
            var streams = new Dictionary<string, string> { [Tenant] = master, [Id] = MemberJson(master) };
            switch (name)
            {
                case "no-record": streams[Id] = "{\"_id\":\"" + Id + "\",\"_rev\":\"9-0\"}"; break;
                case "no-m": streams[Id] = MemberJson(master, withM: false); break;
                case "stopped": streams[Tenant] = MasterJson(edit: d => d["suspended"] = true); break;
                case "live": streams[Tenant] = MasterJson(edit: d => d["signing"] = JsonNode.Parse("{\"mode\":\"live\"}")); break;
                case "own-stream-absent": streams.Remove(Id); break;
            }
            var net = new Network(streams);
            using var client = net.Client();

            var result = await Withdraw(client);

            Assert.Single(net.Writes);
            var tx = net.Tx(0);
            Assert.False(tx.GetProperty("$i").GetProperty("owner").TryGetProperty("tenant", out _));
            Assert.False(tx.TryGetProperty("$o", out _), "names no shard");
            Assert.Null(result.Tenant);
        }

        [Fact]
        public async Task Switch_off_plain_once_then_remembered_then_switch_on_rebuilds_with_the_shard()
        {
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (_, body) => NamesShard(body) ? Reject(Off) : null;

            var first = await Withdraw(client);
            Assert.Equal(2, net.Writes.Count);
            Assert.True(NamesShard(net.Writes[0].Body));
            Assert.False(NamesShard(net.Writes[1].Body), "then the plain withdrawal");
            Assert.Null(first.Tenant);

            // Remembered: the next one is plain, and only this identity's own stream is read.
            var readsBefore = net.Stub.StreamReads.Count;
            await Withdraw(client);
            Assert.Equal(3, net.Writes.Count);
            Assert.False(NamesShard(net.Writes[2].Body));
            var reads = net.Stub.StreamReads.Skip(readsBefore).ToList();
            Assert.NotEmpty(reads);
            Assert.All(reads, r => Assert.Equal(OwnRead, r.Body));

            // The switch then turned on: the plain one is refused "name its shard", the memory
            // cleared, and the withdrawal rebuilt with the shard in the same call.
            net.Reply = (_, body) => NamesShard(body) ? null : Reject(NameShard);
            var third = await Withdraw(client);
            Assert.Equal(5, net.Writes.Count);
            Assert.False(NamesShard(net.Writes[3].Body));
            Assert.True(NamesShard(net.Writes[4].Body));
            Assert.NotNull(third.Tenant);

            // The memory is cleared: the next withdrawal names the shard straight away.
            await Withdraw(client);
            Assert.Equal(6, net.Writes.Count);
            Assert.True(NamesShard(net.Writes[5].Body));
        }

        [Fact]
        public async Task A_cap_does_not_skip_the_withdrawal_memory()
        {
            // Unlike a transfer, the capped withdrawal names no id either, so the switch-off memory applies to it too.
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (_, body) => NamesShard(body) ? Reject(Off) : null;
            await Withdraw(client);
            Assert.Equal(2, net.Writes.Count);

            await Withdraw(client, "300");

            Assert.Equal(3, net.Writes.Count);
            Assert.False(NamesShard(net.Writes[2].Body));
        }

        [Fact]
        public async Task Switch_on_refusing_the_plain_retry_raises_the_first_refusal()
        {
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (_, body) => Reject(NamesShard(body) ? Off : NameShard);

            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() => Withdraw(client));

            Assert.Contains("needs tag-free fees", error.Message);
            Assert.Equal(2, net.Writes.Count);
        }

        [Fact]
        public async Task Any_other_refusal_is_not_retried()
        {
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (_, __) => Reject("Part-Balance to low : 1 < 2");

            await Assert.ThrowsAsync<LedgerRejectionException>(() => Withdraw(client));

            Assert.Single(net.Writes);
        }

        [Fact]
        public async Task After_a_transport_failure_there_is_never_a_plain_retry()
        {
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (n, _) => n == 1 ? throw new HttpRequestException("connection reset (simulated)") : Reject(Off);

            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() => Withdraw(client));

            Assert.True(error.AfterTransportFailure);
            Assert.All(net.Writes, w => Assert.True(NamesShard(w.Body), "never the plain withdrawal: the first may have committed"));
        }

        [Fact]
        public async Task A_stale_memory_with_no_tenancy_on_the_fresh_read_raises_the_refusal_without_a_second_send()
        {
            var master = MasterJson();
            var net = Network.Member(master);
            using var client = net.Client();
            net.Reply = (_, body) => NamesShard(body) ? Reject(Off) : null;
            await Withdraw(client);
            Assert.Equal(2, net.Writes.Count);

            net.Reply = (_, __) =>
            {
                // The member left meanwhile: its record no longer names a tenancy.
                net.Streams[Id] = MemberJson(master, withM: false);
                net.Refresh();
                return Reject(NameShard);
            };
            var error = await Assert.ThrowsAsync<LedgerRejectionException>(() => Withdraw(client));

            Assert.Contains("name its shard", error.Message);
            Assert.Equal(3, net.Writes.Count);
        }

        [Fact]
        public async Task An_unreadable_tenancy_is_a_read_failure_naming_the_withdrawal()
        {
            var master = MasterJson();
            var net = Network.Member(master);
            // The own stream reads; every read of the tenancy fails at the transport.
            using var client = new VarnirClient(Id, privateKey: TestKey, http: new HttpClient(new TenancyDown(net.Stub)));

            var error = await Assert.ThrowsAsync<VarnirException>(() => Withdraw(client));

            Assert.Equal(VarnirErrorCode.TenantReadFailed, error.Code);
            Assert.StartsWith("Could not read this identity's tenancy " + Tenant + " from the ledger nodes (", error.Message);
            Assert.EndsWith(
                "so whether this withdrawal carries its tenancy fee is unknown. Nothing was signed. Retry shortly.", error.Message);
            Assert.Empty(net.Writes);
        }

        /// <summary>Fails every node read that asks for the tenancy; passes the rest to the stub.</summary>
        private sealed class TenancyDown : DelegatingHandler
        {
            internal TenancyDown(HttpMessageHandler inner) : base(inner) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
            {
                if (request.RequestUri!.ToString().EndsWith("/a/stream", StringComparison.Ordinal) &&
                    (await request.Content!.ReadAsStringAsync().ConfigureAwait(false)).Contains(Tenant))
                {
                    throw new HttpRequestException("simulated connection refused");
                }
                return await base.SendAsync(request, ct).ConfigureAwait(false);
            }
        }

        // ---- QuoteTenantFeeAsync ----

        [Fact]
        public async Task QuoteTenantFee_quotes_both_ops_for_a_member_and_null_for_a_hub_sender_from_a_read_client()
        {
            var master = MasterJson();
            var net = Network.Member(master);
            using var reader = net.Client(key: null);

            var quote = await reader.QuoteTenantFeeAsync("10000");
            Assert.NotNull(quote);
            Assert.Equal(Tenant, quote!.TenantId);
            Assert.Equal(Shard(Tenant, Id, 4), quote.ShardId);
            Assert.Equal(("105", (string?)null, (string?)null), (quote.Transfer.Fee, quote.Transfer.Base, quote.Transfer.Overlay));
            Assert.Equal(("207", (string?)null, (string?)null), (quote.Withdrawal.Fee, quote.Withdrawal.Base, quote.Withdrawal.Overlay));

            // A sub with only a transfer rate, under that parent.
            var sub = SubJson("{\"transfer\":{\"bps\":30,\"flat\":\"1\"}}");
            net.Streams[Sub] = sub;
            net.Streams[Id] = MemberJson(sub);
            net.Refresh();
            var split = await reader.QuoteTenantFeeAsync("10000");
            Assert.NotNull(split);
            Assert.Equal(Sub, split!.TenantId);
            Assert.Equal(Shard(Sub, Id, 2), split.ShardId);
            Assert.Equal(("136", "105", "31"), (split.Transfer.Fee, split.Transfer.Base, split.Transfer.Overlay));
            Assert.Equal(("207", "207", "0"), (split.Withdrawal.Fee, split.Withdrawal.Base, split.Withdrawal.Overlay));

            // Own stream with no membership record: the hub.
            net.Streams[Id] = "{\"_id\":\"" + Id + "\",\"_rev\":\"1-0\"}";
            net.Refresh();
            Assert.Null(await reader.QuoteTenantFeeAsync("10000"));

            var readsBefore = net.Stub.StreamReads.Count;
            var bad = await Assert.ThrowsAsync<VarnirException>(() => reader.QuoteTenantFeeAsync("1.5"));
            Assert.Equal(VarnirErrorCode.Validation, bad.Code);
            Assert.Equal("amountRaw must be a whole-number string in the smallest unit of the asset sent.", bad.Message);
            Assert.Equal(readsBefore, net.Stub.StreamReads.Count);
            Assert.Empty(net.Writes);
        }

        [Fact]
        public async Task QuoteTenantFee_ignores_the_switch_off_memory()
        {
            var net = Network.Member();
            using var client = net.Client();
            net.Reply = (_, body) => NamesShard(body) ? Reject(Off) : null;
            await Withdraw(client);
            Assert.Equal(2, net.Writes.Count);

            var quote = await client.QuoteTenantFeeAsync("10000");

            Assert.NotNull(quote);
            Assert.Equal("207", quote!.Withdrawal.Fee);
            // The memory itself is untouched: the next withdrawal is still plain.
            await Withdraw(client);
            Assert.False(NamesShard(net.Writes[2].Body));
        }
    }
}
