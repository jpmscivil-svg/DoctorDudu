using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Android.Read;

public enum IdentityDigestStatus { Usable, NoIdOnDevice, Unreadable }

/// <summary>
/// Parses the device's "sha256sum" output for the identity read. A digest of an empty or "null" ID is
/// recognised (the host computes those itself) and rejected, so such boxes can never share an identity.
/// </summary>
public static partial class IdentityDigestParser
{
    public static (IdentityDigestStatus Status, byte[]? Digest) Parse(string stdout, string saltHex, int userId)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var line = stdout.Replace("\r", "", StringComparison.Ordinal).Trim();
        if (line == "DD_ID_INVALID") return (IdentityDigestStatus.NoIdOnDevice, null);
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[1] != "-" || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit))
            return (IdentityDigestStatus.Unreadable, null);
        var digest = Convert.FromHexString(parts[0]);
        // Known placeholder IDs (the Android 2.2 era emulator bug value, and all zeros) never count as an identity.
        foreach (var bad in new[] { "", "null", string.Concat("9774d56d", "682e549c"), new string('0', 16) })
        {
            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(ShellCommand.IdentityPreimage(saltHex, userId, bad)));
            if (CryptographicOperations.FixedTimeEquals(expected, digest)) return (IdentityDigestStatus.NoIdOnDevice, null);
        }
        return (IdentityDigestStatus.Usable, digest);
    }

    /// <summary>
    /// Splits an identity-bound read: the identity proof, <see cref="ShellCommand.BoundMarker"/>, the boot id line (empty
    /// if the box does not let the shell read it), <see cref="ShellCommand.BootMarker"/>, then the data. Missing markers
    /// mean the data cannot be trusted.
    /// </summary>
    public static (IdentityDigestStatus Status, byte[]? Digest, string? BootId, string? Data) ParseBound(string stdout, string saltHex, int userId)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var text = stdout.Replace("\r", "", StringComparison.Ordinal);
        var marker = text.IndexOf(ShellCommand.BoundMarker + "\n", StringComparison.Ordinal);
        if (marker < 0) return (IdentityDigestStatus.Unreadable, null, null, null);
        var afterId = marker + ShellCommand.BoundMarker.Length + 1;
        var boot = text.IndexOf(ShellCommand.BootMarker + "\n", afterId, StringComparison.Ordinal);
        if (boot < 0) return (IdentityDigestStatus.Unreadable, null, null, null);
        var (status, digest) = Parse(text[..marker], saltHex, userId);
        var bootText = text[afterId..boot].Trim();
        var bootId = BootIdShape().IsMatch(bootText) ? bootText : "";
        return (status, digest, bootId, text[(boot + ShellCommand.BootMarker.Length + 1)..]);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z")]
    private static partial System.Text.RegularExpressions.Regex BootIdShape();
}
