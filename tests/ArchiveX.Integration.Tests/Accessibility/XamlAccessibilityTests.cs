using System.Xml.Linq;

namespace ArchiveX.Integration.Tests.Accessibility;

/// <summary>
/// Phase 18 static accessibility rules for every XAML file of the app (headless; runs in CI). They complement the Axe.Windows scan
/// of the running app (docs/ACCESSIBILITY.md): this test sees templates and collapsed parts the live scan cannot reach.
/// </summary>
public class XamlAccessibilityTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string AppRoot = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App");

    /// <summary>Controls that take keyboard focus or are read as an interactive role by screen readers.</summary>
    private static readonly HashSet<string> Interactive = new(StringComparer.Ordinal)
    {
        "Button", "ToggleButton", "HyperlinkButton", "AppBarButton", "AppBarToggleButton", "DropDownButton", "SplitButton",
        "RepeatButton", "ToggleSwitch", "CheckBox", "RadioButton", "ComboBox", "TextBox", "PasswordBox", "AutoSuggestBox",
        "NumberBox", "Slider", "ListView", "GridView", "ListBox", "TreeView", "MenuFlyoutItem", "ToggleMenuFlyoutItem",
        "MenuFlyoutSubItem", "RadioMenuFlyoutItem", "NavigationViewItem", "CalendarDatePicker", "DatePicker", "TimePicker",
        "RatingControl", "RichEditBox",
    };

    /// <summary>Properties whose value becomes (or falls back to) the UI Automation name.</summary>
    private static readonly string[] NameProperties =
    [
        "AutomationProperties.Name", "AutomationProperties.LabeledBy", "Content", "Header", "Label", "Text", "PlaceholderText",
    ];

    /// <summary>Visible literal text that is deliberately not translated (brand, units, symbols).</summary>
    private static readonly HashSet<string> NonTranslatable = new(StringComparer.Ordinal)
    {
        "ArchiveX", "X", " · ", ": ", "SHA-256 ", "1:1", "128 MB", "256 MB", "512 MB", "1 GB", "2 GB", "4 GB", "8 GB",
    };

    private static readonly string[] TextProperties =
    [
        "Text", "Content", "Header", "PlaceholderText", "Title", "ToolTipService.ToolTip", "AutomationProperties.Name",
        "AutomationProperties.HelpText", "OnContent", "OffContent", "Label", "Description", "PrimaryButtonText", "SecondaryButtonText",
        "CloseButtonText", "Message",
    ];

    /// <summary>Same name on controls that are never visible at the same time (reviewed in Phase 18, docs/ACCESSIBILITY.md).</summary>
    private static readonly HashSet<(string File, string Name)> NeverShownTogether =
    [
        ("LibraryPage.xaml", "Files"),             // list view or grid view, one at a time
        ("LibraryPage.xaml", "Add tag"),           // bulk panel (several selected) or details pane (one selected)
        ("LibraryPage.xaml", "Add to collection"), // same
    ];

    public static TheoryData<string> XamlFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in EnumerateXaml())
        {
            data.Add(Path.GetRelativePath(AppRoot, file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void Every_interactive_control_has_an_accessible_name(string file)
    {
        var resources = ResourceProperties();
        var problems = new List<string>();
        foreach (var element in XDocument.Load(Path.Combine(AppRoot, file), LoadOptions.SetLineInfo).Descendants())
        {
            var name = element.Name.LocalName;
            if (!Interactive.Contains(name) || HasNameSource(element, resources))
            {
                continue;
            }

            problems.Add($"{name} at line {((System.Xml.IXmlLineInfo)element).LineNumber}");
        }

        Assert.True(problems.Count == 0, $"{file}: controls without an accessible name: " + string.Join("; ", problems));
    }

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void Icon_only_buttons_have_an_explicit_name(string file)
    {
        var resources = ResourceProperties();
        var problems = new List<string>();
        foreach (var element in XDocument.Load(Path.Combine(AppRoot, file), LoadOptions.SetLineInfo).Descendants())
        {
            if (!Interactive.Contains(element.Name.LocalName) || !IsIconOnly(element))
            {
                continue;
            }

            var uid = (string?)element.Attribute(X + "Uid");
            var named = element.Attribute("AutomationProperties.Name") is not null
                || (uid is not null && resources.TryGetValue(uid, out var props) && props.Contains("AutomationProperties.Name"));
            if (!named)
            {
                problems.Add($"{element.Name.LocalName} at line {((System.Xml.IXmlLineInfo)element).LineNumber}");
            }
        }

        Assert.True(problems.Count == 0, $"{file}: icon-only controls need AutomationProperties.Name: " + string.Join("; ", problems));
    }

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void No_hard_coded_visible_text(string file)
    {
        var problems = new List<string>();
        foreach (var element in XDocument.Load(Path.Combine(AppRoot, file), LoadOptions.SetLineInfo).Descendants())
        {
            foreach (var property in TextProperties)
            {
                var value = (string?)element.Attribute(property);
                if (value is null || value.Length == 0 || value.StartsWith('{') || NonTranslatable.Contains(value))
                {
                    continue;
                }

                if (value.Any(char.IsLetter))
                {
                    problems.Add($"{element.Name.LocalName}.{property}=\"{value}\" at line {((System.Xml.IXmlLineInfo)element).LineNumber}");
                }
            }
        }

        Assert.True(problems.Count == 0, $"{file}: hard-coded text: " + string.Join("; ", problems));
    }

    [Fact]
    public void Focus_visuals_are_never_switched_off()
    {
        var offenders = EnumerateXaml()
            .SelectMany(f => XDocument.Load(f).Descendants().Select(e => (File: Path.GetFileName(f), Element: e)))
            .Where(x => (string?)x.Element.Attribute("UseSystemFocusVisuals") == "False"
                     || (string?)x.Element.Attribute("FocusVisualPrimaryThickness") == "0"
                     || (x.Element.Name.LocalName == "Setter" && (string?)x.Element.Attribute("Property") == "UseSystemFocusVisuals"
                         && (string?)x.Element.Attribute("Value") == "False"))
            .Select(x => $"{x.File}: {x.Element.Name.LocalName}")
            .ToArray();

        Assert.Empty(offenders);
    }

    /// <summary>Text inputs and lists: their Text/Content is a value or the items, never their name.</summary>
    private static readonly HashSet<string> NoContentName = new(StringComparer.Ordinal)
    {
        "TextBox", "PasswordBox", "AutoSuggestBox", "NumberBox", "RichEditBox", "ComboBox", "ListView", "GridView", "ListBox", "TreeView",
        "Slider", "CalendarDatePicker", "DatePicker", "TimePicker", "RatingControl", "ToggleSwitch",
    };

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void Controls_on_one_page_do_not_share_an_accessible_name(string file)
    {
        // Phase 18: Settings had two buttons both announced as "Refresh". Names come from the resources of each x:Uid.
        var en = XDocument.Load(Path.Combine(AppRoot, "Strings", "en-US", "Resources.resw")).Root!.Elements("data")
            .ToDictionary(d => d.Attribute("name")!.Value, d => d.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);
        var names = XDocument.Load(Path.Combine(AppRoot, file)).Descendants()
            .Where(e => Interactive.Contains(e.Name.LocalName) && e.Name.LocalName is not ("NavigationViewItem" or "MenuFlyoutItem" or "ToggleMenuFlyoutItem")
                && !e.Ancestors().Any(a => a.Name.LocalName == "DataTemplate"))
            .Select(e => (string?)e.Attribute(X + "Uid"))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal) // the same x:Uid twice is the same action (for example two "Open Recovery" links)
            .Select(uid => (Uid: uid, Name: en.GetValueOrDefault(uid + ".[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name")
                ?? en.GetValueOrDefault(uid + ".Content") ?? en.GetValueOrDefault(uid + ".Header")))
            .Where(x => x.Name is not null && !NeverShownTogether.Contains((Path.GetFileName(file), x.Name)))
            .GroupBy(x => x.Name!, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToArray();

        Assert.True(names.Length == 0, $"{file}: shared accessible names: " + string.Join(", ", names));
    }

    [Fact]
    public void Plain_items_controls_are_not_tab_stops()
    {
        // Phase 18 keyboard walk: every ItemsControl was an invisible tab stop without a UI Automation element.
        var theme = XDocument.Load(Path.Combine(AppRoot, "Styles", "Components.xaml")); // V1 UI Redesign: shared styles moved from Theme.xaml
        var style = theme.Root!.Elements().SingleOrDefault(e => e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "ItemsControl"
            && e.Attribute(X + "Key") is null);

        Assert.NotNull(style);
        Assert.Contains(style.Elements(), s => (string?)s.Attribute("Property") == "IsTabStop" && (string?)s.Attribute("Value") == "False");
        var overriding = EnumerateXaml()
            .SelectMany(f => XDocument.Load(f).Descendants().Where(e => e.Name.LocalName == "ItemsControl" && e.Attribute("Style") is not null)
                .Select(_ => Path.GetFileName(f)))
            .ToArray();
        Assert.Empty(overriding); // an explicit Style would drop the implicit one
    }

    private static bool HasNameSource(XElement element, Dictionary<string, HashSet<string>> resources)
    {
        var properties = NoContentName.Contains(element.Name.LocalName)
            ? NameProperties.Where(p => p is not ("Text" or "Content")).ToArray()
            : NameProperties;
        if (properties.Any(p => element.Attribute(p) is { Value.Length: > 0 }))
        {
            return true;
        }

        if ((string?)element.Attribute(X + "Uid") is { } uid && resources.TryGetValue(uid, out var props)
            && properties.Any(props.Contains))
        {
            return true;
        }

        // A ContentControl whose content contains text: UIA reads the text as the name.
        if (NoContentName.Contains(element.Name.LocalName))
        {
            return false;
        }

        return element.Descendants().Any(d => d.Name.LocalName is "TextBlock" or "Run"
            && (d.Attribute("Text") is not null || (string?)d.Attribute(X + "Uid") is { } childUid
                && resources.TryGetValue(childUid, out var childProps) && childProps.Contains("Text")));
    }

    private static bool IsIconOnly(XElement element)
    {
        if (element.Attribute("Content") is not null || element.Attribute("Label") is not null || element.Attribute("Text") is not null)
        {
            return false;
        }

        var children = element.Elements().Where(c => !c.Name.LocalName.Contains('.', StringComparison.Ordinal)).ToList();
        return children.Count == 1 && children[0].Name.LocalName is "FontIcon" or "SymbolIcon" or "PathIcon" or "BitmapIcon" or "Image";
    }

    /// <summary>x:Uid → the properties the en-US resources set for it (e.g. "Content", "AutomationProperties.Name").</summary>
    private static Dictionary<string, HashSet<string>> ResourceProperties()
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var resw = XDocument.Load(Path.Combine(AppRoot, "Strings", "en-US", "Resources.resw"));
        foreach (var data in resw.Root!.Elements("data"))
        {
            var key = data.Attribute("name")!.Value;
            var dot = key.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0)
            {
                continue;
            }

            var uid = key[..dot];
            var property = key[(dot + 1)..].Replace("[using:Microsoft.UI.Xaml.Automation]", string.Empty, StringComparison.Ordinal);
            if (!map.TryGetValue(uid, out var set))
            {
                map[uid] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(property);
        }

        return map;
    }

    private static IEnumerable<string> EnumerateXaml() =>
        Directory.GetFiles(AppRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
}
