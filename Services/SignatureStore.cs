using System.Text.Json;

namespace StealthPDF.Services
{
    internal sealed class SignatureStore
    {
        private readonly string _dir;
        private readonly string _file;

        private static readonly string DefaultDir  = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StealthPDF");

        public SignatureStore()
            : this(DefaultDir, System.IO.Path.Combine(DefaultDir, "signatures.json")) { }

        internal SignatureStore(string dir, string file)
        {
            _dir  = dir;
            _file = file;
        }

        private List<SavedSignature> _items = [];

        public IReadOnlyList<SavedSignature> Signatures => _items;

        public void Load()
        {
            try
            {
                if (System.IO.File.Exists(_file))
                {
                    var json = System.IO.File.ReadAllText(_file);
                    _items = JsonSerializer.Deserialize<List<SavedSignature>>(json) ?? [];
                }
            }
            catch { _items = []; }
        }

        /// <summary>Writes the kept signatures to disk. Returns false if the file could not be written.</summary>
        public bool Persist()
        {
            var tmp = _file + ".tmp";
            try
            {
                System.IO.Directory.CreateDirectory(_dir);
                // Signatures the user chose not to keep stay in memory only. Write to a temp file and
                // move it into place so a crash mid-write can't leave a half-written signatures.json.
                var keep = _items.Where(s => !s.SessionOnly).ToList();
                var json = JsonSerializer.Serialize(keep, new JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(tmp, json);
                if (!System.IO.File.Exists(_file)) { System.IO.File.Move(tmp, _file); return true; }
                try { System.IO.File.Replace(tmp, _file, null); }
                catch (Exception)
                {
                    // Some drives (network shares, synced folders) refuse Replace; a plain copy still works.
                    System.IO.File.Copy(tmp, _file, overwrite: true);
                }
                return true;
            }
            catch { return false; }
            finally
            {
                // Never leave a stray copy of the signatures behind.
                try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { }
            }
        }

        public void Add(SavedSignature sig) => _items.Add(sig);

        public void Remove(SavedSignature sig) => _items.Remove(sig);

        /// <summary>Forgets every signature and initials, saved or session-only.</summary>
        public void Clear() => _items.Clear();

        /// <summary>True when at least one signature is kept on disk (not session-only).</summary>
        public bool HasSaved => _items.Any(s => !s.SessionOnly);
    }
}
