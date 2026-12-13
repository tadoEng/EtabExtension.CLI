// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using EtabExtension.ScriptHost.Contract;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Steps 1-5 of §6, shared by <c>check</c> and <c>run</c>: compilation loads the API DLL without attaching
/// or running script code. Any compile error or denied item = compileFailed, 0 attach calls.
/// </summary>
public static class ScriptChecker
{
    /// <summary>Diagnostic id for a script over the size cap (§6.5: a size cap is compileFailed).</summary>
    public const string SizeCapDiagnosticId = "SH0001";

    public static CheckOutcome Check(ValidatedRequest request, MemberPolicy members) => Check(request, members, out _);

    /// <summary>Steps 1-5; <paramref name="compiled"/> is the compiled script (null over the size cap) for step 6.</summary>
    public static CheckOutcome Check(ValidatedRequest request, MemberPolicy members, out CompiledScript? compiled)
    {
        ArgumentNullException.ThrowIfNull(request);
        compiled = null;
        var sw = Stopwatch.StartNew();
        var code = request.Raw.Code;
        var digest = Json.Sha256Hex(code);
        if (code.Length > ScriptRequest.MaxCodeChars)
        {
            var d = new ResultDiagnostic(1, 1, "error", SizeCapDiagnosticId, $"the script has {code.Length} characters; the cap is {ScriptRequest.MaxCodeChars}");
            return new CheckOutcome(digest, [d], 1, [], [], sw.ElapsedMilliseconds);
        }

        var c = ScriptCompiler.Compile(code, request.Raw.EtabsApiDll, request.Limits.MaxDiagnostics);
        compiled = c;
        var walk = SymbolWalker.Walk(c, members, request.WriteFamilies, request.IsExistingModel(digest));
        return new CheckOutcome(digest, c.Diagnostics, c.ErrorCount, walk.Denied, walk.Members, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Step 1's unit check: each declared unit must be a member of eForce / eLength / eTemperature of the
    /// request's API DLL (read as metadata only), and never <c>NotApplicable</c>.
    /// </summary>
    public static IReadOnlyList<string> ValidateUnits(RequestUnits units, string etabsApiDll)
    {
        var problems = new List<string>();
        if (!File.Exists(etabsApiDll))
        {
            problems.Add("etabsApiDll does not exist");
            return problems;
        }
        CSharpCompilation comp;
        try
        {
            comp = CSharpCompilation.Create("units", references: [.. ScriptCompiler.ClosedReferences(etabsApiDll)]);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            problems.Add("etabsApiDll cannot be read: " + e.Message);
            return problems;
        }
        foreach (var (enumName, value, field) in new[] { ("eForce", units.Force, "force"), ("eLength", units.Length, "length"), ("eTemperature", units.Temperature, "temperature") })
        {
            var t = comp.GetTypeByMetadataName("ETABSv1." + enumName);
            if (t is null || t.ContainingAssembly.Name != ScriptCompiler.EtabsAssemblyName)
            {
                problems.Add($"etabsApiDll has no ETABSv1.{enumName}");
                continue;
            }
            var ok = value != "NotApplicable" && t.GetMembers(value).Any(m => m is IFieldSymbol { HasConstantValue: true });
            if (!ok) problems.Add($"units.{field} '{value}' is not a member of {enumName}");
        }
        return problems;
    }
}

public sealed record CheckOutcome(
    string ScriptDigest,
    IReadOnlyList<ResultDiagnostic> Diagnostics,
    int ErrorCount,
    IReadOnlyList<DeniedItem> Denied,
    IReadOnlyList<NamedMember> Members,
    long CompileMs)
{
    /// <summary>True when run would go on to step 6: no compile error and nothing denied.</summary>
    public bool Passed => Denied.Count == 0 && ErrorCount == 0;
}
