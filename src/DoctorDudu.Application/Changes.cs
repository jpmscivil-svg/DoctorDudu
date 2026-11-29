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
    /// <summary>The box's own check found the app no longer in the approved state, and changed nothing.</summary>
    StateChanged,
    /// <summary>Certainly nothing was sent (e.g. could not connect, or Doctor Dudu refused the request).</summary>
    NotSent,
    /// <summary>Sent, but the result is not known (connection lost, timeout, unexpected reply).</summary>
    Uncertain,
}

public sealed record SendResult(SendVerdict Verdict, string Detail);

/// <summary>The state the owner approved, checked on the box in the same command as the change (compare-and-set, DD-064).</summary>
public enum ExpectedPackageState
{
    /// <summary>Installed for the user and enabled (Android's default or explicitly enabled).</summary>
    Enabled,
    /// <summary>Installed for the user and disabled (any disabled state).</summary>
    Disabled,
    /// <summary>Installed for the user, enabled or not (background changes).</summary>
    Installed,
    /// <summary>Still on the system image but removed for the user.</summary>
    RemovedForUser,
}

/// <summary>Sends exactly one guarded change to one live box. Implemented only by the write module; never retries.</summary>
public interface IChangeSender
{
    Task<SendResult> SendAsync(IDeviceSource source, string packageId, ChangeVerb verb, ExpectedPackageState expected, string expectedBuildFingerprint, CancellationToken ct);

    /// <summary>Opens one fixed settings screen on the TV (it changes nothing). Implemented by the write module.</summary>
    Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, CancellationToken ct, string? packageId = null) =>
        Task.FromResult(new SendResult(SendVerdict.NotSent, "not supported"));

    /// <summary>Asks Android to delete every app's cache (temporary files apps rebuild). Implemented by the write module.</summary>
    Task<SendResult> FreeAppCachesAsync(IDeviceSource source, CancellationToken ct) =>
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
    public async Task<string> OpenUpdateScreenAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated) return "Demo: on a real box this opens System update on the TV.";
        if (_changes is null) return "Opening screens on the box is not available in this build.";
        if (TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        var r = await _changes.OpenScreenAsync(source, DeviceScreen.SystemUpdate, ct).ConfigureAwait(false);
        if (r.Verdict == SendVerdict.Applied) return "System update is open on the TV. Use the remote to check; Xiaomi decides what is offered.";
        if (r.Verdict == SendVerdict.RefusedByBox) return "Nothing was opened: the box did not match the one Doctor Dudu scanned. Rescan and try again.";
        // Only when the box positively said it has no such screen; after an uncertain result nothing else is sent (DD-071).
        if (r.Verdict != SendVerdict.NotSent || r.Detail != ScreenUnsupported)
            return "Doctor Dudu could not confirm the update screen opened (" + r.Detail + "). Look at the TV; nothing else was sent. On the box: Settings > Device Preferences > About > System update.";
        var about = await _changes.OpenScreenAsync(source, DeviceScreen.About, ct).ConfigureAwait(false);
        return about.Verdict == SendVerdict.Applied
            ? "About is open on the TV. Choose System update there with the remote."
            : "The TV did not open the update screen (" + r.Detail + "). On the box: Settings > Device Preferences > About > System update.";
    }

    /// <summary>
    /// The guarded change workflow (ADR-T2c, host side): policy check, fresh reads of the app's state and the
    /// firmware, a durable intent, one guarded command (the box re-checks its identity and firmware), then a
    /// read-back. Anything uncertain is recorded as UNKNOWN and never retried.
    /// </summary>
    public async Task<ChangeResult> ApplyChangeAsync(DeviceView view, string packageId, DeviceAction action, CancellationToken ct, DateTimeOffset? approvedAt = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        // An approval is for what the owner saw, a moment ago (DD-064).
        if (approvedAt is { } at && _clock.GetUtcNow() - at > ApprovalLifetime)
            return new(ChangeResultKind.Blocked, "That confirmation is more than two minutes old, so nothing was changed. Try again.", view);
        // One change at a time per box: no two commands can race on the same box (DD-064).
        var gate = _deviceLocks.GetOrAdd(view.Device.DeviceId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new(ChangeResultKind.Blocked, "Another change on this box is still running. Nothing else was sent.", view);
        try
        {
            return await ApplyChangeCoreAsync(view, packageId, action, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>How long the owner's confirmation stays valid.</summary>
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(2);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _deviceLocks = new();

    /// <summary>The on-box precondition for the state just read (compare-and-set).</summary>
    private static ExpectedPackageState ExpectedFor(PackageObservation state) =>
        !state.Installed ? ExpectedPackageState.RemovedForUser
        : state.EnabledState is EnabledState.Default or EnabledState.Enabled ? ExpectedPackageState.Enabled
        : ExpectedPackageState.Disabled;

    /// <summary>True when the fresh state is not the one the owner was shown (installed, or enabled-or-not).</summary>
    private static bool DiffersFromWhatOwnerSaw(DeviceView view, string packageId, PackageObservation fresh)
    {
        var seen = view.Snapshot.Packages.FirstOrDefault(r => r.PackageId == packageId)?.State;
        return seen is not null && (seen.Installed != fresh.Installed || ExpectedFor(seen) != ExpectedFor(fresh));
    }

    private async Task<ChangeResult> ApplyChangeCoreAsync(DeviceView view, string packageId, DeviceAction action, CancellationToken ct)
    {
        var source = _sources.FirstOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return new(ChangeResultKind.Blocked, "That box is no longer connected. Use Find boxes.", view);
        if (_changes is null || source.IsSimulated) return new(ChangeResultKind.Blocked, "Demo boxes cannot be changed.", view);
        if (!PackageId.IsValid(packageId)) return new(ChangeResultKind.Blocked, "Invalid app id.", view);

        // Fresh reads: the app's state now, and the firmware now.
        var inspector = new DeviceInspector(source.Reader, _clock);
        var row = await inspector.ReadPackageAsync(packageId, UserId, ct).ConfigureAwait(false);
        var fresh = UpdateRow(view, row);
        if (row.Status != ObservationStatus.Observed || row.State is null)
            return new(ChangeResultKind.Blocked, "The app's current state could not be read cleanly, so nothing was changed.", fresh);
        if (DiffersFromWhatOwnerSaw(view, packageId, row.State))
            return new(ChangeResultKind.Blocked, "The app changed on the box since you looked, so nothing was sent. Check it again and decide.", fresh);
        var fingerprint = await inspector.ReadFingerprintAsync(ct).ConfigureAwait(false);
        if (fingerprint != view.Device.Firmware.BuildFingerprint)
            return new(ChangeResultKind.Blocked, "The box's firmware is not the one Doctor Dudu last read. Rescan before changing anything.", fresh);

        if (action is DeviceAction.KeepOutOfBackground or DeviceAction.AllowBackground)
            return await ApplyBackgroundAsync(view, fresh, source, inspector, row, packageId, action, fingerprint!, ct).ConfigureAwait(false);

        // Policy, using the fresh state.
        var entry = _catalogue.Find(packageId);
        var gate = ActionGate.For(action, entry, row.State, TargetFor(view.Device), null, ContextFor(view, packageId, row.State, fingerprint));
        if (!gate.Available) return new(ChangeResultKind.Blocked, gate.Reason, fresh);

        var from = row.State.EnabledState;
        var label = entry?.Label ?? packageId;
        ChangeVerb verb;
        ChangeKind kind;
        EnabledState to;
        string requested;
        if (action == DeviceAction.Remove)
        {
            (verb, kind, to) = (ChangeVerb.Remove, ChangeKind.Remove, from);
            requested = $"Requested: remove {label} ({packageId}){(row.State.IsSystem ? "" : ", an app you installed")}";
        }
        else if (action == DeviceAction.Restore && !row.State.Installed)
        {
            (verb, kind, to) = (ChangeVerb.PutBack, ChangeKind.PutBack, from);
            requested = $"Requested: put back {label} ({packageId})";
        }
        else
        {
            to = action == DeviceAction.Disable
                ? EnabledState.DisabledUser
                : _store.StateBeforeSwitchOff(view.Device.DeviceId, UserId, packageId, fingerprint) ?? EnabledState.Default;
            if (TransitionPolicy.Evaluate(from, to) != TransitionVerdict.Allowed)
                return new(ChangeResultKind.Blocked, "This change is not one Doctor Dudu allows.", fresh);
            verb = to switch
            {
                EnabledState.DisabledUser => ChangeVerb.SwitchOff,
                EnabledState.Enabled => ChangeVerb.SwitchOnEnabled,
                _ => ChangeVerb.SwitchOnDefault,
            };
            kind = ChangeKind.State;
            requested = $"Requested: {(action == DeviceAction.Disable ? "switch off" : "switch back on")} {label} ({packageId})";
        }

        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        _store.RecordChangeIntent(nonce, view.Device.DeviceId, UserId, packageId, from, to, requested, kind, fingerprint);

        var sent = await _changes.SendAsync(source, packageId, verb, ExpectedFor(row.State), fingerprint!, ct).ConfigureAwait(false);
        switch (sent.Verdict)
        {
            case SendVerdict.StateChanged:
                _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, from, "Not changed: the box's own check found the app had changed since it was read.");
                return new(ChangeResultKind.NotMade, "Nothing changed: the app changed on the box just before the change. Rescan and decide again.", fresh);
            case SendVerdict.RefusedByBox:
                _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, from, $"Not changed: the box's own check refused ({sent.Detail}).");
                return new(ChangeResultKind.NotMade, "Nothing changed: the box did not match the one Doctor Dudu read. Rescan and try again.", fresh);
            case SendVerdict.NotSent:
                _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, from, $"Not sent: {sent.Detail}");
                return new(ChangeResultKind.NotMade, $"Nothing changed: {sent.Detail}", fresh);
        }

        // Applied or uncertain: read back. A read is never a retry of the change.
        var after = await inspector.ReadPackageAsync(packageId, UserId, ct).ConfigureAwait(false);
        var goneEntirely = after.Status == ObservationStatus.Absent; // an app you installed, uninstalled
        var final = goneEntirely ? RemoveRow(view, packageId) : UpdateRow(view, after);
        var observed = after.Status == ObservationStatus.Observed ? after.State : null;
        bool? reached = kind switch
        {
            ChangeKind.Remove => goneEntirely || observed is { Installed: false } ? true : observed is { Installed: true } ? false : null,
            ChangeKind.PutBack => observed is { Installed: true } ? true : observed is { Installed: false } ? false : null,
            _ => observed is null ? null : observed.EnabledState == to ? true : observed.EnabledState == from ? false : null,
        };
        if (reached == true)
        {
            var msg = kind switch
            {
                ChangeKind.Remove => row.State.IsSystem
                    ? $"Removed: {label}. Doctor Dudu can put it back (fresh) from the Removed filter."
                    : $"Uninstalled: {label}. Reinstall it from the Play Store if you want it back.",
                ChangeKind.PutBack => $"Put back: {label}. Confirmed by reading it back.",
                _ => action == DeviceAction.Disable
                    ? $"Switched off: {label}. Confirmed by reading it back."
                    : $"Switched back on: {label} ({EnabledStateText.Describe(to).ToLowerInvariant()}). Confirmed by reading it back.",
            };
            _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.Done, observed?.EnabledState, msg);
            return new(ChangeResultKind.Done, msg, final);
        }
        if (reached == false && sent.Verdict == SendVerdict.Uncertain)
        {
            _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, observed?.EnabledState, $"Not changed ({sent.Detail}). Confirmed by reading it back.");
            return new(ChangeResultKind.NotMade, $"Nothing changed ({sent.Detail}).", final);
        }
        var unknown = $"UNKNOWN: Doctor Dudu could not confirm whether {label} changed ({sent.Detail}). It will not retry. Rescan to see its state.";
        _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.Unknown, observed?.EnabledState, unknown);
        return new(ChangeResultKind.Unknown, unknown, final);
    }

    /// <summary>
    /// Keep out of / allow in the background, with the same safeguards as other changes: fresh read of the mode,
    /// policy, durable intent (modes stored as integers), one guarded command, read-back, UNKNOWN if unconfirmed.
    /// </summary>
    private async Task<ChangeResult> ApplyBackgroundAsync(DeviceView view, DeviceView fresh, IDeviceSource source, DeviceInspector inspector,
        PackageRow row, string packageId, DeviceAction action, string fingerprint, CancellationToken ct)
    {
        var mode = BackgroundModeText.Parse(await inspector.ReadBackgroundModeAsync(packageId, UserId, ct).ConfigureAwait(false));
        if (mode is null) return new(ChangeResultKind.Blocked, "Its background setting could not be read cleanly, so nothing was changed.", fresh);
        var entry = _catalogue.Find(packageId);
        var gate = ActionGate.For(action, entry, row.State, TargetFor(view.Device), mode == BackgroundMode.Ignore, ContextFor(view, packageId, row.State, fingerprint));
        if (!gate.Available) return new(ChangeResultKind.Blocked, gate.Reason, fresh);

        var label = entry?.Label ?? view.Apps.FirstOrDefault(a => a.PackageId == packageId)?.DisplayName ?? packageId;
        var block = action == DeviceAction.KeepOutOfBackground;
        var to = block ? BackgroundMode.Ignore : _store.ModeBeforeBlock(view.Device.DeviceId, UserId, packageId) ?? BackgroundMode.Default;
        var verb = to switch { BackgroundMode.Ignore => ChangeVerb.BlockBackground, BackgroundMode.Allow => ChangeVerb.BackgroundAllow, _ => ChangeVerb.BackgroundDefault };
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        _store.RecordChangeIntent(nonce, view.Device.DeviceId, UserId, packageId, (EnabledState)(int)mode.Value, (EnabledState)(int)to,
            $"Requested: {(block ? "keep out of the background" : "allow in the background")}: {label} ({packageId})", ChangeKind.Background, fingerprint);

        var sent = await _changes!.SendAsync(source, packageId, verb, ExpectedPackageState.Installed, fingerprint, ct).ConfigureAwait(false);
        if (sent.Verdict is SendVerdict.RefusedByBox or SendVerdict.NotSent or SendVerdict.StateChanged)
        {
            _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, (EnabledState)(int)mode.Value, $"Not changed: {sent.Detail}.");
            return new(ChangeResultKind.NotMade, sent.Verdict switch
            {
                SendVerdict.RefusedByBox => "Nothing changed: the box did not match the one Doctor Dudu read. Rescan and try again.",
                SendVerdict.StateChanged => "Nothing changed: the app is no longer installed on the box.",
                _ => $"Nothing changed: {sent.Detail}",
            }, fresh);
        }

        var after = BackgroundModeText.Parse(await inspector.ReadBackgroundModeAsync(packageId, UserId, ct).ConfigureAwait(false));
        // Android reports "No operations." (default) and "allow" alike as not blocked; only the blocked state is exact.
        bool? reached = after is null ? null : block ? after == BackgroundMode.Ignore : after != BackgroundMode.Ignore;
        var blockedNow = after is null ? (bool?)null : after == BackgroundMode.Ignore;
        var set = view.Snapshot.BackgroundBlocked?.Value is { } old ? new HashSet<string>(old, StringComparer.Ordinal) : null;
        if (set is not null && blockedNow is { } b) { if (b) set.Add(packageId); else set.Remove(packageId); }
        var final = Build(fresh.Device, fresh.Snapshot with
        {
            BackgroundBlocked = set is null ? fresh.Snapshot.BackgroundBlocked : Observation<IReadOnlySet<string>>.Of("background-blocked", set, "cmd appops", _clock.GetUtcNow()),
        });
        if (reached == true)
        {
            var msg = block
                ? $"Kept out of the background: {label}. Android will not start it in the background from now on. Confirmed by reading it back."
                : $"Allowed in the background again: {label}. Confirmed by reading it back.";
            _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.Done, (EnabledState)(int)after!.Value, msg);
            return new(ChangeResultKind.Done, msg, final);
        }
        if (reached == false && sent.Verdict == SendVerdict.Uncertain)
        {
            _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.NotMade, (EnabledState)(int)after!.Value, $"Not changed ({sent.Detail}). Confirmed by reading it back.");
            return new(ChangeResultKind.NotMade, $"Nothing changed ({sent.Detail}).", final);
        }
        var unknown = $"UNKNOWN: Doctor Dudu could not confirm whether {label} changed ({sent.Detail}). It will not retry. Rescan to see its state.";
        _store.RecordChangeOutcome(nonce, ChangeOutcomeKind.Unknown, after is null ? null : (EnabledState)(int)after.Value, unknown);
        return new(ChangeResultKind.Unknown, unknown, final);
    }

    /// <summary>Opens one app's info screen on the TV, where the remote can clear its cache. Changes nothing by itself.</summary>
    public async Task<string> OpenAppInfoAsync(DeviceView view, string packageId, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated) return "Demo: on a real box this opens the app's page on the TV, where you can clear its cache.";
        if (_changes is null || TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        if (!PackageId.IsValid(packageId)) return "Invalid app id.";
        var r = await _changes.OpenScreenAsync(source, DeviceScreen.AppInfo, ct, packageId).ConfigureAwait(false);
        return r.Verdict switch
        {
            SendVerdict.Applied => "The app's page is open on the TV. Choose Clear cache with the remote (not Clear data, which signs you out).",
            SendVerdict.RefusedByBox => "Nothing was opened: the box did not match the one Doctor Dudu scanned. Rescan and try again.",
            _ => $"The TV did not open the app's page ({r.Detail}). On the box: Settings > Apps > the app > Clear cache.",
        };
    }

    /// <summary>
    /// Frees every app's cache (temporary files apps rebuild; never app data or sign-ins). Measures free space
    /// before and after, and logs the result on the medical record.
    /// </summary>
    public async Task<string> FreeAppCachesAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null) return "This box is not connected.";
        if (source.IsSimulated || _changes is null) return "Demo boxes cannot be changed.";
        if (TargetFor(view.Device) != ChangeTarget.Live) return "Doctor Dudu cannot confirm which box this is, so it will not send anything to it.";
        if (!Permissions.Allows(view.Device.DeviceId)) return "This box is read-only. Allow changes on it from the Devices page first.";
        // Box-wide maintenance is held back until it is qualified on a test box (DD-070). Per-app Clear cache on the TV stays available.
        if (!Permissions.Qualified.HasFlag(QualifiedFeatures.FreeCaches))
            return "Held back in this version: freeing every app's cache at once is not yet qualified on a test box. Use Open on TV for one app and choose Clear cache there.";
        var inspector = new DeviceInspector(source.Reader, _clock);
        var fingerprint = await inspector.ReadFingerprintAsync(ct).ConfigureAwait(false);
        if (fingerprint != view.Device.Firmware.BuildFingerprint) return "The box's firmware is not the one Doctor Dudu last read. Rescan first.";
        var before = await inspector.ReadFreeKbAsync(ct).ConfigureAwait(false);
        // Intent first, so a crash after sending still leaves a record (DD-070).
        _store.RecordMaintenance(view.Device.DeviceId, "Requested: ask Android to trim app caches (platform dependent).");
        var r = await _changes.FreeAppCachesAsync(source, ct).ConfigureAwait(false);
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
