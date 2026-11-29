namespace DoctorDudu.Domain;

/// <summary>Identity confidence tiers from architecture 15 ADR-I3.</summary>
public enum IdentityTier
{
    /// <summary>Unique enrolled fingerprint and a reliable serial.</summary>
    A,
    /// <summary>Unique enrolled fingerprint; serial missing or a known placeholder.</summary>
    B,
    /// <summary>Missing, duplicate or unresolved identity: read-only forever until re-enrolled.</summary>
    C,
}

public static class IdentityTierText
{
    public static string Describe(IdentityTier tier) => tier switch
    {
        IdentityTier.A => "Strong: unique fingerprint and reliable serial",
        IdentityTier.B => "Good: unique fingerprint, serial is a shared placeholder",
        IdentityTier.C => "Weak: read-only until re-enrolled",
        _ => "Unknown",
    };
}

public static class SerialNumbers
{
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "unknown", "0123456789ABCDEF", "0000000000000000", "1234567890ABCDEF", "null",
    };

    /// <summary>True when a serial is empty, a known placeholder, or a single repeated character.</summary>
    public static bool IsPlaceholder(string? serial)
    {
        if (serial is null) return true;
        var s = serial.Trim();
        if (Placeholders.Contains(s)) return true;
        return s.Length > 0 && s.All(c => c == s[0]);
    }
}

/// <summary>Firmware epoch: plans and exact-build evidence are only valid within one epoch.</summary>
public sealed record FirmwareEpoch(string BuildFingerprint, string AndroidRelease, int SdkLevel)
{
    public string Short => $"Android {AndroidRelease} (API {SdkLevel})";
}

public enum ConnectionKind
{
    Simulated,
    WirelessTls,
    LegacyTcpPlaintext,
    Usb,
}

/// <summary>A device record. DeviceId is a random local key, never derived from an identifier.</summary>
public sealed record DeviceRecord(
    Guid DeviceId,
    string Alias,
    string Manufacturer,
    string Model,
    bool SerialIsPlaceholder,
    IdentityTier Tier,
    FirmwareEpoch Firmware,
    ConnectionKind Connection,
    bool IsSimulated);
