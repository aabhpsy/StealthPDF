using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace StealthPDF.Services
{
    /// <summary>What a recovery entry is: which document, when, and how to put it back.</summary>
    public sealed class RecoveryManifest
    {
        public int Version { get; set; } = 1;
        public string Id { get; set; } = "";
        /// <summary>The user's own file the unsaved changes belong to; null for a new or scanned document.</summary>
        public string? OriginalFile { get; set; }
        public string DisplayName { get; set; } = "";
        public DateTime SavedUtc { get; set; }
        public int Page { get; set; }
        /// <summary>Form entries typed in Fill &amp; sign that are not written into the PDF until it is saved.</summary>
        public Dictionary<int, string> FormText { get; set; } = new();
        public Dictionary<int, bool> FormChecks { get; set; } = new();
        public Dictionary<string, string> FormRadios { get; set; } = new();
        public Dictionary<int, double> FormFontSizes { get; set; } = new();
        public int ProcessId { get; set; }
    }

    /// <summary>One document's saved unsaved work, as found on disk at start.</summary>
    public sealed class RecoveryEntry
    {
        public RecoveryManifest Manifest { get; set; } = new();
        public string PdfPath { get; set; } = "";
        public string AnnotationsPath { get; set; } = "";
    }

    /// <summary>
    /// Never losing work: while a document has unsaved changes, a copy of it and its not-yet-saved
    /// markup is kept in %LOCALAPPDATA%\StealthPDF\Recovery a few seconds after the last edit. Saving or
    /// discarding the changes deletes it; after a crash or a forced shutdown the next start offers it
    /// back. Every file is encrypted for the signed-in Windows user (DPAPI), because the copies can hold
    /// documents that were password-protected. Idea borrowed from Darkline's recovery journal (anomalyco/darkline); no code copied.
    /// </summary>
    public static class RecoveryStore
    {
        /// <summary>For tests: a folder to use instead of the real one.</summary>
        internal static string? DirOverride;

        public static string Dir => DirOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StealthPDF", "Recovery");

        private static string ManifestPath(string id) => Path.Combine(Dir, id + ".manifest");
        private static string PdfPath(string id) => Path.Combine(Dir, id + ".pdf.protected");
        private static string AnnotsPath(string id) => Path.Combine(Dir, id + ".markup");

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("StealthPDF recovery v1");
        private static byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
        private static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);

        private static readonly JsonSerializerOptions Json = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new PointConverter(), new RectConverter() },
        };

        /// <summary>
        /// Stores <paramref name="pdfSnapshot"/> (a file the caller wrote and no longer needs; it is
        /// deleted) with its manifest and markup. The manifest is written last, so a half-written entry
        /// is never offered.
        /// </summary>
        public static void Write(RecoveryManifest manifest, string pdfSnapshot, Dictionary<int, List<PageAnnotation>> annotations)
        {
            if (!IsSafeId(manifest.Id)) throw new ArgumentException("Bad recovery id.", nameof(manifest));
            Directory.CreateDirectory(Dir);
            WriteAtomic(PdfPath(manifest.Id), Protect(File.ReadAllBytes(pdfSnapshot)));
            try { File.Delete(pdfSnapshot); } catch { }
            WriteAtomic(AnnotsPath(manifest.Id), Protect(Encoding.UTF8.GetBytes(SerializeAnnotations(annotations))));
            WriteAtomic(ManifestPath(manifest.Id), Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, Json))));
        }

        public static void Delete(string? id)
        {
            if (id == null || !IsSafeId(id)) return;
            foreach (var p in new[] { ManifestPath(id), PdfPath(id), AnnotsPath(id) })
                foreach (var f in new[] { p, p + ".tmp" })
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
        }

        /// <summary>Entries left by a StealthPDF that is no longer running, newest first.</summary>
        public static List<RecoveryEntry> FindLeftBehind()
        {
            var found = new List<RecoveryEntry>();
            if (!Directory.Exists(Dir)) return found;
            foreach (var path in Directory.GetFiles(Dir, "*.manifest"))
            {
                try
                {
                    var m = JsonSerializer.Deserialize<RecoveryManifest>(Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(path))), Json);
                    if (m == null || !IsSafeId(m.Id) || !File.Exists(PdfPath(m.Id))) continue;
                    if (IsRunningStealthPdf(m.ProcessId)) continue;   // still open in another window
                    found.Add(new RecoveryEntry { Manifest = m, PdfPath = PdfPath(m.Id), AnnotationsPath = AnnotsPath(m.Id) });
                }
                catch { /* a damaged entry, or one from another Windows user, is skipped, never fatal */ }
            }
            return found.OrderByDescending(e => e.Manifest.SavedUtc).ToList();
        }

        /// <summary>Writes the entry's PDF, decrypted, to <paramref name="dest"/>.</summary>
        public static void ExtractPdf(RecoveryEntry e, string dest) => File.WriteAllBytes(dest, Unprotect(File.ReadAllBytes(e.PdfPath)));

        public static Dictionary<int, List<PageAnnotation>> ReadAnnotations(RecoveryEntry e)
        {
            try
            {
                return File.Exists(e.AnnotationsPath)
                    ? DeserializeAnnotations(Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(e.AnnotationsPath))))
                    : new();
            }
            catch { return new(); }
        }

        // Ids are made by the app (a GUID); anything else could point outside the folder.
        private static bool IsSafeId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsLetterOrDigit(c) || c == '-');

        private static bool IsRunningStealthPdf(int pid)
        {
            if (pid <= 0) return false;
            using (var me = Process.GetCurrentProcess())
                if (pid == me.Id) return true;   // written by this very run
            try
            {
                using var p = Process.GetProcessById(pid);
                return !p.HasExited && p.ProcessName.IndexOf("StealthPDF", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static void WriteAtomic(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        // ── Markup ────────────────────────────────────────────────────────────────────────────────
        // Each annotation is stored with its type name; only StealthPDF's own annotation types are read back.

        private sealed class Stored
        {
            public string T { get; set; } = "";
            public JsonElement V { get; set; }
        }

        private static readonly Dictionary<string, Type> KnownTypes = new[]
        {
            typeof(TextAnnotation), typeof(InkAnnotation), typeof(HighlightAnnotation), typeof(CoverAnnotation),
            typeof(SignatureAnnotation), typeof(ImageAnnotation),
        }.ToDictionary(t => t.Name, t => t);

        public static string SerializeAnnotations(Dictionary<int, List<PageAnnotation>> annotations)
        {
            var list = new List<Stored>();
            foreach (var pair in annotations)
                foreach (var a in pair.Value)
                    list.Add(new Stored { T = a.GetType().Name, V = JsonSerializer.SerializeToElement(a, a.GetType(), Json) });
            return JsonSerializer.Serialize(list, Json);
        }

        public static Dictionary<int, List<PageAnnotation>> DeserializeAnnotations(string json)
        {
            var result = new Dictionary<int, List<PageAnnotation>>();
            var list = JsonSerializer.Deserialize<List<Stored>>(json, Json) ?? new List<Stored>();
            foreach (var s in list)
            {
                if (!KnownTypes.TryGetValue(s.T, out var type)) continue;
                PageAnnotation? a;
                try { a = s.V.Deserialize(type, Json) as PageAnnotation; }
                catch { continue; }   // one damaged item doesn't cost the rest
                if (a == null) continue;
                if (!result.TryGetValue(a.PageIndex, out var bucket)) result[a.PageIndex] = bucket = new List<PageAnnotation>();
                bucket.Add(a);
            }
            return result;
        }

        private sealed class PointConverter : JsonConverter<Point>
        {
            public override Point Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
            {
                var a = JsonSerializer.Deserialize<double[]>(ref r, o) ?? new double[2];
                return a.Length >= 2 ? new Point(a[0], a[1]) : default;
            }
            public override void Write(Utf8JsonWriter w, Point v, JsonSerializerOptions o)
                => JsonSerializer.Serialize(w, new[] { v.X, v.Y }, o);
        }

        private sealed class RectConverter : JsonConverter<Rect>
        {
            public override Rect Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
            {
                var a = JsonSerializer.Deserialize<double[]>(ref r, o);
                if (a == null || a.Length < 4 || a[2] < 0 || a[3] < 0 || double.IsNaN(a[2]) || double.IsInfinity(a[2])) return Rect.Empty;
                return new Rect(a[0], a[1], a[2], a[3]);
            }
            public override void Write(Utf8JsonWriter w, Rect v, JsonSerializerOptions o)
            {
                if (v.IsEmpty) { w.WriteNullValue(); return; }
                JsonSerializer.Serialize(w, new[] { v.X, v.Y, v.Width, v.Height }, o);
            }
        }
    }
}
