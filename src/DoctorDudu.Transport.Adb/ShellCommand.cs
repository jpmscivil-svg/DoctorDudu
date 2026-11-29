using System.Globalization;
using System.Text.RegularExpressions;

namespace DoctorDudu.Transport.Adb;

/// <summary>
/// A device shell command that may be sent over "shell,v2,raw:". The text becomes shell input on the
/// device (it is run via sh -c), so only a conservative character set is accepted: letters, digits,
/// space and . _ - : / = ,. No quotes, $, `, ;, |, &amp;, &lt;, &gt;, *, ?, backslash, newline or NUL.
/// Callers build commands from constant templates plus strictly validated arguments (DD-057).
/// </summary>
public sealed partial record ShellCommand
{
    public const int MaxLength = 1024;

    public string TemplateId { get; }
    public string Text { get; }

    public ShellCommand(string templateId, string text)
    {
        if (string.IsNullOrWhiteSpace(templateId)) throw new ArgumentException("Template id required.", nameof(templateId));
        if (!IsAcceptable(text)) throw new ArgumentException("Command contains characters outside the safe set.", nameof(text));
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

    /// <summary>
    /// The one command allowed outside the safe character set (ADR-I3, OD-1): the device hashes its own
    /// Android ID with an installation salt, so the raw ID never leaves the device. The text is a fixed
    /// constant; only a 64-character lowercase hex salt and a user number are substituted, and the whole
    /// text must match <see cref="IdentityDigestPattern"/> exactly.
    /// </summary>
    public static ShellCommand IdentityDigest(string saltHex, int userId)
    {
        ArgumentNullException.ThrowIfNull(saltHex);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(CultureInfo.InvariantCulture);
        var text = $"printf %s \"{IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum";
        return new ShellCommand("identity-digest", text);
    }

    /// <summary>The preimage the device hashes; exposed so the host can recognise digests of empty or null IDs.</summary>
    public static string IdentityPreimage(string saltHex, int userId, string androidId) =>
        $"{IdentityPrefix}|user={userId.ToString(CultureInfo.InvariantCulture)}|salt={saltHex}|id={androidId}";

    public const string IdentityPrefix = "DoctorDudu/identity/v2";

    /// <summary>
    /// For the write module only: a command whose exact text was already matched against that module's own
    /// fixed template. Not reachable from read code (internal, visible to DoctorDudu.Device.Write).
    /// </summary>
    internal static ShellCommand FromVerifiedTemplate(string templateId, string text, Func<string, bool> templateMatches)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength || !templateMatches(text) || text.Contains('\n') || text.Contains('\0'))
            throw new ArgumentException("Command does not match its template.", nameof(text));
        return new ShellCommand(templateId, text, verified: true);
    }

    private ShellCommand(string templateId, string text, bool verified)
    {
        _ = verified;
        TemplateId = templateId;
        Text = text;
    }

    public static bool IsAcceptable(string? text) => IsSafe(text) || (text is not null && IdentityDigestPattern().IsMatch(text));

    [GeneratedRegex(@"\Aprintf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=(?<salt>[0-9a-f]{64})\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\z", RegexOptions.CultureInvariant)]
    public static partial Regex IdentityDigestPattern();

    /// <summary>Raw (non-PTY) shell with the v2 protocol: separate stdout/stderr and an exit code.</summary>
    public string ToServiceString() => "shell,v2,raw:" + Text;
}
