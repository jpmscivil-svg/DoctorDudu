using System.Diagnostics;
using System.Globalization;
using System.Text;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>
/// A local diagnostics log of live reads (one line each): template, outcome, exit code, sizes, timing and,
/// for reads that did not complete cleanly, the start of stderr/stdout. It lives in the user's local
/// app-data folder, is cleared each session, and never records the identity read's text.
/// </summary>
public sealed class ReadLog
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private bool _broken;

    /// <summary>Also keep the raw output of a few large reads (off by default: it is disk activity nobody needs day to day) (DD-072).</summary>
    public bool SaveRawDumps { get; init; }

    public ReadLog(string path)
    {
        _path = path;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"Doctor Dudu read log, session started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _broken = true; // Diagnostics only: a log that cannot be written never stops a scan or a change.
        }
    }

    /// <summary>Appends one line. Never throws: a full disk or a locked file must not turn a confirmed change into an error (DD-072).</summary>
    private void Append(string line)
    {
        lock (_gate)
        {
            if (_broken) return;
            try { File.AppendAllText(_path, line); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _broken = true; }
        }
    }

    /// <summary>A free-form diagnostics line (for example scan timings).</summary>
    public void Note(string text) => Append($"{DateTimeOffset.Now:HH:mm:ss} {OneLine(text, 400)}{Environment.NewLine}");

    internal static long Start() => Stopwatch.GetTimestamp();

    internal void Record(long transportId, ShellCommand command, ShellResult r, long started)
    {
        var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var clean = r.Outcome == ShellOutcome.Exited && r.ExitCode == 0;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:HH:mm:ss} t{transportId} {command.TemplateId} ");
        if (command.TemplateId != "identity-digest") sb.Append('[').Append(command.Text).Append("] ");
        sb.Append(CultureInfo.InvariantCulture, $"{r.Outcome} exit={r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"} out={r.Stdout.Length}B err={r.Stderr.Length}B {ms}ms");
        if (r.Error is not null) sb.Append(" error=\"").Append(OneLine(r.Error, 200)).Append('"');
        var showOutput = !clean || command.TemplateId == "thermal";
        if (showOutput && r.Stderr.Length > 0) sb.Append(" stderr=\"").Append(OneLine(Encoding.UTF8.GetString(r.Stderr), 300)).Append('"');
        if (showOutput && r.Stdout.Length > 0 && command.TemplateId != "identity-digest") sb.Append(" stdout=\"").Append(OneLine(Encoding.UTF8.GetString(r.Stdout, 0, Math.Min(r.Stdout.Length, 4000)), 600)).Append('"');
        Append(sb.Append(Environment.NewLine).ToString());
    }

    /// <summary>
    /// Keeps the latest raw output of a few reads next to the log (diagnostics folder only), so a format surprise
    /// on a real box can be checked. Overwritten on every scan; never stored in the medical record.
    /// </summary>
    public void SaveRaw(string commandText, byte[] stdout, byte[] stderr)
    {
        var name = "raw-" + new string(commandText.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-') + ".txt";
        try
        {
            lock (_gate) File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(_path)!, name), [.. stdout, .. Encoding.UTF8.GetBytes("\n--- stderr ---\n"), .. stderr]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics only.
        }
    }

    /// <summary>Logs a change's outcome without the command text (it contains the identity check values).</summary>
    public void RecordChange(long transportId, string packageId, string verb, ShellResult r)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:HH:mm:ss} t{transportId} CHANGE {verb} {packageId} {r.Outcome} exit={r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"} stdout=\"{OneLine(Encoding.UTF8.GetString(r.Stdout), 200)}\" stderr=\"{OneLine(Encoding.UTF8.GetString(r.Stderr), 200)}\"{Environment.NewLine}");
        Append(line);
    }

    private static string OneLine(string s, int max)
    {
        var t = s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal).Replace("\"", "'", StringComparison.Ordinal);
        return t.Length <= max ? t : t[..max] + "...";
    }
}
