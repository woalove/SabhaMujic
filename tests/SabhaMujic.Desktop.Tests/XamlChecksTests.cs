using System.Reflection;
using System.Text.RegularExpressions;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels;

namespace SabhaMujic.Desktop.Tests;

/// <summary>
/// Static checks of the WPF project's XAML, which can't be run on Linux: every resource key and icon name used is
/// defined, the icon font is gone, colours live only in Themes/, and binding paths name real view-model properties
/// (catches typos and renamed properties that would only fail silently at runtime on Windows).
/// </summary>
public partial class XamlChecksTests
{
    private static readonly string DesktopDir = Path.Combine(RepoRoot(), "src", "SabhaMujic.Desktop");

    private static IEnumerable<string> XamlFiles() =>
        Directory.EnumerateFiles(DesktopDir, "*.xaml", SearchOption.AllDirectories).Where(NotBuildOutput);

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(DesktopDir, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".xaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
            .Where(NotBuildOutput);

    [Fact]
    public void Every_static_and_dynamic_resource_key_is_defined()
    {
        var shared = Directory.EnumerateFiles(Path.Combine(DesktopDir, "Themes"), "*.xaml").SelectMany(Keys).ToHashSet();
        var missing = new List<string>();
        foreach (var file in XamlFiles())
        {
            var text = File.ReadAllText(file);
            var local = Keys(file).ToHashSet();
            foreach (Match m in ResourceReference().Matches(text))
            {
                var key = m.Groups["key"].Value;
                if (!shared.Contains(key) && !local.Contains(key))
                {
                    missing.Add($"{Path.GetFileName(file)}: {key}");
                }
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void Every_icon_kind_used_exists_in_Icons_xaml()
    {
        var icons = File.ReadAllText(Path.Combine(DesktopDir, "Themes", "Icons.xaml"));
        var defined = IconKey().Matches(icons).Select(m => m.Groups["name"].Value).ToHashSet();
        Assert.True(defined.Count >= 40, "Icons.xaml defines the icon set");

        var used = new List<(string File, string Kind)>();
        foreach (var file in XamlFiles())
        {
            var text = File.ReadAllText(file);
            used.AddRange(KindAttribute().Matches(text).Select(m => (Path.GetFileName(file), m.Groups["kind"].Value)));
            used.AddRange(KindSetter().Matches(text).Select(m => (Path.GetFileName(file), m.Groups["kind"].Value)));
        }

        foreach (var file in Directory.EnumerateFiles(DesktopDir, "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            used.AddRange(KindInCode().Matches(File.ReadAllText(file))
                .SelectMany(m => m.Groups["kind"].Captures.Select(c => (Path.GetFileName(file), c.Value))));
        }

        Assert.NotEmpty(used);
        Assert.Empty(used.Where(u => !defined.Contains(u.Kind)).Select(u => $"{u.File}: {u.Kind}"));
    }

    [Fact]
    public void Icon_geometries_use_only_the_path_mini_language()
    {
        var icons = File.ReadAllText(Path.Combine(DesktopDir, "Themes", "Icons.xaml"));
        foreach (Match m in IconKey().Matches(icons))
        {
            var data = m.Groups["data"].Value.Trim();
            Assert.Matches(@"^(F[01] )?M[0-9MmLlHhVvCcSsQqTtAaZz .,\-]+$", data);
        }
    }

    [Fact]
    public void The_icon_font_is_gone()
    {
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f) is var t &&
                        (t.Contains("&#xE", StringComparison.Ordinal) || t.Contains("Segoe MDL2", StringComparison.Ordinal) ||
                         t.Contains("Segoe Fluent Icons", StringComparison.Ordinal) || t.Contains("IconFont", StringComparison.Ordinal)))
            .Select(Path.GetFileName)
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Hex_colours_live_only_in_Themes()
    {
        var themes = Path.Combine(DesktopDir, "Themes") + Path.DirectorySeparatorChar;
        var offenders = SourceFiles()
            .Where(f => !f.StartsWith(themes, StringComparison.Ordinal))
            .SelectMany(f => HexColour().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}"))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Binding_paths_name_real_properties()
    {
        // Every public property of the view models and DTOs, plus the WPF properties bound by name.
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            "DataContext", "IsOpen", "IsChecked", "ActualWidth", "Topmost", "PlacementTarget", "Tag", "Title",
            "IsSubmenuOpen", "IsDropDownOpen", "CellsOffset", "TextColumnWidth",
        };
        foreach (var assembly in new[] { typeof(ShellViewModel).Assembly, typeof(TrackDto).Assembly })
        {
            foreach (var type in assembly.GetExportedTypes())
            {
                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    names.Add(property.Name);
                }
            }
        }

        var unknown = new List<string>();
        foreach (var file in XamlFiles())
        {
            foreach (Match m in BindingExpression().Matches(File.ReadAllText(file)))
            {
                var body = m.Groups["body"].Value;
                var path = BindingPath(body);
                if (path is null || path.StartsWith('(') || path.Length == 0)
                {
                    continue; // {Binding} or an attached property
                }

                var segments = path.Split('.');
                var relative = body.Contains("ElementName", StringComparison.Ordinal) || body.Contains("RelativeSource", StringComparison.Ordinal);
                if (relative && segments[0] != "DataContext")
                {
                    continue; // a WPF element property (checked by the list above when it matters)
                }

                foreach (var segment in segments.Skip(relative ? 1 : 0))
                {
                    var name = Regex.Replace(segment, @"\[\d+\]$", "");
                    if (name.Length > 0 && !names.Contains(name))
                    {
                        unknown.Add($"{Path.GetFileName(file)}: {path}");
                        break;
                    }
                }
            }
        }

        Assert.Empty(unknown);
    }

    private static string? BindingPath(string body)
    {
        body = body.Trim();
        if (body.Length == 0)
        {
            return null;
        }

        var explicitPath = Regex.Match(body, @"(?:^|,\s*)Path=(?<p>[^,}]+)");
        if (explicitPath.Success)
        {
            return explicitPath.Groups["p"].Value.Trim();
        }

        var first = body.Split(',')[0].Trim();
        return first.Contains('=', StringComparison.Ordinal) ? null : first;
    }

    private static IEnumerable<string> Keys(string file) =>
        KeyDefinition().Matches(File.ReadAllText(file)).Select(m => m.Groups["key"].Value);

    private static bool NotBuildOutput(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
        !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SabhaMujic.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("SabhaMujic.slnx not found above the test directory.");
    }

    [GeneratedRegex(@"\{(?:StaticResource|DynamicResource)\s+(?<key>[A-Za-z][A-Za-z0-9_.]*)\s*\}")]
    private static partial Regex ResourceReference();

    [GeneratedRegex(@"x:Key=""(?<key>[^""{]+)""")]
    private static partial Regex KeyDefinition();

    [GeneratedRegex(@"<Geometry\s+x:Key=""Icon\.(?<name>[A-Za-z0-9]+)(?:\.Fill)?""\s*>(?<data>[^<]*)</Geometry>")]
    private static partial Regex IconKey();

    [GeneratedRegex(@"<c:Icon\b[^>]*?\sKind=""(?<kind>[A-Za-z0-9]+)""")]
    private static partial Regex KindAttribute();

    [GeneratedRegex(@"<Setter\s+Property=""Kind""\s+Value=""(?<kind>[A-Za-z0-9]+)""")]
    private static partial Regex KindSetter();

    [GeneratedRegex(@"\.Kind\s*=[^;]*?(?:""(?<kind>[A-Za-z0-9]+)""[^;]*?)+;")]
    private static partial Regex KindInCode();

    [GeneratedRegex(@"(?<![&\w])#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3})\b")]
    private static partial Regex HexColour();

    [GeneratedRegex(@"\{Binding(?<body>(?:[^{}]|\{[^{}]*\})*)\}")]
    private static partial Regex BindingExpression();
}
