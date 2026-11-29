using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.AdbHost;

/// <summary>
/// Doctor Dudu's own adb server (DD-101): Google's verified adb.exe run as "adb -P PORT nodaemon server", a child of
/// Doctor Dudu inside a Windows job object that kills it when Doctor Dudu ends for any reason (including a crash).
/// It starts only if nothing at all is listening on the port; nothing else is ever stopped. Its environment is built
/// from scratch: USB, mDNS and emulator scanning off, nothing inherited that could redirect it.
/// </summary>
public sealed class OwnedAdbServer : IDisposable
{
    private readonly Process _process;
    private readonly IntPtr _job;
    private readonly AdbToolset _toolset;
    private int _disposed;

    public AdbOwner Owner { get; }
    public int Port { get; }
    public string AdbPath => _toolset.RealAdbPath;

    private OwnedAdbServer(Process process, IntPtr job, AdbToolset toolset, int port, long created)
    {
        _process = process;
        _job = job;
        _toolset = toolset;
        Port = port;
        Owner = new AdbOwner((uint)process.Id, created, () => Volatile.Read(ref _disposed) == 0 && !SafeHasExited(process));
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; } catch (InvalidOperationException) { return true; }
    }

    /// <summary>The environment the server gets: only what Windows and adb's key folder need, plus the three switches.</summary>
    public static IReadOnlyDictionary<string, string> Environment(Func<string, string?> current)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "SystemRoot", "windir", "SystemDrive", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP" })
            if (current(name) is { Length: > 0 } v) env[name] = v;
        if (current("SystemRoot") is { Length: > 0 } root) env["PATH"] = root.TrimEnd('\\') + "\\System32";
        env["ADB_USB"] = "0";   // no USB devices
        env["ADB_MDNS"] = "0";  // no network discovery
        env["ADB_EMU"] = "0";   // no automatic emulator connections
        return env;
    }

    /// <summary>Starts the server, or returns why not. The toolset stays held (and owned by the server) on success.</summary>
    public static (OwnedAdbServer? Server, string? Problem) Start(AdbToolset toolset, int port, TimeSpan wait)
    {
        if (!OperatingSystem.IsWindows()) return (null, "Doctor Dudu's own adb can only be started on Windows.");
        ArgumentNullException.ThrowIfNull(toolset);
        if (port == 5037) return (null, "Doctor Dudu does not use the shared default adb port.");
        var listeners = WindowsAdbServerCheck.Listeners(port);
        if (listeners is null) return (null, "Doctor Dudu could not read this PC's connection table, so it did not start adb.");
        if (listeners.Count > 0)
            return (null, $"Another program is already using port {port.ToString(CultureInfo.InvariantCulture)}. Doctor Dudu did not stop it and will not read any box until it is gone.");

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return (null, "Windows did not create the job that keeps adb tied to Doctor Dudu, so adb was not started.");
        var limits = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            CloseHandle(job);
            return (null, "Windows did not accept the job settings, so adb was not started.");
        }

        var psi = new ProcessStartInfo(toolset.AdbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = toolset.Folder,
        };
        foreach (var a in new[] { "-P", port.ToString(CultureInfo.InvariantCulture), "nodaemon", "server" }) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in Environment(System.Environment.GetEnvironmentVariable)) psi.Environment[k] = v;

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("adb did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            CloseHandle(job);
            return (null, "adb did not start (" + ex.Message + ").");
        }
        // adb's output is drained and dropped (it can hold addresses); only its exit matters.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!AssignProcessToJobObject(job, process.Handle))
        {
            Kill(process);
            CloseHandle(job);
            return (null, "Windows did not tie adb to Doctor Dudu, so it was stopped again.");
        }
        var created = WindowsAdbServerCheck.CreationTime((uint)process.Id);
        if (created is null)
        {
            Kill(process);
            CloseHandle(job);
            return (null, "Doctor Dudu could not read adb's start time, so it was stopped again.");
        }

        // Wait for the started process itself to listen on 127.0.0.1:port.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < wait)
        {
            if (process.HasExited) break;
            if (WindowsAdbServerCheck.Listeners(port) is { Count: > 0 } now)
            {
                if (now.Count == 1 && now[0].Pid == (uint)process.Id && now[0].Address == WindowsAdbServerCheck.Loopback)
                    return (new OwnedAdbServer(process, job, toolset, port, created.Value), null);
                break;
            }
            Thread.Sleep(50);
        }
        var exited = process.HasExited;
        Kill(process);
        CloseHandle(job);
        return (null, exited ? "adb stopped as soon as it started." : $"adb did not start listening on port {port.ToString(CultureInfo.InvariantCulture)} by itself in time, so it was stopped again.");
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        p.Dispose();
    }

    /// <summary>Stops the server (closing the job kills it) and releases the adb files.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        CloseHandle(_job);
        try { _process.WaitForExit(3000); } catch (InvalidOperationException) { }
        _process.Dispose();
        _toolset.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
