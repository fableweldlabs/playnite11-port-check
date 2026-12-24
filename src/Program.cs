// Playnite 11 Port Check: lists what an add-on for Playnite 10 has to change for Playnite 11. Reads the add-on, writes one report.
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Fableweld.PortCheck;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var options = new Dictionary<string, string?>();
string? folder = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--out" or "--json" or "--sdk") { if (i + 1 >= args.Length) return Fail($"{args[i]} needs a path."); options[args[i]] = args[++i]; }
    else if (args[i] is "--selftest" or "--open" or "--verbose" or "--help" or "-h") options[args[i]] = "";
    else if (args[i].StartsWith("--")) return Fail($"Unknown option {args[i]}. Try --help.");
    else folder = args[i];
}

if (options.ContainsKey("--help") || options.ContainsKey("-h") || (folder == null && !options.ContainsKey("--selftest")))
{
    Console.WriteLine($"""
        Playnite 11 Port Check
        Lists what an add-on made for Playnite 10 has to change for Playnite 11.
        It only reads your add-on. Nothing is changed and nothing is sent anywhere.

          PortCheck <add-on folder>      (or drop the folder on PortCheck.exe)

          --out <file>    where to save the report (default: here, <folder name>-playnite11.html)
          --json <file>   also save the results as JSON
          --sdk <file>    compare with another Playnite.SDK.dll (built in: {Sdk.BundledVersion})
          --open          open the report when done
        """);
    if (args.Length == 0 && !Console.IsInputRedirected) { Console.WriteLine("\nPress Enter to close."); Console.ReadLine(); }
    return args.Length == 0 ? 1 : 0;
}

try
{
    var sdk = new Sdk(options.GetValueOrDefault("--sdk"));
    if (options.ContainsKey("--selftest"))
    {
        var bad = Guide.Map.Where(g => g.Value.To != null).SelectMany(g => g.Value.To!.Split('|').Where(t => !sdk.Exists(t)).Select(t => $"{g.Key} -> {t}")).ToList();
        bad.ForEach(Console.WriteLine);
        Console.WriteLine($"{Guide.Map.Count} guide entries, {bad.Count} pointing at something that isn't in the SDK.");
        return bad.Count == 0 ? 0 : 1;
    }

    folder = Path.GetFullPath(folder!.Trim('"'));
    if (!Directory.Exists(folder)) return Fail($"No folder at {folder}");
    var result = new Scan(sdk, folder.TrimEnd('\\')) { Verbose = options.ContainsKey("--verbose") }.Run();
    if (result.Files == 0 && result.Findings.Count == 0) return Fail("No C# files or extension.yaml found in that folder. Choose the folder with the add-on's source code.");

    var name = new DirectoryInfo(folder).Name;
    var output = Path.GetFullPath(options.GetValueOrDefault("--out") ?? $"{name}-playnite11.html");
    var data = new
    {
        name, sdk = options.TryGetValue("--sdk", out var own) ? Path.GetFileName(own) : Sdk.BundledVersion, date = DateTime.Now.ToString("yyyy-MM-dd"),
        files = result.Files, projects = result.Projects, warnings = result.Warnings, asyncMethods = result.AsyncMethods, findings = result.Findings
    };
    var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } });
    if (options.TryGetValue("--json", out var jsonFile)) File.WriteAllText(jsonFile!, json);

    // The default JSON encoder escapes < and >, so code in the add-on can't close the script tag.
    using var template = new StreamReader(typeof(Sdk).Assembly.GetManifestResourceStream("report.html")!);
    File.WriteAllText(output, template.ReadToEnd().Replace("__TITLE__", WebUtility.HtmlEncode(name)).Replace("__DATA__", json));

    var work = result.Findings.Where(f => f.Change != Change.Same).ToList();
    Console.WriteLine($"{name}: {result.Files} C# files read.");
    Console.WriteLine($"  {work.Count(f => f.Change == Change.Removed)} things with no direct replacement, {work.Count(f => f.Change == Change.Changed)} that changed, {result.Findings.Count(f => f.Change == Change.Same)} that stay the same.");
    Console.WriteLine($"  {work.SelectMany(f => f.Places).Select(p => (p.File, p.Line)).Distinct().Count()} lines affected, and {result.AsyncMethods.Count} methods that need to become async.");
    foreach (var w in result.Warnings) Console.WriteLine("  Note: " + w);
    Console.WriteLine($"Report: {output}");
    if (options.ContainsKey("--open")) Process.Start(new ProcessStartInfo(output) { UseShellExecute = true });
    return 0;
}
catch (Exception e) { return Fail(e.Message); }

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
