using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AOOSTAR.Infrastructure.Ipc;
using Xunit;

namespace AOOSTAR.Guardian.Tests;

public class CommunityImageTests
{
    [Fact]
    public void PackagePinAndBothImageDigestsAreRequired()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var exe = Path.Combine(directory.FullName, "AOOSTARController.UI.exe");
            var dll = Path.ChangeExtension(exe, ".dll");
            File.WriteAllText(exe, "host");
            File.WriteAllText(dll, "managed");
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var verifier = new CommunityImageVerifier(new HashSet<string> { cert.GetCertHashString(HashAlgorithmName.SHA256) });
            Assert.False(verifier.Verify(exe, null).Verified);
            var hash = new FileImageHashProvider();
            var record = Encoding.ASCII.GetBytes($"AOOSTAR-UI-v1\n{hash.ComputeSha256(exe)}\n{hash.ComputeSha256(dll)}");
            File.WriteAllBytes(exe + ".sha256", record);
            var signed = new SignedCms(new ContentInfo(record), true);
            signed.ComputeSignature(new CmsSigner(cert) { IncludeOption = X509IncludeOption.EndCertOnly });
            File.WriteAllBytes(exe + ".sha256.p7s", signed.Encode());
            using (var handle = File.OpenHandle(exe))
            {
                Assert.True(verifier.Verify(exe, handle).Verified);
                Assert.False(new CommunityImageVerifier(new HashSet<string> { new string('A', 64) }).Verify(exe, handle).Verified);
            }
            File.AppendAllText(dll, "tamper");
            Assert.False(verifier.Verify(exe, null).Verified);
            File.WriteAllText(dll, "managed");
            File.AppendAllText(exe, "tamper");
            Assert.False(verifier.Verify(exe, null).Verified);
            File.WriteAllText(exe, "host");
            File.AppendAllText(exe + ".sha256", "tamper");
            Assert.False(verifier.Verify(exe, null).Verified);
        }
        finally { directory.Delete(recursive: true); }
    }
}
