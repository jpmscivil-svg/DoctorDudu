using System.Text.RegularExpressions;

namespace DoctorDudu.PrivacyScan;

public sealed record Finding(string Path, int Line, string Rule, string Excerpt);

/// <summary>
/// Repository privacy and licence scanner (architecture 10 §11, 15 §7). This is the primary control;
/// GitHub secret scanning is only a backstop and does not know about device identifiers.
/// </summary>
public static partial class Scanner
{
    private static readonly string[] BannedFileNames =
        ["adb.exe", "adb", "AdbWinApi.dll", "AdbWinUsbApi.dll", "fastboot.exe", "adbkey", "adbkey.pub", "LICENSE", "LICENSE.md", "LICENSE.txt", "COPYING"];

    private static readonly string[] BannedExtensions =
        [".db", ".sqlite", ".sqlite3", ".db-wal", ".db-shm", ".pem", ".key", ".p12", ".pfx", ".onnx", ".gguf", ".safetensors", ".apk", ".pb"];

    private static readonly string[] SkippedDirectories = ["bin", "obj", ".git", ".vs", "TestResults", "artifacts", "ro-out", "bench-app", "lab-out"];

    /// <summary>Synthetic values that are allowed to look like identifiers (documented in docs/SYNTHETIC-DATA.md).</summary>
    public static readonly IReadOnlySet<string> AllowedLiterals = new HashSet<string>(StringComparer.Ordinal)
    {
        "0123456789ABCDEF", // the well-known placeholder serial; never a real identifier
        "0000000000000000",
        "1234567890ABCDEF",
        "127.0.0.1",
        "0.0.0.0",
    };

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----")] private static partial Regex PrivateKey();
    [GeneratedRegex(@"\b(ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{30,}\b")] private static partial Regex GitHubToken();
    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{40,}\b")] private static partial Regex GitHubPat();
    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b")] private static partial Regex AwsKey();
    [GeneratedRegex(@"\bsk-(ant-)?[A-Za-z0-9_\-]{24,}\b")] private static partial Regex ApiKey();
    /// <summary>Shell Android IDs are 16 lowercase hex digits.</summary>
    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9a-f]{16}(?![0-9A-Za-z])")] private static partial Regex AndroidIdShape();
    [GeneratedRegex(@"(?<![0-9])(10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|169\.254\.\d{1,3}\.\d{1,3})(?![0-9])")] private static partial Regex PrivateIpv4();
    [GeneratedRegex(@"(?<![0-9A-Fa-f:])([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:])")] private static partial Regex MacAddress();
    [GeneratedRegex(@"GNU (AFFERO )?GENERAL PUBLIC LICENSE\s+Version \d")] private static partial Regex CopyleftLicenceText();
    [GeneratedRegex(@"(?i)\b(ssid|wifi[_ ]?password|psk)\s*[:=]\s*""?[^""\s]{3,}")] private static partial Regex WifiSecret();
    [GeneratedRegex(@"(?i)\b(serial(no)?|android_id)\s*[:=]\s*""?[0-9A-Za-z]{8,}")] private static partial Regex IdentifierAssignment();

    public static IReadOnlyList<Finding> ScanTree(string root)
    {
        var findings = new List<Finding>();
        foreach (var file in EnumerateFiles(root))
            findings.AddRange(ScanFile(root, file));
        return findings;
    }

    public static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!SkippedDirectories.Contains(Path.GetFileName(sub))) stack.Push(sub);
            }
            foreach (var f in Directory.EnumerateFiles(dir)) yield return f;
        }
    }

    public static IEnumerable<Finding> ScanFile(string root, string file)
    {
        var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
        var name = Path.GetFileName(file);
        if (BannedFileNames.Contains(name, StringComparer.OrdinalIgnoreCase) && !rel.Contains('/'))
            yield return new Finding(rel, 0, "banned-file", "File must not be committed (no project licence; no adb binaries or keys).");
        else if (BannedFileNames.Contains(name, StringComparer.OrdinalIgnoreCase) && name is not ("LICENSE" or "LICENSE.md" or "LICENSE.txt" or "COPYING"))
            yield return new Finding(rel, 0, "banned-file", "adb binaries and keys must never be committed.");
        if (BannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            yield return new Finding(rel, 0, "banned-extension", "Databases, keys, models, APKs and protobuf records must not be committed.");
        if (new FileInfo(file).Length > 2_000_000)
        {
            yield return new Finding(rel, 0, "oversize", "Files over 2 MB need review.");
            yield break;
        }

        string text;
        try { text = File.ReadAllText(file); }
        catch (IOException) { yield break; }
        if (text.Contains('\0')) yield break; // binary; covered by the extension rules

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var f in ScanLine(rel, i + 1, lines[i])) yield return f;
        }
    }

    public static IEnumerable<Finding> ScanLine(string rel, int lineNo, string line)
    {
        // The scanner's own pattern definitions are exempt from the rules they define.
        if (rel.EndsWith("PrivacyScan/Scanner.cs", StringComparison.Ordinal)) yield break;

        if (PrivateKey().IsMatch(line)) yield return F("private-key");
        if (GitHubToken().IsMatch(line) || GitHubPat().IsMatch(line)) yield return F("github-token");
        if (AwsKey().IsMatch(line)) yield return F("cloud-key");
        if (ApiKey().IsMatch(line)) yield return F("api-key");
        if (CopyleftLicenceText().IsMatch(line)) yield return F("copyleft-licence-text");
        if (WifiSecret().IsMatch(line)) yield return F("wifi-secret");
        foreach (Match m in AndroidIdShape().Matches(line))
        {
            if (!AllowedLiterals.Contains(m.Value)) { yield return F("android-id-shape", m.Value); break; }
        }
        foreach (Match m in PrivateIpv4().Matches(line))
        {
            if (!AllowedLiterals.Contains(m.Value)) { yield return F("private-ip", m.Value); break; }
        }
        if (MacAddress().IsMatch(line)) yield return F("mac-address");
        foreach (Match m in IdentifierAssignment().Matches(line))
        {
            if (!AllowedLiterals.Any(a => m.Value.Contains(a, StringComparison.Ordinal))) { yield return F("identifier-assignment", m.Value); break; }
        }

        Finding F(string rule, string? value = null) =>
            new(rel, lineNo, rule, value is null ? Trim(line) : value);
    }

    private static string Trim(string s) => s.Length > 80 ? s[..80] + "..." : s.Trim();
}
