using System.IO;
using System.Text;

namespace StealthPDF.Services.Fonts
{
    /// <summary>
    /// One face of an installed TrueType font: a plain .ttf, or one member of a .ttc collection.
    /// Only the few tables needed to name the face, judge its weight and style, and tell which
    /// characters it can draw are read up front. The glyph data stays on disk until a PDF needs it.
    /// </summary>
    internal sealed class SfntFace
    {
        public string Path { get; }
        public int IndexInFile { get; }
        public bool IsCollectionMember { get; }
        /// <summary>Every family name the face answers to (English and localized, legacy and typographic).</summary>
        public IReadOnlyList<string> FamilyNames { get; }
        public int Weight { get; }
        public bool IsItalic { get; }
        /// <summary>Stable key handed to PdfSharpCore as the face name.</summary>
        public string Key => IsCollectionMember ? $"{Path}#{IndexInFile}" : Path;

        private readonly TableRecord[] _tables;
        private CodepointRanges? _coverage;

        private SfntFace(string path, int index, bool inCollection, TableRecord[] tables,
                         List<string> families, int weight, bool italic)
        {
            Path = path; IndexInFile = index; IsCollectionMember = inCollection;
            _tables = tables; FamilyNames = families; Weight = weight; IsItalic = italic;
        }

        internal readonly struct TableRecord
        {
            public readonly uint Tag, Checksum, Offset, Length;
            public TableRecord(uint tag, uint checksum, uint offset, uint length)
            { Tag = tag; Checksum = checksum; Offset = offset; Length = length; }
        }

        private const uint TagTtcf = 0x74746366; // 'ttcf'
        private const uint TagTrue = 0x74727565; // 'true'
        private const uint TagName = 0x6E616D65; // 'name'
        private const uint TagOs2  = 0x4F532F32; // 'OS/2'
        private const uint TagHead = 0x68656164; // 'head'
        private const uint TagCmap = 0x636D6170; // 'cmap'
        private const uint TagGlyf = 0x676C7966; // 'glyf'

        /// <summary>
        /// Reads every usable face in a font file. CFF-flavoured OpenType ('OTTO') faces are skipped,
        /// because PdfSharpCore can only embed TrueType outlines. Never throws: a damaged file yields nothing.
        /// </summary>
        public static List<SfntFace> ReadFile(string path)
        {
            var faces = new List<SfntFace>();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
                using var br = new BigEndianReader(fs);
                uint tag = br.U32();
                if (tag == TagTtcf)
                {
                    br.U32(); // version
                    uint count = br.U32();
                    if (count == 0 || count > 256) return faces;
                    var offsets = new uint[count];
                    for (int i = 0; i < count; i++) offsets[i] = br.U32();
                    for (int i = 0; i < count; i++)
                    {
                        var face = ReadFace(br, path, i, true, offsets[i]);
                        if (face != null) faces.Add(face);
                    }
                }
                else
                {
                    var face = ReadFace(br, path, 0, false, 0);
                    if (face != null) faces.Add(face);
                }
            }
            catch { /* unreadable or not a font: ignore */ }
            return faces;
        }

        private static SfntFace? ReadFace(BigEndianReader br, string path, int index, bool inCollection, uint offset)
        {
            br.Seek(offset);
            uint version = br.U32();
            if (version != 0x00010000 && version != TagTrue) return null;   // skip CFF ('OTTO') and junk
            int numTables = br.U16();
            if (numTables == 0 || numTables > 200) return null;
            br.Skip(6);
            var tables = new TableRecord[numTables];
            for (int i = 0; i < numTables; i++)
                tables[i] = new TableRecord(br.U32(), br.U32(), br.U32(), br.U32());

            if (!TryFind(tables, TagGlyf, out _) || !TryFind(tables, TagCmap, out _)) return null;

            var families = new List<string>();
            int weight = 400;
            bool italic = false, boldBit = false;

            if (TryFind(tables, TagName, out var name)) ReadFamilyNames(br, name, families);
            if (families.Count == 0) return null;

            if (TryFind(tables, TagOs2, out var os2) && os2.Length >= 64)
            {
                br.Seek(os2.Offset + 4);
                weight = br.U16();
                br.Seek(os2.Offset + 62);
                int fsSelection = br.U16();
                italic = (fsSelection & 0x0001) != 0;
                boldBit = (fsSelection & 0x0020) != 0;
            }
            else if (TryFind(tables, TagHead, out var head) && head.Length >= 46)
            {
                br.Seek(head.Offset + 44);
                int macStyle = br.U16();
                boldBit = (macStyle & 1) != 0;
                italic = (macStyle & 2) != 0;
            }
            if (weight < 1 || weight > 1000) weight = 400;
            if (boldBit && weight < 600) weight = 700;

            return new SfntFace(path, index, inCollection, tables, families, weight, italic);
        }

        private static bool TryFind(TableRecord[] tables, uint tag, out TableRecord rec)
        {
            foreach (var t in tables) if (t.Tag == tag) { rec = t; return true; }
            rec = default;
            return false;
        }

        // nameID 1 (family) and 16 (typographic family), Windows platform names in any language plus the
        // Mac Roman English name. Localized names matter: a CJK font may be asked for by its native name.
        private static void ReadFamilyNames(BigEndianReader br, TableRecord name, List<string> into)
        {
            br.Seek(name.Offset);
            br.U16();
            int count = br.U16();
            int strOffset = br.U16();
            var recs = new List<(int plat, int enc, int lang, int id, int len, int off)>();
            for (int i = 0; i < count; i++)
                recs.Add((br.U16(), br.U16(), br.U16(), br.U16(), br.U16(), br.U16()));

            foreach (var r in recs)
            {
                if (r.id != 1 && r.id != 16) continue;
                if (r.len <= 0 || r.len > 512) continue;
                string? s = null;
                if (r.plat == 3 && (r.enc == 1 || r.enc == 10 || r.enc == 0))
                {
                    br.Seek(name.Offset + (uint)strOffset + (uint)r.off);
                    s = Encoding.BigEndianUnicode.GetString(br.Bytes(r.len));
                }
                else if (r.plat == 1 && r.enc == 0 && r.lang == 0)
                {
                    br.Seek(name.Offset + (uint)strOffset + (uint)r.off);
                    var b = br.Bytes(r.len);
                    var sb = new StringBuilder(b.Length);
                    foreach (var c in b) sb.Append(c < 0x80 ? (char)c : '?');
                    s = sb.ToString();
                }
                s = s?.Trim('\0', ' ');
                if (!string.IsNullOrEmpty(s) && !into.Contains(s!, StringComparer.OrdinalIgnoreCase)) into.Add(s!);
            }
        }

        /// <summary>True if the face has a real glyph for the code point.</summary>
        public bool Covers(int codePoint) => Coverage().Contains(codePoint);

        private CodepointRanges Coverage()
        {
            if (_coverage != null) return _coverage;
            CodepointRanges result;
            try
            {
                using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
                using var br = new BigEndianReader(fs);
                result = TryFind(_tables, TagCmap, out var cmap) ? CmapReader.Read(br, cmap.Offset) : CodepointRanges.Empty;
            }
            catch { result = CodepointRanges.Empty; }
            return _coverage = result;
        }

        /// <summary>
        /// The face as a standalone TrueType file. A .ttf is returned as is. A collection member is
        /// rebuilt into a single-font file (offset table plus its own tables), because PdfSharpCore
        /// refuses .ttc data. PdfSharpCore then embeds only the glyphs a document uses.
        /// </summary>
        public byte[] ReadFontProgram()
        {
            if (!IsCollectionMember) return File.ReadAllBytes(Path);

            using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            int n = _tables.Length;
            uint headerLen = 12 + 16u * (uint)n;
            uint total = headerLen;
            foreach (var t in _tables) total += Pad4(t.Length);
            var outBuf = new byte[total];

            int entrySelector = 0;
            while ((1 << (entrySelector + 1)) <= n) entrySelector++;
            int searchRange = (1 << entrySelector) * 16;
            int pos = 0;
            Put32(outBuf, ref pos, 0x00010000);
            Put16(outBuf, ref pos, n);
            Put16(outBuf, ref pos, searchRange);
            Put16(outBuf, ref pos, entrySelector);
            Put16(outBuf, ref pos, n * 16 - searchRange);

            uint dataPos = headerLen;
            var sorted = (TableRecord[])_tables.Clone();
            Array.Sort(sorted, (a, b) => a.Tag.CompareTo(b.Tag));
            foreach (var t in sorted)
            {
                Put32(outBuf, ref pos, t.Tag);
                Put32(outBuf, ref pos, t.Checksum);
                Put32(outBuf, ref pos, dataPos);
                Put32(outBuf, ref pos, t.Length);

                fs.Seek(t.Offset, SeekOrigin.Begin);
                int read = 0;
                while (read < t.Length)
                {
                    int got = fs.Read(outBuf, (int)dataPos + read, (int)t.Length - read);
                    if (got <= 0) throw new EndOfStreamException("Font table runs past the end of " + Path);
                    read += got;
                }
                dataPos += Pad4(t.Length);
            }
            return outBuf;
        }

        private static uint Pad4(uint v) => (v + 3u) & ~3u;
        private static void Put16(byte[] b, ref int p, int v) { b[p++] = (byte)(v >> 8); b[p++] = (byte)v; }
        private static void Put32(byte[] b, ref int p, uint v)
        { b[p++] = (byte)(v >> 24); b[p++] = (byte)(v >> 16); b[p++] = (byte)(v >> 8); b[p++] = (byte)v; }

        public override string ToString() => $"{FamilyNames[0]} w{Weight}{(IsItalic ? " italic" : "")} ({System.IO.Path.GetFileName(Path)}#{IndexInFile})";
    }

    /// <summary>Sorted, non-overlapping code point ranges with binary-search lookup.</summary>
    internal sealed class CodepointRanges
    {
        public static readonly CodepointRanges Empty = new([], []);
        private readonly int[] _starts, _ends;
        public CodepointRanges(int[] starts, int[] ends) { _starts = starts; _ends = ends; }

        public static CodepointRanges FromList(List<(int s, int e)> ranges)
        {
            ranges.Sort((a, b) => a.s.CompareTo(b.s));
            var s = new List<int>(); var e = new List<int>();
            foreach (var (rs, re) in ranges)
            {
                if (re < rs) continue;
                if (s.Count > 0 && rs <= e[^1] + 1) { if (re > e[^1]) e[^1] = re; }
                else { s.Add(rs); e.Add(re); }
            }
            return new CodepointRanges(s.ToArray(), e.ToArray());
        }

        public bool Contains(int cp)
        {
            int lo = 0, hi = _starts.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (cp < _starts[mid]) hi = mid - 1;
                else if (cp > _ends[mid]) lo = mid + 1;
                else return true;
            }
            return false;
        }
    }

    /// <summary>Reads the Unicode mapping of a cmap table (formats 4 and 12) as code point coverage.</summary>
    internal static class CmapReader
    {
        public static CodepointRanges Read(BigEndianReader br, uint cmapOffset)
        {
            br.Seek(cmapOffset);
            br.U16();
            int n = br.U16();
            uint best12 = 0, best4 = 0;
            for (int i = 0; i < n; i++)
            {
                int plat = br.U16(), enc = br.U16();
                uint off = br.U32();
                bool unicode = plat == 0 || (plat == 3 && (enc == 1 || enc == 10));
                if (!unicode) continue;
                long here = br.Position;
                br.Seek(cmapOffset + off);
                int format = br.U16();
                if (format == 12 && best12 == 0) best12 = cmapOffset + off;
                else if (format == 4 && best4 == 0) best4 = cmapOffset + off;
                br.Seek((uint)here);
            }
            var ranges = new List<(int, int)>();
            if (best12 != 0) ReadFormat12(br, best12, ranges);
            else if (best4 != 0) ReadFormat4(br, best4, ranges);
            return CodepointRanges.FromList(ranges);
        }

        private static void ReadFormat12(BigEndianReader br, uint at, List<(int, int)> ranges)
        {
            br.Seek(at + 12);
            uint groups = br.U32();
            if (groups > 200000) return;
            for (uint i = 0; i < groups; i++)
            {
                uint start = br.U32(), end = br.U32(), glyph = br.U32();
                if (glyph == 0) start++;          // code point mapped to .notdef is not covered
                if (end > 0x10FFFF) end = 0x10FFFF;
                if (start <= end) ranges.Add(((int)start, (int)end));
            }
        }

        private static void ReadFormat4(BigEndianReader br, uint at, List<(int, int)> ranges)
        {
            br.Seek(at + 6);
            int segX2 = br.U16();
            int seg = segX2 / 2;
            br.Skip(6);
            var end = new int[seg]; var start = new int[seg]; var delta = new int[seg]; var rangeOff = new int[seg];
            for (int i = 0; i < seg; i++) end[i] = br.U16();
            br.U16();
            for (int i = 0; i < seg; i++) start[i] = br.U16();
            for (int i = 0; i < seg; i++) delta[i] = (short)br.U16();
            long rangeOffPos = br.Position;
            for (int i = 0; i < seg; i++) rangeOff[i] = br.U16();

            for (int i = 0; i < seg; i++)
            {
                if (start[i] == 0xFFFF) continue;
                if (rangeOff[i] == 0)
                {
                    // Glyph = (c + delta) mod 65536. Only the one code point that lands on 0 is uncovered.
                    int zeroAt = (0x10000 - delta[i]) & 0xFFFF;
                    if (zeroAt >= start[i] && zeroAt <= end[i])
                    {
                        if (zeroAt > start[i]) ranges.Add((start[i], zeroAt - 1));
                        if (zeroAt < end[i]) ranges.Add((zeroAt + 1, end[i]));
                    }
                    else ranges.Add((start[i], end[i]));
                    continue;
                }
                int runStart = -1;
                for (int c = start[i]; c <= end[i]; c++)
                {
                    long addr = rangeOffPos + i * 2 + rangeOff[i] + (c - start[i]) * 2;
                    br.Seek((uint)addr);
                    int g = br.U16();
                    if (g != 0) g = (g + delta[i]) & 0xFFFF;
                    if (g != 0) { if (runStart < 0) runStart = c; }
                    else if (runStart >= 0) { ranges.Add((runStart, c - 1)); runStart = -1; }
                }
                if (runStart >= 0) ranges.Add((runStart, end[i]));
            }
        }
    }

    internal sealed class BigEndianReader : IDisposable
    {
        private readonly Stream _s;
        private readonly byte[] _buf = new byte[4];
        public BigEndianReader(Stream s) { _s = s; }
        public long Position => _s.Position;
        public void Seek(uint pos) => _s.Seek(pos, SeekOrigin.Begin);
        public void Skip(int n) => _s.Seek(n, SeekOrigin.Current);
        private void Fill(int n)
        {
            int read = 0;
            while (read < n)
            {
                int got = _s.Read(_buf, read, n - read);
                if (got <= 0) throw new EndOfStreamException();
                read += got;
            }
        }
        public int U16() { Fill(2); return (_buf[0] << 8) | _buf[1]; }
        public uint U32() { Fill(4); return ((uint)_buf[0] << 24) | ((uint)_buf[1] << 16) | ((uint)_buf[2] << 8) | _buf[3]; }
        public byte[] Bytes(int n)
        {
            var b = new byte[n];
            int read = 0;
            while (read < n)
            {
                int got = _s.Read(b, read, n - read);
                if (got <= 0) throw new EndOfStreamException();
                read += got;
            }
            return b;
        }
        public void Dispose() => _s.Dispose();
    }
}
