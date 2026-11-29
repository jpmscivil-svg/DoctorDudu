namespace DoctorDudu.Domain;

public enum TransitionVerdict
{
    /// <summary>One of the four product mutations {0->3, 1->3, 3->0, 3->1}.</summary>
    Allowed,
    /// <summary>Same state: recorded locally, nothing sent to the device.</summary>
    NoOp,
    /// <summary>State 2 or 4 involved: observe only, never set or restore.</summary>
    ObserveOnly,
    Denied,
}

/// <summary>
/// The only package-state transitions Doctor Dudu will ever request (architecture 15 §4).
/// Android's shell may only move non-test packages between 0, 1 and 3 (PackageManagerService,
/// checked Android 8.1-current); states 2 and 4 are observe-only.
/// </summary>
public static class TransitionPolicy
{
    private static readonly HashSet<(EnabledState, EnabledState)> Allowed =
    [
        (EnabledState.Default, EnabledState.DisabledUser),
        (EnabledState.Enabled, EnabledState.DisabledUser),
        (EnabledState.DisabledUser, EnabledState.Default),
        (EnabledState.DisabledUser, EnabledState.Enabled),
    ];

    public static TransitionVerdict Evaluate(EnabledState from, EnabledState to)
    {
        if (!Enum.IsDefined(from) || !Enum.IsDefined(to)) return TransitionVerdict.Denied;
        if (from is EnabledState.Disabled or EnabledState.DisabledUntilUsed ||
            to is EnabledState.Disabled or EnabledState.DisabledUntilUsed)
            return TransitionVerdict.ObserveOnly;
        if (from == to) return TransitionVerdict.NoOp;
        return Allowed.Contains((from, to)) ? TransitionVerdict.Allowed : TransitionVerdict.Denied;
    }
}

/// <summary>What this build is capable of. G1 is simulation-only: no device changes exist in the binary.</summary>
public static class BuildCapabilities
{
    public const bool DeviceWritesCompiledIn = false;
    public const bool LiveTransportCompiledIn = true;
    public const bool WebFetchCompiledIn = false;
    public const string Stage = "G2 read-only";
}

public enum DeviceAction
{
    Disable,
    Restore,
    Remove,
}

public sealed record ActionAvailability(DeviceAction Action, bool Available, string Reason);

/// <summary>Explains, in plain English, why a device-changing action cannot be used.</summary>
public static class ActionGate
{
    public static ActionAvailability For(DeviceAction action, CatalogueEntry? entry, PackageObservation? state)
    {
        // Policy reasons first: they will still apply once writes exist.
        if (action == DeviceAction.Remove)
            return new(action, false, "Removing apps is not part of version 1. It needs its own safety gate because app data cannot be restored.");

        if (entry is null)
            return new(action, false, "Unknown package: there is no evidence about what it does, so changes are blocked. Use Investigate.");

        if (entry.Protected || entry.Risk == RiskTier.Critical)
            return new(action, false, "Protected: this package is needed for the device to work.");

        if (state is not null)
        {
            var target = action == DeviceAction.Disable ? EnabledState.DisabledUser : EnabledState.Default;
            var verdict = TransitionPolicy.Evaluate(state.EnabledState, target);
            if (verdict == TransitionVerdict.ObserveOnly)
                return new(action, false, $"Current state is \"{EnabledStateText.Describe(state.EnabledState)}\". Android only lets this tool observe that state, not change it.");
            if (action == DeviceAction.Restore && state.EnabledState != EnabledState.DisabledUser)
                return new(action, false, "Nothing to restore: the package is not disabled by you.");
            if (action == DeviceAction.Disable && state.EnabledState == EnabledState.DisabledUser)
                return new(action, false, "Already disabled.");
        }

        // Build reason last: true for every package in G1.
        return new(action, false, "Changes are switched off in this build: it can only read. Real changes need the G3 safety tests to pass first.");
    }
}
