using System.Collections.ObjectModel;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Presentation;

public sealed record SectionItem(string Key, string Title, string Glyph);

/// <summary>Root view model. Owns the device list, section navigation and the current device view.</summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    private readonly IDeviceDiscovery _discovery;
    private readonly Dictionary<Guid, DeviceView> _views = new();
    private SectionItem _section;
    private PageViewModel _page;
    private DeviceCardViewModel? _device;
    private string _status = "Starting...";
    private bool _busy;

    /// <summary>Asks the owner to confirm a change. Without it (or on No), nothing is changed.</summary>
    public Func<ChangeConfirmation, bool>? ConfirmChange { get; set; }

    /// <summary>Called after each successful scan (the desktop app keeps a local copy of live scans for diagnostics).</summary>
    public Action<DeviceView>? Scanned { get; set; }

    public MainViewModel(Workspace workspace, IDeviceDiscovery? discovery = null, ILgTvConnector? lgTvs = null,
        IEnumerable<string>? lgTvAddresses = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? lgPrivacyDone = null)
    {
        _lg = lgTvs;
        foreach (var a in lgTvAddresses ?? []) if (!_lgCards.Any(c => c.Address == a)) _lgCards.Add(DeviceCardViewModel.ForLgTv(a));
        foreach (var kv in lgPrivacyDone ?? new Dictionary<string, IReadOnlyList<string>>()) _lgPrivacy[kv.Key] = kv.Value.ToList();
        _workspace = workspace;
        _discovery = discovery ?? new FixedDiscovery(workspace.Sources);
        Sections =
        [
            new("devices", "Devices", ""),
            new("health", "Health", ""),
            new("apps", "Apps & Services", ""),
            new("network", "Network", "\uE968"),
            new("config", "Configurations", ""),
            new("investigate", "Investigate", ""),
            new("record", "Medical Record", ""),
        ];
        _boxSections = Sections.ToList();
        _lgSections =
        [
            _boxSections.First(x => x.Key == "devices"),
            _boxSections.First(x => x.Key == "health"),
            new("lgapps", "Apps", _boxSections.First(x => x.Key == "apps").Glyph),
            new("privacy", "Privacy", "\uE72E"),
        ];
        Devices = new ObservableCollection<DeviceCardViewModel>(workspace.Sources.Select(s => new DeviceCardViewModel(s.DeviceId, s.Alias, s.IsSimulated)).Concat(_lgCards));
        AddLgTvCommand = new RelayCommand(async () => await AddLgTvAsync());
        SelectDeviceCommand = new RelayCommand<DeviceCardViewModel>(d => { if (d is not null) SelectedDevice = d; });
        OpenDeviceCommand = new RelayCommand<DeviceCardViewModel>(OpenDevice);
        ToggleChangesCommand = new RelayCommand<DeviceCardViewModel>(c => { if (c is not null) SetChangesAllowed(c, !c.ChangesAllowed); });
        RescanCommand = new RelayCommand(async () => await RescanAsync());
        FindDevicesCommand = new RelayCommand(async () => await FindDevicesAsync());
        ConnectCommand = new RelayCommand(async () => await ConnectAsync());
        EnrolCommand = new RelayCommand<WaitingDevice>(async w =>
        {
            if (w?.EnrolKey is not { } key) return;
            _discovery.Enrol(key);
            await FindDevicesAsync();
        });
        DevicesPage = new DevicesPageViewModel(this);
        HealthPage = new HealthPageViewModel();
        LgAppsPage = new LgAppsPageViewModel { SendToPhoneCommand = new RelayCommand(SendChecklistToPhone) };
        LgPrivacyPage = new LgPrivacyPageViewModel
        {
            OpenSettingsCommand = new RelayCommand(async () => await OpenLgSettingsAsync()),
            SendToPhoneCommand = new RelayCommand(SendChecklistToPhone),
        };
        LgPrivacyPage.DoneChanged = done =>
        {
            if (_device?.Address is not { } addr) return;
            if (LgKey(addr) is not { } key)
            {
                StatusText = "Doctor Dudu keeps this checklist only for a TV it has paired with (and whose certificate it has seen at one address). Use Read TV first.";
                return;
            }
            _lgPrivacy[key] = done.ToList();
            LgPrivacyChanged?.Invoke(key, done);
            if (_lgReports.TryGetValue(addr, out var rep)) ShowLg(rep, keepPage: true);
        };
        NetworkPage = new NetworkPageViewModel(workspace) { RefreshCommand = new RelayCommand(async () => await RefreshNetworkAsync()) };
        AppsPage = new AppsPageViewModel(Decide, row => _ = InvestigateAsync(row), (row, action) => _ = ChangeAsync(row, action));
        AppsPage.InvestigateAllCommand = new RelayCommand(async () => await InvestigateAllAsync());
        HealthPage.CheckForUpdate = CheckForUpdateAsync;
        HealthPage.FreeCaches = FreeCachesAsync;
        AppsPage.OpenOnTv = row => _ = OpenOnTvAsync(row);
        NetworkPage.OpenApp = OpenApp;
        HealthPage.ReadProcesses = ReadProcessesAsync;
        HealthPage.OpenApp = OpenApp;
        HealthPage.OpenLgSoftwareUpdate = OpenLgSoftwareUpdateAsync;
        HealthPage.OpenLgPrivacy = () => SelectedSection = Sections.First(x => x.Key == "privacy");
        SettingsPage = new SettingsPageViewModel();
        InvestigatePage = new InvestigatePageViewModel(workspace);
        RecordPage = new RecordPageViewModel();
        _section = Sections.First(x => x.Key == "apps");
        _page = AppsPage;
    }

    public string ProductName => "Doctor Dudu";
    public string Tagline => "Diagnose. Optimise. Take control.";
    public bool IsLive => _discovery.IsLive;
    public bool IsDemo => !_discovery.IsLive;
    public string DemoBanner => _device?.IsLgTv == true
        ? "LIVE - Doctor Dudu reads this TV over LG's own remote-app connection. It changes nothing on the TV."
        : IsLive
        ? "LIVE - Doctor Dudu reads your box over adb. It changes nothing unless you confirm, and every change can be undone."
        : "DEMO - simulated devices only. Nothing here comes from or goes to a real device.";
    public string ChangePolicyText => IsLive ? "Changes only after you confirm · switch-offs and removals can be put back" : "Demo · nothing here can be changed";
    public string BuildLabel => IsLive ? $"{BuildCapabilities.Stage} · live" : $"{BuildCapabilities.Stage} · demo";

    public ObservableCollection<SectionItem> Sections { get; }
    public ObservableCollection<DeviceCardViewModel> Devices { get; }
    public RelayCommand<DeviceCardViewModel> SelectDeviceCommand { get; }
    /// <summary>From the Devices page (Open, or a double-click on the card): select the device and go to its Health.</summary>
    public RelayCommand<DeviceCardViewModel> OpenDeviceCommand { get; }
    public RelayCommand<DeviceCardViewModel> ToggleChangesCommand { get; }

    /// <summary>
    /// Allows or stops changes on one box (DD-065). Allowing asks first, defaulting to No, and reminds the owner to
    /// check it is the box in front of them. Read-only never needs asking. Returns whether changes are now allowed.
    /// </summary>
    public bool SetChangesAllowed(DeviceCardViewModel card, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (allowed && !card.CanAllowChanges) { StatusText = "Doctor Dudu cannot confirm this box's identity, so it stays read-only."; return false; }
        if (allowed)
        {
            var ask = new ChangeConfirmation($"Allow changes on {card.AliasText}?",
                $"Check that {card.AliasText} ({card.Model}) is the box in front of you. Doctor Dudu will then offer switch off and switch on for it, " +
                "and still asks you before every single change. Your other boxes stay read-only.\n\nRemoving built-in apps, background limits and freeing all caches stay held back in this version.", true);
            if (ConfirmChange is null || !ConfirmChange(ask)) { StatusText = "Still read-only. Nothing was changed."; return false; }
        }
        _workspace.Permissions.Set(card.DeviceId, allowed);
        card.ChangesAllowed = allowed;
        if (_views.TryGetValue(card.DeviceId, out var view))
        {
            _views[card.DeviceId] = _workspace.Refresh(view);
            if (IsShowing(card.DeviceId)) Show(_views[card.DeviceId], AppsPage.SelectedRow?.PackageId);
        }
        StatusText = allowed ? $"Changes allowed on {card.AliasText}. Each change still asks you first." : $"{card.AliasText} is read-only.";
        return allowed;
    }

    private void OpenDevice(DeviceCardViewModel? d)
    {
        if (d is null) return;
        SelectedDevice = d;
        SelectedSection = Sections.First(x => x.Key == "health");
    }
    public RelayCommand RescanCommand { get; }
    public RelayCommand FindDevicesCommand { get; }
    public RelayCommand ConnectCommand { get; }
    /// <summary>Adds a listed box the owner wants read (it was not read before this).</summary>
    public RelayCommand<WaitingDevice> EnrolCommand { get; }
    /// <summary>Box addresses the owner typed before; reconnected at start (Doctor Dudu's own adb server starts empty).</summary>
    public IReadOnlyList<string> ReconnectAddresses { get; set; } = [];
    /// <summary>Called when the owner connects a box by address (the desktop app remembers it).</summary>
    public Action<string>? AddressAdded { get; set; }

    private string _connectAddress = "";
    private string _connectResult = "";
    private string _discoveryProblem = "";
    public string ConnectAddress { get => _connectAddress; set => Set(ref _connectAddress, value ?? ""); }
    public string ConnectResult { get => _connectResult; private set => Set(ref _connectResult, value); }
    public string DiscoveryProblem { get => _discoveryProblem; private set => Set(ref _discoveryProblem, value); }
    public ObservableCollection<WaitingDevice> Waiting { get; } = [];

    public DevicesPageViewModel DevicesPage { get; }
    public HealthPageViewModel HealthPage { get; }
    public NetworkPageViewModel NetworkPage { get; }
    public LgAppsPageViewModel LgAppsPage { get; }
    public LgPrivacyPageViewModel LgPrivacyPage { get; }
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
                "network" => NetworkPage,
                "lgapps" => LgAppsPage,
                "privacy" => LgPrivacyPage,
                "config" => SettingsPage,
                "investigate" => InvestigatePage,
                "record" => RecordPage,
                _ => AppsPage,
            };
            // Network use is read when this page is first opened, not on every scan.
            if (value.Key == "network" && _device is { IsLgTv: false } d && _views.TryGetValue(d.DeviceId, out var v) && v.Snapshot.Network is null)
                _ = RefreshNetworkAsync();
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
            OnPropertyChanged(nameof(DemoBanner));
            UseSectionsFor(value.Kind);
            if (value.IsLgTv)
            {
                if (_lgReports.TryGetValue(value.Address!, out var r)) ShowLg(r);
                else _ = RescanAsync();
                return;
            }
            if (_views.TryGetValue(value.DeviceId, out var v)) Show(v);
            else _ = RescanAsync();
        }
    }

    public string DeviceHeader => _device?.AliasText ?? "No device";
    public string DeviceSubheader => _device is null ? "" : $"{_device.Model} · {_device.Firmware} · {_device.IdentityLabel} · {_device.ConnectionLabel}";

    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }

    public async Task InitializeAsync()
    {
        if (!IsLive)
        {
            foreach (var card in Devices)
            {
                var view = await _workspace.ScanAsync(card.DeviceId, CancellationToken.None);
                _views[card.DeviceId] = view;
                card.Update(view);
            }
            SelectedDevice = Devices.FirstOrDefault();
            StatusText = "Ready. Read-only simulation.";
            return;
        }
        foreach (var a in ReconnectAddresses)
        {
            try { await _discovery.ConnectAsync(a, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* shown by discovery */ }
        }
        await FindDevicesAsync();
    }

    /// <summary>Live mode: asks adb which boxes are attached. Boxes that are not ready are listed with the reason.</summary>
    public async Task FindDevicesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusText = "Looking for boxes...";
        DiscoveryResult result;
        try
        {
            result = await _discovery.DiscoverAsync(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
        }
        _workspace.SetSources(result.Sources);
        var previous = _device?.DeviceId;
        Devices.Clear();
        foreach (var s in result.Sources)
        {
            var card = new DeviceCardViewModel(s.DeviceId, s.Alias, s.IsSimulated) { ChangesAllowed = _workspace.Permissions.Allows(s.DeviceId) };
            if (_views.TryGetValue(s.DeviceId, out var v)) card.Update(v);
            Devices.Add(card);
        }
        foreach (var lg in _lgCards) Devices.Add(lg);
        Waiting.Clear();
        foreach (var w in result.Waiting) Waiting.Add(w);
        DiscoveryProblem = result.Problem ?? "";
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasWaiting));

        // Status first: selecting a device starts its scan, which then reports its own progress.
        var boxes = Devices.Count(d => !d.IsLgTv);
        StatusText = result.Problem ?? (boxes == 0
            ? (Waiting.Count > 0 ? "A box is waiting for approval on the TV." : "No box found yet. Type its IP address on the Devices page.")
            : $"Found {boxes} box{(boxes == 1 ? "" : "es")}.");
        _device = null;
        var pick = Devices.FirstOrDefault(d => d.DeviceId == previous) ?? Devices.FirstOrDefault();
        if (pick is not null) SelectedDevice = pick;
        else
        {
            OnPropertyChanged(nameof(DeviceHeader));
            OnPropertyChanged(nameof(DeviceSubheader));
            SelectedSection = Sections[0];
        }
    }

    public async Task ConnectAsync()
    {
        if (!IsLive || IsBusy || string.IsNullOrWhiteSpace(ConnectAddress)) return;
        IsBusy = true;
        try
        {
            ConnectResult = "Connecting...";
            ConnectResult = await _discovery.ConnectAsync(ConnectAddress, CancellationToken.None);
            if (ConnectResult.StartsWith("connected", StringComparison.OrdinalIgnoreCase) || ConnectResult.StartsWith("already connected", StringComparison.OrdinalIgnoreCase))
                AddressAdded?.Invoke(ConnectAddress.Trim());
        }
        finally
        {
            IsBusy = false;
        }
        await FindDevicesAsync();
    }

    public bool HasDevices => Devices.Count > 0;
    public bool HasWaiting => Waiting.Count > 0;

    /// <summary>True when the device with this id is the one on screen now (the owner may switch while a read runs).</summary>
    private bool IsShowing(Guid deviceId) => _device?.DeviceId == deviceId;

    /// <summary>Called with click-to-shown time after each scan (the desktop app logs it; the benchmark collects it) (DD-099).</summary>
    public Action<TimeSpan>? ScanShown { get; set; }

    public async Task RescanAsync()
    {
        var clicked = System.Diagnostics.Stopwatch.GetTimestamp();
        // The card is captured: the owner may select another device while this read runs, and the result
        // must land on the device that was read, never on whichever one is selected when it finishes.
        var card = _device;
        if (card is null || IsBusy) return;
        if (card.IsLgTv) { await ReadLgAsync(card); return; }
        IsBusy = true;
        StatusText = IsLive ? $"Reading {card.Alias}... a real box can take a minute. Nothing is changed." : $"Reading {card.Alias} (simulated)...";
        try
        {
            var view = await _workspace.ScanAsync(card.DeviceId, CancellationToken.None);
            _views[card.DeviceId] = view;
            card.Update(view);
            Scanned?.Invoke(view);
            if (IsShowing(card.DeviceId))
            {
                Show(view);
                OnPropertyChanged(nameof(DeviceSubheader));
            }
            ScanShown?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(clicked));
            StatusText = view.FirmwareChanged is { } fc
                ? $"{card.Alias} has new firmware ({FirmwareChange.BuildPart(fc.ToFingerprint)}). Every app was re-read" + (fc.Undone.Count == 0 ? "; your switch-offs and removals are still in place." : $"; {fc.Undone.Count} app(s) you switched off or removed are back - see Health > Firmware.")
                : $"{card.Alias} read at {DateTime.Now:HH:mm}. No changes were made.";
        }
        catch (InvalidOperationException)
        {
            StatusText = "That box is no longer listed. Use Find boxes on the Devices page.";
        }
        finally
        {
            IsBusy = false;
        }
        await ReadSelectedIfUnreadAsync();
    }

    /// <summary>If the owner selected a device while another was being read, read that one now.</summary>
    private async Task ReadSelectedIfUnreadAsync()
    {
        var now = _device;
        if (now is null || IsBusy) return;
        var unread = now.IsLgTv ? !_lgReports.ContainsKey(now.Address!) : !_views.ContainsKey(now.DeviceId);
        if (unread) await RescanAsync();
    }

    private readonly HashSet<Guid> _processReads = [];

    /// <summary>
    /// Per-app memory for the Memory panel: one read per box at a time (repeat clicks do nothing), and the result
    /// is merged into the box's current view only if that view is still the same scan (DD-099).
    /// </summary>
    private async Task ReadProcessesAsync()
    {
        if (_device is null || _device.IsLgTv || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        var id = view.Device.DeviceId;
        if (!_processReads.Add(id)) return;
        StatusText = "Reading which apps use memory...";
        try
        {
            var updated = await _workspace.ReadMemoryByProcessAsync(view, CancellationToken.None);
            if (!_views.TryGetValue(id, out var current) || current.Snapshot.TakenAt != view.Snapshot.TakenAt) return; // rescanned meanwhile
            var merged = current with { Snapshot = current.Snapshot with { MemoryByProcess = updated.Snapshot.MemoryByProcess } };
            _views[id] = merged;
            if (IsShowing(id)) Show(merged, AppsPage.SelectedRow?.PackageId);
            StatusText = $"Memory use read at {DateTime.Now:HH:mm}. Nothing was changed.";
        }
        catch (InvalidOperationException ex) { StatusText = ex.Message; }
        finally { _processReads.Remove(id); }
    }

    /// <summary>For the benchmark: per-app memory read for the selected box, timed by the caller.</summary>
    public Task ReadMemoryPanelAsync() => ReadProcessesAsync();

    private async Task RefreshNetworkAsync()
    {
        if (_device is null || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        IsBusy = true;
        StatusText = "Reading network use...";
        try
        {
            var updated = await _workspace.ReadNetworkAsync(view, CancellationToken.None);
            _views[view.Device.DeviceId] = updated;
            if (IsShowing(view.Device.DeviceId)) NetworkPage.Load(updated);
            StatusText = $"Network use read at {DateTime.Now:HH:mm}. Nothing was changed.";
        }
        catch (InvalidOperationException ex) { StatusText = ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>Opening a screen on the TV is navigation, not a read: it can interrupt what is playing, so it is asked first (DD-092).</summary>
    private bool ConfirmNavigation(string what) =>
        !NavigationEnabled ? false
        : ConfirmChange?.Invoke(new ChangeConfirmation($"Open {what} on the TV?",
            $"This opens {what} on {_device?.Alias} and may interrupt whatever is playing. It changes no setting by itself.", false)) == true;

    /// <summary>False in the strict read-only build: no screen is ever opened on a box or TV.</summary>
    public bool NavigationEnabled { get; set; } = true;

    private async Task OpenOnTvAsync(AppRowViewModel row)
    {
        if (_device is null || IsBusy || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        if (!ConfirmNavigation(row.DisplayName + "'s page")) { StatusText = "Nothing was opened."; return; }
        IsBusy = true;
        StatusText = $"Opening {row.DisplayName} on the TV...";
        try { StatusText = await _workspace.OpenAppInfoAsync(view, row.PackageId, CancellationToken.None); }
        finally { IsBusy = false; }
    }

    private async Task FreeCachesAsync()
    {
        if (_device is null || IsBusy || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        var cache = view.Snapshot.StorageBreakdown?.Value?.AppCacheBytes;
        var ask = new ChangeConfirmation("Free up app cache?",
            $"On {_device.Alias}, Android will delete every app's cache{(cache is { } c ? $" (about {Formatting.Bytes(c)} at its last count)" : "")}.\n\n" +
            "Caches are temporary files apps rebuild as you use them: apps may open a little slower the first time. No app data, settings or sign-ins are deleted.", false);
        if (ConfirmChange is null || !ConfirmChange(ask)) { StatusText = "Nothing was changed."; return; }
        IsBusy = true;
        StatusText = "Freeing app cache...";
        try
        {
            StatusText = await _workspace.FreeAppCachesAsync(view, CancellationToken.None);
            RecordPage.Load(_workspace.Timeline(view.Device.DeviceId));
        }
        finally { IsBusy = false; }
    }

    private async Task CheckForUpdateAsync()
    {
        if (_device is null || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        if (!ConfirmNavigation("System update")) { StatusText = "Nothing was opened."; return; }
        IsBusy = true;
        StatusText = "Opening System update on the TV...";
        try { StatusText = await _workspace.OpenUpdateScreenAsync(view, CancellationToken.None); }
        finally { IsBusy = false; }
    }

    // ---------------- LG TVs ----------------

    private readonly ILgTvConnector? _lg;
    private readonly List<DeviceCardViewModel> _lgCards = [];
    private readonly Dictionary<string, LgTvReport> _lgReports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _lgPrivacy = new(StringComparer.Ordinal);

    /// <summary>
    /// The TV's checklist key: its pairing's record id, bound to its pinned certificate (DD-112). Null before the TV is
    /// paired, or when its certificate is seen at two addresses: then nothing is kept, and nothing is ever kept or
    /// inherited under an address.
    /// </summary>
    private string? LgKey(string address) => _lg?.RecordKey(address);

    private List<string> LgDone(string address) => LgKey(address) is { } key && _lgPrivacy.TryGetValue(key, out var d) ? d : [];
    private readonly List<SectionItem> _boxSections;
    private readonly List<SectionItem> _lgSections;
    private string _lgAddress = "";
    private string _lgAddResult = "";

    /// <summary>Called when the list of LG TVs changes (the desktop app remembers the addresses).</summary>
    public Action<IReadOnlyList<string>>? LgTvsChanged { get; set; }
    /// <summary>Called when the owner ticks a privacy step (the desktop app remembers it per TV address).</summary>
    public Action<string, IReadOnlyList<string>>? LgPrivacyChanged { get; set; }

    public RelayCommand AddLgTvCommand { get; }

    /// <summary>Saves a file where the owner's phone can open it (the desktop app writes to the folders that sync to the phone). Returns a message.</summary>
    public Func<string, string, string>? SaveForPhone { get; set; }

    /// <summary>Makes the TV's checklist and saves it for the phone.</summary>
    public void SendChecklistToPhone()
    {
        if (_device?.Address is not { } a || !_lgReports.TryGetValue(a, out var r)) { StatusText = "Read the TV first."; return; }
        if (SaveForPhone is null) { StatusText = "Demo: on your PC this saves the checklist to the folders that sync to your phone."; return; }
        var done = LgDone(a);
        StatusText = SaveForPhone(PhoneChecklist.FileName(r), PhoneChecklist.ForLgTv(r, LgAdvisor.AdviseAll(r.Apps), done));
    }
    public bool CanAddLgTv => _lg is not null;
    public string LgAddress { get => _lgAddress; set => Set(ref _lgAddress, value ?? ""); }
    public string LgAddResult { get => _lgAddResult; private set => Set(ref _lgAddResult, value); }

    /// <summary>The sidebar shows only what the selected kind of device has.</summary>
    private void UseSectionsFor(DeviceKind kind)
    {
        var wanted = kind == DeviceKind.LgTv ? _lgSections : _boxSections;
        if (Sections.SequenceEqual(wanted)) return;
        var key = _section?.Key;
        Sections.Clear();
        foreach (var x in wanted) Sections.Add(x);
        var mapped = key switch { "apps" when kind == DeviceKind.LgTv => "lgapps", "lgapps" when kind != DeviceKind.LgTv => "apps", _ => key };
        _section = null!;
        SelectedSection = Sections.FirstOrDefault(x => x.Key == mapped) ?? Sections.First(x => x.Key == "health");
    }

    private void OpenApp(string id)
    {
        if (_device?.IsLgTv == true)
        {
            SelectedSection = Sections.First(x => x.Key == "lgapps");
            LgAppsPage.ShowApp(id);
            return;
        }
        SelectedSection = Sections.First(x => x.Key == "apps");
        AppsPage.ShowApp(id);
    }

    public async Task AddLgTvAsync()
    {
        if (_lg is null || IsBusy) return;
        var address = LgAddress.Trim();
        if (address.Length == 0) return;
        var card = _lgCards.FirstOrDefault(c => c.Address == address);
        if (card is null)
        {
            card = DeviceCardViewModel.ForLgTv(address);
            _lgCards.Add(card);
            Devices.Add(card);
            OnPropertyChanged(nameof(HasDevices));
        }
        LgAddResult = "Reading the TV... if it asks, choose Accept with the remote.";
        SelectedDevice = card;
        SelectedSection = Sections.First(x => x.Key == "health");
        if (_lgReports.ContainsKey(address)) await ReadLgAsync(card);
    }

    private async Task ReadLgAsync(DeviceCardViewModel card)
    {
        if (_lg is null || card.Address is not { } address) return;
        IsBusy = true;
        try
        {
            var progress = new Progress<string>(m => StatusText = m);
            var report = await _lg.ReadAsync(address, progress, CancellationToken.None);
            _lgReports[address] = report;
            card.UpdateLg(report);
            LgTvsChanged?.Invoke(_lgCards.Select(c => c.Address!).ToList());
            if (_device == card) ShowLg(report);
            OnPropertyChanged(nameof(DeviceHeader));
            OnPropertyChanged(nameof(DeviceSubheader));
            StatusText = $"{card.AliasText} read at {report.ReadAt.ToLocalTime():HH:mm}. Nothing on the TV was changed.";
            LgAddResult = "";
        }
        catch (LgTvConnectionException ex)
        {
            StatusText = ex.Message;
            LgAddResult = ex.Message;
            if (_device == card) SelectedSection = Sections.First(x => x.Key == "devices");
        }
        finally
        {
            IsBusy = false;
        }
        if (_device != card) await ReadSelectedIfUnreadAsync();
    }

    private void ShowLg(LgTvReport report, bool keepPage = false)
    {
        var advice = LgAdvisor.AdviseAll(report.Apps);
        var done = LgDone(report.Address);
        var steps = LgPrivacy.Steps().Count;
        HealthPage.LoadLg(report, advice, done.Count(x => LgPrivacy.Steps().Any(s => s.Setting == x)), steps);
        LgAppsPage.Load(advice);
        if (!keepPage) LgPrivacyPage.Load(done, advice.Count(a => a.Verdict == LgVerdict.AdPart));
    }

    private async Task OpenLgSettingsAsync()
    {
        if (_lg is null || _device?.Address is not { } a) return;
        if (!ConfirmNavigation("Settings")) { StatusText = "Nothing was opened."; return; }
        StatusText = await _lg.OpenSettingsAsync(a, CancellationToken.None);
    }

    private async Task OpenLgSoftwareUpdateAsync()
    {
        if (_lg is null || _device?.Address is not { } a) return;
        if (!ConfirmNavigation("Software Update")) { StatusText = "Nothing was opened."; return; }
        StatusText = await _lg.OpenSoftwareUpdateAsync(a, CancellationToken.None);
    }

    private void Show(DeviceView view, string? keepSelection = null)
    {
        OnPropertyChanged(nameof(DeviceSubheader));
        var d = _workspace.StorageDurability;
        HealthPage.Load(view, $"Journal mode {d.JournalMode.ToUpperInvariant()}, synchronous FULL, foreign keys on - checked when opened.", _workspace.Catalogue);
        AppsPage.Load(view, keepSelection);
        NetworkPage.Load(view);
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

    public async Task ChangeAsync(AppRowViewModel row, DeviceAction action)
    {
        if (_device is null || IsBusy || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        // Never ask about a change the policy does not offer (the executor checks again with fresh reads).
        if (row.Item.Actions.FirstOrDefault(a => a.Action == action) is not { Available: true })
        {
            StatusText = row.Item.Actions.FirstOrDefault(a => a.Action == action)?.Reason ?? "That change is not offered.";
            return;
        }
        // The exact plan first (DD-105): the question describes what this plan will do, not what the row showed earlier.
        var (approval, refusal) = _workspace.RequestApproval(view, row.PackageId, action);
        if (approval is null) { StatusText = refusal; return; }
        var entry = row.Item.Entry;
        var label = row.DisplayName;
        var system = row.Item.State?.IsSystem ?? true;
        var question = action switch
        {
            DeviceAction.Disable => new ChangeConfirmation($"Switch off {label}?",
                $"On {_device.Alias}, {label} will be switched off.\n\nWhat you lose: {entry?.WhatYouLose ?? "not known"}\n\n" +
                $"Doctor Dudu's view: {row.Item.Recommendation.Headline}.\n\nNothing is deleted. You can switch it back on from Doctor Dudu later; its exact current state is restored only while the box keeps this firmware.\n\n" +
                (system
                    ? "Note: for some built-in apps the TV's own Settings has no Enable button, so you may not be able to switch it back on with the remote alone. Doctor Dudu (or a command from the PC) can."
                    : "Note: for apps you installed, the TV's own Settings shows only Uninstall, so you may not be able to switch it back on with the remote alone. Doctor Dudu (or a command from the PC) can."),
                entry?.Risk == RiskTier.Caution || row.Item.Recommendation.Suggestion != SuggestedDecision.DisableCandidate),
            DeviceAction.Remove when system => new ChangeConfirmation($"Remove {label}?",
                $"On {_device.Alias}, {label} will be removed for your user, and ITS DATA ON THE BOX WILL BE DELETED.\n\n" +
                $"What you lose: {entry?.WhatYouLose ?? "not known"}\n\nDoctor Dudu's view: {row.Item.Recommendation.Headline}.\n\n" +
                "The app itself stays in the box's system software, so Doctor Dudu can put it back later from the Removed filter, but fresh, without its old data. " +
                "Switch off does the same job without deleting anything.", true),
            DeviceAction.KeepOutOfBackground => new ChangeConfirmation($"Keep {label} out of the background?",
                $"On {_device.Alias}, Android will be told not to run {label} in the background. If it is running now, it keeps running until Android or you close it.\n\n" +
                "Afterwards it may miss notifications, updates or recordings until you open it. Nothing is deleted, and you can allow it again from Doctor Dudu at any time.",
                row.Item.State?.IsSystem ?? true),
            DeviceAction.AllowBackground => new ChangeConfirmation($"Allow {label} in the background?",
                $"On {_device.Alias}, {label} will be allowed to run in the background again, as before.", false),
            DeviceAction.Remove => new ChangeConfirmation($"Uninstall {label}?",
                $"On {_device.Alias}, {label} (an app you installed) will be uninstalled, WITH ITS DATA.\n\n" +
                "Doctor Dudu cannot put it back: to get it again, reinstall it from the Play Store.", true),
            _ when row.Item.State is { Installed: false } => new ChangeConfirmation($"Put {label} back?",
                $"On {_device.Alias}, {label} will be put back. It comes back fresh, without the data it had before.", false),
            // Honest about what "back on" means (DD-088): the recorded state only when it is known on this firmware.
            _ when approval.ExactRestore => new ChangeConfirmation($"Switch {label} back on?",
                $"On {_device.Alias}, {label} will be switched back on, to the state Doctor Dudu recorded before switching it off on this firmware.\n\n" +
                "The app's settings are as it left them; anything it was doing when switched off is not restored.", false),
            _ => new ChangeConfirmation($"Switch {label} on (Android's default)?",
                $"On {_device.Alias}, {label} will be switched on to Android's default state. Doctor Dudu has no confirmed record of its earlier state " +
                "on this firmware, so this is not a restore of how it was before.", false),
        };
        // Saying No (or closing the question) revokes the plan; Yes confirms exactly this plan, once (DD-082/105).
        if (ConfirmChange is null || !ConfirmChange(question))
        {
            _workspace.Revoke(approval);
            StatusText = "Nothing was changed.";
            return;
        }
        if (!_workspace.Confirm(approval))
        {
            StatusText = "Nothing was changed: something changed while the question was open (a scan, a decision, or the box). Try again.";
            return;
        }

        IsBusy = true;
        StatusText = action switch
        {
            DeviceAction.Disable => $"Switching off {label} on {_device.Alias}...",
            DeviceAction.Remove => $"Removing {label} from {_device.Alias}...",
            DeviceAction.KeepOutOfBackground => $"Keeping {label} out of the background...",
            DeviceAction.AllowBackground => $"Allowing {label} in the background...",
            _ => $"Putting {label} back...",
        };
        try
        {
            var result = await _workspace.ApplyChangeAsync(view, approval, CancellationToken.None);
            _views[view.Device.DeviceId] = result.View;
            if (IsShowing(view.Device.DeviceId)) Show(result.View, row.PackageId);
            StatusText = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Looks up every app still marked Investigate, then shows each result in place with a new suggestion.
    /// If online research is off, asks first (only app ids are sent; nothing about the box).
    /// </summary>
    public async Task InvestigateAllAsync()
    {
        if (_device is null || IsBusy || !_views.TryGetValue(_device.DeviceId, out var view)) return;
        // The exact list that will be sent, minted now; the run uses this list and nothing else (DD-096).
        var plan = _workspace.PlanResearch(view);
        var count = plan.Targets.Count;
        if (count == 0) { StatusText = "Nothing left to investigate."; return; }
        var sample = string.Join(", ", plan.Targets.Take(4)) + (count > 4 ? $" and {count - 4} more" : "");
        var question = new ChangeConfirmation($"Look up {count} apps online?",
            $"Doctor Dudu will send {count} app ids ({sample}), one request each, to Google Play, and read the public TV Slim and CleanYourTV lists " +
            $"for your box model from GitHub ({string.Join(", ", plan.Hosts)}).\n\n" +
            "Those sites see your home's public internet address, which apps you asked about (part of what is on your box), and from the file names, " +
            "which model of box you have. Nothing else is sent: no serial number, identity, home-network address or logs. Nothing on the box is changed." +
            (InvestigatePage.OnlineEnabled ? "" : "\n\nThis also switches online research on."), false);
        if (ConfirmChange is null || !ConfirmChange(question)) { StatusText = "Nothing was looked up."; return; }
        if (!InvestigatePage.OnlineEnabled) InvestigatePage.OnlineEnabled = true;

        IsBusy = true;
        var before = view.Apps.Where(a => a.Recommendation.Suggestion == SuggestedDecision.Investigate).Select(a => a.PackageId).ToHashSet();
        try
        {
            var progress = new Progress<(int Done, int Total, string PackageId)>(p =>
                StatusText = p.Done < p.Total ? $"Looking up {p.Done + 1} of {p.Total}: {p.PackageId}..." : "Finishing...");
            var updated = await _workspace.ResearchAllAsync(view, plan, progress, CancellationToken.None);
            _views[updated.Device.DeviceId] = updated;
            if (IsShowing(updated.Device.DeviceId)) Show(updated, AppsPage.SelectedRow?.PackageId);
            var moved = updated.Apps.Where(a => before.Contains(a.PackageId)).ToList();
            var keep = moved.Count(a => a.Recommendation.Suggestion == SuggestedDecision.Keep);
            var off = moved.Count(a => a.Recommendation.Suggestion == SuggestedDecision.DisableCandidate);
            var still = moved.Count(a => a.Recommendation.Suggestion == SuggestedDecision.Investigate);
            StatusText = $"Researched {moved.Count} apps: {keep} now Keep, {off} now candidates to switch off, {still} still unclear. Nothing was changed on the box.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InvestigateAsync(AppRowViewModel row)
    {
        await InvestigatePage.LoadAsync(row.Item);
        SelectedSection = Sections.First(s => s.Key == "investigate");
    }
}

/// <summary>Used when no discovery is supplied: the workspace's own (simulated) sources.</summary>
internal sealed class FixedDiscovery(IReadOnlyList<IDeviceSource> sources) : IDeviceDiscovery
{
    public bool IsLive => false;
    public Task<DiscoveryResult> DiscoverAsync(CancellationToken ct) => Task.FromResult(new DiscoveryResult(sources, [], null));
    public Task<string> ConnectAsync(string address, CancellationToken ct) => Task.FromResult("Demo mode cannot connect to real devices.");
}
