using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DoctorDudu.Tests;

/// <summary>
/// Static checks of the WPF XAML that run on any OS. They do NOT replace compiling and running the UI on
/// Windows; they catch malformed XML, missing resource keys and binding paths that name no view-model property.
/// </summary>
public static partial class XamlStaticTests
{
    private static string Desktop()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DoctorDudu.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new CheckFailedException("repo root"), "src", "DoctorDudu.Desktop");
    }

    private static IEnumerable<string> XamlFiles() => Directory.EnumerateFiles(Desktop(), "*.xaml", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [GeneratedRegex(@"\{StaticResource (?<key>[A-Za-z0-9]+)\}")] private static partial Regex StaticRef();
    [GeneratedRegex(@"\{Binding (?:Path=)?(?<path>[A-Za-z_][A-Za-z0-9_.]*)")] private static partial Regex BindingPath();

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test("UI-static")]
    public static void Every_xaml_file_is_well_formed()
    {
        var files = XamlFiles().ToList();
        Check.True(files.Count >= 4, "xaml files found");
        foreach (var f in files) XDocument.Load(f);
    }

    [Test("UI-static")]
    public static void Every_static_resource_key_is_defined()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in XamlFiles())
            foreach (var e in XDocument.Load(f).Descendants())
                if (e.Attribute(X + "Key") is { } k) keys.Add(k.Value);
        foreach (var f in XamlFiles())
            foreach (Match m in StaticRef().Matches(File.ReadAllText(f)))
                Check.True(keys.Contains(m.Groups["key"].Value), $"{Path.GetFileName(f)}: StaticResource {m.Groups["key"].Value} is not defined");
    }

    [Test("UI-static")]
    public static void Every_binding_names_an_existing_property()
    {
        var presentation = typeof(Presentation.MainViewModel).Assembly;
        var names = presentation.GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name))
            .Concat(typeof(Evidence.Fetch.AllowedSource).GetProperties().Select(p => p.Name))
            .Concat(typeof(Application.WaitingDevice).GetProperties().Select(p => p.Name))
            .Concat(typeof(Evidence.Fetch.ResearchSourceResult).GetProperties().Select(p => p.Name))
            .Concat(typeof(Application.LgAppAdvice).GetProperties().Select(p => p.Name))
            .Concat(["DataContext", "Tag"])
            .ToHashSet(StringComparer.Ordinal);
        foreach (var f in XamlFiles())
        {
            foreach (Match m in BindingPath().Matches(File.ReadAllText(f)))
            {
                foreach (var segment in m.Groups["path"].Value.Split('.'))
                    Check.True(names.Contains(segment), $"{Path.GetFileName(f)}: binding segment '{segment}' matches no view-model property");
            }
        }
    }

    [Test("UI-static")]
    public static void Every_page_view_model_has_a_data_template()
    {
        var text = File.ReadAllText(Path.Combine(Desktop(), "Views", "Pages.xaml"));
        var pages = typeof(Presentation.PageViewModel).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Presentation.PageViewModel)) && !t.IsAbstract);
        foreach (var p in pages) Check.Contains($"{{x:Type p:{p.Name}}}", text, "template for " + p.Name);
    }

    [Test("UI-static")]
    public static void Device_change_buttons_follow_the_action_gate_in_xaml()
    {
        var text = File.ReadAllText(Path.Combine(Desktop(), "Views", "Pages.xaml"));
        Check.Contains("Content=\"{Binding Name}\" IsEnabled=\"{Binding IsAvailable}\" Command=\"{Binding Command}\"", text, "change buttons bound to the gate");
        Check.Contains("Content=\"Add device\" IsEnabled=\"False\"", text, "demo add-device button");
        var app = File.ReadAllText(Path.Combine(Desktop(), "App.xaml.cs"));
        Check.Contains("MessageBoxResult.No) == MessageBoxResult.Yes", app, "confirmation defaults to No");
    }
}
