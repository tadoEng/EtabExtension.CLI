// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>NP-H4: 7 named regressions, 11 scenarios through the real run pipeline on fake ETABS.</summary>
[Collection(FakeEtabsGroup.Name)]
public sealed class ModelIdentityTests
{
    private const string Read = "Log.Info(\"ran\"); return SapModel.FrameObj.Count();";

    /// <summary>1 case. Mutation: drop the .$et sibling rule before the run.</summary>
    [Fact]
    public void drop_the_et_sibling_rule_before_run()
    {
        var reported = Path.ChangeExtension(FakeWorld.ModelPath.ToUpperInvariant(), ".$ET");
        var run = Run(reported, FakeWorld.ModelPath);
        AssertAccepted(run, reported, FakeWorld.ModelPath);
    }

    /// <summary>1 case. Mutation: drop the .$et sibling rule after the run.</summary>
    [Fact]
    public void drop_the_et_sibling_rule_after_run()
    {
        var reported = Path.ChangeExtension(FakeWorld.ModelPath, ".$et");
        var run = Run(FakeWorld.ModelPath, reported);
        AssertAccepted(run, FakeWorld.ModelPath, reported);
    }

    /// <summary>2 cases, before and after. Mutation: accept any .$et, even a different stem.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void accept_any_et_with_a_different_stem(bool afterRun) =>
        AssertRefused(@"C:\scratch\cm1c\other.$et", afterRun);

    /// <summary>2 cases, before and after. Mutation: accept any extension of the same stem.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void accept_any_extension_including_e2k(bool afterRun) =>
        AssertRefused(Path.ChangeExtension(FakeWorld.ModelPath, ".e2k"), afterRun);

    /// <summary>2 cases, before and after. Mutation: accept any .$et with the same name in another folder.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void accept_any_et_in_another_folder(bool afterRun) =>
        AssertRefused(@"C:\other\model.$et", afterRun);

    /// <summary>2 cases, before and after. Mutation: accept a blank model answer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void accept_a_blank_model_answer(bool afterRun) =>
        AssertRefused(string.Empty, afterRun);

    /// <summary>1 case exercising both comparisons. Mutation: compare the same path case-sensitively.</summary>
    [Fact]
    public void compare_the_same_path_case_sensitively()
    {
        var reported = FakeWorld.ModelPath.ToUpperInvariant();
        AssertAccepted(Run(reported, reported), reported, reported);
    }

    private static PipelineRun Run(string before, string after)
    {
        using var h = new RunHarness();
        h.World.FileNames.Enqueue(before);
        h.World.FileNames.Enqueue(after);
        return h.Run(Read);
    }

    private static void AssertAccepted(PipelineRun run, string before, string after)
    {
        Assert.Equal(0, run.Exit);
        Assert.True(run.Class == (RunClass.ReadOnly, null), run.Describe());
        Assert.Equal(before, run.Result!.Observed.ModelFileBefore);
        Assert.Equal(after, run.Result.Observed.ModelFileAfter);
        Assert.Equal("ran\n", run.Result.Stdout);
        Assert.Equal(2, run.Result.Observed.Calls.Entered); // FrameObj navigation and Count
        Assert.Equal(2, run.Calls.Count(c => c == "cSapModel.GetModelFilename"));
        Assert.Contains("cFrameObj.Count", run.ScriptCalls);
    }

    private static void AssertRefused(string reported, bool afterRun)
    {
        var before = afterRun ? FakeWorld.ModelPath : reported;
        var run = Run(before, reported);
        Assert.Equal(0, run.Exit);
        Assert.True(run.Class == (RunClass.Uncertain, UncertainReason.ModelFileChanged), run.Describe());
        Assert.Equal(before, run.Result!.Observed.ModelFileBefore);
        Assert.Equal(afterRun ? reported : null, run.Result.Observed.ModelFileAfter);
        Assert.Equal(afterRun ? 2 : 0, run.Result.Observed.Calls.Entered);
        if (afterRun)
        {
            Assert.Equal("ran\n", run.Result.Stdout);
            Assert.Contains("cFrameObj.Count", run.ScriptCalls);
        }
        else
        {
            Assert.Empty(run.ScriptCalls);
            Assert.Equal(string.Empty, run.Result.Stdout);
            Assert.DoesNotContain("running", run.Phases);
            Assert.DoesNotContain("cSapModel.SetPresentUnits_2", run.Calls);
        }
    }
}
