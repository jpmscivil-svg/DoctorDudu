using System.Globalization;
using System.IO;
using System.Text.Json;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Desktop;

/// <summary>
/// G4c gate L6: the read-only boot check on ONE box the owner named and consented to ("Run Boot Check.cmd").
/// It reads only that box (every other box is treated as not added), never sends a change, a screen or a cache
/// command (the workspace has no change module), and saves only capabilities and timings: never the boot id, the
/// Android id, the address, app names or the firmware string.
/// </summary>
internal static class BootProbe
{
    public static async Task<string> RunAsync(AdbHostClient client, InstallationSecret secret, IEnrolment enrolment, string address, string outFolder, string databaseFolder)
    {
        var started = DateTimeOffset.Now;
        var one = new LiveDiscovery(client, secret, enrolment);
        var key = one.KeyForAddress(address);
        if (key is null) return Save(outFolder, new { at = started, result = "not a home-network address" });
        if (!enrolment.TryGet(key, out _)) return Save(outFolder, new { at = started, result = "this box was not added in Doctor Dudu, so it was not read" });
        var discovery = new LiveDiscovery(client, secret, new OneBoxEnrolment(enrolment, key));
        await discovery.ConnectAsync(address, CancellationToken.None);
        var found = await discovery.DiscoverAsync(CancellationToken.None);
        if (found.Sources.Count != 1) return Save(outFolder, new { at = started, result = "the box was not found or not ready", problem = found.Problem is null ? null : "adb problem" });
        var source = found.Sources[0];
        Directory.CreateDirectory(databaseFolder);
        // No change module: this workspace cannot send anything but registered reads.
        using var ws = new Workspace(found.Sources, Path.Combine(databaseFolder, "boot-check-" + Guid.NewGuid().ToString("N") + ".db"), TimeProvider.System);
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var view = await ws.ScanAsync(source.DeviceId, CancellationToken.None);
        var scanMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var firstBoot = source.BootId;
        // Two more identity-bound reads a few seconds apart: the boot id must stay the same (a restart would end the session).
        var inspector = new DeviceInspector(source.Reader, TimeProvider.System);
        var times = new List<double>();
        for (var i = 0; i < 2; i++)
        {
            await Task.Delay(2000);
            var t = System.Diagnostics.Stopwatch.GetTimestamp();
            await inspector.ReadFingerprintAsync(CancellationToken.None);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        var roles = await inspector.ReadProtectedRolesAsync(Workspace.UserId, CancellationToken.None);
        var result = new
        {
            at = started,
            checkedBox = "the one box named (address not recorded)",
            android = view.Device.Firmware.AndroidRelease,
            sdk = view.Device.Firmware.SdkLevel,
            identity = source.IdentityFingerprint.IsEmpty ? "not confirmed" : "confirmed (keyed; nothing raw kept)",
            bootId = view.BootCheck.ToString(),
            bootIdShape = string.IsNullOrEmpty(firstBoot) ? "none" : "uuid",
            bootIdStableAcrossReads = !string.IsNullOrEmpty(firstBoot) && source.SessionValid && source.BootId == firstBoot,
            sessionStillValid = source.SessionValid,
            firmwareFingerprintRead = view.Device.Firmware.BuildFingerprint != "unknown",
            user0PackagesComplete = view.Snapshot.InventoryComplete,
            protectedRolesReadable = roles is not null,
            scanMs = Math.Round(scanMs),
            boundReadMs = times.Select(t => Math.Round(t)).ToList(),
            changesSent = 0,
        };
        return Save(outFolder, result);
    }

    private static string Save(string folder, object result)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"boot-check-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }
}
