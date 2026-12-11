using System.IO;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using StealthPDF.Services;
using Xunit;

namespace StealthPDF.Tests
{
    public class PdfSecurityTests
    {
        private static string MakePdf(string dir, string name, string? user, string? owner, int pages = 1)
        {
            var doc = new PdfDocument();
            for (int i = 0; i < pages; i++) doc.AddPage();
            if (owner is not null)
            {
                if (user is not null) doc.SecuritySettings.UserPassword = user;
                doc.SecuritySettings.OwnerPassword = owner;
                doc.SecuritySettings.PermitPrint = false;
            }
            var path = Path.Combine(dir, name);
            doc.Save(path);
            return path;
        }

        [Fact]
        public void Detects_PermissionsOnly_And_OpenPassword_AndPlain()
        {
            var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Assert.False(PdfSecurity.HasEncryption(MakePdf(dir, "plain.pdf", null, null)));
                Assert.True(PdfSecurity.HasEncryption(MakePdf(dir, "owner.pdf", null, "o")));
                Assert.True(PdfSecurity.HasEncryption(MakePdf(dir, "user.pdf", "u", "o")));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void Finds_Encrypt_FarFromTheEnd_ViaStartxref()
        {
            // Trailer dictionary placed early, followed by a long run of padding before startxref,
            // the way a big cross-reference stream pushes /Encrypt away from the end of the file.
            var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var head = "%PDF-1.7\n" + new string('%', 9000) + "\n";
                var xrefAt = head.Length;
                var body = head + "9 0 obj\n<< /Type /XRef /Encrypt 5 0 R /Size 10 >>\nstream\n" +
                           new string('x', 20000) + "\nendstream\nendobj\nstartxref\n" + xrefAt + "\n%%EOF\n";
                var path = Path.Combine(dir, "xrefstream.pdf");
                File.WriteAllText(path, body, System.Text.Encoding.ASCII);
                Assert.True(PdfSecurity.HasEncryption(path));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void StartXref_ParsesOffset()
        {
            Assert.Equal(12345, PdfSecurity.StartXref("trailer\n<<>>\nstartxref\r\n12345\n%%EOF"));
            Assert.Equal(-1, PdfSecurity.StartXref("no keyword here"));
        }

        [Fact]
        public void MissingOrEmptyFile_IsNotEncrypted()
        {
            Assert.False(PdfSecurity.HasEncryption(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pdf")));
        }
    }
}
