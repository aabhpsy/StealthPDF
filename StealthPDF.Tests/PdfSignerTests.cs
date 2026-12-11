using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using StealthPDF.Services.Signing;
using Xunit;

namespace StealthPDF.Tests
{
    // Signs a PDF with a throwaway self-signed .pfx through the same classes the Sign dialog uses, then
    // checks the embedded CMS signature against the signed byte ranges.
    public class PdfSignerTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-sign-" + Guid.NewGuid().ToString("N"));

        public PdfSignerTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void Sign_WithPfx_ProducesAValidDetachedSignature()
        {
            string input = Path.Combine(_dir, "in.pdf"), output = Path.Combine(_dir, "signed.pdf"), pfx = Path.Combine(_dir, "t.pfx");
            var doc = new PdfDocument();
            doc.AddPage();
            doc.Save(input);

            using (var rsa = RSA.Create())
            {
                rsa.KeySize = 2048;
                var req = new CertificateRequest("CN=StealthPDF Test Signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
                using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
                File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, "pw"));
            }

            var signing = new PfxFileCertificateProvider(pfx, "pw").GetCertificate();
            new PdfSigner().Sign(input, output, signing, new PdfSigner.SignInfo("Approved", "Kathmandu", ""));

            byte[] bytes = File.ReadAllBytes(output);
            string latin = Encoding.GetEncoding("ISO-8859-1").GetString(bytes);
            var br = Regex.Match(latin, @"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]");
            Assert.True(br.Success, "no /ByteRange");
            int a = int.Parse(br.Groups[1].Value), b = int.Parse(br.Groups[2].Value), c = int.Parse(br.Groups[3].Value), d = int.Parse(br.Groups[4].Value);
            Assert.Equal(0, a);
            Assert.Equal(bytes.Length, c + d);

            var signedData = new byte[b + d];
            Buffer.BlockCopy(bytes, a, signedData, 0, b);
            Buffer.BlockCopy(bytes, c, signedData, b, d);

            // /Contents <hex...> sits in the gap between the two ranges, zero-padded after the DER.
            string hex = latin.Substring(b, c - b).Trim().TrimStart('<').TrimEnd('>');
            byte[] der = new byte[hex.Length / 2];
            for (int i = 0; i < der.Length; i++) der[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            der = TrimDer(der);

            var cms = new SignedCms(new ContentInfo(signedData), detached: true);
            cms.Decode(der);
            cms.CheckSignature(verifySignatureOnly: true);   // throws if the bytes or the signature do not match
            Assert.Equal("CN=StealthPDF Test Signer", cms.SignerInfos[0].Certificate!.Subject);
        }

        // Cuts the zero padding after a DER SEQUENCE by reading its own length header.
        private static byte[] TrimDer(byte[] der)
        {
            int len, hdr;
            if ((der[1] & 0x80) == 0) { len = der[1]; hdr = 2; }
            else { int n = der[1] & 0x7F; len = 0; for (int i = 0; i < n; i++) len = (len << 8) | der[2 + i]; hdr = 2 + n; }
            var outBytes = new byte[hdr + len];
            Buffer.BlockCopy(der, 0, outBytes, 0, outBytes.Length);
            return outBytes;
        }
    }
}
