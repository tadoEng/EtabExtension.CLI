// CM-1 probe A0, part 1: what Roslyn reports about the installed ETABSv1 metadata (no ETABS process).
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

static class MetadataProbe
{
    public static void Run(string dll, string[] signaturesOf)
    {
        var refs = Closed.References(dll);
        var comp = CSharpCompilation.Create("meta", references: refs);
        var etabsRef = refs.Single(r => r.Display == dll);
        var asm = (IAssemblySymbol)comp.GetAssemblyOrModuleSymbol(etabsRef)!;
        Console.WriteLine($"assembly identity: {asm.Identity}");
        var types = All(asm.GlobalNamespace).Where(t => t.DeclaredAccessibility == Accessibility.Public).ToList();
        Console.WriteLine($"public types: {types.Count} = interfaces {types.Count(t => t.TypeKind == TypeKind.Interface)} + enums {types.Count(t => t.TypeKind == TypeKind.Enum)} + classes {types.Count(t => t.TypeKind == TypeKind.Class)} + other {types.Count(t => t.TypeKind is not (TypeKind.Interface or TypeKind.Enum or TypeKind.Class))}");
        var ifaces = types.Where(t => t.TypeKind == TypeKind.Interface).ToList();
        var methods = ifaces.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).Where(m => m.MethodKind == MethodKind.Ordinary).ToList();
        var props = ifaces.SelectMany(t => t.GetMembers().OfType<IPropertySymbol>()).ToList();
        var ps = methods.SelectMany(m => m.Parameters).ToList();
        Console.WriteLine($"interface methods: {methods.Count}; properties: {props.Count} (with setter {props.Count(p => p.SetMethod != null)}); events: {ifaces.Sum(t => t.GetMembers().OfType<IEventSymbol>().Count())}");
        Console.WriteLine($"parameters: {ps.Count}; ref {ps.Count(p => p.RefKind == RefKind.Ref)}; out {ps.Count(p => p.RefKind == RefKind.Out)}; in {ps.Count(p => p.RefKind == RefKind.In)}; optional {ps.Count(p => p.IsOptional)}; params-array {ps.Count(p => p.IsParams)}");
        var overloaded = ifaces.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary).GroupBy(m => m.Name).Where(g => g.Count() > 1).Select(g => t.Name + "." + g.Key)).ToList();
        Console.WriteLine($"overloaded method names: {overloaded.Count} {string.Join(", ", overloaded.Take(10))}");
        Console.WriteLine($"max parameter count: {methods.Max(m => m.Parameters.Length)}; return int {methods.Count(m => m.ReturnType.SpecialType == SpecialType.System_Int32)}, void {methods.Count(m => m.ReturnsVoid)}, other {methods.Count(m => !m.ReturnsVoid && m.ReturnType.SpecialType != SpecialType.System_Int32)}");
        var inherits = ifaces.Where(t => t.AllInterfaces.Length > 0).Select(t => t.Name + ":" + string.Join("+", t.AllInterfaces.Select(i => i.Name))).ToList();
        Console.WriteLine("void methods: " + string.Join(", ", methods.Where(m => m.ReturnsVoid).Select(m => m.ContainingType.Name + "." + m.Name)) + "; non-int returns: " + string.Join(", ", methods.Where(m => !m.ReturnsVoid && m.ReturnType.SpecialType != SpecialType.System_Int32).Select(m => m.ContainingType.Name + "." + m.Name + ":" + m.ReturnType.Name)));
        Console.WriteLine($"interfaces with base interfaces: {inherits.Count} {string.Join(", ", inherits.Take(8))}");
        foreach (var s in signaturesOf)
        {
            var (tn, mn) = (s[..s.IndexOf('.')], s[(s.IndexOf('.') + 1)..]);
            var t = types.Single(x => x.Name == tn);
            foreach (var m in t.GetMembers(mn)) Console.WriteLine($"  sig {tn}.{m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}");
        }
    }

    public static IEnumerable<INamedTypeSymbol> All(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers()) yield return t;
        foreach (var n in ns.GetNamespaceMembers()) foreach (var t in All(n)) yield return t;
    }
}
