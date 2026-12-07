// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Contract;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>
/// Step 4 of §6: the walk by RESOLVED symbol from the semantic model, never by text (§6.1-§6.3).
/// It runs on the user's ORIGINAL tree only (the prelude is another submission), so the rewriter's hook
/// <c>__Observe</c> is denied wherever a script names it.
/// </summary>
public sealed class SymbolWalker
{
    private readonly SemanticModel model;
    private readonly MemberPolicy members;
    private readonly IReadOnlySet<ApiFamily> writeFamilies;
    private readonly SortedSet<DeniedItem> denied = new(DeniedOrder.Instance);
    private readonly SortedDictionary<string, NamedMember> named = new(StringComparer.Ordinal);

    private SymbolWalker(SemanticModel model, MemberPolicy members, IReadOnlySet<ApiFamily> writeFamilies)
    {
        this.model = model;
        this.members = members;
        this.writeFamilies = writeFamilies;
    }

    /// <summary>Walks the user tree of <paramref name="compiled"/>.</summary>
    public static WalkResult Walk(CompiledScript compiled, MemberPolicy members, IReadOnlySet<ApiFamily> writeFamilies)
    {
        var model = compiled.Compilation.GetSemanticModel(compiled.UserTree);
        var w = new SymbolWalker(model, members, writeFamilies);
        w.Run(compiled.UserTree.GetRoot());
        return new WalkResult([.. w.denied], [.. w.named.Values]);
    }

    private void Run(SyntaxNode root)
    {
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
        {
            if (trivia.IsKind(SyntaxKind.ReferenceDirectiveTrivia)) DenySyntax(DeniedSyntaxKind.ReferenceDirective, "#r", trivia.GetLocation());
            else if (trivia.IsKind(SyntaxKind.LoadDirectiveTrivia)) DenySyntax(DeniedSyntaxKind.LoadDirective, "#load", trivia.GetLocation());
        }

        foreach (var token in root.DescendantTokens())
        {
            switch (token.Kind())
            {
                case SyntaxKind.UnsafeKeyword: DenySyntax(DeniedSyntaxKind.Unsafe, "unsafe", token.GetLocation()); break;
                case SyntaxKind.FixedKeyword: DenySyntax(DeniedSyntaxKind.Fixed, "fixed", token.GetLocation()); break;
                case SyntaxKind.StackAllocKeyword: DenySyntax(DeniedSyntaxKind.Stackalloc, "stackalloc", token.GetLocation()); break;
                case SyntaxKind.ExternKeyword: DenySyntax(DeniedSyntaxKind.Extern, "extern", token.GetLocation()); break;
                case SyntaxKind.AwaitKeyword: DenySyntax(DeniedSyntaxKind.Await, "await", token.GetLocation()); break;
                case SyntaxKind.LockKeyword: DenySyntax(DeniedSyntaxKind.Lock, "lock", token.GetLocation()); break;
            }
        }

        foreach (var node in root.DescendantNodes(descendIntoTrivia: false))
        {
            switch (node)
            {
                case AttributeListSyntax: DenySyntax(DeniedSyntaxKind.Attribute, "attribute", node.GetLocation()); break;
                case DestructorDeclarationSyntax: DenySyntax(DeniedSyntaxKind.Finalizer, "finalizer", node.GetLocation()); break;
                case PointerTypeSyntax or FunctionPointerTypeSyntax: DenySyntax(DeniedSyntaxKind.PointerType, "pointer type", node.GetLocation()); break;
            }

            if (node is SimpleNameSyntax or PredefinedTypeSyntax
                or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax
                or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                or AssignmentExpressionSyntax or CastExpressionSyntax)
            {
                CheckSymbolInfo(node);
            }

            // An omitted array size (`string[]` inside a block) is a zero-width placeholder with no type: it names
            // nothing. Checking it reported a false `other` denial for every array local in a block (CM-1b corpus).
            if (node is ExpressionSyntax expr and not OmittedArraySizeExpressionSyntax && !IsNamespaceOrTypeOnly(expr))
            {
                var info = model.GetTypeInfo(expr);
                CheckType(info.Type, node);
                CheckType(info.ConvertedType, node);
                var conversion = model.GetConversion(expr);
                if (conversion.IsUserDefined && conversion.MethodSymbol is { } op) CheckSymbol(op, node);
            }
        }
    }

    private bool IsNamespaceOrTypeOnly(ExpressionSyntax expr)
    {
        // A namespace name (`System.IO` in `System.IO.File`) has no type to check; its type part is checked by name.
        var s = model.GetSymbolInfo(expr).Symbol;
        return s is INamespaceSymbol;
    }

    private void CheckSymbolInfo(SyntaxNode node)
    {
        var info = model.GetSymbolInfo(node);
        if (info.Symbol is { } s)
        {
            CheckSymbol(s, node);
            return;
        }
        if (!info.CandidateSymbols.IsEmpty)
        {
            foreach (var c in info.CandidateSymbols) CheckSymbol(c, node);
            if (info.CandidateReason != CandidateReason.MemberGroup)
                Deny(Display(info.CandidateSymbols[0]), DenyFamily.Other, node.GetLocation()); // ambiguous or inaccessible: never guessed
            return;
        }
        if (node is IdentifierNameSyntax id && IsUnresolvedAllowed(id)) return;
        if (node is SimpleNameSyntax name && model.GetTypeInfo(name).Type is IErrorTypeSymbol err)
        {
            CheckType(err, node);
            return;
        }
        if (node is SimpleNameSyntax unresolved) Deny(unresolved.ToString(), DenyFamily.Other, node.GetLocation());
    }

    /// <summary>Names that legitimately bind to no symbol: <c>nameof</c> and tuple / anonymous member names.</summary>
    private static bool IsUnresolvedAllowed(IdentifierNameSyntax id) =>
        id.Identifier.ValueText == "nameof" && id.Parent is InvocationExpressionSyntax
        || id.Parent is NameColonSyntax or NameEqualsSyntax;

    private void CheckSymbol(ISymbol symbol, SyntaxNode node)
    {
        switch (symbol)
        {
            case IAliasSymbol alias: CheckSymbol(alias.Target, node); break;
            case INamespaceSymbol: break; // a namespace confers nothing; every type in it is checked
            case ITypeSymbol type: CheckType(type, node); break;
            case ILocalSymbol local: CheckType(local.Type, node); break;
            case IParameterSymbol p: CheckType(p.Type, node); break;
            case IRangeVariableSymbol: break; // its uses are expressions, checked by type
            case IDiscardSymbol d: CheckType(d.Type, node); break;
            case ILabelSymbol or IPreprocessingSymbol: break;
            case IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol: CheckMember(symbol, node); break;
            default: Deny(Display(symbol), DenyFamily.Other, node.GetLocation()); break;
        }
    }

    private void CheckMember(ISymbol member, SyntaxNode node)
    {
        if (member is IMethodSymbol { ReducedFrom: { } reduced }) member = reduced;
        if (member is IMethodSymbol m)
        {
            foreach (var t in m.TypeArguments) CheckType(t, node);
        }
        var owner = member.ContainingType;
        if (owner is null)
        {
            Deny(Display(member), DenyFamily.Other, node.GetLocation());
            return;
        }
        var asm = owner.ContainingAssembly;
        if (asm is null || asm.IsInteractive || owner.IsAnonymousType)
        {
            if (owner.IsGenericType) foreach (var t in owner.TypeArguments) CheckType(t, node);
            return;
        }
        if (asm.Name == ScriptCompiler.EtabsAssemblyName)
        {
            CheckEtabsMember(member, owner, node);
            return;
        }
        if (asm.Name == ScriptCompiler.ApiAssemblyName)
        {
            if (!SymbolPolicy.AllowedHostTypeSet.Contains(FullName(owner)))
                Deny(Display(member), DenyFamily.Other, node.GetLocation());
            return;
        }

        var key = FullName(owner.OriginalDefinition) + "." + member.Name;
        if (SymbolPolicy.DeniedBclMemberMap.TryGetValue(key, out var bclFamily))
        {
            Deny(key, bclFamily, node.GetLocation());
            return;
        }
        CheckType(owner, node);
    }

    private void CheckEtabsMember(ISymbol member, INamedTypeSymbol owner, SyntaxNode node)
    {
        if (owner.TypeKind == TypeKind.Enum) return; // enum constants are values, not calls
        var key = owner.Name + "." + member.Name;
        var loc = node.GetLocation();
        if (SymbolPolicy.DeniedEtabsTypeMap.TryGetValue(owner.Name, out var typeFamily))
        {
            Deny("ETABSv1." + key, typeFamily, loc);
            return;
        }
        if (SymbolPolicy.DeniedEtabsMemberMap.TryGetValue(key, out var memberFamily))
        {
            Deny("ETABSv1." + key, memberFamily, loc);
            return;
        }

        var row = members.Find(key);
        var family = ApiFamilies.OfMember(key);
        var callable = row is { Access: not null, Returns: not null } && MemberPolicy.IsCallableEffect(row) && family is not null;
        named.TryAdd(key, new NamedMember(key, family, row?.Access, row?.Returns, callable));

        if (!IsDirectCallOrRead(member, node))
        {
            Deny("ETABSv1." + key, DenyFamily.Other, loc); // a method group, a delegate or a write would escape §6.4
            return;
        }
        if (row is null || row.Access is null || row.Returns is null)
        {
            Deny("ETABSv1." + key, DenyFamily.EtabsUnclassified, loc);
            return;
        }
        if (!MemberPolicy.IsCallableEffect(row))
        {
            Deny("ETABSv1." + key, FamilyOfEffect(row.Effect), loc);
            return;
        }
        if (family is null)
        {
            Deny("ETABSv1." + key, DenyFamily.ApiFamilyOutsideIntent, loc); // unmapped: never callable
            return;
        }
        if (row.Access == MemberAccess.Write && !writeFamilies.Contains(family.Value))
            Deny("ETABSv1." + key, DenyFamily.ApiFamilyOutsideIntent, loc);
    }

    /// <summary>An ETABSv1 member may appear ONLY as a direct method call or a property read (§6.1).</summary>
    private static bool IsDirectCallOrRead(ISymbol member, SyntaxNode node)
    {
        if (node is not SimpleNameSyntax name) return false;
        SyntaxNode expr = name.Parent switch
        {
            MemberAccessExpressionSyntax ma when ma.Name == name => ma,
            MemberBindingExpressionSyntax mb when mb.Name == name => mb,
            _ => name,
        };
        if (member is IMethodSymbol)
            return expr.Parent is InvocationExpressionSyntax inv && inv.Expression == expr;
        if (member is IPropertySymbol)
        {
            return expr.Parent switch
            {
                AssignmentExpressionSyntax a when a.Left == expr => false,
                PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax => false,
                ArgumentSyntax arg when !arg.RefKindKeyword.IsKind(SyntaxKind.None) => false,
                _ => true,
            };
        }
        return false; // ETABSv1 has no public fields or events on interfaces; anything else is refused
    }

    private static DenyFamily FamilyOfEffect(EffectClass effect) => effect switch
    {
        EffectClass.File => DenyFamily.EtabsFile,
        EffectClass.ExternalExecution => DenyFamily.EtabsExternalExecution,
        EffectClass.Attach or EffectClass.Lifecycle => DenyFamily.EtabsApplication,
        EffectClass.Analysis => DenyFamily.EtabsAnalysisRun,
        EffectClass.Design => DenyFamily.EtabsDesign,
        _ => DenyFamily.EtabsUnclassified,
    };

    private void CheckType(ITypeSymbol? type, SyntaxNode node)
    {
        if (type is null) return;
        var loc = node.GetLocation();
        switch (type)
        {
            case IErrorTypeSymbol err:
                var name = err.ToDisplayString();
                Deny(name, SymbolPolicy.FamilyOfBclName(name), loc);
                return;
            case IDynamicTypeSymbol:
                DenySyntax(DeniedSyntaxKind.Dynamic, "dynamic", loc);
                return;
            case IPointerTypeSymbol or IFunctionPointerTypeSymbol:
                DenySyntax(DeniedSyntaxKind.PointerType, "pointer type", loc);
                return;
            case IArrayTypeSymbol arr:
                CheckType(arr.ElementType, node);
                return;
            case ITypeParameterSymbol:
                return;
            case INamedTypeSymbol named:
                CheckNamedType(named, node);
                return;
            default:
                Deny(type.ToDisplayString(), DenyFamily.Other, loc);
                return;
        }
    }

    private void CheckNamedType(INamedTypeSymbol t, SyntaxNode node)
    {
        if (t.IsAnonymousType) return;
        if (t.IsGenericType) foreach (var a in t.TypeArguments) CheckType(a, node);
        if (t.IsTupleType)
        {
            foreach (var e in t.TupleElements) CheckType(e.Type, node);
            return;
        }
        var asm = t.ContainingAssembly;
        if (asm is null || asm.IsInteractive) return; // declared in the script (D-CM1-6)
        var loc = node.GetLocation();
        if (asm.Name == ScriptCompiler.EtabsAssemblyName)
        {
            if (SymbolPolicy.DeniedEtabsTypeMap.TryGetValue(t.Name, out var family))
                Deny("ETABSv1." + t.Name, family, loc);
            return;
        }
        if (asm.Name == ScriptCompiler.ApiAssemblyName)
        {
            if (!SymbolPolicy.AllowedHostTypeSet.Contains(FullName(t))) Deny(FullName(t), DenyFamily.Other, loc);
            return;
        }

        var outer = t.OriginalDefinition;
        while (outer.ContainingType is { } c) outer = c.OriginalDefinition;
        var qualified = FullName(outer);
        if (SymbolPolicy.AllowedBclTypeSet.Contains(qualified)) return;
        var ns = outer.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (SymbolPolicy.AllowedBclNamespaces.Contains(ns, StringComparer.Ordinal)) return;
        Deny(qualified, SymbolPolicy.FamilyOfBclName(qualified), loc);
    }

    private void DenySyntax(DeniedSyntaxKind kind, string text, Location loc) =>
        Deny(text, SymbolPolicy.DeniedSyntaxMap[kind], loc);

    private void Deny(string symbol, DenyFamily family, Location loc)
    {
        var span = loc.GetMappedLineSpan();
        denied.Add(new DeniedItem(symbol, family, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    /// <summary>Namespace-qualified name without generic arity (<c>System.Collections.Generic.List</c>).</summary>
    private static string FullName(INamedTypeSymbol t)
    {
        var ns = t.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : string.Empty;
        var nesting = string.Empty;
        for (var c = t.ContainingType; c is not null; c = c.ContainingType) nesting = c.Name + "." + nesting;
        return ns + nesting + t.Name;
    }

    private static string Display(ISymbol s) => s.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    private sealed class DeniedOrder : IComparer<DeniedItem>
    {
        public static readonly DeniedOrder Instance = new();

        public int Compare(DeniedItem? x, DeniedItem? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var c = x.Line.CompareTo(y.Line);
            if (c == 0) c = x.Column.CompareTo(y.Column);
            if (c == 0) c = string.CompareOrdinal(x.Symbol, y.Symbol);
            if (c == 0) c = x.Family.CompareTo(y.Family);
            return c;
        }
    }
}

/// <summary>The walk's verdict: denied items in source order, and every ETABSv1 member the script names.</summary>
public sealed record WalkResult(IReadOnlyList<DeniedItem> Denied, IReadOnlyList<NamedMember> Members);
