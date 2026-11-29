using System.Collections.ObjectModel;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Presentation;

public enum AppFilter { NeedsDecision, All, Candidates, Investigate, Kept, MarkedInvestigate, SwitchedOff, Removed, KeptOutOfBackground, System, InstalledByYou, Unreadable }

public sealed class FilterOption(AppFilter filter, string label) : ObservableObject
{
    private int _count;
    public AppFilter Filter { get; } = filter;
    public string Label { get; } = label;
    public int Count { get => _count; set => Set(ref _count, value); }
}

public sealed class AppDetailViewModel : ObservableObject
{
    private readonly Action<DeviceAction> _change;

    public AppDetailViewModel(AppRowViewModel row, Action<OwnerDecision> decide, Action investigate, Action<DeviceAction>? change = null, Action? openOnTv = null)
    {
        Row = row;
        OpenOnTvCommand = new RelayCommand(() => openOnTv?.Invoke());
        CanOpenOnTv = openOnTv is not null && row.Item.State is { Installed: true };
        _change = change ?? (_ => { });
        KeepCommand = new RelayCommand(() => decide(OwnerDecision.Keep));
        MarkInvestigateCommand = new RelayCommand(() => decide(OwnerDecision.Investigate));
        ClearDecisionCommand = new RelayCommand(() => decide(OwnerDecision.None));
        OpenInvestigationCommand = new RelayCommand(investigate);
    }

    public AppRowViewModel Row { get; }
    private AppItem Item => Row.Item;

    public string Title => Item.DisplayName;
    public string PackageId => Item.PackageId;
    public string Purpose => Item.Entry?.Purpose ?? "Doctor Dudu has no information about what this package does.";
    public string WhatYouLose => Item.Entry?.WhatYouLose ?? "Unknown. That is why changes are blocked for unknown packages.";
    public string Headline => Item.Recommendation.Headline;
    public IReadOnlyList<string> Reasons => Item.Recommendation.Reasons;
    public string EvidenceScope => EvidenceScopeText.Describe(Item.Recommendation.BestEvidenceScope);

    // ---- From research (online look-up) ----
    public bool HasResearch => Item.Research is not null;
    public string ResearchHeadline => Item.Research?.Headline ?? "";
    public string ResearchWhen => Item.Research is { } r ? $"Looked up {r.At.ToLocalTime():d MMM yyyy, HH:mm} · quotes are not checked by Doctor Dudu" : "";
    public IReadOnlyList<WebFindingRow> ResearchQuotes => Item.Research?.Findings.Take(4)
        .Select(f => new WebFindingRow(f.Source, f.Context, f.Quote, f.Url, f.Licence)).ToList() ?? [];
    public string ResearchSources => Item.Research is { } r ? string.Join(" · ", r.Sources.Select(s => $"{s.Source}: {s.Outcome}")) : "";

    public string StateLine => Item.State is { } s
        ? $"{EnabledStateText.Describe(s.EnabledState)} · {(s.IsSystem ? "system package" : "installed by you")} · version {s.VersionName ?? "?"}"
        : $"{ObservationStatusText.Describe(Item.Status)}{(Item.StatusProblem is null ? "" : " - " + Item.StatusProblem)}";

    public IReadOnlyList<EvidenceRow> Evidence => Item.Entry?.Evidence
        .Select(e => new EvidenceRow(e.Claim, EvidenceScopeText.Describe(e.ScopeFor(Item.DeviceModel, Item.DeviceBuild)), Formatting.SourceLine(e), e.Provenance))
        .ToList() ?? [];

    public IReadOnlyList<string> Dependencies =>
        (Item.Entry?.DependsOn.Select(d => $"Depends on {d.PackageId}: {d.Reason}") ?? [])
        .Concat(Item.Entry?.NeededBy.Select(d => $"Needed by {d.PackageId}: {d.Reason}") ?? [])
        .ToList();

    public bool HasDependencies => Dependencies.Count > 0;

    public IReadOnlyList<ActionRow> Actions => Item.Actions
        .Select(a => new ActionRow(
            a.Action switch
            {
                DeviceAction.Disable => "Switch off",
                DeviceAction.Restore => Item.State is { Installed: false } ? "Put back" : "Switch on",
                DeviceAction.KeepOutOfBackground => "Keep out of background",
                DeviceAction.AllowBackground => "Allow in background",
                _ => Item.State is { IsSystem: false } ? "Uninstall" : "Remove",
            },
            a.Reason, a.Available, new RelayCommand(() => { if (a.Available) _change(a.Action); })))
        .ToList();

    /// <summary>Opens the app's own page on the TV (clear cache with the remote). Changes nothing by itself.</summary>
    public RelayCommand OpenOnTvCommand { get; }
    public bool CanOpenOnTv { get; }

    public RelayCommand KeepCommand { get; }
    public RelayCommand MarkInvestigateCommand { get; }
    public RelayCommand ClearDecisionCommand { get; }
    public RelayCommand OpenInvestigationCommand { get; }
}

public sealed class AppsPageViewModel : PageViewModel
{
    private readonly List<AppRowViewModel> _all = [];
    private string _search = "";
    private FilterOption _selectedFilter;
    private AppRowViewModel? _selected;
    private AppDetailViewModel? _detail;
    private readonly Action<AppRowViewModel, OwnerDecision> _decide;
    private readonly Action<AppRowViewModel> _investigate;
    private readonly Action<AppRowViewModel, DeviceAction> _change;

    /// <summary>Set by the main view model: looks up every app still marked Investigate.</summary>
    public RelayCommand? InvestigateAllCommand { get; set; }
    public int InvestigateCount => _all.Count(r => !r.IsSettled && r.Item.Recommendation.Suggestion == SuggestedDecision.Investigate && r.Item.Status == ObservationStatus.Observed);
    public string InvestigateAllText => $"Investigate all ({InvestigateCount})";

    public AppsPageViewModel(Action<AppRowViewModel, OwnerDecision> decide, Action<AppRowViewModel> investigate, Action<AppRowViewModel, DeviceAction>? change = null)
    {
        _decide = decide;
        _investigate = investigate;
        _change = change ?? ((_, _) => { });
        Filters =
        [
            new(AppFilter.NeedsDecision, "Needs your decision"),
            new(AppFilter.All, "All accessible"),
            new(AppFilter.Candidates, "Candidates to switch off"),
            new(AppFilter.Investigate, "Still to investigate"),
            new(AppFilter.Kept, "You chose Keep"),
            new(AppFilter.MarkedInvestigate, "You chose Investigate"),
            new(AppFilter.SwitchedOff, "Switched off"),
            new(AppFilter.Removed, "Removed"),
            new(AppFilter.KeptOutOfBackground, "Kept out of background"),
            new(AppFilter.System, "System"),
            new(AppFilter.InstalledByYou, "Installed by you"),
            new(AppFilter.Unreadable, "Could not be read"),
        ];
        _selectedFilter = Filters[0];
    }

    /// <summary>Opens an app's page on the TV (set by the main view model).</summary>
    public Action<AppRowViewModel>? OpenOnTv { get; set; }

    public override string Title => "Apps & Services";
    public override string Subtitle => "Keep and Investigate are your notes. Switch off, Remove and Put back change the box, only after you confirm.";

    public ObservableCollection<FilterOption> Filters { get; }
    public ObservableCollection<AppRowViewModel> Rows { get; } = [];

    public string SearchText
    {
        get => _search;
        set { if (Set(ref _search, value)) ApplyFilter(); }
    }

    public FilterOption SelectedFilter
    {
        get => _selectedFilter;
        set { if (value is not null && Set(ref _selectedFilter, value)) ApplyFilter(); }
    }

    public AppRowViewModel? SelectedRow
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Detail = value is null ? null : new AppDetailViewModel(value, d => _decide(value, d), () => _investigate(value), a => _change(value, a),
                OpenOnTv is null ? null : () => OpenOnTv(value));
        }
    }

    public AppDetailViewModel? Detail { get => _detail; private set { Set(ref _detail, value); OnPropertyChanged(nameof(HasDetail)); } }
    public bool HasDetail => _detail is not null;
    public string EmptyText => Rows.Count == 0 ? "Nothing here. Try another filter." : "";

    public void Load(DeviceView view, string? keepSelection = null)
    {
        _all.Clear();
        _all.AddRange(view.Apps.Select(a => new AppRowViewModel(a)).OrderBy(r => r.HasLabel ? 0 : 1).ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase));
        foreach (var f in Filters) f.Count = _all.Count(r => Passes(r, f.Filter));
        OnPropertyChanged(nameof(InvestigateCount));
        OnPropertyChanged(nameof(InvestigateAllText));
        ApplyFilter();
        SelectedRow = keepSelection is null ? null : Rows.FirstOrDefault(r => r.PackageId == keepSelection) ?? _all.FirstOrDefault(r => r.PackageId == keepSelection);
    }

    /// <summary>Shows one app: clears the search, switches to a filter that contains it, and selects it.</summary>
    public bool ShowApp(string packageId)
    {
        var row = _all.FirstOrDefault(r => r.PackageId == packageId);
        if (row is null) return false;
        _search = "";
        OnPropertyChanged(nameof(SearchText));
        if (!Passes(row, _selectedFilter.Filter))
            SelectedFilter = Filters.First(f => Passes(row, f.Filter));
        else ApplyFilter();
        SelectedRow = row;
        return true;
    }

    private void ApplyFilter()
    {
        Rows.Clear();
        foreach (var r in _all.Where(r => Passes(r, _selectedFilter.Filter) && r.Matches(_search))) Rows.Add(r);
        OnPropertyChanged(nameof(EmptyText));
    }

    private static bool Passes(AppRowViewModel r, AppFilter f) => f switch
    {
        AppFilter.NeedsDecision => r.NeedsDecision,
        AppFilter.All => true,
        // Suggestion filters show only what is still open; what you already settled lives under Keep / Investigate / Switched off.
        AppFilter.Candidates => !r.IsSettled && r.Item.Recommendation.Suggestion == SuggestedDecision.DisableCandidate,
        AppFilter.Investigate => !r.IsSettled && r.Item.Recommendation.Suggestion == SuggestedDecision.Investigate,
        AppFilter.Kept => r.Item.Decision == OwnerDecision.Keep,
        AppFilter.SwitchedOff => r.Item.State is { Installed: true, EnabledState: EnabledState.DisabledUser },
        AppFilter.Removed => r.Item.State is { Installed: false },
        AppFilter.KeptOutOfBackground => r.Item.BackgroundBlocked == true,
        AppFilter.MarkedInvestigate => r.Item.Decision == OwnerDecision.Investigate,
        AppFilter.System => r.Item.State?.IsSystem == true,
        AppFilter.InstalledByYou => r.Item.State?.IsSystem == false,
        AppFilter.Unreadable => r.Item.Status != ObservationStatus.Observed,
        _ => true,
    };
}
