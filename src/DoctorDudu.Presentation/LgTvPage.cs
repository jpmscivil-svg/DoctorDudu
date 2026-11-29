using System.Collections.ObjectModel;
using DoctorDudu.Application;

namespace DoctorDudu.Presentation;

/// <summary>One privacy setting to check on the TV, with where it is and who says so. The owner ticks it when done.</summary>
public sealed class PrivacyStep(string setting, string what, string where, string sources) : ObservableObject
{
    private bool _done;
    public string Setting { get; } = setting;
    public string What { get; } = what;
    public string Where { get; } = where;
    public string Sources { get; } = sources;
    public bool IsDone { get => _done; set { if (Set(ref _done, value)) { OnPropertyChanged(nameof(DoneText)); Changed?.Invoke(); } } }
    public string DoneText => _done ? "Done" : "Mark done";
    public Action? Changed { get; set; }
    public RelayCommand? ToggleCommand { get; set; }
}

public static class LgPrivacy
{
    /// <summary>The settings that make an LG TV collect viewing data or show targeted adverts (sources named per step).</summary>
    public static IReadOnlyList<PrivacyStep> Steps() =>
    [
        new("Live Plus", "Switch off. It recognises what is on screen, including from your boxes over HDMI, for recommendations and adverts (LG uses Alphonso for this).",
            "Settings > All Settings > General > System > Additional Settings > Live Plus", "Which?; Tom's Guide; AppleInsider"),
        new("Advertising", "Switch on Limit Ad Tracking (or Do Not Sell My Personal Information), and reset the advertising ID.",
            "General > System > Additional Settings > Advertisement, or Support > Privacy & Terms on newer models", "Tom's Guide; AppleInsider"),
        new("Home Promotion and Content Recommendation", "Switch both off: they fill the home screen with promoted content based on what you watch.",
            "General > Home Settings (Additional Settings on some models)", "AppleInsider; Which?"),
        new("User Agreements", "Opt out of Viewing Information, Voice Information, Interest-Based and Cross-Device Advertising, and Live Plus where they appear. The TV keeps working.",
            "General > User Agreements, or Support > Privacy & Terms on newer models", "Tom's Guide; All About Cookies"),
        new("Voice recognition", "Switch off if you do not talk to the TV.",
            "General > AI Service > Voice Recognition Settings", "Which?"),
    ];
}

public sealed class LgAppRow(LgAppAdvice advice)
{
    public LgAppAdvice Advice { get; } = advice;
    public string Title => Advice.App.Title;
    public string Id => Advice.App.Id;
    public string Origin => Advice.App.IsSystem ? (Advice.App.Visible ? "Built in" : "Built in · hidden") : "Store app";
    public string VerdictText => Advice.Verdict switch
    {
        LgVerdict.UninstallCandidate => "Uninstall unless used",
        LgVerdict.YourCall => "Your call",
        LgVerdict.AdPart => "Advertising",
        _ => "Part of the TV",
    };
    public Tone VerdictTone => Advice.Verdict switch
    {
        LgVerdict.UninstallCandidate => Tone.Caution,
        LgVerdict.AdPart => Tone.Warning,
        LgVerdict.YourCall => Tone.Info,
        _ => Tone.Good,
    };
}

public enum LgAppFilter { ToDo, OnHomeScreen, Uninstall, Advertising, YourCall, PartOfTv, Everything }

public sealed class LgFilterOption(LgAppFilter filter, string label) : ObservableObject
{
    private int _count;
    public LgAppFilter Filter { get; } = filter;
    public string Label { get; } = label;
    public int Count { get => _count; set => Set(ref _count, value); }
}

/// <summary>LG apps with Doctor Dudu's view of each, like the box's Apps &amp; Services page.</summary>
public sealed class LgAppsPageViewModel : PageViewModel
{
    private readonly List<LgAppRow> _all = [];
    private LgFilterOption _filter;
    private LgAppRow? _selected;
    private string _search = "";

    public LgAppsPageViewModel()
    {
        Filters =
        [
            new(LgAppFilter.ToDo, "To act on"),
            new(LgAppFilter.OnHomeScreen, "On the home screen"),
            new(LgAppFilter.Uninstall, "Uninstall unless used"),
            new(LgAppFilter.Advertising, "Advertising"),
            new(LgAppFilter.YourCall, "Your call"),
            new(LgAppFilter.PartOfTv, "Part of the TV"),
            new(LgAppFilter.Everything, "Everything, incl. hidden"),
        ];
        _filter = Filters[0];
    }

    public RelayCommand? SendToPhoneCommand { get; set; }
    public override string Title => "Apps";
    public override string Subtitle => "Doctor Dudu's view of every app on the TV, from what the TV reports. LG lets you uninstall store apps on the TV itself; built-in parts stay.";

    public ObservableCollection<LgFilterOption> Filters { get; }
    public ObservableCollection<LgAppRow> Rows { get; } = [];
    public LgFilterOption SelectedFilter { get => _filter; set { if (value is not null && Set(ref _filter, value)) Apply(); } }
    public string SearchText { get => _search; set { if (Set(ref _search, value ?? "")) Apply(); } }

    public LgAppRow? SelectedRow
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            OnPropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => _selected is not null;
    public string EmptyText => Rows.Count == 0 ? "Nothing here. Try another filter." : "";

    public void Load(IReadOnlyList<LgAppAdvice> advice)
    {
        var keep = _selected?.Id;
        _all.Clear();
        _all.AddRange(advice.Select(a => new LgAppRow(a)));
        foreach (var f in Filters) f.Count = _all.Count(r => Passes(r, f.Filter));
        Apply();
        SelectedRow = keep is null ? null : _all.FirstOrDefault(r => r.Id == keep);
    }

    public bool ShowApp(string id)
    {
        var row = _all.FirstOrDefault(r => r.Id == id);
        if (row is null) return false;
        _search = "";
        OnPropertyChanged(nameof(SearchText));
        if (!Passes(row, _filter.Filter)) SelectedFilter = Filters.First(f => Passes(row, f.Filter));
        else Apply();
        SelectedRow = row;
        return true;
    }

    private void Apply()
    {
        Rows.Clear();
        foreach (var r in _all.Where(r => Passes(r, _filter.Filter) && (_search.Length == 0
                     || r.Title.Contains(_search, StringComparison.OrdinalIgnoreCase) || r.Id.Contains(_search, StringComparison.OrdinalIgnoreCase))))
            Rows.Add(r);
        OnPropertyChanged(nameof(EmptyText));
    }

    private static bool Passes(LgAppRow r, LgAppFilter f) => f switch
    {
        LgAppFilter.ToDo => r.Advice.Verdict is LgVerdict.UninstallCandidate or LgVerdict.AdPart,
        LgAppFilter.OnHomeScreen => r.Advice.OnHomeScreen,
        LgAppFilter.Uninstall => r.Advice.Verdict == LgVerdict.UninstallCandidate,
        LgAppFilter.Advertising => r.Advice.Verdict == LgVerdict.AdPart,
        LgAppFilter.YourCall => r.Advice.Verdict == LgVerdict.YourCall,
        LgAppFilter.PartOfTv => r.Advice.Verdict == LgVerdict.PartOfWebOs && r.Advice.OnHomeScreen,
        _ => true,
    };
}

/// <summary>The privacy settings to change on the TV, with progress the owner keeps.</summary>
public sealed class LgPrivacyPageViewModel : PageViewModel
{
    public override string Title => "Privacy";
    public override string Subtitle => "LG TVs collect viewing data through several separate settings, so switching off one is not enough. Doctor Dudu cannot read these settings; tick each one when you have changed it.";

    public ObservableCollection<PrivacyStep> Steps { get; } = [];
    public RelayCommand? OpenSettingsCommand { get; set; }
    public RelayCommand? SendToPhoneCommand { get; set; }
    public string Progress => $"{Steps.Count(s => s.IsDone)} of {Steps.Count} done";
    public string AdPartsText { get; private set; } = "";
    public Action<IReadOnlyList<string>>? DoneChanged { get; set; }

    public void Load(IEnumerable<string> done, int adParts)
    {
        Steps.Clear();
        foreach (var s in LgPrivacy.Steps())
        {
            s.IsDone = done.Contains(s.Setting);
            s.ToggleCommand = new RelayCommand(() => s.IsDone = !s.IsDone);
            s.Changed = () =>
            {
                OnPropertyChanged(nameof(Progress));
                DoneChanged?.Invoke(Steps.Where(x => x.IsDone).Select(x => x.Setting).ToList());
            };
            Steps.Add(s);
        }
        AdPartsText = adParts == 0 ? "" : $"This TV has {adParts} parts that look advertising-related (judged by name or Doctor Dudu's list, not by watching them). These settings switch off what LG lets you switch off.";
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(AdPartsText));
    }
}
