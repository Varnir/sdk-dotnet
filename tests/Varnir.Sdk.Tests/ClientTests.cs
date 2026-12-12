using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// The client's reads and its one genuinely dangerous write outcome.
    /// </summary>
    public class ClientTests
    {
        private const string IdentityStream = @"{
            ""layer2"": {
                ""TRX-NILE"": { ""#native"": { ""balance"": ""1500000"" },
                                ""TR7NHq"":  { ""balance"": ""2500000"" },
                                ""UNKNOWN"": { ""balance"": ""42"" } },
                ""tBNB"":     { ""#native"": { ""balance"": ""500000000000000000"" } }
            },
            ""authorities"": [
                { ""public"": ""0xAABB"", ""type"": ""secp256k1"", ""stake"": 100, ""hash"": ""h1"" },
                { ""public"": ""0xCCDD"", ""type"": ""secp256k1"", ""stake"": 0, ""hash"": ""h2"",
                  ""label"": ""agent"", ""expire"": ""2020-01-01T00:00:00Z"" }
            ],
            ""restrictions"": {
                ""h2"": { ""scopes"": [""send"", ""read""], ""policy"": { ""perTx"": ""10"" } }
            }
        }";

        private const string TokenRegistry = @"{
            ""tokens"": {
                ""TRX-NILE"": { ""TR7NHq"": { ""symbol"": ""USDT"", ""decimals"": 6 } }
            }
        }";

        private static FakeHttp Reads() => FakeHttp.ByPath(
            ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", TokenRegistry),
            ("/console/stream/", IdentityStream));

        [Fact]
        public async Task Balances_are_decorated_from_the_registry_and_the_chain_table()
        {
            using var client = Reads().Client();
            var balances = await client.GetBalancesAsync();

            var native = balances.Single(b => b.Network == "TRX-NILE" && b.IsNative);
            Assert.Equal("1500000", native.Raw);
            Assert.Equal("TRX", native.Symbol);
            Assert.Equal(6, native.Decimals);
            Assert.Equal("1.5", native.Amount);

            var token = balances.Single(b => b.Token == "TR7NHq");
            Assert.Equal("USDT", token.Symbol);
            Assert.Equal("2.5", token.Amount);
        }

        [Fact]
        public async Task An_unknown_token_keeps_an_exact_raw_and_refuses_to_guess_a_scale()
        {
            // Rendering at a guessed scale is wrong by orders of magnitude, and
            // a balance is exactly the place that must not happen.
            using var client = Reads().Client();
            var unknown = (await client.GetBalancesAsync()).Single(b => b.Token == "UNKNOWN");

            Assert.Equal("42", unknown.Raw);
            Assert.Null(unknown.Decimals);
            Assert.Null(unknown.Amount);
            // The symbol falls back to the token key, as the reference's does.
            Assert.Equal("UNKNOWN", unknown.Symbol);
        }

        [Fact]
        public async Task A_failed_registry_read_degrades_metadata_rather_than_the_balances()
        {
            // The amounts are still exact without the registry, and a caller
            // would rather see a raw balance than an exception.
            var http = FakeHttp.ByPath(
                ("cfc6d4133fbe5ea99762c7b8dd9925074b158bf3ad24dc88cd2c5113f2dc02c0", "<html>down</html>"),
                ("/console/stream/", IdentityStream));

            using var client = http.Client();
            var balances = await client.GetBalancesAsync();

            Assert.NotEmpty(balances);
            var token = balances.Single(b => b.Token == "TR7NHq");
            Assert.Equal("2500000", token.Raw);
            Assert.Equal("TR7NHq", token.Symbol);
            Assert.Null(token.Amount);

            // The native side still resolves: its decimals come from the chain
            // table, not the registry.
            Assert.Equal("1.5", balances.Single(b => b.Network == "TRX-NILE" && b.IsNative).Amount);
        }

        [Fact]
        public async Task Ledger_keys_carry_scopes_policy_and_expiry()
        {
            using var client = Reads().Client();
            var keys = await client.ListLedgerKeysAsync();

            var owner = keys.Single(k => k.PublicKey == "0xAABB");
            Assert.True(owner.IsOwner);
            Assert.Null(owner.Expire);
            // Fails OPEN: no expire means never expires.
            Assert.False(owner.IsExpired);

            var agent = keys.Single(k => k.PublicKey == "0xCCDD");
            Assert.False(agent.IsOwner);
            Assert.Equal("agent", agent.Label);
            Assert.Equal(new[] { "send", "read" }, agent.Scopes);
            Assert.NotNull(agent.Policy);
            Assert.True(agent.IsExpired);
        }

        [Fact]
        public async Task Ledger_keys_are_read_from_the_stream_meta_document_not_the_plain_one()
        {
            // Regression: authorities live at GET /console/stream/{id}:stream
            // (the meta document), not at GET /console/stream/{id}. A client
            // reading the plain stream for both would see no `authorities`
            // field there at all and report zero keys for every identity.
            var http = FakeHttp.ByPath(
                ("%3Astream", @"{""authorities"":[
                    {""public"":""0xAABB"",""type"":""secp256k1"",""stake"":100,""hash"":""h1""}
                ]}"),
                ("/console/stream/", @"{""restrictions"":{}}"));

            using var client = http.Client();
            var keys = await client.ListLedgerKeysAsync();

            Assert.Single(keys);
            Assert.Equal("0xAABB", keys[0].PublicKey);
        }

        [Fact]
        public async Task Ledger_keys_read_fails_closed_when_the_meta_document_is_not_found()
        {
            // minigate's /console/stream/*:stream route can answer a
            // genuinely missing meta document with {notFound:true,...} on a
            // 200 - reading `.authorities` off that would silently report
            // "no keys" instead of surfacing the read failure.
            var http = FakeHttp.ByPath(
                ("%3Astream", @"{""notFound"":true,""code"":""LEVEL_NOT_FOUND""}"),
                ("/console/stream/", @"{""restrictions"":{}}"));

            using var client = http.Client();
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.ListLedgerKeysAsync());

            Assert.Equal(VarnirErrorCode.NotFound, exception.Code);
            Assert.Contains("authorities", exception.Message);
        }

        [Fact]
        public async Task Ledger_keys_read_fails_closed_when_the_stream_state_errors()
        {
            var http = FakeHttp.ByPath(
                ("%3Astream", @"{""authorities"":[]}"),
                ("/console/stream/", @"{""error"":""Stream not found""}"));

            using var client = http.Client();
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.ListLedgerKeysAsync());

            Assert.Equal(VarnirErrorCode.NotFound, exception.Code);
            Assert.Contains("stream state", exception.Message);
        }

        [Fact]
        public async Task A_key_is_found_across_representations()
        {
            using var client = Reads().Client();
            // The ledger stores 0xAABB; a caller commonly holds a different
            // spelling of the same key.
            Assert.NotNull(await client.FindLedgerKeyAsync("0xaabb"));
            Assert.NotNull(await client.FindLedgerKeyAsync("AABB"));
            Assert.Null(await client.FindLedgerKeyAsync("0xBEEF"));
        }

        [Fact]
        public async Task A_read_client_refuses_to_send_and_says_why()
        {
            using var client = Reads().Client();
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.SendAsync("niles", "1.5", "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH"));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("private key", exception.Message);
        }

        [Fact]
        public async Task A_held_send_does_NOT_throw_and_reports_itself_unsettled()
        {
            // The whole reason SendResult exists. Over the key's co-sign
            // threshold the ledger records a proposal instead of executing: a
            // umid comes back and nothing is raised, so code treating "did not
            // throw" as "money moved" reports a payment that has not happened.
            const string commit =
                @"{""$umid"":""u9"",""$summary"":{""total"":3,""vote"":3,""commit"":1},
                   ""$streams"":{""new"":[{""id"":""proposal1""}]}}";
            const string proposal =
                @"{""requiresTreasury"":""1"",""umid"":""u9"",""proposedBy"":""h2"",
                   ""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{""amount"":""1500000""}}";

            var http = FakeHttp.ByPath(
                ("/console/stream/proposal1", proposal),
                ("/", commit));

            using var client = http.Client(privateKey: TestKey);
            var result = await client.SendAsync("niles", "1.5", "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH");

            Assert.Equal("u9", result.Umid);
            Assert.True(result.Held);
            Assert.False(result.Settled);
            Assert.NotNull(result.Proposal);
            Assert.False(result.Proposal!.IsExpired);
            Assert.False(result.Proposal.IsSettled);
        }

        [Fact]
        public async Task An_ordinary_send_creates_streams_too_so_a_new_stream_is_not_a_hold()
        {
            // requiresTreasury is the evidence of a hold, not the existence of
            // a created stream.
            const string commit =
                @"{""$umid"":""u10"",""$summary"":{""total"":3,""vote"":3,""commit"":1},
                   ""$streams"":{""new"":[{""id"":""ordinary1""}]}}";
            const string notAProposal = @"{""someOtherDoc"":true}";

            var http = FakeHttp.ByPath(
                ("/console/stream/ordinary1", notAProposal),
                ("/", commit));

            using var client = http.Client(privateKey: TestKey);
            var result = await client.SendAsync("niles", "1.5", "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH");

            Assert.True(result.Settled);
            Assert.Null(result.Proposal);
        }

        [Fact]
        public async Task A_proposal_read_refuses_volatile_streams_outright()
        {
            // A bug that fed one of these into a read would put a key share on
            // the wire, so it is refused before any request is made.
            using var client = Reads().Client();
            await Assert.ThrowsAsync<VarnirException>(
                () => client.GetTransferProposalAsync("abc:volatile"));
        }

        [Fact]
        public void An_identity_is_derived_without_a_network_call()
        {
            // No handler, no requests - the id is computable before the
            // identity exists on the ledger, which is what makes onboarding
            // idempotent.
            using var client = VarnirClient.ForPublicKey(
                "0x02a1633cafcc01ebfb6d78e39f687a1f0995c62fc95f51ead10a02ee0be551b5dc");
            Assert.Equal(
                "61b468b1e8dc361423d5a06f861c1c1ee1f5da2ab188d1104f4796859271f691",
                client.Identity);
        }

        [Fact]
        public void A_post_quantum_private_key_cannot_derive_its_own_identity()
        {
            // secp256k1 allows it; Falcon and ML-DSA do not. Saying so beats
            // failing later with a key-shaped error.
            Assert.Throws<ArgumentException>(
                () => VarnirClient.ForPrivateKey("falcon-512:AAAA:BBBB"));
        }

        [Fact]
        public void An_unknown_contract_role_names_what_is_available()
        {
            var config = VarnirNetworks.Get();
            var exception = Assert.Throws<ArgumentException>(() => config.Contract("nope"));
            Assert.Contains("cryptoTransfer", exception.Message);
        }

        [Fact]
        public void With_overrides_contracts_role_by_role_leaving_the_rest_at_their_named_network_ids()
        {
            // The .NET equivalent of the TypeScript reference's
            // EndpointOverrides.contracts (Partial<VarnirContractIds>) - for
            // pointing the SDK at a private deployment (e.g. Varnir's local development network)
            // that has its own contract stream ids.
            var config = VarnirNetworks.Get();
            var overridden = config.With(contracts: new Dictionary<string, string>
            {
                ["keys"] = "local-keys-id",
            });

            Assert.Equal("local-keys-id", overridden.Contract("keys"));
            // Every other role keeps testnet's own id - a caller overriding
            // just one role must not lose the rest.
            Assert.Equal(config.Contract("onboard"), overridden.Contract("onboard"));
            Assert.Equal(config.Contract("cryptoTransfer"), overridden.Contract("cryptoTransfer"));
            // The base config is untouched by an override built from it.
            Assert.NotEqual("local-keys-id", config.Contract("keys"));
        }

        [Fact]
        public void With_overrides_the_namespace()
        {
            var config = VarnirNetworks.Get();
            var overridden = config.With(ns: "local-dev");

            Assert.Equal("local-dev", overridden.Namespace);
            Assert.Equal("varnir", config.Namespace);
        }

        [Fact]
        public void With_leaves_contracts_and_namespace_alone_when_neither_is_given()
        {
            var config = VarnirNetworks.Get();
            var overridden = config.With(gateways: new[] { "https://example.test" });

            Assert.Equal(config.Namespace, overridden.Namespace);
            Assert.Equal(config.Contract("cryptoTransfer"), overridden.Contract("cryptoTransfer"));
        }

        [Fact]
        public async Task Identity_exists_reads_the_dedicated_route_not_the_stream_document()
        {
            var http = FakeHttp.ByPath(("/identity/", @"{""exists"":true}"));
            using var client = http.Client(identity: "abc123");

            Assert.True(await client.IdentityExistsAsync());
            Assert.Contains(http.Requests, url => url.Contains("/identity/abc123/exists"));
            Assert.DoesNotContain(http.Requests, url => url.Contains("/console/stream/"));
        }

        [Fact]
        public async Task Identity_exists_is_false_on_an_explicit_exists_false()
        {
            var http = FakeHttp.ByPath(("/identity/", @"{""exists"":false}"));
            using var client = http.Client();

            Assert.False(await client.IdentityExistsAsync());
        }

        [Fact]
        public async Task Identity_exists_fails_closed_on_a_body_that_never_says_exists_true()
        {
            // REGRESSION. The old implementation read /console/stream/{id}
            // and treated any object without an `error` property as
            // "exists" - and minigate's /console/stream/* route answers a
            // genuinely missing stream with {notFound:true,...} on a 200,
            // an object with no `error` field. That reported a brand-new
            // identity as already onboarded, which would make an onboarding
            // flow built on this silently skip creating it.
            var http = FakeHttp.ByPath(("/identity/", @"{""notFound"":true,""code"":""LEVEL_NOT_FOUND""}"));
            using var client = http.Client();

            Assert.False(await client.IdentityExistsAsync());
        }

        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";
    }
}
