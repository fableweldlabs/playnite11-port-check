// Checks the tool against the compiler: binds real add-on code to the old SDK and to the new one, and compares with what the tool says.
// Usage: Test <Playnite.SDK.dll 11> <CommunityToolkit.Mvvm.dll> <add-on folder>...
using System.Text.RegularExpressions;
using Fableweld.PortCheck;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var sdk = new Sdk(null);
var packs = @"C:\Program Files\dotnet\packs";
var refs = new[] { "Microsoft.NETCore.App.Ref", "Microsoft.WindowsDesktop.App.Ref" }
    .SelectMany(p => Directory.GetFiles(Path.Combine(Directory.GetDirectories(Path.Combine(packs, p), "10.*").Last(), "ref", "net10.0"), "*.dll"))
    .Append(args[0]).Append(args[1]).Where(Sdk.IsAssembly).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
int agree = 0, skipped = 0;
var wrongSame = new Dictionary<string, List<string>>();
var wrongChanged = new Dictionary<string, List<string>>();

foreach (var project in args.Skip(2).SelectMany(d => Directory.GetFiles(d, "*.csproj", SearchOption.AllDirectories)))
{
    var dir = Path.GetDirectoryName(project)!;
    var files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories).Where(f => !Regex.IsMatch(f, @"\\(bin|obj)\\") && new FileInfo(f).Length < 200_000).ToList();
    if (files.Count is 0 or > 400) continue;
    var before = new List<SyntaxTree>(); var after = new List<SyntaxTree>();
    foreach (var f in files)
    {
        // Same length swap, so every position stays put.
        var text = File.ReadAllText(f);
        before.Add(CSharpSyntaxTree.ParseText(text, path: f));
        after.Add(CSharpSyntaxTree.ParseText(Regex.Replace(text, @"(using\s+)(Playnite\.SDK[\w.]*)(\s*;)", m => m.Groups[1].Value + "Playnite".PadRight(m.Groups[2].Length) + m.Groups[3].Value).Replace("Playnite.SDK.Models.", "Playnite           .").Replace("Playnite.SDK.", "Playnite    ."), path: f));
    }
    var extra = CSharpSyntaxTree.ParseText("global using Playnite.WebViews;");
    var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
    var old = CSharpCompilation.Create("a", before, sdk.OldReferences, options);
    var now = CSharpCompilation.Create("a", after.Append(extra), refs, options);
    for (var i = 0; i < before.Count; i++)
    {
        var a = old.GetSemanticModel(before[i], true); var b = now.GetSemanticModel(after[i], true);
        foreach (var node in before[i].GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (node.IsVar || node.Ancestors().Any(x => x is UsingDirectiveSyntax)) continue;
            var symbol = a.GetSymbolInfo(node).Symbol;
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } c) symbol = c.ContainingType;
            if (!Sdk.IsPlaynite(symbol) || symbol is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol)) continue;
            var twin = after[i].GetRoot().FindToken(node.SpanStart).Parent as SimpleNameSyntax;
            if (twin == null) { skipped++; continue; }

            // A member can only be judged if what it hangs on is still understood.
            if (symbol is not INamedTypeSymbol)
            {
                var receiver = twin.Parent switch { MemberAccessExpressionSyntax m when m.Name == twin => m.Expression, MemberBindingExpressionSyntax => twin.Ancestors().OfType<ConditionalAccessExpressionSyntax>().First().Expression, _ => null };
                if (receiver == null || b.GetTypeInfo(receiver).Type is null or IErrorTypeSymbol) { skipped++; continue; }
            }
            var info = b.GetSymbolInfo(twin); // an overload that doesn't fit leaves Symbol empty
            var found = info.Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } k ? k.ContainingType : info.Symbol;
            var argumentsBroken = symbol is IMethodSymbol && twin.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && call.ArgumentList.Arguments.Any(x => b.GetTypeInfo(x.Expression).Type is IErrorTypeSymbol || (b.GetTypeInfo(x.Expression).Type == null && b.GetSymbolInfo(x.Expression).Symbol == null));
            if (found == null && argumentsBroken) { skipped++; continue; }
            var binds = Sdk.IsPlaynite(found) && !Equals(found!.Kind, SymbolKind.ErrorType);
            var says = sdk.Judge(symbol!).Change == Change.Same;
            var where = $"{Path.GetFileName(files[i])}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            if (binds == says) { agree++; continue; }
            var bag = says ? wrongSame : wrongChanged;
            var key = Sdk.KeyOf(symbol!);
            if (!bag.TryGetValue(key, out var list)) bag[key] = list = [];
            list.Add(where);
        }
    }
}
Console.WriteLine($"{agree} uses where the tool and the compiler agree, {skipped} the compiler couldn't judge.");
void Show(string title, Dictionary<string, List<string>> bag) { Console.WriteLine($"{title}: {bag.Values.Sum(v => v.Count)}"); foreach (var (k, v) in bag.OrderByDescending(x => x.Value.Count)) Console.WriteLine($"  {k} x{v.Count}  {string.Join(" ", v.Take(2))}"); }
Show("Tool says the same, compiler can't find it", wrongSame);
Show("Tool says changed, compiler still accepts the name", wrongChanged);
