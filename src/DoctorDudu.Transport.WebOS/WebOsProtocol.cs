using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DoctorDudu.Transport.WebOS;

/// <summary>
/// LG's SSAP protocol (the connection LG's own remote app uses): JSON messages over a WebSocket on the TV.
/// Doctor Dudu sends only the requests listed here. None of them changes the TV; opening the Settings app
/// is the only one that does anything on screen.
/// </summary>
public static class WebOsProtocol
{
    public const string SystemInfo = "ssap://system/getSystemInfo";
    public const string SoftwareInfo = "ssap://com.webos.service.update/getCurrentSWInformation";
    public const string ListApps = "ssap://com.webos.applicationManager/listApps";
    public const string ForegroundApp = "ssap://com.webos.applicationManager/getForegroundAppInfo";
    public const string Launch = "ssap://system.launcher/launch";
    public const string SettingsAppId = "com.palm.app.settings";
    public const string SoftwareUpdateAppId = "com.webos.app.softwareupdate";

    /// <summary>The only apps Doctor Dudu may open on the TV: Settings and Software Update, for the owner to use with the remote.</summary>
    public static readonly IReadOnlySet<string> Launchable = new HashSet<string>(StringComparer.Ordinal) { SettingsAppId, SoftwareUpdateAppId };

    /// <summary>The only requests Doctor Dudu may send, with the only payload each may carry.</summary>
    public static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SystemInfo] = "{}",
        [SoftwareInfo] = "{}",
        [ListApps] = "{}",
        [ForegroundApp] = "{}",
        [Launch] = "{\"id\":\"" + SettingsAppId + "\"}",
    };

    /// <summary>
    /// Read permissions plus LAUNCH (to open Settings). No CONTROL_*, no WRITE_*, no power, no input.
    /// An unsigned manifest: newer LG firmware rejects the signed one, and Doctor Dudu does not present itself as LG's app.
    /// </summary>
    public static readonly string[] Permissions =
        ["READ_INSTALLED_APPS", "READ_RUNNING_APPS", "READ_APP_STATUS", "READ_COUNTRY_INFO", "READ_UPDATE_INFO", "READ_POWER_STATE", "LAUNCH"];

    public static string Hello(string id) => new JsonObject { ["id"] = id, ["type"] = "hello", ["payload"] = new JsonObject() }.ToJsonString();

    public static string Register(string id, string? clientKey)
    {
        var payload = new JsonObject
        {
            ["forcePairing"] = false,
            ["pairingType"] = "PROMPT",
            ["manifest"] = new JsonObject
            {
                ["manifestVersion"] = 1,
                ["appVersion"] = "1.0",
                ["permissions"] = new JsonArray(Permissions.Select(p => (JsonNode)p).ToArray()),
            },
        };
        if (clientKey is not null) payload["client-key"] = clientKey;
        return new JsonObject { ["id"] = id, ["type"] = "register", ["payload"] = payload }.ToJsonString();
    }

    public static string Request(string id, string uri, string? launchAppId = null)
    {
        if (!Allowed.TryGetValue(uri, out var payload)) throw new ArgumentException("Not an allowed LG request: " + uri, nameof(uri));
        if (launchAppId is not null)
        {
            if (uri != Launch || !Launchable.Contains(launchAppId)) throw new ArgumentException("Not an app Doctor Dudu may open: " + launchAppId, nameof(launchAppId));
            payload = "{\"id\":\"" + launchAppId + "\"}";
        }
        return new JsonObject { ["id"] = id, ["type"] = "request", ["uri"] = uri, ["payload"] = JsonNode.Parse(payload) }.ToJsonString();
    }

    /// <summary>Fields that identify the TV or the home network; removed from anything kept for diagnostics.</summary>
    public static readonly string[] IdentifyingKeys = ["device_id", "deviceUUID", "deviceId", "macAddress", "wiredInfo", "wifiInfo", "serialNumber", "serial", "client-key", "ipAddress"];

    public static string Scrub(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            Strip(node);
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "";
        }
        catch (JsonException)
        {
            return "(not JSON)";
        }
    }

    private static void Strip(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            foreach (var k in o.Select(kv => kv.Key).Where(k => IdentifyingKeys.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) o[k] = "(removed)";
            foreach (var kv in o.ToList()) Strip(kv.Value);
        }
        else if (node is JsonArray a) foreach (var x in a) Strip(x);
    }

    public static bool IsHomeNetworkAddress(string text, out IPAddress? address)
    {
        address = null;
        var parts = text.Trim().Split('.');
        if (parts.Length != 4 || !parts.All(p => p.Length is >= 1 and <= 3 && p.All(char.IsAsciiDigit) && (p.Length == 1 || p[0] != '0')
                && int.Parse(p, CultureInfo.InvariantCulture) <= 255)) return false;
        var b = parts.Select(p => byte.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        if (!(b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168))) return false;
        address = new IPAddress(b);
        return true;
    }
}

/// <summary>Turns SSAP replies into Doctor Dudu's report fields.</summary>
public static class WebOsParsers
{
    public static string? Str(JsonNode? p, string key) => p is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && s.Length < 200 ? s : null;

    public static bool Bool(JsonNode? p, string key) => p is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>getCurrentSWInformation: "major_ver" "05" + "minor_ver" "40.25" gives firmware 05.40.25.</summary>
    public static string? Firmware(JsonNode? p) => Str(p, "major_ver") is { } major && Str(p, "minor_ver") is { } minor ? $"{major}.{minor}" : null;

    public static IReadOnlyList<Application.LgApp> Apps(JsonNode? p)
    {
        if (p is not JsonObject o || o["apps"] is not JsonArray arr) return [];
        var list = new List<Application.LgApp>();
        foreach (var a in arr)
        {
            if (Str(a, "id") is not { } id || id.Length > 120 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) continue;
            list.Add(new Application.LgApp(id, Str(a, "title") ?? id, Str(a, "version"), Bool(a, "systemApp"), Bool(a, "removable"), (a is JsonObject ao && ao["visible"] is null) || Bool(a, "visible"))
            {
                Vendor = Str(a, "vendor") is { } v && !v.Contains('@') ? v : null, // keep company names, not contact emails
            });
        }
        return list.OrderBy(a => a.IsSystem).ThenBy(a => a.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
