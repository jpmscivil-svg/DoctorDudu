using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Presentation;
using DoctorDudu.Simulation;

namespace DoctorDudu.Tests;

public static class PresentationTests
{
    private static async Task<(MainViewModel Vm, Workspace Ws, TempDir Dir, IReadOnlyDictionary<Guid, CommandLog> Logs)> Start()
    {
        var dir = new TempDir();
        var sources = DemoFleet.CreateSources(TimeProvider.System, out var logs);
        var ws = new Workspace(sources, dir.File("record.db"), TimeProvider.System);
        var vm = new MainViewModel(ws);
        await vm.InitializeAsync();
        return (vm, ws, dir, logs);
    }

    [Test]
    public static async Task Demo_starts_on_apps_with_both_boxes_scanned_and_clearly_labelled()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            Check.True(vm.IsDemo, "demo");
            Check.Contains("DEMO", vm.DemoBanner);
            Check.Equal("Demo Box A", vm.SelectedDevice!.Alias);
            Check.True(vm.CurrentPage is AppsPageViewModel, "starts on Apps");
            Check.True(vm.Devices.All(d => d.Model.Contains("DD-Box S", StringComparison.Ordinal)), "same model");
            Check.False(vm.Devices[0].Firmware == vm.Devices[1].Firmware, "different firmware");
            Check.True(vm.Devices.All(d => d.IdentityLabel == "Identity tier B"), "placeholder serial -> tier B, unique fingerprints");
        }
    }

    [Test]
    public static async Task Needs_decision_is_the_default_filter_and_keep_moves_an_app_out_of_it()
    {
        var (vm, ws, dir, logs) = await Start();
        using (dir) using (ws)
        {
            var apps = vm.AppsPage;
            Check.Equal(AppFilter.NeedsDecision, apps.SelectedFilter.Filter);
            var before = apps.Rows.Count;
            Check.True(before > 0, "something needs a decision");
            Check.False(apps.Rows.Any(r => r.PackageId == "com.android.systemui"), "protected apps do not need a decision");
            var target = apps.Rows.First(r => r.PackageId == "com.demo.oem.analytics");
            apps.SelectedRow = target;
            var commandsBefore = logs[DemoFleet.BoxA].Entries.Count;
            apps.Detail!.KeepCommand.Execute(null);
            Check.Equal(before - 1, apps.Rows.Count, "row left the needs-decision list");
            Check.Equal("You chose: Keep", apps.SelectedRow!.DecisionText);
            Check.Equal(commandsBefore, logs[DemoFleet.BoxA].Entries.Count, "recording a decision sends no device command");
            Check.Contains("Nothing was changed", vm.StatusText);
            Check.True(apps.Detail.Actions.All(a => a.Reason.Length > 0), "every device action explains why it is unavailable");
            Check.True(apps.Detail.Actions.All(a => !a.IsAvailable), "demo boxes offer no device change");
        }
    }

    [Test]
    public static async Task Search_filters_and_unreadable_rows_are_visible_not_hidden()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            vm.SelectedDevice = vm.Devices[1];
            var apps = vm.AppsPage;
            apps.SelectedFilter = apps.Filters.First(f => f.Filter == AppFilter.Unreadable);
            Check.True(apps.Rows.Count >= 2, "box B has ambiguous and denied packages");
            Check.True(apps.Rows.All(r => r.StateTone == Tone.Warning), "shown with a warning tone and text");
            apps.SelectedFilter = apps.Filters.First(f => f.Filter == AppFilter.All);
            apps.SearchText = "launcher";
            Check.Equal(1, apps.Rows.Count);
            Check.Equal("Google TV Home", apps.Rows[0].DisplayName);
        }
    }

    [Test]
    public static async Task Health_has_no_score_and_reports_unsupported_thermal_on_box_B()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            vm.SelectedDevice = vm.Devices[1];
            var cards = vm.HealthPage.Cards;
            Check.False(cards.Any(c => c.Title.Contains("score", StringComparison.OrdinalIgnoreCase)), "no health score");
            var thermal = cards.Single(c => c.Title == "Thermal status");
            Check.Equal("Not available", thermal.Value);
            Check.Contains("not a speed score", cards.Single(c => c.Title == "Memory available").Detail);
        }
    }

    [Test]
    public static async Task Configurations_show_ambiguous_null_and_unsupported_honestly()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            var a = vm.SettingsPage.Rows;
            Check.True(a.Any(r => r.Status.StartsWith("Ambiguous", StringComparison.Ordinal)), "box A has an ambiguous null");
            vm.SelectedDevice = vm.Devices[1];
            Check.True(vm.SettingsPage.Rows.Any(r => r.Status.Contains("Not supported", StringComparison.Ordinal)), "box B unsupported read");
        }
    }

    [Test]
    public static async Task Investigate_shows_checked_claims_and_online_research_off()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            var row = vm.AppsPage.Rows.First(r => r.PackageId == "com.demo.oem.analytics");
            await vm.InvestigatePage.LoadAsync(row.Item);
            Check.True(vm.InvestigatePage.Claims.Count >= 3, "claims");
            Check.Equal("Off", vm.InvestigatePage.OnlineStatus);
            Check.Contains("Catalogue explanation", vm.InvestigatePage.ModeText);
            Check.True(vm.InvestigatePage.TrustedSources.Count >= 5, "allowlist shown");
        }
    }

    [Test]
    public static async Task Medical_record_shows_scans_firmware_and_decisions_newest_first()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            var row = vm.AppsPage.Rows.First();
            vm.AppsPage.SelectedRow = row;
            vm.AppsPage.Detail!.MarkInvestigateCommand.Execute(null);
            var events = vm.RecordPage.Events;
            Check.Equal("Decision", events[0].Kind);
            Check.True(events.Any(e => e.Kind == "Firmware"), "firmware recorded");
            Check.True(events.Any(e => e.Kind == "Added" && e.Summary.Contains("simulated", StringComparison.Ordinal)), "demo labelled in history");
        }
    }

    [Test]
    public static void Raw_values_are_shown_in_plain_words_with_the_raw_value_kept()
    {
        Check.Equal("30 min", Formatting.SettingValue("screen_off_timeout", "1800000"));
        Check.Equal("Never", Formatting.SettingValue("screen_off_timeout", "2147483647"));
        Check.Equal("Off", Formatting.SettingValue("stay_on_while_plugged_in", "0"));
        Check.Equal("On: AC, USB", Formatting.SettingValue("stay_on_while_plugged_in", "3"));
        Check.Equal("1.0×", Formatting.SettingValue("window_animation_scale", "1.0"));
        Check.Equal("0.5×", Formatting.SettingValue("window_animation_scale", "0.5"));
        Check.Equal("Off", Formatting.SettingValue("window_animation_scale", "0"));
        Check.Equal("weird", Formatting.SettingValue("screen_off_timeout", "weird"));
        Check.Equal("Normal", Formatting.Thermal("Thermal Status: 0").Value);
        Check.Equal("Severe", Formatting.Thermal("Thermal Status: 3").Value);
        Check.Equal("odd text", Formatting.Thermal("odd text").Value);
    }

    [Test]
    public static async Task Suggestion_filters_hide_what_you_already_settled()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            var apps = vm.AppsPage;
            var candidates = apps.Filters.First(f => f.Filter == AppFilter.Candidates);
            apps.SelectedFilter = candidates;
            var before = candidates.Count;
            Check.True(before > 0, "box A has candidates");
            var row = apps.Rows.First();
            apps.SelectedRow = row;
            apps.Detail!.KeepCommand.Execute(null);
            Check.Equal(before - 1, apps.Filters.First(f => f.Filter == AppFilter.Candidates).Count, "a kept app leaves the candidates filter");
            Check.False(apps.Rows.Any(r => r.PackageId == row.PackageId), "and is not listed there");
            Check.True(apps.Filters.First(f => f.Filter == AppFilter.Kept).Count >= 1, "it is under You chose Keep");

            vm.SelectedDevice = vm.Devices[1];
            Check.True(vm.AppsPage.Filters.First(f => f.Filter == AppFilter.SwitchedOff).Count >= 1, "box B has an app switched off");
            apps.SelectedFilter = apps.Filters.First(f => f.Filter == AppFilter.All);
            var off = apps.Rows.Where(r => r.Item.State?.EnabledState == EnabledState.DisabledUser).ToList();
            Check.True(off.All(r => r.IsSettled && !r.NeedsDecision), "switched-off apps count as settled");
        }
    }

    [Test("G1")]
    public static async Task An_app_already_switched_off_is_never_called_a_candidate_to_switch_off()
    {
        var (vm, ws, dir, _) = await Start();
        using (dir) using (ws)
        {
            var apps = vm.AppsPage;
            apps.SelectedFilter = apps.Filters.First(f => f.Filter == AppFilter.All);
            foreach (var row in apps.Rows.Where(r => r.Item.State is { Installed: true, EnabledState: EnabledState.DisabledUser or EnabledState.Disabled }))
                Check.False(row.SuggestionText == "Candidate to switch off", row.PackageId);
            Check.True(apps.Rows.Any(r => r.SuggestionText == "Candidate to switch off"), "candidates that are on are still shown as candidates");
        }
    }
}
