using System.Globalization;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Storage;

namespace DoctorDudu.Presentation;

/// <summary>Visual tone used by the view to pick colours and icons; never colour alone (text always present).</summary>
public enum Tone { Neutral, Good, Caution, Warning, Info }

public enum DeviceKind { AndroidBox, LgTv }

public sealed class DeviceCardViewModel(Guid id, string alias, bool simulated = true) : ObservableObject
{
    /// <summary>An LG TV card, keyed by its home-network address (no TV identifier is kept).</summary>
    public static DeviceCardViewModel ForLgTv(string address) =>
        new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("DoctorDudu/lgtv|" + address))), "LG TV", false)
        {
            Kind = DeviceKind.LgTv,
            Address = address,
        };

    public DeviceKind Kind { get; private init; } = DeviceKind.AndroidBox;
    public string? Address { get; private init; }
    public bool IsLgTv => Kind == DeviceKind.LgTv;
    /// <summary>Segoe Fluent icon: a TV for LG, a box for Android.</summary>
    public string Glyph => IsLgTv ? "\uE7F4" : "\uE7F8";

    public void UpdateLg(LgTvReport r)
    {
        AliasText = r.Model is { } m ? "LG " + m.Split('.')[0] : "LG TV";
        Model = r.Model is { } mm ? "LG " + mm : "LG TV";
        Firmware = r.WebOsVersion is { } w ? "webOS " + w : "webOS";
        IdentityLabel = "LG TV · " + r.Address;
        IdentityDetail = "Read over LG's own remote-app connection; the TV asked once to allow it.";
        ConnectionLabel = r.Encrypted ? "Live · home network" : "Live · older TV";
        LastScan = "Read " + r.ReadAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(ConnectionLabel));
    }

    private string? _aliasText;
    /// <summary>Display name: the model once read, for an LG TV.</summary>
    public string AliasText { get => _aliasText ?? Alias; private set { _aliasText = value; OnPropertyChanged(); } }

    private string _model = "Not scanned yet";
    private string _firmware = "";
    private string _identity = "";
    private string _identityDetail = "";
    private string _lastScan = "";
    private bool _isSelected;

    public Guid DeviceId { get; } = id;
    public string Alias { get; } = alias;
    public string ConnectionLabel { get; private set; } = simulated ? "Simulated (demo)" : "Live · not read yet";

    public string Model { get => _model; private set => Set(ref _model, value); }
    public string Firmware { get => _firmware; private set => Set(ref _firmware, value); }
    public string IdentityLabel { get => _identity; private set => Set(ref _identity, value); }
    public string IdentityDetail { get => _identityDetail; private set => Set(ref _identityDetail, value); }
    public string LastScan { get => _lastScan; private set => Set(ref _lastScan, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    private bool _changesAllowed;
    private bool _canAllowChanges;
    /// <summary>The owner has allowed changes on this box (DD-065). Every box starts read-only.</summary>
    public bool ChangesAllowed { get => _changesAllowed; set { if (Set(ref _changesAllowed, value)) { OnPropertyChanged(nameof(ChangesText)); OnPropertyChanged(nameof(ChangesButtonText)); } } }
    /// <summary>Only a real Android box with a confirmed identity can ever be allowed changes.</summary>
    public bool CanAllowChanges { get => _canAllowChanges; private set => Set(ref _canAllowChanges, value); }
    public string ChangesText => ChangesAllowed ? "Changes allowed (each one still asks you)" : "Read-only";
    public string ChangesButtonText => ChangesAllowed ? "Make read-only" : "Allow changes";

    public void Update(DeviceView v)
    {
        CanAllowChanges = !v.Device.IsSimulated && v.Device.Tier is IdentityTier.A or IdentityTier.B;
        Model = $"{v.Device.Manufacturer} {v.Device.Model}";
        Firmware = v.Device.Firmware.Short;
        IdentityLabel = $"Identity tier {v.Device.Tier}";
        IdentityDetail = v.IdentityExplanation;
        ConnectionLabel = v.Device.Connection switch
        {
            ConnectionKind.Simulated => "Simulated (demo)",
            ConnectionKind.LegacyTcpPlaintext => "Live · network",
            ConnectionKind.WirelessTls => "Live · wireless debugging",
            ConnectionKind.Usb => "Live · USB",
            _ => v.Device.Connection.ToString(),
        };
        LastScan = "Scanned " + v.Snapshot.TakenAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(ConnectionLabel));
    }
}

public sealed record ActionRow(string Name, string Reason, bool IsAvailable, RelayCommand Command);

/// <summary>What the owner is asked before a change. The default answer is No.</summary>
public sealed record ChangeConfirmation(string Title, string Message, bool IsCaution);

public sealed record EvidenceRow(string Claim, string Scope, string Source, string Provenance);

public sealed class AppRowViewModel : ObservableObject
{
    public AppRowViewModel(AppItem item) => Item = item;

    public AppItem Item { get; private set; }
    public string PackageId => Item.PackageId;
    public string DisplayName => Item.DisplayName;
    public bool HasLabel => Item.Entry is not null;
    public string Origin => (Item.State is null ? "Unknown origin" : Item.State.IsSystem ? "System" : "Installed by you") + (Item.Research is null ? "" : " · researched");

    public string StateText => Item.Status == ObservationStatus.Observed && Item.State is not null
        ? (Item.State.Installed ? EnabledStateText.Describe(Item.State.EnabledState) + (Item.BackgroundBlocked == true ? " · kept out of background" : "") : "Removed (can be put back)")
        : ObservationStatusText.Describe(Item.Status);

    public Tone StateTone => Item.Status != ObservationStatus.Observed ? Tone.Warning
        : Item.State is { } s && (!s.Installed || !EnabledStateText.IsEffectivelyEnabled(s.EnabledState)) ? Tone.Info : Tone.Neutral;

    /// <summary>True when the app is already switched off: "candidate to switch off" would then be misleading.</summary>
    private bool AlreadyOff => Item.State is { Installed: true } s && s.EnabledState is EnabledState.DisabledUser or EnabledState.Disabled;

    public string SuggestionText => Item.Recommendation.Suggestion switch
    {
        SuggestedDecision.Keep => "Keep",
        SuggestedDecision.DisableCandidate when AlreadyOff => "Already switched off",
        SuggestedDecision.DisableCandidate => "Candidate to switch off",
        _ => "Investigate",
    };

    public Tone SuggestionTone => Item.Recommendation.Suggestion switch
    {
        SuggestedDecision.Keep => Tone.Good,
        SuggestedDecision.DisableCandidate when AlreadyOff => Tone.Neutral,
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
    /// <summary>You already dealt with it: you chose Keep or Investigate, or it is switched off.</summary>
    public bool IsSettled => Item.Decision != OwnerDecision.None || Item.State is { Installed: false } || Item.State?.EnabledState == EnabledState.DisabledUser;

    public bool NeedsDecision => !IsSettled &&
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
    /// <summary>What Android's ranking of a process means, in plain words.</summary>
    public static string Role(DoctorDudu.Android.Read.ProcessRole role) => role switch
    {
        DoctorDudu.Android.Read.ProcessRole.AndroidCore => "part of Android",
        DoctorDudu.Android.Read.ProcessRole.OnScreen => "in use by what is on screen",
        DoctorDudu.Android.Read.ProcessRole.Noticeable => "doing something you can notice, like playing sound",
        DoctorDudu.Android.Read.ProcessRole.Background => "running in the background",
        DoctorDudu.Android.Read.ProcessRole.Home => "home screen",
        DoctorDudu.Android.Read.ProcessRole.LastUsed => "the last app you used",
        DoctorDudu.Android.Read.ProcessRole.Cached => "cached: idle, freed when memory is needed",
        _ => "",
    };

    public static string Bytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? (bytes / 1024d / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : bytes >= 1024 * 1024 ? (bytes / 1024d / 1024d).ToString("0", CultureInfo.InvariantCulture) + " MB"
        : (bytes / 1024d).ToString("0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>"5 years 4 months" from a yyyy-MM-dd date.</summary>
    public static string Age(string isoDate, DateTimeOffset now)
    {
        if (!DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return "unknown age";
        var months = (now.Year - d.Year) * 12 + now.Month - d.Month;
        if (months < 1) return "less than a month";
        var (y, m) = (months / 12, months % 12);
        return y == 0 ? $"{m} month{(m == 1 ? "" : "s")}" : m == 0 ? $"{y} year{(y == 1 ? "" : "s")}" : $"{y} year{(y == 1 ? "" : "s")} {m} month{(m == 1 ? "" : "s")}";
    }

    public static string? UnixDate(string? seconds) =>
        long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0
            ? DateTimeOffset.FromUnixTimeSeconds(s).ToString("d MMMM yyyy", CultureInfo.InvariantCulture) : null;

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
            RecordEventKind.Maintenance => "Maintenance",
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
        s.Status == ObservationStatus.Observed ? SettingValue(s.Key, s.Value ?? "") : "-",
        ObservationStatusText.Describe(s.Status),
        s.Status switch
        {
            ObservationStatus.Ambiguous => "Android reports \"null\" both when a setting was never set and when it holds the text null. Doctor Dudu will not guess.",
            ObservationStatus.Unsupported => "This device does not answer this read.",
            ObservationStatus.Observed when s.Key.Contains("animation", StringComparison.Ordinal) || s.Key.Contains("animator", StringComparison.Ordinal)
                => "Shorter animations feel snappier but do not make apps faster.",
            ObservationStatus.Observed when s.Key == "screen_off_timeout" => $"Raw value {s.Value} ms.",
            ObservationStatus.Observed when s.Key == "stay_on_while_plugged_in" => $"Raw value {s.Value} (a set of power sources that keep the screen on).",
            _ => "",
        },
        s.Status == ObservationStatus.Observed ? Tone.Neutral : Tone.Warning);

    /// <summary>Source, licence and pinned revision of a piece of evidence, e.g. "CleanYourTV device notes · MIT · 3de030d".</summary>
    public static string SourceLine(EvidenceItem e) =>
        string.Join(" · ", new[] { e.SourceName, e.Licence, e.Revision is { Length: >= 7 } r ? r[..7] : null }.Where(x => !string.IsNullOrEmpty(x)));

    /// <summary>Human-readable value; the raw value stays visible in the explanation line.</summary>
    public static string SettingValue(string key, string raw) => key switch
    {
        "screen_off_timeout" when long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) => Duration(ms),
        "stay_on_while_plugged_in" when int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) => StayOn(bits),
        _ when key.EndsWith("_scale", StringComparison.Ordinal) && double.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var x)
            => x == 0 ? "Off" : x.ToString("0.0#", CultureInfo.InvariantCulture) + "×",
        _ => raw,
    };

    private static string Duration(long ms)
    {
        if (ms <= 0 || ms >= int.MaxValue) return "Never";
        var t = TimeSpan.FromMilliseconds(ms);
        if (t.TotalHours >= 1 && t.TotalMinutes % 60 == 0) return $"{(int)t.TotalHours} h";
        if (t.TotalMinutes >= 1 && t.TotalSeconds % 60 == 0) return $"{(int)t.TotalMinutes} min";
        return $"{(int)t.TotalSeconds} s";
    }

    private static string StayOn(int bits)
    {
        if (bits == 0) return "Off";
        var parts = new List<string>();
        if ((bits & 1) != 0) parts.Add("AC");
        if ((bits & 2) != 0) parts.Add("USB");
        if ((bits & 4) != 0) parts.Add("Wireless");
        if ((bits & 8) != 0) parts.Add("Dock");
        return parts.Count == 0 ? bits.ToString(CultureInfo.InvariantCulture) : "On: " + string.Join(", ", parts);
    }

    /// <summary>Maps "Thermal Status: N" (android.os.PowerManager THERMAL_STATUS_*) to words; anything else is shown as read.</summary>
    public static (string Value, string Detail, Tone Tone) Thermal(string raw)
    {
        const string prefix = "Thermal Status:";
        if (raw.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(raw[prefix.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            var (word, tone) = n switch
            {
                0 => ("Normal", Tone.Good),
                1 => ("Light", Tone.Neutral),
                2 => ("Moderate", Tone.Caution),
                3 => ("Severe", Tone.Warning),
                4 => ("Critical", Tone.Warning),
                5 => ("Emergency", Tone.Warning),
                6 => ("Shutdown", Tone.Warning),
                _ => ($"Status {n}", Tone.Neutral),
            };
            return (word, $"Android thermal status {n}, as reported by the device's thermal service.", tone);
        }
        return (raw, "As reported by the device's thermal service.", Tone.Neutral);
    }
}
