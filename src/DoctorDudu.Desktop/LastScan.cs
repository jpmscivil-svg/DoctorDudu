using System.IO;
using System.Text.Json;
using DoctorDudu.Application;

namespace DoctorDudu.Desktop;

/// <summary>Writes the latest live scan of a box to the local diagnostics folder (user's app data, never the repository).</summary>
internal static class LastScan
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static void Save(string folder, DeviceView view)
    {
        if (view.Device.IsSimulated) return;
        try
        {
            Directory.CreateDirectory(folder);
            var s = view.Snapshot;
            var doc = new
            {
                takenAt = s.TakenAt,
                manufacturer = view.Device.Manufacturer,
                model = view.Device.Model,
                fingerprint = view.Device.Firmware.BuildFingerprint,
                android = s.AndroidRelease.Value,
                sdk = s.SdkLevel.Value,
                packages = s.Packages.Select(p => new
                {
                    id = p.PackageId,
                    status = p.Status.ToString(),
                    problem = p.Problem,
                    system = p.State?.IsSystem,
                    state = p.State?.EnabledState.ToString(),
                    version = p.State?.VersionName,
                }),
                settings = s.Settings.Select(x => new { key = x.Key, status = x.Status.ToString(), value = x.Value }),
                thermal = new { status = s.Thermal.Status.ToString(), value = s.Thermal.Value },
            };
            var name = string.Concat(view.Device.Model.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            File.WriteAllText(Path.Combine(folder, $"last-scan-{name}.json"), JsonSerializer.Serialize(doc, Options));
        }
        catch (IOException)
        {
            // Diagnostics only: a failed write must never affect the scan.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
