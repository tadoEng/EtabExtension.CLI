// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using Microsoft.CodeAnalysis;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>Compile first: no attach until the script compiles; the closed compile (§6 steps 2-3, 5).</summary>
public sealed class CompileTests
{
    /// <summary>
    /// T4 (spec test 22): three scripts that do not compile are refused with diagnostics; nothing attaches
    /// (no `attaching` phase line). Mutation it catches: attach before compile (here: a check that reports
    /// passed when the compilation has errors, i.e. drop the ErrorCount term in CheckOutcome.Passed).
    /// </summary>
    [Fact]
    public void a_script_that_does_not_compile_attaches_nothing()
    {
        var scripts = new[]
        {
            "int x = ;",
            "var n = SapModel.FrameObj.NoSuchMember();",
            "string s = 42;",
        };
        using var h = new Harness();
        foreach (var code in scripts)
        {
            var run = h.Check(code, "frameObject");
            Assert.Equal(0, run.Exit);
            Assert.False(run.Result!.Passed, run.Describe());
            Assert.Contains(run.Result.Diagnostics, d => d.Severity == "error");
            Assert.False(run.Attached);
            Assert.Equal(["started", "compiled", "done"], run.Phases);
        }
        Assert.Equal(3, scripts.Length);
    }

    /// <summary>
    /// T5: #r and #load are refused. (1) Existing-file canaries, checked first (see below). (2) The 2 directive fixtures are refused by check (walk + diagnostics).
    /// Canaries: a real DLL and a real .csx on disk. The CONFIGURED metadata resolver resolves
    /// the DLL to nothing and the compilation holds no reference to it; the CONFIGURED source resolver resolves
    /// the .csx to nothing and the compilation holds no tree from it (its symbol stays unbound). 4 assertions,
    /// 2 per resolver, so each resolver is pinned on its own.
    /// Mutations it catches (each fails its OWN half): ScriptMetadataResolver.Default in place of the refusing
    /// metadata resolver (fails the metadata canary); SourceFileResolver.Default in place of the refusing source
    /// resolver (fails the source canary).
    /// </summary>
    [Fact]
    public void r_and_load_directives_are_refused()
    {
        // ---- (1) existing-file canaries, FIRST, so a resolver mutation fails its own assertion ----
        using var h = new Harness();
        var canaryDll = Path.Combine(h.Dir, "canary.dll").Replace(Path.DirectorySeparatorChar, '/');
        File.Copy(typeof(CompileTests).Assembly.Location, canaryDll);
        var canaryCsx = Path.Combine(h.Dir, "canary.csx").Replace(Path.DirectorySeparatorChar, '/');
        File.WriteAllText(canaryCsx, "var canaryLoaded = 1;\n");
        Assert.True(File.Exists(canaryDll) && File.Exists(canaryCsx));
        var options = ScriptCompiler.Options(Harness.FakeEtabsDll);
        var examined = 0;

        // metadata resolver half
        Assert.True(options.MetadataResolver.ResolveReference(canaryDll, null, MetadataReferenceProperties.Assembly).IsEmpty, "metadata: the configured metadata resolver resolved an existing DLL");
        examined++;
        var withR = ScriptCompiler.Compile($"#r \"{canaryDll}\"\nvar x = 1;", Harness.FakeEtabsDll, 50);
        Assert.DoesNotContain(withR.Compilation.References, r => r is PortableExecutableReference pe && string.Equals(pe.FilePath?.Replace(Path.DirectorySeparatorChar, '/'), canaryDll, StringComparison.OrdinalIgnoreCase));
        examined++;

        // source resolver half
        Assert.True(options.SourceResolver.ResolveReference(canaryCsx, null) is null, "source: the configured source resolver resolved an existing .csx");
        examined++;
        var withLoad = ScriptCompiler.Compile($"#load \"{canaryCsx}\"\nvar y = canaryLoaded;", Harness.FakeEtabsDll, 50);
        Assert.DoesNotContain(withLoad.Compilation.SyntaxTrees, t => string.Equals(t.FilePath.Replace(Path.DirectorySeparatorChar, '/'), canaryCsx, StringComparison.OrdinalIgnoreCase));
        examined++;

        Assert.Equal(4, examined);

        // ---- (2) the 2 directive fixtures ----
        var directives = new (string Code, string Symbol)[]
        {
            ("#r \"System.Net.Http\"\nvar x = 1;", "#r"),
            ("#load \"helper.csx\"\nvar x = 1;", "#load"),
        };
        foreach (var (code, symbol) in directives)
        {
            var run = h.Check(code);
            Assert.False(run.Result!.Passed, run.Describe());
            Assert.Contains(run.Result.Denied, d => d.Symbol == symbol && d.Family == DenyFamily.Syntax);
            Assert.Contains(run.Result.Diagnostics, d => d.Severity == "error");
        }
        Assert.Equal(2, directives.Length);
    }

    /// <summary>
    /// T8: two errors at known user lines are reported at those lines (1) before the rewrite, not shifted by the
    /// host prelude, and (2) AFTER the CM-1b rewrite: a script whose ETABS calls span lines (a member name with a
    /// line break and a comment after it, a call whose arguments start on the next line) is instrumented and recompiled;
    /// its 2 errors keep lines 3 and 5, and the 4 call sites carry their user lines [2, 2, 4, 5].
    /// Mutations it catches: (1) the prelude in the same submission without a line directive; (2) the rewriter
    /// drops the trivia of the tokens it removes (CallRewriter.SiteRewriter `moved`), which moves a line break.
    /// </summary>
    [Fact]
    public void diagnostics_use_the_users_line_numbers()
    {
        const string code = "using System.Text;\nvar sb = new StringBuilder();\nint a = undefinedOne;\nsb.Append(1);\nint b = undefinedTwo;\n";
        using var h = new Harness();
        var run = h.Check(code);
        var errors = run.Result!.Diagnostics.Where(d => d.Severity == "error").ToList();
        Assert.Equal(2, errors.Count);
        Assert.Equal([3, 5], errors.Select(e => e.Line));
        Assert.Equal([9, 9], errors.Select(e => e.Column));

        // ---- (2) after the rewrite ----
        const string spread = "int n = 0; string[] a = null;\nvar r = SapModel.FrameObj.GetNameList(\n    ref n, ref a) + undefinedOne;\nvar c = SapModel.FrameObj // the model's frames\n    .Count(); int b = undefinedTwo;\n";
        var compiled = ScriptCompiler.Compile(spread, Harness.FakeEtabsDll, 50);
        Assert.Equal([3, 5], compiled.Diagnostics.Where(d => d.Severity == "error").Select(d => d.Line));
        var inst = CallRewriter.Instrument(compiled, MemberPolicy.Committed);
        Assert.Equal([2, 2, 4, 5], inst.Sites.Select(s => s.Line));
        var after = inst.Refusals.Where(r => r.Message.Contains("CS0103", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, after.Count);
        Assert.Equal([3, 5], after.Select(e => e.Line));
        Assert.Equal(spread.Count(ch => ch == '\n'), inst.RewrittenUserCode.Count(ch => ch == '\n'));
    }
}
