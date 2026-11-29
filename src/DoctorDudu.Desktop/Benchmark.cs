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
    private readonly List<long> _workingSet = [];
    private readonly List<long> _privateBytes = [];

    public async Task RunAsync()
    {
        var failures = 0;
        var previous = ws.ScanCompleted;
        ws.ScanCompleted = s => { previous?.Invoke(s); _transport.Add(s.Elapsed.TotalMilliseconds); _reads.Add(s.Reads); _bytes.Add(s.StdoutChars); };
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
        _clickToShown.Clear(); _transport.Clear(); _reads.Clear(); _bytes.Clear(); // the first scan is the warm-up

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
            await vm.RescanAsync();
            await Dispatcher.Yield(DispatcherPriority.Render);
            if (_clickToShown.Count == before) failures++;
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
        var idleCpu = (Native.CpuTime() - cpu0).TotalMilliseconds / System.Diagnostics.Stopwatch.GetElapsedTime(wall0).TotalMilliseconds * 100;
        var (idleWs, idlePriv) = Native.Memory();

        Write(new
        {
            build = typeof(Benchmark).Assembly.GetName().Version?.ToString(),
            at = DateTimeOffset.Now,
            runs,
            failures,
            clickToShownMs = Stats(_clickToShown),
            transportMs = Stats(_transport),
            readsPerScan = Stats(_reads.Select(x => (double)x).ToList()),
            kilobytesPerScan = Stats(_bytes.Select(x => x / 1024.0).ToList()),
            uiHeartbeatLateMs = Stats(_heartbeatLate),
            uiStallsOver200Ms = _heartbeatLate.Count(x => x > 200),
            memoryPanelMs = new { first = panel[0], repeat = panel[1] },
            workingSetMbAfterEachScan = Stats(_workingSet.Select(x => x / 1048576.0).ToList()),
            privateMbAfterEachScan = Stats(_privateBytes.Select(x => x / 1048576.0).ToList()),
            privateMbGrowthFirstToLast = (_privateBytes[^1] - _privateBytes[0]) / 1048576.0,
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
        var ms = (DateTime.UtcNow - Native.ProcessStart()).TotalMilliseconds;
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

    public static (long WorkingSet, long Private) Memory()
    {
        var c = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), out c, c.Cb) ? ((long)c.WorkingSetSize, (long)c.PrivateUsage) : (Environment.WorkingSet, 0);
    }

    public static TimeSpan CpuTime() =>
        GetProcessTimes(GetCurrentProcess(), out _, out _, out var kernel, out var user) ? TimeSpan.FromTicks(kernel + user) : TimeSpan.Zero;

    public static DateTime ProcessStart() =>
        GetProcessTimes(GetCurrentProcess(), out var created, out _, out _, out _) ? DateTime.FromFileTimeUtc(created) : DateTime.UtcNow;
}
