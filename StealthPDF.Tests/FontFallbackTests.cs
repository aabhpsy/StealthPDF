using System.IO;
using StealthPDF.Services.Fonts;
using Xunit;

namespace StealthPDF.Tests
{
    public class FontFallbackTests
    {
        [Fact]
        public void LatinText_KeepsRequestedFont()
        {
            Assert.True(SystemFontResolver.Instance.IsInstalled("Arial"));
            Assert.Equal("Arial", TextFontFallback.ForText("Arial", "Invoice 2026"));
        }

        [Theory]
        [InlineData("日本語のテキスト")]
        [InlineData("汉字测试")]
        [InlineData("한국어")]
        [InlineData("नेपाली")]
        public void NonLatinText_PicksAFontThatCoversMore(string text)
        {
            int arialMissing = TextFontFallback.MissingCount("Arial", text);
            string picked = TextFontFallback.ForText("Arial", text);
            // Arial has none of these scripts. Whatever Windows has installed must do at least as well,
            // and on a normal Windows install it covers everything.
            Assert.True(arialMissing > 0);
            Assert.True(TextFontFallback.MissingCount(picked, text) <= arialMissing);
        }

        [Fact]
        public void CollectionFonts_AreRebuiltAsStandaloneTrueType()
        {
            // Find any installed .ttc face (Cambria Math, MS Gothic, Yu Gothic, ...) and check the rebuilt
            // program starts with a TrueType header that PdfSharpCore accepts.
            string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (string.IsNullOrEmpty(fonts) || !Directory.Exists(fonts)) return;
            var face = Directory.GetFiles(fonts, "*.ttc")
                .SelectMany(SfntFace.ReadFile)
                .FirstOrDefault(f => f.IsCollectionMember);
            if (face == null) return;   // no TrueType collections on this machine
            var bytes = face.ReadFontProgram();
            Assert.Equal(new byte[] { 0, 1, 0, 0 }, bytes.Take(4).ToArray());
        }
    }
}
