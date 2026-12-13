// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using EtabExtension.ScriptHost.Contract;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Reads ETABSv1.dll metadata to generate the deny manifest and callable member inventory,
/// verify interface families and inspect Cardex documentation. Generation is deterministic.
/// </summary>
public static partial class PolicyGenerator
{
    public const string ManifestSchemaId = "scripthost.denied-members.v1";

    /// <summary>The metadata of one ETABSv1 DLL.</summary>
    public sealed class EtabsMetadata
    {
        private EtabsMetadata(IAssemblySymbol assembly, IReadOnlyList<INamedTypeSymbol> types, string path)
        {
            Assembly = assembly;
            Types = types;
            Path = path;
        }

        public IAssemblySymbol Assembly { get; }

        public IReadOnlyList<INamedTypeSymbol> Types { get; }

        public string Path { get; }

        public IEnumerable<INamedTypeSymbol> Interfaces => Types.Where(t => t.TypeKind == TypeKind.Interface);

        public INamedTypeSymbol? Type(string name) => Types.FirstOrDefault(t => t.Name == name);

        public static EtabsMetadata Read(string dll)
        {
            var comp = CSharpCompilation.Create("policy-gen", references: [.. ScriptCompiler.ClosedReferences(dll)]);
            var asm = comp.References.Select(comp.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
                .Single(a => a.Name == ScriptCompiler.EtabsAssemblyName);
            var types = AllTypes(asm.GlobalNamespace).Where(t => t.DeclaredAccessibility == Accessibility.Public)
                .OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
            return new EtabsMetadata(asm, types, dll);
        }

        private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
        {
            foreach (var t in ns.GetTypeMembers()) yield return t;
            foreach (var n in ns.GetNamespaceMembers())
            {
                foreach (var t in AllTypes(n)) yield return t;
            }
        }
    }

    /// <summary>Generates denied-members.v23.json from the DLL (the expansion of DeniedEtabsTypes + DeniedEtabsMembers).</summary>
    public static byte[] GenerateDeniedManifest(string dll)
    {
        var meta = EtabsMetadata.Read(dll);
        var byFamily = SymbolPolicy.EtabsManifestFamilies.ToDictionary(f => f, _ => new SortedSet<string>(StringComparer.Ordinal));
        foreach (var member in PublicMembers(meta))
        {
            var row = MemberPolicy.Describe(member);
            if (SymbolPolicy.EtabsDenial(member.ContainingType.Name, member.Name, row.Access) is { } family)
                byFamily[family].Add(row.Member);
        }

        var file = new DeniedManifestFile(
            ManifestSchemaId,
            new EtabsApiIdentity(meta.Assembly.Identity.GetDisplayName(), FileVersionInfo.GetVersionInfo(dll).FileVersion ?? string.Empty, Json.Sha256Hex(File.ReadAllBytes(dll))),
            SymbolPolicy.EtabsManifestFamilies.Length,
            byFamily.Values.Sum(s => s.Count),
            SymbolPolicy.EtabsManifestFamilies.Select(f => new DeniedFamilyEntry(f, byFamily[f].Count, [.. byFamily[f]],
                f == DenyFamily.EtabsModelLock ? SymbolPolicy.ExistingModelUnlock : null)).ToList());
        var json = JsonSerializer.Serialize(file, Json.Pretty) + "\n";
        return System.Text.Encoding.UTF8.GetBytes(json);
    }

    /// <summary>Interfaces of the DLL with no family, and table rows that name no interface of the DLL.</summary>
    public static (IReadOnlyList<string> Unmapped, IReadOnlyList<string> Extra) CheckFamilies(string dll)
    {
        var meta = EtabsMetadata.Read(dll);
        var names = meta.Interfaces.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        var unmapped = names.Where(n => ApiFamilies.Of(n) is null).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var extra = ApiFamilies.Interfaces.Where(n => !names.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        return (unmapped, extra);
    }

    private static IEnumerable<ISymbol> PublicMembers(EtabsMetadata meta) =>
        meta.Types.Where(t => t.TypeKind != TypeKind.Enum).SelectMany(t => t.GetMembers())
            .Where(m => m.DeclaredAccessibility == Accessibility.Public && (m is IPropertySymbol
                || m is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor }));

    private static MemberPolicyRow[] CallableRows(EtabsMetadata meta) =>
        PublicMembers(meta)
            .Where(m => SymbolPolicy.EtabsDenial(m.ContainingType.Name, m.Name, MemberPolicy.Describe(m).Access) is null)
            .Select(MemberPolicy.Describe)
            .Distinct()
            .OrderBy(row => row.Member, StringComparer.Ordinal)
            .ToArray();

    public static byte[] GenerateMemberPolicy(string dll)
    {
        var meta = EtabsMetadata.Read(dll);
        var rows = CallableRows(meta);
        var header = JsonSerializer.Serialize(new { schema = MemberPolicy.SchemaId,
            etabsApi = FileVersionInfo.GetVersionInfo(dll).FileVersion, rowCount = rows.Length }, Json.Pretty);
        var lines = rows.Select(row => "    " + JsonSerializer.Serialize(row, Json.Strict));
        var json = header[..^2] + ",\n  \"rows\": [\n" + string.Join(",\n", lines) + "\n  ]\n}\n";
        return System.Text.Encoding.UTF8.GetBytes(json);
    }

    public static IReadOnlyList<string> CheckMemberPolicy(string dll, MemberPolicy policy)
    {
        var expected = CallableRows(EtabsMetadata.Read(dll));
        return [.. expected.Except(policy.Rows).Select(row => $"missing or changed metadata: {row.Member}"),
            .. policy.Rows.Except(expected).Select(row => $"unexpected metadata: {row.Member}")];
    }

    /// <summary><c>int</c>, <c>void</c> or <c>other</c> (a property counts as other).</summary>
    public static string ReturnKind(ISymbol member) => member switch
    {
        IMethodSymbol { ReturnsVoid: true } => "void",
        IMethodSymbol m when m.ReturnType.SpecialType == SpecialType.System_Int32 => "int",
        _ => "other",
    };

    /// <summary>A row the generator proposes for review; it counts only after the reviewer signs it.</summary>
    public sealed record Proposal(MemberPolicyRow Row, string CardexPage, string ReturnEvidence, IReadOnlyList<string> Flags);

    [GeneratedRegex(@"Returns? (zero|0)\b[^.]*\b(success|executes correctly|successfully)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusText();

    [GeneratedRegex(@"\b(file ?name|file path|path ?name|folder|directory|external program|executable|url|hyperlink|excel|csv|xml file|import(s|ed)? from|export(s|ed)? to|launch(es)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalWords();

    [GeneratedRegex(@"^(\w+)\.(\w+) (Method|Property)$", RegexOptions.CultureInvariant)]
    private static partial Regex PageTitle();

    /// <summary>
    /// Proposes rows for <paramref name="members"/>: family from <see cref="ApiFamilies"/>; access <c>read</c> for a
    /// property or a <c>Get*</c> / <c>Count*</c> method, else <c>write</c>; returns from the Cardex page's "Return Value"
    /// text (csiStatus only when the page says zero means success, data for non-int returns and properties, NO proposal
    /// for an int without that text); effect <c>modelData</c> unless a string parameter or the page text names a file,
    /// path, program or URL (then <c>unclassified</c>, flagged). <paramref name="cardexPagesJsonl"/> is Cardex's
    /// <c>pages.jsonl</c> of the ETABS 23.3 corpus.
    /// </summary>
    public static IReadOnlyList<Proposal> Propose(string dll, IEnumerable<string> members, string cardexPagesJsonl)
    {
        var meta = EtabsMetadata.Read(dll);
        var pages = new Dictionary<string, (string Id, string Text)>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(cardexPagesJsonl))
        {
            using var doc = JsonDocument.Parse(line);
            var title = doc.RootElement.GetProperty("title").GetString() ?? string.Empty;
            var m = PageTitle().Match(title);
            if (!m.Success) continue;
            pages[m.Groups[1].Value + "." + m.Groups[2].Value] = (doc.RootElement.GetProperty("page_id").GetString() ?? string.Empty, doc.RootElement.GetProperty("raw_text").GetString() ?? string.Empty);
        }

        var result = new List<Proposal>();
        foreach (var name in members.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            var t = meta.Type(name[..dot]) ?? throw new InvalidDataException($"{name}: no such type");
            var sym = t.GetMembers(name[(dot + 1)..]).SingleOrDefault() ?? throw new InvalidDataException($"{name}: no such member");
            var flags = new List<string>();
            var family = ApiFamilies.OfMember(name);
            pages.TryGetValue(name, out var page);
            if (page.Id is null) flags.Add("no Cardex page");
            var text = page.Text ?? string.Empty;
            var retIdx = text.IndexOf("Return Value", StringComparison.Ordinal);
            var retText = retIdx >= 0 ? text.Substring(retIdx, Math.Min(220, text.Length - retIdx)) : string.Empty;

            ReturnClass? returns = ReturnKind(sym) switch
            {
                "void" => ReturnClass.Void,
                "other" => ReturnClass.Data,
                _ => StatusText().IsMatch(retText) ? ReturnClass.CsiStatus : null,
            };
            if (returns is null) flags.Add("int return without a documented zero-is-success text: reviewer decides data or csiStatus");

            var access = sym is IPropertySymbol || sym.Name.StartsWith("Get", StringComparison.Ordinal) || sym.Name.StartsWith("Count", StringComparison.Ordinal)
                ? MemberAccess.Read : MemberAccess.Write;

            var effect = EffectClass.ModelData;
            if (sym is IMethodSymbol method)
            {
                foreach (var p in method.Parameters.Where(p => p.Type.SpecialType == SpecialType.System_String))
                {
                    if (ExternalWords().IsMatch(p.Name))
                    {
                        effect = EffectClass.Unclassified;
                        flags.Add($"string parameter '{p.Name}' may name a file, path, program or URL");
                    }
                }
            }
            var body = retIdx > 0 ? text[..retIdx] : text;
            var hit = ExternalWords().Match(body);
            if (hit.Success)
            {
                effect = EffectClass.Unclassified;
                flags.Add($"page text mentions '{hit.Value}'");
            }

            result.Add(new Proposal(new MemberPolicyRow(name, family, effect, access, returns), page.Id ?? string.Empty, retText.Trim(), flags));
        }
        return result;
    }
}

public sealed record DeniedManifestFile(string Schema, EtabsApiIdentity EtabsApi, int FamilyCount, int MemberCount, IReadOnlyList<DeniedFamilyEntry> Families);

public sealed record EtabsApiIdentity(string Assembly, string FileVersion, string Sha256);

public sealed record DeniedFamilyEntry(DenyFamily Family, int Count, IReadOnlyList<string> Members,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ExistingModelUnlock = null);

/// <summary>The committed, generated manifest.</summary>
public static class DeniedManifest
{
    public const string ResourceName = "denied-members.v23.json";

    public static DeniedManifestFile Committed { get; } =
        JsonSerializer.Deserialize<DeniedManifestFile>(PolicyResources.Read(ResourceName), Json.Strict)
        ?? throw new InvalidDataException("denied manifest: empty");
}
