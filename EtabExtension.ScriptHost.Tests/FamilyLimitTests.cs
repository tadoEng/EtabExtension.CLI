// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The API family limit (§5.3 row 3) and the build patterns the allow-lists must admit.</summary>
public sealed class FamilyLimitTests
{
    /// <summary>
    /// T6 (spec test 24): a frameObject write with writeFamilies = [story] is denied; the same family's read
    /// passes; `design` in the request is a bad request (exit 2). 3 cases.
    /// Mutation it catches: no family limit (drop the writeFamilies test in SymbolWalker.CheckEtabsMember).
    /// </summary>
    [Fact]
    public void a_write_outside_the_request_families_is_denied()
    {
        using var h = new Harness();
        var write = h.Check("string n = \"\"; SapModel.FrameObj.AddByCoord(0, 0, 0, 1, 0, 0, ref n);", "story");
        Assert.False(write.Result!.Passed, write.Describe());
        Assert.Contains(write.Result.Denied, d => d.Family == DenyFamily.ApiFamilyOutsideIntent && d.Symbol == "ETABSv1.cFrameObj.AddByCoord");

        var read = h.Check("int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a);", "story");
        Assert.True(read.Result!.Passed, read.Describe());

        var design = h.Check("var x = 1;", "design");
        Assert.Equal(Cli.ExitBadRequest, design.Exit);
        Assert.False(design.ResultFileExists);
        Assert.Equal("rejected", design.Phases[^1]);
    }

    /// <summary>The six positive build patterns (T7).</summary>
    public static readonly (string Name, string Code)[] BuildPatterns =
    [
        ("story", """
            string[] names = { "L1", "L2", "L3" };
            double[] heights = { 12, 10, 10 };
            bool[] master = { true, false, false };
            string[] similar = { "", "L1", "L1" };
            bool[] splice = { false, false, false };
            double[] spliceHeight = { 0, 0, 0 };
            int[] color = { 0, 0, 0 };
            int ret = SapModel.Story.SetStories_2(0, names.Length, ref names, ref heights, ref master, ref similar, ref splice, ref spliceHeight, ref color);
            Check.Require(ret == 0, "stories set");
            """),
        ("material", """
            int r1 = SapModel.PropMaterial.SetMaterial("C5000", eMatType.Concrete);
            int r2 = SapModel.PropMaterial.SetMPIsotropic("C5000", 4287, 0.2, 5.5e-6);
            int n = 0; string[] mats = null;
            SapModel.PropMaterial.GetNameList(ref n, ref mats);
            Log.Value("materials", n);
            """),
        ("section", """
            int r = SapModel.PropFrame.SetRectangle("C24x24", "C5000", 24, 24);
            double[] mods = { 1, 1, 1, 1, 1, 1, 0.7, 0.7 };
            SapModel.PropFrame.SetModifiers("C24x24", ref mods);
            Check.Claim("section", "C24x24");
            """),
        ("frame", """
            string name = "";
            int r = SapModel.FrameObj.AddByCoord(0, 0, 0, 0, 0, 12, ref name, "C24x24");
            SapModel.FrameObj.SetSection(name, "C24x24");
            SapModel.FrameObj.SetLocalAxes(name, 90);
            """),
        ("LINQ loop", """
            var grid = Enumerable.Range(0, 4).SelectMany(i => Enumerable.Range(0, 3).Select(j => (x: i * 30.0, y: j * 25.0))).ToList();
            var made = new List<string>();
            foreach (var (x, y) in grid.OrderBy(p => p.x).ThenBy(p => p.y))
            {
                string name = "";
                if (SapModel.FrameObj.AddByCoord(x, y, 0, x, y, 12, ref name) == 0) made.Add(name);
            }
            var byX = made.GroupBy(m => m.Length).ToDictionary(g => g.Key, g => g.Count());
            Log.Value("columns", made.Count);
            """),
        ("interpolation", """
            using System.Globalization;
            using System.Text;
            int n = 0; string[] stories = null;
            SapModel.Story.GetNameList(ref n, ref stories);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++)
            {
                double h = 0;
                SapModel.Story.GetHeight(stories[i], ref h);
                sb.Append($"{stories[i]}: {h.ToString("F2", CultureInfo.InvariantCulture)} ft; ");
            }
            Log.Info($"stories {n}: {sb}");
            string Describe(double v) => string.Format(CultureInfo.InvariantCulture, "{0:F1}", Math.Round(v, 1));
            Log.Info(Describe(1.25));
            """),
    ];

    /// <summary>
    /// T7: six positive scripts (story, material, section, frame, LINQ loop, interpolation) pass with 0 denied.
    /// Mutation it catches: an allow-list too tight to build with (e.g. drop System.Linq.Enumerable or the
    /// System.Collections.Generic namespace from SymbolPolicy).
    /// </summary>
    [Fact]
    public void allowed_build_patterns_compile_and_run()
    {
        using var h = new Harness();
        var examined = 0;
        foreach (var (name, code) in BuildPatterns)
        {
            var run = h.Check(code, "story", "material", "frameSection", "frameObject");
            Assert.True(run.Result!.Passed, $"{name}: {run.Describe()}");
            Assert.Empty(run.Result.Denied);
            Assert.DoesNotContain(run.Result.Diagnostics, d => d.Severity == "error");
            examined++;
        }
        Assert.Equal(6, examined);
    }
}
