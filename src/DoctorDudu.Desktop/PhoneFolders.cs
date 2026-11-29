using System.IO;

namespace DoctorDudu.Desktop;

/// <summary>The folders on this PC that sync to the owner's phone: OneDrive and Google Drive (for desktop).</summary>
internal static class PhoneFolders
{
    public static IReadOnlyList<(string Name, string Path)> Find()
    {
        var found = new List<(string, string)>();
        var oneDrive = Environment.GetEnvironmentVariable("OneDriveConsumer") ?? Environment.GetEnvironmentVariable("OneDrive");
        if (oneDrive is { Length: > 0 } && Directory.Exists(oneDrive)) found.Add(("OneDrive", oneDrive));
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                var myDrive = Path.Combine(d.RootDirectory.FullName, "My Drive");
                if (d.IsReady && Directory.Exists(myDrive)) { found.Add(("Google Drive", myDrive)); break; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that is not ready is simply skipped.
            }
        }
        return found;
    }

    /// <summary>Writes the file into a "Doctor Dudu" folder in each, replacing the previous copy. Returns a message for the owner.</summary>
    public static string Save(string fileName, string html)
    {
        var done = new List<string>();
        var failed = new List<string>();
        foreach (var (name, root) in Find())
        {
            try
            {
                var folder = Path.Combine(root, "Doctor Dudu");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, fileName), html);
                done.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(name);
            }
        }
        if (done.Count == 0)
            return failed.Count > 0 ? $"Could not save to {string.Join(" or ", failed)}." : "No OneDrive or Google Drive folder found on this PC.";
        return $"Checklist saved to {string.Join(" and ", done)} > Doctor Dudu > {fileName}. On your phone, open it from the app (choose Chrome if it shows code)."
            + (failed.Count > 0 ? $" Could not save to {string.Join(", ", failed)}." : "");
    }
}
