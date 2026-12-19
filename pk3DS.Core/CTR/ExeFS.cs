using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;

namespace pk3DS.Core.CTR
{
    public class ExeFS
    {
        public byte[] Data;
        public byte[] SuperBlockHash;

        private const int SuperBlockSize = 0x200;
        private const int SectionAlign = 0x200;
        private const int MaxSections = 8;

        // Default section order used when no template header is available.
        private static readonly string[] DefaultSectionOrder = { ".code", "banner", "icon", "logo" };

        public ExeFS(string path)
        {
            if (Directory.Exists(path))
            {
                SetData(path, Directory.GetFiles(path));
            }
            else if (File.Exists(path))
            {
                Data = File.ReadAllBytes(path);
            }
            else
            {
                throw new FileNotFoundException("File not found.", path);
            }
            int sbLen = Math.Min(Data.Length, SuperBlockSize);
            SuperBlockHash = SHA256.HashData(Data.AsSpan(0, sbLen));
        }

        // Overall R/W files (wrapped)
        public static bool UnpackExeFS(string inFile, string outPath)
        {
            try
            {
                byte[] data = File.ReadAllBytes(inFile);
                if (!Directory.Exists(outPath)) Directory.CreateDirectory(outPath);
                for (int i = 0; i < 10; i++)
                {
                    // Get File Name String; if exists we have a file to extract.
                    string fileName = Encoding.ASCII.GetString(data.Skip(0x10 * i).Take(0x8).ToArray()).TrimEnd((char)0);
                    if (fileName.Length > 0)
                    {
                        int fileOffset = 0x200 + BitConverter.ToInt32(data, 0x8 + (0x10 * i));
                        int fileSize = BitConverter.ToInt32(data, 0xC + (0x10 * i));
                        byte[] fileBytes = data.Skip(fileOffset).Take(fileSize).ToArray();
                        // Store the section bytes as-is (matching 3dstool -xtf; the code section is
                        // already stored compressed in the original ExeFS and is packed back unchanged).
                        File.WriteAllBytes(outPath + Path.DirectorySeparatorChar + fileName + ".bin", fileBytes);
                    }
                }
                return true;
            }
            catch { return false; }
        }

        public static bool PackExeFS(string[] files, string outFile)
        {
            try
            {
                if (files == null || files.Length == 0)
                    return false;
                string dir = Path.GetDirectoryName(Path.GetFullPath(files[0]));
                byte[] exefs = Build(dir, files);
                File.WriteAllBytes(outFile, exefs);
                return true;
            }
            catch { return false; }
        }

        public void SetData(string[] files)
        {
            string dir = files.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(files[0])) : null;
            SetData(dir, files);
        }

        private void SetData(string dir, string[] files)
        {
            Data = Build(dir, files);
        }

        private static byte[] Build(string dir, string[] files)
        {
            byte[] template = TryLoadTemplateHeader(dir ?? (files.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(files[0])) : null));
            List<Section> sections = ResolveSections(files, template);

            byte[] header = new byte[SuperBlockSize];
            int pos = SuperBlockSize;
            for (int i = 0; i < sections.Count; i++)
            {
                Section s = sections[i];
                byte[] nameBytes = Encoding.ASCII.GetBytes(s.Name);
                if (nameBytes.Length > 8) Array.Resize(ref nameBytes, 8);
                Array.Copy(nameBytes, 0, header, i * 0x10, nameBytes.Length);

                uint offset = (uint)(pos - SuperBlockSize);
                uint size = (uint)s.Content.Length;
                Array.Copy(BitConverter.GetBytes(offset), 0, header, 0x8 + (i * 0x10), 4);
                Array.Copy(BitConverter.GetBytes(size), 0, header, 0xC + (i * 0x10), 4);

                byte[] hash = SHA256.HashData(s.Content);
                // Section i's hash lives in m_Hash[7 - i] (offset 0x100 + (7 - i) * 0x20 = 0x200 - 0x20 * (i + 1)).
                Array.Copy(hash, 0, header, SuperBlockSize - (0x20 * (i + 1)), 0x20);

                pos += (int)size;
                int pad = (SectionAlign - (pos % SectionAlign)) % SectionAlign;
                pos += pad;
            }

            byte[] result = new byte[pos];
            Array.Copy(header, 0, result, 0, SuperBlockSize);
            int writePos = SuperBlockSize;
            foreach (Section s in sections)
            {
                Array.Copy(s.Content, 0, result, writePos, s.Content.Length);
                writePos += s.Content.Length;
                writePos += (SectionAlign - (writePos % SectionAlign)) % SectionAlign;
            }
            return result;
        }

        private sealed class Section
        {
            public string Name;
            public byte[] Content;
        }

        private static List<Section> ResolveSections(string[] files, byte[] template)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
                map[Path.GetFileName(f)] = f;

            List<(string Name, string Path)> resolved = new List<(string, string)>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IEnumerable<string> order;
            if (template != null)
            {
                var names = new List<string>();
                for (int i = 0; i < MaxSections; i++)
                {
                    string name = Encoding.ASCII.GetString(template, i * 0x10, 8).TrimEnd('\0');
                    if (!string.IsNullOrEmpty(name))
                        names.Add(name);
                }
                order = names;
            }
            else
            {
                order = DefaultSectionOrder;
            }

            foreach (string name in order)
            {
                string path = ResolveSectionFile(map, name);
                if (path != null && used.Add(path))
                    resolved.Add((name, path));
            }

            // Include any remaining files the template didn't mention (keeps user-added data).
            foreach (string f in files)
            {
                if (used.Contains(f)) continue;
                string fn = Path.GetFileNameWithoutExtension(f);
                if (string.Equals(fn, "code", StringComparison.OrdinalIgnoreCase))
                    fn = ".code";
                resolved.Add((fn, f));
                used.Add(f);
            }

            if (resolved.Count > MaxSections)
                throw new InvalidDataException($"Cannot package more than {MaxSections} files to ExeFS.");

            var sections = new List<Section>(resolved.Count);
            foreach (var (name, path) in resolved)
                sections.Add(new Section { Name = name, Content = File.ReadAllBytes(path) });
            return sections;
        }

        private static string ResolveSectionFile(Dictionary<string, string> map, string sectionName)
        {
            string[] candidates = sectionName.ToLowerInvariant() switch
            {
                ".code" => new[] { "code.bin", ".code.bin", ".code" },
                "banner" => new[] { "banner.bin", "banner.bnr" },
                "icon" => new[] { "icon.bin", "icon.icn" },
                "logo" => new[] { "logo.bin", "logo.bcma.lz" },
                _ => new[] { sectionName + ".bin", sectionName },
            };
            foreach (string c in candidates)
                if (map.TryGetValue(c, out string path))
                    return path;
            return null;
        }

        // Looks for a 3dstool/HackingToolkit ExeFS template header (HeaderExeFS.bin / exefsheader.bin)
        // in the ExeFS directory itself or in its parent (the game directory).
        private static byte[] TryLoadTemplateHeader(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return null;
            var dirs = new List<string> { dir };
            string parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(parent)) dirs.Add(parent);

            string[] names = { "HeaderExeFS.bin", "exefsheader.bin" };
            foreach (string d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                foreach (string n in names)
                {
                    string hit = Directory.GetFiles(d).FirstOrDefault(f => string.Equals(Path.GetFileName(f), n, StringComparison.OrdinalIgnoreCase));
                    if (hit == null) continue;
                    byte[] bytes = File.ReadAllBytes(hit);
                    if (bytes.Length >= SuperBlockSize) return bytes;
                }
            }
            return null;
        }
    }
}
