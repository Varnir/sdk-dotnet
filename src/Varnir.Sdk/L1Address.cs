using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Digests;

namespace Varnir.Sdk
{
    /// <summary>
    /// L1 destination validation, run by <see cref="VarnirClient.SendAsync"/>
    /// before anything is looked up, signed or sent (core contract section 5.2).
    /// </summary>
    /// <remarks>
    /// <para>One rule per address family, chosen by the NETWORK's registry family:</para>
    /// <list type="bullet">
    /// <item><description><c>evm</c>: <c>0x</c> + 40 hex. A mixed-case address must carry a valid EIP-55 checksum; all-lower or all-upper carries none and is accepted.</description></item>
    /// <item><description><c>tron</c>: a base58check T-address (21 bytes, version byte <c>0x41</c>).</description></item>
    /// <item><description><c>bitcoin</c>: btc-core's rules for the network (<see cref="Bitcoin"/>).</description></item>
    /// </list>
    /// <para>
    /// Any other family FAILS CLOSED: it is refused, naming the family. Pinned by <c>addresses.json</c>,
    /// generated from the TypeScript reference. Keccak-256 (original padding,
    /// not NIST SHA-3) is a hash from BouncyCastle, which this SDK already
    /// depends on; it is not signing.
    /// </para>
    /// </remarks>
    public static class L1Address
    {
        private static readonly Regex EvmShape = new Regex(@"\A0x[0-9a-fA-F]{40}\z", RegexOptions.CultureInvariant);

        /// <summary>Ethereum's Keccak-256 (original padding).</summary>
        public static byte[] Keccak256(byte[] data)
        {
            var digest = new KeccakDigest(256);
            digest.BlockUpdate(data, 0, data.Length);
            var output = new byte[32];
            digest.DoFinal(output, 0);
            return output;
        }

        private static bool EvmChecksumOk(string address)
        {
            var body = address.Substring(2);
            if (body == body.ToLowerInvariant() || body == body.ToUpperInvariant()) return true;
            var lower = body.ToLowerInvariant();
            var digest = Keccak256(Encoding.ASCII.GetBytes(lower));
            var expected = new StringBuilder();
            for (var i = 0; i < lower.Length; i++)
            {
                var nibble = i % 2 == 0 ? digest[i / 2] >> 4 : digest[i / 2] & 0x0f;
                expected.Append(nibble >= 8 ? char.ToUpperInvariant(lower[i]) : lower[i]);
            }
            return expected.ToString() == body;
        }

        private static bool TronOk(string address)
        {
            try
            {
                var payload = Bitcoin.Base58CheckDecode(address);
                return payload.Length == 21 && payload[0] == 0x41 && address.Length == 34;
            }
            catch (VarnirException)
            {
                return false;
            }
        }

        /// <summary>
        /// Why <paramref name="address"/> is not a valid destination on
        /// <paramref name="network"/> (any registry code or alias, enabled or
        /// not), or null when it is. An unknown network is itself a problem.
        /// </summary>
        public static string? Problem(string network, string address)
        {
            var entry = Networks.RegistryEntry(network);
            if (entry == null) return $"unknown chain \"{network}\"";
            if (string.IsNullOrEmpty(address)) return "the address is empty";
            var canonical = entry.Value.GetProperty("canonical").GetString()!;
            switch (entry.Value.GetProperty("family").GetString())
            {
                case "evm":
                    if (!EvmShape.IsMatch(address)) return $"{address} is not an EVM address (0x and 40 hex characters) for {canonical}";
                    return EvmChecksumOk(address) ? null : $"{address} fails its EIP-55 checksum";
                case "tron":
                    return TronOk(address)
                        ? null
                        : $"{address} is not a valid Tron address (base58check, starts with T) for {canonical}";
                case "bitcoin":
                    try
                    {
                        Bitcoin.Decode(canonical, address);
                        return null;
                    }
                    catch (VarnirException e)
                    {
                        return $"{address} is not a valid Bitcoin address for {canonical}: {e.Message}";
                    }
                default:
                    return $"{canonical} is in the '{entry.Value.GetProperty("family").GetString()}' address family, which has no destination rules; refusing rather than send unchecked";
            }
        }

        /// <summary>Whether <paramref name="address"/> is a valid destination on <paramref name="network"/>.</summary>
        public static bool IsValid(string network, string address) => Problem(network, address) == null;

        /// <summary>Throws <see cref="VarnirException"/> (<see cref="VarnirErrorCode.Validation"/>) naming the problem; returns when valid.</summary>
        public static void AssertValid(string network, string address)
        {
            var problem = Problem(network, address);
            if (problem != null) throw new VarnirException(VarnirErrorCode.Validation, problem);
        }
    }
}
