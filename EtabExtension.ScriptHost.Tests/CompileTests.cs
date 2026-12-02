// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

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
    /// T5: #r and #load are refused (the resolvers refuse, the walk denies the directive).
    /// Mutation it catches: a default resolver (ScriptMetadataResolver.Default / SourceFileResolver.Default).
    /// </summary>
    [Fact]
    public void r_and_load_directives_are_refused()
    {
        var directives = new (string Code, string Symbol)[]
        {
            ("#r \"System.Net.Http\"\nvar x = 1;", "#r"),
            ("#load \"helper.csx\"\nvar x = 1;", "#load"),
        };
        using var h = new Harness();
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
    /// T8 (before the rewrite; the after-rewrite half is CM-1b's A2): two errors at known user lines are reported
    /// at those lines, not shifted by the host prelude. Mutation it catches: shifted lines (prelude in the same
    /// submission without a line directive).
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
    }
}
