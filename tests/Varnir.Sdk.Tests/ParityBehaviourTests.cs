using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Behaviour the shared vectors cannot see (the NOT PINNED items): the client's memory of holds,
    /// the strict reserved guard, order-proposal refusals, and the
    /// wallet check flow past its first request. Transcribed from the reference, tested here.
    /// </summary>
    public class ParityBehaviourTests
    {
        private const string Key = "0xe01fea8a48e2854fdd0255c12b1d704967d9401f11c3f4980006ced8977574dc";
        private const string Me = ScriptedWire.Identity;
        private const string Peer = ScriptedWire.Other;
        private const string Addr = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH";
        private const string Committed = "{\"$umid\":\"umid-1\",\"$summary\":{\"commit\":1}}";

        private static string Path(HttpRequestMessage r) => r.RequestUri!.PathAndQuery;

        private static bool IsLedger(string? body) => body != null && body.Contains("$tx");

        private static (HttpStatusCode, string) Ok(string json) => (HttpStatusCode.OK, json);

        // ---- holds ------------------------------------------------------------------------

        [Fact]
        public async Task A_send_that_reports_a_hold_is_remembered_so_waiting_on_the_bare_umid_refuses()
        {
            const string held =
                "{\"$umid\":\"umid-1\",\"$summary\":{\"commit\":1},\"$responses\":[[{\"id\":\"X\"},{\"id\":\"HOLDL2\"," +
                "\"hold\":{\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\"}}]]}";
            var http = new FakeHttp((request, body) =>
            {
                if (IsLedger(body)) return Ok(held);
                if (Path(request).Contains("/book/orders")) return Ok("[]");
                if (Path(request).Contains("/console/stream/HOLDL2"))
                {
                    return Ok("{\"to\":\"" + Peer + "\",\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\"}}");
                }
                return Ok("{}");
            });
            using var client = http.Client(Me, Key);

            var sent = await client.TransferOnLedgerAsync("niles", "1", Peer);
            Assert.Equal("HOLDL2", sent.Hold!.Id);

            // Only the umid is given: the client's own memory of the hold refuses it at once.
            var error = await Assert.ThrowsAsync<VarnirException>(
                () => client.WaitForTransferAsync("umid-1", timeoutMs: 100, intervalMs: 0));
            Assert.Equal(VarnirErrorCode.WithdrawalHeld, error.Code);
            Assert.Equal("HOLDL2", error.HoldId);
            Assert.Equal("2099-01-01T00:00:00.000Z", error.HoldUntil);
        }

        [Fact]
        public async Task Cancelling_a_hold_forgets_it()
        {
            const string held =
                "{\"$umid\":\"umid-1\",\"$summary\":{\"commit\":1},\"$responses\":[{\"id\":\"HOLDL2\"," +
                "\"hold\":{\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\"}}]}";
            var cancelled = false;
            var http = new FakeHttp((request, body) =>
            {
                if (IsLedger(body))
                {
                    if (body!.Contains("holdcancel")) { cancelled = true; return Ok("{\"$umid\":\"umid-2\",\"$summary\":{\"commit\":1}}"); }
                    return Ok(held);
                }
                var path = Path(request);
                if (path.Contains("/book/orders")) return Ok("[]");
                if (path.Contains("/console/stream/HOLDL2"))
                {
                    var state = cancelled ? "cancelled" : "held";
                    return Ok("{\"to\":\"" + Peer + "\",\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"" + state + "\",\"until\":\"2099-01-01T00:00:00.000Z\"}}");
                }
                if (path.Contains("/receipt/")) return Ok("{\"success\":true,\"umid\":\"umid-1\"}");
                return Ok("{}");
            });
            using var client = http.Client(Me, Key);
            await client.TransferOnLedgerAsync("niles", "1", Peer);

            Assert.Equal("umid-2", await client.CancelHeldTransferAsync("HOLDL2"));

            // Forgotten: no hold is known any more, so it polls the receipt like any transfer.
            var receipt = await client.WaitForTransferAsync("umid-1", timeoutMs: 1000, intervalMs: 0);
            Assert.True(receipt.GetProperty("success").GetBoolean());
        }

        [Fact]
        public async Task Speeding_up_a_held_invoice_payment_is_refused_before_anything_is_sent()
        {
            // A held payinvoice's release needs the invoice's streams as outputs, which SpeedUpTransferAsync does not name.
            var identity = Keys.ComputeIdentity(Signing.PublicKeyForPrivateKey(Key));
            var ledgerSent = false;
            var doc = "{\"to\":\"" + Peer + "\",\"invoice\":{\"id\":\"" + new string('b', 64) + "\",\"wallet\":\"" + new string('9', 64) +
                "\",\"key\":\"niles:#native:5\",\"tenantId\":null},\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\"}}";
            var http = new FakeHttp((request, body) =>
            {
                if (IsLedger(body))
                {
                    ledgerSent = true;
                    return Ok(Committed);
                }
                return Path(request).Contains("/console/stream/HOLDL2") ? Ok(doc) : Ok("{}");
            });
            using var client = http.Client(identity, Key);
            var error = await Assert.ThrowsAsync<VarnirException>(() => client.SpeedUpTransferAsync("HOLDL2", "ABCDEFGHJKMNPQRS"));
            Assert.Equal(VarnirErrorCode.Validation, error.Code);
            Assert.False(ledgerSent);
        }

        [Fact]
        public async Task A_hold_holding_its_tenancy_fee_names_the_shard_and_enters_at_the_tenancy_family_node()
        {
            // Decision D3 + review M2 (chain-client speedUpTransfer): while `tenantFee` is "held" the release names that
            // shard as `$o.tenant` and enters at the tenancy's node (the parent's for a sub-tenancy, from the shard's copy).
            var identity = Keys.ComputeIdentity(Signing.PublicKeyForPrivateKey(Key));
            var nodes = VarnirNetworks.Get().LedgerNodes;
            // Ids whose entry node is neither the first node nor each other's, so the check cannot pass by coincidence.
            string Pick(params string[] avoid) =>
                "123456789abcdef".Select(c => new string(c, 64)).First(id => !avoid.Contains(EntryNode.Order(nodes, id)[0]));
            var tenant = Pick(nodes[0]);
            var parent = Pick(nodes[0], EntryNode.Order(nodes, tenant)[0]);
            var shard = new string('7', 64);
            const string released = "{\"$umid\":\"umid-3\",\"$summary\":{\"commit\":1},\"$responses\":[{\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"released-early\",\"until\":\"2099-01-01T00:00:00.000Z\",\"failedAttempts\":0}}]}";
            var cases = new (string State, string? ShardDoc, string? Family)[]
            {
                ("held", "{\"kind\":\"varnir.tenant.shard\",\"tenantId\":\"" + tenant + "\"}", tenant),
                ("held", "{\"kind\":\"varnir.tenant.shard\",\"tenantId\":\"" + tenant + "\",\"copy\":{\"parentId\":\"" + parent + "\"}}", parent),
                ("paid", null, null),
            };
            foreach (var (state, shardDoc, family) in cases)
            {
                var doc = "{\"to\":\"" + Peer + "\",\"tenantFee\":{\"state\":\"" + state + "\",\"tenantId\":\"" + tenant + "\",\"shard\":\"" + shard +
                    "\",\"fee\":\"105\",\"asset\":\"sep:#native\"},\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\",\"failedAttempts\":0}}";
                string? ledgerUrl = null;
                string? ledgerBody = null;
                var http = new FakeHttp((request, body) =>
                {
                    if (IsLedger(body))
                    {
                        ledgerUrl = request.RequestUri!.ToString();
                        ledgerBody = body;
                        return Ok(released);
                    }
                    if (Path(request).Contains("/console/stream/HOLDL2")) return Ok(doc);
                    if (shardDoc != null && Path(request).Contains("/console/stream/" + shard)) return Ok(shardDoc);
                    return (HttpStatusCode.NotFound, "{\"error\":\"Stream not found\"}");
                });
                using var client = http.Client(identity, Key);
                await client.SpeedUpTransferAsync("HOLDL2", "ABCDEFGHJKMNPQRS");
                var o = JsonDocument.Parse(ledgerBody!).RootElement.GetProperty("$tx").GetProperty("$o");
                if (family is null)
                {
                    Assert.False(o.TryGetProperty("tenant", out _), "a settled fee names no shard");
                }
                else
                {
                    Assert.Equal(shard, o.GetProperty("tenant").GetProperty("$stream").GetString());
                    Assert.StartsWith(EntryNode.Order(nodes, family)[0].TrimEnd('/'), ledgerUrl);
                }
            }
        }

        [Fact]
        public async Task Cancelling_a_held_invoice_payment_names_the_invoice_wallet()
        {
            // A held payinvoice records `invoice: {id, wallet, key, tenantId}` on its l2.hold stream; the contract
            // refuses the cancel unless it names that wallet as `$o.wallet`. A plain ledger hold sends `$o.hold` alone.
            var wallet = new string('9', 64);
            async Task<string> Outputs(string doc)
            {
                string? sent = null;
                var http = new FakeHttp((request, body) =>
                {
                    if (IsLedger(body))
                    {
                        sent = body;
                        return Ok("{\"$umid\":\"umid-2\",\"$summary\":{\"commit\":1}}");
                    }
                    return Path(request).Contains("/console/stream/HOLDL2") ? Ok(doc) : Ok("{}");
                });
                using var client = http.Client(Me, Key);
                await client.CancelHeldTransferAsync("HOLDL2");
                using var parsed = JsonDocument.Parse(sent!);
                return parsed.RootElement.GetProperty("$tx").GetProperty("$o").GetRawText();
            }
            const string hold = "\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"held\",\"until\":\"2099-01-01T00:00:00.000Z\"}";
            var invoiceDoc = "{\"to\":\"" + Peer + "\",\"invoice\":{\"id\":\"" + new string('b', 64) + "\",\"wallet\":\"" + wallet +
                "\",\"key\":\"niles:#native:5\",\"tenantId\":null}," + hold + "}";
            Assert.Equal("{\"hold\":{\"$stream\":\"HOLDL2\"},\"wallet\":{\"$stream\":\"" + wallet + "\"}}", await Outputs(invoiceDoc));
            Assert.Equal("{\"hold\":{\"$stream\":\"HOLDL2\"}}", await Outputs("{\"to\":\"" + Peer + "\"," + hold + "}"));
        }

        // ---- the known-holds memory stays bounded ----

        private static TransferHold HoldOf(string id) =>
            new TransferHold(id, "2099-01-01T00:00:00.000Z", "held", null, "l1", 5);

        private static string Hex(int n) => n.ToString("x").PadLeft(64, '0');

        [Theory]
        [InlineData("released")]
        [InlineData("released-early")]
        public async Task A_cancelled_hold_is_kept_so_a_repeat_wait_rejects_and_a_released_one_is_dropped(string releasedState)
        {
            var state = "cancelled";
            var receipts = 0;
            var http = new FakeHttp((request, body) =>
            {
                var path = Path(request);
                if (path.Contains("/console/stream/HOLDL2"))
                {
                    return Ok("{\"to\":\"" + Peer + "\",\"hold\":{\"id\":\"HOLDL2\",\"kind\":\"l2\",\"state\":\"" + state + "\",\"until\":\"2099-01-01T00:00:00.000Z\"}}");
                }
                if (path.Contains("/receipt/")) { receipts++; return Ok("{\"success\":true,\"umid\":\"umid-1\"}"); }
                return Ok("{}");
            });
            using var client = http.Client(Me, Key);
            client.RememberHold("umid-1", HoldOf("HOLDL2"));

            for (var i = 0; i < 2; i++)
            {
                var error = await Assert.ThrowsAsync<VarnirException>(
                    () => client.WaitForTransferAsync("umid-1", timeoutMs: 100, intervalMs: 0));
                Assert.Equal(VarnirErrorCode.ContractRejected, error.Code);
            }
            Assert.Equal(0, receipts);
            Assert.True(client._knownHolds.ContainsKey("umid-1"));

            state = releasedState;
            var receipt = await client.WaitForTransferAsync("umid-1", timeoutMs: 1000, intervalMs: 0);
            Assert.True(receipt.GetProperty("success").GetBoolean());
            Assert.Empty(client._knownHolds);
            Assert.Empty(client._knownHoldUmids);
        }

        [Fact]
        public void Known_holds_older_than_a_hold_lasts_are_evicted_on_the_next_insert()
        {
            using var client = new FakeHttp(_ => Ok("{}")).Client(Me, Key);
            const long t0 = 1_000_000_000_000;
            client.RememberHold(Hex(1), HoldOf(Hex(101)), t0);
            client.RememberHold(Hex(2), HoldOf(Hex(102)), t0 + 60_000);
            client.RememberHold(Hex(3), HoldOf(Hex(103)), t0 + WithdrawalHold.HoldMs); // exactly 24 h after the first
            Assert.False(client._knownHolds.ContainsKey(Hex(1)));
            Assert.False(client._knownHoldUmids.ContainsKey(Hex(101)));
            Assert.Equal(new[] { Hex(2), Hex(3) }, client._knownHolds.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal(new[] { Hex(102), Hex(103) }, client._knownHoldUmids.Keys.OrderBy(k => k, StringComparer.Ordinal));
        }

        [Fact]
        public void Known_holds_are_capped_at_1000_oldest_first_and_re_remembering_moves_to_newest()
        {
            using var client = new FakeHttp(_ => Ok("{}")).Client(Me, Key);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var i = 0; i < 1005; i++) client.RememberHold(Hex(i), HoldOf(Hex(10_000 + i)), now + i);
            Assert.Equal(1000, client._knownHolds.Count);
            Assert.Equal(1000, client._knownHoldUmids.Count);
            for (var i = 0; i < 5; i++) Assert.False(client._knownHolds.ContainsKey(Hex(i)));
            Assert.True(client._knownHolds.ContainsKey(Hex(5)));
            Assert.True(client._knownHolds.ContainsKey(Hex(1004)));

            client.RememberHold(Hex(5), HoldOf(Hex(10_005)), now + 2000);
            client.RememberHold(Hex(2000), HoldOf(Hex(12_000)), now + 2001);
            Assert.True(client._knownHolds.ContainsKey(Hex(5)));
            Assert.False(client._knownHolds.ContainsKey(Hex(6)));
            Assert.Equal(1000, client._knownHolds.Count);
            Assert.Equal(1000, client._knownHoldUmids.Count);
        }

        [Fact]
        public void Forgetting_a_hold_is_a_direct_lookup_that_removes_exactly_that_hold()
        {
            using var client = new FakeHttp(_ => Ok("{}")).Client(Me, Key);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var i = 0; i < 1000; i++) client.RememberHold(Hex(i), HoldOf(Hex(10_000 + i)), now);

            client.ForgetHold(Hex(10_500));
            Assert.False(client._knownHolds.ContainsKey(Hex(500)));
            Assert.False(client._knownHoldUmids.ContainsKey(Hex(10_500)));
            Assert.Equal(999, client._knownHolds.Count);
            Assert.Equal(999, client._knownHoldUmids.Count);

            client.ForgetHold(new string('0', 63) + "z");
            Assert.Equal(999, client._knownHolds.Count);

            // No scan: with its reverse key gone, a hold id is not found by searching the values.
            lock (client._knownHoldsLock) client._knownHoldUmids.Remove(Hex(10_007));
            client.ForgetHold(Hex(10_007));
            Assert.True(client._knownHolds.ContainsKey(Hex(7)));
        }

        [Fact]
        public async Task Learning_known_addresses_refuses_bad_ids_and_an_empty_call()
        {
            using var client = new FakeHttp(_ => Ok("{}")).Client(Me, Key);
            var bad = await Assert.ThrowsAsync<VarnirException>(() => client.LearnKnownAddressesAsync(new[] { "nothex" }));
            Assert.Equal(VarnirErrorCode.Validation, bad.Code);
            var empty = await Assert.ThrowsAsync<VarnirException>(() => client.LearnKnownAddressesAsync(Array.Empty<string>()));
            Assert.Equal(VarnirErrorCode.Validation, empty.Code);
        }

        [Fact]
        public async Task Turning_protection_off_falls_back_to_a_24_hour_estimate_when_nothing_reports_a_time()
        {
            // The owner key hashes to its identity, so no authority read is needed.
            var pair = Signing.PublicKeyForPrivateKey(Key);
            var identity = Keys.ComputeIdentity(pair);
            var http = new FakeHttp((request, body) => IsLedger(body) ? Ok(Committed) : (HttpStatusCode.OK, "{}"));
            using var client = http.Client(identity, Key);

            var before = DateTimeOffset.UtcNow;
            var change = await client.SetWithdrawalHoldAsync(false);
            var effective = DateTimeOffset.Parse(change.EffectiveAt, System.Globalization.CultureInfo.InvariantCulture);

            Assert.InRange((effective - before).TotalHours, 23.99, 24.1);
            // No authority read: the key proved itself by hashing to the identity.
            Assert.DoesNotContain(http.Requests, u => u.Contains("%3Astream"));
        }

        // ---- the reserved guard -----------------------------------------------------------

        private static string OwnBook(string give) =>
            "[{\"orderHash\":\"H1\",\"order\":{\"maker\":\"" + Me + "\",\"give\":{\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"" + give + "\"}}}]";

        [Fact]
        public async Task A_send_that_would_strand_an_own_open_order_is_refused()
        {
            var http = new FakeHttp((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) return Ok(Committed);
                if (path.Contains("/book/orders")) return Ok(OwnBook("1000000"));
                if (path.Contains("/wallets/by-address/")) return (HttpStatusCode.NotFound, "{\"error\":\"not found\"}");
                if (path.Contains("/console/stream/" + Me)) return Ok("{\"layer2\":{\"TRX-NILE\":{\"#native\":{\"balance\":\"1500000\"}}}}");
                return Ok("{}");
            });
            using var client = http.Client(Me, Key);

            var error = await Assert.ThrowsAsync<VarnirException>(() => client.SendAsync("niles", "1.5", Addr));
            Assert.Equal(VarnirErrorCode.InsufficientBalance, error.Code);
            Assert.Contains("available balance of 500000", error.Message);
            Assert.DoesNotContain(http.Bodies, IsLedger);
        }

        [Fact]
        public async Task The_guard_proceeds_when_the_book_cannot_be_read_unless_strict()
        {
            Func<HttpRequestMessage, string?, (HttpStatusCode, string)> wire = (request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) return Ok(Committed);
                if (path.Contains("/book/orders") || path == "/orders") throw new HttpRequestException("down");
                return Ok("{}");
            };

            using var lax = new VarnirClient(Me, privateKey: Key, http: new HttpClient(new FakeHttp(wire)));
            Assert.Equal("umid-1", (await lax.TransferOnLedgerAsync("niles", "1", Peer)).Umid);

            var strictHttp = new FakeHttp(wire);
            using var strict = new VarnirClient(Me, privateKey: Key, http: new HttpClient(strictHttp), strictReservedGuard: true);
            var error = await Assert.ThrowsAsync<VarnirException>(() => strict.TransferOnLedgerAsync("niles", "1", Peer));
            Assert.Equal(VarnirErrorCode.NodeUnreachable, error.Code);
            Assert.Contains("strictReservedGuard", error.Message);
            Assert.DoesNotContain(strictHttp.Bodies, IsLedger);
        }

        // ---- order proposals --------------------------------------------------------------

        private static string KeyHash()
        {
            var wire = Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(Key));
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(wire)).Select(b => b.ToString("x2")));
        }

        private static string ProposalDoc(string extra = "", string? proposedBy = null, string expiresAt = "2099-01-01T00:00:00.000Z") =>
            "{\"kind\":\"swap-order\",\"identity\":\"" + Me + "\",\"order\":{\"maker\":\"" + Me + "\"," +
            "\"give\":{\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"1500000\"}," +
            "\"want\":{\"network\":\"TRX-NILE\",\"token\":\"#native\",\"amount\":\"1500000\"},\"expire\":4000000000000,\"salt\":\"aa\"}," +
            "\"sig\":\"S\",\"orderHash\":\"OH\",\"proposedBy\":\"" + (proposedBy ?? new string('f', 64)) + "\",\"expiresAt\":\"" + expiresAt + "\"" + extra + "}";

        private VarnirClient ProposalClient(string doc, int stake, string label, out FakeHttp http)
        {
            var meta = "{\"authorities\":[{\"public\":\"" + Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(Key)) +
                       "\",\"type\":\"secp256k1\",\"stake\":" + stake + ",\"label\":\"" + label + "\"}]}";
            http = new FakeHttp((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) return Ok(Committed);
                if (path.EndsWith("/console/stream/PROP")) return Ok(doc);
                if (path.Contains("%3Astream")) return Ok(meta);
                return Ok("{\"restrictions\":{}}");
            });
            return http.Client(Me, Key);
        }

        [Fact]
        public async Task Approving_ones_own_proposal_is_refused()
        {
            using var client = ProposalClient(ProposalDoc(proposedBy: KeyHash()), 80, "treasury", out var http);
            var error = await Assert.ThrowsAsync<VarnirException>(() => client.ApproveOrderAsync("PROP"));
            Assert.Equal(VarnirErrorCode.TreasuryGated, error.Code);
            Assert.DoesNotContain(http.Bodies, IsLedger);
        }

        [Fact]
        public async Task Approving_an_approved_voided_or_expired_proposal_is_refused_with_the_right_code()
        {
            using (var approved = ProposalClient(ProposalDoc(",\"approved\":\"U\",\"approvedBy\":\"K\""), 80, "treasury", out _))
            {
                Assert.Equal(VarnirErrorCode.AlreadySettled, (await Assert.ThrowsAsync<VarnirException>(() => approved.ApproveOrderAsync("PROP"))).Code);
            }
            using (var voided = ProposalClient(ProposalDoc(",\"voided\":\"U\",\"voidedBy\":\"K\""), 80, "treasury", out _))
            {
                Assert.Equal(VarnirErrorCode.AlreadySettled, (await Assert.ThrowsAsync<VarnirException>(() => voided.ApproveOrderAsync("PROP"))).Code);
            }
            using (var expired = ProposalClient(ProposalDoc(expiresAt: "2020-01-01T00:00:00.000Z"), 80, "treasury", out _))
            {
                Assert.Equal(VarnirErrorCode.Expired, (await Assert.ThrowsAsync<VarnirException>(() => expired.ApproveOrderAsync("PROP"))).Code);
            }
            using (var missing = new FakeHttp(_ => Ok("{\"error\":\"Stream not found\"}")).Client(Me, Key))
            {
                Assert.Equal(VarnirErrorCode.NotFound, (await Assert.ThrowsAsync<VarnirException>(() => missing.ApproveOrderAsync("PROP"))).Code);
            }
        }

        [Fact]
        public async Task A_key_below_stake_80_can_neither_approve_nor_void_someone_elses_proposal()
        {
            using var client = ProposalClient(ProposalDoc(), 1, "proposer", out _);
            Assert.Equal(VarnirErrorCode.NotOwner, (await Assert.ThrowsAsync<VarnirException>(() => client.ApproveOrderAsync("PROP"))).Code);
            Assert.Equal(VarnirErrorCode.NotOwner, (await Assert.ThrowsAsync<VarnirException>(() => client.VoidOrderProposalAsync("PROP"))).Code);
        }

        [Fact]
        public async Task The_proposing_key_may_void_its_own_proposal()
        {
            using var client = ProposalClient(ProposalDoc(proposedBy: KeyHash()), 1, "proposer", out var http);
            Assert.Equal("umid-1", await client.VoidOrderProposalAsync("PROP"));
            Assert.Contains(http.Bodies, b => b.Contains("\"voidOrder\""));
        }

        [Fact]
        public async Task PlaceOrder_raises_the_order_for_approval_when_the_gateways_demand_it()
        {
            var meta = StakeMeta(100);
            var http = new FakeHttp((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body))
                {
                    return Ok("{\"$umid\":\"umid-p\",\"$summary\":{\"commit\":1},\"$responses\":[{\"proposal\":\"PROP9\",\"expiresAt\":\"2099-01-01T00:00:00.000Z\"}]}");
                }
                if (path == "/order") return Ok("{\"status\":\"fail\",\"code\":\"APPROVAL_REQUIRED\",\"error\":\"needs approval\"}");
                if (path.Contains("%3Astream")) return Ok(meta);
                if (path.Contains("/book/orders")) return Ok("[]");
                return Ok("{}");
            });
            using var client = http.Client(Me, Key);

            var placed = await client.PlaceOrderAsync(
                new OrderLeg { Chain = "niles", Amount = "1" }, new OrderLeg { Chain = "niles", Amount = "1" }, 4000000000000);

            Assert.True(placed.AwaitingApproval);
            Assert.Equal("PROP9", placed.Proposal);
            Assert.Equal("umid-p", placed.Umid);
        }

        [Fact]
        public async Task A_plan_limit_from_the_gateways_outranks_nobody_answered()
        {
            var http = new FakeHttp((request, body) =>
                Path(request) == "/order"
                    ? Ok("{\"status\":\"fail\",\"code\":\"plan_limit\",\"limit\":\"openOrders\",\"planId\":\"free\",\"count\":5,\"cap\":5}")
                    : Ok("[]"));
            using var client = http.Client(Me, Key);
            var order = await client.CreateOrderAsync(
                new OrderLeg { Chain = "niles", Amount = "1" }, new OrderLeg { Chain = "niles", Amount = "1" }, 4000000000000);

            var error = await Assert.ThrowsAsync<VarnirException>(() => client.PostOrderAsync(order));
            Assert.Equal(VarnirErrorCode.PlanLimit, error.Code);
            Assert.Equal("openOrders", error.PlanLimit!.Limit);
        }

        private static string StakeMeta(int stake) =>
            "{\"authorities\":[{\"public\":\"" + Keys.OnWirePublicKey(Signing.PublicKeyForPrivateKey(Key)) +
            "\",\"type\":\"secp256k1\",\"stake\":" + stake + ",\"label\":\"owner\"}]}";

        // ---- IDENTITY_RECOVERED, the warning hook -----------------------------------------

        [Fact]
        public void A_tombstoned_identity_rejection_is_IDENTITY_RECOVERED_with_the_successor()
        {
            var successor = new string('a', 64);
            var message = "Varnir.Recovery: Identity recovered - new identity is " + successor;
            Assert.Equal(VarnirErrorCode.IdentityRecovered, Errors.ClassifyRejectionMessage(message));
            var error = new VarnirException(VarnirErrorCode.IdentityRecovered, message);
            Assert.Equal(successor, error.NewIdentity);
            Assert.Equal("IDENTITY_RECOVERED", ErrorCodes.ToWire(error.Code));
            Assert.Equal(VarnirErrorCode.IdentityRecovered, ErrorCodes.FromWire("IDENTITY_RECOVERED"));
            // Without the 64-hex id it is not this code.
            Assert.NotEqual(VarnirErrorCode.IdentityRecovered, Errors.ClassifyRejectionMessage("Identity recovered"));
        }

        [Fact]
        public async Task The_warning_hook_hears_about_an_unreadable_order_book()
        {
            var warnings = new List<string>();
            var http = new FakeHttp((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) return Ok(Committed);
                if (path.Contains("/book/orders") || path == "/orders") throw new HttpRequestException("down");
                return Ok("{\"layer2\":{}}");
            });
            using var client = new VarnirClient(Me, privateKey: Key, http: new HttpClient(http), onWarning: warnings.Add);

            await client.TransferOnLedgerAsync("niles", "1", Peer);
            await client.GetBalancesAsync();

            Assert.Contains(warnings, w => w.Contains("transferOnLedger") && w.Contains("proceeding without it"));
            Assert.Contains(warnings, w => w.Contains("getBalances"));
        }

        // ---- the watcher ------------------------------------------------------------------

        [Fact]
        public async Task The_watcher_polls_at_once_reports_each_id_once_and_sends_errors_to_onError()
        {
            var polls = 0;
            var http = new FakeHttp(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/P1", StringComparison.Ordinal))
                {
                    return Ok("{\"requiresTreasury\":true,\"umid\":\"U1\",\"request\":{},\"expiresAt\":\"2099-01-01T00:00:00.000Z\"}");
                }
                polls++;
                // The second poll's identity read fails on every gateway (a read walks all four).
                if (polls >= 2 && polls <= 5) throw new HttpRequestException("flaky");
                return Ok("{\"pendingTreasury\":{\"P1\":{\"umid\":\"U1\"}}}");
            });
            using var client = http.Client(Me, Key);
            var seen = new List<string>();
            var errors = new List<Exception>();
            using var cts = new CancellationTokenSource();

            var watch = client.WatchPendingApprovalsAsync(a => seen.Add(a.Id), 10, cts.Token, errors.Add);
            await Task.Delay(300);
            cts.Cancel();
            await watch;

            Assert.Equal(new[] { "P1" }, seen);
            Assert.NotEmpty(errors);
            Assert.True(polls > 2, "the watcher keeps polling after an error");
        }

        // ---- wallet check -----------------------------------------------------------------

        private const string Ref = "c1.bs00.1fy5dzpc0.AAAAAAAAAAAAAAAAAAAAAA.BBBBBBBBBBBBBBBBBBBBBB";

        private static string QuoteJson(bool free = false, int price = 20) =>
            "{\"depth\":\"basic\",\"size\":\"small\",\"multisig\":false,\"premium\":false,\"service\":\"check\"," +
            "\"priceKeys\":[\"check.basic\"],\"breakdown\":[{\"key\":\"check.basic\",\"credits\":" + price + "}],\"price\":" + price + ",\"cap\":1000," +
            "\"ref\":\"" + Ref + "\",\"notAfter\":4070908800000,\"holdMs\":900000,\"freeEligible\":" + (free ? "true" : "false") +
            ",\"freeReason\":null,\"freeNextAt\":null,\"disclaimer\":\"d\"}";

        private static string ResultJson(int price = 20) =>
            "{\"id\":\"0123456789abcdef0123456789abcdef\",\"report\":{\"v\":1,\"chain\":\"tron\",\"address\":\"" + Addr + "\",\"depth\":\"basic\"," +
            "\"generatedAt\":1577836800000,\"engineVersion\":1,\"score\":{\"value\":72,\"band\":{\"id\":\"low\",\"min\":0,\"label\":\"Low\"}," +
            "\"signals\":[],\"top3\":[],\"confidence\":\"high\",\"notEnoughHistory\":false,\"scoringVersion\":1},\"adjustment\":null," +
            "\"writer\":{\"walletType\":{\"kind\":\"x\",\"confidence\":\"high\",\"why\":\"y\"},\"headline\":\"h\",\"facts\":[],\"patterns\":[],\"changes\":[],\"caveats\":[]}," +
            "\"verification\":{\"spotChecks\":1,\"passed\":1,\"verified\":true},\"disclaimer\":\"d\"},\"score\":72,\"band\":\"low\",\"cached\":false," +
            "\"older\":false,\"checkedAt\":1577836800000,\"depth\":\"basic\",\"requestedDepth\":\"basic\",\"price\":" + price + ",\"charged\":true," +
            "\"free\":false,\"chargePending\":false,\"verified\":true,\"share\":null,\"disclaimer\":\"d\"}";

        private sealed class Reader
        {
            internal int Calls;
            internal readonly List<string> Urls = new List<string>();
            internal int FirstStatus = 200;

            internal Task<WalletCheckFetchResponse> Fetch(string url, CancellationToken ct)
            {
                Calls++;
                Urls.Add(url);
                if (Calls == 1 && FirstStatus != 200) return Task.FromResult(new WalletCheckFetchResponse(FirstStatus, null));
                using var document = JsonDocument.Parse(
                    url.EndsWith("/v1/accounts/" + Addr, StringComparison.Ordinal)
                        ? "{\"data\":[{\"create_time\":1600000000000,\"balance\":1000000}]}"
                        : "{\"data\":[]}");
                return Task.FromResult(new WalletCheckFetchResponse(200, document.RootElement.Clone()));
            }
        }

        private static WalletCheckFetchOptions FastClock()
        {
            long clock = 1_700_000_000_000;
            return new WalletCheckFetchOptions
            {
                Now = () => clock,
                Sleep = (ms, _) => { clock += ms; return Task.CompletedTask; },
            };
        }

        private static VarnirClient CheckClient(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> wire, out FakeHttp http)
        {
            http = new FakeHttp(wire);
            var client = http.Client(Me, Key);
            client.WalletCheckRetryDelay = TimeSpan.Zero;
            return client;
        }

        [Fact]
        public async Task A_wallet_check_quotes_reads_holds_and_runs()
        {
            var order = new List<string>();
            using var client = CheckClient((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) { order.Add("hold"); return Ok(Committed); }
                if (path.StartsWith("/api/check/quote")) { order.Add("quote"); return Ok(QuoteJson()); }
                if (path == "/api/check") { order.Add("run"); return Ok(ResultJson()); }
                return Ok("{}");
            }, out var http);
            var reader = new Reader();
            var progress = new List<string>();

            var result = await client.CheckWalletAsync(new CheckWalletOptions
            {
                Address = Addr, Fetch = reader.Fetch, FetchOptions = FastClock(), OnProgress = p => progress.Add(p.Stage),
            });

            Assert.Equal(new[] { "quote", "hold", "run" }, order);
            Assert.Equal(72, result.Score);
            Assert.Equal(Ref, result.Ref);
            Assert.Contains("read", progress);
            Assert.True(reader.Calls >= 3);

            var hold = http.Bodies.Single(IsLedger);
            Assert.Contains("\"holdService\"", hold);
            Assert.Contains("\"service\":\"check\"", hold);
            Assert.Contains("\"credits\":20", hold);
            Assert.Contains("\"ref\":\"" + Ref + "\"", hold);
            Assert.Contains("\"notAfter\":4070908800000", hold);
            Assert.Contains("\"config\":\"" + VarnirNetworks.Get().Contract("plansConfig") + "\"", hold);

            var run = JsonDocument.Parse(http.Bodies.Last(b => b.Contains("\"upload\"")));
            Assert.Equal(Me, run.RootElement.GetProperty("owner").GetString());
            Assert.Equal(Ref, run.RootElement.GetProperty("ref").GetString());
            Assert.Equal(Addr, run.RootElement.GetProperty("upload").GetProperty("address").GetString());
        }

        [Fact]
        public async Task A_free_check_places_no_hold()
        {
            using var client = CheckClient((request, body) =>
                IsLedger(body) ? Ok(Committed)
                : Path(request).StartsWith("/api/check/quote") ? Ok(QuoteJson(free: true))
                : Path(request) == "/api/check" ? Ok(ResultJson(0).Replace("\"charged\":true", "\"charged\":false").Replace("\"free\":false", "\"free\":true"))
                : Ok("{}"), out var http);

            var result = await client.CheckWalletAsync(new CheckWalletOptions { Address = Addr, Fetch = new Reader().Fetch, FetchOptions = FastClock() });
            Assert.True(result.Free);
            Assert.DoesNotContain(http.Bodies, IsLedger);
        }

        [Fact]
        public async Task A_quote_above_maxPrice_is_refused_before_the_chain_is_read()
        {
            using var client = CheckClient((request, body) =>
                Path(request).StartsWith("/api/check/quote") ? Ok(QuoteJson()) : Ok("{}"), out var http);
            var reader = new Reader();

            var error = await Assert.ThrowsAsync<PriceTooHighException>(() => client.CheckWalletAsync(
                new CheckWalletOptions { Address = Addr, MaxPrice = 10, Fetch = reader.Fetch, FetchOptions = FastClock() }));

            Assert.Equal(VarnirErrorCode.PriceTooHigh, error.Code);
            Assert.Equal(20, error.Price);
            Assert.Equal(0, reader.Calls);
            Assert.DoesNotContain(http.Bodies, IsLedger);
        }

        [Fact]
        public async Task A_retry_with_a_ref_posts_first_and_holds_only_when_the_backend_says_it_is_missing()
        {
            var runs = 0;
            var order = new List<string>();
            using var client = CheckClient((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) { order.Add("hold"); return Ok(Committed); }
                if (path.StartsWith("/api/check/quote")) { order.Add("quote"); return Ok(QuoteJson()); }
                if (path == "/api/check")
                {
                    order.Add("run");
                    return ++runs == 1 ? (HttpStatusCode.Conflict, "{\"error\":\"hold_missing\"}") : Ok(ResultJson());
                }
                return Ok("{}");
            }, out _);

            var result = await client.CheckWalletAsync(new CheckWalletOptions
            {
                Address = Addr, Ref = Ref, Fetch = new Reader().Fetch, FetchOptions = FastClock(),
            });

            Assert.Equal(72, result.Score);
            Assert.Equal(new[] { "quote", "run", "hold", "run" }, order);
        }

        [Fact]
        public async Task A_hold_that_stays_missing_ends_in_HOLD_REJECTED_carrying_the_ref()
        {
            using var client = CheckClient((request, body) =>
                IsLedger(body) ? Ok(Committed)
                : Path(request).StartsWith("/api/check/quote") ? Ok(QuoteJson())
                : Path(request) == "/api/check" ? (HttpStatusCode.Conflict, "{\"error\":\"hold_missing\"}")
                : Ok("{}"), out _);

            var error = await Assert.ThrowsAsync<WalletCheckException>(() => client.CheckWalletAsync(
                new CheckWalletOptions { Address = Addr, Fetch = new Reader().Fetch, FetchOptions = FastClock() }));
            Assert.Equal(VarnirErrorCode.HoldRejected, error.Code);
            Assert.Equal(Ref, error.Ref);
            Assert.Equal(WalletCheckRetry.SameRef, error.Retry);
            Assert.True(error.IsRetryable);
        }

        [Fact]
        public async Task A_202_is_a_charge_pending_error_carrying_the_stored_result()
        {
            using var client = CheckClient((request, body) =>
                IsLedger(body) ? Ok(Committed)
                : Path(request).StartsWith("/api/check/quote") ? Ok(QuoteJson())
                : Path(request) == "/api/check" ? (HttpStatusCode.Accepted, ResultJson().Replace("\"chargePending\":false", "\"chargePending\":true"))
                : Ok("{}"), out _);

            var error = await Assert.ThrowsAsync<ChargePendingException>(() => client.CheckWalletAsync(
                new CheckWalletOptions { Address = Addr, Fetch = new Reader().Fetch, FetchOptions = FastClock() }));
            Assert.Equal("0123456789abcdef0123456789abcdef", error.Id);
            Assert.Equal(72, error.Result.Score);
            Assert.Equal(Ref, error.Ref);
        }

        [Fact]
        public async Task A_hold_refusal_maps_to_a_typed_error()
        {
            using var client = CheckClient((request, body) =>
                Path(request).StartsWith("/api/check/quote") ? Ok(QuoteJson())
                : IsLedger(body) ? (HttpStatusCode.OK, "{\"$summary\":{\"vote\":0,\"commit\":0,\"errors\":[\"Varnir.Plans: not enough credits\"]}}")
                : Ok("{}"), out _);

            var error = await Assert.ThrowsAsync<WalletCheckException>(() => client.CheckWalletAsync(
                new CheckWalletOptions { Address = Addr, Fetch = new Reader().Fetch, FetchOptions = FastClock() }));
            Assert.Equal(VarnirErrorCode.InsufficientCredits, error.Code);
            Assert.Equal(Ref, error.Ref);
            Assert.Equal("ledger", error.ServerCode);
        }

        [Fact]
        public async Task TronGrid_rate_limiting_moves_the_read_to_the_signed_proxy()
        {
            var proxied = new List<string>();
            using var client = CheckClient((request, body) =>
            {
                var path = Path(request);
                if (IsLedger(body)) return Ok(Committed);
                if (path.StartsWith("/api/check/quote")) return Ok(QuoteJson());
                if (path.StartsWith("/api/check/chain/"))
                {
                    proxied.Add(path);
                    Assert.True(request.Headers.Contains("X-Varnir-Signature"));
                    return Ok(path.Contains("/v1/accounts/" + Addr + "?") || path.EndsWith("/v1/accounts/" + Addr)
                        ? "{\"data\":[{\"create_time\":1600000000000,\"balance\":1}]}"
                        : "{\"data\":[]}");
                }
                if (path == "/api/check") return Ok(ResultJson());
                return Ok("{}");
            }, out _);
            var reader = new Reader { FirstStatus = 429 };

            var result = await client.CheckWalletAsync(new CheckWalletOptions { Address = Addr, Fetch = reader.Fetch, FetchOptions = FastClock() });

            Assert.Equal(72, result.Score);
            Assert.Equal(1, reader.Calls); // after the first 429, every read goes through the proxy
            Assert.NotEmpty(proxied);
            Assert.All(proxied, p => Assert.Contains("identity=" + Me, p));
        }

        [Fact]
        public async Task Bad_input_is_refused_before_anything_is_sent_and_a_cancelled_check_says_so()
        {
            using var client = CheckClient((request, body) => Ok("{}"), out var http);

            var badAddress = await Assert.ThrowsAsync<VarnirException>(() => client.CheckWalletAsync(new CheckWalletOptions { Address = "nope" }));
            Assert.Equal(VarnirErrorCode.Validation, badAddress.Code);
            var badRef = await Assert.ThrowsAsync<VarnirException>(() => client.CheckWalletAsync(new CheckWalletOptions { Address = Addr, Ref = "x" }));
            Assert.Equal(VarnirErrorCode.Validation, badRef.Code);
            var premium = await Assert.ThrowsAsync<VarnirException>(() => client.CheckWalletAsync(new CheckWalletOptions { Address = Addr, Premium = true }));
            Assert.Equal(VarnirErrorCode.Validation, premium.Code);
            Assert.Empty(http.Requests);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<WalletCheckCancelledException>(() => client.CheckWalletAsync(new CheckWalletOptions { Address = Addr }, cts.Token));
        }

        [Fact]
        public async Task A_network_without_Plans_ids_is_CHECK_NOT_ENABLED()
        {
            var testnet = VarnirNetworks.Get();
            var without = new NetworkConfig(
                testnet.Name, testnet.Label, testnet.LedgerNodes, testnet.Gateways, testnet.ApiBaseUrl, testnet.Namespace,
                testnet.Contracts.Where(c => c.Key != "plans").ToDictionary(c => c.Key, c => c.Value),
                testnet.TokenRegistryStream, testnet.Chains);
            using var client = new VarnirClient(Me, config: without, privateKey: Key, http: new HttpClient(new FakeHttp(_ => Ok("{}"))));
            var error = await Assert.ThrowsAsync<WalletCheckException>(() => client.CheckWalletAsync(new CheckWalletOptions { Address = Addr }));
            Assert.Equal(VarnirErrorCode.CheckNotEnabled, error.Code);
        }
    }
}
