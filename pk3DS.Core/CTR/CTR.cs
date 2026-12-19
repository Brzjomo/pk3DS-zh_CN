using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using pk3DS.Core.Properties;

namespace pk3DS.Core.CTR
{
    public static class CTRUtil
    {
        internal const uint MEDIA_UNIT_SIZE = 0x200;

        // Main wrapper that assembles the ROM based on the following specifications:
        public static bool BuildROM(bool Card2, string LOGO_NAME,
            string EXEFS_PATH, string ROMFS_PATH, string EXHEADER_PATH,
            string SERIAL_TEXT, string SAVE_PATH,
            bool trimmed = false, ProgressBar PB_Show = null, RichTextBox TB_Progress = null)
        {
            PB_Show ??= new ProgressBar();
            TB_Progress ??= new RichTextBox();

            // Sanity check the input files.
            if (!
                ((File.Exists(EXEFS_PATH) || Directory.Exists(EXEFS_PATH))
                && (File.Exists(ROMFS_PATH) || Directory.Exists(ROMFS_PATH))
                && File.Exists(EXHEADER_PATH)))
            {
                return false;
            }

            // Remember where the original game assets (header template, logo, plain region) live
            // before EXEFS_PATH/ROMFS_PATH get replaced by temporary output files.
            string[] assetDirs = GetAssetDirs(EXEFS_PATH, ROMFS_PATH, EXHEADER_PATH);

            // If ExeFS and RomFS are not built, build.
            if (!File.Exists(EXEFS_PATH) && Directory.Exists(EXEFS_PATH))
                ExeFS.PackExeFS(Directory.GetFiles(EXEFS_PATH), EXEFS_PATH = "exefs.bin");
            if (!File.Exists(ROMFS_PATH) && Directory.Exists(ROMFS_PATH))
                RomFS.BuildRomFS(ROMFS_PATH, ROMFS_PATH = "romfs.bin", TB_Progress, PB_Show);

            NCCH NCCH = SetNCCH(EXEFS_PATH, ROMFS_PATH, EXHEADER_PATH, SERIAL_TEXT, LOGO_NAME, TB_Progress, assetDirs);
            NCSD NCSD = SetNCSD(NCCH, Card2, TB_Progress);
            try
            {
                return WriteROM(NCSD, SAVE_PATH, trimmed, PB_Show, TB_Progress);
            }
            catch (IOException ex)
            {
                UpdateTB(TB_Progress, "错误: " + ex.Message);
                return false;
            }
        }

        // Sub methods that drive the operation
        internal static NCCH SetNCCH(string EXEFS_PATH, string ROMFS_PATH, string EXHEADER_PATH, string TB_Serial, string LOGO_NAME, RichTextBox TB_Progress = null, string[] assetDirs = null)
        {
            TB_Progress ??= new RichTextBox();
            assetDirs ??= GetAssetDirs(EXEFS_PATH, ROMFS_PATH, EXHEADER_PATH);

            UpdateTB(TB_Progress, "Creating NCCH...");
            UpdateTB(TB_Progress, "Adding Exheader...");
            NCCH NCCH = new NCCH
            {
                Exheader = new Exheader(EXHEADER_PATH),
                plainregion = Array.Empty<byte>()
            };

            // Plain Region: prefer the extracted original (PlainRGN.bin / plain.bin); fall back to embedded data.
            byte[] plain = LoadAsset(assetDirs, "PlainRGN.bin", "plain.bin");
            if (plain != null)
            {
                NCCH.plainregion = plain;
            }
            else if (NCCH.Exheader.IsSupported())
            {
                UpdateTB(TB_Progress, "Detected Pokemon Game. Adding Plain Region...");
                if (NCCH.Exheader.IsXY())
                    NCCH.plainregion = Resources.XY;
                else if (NCCH.Exheader.IsORAS())
                    NCCH.plainregion = Resources.ORAS;
                else if (NCCH.Exheader.IsSM())
                    NCCH.plainregion = Resources.SuMo;
                else if (NCCH.Exheader.IsUSUM())
                    NCCH.plainregion = Resources.USUM;
            }

            // Logo: prefer the extracted original (LogoLZ.bin / logo.bcma.lz); fall back to embedded logo.
            byte[] logo = LoadAsset(assetDirs, "LogoLZ.bin", "logo.bcma.lz");
            if (logo == null)
                logo = (byte[])Resources.ResourceManager.GetObject(LOGO_NAME);
            if (logo == null)
                logo = Array.Empty<byte>();
            // The logo region is stored padded to a media unit (and hashed over the padded region).
            int logoPaddedLen = (int)Align((ulong)logo.Length, MEDIA_UNIT_SIZE);
            byte[] logoPadded = new byte[logoPaddedLen];
            Array.Copy(logo, 0, logoPadded, 0, logo.Length);
            NCCH.logo = logoPadded;

            UpdateTB(TB_Progress, "Adding ExeFS...");
            NCCH.ExeFS = new ExeFS(EXEFS_PATH);
            UpdateTB(TB_Progress, "Adding RomFS...");
            NCCH.RomFS = new RomFS(ROMFS_PATH);

            // Start from the original NCCH header as a template when available (HackingToolkit keeps it
            // untouched apart from the dynamic fields, including the maker code and header signature).
            byte[] templateHeader = LoadAsset(assetDirs, "HeaderNCCH0.bin", "ncchheader.bin");
            if (templateHeader != null)
            {
                NCCH.Header = new NCCH.NCCHHeader();
                NCCH.Header.BuildHeaderFromBytes(templateHeader);
                NCCH.KeepHeaderSignature = true;
            }
            else
            {
                NCCH.Header = new NCCH.NCCHHeader { Signature = Enumerable.Repeat((byte)0xFF, 0x100).ToArray(), Magic = 0x4843434E };
                NCCH.Header.MakerCode = 0x3030; // "00", same as retail Pokemon titles
                NCCH.Header.FormatVersion = 0x2; //Default
            }

            UpdateTB(TB_Progress, "Assembling NCCH Header...");
            ulong Len = 0x200; // NCCH Signature + NCCH Header
            NCCH.Header.Magic = 0x4843434E;
            NCCH.Header.TitleId = NCCH.Header.ProgramId = NCCH.Exheader.TitleID;
            NCCH.Header.ProductCode = Encoding.ASCII.GetBytes(TB_Serial ?? string.Empty);
            Array.Resize(ref NCCH.Header.ProductCode, 0x10);
            NCCH.Header.ExheaderHash = NCCH.Exheader.GetSuperBlockHash();
            // Extended header size is stored in BYTES (0x400) per the NCCH format / 3dstool, not in media units.
            NCCH.Header.ExheaderSize = 0x400;
            uint exheaderLen = (uint)(NCCH.Exheader.Data.Length + NCCH.Exheader.AccessDescriptor.Length);
            Len += exheaderLen;
            NCCH.Header.Flags = new byte[0x8];
            //FLAGS
            NCCH.Header.Flags[3] = 0; // Crypto: 0 = <7.x, 1=7.x;
            NCCH.Header.Flags[4] = 1; // Content Platform: 1 = CTR;
            NCCH.Header.Flags[5] = 0x3; // Content Type Bitflags: 1=Data, 2=Executable, 4=SysUpdate, 8=Manual, 0x10=Trial;
            NCCH.Header.Flags[6] = 0; // MEDIA_UNIT_SIZE = 0x200*Math.Pow(2, Content.header.Flags[6]);
            NCCH.Header.Flags[7] = 4; // NoCrypto only (NOT FixedCrypto=1). Section data is written in plaintext.
            NCCH.Header.LogoOffset = (uint)(Len / MEDIA_UNIT_SIZE);
            NCCH.Header.LogoSize = (uint)(logoPadded.Length / MEDIA_UNIT_SIZE);
            NCCH.Header.LogoHash = SHA256.HashData(logoPadded);
            Len += (uint)logoPadded.Length;
            if (NCCH.plainregion.Length > 0)
            {
                ulong plainLen = Align((ulong)NCCH.plainregion.Length, MEDIA_UNIT_SIZE);
                NCCH.Header.PlainRegionOffset = (uint)(Len / MEDIA_UNIT_SIZE);
                NCCH.Header.PlainRegionSize = (uint)(plainLen / MEDIA_UNIT_SIZE);
                Len += plainLen;
            }
            else
            {
                NCCH.Header.PlainRegionOffset = 0;
                NCCH.Header.PlainRegionSize = 0;
            }
            NCCH.Header.ExefsOffset = (uint)(Len / MEDIA_UNIT_SIZE);
            ulong exefsLen = Align((ulong)NCCH.ExeFS.Data.Length, MEDIA_UNIT_SIZE);
            NCCH.Header.ExefsSize = (uint)(exefsLen / MEDIA_UNIT_SIZE);
            NCCH.Header.ExefsSuperBlockSize = 0x200 / MEDIA_UNIT_SIZE; //Static 0x200 for exefs superblock
            Len += exefsLen;
            Len = Align(Len, 0x1000); //Romfs Start is aligned to 0x1000
            NCCH.Header.RomfsOffset = (uint)(Len / MEDIA_UNIT_SIZE);
            ulong romfsLen = Align((ulong)new FileInfo(NCCH.RomFS.FileName).Length, MEDIA_UNIT_SIZE);
            NCCH.Header.RomfsSize = (uint)(romfsLen / MEDIA_UNIT_SIZE);
            NCCH.Header.RomfsSuperBlockSize = NCCH.RomFS.SuperBlockLen / MEDIA_UNIT_SIZE;
            Len += romfsLen;
            NCCH.Header.ExefsHash = NCCH.ExeFS.SuperBlockHash;
            NCCH.Header.RomfsHash = NCCH.RomFS.SuperBlockHash;
            NCCH.Header.Size = (uint)(Len / MEDIA_UNIT_SIZE);
            //Build the Header byte[].
            UpdateTB(TB_Progress, "Building NCCH Header...");
            NCCH.Header.BuildHeader(sign: !NCCH.KeepHeaderSignature);

            return NCCH;
        }

        /// <summary>
        /// Returns candidate game directories that may contain extracted assets
        /// (HeaderNCCH0.bin, LogoLZ.bin, PlainRGN.bin, ...) for the given build inputs.
        /// </summary>
        internal static string[] GetAssetDirs(string exefsPath, string romfsPath, string exheaderPath)
        {
            var dirs = new List<string>();
            void Add(string p)
            {
                if (string.IsNullOrEmpty(p)) return;
                string full;
                try { full = Path.GetFullPath(p); } catch { return; }
                if (File.Exists(full)) full = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(full) || !Directory.Exists(full)) return;
                if (!dirs.Contains(full, StringComparer.OrdinalIgnoreCase)) dirs.Add(full);
                string parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !dirs.Contains(parent, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(parent);
            }
            Add(exheaderPath);
            Add(exefsPath);
            Add(romfsPath);
            return dirs.ToArray();
        }

        /// <summary>
        /// Searches the candidate game directories for the first matching file name.
        /// </summary>
        internal static byte[] LoadAsset(string[] dirs, params string[] names)
        {
            if (dirs == null) return null;
            foreach (string d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                foreach (string name in names)
                {
                    string hit = Directory.GetFiles(d).FirstOrDefault(f =>
                        string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
                    if (hit != null)
                        return File.ReadAllBytes(hit);
                }
            }
            return null;
        }

        internal static NCSD SetNCSD(NCCH NCCH, bool Card2, RichTextBox TB_Progress = null)
        {
            TB_Progress ??= new RichTextBox();
            UpdateTB(TB_Progress, "Building NCSD Header...");
            NCSD NCSD = new NCSD
            {
                NCCH_Array = new List<NCCH> {NCCH},
                Card2 = Card2,
                Header = new NCSD.NCSDHeader {Signature = new byte[0x100], Magic = 0x4453434E}
            };
            ulong Length = 0x80 * 0x100000; // 128 MB
            while (Length <= ((ulong)NCCH.Header.Size * MEDIA_UNIT_SIZE) + 0x400000) //Extra 4 MB for potential save data
            {
                Length *= 2;
            }
            NCSD.Header.MediaSize = (uint)(Length / MEDIA_UNIT_SIZE);
            NCSD.Header.TitleId = NCCH.Exheader.TitleID;
            NCSD.Header.OffsetSizeTable = new NCSD.NCCH_Meta[8];
            ulong OSOfs = 0x4000;
            for (int i = 0; i < NCSD.Header.OffsetSizeTable.Length; i++)
            {
                NCSD.NCCH_Meta ncchm = new NCSD.NCCH_Meta();
                if (i < NCSD.NCCH_Array.Count)
                {
                    ncchm.Offset = (uint)(OSOfs / MEDIA_UNIT_SIZE);
                    ncchm.Size = NCSD.NCCH_Array[i].Header.Size;
                }
                else
                {
                    ncchm.Offset = 0;
                    ncchm.Size = 0;
                }
                NCSD.Header.OffsetSizeTable[i] = ncchm;
                OSOfs += (ulong)ncchm.Size * MEDIA_UNIT_SIZE;
            }
            NCSD.Header.flags = new byte[0x8];
            NCSD.Header.flags[0] = 0; // 0-255 seconds of waiting for save writing.
            NCSD.Header.flags[3] = NCSD.Card2 ? (byte)2 : (byte)1; // Media Card Device: 1 = NOR Flash, 2 = None, 3 = BT
            NCSD.Header.flags[4] = 1; // Media Platform Index: 1 = CTR
            NCSD.Header.flags[5] = NCSD.Card2 ? (byte)2 : (byte)1; // Media Type Index: 0 = Inner Device, 1 = Card1, 2 = Card2, 3 = Extended Device
            NCSD.Header.flags[6] = 0; // Media Unit Size. Same as NCCH.
            NCSD.Header.flags[7] = 0; // Old Media Card Device.
            NCSD.Header.NCCHIdTable = new ulong[8];
            for (int i = 0; i < NCSD.NCCH_Array.Count; i++)
            {
                NCSD.Header.NCCHIdTable[i] = NCSD.NCCH_Array[i].Header.TitleId;
            }
            NCSD.cardinfoheader = new NCSD.CardInfoHeader
            {
                WritableAddress = (uint)NCSD.GetWritableAddress(),
                CardInfoBitmask = 0,
                CIN = new NCSD.CardInfoHeader.CardInfoNotes
                {
                    Reserved0 = new byte[0xF8],
                    MediaSizeUsed = OSOfs,
                    Reserved1 = 0,
                    Unknown = 0,
                    Reserved2 = new byte[0xC],
                    CVerTitleId = 0,
                    CVerTitleVersion = 0,
                    Reserved3 = new byte[0xCD6]
                },
                NCCH0TitleId = NCSD.NCCH_Array[0].Header.TitleId,
                Reserved0 = 0,
                InitialData = new byte[0x30]
            };
            byte[] randbuffer = new byte[0x2C];
            Random.Shared.NextBytes(randbuffer);
            Array.Copy(randbuffer, NCSD.cardinfoheader.InitialData, randbuffer.Length);
            NCSD.cardinfoheader.Reserved1 = new byte[0xC0];
            NCSD.cardinfoheader.NCCH0Header = new byte[0x100];
            Array.Copy(NCSD.NCCH_Array[0].Header.Data, 0x100, NCSD.cardinfoheader.NCCH0Header, 0, 0x100);

            NCSD.BuildHeader();

            //NCSD is Initialized
            return NCSD;
        }

        internal static bool WriteROM(NCSD NCSD, string SAVE_PATH, bool trimmed = false,
            ProgressBar PB_Show = null, RichTextBox TB_Progress = null)
        {
            TB_Progress ??= new RichTextBox();
            NCCH ncch = NCSD.NCCH_Array[0];
            using (FileStream OutFileStream = new FileStream(SAVE_PATH, FileMode.Create))
            {
                UpdateTB(TB_Progress, "Writing NCSD Header...");
                OutFileStream.Write(NCSD.Data, 0, NCSD.Data.Length);
                // NCCH header is written right after the 0x4000-byte NCSD header/card-info area.
                UpdateTB(TB_Progress, "Writing NCCH...");
                OutFileStream.Write(ncch.Header.Data, 0, ncch.Header.Data.Length);
                // NoCrypto (Flags[7] = 4): every section is stored as plaintext, matching
                // 3dstool/HackingToolkit. Do NOT AES-CTR encrypt here: the header says NoCrypto,
                // so the loader reads the bytes verbatim.
                UpdateTB(TB_Progress, "Writing Exheader...");
                OutFileStream.Write(ncch.Exheader.Data, 0, ncch.Exheader.Data.Length);
                OutFileStream.Write(ncch.Exheader.AccessDescriptor, 0, ncch.Exheader.AccessDescriptor.Length);
                UpdateTB(TB_Progress, "Writing Logo...");
                OutFileStream.Seek(0x4000 + (ncch.Header.LogoOffset * MEDIA_UNIT_SIZE), SeekOrigin.Begin);
                OutFileStream.Write(ncch.logo, 0, ncch.logo.Length);
                if (ncch.plainregion.Length > 0)
                {
                    UpdateTB(TB_Progress, "Writing Plain Region...");
                    OutFileStream.Seek(0x4000 + (ncch.Header.PlainRegionOffset * MEDIA_UNIT_SIZE), SeekOrigin.Begin);
                    OutFileStream.Write(ncch.plainregion, 0, ncch.plainregion.Length);
                }
                UpdateTB(TB_Progress, "Writing Exefs...");
                OutFileStream.Seek(0x4000 + (ncch.Header.ExefsOffset * MEDIA_UNIT_SIZE), SeekOrigin.Begin);
                OutFileStream.Write(ncch.ExeFS.Data, 0, ncch.ExeFS.Data.Length);
                UpdateTB(TB_Progress, "Writing Romfs...");
                OutFileStream.Seek(0x4000 + (ncch.Header.RomfsOffset * MEDIA_UNIT_SIZE), SeekOrigin.Begin);
                using (FileStream InFileStream = new FileStream(ncch.RomFS.FileName, FileMode.Open, FileAccess.Read))
                {
                    ulong RomfsLen = ncch.Header.RomfsSize * MEDIA_UNIT_SIZE;
                    byte[] buf = new byte[0x400000];
                    ulong remaining = RomfsLen;
                    while (remaining > 0)
                    {
                        int want = (int)Math.Min((ulong)buf.Length, remaining);
                        int read = InFileStream.Read(buf, 0, want);
                        if (read <= 0) break;
                        OutFileStream.Write(buf, 0, read);
                        remaining -= (ulong)read;
                    }
                    // Zero-fill if the RomFS file is shorter than the declared size.
                    if (remaining > 0)
                    {
                        Array.Clear(buf, 0, buf.Length);
                        while (remaining > 0)
                        {
                            int write = (int)Math.Min((ulong)buf.Length, remaining);
                            OutFileStream.Write(buf, 0, write);
                            remaining -= (ulong)write;
                        }
                    }
                }

                //NCSD Padding
                if (!trimmed)
                {
                    OutFileStream.Seek(((long)NCSD.Header.OffsetSizeTable[NCSD.NCCH_Array.Count - 1].Offset * MEDIA_UNIT_SIZE) + ((long)NCSD.Header.OffsetSizeTable[NCSD.NCCH_Array.Count - 1].Size * MEDIA_UNIT_SIZE), SeekOrigin.Begin);
                    ulong TotalLen = (ulong)NCSD.Header.MediaSize * MEDIA_UNIT_SIZE;
                    byte[] Buffer = Enumerable.Repeat((byte)0xFF, 0x400000).ToArray();
                    UpdateTB(TB_Progress, "Writing NCSD Padding...");
                    while ((ulong)OutFileStream.Position < TotalLen)
                    {
                        int BUFFER_LEN = TotalLen - (ulong)OutFileStream.Position < 0x400000 ? (int)(TotalLen - (ulong)OutFileStream.Position) : 0x400000;
                        OutFileStream.Write(Buffer, 0, BUFFER_LEN);
                    }
                }
            }

            //Delete Temporary Romfs File
            if (NCSD.NCCH_Array[0].RomFS.isTempFile)
                File.Delete(NCSD.NCCH_Array[0].RomFS.FileName);

            UpdateTB(TB_Progress, "Done!");
            return true;
        }

        /// <summary>
        /// Builds a CFA (Content Archive) binary for the manual/download-play partition.
        /// Layout matches 3dstool's `-ctf cfa` output: a 0x200-byte NCCH header, zero padding
        /// up to 0x1000, then the RomFS image, with the original CFA header used as template
        /// when available (HeaderNCCH1.bin for manual, HeaderNCCH2.bin for download play).
        /// </summary>
        public static byte[] BuildCFA(string romfsDir, ulong titleId, byte contentType, RichTextBox TB_Progress = null)
        {
            string tempRomFS = Path.GetTempFileName();
            try
            {
                RomFS.BuildRomFS(romfsDir, tempRomFS, TB_Progress);
                long romfsLen = new FileInfo(tempRomFS).Length;
                uint romfsSize = (uint)(Align((ulong)romfsLen, MEDIA_UNIT_SIZE) / MEDIA_UNIT_SIZE);

                // CFA RomFS super block is a single media unit (0x200 bytes).
                byte[] sb = new byte[(int)Math.Min(0x200, romfsLen)];
                using (var fs = File.OpenRead(tempRomFS))
                    fs.ReadExactly(sb, 0, sb.Length);
                byte[] sbHash = SHA256.HashData(sb);

                const uint RomFSOffset = 0x8; // 0x1000 bytes: 0x200 header + zero padding
                byte[] ncchHeader = new byte[0x200];

                // Locate the original CFA header template sitting next to the extracted folder.
                string[] dirs = GetAssetDirs(romfsDir, null, null);
                bool isManual = (contentType & 0x08) != 0;
                byte[] template = isManual
                    ? LoadAsset(dirs, "HeaderNCCH1.bin", "ncchheader1.bin")
                    : LoadAsset(dirs, "HeaderNCCH2.bin", "ncchheader2.bin", "HeaderNCCH1.bin");
                bool useTemplate = template != null && template.Length >= 0x200;

                if (useTemplate)
                {
                    Array.Copy(template, 0, ncchHeader, 0, 0x200);
                }
                else
                {
                    // Signature (0x100 bytes of 0xFF)
                    for (int i = 0; i < 0x100; i++)
                        ncchHeader[i] = 0xFF;
                    // Magic "NCCH"
                    Array.Copy(new byte[] { 0x4E, 0x43, 0x43, 0x48 }, 0, ncchHeader, 0x100, 4);
                    // MakerCode = "00", FormatVersion = 0
                    ncchHeader[0x110] = 0x30; ncchHeader[0x111] = 0x30;
                    // Flags: CTR | contentType | NoCrypto
                    ncchHeader[0x18C] = 1;
                    ncchHeader[0x18D] = contentType;
                    ncchHeader[0x18F] = 4;
                    if (isManual)
                        Array.Copy(Encoding.ASCII.GetBytes("CTR-P-CTAP"), 0, ncchHeader, 0x150, 10);
                }

                // Title IDs: manual CFAs use 0x00050000_<app low 32 bits>; the application
                // program id (0x118) always stays the game's title id.
                ulong cfaTitleId = isManual
                    ? (0x0005000000000000UL | (titleId & 0xFFFFFFFFUL))
                    : (useTemplate ? BitConverter.ToUInt64(ncchHeader, 0x108) : titleId);
                Array.Copy(BitConverter.GetBytes(cfaTitleId), 0, ncchHeader, 0x108, 8);
                Array.Copy(BitConverter.GetBytes(titleId), 0, ncchHeader, 0x118, 8);

                // Dynamic fields (matching 3dstool cfa creation)
                uint totalSize = RomFSOffset + romfsSize;
                Array.Copy(BitConverter.GetBytes(totalSize), 0, ncchHeader, 0x104, 4);
                Array.Copy(BitConverter.GetBytes(RomFSOffset), 0, ncchHeader, 0x1B0, 4);
                Array.Copy(BitConverter.GetBytes(romfsSize), 0, ncchHeader, 0x1B4, 4);
                Array.Copy(BitConverter.GetBytes(1u), 0, ncchHeader, 0x1B8, 4); // RomfsSuperBlockSize = 1
                Array.Copy(sbHash, 0, ncchHeader, 0x1E0, 0x20);

                // No extended header / logo / plain / ExeFS in a CFA.
                Array.Copy(BitConverter.GetBytes(0u), 0, ncchHeader, 0x180, 4);
                Array.Clear(ncchHeader, 0x160, 0x20); // ExheaderHash
                Array.Clear(ncchHeader, 0x190, 0x20); // Plain/Logo offsets+sizes, ExeFS offset+size
                Array.Clear(ncchHeader, 0x1C0, 0x20); // ExeFS hash

                // Sign only when no template was available (templates keep their original signature, like 3dstool).
                if (!useTemplate)
                {
                    byte[] cfaSig = DebugPKI.SignRsa2048Sha256(ncchHeader, 0x100, 0x100);
                    Array.Copy(cfaSig, 0, ncchHeader, 0, 0x100);
                }

                // Assemble: [header 0x200][zero pad to 0x1000][RomFS]
                long totalLen = (long)RomFSOffset * MEDIA_UNIT_SIZE + ((long)romfsLen + MEDIA_UNIT_SIZE - 1) / MEDIA_UNIT_SIZE * MEDIA_UNIT_SIZE;
                byte[] cfa = new byte[totalLen];
                Array.Copy(ncchHeader, 0, cfa, 0, 0x200);
                using (var inFs = File.OpenRead(tempRomFS))
                {
                    long pos = (long)RomFSOffset * MEDIA_UNIT_SIZE;
                    byte[] buf = new byte[0x100000];
                    int read;
                    while ((read = inFs.Read(buf, 0, buf.Length)) > 0 && pos < totalLen)
                    {
                        int write = (int)Math.Min(read, totalLen - pos);
                        Array.Copy(buf, 0, cfa, pos, write);
                        pos += write;
                    }
                }
                return cfa;
            }
            finally
            {
                if (File.Exists(tempRomFS))
                    File.Delete(tempRomFS);
            }
        }

        public static bool BuildCIA(string LOGO_NAME,
            string EXEFS_PATH, string ROMFS_PATH, string EXHEADER_PATH,
            string SERIAL_TEXT, string SAVE_PATH,
            ProgressBar PB_Show = null, RichTextBox TB_Progress = null,
            bool decrypted = false, ulong? titleIdOverride = null,
            byte[][] additionalContents = null)
        {
            PB_Show ??= new ProgressBar();
            TB_Progress ??= new RichTextBox();

            if (!((File.Exists(EXEFS_PATH) || Directory.Exists(EXEFS_PATH))
                && (File.Exists(ROMFS_PATH) || Directory.Exists(ROMFS_PATH))
                && File.Exists(EXHEADER_PATH)))
            {
                UpdateTB(TB_Progress, "错误: 缺少 ExeFS、RomFS 或 Exheader 文件。");
                return false;
            }

            // Extract SMDH from ExeFS directory for CIA meta section (before packing)
            byte[] smdhData = null;
            if (Directory.Exists(EXEFS_PATH))
            {
                string iconPath = Directory.GetFiles(EXEFS_PATH).FirstOrDefault(f =>
                    string.Equals(Path.GetFileName(f), "icon.bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(f), "icon.icn", StringComparison.OrdinalIgnoreCase));
                if (iconPath != null)
                    smdhData = File.ReadAllBytes(iconPath);
            }

            // Remember where the original game assets live before the paths are replaced.
            string[] assetDirs = GetAssetDirs(EXEFS_PATH, ROMFS_PATH, EXHEADER_PATH);

            if (!File.Exists(EXEFS_PATH) && Directory.Exists(EXEFS_PATH))
                ExeFS.PackExeFS(Directory.GetFiles(EXEFS_PATH), EXEFS_PATH = "exefs.bin");
            if (!File.Exists(ROMFS_PATH) && Directory.Exists(ROMFS_PATH))
                RomFS.BuildRomFS(ROMFS_PATH, ROMFS_PATH = "romfs.bin", TB_Progress, PB_Show);

            // Build the NCCH (same as 3DS build)
            NCCH NCCH = SetNCCH(EXEFS_PATH, ROMFS_PATH, EXHEADER_PATH, SERIAL_TEXT, LOGO_NAME, TB_Progress, assetDirs);

            // Apply Title ID override if requested (modifies Exheader, NCCH header, and later TMD/Ticket)
            ulong effectiveTitleId = NCCH.Exheader.TitleID;
            if (titleIdOverride.HasValue && titleIdOverride.Value != NCCH.Exheader.TitleID)
            {
                effectiveTitleId = titleIdOverride.Value;

                // 1. Update Exheader in-memory data at offset 0x200
                byte[] tidBytes = BitConverter.GetBytes(effectiveTitleId);
                Array.Copy(tidBytes, 0, NCCH.Exheader.Data, 0x200, 8);

                // 2. Also update jump_id in SystemControlInfo at Data[0x1C8]
                if (NCCH.Exheader.Data.Length >= 0x1D0)
                    Array.Copy(tidBytes, 0, NCCH.Exheader.Data, 0x1C8, 8);

                // 3. Also update programId in AccessDescriptor at offset 0x200
                if (NCCH.Exheader.AccessDescriptor.Length >= 0x208)
                    Array.Copy(tidBytes, 0, NCCH.Exheader.AccessDescriptor, 0x200, 8);

                // 4. Recompute Exheader hash
                NCCH.Header.ExheaderHash = NCCH.Exheader.GetSuperBlockHash();

                // 5. Update NCCH header TitleId and ProgramId
                NCCH.Header.TitleId = effectiveTitleId;
                NCCH.Header.ProgramId = effectiveTitleId;

                UpdateTB(TB_Progress, $"Title ID 已覆盖: 0x{effectiveTitleId:X016}");
            }

            // CIA always uses NoCrypto NCCH (Flags[7]=4, matching HackingToolkit/3dstool behavior)
            // with plaintext section data and TMD content type 0 (not title-key encrypted).

            // Rebuild NCCH header after all modifications
            NCCH.Header.BuildHeader(sign: !NCCH.KeepHeaderSignature);

            string tempNcch = Path.GetTempFileName();
            try
            {
                // Build the raw NCCH binary to a temp file (avoids MemoryStream 2 GB limit)
                byte[] key = new byte[0x10];
                long ncchSize = (long)NCCH.Header.Size * MEDIA_UNIT_SIZE;

                // Build NCCH sequentially (no seeks) while computing SHA256
                UpdateTB(TB_Progress, "计算内容哈希...");
                byte[] contentHash;
                using (var fs = new FileStream(tempNcch, FileMode.Create, FileAccess.Write))
                using (var sha = SHA256.Create())
                {
                    // Helper: zero-fill from current position to target, hashing as we go
                    void FillGap(long targetPos)
                    {
                        long gap = targetPos - fs.Position;
                        if (gap <= 0) return;
                        byte[] zeros = new byte[Math.Min(gap, 0x100000)];
                        while (gap > 0)
                        {
                            int write = (int)Math.Min(gap, zeros.Length);
                            fs.Write(zeros, 0, write);
                            sha.TransformBlock(zeros, 0, write, zeros, 0);
                            gap -= write;
                        }
                    }

                    // 1. NCCH Header
                    byte[] ncchHdr = NCCH.Header.Data;
                    fs.Write(ncchHdr, 0, ncchHdr.Length);
                    sha.TransformBlock(ncchHdr, 0, ncchHdr.Length, ncchHdr, 0);

                    // 2. Exheader (encrypted)
                    UpdateTB(TB_Progress, "写入 Exheader...");
                    FillGap(0x200);
                    byte[] exhRaw = new byte[NCCH.Exheader.Data.Length + NCCH.Exheader.AccessDescriptor.Length];
                    Array.Copy(NCCH.Exheader.Data, exhRaw, NCCH.Exheader.Data.Length);
                    Array.Copy(NCCH.Exheader.AccessDescriptor, 0, exhRaw, NCCH.Exheader.Data.Length, NCCH.Exheader.AccessDescriptor.Length);
                    // NoCrypto: write plaintext (HackingToolkit-compatible, real 3DS AM requires this)
                    byte[] exhOut = exhRaw;
                    fs.Write(exhOut, 0, exhOut.Length);
                    sha.TransformBlock(exhOut, 0, exhOut.Length, exhOut, 0);

                    // 3. Logo (plain)
                    FillGap((long)NCCH.Header.LogoOffset * MEDIA_UNIT_SIZE);
                    fs.Write(NCCH.logo, 0, NCCH.logo.Length);
                    sha.TransformBlock(NCCH.logo, 0, NCCH.logo.Length, NCCH.logo, 0);

                    // 4. Plain Region (plain)
                    if (NCCH.plainregion.Length > 0)
                    {
                        FillGap((long)NCCH.Header.PlainRegionOffset * MEDIA_UNIT_SIZE);
                        fs.Write(NCCH.plainregion, 0, NCCH.plainregion.Length);
                        sha.TransformBlock(NCCH.plainregion, 0, NCCH.plainregion.Length, NCCH.plainregion, 0);
                    }

                    // 5. ExeFS (plaintext for NoCrypto)
                    UpdateTB(TB_Progress, "写入 ExeFS...");
                    FillGap((long)NCCH.Header.ExefsOffset * MEDIA_UNIT_SIZE);
                    byte[] exefsOut = NCCH.ExeFS.Data;
                    fs.Write(exefsOut, 0, exefsOut.Length);
                    sha.TransformBlock(exefsOut, 0, exefsOut.Length, exefsOut, 0);

                    // 6. RomFS (plaintext for NoCrypto)
                    UpdateTB(TB_Progress, "写入 RomFS...");
                    FillGap((long)NCCH.Header.RomfsOffset * MEDIA_UNIT_SIZE);
                    using (FileStream romfsIn = new FileStream(NCCH.RomFS.FileName, FileMode.Open, FileAccess.Read))
                    {
                        ulong romfsLen = (ulong)NCCH.Header.RomfsSize * MEDIA_UNIT_SIZE;
                        for (ulong j = 0; j < romfsLen;)
                        {
                            uint bufSize = (uint)Math.Min(romfsLen - j, 0x400000);
                            byte[] buf = new byte[bufSize];
                            romfsIn.Read(buf, 0, (int)bufSize);
                            fs.Write(buf, 0, (int)bufSize);
                            sha.TransformBlock(buf, 0, (int)bufSize, buf, 0);
                            j += bufSize;
                        }
                    }

                    // 7. Trailing zero-fill to full NCCH size
                    if (ncchSize > fs.Position)
                    {
                        long remaining = ncchSize - fs.Position;
                        byte[] zeros = new byte[Math.Min(remaining, 0x100000)];
                        while (remaining > 0)
                        {
                            int write = (int)Math.Min(remaining, zeros.Length);
                            fs.Write(zeros, 0, write);
                            sha.TransformBlock(zeros, 0, write, zeros, 0);
                            remaining -= write;
                        }
                    }
                    fs.SetLength(ncchSize);

                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    contentHash = sha.Hash;
                }

                // Read TMD metadata from Exheader
                uint saveDataSize = 0;
                if (NCCH.Exheader.Data.Length >= 0x1C8)
                    saveDataSize = (uint)BitConverter.ToUInt64(NCCH.Exheader.Data, 0x1C0);
                // Title version: match makerom's default invocation (-major/-minor/-micro 0 -> version 0),
                // which is what the retail USUM TMD and HackingToolkit's rebuild use.
                ushort titleVersion = 0;

                // Build CIA metadata in memory (content type 0 = stored plaintext, same as the
                // original CIA and the toolkit's makerom -ignoresign output).
                var tmd = new TMD
                {
                    TitleID = effectiveTitleId,
                    SaveDataSize = saveDataSize,
                    TitleVersion = titleVersion,
                    Contents =
                    {
                        new ContentChunkRecord
                        {
                            ID = 0,
                            Index = 0,
                            Type = 0,
                            Size = (ulong)ncchSize,
                            Hash = contentHash,
                        }
                    }
                };

                // Add additional contents (manual CFA, download play, etc.)
                byte[][] addContentHashes = null;
                if (additionalContents != null && additionalContents.Length > 0)
                {
                    addContentHashes = new byte[additionalContents.Length][];
                    for (int i = 0; i < additionalContents.Length; i++)
                    {
                        byte[] addData = additionalContents[i];
                        byte[] addHash = System.Security.Cryptography.SHA256.HashData(addData);
                        addContentHashes[i] = addHash;
                        tmd.Contents.Add(new ContentChunkRecord
                        {
                            ID = (uint)(i + 1),
                            Index = (ushort)(i + 1),
                            Type = 0,
                            Size = (ulong)addData.Length,
                            Hash = addHash,
                        });
                    }
                }

                var ticket = new Ticket
                {
                    TitleID = effectiveTitleId,
                    TicketVersion = titleVersion,
                    KeyId = 0,
                };
                // Content index bitmap inside the ticket (LSB-first per content index).
                for (int i = 0; i < tmd.Contents.Count; i++)
                    ticket.ContentIndices.Add(i);
                // Generate random TicketID matching makerom format: 0x0004000000000000 | 48 random bits
                byte[] ticketIdBytes = new byte[6];
                System.Security.Cryptography.RandomNumberGenerator.Fill(ticketIdBytes);
                ticket.TicketID = 0x0004000000000000UL | (BitConverter.ToUInt64(ticketIdBytes.Concat(new byte[2]).ToArray(), 0) & 0x0000FFFFFFFFFFFFUL);
                // For non-encrypted CIA, generate random encrypted title key (makerom compatibility)
                System.Security.Cryptography.RandomNumberGenerator.Fill(ticket.EncryptedTitleKey);

                byte[] certChain = CIA.BuildDefaultCertChain(); // CA+XS+CP, 64-byte aligned
                byte[] ticketData = ticket.Build();             // 0x350
                byte[] tmdData = tmd.Build();                   // variable

                // Calculate total content size (NCCH + additional contents, each 64-byte aligned)
                long contentSize = ncchSize;
                if (additionalContents != null)
                {
                    foreach (var addData in additionalContents)
                        contentSize = ((contentSize + 0x3F) & ~0x3FL) + addData.Length;
                }

                // Pre-compute 64-byte aligned section offsets (makerom-style)
                long headerSize = CIA.DefaultHeaderSize; // 0x2020
                long Align64(long v) => (v + 0x3F) & ~0x3F;

                long certOff = Align64(headerSize);
                long tikOff = Align64(certOff + certChain.Length);
                long tmdOff = Align64(tikOff + ticketData.Length);
                long contentOff = Align64(tmdOff + tmdData.Length);
                long metaOff = Align64(contentOff + contentSize);

                // Build CIA directly to output file
                UpdateTB(TB_Progress, "打包 CIA...");
                using (var outFs = new FileStream(SAVE_PATH, FileMode.Create, FileAccess.Write))
                {
                    // 1. CIA Header (0x2020 bytes including content index)
                    var hdr = new byte[0x20];
                    Array.Copy(BitConverter.GetBytes(CIA.DefaultHeaderSize), 0, hdr, 0, 4);
                    Array.Copy(BitConverter.GetBytes((ushort)0), 0, hdr, 4, 2); // type
                    Array.Copy(BitConverter.GetBytes((ushort)0), 0, hdr, 6, 2); // version
                    Array.Copy(BitConverter.GetBytes(certChain.Length), 0, hdr, 8, 4);
                    Array.Copy(BitConverter.GetBytes(ticketData.Length), 0, hdr, 0xC, 4);
                    Array.Copy(BitConverter.GetBytes(tmdData.Length), 0, hdr, 0x10, 4);
                    int metaSize = smdhData != null ? 0x400 + smdhData.Length : 0;
                    Array.Copy(BitConverter.GetBytes(metaSize), 0, hdr, 0x14, 4); // meta size (makerom: header + SMDH)
                    Array.Copy(BitConverter.GetBytes((ulong)contentSize), 0, hdr, 0x18, 8);
                    outFs.Write(hdr, 0, hdr.Length);

                    // Content Index bitmask (0x2000 bytes): MSB-first, bit 7 = content index 0
                    byte[] contentIndex = new byte[0x2000];
                    contentIndex[0] = 0x80; // content index 0
                    if (additionalContents != null)
                    {
                        for (int i = 0; i < additionalContents.Length; i++)
                            contentIndex[0] |= (byte)(0x80 >> (i + 1)); // content index 1, 2, ...
                    }
                    outFs.Write(contentIndex, 0, contentIndex.Length);

                    // 2. Certificate chain at aligned offset
                    outFs.Seek(certOff, SeekOrigin.Begin);
                    outFs.Write(certChain, 0, certChain.Length);

                    // 3. Ticket at aligned offset
                    outFs.Seek(tikOff, SeekOrigin.Begin);
                    outFs.Write(ticketData, 0, ticketData.Length);

                    // 4. TMD at aligned offset
                    outFs.Seek(tmdOff, SeekOrigin.Begin);
                    outFs.Write(tmdData, 0, tmdData.Length);

                    // 5. Content at aligned offset
                    outFs.Seek(contentOff, SeekOrigin.Begin);

                    // 5a. Main NCCH content (streamed from temp file)
                    using (var ncchFs = new FileStream(tempNcch, FileMode.Open, FileAccess.Read))
                    {
                        byte[] buf = new byte[0x400000];
                        int read;
                        while ((read = ncchFs.Read(buf, 0, buf.Length)) > 0)
                            outFs.Write(buf, 0, read);
                    }

                    // 5b. Additional contents (manual CFA, download play, etc.), each 64-byte aligned
                    if (additionalContents != null)
                    {
                        foreach (var addData in additionalContents)
                        {
                            // 64-byte align before each additional content
                            long padTo = (outFs.Position + 0x3F) & ~0x3FL;
                            outFs.Seek(padTo, SeekOrigin.Begin);
                            outFs.Write(addData, 0, addData.Length);
                        }
                    }

                    // 6. Write Meta section (makerom-style: 0x400 metadata header + SMDH) if available
                    if (smdhData != null)
                    {
                        byte[] metaHeader = BuildCiaMetaHeader(NCCH.Exheader.Data);
                        outFs.Seek(metaOff, SeekOrigin.Begin);
                        outFs.Write(metaHeader, 0, metaHeader.Length);
                        outFs.Write(smdhData, 0, smdhData.Length);
                        outFs.SetLength(metaOff + metaSize);
                    }
                    else
                    {
                        outFs.SetLength(metaOff);
                    }
                }

                // Verify content hash by reading back from the built CIA
                UpdateTB(TB_Progress, "验证内容哈希...");
                using (var verifyFs = new FileStream(SAVE_PATH, FileMode.Open, FileAccess.Read))
                using (var verifySha = System.Security.Cryptography.SHA256.Create())
                {
                    verifyFs.Seek(contentOff, SeekOrigin.Begin);
                    long remaining = ncchSize;
                    byte[] buf = new byte[0x400000]; // 4 MB chunks
                    while (remaining > 0)
                    {
                        int read = verifyFs.Read(buf, 0, (int)Math.Min((long)buf.Length, remaining));
                        if (read == 0) break;
                        verifySha.TransformBlock(buf, 0, read, buf, 0);
                        remaining -= read;
                    }
                    verifySha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] verifyHash = verifySha.Hash;
                    long totalRead = ncchSize - remaining;
                    bool hashOk = verifyHash.AsSpan().SequenceEqual(contentHash);
                    UpdateTB(TB_Progress, hashOk
                        ? $"内容哈希验证通过 ({totalRead} 字节)"
                        : $"内容哈希不匹配! 期望: {BitConverter.ToString(contentHash).Replace("-", "").Substring(0, 16)}... 实际: {BitConverter.ToString(verifyHash).Replace("-", "").Substring(0, 16)}...");
                }

                // Clean up temp files
                if (NCCH.RomFS.isTempFile)
                    File.Delete(NCCH.RomFS.FileName);

                UpdateTB(TB_Progress, "CIA 构建完成!");
                return true;
            }
            catch (Exception ex)
            {
                UpdateTB(TB_Progress, $"错误: {ex.Message}\n堆栈: {ex.StackTrace}");
                return false;
            }
            finally
            {
                if (File.Exists(tempNcch))
                    File.Delete(tempNcch);
            }
        }

        /// <summary>
        /// Builds the 0x400-byte CIA meta header (dependency list + core version), matching makerom's
        /// cia_metadata: dependencyList[48*8] at 0x000, coreVersion[4] at 0x300, rest zero.
        /// </summary>
        internal static byte[] BuildCiaMetaHeader(byte[] exheader)
        {
            byte[] meta = new byte[0x400];
            if (exheader == null) return meta;
            // ExHeader: dependency list is 48 entries x 8 bytes at offset 0x40.
            if (exheader.Length >= 0x1C0)
                Array.Copy(exheader, 0x40, meta, 0x000, 0x180);
            // ExHeader: core version is 4 bytes at offset 0x208 (ARM11 system local capabilities).
            if (exheader.Length >= 0x20C)
                Array.Copy(exheader, 0x208, meta, 0x300, 4);
            return meta;
        }

        // Utility
        internal static bool IsValid(string exeFS, string romFS, string exeheader, string path, string serial, bool Card2)
        {
            bool isSerialValid = true;
            if (serial.Length == 10)
            {
                string[] subs = serial.Split('-');
                if (subs.Length != 3)
                {
                    isSerialValid = false;
                }
                else
                {
                    if (subs[0].Length != 3 || subs[1].Length != 1 || subs[2].Length != 4)
                    {
                        isSerialValid = false;
                    }
                    else if (subs[0] != "CTR" && subs[0] != "KTR")
                    {
                        isSerialValid = false;
                    }
                    else if (subs[1] != "P" && subs[1] != "N" && subs[2] != "U")
                    {
                        isSerialValid = false;
                    }
                    else
                    {
                        if (subs[2].Any(c => !char.IsLetterOrDigit(c)))
                            isSerialValid = false;
                    }
                }
            }
            else
            {
                isSerialValid = false;
            }
            if (string.IsNullOrEmpty(exeFS)
                || string.IsNullOrEmpty(romFS)
                || string.IsNullOrEmpty(exeheader)
                || string.IsNullOrEmpty(path)
                || !isSerialValid)
            {
                return false;
            }

            Exheader exh = new Exheader(exeheader);
            return !exh.IsSupported() || Card2;
        }

        internal static void UpdateTB(RichTextBox RTB, string progress)
        {
            try
            {
                if (RTB.InvokeRequired)
                {
                    RTB.Invoke((MethodInvoker)delegate
                   {
                       RTB.AppendText(Environment.NewLine + progress);
                       RTB.SelectionStart = RTB.Text.Length;
                       RTB.ScrollToCaret();
                   });
                }
                else
                {
                    RTB.SelectionStart = RTB.Text.Length;
                    RTB.ScrollToCaret();
                    RTB.AppendText(progress + Environment.NewLine);
                }
            }
            catch { }
        }

        internal static ulong Align(ulong input, ulong alignsize)
        {
            ulong output = input;
            if (output % alignsize != 0)
            {
                output += alignsize - (output % alignsize);
            }
            return output;
        }
    }
}
