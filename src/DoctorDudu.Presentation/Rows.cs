using System.Globalization;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Storage;

namespace DoctorDudu.Presentation;

/// <summary>Visual tone used by the view to pick colours and icons; never colour alone (text always present).</summary>
public enum Tone { Neutral, Good, Caution, Warning, Info }

public sealed class DeviceCardViewModel(Guid id, string alias) : ObservableObject
{
    private string _model = "Not scanned yet";
    private string _firmware = "";
    private string _identity = "";
    private string _identityDetail = "";
    private string _lastScan = "";
    private bool _isSelected;

    public Guid DeviceId { get; } = id;
    public string Alias { get; } = alias;
    public string ConnectionLabel { get; private set; } = "Simulated (demo)";
    public string Model { get => _model; private set => Set(ref _model, value); }
    public string Firmware { get => _firmware; private set => Set(ref _firmware, value); }
    public string IdentityLabel { get => _identity; private set => Set(ref _identity, value); }
    public string IdentityDetail { get => _identityDetail; private set => Set(ref _identityDetail, value); }
    public string LastScan { get => _lastScan; private set => Set(ref _lastScan, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public void Update(DeviceView v)
    {
        Model = $"{v.Device.Manufacturer} {v.Device.Model}";
        Firmware = v.Device.Firmware.Short;
        IdentityLabel = $"Identity tier {v.Device.Tier}";
        IdentityDetail = v.IdentityExplanation;
        ConnectionLabel = v.Device.IsSimulated ? "Simulated (demo)" : v.Device.Connection.ToString();
        LastScan = "Scanned " + v.Snapshot.TakenAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(ConnectionLabel));
    }
}

public sealed record ActionRow(string Name, string Reason);

public sealed record EvidenceRow(string Claim, string Scope, string Source, string Provenance);

public sealed class AppRowViewModel : ObservableObject
{
    public AppRowViewModel(AppItem item) => Item = item;

    public AppItem Item { get; private set; }
    public string PackageId => Item.PackageId;
    public string DisplayName => Item.DisplayName;
    public bool HasLabel => Item.Entry is not null;
    public string Origin => Item.State is null ? "Unknown origin" : Item.State.IsSystem ? "System" : "Installed by you";

    public string StateText => Item.Status == ObservationStatus.Observed && Item.State is not null
        ? EnabledStateText.Describe(Item.State.EnabledState)
        : ObservationStatusText.Describe(Item.Status);

    public Tone StateTone => Item.Status != ObservationStatus.Observed ? Tone.Warning
        : Item.State is { } s && !EnabledStateText.IsEffectivelyEnabled(s.EnabledState) ? Tone.Info : Tone.Neutral;

    public string SuggestionText => Item.Recommendation.Suggestion switch
    {
        SuggestedDecision.Keep => "Keep",
        SuggestedDecision.DisableCandidate => "Candidate to switch off",
        _ => "Investigate",
    };

    public Tone SuggestionTone => Item.Recommendation.Suggestion switch
    {
        SuggestedDecision.Keep => Tone.Good,
        SuggestedDecision.DisableCandidate => Tone.Caution,
        _ => Tone.Info,
    };

    public string RiskText => Item.Entry?.Risk switch
    {
        RiskTier.Critical => "Essential",
        RiskTier.Caution => "Feature you may use",
        RiskTier.Optional => "Optional",
        _ => "Unknown",
    };

    public string DecisionText => Item.Decision switch
    {
        OwnerDecision.Keep => "You chose: Keep",
        OwnerDecision.Investigate => "You chose: Investigate",
        _ => "",
    };

    public bool HasDecision => Item.Decision != OwnerDecision.None;

    /// <summary>True when the owner still needs to look at it: no decision yet, and it is not a clear-cut keep.</summary>
    public bool NeedsDecision => Item.Decision == OwnerDecision.None &&
        (Item.Recommendation.Suggestion != SuggestedDecision.Keep || Item.Status != ObservationStatus.Observed);

    public bool Matches(string search) =>
        string.IsNullOrWhiteSpace(search) ||
        PackageId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase);

    public void Replace(AppItem item)
    {
        Item = item;
        OnPropertyChanged(string.Empty);
    }
}

public sealed record HealthCard(string Title, string Value, string Detail, string Status, Tone Tone);

public sealed record SettingRowViewModel(string Name, string Key, string Value, string Status, string Explanation, Tone Tone);

public sealed record TimelineRow(string When, string Kind, string Summary, Tone Tone);

public static class Formatting
{
    public static string Kb(long kb) => kb >= 1024 * 1024
        ? (kb / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : (kb / 1024d).ToString("0", CultureInfo.InvariantCulture) + " MB";

    public static TimelineRow Timeline(RecordEvent e) => new(
        e.At.ToLocalTime().ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture),
        e.Kind switch
        {
            RecordEventKind.Enrolled => "Added",
            RecordEventKind.SnapshotTaken => "Scan",
            RecordEventKind.FirmwareObserved => "Firmware",
            RecordEventKind.DecisionRecorded => "Decision",
            RecordEventKind.DecisionCleared => "Decision cleared",
            _ => "Note",
        },
        e.Summary,
        e.Kind switch
        {
            RecordEventKind.FirmwareObserved => Tone.Caution,
            RecordEventKind.DecisionRecorded => Tone.Good,
            _ => Tone.Neutral,
        });

    public static string SettingName(string key) => key switch
    {
        "window_animation_scale" => "Window animation speed",
        "transition_animation_scale" => "Transition animation speed",
        "animator_duration_scale" => "Animator duration",
        "stay_on_while_plugged_in" => "Stay awake while plugged in",
        "screen_off_timeout" => "Screen-off timeout",
        _ => key,
    };

    public static SettingRowViewModel Setting(SettingRow s) => new(
        SettingName(s.Key),
        $"{(s.Namespace == SettingsNamespace.Global ? "global" : "system")} / {s.Key}",
        s.Status == ObservationStatus.Observed ? s.Value ?? "" : "-",
        ObservationStatusText.Describe(s.Status),
        s.Status switch
        {
            ObservationStatus.Ambiguous => "Android reports \"null\" both when a setting was never set and when it holds the text null. Doctor Dudu will not guess.",
            ObservationStatus.Unsupported => "This device does not answer this read.",
            ObservationStatus.Observed when s.Key.Contains("animation", StringComparison.Ordinal) || s.Key.Contains("animator", StringComparison.Ordinal)
                => "Shorter animations feel snappier but do not make apps faster.",
            _ => "",
        },
        s.Status == ObservationStatus.Observed ? Tone.Neutral : Tone.Warning);
}
