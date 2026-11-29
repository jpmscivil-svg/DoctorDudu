using System.IO;
using System.Text.Json;

namespace DoctorDudu.Desktop;

/// <summary>The owner's few remembered choices. Online research stays off unless the owner switched it on.</summary>
internal static class Settings
{
    private sealed record File1(bool OnlineResearch, bool NameLookup = false, string? LgTvAddress = null);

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
    public static string? LoadLgTvAddress(string path) => Load(path).LgTvAddress;
    public static void SaveLgTvAddress(string path, string address) => Save(path, Load(path) with { LgTvAddress = address });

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
