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
            // Keep the last five sessions only (DD-093).
            for (var i = 4; i >= 1; i--)
            {
                var older = $"{path}.{i}";
                if (File.Exists(older)) File.Move(older, $"{path}.{i + 1}", overwrite: true);
            }
            if (File.Exists(path)) File.Move(path, $"{path}.1", overwrite: true);
            File.WriteAllText(path, $"Doctor Dudu read log, session started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _broken = true; // Diagnostics only: a log that cannot be written never stops a scan or a change.
        }
    }

    /// <summary>Appends one line. Never throws: a full disk or a locked file must not turn a confirmed change into an error (DD-072).</summary>
    private long _written;
    private const long MaxBytes = 1024 * 1024;

    private void Append(string line)
    {
        lock (_gate)
        {
            if (_broken || _written > MaxBytes) return;
            _written += line.Length;
            try { File.AppendAllText(_path, line); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _broken = true; }
        }
    }

    /// <summary>A free-form diagnostics line (for example scan timings).</summary>
    public void Note(string text) => Append($"{DateTimeOffset.Now:HH:mm:ss} {OneLine(text, 400)}{Environment.NewLine}");

    internal static long Start() => Stopwatch.GetTimestamp();

    /// <summary>
    /// One line per read: template, outcome, exit code, sizes and time only. Never the command's arguments, the
    /// box's output or raw error text, which can hold app names, the identity proof or addresses (DD-093).
    /// </summary>
    internal void Record(long transportId, ShellCommand command, ShellResult r, long started)
    {
        var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Append(string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:HH:mm:ss} t{transportId} {command.TemplateId} {r.Outcome} exit={r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"} out={r.Stdout.Length}B err={r.Stderr.Length}B {ms}ms{(r.Error is null ? "" : " error=" + Category(r.Error))}{Environment.NewLine}"));
    }

    /// <summary>The kind of error, without its details: the words before the first colon, letters and spaces only.</summary>
    internal static string Category(string error)
    {
        var head = error.Split(':')[0];
        var clean = new string(head.Where(c => char.IsAsciiLetter(c) || c == ' ').ToArray()).Trim();
        return "\"" + (clean.Length > 40 ? clean[..40] : clean) + "\"";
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

    /// <summary>Logs a change's outcome: verb, outcome, exit and sizes only. Never the command, the box's output or the app id (DD-093).</summary>
    public void RecordChange(long transportId, string verb, ShellResult r, bool committed)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:HH:mm:ss} t{transportId} CHANGE {verb} committed={committed} {r.Outcome} exit={r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"} out={r.Stdout.Length}B err={r.Stderr.Length}B{Environment.NewLine}");
        Append(line);
    }

    private static string OneLine(string s, int max)
    {
        var t = s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal).Replace("\"", "'", StringComparison.Ordinal);
        return t.Length <= max ? t : t[..max] + "...";
    }
}
