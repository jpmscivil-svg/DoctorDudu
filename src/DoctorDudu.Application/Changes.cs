using System.Security.Cryptography;
using DoctorDudu.Android.Read;
using DoctorDudu.Domain;
using DoctorDudu.Storage;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Application;

public enum ChangeVerb
{
    /// <summary>0 or 1 -> 3.</summary>
    SwitchOff,
    /// <summary>3 -> 1.</summary>
    SwitchOnEnabled,
    /// <summary>3 -> 0.</summary>
    SwitchOnDefault,
    /// <summary>Remove for this user (built-in: put-back possible; your own app: uninstalled).</summary>
    Remove,
    /// <summary>Put a removed built-in app back for this user.</summary>
    PutBack,
    /// <summary>RUN_ANY_IN_BACKGROUND -> ignore. Nothing is stopped (DD-069).</summary>
    BlockBackground,
    /// <summary>RUN_ANY_IN_BACKGROUND -> default.</summary>
    BackgroundDefault,
    /// <summary>RUN_ANY_IN_BACKGROUND -> allow.</summary>
    BackgroundAllow,
}

/// <summary>What the guarded command reported. Interpreted by the sender, which knows the wire format.</summary>
public enum SendVerdict
{
    /// <summary>The box ran the change and reported the new state.</summary>
    Applied,
    /// <summary>The box's own check (same box, same firmware) refused before changing anything.</summary>
    RefusedByBox,
    /// <summary>The app was no longer in the approved state when the box showed it, so Doctor Dudu did not send COMMIT.</summary>
    StateChanged,
    /// <summary>Certainly nothing was sent (e.g. could not connect, or Doctor Dudu refused the request).</summary>
    NotSent,
    /// <summary>Sent, but the result is not known (connection lost, timeout, unexpected reply).</summary>
    Uncertain,
}

/// <summary>What the box read back in the same session after a change: the app's block (null if it has none) and whether it is still listed.</summary>
public sealed record AfterState(PackageObservation? Package, bool? Listed);

public sealed record SendResult(SendVerdict Verdict, string Detail)
{
    public AfterState? After { get; init; }
}

/// <summary>
/// The owner's one-shot approval (DD-082): minted when the question is shown, consumed once by the executor.
/// <see cref="Seen"/> is the exact state the owner was looking at; the change happens only if the box still shows it.
/// </summary>
public sealed record ChangeApproval(string Nonce, Guid DeviceId, string IdentityFingerprintHex, int UserId, string PackageId, DeviceAction Action,
    PackageObservation Seen, string Build, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

/// <summary>One guarded change for the sender: the exact approved state, the approval nonce for COMMIT, and a last-moment validity check.</summary>
public sealed record ChangeOrder(string PackageId, ChangeVerb Verb, PackageObservation Expected, string Build, string Nonce, Func<bool> StillApproved);



/// <summary>Sends exactly one guarded change to one live box. Implemented only by the write module; never retries.</summary>
public interface IChangeSender
{
    Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct);

    /// <summary>Opens one fixed settings screen on the TV (it changes nothing). Implemented by the write module.</summary>
    Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, string buildFingerprint, CancellationToken ct, string? packageId = null) =>
        Task.FromResult(new SendResult(SendVerdict.NotSent, "not supported"));

    /// <summary>Asks Android to delete every app's cache (temporary files apps rebuild). Implemented by the write module.</summary>
    Task<SendResult> FreeAppCachesAsync(IDeviceSource source, string buildFingerprint, CancellationToken ct) =>
        Task.FromResult(new SendResult(SendVerdict.NotSent, "not supported"));
}

/// <summary>Settings screens Doctor Dudu can open on the TV for the owner to use with the remote.</summary>
public enum DeviceScreen { SystemUpdate, About, AppInfo }

public sealed partial class Workspace
{
    /// <summary>The sender's detail when the box positively reported it has no such screen.</summary>
    public const string ScreenUnsupported = "the box has no such screen";
}

public enum ChangeResultKind { Done, NotMade, Blocked, Unknown }

public sealed record ChangeResult(ChangeResultKind Kind, string Message, DeviceView View);

public sealed partial class Workspace
{
    /// <summary>
    /// Opens the box's own System update screen, so the owner can check with the remote. Doctor Dudu never installs
    /// firmware; Xiaomi's updater decides what is offered. Falls back to the About screen if the box has no direct link.
    /// </summary>
    public Task<string> OpenUpdateScreenAsync(DeviceView view, CancellationToken ct) => Locked(view, () => OpenUpdateScreenCoreAsync(view, ct), ct);

    /// <summary>Navigation, cache and changes never overlap on one box (DD-092).</summary>
    private async Task<string> Locked(DeviceView view, Func<Task<string>> run, CancellationToken ct)
    {
        var gate = _deviceLocks.GetOrAdd(view.Device.DeviceId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return "Something else is running on this box. Nothing was sent.";
        try { return await run().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<string> OpenUpdateScreenCoreAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated) return "Demo: on a real box this opens System update on the TV.";
        if (_changes is null) return "Opening screens on the box is not available in this build.";
        if (TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        var r = await _changes.OpenScreenAsync(source, DeviceScreen.SystemUpdate, view.Device.Firmware.BuildFingerprint, ct).ConfigureAwait(false);
        if (r.Verdict == SendVerdict.Applied) return "The box accepted the request to open System update (look at the TV). Use the remote to check; Xiaomi decides what is offered.";
        if (r.Verdict == SendVerdict.RefusedByBox) return "Nothing was opened: the box did not match the one Doctor Dudu scanned. Rescan and try again.";
        // Only when the box positively said it has no such screen; after an uncertain result nothing else is sent (DD-071).
        if (r.Verdict != SendVerdict.NotSent || r.Detail != ScreenUnsupported)
            return "Doctor Dudu could not confirm the update screen opened (" + r.Detail + "). Look at the TV; nothing else was sent. On the box: Settings > Device Preferences > About > System update.";
        var about = await _changes.OpenScreenAsync(source, DeviceScreen.About, view.Device.Firmware.BuildFingerprint, ct).ConfigureAwait(false);
        return about.Verdict == SendVerdict.Applied
            ? "About is open on the TV. Choose System update there with the remote."
            : "The TV did not open the update screen (" + r.Detail + "). On the box: Settings > Device Preferences > About > System update.";
    }

    /// <summary>How long the owner's confirmation stays valid, from the moment the question is shown.</summary>
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(2);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _deviceLocks = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChangeApproval> _approvals = new(StringComparer.Ordinal);

    /// <summary>
    /// Mints the one-shot approval the owner is asked about (DD-082). It binds the box and its identity, the user,
    /// the app, the action and the exact state the owner is looking at, with a random nonce and a two-minute
    /// expiry. Returns null with a reason if the change is not offered. An approval can be used once only.
    /// </summary>
    public (ChangeApproval? Approval, string Reason) RequestApproval(DeviceView view, string packageId, DeviceAction action)
    {
        ArgumentNullException.ThrowIfNull(view);
        var app = view.Apps.FirstOrDefault(a => a.PackageId == packageId);
        if (app is null || app.Status != ObservationStatus.Observed || app.State is null)
            return (null, "The app's state on screen was not read cleanly. Rescan first.");
        var offered = app.Actions.FirstOrDefault(a => a.Action == action);
        if (offered is not { Available: true }) return (null, offered?.Reason ?? "That change is not offered.");
        var source = _sources.FirstOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null || source.IdentityFingerprint.IsEmpty) return (null, "That box is no longer connected with a confirmed identity. Use Find boxes.");
        var now = _clock.GetUtcNow();
        var approval = new ChangeApproval(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), view.Device.DeviceId,
            Convert.ToHexStringLower(source.IdentityFingerprint.Span), UserId, packageId, action, app.State, view.Device.Firmware.BuildFingerprint, now, now + ApprovalLifetime);
        _approvals[approval.Nonce] = approval;
        return (approval, "");
    }

    /// <summary>The owner said No (or closed the question): the approval can never be used.</summary>
    public void Revoke(ChangeApproval approval) => _approvals.TryRemove(approval.Nonce, out _);

    /// <summary>
    /// The guarded change workflow (ADR-T2c): consume the owner's one-shot approval, fresh identity-bound reads,
    /// policy with fresh context, a durable intent, then ONE guarded command. On the box the command re-checks
    /// identity, firmware and boot, prints the app's exact state and waits; Doctor Dudu compares that with the
    /// approved state and the approval's validity and only then sends COMMIT with the approval's nonce. The box
    /// reads the app back in the same stream. Anything uncertain is UNKNOWN and never retried (DD-081/082).
    /// </summary>
    public async Task<ChangeResult> ApplyChangeAsync(DeviceView view, ChangeApproval approval, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(approval);
        // One use only, and only one this workspace issued: consumed before anything else happens.
        if (!_approvals.TryRemove(approval.Nonce, out var issued) || issued != approval)
            return new(ChangeResultKind.Blocked, "That confirmation was already used or is not valid. Nothing was changed.", view);
        var now = _clock.GetUtcNow();
        if (approval.IssuedAt > now || now > approval.ExpiresAt)
            return new(ChangeResultKind.Blocked, "That confirmation is more than two minutes old, so nothing was changed. Try again.", view);
        if (approval.DeviceId != view.Device.DeviceId || approval.UserId != UserId)
            return new(ChangeResultKind.Blocked, "That confirmation was for a different box. Nothing was changed.", view);
        // One change at a time per box; scans of the box wait for it too (DD-089).
        var gate = _deviceLocks.GetOrAdd(view.Device.DeviceId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new(ChangeResultKind.Blocked, "Something else is running on this box. Nothing was sent.", view);
        try
        {
            return await ApplyChangeCoreAsync(view, approval, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Exact state equality: installed, the explicit enabled value (0-4), system flag and version (DD-081).</summary>
    public static bool SameState(PackageObservation a, PackageObservation b) =>
        a.Installed == b.Installed && a.EnabledState == b.EnabledState && a.IsSystem == b.IsSystem && a.VersionCode == b.VersionCode;

    private async Task<ChangeResult> ApplyChangeCoreAsync(DeviceView view, ChangeApproval approval, CancellationToken ct)
    {
        var packageId = approval.PackageId;
        var action = approval.Action;
        var source = _sources.FirstOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return new(ChangeResultKind.Blocked, "That box is no longer connected. Use Find boxes.", view);
        if (_changes is null || source.IsSimulated) return new(ChangeResultKind.Blocked, "Demo boxes cannot be changed.", view);
        // The live source, not the view, decides the identity (DD-085).
        if (source.IdentityFingerprint.IsEmpty || Convert.ToHexStringLower(source.IdentityFingerprint.Span) != approval.IdentityFingerprintHex)
            return new(ChangeResultKind.Blocked, "Doctor Dudu cannot confirm this is the box you approved. Nothing was sent.", view);

        // Fresh identity-bound reads: the app's exact state, the firmware, and the full package list (dependants).
        var inspector = new DeviceInspector(source.Reader, _clock);
        var row = await inspector.ReadPackageAsync(packageId, UserId, ct).ConfigureAwait(false);
        var fresh = UpdateRow(view, row);
        if (row.Status != ObservationStatus.Observed || row.State is null)
            return new(ChangeResultKind.Blocked, "The app's current state could not be read cleanly, so nothing was changed.", fresh);
        if (!SameState(row.State, approval.Seen))
            return new(ChangeResultKind.Blocked, "The app changed on the box since you looked, so nothing was sent. Check it again and decide.", fresh);
        var fingerprint = await inspector.ReadFingerprintAsync(ct).ConfigureAwait(false);
        if (fingerprint is null || fingerprint != view.Device.Firmware.BuildFingerprint || fingerprint != approval.Build)
            return new(ChangeResultKind.Blocked, "The box's firmware is not the one Doctor Dudu last read. Rescan before changing anything.", fresh);
        var installed = await inspector.ReadInstalledSetAsync(UserId, ct).ConfigureAwait(false);
        if (installed is null)
            return new(ChangeResultKind.Blocked, "The box's app list could not be read in full, so Doctor Dudu cannot check what depends on this app. Nothing was sent.", fresh);
        var roles = await inspector.ReadProtectedRolesAsync(UserId, ct).ConfigureAwait(false);

        bool? bg = null;
        BackgroundMode? mode = null;
        if (action is DeviceAction.KeepOutOfBackground or DeviceAction.AllowBackground)
        {
            mode = BackgroundModeText.Parse(await inspector.ReadBackgroundModeAsync(packageId, UserId, ct).ConfigureAwait(false));
            if (mode is null) return new(ChangeResultKind.Blocked, "Its background setting could not be read cleanly, so nothing was changed.", fresh);
            bg = mode == BackgroundMode.Ignore;
        }

        // Policy again, with fresh context (deny-first).
        var entry = _catalogue.Find(packageId);
        var context = ContextFor(view.Device, packageId, row.State, fingerprint, installed, roles: roles, rolesChecked: true);
        var allowed = ActionGate.For(action, entry, row.State, TargetFor(source, view.Device), bg, context);
        if (!allowed.Available) return new(ChangeResultKind.Blocked, allowed.Reason, fresh);

        var label = entry?.Label ?? view.Apps.FirstOrDefault(a => a.PackageId == packageId)?.DisplayName ?? packageId;
        var from = row.State.EnabledState;
        ChangeVerb verb;
        ChangeKind kind;
        EnabledState to;
        string requested;
        var exactRestore = false;
        switch (action)
        {
            case DeviceAction.KeepOutOfBackground or DeviceAction.AllowBackground:
                var block = action == DeviceAction.KeepOutOfBackground;
                var target = block ? BackgroundMode.Ignore : _store.ModeBeforeBlock(view.Device.DeviceId, UserId, packageId, fingerprint) ?? BackgroundMode.Default;
                verb = target switch { BackgroundMode.Ignore => ChangeVerb.BlockBackground, BackgroundMode.Allow => ChangeVerb.BackgroundAllow, _ => ChangeVerb.BackgroundDefault };
                (kind, from, to) = (ChangeKind.Background, (EnabledState)(int)mode!.Value, (EnabledState)(int)target);
                requested = $"Requested: {(block ? "restrict background activity" : "allow background activity")}: {label} ({packageId})";
                break;
            case DeviceAction.Remove:
                (verb, kind, to) = (ChangeVerb.Remove, ChangeKind.Remove, from);
                requested = $"Requested: remove {label} ({packageId}){(row.State.IsSystem ? "" : ", an app you installed")}";
                break;
            case DeviceAction.Restore when !row.State.Installed:
                (verb, kind, to) = (ChangeVerb.PutBack, ChangeKind.PutBack, from);
                requested = $"Requested: put back {label} ({packageId})";
                break;
            default:
                var recorded = action == DeviceAction.Restore ? _store.StateBeforeSwitchOff(view.Device.DeviceId, UserId, packageId, fingerprint) : null;
                exactRestore = recorded is not null;
                to = action == DeviceAction.Disable ? EnabledState.DisabledUser : recorded ?? EnabledState.Default;
                if (TransitionPolicy.Evaluate(from, to) != TransitionVerdict.Allowed)
                    return new(ChangeResultKind.Blocked, "This change is not one Doctor Dudu allows.", fresh);
                verb = to switch { EnabledState.DisabledUser => ChangeVerb.SwitchOff, EnabledState.Enabled => ChangeVerb.SwitchOnEnabled, _ => ChangeVerb.SwitchOnDefault };
                kind = ChangeKind.State;
                requested = action == DeviceAction.Disable ? $"Requested: switch off {label} ({packageId})"
                    : exactRestore ? $"Requested: switch {label} ({packageId}) back to its recorded state"
                    : $"Requested: switch {label} ({packageId}) on to Android's default state";
                break;
        }

        // Durable intent first (WAL + FULL), keyed by the approval's nonce.
        _store.RecordChangeIntent(approval.Nonce, view.Device.DeviceId, UserId, packageId, from, to, requested, kind, fingerprint,
            new IntentDetail(approval.Seen.VersionCode, approval.Seen.Installed, (int)approval.Seen.EnabledState, action.ToString()));

        var order = new ChangeOrder(packageId, verb, approval.Seen, fingerprint, approval.Nonce,
            () => _clock.GetUtcNow() <= approval.ExpiresAt && _sources.Any(s => s.DeviceId == view.Device.DeviceId && s == source));
        var sent = await _changes.SendAsync(source, order, ct).ConfigureAwait(false);
        switch (sent.Verdict)
        {
            case SendVerdict.RefusedByBox:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, $"Not changed: the box's own check refused ({sent.Detail}).");
                return new(ChangeResultKind.NotMade, "Nothing changed: the box did not match the one Doctor Dudu read (identity, firmware or a restart). Rescan and try again.", fresh);
            case SendVerdict.StateChanged:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, "Not changed: the app's state on the box was not the approved one when the box checked.");
                return new(ChangeResultKind.NotMade, "Nothing changed: the app changed on the box just before the change. Rescan and decide again.", fresh);
            case SendVerdict.NotSent:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, $"Not sent: {sent.Detail}");
                return new(ChangeResultKind.NotMade, $"Nothing changed: {sent.Detail}", fresh);
        }

        if (kind == ChangeKind.Background)
            return await FinishBackgroundAsync(view, fresh, inspector, approval, packageId, label, from, to, sent, ct).ConfigureAwait(false);

        // The read-back from the same stream (same identity, boot and firmware) when the box completed it;
        // otherwise a separate identity-bound read, which can only say what it sees now.
        PackageObservation? observed;
        bool goneEntirely;
        if (sent.Verdict == SendVerdict.Applied && sent.After is { } after)
        {
            observed = after.Package;
            goneEntirely = after.Package is null && after.Listed == false;
        }
        else
        {
            var back = await inspector.ReadPackageAsync(packageId, UserId, ct).ConfigureAwait(false);
            observed = back.Status == ObservationStatus.Observed ? back.State : null;
            var listed = await inspector.ReadInstalledSetAsync(UserId, ct, includeRemoved: true).ConfigureAwait(false);
            goneEntirely = observed is null && listed is not null && !listed.Contains(packageId);
        }
        var final = goneEntirely ? RemoveRow(view, packageId)
            : observed is not null ? UpdateRow(view, new PackageRow(packageId, ObservationStatus.Observed, observed, null) { Uid = row.Uid })
            : fresh;
        bool? reached = kind switch
        {
            ChangeKind.Remove => goneEntirely || observed is { Installed: false } ? true : observed is { Installed: true } ? false : null,
            ChangeKind.PutBack => observed is { Installed: true } ? true : observed is { Installed: false } ? false : null,
            _ => observed is null ? null : observed.EnabledState == to ? true : observed.EnabledState == from ? false : null,
        };
        if (reached == true && sent.Verdict == SendVerdict.Applied)
        {
            var msg = kind switch
            {
                ChangeKind.Remove => row.State.IsSystem
                    ? $"Removed: {label}. Doctor Dudu can put it back (fresh) from the Removed filter."
                    : $"Uninstalled: {label}. Reinstall it from the Play Store if you want it back.",
                ChangeKind.PutBack => $"Put back: {label} (fresh, without its old data). Confirmed in the same session.",
                _ => action == DeviceAction.Disable
                    ? $"Switched off: {label}. Confirmed in the same session."
                    : exactRestore ? $"Switched back on: {label}, to its recorded state ({EnabledStateText.Describe(to).ToLowerInvariant()}). Confirmed in the same session."
                    : $"Switched on: {label}, to Android's default state. Its earlier state was not recorded on this firmware. Confirmed in the same session.",
            };
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Done, observed?.EnabledState, msg);
            return new(ChangeResultKind.Done, msg, final);
        }
        if (reached == true)
        {
            // The connection broke after COMMIT, but a fresh identity-bound read shows the requested state.
            var seen = $"{label} is now in the requested state (read back after the connection broke; not proof that this command did it).";
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Done, observed?.EnabledState, seen);
            return new(ChangeResultKind.Done, seen, final);
        }
        if (reached == false && sent.Verdict == SendVerdict.Applied)
        {
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, observed?.EnabledState, $"Not changed: Android reported success but the app read back unchanged ({sent.Detail}).");
            return new(ChangeResultKind.NotMade, "Android answered, but the app is unchanged. Nothing else was sent.", final);
        }
        // Uncertain: even an unchanged read-back can be overtaken by a late completion, so it stays UNKNOWN (DD-089).
        var unknown = $"UNKNOWN: Doctor Dudu could not confirm whether {label} changed ({sent.Detail}). It will not retry. It stays UNKNOWN until a later scan, at least two minutes on, on the same firmware, shows the app's state.";
        _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Unknown, observed?.EnabledState, unknown);
        return new(ChangeResultKind.Unknown, unknown, final);
    }

    /// <summary>Background restriction (held back by default): exact mode read-back, never "anything but ignore" (DD-090).</summary>
    private async Task<ChangeResult> FinishBackgroundAsync(DeviceView view, DeviceView fresh, DeviceInspector inspector, ChangeApproval approval,
        string packageId, string label, EnabledState from, EnabledState to, SendResult sent, CancellationToken ct)
    {
        var after = BackgroundModeText.Parse(await inspector.ReadBackgroundModeAsync(packageId, UserId, ct).ConfigureAwait(false));
        var target = (BackgroundMode)(int)to;
        // "No operations." reads as default; asking for allow and seeing default is not the asked-for state.
        bool? reached = after is null ? null : after == target;
        var blockedNow = after is null ? (bool?)null : after == BackgroundMode.Ignore;
        var set = view.Snapshot.BackgroundBlocked?.Value is { } old ? new HashSet<string>(old, StringComparer.Ordinal) : null;
        if (set is not null && blockedNow is { } b) { if (b) set.Add(packageId); else set.Remove(packageId); }
        var final = Build(fresh.Device, fresh.Snapshot with
        {
            BackgroundBlocked = set is null ? fresh.Snapshot.BackgroundBlocked : Observation<IReadOnlySet<string>>.Of("background-blocked", set, "cmd appops", _clock.GetUtcNow()),
        });
        if (reached == true && sent.Verdict == SendVerdict.Applied)
        {
            var msg = target == BackgroundMode.Ignore
                ? $"Background activity restricted: {label}. How strictly Android applies this depends on the box. Confirmed by reading it back."
                : $"Background activity allowed again: {label} ({BackgroundModeText.Word(target)}). Confirmed by reading it back.";
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Done, (EnabledState)(int)after!.Value, msg);
            return new(ChangeResultKind.Done, msg, final);
        }
        var unknown = $"UNKNOWN: Doctor Dudu could not confirm whether {label}'s background setting changed ({sent.Detail}). It will not retry.";
        _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Unknown, after is null ? null : (EnabledState)(int)after.Value, unknown);
        return new(ChangeResultKind.Unknown, unknown, final);
    }

    /// <summary>Opens one app's info screen on the TV, where the remote can clear its cache. Changes nothing by itself.</summary>
    public Task<string> OpenAppInfoAsync(DeviceView view, string packageId, CancellationToken ct) => Locked(view, () => OpenAppInfoCoreAsync(view, packageId, ct), ct);

    private async Task<string> OpenAppInfoCoreAsync(DeviceView view, string packageId, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated) return "Demo: on a real box this opens the app's page on the TV, where you can clear its cache.";
        if (_changes is null || TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        if (!PackageId.IsValid(packageId)) return "Invalid app id.";
        var r = await _changes.OpenScreenAsync(source, DeviceScreen.AppInfo, view.Device.Firmware.BuildFingerprint, ct, packageId).ConfigureAwait(false);
        return r.Verdict switch
        {
            SendVerdict.Applied => "The box accepted the request to open the app's page (look at the TV). Choose Clear cache with the remote (not Clear data, which signs you out).",
            SendVerdict.RefusedByBox => "Nothing was opened: the box did not match the one Doctor Dudu scanned. Rescan and try again.",
            _ => $"The TV did not open the app's page ({r.Detail}). On the box: Settings > Apps > the app > Clear cache.",
        };
    }

    /// <summary>
    /// Frees every app's cache (temporary files apps rebuild; never app data or sign-ins). Measures free space
    /// before and after, and logs the result on the medical record.
    /// </summary>
    public Task<string> FreeAppCachesAsync(DeviceView view, CancellationToken ct) => Locked(view, () => FreeAppCachesCoreAsync(view, ct), ct);

    private async Task<string> FreeAppCachesCoreAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated || _changes is null) return "Demo boxes cannot be changed.";
        if (TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        if (!Permissions.Allows(view.Device.DeviceId)) return "This box is read-only. Allow changes on it from the Devices page first.";
        // Box-wide maintenance is held back until it is qualified on a test box (DD-070). Per-app Clear cache on the TV stays available.
        if (!Permissions.For(view.Device.DeviceId, view.Device.Firmware.BuildFingerprint, "-").Features.HasFlag(QualifiedFeatures.FreeCaches))
            return "Not qualified on this box and firmware: freeing every app's cache at once stays off. Use Open on TV for one app and choose Clear cache there.";
        var inspector = new DeviceInspector(source.Reader, _clock);
        var fingerprint = await inspector.ReadFingerprintAsync(ct).ConfigureAwait(false);
        if (fingerprint != view.Device.Firmware.BuildFingerprint) return "The box's firmware is not the one Doctor Dudu last read. Rescan first.";
        var before = await inspector.ReadFreeKbAsync(ct).ConfigureAwait(false);
        // Intent first, so a crash after sending still leaves a record (DD-070).
        _store.RecordMaintenance(view.Device.DeviceId, "Requested: ask Android to trim app caches (platform dependent).");
        var r = await _changes.FreeAppCachesAsync(source, fingerprint!, ct).ConfigureAwait(false);
        if (r.Verdict is SendVerdict.RefusedByBox or SendVerdict.NotSent)
            return r.Verdict == SendVerdict.RefusedByBox ? "Nothing was done: the box did not match the one Doctor Dudu scanned. Rescan and try again." : $"Nothing was done: {r.Detail}.";
        var after = await inspector.ReadFreeKbAsync(ct).ConfigureAwait(false);
        var freed = before is { } b0 && after is { } a0 ? a0 - b0 : (long?)null;
        var msg = r.Verdict == SendVerdict.Applied
            ? $"Android accepted the request to trim app caches. Free space {(freed is { } f ? (f > 0 ? $"went up by {FormatKb(f)}" : "did not change measurably") : "could not be measured")} (this is not proof every cache was deleted). Apps rebuild their caches as you use them."
            : $"UNKNOWN: Doctor Dudu could not confirm the caches were cleared ({r.Detail}).";
        _store.RecordMaintenance(view.Device.DeviceId, msg);
        return msg;
    }

    private static string FormatKb(long kb) => kb >= 1024 * 1024 ? $"{kb / 1024.0 / 1024:0.0} GB" : kb >= 1024 ? $"{kb / 1024} MB" : $"{kb} KB";

    private DeviceView RemoveRow(DeviceView view, string packageId) =>
        Build(view.Device, view.Snapshot with { Packages = view.Snapshot.Packages.Where(r => r.PackageId != packageId).ToList() });

    private DeviceView UpdateRow(DeviceView view, PackageRow row)
    {
        var rows = view.Snapshot.Packages.Select(r => r.PackageId == row.PackageId ? row : r).ToList();
        if (!rows.Any(r => r.PackageId == row.PackageId)) rows.Add(row);
        return Build(view.Device, view.Snapshot with { Packages = rows });
    }
}
