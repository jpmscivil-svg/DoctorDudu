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
