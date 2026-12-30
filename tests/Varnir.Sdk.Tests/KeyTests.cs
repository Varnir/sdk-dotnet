using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Key management guards, and who may act on a held proposal.
    /// </summary>
    /// <remarks>
    /// Every guard here is a convenience rather than the enforcement — the
    /// contracts re-check all of it. What these tests protect is the quality of
    /// the failure: each of these mistakes otherwise comes back as a ledger
    /// rejection saying something less useful, and two of them come back as an
    /// apparent SUCCESS that changed nothing.
    /// </remarks>
    public class KeyTests
    {
        private const string OwnerKey =
            "0x02a1633cafcc01ebfb6d78e39f687a1f0995c62fc95f51ead10a02ee0be551b5dc";

        private static readonly string OwnerIdentity = Keys.ComputeIdentity(OwnerKey);

        private const string TestKey =
            "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private const string OtherKey = "0x03deadbeef";

        /// <summary>
        /// The identity's meta document (<c>/console/stream/{id}:stream</c>) -
        /// authorities live here, a SEPARATE gateway read from the plain
        /// stream document below.
        /// </summary>
        private static string MetaWith(string authorities) => $@"{{
            ""authorities"": [ {authorities} ]
        }}";

        /// <summary>
        /// The identity's plain stream document - restrictions (scopes/policy)
        /// live here. Empty by default, and routed to a DIFFERENT path
        /// fragment than <see cref="MetaWith"/> so a test that read
        /// authorities off the wrong document would fail rather than pass by
        /// accident (matches the Python SDK's <c>tests/test_client_tiers.py</c>'s
        /// <c>_meta</c>/<c>_stream</c> split).
        /// </summary>
        private const string EmptyRestrictions = @"{ ""restrictions"": {} }";

        private static readonly string OwnerAndPermanentAgent = MetaWith($@"
            {{ ""public"": ""{OwnerKey}"", ""type"": ""secp256k1"", ""stake"": 100, ""hash"": ""h1"" }},
            {{ ""public"": ""{OtherKey}"", ""type"": ""secp256k1"", ""stake"": 1, ""hash"": ""h2"" }}");

        /// <summary>
        /// A client whose meta (<c>:stream</c>) and plain stream reads are
        /// routed to distinct documents. <c>:stream</c> is matched first
        /// since the plain stream's own fragment (<c>/console/stream/</c>) is
        /// a prefix of the meta path too.
        /// </summary>
        private static VarnirClient ClientFor(
            string meta, string identity = "id0", string restrictions = EmptyRestrictions) =>
            FakeHttp.ByPath(("%3Astream", meta), ("/console/stream/", restrictions))
                .Client(identity: identity, privateKey: TestKey);

        // -- expiry guards ----------------------------------------------------

        [Fact]
        public async Task An_expiry_without_a_timezone_is_refused()
        {
            // A zone-less instant is read as each node's LOCAL time, so two
            // nodes in different zones lapse the key at different moments and
            // vote differently on one signature. That is a consensus split on a
            // timer, not a display quirk.
            using var client = ClientFor(OwnerAndPermanentAgent);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = KeyRole.Proposer,
                    Expire = "2030-01-01T00:00:00",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("zone", exception.Message);
        }

        [Fact]
        public async Task An_expiry_in_the_past_is_refused()
        {
            using var client = ClientFor(OwnerAndPermanentAgent);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = KeyRole.Proposer,
                    Expire = "2020-01-01T00:00:00Z",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("past", exception.Message);
        }

        [Fact]
        public async Task The_owner_key_cannot_be_given_an_expiry()
        {
            // Re-keying is owner-signed, so once the owner key lapsed nothing
            // could ever re-key the identity.
            using var client = ClientFor(OwnerAndPermanentAgent, OwnerIdentity);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OwnerKey,
                    Role = KeyRole.Proposer,
                    Expire = "2030-01-01T00:00:00Z",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("owner key", exception.Message);
        }

        [Theory]
        [InlineData(KeyRole.Proposer)]
        [InlineData(KeyRole.Dual)]
        [InlineData(KeyRole.Verifier)]
        [InlineData(KeyRole.ReadOnly)]
        [InlineData(KeyRole.OffLedger)]
        public async Task The_owner_key_cannot_be_added_again(KeyRole role)
        {
            // Adding an attached key REPLACES it, so this would leave the
            // identity with no owner. The key it was computed from is the
            // owner's, and so is the key that signs the change.
            var signer = Signing.PublicKeyForPrivateKey(TestKey);
            foreach (var (identity, publicKey) in new[]
            {
                (OwnerIdentity, OwnerKey),
                ("id0", signer),
                ("id0", signer.Substring(2).ToUpperInvariant()),
            })
            {
                var http = FakeHttp.ByPath(("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1}}"));
                using var client = http.Client(identity: identity, privateKey: TestKey);
                var exception = await Assert.ThrowsAsync<VarnirException>(
                    () => client.AddKeyAsync(new AddKeyOptions { PublicKey = publicKey, Role = role }));

                Assert.Equal(VarnirErrorCode.Validation, exception.Code);
                Assert.Contains("own stake-100 owner key", exception.Message);
                Assert.Empty(http.Requests);
            }
        }

        [Fact]
        public async Task Expiring_the_last_permanent_key_is_refused()
        {
            // THE lockout invariant. At least one authority must carry no
            // `expire` field at all - a far-future date does not count, because
            // it still lapses.
            var everyoneElseExpires = MetaWith($@"
                {{ ""public"": ""{OtherKey}"", ""type"": ""secp256k1"", ""stake"": 1, ""hash"": ""h1"",
                   ""expire"": ""2030-01-01T00:00:00Z"" }},
                {{ ""public"": ""0x04cafe"", ""type"": ""secp256k1"", ""stake"": 1, ""hash"": ""h2"" }}");

            using var client = ClientFor(everyoneElseExpires);

            // Re-adding 0x04cafe REPLACES it - Activeledger dedupes by key hash
            // - so it cannot be its own permanent survivor.
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = "0x04cafe",
                    Role = KeyRole.Proposer,
                    Expire = "2031-01-01T00:00:00Z",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("lock the identity out", exception.Message);
        }

        [Fact]
        public async Task A_gateway_that_cannot_answer_defers_rather_than_refusing()
        {
            // A failed read is not evidence of a lockout. The contract makes
            // this same check against its own authoritative read, so deferring
            // is safe - and refusing here would break legitimate calls whenever
            // a node is having a bad day.
            var http = FakeHttp.ByPath(
                ("/console/stream/", "<html>gateway down</html>"),
                ("/", @"{""$umid"":""u1"",""$summary"":{""commit"":1}}"));

            using var client = http.Client(privateKey: TestKey);
            var umid = await client.AddKeyAsync(new AddKeyOptions
            {
                PublicKey = OtherKey,
                Role = KeyRole.Proposer,
                Expire = "2030-01-01T00:00:00Z",
            });

            Assert.Equal("u1", umid);
        }

        // -- policy guards ----------------------------------------------------

        [Fact]
        public async Task A_periodCap_without_a_window_is_refused()
        {
            // The contract stores restrictions verbatim, so this rule would be
            // written on-ledger and then never rate-limit anything - a spend
            // policy that reads as enforcing and is not.
            using var client = ClientFor(OwnerAndPermanentAgent);
            var policy = new SpendPolicy();
            policy.Rules["TRX-NILE:#native"] = new AssetRule { PeriodCap = "1000000" };

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = KeyRole.Proposer,
                    Policy = policy,
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("windowMs", exception.Message);
        }

        // -- role guards ------------------------------------------------------

        [Theory]
        [InlineData(KeyRole.Proposer)]
        [InlineData(KeyRole.ReadOnly)]
        [InlineData(KeyRole.OffLedger)]
        public async Task A_threshold_on_a_key_that_cannot_confirm_is_refused(KeyRole role)
        {
            // The threshold is a property of the identity, set when a
            // CONFIRMING key is added. Accepting it here would look like arming
            // a control that was never armed.
            using var client = ClientFor(OwnerAndPermanentAgent);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = role,
                    ApprovalThreshold = "0",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
        }

        [Fact]
        public async Task The_owner_role_cannot_be_attached()
        {
            using var client = ClientFor(OwnerAndPermanentAgent);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = KeyRole.Owner,
                }));
            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
        }

        [Fact]
        public async Task A_declared_type_that_contradicts_the_key_is_refused()
        {
            using var client = ClientFor(OwnerAndPermanentAgent);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.AddKeyAsync(new AddKeyOptions
                {
                    PublicKey = OtherKey,
                    Role = KeyRole.Proposer,
                    Type = "falcon-512",
                }));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("does not match", exception.Message);
        }

        // -- removal ----------------------------------------------------------

        [Fact]
        public async Task The_owner_key_cannot_be_removed()
        {
            // Varnir.Keys' remove branch only matches authorities with
            // stake != 100, so passing the owner key deletes nothing and the
            // transaction STILL RESOLVES. Without this guard removeKey hands
            // back a real umid for a transaction that changed no state, and the
            // caller believes the owner key is gone.
            using var client = ClientFor(OwnerAndPermanentAgent, OwnerIdentity);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.RemoveKeyAsync(OwnerKey));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("owns it", exception.Message);
        }

        // -- role derivation --------------------------------------------------

        [Fact]
        public void A_role_comes_from_its_label_with_stake_as_the_fail_safe()
        {
            Assert.Equal(KeyRole.Owner, RoleFor(100, null));
            // Exactly 100, never >=: the read role is written at stake 9000.
            Assert.Equal(KeyRole.ReadOnly, RoleFor(9000, null));
            Assert.Equal(KeyRole.Dual, RoleFor(80, null));
            Assert.Equal(KeyRole.Proposer, RoleFor(1, null));

            // Labels win under stake 100.
            Assert.Equal(KeyRole.OffLedger, RoleFor(1, "offledger"));
            Assert.Equal(KeyRole.Dual, RoleFor(80, "treasury"));
            Assert.Equal(KeyRole.Verifier, RoleFor(80, "verifier"));
            Assert.Equal(KeyRole.ReadOnly, RoleFor(9000, "read"));
        }

        private static KeyRole RoleFor(int stake, string? label) =>
            VarnirClient.RoleOf(new LedgerKey(
                "0x02", "secp256k1", stake, label, null, null,
                System.Array.Empty<string>(), null));

        // -- ledger key reads ---------------------------------------------------

        [Fact]
        public async Task An_authority_with_no_hash_still_finds_its_restrictions_by_sha256_of_the_public_key()
        {
            // Not every authority carries `hash`. The fallback is
            // sha256(public) hex - the key Varnir.Keys' commit() writes
            // state.restrictions under. Getting this wrong means a hash-less
            // authority reads as unrestricted rather than picking up its real
            // scopes/policy.
            var meta = MetaWith($@"
                {{ ""public"": ""{OtherKey}"", ""type"": ""secp256k1"", ""stake"": 1 }}");
            var restrictions = $@"{{
                ""restrictions"": {{ ""{Sha256Hex(OtherKey)}"": {{ ""scopes"": [""send""] }} }}
            }}";

            using var client = ClientFor(meta, restrictions: restrictions);
            var keys = await client.ListLedgerKeysAsync();

            var key = Assert.Single(keys);
            Assert.Equal(new[] { "send" }, key.Scopes);
        }

        [Fact]
        public async Task An_authority_whose_public_key_is_not_a_string_is_dropped_not_emitted_as_empty()
        {
            // A LedgerKey with PublicKey "" reads as a real, addressable key -
            // it isn't one, so a malformed authority is skipped instead.
            var meta = MetaWith($@"
                {{ ""public"": 12345, ""type"": ""secp256k1"", ""stake"": 1, ""hash"": ""h1"" }},
                {{ ""public"": ""{OtherKey}"", ""type"": ""secp256k1"", ""stake"": 1, ""hash"": ""h2"" }}");

            using var client = ClientFor(meta);
            var keys = await client.ListLedgerKeysAsync();

            var key = Assert.Single(keys);
            Assert.Equal(OtherKey, key.PublicKey);
        }

        private static string Sha256Hex(string text)
        {
            using var sha256 = SHA256.Create();
            var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(text));
            var hex = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }

        // -- treasury authority -----------------------------------------------

        [Fact]
        public async Task A_read_only_key_cannot_confirm_despite_clearing_the_stake_gate()
        {
            // Stake 9000 is >= 80, so a stake-only check would admit exactly
            // this key - which the contract then refuses BY ROLE. That was
            // reproduced live as a scanner Confirm button that failed at the
            // contract.
            var publicKey = Signing.PublicKeyForPrivateKey(TestKey);
            var meta = MetaWith($@"
                {{ ""public"": ""{publicKey}"", ""type"": ""secp256k1"", ""stake"": 9000,
                   ""label"": ""read"", ""hash"": ""h1"" }}");

            const string proposal =
                @"{""requiresTreasury"":""1"",""umid"":""u1"",""proposedBy"":""someoneelse"",
                   ""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{}}";

            var http = FakeHttp.ByPath(
                ("/console/stream/prop1", proposal),
                ("%3Astream", meta),
                ("/console/stream/", EmptyRestrictions));

            using var client = http.Client(privateKey: TestKey);
            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.ConfirmTransferAsync("prop1"));

            Assert.Equal(VarnirErrorCode.NotOwner, exception.Code);
            Assert.Contains("ReadOnly", exception.Message);
        }

        [Fact]
        public async Task An_already_confirmed_proposal_cannot_be_voided()
        {
            const string proposal =
                @"{""requiresTreasury"":""1"",""umid"":""u1"",""approved"":""umid-confirmed"",
                   ""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{}}";

            var http = FakeHttp.ByPath(("/console/stream/", proposal));
            using var client = http.Client(privateKey: TestKey);

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.VoidTransferAsync("prop1"));

            Assert.Equal(VarnirErrorCode.AlreadySettled, exception.Code);
        }

        [Fact]
        public async Task A_proposal_that_does_not_exist_is_NOT_FOUND()
        {
            var http = FakeHttp.ByPath(("/console/stream/", @"{""notAProposal"":true}"));
            using var client = http.Client(privateKey: TestKey);

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.ConfirmTransferAsync("prop1"));

            Assert.Equal(VarnirErrorCode.NotFound, exception.Code);
        }

        [Fact]
        public async Task A_read_client_cannot_confirm_and_says_why()
        {
            var http = FakeHttp.ByPath(("/console/stream/", "{}"));
            using var client = http.Client();

            var exception = await Assert.ThrowsAsync<VarnirException>(
                () => client.ConfirmTransferAsync("prop1"));

            Assert.Equal(VarnirErrorCode.Validation, exception.Code);
            Assert.Contains("private key", exception.Message);
        }

        // -- pending approvals ------------------------------------------------

        [Fact]
        public async Task A_settled_proposal_is_not_reported_as_pending()
        {
            // The identity's summary is a list of what was raised; the proposal
            // stream is the truth. A confirmation that landed but could not
            // clear the summary would otherwise show up as work to do forever.
            const string identity = @"{""pendingTreasury"":{
                ""liveOne"":{""umid"":""u1"",""amount"":""100""},
                ""doneOne"":{""umid"":""u2"",""amount"":""200""}
            }}";
            const string live =
                @"{""requiresTreasury"":""1"",""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{}}";
            const string done =
                @"{""requiresTreasury"":""1"",""approved"":""umid-confirmed"",
                   ""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{}}";

            var http = FakeHttp.ByPath(
                ("/console/stream/liveOne", live),
                ("/console/stream/doneOne", done),
                ("/console/stream/", identity));

            using var client = http.Client();
            var pending = await client.ListPendingApprovalsAsync();

            Assert.Single(pending);
            Assert.Equal("liveOne", pending[0].Id);
            Assert.False(pending[0].IsExpired);
        }

        [Fact]
        public async Task A_confirmed_proposal_is_read_from_the_field_the_contract_writes()
        {
            // REGRESSION. The contract's terminal marker is `approved` - the
            // umid of the confirming transaction - and `approvedBy` does not
            // exist on the document at all. Reading the wrong name returns null
            // forever, so IsSettled never sees a confirmed proposal and
            // ListPendingApprovals reports it as outstanding work indefinitely.
            //
            // Both this port and the JVM one had it wrong; only the Python port
            // was right, and porting to a third language is what surfaced it.
            // Asserted on the model rather than through a guard, so the cause is
            // named rather than inferred from a downstream symptom.
            const string confirmed =
                @"{""requiresTreasury"":""1"",""approved"":""umid-confirmed"",
                   ""expiresAt"":""2999-01-01T00:00:00Z"",""request"":{}}";

            var http = FakeHttp.ByPath(("/console/stream/", confirmed));
            using var client = http.Client();

            var proposal = await client.GetTransferProposalAsync("prop1");

            Assert.NotNull(proposal);
            Assert.Equal("umid-confirmed", proposal!.ApprovedBy);
            Assert.True(proposal.IsSettled);
        }

        [Fact]
        public async Task An_undated_pending_proposal_reports_itself_expired()
        {
            // Fails CLOSED. Confirming skips the spending-policy check, so a
            // stale proposal is a pre-approved payment that ignores whatever
            // limits the key has now.
            const string identity = @"{""pendingTreasury"":{""p1"":{""umid"":""u1""}}}";
            const string undated = @"{""requiresTreasury"":""1"",""request"":{}}";

            var http = FakeHttp.ByPath(
                ("/console/stream/p1", undated),
                ("/console/stream/", identity));

            using var client = http.Client();
            var pending = await client.ListPendingApprovalsAsync();

            Assert.Single(pending);
            Assert.True(pending[0].IsExpired);
            Assert.Null(pending[0].ExpiresAt);
        }
    }
}
