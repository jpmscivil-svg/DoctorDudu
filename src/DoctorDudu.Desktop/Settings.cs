using System.IO;
using System.Text.Json;

namespace DoctorDudu.Desktop;

/// <summary>The owner's few remembered choices. Online research stays off unless the owner switched it on.</summary>
internal static class Settings
{
    private sealed record File1(bool OnlineResearch, bool NameLookup = false, string? LgTvAddress = null,
        List<string>? LgTvAddresses = null, Dictionary<string, List<string>>? LgPrivacyDone = null);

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
