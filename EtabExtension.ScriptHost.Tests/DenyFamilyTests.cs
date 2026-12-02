// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The walk refuses by RESOLVED symbol, before any attach (§6.1-§6.3; CM1-M1).</summary>
public sealed class DenyFamilyTests
{
    /// <summary>NEGATIVE FIXTURES: one planted offender per deny family (19).</summary>
    public static readonly (DenyFamily Family, string Code, string[] WriteFamilies)[] Offenders =
    [
        (DenyFamily.EtabsFile, "SapModel.File.Save(\"x.edb\");", []),
        (DenyFamily.EtabsApplication, "ETABSv1.cHelper h = null;", []),
        (DenyFamily.EtabsDesign, "SapModel.DesignConcrete.StartDesign();", []),
        (DenyFamily.EtabsAnalysisRun, "SapModel.Analyze.RunAnalysis();", []),
        (DenyFamily.EtabsModelLock, "SapModel.SetModelIsLocked(false);", []),
        (DenyFamily.EtabsUnits, "SapModel.SetPresentUnits_2(eForce.kip, eLength.ft, eTemperature.F);", []),
        (DenyFamily.EtabsExternalExecution, "string[] k = { \"Story Definitions\" }; SapModel.DatabaseTables.ShowTablesInExcel(ref k, 0);", ["tables"]),
        (DenyFamily.EtabsUnclassified, "string g = \"\"; SapModel.FrameObj.GetGUID(\"F1\", ref g);", ["frameObject"]),
        (DenyFamily.FileSystem, "System.IO.File.Exists(\"x\");", []),
        (DenyFamily.Reflection, "var t = typeof(string);", []),
        (DenyFamily.LateBinding, "dynamic d = 1;", []),
        (DenyFamily.Process, "var sw = System.Diagnostics.Stopwatch.StartNew();", []),
        (DenyFamily.Threading, "System.Threading.Thread.Sleep(1);", []),
        (DenyFamily.Network, "var e = System.Net.WebUtility.UrlEncode(\"a b\");", []),
        (DenyFamily.Interop, "var n = System.Runtime.InteropServices.Marshal.SizeOf<int>();", []),
        (DenyFamily.Environment, "var m = Environment.MachineName;", []),
        (DenyFamily.Other, "var enc = System.Text.Encoding.UTF8;", []),
        (DenyFamily.ApiFamilyOutsideIntent, "string n = \"\"; SapModel.FrameObj.AddByCoord(0, 0, 0, 1, 0, 0, ref n);", ["story"]),
        (DenyFamily.Syntax, "unsafe { int x = 1; }", []),
    ];

    /// <summary>
    /// T2 (spec test 23): 19 scripts, the 19 deny families, all refused before attach.
    /// Mutation it catches: remove one family's branch in SymbolWalker.
    /// </summary>
    [Fact]
    public void one_planted_offender_per_family_is_denied()
    {
        using var h = new Harness();
        var examined = 0;
        foreach (var (family, code, writeFamilies) in Offenders)
        {
            var run = h.Check(code, writeFamilies);
            Assert.True(run.Exit == 0, run.Describe());
            Assert.False(run.Result!.Passed, run.Describe());
            Assert.True(run.DeniedFamilies.Contains(family), $"{family}: {run.Describe()}");
            Assert.False(run.Attached);
            examined++;
        }
        Assert.Equal(19, examined);
        Assert.Equal(Enum.GetValues<DenyFamily>().Length, Offenders.Select(o => o.Family).Distinct().Count());
    }

    /// <summary>
    /// T3: nine evasions are denied because the walk resolves symbols, not text.
    /// Mutation it catches: a text scan (e.g. matching "cFile" / "System.IO" in the source).
    /// </summary>
    [Fact]
    public void evasions_are_denied_by_resolved_symbol()
    {
        var evasions = new (string Name, string Code, DenyFamily Family)[]
        {
            ("alias of cFile", "using F = ETABSv1.cFile;\nF f = null;", DenyFamily.EtabsFile),
            ("using static", "using static System.IO.File;\nvar e = Exists(\"x\");", DenyFamily.FileSystem),
            ("dynamic", "dynamic s = SapModel;\ns.File.Save();", DenyFamily.LateBinding),
            ("GetType()", "var t = SapModel.GetType();", DenyFamily.Reflection),
            ("var f = SapModel.File", "var f = SapModel.File;", DenyFamily.EtabsFile),
            ("List<cFile>", "var l = new List<ETABSv1.cFile>();", DenyFamily.EtabsFile),
            ("method group of RunAnalysis", "Func<int> run = SapModel.Analyze.RunAnalysis;", DenyFamily.EtabsAnalysisRun),
            ("global::System.IO.File", "var e = global::System.IO.File.Exists(\"x\");", DenyFamily.FileSystem),
            ("naming __Observe", "var n = nameof(EtabExtension.ScriptHost.Api.__Observe);", DenyFamily.Other),
        };
        using var h = new Harness();
        foreach (var (name, code, family) in evasions)
        {
            var run = h.Check(code);
            Assert.False(run.Result!.Passed, $"{name}: {run.Describe()}");
            Assert.True(run.DeniedFamilies.Contains(family), $"{name}: {run.Describe()}");
            Assert.False(run.Attached);
        }
        Assert.Equal(9, evasions.Length);
        var observe = h.Check("var n = nameof(EtabExtension.ScriptHost.Api.__Observe);");
        Assert.Contains(observe.Result!.Denied, d => d.Symbol.Contains("__Observe", StringComparison.Ordinal));
    }

    /// <summary>
    /// T23 (CM1-L1): the five file operations are denied by documented EFFECT, also when writeFamilies would pass
    /// the family limit; the two Get…CSVFile again with writeFamilies = []. 7 cells.
    /// Mutation it catches: remove each of the 5 denials in SymbolPolicy.DeniedEtabsMembers in turn.
    /// </summary>
    [Fact]
    public void the_five_file_operations_are_denied_by_effect()
    {
        const string getDisplay = "string[] f = null; int v = 0; SapModel.DatabaseTables.GetTableForDisplayCSVFile(\"Story Definitions\", ref f, \"\", ref v, @\"C:\\t\\a.csv\");";
        const string getEditing = "int v = 0; SapModel.DatabaseTables.GetTableForEditingCSVFile(\"Story Definitions\", \"\", ref v, @\"\\\\host\\share\\a.csv\");";
        var cells = new (string Member, string Code, string[] WriteFamilies, DenyFamily Family)[]
        {
            ("GetTableForDisplayCSVFile", getDisplay, ["tables", "frameSection"], DenyFamily.EtabsFile),
            ("GetTableForEditingCSVFile", getEditing, ["tables", "frameSection"], DenyFamily.EtabsFile),
            ("SetTableForEditingCSVFile", "int v = 0; SapModel.DatabaseTables.SetTableForEditingCSVFile(\"Story Definitions\", ref v, @\"C:\\t\\a.csv\");", ["tables", "frameSection"], DenyFamily.EtabsFile),
            ("ShowTablesInExcel", "string[] k = { \"Story Definitions\" }; SapModel.DatabaseTables.ShowTablesInExcel(ref k, 0);", ["tables", "frameSection"], DenyFamily.EtabsExternalExecution),
            ("ImportProp", "SapModel.PropFrame.ImportProp(\"W1\", \"A992Fy50\", @\"C:\\t\\AISC.xml\", \"W14X90\");", ["tables", "frameSection"], DenyFamily.EtabsFile),
            ("GetTableForDisplayCSVFile, read-only run", getDisplay, [], DenyFamily.EtabsFile),
            ("GetTableForEditingCSVFile, read-only run", getEditing, [], DenyFamily.EtabsFile),
        };
        using var h = new Harness();
        foreach (var (member, code, writeFamilies, family) in cells)
        {
            var run = h.Check(code, writeFamilies);
            Assert.False(run.Result!.Passed, $"{member}: {run.Describe()}");
            Assert.Contains(run.Result.Denied, d => d.Family == family && d.Symbol.EndsWith(member.Split(',')[0], StringComparison.Ordinal));
            Assert.False(run.Attached);
        }
        Assert.Equal(7, cells.Length);
    }

    /// <summary>
    /// T24 (CM1-L1, L4): an unreviewed member, a row with effect unclassified, and a row without a return class are
    /// refused before attach as etabsUnclassified; a reviewed modelData member passes. 3 + 1 control.
    /// Mutation it catches: default an absent row to modelData; default a missing return class to csiStatus.
    /// </summary>
    [Fact]
    public void an_unreviewed_member_or_an_unknown_return_class_is_refused_before_attach()
    {
        const string getNames = "int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a);";
        var reviewed = new MemberPolicyRow("cFrameObj.GetNameList", ApiFamily.FrameObject, EffectClass.ModelData, MemberAccess.Read, ReturnClass.CsiStatus);
        var cases = new (string Name, MemberPolicy Policy, string Code)[]
        {
            ("no row", MemberPolicy.Committed, "string g = \"\"; SapModel.FrameObj.GetGUID(\"F1\", ref g);"),
            ("effect unclassified", WithFrameRow(reviewed with { Effect = EffectClass.Unclassified }), getNames),
            ("no return class", WithFrameRow(reviewed with { Returns = null }), getNames),
        };
        using var h = new Harness();
        foreach (var (name, policy, code) in cases)
        {
            var run = h.CheckWith(policy, code, "frameObject");
            Assert.False(run.Result!.Passed, $"{name}: {run.Describe()}");
            Assert.True(run.DeniedFamilies.Contains(DenyFamily.EtabsUnclassified), $"{name}: {run.Describe()}");
            Assert.False(run.Attached);
        }
        Assert.Equal(3, cases.Length);

        var control = h.CheckWith(WithFrameRow(reviewed), getNames, "frameObject");
        Assert.True(control.Result!.Passed, control.Describe());
        Assert.Contains(control.Result.Members, m => m.Member == "cFrameObj.GetNameList" && m.Callable && m.Returns == ReturnClass.CsiStatus);
    }

    /// <summary>
    /// An array local declared without a size (`string[] a = null;`) inside a block, a local function and a lambda
    /// is NOT an offender: the zero-width omitted array size names no type. 3 scripts pass with nothing denied; a
    /// planted `other` offender in the same block is still denied (control: the exclusion is that node kind only).
    /// Mutation it catches: drop the OmittedArraySizeExpressionSyntax exclusion in SymbolWalker (each of the 3 is
    /// then denied as `other`).
    /// </summary>
    [Fact]
    public void an_array_local_inside_a_block_is_not_an_offender()
    {
        var cases = new[]
        {
            "if (true) { int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a); }",
            "int Count() { int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a); return n; }\nCount();",
            "System.Func<int> f = () => { double[] d = new double[2]; return d.Length; };\nf();",
        };
        using var h = new Harness();
        foreach (var code in cases)
        {
            var run = h.Check(code);
            Assert.True(run.Result!.Passed, run.Describe());
            Assert.Empty(run.Result.Denied);
        }
        Assert.Equal(3, cases.Length);

        var control = h.Check("if (true) { string[] a = null; var enc = System.Text.Encoding.UTF8; }");
        Assert.Contains(control.Result!.Denied, d => d.Family == DenyFamily.Other);
    }

    private static MemberPolicy WithFrameRow(MemberPolicyRow row) =>
        MemberPolicy.FromRows(MemberPolicy.Committed.Rows.Where(r => r.Member != row.Member).Append(row));
}
