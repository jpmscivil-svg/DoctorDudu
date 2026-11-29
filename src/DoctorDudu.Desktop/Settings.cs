using System.IO;
using System.Text.Json;

namespace DoctorDudu.Desktop;

/// <summary>The owner's few remembered choices. Online research stays off unless the owner switched it on.</summary>
internal static class Settings
{
    private sealed record File1(bool OnlineResearch, bool NameLookup = false, string? LgTvAddress = null,
        List<string>? LgTvAddresses = null, Dictionary<string, List<string>>? LgPrivacyDone = null,
        Dictionary<string, string?>? AdbEnrolled = null, List<string>? AdbAddresses = null, List<string>? WriteAllowed = null,
        string? AdbHash = null);

    private static File1 Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<File1>(File.ReadAllText(path)) ?? new File1(false) : new File1(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new File1(false);
        }
    }

    public static bool LoadOnlineResearch(string path) => Load(path).OnlineResearch;
    public static bool LoadNameLookup(string path) => Load(path).NameLookup;
    public static void SaveOnlineResearch(string path, bool on) => Save(path, Load(path) with { OnlineResearch = on });
    public static void SaveNameLookup(string path, bool on) => Save(path, Load(path) with { NameLookup = on });
    /// <summary>The LG TVs the owner added (home-network addresses), including the one remembered by earlier versions.</summary>
    public static IReadOnlyList<string> LoadLgTvAddresses(string path)
    {
        var f = Load(path);
        return (f.LgTvAddresses ?? []).Concat(f.LgTvAddress is { Length: > 0 } a ? [a] : []).Distinct(StringComparer.Ordinal).ToList();
    }

    public static void SaveLgTvAddresses(string path, IReadOnlyList<string> addresses) =>
        Save(path, Load(path) with { LgTvAddresses = addresses.ToList(), LgTvAddress = null });

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> LoadLgPrivacyDone(string path) =>
        (Load(path).LgPrivacyDone ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.Ordinal);

    public static void SaveLgPrivacyDone(string path, string address, IReadOnlyList<string> done)
    {
        var f = Load(path);
        var map = f.LgPrivacyDone ?? new Dictionary<string, List<string>>(StringComparer.Ordinal);
        map[address] = done.ToList();
        Save(path, f with { LgPrivacyDone = map });
    }

    /// <summary>Android boxes the owner added: keyed hashes of adb serials (never the serial) and the identity first seen.</summary>
    public sealed class Enrolment(string path) : DoctorDudu.Transport.Live.IEnrolment
    {
        public bool TryGet(string serialKey, out Guid? identity)
        {
            identity = null;
            if (Load(path).AdbEnrolled is not { } map || !map.TryGetValue(serialKey, out var id)) return false;
            identity = Guid.TryParse(id, out var g) ? g : null;
            return true;
        }

        public void Set(string serialKey, Guid? identity)
        {
            var f = Load(path);
            var map = f.AdbEnrolled ?? new Dictionary<string, string?>(StringComparer.Ordinal);
            map[serialKey] = identity?.ToString("D");
            Save(path, f with { AdbEnrolled = map });
        }

        public string? KeyFor(Guid identity, string except) =>
            Load(path).AdbEnrolled?.FirstOrDefault(kv => kv.Value == identity.ToString("D") && kv.Key != except).Key;

        public void Remove(string serialKey)
        {
            var f = Load(path);
            if (f.AdbEnrolled is { } map && map.Remove(serialKey)) Save(path, f with { AdbEnrolled = map });
        }
    }

    /// <summary>Box addresses the owner typed, reconnected when Doctor Dudu starts (its own adb server starts empty).</summary>
    public static IReadOnlyList<string> LoadAdbAddresses(string path) => Load(path).AdbAddresses ?? [];

    public static void AddAdbAddress(string path, string address)
    {
        var f = Load(path);
        var list = f.AdbAddresses ?? [];
        if (!list.Contains(address, StringComparer.Ordinal)) list.Add(address);
        Save(path, f with { AdbAddresses = list });
    }

    public static string? LoadAdbHash(string path) => Load(path).AdbHash;

    public static void SaveAdbHash(string path, string hash) => Save(path, Load(path) with { AdbHash = hash });

    /// <summary>Devices the owner has allowed changes on (DD-065). Everything else is read-only.</summary>
    public static IReadOnlyList<Guid> LoadWriteAllowed(string path) =>
        (Load(path).WriteAllowed ?? []).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();

    public static void SaveWriteAllowed(string path, IEnumerable<Guid> ids) =>
        Save(path, Load(path) with { WriteAllowed = ids.Select(g => g.ToString("D")).ToList() });

    private static void Save(string path, File1 value)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not remembered this time; the switch still works for this session.
        }
    }
}
