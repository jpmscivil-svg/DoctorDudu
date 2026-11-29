using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Domain;

namespace DoctorDudu.Tests.Guard;

/// <summary>
/// TEST-ONLY simulation of the ADR-T2c guarded single-stream protocol (architecture 15 §3-4, brief 16).
/// It is NOT a shell template and nothing here can run on a device; it exists to prove the host-side
/// decision logic and the device-side recheck ordering against a fake ledger.
///
/// Application frames (strict, no searching output for markers):
///   device -> host:  "DDF1 &lt;TYPE&gt; &lt;nonce32hex&gt; &lt;payloadLength&gt;\n" + payload  (TYPE = CHALLENGE | POST)
///   host  -> device: "COMMIT &lt;nonce32hex&gt;\n"
/// Payload: ';'-separated key=value pairs, each key exactly once.
/// </summary>
public static class GuardWire
{
    public const int MaxPayload = 4096;

    public static byte[] Frame(string type, string nonce, string payload)
    {
        var body = Encoding.ASCII.GetBytes(payload);
        return [.. Encoding.ASCII.GetBytes($"DDF1 {type} {nonce} {body.Length.ToString(CultureInfo.InvariantCulture)}\n"), .. body];
    }

    public static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length <= max)
        {
            var n = await s.ReadAsync(one, ct);
            if (n == 0) return null;
            if (one[0] == (byte)'\n') return sb.ToString();
            if (one[0] < 0x20 || one[0] > 0x7E) throw new InvalidDataException("Non-printable byte in frame header.");
            sb.Append((char)one[0]);
        }
        throw new InvalidDataException("Frame header too long.");
    }

    public static async Task<(string Type, string Nonce, Dictionary<string, string> Fields)?> ReadFrameAsync(Stream s, CancellationToken ct)
    {
        var header = await ReadLineAsync(s, 128, ct);
        if (header is null) return null;
        var parts = header.Split(' ');
        if (parts.Length != 4 || parts[0] != "DDF1" || parts[1] is not ("CHALLENGE" or "POST") ||
            !IsHex(parts[2], 32) || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var len) || len > MaxPayload)
            throw new InvalidDataException("Malformed frame header.");
        var body = new byte[len];
        var read = 0;
        while (read < len)
        {
            var n = await s.ReadAsync(body.AsMemory(read), ct);
            if (n == 0) throw new InvalidDataException("Truncated frame body.");
            read += n;
        }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Encoding.ASCII.GetString(body).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0 || !fields.TryAdd(pair[..eq], pair[(eq + 1)..])) throw new InvalidDataException("Duplicate or malformed field.");
        }
        return (parts[1], parts[2], fields);
    }

    public static bool IsHex(string s, int length) => s.Length == length && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>On-device identity digest (ADR-I3): SHA-256 over fixed framing; the raw ID never leaves the device.</summary>
    public static string DeviceDigest(string saltHex, string canonicalAndroidId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes($"DoctorDudu/identity/v2|user=0|salt={saltHex}|id={canonicalAndroidId}")));

    /// <summary>Host-side keyed fingerprint stored at enrolment.</summary>
    public static byte[] HostHmac(byte[] hostKey, string digestHex) =>
        HMACSHA256.HashData(hostKey, Encoding.ASCII.GetBytes("DoctorDudu/identity/v2/hmac|" + digestHex));
}

public enum Transition { DisableUser, RestoreDefault, RestoreEnabled }

public sealed record GuardArgs(string NonceHex, string SaltHex, string PackageId, int UserId, Transition Transition)
{
    public EnabledState Target => Transition switch
    {
        Transition.DisableUser => EnabledState.DisabledUser,
        Transition.RestoreDefault => EnabledState.Default,
        _ => EnabledState.Enabled,
    };
}

/// <summary>The simulated TV side. Holds a raw synthetic Android ID that must never appear on the wire.</summary>
public sealed class GuardDevice(string rawAndroidId, string bootId, string build)
{
    public string RawAndroidId { get; set; } = rawAndroidId;
    public string BootId { get; set; } = bootId;
    public string Build { get; set; } = build;
    public Dictionary<(int, string), EnabledState> Ledger { get; } = new();
    public List<string> AppliedMutations { get; } = [];

    /// <summary>Test hook: runs after COMMIT is received and before the device rechecks (external actor / swap).</summary>
    public Action? BetweenCommitAndRecheck { get; set; }
    public bool DropStreamAfterApply { get; set; }

    public async Task RunAsync(Stream stream, GuardArgs args, TimeSpan commitTimeout, CancellationToken ct)
    {
        // 1. Validate arguments (constant template + strict values only).
        if (!GuardWire.IsHex(args.NonceHex, 32) || !GuardWire.IsHex(args.SaltHex, 64) || !PackageId.IsValid(args.PackageId) || args.UserId is < 0 or > 1000)
            return;
        if (!IsCanonicalId(RawAndroidId)) return;

        // 2. Observe and emit CHALLENGE. Digest only: never the raw ID.
        string Snapshot() => Ledger.TryGetValue((args.UserId, args.PackageId), out var s)
            ? $"pkg:{args.PackageId}|user:{args.UserId}|enabled:{(int)s}|installed:true"
            : "absent";
        var digest = GuardWire.DeviceDigest(args.SaltHex, RawAndroidId);
        var boot = BootId;
        var buildAtChallenge = Build;
        var snapshot = Snapshot();
        var payload = $"digest={digest};boot={boot};build={buildAtChallenge};user={args.UserId};snapshot={snapshot}";
        await stream.WriteAsync(GuardWire.Frame("CHALLENGE", args.NonceHex, payload), ct);

        // 3. Wait for exactly "COMMIT <nonce>\n" on the same stream, with a real deadline. EOF, timeout or anything else: stop.
        string? line;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(commitTimeout);
            try { line = await GuardWire.ReadLineAsync(stream, 64, deadline.Token); }
            catch (OperationCanceledException) { return; }
            catch (InvalidDataException) { return; }
        }
        if (line != "COMMIT " + args.NonceHex) return;

        BetweenCommitAndRecheck?.Invoke();

        // 4. Recheck identity, boot, build and the exact snapshot against what this device itself captured.
        if (GuardWire.DeviceDigest(args.SaltHex, RawAndroidId) != digest || BootId != boot || Build != buildAtChallenge || Snapshot() != snapshot)
        {
            await stream.WriteAsync(GuardWire.Frame("POST", args.NonceHex, "result=refused-stale"), ct);
            return;
        }

        // 5. Exactly one typed transition on the fake ledger.
        var current = Ledger[(args.UserId, args.PackageId)];
        if (TransitionPolicy.Evaluate(current, args.Target) != TransitionVerdict.Allowed)
        {
            await stream.WriteAsync(GuardWire.Frame("POST", args.NonceHex, "result=refused-transition"), ct);
            return;
        }
        Ledger[(args.UserId, args.PackageId)] = args.Target;
        AppliedMutations.Add($"{args.PackageId}:{(int)current}->{(int)args.Target}");
        if (DropStreamAfterApply) { stream.Dispose(); return; }

        // 6. Read back in the same stream.
        await stream.WriteAsync(GuardWire.Frame("POST", args.NonceHex, $"result=applied;snapshot={Snapshot()}"), ct);
    }

    private static bool IsCanonicalId(string id) => GuardWire.IsHex(id, 16) && id.Any(c => c != '0');
}

public interface IIntentJournal
{
    /// <summary>Durably records the typed intent and inverse. Must throw if durability cannot be guaranteed.</summary>
    void RecordIntent(string planHash, string packageId, EnabledState from, EnabledState to);
}

public sealed class MemoryJournal : IIntentJournal
{
    public bool FailNext { get; set; }
    public List<string> Intents { get; } = [];

    public void RecordIntent(string planHash, string packageId, EnabledState from, EnabledState to)
    {
        if (FailNext) throw new IOException("Simulated disk full: intent not durable.");
        Intents.Add($"{planHash}:{packageId}:{(int)from}->{(int)to}");
    }
}

public enum GuardOutcome { RefusedBeforeCommit, Verified, NotApplied, Unknown }

public sealed record GuardResult(GuardOutcome Outcome, string Reason, bool CommitSent);

public sealed record EnrolledIdentity(byte[] Hmac, string BootId, string Build);

/// <summary>The host side: verifies the challenge, persists intent, sends one COMMIT, verifies the result. Never retries.</summary>
public sealed class GuardHost(byte[] hostKey, IIntentJournal journal)
{
    public async Task<GuardResult> RunAsync(Stream stream, GuardArgs args, EnrolledIdentity enrolled, EnabledState expected, TimeSpan timeout, CancellationToken ct)
    {
        if (TransitionPolicy.Evaluate(expected, args.Target) != TransitionVerdict.Allowed)
            return new(GuardOutcome.RefusedBeforeCommit, "Transition not allowed by policy.", false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        (string Type, string Nonce, Dictionary<string, string> Fields)? challenge;
        try { challenge = await GuardWire.ReadFrameAsync(stream, deadline.Token); }
        catch (Exception ex) when (ex is InvalidDataException or OperationCanceledException or IOException)
        { return new(GuardOutcome.RefusedBeforeCommit, "Bad or missing challenge: " + ex.Message, false); }

        if (challenge is null) return new(GuardOutcome.RefusedBeforeCommit, "Stream ended before challenge.", false);
        var (type, nonce, f) = challenge.Value;
        if (type != "CHALLENGE" || nonce != args.NonceHex) return new(GuardOutcome.RefusedBeforeCommit, "Unexpected frame or nonce.", false);
        string[] required = ["digest", "boot", "build", "user", "snapshot"];
        if (f.Count != required.Length || required.Any(k => !f.ContainsKey(k))) return new(GuardOutcome.RefusedBeforeCommit, "Challenge fields incomplete or unexpected.", false);
        if (!GuardWire.IsHex(f["digest"], 64)) return new(GuardOutcome.RefusedBeforeCommit, "Malformed digest.", false);

        var hmac = GuardWire.HostHmac(hostKey, f["digest"]);
        if (!CryptographicOperations.FixedTimeEquals(hmac, enrolled.Hmac)) return new(GuardOutcome.RefusedBeforeCommit, "Identity mismatch: not the enrolled device.", false);
        if (f["boot"] != enrolled.BootId) return new(GuardOutcome.RefusedBeforeCommit, "Device rebooted since the plan was approved.", false);
        if (f["build"] != enrolled.Build) return new(GuardOutcome.RefusedBeforeCommit, "Firmware changed since the plan was approved.", false);
        if (f["user"] != args.UserId.ToString(CultureInfo.InvariantCulture)) return new(GuardOutcome.RefusedBeforeCommit, "User scope mismatch.", false);
        var expectedSnapshot = $"pkg:{args.PackageId}|user:{args.UserId}|enabled:{(int)expected}|installed:true";
        if (f["snapshot"] != expectedSnapshot) return new(GuardOutcome.RefusedBeforeCommit, "Package state is not what the plan expected.", false);

        try { journal.RecordIntent(args.NonceHex, args.PackageId, expected, args.Target); }
        catch (IOException ex) { return new(GuardOutcome.RefusedBeforeCommit, "Intent not durable: " + ex.Message, false); }

        // Exactly one COMMIT, on this stream only.
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"COMMIT {args.NonceHex}\n"), deadline.Token);

        try
        {
            var post = await GuardWire.ReadFrameAsync(stream, deadline.Token);
            if (post is null) return new(GuardOutcome.Unknown, "Stream ended after COMMIT; reconcile with a fresh read-only session.", true);
            var (ptype, pnonce, pf) = post.Value;
            if (ptype != "POST" || pnonce != args.NonceHex || !pf.TryGetValue("result", out var result))
                return new(GuardOutcome.Unknown, "Unexpected frame after COMMIT.", true);
            if (result.StartsWith("refused", StringComparison.Ordinal)) return new(GuardOutcome.NotApplied, "Device refused: " + result, true);
            var targetSnapshot = $"pkg:{args.PackageId}|user:{args.UserId}|enabled:{(int)args.Target}|installed:true";
            return result == "applied" && pf.GetValueOrDefault("snapshot") == targetSnapshot
                ? new(GuardOutcome.Verified, "Exact target state read back.", true)
                : new(GuardOutcome.Unknown, "Read-back does not show the exact target state.", true);
        }
        catch (Exception ex) when (ex is InvalidDataException or OperationCanceledException or IOException)
        {
            return new(GuardOutcome.Unknown, "Lost or malformed result after COMMIT: " + ex.Message, true);
        }
    }
}
