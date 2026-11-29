using System.Collections.ObjectModel;
using DoctorDudu.Application;

namespace DoctorDudu.Presentation;

public sealed record LgAppRow(string Title, string Id, string Kind, string Version, Tone KindTone);

/// <summary>One privacy setting to check on the TV, with where it is and who says so.</summary>
public sealed record PrivacyStep(string Setting, string What, string Where, string Sources);

/// <summary>LG TVs: read-only health and privacy check over LG's own remote-control connection.</summary>
public sealed class LgTvPageViewModel : PageViewModel
{
    private readonly ILgTvConnector? _connector;
    private string _address;
    private string _status = "";
    private bool _busy;
    private LgTvReport? _report;

    public LgTvPageViewModel(ILgTvConnector? connector, string? lastAddress = null)
    {
        _connector = connector;
        _address = lastAddress ?? "";
        ReadCommand = new RelayCommand(async () => await ReadAsync(), () => !_busy);
        OpenSettingsCommand = new RelayCommand(async () => await OpenSettingsAsync(), () => !_busy && _report is not null);
        _status = connector is null ? "Demo mode: LG TVs can only be read in live mode." : "";
    }

    public override string Title => "LG TVs";
    public override string Subtitle => "Read only, over LG's own remote-app connection: model, software, apps, and the privacy settings worth switching off. Nothing on the TV is changed.";

    public RelayCommand ReadCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public Action<string>? AddressChanged { get; set; }

    public string Address { get => _address; set => Set(ref _address, value ?? ""); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool HasReport => _report is not null;
    public ObservableCollection<DetailRow> Facts { get; } = [];
    public ObservableCollection<LgAppRow> Apps { get; } = [];
    public string AppsHeading => _report is null ? "" :
        $"APPS ({_report.Apps.Count}: {_report.Apps.Count(a => !a.IsSystem)} you installed, {_report.Apps.Count(a => a.IsSystem && a.Removable)} built-in you can remove, {_report.Apps.Count(a => a.IsSystem && !a.Removable)} built-in LG keeps)";
    public string Problems => _report is null ? "" : string.Join(" ", _report.Problems);

    public string PrivacyIntro => "LG TVs collect viewing data through several separate settings, so switching off one is not enough. Menu names move between webOS versions; check again after big software updates.";

    public IReadOnlyList<PrivacyStep> Privacy { get; } =
    [
        new("Live Plus", "Switch off. It recognises what is on screen, including from your boxes over HDMI, for recommendations and ads (LG uses Alphonso for this).",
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

    public void Load(LgTvReport report)
    {
        _report = report;
        Facts.Clear();
        Facts.Add(new("Model", report.Model ?? "not given"));
        Facts.Add(new("webOS", report.WebOsVersion ?? "not given"));
        Facts.Add(new("Firmware", report.Firmware ?? "not given (the TV only tells LG's own app)"));
        if (report.Country is { } c) Facts.Add(new("Country setting", c));
        Facts.Add(new("Connection", report.Encrypted ? "Encrypted, TV certificate pinned" : "Older TV: unencrypted on your home network"));
        if (report.ForegroundApp is { } fg) Facts.Add(new("On screen now", report.Apps.FirstOrDefault(a => a.Id == fg)?.Title ?? fg));
        Apps.Clear();
        foreach (var a in report.Apps.Where(a => a.Visible || !a.IsSystem))
            Apps.Add(new LgAppRow(a.Title, a.Id,
                !a.IsSystem ? "You installed it: uninstall it on the TV if you do not use it" : a.Removable ? "Built-in, but LG lets you remove it on the TV" : "Built-in: LG does not let it be removed",
                a.Version ?? "", !a.IsSystem ? Tone.Info : a.Removable ? Tone.Caution : Tone.Neutral));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(AppsHeading));
        OnPropertyChanged(nameof(Problems));
        OpenSettingsCommand.Refresh();
    }

    private async Task ReadAsync()
    {
        if (_connector is null) return;
        _busy = true;
        ReadCommand.Refresh();
        try
        {
            var progress = new Progress<string>(s => Status = s);
            var report = await _connector.ReadAsync(Address.Trim(), progress, CancellationToken.None);
            AddressChanged?.Invoke(Address.Trim());
            Load(report);
            Status = $"Read at {report.ReadAt:HH:mm}. Nothing on the TV was changed.";
        }
        catch (LgTvConnectionException ex)
        {
            Status = ex.Message;
        }
        finally
        {
            _busy = false;
            ReadCommand.Refresh();
            OpenSettingsCommand.Refresh();
        }
    }

    private async Task OpenSettingsAsync()
    {
        if (_connector is null || _report is null) return;
        try { Status = await _connector.OpenSettingsAsync(_report.Address, CancellationToken.None); }
        catch (LgTvConnectionException ex) { Status = ex.Message; }
    }
}
