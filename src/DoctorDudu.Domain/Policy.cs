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

/// <summary>Kinds of change that have passed qualification on a test box. Anything not listed is held back (G4a).</summary>
[Flags]
public enum QualifiedFeatures
{
    None = 0,
    /// <summary>Switch off and switch back on (enabled state only).</summary>
    SwitchOffOn = 1,
    /// <summary>Uninstall an app the owner installed (destructive; their own app store can reinstall it).</summary>
    UninstallOwnApps = 2,
    /// <summary>Remove a built-in app for the user, and put it back (fresh).</summary>
    RemoveBuiltIn = 4,
    /// <summary>RUN_ANY_IN_BACKGROUND restriction.</summary>
    Background = 8,
    /// <summary>Box-wide cache trimming.</summary>
    FreeCaches = 16,
    /// <summary>
    /// What this build allows without a recorded qualification: nothing (DD-083). Each kind of change is allowed only
    /// on the box, firmware (and, for built-in apps, the app) it passed hardware qualification on.
    /// </summary>
    Default = None,
    All = SwitchOffOn | UninstallOwnApps | RemoveBuiltIn | Background | FreeCaches,
}

/// <summary>
/// Everything besides the app's own state that decides whether a change may happen (DD-065). The same context
/// is used for the buttons and, again with fresh values, by the executor, so the two can never disagree.
/// </summary>
public sealed record ChangeContext
{
    public OwnerDecision Decision { get; init; }
    /// <summary>The owner has allowed changes on this box (it is read-only otherwise).</summary>
    public bool DeviceAllowsChanges { get; init; }
    /// <summary>An earlier change to this app has no confirmed outcome yet (DD-068).</summary>
    public bool HasUnresolvedChange { get; init; }
    /// <summary>An installed protected app needs this one.</summary>
    public bool NeededByProtectedApp { get; init; }
    /// <summary>The best evidence scope for this box's model and firmware (catalogue only; research never counts) (DD-076).</summary>
    public EvidenceScope Evidence { get; init; } = EvidenceScope.Unknown;
    /// <summary>Doctor Dudu has a confirmed record of the app's state before it switched it off, on this firmware (DD-067).</summary>
    public bool ExactRestoreKnown { get; init; }
    /// <summary>The app holds a protected role now (keyboard, accessibility service, Home app), whatever its system flag (DD-084).</summary>
    public bool InProtectedRole { get; init; }
    /// <summary>Whether the protected roles were read: null when not checked (buttons), false when they could not be read (deny).</summary>
    public bool? RolesKnown { get; init; }
    /// <summary>Kinds of change qualified for exactly this app and version on this box and firmware (never global or borrowed, DD-083/106).</summary>
    public QualifiedFeatures Qualified { get; init; } = QualifiedFeatures.None;
    /// <summary>The one action an unspent owner authorisation allows for this app as it is now (DD-119); never a qualification.</summary>
    public DeviceAction? OneTestAuthorised { get; init; }
}

/// <summary>Decides, with a plain-English reason, whether a device-changing action may be offered.</summary>
public static class ActionGate
{
    private static bool Reverse(DeviceAction a) => a is DeviceAction.Restore or DeviceAction.AllowBackground;

    /// <summary>
    /// Deny-first: the owner's boundaries and the qualification gates come before the app-level rules, and any
    /// unknown or conflicting input denies. Only the reverse actions (switch back on, allow in background) are
    /// exempt from Keep, because they undo a change (DD-065).
    /// </summary>
    public static ActionAvailability For(DeviceAction action, CatalogueEntry? entry, PackageObservation? state, ChangeTarget target, bool? backgroundBlocked,
        ChangeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var basic = For(action, entry, state, target, backgroundBlocked);
        if (target != ChangeTarget.Live || state is null) return basic;
        if (!context.DeviceAllowsChanges)
            return new(action, false, "This box is read-only. Allow changes on it from the Devices page once you have checked it is the box in front of you.");
        if (context.HasUnresolvedChange)
            return new(action, false, "An earlier change to this app is still UNKNOWN. Rescan until Doctor Dudu can confirm what happened.");
        if (!Reverse(action) && context.Decision == OwnerDecision.Keep)
            return new(action, false, "You chose Keep for this app. Change your decision first if you want to change it.");
        if (!Reverse(action) && context.NeededByProtectedApp)
            return new(action, false, "A protected app on this box needs it, so it stays as it is.");
        if (!Reverse(action) && context.InProtectedRole)
            return new(action, false, "It is this box's keyboard, accessibility service or Home app, so it stays as it is.");
        if (!Reverse(action) && context.RolesKnown == false)
            return new(action, false, "Doctor Dudu could not read which apps are the box's keyboard, accessibility services and Home app, so nothing is changed.");

        var held = "Not qualified on this box and firmware yet, so it stays off.";
        switch (action)
        {
            case DeviceAction.Disable or DeviceAction.Restore when state.Installed && !context.Qualified.HasFlag(QualifiedFeatures.SwitchOffOn) && context.OneTestAuthorised != action:
                return new(action, false, held);
            case DeviceAction.Disable or DeviceAction.Restore when state.VersionCode is null:
                return new(action, false, "The app's version was not read, so nothing is changed. Rescan first.");
            case DeviceAction.Remove when state.IsSystem && !context.Qualified.HasFlag(QualifiedFeatures.RemoveBuiltIn):
                return new(action, false, held + " Switch off does the same job without deleting anything.");
            case DeviceAction.Remove when !state.IsSystem && !context.Qualified.HasFlag(QualifiedFeatures.UninstallOwnApps):
                return new(action, false, held);
            case DeviceAction.Restore when !state.Installed && !context.Qualified.HasFlag(QualifiedFeatures.RemoveBuiltIn):
                return new(action, false, held + " Put it back from the box's Settings > Apps, or ask Doctor Dudu once this is qualified.");
            case DeviceAction.KeepOutOfBackground or DeviceAction.AllowBackground when !context.Qualified.HasFlag(QualifiedFeatures.Background):
                return new(action, false, held);
        }
        if (action == DeviceAction.Restore && basic.Available && state.Installed && !context.ExactRestoreKnown)
            return basic with { Reason = "Switches the app on (Android's default state). Doctor Dudu has no confirmed record of its exact earlier state on this firmware." };
        return basic;
    }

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
            return new(action, true, "Asks Android not to run it in the background (platform dependent). It may miss notifications or updates until you open it. Can be undone.");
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
