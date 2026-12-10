// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>The host's own source, read as text (T13, T22): code only, comments removed.</summary>
internal static partial class SourceTree
{
    public static readonly string Root = FindRoot();

    public static string ScriptHostSrc => Path.Combine(Root, "src", "EtabExtension.ScriptHost");

    public static string ApiSrc => Path.Combine(Root, "src", "EtabExtension.ScriptHost.Api");

    /// <summary>Windows calls that send input, move focus or close a window: none may appear in host code.</summary>
    public static readonly string[] InputApis =
    [
        "SendInput", "keybd_event", "mouse_event", "PostMessage", "SendMessage", "SetForegroundWindow",
        "SetActiveWindow", "SetFocus", "EndDialog", "DestroyWindow", "BM_CLICK", "WM_CLOSE", "WM_COMMAND", "WM_KEYDOWN",
    ];

    /// <summary>The ways host code could reach a COM member: reflection dispatch, activation, late binding.</summary>
    private static readonly string[] ComDispatchApis =
    [
        "Activator.CreateInstance", "InvokeMember", "GetTypeFromProgID", "GetTypeFromCLSID", "GetActiveObject",
        "BindToMoniker", ".Invoke(", "ComImport", "__ComObject",
    ];

    /// <summary>Every .cs file of the two src projects (no bin / obj).</summary>
    public static IReadOnlyList<string> HostFiles() =>
        [.. new[] { ScriptHostSrc, ApiSrc }
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    /// <summary>The file's text without comments (doc comments, line comments, block comments).</summary>
    public static string Code(string file) => Comments().Replace(File.ReadAllText(file), string.Empty);

    public static bool HasComDispatch(string code) =>
        ComDispatchApis.Any(api => code.Contains(api, StringComparison.Ordinal)) || MethodLookup().IsMatch(code);

    // Type.GetMethod requires arguments. StackFrame.GetMethod() only describes an executing managed frame.
    [GeneratedRegex(@"\.GetMethod\s*\((?!\s*\))")]
    private static partial Regex MethodLookup();

    [GeneratedRegex(@"/\*.*?\*/|//[^\n]*", RegexOptions.Singleline)]
    private static partial Regex Comments();

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "EtabExtension.CLI.slnx")))
            {
                return d.FullName;
            }
        }
        throw new InvalidOperationException("the repository root (EtabExtension.CLI.slnx) was not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>T22 (CM1-L8): nine lifecycle members and nine trusted edit reads; COM dispatch stays in one file.</summary>
[Collection(FakeEtabsGroup.Name)]
public sealed class HostComSurfaceTests
{
    /// <summary>The exact number of .cs files in the two src projects; a new file must be scanned on purpose.</summary>
    public const int HostFileCount = 34;

    /// <summary>
    /// T22: (a) the dispatch table holds exactly the 9 reviewed entries and each of the 9 qualified names
    /// resolves to its own entry (9 controls); a dispatch requested for an unreviewed member (cFile.Save) is refused
    /// (1), and Helper..ctor dispatched by name works on the fake (control). (b) the executable code of the 2 src
    /// projects (34 files, counted) has 0 COM dispatch sites outside ComSession.cs, and ComSession.cs has them.
    /// (c) 0 input-sending, focus or close calls and 0 EtabSharp references in those files; no project reference
    /// or package named EtabSharp.
    /// Mutations it catches: add an unreviewed entry to the dispatch table; dispatch by a caller-supplied member name
    /// without the table (DispatchByName skips TryResolve).
    /// </summary>
    [Fact]
    public void host_com_dispatch_stays_inside_the_nine_member_allow_list()
    {
        // (a)
        Assert.Equal(ComSession.MembersCount, ComSession.Table.Count);
        Assert.Equal(9, Enum.GetValues<HostComMember>().Length);
        var expected = Compile.SymbolPolicy.HostComMembers; // the counted list T1 pins (9)
        Assert.Equal(Compile.SymbolPolicy.HostComMembersCount, expected.Length);
        foreach (var name in expected)
        {
            Assert.True(ComSession.TryResolve(name, out var member), name);
            Assert.Equal(name, ComSession.Table[member].Qualified);
        }
        Assert.Equal(expected.Order(StringComparer.Ordinal), ComSession.Table.Values.Select(e => e.Qualified).Order(StringComparer.Ordinal));
        var etabs = ComSession.LoadApi(Harness.FakeEtabsDll);
        Assert.False(ComSession.TryResolve("cFile.Save", out _));
        Assert.Throws<HostComRefusedException>(() => ComSession.DispatchByName(etabs, "cFile.Save", null, []));
        Assert.IsType<ETABSv1.Helper>(ComSession.DispatchByName(etabs, "Helper..ctor", null, []));

        // Nine trusted edit reads, plus one refused write name; neither list admits a host save.
        Assert.Equal(["cAreaObj.GetNameList", "cCaseResponseSpectrum.GetLoads", "cCaseStaticLinear.GetLoads", "cDatabaseTables.GetTableForEditingArray",
            "cGridSys.GetNameList", "cLoadCases.GetTypeOAPI", "cSapModel.AreaObj", "cSapModel.GridSys", "cSapModel.LoadCases"],
            ComSession.GuardReadMembers.Order(StringComparer.Ordinal));
        Assert.Equal(9, ComSession.GuardReadMembers.Count);
        Assert.Throws<HostComRefusedException>(() => ComSession.GuardRead(new object(), "cFile.Save", [], new Compile.RunGate()));

        // (b)
        var files = SourceTree.HostFiles();
        Assert.Equal(HostFileCount, files.Count);
        var dispatching = files.Where(f => SourceTree.HasComDispatch(SourceTree.Code(f))).Select(Path.GetFileName).ToList();
        Assert.Equal(["ComSession.cs"], dispatching);

        // (c)
        foreach (var f in files)
        {
            var code = SourceTree.Code(f);
            Assert.DoesNotContain("EtabSharp", code, StringComparison.Ordinal);
            foreach (var api in SourceTree.InputApis)
            {
                Assert.False(code.Contains(api, StringComparison.Ordinal), $"{Path.GetFileName(f)} calls {api}");
            }
        }
        foreach (var proj in new[] { SourceTree.ScriptHostSrc, SourceTree.ApiSrc }.SelectMany(d => Directory.EnumerateFiles(d, "*.csproj")))
        {
            Assert.DoesNotMatch(@"<(Project|Package)Reference[^>]*EtabSharp", File.ReadAllText(proj));
        }
    }
}
