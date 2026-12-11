namespace StealthPDF.Services.Fonts
{
    /// <summary>
    /// Picks a font that can actually draw a piece of text. When the font a user chose (or the
    /// default, Segoe UI or Arial) lacks the characters, for example Japanese, Chinese, Korean or
    /// Devanagari, it falls back to the font Windows itself uses for that script. Everything here is
    /// already installed with Windows, so nothing is downloaded and nothing is bundled.
    ///
    /// Limitation: PdfSharpCore places glyphs one by one and does not shape complex scripts, so
    /// Devanagari conjuncts and vowel signs, and Arabic joining, are not formed when such text is
    /// drawn visibly. The characters are right, so the text layer added by OCR stays searchable
    /// and copyable, which is what it is for.
    /// </summary>
    public static class TextFontFallback
    {
        // In order of preference. Japanese and Chinese share Han characters, so kana decide between them.
        private static readonly string[] Japanese = ["Yu Gothic", "Meiryo", "MS Gothic", "Yu Mincho", "MS Mincho", "Noto Sans CJK JP", "Noto Sans JP"];
        private static readonly string[] ChineseSimplified = ["Microsoft YaHei", "DengXian", "SimHei", "SimSun", "Noto Sans CJK SC", "Noto Sans SC", "WenQuanYi Zen Hei"];
        private static readonly string[] ChineseTraditional = ["Microsoft JhengHei", "MingLiU", "PMingLiU", "Noto Sans CJK TC", "Noto Sans TC"];
        private static readonly string[] Korean = ["Malgun Gothic", "Gulim", "Batang", "Noto Sans CJK KR", "Noto Sans KR"];
        private static readonly string[] Indic = ["Nirmala UI", "Mangal", "Aparajita", "Kokila", "Vrinda", "Latha", "Noto Sans Devanagari", "Lohit Devanagari"];
        private static readonly string[] Thai = ["Leelawadee UI", "Leelawadee", "Tahoma", "Noto Sans Thai"];
        private static readonly string[] General = ["Segoe UI", "Arial", "Tahoma", "Segoe UI Symbol", "Liberation Sans", "DejaVu Sans"];

        /// <summary>
        /// Returns <paramref name="preferred"/> when it covers every character of <paramref name="text"/>,
        /// otherwise the best installed fallback for the scripts in the text. Never returns null.
        /// </summary>
        public static string ForText(string? preferred, string? text)
        {
            var resolver = SystemFontResolver.Instance;
            string chosen = string.IsNullOrWhiteSpace(preferred) ? resolver.DefaultFontName : preferred!;
            if (string.IsNullOrEmpty(text)) return chosen;

            int missing;
            try { missing = MissingCount(chosen, text!); }
            catch { return chosen; }
            if (missing == 0) return chosen;

            string best = chosen;
            int bestMissing = missing;
            foreach (var family in CandidatesFor(text!))
            {
                if (!resolver.IsInstalled(family)) continue;
                int m = MissingCount(family, text!);
                if (m < bestMissing) { best = family; bestMissing = m; if (m == 0) break; }
            }
            return best;
        }

        /// <summary>How many characters (ignoring whitespace and controls) the family cannot draw.</summary>
        internal static int MissingCount(string family, string text)
        {
            var face = SystemFontResolver.Instance.RegularFace(family);
            if (face == null) return int.MaxValue;
            int missing = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int cp = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                { cp = char.ConvertToUtf32(text[i], text[i + 1]); i++; }
                if (cp < 0x20 || char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF)) || IsInvisible(cp)) continue;
                if (!face.Covers(cp)) missing++;
            }
            return missing;
        }

        private static bool IsInvisible(int cp) =>
            cp == 0x200B || cp == 0x200C || cp == 0x200D || cp == 0xFEFF || (cp >= 0xFE00 && cp <= 0xFE0F);

        private static IEnumerable<string> CandidatesFor(string text)
        {
            bool kana = false, han = false, hangul = false, indic = false, thai = false;
            foreach (char c in text)
            {
                if (c >= 0x3040 && c <= 0x30FF) kana = true;
                else if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF)) han = true;
                else if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF) || (c >= 0x3130 && c <= 0x318F)) hangul = true;
                else if (c >= 0x0900 && c <= 0x0DFF) indic = true;
                else if (c >= 0x0E00 && c <= 0x0E7F) thai = true;
            }

            var order = new List<string>();
            void Add(IEnumerable<string> xs) { foreach (var x in xs) if (!order.Contains(x)) order.Add(x); }
            if (kana) Add(Japanese);
            if (hangul) Add(Korean);
            if (han) { Add(ChineseSimplified); Add(Japanese); Add(ChineseTraditional); }
            if (indic) Add(Indic);
            if (thai) Add(Thai);
            Add(General);
            Add(Japanese); Add(ChineseSimplified); Add(Korean); Add(Indic);
            return order;
        }
    }
}
