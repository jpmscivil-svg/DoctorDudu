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
                                        new JsonObject { ["id"] = "netflix", ["title"] = "Netflix", ["systemApp"] = true, ["removable"] = false, ["visible"] = true },
                                        new JsonObject { ["id"] = "com.example.game", ["title"] = "Some game", ["systemApp"] = false, ["removable"] = true, ["visible"] = true },
                                        new JsonObject { ["id"] = "lgchannels", ["title"] = "LG Channels", ["systemApp"] = true, ["removable"] = true, ["visible"] = true },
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
        Check.Equal(3, report.Apps.Count, "invalid ids dropped");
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
    public static async Task The_lg_page_explains_apps_and_privacy_settings_and_opens_settings()
    {
        var tv = new FakeTv();
        var page = new LgTvPageViewModel(new WebOsConnector(tv, new MemoryPairings()), Lan());
        page.ReadCommand.Execute(null);
        for (var i = 0; i < 50 && !page.HasReport; i++) await Task.Delay(20);
        Check.True(page.HasReport, page.Status);
        Check.True(page.Apps.Single(a => a.Id == "lgchannels").Kind.Contains("lets you remove", StringComparison.Ordinal));
        Check.True(page.Apps.Single(a => a.Id == "netflix").Kind.Contains("does not let", StringComparison.Ordinal));
        Check.True(page.Privacy.Any(p => p.Setting == "Live Plus") && page.Privacy.All(p => p.Sources.Length > 0), "sourced privacy steps");
        page.OpenSettingsCommand.Execute(null);
        for (var i = 0; i < 50 && !page.Status.Contains("Settings is open", StringComparison.Ordinal); i++) await Task.Delay(20);
        Check.Contains("Settings is open", page.Status);
        Check.Contains("\"id\":\"com.palm.app.settings\"", tv.Received.Last());
    }

    private sealed class SyncProgress(Action<string> a) : IProgress<string>
    {
        public void Report(string value) => a(value);
    }
}
