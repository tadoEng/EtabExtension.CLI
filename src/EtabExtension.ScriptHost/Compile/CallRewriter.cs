// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Contract;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Scripting;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>The instrumented script, or the refusal (never both).</summary>
public sealed record InstrumentedScript(
    Script<object>? Script,
    IReadOnlyList<CallSite> Sites,
    IReadOnlyList<ResultDiagnostic> Refusals,
    string WrapperClass,
    string WrapperSource,
    string RewrittenUserCode)
{
    public bool Refused => Refusals.Count > 0;
}

/// <summary>
/// Step 6 of §6: the per-call-site strongly typed forwarding rewrite (card §6.4 as replaced by amendment
/// CM1-A1.2; shape proved by probe A0, docs/cm1-a0-probe.md section 6).
/// <para>
/// Every ETABSv1 method call <c>r.M(a, ref b)</c> and property read <c>r.P</c> in the user's text becomes a
/// call of ONE generated static method per site, <c>W.cN(r, a, ref b)</c> / <c>W.pN(r)</c>. The receiver and the
/// supplied arguments stay at the original site, in source order (so <c>ref arr[I()]</c> evaluates <c>I()</c>
/// before the entry receipt); the wrapper writes the entry receipt, dispatches with NAMED arguments (named
/// arguments in any order and omitted optional parameters keep their meaning), writes the completion receipt
/// classed by the member policy, and rethrows an exception unchanged.
/// </para>
/// <para>
/// Collision resistance: the wrapper class lives in its own submission between the prelude and the user code,
/// under a name with a per-compile random suffix; it names the host hook as
/// <c>global::EtabExtension.ScriptHost.Api.__Observe</c> and every type fully qualified. After the rewrite the
/// host VERIFIES the binding: every generated call binds to its wrapper, every hook call binds to the Api
/// assembly, and no ETABSv1 member is referenced anywhere in the user submission. Any shape the rewriter does
/// not support (conditional access <c>?.</c>, a property pattern, an indexer, an <c>out</c> argument, ...) is a
/// PRE-ATTACH refusal (<c>compileFailed</c>, diagnostic <c>SH0101</c>): no ETABS dispatch is left unobserved.
/// </para>
/// </summary>
public static class CallRewriter
{
    /// <summary>Unsupported ETABS call shape (pre-attach refusal).</summary>
    public const string UnsupportedShapeId = "SH0101";

    /// <summary>The instrumented text failed to compile or to bind as generated (a host defect; pre-attach refusal).</summary>
    public const string InstrumentationFailedId = "SH0102";

    public const string HookType = "global::EtabExtension.ScriptHost.Api.__Observe";

    /// <summary>The table members with run-time staging, apply, read-back, or key capture behavior.</summary>
    public static readonly IReadOnlyDictionary<string, (CallSiteKind Kind, string? KeyParameter, string? FieldsParameter)> TableMembers =
        new Dictionary<string, (CallSiteKind, string?, string?)>(StringComparer.Ordinal)
        {
            ["cDatabaseTables.SetTableForEditingArray"] = (CallSiteKind.TableEdit, "TableKey", "FieldsKeysIncluded"),
            ["cDatabaseTables.GetTableForEditingArray"] = (CallSiteKind.TableRead, "TableKey", null),
            ["cDatabaseTables.GetTableForDisplayCSVString"] = (CallSiteKind.TableRead, "TableKey", null),
            ["cDatabaseTables.GetTableForEditingCSVString"] = (CallSiteKind.TableRead, "TableKey", null),
            ["cDatabaseTables.GetTableForDisplayArray"] = (CallSiteKind.TableRead, "TableKey", null),
            ["cDatabaseTables.GetAllFieldsInTable"] = (CallSiteKind.KeyedTableRead, "TableKey", null),
            ["cDatabaseTables.GetTableForDisplayXMLString"] = (CallSiteKind.KeyedTableRead, "TableKey", null),
            ["cDatabaseTables.ApplyEditedTables"] = (CallSiteKind.TableApply, null, null),
            ["cDatabaseTables.CancelTableEditing"] = (CallSiteKind.TableCancel, null, null),
        };

    public const int TableMembersCount = 9;

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <summary>Instruments a CLEAN compile (steps 1-5 passed). <paramref name="nonce"/> is for tests only.</summary>
    public static InstrumentedScript Instrument(CompiledScript compiled, MemberPolicy members, string? nonce = null)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(members);
        var wrapperClass = "__ShW_" + (nonce ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        var model = compiled.Compilation.GetSemanticModel(compiled.UserTree);
        var root = compiled.UserTree.GetRoot();

        // ---- 1. find every ETABSv1 member reference; each must be a supported site ----
        var refusals = new List<ResultDiagnostic>();
        var found = new List<(SyntaxNode Node, IOperation Op, ISymbol Member)>();
        var nodes = new HashSet<SyntaxNode>();
        foreach (var (op, member) in EtabsReferences(model, root))
        {
            if (!nodes.Add(op.Syntax))
            {
                continue; // the same site reached through two operation roots
            }
            if (Unsupported(op, member) is { } why)
            {
                refusals.Add(Refusal(UnsupportedShapeId, op.Syntax, $"the ETABS member {Key(member)} is used in a shape the instrumenter does not support ({why}); the script is not run"));
                continue;
            }
            found.Add((op.Syntax, op, member));
        }

        var sites = new List<CallSite>();
        var wrappers = new StringBuilder();
        var idByNode = new Dictionary<SyntaxNode, int>();
        foreach (var (node, op, member) in found.OrderBy(f => f.Node.SpanStart).ThenBy(f => f.Node.Span.Length))
        {
            var key = Key(member);
            var row = members.Resolve(member);
            var family = row.Family;
            var access = row.Access!.Value;
            var returns = row.Returns!.Value;
            var kind = TableMembers.TryGetValue(key, out var t) ? t.Kind : CallSiteKind.Plain;
            var returnType = member is IMethodSymbol ms ? ms.ReturnType : ((IPropertySymbol)member).Type;
            if (returns == ReturnClass.CsiStatus && returnType.SpecialType != SpecialType.System_Int32
                || returns == ReturnClass.Void && returnType.SpecialType != SpecialType.System_Void)
            {
                refusals.Add(Refusal(UnsupportedShapeId, node, $"the ETABS member {key} returns {returnType} but its policy class is {returns}"));
                continue;
            }

            var id = sites.Count + 1;
            var nameToken = node is InvocationExpressionSyntax inv ? ((MemberAccessExpressionSyntax)inv.Expression).Name : ((MemberAccessExpressionSyntax)node).Name;
            var line = nameToken.GetLocation().GetMappedLineSpan().StartLinePosition;
            var site = new CallSite(id, key, line.Line + 1, line.Character + 1, family, access, returns, kind);
            if (!AppendWrapper(wrappers, site, op, member, t.KeyParameter, t.FieldsParameter, out var why))
            {
                refusals.Add(Refusal(UnsupportedShapeId, node, $"the ETABS member {key}: {why}"));
                continue;
            }
            sites.Add(site);
            idByNode[node] = id;
        }

        if (refusals.Count > 0)
        {
            return new InstrumentedScript(null, sites, Sorted(refusals), wrapperClass, string.Empty, string.Empty);
        }

        // ---- 2. rewrite the user's text in place (lines kept) ----
        var annotated = root.ReplaceNodes(idByNode.Keys, (orig, inner) => inner.WithAdditionalAnnotations(new SyntaxAnnotation(SiteAnnotation, idByNode[orig].ToString(CultureInfo.InvariantCulture))));
        var rewritten = new SiteRewriter(wrapperClass).Visit(annotated);
        var userCode = rewritten.ToFullString();
        var wrapperSource = $"public static class {wrapperClass}\n{{\n{wrappers}}}\n";

        // ---- 3. compile prelude -> wrappers -> user, and verify the binding ----
        var options = compiled.Script.Options;
        var prelude = compiled.Script.Previous!;
        var wrapperScript = prelude.ContinueWith(wrapperSource, options);
        var script = wrapperScript.ContinueWith<object>(userCode, options);
        var problems = Verify(script, wrapperScript, wrapperClass, sites.Count);
        if (problems.Count > 0)
        {
            return new InstrumentedScript(null, sites, Sorted(problems), wrapperClass, wrapperSource, userCode);
        }
        return new InstrumentedScript(script, sites, [], wrapperClass, wrapperSource, userCode);
    }

    private const string SiteAnnotation = "scripthost.site";

    /// <summary>Every ETABSv1 member referenced by an operation of <paramref name="root"/> (outside <c>nameof</c>), in no particular order.</summary>
    internal static IEnumerable<(IOperation Op, ISymbol Member)> EtabsReferences(SemanticModel model, SyntaxNode root)
    {
        var seen = new HashSet<IOperation>();
        foreach (var node in root.DescendantNodesAndSelf())
        {
            var top = model.GetOperation(node);
            if (top is null || top.Parent is not null || !seen.Add(top))
            {
                continue;
            }
            foreach (var op in Descend(top))
            {
                var member = op switch
                {
                    IInvocationOperation i => i.TargetMethod,
                    IPropertyReferenceOperation p => p.Property,
                    IMethodReferenceOperation m => m.Method,
                    IEventReferenceOperation e => e.Event,
                    IFieldReferenceOperation f => f.Field,
                    IObjectCreationOperation c => c.Constructor,
                    _ => (ISymbol?)null,
                };
                if (member is not null && IsEtabs(member))
                {
                    yield return (op, member);
                }
            }
        }
    }

    private static IEnumerable<IOperation> Descend(IOperation op)
    {
        if (op is INameOfOperation)
        {
            yield break; // nameof dispatches nothing
        }
        yield return op;
        foreach (var child in op.ChildOperations)
        {
            foreach (var d in Descend(child))
            {
                yield return d;
            }
        }
    }

    /// <summary>An ETABSv1 member that can dispatch: enum constants (and any other constant) dispatch nothing.</summary>
    private static bool IsEtabs(ISymbol s) =>
        s.ContainingAssembly?.Name == ScriptCompiler.EtabsAssemblyName
        && s is not IFieldSymbol { IsConst: true }
        && s.ContainingType?.TypeKind != TypeKind.Enum;

    private static string Key(ISymbol member) => member.ContainingType.Name + "." + member.Name;

    /// <summary>Null when the reference is a supported site; else the reason it is refused.</summary>
    private static string? Unsupported(IOperation op, ISymbol member)
    {
        switch (op)
        {
            case IInvocationOperation inv:
                if (op.Syntax is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } || !ma.IsKind(SyntaxKind.SimpleMemberAccessExpression))
                {
                    return op.Syntax is InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } ? "conditional access ?." : "not a direct call";
                }
                if (inv.Instance is null || inv.Instance.Syntax != ma.Expression)
                {
                    return "no explicit receiver";
                }
                if (inv.TargetMethod.IsGenericMethod)
                {
                    return "a generic method";
                }
                foreach (var a in inv.Arguments)
                {
                    if (a.Parameter is null || a.Parameter.RefKind is RefKind.Out or RefKind.In or RefKind.RefReadOnlyParameter)
                    {
                        return "an out / in parameter";
                    }
                    if (a.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue))
                    {
                        return "a params array";
                    }
                    if (a.ArgumentKind == ArgumentKind.Explicit && a.Syntax is not ArgumentSyntax)
                    {
                        return "an argument without syntax";
                    }
                }
                return null;
            case IPropertyReferenceOperation p:
                if (op.Syntax is not MemberAccessExpressionSyntax pma || !pma.IsKind(SyntaxKind.SimpleMemberAccessExpression))
                {
                    return op.Syntax is MemberBindingExpressionSyntax || op.Syntax.Parent is ConditionalAccessExpressionSyntax ? "conditional access ?." : "an implicit or pattern property read";
                }
                if (p.Instance is null || p.Instance.Syntax != pma.Expression || p.Property.Parameters.Length > 0)
                {
                    return "no explicit receiver or an indexer";
                }
                if (op.Parent is ISimpleAssignmentOperation a2 && a2.Target == op || op.Parent is ICompoundAssignmentOperation or IIncrementOrDecrementOperation)
                {
                    return "a property write";
                }
                return null;
            default:
                return member switch
                {
                    IMethodSymbol { MethodKind: MethodKind.Constructor } => "object creation",
                    IMethodSymbol => "a method group",
                    _ => "a field or event",
                };
        }
    }

    private static bool AppendWrapper(StringBuilder sb, CallSite site, IOperation op, ISymbol member, string? keyParam, string? fieldsParam, out string why)
    {
        why = string.Empty;
        var receiverType = member.ContainingType.ToDisplayString(TypeFormat);
        var returnType = member is IMethodSymbol m0 ? m0.ReturnType : ((IPropertySymbol)member).Type;
        var isVoid = returnType.SpecialType == SpecialType.System_Void;
        var ret = isVoid ? "void" : returnType.ToDisplayString(TypeFormat);
        var parameters = new List<string> { $"{receiverType} r" };
        var dispatchArgs = new List<string>();
        var beforeEnter = string.Empty;
        var afterEnter = string.Empty;
        string enter;
        string dispatch;
        string? completion = null;

        if (op is IInvocationOperation inv)
        {
            var written = ((InvocationExpressionSyntax)op.Syntax).ArgumentList.Arguments;
            var byParameter = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < written.Count; i++)
            {
                var argOp = inv.Arguments.Single(a => a.ArgumentKind == ArgumentKind.Explicit && a.Syntax == written[i]);
                var p = argOp.Parameter!;
                var refKw = p.RefKind == RefKind.Ref ? "ref " : string.Empty;
                parameters.Add($"{refKw}{p.Type.ToDisplayString(TypeFormat)} a{i}");
                dispatchArgs.Add($"@{p.Name}: {refKw}a{i}");
                byParameter[p.Name] = "a" + i.ToString(CultureInfo.InvariantCulture);
            }
            enter = site.Kind switch
            {
                CallSiteKind.TableEdit when keyParam is not null && fieldsParam is not null && byParameter.TryGetValue(keyParam, out var k) && byParameter.TryGetValue(fieldsParam, out var f)
                    => $"{HookType}.Enter({site.Id})",
                CallSiteKind.TableRead or CallSiteKind.KeyedTableRead when keyParam is not null && byParameter.TryGetValue(keyParam, out var k)
                    => $"{HookType}.EnterTableRead({site.Id}, {k})",
                CallSiteKind.TableEdit or CallSiteKind.TableRead or CallSiteKind.KeyedTableRead => string.Empty,
                _ => $"{HookType}.Enter({site.Id})",
            };
            if (enter.Length == 0)
            {
                why = "the table key or field list is not a supplied argument";
                return false;
            }
            if (site.Kind == CallSiteKind.TableEdit)
            {
                // The guard can project read-only columns out of the setter payload.
                // Preserve the original ref arguments whenever no projection was needed.
                var declared = inv.TargetMethod.Parameters;
                var inputs = declared.Select(p => byParameter[p.Name]);
                var keyArg = byParameter[declared[0].Name];
                var fieldArg = byParameter[declared[2].Name];
                var dataArg = byParameter[declared[4].Name];
                beforeEnter = $"        var tableEdit = new object[] {{ {string.Join(", ", inputs)} }};\n";
                enter = $"{HookType}.EnterChecked({site.Id}, r, tableEdit)";
                dispatchArgs[dispatchArgs.IndexOf($"@{declared[0].Name}: {keyArg}")] = $"@{declared[0].Name}: (string)tableEdit[0]";
                dispatchArgs[dispatchArgs.IndexOf($"@{declared[2].Name}: ref {fieldArg}")] = $"@{declared[2].Name}: ref guardedFields";
                dispatchArgs[dispatchArgs.IndexOf($"@{declared[4].Name}: ref {dataArg}")] = $"@{declared[4].Name}: ref guardedData";
                afterEnter = "        var projectedFields = (string[])tableEdit[2];\n" +
                    "        var projectedData = (string[])tableEdit[4];\n" +
                    $"        ref var guardedFields = ref (global::System.Object.ReferenceEquals({fieldArg}, projectedFields) ? ref {fieldArg} : ref projectedFields);\n" +
                    $"        ref var guardedData = ref (global::System.Object.ReferenceEquals({dataArg}, projectedData) ? ref {dataArg} : ref projectedData);\n";
            }
            else if (site.Access == MemberAccess.Write)
            {
                var itemType = inv.TargetMethod.Parameters.FirstOrDefault(p => p.Name.Equals("ItemType", StringComparison.OrdinalIgnoreCase)
                    && p.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } type
                    && type.GetMembers("SelectedObjects").OfType<IFieldSymbol>().Any());
                var proposedGuid = inv.TargetMethod.Parameters.FirstOrDefault(p => p.Name.Equals("GUID", StringComparison.OrdinalIgnoreCase)
                    && p.Type.SpecialType == SpecialType.System_String);
                var itemArg = itemType is not null && byParameter.TryGetValue(itemType.Name, out var item) ? item : null;
                var guidArg = proposedGuid is not null && byParameter.TryGetValue(proposedGuid.Name, out var value) ? value : null;
                if (itemArg is not null || guidArg is not null)
                {
                    var invalidItem = itemArg is null ? "false" : inv.TargetMethod.Name.StartsWith("Delete", StringComparison.Ordinal)
                        ? $"{itemArg} != {itemType!.Type.ToDisplayString(TypeFormat)}.Objects"
                        : $"{itemArg} == {itemType!.Type.ToDisplayString(TypeFormat)}.SelectedObjects";
                    enter = $"{HookType}.EnterTargeted({site.Id}, {invalidItem}, {guidArg ?? "null"})";
                }
            }

            if (site.Kind == CallSiteKind.TableApply)
            {
                var fatal = byParameter["NumFatalErrors"];
                var errors = byParameter["NumErrorMsgs"];
                afterEnter = $"        {fatal} = -1;\n        {errors} = -1;\n";
                completion = $"{HookType}.TableApplyStatus(t, v, {fatal}, {errors})";
            }
            dispatch = $"r.@{member.Name}({string.Join(", ", dispatchArgs)})";
        }
        else
        {
            enter = $"{HookType}.Enter({site.Id})";
            dispatch = $"r.@{member.Name}";
        }

        var prefix = op is IInvocationOperation ? "c" : "p";
        sb.Append(CultureInfo.InvariantCulture, $"    public static {ret} {prefix}{site.Id}({string.Join(", ", parameters)})\n    {{\n");
        sb.Append(CultureInfo.InvariantCulture, $"{beforeEnter}        var t = {enter};\n{afterEnter}        try\n        {{\n");
        if (isVoid)
        {
            sb.Append(CultureInfo.InvariantCulture, $"            {dispatch};\n            {HookType}.Done(t);\n");
        }
        else
        {
            var complete = completion ?? (site.Returns == ReturnClass.CsiStatus ? $"{HookType}.Status(t, v)" : $"{HookType}.Done(t)");
            sb.Append(CultureInfo.InvariantCulture, $"            var v = {dispatch};\n            {complete};\n            return v;\n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"        }}\n        catch (global::System.Exception e)\n        {{\n            {HookType}.Threw(t, e);\n            throw;\n        }}\n    }}\n");
        return true;
    }

    /// <summary>Compiles the chain and proves the generated calls bind as intended.</summary>
    private static List<ResultDiagnostic> Verify(Script<object> script, Script wrapperScript, string wrapperClass, int siteCount)
    {
        var problems = new List<ResultDiagnostic>();
        foreach (var d in script.Compile().Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            problems.Add(new ResultDiagnostic(Line(d.Location), Col(d.Location), "error", InstrumentationFailedId, "the instrumented script does not compile: " + d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture)));
        }
        if (problems.Count > 0)
        {
            return problems;
        }

        var user = script.GetCompilation();
        var userTree = user.SyntaxTrees.Single();
        var userModel = user.GetSemanticModel(userTree);
        var wrapperCompilation = wrapperScript.GetCompilation();
        var wrapperTree = wrapperCompilation.SyntaxTrees.Single();
        var wrapperModel = wrapperCompilation.GetSemanticModel(wrapperTree);

        // (a) no ETABSv1 member is referenced in the user submission any more
        foreach (var (op, member) in EtabsReferences(userModel, userTree.GetRoot()))
        {
            problems.Add(Refusal(InstrumentationFailedId, op.Syntax, $"{Key(member)} is still dispatched outside a wrapper"));
        }

        // (b) every generated call site binds to a method of the generated class in the wrapper submission
        var bound = 0;
        foreach (var inv in userTree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax id } && id.Identifier.ValueText == wrapperClass)
            {
                var target = userModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                var declared = target?.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree;
                if (target is null || target.ContainingType.Name != wrapperClass || declared != wrapperTree)
                {
                    problems.Add(Refusal(InstrumentationFailedId, inv, "a generated call does not bind to its wrapper"));
                }
                else
                {
                    bound++;
                }
            }
        }
        if (problems.Count == 0 && bound != siteCount)
        {
            problems.Add(new ResultDiagnostic(0, 0, "error", InstrumentationFailedId, $"{bound} generated calls bound for {siteCount} sites"));
        }

        // (c) every hook call in the wrapper submission binds to the Api assembly's __Observe
        var hookAssembly = typeof(__Observe).Assembly.GetName().Name;
        foreach (var inv in wrapperTree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var target = wrapperModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
            if (target is null)
            {
                problems.Add(Refusal(InstrumentationFailedId, inv, "an unbound call in the wrappers"));
            }
            else if (target.ContainingType.Name == nameof(__Observe) && target.ContainingAssembly.Name != hookAssembly)
            {
                problems.Add(Refusal(InstrumentationFailedId, inv, "a hook call binds outside the host Api"));
            }
        }
        return problems;
    }

    private static int Line(Location l) => l.IsInSource ? l.GetMappedLineSpan().StartLinePosition.Line + 1 : 0;

    private static int Col(Location l) => l.IsInSource ? l.GetMappedLineSpan().StartLinePosition.Character + 1 : 0;

    private static ResultDiagnostic Refusal(string id, SyntaxNode node, string message) =>
        new(Line(node.GetLocation()), Col(node.GetLocation()), "error", id, message);

    private static List<ResultDiagnostic> Sorted(List<ResultDiagnostic> list) =>
        [.. list.OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Message, StringComparer.Ordinal)];

    /// <summary>Bottom-up: an inner site is rewritten before the site that contains it (nesting).</summary>
    private sealed class SiteRewriter(string wrapperClass) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (SiteId(node) is not { } id)
            {
                return visited;
            }
            var ma = (MemberAccessExpressionSyntax)visited.Expression;
            // new: W.cN( receiver , args... )   -- the dropped ".M" and "(" trivia ride on the inserted comma, so
            // every original line break keeps its order and no line moves.
            var moved = ma.OperatorToken.LeadingTrivia.AddRange(ma.OperatorToken.TrailingTrivia)
                .AddRange(ma.Name.GetLeadingTrivia()).AddRange(ma.Name.GetTrailingTrivia())
                .AddRange(visited.ArgumentList.OpenParenToken.LeadingTrivia).AddRange(visited.ArgumentList.OpenParenToken.TrailingTrivia);
            var receiver = Argument(ma.Expression.WithoutLeadingTrivia());
            var list = visited.ArgumentList.Arguments;
            var items = new List<SyntaxNodeOrToken> { receiver };
            if (list.Count > 0)
            {
                items.Add(Token(SyntaxKind.CommaToken).WithTrailingTrivia(moved.Add(Space)));
                for (var i = 0; i < list.Count; i++)
                {
                    items.Add(StripName(list[i]));
                    if (i < list.SeparatorCount)
                    {
                        items.Add(list.GetSeparator(i));
                    }
                }
            }
            var close = list.Count > 0
                ? visited.ArgumentList.CloseParenToken
                : visited.ArgumentList.CloseParenToken.WithLeadingTrivia(moved.AddRange(visited.ArgumentList.CloseParenToken.LeadingTrivia));
            var args = ArgumentList(Token(SyntaxKind.OpenParenToken), SeparatedList<ArgumentSyntax>(items), close);
            return InvocationExpression(Target("c", id), args).WithLeadingTrivia(visited.GetLeadingTrivia());
        }

        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var visited = (MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
            if (SiteId(node) is not { } id)
            {
                return visited;
            }
            var moved = visited.OperatorToken.LeadingTrivia.AddRange(visited.OperatorToken.TrailingTrivia)
                .AddRange(visited.Name.GetLeadingTrivia()).AddRange(visited.Name.GetTrailingTrivia());
            var args = ArgumentList(
                Token(SyntaxKind.OpenParenToken),
                SingletonSeparatedList(Argument(visited.Expression.WithoutLeadingTrivia())),
                Token(SyntaxKind.CloseParenToken).WithTrailingTrivia(moved));
            return InvocationExpression(Target("p", id), args).WithLeadingTrivia(visited.GetLeadingTrivia());
        }

        private MemberAccessExpressionSyntax Target(string prefix, int id) =>
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName(wrapperClass), IdentifierName(prefix + id.ToString(CultureInfo.InvariantCulture)));

        /// <summary>The wrapper takes the arguments positionally in WRITTEN order; the parameter name is applied inside it.</summary>
        private static ArgumentSyntax StripName(ArgumentSyntax a)
        {
            if (a.NameColon is null)
            {
                return a;
            }
            var kept = a.NameColon.DescendantTrivia(descendIntoTrivia: false).ToList(); // every trivia of "Name:" keeps its place
            var bare = a.WithNameColon(null);
            return bare.WithLeadingTrivia(kept.Concat(bare.GetLeadingTrivia()));
        }

        private static int? SiteId(SyntaxNode node) =>
            node.GetAnnotations(SiteAnnotation).FirstOrDefault() is { Data: { } d } ? int.Parse(d, CultureInfo.InvariantCulture) : null;
    }
}
