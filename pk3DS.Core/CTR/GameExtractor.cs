using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace pk3DS.Core.CTR
{
    /// <summary>
    /// Native extraction of CIA (.cia) and 3DS (.3ds/.cci, NCSD) images into a directory that pk3DS can
    /// open directly and rebuild (no external tools such as HackingToolkit/3dstool needed).
    ///
    /// Output layout (same names HackingToolkit3DS produces, so rebuild templates are found):
    ///   ExtractedExeFS/   code.bin, banner.bin, icon.bin, ...
    ///   ExtractedRomFS/   full RomFS directory tree
    ///   ExtractedManual/  (when present)   + HeaderNCCH1.bin
    ///   ExtractedDownloadPlay/ + HeaderNCCH2.bin, ExtractedN3DSUpdate/ + HeaderNCCH6.bin, ExtractedO3DSUpdate/ + HeaderNCCH7.bin
    ///   DecryptedExHeader.bin (0x800), HeaderNCCH0.bin, HeaderExeFS.bin, LogoLZ.bin, PlainRGN.bin
    ///
    /// Supported inputs:
    ///   * Decrypted (NoCrypto) contents                        -> plaintext
    ///   * Retail encrypted CIA contents (TMD type bit 0)       -> AES-CBC decrypted with the ticket title key
    ///   * Retail encrypted NCCH images (Flags[7] bit 0 clear)  -> AES-CTR decrypted with the retail key slots,
    ///     including extra NCCH crypto (Flags[3]), fixed crypto keys and 9.6+ seed crypto (seeddb / CDN)
    /// </summary>
    public static class GameExtractor
    {
        private const uint MediaUnit = 0x200;
        private const int SectionExHeader = 1; // NCCH AES-CTR section ids (1-based, as used by 3dstool/pk3DS)
        private const int SectionExeFs = 2;
        private const int SectionRomFs = 3;

        /// <summary>
        /// Extracts a CIA file. Contents are taken from the TMD content records and mapped to partitions by
        /// content index (0 = main, 1 = manual, 2 = download play, 6/7 = update data).
        /// </summary>
        public static bool ExtractCia(string ciaPath, string outputDirectory, RichTextBox TB_Progress = null, ProgressBar PB_Show = null)
        {
            if (!File.Exists(ciaPath))
                throw new FileNotFoundException("CIA file not found.", ciaPath);

            long fileLength = new FileInfo(ciaPath).Length;
            using var whole = new RangeReader(ciaPath, 0, fileLength);

            byte[] hdr = new byte[0x20];
            whole.ReadExactly(0, hdr, hdr.Length);
            uint headerSize = BitConverter.ToUInt32(hdr, 0x00);
            if (headerSize < 0x20 || headerSize > fileLength)
                throw new InvalidDataException("Not a CIA file (invalid header size).");
            uint certSize = BitConverter.ToUInt32(hdr, 0x08);
            uint tikSize = BitConverter.ToUInt32(hdr, 0x0C);
            uint tmdSize = BitConverter.ToUInt32(hdr, 0x10);
            ulong contentSize = BitConverter.ToUInt64(hdr, 0x18);

            long certOffset = Align64(headerSize);
            long tikOffset = Align64(certOffset + certSize);
            long tmdOffset = Align64(tikOffset + tikSize);
            long contentOffset = Align64(tmdOffset + tmdSize);

            if (tmdSize < 0xB04 || tmdOffset + tmdSize > fileLength)
                throw new InvalidDataException("CIA TMD is missing or truncated.");

            byte[] ticket = new byte[tikSize];
            whole.ReadExactly(tikOffset, ticket, ticket.Length);

            byte[] tmd = new byte[tmdSize];
            whole.ReadExactly(tmdOffset, tmd, tmd.Length);

            // TMD layout: 0x140 signature area, 0xC4 header, 64 x 0x24 content info records, then chunk records.
            int contentCount = (tmd[0x140 + 0x9E] << 8) | tmd[0x140 + 0x9F];
            if (contentCount <= 0)
                throw new InvalidDataException("CIA contains no contents.");

            Directory.CreateDirectory(outputDirectory);
            Log(TB_Progress, $"CIA contains {contentCount} content(s) (content size 0x{contentSize:X}).");

            byte[] titleKey = null;
            long cursor = 0;
            for (int i = 0; i < contentCount; i++)
            {
                int rec = 0xB04 + (i * 0x30);
                if (rec + 0x30 > tmd.Length)
                    throw new InvalidDataException("CIA TMD chunk table is truncated.");
                ushort index = ReadBE16(tmd, rec + 4);
                ushort flags = ReadBE16(tmd, rec + 6);
                ulong size = ReadBE64(tmd, rec + 8);

                if (size == 0)
                    continue;

                long offset = contentOffset + cursor;
                if (offset + (long)size > fileLength)
                    throw new InvalidDataException($"CIA content {index} is truncated.");

                bool contentEncrypted = (flags & 0x0001) != 0;
                Log(TB_Progress, $"Extracting content index {index} (0x{size:X} bytes){(contentEncrypted ? ", title-key encrypted" : string.Empty)}...");
                IByteReader content = new RangeReader(ciaPath, offset, (long)size);
                try
                {
                    if (contentEncrypted)
                    {
                        titleKey ??= ResolveTitleKey(ticket, ciaPath, offset, (long)size, index);
                        byte[] iv = new byte[16];
                        iv[0] = (byte)(index >> 8);
                        iv[1] = (byte)index;
                        content = new CbcReader(content, titleKey, iv);
                    }
                    ExtractNcchPartition(content, (long)size, ciaPath, outputDirectory, index, TB_Progress, PB_Show);
                }
                finally
                {
                    (content as IDisposable)?.Dispose();
                }
                cursor = Align64(cursor + (long)size);
            }

            Log(TB_Progress, "CIA extraction complete.");
            return true;
        }

        /// <summary>
        /// Extracts an NCSD image (.3ds / .cci). Partition 0 is the main CXI; partitions 1/2/6/7 are
        /// manual / download-play / update CFAs when present.
        /// </summary>
        public static bool Extract3ds(string romPath, string outputDirectory, RichTextBox TB_Progress = null, ProgressBar PB_Show = null)
        {
            if (!File.Exists(romPath))
                throw new FileNotFoundException("3DS/CCI file not found.", romPath);

            long fileLength = new FileInfo(romPath).Length;
            using var whole = new RangeReader(romPath, 0, fileLength);

            byte[] ncsd = new byte[0x200];
            whole.ReadExactly(0, ncsd, ncsd.Length);
            if (Encoding.ASCII.GetString(ncsd, 0x100, 4) != "NCSD")
                throw new InvalidDataException("Not a 3DS/CCI (NCSD) image.");

            Directory.CreateDirectory(outputDirectory);
            bool extractedAny = false;
            for (int i = 0; i < 8; i++)
            {
                uint offsetMu = BitConverter.ToUInt32(ncsd, 0x120 + (i * 8));
                uint sizeMu = BitConverter.ToUInt32(ncsd, 0x124 + (i * 8));
                if (sizeMu == 0)
                    continue;

                long offset = (long)offsetMu * MediaUnit;
                if (offset >= fileLength)
                    continue;
                long length = Math.Min((long)sizeMu * MediaUnit, fileLength - offset);
                if (length < MediaUnit)
                    continue;

                Log(TB_Progress, $"Extracting partition {i} (0x{length:X} bytes)...");
                using var content = new RangeReader(romPath, offset, length);
                ExtractNcchPartition(content, length, romPath, outputDirectory, i, TB_Progress, PB_Show);
                extractedAny = true;
            }

            if (!extractedAny)
                throw new InvalidDataException("NCSD image contains no partitions.");

            Log(TB_Progress, "3DS extraction complete.");
            return true;
        }

        private static void ExtractNcchPartition(IByteReader content, long length, string containerPath, string outputDirectory, int partitionIndex, RichTextBox TB_Progress, ProgressBar PB_Show)
        {
            byte[] header = new byte[0x200];
            content.ReadExactly(0, header, header.Length);
            if (Encoding.ASCII.GetString(header, 0x100, 4) != "NCCH")
                throw new InvalidDataException($"Partition {partitionIndex} is not an NCCH image (decryption failed or content is corrupted).");

            byte flags7 = header[0x18F];
            bool noCrypto = (flags7 & 0x04) != 0;
            bool encrypted = !noCrypto;
            bool fixedCrypto = encrypted && (flags7 & 0x01) != 0;
            bool seedCrypto = encrypted && (flags7 & 0x20) != 0;
            byte flags3 = header[0x18B];
            bool extraCrypto = encrypted && flags3 != 0;

            ulong titleId = BitConverter.ToUInt64(header, 0x108);
            uint exhSizeField = BitConverter.ToUInt32(header, 0x180);
            bool hasExheader = exhSizeField == 0x400;
            uint plainOffset = BitConverter.ToUInt32(header, 0x190);
            uint plainSize = BitConverter.ToUInt32(header, 0x194);
            uint logoOffset = BitConverter.ToUInt32(header, 0x198);
            uint logoSize = BitConverter.ToUInt32(header, 0x19C);
            uint exefsOffset = BitConverter.ToUInt32(header, 0x1A0);
            uint exefsSize = BitConverter.ToUInt32(header, 0x1A4);
            uint romfsOffset = BitConverter.ToUInt32(header, 0x1B0);
            uint romfsSize = BitConverter.ToUInt32(header, 0x1B4);

            // Keys for encrypted NCCH images (retail KeyX/KeyY scramble, fixed crypto keys, or 9.6+ seed crypto).
            byte[] exheaderKey = null, exefsStdKey = null, exefsExtraKey = null, romfsKey = null;
            if (encrypted)
            {
                byte[] rawKeyY = header.AsSpan(0, 16).ToArray();
                byte[] effectiveKeyY = rawKeyY;
                if (seedCrypto)
                {
                    byte[] seed = SeedDatabase.GetSeed(titleId, containerPath);
                    if (seed == null)
                        throw new InvalidDataException($"NCCH uses 9.6 seed crypto but no seed was found for title {titleId:X16}. Place seeddb.bin next to pk3DS or the ROM, or decrypt the ROM first.");
                    uint seedcheck = (uint)((header[0x114] << 24) | (header[0x115] << 16) | (header[0x116] << 8) | header[0x117]);
                    if (!SeedDatabase.VerifySeed(seed, titleId, seedcheck))
                        throw new InvalidDataException($"Seed check failed for title {titleId:X16} (wrong or outdated seeddb).");
                    effectiveKeyY = SeedDatabase.DeriveKeyY(rawKeyY, seed);
                }

                int extraIndex = RetailCrypto.GetKeySlotIndex(flags3);
                byte[] fixedKey = null;
                if (fixedCrypto)
                    fixedKey = (header[0x10B] & 0x10) != 0 ? RetailCrypto.FixedSystemKey : new byte[16];

                // Standard key (slot 0x2C + raw KeyY) covers ExHeader and ExeFS; the "extra" key
                // (Flags[3] slot + seed-derived KeyY when seed crypto is used) covers the rest of ExeFS and RomFS.
                exheaderKey = fixedCrypto ? fixedKey : RetailCrypto.Scramble(RetailCrypto.NcchKeyX[0], rawKeyY);
                exefsStdKey = fixedCrypto ? fixedKey : RetailCrypto.Scramble(RetailCrypto.NcchKeyX[0], rawKeyY);
                exefsExtraKey = extraCrypto ? RetailCrypto.Scramble(RetailCrypto.NcchKeyX[extraIndex], effectiveKeyY) : exefsStdKey;
                romfsKey = fixedCrypto ? fixedKey : RetailCrypto.Scramble(RetailCrypto.NcchKeyX[extraIndex], effectiveKeyY);
            }

            // NCCH header template for the rebuild step (HeaderNCCH0.bin / HeaderNCCH1.bin / ...).
            File.WriteAllBytes(Path.Combine(outputDirectory, $"HeaderNCCH{partitionIndex}.bin"), header);

            byte[] counterExHeader = NcchCounter(header, SectionExHeader);
            byte[] counterExeFs = NcchCounter(header, SectionExeFs);
            byte[] counterRomFs = NcchCounter(header, SectionRomFs);

            // Extended header (0x400) + access descriptor (0x400) = 0x800, AES-CTR encrypted.
            if (hasExheader)
            {
                IByteReader r = new SliceReader(content, 0x200, 0x800);
                if (encrypted)
                    r = new CtrReader(r, exheaderKey, counterExHeader);
                byte[] exh = new byte[0x800];
                r.ReadExactly(0, exh, exh.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "DecryptedExHeader.bin"), exh);
            }

            // Logo and Plain regions are never NCCH-encrypted (they may still sit inside an encrypted CIA content).
            if (logoSize > 0)
            {
                byte[] logo = new byte[(long)logoSize * MediaUnit];
                content.ReadExactly((long)logoOffset * MediaUnit, logo, logo.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "LogoLZ.bin"), logo);
            }
            if (plainSize > 0)
            {
                byte[] plain = new byte[(long)plainSize * MediaUnit];
                content.ReadExactly((long)plainOffset * MediaUnit, plain, plain.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "PlainRGN.bin"), plain);
            }

            // ExeFS
            if (exefsSize > 0)
            {
                long exefsLength = (long)exefsSize * MediaUnit;
                IByteReader exefs = new SliceReader(content, (long)exefsOffset * MediaUnit, exefsLength);
                byte[] super = new byte[0x200];
                if (encrypted)
                    new CtrReader(exefs, exefsStdKey, counterExeFs).ReadExactly(0, super, super.Length);
                else
                    exefs.ReadExactly(0, super, super.Length);
                if (partitionIndex == 0)
                    File.WriteAllBytes(Path.Combine(outputDirectory, "HeaderExeFS.bin"), super);

                string exefsDir = Path.Combine(outputDirectory, partitionIndex == 0 ? "ExtractedExeFS" : PartitionDirectoryName(partitionIndex) + "_ExeFS");
                Directory.CreateDirectory(exefsDir);
                for (int s = 0; s < 8; s++)
                {
                    string name = Encoding.ASCII.GetString(super, s * 0x10, 8).TrimEnd('\0');
                    if (name.Length == 0)
                        continue;
                    uint secOffset = BitConverter.ToUInt32(super, (s * 0x10) + 8);
                    uint secSize = BitConverter.ToUInt32(super, (s * 0x10) + 12);
                    if (secSize == 0)
                        continue;
                    if (0x200L + secOffset + secSize > exefsLength)
                        throw new InvalidDataException($"ExeFS section '{name}' is out of bounds.");
                    IByteReader secView = new SliceReader(exefs, 0x200L + secOffset, secSize);
                    IByteReader secReader = secView;
                    if (encrypted)
                    {
                        // Under "extra crypto" the icon and banner sections stay on the standard key while the
                        // rest of ExeFS uses the extra key (matching decrypt.py / 3DS firmware).
                        bool standardSection = name == "icon" || name == "banner";
                        byte[] key = extraCrypto && !standardSection ? exefsExtraKey : exefsStdKey;
                        byte[] ctr = AddToCounter(counterExeFs, (0x200L + secOffset) / 16);
                        secReader = new CtrReader(secView, key, ctr);
                    }
                    byte[] data = new byte[secSize];
                    secReader.ReadExactly(0, data, data.Length);
                    string fileName = name == ".code" ? "code.bin" : name + ".bin";
                    File.WriteAllBytes(Path.Combine(exefsDir, fileName), data);
                    Log(TB_Progress, $"  ExeFS section {name} ({secSize} bytes)");
                }
            }

            // RomFS
            if (romfsSize > 0)
            {
                long romfsLength = (long)romfsSize * MediaUnit;
                string romfsDir = Path.Combine(outputDirectory, partitionIndex == 0 ? "ExtractedRomFS" : PartitionDirectoryName(partitionIndex));
                Log(TB_Progress, $"Extracting RomFS ({Path.GetFileName(romfsDir)}, 0x{romfsLength:X} bytes)...");
                IByteReader romfs = new SliceReader(content, (long)romfsOffset * MediaUnit, romfsLength);
                if (encrypted)
                    romfs = new CtrReader(romfs, romfsKey, counterRomFs);
                RomFS.ExtractRomFSFromSource((off, buf, cnt) => romfs.Read(off, buf, cnt), romfs.Length, romfsDir, TB_Progress, PB_Show);
            }
        }

        /// <summary>
        /// Derives the CIA content title key from the ticket (KeyId selects one of the retail common keys,
        /// with the legacy common key tried as a fallback for KeyId 0). The candidate key is validated by
        /// decrypting the first block of the content and checking for the "NCCH" magic.
        /// </summary>
        private static byte[] ResolveTitleKey(byte[] ticket, string ciaPath, long contentOffset, long contentSize, ushort contentIndex)
        {
            if (ticket == null || ticket.Length < 0x350)
                throw new InvalidDataException("CIA ticket is missing or too short to hold a title key.");
            int keyId = ticket[0x1F1];
            byte[] encryptedKey = ticket.AsSpan(0x1BF, 16).ToArray();
            byte[] titleIdBe = ticket.AsSpan(0x1DC, 8).ToArray();
            byte[] iv = new byte[16];
            iv[0] = (byte)(contentIndex >> 8);
            iv[1] = (byte)contentIndex;

            var candidates = new System.Collections.Generic.List<byte[]>();
            if (keyId >= 0 && keyId < RetailCrypto.CommonKeys.Length)
                candidates.Add(RetailCrypto.CommonKeys[keyId]);
            if (keyId == 0)
                candidates.Add(RetailCrypto.LegacyCommonKey);

            foreach (byte[] commonKey in candidates)
            {
                byte[] titleKey = RetailCrypto.DecryptTitleKeyWith(encryptedKey, titleIdBe, commonKey);
                using var raw = new RangeReader(ciaPath, contentOffset, Math.Min(contentSize, 0x200));
                using var cbc = new CbcReader(raw, titleKey, iv);
                byte[] test = new byte[0x200];
                int got = cbc.Read(0, test, test.Length);
                if (got >= 0x104 && test[0x100] == 'N' && test[0x101] == 'C' && test[0x102] == 'C' && test[0x103] == 'H')
                    return titleKey;
            }

            throw new InvalidDataException("Failed to decrypt the CIA title key (unsupported common key index or not a valid CIA).");
        }

        /// <summary>
        /// Builds the 16-byte AES-CTR counter for an NCCH section:
        /// format 0/2: BE64(programId) || sectionType || 7 zero bytes; format 1 uses the legacy layout.
        /// </summary>
        private static byte[] NcchCounter(byte[] header, int sectionType)
        {
            byte[] ctr = new byte[16];
            if (header[0x112] == 1)
            {
                // Legacy NCCH (pre-2011): title id bytes as stored, section offset in the last four bytes.
                Array.Copy(header, 0x108, ctr, 0, 8);
                uint offset = sectionType == SectionExHeader ? 0x200u
                    : sectionType == SectionExeFs ? BitConverter.ToUInt32(header, 0x1A0) * MediaUnit
                    : BitConverter.ToUInt32(header, 0x1B0) * MediaUnit;
                ctr[12] = (byte)(offset >> 24);
                ctr[13] = (byte)(offset >> 16);
                ctr[14] = (byte)(offset >> 8);
                ctr[15] = (byte)offset;
            }
            else
            {
                ulong programId = BitConverter.ToUInt64(header, 0x118);
                for (int i = 0; i < 8; i++)
                    ctr[i] = (byte)(programId >> ((7 - i) * 8));
                ctr[8] = (byte)sectionType;
            }
            return ctr;
        }

        private static byte[] AddToCounter(byte[] counter, long blocks)
        {
            byte[] result = (byte[])counter.Clone();
            AddBlocks(result, (ulong)blocks);
            return result;
        }

        internal static void AddBlocks(byte[] counter, ulong blocks)
        {
            ulong carry = blocks;
            for (int i = 15; i >= 0 && carry > 0; i--)
            {
                ulong sum = counter[i] + (carry & 0xFF);
                counter[i] = (byte)sum;
                carry = (carry >> 8) + (sum >> 8);
            }
        }

        internal static void IncrementCounter(byte[] counter)
        {
            for (int i = 15; i >= 0; i--)
            {
                if (++counter[i] != 0)
                    return;
            }
        }

        private static string PartitionDirectoryName(int index) => index switch
        {
            1 => "ExtractedManual",
            2 => "ExtractedDownloadPlay",
            6 => "ExtractedN3DSUpdate",
            7 => "ExtractedO3DSUpdate",
            _ => $"ExtractedPartition{index}",
        };

        private static long Align64(long value) => (value + 0x3F) & ~0x3FL;

        private static ushort ReadBE16(byte[] data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);

        private static ulong ReadBE64(byte[] data, int offset)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++)
                v = (v << 8) | data[offset + i];
            return v;
        }

        private static void Log(RichTextBox TB, string message)
        {
            if (TB != null)
                CTRUtil.UpdateTB(TB, message);
        }

        /// <summary>Random-access reader for a byte range inside a file.</summary>
        internal interface IByteReader
        {
            long Length { get; }
            int Read(long offset, byte[] buffer, int count);
        }

        internal sealed class SliceReader : IByteReader
        {
            private readonly IByteReader _inner;
            private readonly long _offset;
            private readonly long _length;

            public SliceReader(IByteReader inner, long offset, long length)
            {
                if (offset < 0 || length < 0 || offset + length > inner.Length)
                    throw new ArgumentOutOfRangeException(nameof(length), "Slice is outside of the source range.");
                _inner = inner;
                _offset = offset;
                _length = length;
            }

            public long Length => _length;

            public int Read(long offset, byte[] buffer, int count)
            {
                if (count <= 0 || offset < 0 || offset >= _length)
                    return 0;
                int want = (int)Math.Min(count, _length - offset);
                return _inner.Read(_offset + offset, buffer, want);
            }
        }

        internal sealed class RangeReader : IByteReader, IDisposable
        {
            private readonly FileStream _stream;
            private readonly long _baseOffset;
            private readonly long _length;
            private readonly object _gate = new object();

            public RangeReader(string path, long offset, long length)
            {
                _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0x100000);
                _baseOffset = offset;
                _length = length;
            }

            public long Length => _length;

            public int Read(long offset, byte[] buffer, int count)
            {
                if (count <= 0 || offset < 0 || offset >= _length)
                    return 0;
                int want = (int)Math.Min(count, _length - offset);
                lock (_gate)
                {
                    _stream.Seek(_baseOffset + offset, SeekOrigin.Begin);
                    int total = 0;
                    while (total < want)
                    {
                        int n = _stream.Read(buffer, total, want - total);
                        if (n <= 0)
                            break;
                        total += n;
                    }
                    return total;
                }
            }

            public void Dispose() => _stream.Dispose();
        }

        /// <summary>
        /// AES-128-CBC decrypting view (used for title-key encrypted CIA contents, IV = content index).
        /// The IV chain is reconstructed from the previous ciphertext block, so reads may start anywhere.
        /// </summary>
        internal sealed class CbcReader : IByteReader, IDisposable
        {
            private readonly IByteReader _inner;
            private readonly Aes _aes;
            private readonly byte[] _iv;

            public CbcReader(IByteReader inner, byte[] key, byte[] iv)
            {
                _inner = inner;
                _iv = (byte[])iv.Clone();
                _aes = Aes.Create();
                _aes.Key = key;
            }

            public long Length => _inner.Length;

            public int Read(long offset, byte[] buffer, int count)
            {
                if (count <= 0 || offset < 0 || offset >= _inner.Length)
                    return 0;
                int want = (int)Math.Min(count, _inner.Length - offset);
                long aligned = offset & ~0xFL;
                int lead = (int)(offset - aligned);
                int need = lead + want;
                int alignedTotal = (need + 0xF) & ~0xF;
                long available = _inner.Length - aligned;
                int decLen = (int)Math.Min(alignedTotal, available & ~0xFL);
                if (decLen <= lead)
                    return 0;

                byte[] cipher = new byte[decLen];
                _inner.ReadExactly(aligned, cipher, decLen);
                byte[] prev = new byte[16];
                if (aligned == 0)
                    Array.Copy(_iv, 0, prev, 0, 16);
                else
                    _inner.ReadExactly(aligned - 16, prev, 16);
                byte[] plain = _aes.DecryptCbc(cipher, prev, PaddingMode.None);
                int usable = Math.Min(want, decLen - lead);
                Array.Copy(plain, lead, buffer, 0, usable);
                return usable;
            }

            public void Dispose()
            {
                _aes.Dispose();
                (_inner as IDisposable)?.Dispose();
            }
        }

        /// <summary>
        /// AES-128-CTR decrypting view over an NCCH section. The 128-bit big-endian counter starts at
        /// <paramref name="initialCounter"/>; reads at any offset add the block index to it.
        /// </summary>
        internal sealed class CtrReader : IByteReader
        {
            private const int CounterChunk = 0x10000; // 4096 counter blocks per AES call
            private readonly IByteReader _inner;
            private readonly byte[] _initialCounter;
            private readonly Aes _aes;
            private readonly byte[] _counterBuffer = new byte[CounterChunk];
            private readonly byte[] _keyStream = new byte[CounterChunk];

            public CtrReader(IByteReader inner, byte[] key, byte[] initialCounter)
            {
                _inner = inner;
                _initialCounter = (byte[])initialCounter.Clone();
                _aes = Aes.Create();
                _aes.Key = key;
                _aes.Mode = CipherMode.ECB;
                _aes.Padding = PaddingMode.None;
            }

            public long Length => _inner.Length;

            public int Read(long offset, byte[] buffer, int count)
            {
                if (count <= 0 || offset < 0 || offset >= _inner.Length)
                    return 0;
                int want = (int)Math.Min(count, _inner.Length - offset);
                long aligned = offset & ~0xFL;
                int lead = (int)(offset - aligned);
                int need = lead + want;
                int alignedTotal = (need + 0xF) & ~0xF;
                byte[] data = new byte[alignedTotal];
                int got = _inner.Read(aligned, data, alignedTotal);
                if (got <= lead)
                    return 0;
                if (got < alignedTotal)
                    Array.Clear(data, got, alignedTotal - got);

                byte[] counter = (byte[])_initialCounter.Clone();
                AddBlocks(counter, (ulong)(aligned / 16));
                for (int done = 0; done < alignedTotal;)
                {
                    int n = Math.Min(CounterChunk, alignedTotal - done);
                    for (int off = 0; off < n; off += 16)
                    {
                        Array.Copy(counter, 0, _counterBuffer, off, 16);
                        IncrementCounter(counter);
                    }
                    _aes.EncryptEcb(_counterBuffer.AsSpan(0, n), _keyStream.AsSpan(0, n), PaddingMode.None);
                    for (int i = 0; i < n; i++)
                        data[done + i] ^= _keyStream[i];
                    done += n;
                }

                int usable = Math.Min(want, got - lead);
                Array.Copy(data, lead, buffer, 0, usable);
                return usable;
            }
        }
    }

    internal static class GameExtractorByteReaderExtensions
    {
        public static void ReadExactly(this GameExtractor.IByteReader reader, long offset, byte[] buffer, int count)
        {
            if (count == 0)
                return;
            int got = reader.Read(offset, buffer, count);
            if (got == count)
                return;
            // Slow path for partial reads (reader reached its end): fill the remainder via a temp buffer.
            int total = got;
            while (total < count)
            {
                byte[] tmp = new byte[count - total];
                int n = reader.Read(offset + total, tmp, tmp.Length);
                if (n <= 0)
                    break;
                Array.Copy(tmp, 0, buffer, total, n);
                total += n;
            }
            if (total != count)
                throw new EndOfStreamException($"Unexpected end of data at 0x{offset:X} (wanted {count}, got {total}).");
        }
    }
}
