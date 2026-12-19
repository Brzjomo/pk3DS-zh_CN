using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace pk3DS.Core.CTR
{
    /// <summary>
    /// Native extraction of decrypted CIA (.cia) and 3DS (.3ds/.cci, NCSD) images into a directory
    /// that pk3DS can open directly and rebuild (no external tools such as HackingToolkit/3dstool needed).
    ///
    /// Output layout (same names HackingToolkit3DS produces, so rebuild templates are found):
    ///   ExtractedExeFS/   code.bin, banner.bin, icon.bin, ...
    ///   ExtractedRomFS/   full RomFS directory tree
    ///   ExtractedManual/  (when present)   + HeaderNCCH1.bin
    ///   ExtractedDownloadPlay/ + HeaderNCCH2.bin, ExtractedN3DSUpdate/ + HeaderNCCH6.bin, ExtractedO3DSUpdate/ + HeaderNCCH7.bin
    ///   DecryptedExHeader.bin (0x800), HeaderNCCH0.bin, HeaderExeFS.bin, LogoLZ.bin, PlainRGN.bin
    ///
    /// Supported NCCH encryption:
    ///   * NoCrypto (Flags[7] &amp; 4)                         -> plaintext, used by decrypted ROMs and CIAs
    ///   * FixedCryptoKey with the zero key (Flags[7] &amp; 1)  -> AES-CTR decrypted on the fly (older pk3DS builds)
    /// Console-key encrypted ROMs (retail dumps) must be decrypted first (e.g. with "Batch CIA 3DS Decryptor").
    /// </summary>
    public static class GameExtractor
    {
        private const uint MediaUnit = 0x200;
        private const int SectionExHeader = 1; // NCCH AES-CTR section ids (1-based, as used by 3dstool/pk3DS)
        private const int SectionExeFs = 2;
        private const int SectionRomFs = 3;

        /// <summary>
        /// Extracts a (decrypted) CIA file. Contents are taken from the TMD content records and mapped to
        /// partitions by content index (0 = main, 1 = manual, 2 = download play, 6/7 = update data).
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

            byte[] tmd = new byte[tmdSize];
            whole.ReadExactly(tmdOffset, tmd, tmd.Length);

            // TMD layout: 0x140 signature area, 0xC4 header, 64 x 0x24 content info records, then chunk records.
            int contentCount = (tmd[0x140 + 0x9E] << 8) | tmd[0x140 + 0x9F];
            if (contentCount <= 0)
                throw new InvalidDataException("CIA contains no contents.");

            Directory.CreateDirectory(outputDirectory);
            Log(TB_Progress, $"CIA contains {contentCount} content(s) (content size 0x{contentSize:X}).");

            long cursor = 0;
            for (int i = 0; i < contentCount; i++)
            {
                int rec = 0xB04 + (i * 0x30);
                if (rec + 0x30 > tmd.Length)
                    throw new InvalidDataException("CIA TMD chunk table is truncated.");
                ushort index = ReadBE16(tmd, rec + 4);
                ushort flags = ReadBE16(tmd, rec + 6);
                ulong size = ReadBE64(tmd, rec + 8);

                if ((flags & 0x0001) != 0)
                    throw new InvalidDataException("CIA content is title-key encrypted; decrypt the CIA first (e.g. with Batch CIA 3DS Decryptor).");
                if (size == 0)
                    continue;

                long offset = contentOffset + cursor;
                if (offset + (long)size > fileLength)
                    throw new InvalidDataException($"CIA content {index} is truncated.");

                Log(TB_Progress, $"Extracting content index {index} (0x{size:X} bytes)...");
                ExtractNcchPartition(ciaPath, offset, (long)size, outputDirectory, index, TB_Progress, PB_Show);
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
                ExtractNcchPartition(romPath, offset, length, outputDirectory, i, TB_Progress, PB_Show);
                extractedAny = true;
            }

            if (!extractedAny)
                throw new InvalidDataException("NCSD image contains no partitions.");

            Log(TB_Progress, "3DS extraction complete.");
            return true;
        }

        private static void ExtractNcchPartition(string containerPath, long baseOffset, long length, string outputDirectory, int partitionIndex, RichTextBox TB_Progress, ProgressBar PB_Show)
        {
            using var part = new RangeReader(containerPath, baseOffset, length);
            byte[] header = new byte[0x200];
            part.ReadExactly(0, header, header.Length);
            if (Encoding.ASCII.GetString(header, 0x100, 4) != "NCCH")
                throw new InvalidDataException($"Partition {partitionIndex} is not an NCCH image.");

            byte flags7 = header[0x18F];
            bool noCrypto = (flags7 & 0x04) != 0;
            bool fixedCrypto = !noCrypto && (flags7 & 0x01) != 0;
            if (!noCrypto && !fixedCrypto)
                throw new InvalidDataException("NCCH is encrypted with console-specific keys; decrypt the ROM first (e.g. with Batch CIA 3DS Decryptor).");

            ulong programId = BitConverter.ToUInt64(header, 0x118);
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

            // NCCH header template for the rebuild step (HeaderNCCH0.bin / HeaderNCCH1.bin / ...).
            File.WriteAllBytes(Path.Combine(outputDirectory, $"HeaderNCCH{partitionIndex}.bin"), header);

            // Extended header (0x400) + access descriptor (0x400) = 0x800, AES-CTR encrypted (section id 1).
            if (hasExheader)
            {
                byte[] exh = new byte[0x800];
                using (var r = OpenSectionReader(containerPath, baseOffset + 0x200, exh.Length, fixedCrypto, programId, SectionExHeader))
                    r.ReadExactly(0, exh, exh.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "DecryptedExHeader.bin"), exh);
            }

            // Logo region (never encrypted)
            if (logoSize > 0)
            {
                byte[] logo = new byte[(long)logoSize * MediaUnit];
                part.ReadExactly((long)logoOffset * MediaUnit, logo, logo.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "LogoLZ.bin"), logo);
            }

            // Plain region (never encrypted)
            if (plainSize > 0)
            {
                byte[] plain = new byte[(long)plainSize * MediaUnit];
                part.ReadExactly((long)plainOffset * MediaUnit, plain, plain.Length);
                File.WriteAllBytes(Path.Combine(outputDirectory, "PlainRGN.bin"), plain);
            }

            // ExeFS (section id 2)
            if (exefsSize > 0)
            {
                long exefsLength = (long)exefsSize * MediaUnit;
                using var exefsReader = OpenSectionReader(containerPath, baseOffset + (long)exefsOffset * MediaUnit, exefsLength, fixedCrypto, programId, SectionExeFs);
                byte[] super = new byte[0x200];
                exefsReader.ReadExactly(0, super, super.Length);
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
                    byte[] data = new byte[secSize];
                    exefsReader.ReadExactly(0x200 + secOffset, data, data.Length);
                    string fileName = name == ".code" ? "code.bin" : name + ".bin";
                    File.WriteAllBytes(Path.Combine(exefsDir, fileName), data);
                    Log(TB_Progress, $"  ExeFS section {name} ({secSize} bytes)");
                }
            }

            // RomFS (section id 3)
            if (romfsSize > 0)
            {
                long romfsLength = (long)romfsSize * MediaUnit;
                string romfsDir = Path.Combine(outputDirectory, partitionIndex == 0 ? "ExtractedRomFS" : PartitionDirectoryName(partitionIndex));
                Log(TB_Progress, $"Extracting RomFS ({Path.GetFileName(romfsDir)}, 0x{romfsLength:X} bytes)...");
                using var romfsReader = OpenSectionReader(containerPath, baseOffset + (long)romfsOffset * MediaUnit, romfsLength, fixedCrypto, programId, SectionRomFs);
                RomFS.ExtractRomFSFromSource((off, buf, cnt) => romfsReader.Read(off, buf, cnt), romfsReader.Length, romfsDir, TB_Progress, PB_Show);
            }
        }

        private static IByteReader OpenSectionReader(string containerPath, long absoluteOffset, long length, bool fixedCrypto, ulong programId, int sectionId)
        {
            var range = new RangeReader(containerPath, absoluteOffset, length);
            if (!fixedCrypto)
                return range;
            return new FixedCryptoReader(range, programId, sectionId);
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
        internal interface IByteReader : IDisposable
        {
            long Length { get; }
            int Read(long offset, byte[] buffer, int count);
        }

        internal sealed class RangeReader : IByteReader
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
        /// AES-CTR decrypting view over an NCCH section using the FixedCryptoKey (all-zero key, zero keyY).
        /// Counter = BE64(programId) || BE64((sectionId << 56) + blockIndex), matching 3dstool/pk3DS.
        /// </summary>
        internal sealed class FixedCryptoReader : IByteReader
        {
            private const int CounterChunk = 0x10000; // 4096 counter blocks per AES call
            private readonly IByteReader _inner;
            private readonly ulong _programId;
            private readonly int _sectionId;
            private readonly Aes _aes;
            private readonly byte[] _counterBuffer = new byte[CounterChunk];
            private readonly byte[] _keyStream = new byte[CounterChunk];
            private readonly byte[] _programIdBytes = new byte[8];

            public FixedCryptoReader(IByteReader inner, ulong programId, int sectionId)
            {
                _inner = inner;
                _programId = programId;
                _sectionId = sectionId;
                for (int i = 0; i < 8; i++)
                    _programIdBytes[i] = (byte)(programId >> ((7 - i) * 8));
                _aes = Aes.Create();
                _aes.Key = new byte[16];
                _aes.Mode = CipherMode.ECB;
                _aes.Padding = PaddingMode.None;
            }

            public long Length => _inner.Length;

            public int Read(long offset, byte[] buffer, int count)
            {
                if (count <= 0 || offset < 0 || offset >= _inner.Length)
                    return 0;
                int want = (int)Math.Min(count, _inner.Length - offset);
                long alignedOffset = offset & ~0xFL;
                int lead = (int)(offset - alignedOffset);
                int need = lead + want;
                int alignedTotal = (need + 0xF) & ~0xF;
                byte[] cipher = new byte[alignedTotal];
                int got = _inner.Read(alignedOffset, cipher, alignedTotal);
                if (got <= lead)
                    return 0;
                if (got < alignedTotal)
                    Array.Clear(cipher, got, alignedTotal - got);

                ulong baseCounter = ((ulong)_sectionId << 56) + (ulong)(alignedOffset / 16);
                for (int done = 0; done < alignedTotal;)
                {
                    int n = Math.Min(CounterChunk, alignedTotal - done);
                    for (int off = 0; off < n; off += 16)
                    {
                        ulong counter = baseCounter + (ulong)((done + off) / 16);
                        Array.Copy(_programIdBytes, 0, _counterBuffer, off, 8);
                        for (int i = 0; i < 8; i++)
                            _counterBuffer[off + 8 + i] = (byte)(counter >> ((7 - i) * 8));
                    }
                    _aes.EncryptEcb(_counterBuffer.AsSpan(0, n), _keyStream.AsSpan(0, n), PaddingMode.None);
                    for (int i = 0; i < n; i++)
                        cipher[done + i] ^= _keyStream[i];
                    done += n;
                }

                int usable = Math.Min(want, got - lead);
                Array.Copy(cipher, lead, buffer, 0, usable);
                return usable;
            }

            public void Dispose()
            {
                _aes.Dispose();
                _inner.Dispose();
            }
        }
    }

    internal static class ByteReaderExtensions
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
