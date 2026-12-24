// Goes through an add-on's folder and collects every use of the old SDK, plus the other things Playnite 11 changes. Only reads files.
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Fableweld.PortCheck;

public record Place(string File, int Line, string Code);

public class Finding
{
    public required string Key { get; init; }
    public required string Kind { get; init; }   // sdk, project, dotnet
    public required Change Change { get; init; }
    public string Old { get; init; } = "";
    public List<string> New { get; init; } = [];
    public string Note { get; init; } = "";
    public List<Place> Places { get; } = [];
}

public class Result
{
    public string Root = "";
    public int Files, Projects;
    public List<Finding> Findings = [];
    public List<string> Warnings = [];
    public List<Place> AsyncMethods = [];
}

public class Scan(Sdk sdk, string root)
{
    static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "packages", "node_modules", ".git", ".vs" };
    const int LongTable = 300;
    public bool Verbose;
    readonly Result result = new() { Root = root };
    readonly Dictionary<string, Finding> findings = new();
    readonly HashSet<string> seen = new();
    readonly HashSet<string> asyncSeen = new();
    readonly Dictionary<string, CSharpCompilation> built = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase);
    List<string> all = [];

    public Result Run()
    {
        all = Walk(root).ToList();
        var projects = all.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
        result.Projects = projects.Count;
        foreach (var p in projects) Compile(p, []);

        // Files no project mentions (or a folder with no project at all) are still worth reading.
        var covered = built.Values.SelectMany(c => c.SyntaxTrees).Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = all.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !covered.Contains(f)).ToList();
        if (loose.Count > 0)
        {
            built["(loose files)"] = Create("loose", loose, sdk.OldReferences);
            if (projects.Count > 0) result.Warnings.Add($"{loose.Count} C# files aren't part of any project here. They were read too, but with less certainty.");
        }

        foreach (var c in built.Values)
            foreach (var tree in c.SyntaxTrees)
                if (IsInside(tree.FilePath))
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    if (Verbose) Console.Error.Write(Short(tree.FilePath));
                    ReadCode(c.GetSemanticModel(tree, true), tree);
                    if (Verbose) Console.Error.WriteLine($"  {clock.ElapsedMilliseconds} ms");
                }

        result.Files = built.Values.SelectMany(c => c.SyntaxTrees).Select(t => t.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(IsInside);
        foreach (var f in all) ReadOther(f);
        missing.ExceptWith(projects.Select(p => Path.GetFileNameWithoutExtension(p))); // tests that point at the add-on's own build
        if (missing.Count > 0) result.Warnings.Add("These packages weren't found on this PC, so some uses of Playnite next to them may be missing from the list: " + string.Join(", ", missing.Order()) + ". Build the add-on once, then check again.");
        result.Findings = findings.Values.OrderByDescending(f => f.Change).ThenByDescending(f => f.Places.Count).ThenBy(f => f.Key).ToList();
        return result;
    }

    bool IsInside(string file) => file.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    static IEnumerable<string> Walk(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir)) yield return f;
        foreach (var d in Directory.EnumerateDirectories(dir))
            if (!SkipFolders.Contains(Path.GetFileName(d)) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                foreach (var f in Walk(d)) yield return f;
    }

    static CSharpCompilation Create(string name, IEnumerable<string> files, IEnumerable<MetadataReference> refs) => CSharpCompilation.Create(name,
        files.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ["DEBUG", "TRACE"]), f)),
        refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

    CSharpCompilation? Compile(string project, HashSet<string> open)
    {
        project = Path.GetFullPath(project);
        if (built.TryGetValue(project, out var done)) return done;
        if (!File.Exists(project) || !open.Add(project)) return null;

        XDocument xml;
        try { xml = XDocument.Load(project); }
        catch (Exception e) { result.Warnings.Add($"{Path.GetFileName(project)} couldn't be read: {e.Message}"); return null; }

        var dir = Path.GetDirectoryName(project)!;
        var files = new List<string>();
        void AddItems(XDocument x, string from)
        {
            foreach (var c in Named(x, "Compile")) if (c.Attribute("Include")?.Value is { } inc) files.AddRange(Expand(from, inc));
        }
        AddItems(xml, dir);
        if (xml.Root?.Attribute("Sdk") != null)
        {
            var nested = all.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Select(f => Path.GetDirectoryName(f)! + "\\").Where(d => d.Length > dir.Length + 1).ToList();
            files.AddRange(Walk(dir).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !nested.Any(n => f.StartsWith(n, StringComparison.OrdinalIgnoreCase))));
            var removed = Named(xml, "Compile").Select(c => c.Attribute("Remove")?.Value).OfType<string>().SelectMany(r => Expand(dir, r)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            files.RemoveAll(removed.Contains);
        }
        foreach (var import in Named(xml, "Import"))
            if (import.Attribute("Project")?.Value is { } p && p.EndsWith(".projitems", StringComparison.OrdinalIgnoreCase))
            {
                var path = Path.GetFullPath(Path.Combine(dir, p.Replace("$(MSBuildThisFileDirectory)", "")));
                if (File.Exists(path)) AddItems(XDocument.Load(path), Path.GetDirectoryName(path)!);
            }

        var refs = new List<MetadataReference>(sdk.OldReferences);
        foreach (var r in Named(xml, "ProjectReference"))
            if (r.Attribute("Include")?.Value is { } inc && Compile(Path.Combine(dir, inc), open) is { } other) refs.Add(other.ToMetadataReference());
        foreach (var r in Named(xml, "Reference"))
        {
            var hint = r.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value;
            if (hint == null || IsSdk(Path.GetFileNameWithoutExtension(hint))) continue;
            var path = Path.GetFullPath(Path.Combine(dir, hint));
            if (File.Exists(path) && Sdk.IsAssembly(path)) refs.Add(MetadataReference.CreateFromFile(path));
            else if (PackageFromHint(hint) is { } package) refs.AddRange(package); // older projects name a packages folder that may not be there
            else missing.Add(Path.GetFileNameWithoutExtension(hint));
        }
        foreach (var r in Named(xml, "PackageReference"))
        {
            var id = r.Attribute("Include")?.Value;
            if (id == null || IsSdk(id) || id.StartsWith("Microsoft.NETFramework.ReferenceAssemblies", StringComparison.OrdinalIgnoreCase)) continue;
            var version = r.Attribute("Version")?.Value ?? r.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value;
            var dlls = PackageDlls(id, version);
            if (dlls == null) missing.Add(id); else refs.AddRange(dlls);
        }
        return built[project] = Create(Path.GetFileNameWithoutExtension(project), files, refs);
    }

    static bool IsSdk(string name) => name.Equals("PlayniteSDK", StringComparison.OrdinalIgnoreCase) || name.Equals("Playnite.SDK", StringComparison.OrdinalIgnoreCase);
    static IEnumerable<XElement> Named(XDocument x, string name) => x.Descendants().Where(e => e.Name.LocalName == name);

    static IEnumerable<string> Expand(string dir, string include)
    {
        foreach (var part in include.Replace("$(MSBuildThisFileDirectory)", "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Contains("$(")) continue;
            if (!part.Contains('*')) { yield return Path.GetFullPath(Path.Combine(dir, part)); continue; }
            var fixedPart = part[..part.IndexOf('*')];
            var start = Path.GetFullPath(Path.Combine(dir, fixedPart.Contains('\\') || fixedPart.Contains('/') ? fixedPart[..(fixedPart.LastIndexOfAny(['\\', '/']) + 1)] : "."));
            if (!Directory.Exists(start)) continue;
            var pattern = Path.GetFileName(part);
            foreach (var f in Directory.EnumerateFiles(start, pattern == "**" ? "*.cs" : pattern, part.Contains("**") ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)) yield return f;
        }
    }

    static readonly string PackageRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    static IEnumerable<MetadataReference>? PackageDlls(string id, string? version)
    {
        var dir = Path.Combine(PackageRoot, id.ToLowerInvariant());
        if (!Directory.Exists(dir)) return null;
        var pick = version != null && Directory.Exists(Path.Combine(dir, version)) ? Path.Combine(dir, version) : Directory.GetDirectories(dir).OrderBy(d => d).LastOrDefault();
        if (pick == null) return null;
        var lib = Path.Combine(pick, "lib");
        if (!Directory.Exists(lib)) return []; // build tools only
        var best = new[] { "net462", "net461", "net46", "net452", "net451", "net45", "net40", "netstandard2.0", "netstandard1.3", "net35", "net20" }.Select(f => Path.Combine(lib, f)).FirstOrDefault(Directory.Exists);
        return best == null ? null : Directory.GetFiles(best, "*.dll").Where(Sdk.IsAssembly).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
    }

    static IEnumerable<MetadataReference>? PackageFromHint(string hint)
    {
        var m = Regex.Match(hint.Replace('/', '\\'), @"packages\\(?<id>.+?)\.(?<v>\d+(\.\d+)+[^\\]*)\\lib\\", RegexOptions.IgnoreCase);
        return m.Success ? PackageDlls(m.Groups["id"].Value, m.Groups["v"].Value) : null;
    }

    // ---- C# ----

    void ReadCode(SemanticModel model, SyntaxTree tree)
    {
        var text = tree.GetText();
        // Built-in data tables can have thousands of rows alike. Reading the first ones is enough, and reading all can take minutes.
        var skip = tree.GetRoot().DescendantNodes().OfType<InitializerExpressionSyntax>().Where(i => i.Expressions.Count > LongTable).SelectMany(i => i.Expressions.Skip(LongTable)).Cast<SyntaxNode>().ToHashSet();
        if (skip.Count > 0) result.Warnings.Add($"{Short(tree.FilePath)} has a very long table. Only its first {LongTable} rows were read.");
        foreach (var node in tree.GetRoot().DescendantNodes(n => !skip.Contains(n)).Where(n => !skip.Contains(n)))
        {
            switch (node)
            {
                case UsingDirectiveSyntax u when u.Name?.ToString() is { } n && (n == "Playnite" || n.StartsWith("Playnite.SDK")):
                    AddNamespace(tree, text, u.SpanStart);
                    break;
                case SimpleNameSyntax name when !name.IsVar && !name.Ancestors().Any(a => a is UsingDirectiveSyntax):
                    var info = model.GetSymbolInfo(name);
                    if (info.Symbol is INamespaceSymbol { Name: "SDK", ContainingNamespace.Name: "Playnite" }) AddNamespace(tree, text, name.SpanStart);
                    ReadSymbol(model, name, info.Symbol ?? info.CandidateSymbols.FirstOrDefault(), tree, text);
                    break;
                case ElementAccessExpressionSyntax e:
                    ReadSymbol(model, e, model.GetSymbolInfo(e).Symbol, tree, text);
                    break;
                case BaseObjectCreationExpressionSyntax c when model.GetSymbolInfo(c) is var i && (i.Symbol ?? i.CandidateSymbols.FirstOrDefault()) is IMethodSymbol ctor && Sdk.IsPlaynite(ctor):
                    if (!ctor.IsImplicitlyDeclared && sdk.Judge(ctor.ContainingType).Change == Change.Same) Report(ctor, c, tree, text);
                    break;
                case MethodDeclarationSyntax m when model.GetDeclaredSymbol(m) is { } method:
                    var based = method.OverriddenMethod;
                    while (based?.OverriddenMethod != null && !Sdk.IsPlaynite(based)) based = based.OverriddenMethod;
                    if (Sdk.IsPlaynite(based)) Report(based!, m, tree, text, m.Identifier.SpanStart);
                    else foreach (var i in method.ContainingType.AllInterfaces.Where(Sdk.IsPlaynite))
                        foreach (var im in i.GetMembers().OfType<IMethodSymbol>())
                            if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(im), method)) Report(im, m, tree, text, m.Identifier.SpanStart);
                    break;
                case PropertyDeclarationSyntax p when model.GetDeclaredSymbol(p)?.OverriddenProperty is { } op && Sdk.IsPlaynite(op):
                    Report(op, p, tree, text, p.Identifier.SpanStart);
                    break;
            }
        }
    }

    static readonly HashSet<string> CollectionCalls = ["Add", "Remove"];

    void ReadSymbol(SemanticModel model, SyntaxNode node, ISymbol? symbol, SyntaxTree tree, SourceText text)
    {
        if (symbol is null or INamespaceSymbol or ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ITypeParameterSymbol) return;
        if (symbol is IAliasSymbol a) symbol = a.Target;
        if (Sdk.IsPlaynite(symbol))
        {
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } attribute) symbol = attribute.ContainingType; // [DontSerialize]
            if (symbol is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol) Report(symbol, node, tree, text);
            return;
        }

        // Games.Add(game) and Games.Remove(game) come from ICollection<T>, so they don't look like Playnite's.
        if (symbol is IMethodSymbol m && CollectionCalls.Contains(m.Name) && m.ContainingType.Name == "ICollection" && node.Parent is MemberAccessExpressionSyntax access
            && model.GetTypeInfo(access.Expression).Type is { Name: "IItemCollection" } t && Sdk.IsPlaynite(t))
        {
            Report(t.GetMembers(m.Name).First(), node, tree, text);
            return;
        }
        ReadDotNet(symbol, node, tree, text);
    }

    void Report(ISymbol symbol, SyntaxNode node, SyntaxTree tree, SourceText text, int at = -1)
    {
        var v = sdk.Judge(symbol);
        var position = at < 0 ? (node is ElementAccessExpressionSyntax e ? e.ArgumentList.SpanStart : node.SpanStart) : at;
        Add(new Finding { Key = v.Key, Kind = "sdk", Change = v.Change, Old = v.Old, New = v.New, Note = v.Note }, tree, text, position);

        // A call that became async makes the method around it async as well.
        if (v.NowAsync && node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>() is { } around && !around.Modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            var name = around is MethodDeclarationSyntax md ? md.Identifier.SpanStart : around.SpanStart;
            var place = At(tree, text, name);
            if (asyncSeen.Add(place.File + ":" + place.Line)) result.AsyncMethods.Add(place);
        }
    }

    // A short list of .NET differences that bite add-ons. Not a full .NET upgrade check.
    void ReadDotNet(ISymbol s, SyntaxNode node, SyntaxTree tree, SourceText text)
    {
        var type = (s as INamedTypeSymbol ?? s.ContainingType)?.ToDisplayString();
        var (key, change, note) = (type, s.Name) switch
        {
            ("System.Diagnostics.Process", "Start") when s is IMethodSymbol { Parameters: [{ Type.SpecialType: SpecialType.System_String }, ..] } => ("Process.Start(text)", Change.Changed, "Opening a web address or document this way fails on modern .NET. Use new ProcessStartInfo(…) { UseShellExecute = true }. Starting an .exe is fine."),
            ("System.Diagnostics.ProcessStartInfo", _) when s is INamedTypeSymbol => ("ProcessStartInfo", Change.Changed, "UseShellExecute is off by default now. Set it to true if you open web addresses or documents, or relied on the old default."),
            ("System.Runtime.Serialization.Formatters.Binary.BinaryFormatter", _) => ("BinaryFormatter", Change.Removed, "Always throws on .NET 9 and later. Save as JSON instead."),
            ("System.Threading.Thread", "Abort") => ("Thread.Abort", Change.Removed, "Throws on modern .NET. Use a CancellationToken."),
            ("System.AppDomain", "CreateDomain") => ("AppDomain.CreateDomain", Change.Removed, "Throws on modern .NET. Use a separate process or AssemblyLoadContext."),
            ("System.Web.Script.Serialization.JavaScriptSerializer", _) => ("JavaScriptSerializer", Change.Removed, "Not in .NET 10. Use System.Text.Json."),
            ("System.Text.Encoding", "Default") => ("Encoding.Default", Change.Changed, "Means UTF-8 now, not the Windows code page. Old files may read differently."),
            _ when s is IMethodSymbol { Name: "BeginInvoke" or "EndInvoke", ContainingType.TypeKind: TypeKind.Delegate } => ("delegate BeginInvoke", Change.Removed, "Throws on modern .NET. Use Task.Run."),
            _ => (null, Change.Same, "")
        };
        if (key != null) Add(new Finding { Key = key, Kind = "dotnet", Change = change, Old = s.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat), Note = note }, tree, text, node.SpanStart);
    }

    // ---- Everything else ----

    void ReadOther(string file)
    {
        var name = Path.GetFileName(file);
        var ext = Path.GetExtension(file).ToLowerInvariant();
        void Tell(string key, Change change, string note, int line = 1, string code = "", params string[] now) =>
            AddPlace(new Finding { Key = key, Kind = "project", Change = change, New = [.. now], Note = note }, new Place(Short(file), line, code));

        if (name.Equals("extension.yaml", StringComparison.OrdinalIgnoreCase))
        {
            var lines = File.ReadAllLines(file);
            Tell("extension.yaml", Change.Changed, "Rewrite it as TOML. Keys are lower case, and there is no Type. Icons for the library and its client have their own rules.", 1, lines.FirstOrDefault(l => l.StartsWith("Id")) ?? "", "extension.toml");
            var script = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^Type:\s*'?""?Script", RegexOptions.IgnoreCase));
            if (script >= 0) Tell("PowerShell add-on", Change.Removed, "Playnite 11 has no script add-ons. This has to be rewritten in C#. A C# add-on can still run PowerShell through CreatePowerShellRuntime.", script + 1, lines[script].Trim());
        }
        else if (ext == ".csproj")
        {
            var text = File.ReadAllLines(file);
            if (!text.Any(l => l.Contains("<TargetFrameworkVersion") || Regex.IsMatch(l, @"<TargetFrameworks?>net4"))) return;
            var line = Array.FindIndex(text, l => l.Contains("<TargetFramework"));
            Tell("Project targets .NET Framework", Change.Changed, "The author suggests making a fresh project with Toolbox and moving your code into it, rather than converting this one.", line + 1, text[line].Trim(), "<TargetFramework>net10.0-windows</TargetFramework>", "<PackageReference Include=\"Playnite.SDK\" /> from nuget.playnite.link");
        }
        else if (ext == ".xaml")
        {
            var lines = File.ReadAllLines(file);
            if (Regex.IsMatch(file, @"\\Localization\\[^\\]+\.xaml$", RegexOptions.IgnoreCase))
            {
                Tell("Text files (.xaml)", Change.Changed, "Translations use Fluent now: name = text, one per line.", 1, name, "Localization\\en_US.ftl");
                return;
            }
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("clr-namespace:Playnite.SDK")) Tell("XAML: Playnite.SDK namespace", Change.Changed, "Point it at the new namespace.", i + 1, lines[i].Trim(), "clr-namespace:Playnite;assembly=Playnite.SDK");
                if (Regex.IsMatch(lines[i], @"(Dynamic|Static)Resource\s+LOC")) Tell("XAML: LOC… text", Change.Changed, "Text no longer comes from resources.", i + 1, lines[i].Trim(), "{p:LocString {x:Static p:LocId.your_text}}");
                if (lines[i].Contains("{PluginSettings ") || lines[i].Contains(":PluginSettings ")) Tell("XAML: PluginSettings", Change.Removed, "No matching markup extension found in this SDK.", i + 1, lines[i].Trim());
            }
        }
    }

    // ---- Collecting ----

    string Short(string file) => IsInside(file) ? Path.GetRelativePath(root, file) : file;

    Place At(SyntaxTree tree, SourceText text, int position)
    {
        var line = text.Lines.GetLineFromPosition(position);
        var code = line.ToString().Trim();
        return new(Short(tree.FilePath), line.LineNumber + 1, code.Length > 160 ? code[..160] + "…" : code);
    }

    void Add(Finding f, SyntaxTree tree, SourceText text, int position)
    {
        if (seen.Add($"{f.Kind}|{f.Key}|{f.Old}|{tree.FilePath}|{position}")) AddPlace(f, At(tree, text, position)); // shared files are read once per project
    }

    void AddNamespace(SyntaxTree tree, SourceText text, int position) => Add(new Finding
    {
        Key = "Playnite.SDK namespace", Kind = "sdk", Change = Change.Changed, Old = "namespaces Playnite.SDK, .Models, .Plugins, .Events, .Data",
        New = ["namespace Playnite", "namespace Playnite.WebViews (web views only)"], Note = "One using line covers nearly everything now."
    }, tree, text, position);

    void AddPlace(Finding f, Place p)
    {
        // Overloads of one method are one job, unless they end differently.
        var id = $"{f.Kind}|{f.Key}|{f.Change}|{string.Join('|', f.New)}";
        if (!findings.TryGetValue(id, out var known)) findings[id] = known = f;
        if (known.Places.Count == 0 || known.Places[^1] != p) known.Places.Add(p); // once per line
    }
}
