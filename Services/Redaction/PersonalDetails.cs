using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace StealthPDF.Services.Redaction
{
    /// <summary>Kinds of personal detail the redaction finder can look for.</summary>
    [Flags]
    internal enum DetailKind
    {
        None = 0,
        Words = 1,        // words or phrases the person typed
        Email = 2,
        Phone = 4,
        Card = 8,         // payment card numbers that pass the Luhn check
        BankAccount = 16, // IBANs that pass the mod-97 check
        Date = 32,
        WebAddress = 64,
        AllDetails = Email | Phone | Card | BankAccount | Date | WebAddress,
    }

    /// <summary>A stretch of text that matched: where it starts, how long it is and what it is.</summary>
    internal readonly struct DetailHit
    {
        public DetailHit(int start, int length, DetailKind kind) { Start = start; Length = length; Kind = kind; }
        public int Start { get; }
        public int Length { get; }
        public int End => Start + Length;
        public DetailKind Kind { get; }
    }

    /// <summary>
    /// Finds personal details in plain text: email and web addresses, phone numbers, card numbers
    /// (checked with Luhn), IBANs (checked with mod 97) and dates, plus any words the person typed.
    /// Idea borrowed from Darkline's pattern finder; written fresh for StealthPDF.
    /// </summary>
    internal static class PersonalDetails
    {
        private const RegexOptions Opts = RegexOptions.CultureInvariant | RegexOptions.Compiled;

        private static readonly Regex EmailRx = new(@"(?<![\w.+-])[A-Za-z0-9][A-Za-z0-9._%+-]*@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)*\.[A-Za-z]{2,}", Opts);
        private static readonly Regex UrlRx = new(@"(?<![\w@])(?:https?://|www\.)[^\s<>""]+", Opts | RegexOptions.IgnoreCase);
        // Runs of digits that may be split by spaces, dashes or dots (cards, phones).
        // Digits split by single spaces, dashes, dots or brackets; at most 24 characters, so columns of
        // figures don't join into one "number".
        private static readonly Regex DigitRunRx = new(@"(?<![\w])\+?\(?\d(?:[\d().\-]| (?=[\d(])){5,22}\d(?![\w])", Opts);
        private static readonly Regex IbanRx = new(@"(?<![A-Za-z0-9])[A-Z]{2}\d{2}(?:[ ]?[A-Z0-9]){11,30}(?![A-Za-z0-9])", Opts);
        private const string Month = @"(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)";
        private static readonly Regex DateRx = new(
            @"(?<![\w])(?:" +
            @"\d{4}-\d{1,2}-\d{1,2}" +                                   // 2026-12-19
            @"|\d{1,2}[/.\-]\d{1,2}[/.\-](?:\d{4}|\d{2})" +              // 19/12/2026, 12-19-26
            @"|\d{1,2}(?:st|nd|rd|th)?\s+" + Month + @"\.?,?\s+\d{4}" +   // 19 December 2026
            @"|" + Month + @"\.?\s+\d{1,2}(?:st|nd|rd|th)?,?\s+\d{4}" +  // December 19, 2026
            @")(?![\w])", Opts | RegexOptions.IgnoreCase);

        /// <summary>Finds every match of the kinds asked for. Overlaps are settled by keeping the longest.</summary>
        public static List<DetailHit> Find(string text, DetailKind kinds, IEnumerable<string>? words = null)
        {
            var hits = new List<DetailHit>();
            if (string.IsNullOrEmpty(text)) return hits;

            if ((kinds & DetailKind.Words) != 0 && words is not null)
            {
                // Whole words only ("Ram" doesn't match inside "program"), any spacing between them.
                foreach (var w in words.Select(x => x?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string pattern = string.Join(@"\s+", Regex.Split(w!, @"\s+").Select(Regex.Escape));
                    foreach (Match m in Regex.Matches(text, @"(?<![\p{L}\d])" + pattern + @"(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        hits.Add(new DetailHit(m.Index, m.Length, DetailKind.Words));
                }
            }
            if ((kinds & DetailKind.Email) != 0)
                foreach (Match m in EmailRx.Matches(text)) hits.Add(new DetailHit(m.Index, m.Length, DetailKind.Email));
            if ((kinds & DetailKind.WebAddress) != 0)
                foreach (Match m in UrlRx.Matches(text))
                {
                    int len = TrimTrailingPunctuation(text, m.Index, m.Length);
                    if (len > 4) hits.Add(new DetailHit(m.Index, len, DetailKind.WebAddress));
                }
            if ((kinds & DetailKind.BankAccount) != 0)
                foreach (Match m in IbanRx.Matches(text))
                {
                    // The pattern can run on into a following word in capitals ("... 32 REF"), so drop
                    // trailing groups until the number checks out.
                    string v = m.Value;
                    while (!IsIban(v))
                    {
                        int sp = v.LastIndexOf(' ');
                        if (sp < 15) { v = ""; break; }
                        v = v.Substring(0, sp);
                    }
                    if (v.Length > 0) hits.Add(new DetailHit(m.Index, v.Length, DetailKind.BankAccount));
                }
            if ((kinds & DetailKind.Date) != 0)
                foreach (Match m in DateRx.Matches(text))
                    if (IsPlausibleDate(m.Value)) hits.Add(new DetailHit(m.Index, m.Length, DetailKind.Date));
            if ((kinds & (DetailKind.Card | DetailKind.Phone)) != 0)
            {
                foreach (Match m in DigitRunRx.Matches(text))
                {
                    int len = TrimTrailingPunctuation(text, m.Index, m.Length);
                    string run = text.Substring(m.Index, len);
                    string digits = new string(run.Where(char.IsDigit).ToArray());
                    if ((kinds & DetailKind.Card) != 0 && digits.Length >= 13 && digits.Length <= 19 && IsLuhn(digits) && !run.Contains('(') && !run.StartsWith("+"))
                        hits.Add(new DetailHit(m.Index, len, DetailKind.Card));
                    else if ((kinds & DetailKind.Phone) != 0 && LooksLikePhone(run, digits))
                        hits.Add(new DetailHit(m.Index, len, DetailKind.Phone));
                }
            }
            return Settle(hits);
        }

        // Longest first; a hit that overlaps one already kept is dropped (a date inside a phone run, and so on).
        private static List<DetailHit> Settle(List<DetailHit> hits)
        {
            var kept = new List<DetailHit>();
            foreach (var h in hits.OrderByDescending(h => h.Length).ThenBy(h => h.Start))
                if (!kept.Any(k => h.Start < k.End && k.Start < h.End)) kept.Add(h);
            kept.Sort((a, b) => a.Start.CompareTo(b.Start));
            return kept;
        }

        private static int TrimTrailingPunctuation(string text, int start, int len)
        {
            while (len > 0 && ".,;:!?)]}'\"-".IndexOf(text[start + len - 1]) >= 0)
            {
                // Keep a closing bracket that has its opening one inside the match, as in a phone's (01).
                char c = text[start + len - 1];
                if (c == ')' && text.IndexOf('(', start, len) >= 0) break;
                len--;
            }
            return len;
        }

        private static bool LooksLikePhone(string run, string digits)
        {
            if (digits.Length < 7 || digits.Length > 15) return false;
            // 2026-12-19 and the like are dates, whether or not dates are being looked for.
            if (DateRx.IsMatch(run)) return false;
            // Money in columns (1 500.00 2 300.00) rather than a phone.
            if (Regex.IsMatch(run, @"\.\d{2}(?: |$)")) return false;
            // Plain numbers with no separators and no + are more often amounts or reference numbers.
            bool separated = run.Any(c => c == ' ' || c == '-' || c == '.' || c == '(' ) || run.StartsWith("+");
            if (!separated && digits.Length < 10) return false;
            // A dotted run like 1.234.567 or 3.14159 reads as a number, not a phone.
            if (run.Contains('.') && !run.Contains(' ') && !run.Contains('-') && !run.StartsWith("+")) return false;
            return true;
        }

        /// <summary>The Luhn check that payment card numbers pass.</summary>
        public static bool IsLuhn(string digits)
        {
            int sum = 0;
            bool dbl = false;
            for (int i = digits.Length - 1; i >= 0; i--)
            {
                int d = digits[i] - '0';
                if (d < 0 || d > 9) return false;
                if (dbl) { d *= 2; if (d > 9) d -= 9; }
                sum += d;
                dbl = !dbl;
            }
            return sum % 10 == 0 && digits.Any(c => c != '0');
        }

        /// <summary>The ISO 13616 mod-97 check that every IBAN passes.</summary>
        public static bool IsIban(string value)
        {
            string s = new string(value.Where(c => c != ' ').ToArray()).ToUpperInvariant();
            if (s.Length < 15 || s.Length > 34) return false;
            string moved = s.Substring(4) + s.Substring(0, 4);
            int rem = 0;
            foreach (char c in moved)
            {
                if (c >= '0' && c <= '9') rem = (rem * 10 + (c - '0')) % 97;
                else if (c >= 'A' && c <= 'Z') { int v = c - 'A' + 10; rem = (rem * 100 + v) % 97; }
                else return false;
            }
            return rem == 1;
        }

        private static bool IsPlausibleDate(string value)
        {
            // Numeric forms: one of the parts must be a month (1-12) and another a day (1-31).
            var parts = Regex.Split(value, @"[/.\-]");
            if (parts.Length == 3 && parts.All(p => p.All(char.IsDigit)))
            {
                int a = int.Parse(parts[0], CultureInfo.InvariantCulture);
                int b = int.Parse(parts[1], CultureInfo.InvariantCulture);
                int c = int.Parse(parts[2], CultureInfo.InvariantCulture);
                if (parts[0].Length == 4) return b >= 1 && b <= 12 && c >= 1 && c <= 31;
                bool dayMonth = a >= 1 && a <= 31 && b >= 1 && b <= 12;
                bool monthDay = a >= 1 && a <= 12 && b >= 1 && b <= 31;
                return dayMonth || monthDay;
            }
            return true;
        }
    }
}
