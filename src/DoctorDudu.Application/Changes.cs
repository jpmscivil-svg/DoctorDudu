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
    /// <summary>The box ran the command, Android refused it, and the same session read the app back exactly as approved.</summary>
    Declined,
}

/// <summary>What the box read back in the same session after a change: the app's block (null if it has none) and whether it is still listed.</summary>
public sealed record AfterState(PackageObservation? Package, bool? Listed);

public sealed record SendResult(SendVerdict Verdict, string Detail)
{
    public AfterState? After { get; init; }
}

/// <summary>
/// One exact change plan the owner is asked about (DD-082, DD-105). Issued as an offer; it becomes executable only
/// when <see cref="Workspace.Confirm"/> records the owner's Yes. It binds the box and its identity, the boot of this
/// session, the user, the app at its exact state and version, the action with its exact verb and target (including
/// whether switching back on restores a recorded state), the policy revision and a two-minute expiry.
/// </summary>
public sealed record ChangeApproval(string Nonce, Guid DeviceId, string IdentityFingerprintHex, int UserId, string PackageId, DeviceAction Action,
    PackageObservation Seen, string Build, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
{
    public string BootId { get; init; } = "";
    public long PolicyRevision { get; init; }
    public ChangeVerb Verb { get; init; }
    public EnabledState Target { get; init; }
    /// <summary>Switching back on restores the state Doctor Dudu verified before switching it off on this firmware.</summary>
    public bool ExactRestore { get; init; }
}

/// <summary>
/// One guarded change for the sender: the exact approved state, the approval nonce for COMMIT, and the last-moment
/// check (null while the confirmation is still valid, otherwise why not).
/// </summary>
public sealed record ChangeOrder(string PackageId, ChangeVerb Verb, PackageObservation Expected, string Build, string Nonce, Func<string?> StillApproved);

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
        return about.Verdict switch
        {
            SendVerdict.Applied => "The box has no direct System update link, so Doctor Dudu asked it to open About instead (look at the TV). Choose System update there with the remote.",
            SendVerdict.NotSent => "The box has no System update or About link. On the box: Settings > Device Preferences > About > System update.",
            // Uncertain: the request may have reached the box; nothing else is sent (DD-071/110).
            _ => "Doctor Dudu could not confirm whether About opened (" + about.Detail + "). Look at the TV; nothing else was sent. On the box: Settings > Device Preferences > About > System update.",
        };
    }

    /// <summary>How long the owner's confirmation stays valid, from the moment the question is shown.</summary>
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(2);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _deviceLocks = new();

    private sealed class Pending(ChangeApproval approval, IDeviceSource source)
    {
        public ChangeApproval Approval { get; } = approval;
        public IDeviceSource Source { get; } = source;
        public volatile bool Confirmed;
        public volatile bool Revoked;
        private int _used;
        /// <summary>True for the one caller that takes this plan; false for every later attempt.</summary>
        public bool TryUse() => Interlocked.Exchange(ref _used, 1) == 0;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Pending> _offers = new(StringComparer.Ordinal);

    /// <summary>The exact verb and target for an enabled-state action now, or why it cannot be planned.</summary>
    private (ChangeVerb Verb, EnabledState Target, bool Exact, string? Refusal) PlanFor(Guid deviceId, DeviceAction action, PackageObservation state, string build)
    {
        if (action is not (DeviceAction.Disable or DeviceAction.Restore) || !state.Installed)
            return (default, default, false, "This kind of change is not available until it has its own lab qualification.");
        var recorded = action == DeviceAction.Restore ? _store.StateBeforeSwitchOff(deviceId, UserId, state.PackageId, build, state.Install?.Fingerprint()) : null;
        var to = action == DeviceAction.Disable ? EnabledState.DisabledUser : recorded ?? EnabledState.Default;
        if (TransitionPolicy.Evaluate(state.EnabledState, to) != TransitionVerdict.Allowed)
            return (default, default, false, "This change is not one Doctor Dudu allows.");
        var verb = to switch { EnabledState.DisabledUser => ChangeVerb.SwitchOff, EnabledState.Enabled => ChangeVerb.SwitchOnEnabled, _ => ChangeVerb.SwitchOnDefault };
        return (verb, to, recorded is not null, null);
    }

    /// <summary>The enabled state a switch-off or switch-back-on would lead to for this app as the view shows it (read-only; for showing a plan).</summary>
    public EnabledState? PlannedTarget(DeviceView view, string packageId, DeviceAction action)
    {
        ArgumentNullException.ThrowIfNull(view);
        var state = view.Apps.FirstOrDefault(a => a.PackageId == packageId)?.State;
        if (state is null) return null;
        var plan = PlanFor(view.Device.DeviceId, action, state, view.Device.Firmware.BuildFingerprint);
        return plan.Refusal is null ? plan.Target : null;
    }

    /// <summary>When the change rests on a one-test authorisation: null if the plan is exactly the authorised step.</summary>
    private string? OneTestMismatch(Guid deviceId, string? build, PackageObservation state, DeviceAction action, EnabledState target)
    {
        if (Permissions.For(deviceId, build, state.PackageId, state.VersionCode).HasFlag(QualifiedFeatures.SwitchOffOn)) return null;
        var auth = Permissions.OneTestFor(deviceId, build, state, _clock.GetUtcNow());
        if (auth is null) return "Not qualified on this box and firmware yet, so it stays off.";
        if (auth.Action != action || auth.Target != target)
            return $"The authorised test step is {auth.Action} to {auth.Target}; this would be {action} to {target}. Nothing is planned.";
        return null;
    }

    /// <summary>
    /// Issues the plan the owner is asked about (DD-105): an offer, not yet executable. Returns null with a reason if the
    /// change is not offered. Call <see cref="Confirm"/> when the owner says Yes, <see cref="Revoke"/> otherwise.
    /// </summary>
    public (ChangeApproval? Approval, string Reason) RequestApproval(DeviceView view, string packageId, DeviceAction action)
    {
        ArgumentNullException.ThrowIfNull(view);
        var app = view.Apps.FirstOrDefault(a => a.PackageId == packageId);
        if (app is null || app.Status != ObservationStatus.Observed || app.State is null)
            return (null, "The app's state on screen was not read cleanly. Rescan first.");
        if (app.State.VersionCode is null) return (null, "The app's version was not read, so nothing is changed. Rescan first.");
        if (app.State.Install is null) return (null, "The app's install details were not read, so nothing is changed. Rescan first.");
        var offered = app.Actions.FirstOrDefault(a => a.Action == action);
        if (offered is not { Available: true }) return (null, offered?.Reason ?? "That change is not offered.");
        var source = _sources.FirstOrDefault(s => s.DeviceId == view.Device.DeviceId);
        if (source is null || source.IdentityFingerprint.IsEmpty) return (null, "That box is no longer connected with a confirmed identity. Use Find boxes.");
        if (!source.SessionValid) return (null, "The connection to that box was interrupted (a restart or a different box answered). Use Find boxes.");
        if (string.IsNullOrEmpty(source.BootId)) return (null, "This box does not show its boot id, so a restart could not be noticed. It stays read-only.");
        var plan = PlanFor(view.Device.DeviceId, action, app.State, view.Device.Firmware.BuildFingerprint);
        if (plan.Refusal is not null) return (null, plan.Refusal);
        if (OneTestMismatch(view.Device.DeviceId, view.Device.Firmware.BuildFingerprint, app.State, action, plan.Target) is { } wrong) return (null, wrong);
        var now = _clock.GetUtcNow();
        foreach (var old in _offers.Values.Where(o => o.Approval.ExpiresAt < now && !o.Confirmed).ToList()) _offers.TryRemove(old.Approval.Nonce, out _);
        var approval = new ChangeApproval(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), view.Device.DeviceId,
            Convert.ToHexStringLower(source.IdentityFingerprint.Span), UserId, packageId, action, app.State, view.Device.Firmware.BuildFingerprint, now, now + ApprovalLifetime)
        {
            BootId = source.BootId,
            PolicyRevision = PolicyRevision,
            Verb = plan.Verb,
            Target = plan.Target,
            ExactRestore = plan.Exact,
        };
        _offers[approval.Nonce] = new Pending(approval, source);
        return (approval, "");
    }

    /// <summary>
    /// The owner said Yes to exactly this plan (the confirmation boundary). Only a confirmed plan can be applied.
    /// False if it was revoked, expired, or anything it depends on changed since it was issued.
    /// </summary>
    public bool Confirm(ChangeApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (!_offers.TryGetValue(approval.Nonce, out var p) || p.Approval != approval || p.Revoked) return false;
        if (Invalid(p) is not null) { Revoke(approval); return false; }
        p.Confirmed = true;
        return true;
    }

    /// <summary>The owner said No, closed the question, or the plan must not be used any more: it can never be used, even mid-change.</summary>
    public void Revoke(ChangeApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        // The entry stays reachable while a change is in flight, so withdrawing reaches it before COMMIT (DD-105).
        if (_offers.TryGetValue(approval.Nonce, out var p) && p.Approval == approval) p.Revoked = true;
    }

    /// <summary>Null while a plan is still valid; otherwise why not. Checked at confirmation, before sending, and again just before COMMIT.</summary>
    private string? Invalid(Pending p)
    {
        var a = p.Approval;
        if (p.Revoked) return "the confirmation was withdrawn";
        var now = _clock.GetUtcNow();
        if (a.IssuedAt > now || now > a.ExpiresAt) return "the confirmation is more than two minutes old";
        if (!_sources.Contains(p.Source)) return "the box's connection was replaced since you confirmed";
        if (!p.Source.SessionValid) return "the box restarted or a different box answered since you confirmed";
        if (p.Source.BootId != a.BootId) return "the box restarted since you confirmed";
        if (PolicyRevision != a.PolicyRevision) return "something changed since you confirmed (a scan, a decision, or which changes are allowed)";
        return null;
    }

    /// <summary>
    /// The guarded change workflow (ADR-T2c): consume the owner's confirmed plan, fresh identity-bound reads, policy
    /// with fresh context, the same plan recomputed, a durable intent, then ONE guarded command. On the box the command
    /// re-checks identity, firmware and boot, prints the app's exact state and waits; Doctor Dudu compares that with the
    /// approved state and the plan's validity and only then sends COMMIT; the box re-checks once more before changing
    /// anything and reads the app back in the same stream. Anything uncertain is UNKNOWN and never retried.
    /// </summary>
    public async Task<ChangeResult> ApplyChangeAsync(DeviceView view, ChangeApproval approval, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(approval);
        if (!_offers.TryGetValue(approval.Nonce, out var pending) || pending.Approval != approval)
            return new(ChangeResultKind.Blocked, "That confirmation was already used or is not valid. Nothing was changed.", view);
        if (!pending.Confirmed)
            return new(ChangeResultKind.Blocked, "You have not confirmed this change. Nothing was changed.", view);
        // One use only, decided before anything else happens.
        if (!pending.TryUse())
            return new(ChangeResultKind.Blocked, "That confirmation was already used. Nothing was changed.", view);
        string? refusal = approval.DeviceId != view.Device.DeviceId || approval.UserId != UserId ? "That confirmation was for a different box. Nothing was changed."
            : Invalid(pending) is { } why ? $"Nothing was changed: {why}. Try again." : null;
        // One change at a time per box; scans of the box wait for it too (DD-089).
        var gate = _deviceLocks.GetOrAdd(view.Device.DeviceId, _ => new SemaphoreSlim(1, 1));
        if (refusal is null && !await gate.WaitAsync(0, ct).ConfigureAwait(false)) refusal = "Something else is running on this box. Nothing was sent.";
        if (refusal is not null)
        {
            pending.Revoked = true;
            _offers.TryRemove(approval.Nonce, out _);
            return new(ChangeResultKind.Blocked, refusal, view);
        }
        try
        {
            return await ApplyChangeCoreAsync(view, pending, ct).ConfigureAwait(false);
        }
        finally
        {
            pending.Revoked = true;
            _offers.TryRemove(approval.Nonce, out _);
            gate.Release();
        }
    }

    /// <summary>
    /// Exact state equality for a change: installed, the explicit enabled value (0-4), system flag, a known, equal version,
    /// and the same install (code path and install/update times, DD-117) (DD-081/107).
    /// </summary>
    public static bool SameState(PackageObservation a, PackageObservation b) =>
        a.Installed == b.Installed && a.EnabledState == b.EnabledState && a.IsSystem == b.IsSystem && a.VersionCode is not null && a.VersionCode == b.VersionCode
        && a.Install is not null && a.Install == b.Install;

    private async Task<ChangeResult> ApplyChangeCoreAsync(DeviceView view, Pending pending, CancellationToken ct)
    {
        var approval = pending.Approval;
        var packageId = approval.PackageId;
        var action = approval.Action;
        var source = pending.Source;
        if (_changes is null || source.IsSimulated) return new(ChangeResultKind.Blocked, "Demo boxes cannot be changed.", view);
        // The live source, not the view, decides the identity (DD-085).
        if (source.IdentityFingerprint.IsEmpty || Convert.ToHexStringLower(source.IdentityFingerprint.Span) != approval.IdentityFingerprintHex)
            return new(ChangeResultKind.Blocked, "Doctor Dudu cannot confirm this is the box you approved. Nothing was sent.", view);

        // Fresh identity-bound reads: the app's exact state, the firmware, the full package list (dependants) and the roles.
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
        if (Invalid(pending) is { } lapsed) return new(ChangeResultKind.Blocked, $"Nothing was changed: {lapsed}.", fresh);

        // Policy again, with fresh context (deny-first).
        var entry = _catalogue.Find(packageId);
        var context = ContextFor(view.Device, packageId, row.State, fingerprint, installed, roles: roles, rolesChecked: true);
        var allowed = ActionGate.For(action, entry, row.State, TargetFor(source, view.Device), null, context);
        if (!allowed.Available) return new(ChangeResultKind.Blocked, allowed.Reason, fresh);

        // The same plan the owner confirmed, or nothing (e.g. the record a switch-back-on relies on changed meanwhile).
        var plan = PlanFor(view.Device.DeviceId, action, row.State, fingerprint);
        if (plan.Refusal is not null) return new(ChangeResultKind.Blocked, plan.Refusal, fresh);
        // Not qualified: only an owner's one-test authorisation for exactly this step, spent now, before anything is sent (DD-119).
        if (!context.Qualified.HasFlag(QualifiedFeatures.SwitchOffOn))
        {
            if (OneTestMismatch(view.Device.DeviceId, fingerprint, row.State, action, plan.Target) is { } wrong) return new(ChangeResultKind.Blocked, wrong, fresh);
            if (Permissions.OneTestFor(view.Device.DeviceId, fingerprint, row.State, _clock.GetUtcNow()) is not { } auth || !Permissions.TrySpendOneTest(auth))
                return new(ChangeResultKind.Blocked, "The authorisation for this test step was already used or has expired. Nothing was sent.", fresh);
        }
        if (plan.Verb != approval.Verb || plan.Target != approval.Target || plan.Exact != approval.ExactRestore)
            return new(ChangeResultKind.Blocked, "What switching this app back on would restore changed since you confirmed, so nothing was sent. Decide again.", fresh);

        var label = entry?.Label ?? view.Apps.FirstOrDefault(a => a.PackageId == packageId)?.DisplayName ?? packageId;
        var from = row.State.EnabledState;
        var to = plan.Target;
        var requested = action == DeviceAction.Disable ? $"Requested: switch off {label} ({packageId})"
            : plan.Exact ? $"Requested: switch {label} ({packageId}) back to its recorded state"
            : $"Requested: switch {label} ({packageId}) on to Android's default state";

        // Durable intent first (WAL + FULL), keyed by the approval's nonce. Nothing is sent if this fails.
        _store.RecordChangeIntent(approval.Nonce, view.Device.DeviceId, UserId, packageId, from, to, requested, ChangeKind.State, fingerprint,
            new IntentDetail(approval.Seen.VersionCode, approval.Seen.Installed, (int)approval.Seen.EnabledState, action.ToString())
            { InstallFingerprint = approval.Seen.Install?.Fingerprint() });

        var order = new ChangeOrder(packageId, plan.Verb, approval.Seen, fingerprint, approval.Nonce, () => Invalid(pending));
        var sent = await _changes.SendAsync(source, order, ct).ConfigureAwait(false);
        switch (sent.Verdict)
        {
            case SendVerdict.RefusedByBox:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, $"Not changed: the box's own check refused ({sent.Detail}).");
                return new(ChangeResultKind.NotMade, "Nothing changed: the box did not match the one Doctor Dudu read (identity, firmware or a restart). Rescan and try again.", Refresh(fresh));
            case SendVerdict.StateChanged:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, $"Not changed: {sent.Detail}.");
                return new(ChangeResultKind.NotMade, "Nothing changed: the app or the box changed just before the change. Rescan and decide again.", Refresh(fresh));
            case SendVerdict.NotSent:
                _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, from, $"Not sent: {sent.Detail}");
                return new(ChangeResultKind.NotMade, $"Nothing changed: {sent.Detail}", Refresh(fresh));
        }

        var observed = sent.After?.Package;
        // The view is built after the outcome is recorded, so what it shows (such as an exact switch-back-on) reflects it.
        DeviceView Final() => observed is not null ? UpdateRow(view, new PackageRow(packageId, ObservationStatus.Observed, observed, null) { Uid = row.Uid }) : Refresh(fresh);
        if (sent.Verdict == SendVerdict.Applied)
        {
            var msg = action == DeviceAction.Disable
                ? $"Switched off: {label}. Confirmed in the same session."
                : plan.Exact ? $"Switched back on: {label}, to its recorded state ({EnabledStateText.Describe(to).ToLowerInvariant()}). Confirmed in the same session."
                : $"Switched on: {label}, to Android's default state. Its earlier state was not recorded on this firmware. Confirmed in the same session.";
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Done, observed!.EnabledState, msg);
            return new(ChangeResultKind.Done, msg, Final());
        }
        if (sent.Verdict == SendVerdict.Declined)
        {
            _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.NotMade, observed?.EnabledState, $"Not changed: {sent.Detail}; read back unchanged in the same session.");
            return new(ChangeResultKind.NotMade, $"Android refused the change ({sent.Detail}); the app is unchanged. Nothing else was sent.", Final());
        }
        // Uncertain: no separate read can turn this into a confirmed change, and even an unchanged read can be overtaken
        // by a late completion, so it stays UNKNOWN until a later complete scan observes it (DD-089, DD-108).
        var unknown = $"UNKNOWN: Doctor Dudu could not confirm whether {label} changed ({sent.Detail}). It will not retry. It stays UNKNOWN until a later complete scan, at least two minutes on, on the same firmware, shows the app's state.";
        _store.RecordChangeOutcome(approval.Nonce, ChangeOutcomeKind.Unknown, observed?.EnabledState, unknown);
        return new(ChangeResultKind.Unknown, unknown, Final());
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
            SendVerdict.NotSent => $"The app's page was not opened ({r.Detail}). On the box: Settings > Apps > the app > Clear cache.",
            // Uncertain: the request may have reached the box, so it is not repeated and not called a failure (DD-110).
            _ => $"Doctor Dudu could not confirm whether the app's page opened ({r.Detail}). Look at the TV; nothing else was sent. On the box: Settings > Apps > the app > Clear cache.",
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
        if (!ChangePermissions.BoxWideQualified(QualifiedFeatures.FreeCaches))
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
