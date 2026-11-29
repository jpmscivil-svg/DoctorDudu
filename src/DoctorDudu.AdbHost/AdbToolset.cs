using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DoctorDudu.AdbHost;

/// <summary>
/// Google's adb and the two DLLs it loads, verified BEFORE anything runs (DD-101): each file is opened and held so
/// it cannot be replaced, hashed from that open handle, and checked to carry a valid Authenticode signature from
/// Google LLC (no network: revocation is not fetched). The owner pins the exact set the first time and is asked
/// again (default No) whenever it changes. A missing or extra-named file refuses; no copy from PATH is ever used.
/// </summary>
public sealed class AdbToolset : IDisposable
{
    public static readonly string[] Files = ["adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll"];
    public const string ExpectedPublisher = "O=Google LLC";

    private readonly List<FileStream> _held = [];

    public string Folder { get; }
    public string AdbPath => Path.Combine(Folder, "adb.exe");

    /// <summary>
    /// adb.exe's real path as Windows resolves it from the held handle (through junctions and links): what the
    /// running process's image path is compared with.
    /// </summary>
    public string RealAdbPath => FinalPath(_held.FirstOrDefault()) ?? AdbPath;

    private static string? FinalPath(FileStream? fs)
    {
        if (fs is null || !OperatingSystem.IsWindows()) return null;
        var buffer = new char[1024];
        var n = GetFinalPathNameByHandleW(fs.SafeFileHandle.DangerousGetHandle(), buffer, (uint)buffer.Length, 0);
        if (n == 0 || n >= buffer.Length) return null;
        var path = new string(buffer, 0, (int)n);
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr file, [Out] char[] path, uint size, uint flags);
    /// <summary>"adb.exe=hash;AdbWinApi.dll=hash;AdbWinUsbApi.dll=hash": what the owner pins.</summary>
    public string Pin { get; }
    public string? Publisher { get; }
    public string? Version { get; }

    private AdbToolset(string folder, string pin, string? publisher, string? version, List<FileStream> held)
    {
        Folder = folder;
        Pin = pin;
        Publisher = publisher;
        Version = version;
        _held = held;
    }

    /// <summary>Opens and verifies the toolset; on failure returns null with the reason (nothing was run).</summary>
    /// <param name="signer">Tests only: the signing publisher of a held file, or null if unsigned. Default: Windows Authenticode.</param>
    public static (AdbToolset? Toolset, string? Problem) Open(string folder, Func<string, FileStream, string?>? signer = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        folder = Path.GetFullPath(folder);
        var held = new List<FileStream>();
        try
        {
            var parts = new List<string>();
            string? publisher = null;
            foreach (var name in Files)
            {
                var path = Path.Combine(folder, name);
                if (!File.Exists(path)) return (null, $"{name} is missing from {folder}. Reinstall Android platform-tools there.");
                // Held open for Doctor Dudu's whole life: others may read it, nobody may write, rename or delete it.
                var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Add(fs);
                var hash = Convert.ToHexStringLower(SHA256.HashData(fs));
                fs.Position = 0;
                parts.Add(name + "=" + hash);
                var who = (signer ?? AuthenticodePublisher)(path, fs);
                if (who is null || !who.Contains(ExpectedPublisher, StringComparison.Ordinal))
                    return (null, $"{name} does not carry a valid signature from Google LLC, so Doctor Dudu will not run it.");
                publisher ??= who;
            }
            var version = File.Exists(Path.Combine(folder, "source.properties"))
                ? File.ReadLines(Path.Combine(folder, "source.properties")).FirstOrDefault(l => l.StartsWith("Pkg.Revision=", StringComparison.Ordinal))?["Pkg.Revision=".Length..]
                : null;
            var toolset = new AdbToolset(folder, string.Join(';', parts), publisher, version, held);
            held = [];
            return (toolset, null);
        }
        catch (IOException ex)
        {
            return (null, "The adb files could not be opened for checking (" + ex.Message + ").");
        }
        catch (UnauthorizedAccessException ex)
        {
            return (null, "The adb files could not be opened for checking (" + ex.Message + ").");
        }
        finally
        {
            foreach (var f in held) f.Dispose();
        }
    }

    private static string? SignerOf(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
#pragma warning disable SYSLIB0057 // the signer certificate of an Authenticode-signed file; there is no replacement API for this
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return cert.Subject;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>The publisher of a file whose Authenticode signature verifies (WinVerifyTrust on the held handle), else null.</summary>
    private static string? AuthenticodePublisher(string path, FileStream held) => Verified(path, held) ? SignerOf(path) : null;

    private static bool Verified(string path, FileStream held)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var file = new WintrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(), pcwszFilePath = path, hFile = held.SafeFileHandle.DangerousGetHandle() };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
        var dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustData>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            var data = new WintrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,   // WTD_REVOKE_NONE (no network)
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 0,
                dwProvFlags = 0x1000,      // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            Marshal.StructureToPtr(data, dataPtr, false);
            return WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, dataPtr) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(filePtr);
            Marshal.FreeHGlobal(dataPtr);
        }
    }

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WintrustFileInfo
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, IntPtr data);

    public void Dispose()
    {
        foreach (var f in _held) f.Dispose();
        _held.Clear();
    }
}
