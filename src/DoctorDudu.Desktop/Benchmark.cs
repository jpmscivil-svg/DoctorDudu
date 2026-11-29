using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using DoctorDudu.Application;
using DoctorDudu.Presentation;

namespace DoctorDudu.Desktop;

/// <summary>
/// The formal, read-only benchmark (GPT 21 §5, DD-099). Started only by "Run Benchmark.cmd". It scans the first
/// added box repeatedly, opens the Memory panel twice, then sits idle; it records numbers only (no app names,
/// addresses or identifiers) to the folder given, and closes. It never changes anything.
/// </summary>
internal sealed class Benchmark(MainViewModel vm, Workspace ws, string outFolder, int runs)
{
    private readonly List<double> _clickToShown = [];
    private readonly List<double> _transport = [];
    private readonly List<int> _reads = [];
    private readonly List<long> _bytes = [];
    private readonly List<double> _heartbeatLate = [];
    private readonly List<double> _clickToRendered = [];
    private readonly List<long?> _workingSet = [];
    private readonly List<long?> _privateBytes = [];
    private int _incomplete;

    public async Task RunAsync()
    {
        var failures = 0;
        var previous = ws.ScanCompleted;
        ws.ScanCompleted = s =>
        {
            previous?.Invoke(s);
            _transport.Add(s.Elapsed.TotalMilliseconds);
            _reads.Add(s.Reads);
            _bytes.Add(s.StdoutChars);
            if (!s.Complete) _incomplete++; // a scan that was cut short or partial is a failed run, not a fast one (DD-111)
        };
        vm.ScanShown = t => _clickToShown.Add(t.TotalMilliseconds);

        // The first added Android box (discovery and reconnection happen at start).
        DeviceCardViewModel? box = null;
        for (var i = 0; i < 120 && box is null; i++)
        {
            box = vm.Devices.FirstOrDefault(d => !d.IsLgTv);
            if (box is null) await Task.Delay(500);
        }
        if (box is null) { Write(new { error = "no added box was found" }); return; }
        vm.SelectedDevice = box;
        await WaitIdle();
        _clickToShown.Clear(); _transport.Clear(); _reads.Clear(); _bytes.Clear(); _incomplete = 0; // the first scan is the warm-up

        // UI responsiveness: a 20 ms heartbeat on the UI thread; how late each tick fires.
        var last = System.Diagnostics.Stopwatch.GetTimestamp();
        var beat = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Normal, (_, _) =>
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            _heartbeatLate.Add(Math.Max(0, System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds - 20));
            last = now;
        }, Dispatcher.CurrentDispatcher);
        beat.Start();
        for (var i = 0; i < runs; i++)
        {
            var before = _clickToShown.Count;
            var incompleteBefore = _incomplete;
            var clicked = System.Diagnostics.Stopwatch.GetTimestamp();
            await vm.RescanAsync();
            // After the view model has the result: wait until the dispatcher has rendered and gone idle.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            _clickToRendered.Add(System.Diagnostics.Stopwatch.GetElapsedTime(clicked).TotalMilliseconds);
            if (_clickToShown.Count == before || _incomplete != incompleteBefore) failures++;
            var (wsBytes, priv) = Native.Memory();
            _workingSet.Add(wsBytes);
            _privateBytes.Add(priv);
        }
        beat.Stop();

        // The Memory panel: first read and a repeat.
        var panel = new List<double>();
        for (var i = 0; i < 2; i++)
        {
            var t = System.Diagnostics.Stopwatch.GetTimestamp();
            await vm.ReadMemoryPanelAsync();
            panel.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }

        // Idle: 60 s with nothing to do; CPU used by this process over that time.
        await Task.Delay(TimeSpan.FromSeconds(5));
        var cpu0 = Native.CpuTime();
        var wall0 = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(60));
        var cpu1 = Native.CpuTime();
        double? idleCpu = cpu0 is { } a && cpu1 is { } b ? (b - a).TotalMilliseconds / System.Diagnostics.Stopwatch.GetElapsedTime(wall0).TotalMilliseconds * 100 : null;
        var (idleWs, idlePriv) = Native.Memory();
        var known = _privateBytes.Where(x => x is not null).Select(x => x!.Value).ToList();

        Write(new
        {
            build = typeof(Benchmark).Assembly.GetName().Version?.ToString(),
#if READ_ONLY
            profile = "strict read-only",
#else
            profile = "normal",
#endif
            runtime = Environment.Version.ToString(),
            appFolderBytes = Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length),
            at = DateTimeOffset.Now,
            runs,
            // A run fails if the view never showed a result or the scan was not complete (full package list, uninterrupted session).
            failures,
            incompleteScans = _incomplete,
            clickToViewModelMs = Stats(_clickToShown),
            clickToRenderedMs = Stats(_clickToRendered),
            transportMs = Stats(_transport),
            readsPerScan = Stats(_reads.Select(x => (double)x).ToList()),
            stdoutKiloCharsPerScan = Stats(_bytes.Select(x => x / 1024.0).ToList()),
            uiHeartbeatLateMs = Stats(_heartbeatLate),
            uiStallsOver200Ms = _heartbeatLate.Count(x => x > 200),
            memoryPanelMs = new { first = panel[0], repeat = panel[1] },
            // Unknown (null) where Windows did not answer: never recorded as zero.
            workingSetMbAfterEachScan = Stats(_workingSet.Where(x => x is not null).Select(x => x!.Value / 1048576.0).ToList()),
            privateMbAfterEachScan = Stats(known.Select(x => x / 1048576.0).ToList()),
            workingSetMbSeries = _workingSet.Select(x => x / 1048576.0).ToList(),
            privateMbSeries = _privateBytes.Select(x => x / 1048576.0).ToList(),
            privateMbGrowthFirstToLast = known.Count >= 2 ? (known[^1] - known[0]) / 1048576.0 : (double?)null,
            idle = new { cpuPercentOfOneCore = idleCpu, workingSetMb = idleWs / 1048576.0, privateMb = idlePriv / 1048576.0 },
        });
    }

    private async Task WaitIdle()
    {
        await Task.Delay(500);
        for (var i = 0; i < 600 && vm.IsBusy; i++) await Task.Delay(100);
    }

    /// <summary>Median, p95 (nearest rank), min, max and count.</summary>
    internal static object Stats(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return new { n = 0 };
        var v = values.Order().ToArray();
        double Rank(double p) => v[Math.Clamp((int)Math.Ceiling(p * v.Length) - 1, 0, v.Length - 1)];
        return new { n = v.Length, median = Rank(0.5), p95 = Rank(0.95), min = v[0], max = v[^1] };
    }

    private void Write(object result)
    {
        Directory.CreateDirectory(outFolder);
        File.WriteAllText(Path.Combine(outFolder, $"benchmark-{DateTime.Now:yyyyMMdd-HHmmss}.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Cold start: from this process's creation to the first rendered window (no build or test time).</summary>
    public static void RecordColdStart(string outFolder)
    {
        if (Native.ProcessStart() is not { } started) return; // unknown start time: no sample rather than a wrong one
        var ms = (DateTime.UtcNow - started).TotalMilliseconds;
        Directory.CreateDirectory(outFolder);
        File.AppendAllText(Path.Combine(outFolder, "coldstart-ms.txt"), ms.ToString("0", CultureInfo.InvariantCulture) + Environment.NewLine);
    }
}

/// <summary>Read-only process metrics through Win32 (no process-launching types are used).</summary>
internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out MemoryCounters counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    /// <summary>Working set and private bytes, or nulls if Windows does not answer (never zeros).</summary>
    public static (long? WorkingSet, long? Private) Memory()
    {
        var c = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), out c, c.Cb) ? ((long)c.WorkingSetSize, (long)c.PrivateUsage) : (null, null);
    }

    public static TimeSpan? CpuTime() =>
        GetProcessTimes(GetCurrentProcess(), out _, out _, out var kernel, out var user) ? TimeSpan.FromTicks(kernel + user) : null;

    public static DateTime? ProcessStart() =>
        GetProcessTimes(GetCurrentProcess(), out var created, out _, out _, out _) ? DateTime.FromFileTimeUtc(created) : null;
}
