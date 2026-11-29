using System.Globalization;
using System.Net;
using System.Text;
using DoctorDudu.Application;

namespace DoctorDudu.Presentation;

/// <summary>
/// A one-page checklist for doing things on the TV itself, read on a phone. Self-contained HTML (no scripts from
/// elsewhere, no tracking); ticks are kept in the phone's browser when it allows it. It holds no address or
/// identifier of the TV, only its model, because it is saved to a folder that syncs to the cloud.
/// </summary>
public static class PhoneChecklist
{
    public static string FileName(LgTvReport r) =>
        "Doctor Dudu - " + Safe(r.Model?.Split('.')[0] ?? "LG TV") + " checklist.html";

    public static string ForLgTv(LgTvReport r, IReadOnlyList<LgAppAdvice> advice, IReadOnlyCollection<string> privacyDone)
    {
        var model = r.Model?.Split('.')[0] ?? "LG TV";
        var uninstall = advice.Where(a => a.Verdict == LgVerdict.UninstallCandidate).ToList();
        var yours = advice.Where(a => a.Verdict == LgVerdict.YourCall).ToList();
        var steps = LgPrivacy.Steps().Where(s => !privacyDone.Contains(s.Setting)).ToList();
        var ads = advice.Count(a => a.Verdict == LgVerdict.AdPart);

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en-GB\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(H(model)).Append(" checklist</title><style>")
          .Append("body{font:16px/1.45 system-ui,sans-serif;margin:0;padding:16px;background:#0d1117;color:#e6edf3}")
          .Append("h1{font-size:22px;margin:0 0 4px}h2{font-size:15px;letter-spacing:.06em;text-transform:uppercase;color:#2ec4b6;margin:26px 0 8px}")
          .Append(".muted{color:#8b949e;font-size:13px}label{display:flex;gap:12px;align-items:flex-start;padding:12px;margin:0 0 8px;background:#161b22;border-radius:10px}")
          .Append("input{width:22px;height:22px;flex:none;margin-top:2px;accent-color:#2ec4b6}input:checked+span{opacity:.45;text-decoration:line-through}")
          .Append(".how{display:block;color:#8b949e;font-size:13px;margin-top:3px}.box{background:#161b22;border-radius:10px;padding:12px;font-size:14px}")
          .Append("</style></head><body>");
        sb.Append("<h1>").Append(H(model)).Append("</h1><div class=\"muted\">From Doctor Dudu, read ")
          .Append(H(r.ReadAt.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture))).Append(". Tick things off as you go.</div>");

        sb.Append("<h2>Uninstall unless you use them (").Append(uninstall.Count).Append(")</h2>");
        sb.Append("<div class=\"box\">On the TV: Home button, highlight the app, press and hold OK, then choose Delete (the bin icon).</div><br>");
        foreach (var a in uninstall) Item(sb, "u:" + a.App.Id, a.App.Title, a.Why);
        if (uninstall.Count == 0) sb.Append("<div class=\"muted\">Nothing to uninstall.</div>");

        if (steps.Count > 0)
        {
            sb.Append("<h2>Privacy settings to switch off (").Append(steps.Count).Append(")</h2>");
            if (ads > 0) sb.Append("<div class=\"box\">This TV has ").Append(ads).Append(" built-in advertising parts LG does not let you remove. These settings switch most of them off.</div><br>");
            foreach (var s in steps) Item(sb, "p:" + s.Setting, s.Setting, s.What + " — " + s.Where);
        }

        sb.Append("<h2>Your call: keep only if you watch it on this TV (").Append(yours.Count).Append(")</h2>");
        foreach (var a in yours) Item(sb, "y:" + a.App.Id, a.App.Title, "If you watch it on your Mi Box or Shield instead, uninstall it here the same way.");

        sb.Append("<p class=\"muted\">Doctor Dudu cannot read the TV's privacy settings, so after you change them, tick them on the Privacy page in Doctor Dudu too.</p>");
        // Ticks survive a reload where the phone's browser allows storage; nothing leaves the phone.
        sb.Append("<script>(function(){var k='dd-checklist-").Append(H(Safe(model))).Append("';var s={};try{s=JSON.parse(localStorage.getItem(k)||'{}')}catch(e){}")
          .Append("document.querySelectorAll('input[data-id]').forEach(function(c){c.checked=!!s[c.dataset.id];c.addEventListener('change',function(){s[c.dataset.id]=c.checked;")
          .Append("try{localStorage.setItem(k,JSON.stringify(s))}catch(e){}})})})();</script>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void Item(StringBuilder sb, string id, string title, string how) =>
        sb.Append("<label><input type=\"checkbox\" data-id=\"").Append(H(id)).Append("\"><span><b>").Append(H(title)).Append("</b><span class=\"how\">")
          .Append(H(how)).Append("</span></span></label>");

    private static string H(string s) => WebUtility.HtmlEncode(s);

    private static string Safe(string s) => new(s.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray());
}
