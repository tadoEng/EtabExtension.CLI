// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Etabs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Steps 2-3 of §6: the host prelude and the user code, compiled with Roslyn scripting against a CLOSED
/// reference set, unsafe off, resolvers that refuse <c>#r</c> / <c>#load</c>.
/// <para>
/// Probe A0 (docs/cm1-a0-probe.md): a user <c>using</c> directive after the prelude in ONE submission is
/// CS1529, so the prelude is its own submission and the user code is the NEXT submission
/// (<c>ContinueWith</c>). The user's text then starts at line 1 of its own tree: diagnostics carry the
/// user's line numbers without a <c>#line</c> directive.
/// </para>
/// </summary>
public static class ScriptCompiler
{
    /// <summary>The host prelude (its own submission; the script never sees the attach objects).</summary>
    public const string Prelude = "ETABSv1.cSapModel SapModel = (ETABSv1.cSapModel)__sap;";

    /// <summary>
    /// The runtime implementation assemblies of the closed reference set, by file name. Left out on purpose:
    /// networking, process, emit, console and file-system assemblies, and ETABSv1's own Microsoft.Win32.Registry.
    /// Types that still resolve through System.Private.CoreLib (System.IO.File, System.Reflection, ...) are
    /// refused by the symbol walk: the closed set is a SECOND layer, not the rule (spec §5.3).
    /// </summary>
    public static readonly string[] RuntimeReferenceFiles =
    [
        "System.Private.CoreLib.dll",
        "System.Runtime.dll",
        "System.Collections.dll",
        "System.Linq.dll",
        "System.Text.Json.dll",
        "netstandard.dll",
    ];

    /// <summary>Namespaces imported for the script by default (a using directive in the script works too).</summary>
    public static readonly string[] DefaultImports = ["System", "System.Collections.Generic", "System.Linq", "ETABSv1"];

    public const string ApiAssemblyName = "EtabExtension.ScriptHost.Api";
    public const string EtabsAssemblyName = "ETABSv1";

    public static ImmutableArray<MetadataReference> ClosedReferences(string etabsApiDll)
    {
        var dir = RuntimeEnvironment.GetRuntimeDirectory();
        var list = RuntimeReferenceFiles.Select(f => (MetadataReference)MetadataReference.CreateFromFile(Path.Combine(dir, f))).ToList();
        list.Add(MetadataReference.CreateFromFile(typeof(HostGlobals).Assembly.Location));
        list.Add(MetadataReference.CreateFromFile(etabsApiDll));
        return [.. list];
    }

    public static ScriptOptions Options(string etabsApiDll) => ScriptOptions.Default
        .WithReferences(ClosedReferences(etabsApiDll))
        .WithImports(DefaultImports)
        .WithMetadataResolver(RefusingMetadataResolver.Instance)
        .WithSourceResolver(RefusingSourceResolver.Instance)
        .WithAllowUnsafe(false)
        .WithCheckOverflow(false)
        .WithLanguageVersion(LanguageVersion.CSharp14)
        .WithEmitDebugInformation(false)
        .WithOptimizationLevel(OptimizationLevel.Release)
        .WithFileEncoding(System.Text.Encoding.UTF8);

    /// <summary>Compiles prelude + user code; never runs anything.</summary>
    public static CompiledScript Compile(string userCode, string etabsApiDll, int maxDiagnostics)
    {
        // Roslyn loads submission dependencies during Compile; bind to the same API as the later attachment.
        ComSession.LoadApi(etabsApiDll);
        var options = Options(etabsApiDll);
        var prelude = CSharpScript.Create(Prelude, options, typeof(HostGlobals));
        var script = prelude.ContinueWith<object>(userCode, options);
        var all = script.Compile();
        var compilation = script.GetCompilation();
        var tree = compilation.SyntaxTrees.Single();
        var preludeErrors = prelude.Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (preludeErrors.Count > 0)
            throw new InvalidDataException("the host prelude does not compile against this API DLL: " + preludeErrors[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture));

        var diagnostics = all
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Where(d => d.Location.SourceTree is null || d.Location.SourceTree == tree)
            .OrderBy(d => d.Location.SourceSpan.Start)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
        var errors = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var mapped = diagnostics.Take(maxDiagnostics).Select(ToResult).ToList();
        return new CompiledScript(script, compilation, tree, mapped, errors);
    }

    public static ResultDiagnostic ToResult(Diagnostic d)
    {
        var span = d.Location.GetMappedLineSpan();
        var line = d.Location.IsInSource ? span.StartLinePosition.Line + 1 : 0;
        var col = d.Location.IsInSource ? span.StartLinePosition.Character + 1 : 0;
        return new ResultDiagnostic(line, col, d.Severity == DiagnosticSeverity.Error ? "error" : "warning", d.Id,
            d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>The compiled (never run) user submission.</summary>
public sealed record CompiledScript(
    Script<object> Script,
    Compilation Compilation,
    SyntaxTree UserTree,
    IReadOnlyList<ResultDiagnostic> Diagnostics,
    int ErrorCount);

/// <summary>Refuses every <c>#r</c>: nothing outside the closed set can be referenced.</summary>
internal sealed class RefusingMetadataResolver : MetadataReferenceResolver
{
    public static readonly RefusingMetadataResolver Instance = new();

    public override bool Equals(object? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => 17;

    public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties) => [];

    public override bool ResolveMissingAssemblies => false;
}

/// <summary>Refuses every <c>#load</c>.</summary>
internal sealed class RefusingSourceResolver : SourceReferenceResolver
{
    public static readonly RefusingSourceResolver Instance = new();

    public override bool Equals(object? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => 19;

    public override string? NormalizePath(string path, string? baseFilePath) => null;

    public override string? ResolveReference(string path, string? baseFilePath) => null;

    public override Stream OpenRead(string resolvedPath) => throw new FileNotFoundException("#load is refused", resolvedPath);
}
