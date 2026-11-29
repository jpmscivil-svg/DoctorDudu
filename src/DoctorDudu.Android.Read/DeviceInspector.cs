using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Android.Read;

public sealed record PackageRow(string PackageId, ObservationStatus Status, PackageObservation? State, string? Problem)
{
    /// <summary>The app's Linux user id, when the dump showed it.</summary>
    public int? Uid { get; init; }
}

/// <summary>What the box is doing on the network: Android's traffic records, and the connections open right now.</summary>
public sealed record NetworkSnapshot(DateTimeOffset ReadAt, Observation<NetworkTraffic> Traffic, Observation<IReadOnlyList<SocketConnection>> Connections)
{
    /// <summary>How many of the connection tables (TCP, TCP6, UDP, UDP6) were read: fewer than all is partial coverage.</summary>
    public int TablesRead { get; init; }
    public int TablesTotal { get; init; }
}

public sealed record SettingRow(SettingsNamespace Namespace, string Key, ObservationStatus Status, string? Value);

public sealed record DeviceSnapshot(
    DateTimeOffset TakenAt,
    Observation<string> Manufacturer,
    Observation<string> Model,
    Observation<string> Fingerprint,
    Observation<string> AndroidRelease,
    Observation<string> SdkLevel,
    bool SerialIsPlaceholder,
    IReadOnlyList<PackageRow> Packages,
    IReadOnlyList<SettingRow> Settings,
    Observation<MemorySnapshot> Memory,
    Observation<StorageSnapshot> Storage,
    Observation<string> Thermal,
    int UserId)
{
    public Observation<string>? SecurityPatch { get; init; }
    public Observation<string>? BuildDateUtc { get; init; }
    public Observation<string>? DisplayId { get; init; }
    public Observation<StorageBreakdown>? StorageBreakdown { get; init; }
    public Observation<IReadOnlyList<ProcessMemory>>? MemoryByProcess { get; init; }
    public NetworkSnapshot? Network { get; init; }
    /// <summary>Apps blocked from running in the background (RUN_ANY_IN_BACKGROUND = ignore).</summary>
    public Observation<IReadOnlySet<string>>? BackgroundBlocked { get; init; }
    /// <summary>True only when the package list was read cleanly in full, so an app missing from it is really gone (DD-068).</summary>
    public bool InventoryComplete { get; init; }
}

/// <summary>Collects a read-only snapshot through the registry. Works with any IReadExecutor.</summary>
public sealed class DeviceInspector(IReadExecutor executor, TimeProvider clock)
{
    /// <summary>Total time allowed for apps read one by one when the bulk read did not settle them.</summary>
    public static TimeSpan FallbackBudget { get; set; } = TimeSpan.FromSeconds(90);

    /// <param name="includeNetwork">Network use is read only when the Network page is opened (lazy), unless asked for here.</param>
    /// <param name="includeProcesses">Per-app memory ("dumpsys meminfo", about 5 s on a Mi Box) is read when the Memory panel is opened, unless asked for here.</param>
    public async Task<DeviceSnapshot> SnapshotAsync(int userId, CancellationToken ct, bool includeNetwork = false, bool includeProcesses = false)
    {
        var now = clock.GetUtcNow();
        // The small reads (system properties and settings) in one shell session instead of one each (G4b).
        // If the batch cannot be split cleanly, each is read on its own as before.
        await PrefetchAsync(
            ReadRegistry.AllowedProps.OrderBy(k => k, StringComparer.Ordinal).Select(k => (ReadRequest)new ReadRequest.GetProp(k))
                .Concat(ReadRegistry.AllowedSettings.OrderBy(x => x.Item2, StringComparer.Ordinal).Select(x => (ReadRequest)new ReadRequest.GetSetting(x.Item1, x.Item2, userId)))
                .ToList(), ct).ConfigureAwait(false);

        async Task<Observation<string>> Prop(string key)
        {
            var output = await Run(new ReadRequest.GetProp(key), ct);
            if (!output.Usable) return Observation<string>.Missing(key, StatusFor(output), "getprop", now, output.Error);
            var (status, value) = GetPropParser.Parse(output.Stdout);
            return status == ObservationStatus.Observed
                ? Observation<string>.Of(key, value!, "getprop", now)
                : Observation<string>.Missing(key, status, "getprop", now);
        }

        var manufacturer = await Prop("ro.product.manufacturer");
        var model = await Prop("ro.product.model");
        var fingerprint = await Prop("ro.build.fingerprint");
        var release = await Prop("ro.build.version.release");
        var sdk = await Prop("ro.build.version.sdk");
        var serial = await Prop("ro.serialno");
        var serialPlaceholder = serial.Status != ObservationStatus.Observed || SerialNumbers.IsPlaceholder(serial.Value);
        // The raw serial goes no further than this method.

        // -u also lists built-in apps removed for this user, so they can be shown and put back.
        var listOut = await Run(new ReadRequest.ListPackages(userId, PackageListKind.IncludingRemoved), ct);
        var rows = new List<PackageRow>();
        var inventoryComplete = false;
        if (listOut.Usable)
        {
            var list = PackageListParser.Parse(listOut.Stdout);
            // Complete only if every line was a package and there was at least one: an empty or odd list never proves absence (DD-068).
            inventoryComplete = list.RejectedLines == 0 && list.Packages.Count > 0;
            var ids = list.Packages;
            // Fast path: every package's block in one read, parsed in one pass with the same rules. Anything it
            // does not settle cleanly is read on its own, exactly as before (never guessed from the bulk text).
            IReadOnlyDictionary<string, PackageDumpResult>? bulk = null;
            if (ids.Count > 1)
            {
                var all = await Run(new ReadRequest.DumpAllPackages(), ct);
                if (all.Usable) bulk = PackageDumpParser.ParseAll(all.Stdout, ids, userId, "dumpsys package", now);
            }
            // Apps the bulk read did not settle are read one by one, within an overall budget, so a box whose bulk
            // format is unknown cannot make a scan run for an hour; what is left is shown as not read (DD-100).
            var budgetEnds = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(FallbackBudget.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            foreach (var id in ids)
            {
                if (bulk is not null && bulk.TryGetValue(id, out var fast) && fast.Status == ObservationStatus.Observed)
                {
                    rows.Add(new PackageRow(id, fast.Status, fast.Package, fast.Problem) { Uid = fast.Uid });
                    continue;
                }
                if (System.Diagnostics.Stopwatch.GetTimestamp() > budgetEnds)
                {
                    rows.Add(new PackageRow(id, ObservationStatus.Stale, null, "Not read: the scan's time budget for one-by-one reads ran out. Rescan to try again."));
                    continue;
                }
                var dump = await Run(new ReadRequest.DumpPackage(id), ct);
                if (!dump.Usable)
                {
                    rows.Add(new PackageRow(id, StatusFor(dump), null, dump.Error));
                    continue;
                }
                var parsed = PackageDumpParser.Parse(dump.Stdout, id, userId, "dumpsys package", now);
                rows.Add(new PackageRow(id, parsed.Status, parsed.Package, parsed.Problem) { Uid = parsed.Uid });
            }
        }

        var settings = new List<SettingRow>();
        foreach (var (ns, key) in ReadRegistry.AllowedSettings.OrderBy(s => s.Item2, StringComparer.Ordinal))
        {
            var o = await Run(new ReadRequest.GetSetting(ns, key, userId), ct);
            if (!o.Usable) { settings.Add(new SettingRow(ns, key, StatusFor(o), null)); continue; }
            var (status, value) = SettingParser.Parse(o.Stdout);
            settings.Add(new SettingRow(ns, key, status, value));
        }

        var memOut = await Run(new ReadRequest.MemInfo(), ct);
        var mem = memOut.Usable && MemInfoParser.Parse(memOut.Stdout) is { } m
            ? Observation<MemorySnapshot>.Of("memory", m, "/proc/meminfo", now, "kB")
            : Observation<MemorySnapshot>.Missing("memory", memOut.Usable ? ObservationStatus.ParseError : StatusFor(memOut), "/proc/meminfo", now);

        var dfOut = await Run(new ReadRequest.DataStorage(), ct);
        var storage = dfOut.Usable && DfParser.Parse(dfOut.Stdout) is { } s
            ? Observation<StorageSnapshot>.Of("storage", s, "df /data", now, "kB")
            : Observation<StorageSnapshot>.Missing("storage", dfOut.Usable ? ObservationStatus.ParseError : StatusFor(dfOut), "df /data", now);

        var thermalOut = await Run(new ReadRequest.Thermal(), ct);
        // A clean exit with no output means the service exists but reports nothing (seen on a real Android 9 box): unsupported, not unreadable.
        var thermal = thermalOut.Usable && thermalOut.Stdout.Trim().Length > 0
            ? Observation<string>.Of("thermal", FirstStatusLine(thermalOut.Stdout), "dumpsys thermalservice", now)
            : Observation<string>.Missing("thermal", thermalOut.Usable ? ObservationStatus.Unsupported : StatusFor(thermalOut), "dumpsys thermalservice", now);

        var patch = await Prop("ro.build.version.security_patch");
        var buildDate = await Prop("ro.build.date.utc");
        var displayId = await Prop("ro.build.display.id");

        var diskOut = await Run(new ReadRequest.DiskStats(), ct);
        var breakdown = diskOut.Usable && DiskStatsParser.Parse(diskOut.Stdout) is { } b
            ? Observation<StorageBreakdown>.Of("storage-breakdown", b, "dumpsys diskstats", now, "bytes")
            : Observation<StorageBreakdown>.Missing("storage-breakdown", diskOut.Usable ? ObservationStatus.Unsupported : StatusFor(diskOut), "dumpsys diskstats", now);

        var procs = includeProcesses ? await ReadMemoryByProcessAsync(ct).ConfigureAwait(false) : null;

        var network = includeNetwork ? await ReadNetworkAsync(ct).ConfigureAwait(false) : null;
        var bgOut = await Run(new ReadRequest.BackgroundBlocked(userId), ct);
        var blocked = bgOut.Usable && AppOpsParser.ParsePackages(bgOut.Stdout) is { } bl
            ? Observation<IReadOnlySet<string>>.Of("background-blocked", bl, "cmd appops query-op", now)
            : Observation<IReadOnlySet<string>>.Missing("background-blocked", bgOut.Usable ? ObservationStatus.ParseError : StatusFor(bgOut), "cmd appops query-op", now);

        return new DeviceSnapshot(now, manufacturer, model, fingerprint, release, sdk, serialPlaceholder,
            rows, settings, mem, storage, thermal, userId)
        {
            Network = network,
            BackgroundBlocked = blocked,
            SecurityPatch = patch,
            BuildDateUtc = buildDate,
            DisplayId = displayId,
            StorageBreakdown = breakdown,
            MemoryByProcess = procs,
            InventoryComplete = inventoryComplete,
        };
    }

    /// <summary>
    /// The apps installed for the user now, only if the list was read cleanly in full; otherwise null, and nothing may
    /// depend on it (DD-084/087). With <paramref name="includeRemoved"/>, built-in apps removed for the user are included.
    /// </summary>
    public async Task<IReadOnlySet<string>?> ReadInstalledSetAsync(int userId, CancellationToken ct, bool includeRemoved = false)
    {
        var o = await Run(new ReadRequest.ListPackages(userId, includeRemoved ? PackageListKind.IncludingRemoved : PackageListKind.All), ct).ConfigureAwait(false);
        if (!o.Usable) return null;
        var list = PackageListParser.Parse(o.Stdout);
        return list.RejectedLines == 0 && list.Packages.Count > 0 ? list.Packages.ToHashSet(StringComparer.Ordinal) : null;
    }

    /// <summary>
    /// Apps holding a protected role now: the keyboard, accessibility services and the Home app. They are protected
    /// whatever their system flag (DD-084). Null if any of the three could not be read.
    /// </summary>
    public async Task<IReadOnlySet<string>?> ReadProtectedRolesAsync(int userId, CancellationToken ct)
    {
        var ime = await Run(new ReadRequest.SecureRole("default_input_method", userId), ct).ConfigureAwait(false);
        if (!ime.Usable) return null;
        var a11y = await Run(new ReadRequest.SecureRole("enabled_accessibility_services", userId), ct).ConfigureAwait(false);
        if (!a11y.Usable) return null;
        var home = await Run(new ReadRequest.HomeActivity(userId), ct).ConfigureAwait(false);
        if (!home.Usable) return null;
        // Strict: anything not clearly understood is "roles unknown", which denies a change (DD-114).
        return ProtectedRoles.ParseStrict(ime.Stdout, a11y.Stdout, home.Stdout).Roles;
    }

    /// <summary>Per-app memory now ("dumpsys meminfo"): slow on a TV box, so read when the Memory panel opens.</summary>
    public async Task<Observation<IReadOnlyList<ProcessMemory>>> ReadMemoryByProcessAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var procOut = await Run(new ReadRequest.MemoryByProcess(), ct).ConfigureAwait(false);
        return procOut.Usable && MemoryByProcessParser.Parse(procOut.Stdout) is { } pl
            ? Observation<IReadOnlyList<ProcessMemory>>.Of("memory-by-process", pl, "dumpsys meminfo", now, "kB")
            : Observation<IReadOnlyList<ProcessMemory>>.Missing("memory-by-process", procOut.Usable ? ObservationStatus.ParseError : StatusFor(procOut), "dumpsys meminfo", now);
    }

    /// <summary>Reads traffic records and the open connections (quick; used by the Network page's Refresh too).</summary>
    public async Task<NetworkSnapshot> ReadNetworkAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var statsOut = await Run(new ReadRequest.NetStats(), ct).ConfigureAwait(false);
        var traffic = statsOut.Usable && NetStatsParser.Parse(statsOut.Stdout, now) is { } t
            ? Observation<NetworkTraffic>.Of("traffic", t, "dumpsys netstats", now, "bytes")
            : Observation<NetworkTraffic>.Missing("traffic", statsOut.Usable ? ObservationStatus.ParseError : StatusFor(statsOut), "dumpsys netstats", now);

        var all = new List<SocketConnection>();
        var anyRead = false;
        var read = 0;
        var worst = ObservationStatus.Observed;
        foreach (var table in Enum.GetValues<SocketTable>())
        {
            var o = await Run(new ReadRequest.Sockets(table), ct).ConfigureAwait(false);
            if (o.Usable && SocketTableParser.Parse(o.Stdout, table) is { } list) { all.AddRange(list); anyRead = true; read++; }
            else worst = o.Usable ? ObservationStatus.ParseError : StatusFor(o);
        }
        var tables = Enum.GetValues<SocketTable>().Length;
        var connections = anyRead
            ? Observation<IReadOnlyList<SocketConnection>>.Of("connections", all, "/proc/net", now)
            : Observation<IReadOnlyList<SocketConnection>>.Missing("connections", worst, "/proc/net", now);
        // Partial coverage is said, not hidden behind "Observed" (DD-100).
        return new NetworkSnapshot(now, traffic, connections) { TablesRead = read, TablesTotal = tables };
    }

    /// <summary>Free space on /data in KB now, or null.</summary>
    public async Task<long?> ReadFreeKbAsync(CancellationToken ct)
    {
        var o = await Run(new ReadRequest.DataStorage(), ct).ConfigureAwait(false);
        return o.Usable && DfParser.Parse(o.Stdout) is { } s ? s.AvailableKb : null;
    }

    /// <summary>One app's background mode now ("default", "allow", "ignore", ...), or null if it cannot be read cleanly.</summary>
    public async Task<string?> ReadBackgroundModeAsync(string packageId, int userId, CancellationToken ct)
    {
        var o = await Run(new ReadRequest.BackgroundMode(packageId, userId), ct).ConfigureAwait(false);
        return o.Usable ? AppOpsParser.ParseMode(o.Stdout) : null;
    }

    /// <summary>Reads one app's current state (used right before and right after a change).</summary>
    public async Task<PackageRow> ReadPackageAsync(string packageId, int userId, CancellationToken ct)
    {
        var dump = await Run(new ReadRequest.DumpPackage(packageId), ct).ConfigureAwait(false);
        if (!dump.Usable) return new PackageRow(packageId, StatusFor(dump), null, dump.Error);
        var parsed = PackageDumpParser.Parse(dump.Stdout, packageId, userId, "dumpsys package", clock.GetUtcNow());
        return new PackageRow(packageId, parsed.Status, parsed.Package, parsed.Problem) { Uid = parsed.Uid };
    }

    /// <summary>Reads the firmware fingerprint now, or null if it cannot be read cleanly.</summary>
    /// <summary>Whether the box's shell has what the guarded template needs (read-only, constant command).</summary>
    public async Task<(bool Sha256, bool ReadTimeout, string? Problem)> ReadShellCapabilityAsync(CancellationToken ct)
    {
        var o = await executor.ExecuteAsync(ReadRegistry.Build(new ReadRequest.ShellCapability()), ct).ConfigureAwait(false);
        return o.Usable ? ShellCapabilityParser.Parse(o.Stdout) : (false, false, o.Error ?? "the check did not run");
    }

    public async Task<string?> ReadFingerprintAsync(CancellationToken ct)
    {
        var o = await Run(new ReadRequest.GetProp("ro.build.fingerprint"), ct).ConfigureAwait(false);
        if (!o.Usable) return null;
        var (status, value) = GetPropParser.Parse(o.Stdout);
        return status == ObservationStatus.Observed ? value : null;
    }

    private readonly Dictionary<ReadRequest, ReadOutput> _prefetched = [];

    private Task<ReadOutput> Run(ReadRequest request, CancellationToken ct) =>
        _prefetched.Remove(request, out var ready) ? Task.FromResult(ready) : executor.ExecuteAsync(ReadRegistry.Build(request), ct);

    private async Task PrefetchAsync(IReadOnlyList<ReadRequest> parts, CancellationToken ct)
    {
        var o = await executor.ExecuteAsync(ReadRegistry.Build(new ReadRequest.Batch(parts)), ct).ConfigureAwait(false);
        if (!o.Usable) return;
        var split = BatchOutput.Split(o.Stdout, parts.Count);
        if (split is null) return; // framing not exact: every part is read on its own
        for (var i = 0; i < parts.Count; i++)
        {
            // A part that failed (its own exit code), or a "settings get" that printed nothing, is read on its own,
            // so its real status (unsupported, denied) is kept (DD-098).
            if (split[i].ExitCode != 0 || (parts[i] is ReadRequest.GetSetting && split[i].Stdout.Trim().Length == 0)) continue;
            _prefetched[parts[i]] = new ReadOutput(ShellOutcome.Exited, split[i].Stdout, "", 0, null);
        }
    }

    private static ObservationStatus StatusFor(ReadOutput o)
    {
        if (o.Outcome != ShellOutcome.Exited) return ObservationStatus.Stale;
        var err = o.Stderr;
        if (err.Contains("Permission denial", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("permission denied", StringComparison.OrdinalIgnoreCase)) return ObservationStatus.Denied;
        if (err.Contains("Can't find service", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("not found", StringComparison.OrdinalIgnoreCase)) return ObservationStatus.Unsupported;
        return ObservationStatus.ParseError;
    }

    private static string FirstStatusLine(string stdout)
    {
        foreach (var line in stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("Thermal Status:", StringComparison.Ordinal)) return t;
        }
        return "Reported (no status line)";
    }
}
