// Reads both Playnite SDKs and works out what happened to each part of the old one.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Fableweld.PortCheck;

public enum Change { Same, Changed, Removed }

public record Verdict(string Key, Change Change, string Old, List<string> New, string Note, bool NowAsync);

public class Sdk
{
    public const string BundledVersion = "11.0.0-alpha14";
    public static readonly string Framework = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319");

    // In parameters and return types these old names simply became these, so on their own they don't make a method different.
    static readonly SymbolDisplayFormat Format = new(
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue,
        propertyStyle: SymbolDisplayPropertyStyle.NameOnly,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public List<MetadataReference> OldReferences { get; }
    readonly Dictionary<string, List<INamedTypeSymbol>> newTypes;
    readonly Dictionary<string, Verdict> cache = new();

    public Sdk(string? newSdk)
    {
        if (!Directory.Exists(Framework)) throw new Exception("The .NET Framework that comes with Windows wasn't found at " + Framework);
        OldReferences = Directory.GetFiles(Framework, "*.dll").Concat(Directory.GetFiles(Path.Combine(Framework, "WPF"), "*.dll"))
            .Where(IsAssembly).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
        OldReferences.Add(MetadataReference.CreateFromImage(Resource("Playnite.SDK.10.dll")));
        var reference = newSdk == null ? MetadataReference.CreateFromImage(Resource("Playnite.SDK.11.dll")) : MetadataReference.CreateFromFile(newSdk);
        var core = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var refs = Directory.GetFiles(core, "*.dll").Where(IsAssembly).Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).Append(reference);
        var assembly = CSharpCompilation.Create("new", references: refs).GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol
            ?? throw new Exception("That file isn't a readable SDK.");
        newTypes = AllTypes(assembly.GlobalNamespace).Where(t => t.DeclaredAccessibility == Accessibility.Public).GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.ToList());
        if (!newTypes.ContainsKey("IPlayniteApi")) throw new Exception("That file doesn't look like the Playnite 11 SDK.");
    }

    static byte[] Resource(string name)
    {
        using var s = typeof(Sdk).Assembly.GetManifestResourceStream(name)!;
        var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    public static bool IsAssembly(string file)
    {
        try
        {
            using var s = File.OpenRead(file);
            using var pe = new System.Reflection.PortableExecutable.PEReader(s);
            return pe.HasMetadata;
        }
        catch { return false; }
    }

    static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceOrTypeSymbol n) => n.GetMembers().SelectMany(m => m switch
    {
        INamedTypeSymbol t => AllTypes(t).Prepend(t),
        INamespaceSymbol s => AllTypes(s),
        _ => []
    });

    public static bool IsPlaynite(ISymbol? s) => s?.ContainingAssembly?.Name == "Playnite.SDK";

    static string MemberName(ISymbol m) => m is IPropertySymbol { IsIndexer: true } ? "this[]" : m is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : m.Name;

    public static string KeyOf(ISymbol s) => s is INamedTypeSymbol t ? t.Name : $"{s.ContainingType.Name}.{MemberName(s)}";

    IEnumerable<ISymbol> NewMembers(string type, string member)
    {
        if (!newTypes.TryGetValue(type, out var types)) yield break;
        foreach (var t in types)
            foreach (var level in Chain(t))
                foreach (var m in level.GetMembers())
                    if (m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal && MemberName(m) == member && !(m is IMethodSymbol { MethodKind: MethodKind.Constructor } && !SymbolEqualityComparer.Default.Equals(level, t)))
                        yield return m;
    }

    static IEnumerable<INamedTypeSymbol> Chain(INamedTypeSymbol t)
    {
        for (var b = t; b != null; b = b.BaseType) yield return b;
        foreach (var i in t.AllInterfaces) yield return i;
    }

    public bool Exists(string target)
    {
        if (target.EndsWith(".toml")) return true;
        var dot = target.IndexOf('.');
        return dot < 0 ? newTypes.ContainsKey(target) : NewMembers(target[..dot], target[(dot + 1)..]).Any();
    }

    static string Show(ISymbol s) => s is INamedTypeSymbol t ? $"{t.TypeKind.ToString().ToLowerInvariant()} {t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}" : $"{s.ContainingType.Name}: {s.ToDisplayString(Format)}";

    List<string> Describe(string target)
    {
        var dot = target.IndexOf('.');
        if (dot < 0 || target.EndsWith(".toml")) return [target];
        var found = NewMembers(target[..dot], target[(dot + 1)..]).Select(Show).Distinct().ToList();
        // Showing eight near-identical overloads helps nobody.
        return found.Count <= 4 ? found : [.. found.Take(4), $"and {found.Count - 4} more"];
    }

    public Verdict Judge(ISymbol s)
    {
        s = s is IMethodSymbol { ReducedFrom: { } full } ? full.OriginalDefinition : s.OriginalDefinition;
        var id = s.GetDocumentationCommentId() ?? s.ToDisplayString();
        return cache.TryGetValue(id, out var v) ? v : cache[id] = Work(s);
    }

    Verdict Work(ISymbol s)
    {
        var key = KeyOf(s);
        var old = Show(s);
        var advice = Guide.Map.GetValueOrDefault(key);

        // The advice was written for one SDK. If a newer one no longer has the target, say what is known and no more.
        var targets = advice?.To?.Split('|').Where(Exists).ToList() ?? [];
        var note = advice?.Note ?? "";
        if (advice?.To != null && targets.Count == 0) note = "The replacement this tool knew about isn't in the SDK you chose.";

        if (s is INamedTypeSymbol type)
        {
            if (advice != null && !(targets.Count == 1 && targets[0] == type.Name))
                return new(key, targets.Count > 0 ? Change.Changed : Change.Removed, old, targets.SelectMany(Describe).ToList(), note, false);
            if (newTypes.TryGetValue(type.Name, out var twins) && twins[0].ContainingType is { } home && type.ContainingType == null)
                return new(key, Change.Changed, old, [$"{home.Name}.{type.Name}"], $"Lives inside {home.Name} now. Nothing to do inside a class that derives from {home.Name}; elsewhere write {home.Name}.{type.Name}.", false);
            if (twins?[0] is { TypeKind: TypeKind.Class, IsAbstract: true } && !type.IsAbstract)
                return new(key, Change.Changed, old, [Show(twins[0])], note + (note == "" ? "" : " ") + "It is abstract now, so it can't be made with new. Use one of the classes that derive from it.", false);
            if (twins != null)
                return new(key, twins.Any(t => t.TypeKind == type.TypeKind) ? Change.Same : Change.Changed, old, [Show(twins[0])], note, false);
            return new(key, Change.Removed, old, [], "No type with this name in this SDK.", false);
        }

        if (advice != null)
        {
            var same = targets.Count == 1 && targets[0] == key && NewMembers(s.ContainingType.Name, MemberName(s)).Any(m => Shape(m) == Shape(s));
            return new(key, same ? Change.Same : targets.Count > 0 ? Change.Changed : Change.Removed, old, targets.SelectMany(Describe).ToList(), note, targets.Any(t => t.EndsWith("Async")));
        }

        var enumMember = s.ContainingType.TypeKind == TypeKind.Enum;
        foreach (var owner in Owners(s.ContainingType))
        {
            if (enumMember && newTypes.TryGetValue(owner, out var o) && o[0].TypeKind != TypeKind.Enum && owner != "BuiltInGameDataId") continue; // a value and a property that share a name
            var twins = NewMembers(owner, MemberName(s)).ToList();
            if (twins.Any(m => Shape(m) == Shape(s))) return new(key, Change.Same, old, [Show(twins.First(m => Shape(m) == Shape(s)))], "", false);
            if (twins.Count > 0) return new(key, Change.Changed, old, twins.Select(Show).Distinct().Take(4).ToList(), "Same name, but the types or parameters differ.", false);
            var asynchronous = NewMembers(owner, s.Name + "Async").ToList();
            if (asynchronous.Count > 0) return new(key, Change.Changed, old, asynchronous.Select(Show).Distinct().Take(4).ToList(), "Asynchronous now: call it with await.", true);
        }

        // Nothing with that name. Say what is known about its class instead.
        var parent = Judge(s.ContainingType);
        if (parent.Change == Change.Removed) return new(key, Change.Removed, old, [], parent.Note, false);
        if (enumMember) return new(key, Change.Changed, old, parent.New, parent.Note, false);
        var next = parent.Key == s.ContainingType.Name && newTypes.TryGetValue(Owners(s.ContainingType).First(), out var n) ? n[0] : null;
        var has = next == null ? [] : Chain(next).Where(IsPlaynite).SelectMany(t => t.GetMembers()).Where(m => m.DeclaredAccessibility == Accessibility.Public && m.CanBeReferencedByName && m is IPropertySymbol or IFieldSymbol or IMethodSymbol { IsOverride: false }).Select(m => m.Name).Distinct().ToList();
        var known = has.Count is > 0 and <= 14 ? $"{next!.Name} has: {string.Join(", ", has)}." : next != null ? $"Not found on {next.Name}." : $"See {s.ContainingType.Name}.";
        return new(key, Change.Removed, old, [], known, false);
    }

    IEnumerable<string> Owners(INamedTypeSymbol t)
    {
        if (Guide.Map.TryGetValue(t.Name, out var a) && a.To != null)
            foreach (var n in a.To.Split('|').Where(x => !x.Contains('.'))) yield return n;
        yield return t.Name;
    }

    static string Shape(ISymbol s) => s switch
    {
        IMethodSymbol m => $"{Name(m.ReturnType)}`{m.Arity}({string.Join(",", m.Parameters.Select(p => p.RefKind + Name(p.Type)))})",
        IPropertySymbol p => Name(p.Type) + "[" + string.Join(",", p.Parameters.Select(x => Name(x.Type))) + "]",
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enum",
        IFieldSymbol f => Name(f.Type) + "[]",
        _ => s.Kind.ToString()
    };

    static string Name(ITypeSymbol t)
    {
        var text = t.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(new SymbolDisplayFormat(genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters, miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes));
        return text;
    }
}
