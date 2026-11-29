using DoctorDudu.PrivacyScan;

namespace DoctorDudu.Tests;

/// <summary>T14: repository privacy and licence scanner. Seeded secrets are assembled at runtime so none exist in the repository.</summary>
public static class RepositoryTests
{
    private static string? RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DoctorDudu.sln"))) dir = dir.Parent;
        return dir?.FullName;
    }

    [Test("T14")]
    public static void Repository_tree_is_clean()
    {
        var root = RepoRoot() ?? throw new CheckFailedException("Repository root not found.");
        var findings = Scanner.ScanTree(root);
        Check.Equal(0, findings.Count, "findings: " + string.Join("; ", findings.Take(5).Select(f => $"{f.Path}:{f.Line} {f.Rule}")));
        Check.False(File.Exists(Path.Combine(root, "LICENSE")), "no project licence file (owner decision OD-4b)");
        Check.True(File.Exists(Path.Combine(root, "NOTICE.md")), "third-party notice ledger present");
    }

    [Test("T14")]
    public static void Scanner_detects_each_seeded_secret_shape()
    {
        var hex16 = string.Concat(Enumerable.Repeat("a1b2", 4));
        var cases = new Dictionary<string, string>
        {
            ["private-key"] = "-----BEGIN " + "RSA PRIVATE KEY-----",
            ["github-token"] = "token = gh" + "p_" + new string('A', 36),
            ["android-id-shape"] = "id " + hex16,
            ["private-ip"] = "host 192." + "168.1.23",
            ["mac-address"] = "mac " + string.Join(":", Enumerable.Repeat("0a", 6)),
            ["copyleft-licence-text"] = "GNU " + "GENERAL PUBLIC LICENSE   Version 3",
            ["wifi-secret"] = "ssid" + ": HomeNetwork5G",
            ["identifier-assignment"] = "serialno" + "=X7K2PROD91",
        };
        foreach (var (rule, line) in cases)
        {
            var found = Scanner.ScanLine("seed.txt", 1, line).Select(f => f.Rule).ToList();
            Check.True(found.Contains(rule), $"{rule} not detected (got: {string.Join(",", found)})");
        }
        Check.Equal(0, Scanner.ScanLine("ok.txt", 1, "placeholder serial 0123456789ABCDEF on 127.0.0.1").Count(), "allowed synthetic literals");
    }

    [Test("T14")]
    public static void Scanner_blocks_banned_files()
    {
        using var dir = new TempDir();
        foreach (var name in new[] { "LICENSE", "records.db", "model.gguf", "adbkey" }) File.WriteAllText(dir.File(name), "x");
        Directory.CreateDirectory(Path.Combine(dir.Path, "platform"));
        File.WriteAllText(Path.Combine(dir.Path, "platform", "adb.exe"), "x");
        var rules = Scanner.ScanTree(dir.Path).Select(f => f.Path).ToHashSet();
        foreach (var expected in new[] { "LICENSE", "records.db", "model.gguf", "adbkey", "platform/adb.exe" })
            Check.True(rules.Contains(expected), "blocked: " + expected);
    }

    [Test("DD-119")]
    public static void Nothing_shipped_can_authorise_a_test_step()
    {
        var root = RepoRoot() ?? throw new CheckFailedException("Repository root not found.");
        var callers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("AuthoriseOneTest(", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).ToList();
        Check.True(callers.SequenceEqual(["src/DoctorDudu.Application/Workspace.cs"]), "only its definition: " + string.Join(", ", callers));
    }
}
