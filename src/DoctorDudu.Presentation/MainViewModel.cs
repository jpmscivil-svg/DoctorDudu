using System.Collections.ObjectModel;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Presentation;

public sealed record SectionItem(string Key, string Title, string Glyph);

/// <summary>Root view model. Owns the device list, section navigation and the current device view.</summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    private readonly Dictionary<Guid, DeviceView> _views = new();
    private SectionItem _section;
    private PageViewModel _page;
    private DeviceCardViewModel? _device;
    private string _status = "Starting...";
    private bool _busy;

    public MainViewModel(Workspace workspace)
    {
        _workspace = workspace;
        Sections =
        [
            new("devices", "Devices", ""),
            new("health", "Health", ""),
            new("apps", "Apps & Services", ""),
            new("config", "Configurations", ""),
            new("investigate", "Investigate", ""),
            new("record", "Medical Record", ""),
        ];
        Devices = new ObservableCollection<DeviceCardViewModel>(workspace.Sources.Select(s => new DeviceCardViewModel(s.DeviceId, s.Alias)));
        SelectDeviceCommand = new RelayCommand<DeviceCardViewModel>(d => { if (d is not null) SelectedDevice = d; });
        RescanCommand = new RelayCommand(async () => await RescanAsync());
        DevicesPage = new DevicesPageViewModel(this);
        HealthPage = new HealthPageViewModel();
        AppsPage = new AppsPageViewModel(Decide, row => _ = InvestigateAsync(row));
        SettingsPage = new SettingsPageViewModel();
        InvestigatePage = new InvestigatePageViewModel(workspace);
        RecordPage = new RecordPageViewModel();
        _section = Sections[2];
        _page = AppsPage;
    }

    public string ProductName => "Doctor Dudu";
    public string Tagline => "Diagnose. Optimise. Take control.";
    public bool IsDemo => _workspace.Sources.All(s => s.IsSimulated);
    public string DemoBanner => "DEMO - simulated devices only. This build cannot connect to or change real devices.";
    public string BuildLabel => $"{BuildCapabilities.Stage} · read-only";

    public ObservableCollection<SectionItem> Sections { get; }
    public ObservableCollection<DeviceCardViewModel> Devices { get; }
    public RelayCommand<DeviceCardViewModel> SelectDeviceCommand { get; }
    public RelayCommand RescanCommand { get; }

    public DevicesPageViewModel DevicesPage { get; }
    public HealthPageViewModel HealthPage { get; }
    public AppsPageViewModel AppsPage { get; }
    public SettingsPageViewModel SettingsPage { get; }
    public InvestigatePageViewModel InvestigatePage { get; }
    public RecordPageViewModel RecordPage { get; }

    public SectionItem SelectedSection
    {
        get => _section;
        set
        {
            if (value is null || !Set(ref _section, value)) return;
            CurrentPage = value.Key switch
            {
                "devices" => DevicesPage,
                "health" => HealthPage,
                "config" => SettingsPage,
                "investigate" => InvestigatePage,
                "record" => RecordPage,
                _ => AppsPage,
            };
        }
    }

    public PageViewModel CurrentPage { get => _page; private set => Set(ref _page, value); }

    public DeviceCardViewModel? SelectedDevice
    {
        get => _device;
        set
        {
            if (value is null || !Set(ref _device, value)) return;
            foreach (var d in Devices) d.IsSelected = d == value;
            OnPropertyChanged(nameof(DeviceHeader));
            OnPropertyChanged(nameof(DeviceSubheader));
            if (_views.TryGetValue(value.DeviceId, out var v)) Show(v);
            else _ = RescanAsync();
        }
    }

    public string DeviceHeader => _device?.Alias ?? "No device";
    public string DeviceSubheader => _device is null ? "" : $"{_device.Model} · {_device.Firmware} · {_device.IdentityLabel} · {_device.ConnectionLabel}";

    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }

    public async Task InitializeAsync()
    {
        foreach (var card in Devices)
        {
            var view = await _workspace.ScanAsync(card.DeviceId, CancellationToken.None);
            _views[card.DeviceId] = view;
            card.Update(view);
        }
        SelectedDevice = Devices.FirstOrDefault();
        StatusText = "Ready. Read-only simulation.";
    }

    public async Task RescanAsync()
    {
        if (_device is null || IsBusy) return;
        IsBusy = true;
        StatusText = $"Reading {_device.Alias} (simulated)...";
        try
        {
            var view = await _workspace.ScanAsync(_device.DeviceId, CancellationToken.None);
            _views[_device.DeviceId] = view;
            _device.Update(view);
            Show(view);
            StatusText = $"{_device.Alias} read at {DateTime.Now:HH:mm}. No changes were made.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(DeviceView view, string? keepSelection = null)
    {
        OnPropertyChanged(nameof(DeviceSubheader));
        var d = _workspace.StorageDurability;
        HealthPage.Load(view, $"Journal mode {d.JournalMode.ToUpperInvariant()}, synchronous FULL, foreign keys on - checked when opened.");
        AppsPage.Load(view, keepSelection);
        SettingsPage.Load(view);
        RecordPage.Load(_workspace.Timeline(view.Device.DeviceId));
    }

    private void Decide(AppRowViewModel row, OwnerDecision decision)
    {
        if (_device is null || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        _workspace.SetDecision(view.Device.DeviceId, row.PackageId, decision);
        var refreshed = _workspace.Refresh(view);
        _views[view.Device.DeviceId] = refreshed;
        Show(refreshed, row.PackageId);
        StatusText = decision == OwnerDecision.None
            ? $"Decision cleared for {row.DisplayName}."
            : $"Noted: {decision} for {row.DisplayName}. Nothing was changed on the device.";
    }

    private async Task InvestigateAsync(AppRowViewModel row)
    {
        await InvestigatePage.LoadAsync(row.Item);
        SelectedSection = Sections.First(s => s.Key == "investigate");
    }
}
