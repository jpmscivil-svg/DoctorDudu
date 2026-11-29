using System.Collections.ObjectModel;
using DoctorDudu.Advisory;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Evidence.Fetch;
using DoctorDudu.Android.Read;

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
        ? "Your boxes and TVs. Double-click one (or press Open) to go to it."
        : "Two simulated boxes of the same model. Start Doctor Dudu without --demo to read a real box.";
    public ObservableCollection<DeviceCardViewModel> Devices => main.Devices;
    public RelayCommand<DeviceCardViewModel> SelectCommand => main.OpenDeviceCommand;
    public RelayCommand<DeviceCardViewModel> ToggleChangesCommand => main.ToggleChangesCommand;
    public bool IsLive => main.IsLive;
    public string AddDeviceReason => main.IsLive
        ? "Type the box's IP address (Settings > Network on the box). The TV will ask you to allow debugging the first time."
        : "Demo mode: connecting to real boxes is switched off.";
    public MainViewModel Main => main;
}

public sealed record DetailRow(string Label, string Value, string Note = "", double Percent = -1, System.Windows.Input.ICommand? Open = null)
{
    public bool HasBar => Percent >= 0;
    public bool HasNote => Note.Length > 0;
    public bool CanOpen => Open is not null;
}

public sealed record DetailNote(string Text, string Source);

/// <summary>What opens on the right when a Health card is clicked.</summary>
public sealed class HealthDetail
{
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public Tone SummaryTone { get; init; } = Tone.Neutral;
    public string ListHeading { get; init; } = "";
    public IReadOnlyList<DetailRow> Facts { get; init; } = [];
    public IReadOnlyList<DetailRow> List { get; init; } = [];
    public IReadOnlyList<DetailNote> Notes { get; init; } = [];
    public string Footnote { get; init; } = "";
    public bool HasList => List.Count > 0;
    public bool HasNotes => Notes.Count > 0;
    /// <summary>A second, highlighted list shown above the main one (e.g. apps running in the background).</summary>
    public string ExtraHeading { get; init; } = "";
    public IReadOnlyList<DetailRow> Extra { get; init; } = [];
    public bool HasExtra => Extra.Count > 0;
    /// <summary>An optional button under the summary (e.g. open System update on the TV).</summary>
    public string ActionText { get; init; } = "";
    public System.Windows.Input.ICommand? ActionCommand { get; init; }
    public bool HasAction => ActionCommand is not null;
}

public sealed class HealthPageViewModel : PageViewModel
{
    private readonly Dictionary<string, Func<HealthDetail>> _details = new(StringComparer.Ordinal);
    private HealthCard? _selected;
    private HealthDetail? _detail;

    public override string Title => "Health";
    /// <summary>Opens an app on the Apps &amp; Services page (set by the main view model).</summary>
    public Action<string>? OpenApp { get; set; }
    /// <summary>Opens the box's System update screen on the TV (set by the main view model; live boxes only).</summary>
    public Func<Task>? CheckForUpdate { get; set; }
    /// <summary>Frees every app's cache on the box, after the owner confirms (set by the main view model).</summary>
    public Func<Task>? FreeCaches { get; set; }
    /// <summary>Reads per-app memory when the Memory card is first opened (set by the main view model).</summary>
    public Func<Task>? ReadProcesses { get; set; }
    private bool _processesNotRead;
    private const string MemoryTitle = "Memory available";
    public override string Subtitle => "Facts read from the box, each with its status. Click a card for details. There is no overall health score.";
    public ObservableCollection<HealthCard> Cards { get; } = [];

    public HealthCard? SelectedCard
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Detail = value is not null && _details.TryGetValue(value.Title, out var make) ? make() : null;
            // Per-app memory is slow to read on a TV box, so it is read the first time this card is opened.
            if (value?.Title == MemoryTitle && _processesNotRead && ReadProcesses is { } read) { _processesNotRead = false; _ = read(); }
        }
    }

    public HealthDetail? Detail { get => _detail; private set { Set(ref _detail, value); OnPropertyChanged(nameof(HasDetail)); } }
    public bool HasDetail => _detail is not null;

    public void Load(DeviceView v, string storageStatus, Knowledge.Catalogue? catalogue = null)
    {
        var keep = _selected?.Title;
        Cards.Clear();
        _details.Clear();
        var s = v.Snapshot;
        var profile = catalogue?.FindDevice(v.Device.Model);
        var labels = v.Apps.ToDictionary(a => a.PackageId, a => a.DisplayName, StringComparer.Ordinal);
        string Label(string id) => labels.TryGetValue(id, out var l) && l != id ? l : id;

        void Add(HealthCard card, Func<HealthDetail> detail) { Cards.Add(card); _details[card.Title] = detail; }

        // ---- Memory ----
        var procs = s.MemoryByProcess?.Value;
        _processesNotRead = s.MemoryByProcess is null;
        var background = procs?.Where(p => p.Role == ProcessRole.Background).ToList() ?? [];
        DetailRow ProcRow(ProcessMemory p)
        {
            var id = p.Name.Split(':')[0];
            var note = Formatting.Role(p.Role) is { Length: > 0 } r ? r + " · " + p.Name : p.Name;
            return new DetailRow(Label(id), Formatting.Kb(p.Kb), note, -1, OpenApp is not null && labels.ContainsKey(id) ? new RelayCommand(() => OpenApp(id)) : null);
        }
        if (s.Memory.Value is { } m)
            Add(new(MemoryTitle, Formatting.Kb(m.AvailableKb),
                    $"of {Formatting.Kb(m.TotalKb)}. " + (s.MemoryByProcess is null ? "Click to see which apps use it." : background.Count > 0 ? $"{background.Count} app{(background.Count == 1 ? "" : "s")} running in the background. Low memory is not a speed score." : "Available memory is not a speed score: Android keeps apps cached on purpose."),
                    "Observed", Tone.Neutral),
                () => new HealthDetail
                {
                    Title = "Memory",
                    Summary = $"{Formatting.Kb(m.AvailableKb)} of {Formatting.Kb(m.TotalKb)} is available. Android keeps recently used apps cached on purpose: a cached app uses no processor and is dropped the moment memory is needed, so it is not a problem. "
                        + (background.Count == 0 ? "Nothing is running in the background right now." : "Apps running in the background without being on screen are different: they use processor and network while you are not using them. They are listed first."),
                    Facts = [new("Total memory", Formatting.Kb(m.TotalKb)), new("Available now", Formatting.Kb(m.AvailableKb), "", m.TotalKb == 0 ? -1 : 100.0 * (m.TotalKb - m.AvailableKb) / m.TotalKb)],
                    ExtraHeading = "RUNNING IN THE BACKGROUND",
                    Extra = background.Select(ProcRow).ToList(),
                    ListHeading = "USING THE MOST MEMORY RIGHT NOW",
                    List = procs?.Take(12).Select(ProcRow).ToList() ?? [],
                    Footnote = s.MemoryByProcess is null ? "Reading which apps use memory from the box (a few seconds)..."
                        : procs is null ? "Per-app memory could not be read on this box."
                        : "From the box's own memory report (dumpsys meminfo). Figures change from minute to minute. To stop an app running in the background, open it and use Keep out of the background or Switch off.",
                });
        else
            Add(new("Memory available", "-", "", ObservationStatusText.Describe(s.Memory.Status), Tone.Warning), () => new HealthDetail { Title = "Memory", Summary = "Memory could not be read on this scan." });

        // ---- Storage ----
        if (s.Storage.Value is { } st)
        {
            var pct = st.SizeKb == 0 ? 0 : st.UsedKb * 100 / st.SizeKb;
            Add(new("App storage free", Formatting.Kb(st.AvailableKb), $"of {Formatting.Kb(st.SizeKb)} ({pct}% used)", "Observed", pct >= 85 ? Tone.Caution : Tone.Neutral),
                () => StorageDetail(st, s.StorageBreakdown?.Value, Label, v.Apps.ToDictionary(a => a.PackageId, StringComparer.Ordinal), OpenApp, FreeCaches));
        }
        else Add(new("App storage free", "-", "", ObservationStatusText.Describe(s.Storage.Status), Tone.Warning), () => new HealthDetail { Title = "Storage", Summary = "Storage could not be read on this scan." });

        // ---- Thermal ----
        if (s.Thermal.Status == ObservationStatus.Observed)
        {
            var (value, detail, tone) = Formatting.Thermal(s.Thermal.Value ?? "");
            Add(new("Thermal status", value, detail, "Observed", tone), () => new HealthDetail { Title = "Temperature", Summary = detail + " Android reports a status level, not degrees." });
        }
        else
        {
            var why = s.Thermal.Status switch
            {
                ObservationStatus.Unsupported => "This box does not report its temperature.",
                ObservationStatus.Denied => "The box refused this read.",
                ObservationStatus.Stale => "The read did not finish. Try Rescan.",
                _ => "The box answered in a format Doctor Dudu does not understand yet.",
            };
            Add(new("Thermal status", "Not available", why, ObservationStatusText.Describe(s.Thermal.Status), Tone.Warning),
                () => new HealthDetail { Title = "Temperature", Summary = why + " Many Android 9 boxes have no temperature service for apps to read; this is normal, not a fault." });
        }

        // ---- Firmware ----
        var patch = s.SecurityPatch?.Value;
        var newer = profile?.NewestKnown is { } nk && patch is not null && string.CompareOrdinal(patch, nk.SecurityPatch) < 0 ? nk : null;
        var fwStatus = v.FirmwareChanged is not null ? "Changed since last scan" : profile?.NewestKnown is null ? "Observed" : newer is not null ? "Newer build exists" : "Newest known";
        Add(new("Firmware", v.Device.Firmware.Short, patch is null ? v.Device.Firmware.BuildFingerprint : $"Security patch {patch} ({Formatting.Age(patch, DateTimeOffset.Now)} old)",
                fwStatus, v.FirmwareChanged is not null || newer is not null ? Tone.Caution : Tone.Neutral),
            () => FirmwareDetail(v, s, profile, newer));

        // ---- Identity ----
        Add(new("Identity", $"Tier {v.Device.Tier}", v.IdentityExplanation, v.Device.Tier switch { IdentityTier.A => "Strong", IdentityTier.B => "Good", _ => "Read-only" }, v.Device.Tier == IdentityTier.C ? Tone.Warning : Tone.Neutral),
            () => new HealthDetail
            {
                Title = "Identity",
                Summary = v.IdentityExplanation,
                Facts =
                [
                    new("Tier A", "A unique fingerprint and a real serial number: the box can be changed."),
                    new("Tier B", "A unique fingerprint, but a shared placeholder serial: the box can still be changed."),
                    new("Tier C", "No reliable identity: Doctor Dudu will read the box but never change it."),
                ],
                Footnote = "The box hashes its own Android ID with a secret from this PC; only that hash is used. The ID itself never leaves the box.",
            });

        // ---- Scan coverage ----
        var clean = s.Packages.Count(p => p.Status == ObservationStatus.Observed);
        Add(new("Scan coverage", $"{clean} of {s.Packages.Count} packages", "Packages that could not be read cleanly are shown with their status, never guessed.",
                clean == s.Packages.Count ? "Complete" : "Partial", clean == s.Packages.Count ? Tone.Good : Tone.Caution),
            () => new HealthDetail
            {
                Title = "Scan coverage",
                Summary = clean == s.Packages.Count ? "Every app was read cleanly." : $"{s.Packages.Count - clean} app(s) could not be read cleanly. They are shown with their status and never guessed.",
                Facts = [new("Apps read cleanly", $"{clean} of {s.Packages.Count}"), new("Scanned", s.TakenAt.ToLocalTime().ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture))],
                ListHeading = clean == s.Packages.Count ? "" : "NOT READ CLEANLY",
                List = s.Packages.Where(p => p.Status != ObservationStatus.Observed).Select(p => new DetailRow(Label(p.PackageId), ObservationStatusText.Describe(p.Status), p.Problem ?? "")).ToList(),
            });

        // ---- Connection ----
        Add(v.Device.IsSimulated
                ? new("Connection", "Simulated", "Demo data. Nothing here comes from a real box.", "Demo", Tone.Info)
                : new("Connection", v.Device.Connection == ConnectionKind.Usb ? "USB" : "Network", "Doctor Dudu reads this box, and changes it only when you confirm.", "Live", Tone.Good),
            () => new HealthDetail
            {
                Title = "Connection",
                Summary = v.Device.IsSimulated ? "A simulated demo box." : $"Connected through Google's adb on this PC ({(v.Device.Connection == ConnectionKind.Usb ? "USB" : "your home network")}). Doctor Dudu talks only to adb on this PC.",
                Facts = v.Device.IsSimulated ? [] : [new("Method", v.Device.Connection == ConnectionKind.Usb ? "USB debugging" : "Network debugging (port 5555)"), new("Changes", "Only after you confirm; protected parts never")],
                Notes = profile?.ConnectionNotes.Select(n => new DetailNote(n.Text, n.SourceName + " · " + n.Licence)).ToList() ?? [],
                Footnote = v.Device.IsSimulated ? "" : "Turn USB debugging off on the box when you are not using Doctor Dudu.",
            });

        // ---- Record ----
        Add(new("Medical record storage", "Durable", storageStatus, "Verified", Tone.Good),
            () => new HealthDetail
            {
                Title = "Medical record",
                Summary = "Everything Doctor Dudu notes and changes is kept on this PC, in your own app-data folder, never in the cloud or the code repository.",
                Facts = [new("Durability", storageStatus), new("History", "Append-only: past entries cannot be edited")],
            });

        _selected = null;
        SelectedCard = keep is null ? null : Cards.FirstOrDefault(c => c.Title == keep);
        if (_selected is null) Detail = null;
    }

    /// <summary>Opens Software Update on the TV (LG; set by the main view model).</summary>
    public Func<Task>? OpenLgSoftwareUpdate { get; set; }
    /// <summary>Goes to the Privacy page (LG; set by the main view model).</summary>
    public Action? OpenLgPrivacy { get; set; }

    /// <summary>Health for an LG TV: what the TV reports, and Doctor Dudu's view of it.</summary>
    public void LoadLg(LgTvReport r, IReadOnlyList<LgAppAdvice> advice, int privacyDone, int privacyTotal)
    {
        var keep = _selected?.Title;
        Cards.Clear();
        _details.Clear();
        void Add(HealthCard card, Func<HealthDetail> detail) { Cards.Add(card); _details[card.Title] = detail; }
        DetailRow AppRow(LgAppAdvice a) => new(a.App.Title, a.App.IsSystem ? "built in" : "store app", a.App.Id, -1,
            OpenApp is null ? null : new RelayCommand(() => OpenApp(a.App.Id)));

        Add(new("Software", r.WebOsVersion is { } w ? "webOS " + w : "-", r.Firmware is { } f ? "Firmware " + f : "Firmware: the TV only tells LG's own app", "Observed", Tone.Neutral),
            () => new HealthDetail
            {
                Title = "Software",
                Summary = $"The TV runs webOS {r.WebOsVersion ?? "(not given)"}. LG decides when an update is offered; Check for update opens the TV's own Software Update screen so you can see.",
                Facts = [new("Model", r.Model ?? "not given"), new("webOS", r.WebOsVersion ?? "not given"),
                    new("Firmware", r.Firmware ?? "not given (LG only tells its own app)"), new("Country setting", r.Country ?? "not given")],
                ActionText = "Check for update on the TV",
                ActionCommand = OpenLgSoftwareUpdate is null ? null : new RelayCommand(async () => await OpenLgSoftwareUpdate()),
                Footnote = "Doctor Dudu never installs anything on the TV.",
            });

        var uninstall = advice.Where(a => a.Verdict == LgVerdict.UninstallCandidate).ToList();
        var yours = advice.Where(a => a.Verdict == LgVerdict.YourCall).ToList();
        var onHome = advice.Count(a => a.OnHomeScreen);
        Add(new("Apps", $"{onHome} on the home screen", uninstall.Count == 0 ? "Nothing to uninstall." : $"{uninstall.Count} LG extras to uninstall unless you use them.",
                uninstall.Count == 0 ? "Clean" : $"{uninstall.Count} to review", uninstall.Count == 0 ? Tone.Good : Tone.Caution),
            () => new HealthDetail
            {
                Title = "Apps",
                Summary = $"{onHome} apps are on the home screen. {uninstall.Count} are LG or partner extras Doctor Dudu suggests uninstalling unless you use them; {yours.Count} are services to keep only if you watch them on this TV. Uninstalling is done on the TV: highlight the app, hold OK, choose Delete.",
                ExtraHeading = "UNINSTALL UNLESS YOU USE THEM",
                Extra = uninstall.Select(AppRow).ToList(),
                ListHeading = "KEEP IF YOU WATCH THEM ON THIS TV",
                List = yours.Select(AppRow).ToList(),
                Footnote = "Click an app to see Doctor Dudu's view of it.",
            });

        var ads = advice.Where(a => a.Verdict == LgVerdict.AdPart).ToList();
        Add(new("Possible advertising parts", ads.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "Parts that look advertising-related by their names. Suspected, not confirmed.",
                ads.Count == 0 ? "None found" : "Switch off in Privacy", ads.Count == 0 ? Tone.Good : Tone.Warning),
            () => new HealthDetail
            {
                Title = "Advertising parts",
                Summary = ads.Count == 0 ? "No advertising parts found." :
                    $"The TV has {ads.Count} parts that look advertising-related, judged by their names or Doctor Dudu's short list; Doctor Dudu has not watched them show adverts. The Privacy steps switch off what LG lets you switch off; some adverts may remain.",
                ActionText = "Go to Privacy",
                ActionCommand = OpenLgPrivacy is null ? null : new RelayCommand(OpenLgPrivacy),
                ExtraHeading = "WHAT THE TV CALLS THEM",
                Extra = ads.Select(a => new DetailRow(a.App.Title, a.App.Visible ? "on the home screen" : "hidden", a.App.Id, -1,
                    OpenApp is null ? null : new RelayCommand(() => OpenApp(a.App.Id)))).ToList(),
                Footnote = "Named from the titles the TV itself gives these parts.",
            });

        Add(new("Privacy settings", $"{privacyDone} of {privacyTotal} done", privacyDone == privacyTotal ? "All the viewing-data settings are switched off." : "Settings that send what you watch to LG and advertisers.",
                privacyDone == privacyTotal ? "Done" : "To do", privacyDone == privacyTotal ? Tone.Good : Tone.Caution),
            () => new HealthDetail
            {
                Title = "Privacy settings",
                Summary = privacyDone == privacyTotal ? "You have marked every step done. Check again after big software updates: LG sometimes resets or adds settings."
                    : $"{privacyTotal - privacyDone} of the {privacyTotal} privacy steps are still to do. Doctor Dudu cannot read these settings, so it goes by what you tick.",
                ActionText = "Go to Privacy",
                ActionCommand = OpenLgPrivacy is null ? null : new RelayCommand(OpenLgPrivacy),
            });

        Add(new("Connection", r.Encrypted ? "Encrypted" : "Unencrypted", r.Encrypted ? "TV certificate pinned on first pairing." : "Older TV: plain connection on your home network.", "Live", Tone.Good),
            () => new HealthDetail
            {
                Title = "Connection",
                Summary = "Doctor Dudu talks to the TV over LG's own remote-app connection, on your home network only. It reads; the only things it can do are open Settings or Software Update for you.",
                Facts = [new("Address", r.Address), new("Encryption", r.Encrypted ? "Yes, TV certificate pinned" : "No (older TV)"), new("Read at", r.ReadAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))],
            });

        if (r.ForegroundApp is { } fg)
        {
            var title = advice.FirstOrDefault(a => a.App.Id == fg)?.App.Title ?? fg;
            Add(new("On screen now", title, "What the TV was showing when Doctor Dudu read it.", "Observed", Tone.Neutral),
                () => new HealthDetail { Title = "On screen now", Summary = $"{title} ({fg}) was on screen at {r.ReadAt.ToLocalTime():HH:mm}." });
        }
        if (r.Problems.Count > 0)
            Add(new("Not readable", r.Problems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "Some details the TV would not give.", "Partial", Tone.Caution),
                () => new HealthDetail { Title = "Not readable", Summary = string.Join(" ", r.Problems) });

        _selected = null;
        SelectedCard = keep is null ? null : Cards.FirstOrDefault(c => c.Title == keep);
        if (_selected is null) Detail = null;
    }

    private static HealthDetail StorageDetail(StorageSnapshot st, StorageBreakdown? b, Func<string, string> label,
        IReadOnlyDictionary<string, Application.AppItem> apps, Action<string>? open, Func<Task>? freeCaches = null)
    {
        var usedPct = st.SizeKb == 0 ? 0 : 100.0 * st.UsedKb / st.SizeKb;
        var facts = new List<DetailRow> { new("Used", $"{Formatting.Kb(st.UsedKb)} of {Formatting.Kb(st.SizeKb)}", "", usedPct), new("Free", Formatting.Kb(st.AvailableKb)) };
        if (b is null)
            return new HealthDetail { Title = "Storage", Summary = $"{Formatting.Kb(st.AvailableKb)} free.", Facts = facts, Footnote = "This box did not give a breakdown of what uses the space." };
        var total = Math.Max(1, st.UsedKb * 1024);
        DetailRow Part(string name, long bytes, string note = "") => new(name, Formatting.Bytes(bytes), note, 100.0 * bytes / total);
        facts.AddRange(
        [
            Part("Apps", b.AppsBytes, "The apps themselves, including their updates"),
            Part("App data", b.AppDataBytes, "Settings, sign-ins, downloads kept inside apps"),
            Part("App cache", b.AppCacheBytes, "Temporary files apps can rebuild"),
            Part("Videos", b.VideosBytes), Part("Photos", b.PhotosBytes), Part("Music and audio", b.AudioBytes), Part("Downloads", b.DownloadsBytes),
            Part("Other", b.OtherBytes),
        ]);
        // Android's per-app sizes come from a cached snapshot it refreshes in the background. Check each app
        // against the list just read from the box, so an app that has gone since is not shown as using space.
        var gone = b.Apps.Where(a => !apps.ContainsKey(a.PackageId)).OrderByDescending(a => a.Total).ToList();
        DetailRow Row(AppStorage a)
        {
            var removed = apps[a.PackageId].State is { Installed: false };
            var note = removed ? $"removed for you; the built-in copy stays · app {Formatting.Bytes(a.AppBytes)} at the last count"
                : $"app {Formatting.Bytes(a.AppBytes)} · data {Formatting.Bytes(a.DataBytes)} · cache {Formatting.Bytes(a.CacheBytes)}";
            var id = a.PackageId;
            return new DetailRow(label(id), Formatting.Bytes(a.Total), note, 100.0 * a.Total / total, open is null ? null : new RelayCommand(() => open(id)));
        }
        var footnote = "Free and used space are read live. The breakdown and per-app sizes are Android's own snapshot, which it refreshes in the background now and then, so they can be a few days old."
            + (gone.Count == 0 ? "" : $" Not shown because they are no longer on the box: {string.Join(", ", gone.Take(5).Select(a => $"{a.PackageId} ({Formatting.Bytes(a.Total)} at the last count)"))}{(gone.Count > 5 ? $" and {gone.Count - 5} more" : "")}. Their space is already free.")
            + (open is null ? "" : " Click an app to open it in Apps & Services.");
        return new HealthDetail
        {
            Title = "Storage",
            Summary = $"{Formatting.Kb(st.AvailableKb)} free of {Formatting.Kb(st.SizeKb)}. The biggest apps are listed below; app data and cache are where space usually goes.",
            Facts = facts.Where(f => f.Label is "Used" or "Free" || f.Percent > 0.05).ToList(),
            ActionText = $"Free up app cache ({Formatting.Bytes(b.AppCacheBytes)})",
            ActionCommand = freeCaches is null ? null : new RelayCommand(async () => await freeCaches()),
            ListHeading = "BIGGEST APPS (APP + DATA + CACHE)",
            List = b.Apps.Where(a => apps.ContainsKey(a.PackageId)).OrderByDescending(a => a.Total).Take(10).Select(Row).ToList(),
            Footnote = footnote,
        };
    }

    private HealthDetail FirmwareDetail(DeviceView v, DeviceSnapshot s, DeviceProfile? profile, FirmwareRelease? newer)
    {
        var patch = s.SecurityPatch?.Value;
        var facts = new List<DetailRow>
        {
            new("Android", v.Device.Firmware.Short),
            new("Build", s.DisplayId?.Value ?? "not reported"),
            new("Built on", Formatting.UnixDate(s.BuildDateUtc?.Value) ?? "not reported"),
            new("Security patch", patch is null ? "not reported" : $"{patch} ({Formatting.Age(patch, DateTimeOffset.Now)} old)"),
            new("Fingerprint", v.Device.Firmware.BuildFingerprint),
        };
        var summary = profile?.NewestKnown is not { } nk
            ? "Doctor Dudu does not know this model's update history yet, so it cannot say whether newer firmware exists."
            : newer is not null
                ? $"Not the newest: {nk.Name} (security patch {nk.SecurityPatch}) was released for the {profile.Name}. Xiaomi's update service decides whether a box is offered it, so if the box says it is up to date, Xiaomi is not offering it to this box. See the notes below."
                : $"This is the newest firmware Doctor Dudu knows of for the {profile.Name}.";
        var changed = v.FirmwareChanged;
        if (changed is not null)
            summary = $"The firmware changed since the last scan ({FirmwareChange.BuildPart(changed.FromFingerprint)} to {FirmwareChange.BuildPart(changed.ToFingerprint)}), so Doctor Dudu re-read every app. "
                + (changed.Undone.Count == 0 ? "Everything you switched off or removed is still that way. " : $"{changed.Undone.Count} app{(changed.Undone.Count == 1 ? "" : "s")} you switched off or removed {(changed.Undone.Count == 1 ? "is" : "are")} back: see below. ")
                + summary;
        var labels = v.Apps.ToDictionary(a => a.PackageId, a => a.DisplayName, StringComparer.Ordinal);
        return new HealthDetail
        {
            Title = "Firmware",
            Summary = summary,
            SummaryTone = changed is not null || newer is not null ? Tone.Caution : Tone.Neutral,
            ActionText = "Check for update on the TV",
            ActionCommand = CheckForUpdate is null ? null : new RelayCommand(async () => await CheckForUpdate()),
            ListHeading = changed is { Undone.Count: > 0 } ? "BACK AFTER THE UPDATE" : "",
            List = changed?.Undone.Select(id => new DetailRow(labels.GetValueOrDefault(id) ?? id, "Back on", id, -1,
                OpenApp is null ? null : new RelayCommand(() => OpenApp(id)))).ToList() ?? [],
            Facts = facts,
            Notes = profile?.FirmwareNotes.Select(n => new DetailNote(n.Text, n.SourceName + " · " + n.Licence)).ToList() ?? [],
            Footnote = "Check for update opens the box's own System update screen; you choose with the remote. Doctor Dudu never installs firmware itself. After an update, press Rescan: Doctor Dudu notices the new firmware and lists anything that came back.",
        };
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
