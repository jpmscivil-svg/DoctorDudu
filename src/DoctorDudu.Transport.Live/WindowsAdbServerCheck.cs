using System.Runtime.InteropServices;

namespace DoctorDudu.Transport.Live;

/// <summary>The adb server process Doctor Dudu started and owns (DD-101): its PID, its start time, and whether it is still running.</summary>
public sealed record AdbOwner(uint Pid, long Created, Func<bool> Running);

/// <summary>
/// Windows: binds every adb connection to the exact server process Doctor Dudu started (DD-101/102). It reads the
/// system's own TCP table (iphlpapi GetExtendedTcpTable) and never opens a socket itself.
/// <list type="bullet">
/// <item>Before connecting: exactly one listener on the port, bound to 127.0.0.1 (never a wildcard address), owned by
/// the started process, whose image is the verified adb.exe.</item>
/// <item>After connecting, before any byte: the exact pair of rows for this connection (this process's end on its own
/// local port, and the server's end facing that port) exists once each, and the server end belongs to the started
/// process with the same start time. Any missing, extra or different row refuses the connection.</item>
/// </list>
/// Doctor Dudu holds a handle to the started process for its whole life, so its PID cannot be reused meanwhile.
/// </summary>
public sealed class WindowsAdbServerCheck(string expectedAdbPath, Func<AdbOwner?> owner) : IAdbServerCheck
{
    public string ExpectedPath { get; } = Path.GetFullPath(expectedAdbPath);

    private string? Owner(out AdbOwner? o)
    {
        o = owner();
        if (o is null) return "Doctor Dudu has not started its own adb, so nothing was sent.";
        if (!o.Running()) return "Doctor Dudu's adb stopped. Close Doctor Dudu and start it again.";
        return null;
    }

    public string? Problem(int port)
    {
        if (!OperatingSystem.IsWindows()) return "The adb listener can only be checked on Windows.";
        if (Owner(out var o) is { } why) return why;
        var listeners = Listeners(port);
        if (listeners is null) return "Doctor Dudu could not read this PC's connection table, so nothing was sent.";
        if (listeners.Count == 0) return $"Doctor Dudu's adb is not listening on port {port}.";
        if (listeners.Count != 1 || listeners[0].Address != Loopback)
            return "Something else is also listening on Doctor Dudu's adb port, or on every network address, so nothing was sent.";
        if (listeners[0].Pid != o!.Pid) return $"Another program ({Name(listeners[0].Pid)}) is listening on Doctor Dudu's adb port, so nothing was sent to it.";
        return SameProcess(o);
    }

    /// <summary>After connecting and before sending anything: is the other end of THIS connection (by its exact ports) the started adb?</summary>
    public string? VerifyConnection(int serverPort, int localPort)
    {
        if (!OperatingSystem.IsWindows()) return "The adb connection can only be checked on Windows.";
        if (Owner(out var o) is { } why) return why;
        var rows = Connections();
        if (rows is null) return "Doctor Dudu could not read this PC's connection table, so nothing was sent.";
        var mine = rows.Where(r => r.Local == localPort && r.Remote == serverPort).ToList();
        var theirs = rows.Where(r => r.Local == serverPort && r.Remote == localPort).ToList();
        if (mine.Count != 1 || mine[0].Pid != (uint)Environment.ProcessId || theirs.Count != 1)
            return "Doctor Dudu could not match this connection to its adb, so nothing was sent.";
        if (theirs[0].Pid != o!.Pid) return $"Another program ({Name(theirs[0].Pid)}) answered on Doctor Dudu's adb port, so nothing was sent to it.";
        return SameProcess(o);
    }

    string? IAdbServerCheck.VerifyConnection(int serverPort) => "This connection was not checked, so nothing was sent.";

    private string? SameProcess(AdbOwner o)
    {
        var path = ImagePath(o.Pid);
        if (path is null || !string.Equals(Path.GetFullPath(path), ExpectedPath, StringComparison.OrdinalIgnoreCase))
            return "The program on Doctor Dudu's adb port is not the verified adb, so nothing was sent.";
        if (CreationTime(o.Pid) != o.Created) return "Doctor Dudu's adb was replaced while it was running. Close Doctor Dudu and start it again.";
        return null;
    }

    private static string Name(uint pid) => ImagePath(pid) is { } p ? Path.GetFileName(p) : "unknown";

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint Established = 5;
    /// <summary>127.0.0.1 in network byte order, read as little-endian.</summary>
    public const uint Loopback = 0x0100007F;

    private static List<(uint State, uint LocalAddr, int Local, uint RemoteAddr, int Remote, uint Pid)>? Table(int tableClass)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, tableClass, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, tableClass, 0) != 0) return null;
            var count = Marshal.ReadInt32(buffer);
            var row = buffer + 4;
            const int rowSize = 24; // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid
            var rows = new List<(uint, uint, int, uint, int, uint)>(count);
            for (var i = 0; i < count; i++, row += rowSize)
                rows.Add(((uint)Marshal.ReadInt32(row), (uint)Marshal.ReadInt32(row + 4), Port(row + 8), (uint)Marshal.ReadInt32(row + 12), Port(row + 16), (uint)Marshal.ReadInt32(row + 20)));
            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Every IPv4 listener on the port, with its address and owning process (null if the table cannot be read).</summary>
    public static IReadOnlyList<(uint Address, uint Pid)>? Listeners(int port) =>
        Table(TcpTableOwnerPidListener)?.Where(r => r.Local == port).Select(r => (r.LocalAddr, r.Pid)).ToList();

    /// <summary>Established loopback connections (null if the table cannot be read).</summary>
    private static List<(int Local, int Remote, uint Pid)>? Connections() =>
        Table(TcpTableOwnerPidConnections)?.Where(r => r.State == Established && r.LocalAddr == Loopback && r.RemoteAddr == Loopback)
            .Select(r => (r.Local, r.Remote, r.Pid)).ToList();

    private static int Port(IntPtr at) => ((Marshal.ReadInt32(at) & 0xFF) << 8) | ((Marshal.ReadInt32(at) >> 8) & 0xFF);

    /// <summary>A process's start time (FILETIME), or null.</summary>
    public static long? CreationTime(uint pid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint QueryLimitedInformation = 0x1000;
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            return GetProcessTimes(handle, out var created, out _, out _, out _) ? created : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? ImagePath(uint pid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint QueryLimitedInformation = 0x1000;
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var length = buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
