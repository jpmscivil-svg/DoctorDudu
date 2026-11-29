using System.IO;
using System.Text.Json;

namespace DoctorDudu.Desktop;

/// <summary>The owner's few remembered choices. Online research stays off unless the owner switched it on.</summary>
internal static class Settings
{
    private sealed record File1(bool OnlineResearch);

    public static bool LoadOnlineResearch(string path)
    {
        try
        {
            return File.Exists(path) && (JsonSerializer.Deserialize<File1>(File.ReadAllText(path))?.OnlineResearch ?? false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void SaveOnlineResearch(string path, bool on)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new File1(on)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not remembered this time; the switch still works for this session.
        }
    }
}
