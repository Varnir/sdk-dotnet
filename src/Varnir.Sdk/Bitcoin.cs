using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;

namespace Varnir.Sdk
{
    /// <summary>A decoded Bitcoin address.</summary>
    public sealed class BtcAddress
    {
        /// <summary><c>p2pkh</c>, <c>p2sh</c>, <c>p2wpkh</c>, <c>p2wsh</c> or <c>p2tr</c>.</summary>
        public string Type { get; }

        /// <summary>The hash or witness program the address commits to.</summary>
        public byte[] Hash { get; }

        /// <summary>The canonical form (bech32 lower-case, base58 as given).</summary>
        public string Address { get; }

        internal BtcAddress(string type, byte[] hash, string address)
        {
            Type = type;
            Hash = hash;
            Address = address;
        }
    }

    /// <summary>
    /// Bitcoin address validation: bech32/bech32m and base58check.
    /// </summary>
    /// <remarks>
    /// A port of the btc-core package's <c>address.ts</c> (<c>decodeAddress</c> /
    /// <c>normaliseBtcAddress</c>), pinned by <c>bitcoin.json</c>, which is
    /// generated FROM btc-core. We pay P2PKH, P2SH, P2WPKH, P2WSH and P2TR;
    /// witness versions 2-16 and v1 programs that are not 32 bytes are refused
    /// (fail closed), and so is an address for another Bitcoin network.
    /// </remarks>
    public static class Bitcoin
    {
        private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
        private const string B58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        private static readonly uint[] Generator = { 0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3 };
        private const uint Bech32Const = 1;
        private const uint Bech32mConst = 0x2bc830a3;

        // btc-core's BTC_NETWORKS: code -> (hrp, p2pkh version, p2sh version).
        private static readonly Dictionary<string, (string Hrp, int P2pkh, int P2sh)> BtcParams = new()
        {
            ["btc"] = ("bc", 0x00, 0x05),
            ["btc-testnet4"] = ("tb", 0x6f, 0xc4),
            ["btc-signet"] = ("tb", 0x6f, 0xc4),
            ["btc-regtest"] = ("bcrt", 0x6f, 0xc4),
        };

        private static VarnirException Bad(string message) => new VarnirException(VarnirErrorCode.Validation, message);

        private static uint Polymod(IEnumerable<int> values)
        {
            uint chk = 1;
            foreach (var v in values)
            {
                var top = chk >> 25;
                chk = ((chk & 0x1ffffff) << 5) ^ (uint)v;
                for (var i = 0; i < 5; i++)
                {
                    if (((top >> i) & 1) == 1) chk ^= Generator[i];
                }
            }
            return chk;
        }

        private static IEnumerable<int> HrpExpand(string hrp) =>
            hrp.Select(c => c >> 5).Concat(new[] { 0 }).Concat(hrp.Select(c => c & 31));

        private static (string Hrp, List<int> Data, uint Constant) Bech32Decode(string s)
        {
            if (s.Length > 90) throw Bad("Bech32 string too long");
            var hasLower = false;
            var hasUpper = false;
            foreach (var c in s)
            {
                if (c < 33 || c > 126) throw Bad("Bech32 character out of range");
                if (c >= 'a' && c <= 'z') hasLower = true;
                if (c >= 'A' && c <= 'Z') hasUpper = true;
            }
            if (hasLower && hasUpper) throw Bad("Bech32 mixed case");
            var lower = s.ToLowerInvariant();
            var pos = lower.LastIndexOf('1');
            if (pos < 1) throw Bad("Bech32 missing or empty human-readable part");
            if (pos + 7 > lower.Length) throw Bad("Bech32 checksum too short");
            var hrp = lower.Substring(0, pos);
            var data = new List<int>();
            foreach (var ch in lower.Substring(pos + 1))
            {
                var d = Charset.IndexOf(ch);
                if (d == -1) throw Bad("Bech32 invalid data character");
                data.Add(d);
            }
            var check = Polymod(HrpExpand(hrp).Concat(data));
            if (check != Bech32Const && check != Bech32mConst) throw Bad("Bech32 invalid checksum");
            return (hrp, data.GetRange(0, data.Count - 6), check);
        }

        private static List<int> Bits5To8(List<int> data)
        {
            var acc = 0;
            var bits = 0;
            var output = new List<int>();
            foreach (var v in data)
            {
                acc = (acc << 5) | v;
                bits += 5;
                while (bits >= 8)
                {
                    bits -= 8;
                    output.Add((acc >> bits) & 0xff);
                }
                acc &= (1 << bits) - 1;
            }
            if (bits >= 5 || acc != 0) throw Bad("Invalid padding");
            return output;
        }

        private static (int Version, List<int> Program) DecodeSegwit(string expectedHrp, string addr)
        {
            var (hrp, data, constant) = Bech32Decode(addr);
            if (hrp != expectedHrp) throw Bad("Wrong network prefix");
            if (data.Count < 1) throw Bad("Empty data section");
            var version = data[0];
            if (version > 16) throw Bad("Invalid witness version");
            var program = Bits5To8(data.GetRange(1, data.Count - 1));
            if (program.Count < 2 || program.Count > 40) throw Bad("Invalid program length");
            if (version == 0 && program.Count != 20 && program.Count != 32)
            {
                throw Bad("Invalid program length for witness version 0");
            }
            if ((version == 0) != (constant == Bech32Const))
            {
                throw Bad(version == 0 ? "Witness v0 must use bech32" : "Witness v1+ must use bech32m");
            }
            return (version, program);
        }

        private static byte[] Sha256(byte[] b)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(b);
        }

        /// <summary>
        /// A non-negative BigInteger as big-endian bytes with no sign byte. <c>ToByteArray(isUnsigned, isBigEndian)</c>
        /// does the same but only exists from .NET 5, so it cannot be used for the netstandard2.0 target.
        /// </summary>
        private static byte[] BigEndianUnsigned(BigInteger n)
        {
            var le = n.ToByteArray(); // little-endian two's complement: a trailing 0x00 is the sign byte for n >= 0
            var len = le.Length;
            while (len > 1 && le[len - 1] == 0) len--;
            var be = new byte[len];
            for (var i = 0; i < len; i++) be[i] = le[len - 1 - i];
            return be;
        }

        /// <summary>The inverse of <see cref="Base58CheckDecode"/>: payload + 4-byte double-SHA256 checksum, base58.</summary>
        internal static string Base58CheckEncode(byte[] payload)
        {
            var checksum = Sha256(Sha256(payload)).Take(4);
            var raw = payload.Concat(checksum).ToArray();

            // Big-endian bytes -> BigInteger (a trailing zero byte keeps it non-negative; the array is little-endian).
            var n = new BigInteger(Enumerable.Reverse(raw).Concat(new byte[] { 0 }).ToArray());
            var chars = new List<char>();
            while (n > BigInteger.Zero)
            {
                n = BigInteger.DivRem(n, 58, out var remainder);
                chars.Add(B58[(int)remainder]);
            }
            foreach (var b in raw)
            {
                if (b != 0) break;
                chars.Add('1');
            }
            chars.Reverse();
            return new string(chars.ToArray());
        }

        internal static byte[] Base58CheckDecode(string s)
        {
            var n = BigInteger.Zero;
            foreach (var ch in s)
            {
                var d = B58.IndexOf(ch);
                if (d == -1) throw Bad("Invalid base58 character");
                n = n * 58 + d;
            }
            var body = n.IsZero ? Array.Empty<byte>() : BigEndianUnsigned(n);
            var zeros = s.TakeWhile(c => c == '1').Count();
            var raw = new byte[zeros].Concat(body).ToArray();
            if (raw.Length < 5) throw Bad("base58check too short");
            var payload = raw.Take(raw.Length - 4).ToArray();
            var check = raw.Skip(raw.Length - 4);
            if (!Sha256(Sha256(payload)).Take(4).SequenceEqual(check)) throw Bad("Invalid base58check checksum");
            return payload;
        }

        /// <summary>
        /// Decode an address for one network (<c>btc</c>, <c>btc-testnet4</c>, <c>btc-signet</c>
        /// or <c>btc-regtest</c>). Throws <see cref="VarnirException"/> with
        /// <see cref="VarnirErrorCode.Validation"/> on anything malformed, on an
        /// address for another network, and on witness versions we refuse to pay.
        /// </summary>
        public static BtcAddress Decode(string network, string address)
        {
            if (!BtcParams.TryGetValue(network, out var p)) throw Bad("Unknown Bitcoin network: " + network);
            if (string.IsNullOrEmpty(address)) throw Bad("Empty address");
            if (address.Trim() != address) throw Bad("Address has surrounding whitespace");
            if (address.ToLowerInvariant().StartsWith(p.Hrp + "1", StringComparison.Ordinal))
            {
                var (version, program) = DecodeSegwit(p.Hrp, address);
                var canonical = address.ToLowerInvariant();
                var hash = program.Select(x => (byte)x).ToArray();
                if (version == 0) return new BtcAddress(program.Count == 20 ? "p2wpkh" : "p2wsh", hash, canonical);
                if (version == 1 && program.Count == 32) return new BtcAddress("p2tr", hash, canonical);
                throw Bad("Unsupported witness version " + version);
            }
            byte[] payload;
            try
            {
                payload = Base58CheckDecode(address);
            }
            catch (VarnirException)
            {
                throw Bad("Not a valid Bitcoin address for this network");
            }
            if (payload.Length != 21) throw Bad("Invalid base58 address length");
            var rest = payload.Skip(1).ToArray();
            if (payload[0] == p.P2pkh) return new BtcAddress("p2pkh", rest, address);
            if (payload[0] == p.P2sh) return new BtcAddress("p2sh", rest, address);
            throw Bad("Address is for a different network");
        }

        /// <summary>The canonical form of a valid address; throws exactly when <see cref="Decode"/> does.</summary>
        public static string Normalise(string network, string address) => Decode(network, address).Address;

        /// <summary>Whether <see cref="Decode"/> accepts the address.</summary>
        public static bool IsValid(string network, string address)
        {
            try
            {
                Decode(network, address);
                return true;
            }
            catch (VarnirException)
            {
                return false;
            }
        }
    }
}
