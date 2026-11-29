using System.Collections.ObjectModel;
using System.Net;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;

namespace DoctorDudu.Presentation;

public sealed class NetworkAppRow(NetworkAppUse use)
{
    public NetworkAppUse Use { get; } = use;
    public string Name => Use.Name;
    public string Detail => Use.PackageIds.Count == 1 ? Use.PackageIds[0] : Use.PackageIds.Count > 1 ? string.Join(", ", Use.PackageIds.Take(3)) : $"uid {Use.Uid}";
    public string LastDayText => !Use.TrafficKnown ? "not recorded" : Use.LastDay == 0 ? "0" : Formatting.Bytes(Use.LastDay);
    public string TotalText => !Use.TrafficKnown ? "not recorded" : Use.Total == 0 ? "0" : Formatting.Bytes(Use.Total);
    public string ConnectionsText => Use.InternetConnections switch
    {
        0 when Use.Connections.Count == 0 => "",
        0 => $"{Use.Connections.Count} on your network",
        1 => "1 internet connection now",
        var n => $"{n} internet connections now",
    };
    public bool IsOnlineNow => Use.InternetConnections > 0;
}

public sealed class ConnectionRow : ObservableObject
{
    private string _name;

    public ConnectionRow(SocketConnection c, string? name)
    {
        Connection = c;
        _name = name ?? "";
    }

    public SocketConnection Connection { get; }
    public string Address => Connection.Remote.ToString();
    public string Where => Connection.Kind == RemoteKind.Internet ? "Internet" : "Your network";
    public string PortText => Service(Connection.RemotePort, Connection.Tcp);
    public string State => Connection.State;
    public string Name { get => _name; set { if (Set(ref _name, value)) OnPropertyChanged(nameof(HasName)); } }
    public bool HasName => _name.Length > 0;

    private static string Service(int port, bool tcp) => port switch
    {
        443 => tcp ? "HTTPS (443)" : "QUIC (443)",
        80 => "HTTP (80)",
        53 => "DNS (53)",
        853 => "DNS over TLS (853)",
        123 => "Time (123)",
        5228 => "Google push (5228)",
        1900 => "Device discovery (1900)",
        5353 => "Local discovery (5353)",
        8009 => "Cast (8009)",
        _ => (tcp ? "TCP " : "UDP ") + port.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>Which apps use the network, how much, and who they are talking to right now. Read only.</summary>
public sealed class NetworkPageViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private NetworkReport? _report;
    private NetworkAppRow? _selected;
    private string _summary = "";
    private string _problems = "";

    public NetworkPageViewModel(Workspace workspace)
    {
        _workspace = workspace;
        ToggleNamesCommand = new RelayCommand(async () => { NamesEnabled = !NamesEnabled; await NameSelectedAsync(); });
    }

    public override string Title => "Network";
    public override string Subtitle => "Which apps use the internet, how much, and who they are talking to right now. Read only: contents are encrypted and never seen.";

    public ObservableCollection<NetworkAppRow> Rows { get; } = [];
    public ObservableCollection<ConnectionRow> Connections { get; } = [];
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Problems { get => _problems; private set => Set(ref _problems, value); }
    public System.Windows.Input.ICommand? RefreshCommand { get; set; }
    public System.Windows.Input.ICommand ToggleNamesCommand { get; }
    public Action<string>? OpenApp { get; set; }
    public Action<bool>? NamesChanged { get; set; }

    public bool NamesEnabled
    {
        get => _workspace.NameLookup.Enabled;
        set
        {
            if (_workspace.NameLookup.Enabled == value) return;
            _workspace.NameLookup.Enabled = value;
            NamesChanged?.Invoke(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NamesText));
            OnPropertyChanged(nameof(NamesToggleText));
        }
    }

    public string NamesText => NamesEnabled
        ? "Names on: each internet address is looked up through this PC's DNS server, which sees the addresses."
        : "Names off: addresses are shown as numbers. Switching names on sends each internet address to this PC's DNS server.";
    public string NamesToggleText => NamesEnabled ? "Names off" : "Show names";

    public NetworkAppRow? SelectedRow
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Connections.Clear();
            foreach (var c in value?.Use.Connections.OrderBy(c => c.Kind).ThenBy(c => c.Remote.ToString(), StringComparer.Ordinal) ?? Enumerable.Empty<SocketConnection>())
                Connections.Add(new ConnectionRow(c, null));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectedHeading));
            OnPropertyChanged(nameof(SelectedFigures));
            OnPropertyChanged(nameof(CanOpenApp));
            OnPropertyChanged(nameof(NoConnectionsText));
            _ = NameSelectedAsync();
        }
    }

    public bool HasSelection => _selected is not null;
    public string SelectedHeading => _selected?.Name ?? "";
    public string SelectedFigures => _selected is null ? "" :
        !_selected.Use.TrafficKnown ? "Android's traffic records have nothing for it (unknown, not zero). The UID can also be shared or reused by an app installed later." : $"Last 24 hours: {Formatting.Bytes(_selected.Use.RxLastDay)} down, {Formatting.Bytes(_selected.Use.TxLastDay)} up. In Android's records: {Formatting.Bytes(_selected.Use.RxBytes)} down, {Formatting.Bytes(_selected.Use.TxBytes)} up.";
    public string NoConnectionsText => _selected is { Use.Connections.Count: 0 } ? "No connections open at the moment of the last read." : "";
    public bool CanOpenApp => _selected is { Use.PackageIds.Count: >= 1 } && OpenApp is not null;
    public System.Windows.Input.ICommand OpenAppCommand => new RelayCommand(() => { if (_selected is { Use.PackageIds.Count: >= 1 } s) OpenApp?.Invoke(s.Use.PackageIds[0]); });

    public void Load(DeviceView view)
    {
        var keep = _selected?.Use.Uid;
        _report = _workspace.NetworkReportFor(view);
        Rows.Clear();
        foreach (var a in _report.Apps) Rows.Add(new NetworkAppRow(a));
        var since = _report.RecordsSince is { } d ? $"Android's records go back to {d.ToLocalTime():d MMM yyyy}. " : "";
        Summary = $"Read at {_report.ReadAt.ToLocalTime():HH:mm}. {since}Last 24 hours: {Formatting.Bytes(_report.LastDay)} in total. "
            + $"{_report.Apps.Count(a => a.InternetConnections > 0)} apps had internet connections open ({_report.InternetConnections} in all).";
        Problems = string.Join(" ", new[] { _report.TrafficProblem, _report.ConnectionsProblem }.Where(p => p is not null));
        SelectedRow = keep is null ? null : Rows.FirstOrDefault(r => r.Use.Uid == keep);
    }

    private async Task NameSelectedAsync()
    {
        if (!NamesEnabled) { foreach (var c in Connections) c.Name = ""; return; }
        var rows = Connections.ToList();
        var names = await _workspace.NameAddressesAsync(rows.Select(r => r.Connection.Remote), CancellationToken.None);
        foreach (var r in rows) if (names.TryGetValue(r.Connection.Remote, out var n)) r.Name = n;
    }
}
