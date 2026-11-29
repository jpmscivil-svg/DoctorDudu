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
}

/// <summary>What the guarded command reported. Interpreted by the sender, which knows the wire format.</summary>
public enum SendVerdict
{
    /// <summary>The box ran the change and reported the new state.</summary>
    Applied,
    /// <summary>The box's own check (same box, same firmware) refused before changing anything.</summary>
    RefusedByBox,
    /// <summary>Certainly nothing was sent (e.g. could not connect, or Doctor Dudu refused the request).</summary>
    NotSent,
    /// <summary>Sent, but the result is not known (connection lost, timeout, unexpected reply).</summary>
    Uncertain,
}

public sealed record SendResult(SendVerdict Verdict, string Detail);

/// <summary>Sends exactly one guarded change to one live box. Implemented only by the write module; never retries.</summary>
public interface IChangeSender
{
    Task<SendResult> SendAsync(IDeviceSource source, string packageId, ChangeVerb verb, string expectedBuildFingerprint, CancellationToken ct);

    /// <summary>Opens one fixed settings screen on the TV (it changes nothing). Implemented by the write module.</summary>
    Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, CancellationToken ct) =>
        Task.FromResult(new SendResult(SendVerdict.NotSent, "not supported"));
}

/// <summary>Settings screens Doctor Dudu can open on the TV for the owner to use with the remote.</summary>
public enum DeviceScreen { SystemUpdate, About }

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
    public async Task<ChangeResult> ApplyChangeAsync(DeviceView view, string packageId, DeviceAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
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
        var fingerprint = await inspector.ReadFingerprintAsync(ct).ConfigureAwait(false);
        if (fingerprint != view.Device.Firmware.BuildFingerprint)
            return new(ChangeResultKind.Blocked, "The box's firmware is not the one Doctor Dudu last read. Rescan before changing anything.", fresh);

        // Policy, using the fresh state.
        var entry = _catalogue.Find(packageId);
        var gate = ActionGate.For(action, entry, row.State, TargetFor(view.Device));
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
                : _store.StateBeforeSwitchOff(view.Device.DeviceId, UserId, packageId) ?? EnabledState.Default;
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
        _store.RecordChangeIntent(nonce, view.Device.DeviceId, UserId, packageId, from, to, requested, kind);

        var sent = await _changes.SendAsync(source, packageId, verb, fingerprint!, ct).ConfigureAwait(false);
        switch (sent.Verdict)
        {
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

    private DeviceView RemoveRow(DeviceView view, string packageId) =>
        Build(view.Device, view.Snapshot with { Packages = view.Snapshot.Packages.Where(r => r.PackageId != packageId).ToList() });

    private DeviceView UpdateRow(DeviceView view, PackageRow row)
    {
        var rows = view.Snapshot.Packages.Select(r => r.PackageId == row.PackageId ? row : r).ToList();
        if (!rows.Any(r => r.PackageId == row.PackageId)) rows.Add(row);
        return Build(view.Device, view.Snapshot with { Packages = rows });
    }
}
