using System.Runtime.InteropServices;

namespace DoctorDudu.Transport.Live;

/// <summary>
/// Windows: finds the process that owns the listening TCP socket on 127.0.0.1:port (iphlpapi GetExtendedTcpTable)
/// and compares its executable path with the adb the owner configured. No network types are used; this only
/// reads the system's own connection table.
/// </summary>
public sealed class WindowsAdbServerCheck(string expectedAdbPath) : IAdbServerCheck
{
    public string ExpectedPath { get; } = Path.GetFullPath(expectedAdbPath);

    private (uint Pid, long Created)? _generation;
    private readonly Lock _gate = new();

    /// <summary>
    /// After connecting, before any service bytes (DD-080): the server end of every connection this process has
    /// open to the port (so including this one) must belong to the expected adb.exe, and to the same process
    /// (PID and start time) as every earlier connection this session. A restarted or replaced server ends the session.
    /// </summary>
    public string? VerifyConnection(int serverPort)
    {
        if (!OperatingSystem.IsWindows()) return "The adb connection can only be checked on Windows.";
        var peers = PeerPids(serverPort, (uint)Environment.ProcessId);
        if (peers is not { Count: > 0 }) return "Doctor Dudu could not see which program answered on its adb port, so nothing was sent.";
        if (peers.Distinct().Count() != 1) return "More than one program answered on Doctor Dudu's adb port, so nothing was sent.";
        var pid = (uint?)peers[0];
        var path = ImagePath(pid.Value);
        if (path is null || !string.Equals(Path.GetFullPath(path), ExpectedPath, StringComparison.OrdinalIgnoreCase))
            return $"Another program ({(path is null ? "unknown" : Path.GetFileName(path))}) answered on Doctor Dudu's adb port, so nothing was sent to it.";
        var created = CreationTime(pid.Value);
        if (created is null) return "Doctor Dudu could not check the adb program's start time, so nothing was sent.";
        lock (_gate)
        {
            _generation ??= (pid.Value, created.Value);
            if (_generation.Value != (pid.Value, created.Value))
                return "Doctor Dudu's adb was restarted while it was running. Close Doctor Dudu and start it again with Run Doctor Dudu.cmd.";
        }
        return null;
    }
    public string? Problem(int port)
    {
        if (!OperatingSystem.IsWindows()) return "The adb listener can only be checked on Windows.";
        var pid = ListenerPid(port);
        if (pid is null) return $"Doctor Dudu's adb is not running (nothing listens on port {port}). Start Doctor Dudu with Run Doctor Dudu.cmd.";
        var path = ImagePath(pid.Value);
        if (path is null) return "The program on Doctor Dudu's adb port could not be identified, so nothing was sent to it.";
        return string.Equals(Path.GetFullPath(path), ExpectedPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Another program ({Path.GetFileName(path)}) is listening on Doctor Dudu's adb port, so nothing was sent to it.";
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const uint Loopback = 0x0100007F; // 127.0.0.1 in network byte order, read as little-endian

    private static uint? ListenerPid(int port)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0) != 0) return null;
            var count = Marshal.ReadInt32(buffer);
            var row = buffer + 4;
            const int rowSize = 24; // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid
            for (var i = 0; i < count; i++, row += rowSize)
            {
                var localAddr = (uint)Marshal.ReadInt32(row + 4);
                var localPort = (ushort)(((Marshal.ReadInt32(row + 8) & 0xFF) << 8) | ((Marshal.ReadInt32(row + 8) >> 8) & 0xFF));
                if (localPort == port && (localAddr == Loopback || localAddr == 0))
                    return (uint)Marshal.ReadInt32(row + 20);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int TcpTableOwnerPidConnections = 4;
    private const uint Established = 5;

    /// <summary>
    /// For each established loopback connection owned by <paramref name="ownPid"/> to <paramref name="serverPort"/>,
    /// the PID owning the server side of it. Null if the table cannot be read; a connection with no visible server side counts as unknown.
    /// </summary>
    private static List<uint>? PeerPids(int serverPort, uint ownPid)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidConnections, 0) != 0) return null;
            var count = Marshal.ReadInt32(buffer);
            var row = buffer + 4;
            const int rowSize = 24;
            var rows = new List<(int Local, int Remote, uint Pid)>();
            for (var i = 0; i < count; i++, row += rowSize)
            {
                var state = (uint)Marshal.ReadInt32(row);
                var localAddr = (uint)Marshal.ReadInt32(row + 4);
                var remoteAddr = (uint)Marshal.ReadInt32(row + 12);
                if (state != Established || localAddr != Loopback || remoteAddr != Loopback) continue;
                rows.Add((Port(row + 8), Port(row + 16), (uint)Marshal.ReadInt32(row + 20)));
            }
            var peers = new List<uint>();
            foreach (var mine in rows.Where(r => r.Remote == serverPort && r.Pid == ownPid))
            {
                var server = rows.Where(r => r.Local == serverPort && r.Remote == mine.Local).Select(r => r.Pid).ToList();
                if (server.Count != 1) return [];
                peers.Add(server[0]);
            }
            return peers;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int Port(IntPtr at) => ((Marshal.ReadInt32(at) & 0xFF) << 8) | ((Marshal.ReadInt32(at) >> 8) & 0xFF);

    private static long? CreationTime(uint pid)
    {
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    private static string? ImagePath(uint pid)
    {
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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
