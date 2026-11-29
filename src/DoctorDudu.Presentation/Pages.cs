using System.Collections.ObjectModel;
using DoctorDudu.Advisory;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Presentation;

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    public abstract string Subtitle { get; }
}

public sealed class DevicesPageViewModel(MainViewModel main) : PageViewModel
{
    public override string Title => "Devices";
    public override string Subtitle => main.IsLive
        ? "Boxes adb can see on this PC. Doctor Dudu only reads them."
        : "Two simulated boxes of the same model. Start Doctor Dudu without --demo to read a real box.";
    public ObservableCollection<DeviceCardViewModel> Devices => main.Devices;
    public RelayCommand<DeviceCardViewModel> SelectCommand => main.SelectDeviceCommand;
    public bool IsLive => main.IsLive;
    public string AddDeviceReason => main.IsLive
        ? "Type the box's IP address (Settings > Network on the box). The TV will ask you to allow debugging the first time."
        : "Demo mode: connecting to real boxes is switched off.";
    public MainViewModel Main => main;
}

public sealed class HealthPageViewModel : PageViewModel
{
    public override string Title => "Health";
    public override string Subtitle => "Facts read from the device, each with its status. There is no overall health score.";
    public ObservableCollection<HealthCard> Cards { get; } = [];

    public void Load(DeviceView v, string storageStatus)
    {
        Cards.Clear();
        var s = v.Snapshot;
        if (s.Memory.Value is { } m)
            Cards.Add(new("Memory available", Formatting.Kb(m.AvailableKb), $"of {Formatting.Kb(m.TotalKb)}. Available memory is not a speed score: Android keeps apps cached on purpose.", "Observed", Tone.Neutral));
        else
            Cards.Add(new("Memory available", "-", "", ObservationStatusText.Describe(s.Memory.Status), Tone.Warning));

        if (s.Storage.Value is { } st)
        {
            var pct = st.SizeKb == 0 ? 0 : st.UsedKb * 100 / st.SizeKb;
            Cards.Add(new("App storage free", Formatting.Kb(st.AvailableKb), $"of {Formatting.Kb(st.SizeKb)} ({pct}% used)", "Observed", pct >= 85 ? Tone.Caution : Tone.Neutral));
        }
        else Cards.Add(new("App storage free", "-", "", ObservationStatusText.Describe(s.Storage.Status), Tone.Warning));

        if (s.Thermal.Status == ObservationStatus.Observed)
        {
            var (value, detail, tone) = Formatting.Thermal(s.Thermal.Value ?? "");
            Cards.Add(new("Thermal status", value, detail, "Observed", tone));
        }
        else Cards.Add(new("Thermal status", "Not available", s.Thermal.Status switch
            {
                ObservationStatus.Unsupported => "This device does not expose a thermal service.",
                ObservationStatus.Denied => "The box refused this read.",
                ObservationStatus.Stale => "The read did not finish. Try Rescan.",
                _ => "The box answered in a format Doctor Dudu does not understand yet.",
            }, ObservationStatusText.Describe(s.Thermal.Status), Tone.Warning));

        Cards.Add(new("Firmware", v.Device.Firmware.Short, v.Device.Firmware.BuildFingerprint, "Observed", Tone.Neutral));
        Cards.Add(new("Identity", $"Tier {v.Device.Tier}", v.IdentityExplanation, v.Device.Tier switch { IdentityTier.A => "Strong", IdentityTier.B => "Good", _ => "Read-only" }, v.Device.Tier == IdentityTier.C ? Tone.Warning : Tone.Neutral));
        var clean = s.Packages.Count(p => p.Status == ObservationStatus.Observed);
        Cards.Add(new("Scan coverage", $"{clean} of {s.Packages.Count} packages", "Packages that could not be read cleanly are shown with their status, never guessed.",
            clean == s.Packages.Count ? "Complete" : "Partial", clean == s.Packages.Count ? Tone.Good : Tone.Caution));
        Cards.Add(v.Device.IsSimulated
            ? new("Connection", "Simulated", "Demo data. Nothing here comes from a real box.", "Demo", Tone.Info)
            : new("Connection", v.Device.Connection == ConnectionKind.Usb ? "USB" : "Network", "Doctor Dudu reads this box, and changes it only when you confirm.", "Live", Tone.Good));
        Cards.Add(new("Medical record storage", "Durable", storageStatus, "Verified", Tone.Good));
    }
}

public sealed class SettingsPageViewModel : PageViewModel
{
    public override string Title => "Configurations";
    public override string Subtitle => "Selected settings, read only. Changing settings is a later stage with its own safety tests.";
    public ObservableCollection<SettingRowViewModel> Rows { get; } = [];

    public void Load(DeviceView v)
    {
        Rows.Clear();
        foreach (var s in v.Snapshot.Settings) Rows.Add(Formatting.Setting(s));
    }
}

public sealed record WebFindingRow(string Source, string Context, string Quote, string Url, string Licence);

public sealed class InvestigatePageViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private string _heading = "Choose an app in Apps & Services, then press Open investigation.";
    private string _mode = "";
    private string _limitation = "";
    private string _packageId = "";
    private string _webStatus = "";
    private bool _busy;
    private AppItem? _item;

    public InvestigatePageViewModel(Workspace workspace)
    {
        _workspace = workspace;
        LookUpCommand = new RelayCommand(async () => await LookUpAsync(), () => CanLookUp);
        ToggleOnlineCommand = new RelayCommand(() => OnlineEnabled = !OnlineEnabled);
    }

    public override string Title => "Investigate";
    public override string Subtitle => "What Doctor Dudu knows, and what reviewed public sources say, with the source of every sentence. Nothing here changes a box.";

    public string Heading { get => _heading; private set => Set(ref _heading, value); }
    public string PackageId { get => _packageId; private set => Set(ref _packageId, value); }
    public string ModeText { get => _mode; private set => Set(ref _mode, value); }
    public string Limitation { get => _limitation; private set => Set(ref _limitation, value); }
    public ObservableCollection<EvidenceRow> Claims { get; } = [];

    /// <summary>Called when the owner switches online research on or off, so the choice can be remembered.</summary>
    public Action<bool>? OnlineChanged { get; set; }

    public bool OnlineEnabled
    {
        get => _workspace.FetchSettings.Enabled;
        set
        {
            if (_workspace.FetchSettings.Enabled == value) return;
            _workspace.FetchSettings.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OnlineStatus));
            OnPropertyChanged(nameof(ToggleText));
            OnPropertyChanged(nameof(CanLookUp));
            LookUpCommand.Refresh();
            OnlineChanged?.Invoke(value);
        }
    }

    public string OnlineStatus => OnlineEnabled ? "On" : "Off";
    public string ToggleText => OnlineEnabled ? "Switch off" : "Switch on";
    public string OnlineExplanation => "When on, Look it up reads only the reviewed sources below and shows short, exact quotes with links. Only the app's id is sent (to Google Play); nothing about your box, your network or your app list ever leaves this PC. Quotes are not checked by Doctor Dudu and never change a recommendation.";
    public IReadOnlyList<AllowedSource> TrustedSources => _workspace.FetchGate.Sources;

    public RelayCommand LookUpCommand { get; }
    public RelayCommand ToggleOnlineCommand { get; }
    public bool CanLookUp => _item is not null && OnlineEnabled && !IsLookingUp;
    public bool IsLookingUp { get => _busy; private set { if (Set(ref _busy, value)) { OnPropertyChanged(nameof(CanLookUp)); LookUpCommand.Refresh(); } } }
    public string WebStatus { get => _webStatus; private set => Set(ref _webStatus, value); }
    public ObservableCollection<WebFindingRow> WebFindings { get; } = [];
    public ObservableCollection<ResearchSourceResult> WebSources { get; } = [];

    public async Task LoadAsync(AppItem item, CancellationToken ct = default)
    {
        _item = item;
        var e = await _workspace.ExplainAsync(item, ct);
        PackageId = item.PackageId;
        Heading = e.Title;
        ModeText = e.Mode == AdvisorMode.CatalogueExplanation ? "Catalogue explanation (offline)" : "Local investigation";
        Limitation = e.Limitation;
        Claims.Clear();
        foreach (var c in e.VerifiedClaims)
        {
            var doc = e.Documents.First(d => d.DocId == c.DocId);
            Claims.Add(new EvidenceRow(c.Text, "Quote checked against source", doc.Title, doc.Provenance));
        }
        WebFindings.Clear();
        WebSources.Clear();
        WebStatus = OnlineEnabled ? "Press Look it up to read the reviewed sources." : "Online research is off.";
        OnPropertyChanged(nameof(CanLookUp));
        LookUpCommand.Refresh();
    }

    public async Task LookUpAsync(CancellationToken ct = default)
    {
        if (_item is null || !OnlineEnabled || IsLookingUp) return;
        IsLookingUp = true;
        WebStatus = "Reading the reviewed sources...";
        try
        {
            var report = await _workspace.ResearchAsync(_item, ct);
            WebFindings.Clear();
            foreach (var f in report.Findings) WebFindings.Add(new WebFindingRow(f.Source, f.Context, f.Quote, f.Url, f.Licence));
            WebSources.Clear();
            foreach (var s in report.Sources) WebSources.Add(s);
            WebStatus = report.Findings.Count == 0
                ? "No reviewed source says anything about this app yet."
                : $"{report.Findings.Count} quote{(report.Findings.Count == 1 ? "" : "s")} found at {report.At.ToLocalTime():HH:mm}. Not checked by Doctor Dudu.";
        }
        finally
        {
            IsLookingUp = false;
        }
    }
}

public sealed class RecordPageViewModel : PageViewModel
{
    public override string Title => "Medical Record";
    public override string Subtitle => "Everything that happened to this device in Doctor Dudu. History cannot be edited.";
    public ObservableCollection<TimelineRow> Events { get; } = [];

    public void Load(IReadOnlyList<Storage.RecordEvent> events)
    {
        Events.Clear();
        foreach (var e in events) Events.Add(Formatting.Timeline(e));
    }
}
