using DoctorDudu.PrivacyScan;

// Usage: DoctorDudu.PrivacyScan [repoRoot] [--files f1 f2 ...]
var root = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? Path.GetFullPath(args[0]) : Directory.GetCurrentDirectory();
var filesIndex = Array.IndexOf(args, "--files");

IReadOnlyList<Finding> findings;
if (filesIndex >= 0)
{
    var list = new List<Finding>();
    foreach (var f in args[(filesIndex + 1)..])
    {
        var full = Path.GetFullPath(Path.Combine(root, f));
        if (File.Exists(full)) list.AddRange(Scanner.ScanFile(root, full));
    }
    findings = list;
}
else
{
    findings = Scanner.ScanTree(root);
}

foreach (var f in findings)
    Console.Error.WriteLine($"{f.Path}:{f.Line}: [{f.Rule}] {f.Excerpt}");

Console.WriteLine(findings.Count == 0 ? "Privacy scan: clean." : $"Privacy scan: {findings.Count} finding(s). Commit blocked.");
return findings.Count == 0 ? 0 : 1;
