using System.Globalization;
using System.Text.Json;
using Axe.Windows.Automation;

// Phase 18 accessibility scan (docs/ACCESSIBILITY.md). Usage:
//   ArchiveX.AccessibilityScan --pid <process id> --label <page name> --out <directory>
// Scans every top-level window of the process with the Axe.Windows rules and appends one JSON line per scan to
// <out>\scan-results.jsonl. Exit code: 0 = no errors, 1 = errors found, 2 = usage or scan failure.
//   ArchiveX.AccessibilityScan pseudo <en-US Resources.resw> <output Resources.resw>
// Writes a pseudo-localized copy of the resources (docs/LOCALIZATION.md).
if (args.Length == 3 && args[0] == "pseudo")
{
    var document = System.Xml.Linq.XDocument.Load(args[1]);
    var count = 0;
    foreach (var value in document.Root!.Elements("data").Select(d => d.Element("value")).OfType<System.Xml.Linq.XElement>())
    {
        value.Value = ArchiveX.Tools.PseudoLocalizer.Transform(value.Value);
        count++;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[2]))!);
    document.Save(args[2]);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"pseudo-localized {count} strings into {args[2]}"));
    return 0;
}

//   ArchiveX.AccessibilityScan pseudo-text <text>   (prints the pseudo-localized form, used by walk scripts to find controls)
if (args.Length == 2 && args[0] == "pseudo-text")
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine(ArchiveX.Tools.PseudoLocalizer.Transform(args[1]));
    return 0;
}

var options = ParseArguments(args);
if (options is null)
{
    Console.Error.WriteLine("usage: ArchiveX.AccessibilityScan --pid <id> --label <name> --out <directory>");
    return 2;
}

Directory.CreateDirectory(options.Value.Out);
try
{
    var config = Config.Builder.ForProcessId(options.Value.Pid)
        .WithOutputFileFormat(OutputFileFormat.A11yTest)
        .WithOutputDirectory(options.Value.Out)
        .WithAlwaysSaveTestFile()
        .Build();
    var scanner = ScannerFactory.CreateScanner(config);
    var output = scanner.Scan(new Axe.Windows.Automation.Data.ScanOptions(scanId: options.Value.Label));

    var errors = output.WindowScanOutputs
        .SelectMany(w => w.Errors)
        .Select(e => new ScanError(
            e.Rule.ID.ToString(),
            e.Rule.Description,
            Property(e.Element, "ControlType"),
            Property(e.Element, "Name"),
            Property(e.Element, "AutomationId"),
            Property(e.Element, "ClassName")))
        .ToList();

    var line = new ScanLine(
        options.Value.Label,
        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        typeof(Config).Assembly.GetName().Version?.ToString() ?? "unknown",
        output.WindowScanOutputs.Count,
        errors.Count,
        errors);
    var json = JsonSerializer.Serialize(line);
    File.AppendAllText(Path.Combine(options.Value.Out, "scan-results.jsonl"), json + Environment.NewLine);

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{options.Value.Label}: {errors.Count} error(s) in {line.Windows} window(s)"));
    foreach (var error in errors)
    {
        Console.WriteLine($"  {error.Rule} | {error.ControlType} | name='{error.Name}' | id='{error.AutomationId}' | {error.ClassName}");
    }

    return errors.Count == 0 ? 0 : 1;
}
catch (AxeWindowsAutomationException ex)
{
    Console.Error.WriteLine("scan failed: " + ex.Message);
    return 2;
}

static string Property(ElementInfo? element, string name) =>
    element?.Properties is { } properties && properties.TryGetValue(name, out var value) ? value : string.Empty;

static (int Pid, string Label, string Out)? ParseArguments(string[] args)
{
    int? pid = null;
    string? label = null;
    string? output = null;
    for (var i = 0; i + 1 < args.Length; i += 2)
    {
        switch (args[i])
        {
            case "--pid" when int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value):
                pid = value;
                break;
            case "--label":
                label = args[i + 1];
                break;
            case "--out":
                output = args[i + 1];
                break;
            default:
                return null;
        }
    }

    return pid is { } p && label is not null && output is not null ? (p, label, output) : null;
}

internal sealed record ScanError(string Rule, string Description, string ControlType, string Name, string AutomationId, string ClassName);

internal sealed record ScanLine(string Label, string ScannedAt, string AxeVersion, int Windows, int ErrorCount, IReadOnlyList<ScanError> Errors);
