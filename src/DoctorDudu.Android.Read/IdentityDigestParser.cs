using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Android.Read;

public enum IdentityDigestStatus { Usable, NoIdOnDevice, Unreadable }

/// <summary>
/// Parses the device's "sha256sum" output for the identity read. A digest of an empty or "null" ID is
/// recognised (the host computes those itself) and rejected, so such boxes can never share an identity.
/// </summary>
public static class IdentityDigestParser
{
    public static (IdentityDigestStatus Status, byte[]? Digest) Parse(string stdout, string saltHex, int userId)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var line = stdout.Replace("\r", "", StringComparison.Ordinal).Trim();
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[1] != "-" || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit))
            return (IdentityDigestStatus.Unreadable, null);
        var digest = Convert.FromHexString(parts[0]);
        foreach (var bad in new[] { "", "null" })
        {
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(ShellCommand.IdentityPreimage(saltHex, userId, bad)));
            if (CryptographicOperations.FixedTimeEquals(expected, digest)) return (IdentityDigestStatus.NoIdOnDevice, null);
        }
        return (IdentityDigestStatus.Usable, digest);
    }
}
