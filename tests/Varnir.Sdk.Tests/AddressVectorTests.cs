using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// send() destination validation. <c>addresses.json</c> is generated FROM
    /// the TypeScript reference (<c>generate-addresses.ts</c>). An invalid
    /// address must be refused with Validation before any lookup, signature or
    /// request.
    /// </summary>
    public class AddressVectorTests
    {
        private const string TestKey = "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d";

        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "addresses.json");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("addresses.json missing - see Varnir.Sdk.Tests.csproj.", path);
            }
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));

        [Fact]
        public void Keccak256_matches_the_reference()
        {
            var list = Load().GetProperty("keccak");
            Assert.True(list.GetArrayLength() >= 5);
            foreach (var k in list.EnumerateArray())
            {
                Assert.Equal(k.GetProperty("hex").GetString(), Hex(L1Address.Keccak256(Encoding.UTF8.GetBytes(k.GetProperty("input").GetString()!))));
            }
        }

        [Fact]
        public void Validator_matches_the_reference()
        {
            var cases = Load().GetProperty("cases");
            Assert.True(cases.GetArrayLength() >= 30);
            foreach (var c in cases.EnumerateArray())
            {
                var network = c.GetProperty("network").GetString()!;
                var address = c.GetProperty("address").GetString()!;
                Assert.True(
                    c.GetProperty("ok").GetBoolean() == L1Address.IsValid(network, address),
                    $"{network} \"{address}\" ({c.GetProperty("why").GetString()})");
            }
        }

        [Fact]
        public async Task Send_refuses_an_invalid_address_before_any_request()
        {
            var sendChains = new[] { "sep", "tbnb", "base-sepolia", "polygon-amoy", "niles", "btc-testnet4", "btc-signet", "sol", "soldev" };
            foreach (var c in Load().GetProperty("cases").EnumerateArray())
            {
                var network = c.GetProperty("network").GetString()!;
                var address = c.GetProperty("address").GetString()!;
                if (c.GetProperty("ok").GetBoolean() || !sendChains.Contains(network)) continue;
                foreach (var mode in new[] { Settlement.Auto, Settlement.L1, Settlement.Ledger })
                {
                    // An identity id is a ledger target under auto/ledger; only L1 treats it as an address.
                    if (System.Text.RegularExpressions.Regex.IsMatch(address, "^[0-9a-f]{64}$") && mode != Settlement.L1) continue;
                    var http = new FakeHttp(_ => (HttpStatusCode.OK, "{}"));
                    var client = http.Client("id0", TestKey);
                    var e = await Assert.ThrowsAsync<VarnirException>(
                        () => client.SendAsync(network, "1", address, settlement: mode));
                    Assert.Equal(VarnirErrorCode.Validation, e.Code);
                    Assert.Empty(http.Requests);
                }
            }
        }

        [Fact]
        public async Task Send_with_no_destination_is_refused()
        {
            foreach (var mode in new[] { Settlement.Auto, Settlement.L1, Settlement.Ledger })
            {
                var http = new FakeHttp(_ => (HttpStatusCode.OK, "{}"));
                var client = http.Client("id0", TestKey);
                var e = await Assert.ThrowsAsync<VarnirException>(() => client.SendAsync("niles", "1", null, settlement: mode));
                Assert.Equal(VarnirErrorCode.Validation, e.Code);
                Assert.Empty(http.Requests);
            }
        }

        [Fact]
        public async Task Regressions_stay_refused()
        {
            var list = Load().GetProperty("regressions");
            Assert.True(list.GetArrayLength() >= 13);
            foreach (var r in list.EnumerateArray())
            {
                var id = r.GetProperty("id").GetString()!;
                var mode = r.GetProperty("settlement").GetString() switch
                {
                    "l1" => Settlement.L1,
                    "ledger" => Settlement.Ledger,
                    _ => Settlement.Auto,
                };
                var http = new FakeHttp(_ => (HttpStatusCode.OK, "{}"));
                var client = http.Client("id0", TestKey);
                var e = await Assert.ThrowsAsync<VarnirException>(
                    () => client.SendAsync(r.GetProperty("network").GetString()!, "1", r.GetProperty("address").GetString(), settlement: mode));
                Assert.True(e.Code == VarnirErrorCode.Validation, id);
                Assert.True(http.Requests.Count == 0, id + ": a request was made");
            }
        }
    }
}
