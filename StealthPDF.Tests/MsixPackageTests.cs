using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace StealthPDF.Tests
{
    // Guards the Microsoft Store package template: it must stay valid XML once filled in, and every
    // logo it names must have its images in build/msix/Assets, or MakeAppx / Partner Center reject it.
    public class MsixPackageTests
    {
        private static string RepoPath(string relative)
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate) || Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException(relative);
        }

        private static XDocument FilledManifest()
        {
            var text = File.ReadAllText(RepoPath(Path.Combine("build", "msix", "AppxManifest.xml")))
                .Replace("@@IDENTITY_NAME@@", "Test.StealthPDF")
                .Replace("@@PUBLISHER@@", "CN=Test")
                .Replace("@@PUBLISHER_DISPLAY_NAME@@", "Test")
                .Replace("@@VERSION@@", "1.2.3.0");
            Assert.DoesNotMatch("@@[A-Z_]+@@", text);
            return XDocument.Parse(text);
        }

        [Fact]
        public void Manifest_IsValidAndLaunchesTheApp()
        {
            var doc = FilledManifest();
            var app = doc.Descendants().Single(e => e.Name.LocalName == "Application");
            Assert.Equal("StealthPDF.exe", (string?)app.Attribute("Executable"));
            Assert.Equal("Windows.FullTrustApplication", (string?)app.Attribute("EntryPoint"));
            Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "FileType" && e.Value == ".pdf");
        }

        [Fact]
        public void EveryLogoInTheManifest_HasImages()
        {
            var doc = FilledManifest();
            var assets = RepoPath(Path.Combine("build", "msix", "Assets"));
            var logos = doc.Descendants()
                .SelectMany(e => e.Attributes().Select(a => a.Value).Append(e.HasElements ? "" : e.Value))
                .Where(v => v.StartsWith(@"Assets\", StringComparison.Ordinal))
                .Distinct().ToList();
            Assert.NotEmpty(logos);
            foreach (var logo in logos)
            {
                var stem = Path.GetFileNameWithoutExtension(logo.Substring(@"Assets\".Length));
                // Either the plain file or resource-qualified variants (Name.scale-100.png, ...).
                bool found = File.Exists(Path.Combine(assets, stem + ".png"))
                    || Directory.GetFiles(assets, stem + ".*.png").Length > 0;
                Assert.True(found, $"No images for {logo}");
            }
        }
    }
}
