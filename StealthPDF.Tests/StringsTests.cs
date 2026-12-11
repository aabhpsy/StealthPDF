using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace StealthPDF.Tests
{
    // Guards the English strings file: a duplicate key crashes the app at startup, and a key used in
    // MainWindow.xaml or the guide but missing here shows the raw key name to the user.
    public class StringsTests
    {
        private static string RepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException(relative);
        }

        private static List<string> EnglishKeys() =>
            Regex.Matches(File.ReadAllText(RepoFile(Path.Combine("Strings", "en-US.xaml"))), "x:Key=\"([^\"]+)\"")
                 .Cast<Match>().Select(m => m.Groups[1].Value).ToList();

        [Fact]
        public void EnglishStrings_HaveNoDuplicateKeys()
        {
            var dupes = EnglishKeys().GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.Empty(dupes);
        }

        [Fact]
        public void MainWindow_UsesOnlyKeysThatExist()
        {
            var keys = new HashSet<string>(EnglishKeys());
            var xaml = File.ReadAllText(RepoFile("MainWindow.xaml"));
            var missing = Regex.Matches(xaml, "DynamicResource (Str_[A-Za-z0-9_]+)")
                               .Cast<Match>().Select(m => m.Groups[1].Value)
                               .Distinct().Where(k => !keys.Contains(k)).ToList();
            Assert.Empty(missing);
        }

        [Fact]
        public void EveryGuideTopic_HasTitleWhatWhereAndAStep()
        {
            var keys = new HashSet<string>(EnglishKeys());
            var guide = File.ReadAllText(RepoFile("Guide.cs"));
            var topics = Regex.Matches(guide, "new\\(\"([A-Za-z]+)\",").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(topics);
            foreach (var t in topics)
                foreach (var part in new[] { "Title", "What", "Where", "S1" })
                    Assert.True(keys.Contains($"Str_Guide_{t}_{part}"), $"Str_Guide_{t}_{part} is missing");
        }

        [Fact]
        public void AppCode_LooksUpOnlyKeysThatExist()
        {
            // Loc("Str_X") / LocF("Str_X", ...) in the app's own .cs files. Keys built at run time
            // ("Str_Compress_" + level) end in an underscore and are skipped.
            var keys = new HashSet<string>(EnglishKeys());
            var root = Path.GetDirectoryName(RepoFile("MainWindow.xaml"))!;
            var missing = new List<string>();
            foreach (var file in Directory.GetFiles(root, "*.cs", SearchOption.TopDirectoryOnly))
                foreach (Match m in Regex.Matches(File.ReadAllText(file), "\\bLocF?\\(\"(Str_[A-Za-z0-9_]+)\""))
                {
                    var k = m.Groups[1].Value;
                    if (!k.EndsWith("_") && !keys.Contains(k)) missing.Add($"{Path.GetFileName(file)}: {k}");
                }
            Assert.Empty(missing.Distinct());
        }
    }
}
