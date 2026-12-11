using System.Collections.Concurrent;
using System.IO;
using PdfSharpCore.Fonts;

namespace StealthPDF.Services.Fonts
{
    /// <summary>
    /// Font resolver for everything PdfSharpCore writes (stamps, text boxes, the OCR text layer).
    ///
    /// PdfSharpCore's built-in resolver only looks at *.ttf files and rejects TrueType collections,
    /// so the fonts Windows uses for Japanese, Chinese and Korean (Yu Gothic, Meiryo, Microsoft YaHei,
    /// SimSun, Microsoft JhengHei, all .ttc) were invisible to it and CJK text came out as empty boxes.
    /// This resolver reads .ttf and .ttc alike, picks the face closest to the requested weight and
    /// style, and hands PdfSharpCore one standalone face. PdfSharpCore embeds text with Unicode
    /// (Identity-H) encoding and subsets the font, so a page with a few CJK words carries only those
    /// glyphs, not a 20 MB font, and the text stays searchable and copyable.
    /// </summary>
    public sealed class SystemFontResolver : IFontResolver
    {
        public static SystemFontResolver Instance { get; } = new();

        private readonly object _gate = new();
        private Dictionary<string, List<SfntFace>>? _byFamily;
        private Dictionary<string, SfntFace>? _byKey;
        private readonly ConcurrentDictionary<string, byte[]> _programs = new(StringComparer.Ordinal);

        /// <summary>Extra folders to scan, for tests and portable font packs. Set before first use.</summary>
        public static List<string> ExtraFontFolders { get; } = new();

        private static readonly string[] PreferredDefaults = ["Segoe UI", "Arial", "Liberation Sans", "DejaVu Sans"];

        public string DefaultFontName => FirstInstalled(PreferredDefaults) ?? "Arial";

        /// <summary>
        /// Makes this the resolver PdfSharpCore uses. Must run before any XFont is created; the app calls
        /// it at startup. Safe to call more than once.
        /// </summary>
        public static void Install()
        {
            try { PdfSharpCore.Fonts.GlobalFontSettings.FontResolver = Instance; }
            catch (InvalidOperationException) { /* a font was already used; the previous resolver stays */ }
        }

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        {
            var faces = FacesFor(familyName)
                        ?? FacesFor(DefaultFontName)
                        ?? AnyFaces();
            if (faces == null || faces.Count == 0) return null;

            int wantWeight = isBold ? 700 : 400;
            SfntFace best = faces[0];
            int bestScore = int.MaxValue;
            foreach (var f in faces)
            {
                int score = Math.Abs(f.Weight - wantWeight) + (f.IsItalic == isItalic ? 0 : 1000);
                // Between equal candidates prefer the plain file over a collection member.
                if (score < bestScore || (score == bestScore && best.IsCollectionMember && !f.IsCollectionMember))
                { best = f; bestScore = score; }
            }
            bool simBold = isBold && best.Weight < 600;
            bool simItalic = isItalic && !best.IsItalic;
            return new FontResolverInfo(best.Key, simBold, simItalic);
        }

        public byte[]? GetFont(string faceName)
        {
            if (_programs.TryGetValue(faceName, out var cached)) return cached;
            EnsureIndex();
            if (!_byKey!.TryGetValue(faceName, out var face)) return null;
            var bytes = face.ReadFontProgram();
            _programs[faceName] = bytes;
            return bytes;
        }

        /// <summary>True if a family with this name is installed.</summary>
        public bool IsInstalled(string family) => FacesFor(family) != null;

        /// <summary>The regular (or closest) face of a family, for coverage checks.</summary>
        internal SfntFace? RegularFace(string family)
        {
            var faces = FacesFor(family);
            if (faces == null) return null;
            SfntFace best = faces[0];
            foreach (var f in faces)
                if ((f.IsItalic ? 1000 : 0) + Math.Abs(f.Weight - 400) < (best.IsItalic ? 1000 : 0) + Math.Abs(best.Weight - 400))
                    best = f;
            return best;
        }

        internal string? FirstInstalled(IEnumerable<string> families)
        {
            foreach (var f in families) if (IsInstalled(f)) return f;
            return null;
        }

        private List<SfntFace>? FacesFor(string? family)
        {
            if (string.IsNullOrWhiteSpace(family)) return null;
            EnsureIndex();
            return _byFamily!.TryGetValue(family!.Trim(), out var list) ? list : null;
        }

        private List<SfntFace>? AnyFaces()
        {
            EnsureIndex();
            foreach (var kv in _byFamily!) return kv.Value;
            return null;
        }

        private void EnsureIndex()
        {
            if (_byFamily != null) return;
            lock (_gate)
            {
                if (_byFamily != null) return;
                var byFamily = new Dictionary<string, List<SfntFace>>(StringComparer.OrdinalIgnoreCase);
                var byKey = new Dictionary<string, SfntFace>(StringComparer.Ordinal);
                foreach (var file in FontFiles())
                {
                    foreach (var face in SfntFace.ReadFile(file))
                    {
                        if (byKey.ContainsKey(face.Key)) continue;
                        byKey[face.Key] = face;
                        foreach (var fam in face.FamilyNames)
                        {
                            if (!byFamily.TryGetValue(fam, out var list)) byFamily[fam] = list = new List<SfntFace>();
                            list.Add(face);
                        }
                    }
                }
                _byKey = byKey;
                _byFamily = byFamily;
            }
        }

        private static IEnumerable<string> FontFiles()
        {
            var dirs = new List<string>();
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "Windows", "Fonts"));
            }
            else
            {
                dirs.Add("/usr/share/fonts");
                dirs.Add("/usr/local/share/fonts");
                dirs.Add("/Library/Fonts");
                dirs.Add("/System/Library/Fonts");
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts"));
            }
            dirs.AddRange(ExtraFontFolders);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                string[] files;
                try { files = Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var f in files)
                {
                    var ext = Path.GetExtension(f);
                    if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(f)) yield return f;
                }
            }
        }
    }
}
