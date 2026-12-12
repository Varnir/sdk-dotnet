using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Varnir.Sdk.Tests
{
    /// <summary>
    /// Bitcoin conformance. <c>bitcoin.json</c> is generated FROM
    /// <c>@varnir/btc-core</c> and the network registry
    /// (<c>generate-bitcoin.ts</c>). A failure means this port accepts or
    /// refuses an address btc-core does not.
    /// </summary>
    public class BitcoinVectorTests
    {
        private static JsonElement Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "bitcoin.json");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("bitcoin.json missing - see Varnir.Sdk.Tests.csproj.", path);
            }
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.Clone();
        }

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));

        [Fact]
        public void Addresses_match_btc_core()
        {
            var cases = Load().GetProperty("addresses");
            Assert.True(cases.GetArrayLength() >= 20, "vectors present");
            foreach (var c in cases.EnumerateArray())
            {
                var network = c.GetProperty("network").GetString()!;
                var input = c.GetProperty("input").GetString()!;
                var label = network + " \"" + input + "\"";
                if (c.GetProperty("ok").GetBoolean())
                {
                    var d = Bitcoin.Decode(network, input);
                    Assert.Equal(c.GetProperty("normalised").GetString(), d.Address);
                    Assert.Equal(c.GetProperty("type").GetString(), d.Type);
                    Assert.Equal(c.GetProperty("hash").GetString(), Hex(d.Hash));
                    Assert.Equal(c.GetProperty("normalised").GetString(), Bitcoin.Normalise(network, input));
                    Assert.True(Bitcoin.IsValid(network, input), label);
                }
                else
                {
                    Assert.False(Bitcoin.IsValid(network, input), label);
                    var e = Assert.Throws<VarnirException>(() => Bitcoin.Normalise(network, input));
                    Assert.Equal(VarnirErrorCode.Validation, e.Code);
                }
            }
        }

        [Fact]
        public void Network_families_match_the_registry()
        {
            var families = Load().GetProperty("families");
            Assert.Contains(families.EnumerateArray(), f => f.GetProperty("family").GetString() == "bitcoin");
            foreach (var f in families.EnumerateArray())
            {
                Assert.Equal(f.GetProperty("family").GetString(), Networks.NetworkFamily(f.GetProperty("canonical").GetString()!));
                Assert.Equal(f.GetProperty("family").GetString(), Networks.NetworkFamily(f.GetProperty("ledger").GetString()!));
            }
            Assert.Equal("bitcoin", Networks.NetworkFamily("btc-testnet4"));
            Assert.Null(Networks.NetworkFamily("nope"));
        }
    }
}
