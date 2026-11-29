using System.Text.Json.Nodes;
using System.Threading.Channels;
using DoctorDudu.Application;
using DoctorDudu.Presentation;
using DoctorDudu.Transport.WebOS;

namespace DoctorDudu.Tests;

public static class LgTvTests
{
    /// <summary>A synthetic webOS TV speaking SSAP over an in-memory channel.</summary>
    private sealed class FakeTv : IWebOsChannelFactory
    {
        public bool PromptAnswer = true;
        public bool SoftwareInfoAllowed;
        public List<string> Received { get; } = [];
        public string IssuedKey = "synthetic-client-key-1";
        public int Opened;

        public Task<IWebOsChannel> OpenAsync(string address, string? pinnedCertificate, CancellationToken ct)
        {
            Opened++;
            return Task.FromResult<IWebOsChannel>(new Session(this));
        }

        private sealed class Session(FakeTv tv) : IWebOsChannel
        {
            private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
            private bool _registered;
            public bool Encrypted => true;
            public string? CertificateSha256 => new string('c', 64);

            public Task SendAsync(string message, CancellationToken ct)
            {
                tv.Received.Add(message);
                var m = JsonNode.Parse(message)!;
                var id = m["id"]!.GetValue<string>();
                var type = m["type"]!.GetValue<string>();
                void Reply(string t, JsonObject payload, string? error = null)
                {
                    var o = new JsonObject { ["type"] = t, ["id"] = id, ["payload"] = payload };
                    if (error is not null) o["error"] = error;
                    _out.Writer.TryWrite(o.ToJsonString());
                }
                switch (type)
                {
                    case "hello":
                        // Real TVs answer hello without echoing the id.
                        _out.Writer.TryWrite(new JsonObject { ["type"] = "hello", ["payload"] = new JsonObject { ["deviceOS"] = "webOS", ["deviceOSReleaseVersion"] = "6.3.0", ["deviceUUID"] = "synthetic-uuid" } }.ToJsonString());
                        break;
                    case "register":
                        var key = m["payload"]?["client-key"]?.GetValue<string>();
                        // A status push the client must skip.
                        _out.Writer.TryWrite("{\"type\":\"response\",\"id\":\"other\",\"payload\":{}}");
                        if (key == tv.IssuedKey) { _registered = true; Reply("registered", new JsonObject { ["client-key"] = tv.IssuedKey }); break; }
                        Reply("response", new JsonObject { ["pairingType"] = "PROMPT", ["returnValue"] = true });
                        if (tv.PromptAnswer) { _registered = true; Reply("registered", new JsonObject { ["client-key"] = tv.IssuedKey }); }
                        else Reply("error", new JsonObject(), "403 User rejected pairing");
                        break;
                    case "request":
                        var uri = m["uri"]!.GetValue<string>();
                        if (!_registered && uri != WebOsProtocol.SystemInfo) { Reply("error", new JsonObject(), "401 insufficient permissions (not registered)"); break; }
                        switch (uri)
                        {
                            case WebOsProtocol.SystemInfo:
                                Reply("response", new JsonObject { ["modelName"] = "OLED55C1PUB", ["receiverType"] = "dvb", ["returnValue"] = true });
                                break;
                            case WebOsProtocol.SoftwareInfo:
                                if (tv.SoftwareInfoAllowed)
                                    Reply("response", new JsonObject { ["product_name"] = "webOSTV 6.0", ["major_ver"] = "03", ["minor_ver"] = "33.85", ["country"] = "GB", ["device_id"] = "synthetic-mac", ["returnValue"] = true });
                                else Reply("error", new JsonObject(), "401 insufficient permissions");
                                break;
                            case WebOsProtocol.ListApps:
                                Reply("response", new JsonObject
                                {
                                    ["apps"] = new JsonArray(
                                        new JsonObject { ["id"] = "netflix", ["title"] = "Netflix", ["systemApp"] = false, ["removable"] = true, ["visible"] = true, ["vendor"] = "LG" },
                                        new JsonObject { ["id"] = "com.miniclip.eightballpool", ["title"] = "8 Ball Pool", ["systemApp"] = false, ["removable"] = true, ["visible"] = true, ["vendor"] = "someone@example.com" },
                                        new JsonObject { ["id"] = "com.webos.app.adhdmi1", ["title"] = "Ad Overlay App", ["systemApp"] = true, ["removable"] = false, ["visible"] = false },
                                        new JsonObject { ["id"] = "com.webos.app.discovery", ["title"] = "Apps", ["systemApp"] = true, ["removable"] = false, ["visible"] = true },
                                        new JsonObject { ["id"] = "bad id;x", ["title"] = "x" }),
                                    ["returnValue"] = true,
                                });
                                break;
                            case WebOsProtocol.ForegroundApp:
                                Reply("response", new JsonObject { ["appId"] = "netflix", ["returnValue"] = true });
                                break;
                            case WebOsProtocol.Launch:
                                Reply("response", new JsonObject { ["returnValue"] = true });
                                break;
                        }
                        break;
                }
                return Task.CompletedTask;
            }

            public async Task<string?> ReceiveAsync(CancellationToken ct) => await _out.Reader.ReadAsync(ct);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class MemoryPairings : IWebOsPairingStore
    {
        public Dictionary<string, WebOsPairing> All { get; } = [];
        public WebOsPairing? Load(string address) => All.GetValueOrDefault(address);
        public void Save(string address, WebOsPairing pairing) => All[address] = pairing;
        public IReadOnlyList<string> AddressesWithPin(string pin) => [.. All.Where(kv => kv.Value.CertificateSha256 == pin).Select(kv => kv.Key)];
    }

    private static string Lan() => string.Join('.', new[] { 192, 168, 1, 226 });

    [Test("LG")]
    public static async Task First_read_pairs_through_the_tv_prompt_then_reads_model_webos_and_apps()
    {
        var tv = new FakeTv();
        var pairings = new MemoryPairings();
        var raw = new Dictionary<string, string>();
        var lg = new WebOsConnector(tv, pairings, (n, t) => raw[n] = t);
        var steps = new List<string>();
        var report = await lg.ReadAsync(Lan(), new SyncProgress(steps.Add), CancellationToken.None);

        Check.Equal("OLED55C1PUB", report.Model);
        Check.Equal("6.3.0", report.WebOsVersion);
        Check.True(report.Firmware is null && report.Problems.Count == 1, "firmware refused without LG's signed manifest is reported, not guessed");
        Check.Equal(4, report.Apps.Count, "invalid ids dropped");
        Check.True(report.Apps.Single(a => a.Id == "netflix").Vendor == "LG" && report.Apps.Single(a => a.Id == "com.miniclip.eightballpool").Vendor is null, "company names kept, contact emails not");
        Check.Equal("netflix", report.ForegroundApp);
        Check.True(steps.Any(s => s.Contains("Accept", StringComparison.Ordinal)), "owner told to accept on the TV");
        Check.Equal("synthetic-client-key-1", pairings.All[Lan()].ClientKey);
        Check.False(raw.Values.Any(v => v.Contains("synthetic-uuid", StringComparison.Ordinal)), "identifiers scrubbed from diagnostics");

        // Only allowed requests, unsigned manifest with read permissions plus LAUNCH.
        var reg = JsonNode.Parse(tv.Received.First(r => r.Contains("\"register\"", StringComparison.Ordinal)))!;
        Check.True(reg["payload"]!["manifest"]!["signatures"] is null && reg["payload"]!["manifest"]!["signed"] is null, "unsigned: not presented as LG's app");
        foreach (var r in tv.Received.Select(r => JsonNode.Parse(r)!).Where(r => r["type"]!.GetValue<string>() == "request"))
            Check.True(WebOsProtocol.Allowed.ContainsKey(r["uri"]!.GetValue<string>()));

        // Second read uses the stored key: no prompt.
        tv.SoftwareInfoAllowed = true;
        steps.Clear();
        var again = await lg.ReadAsync(Lan(), new SyncProgress(steps.Add), CancellationToken.None);
        Check.False(steps.Any(s => s.Contains("Accept", StringComparison.Ordinal)), "no prompt the second time");
        Check.Equal("03.33.85", again.Firmware);
        Check.Equal("GB", again.Country);
    }

    [Test("LG")]
    public static async Task Declining_on_the_tv_or_a_public_address_stops_cleanly()
    {
        var lg = new WebOsConnector(new FakeTv { PromptAnswer = false }, new MemoryPairings());
        var ex = await Check.ThrowsAsync<LgTvConnectionException>(() => lg.ReadAsync(Lan(), null, CancellationToken.None));
        Check.Contains("refused", ex.Message);
        var tv = new FakeTv();
        await Check.ThrowsAsync<LgTvConnectionException>(() => new WebOsConnector(tv, new MemoryPairings()).ReadAsync(string.Join('.', new[] { 8, 8, 4, 4 }), null, CancellationToken.None));
        Check.Equal(0, tv.Opened, "never connects outside the home network");
    }

    [Test("LG")]
    public static void Every_lg_app_gets_a_view_from_what_the_tv_reports()
    {
        LgVerdict V(string id, string title, bool system, bool removable, bool visible = true) => LgAdvisor.Advise(new LgApp(id, title, "1", system, removable, visible)).Verdict;
        Check.Equal(LgVerdict.AdPart, V("com.webos.app.adhdmi2", "Ad Overlay App", true, false, false));
        Check.Equal(LgVerdict.AdPart, V("com.webos.app.overlaycontainerhdmi3", "Container App for Commercial Overlay App", true, false, false));
        Check.Equal(LgVerdict.AdPart, V("com.webos.app.fooddeliveryhdmi1", "Container App for Food Delivery Overlay App", true, false, false));
        Check.Equal(LgVerdict.AdPart, V("com.webos.app.videoads", "Container App for video ads App", true, false, false));
        Check.Equal(LgVerdict.AdPart, V("com.webos.app.lgchannels", "LG Channels", true, false));
        Check.Equal(LgVerdict.PartOfWebOs, V("com.webos.app.discovery", "Apps", true, false));
        Check.Equal(LgVerdict.PartOfWebOs, V("com.webos.app.hdmi1", "HDMI1", true, false, false), "an input is not an ad part");
        Check.Equal(LgVerdict.PartOfWebOs, V("com.webos.app.adaptivesound", "Adaptive Sound", true, false, false), "a word starting with 'ad' is not an ad");
        Check.Equal(LgVerdict.UninstallCandidate, V("com.lgshop.app35", "Shop Time", false, true));
        Check.Equal(LgVerdict.UninstallCandidate, V("com.miniclip.eightballpool", "8 Ball Pool", false, true));
        Check.Equal(LgVerdict.YourCall, V("bbc.iplayer.3.0", "BBC iPlayer", false, true));
        Check.Equal(LgVerdict.YourCall, V("com.unknown.app", "Something", false, true));
        var html = PhoneChecklist.ForLgTv(new LgTvReport("x", "OLED<script>", "11", null, null, [new LgApp("com.miniclip.eightballpool", "<b>8 Ball</b>", "1", false, true, true)], null, true, [], DateTimeOffset.Now),
            LgAdvisor.AdviseAll([new LgApp("com.miniclip.eightballpool", "<b>8 Ball</b>", "1", false, true, true)]), []);
        Check.False(html.Contains("<b>8 Ball</b>", StringComparison.Ordinal) || html.Contains("OLED<script>", StringComparison.Ordinal), "text from the TV is escaped");
        var ad = LgAdvisor.Advise(new LgApp("com.webos.app.adhdmi1", "Ad Overlay App", null, true, false, false));
        Check.Contains("judged by its name only", ad.Why);
        Check.Contains("not a finding", ad.Why, "a suspicion, never a confirmed advert (DD-079)");
        Check.DoesNotContain("stops the rest", ad.WhatToDo, "no promise to block everything");
        // Not removable by the TV's own report: never told to delete it, even if it is not a system app.
        Check.Equal(LgVerdict.PartOfWebOs, LgAdvisor.Advise(new LgApp("com.other.thing", "Thing", null, false, false, true)).Verdict);
        Check.Contains("calls it \"Ad Overlay App\"", ad.Why, "the basis is the TV's own name");
    }

    [Test("LG")]
    public static async Task An_lg_tv_is_a_device_and_the_sidebar_adapts_to_it()
    {
        var tv = new FakeTv();
        var sources = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        using var dir = new TempDir();
        using var ws = new Workspace(sources, dir.File("lg.db"), TimeProvider.System);
        IReadOnlyList<string>? saved = null;
        (string, IReadOnlyList<string>)? privacy = null;
        var vm = new MainViewModel(ws, null, new WebOsConnector(tv, new MemoryPairings()))
        {
            LgTvsChanged = l => saved = l,
            LgPrivacyChanged = (a, d) => privacy = (a, d),
            ConfirmChange = _ => true, // "Open Settings on the TV?" (navigation is asked first, DD-092)
        };
        await vm.InitializeAsync();
        Check.True(vm.Sections.Any(x => x.Key == "network"), "a box shows its own sections");

        vm.LgAddress = Lan();
        await vm.AddLgTvAsync();
        for (var i = 0; i < 100 && vm.SelectedDevice?.LastScan.Length is null or 0; i++) await Task.Delay(20);
        Check.True(vm.SelectedDevice is { IsLgTv: true }, "the TV is a device");
        Check.Equal("LG OLED55C1PUB", vm.DeviceHeader);
        Check.True(vm.Devices.Count(d => d.IsLgTv) == 1 && saved?.SequenceEqual([Lan()]) == true, "remembered");
        Check.True(vm.Sections.Select(x => x.Key).SequenceEqual(["devices", "health", "lgapps", "privacy"]), "LG sidebar: " + string.Join(",", vm.Sections.Select(x => x.Key)));
        Check.True(vm.CurrentPage == vm.HealthPage, "lands on Health");
        Check.True(vm.HealthPage.Cards.Any(c => c.Title == "Possible advertising parts" && c.Value == "1"), "advert parts counted");
        Check.True(vm.HealthPage.Cards.Any(c => c.Title == "Privacy settings" && c.Value == "0 of 5 done"));

        // Health > Apps opens the LG app with Doctor Dudu's view.
        vm.HealthPage.SelectedCard = vm.HealthPage.Cards.Single(c => c.Title == "Apps");
        var pool = vm.HealthPage.Detail!.Extra.Single();
        Check.Equal("8 Ball Pool", pool.Label);
        pool.Open!.Execute(null);
        Check.True(vm.CurrentPage == vm.LgAppsPage && vm.LgAppsPage.SelectedRow?.Advice.Verdict == LgVerdict.UninstallCandidate);
        Check.Contains("hold OK", vm.LgAppsPage.SelectedRow!.Advice.WhatToDo);

        // Privacy: ticks are kept per TV and feed Health.
        vm.SelectedSection = vm.Sections.Single(x => x.Key == "privacy");
        vm.LgPrivacyPage.Steps.Single(x => x.Setting == "Live Plus").ToggleCommand!.Execute(null);
        Check.Equal("1 of 5 done", vm.LgPrivacyPage.Progress);
        // Kept under the TV's pinned certificate, not its address, so another TV at the address never inherits it (DD-094).
        Check.True(privacy is { } p && System.Text.RegularExpressions.Regex.IsMatch(p.Item1, "^tv-[0-9a-f]{32}$") && p.Item2.SequenceEqual(["Live Plus"]), "remembered for this TV under its pairing's random id: " + privacy?.Item1);
        Check.True(vm.HealthPage.Cards.Any(c => c.Title == "Privacy settings" && c.Value == "1 of 5 done"), "Health follows");
        vm.LgPrivacyPage.OpenSettingsCommand!.Execute(null);
        for (var i = 0; i < 50 && !vm.StatusText.Contains("accepted the request to open Settings", StringComparison.Ordinal); i++) await Task.Delay(20);
        Check.Contains("\"id\":\"com.palm.app.settings\"", tv.Received.Last());

        // Software Update opens on the TV, and nothing else can be launched.
        vm.HealthPage.SelectedCard = vm.HealthPage.Cards.Single(c => c.Title == "Software");
        vm.HealthPage.Detail!.ActionCommand!.Execute(null);
        for (var i = 0; i < 50 && !vm.StatusText.Contains("accepted the request to open Software Update", StringComparison.Ordinal); i++) await Task.Delay(20);
        Check.Contains("\"id\":\"com.webos.app.softwareupdate\"", tv.Received.Last());
        Check.Throws<ArgumentException>(() => WebOsProtocol.Request("x", WebOsProtocol.Launch, "com.webos.app.factorywin"));

        // Send to phone: one self-contained page, no address or identifier of the TV in it.
        (string Name, string Html)? sent = null;
        vm.SaveForPhone = (n, h) => { sent = (n, h); return "saved"; };
        vm.LgAppsPage.SendToPhoneCommand!.Execute(null);
        Check.Equal("Doctor Dudu - OLED55C1PUB checklist.html", sent!.Value.Name);
        var html = sent.Value.Html;
        Check.Contains("8 Ball Pool", html);
        Check.Contains("press and hold OK", html);
        Check.False(html.Contains("Live Plus</b>", StringComparison.Ordinal), "a privacy step already ticked is left out");
        Check.Contains("Advertising</b>", html);
        Check.False(html.Contains(Lan(), StringComparison.Ordinal) || html.Contains("http", StringComparison.Ordinal), "no address, nothing loaded from elsewhere");

        // Back to a box: its sections return.
        vm.SelectedDevice = vm.Devices.First(d => !d.IsLgTv);
        Check.True(vm.Sections.Any(x => x.Key == "network") && !vm.Sections.Any(x => x.Key == "privacy"), "box sidebar");
    }

    /// <summary>A box whose reads wait on a gate, so the owner can switch device mid-scan.</summary>
    private sealed class GatedSource(IDeviceSource inner, TaskCompletionSource gate) : IDeviceSource
    {
        public Guid DeviceId => inner.DeviceId;
        public string Alias => inner.Alias;
        public bool IsSimulated => inner.IsSimulated;
        public DoctorDudu.Domain.ConnectionKind Connection => inner.Connection;
        public ReadOnlyMemory<byte> IdentityFingerprint => inner.IdentityFingerprint;
        public DoctorDudu.Android.Read.IReadExecutor Reader { get; } = new GatedReader(inner.Reader, gate);

        private sealed class GatedReader(DoctorDudu.Android.Read.IReadExecutor r, TaskCompletionSource gate) : DoctorDudu.Android.Read.IReadExecutor
        {
            public async Task<DoctorDudu.Android.Read.ReadOutput> ExecuteAsync(DoctorDudu.Transport.Adb.ShellCommand c, CancellationToken ct)
            {
                await gate.Task;
                return await r.ExecuteAsync(c, ct);
            }
        }
    }

    [Test("LG")]
    public static async Task Switching_device_during_a_scan_never_puts_one_devices_data_on_another()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var demo = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        var sources = new IDeviceSource[] { new GatedSource(demo[0], gate) };
        using var dir = new TempDir();
        using var ws = new Workspace(sources, dir.File("race.db"), TimeProvider.System);
        var vm = new MainViewModel(ws, null, new WebOsConnector(new FakeTv(), new MemoryPairings()), [Lan()]);
        var box = vm.Devices.Single(d => !d.IsLgTv);
        var tv = vm.Devices.Single(d => d.IsLgTv);
        vm.SelectedDevice = box;              // starts the box scan, held at the gate
        vm.OpenDeviceCommand.Execute(tv);     // owner opens the TV meanwhile
        gate.SetResult();
        for (var i = 0; i < 200 && (box.LastScan.Length == 0 || tv.LastScan.Length == 0); i++) await Task.Delay(20);
        Check.True(box.Model.Contains("DD-Box", StringComparison.Ordinal) || box.Model.Contains("Doctor", StringComparison.Ordinal), "box card has the box: " + box.Model);
        Check.Equal("LG OLED55C1PUB", tv.Model, "TV card has the TV, not the box");
        Check.True(vm.SelectedDevice == tv && vm.CurrentPage == vm.HealthPage && vm.Sections.Any(x => x.Key == "privacy"), "the TV's own area is showing");
        Check.True(vm.HealthPage.Cards.Any(c => c.Title == "Possible advertising parts"), "TV health, not box health");
    }

    private sealed class SyncProgress(Action<string> a) : IProgress<string>
    {
        public void Report(string value) => a(value);
    }
}
