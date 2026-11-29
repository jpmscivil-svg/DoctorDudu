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

    /// <summary>The fixed change templates are longer than any read; this still fits one legacy (v1, 4 KB) adb request.</summary>
    public const int MaxTemplateLength = 4000;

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
        return new ShellCommand("identity-digest", IdentityText(saltHex, userId));
    }

    /// <summary>
    /// The identity read. The box first checks its own Android ID has a sane shape (only lowercase hex, at least 8
    /// characters; Android drops leading zeros, so 16 is not required) and prints DD_ID_INVALID otherwise, so broken
    /// or placeholder IDs never become an identity (DD-066). The preimage is unchanged, so existing identities stay valid.
    /// </summary>
    public static string IdentityText(string saltHex, int userId)
    {
        var u = userId.ToString(CultureInfo.InvariantCulture);
        return $"i=$(settings get --user {u} secure android_id); case \"$i\" in \"\"|*[!0-9a-f]*|?|??|???|????|?????|??????|???????) echo DD_ID_INVALID;; " +
               $"*) printf %s \"{IdentityPrefix}|user={u}|salt={saltHex}|id=$i\" | sha256sum;; esac";
    }

    /// <summary>Marker printed between the identity proof and the boot id in an identity-bound read.</summary>
    public const string BoundMarker = "DD_ID_END";
    /// <summary>Marker printed between the boot id and the data (DD-086: every read also proves which boot it came from).</summary>
    public const string BootMarker = "DD_BOOT_END";

    /// <summary>
    /// An identity-bound read (DD-063): one stream that proves which box answered and then runs one registered
    /// read, so the data cannot come from a different box than the proof. <paramref name="inner"/> must itself
    /// be a safe registered read.
    /// </summary>
    public static ShellCommand Bound(string saltHex, int userId, ShellCommand inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!IsSafe(inner.Text) && !IsBatch(inner.Text)) throw new ArgumentException("Only a safe registered read can be bound.", nameof(inner));
        return new ShellCommand("bound-" + inner.TemplateId, IdentityText(saltHex, userId) + "; echo " + BoundMarker + "; cat /proc/sys/kernel/random/boot_id; echo " + BootMarker + "; " + inner.Text);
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
        if (string.IsNullOrEmpty(text) || text.Length > MaxTemplateLength || !templateMatches(text) || text.Contains('\n') || text.Contains('\0'))
            throw new ArgumentException("Command does not match its template.", nameof(text));
        return new ShellCommand(templateId, text, verified: true);
    }

    private ShellCommand(string templateId, string text, bool verified)
    {
        _ = verified;
        TemplateId = templateId;
        Text = text;
    }

    /// <summary>
    /// G4c L6 read-only check that the box's shell has what the guarded template relies on: sha256sum (hashing a
    /// constant) and a bounded read that really stops waiting ("read -t", timed against a pipe that stays open longer).
    /// Changes nothing; reads nothing about the box.
    /// </summary>
    public const string ShellCapabilityText =
        "printf %s abc | sha256sum; sleep 3 | { s=$(date +%s); read -r -t 1 v; r=$?; echo DD_READT $r $(( $(date +%s) - s )); }";

    public static ShellCommand ShellCapability() => new("shell-capability", ShellCapabilityText);

    public static bool IsAcceptable(string? text) =>
        text == ShellCapabilityText || IsSafe(text) || IsBatch(text) || (text is not null && (IdentityDigestPattern().IsMatch(text) ||
            (BoundPattern().Match(text) is { Success: true } b && (IsSafe(b.Groups["inner"].Value) || IsBatch(b.Groups["inner"].Value)))));

    /// <summary>Separator prefix: after part i the box prints "DD_SEP_i &lt;exit code&gt;" on its own line (DD-098).</summary>
    public const string BatchSeparator = "DD_SEP_";

    /// <summary>
    /// Several tiny reads in one shell session (G4b): each part must itself be a safe command. After each part the
    /// box prints a numbered separator with that part's own exit code, so a failing part is never mistaken for a
    /// value and a shifted or missing separator is detected. Parts are split again by the reader.
    /// </summary>
    public static ShellCommand Batch(string templateId, IReadOnlyList<ShellCommand> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count < 2 || parts.Any(p => !IsSafe(p.Text))) throw new ArgumentException("A batch is two or more safe commands.", nameof(parts));
        var text = string.Join("; ", parts.Select((p, i) => $"{p.Text}; echo {BatchSeparator}{(i + 1).ToString(CultureInfo.InvariantCulture)} $?"));
        return new ShellCommand(templateId, text);
    }

    /// <summary>The parts of a batch text, or null if it is not exactly safe parts each followed by its numbered separator.</summary>
    public static IReadOnlyList<string>? BatchParts(string? text)
    {
        if (text is null || text.Length > MaxLength || !text.Contains("; echo " + BatchSeparator, StringComparison.Ordinal)) return null;
        var parts = new List<string>();
        var rest = text;
        for (var n = 1; ; n++)
        {
            var sep = $"; echo {BatchSeparator}{n.ToString(CultureInfo.InvariantCulture)} $?";
            var at = rest.IndexOf(sep, StringComparison.Ordinal);
            if (at <= 0) return null;
            var part = rest[..at];
            if (!IsSafe(part)) return null;
            parts.Add(part);
            rest = rest[(at + sep.Length)..];
            if (rest.Length == 0) break;
            if (!rest.StartsWith("; ", StringComparison.Ordinal)) return null;
            rest = rest[2..];
        }
        return parts.Count >= 2 ? parts : null;
    }

    private static bool IsBatch(string? text) => BatchParts(text) is not null;

    private const string IdentityRegex =
        @"i=\$\(settings get --user (?<u>0|[1-9][0-9]{0,3}) secure android_id\); case ""\$i"" in """"\|\*\[!0-9a-f\]\*\|\?\|\?\?\|\?\?\?\|\?\?\?\?\|\?\?\?\?\?\|\?\?\?\?\?\?\|\?\?\?\?\?\?\?\) echo DD_ID_INVALID;; " +
        @"\*\) printf %s ""DoctorDudu/identity/v2\|user=\k<u>\|salt=(?<salt>[0-9a-f]{64})\|id=\$i"" \| sha256sum;; esac";

    [GeneratedRegex(@"\A" + IdentityRegex + @"\z", RegexOptions.CultureInvariant)]
    public static partial Regex IdentityDigestPattern();

    [GeneratedRegex(@"\A" + IdentityRegex + @"; echo DD_ID_END; cat /proc/sys/kernel/random/boot_id; echo DD_BOOT_END; (?<inner>[^|&`\n]+)\z", RegexOptions.CultureInvariant)]
    public static partial Regex BoundPattern();

    /// <summary>Raw (non-PTY) shell with the v2 protocol: separate stdout/stderr and an exit code.</summary>
    public string ToServiceString() => "shell,v2,raw:" + Text;
}
