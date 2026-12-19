using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;

namespace pk3DS.Core.CTR
{
    /// <summary>
    /// Retail 3DS crypto helpers ported from the decrypt.py logic used by "Batch CIA 3DS Decryptor":
    /// KeyY scrambling, NCCH key slots / fixed crypto keys, ticket title keys and 9.6+ seed crypto.
    /// </summary>
    internal static class RetailCrypto
    {
        // KeyX constants for NCCH crypto slots, in the order indexed by NCCH Flags[3]:
        // 0 -> 0x2C, 1 -> 0x25, 0x0A -> 0x18, 0x0B -> 0x1B.
        internal static readonly byte[][] NcchKeyX =
        {
            Hex("B98E95CECA3E4D171F76A94DE934C053"), // slot 0x2C
            Hex("CEE7D8AB30C00DAE850EF5E382AC5AF3"), // slot 0x25
            Hex("82E9C9BEBFB8BDB875ECC0A07D474374"), // slot 0x18
            Hex("45AD04953992C7C893724A9A7BCE6182"), // slot 0x1B
        };

        // FixedCryptoKey type 2 (title ids with header[0x10B] & 0x10); type 1 uses the all-zero key.
        internal static readonly byte[] FixedSystemKey = Hex("527CE630A9CA305F3696F3CDE954194B");

        // Retail common keys indexed by the ticket's KeyId byte (0..5).
        internal static readonly byte[][] CommonKeys =
        {
            Hex("64C5FD55DD3AD988325BAAEC5243DB98"),
            Hex("4AAA3D0E27D4D728D0B1B433F0F9CBC8"),
            Hex("FBB0EF8CDBB0D8E453CD99344371697F"),
            Hex("25959B7AD0409F72684198BA2ECD7DC6"),
            Hex("7ADA22CAFFC476CC8297A0C7CEEEEEBE"),
            Hex("A5051CA1B37DCF3AFBCF8CC1EDD9CE02"),
        };

        // Legacy single common key (used by older tickets); only tried as a fallback when KeyId == 0.
        internal static readonly byte[] LegacyCommonKey = Hex("D7B00402659BA2ABD2CB0DB27FA2B656");

        private static readonly BigInteger ScrambleConstant = BigInteger.Parse("1FF9E9AAC5FE0408024591DC5D52768A", System.Globalization.NumberStyles.HexNumber);
        private static readonly BigInteger Mask128 = (BigInteger.One << 128) - 1;

        internal static byte[] Hex(string hex) => Convert.FromHexString(hex);

        /// <summary>Maps the NCCH Flags[3] "secondary crypto" key slot to an index into <see cref="NcchKeyX"/>.</summary>
        internal static int GetKeySlotIndex(byte flags3) => flags3 switch
        {
            0 => 0,
            1 => 1,
            0x0A => 2,
            0x0B => 3,
            _ => throw new InvalidDataException($"Unsupported NCCH crypto key slot 0x{flags3:X2}."),
        };

        /// <summary>3DS KeyX/KeyY scrambling: rol128((rol128(keyX, 2) ^ keyY) + C, 87).</summary>
        internal static byte[] Scramble(byte[] keyX, byte[] keyY)
        {
            BigInteger kx = new BigInteger(keyX, isUnsigned: true, isBigEndian: true);
            BigInteger ky = new BigInteger(keyY, isUnsigned: true, isBigEndian: true);
            BigInteger value = ((Rol128(kx, 2) ^ ky) + ScrambleConstant) & Mask128;
            return ToBe16(Rol128(value, 87));
        }

        /// <summary>Decrypts the ticket's encrypted title key with the retail common key selected by keyId.</summary>
        internal static byte[] DecryptTitleKey(byte[] encryptedTitleKey, byte[] titleIdBe8, int keyId)
        {
            if (keyId < 0 || keyId >= CommonKeys.Length)
                throw new InvalidDataException($"Unsupported ticket common key index {keyId}.");
            return DecryptTitleKeyWith(encryptedTitleKey, titleIdBe8, CommonKeys[keyId]);
        }

        internal static byte[] DecryptTitleKeyWith(byte[] encryptedTitleKey, byte[] titleIdBe8, byte[] commonKey)
        {
            byte[] iv = new byte[16];
            Array.Copy(titleIdBe8, 0, iv, 0, 8);
            using Aes aes = Aes.Create();
            aes.Key = commonKey;
            return aes.DecryptCbc(encryptedTitleKey, iv, PaddingMode.None);
        }

        private static BigInteger Rol128(BigInteger v, int bits) => ((v << bits) | (v >> (128 - bits))) & Mask128;

        private static byte[] ToBe16(BigInteger value)
        {
            byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length == 16)
                return raw;
            byte[] result = new byte[16];
            if (raw.Length > 16)
                Array.Copy(raw, raw.Length - 16, result, 0, 16);
            else
                Array.Copy(raw, 0, result, 16 - raw.Length, raw.Length);
            return result;
        }
    }

    /// <summary>
    /// Seed database (9.6+ "NCCH seed crypto"). The retail seeddb is embedded as a resource (1681 titles),
    /// an external seeddb.bin next to pk3DS / the ROM overrides it, and unknown titles fall back to the
    /// Nintendo CDN ext_key endpoint (same as decrypt.exe).
    /// </summary>
    internal static class SeedDatabase
    {
        private const string EmbeddedResourceName = "pk3DS.Core.Resources.seeddb.bin";
        private static readonly Lazy<Dictionary<ulong, byte[]>> EmbeddedSeeds = new(LoadEmbedded);
        private static readonly object Gate = new();
        private static string _externalPath;
        private static Dictionary<ulong, byte[]> _externalSeeds;

        internal static byte[] GetSeed(ulong titleId, string containerPath)
        {
            Dictionary<ulong, byte[]> external = LoadExternal(containerPath);
            if (external != null && external.TryGetValue(titleId, out byte[] seed) && seed != null)
                return seed;
            if (EmbeddedSeeds.Value.TryGetValue(titleId, out seed) && seed != null)
                return seed;
            return FetchOnline(titleId);
        }

        internal static bool VerifySeed(byte[] seed, ulong titleId, uint seedcheck)
        {
            byte[] input = new byte[24];
            Array.Copy(seed, 0, input, 0, 16);
            for (int i = 0; i < 8; i++)
                input[16 + i] = (byte)(titleId >> (i * 8)); // title id little-endian
            byte[] hash = SHA256.HashData(input);
            uint check = (uint)((hash[0] << 24) | (hash[1] << 16) | (hash[2] << 8) | hash[3]);
            return check == seedcheck;
        }

        internal static byte[] DeriveKeyY(byte[] rawKeyY, byte[] seed)
        {
            byte[] input = new byte[32];
            Array.Copy(rawKeyY, 0, input, 0, 16);
            Array.Copy(seed, 0, input, 16, 16);
            return SHA256.HashData(input).AsSpan(0, 16).ToArray();
        }

        private static Dictionary<ulong, byte[]> LoadEmbedded()
        {
            try
            {
                using Stream stream = typeof(SeedDatabase).Assembly.GetManifestResourceStream(EmbeddedResourceName);
                if (stream == null)
                    return new Dictionary<ulong, byte[]>();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return Parse(ms.ToArray());
            }
            catch
            {
                return new Dictionary<ulong, byte[]>();
            }
        }

        private static Dictionary<ulong, byte[]> LoadExternal(string containerPath)
        {
            string hit = FindExternalSeedDb(containerPath);
            if (hit == null)
                return null;
            lock (Gate)
            {
                if (_externalPath == hit && _externalSeeds != null)
                    return _externalSeeds;
                try
                {
                    _externalSeeds = Parse(File.ReadAllBytes(hit));
                    _externalPath = hit;
                    return _externalSeeds;
                }
                catch
                {
                    return null;
                }
            }
        }

        private static string FindExternalSeedDb(string containerPath)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(containerPath))
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(containerPath));
                if (!string.IsNullOrEmpty(dir))
                {
                    candidates.Add(Path.Combine(dir, "seeddb.bin"));
                    string parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrEmpty(parent))
                        candidates.Add(Path.Combine(parent, "seeddb.bin"));
                }
            }
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "seeddb.bin"));
            candidates.Add(Path.Combine(Environment.CurrentDirectory, "seeddb.bin"));
            foreach (string c in candidates)
                if (File.Exists(c))
                    return c;
            return null;
        }

        internal static Dictionary<ulong, byte[]> Parse(byte[] data)
        {
            var seeds = new Dictionary<ulong, byte[]>();
            if (data == null || data.Length < 16)
                return seeds;
            uint count = BitConverter.ToUInt32(data, 0);
            int offset = 16;
            for (uint i = 0; i < count && offset + 32 <= data.Length; i++, offset += 32)
            {
                ulong titleId = BitConverter.ToUInt64(data, offset);
                byte[] seed = new byte[16];
                Array.Copy(data, offset + 8, seed, 0, 16);
                seeds[titleId] = seed;
            }
            return seeds;
        }

        private static byte[] FetchOnline(ulong titleId)
        {
            try
            {
                string id = titleId.ToString("x16");
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                for (int country = 12; country <= 18; country++)
                {
                    try
                    {
                        string url = $"https://kagiya-ctr.cdn.nintendo.net/title/0x{id}/ext_key?country={country}";
                        using var response = http.GetAsync(url).GetAwaiter().GetResult();
                        if (!response.IsSuccessStatusCode)
                            continue;
                        byte[] seed = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        if (seed.Length == 16)
                            return seed;
                    }
                    catch
                    {
                        // Network unreachable / blocked: stop retrying (avoid one timeout per country).
                        break;
                    }
                }
            }
            catch
            {
                // no network: fall through
            }
            return null;
        }
    }
}
