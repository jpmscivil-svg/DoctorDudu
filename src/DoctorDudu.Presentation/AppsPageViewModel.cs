using System.Collections.ObjectModel;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Presentation;

public enum AppFilter { NeedsDecision, All, Candidates, Investigate, Kept, MarkedInvestigate, System, InstalledByYou, Unreadable }

public sealed class FilterOption(AppFilter filter, string label) : ObservableObject
{
    private int _count;
    public AppFilter Filter { get; } = filter;
    public string Label { get; } = label;
    public int Count { get => _count; set => Set(ref _count, value); }
}

public sealed class AppDetailViewModel : ObservableObject
{
    public AppDetailViewModel(AppRowViewModel row, Action<OwnerDecision> decide, Action investigate)
    {
        Row = row;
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
        .Select(a => new ActionRow(a.Action switch { DeviceAction.Disable => "Disable", DeviceAction.Restore => "Restore", _ => "Remove" }, a.Reason))
        .ToList();

    public RelayCommand KeepCommand { get; }
    public RelayCommand MarkInvestigateCommand { get; }
    public RelayCommand ClearDecisionCommand { get; }
    public RelayCommand OpenInvestigationCommand { get; }
    public UnavailableCommand DeviceActionCommand => UnavailableCommand.Instance;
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

    public AppsPageViewModel(Action<AppRowViewModel, OwnerDecision> decide, Action<AppRowViewModel> investigate)
    {
        _decide = decide;
        _investigate = investigate;
        Filters =
        [
            new(AppFilter.NeedsDecision, "Needs your decision"),
            new(AppFilter.All, "All accessible"),
            new(AppFilter.Candidates, "Candidates to switch off"),
            new(AppFilter.Investigate, "Suggested: investigate"),
            new(AppFilter.Kept, "You chose Keep"),
            new(AppFilter.MarkedInvestigate, "You chose Investigate"),
            new(AppFilter.System, "System"),
            new(AppFilter.InstalledByYou, "Installed by you"),
            new(AppFilter.Unreadable, "Could not be read"),
        ];
        _selectedFilter = Filters[0];
    }

    public override string Title => "Apps & Services";
    public override string Subtitle => "Everything this device lets Doctor Dudu see. Keep and Investigate are your notes; they never change the device.";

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
            Detail = value is null ? null : new AppDetailViewModel(value, d => _decide(value, d), () => _investigate(value));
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
        ApplyFilter();
        SelectedRow = keepSelection is null ? null : Rows.FirstOrDefault(r => r.PackageId == keepSelection) ?? _all.FirstOrDefault(r => r.PackageId == keepSelection);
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
        AppFilter.Candidates => r.Item.Recommendation.Suggestion == SuggestedDecision.DisableCandidate,
        AppFilter.Investigate => r.Item.Recommendation.Suggestion == SuggestedDecision.Investigate,
        AppFilter.Kept => r.Item.Decision == OwnerDecision.Keep,
        AppFilter.MarkedInvestigate => r.Item.Decision == OwnerDecision.Investigate,
        AppFilter.System => r.Item.State?.IsSystem == true,
        AppFilter.InstalledByYou => r.Item.State?.IsSystem == false,
        AppFilter.Unreadable => r.Item.Status != ObservationStatus.Observed,
        _ => true,
    };
}
