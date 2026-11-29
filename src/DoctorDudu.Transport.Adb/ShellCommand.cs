namespace DoctorDudu.Transport.Adb;

/// <summary>
/// A device shell command that may be sent over "shell,v2,raw:". The text becomes shell input on the
/// device (it is run via sh -c), so only a conservative character set is accepted: letters, digits,
/// space and . _ - : / = ,. No quotes, $, `, ;, |, &amp;, &lt;, &gt;, *, ?, backslash, newline or NUL.
/// Callers build commands from constant templates plus strictly validated arguments (DD-057).
/// </summary>
public sealed record ShellCommand
{
    public const int MaxLength = 1024;

    public string TemplateId { get; }
    public string Text { get; }

    public ShellCommand(string templateId, string text)
    {
        if (string.IsNullOrWhiteSpace(templateId)) throw new ArgumentException("Template id required.", nameof(templateId));
        if (!IsSafe(text)) throw new ArgumentException("Command contains characters outside the safe set.", nameof(text));
        TemplateId = templateId;
        Text = text;
    }

    public static bool IsSafe(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength) return false;
        if (text[0] == ' ' || text[^1] == ' ') return false;
        foreach (var c in text)
        {
            var ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                or ' ' or '.' or '_' or '-' or ':' or '/' or '=' or ',';
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>Raw (non-PTY) shell with the v2 protocol: separate stdout/stderr and an exit code.</summary>
    public string ToServiceString() => "shell,v2,raw:" + Text;
}
