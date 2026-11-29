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
    public const bool DeviceWritesCompiledIn = true;
    public const bool LiveTransportCompiledIn = true;
    public const bool WebFetchCompiledIn = false;
    public const string Stage = "G3 guarded changes";
}

public enum DeviceAction
{
    Disable,
    Restore,
    Remove,
    /// <summary>Block the app from running in the background (app op RUN_ANY_IN_BACKGROUND = ignore) and stop it now.</summary>
    KeepOutOfBackground,
    /// <summary>Undo KeepOutOfBackground, restoring the app's previous background mode.</summary>
    AllowBackground,
}

/// <summary>Android's app-op modes for RUN_ANY_IN_BACKGROUND (AppOpsManager.MODE_*), as Doctor Dudu reads and sets them.</summary>
public enum BackgroundMode { Default = 0, Allow = 1, Ignore = 2 }

public static class BackgroundModeText
{
    public static string Word(BackgroundMode m) => m switch { BackgroundMode.Allow => "allow", BackgroundMode.Ignore => "ignore", _ => "default" };

    public static BackgroundMode? Parse(string? word) => word switch
    {
        "default" => BackgroundMode.Default,
        "allow" => BackgroundMode.Allow,
        "ignore" => BackgroundMode.Ignore,
        _ => null,
    };
}

public sealed record ActionAvailability(DeviceAction Action, bool Available, string Reason);

/// <summary>Where a change would happen. Only a live box with a stable identity can be changed.</summary>
public enum ChangeTarget
{
    /// <summary>A simulated demo box: changes are never possible.</summary>
    Demo,
    /// <summary>A real box whose identity cannot be confirmed (tier C): changes are blocked.</summary>
    LiveWithoutIdentity,
    /// <summary>A real box with a confirmed identity: guarded changes are possible.</summary>
    Live,
}

/// <summary>Decides, with a plain-English reason, whether a device-changing action may be offered.</summary>
public static class ActionGate
{
    public static ActionAvailability For(DeviceAction action, CatalogueEntry? entry, PackageObservation? state, ChangeTarget target = ChangeTarget.Demo,
        bool? backgroundBlocked = null)
    {
        if (target == ChangeTarget.Demo)
            return new(action, false, "Demo box: nothing here is real, so it cannot be changed.");
        if (target == ChangeTarget.LiveWithoutIdentity)
            return new(action, false, "Doctor Dudu cannot confirm this box's identity (tier C), so changes are blocked.");
        if (state is null)
            return new(action, false, "The app's current state could not be read. Rescan first.");

        var isProtected = entry is not null && (entry.Protected || entry.Risk == RiskTier.Critical);

        if (action == DeviceAction.AllowBackground)
            return backgroundBlocked == true
                ? new(action, true, "Lets the app run in the background again, as it did before.")
                : new(action, false, backgroundBlocked is null ? "Its background setting could not be read." : "Not kept out of the background.");
        if (action == DeviceAction.KeepOutOfBackground)
        {
            if (!state.Installed) return new(action, false, "Removed.");
            if (state.EnabledState == EnabledState.DisabledUser) return new(action, false, "Switched off, so it cannot run at all.");
            if (backgroundBlocked is null) return new(action, false, "Its background setting could not be read on this box.");
            if (backgroundBlocked == true) return new(action, false, "Already kept out of the background.");
            if (isProtected) return new(action, false, "Protected: the box needs this app working in the background.");
            if (state.IsSystem && (entry is null || entry.Risk == RiskTier.Unknown))
                return new(action, false, "Built-in app with unknown risk: keeping it out of the background could break something. Use Investigate.");
            return new(action, true, "Stops it now and stops it running in the background; it runs only while you use it. It may miss notifications or updates until you open it. Can be undone.");
        }

        if (action == DeviceAction.Restore)
        {
            if (!state.Installed)
                return state.IsSystem
                    ? new(action, true, "Puts this built-in app back. It comes back fresh, without the data it had before it was removed.")
                    : new(action, false, "Apps you installed cannot be put back by Doctor Dudu. Reinstall it from the Play Store.");
            // Switching back on is the safe direction, so it is offered for any app you switched off, known or not.
            if (state.EnabledState != EnabledState.DisabledUser)
                return new(action, false, TransitionPolicy.Evaluate(state.EnabledState, EnabledState.Default) == TransitionVerdict.ObserveOnly
                    ? $"Current state is \"{EnabledStateText.Describe(state.EnabledState)}\". Android only lets this tool observe that state, not change it."
                    : "Nothing to switch back on: the app is not switched off.");
            return new(action, true, "Switches the app back on, restoring its state from before Doctor Dudu switched it off.");
        }

        if (!state.Installed)
            return new(action, false, "Already removed.");

        if (action == DeviceAction.Remove)
        {
            if (isProtected) return new(action, false, "Protected: this app is needed for the box to work.");
            if (!state.IsSystem)
                return new(action, true, "Uninstalls this app you installed, with its data. To get it back, reinstall it from the Play Store.");
            if (entry is null)
                return new(action, false, "Unknown built-in app: there is no evidence about what it does, so removing it is blocked. Use Investigate.");
            if (entry.Risk == RiskTier.Unknown)
                return new(action, false, "Its risk is not established yet, so removing it is blocked. Use Investigate.");
            return new(action, true, entry.Risk == RiskTier.Caution
                ? "Possible, but you would lose a feature, and its data on the box is deleted: " + entry.WhatYouLose
                : "Removes this built-in app for your user and deletes its data. Doctor Dudu can put the app back later (fresh).");
        }

        // Switch off.
        if (entry is null)
            return new(action, false, "Unknown app: there is no evidence about what it does, so switching it off is blocked. Use Investigate.");
        if (isProtected)
            return new(action, false, "Protected: this app is needed for the box to work.");
        if (entry.Risk == RiskTier.Unknown)
            return new(action, false, "Its risk is not established yet, so switching it off is blocked. Use Investigate.");
        var verdict = TransitionPolicy.Evaluate(state.EnabledState, EnabledState.DisabledUser);
        if (verdict == TransitionVerdict.ObserveOnly)
            return new(action, false, $"Current state is \"{EnabledStateText.Describe(state.EnabledState)}\". Android only lets this tool observe that state, not change it.");
        if (state.EnabledState == EnabledState.DisabledUser)
            return new(action, false, "Already switched off.");
        if (verdict != TransitionVerdict.Allowed)
            return new(action, false, "This change is not one Doctor Dudu allows.");
        return new(action, true, entry.Risk == RiskTier.Caution
            ? "Possible, but you would lose a feature: " + entry.WhatYouLose
            : "Switches the app off. Nothing is deleted, and you can switch it back on at any time.");
    }
}
