using System.Security.Cryptography;
using System.Text;
using AOOSTAR.Infrastructure.Capability;
using Microsoft.Win32.SafeHandles;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// The community build has no Windows publisher signature. Check a detached CMS
/// record for the UI apphost and managed assembly against the single application
/// pin provisioned at install time. This never grants Windows publisher trust.
/// </summary>
public sealed class CommunityImageVerifier(IReadOnlySet<string> pins) : IClientImageVerifier
{
    public AuthenticodeResult Verify(string imagePath, SafeFileHandle? fileHandle)
    {
        if (pins.Count != 1 || pins.First().Length != 64 ||
            !string.Equals(Path.GetFileName(imagePath), "AOOSTARController.UI.exe", StringComparison.OrdinalIgnoreCase))
            return AuthenticodeResult.Failed(AuthenticodeFailure.ExplicitDistrust, 0);

        try
        {
            var record = new CmsSignatureVerifier(pins).Verify(imagePath + ".sha256");
            if (!record.IsTrusted)
                return AuthenticodeResult.Failed(AuthenticodeFailure.NoSignature, 0);

            // The resolver holds the probed process image open until the handshake ends.
            using var own = fileHandle is null ? File.OpenHandle(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            using var assembly = File.OpenHandle(Path.ChangeExtension(imagePath, ".dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var hashes = new FileImageHashProvider();
            var content = "AOOSTAR-UI-v1\n" + hashes.ComputeSha256(fileHandle ?? own!) + "\n" + hashes.ComputeSha256(assembly);
            var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(content)));
            return record.ContentSha256 == expected
                ? AuthenticodeResult.Trusted(pins.First())
                : AuthenticodeResult.Failed(AuthenticodeFailure.BadDigest, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return AuthenticodeResult.Failed(AuthenticodeFailure.Other, e.HResult);
        }
    }
}
