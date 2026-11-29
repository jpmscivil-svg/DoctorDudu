using System.Text.RegularExpressions;

namespace DoctorDudu.Application;

/// <summary>Doctor Dudu's view of one app on an LG TV.</summary>
public enum LgVerdict
{
    /// <summary>An LG or partner extra: uninstall it unless you use it.</summary>
    UninstallCandidate,
    /// <summary>A streaming service or other app: keep it only if you use it on this TV.</summary>
    YourCall,
    /// <summary>Probably advertising-related (by Doctor Dudu's list or by its name). Settings may switch some of it off.</summary>
    AdPart,
    /// <summary>Part of webOS that the TV needs, or that does no harm. LG keeps it.</summary>
    PartOfWebOs,
}

public sealed record LgAppAdvice(LgApp App, LgVerdict Verdict, string Headline, string Why, string WhatToDo)
{
    public bool OnHomeScreen => App.Visible || !App.IsSystem;
}

/// <summary>
/// Forms a view of each LG app from what the TV itself reports: its title, whether it is a system app, and whether
/// LG lets it be removed. A short curated list names LG's own extras. Every verdict says what it rests on.
/// </summary>
public static partial class LgAdvisor
{
    /// <summary>Apps LG or its partners place on the home screen that are not mainstream UK streaming services (Doctor Dudu's list).</summary>
    private static readonly Dictionary<string, string> Extras = new(StringComparer.Ordinal)
    {
        ["com.miniclip.eightballpool"] = "A game LG puts on the home screen.",
        ["shortcutcopilot"] = "A shortcut to Microsoft Copilot that LG added to its TVs.",
        ["com.twin.app.gamingportal"] = "LG's game portal.",
        ["com.lgtvod.app"] = "LG's own film rental and purchase store.",
        ["com.twin.app.audiochannel"] = "LG's radio and music channels.",
        ["epoxyaisports"] = "An AI sports companion from a partner of LG.",
        ["com.lgtravel.app"] = "LG's travel videos.",
        ["com.lgshop.app35"] = "A shopping channel.",
        ["com.tubitv.ott.tubi"] = "Free films and TV with adverts.",
        ["ui30"] = "Rakuten's film rental and free channels with adverts.",
    };

    /// <summary>Mainstream services (UK): worth keeping if you watch them on the TV itself.</summary>
    private static readonly Dictionary<string, string> Services = new(StringComparer.Ordinal)
    {
        ["netflix"] = "Netflix.", ["amazon"] = "Prime Video.", ["youtube.leanback.v4"] = "YouTube.",
        ["com.disney.disneyplus-prod"] = "Disney+.", ["bbc.iplayer.3.0"] = "BBC iPlayer.", ["bbc.sounds.1.0"] = "BBC Sounds.",
        ["com.itvx.app"] = "ITVX.", ["com.channel4.ondemand"] = "Channel 4.", ["com.c5.accedo.app"] = "Channel 5.",
        ["tv.stv.player.lg.01"] = "STV Player.", ["now.tv"] = "NOW (Sky).", ["com.apple.appletv"] = "Apple TV.",
    };

    /// <summary>Built-in parts with something specific to say.</summary>
    private static readonly Dictionary<string, (LgVerdict Verdict, string What)> Known = new(StringComparer.Ordinal)
    {
        ["com.webos.app.discovery"] = (LgVerdict.PartOfWebOs, "LG's app store. Needed to install and update apps."),
        ["com.webos.app.lgchannels"] = (LgVerdict.AdPart, "LG Channels: free channels paid for by adverts, placed among your channels."),
        ["com.webos.app.universalqcard"] = (LgVerdict.AdPart, "A news and promotion card on the home screen."),
        ["com.webos.app.aipromotion"] = (LgVerdict.AdPart, "Promotions chosen by LG's AI."),
        ["com.webos.app.lifeonscreen"] = (LgVerdict.PartOfWebOs, "Art and photos shown when the TV is idle (LG Gallery+)."),
        ["com.webos.app.storagemanager"] = (LgVerdict.PartOfWebOs, "Memory Care: frees memory and storage on the TV."),
        ["com.webos.app.softwareupdate"] = (LgVerdict.PartOfWebOs, "Software Update."),
        ["com.webos.app.securitycenter"] = (LgVerdict.PartOfWebOs, "webOS Security Centre."),
        ["com.webos.app.cmp-client"] = (LgVerdict.PartOfWebOs, "Shows the TV's consent and privacy choices."),
    };

    public static LgAppAdvice Advise(LgApp app)
    {
        if (Known.TryGetValue(app.Id, out var k))
            return k.Verdict == LgVerdict.AdPart ? Ad(app, k.What + " (Doctor Dudu's list.)") : Part(app, k.What);
        if (app.IsSystem && AdTitle().IsMatch(app.Title + " " + app.Id))
            return Ad(app, $"The TV calls it \"{app.Title}\", so it looks advertising-related, judged by its name only.");
        // Removal is offered only where the TV itself says the app can be removed (DD-079).
        if (app.Removable)
        {
            if (Extras.TryGetValue(app.Id, out var extra))
                return new(app, LgVerdict.UninstallCandidate, "Uninstall unless you use it",
                    extra + " Not one of the main streaming services, and it takes a place on your home screen. (Doctor Dudu's list of LG extras.)",
                    Remove);
            if (Services.TryGetValue(app.Id, out var service))
                return new(app, LgVerdict.YourCall, "Keep if you watch it on this TV",
                    service + " If you watch it through your Mi Box or Shield instead, the copy on the TV is not needed. You can reinstall it from LG's app store any time.",
                    "Nothing, if you use it here. Otherwise: " + Remove);
            return new(app, LgVerdict.YourCall, "Keep if you use it",
                $"An app from {(string.IsNullOrWhiteSpace(app.Vendor) ? "the LG store" : app.Vendor)}. Doctor Dudu has no view on it beyond that: keep it if you use it.",
                "Nothing, if you use it. Otherwise: " + Remove);
        }
        if (!app.Removable && !app.IsSystem)
            return Part(app, "LG does not let it be removed.");
        return Part(app, app.Visible ? "A built-in part of webOS." : "A hidden built-in part of webOS.");
    }

    public static IReadOnlyList<LgAppAdvice> AdviseAll(IEnumerable<LgApp> apps) =>
        apps.Select(Advise).OrderBy(a => a.Verdict).ThenBy(a => a.App.Title, StringComparer.OrdinalIgnoreCase).ToList();

    private const string Remove = "On the TV, go to the home screen, highlight the app, press and hold OK, then choose Delete (the bin icon).";

    private static LgAppAdvice Ad(LgApp app, string what) => new(app, LgVerdict.AdPart, "Probably advertising-related",
        what + " Doctor Dudu has not seen it show adverts; this is a suspicion, not a finding."
        + (app.Removable ? "" : " The TV reports it cannot be removed."),
        "The Privacy steps (Live Plus, advertising, home promotion, user agreements) switch off what LG lets you switch off. Some adverts may remain; Doctor Dudu cannot promise to stop them all.");

    private static LgAppAdvice Part(LgApp app, string what) => new(app, LgVerdict.PartOfWebOs, "Part of the TV: LG keeps it",
        what, "Nothing to do.");

    [GeneratedRegex(@"\b(?:Ad|Ads|Advert\w*|Advertisement|Commercial|video ads|Promotion|Food Delivery|adapp|adhdmi\d|adoverlay\w*|videoads|overlaycontainer\w*|fooddelivery\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdTitle();
}
