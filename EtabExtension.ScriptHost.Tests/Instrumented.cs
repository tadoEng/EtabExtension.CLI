// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>
/// A managed stand-in for the ETABS model (no ETABS process, ever): a DispatchProxy over the FakeEtabs stub
/// interfaces. Every call is appended to the shared trace with the number of script log lines written so far
/// (so a script's own evaluation markers can be ordered against the calls), and its arguments before / after.
/// </summary>
public class FakeModel : DispatchProxy
{
    private static readonly string[] FrameNames = ["F1", "F2"];
    private static readonly string[] StoryNames = ["L1"];


    private Trace trace = null!;

    public static T Create<T>(Trace trace)
        where T : class
    {
        var p = DispatchProxy.Create<T, FakeModel>();
        ((FakeModel)(object)p).trace = trace;
        return p;
    }

    internal static object CreateFor(Type iface, Trace trace)
    {
        var p = DispatchProxy.Create(iface, typeof(FakeModel));
        ((FakeModel)p).trace = trace;
        return p;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var m = targetMethod!;
        var a = args ?? [];
        var name = m.DeclaringType!.Name + "." + m.Name;
        trace.AddCall(name, $"call:{name}({Show(a)})");
        if (m.Name.StartsWith("get_", StringComparison.Ordinal))
        {
            return CreateFor(m.ReturnType, trace);
        }
        var w = trace.World;
        w?.MaybeLate(name);
        object? result = name switch
        {
            // the run pipeline's world (CM-1c): the host COM members and the injected hang / dialog
            "cSapModel.GetModelFilename" when w is not null => w.FileNames.TryDequeue(out var fileName) ? fileName : w.FileName,
            "cSapModel.GetPresentUnits_2" when w is not null => w.ReadUnits(a),
            "cSapModel.SetPresentUnits_2" when w is not null => w.WriteUnits(a),
            "cSapModel.GetModelIsLocked" when w is not null => w.ReadLocked(),
            "cFrameObj.SetSection" when w is not null && (string?)a[0] == "POPUP" => Popup(w),
            "cFrameObj.SetSection" when w is not null && (string?)a[0] == "HANG" => w.Block(dialog: false),
            "cFrameObj.SetSection" when w is not null && (string?)a[0] == "DIALOG" => w.Block(dialog: true),
            "cFrameObj.GetNameList" => Fill(a, 0, 2, 1, FrameNames, 0),
            "cFrameObj.AddByCoord" => Set(a, 6, "F-new:" + a[6] + ":" + a[7] + ":" + a[9], 0),
            "cFrameObj.GetSection" => Fill(a, 1, "SEC-" + a[0], 2, string.Empty, 0),
            "cFrameObj.Count" => 7,
            "cAnalyze.GetCaseStatus" => ReadAnalysisStatus(a),
            "cAnalyze.SetRunCaseFlag" when (string?)a[0] == "FAIL" => 7,
            "cView.RefreshView" or "cView.RefreshWindow" when (int)a[0]! == -1 => 7, // test-only failed refresh status
            "cFrameObj.SetSection" when (string?)a[0] == "BOOM" => Boom(),
            "cStory.GetNameList" => Fill(a, 0, 1, 1, StoryNames, 3), // a NON-ZERO status
            "cPropFrame.GetNameList" => Fill(a, 0, 0, 1, Array.Empty<string>(), 5), // a NON-ZERO status
            "cGridSys.GetNameList" => Fill(a, 0, trace.GridSystemNames.Length, 1, trace.GridSystemNames.ToArray(), trace.GridSystemReadStatus),
            "cAreaObj.GetNameList" => Fill(a, 0, trace.AreaNames.Length, 1, trace.AreaNames.ToArray(), trace.AreaNameReadStatus),
            "cLoadCases.GetTypeOAPI" => ReadCaseType(a),
            "cCaseStaticLinear.GetLoads" => ReadLoads(a, false),
            "cCaseResponseSpectrum.GetLoads" => ReadLoads(a, true),
            "cDatabaseTables.GetTableForEditingArray" => ReadTable(a),
            "cDatabaseTables.GetTableForDisplayArray" => ReadTable(a, offset: 1),
            "cDatabaseTables.GetTableForDisplayXMLString" => trace.TableReadStatus,
            "cDatabaseTables.CancelTableEditing" => trace.CancelTables(),
            "cDatabaseTables.ApplyEditedTables" => ApplyTables(a),
            "cDatabaseTables.GetAllFieldsInTable" => ReadTableFields(a),
            "cDatabaseTables.SetTableForEditingArray" when ((string[])a[4]!).Contains("NONZERO", StringComparer.Ordinal) => 7, // valid existing-row edit, NON-ZERO setter
            "cDatabaseTables.SetTableForEditingArray" when ((string[])a[4]!).Contains("THROW", StringComparer.Ordinal) => Boom(), // valid existing-row edit, throwing setter
            _ => m.ReturnType == typeof(void) ? null : m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null,
        };
        trace.Add($"ret:{name}({Show(a)})={result}");
        return result;

        static object Popup(FakeWorld w)
        {
            w.Dialog = FakeWorld.SampleDialog; // the call returns at once and leaves a dialog open
            return 0;
        }

        object Boom()
        {
            trace.Add("changed-then-throw");
            throw new COMException("fake RPC failure", unchecked((int)0x80010105));
        }
    }

    private int ReadAnalysisStatus(object?[] args)
    {
        args[0] = 1;
        args[1] = new[] { "CASE" };
        args[2] = new[] { trace.AnalysisCaseStatus };
        return 0;
    }

    private int ApplyTables(object?[] args)
    {
        args[1] = trace.ApplyFatalErrors;
        args[2] = trace.ApplyErrors;
        return trace.ApplyTables();
    }

    private int ReadTableFields(object?[] args)
    {
        var fields = trace.TableFields ?? [];
        args[2] = fields.Length;
        args[3] = fields.ToArray();
        args[7] = fields.Select(field => !field.EndsWith("GUID", StringComparison.OrdinalIgnoreCase)).ToArray();
        return trace.TableFieldsStatus;
    }

    private int ReadTable(object?[] a, int offset = 0)
    {
        a[2 + offset] = 0;
        if ((string?)a[0] == "Shell Uniform Load Sets" && trace.LoadSetDefinitions is { } definitions)
        {
            a[3 + offset] = definitions.Fields?.ToArray();
            a[4 + offset] = definitions.Records;
            a[5 + offset] = definitions.Data?.ToArray();
            return definitions.Status;
        }
        a[3 + offset] = trace.TableFields?.ToArray();
        a[4 + offset] = trace.TableRecords;
        a[5 + offset] = trace.TableData?.ToArray();
        return trace.TableReadStatus;
    }

    private int ReadCaseType(object?[] a)
    {
        if ((string?)a[0] == "MISSING") return 1;
        a[1] = (string?)a[0] == "WRONG" ? ETABSv1.eLoadCaseType.Modal
            : ((string?)a[0])?.EndsWith("_RS", StringComparison.Ordinal) == true ? ETABSv1.eLoadCaseType.ResponseSpectrum : ETABSv1.eLoadCaseType.LinearStatic;
        a[2] = 0;
        return trace.CaseTypeStatus;
    }

    private int ReadLoads(object?[] a, bool spectrum)
    {
        if (trace.ThrowOnLoadsRead) throw new COMException("trusted load read failed");
        a[1] = 1;
        a[2] = spectrum ? new[] { "U1" } : new[] { "Load" };
        a[3] = spectrum ? new[] { "DBE" } : new[] { "EXISTING_PATTERN" };
        a[4] = new[] { 1.0 };
        if (spectrum) { a[5] = new[] { "Global" }; a[6] = new[] { 0.0 }; }
        return trace.LoadsReadStatus;
    }

    private static object Fill(object?[] a, int i, object? v, int j, object? w, object result)
    {
        a[i] = v;
        a[j] = w;
        return result;
    }

    private static object Set(object?[] a, int i, object? v, object result)
    {
        a[i] = v;
        return result;
    }

    private static string Show(object?[] a) => string.Join(",", a.Select(x => x switch
    {
        null => "null",
        string s => s,
        System.Collections.IEnumerable e => "[" + string.Join(";", e.Cast<object?>()) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => x.ToString(),
    }));
}

/// <summary>The shared, ordered trace of one run: fake calls and (instrumented runs) receipts. Thread-safe.</summary>
public sealed class Trace(ScriptLog log)
{
    private readonly object gate = new();

    public string[]? TableFields { get; set; } = ["Name", "Ordinate", "LineType", "ID", "Angle", "X1", "Y1", "X2", "Y2"];
    public string[]? TableData { get; set; } = ["A", "X", "X (Cartesian)", "1", "", "", "", "", ""];
    public int TableRecords { get; set; } = 1;
    public int TableReadStatus { get; set; }
    public int TableFieldsStatus { get; set; }
    public string[] GridSystemNames { get; set; } = [];
    public int GridSystemReadStatus { get; set; }
    public string[] AreaNames { get; set; } = [];
    public int AreaNameReadStatus { get; set; }
    public (string[]? Fields, int Records, string[]? Data, int Status)? LoadSetDefinitions { get; set; }
    public int AnalysisCaseStatus { get; set; }
    public int CaseTypeStatus { get; set; }
    public int LoadsReadStatus { get; set; }
    public bool ThrowOnLoadsRead { get; set; }
    public int CancelStatus { get; set; }
    public bool CancelThrows { get; set; }
    public int ApplyStatus { get; set; }
    public int ApplyFatalErrors { get; set; }
    public int ApplyErrors { get; set; }
    public bool ApplyThrows { get; set; }
    public int PendingUncheckedTables { get; set; }
    public int AppliedUncheckedTables { get; private set; }

    public int CancelTables()
    {
        if (CancelThrows) throw new COMException("fake cancel failed");
        if (CancelStatus == 0) PendingUncheckedTables = 0;
        return CancelStatus;
    }

    public int ApplyTables()
    {
        AppliedUncheckedTables += PendingUncheckedTables;
        if (ApplyThrows) throw new COMException("fake apply failed");
        return ApplyStatus;
    }

    public List<string> Items { get; } = [];

    /// <summary>The ETABS calls that reached the fake, in order.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>The run pipeline's fake ETABS state, when the trace belongs to a <see cref="FakeWorld"/>.</summary>
    public FakeWorld? World { get; init; }

    public void Add(string item)
    {
        lock (gate)
        {
            Items.Add($"{item}@log{Lines()}");
        }
    }

    public void AddCall(string name, string item)
    {
        lock (gate)
        {
            Items.Add($"{item}@log{Lines()}");
            Calls.Add(name);
        }
    }

    public (string[] Items, string[] Calls) Snapshot()
    {
        lock (gate)
        {
            return ([.. Items], [.. Calls]);
        }
    }

    private int Lines() => log.Text.Count(c => c == '\n');
}

/// <summary>Forwards to the real receipts and records each receipt in the shared trace.</summary>
internal sealed class TracingSink(Receipts inner, Trace trace) : IObserveSink
{
    private readonly IObserveSink sink = inner;

    public int Enter(int site) => Rec(sink.Enter(site), "enter", site);

    public int EnterChecked(int site, object receiver, object?[] arguments) => Rec(sink.EnterChecked(site, receiver, arguments), "enter", site);

    public int EnterTargeted(int site, bool invalidItemType, string? proposedGuid) => Rec(sink.EnterTargeted(site, invalidItemType, proposedGuid), "enter", site);
    public int EnterTableRead(int site, string? tableKey) => Rec(sink.EnterTableRead(site, tableKey), "enter", site);

    public void Status(int ticket, int code)
    {
        sink.Status(ticket, code);
        trace.Add($"status:{ticket}={code}");
    }

    public void TableApplyStatus(int ticket, int code, int fatalErrors, int errors)
    {
        sink.TableApplyStatus(ticket, code, fatalErrors, errors);
        trace.Add($"status:{ticket}={code}");
    }

    public void Done(int ticket)
    {
        sink.Done(ticket);
        trace.Add($"done:{ticket}");
    }

    public void Threw(int ticket, Exception exception)
    {
        sink.Threw(ticket, exception);
        trace.Add($"threw:{ticket}");
    }

    private int Rec(int ticket, string what, int site)
    {
        trace.Add($"{what}:{ticket}:site{site}");
        return ticket;
    }
}

/// <summary>The outcome of one script run on the fake.</summary>
public sealed record FakeRun(object? ReturnValue, Exception? Thrown, Trace Trace, ScriptLog Log, Receipts? Receipts, InstrumentedScript? Instrumented)
{
    /// <summary>The trace without receipts: what the fake saw (and when, relative to the script log).</summary>
    public IReadOnlyList<string> FakeView => [.. Trace.Items.Where(i => i.StartsWith("call:", StringComparison.Ordinal) || i.StartsWith("ret:", StringComparison.Ordinal) || i.StartsWith("changed", StringComparison.Ordinal))];

    public string Describe() =>
        $"return {ReturnValue}; thrown {Thrown?.GetType().Name}: {Thrown?.Message}; log [{Log.Text.Replace('\n', '|')}]; trace [{string.Join(" ", Trace.Items)}]; refusals [{string.Join(" | ", Instrumented?.Refusals.Select(r => $"{r.Id}@{r.Line}:{r.Column} {r.Message}") ?? [])}]";
}

/// <summary>Compiles, walks, instruments and runs a script on the fake (steps 1-6 + the run of step 12, in process).</summary>
public static class Instrumented
{
    public static CompiledScript Compile(string code, IReadOnlySet<ApiFamily> families)
    {
        var compiled = ScriptCompiler.Compile(code, Harness.FakeEtabsDll, 50);
        Assert.True(compiled.ErrorCount == 0, "does not compile: " + string.Join(" | ", compiled.Diagnostics.Select(d => $"{d.Id}@{d.Line}: {d.Message}")));
        var walk = SymbolWalker.Walk(compiled, MemberPolicy.Committed, families);
        Assert.True(walk.Denied.Count == 0, "denied: " + string.Join(", ", walk.Denied.Select(d => $"{d.Family}:{d.Symbol}@{d.Line}:{d.Column}")) + " in: " + code);
        return compiled;
    }

    public static HashSet<ApiFamily> Families(params string[] names) =>
        [.. names.Select(n => RequestValidator.TryParseFamily(n, out var f) ? f : throw new ArgumentException(n))];

    /// <summary>The ORIGINAL script, uninstrumented (no receipt sink).</summary>
    public static FakeRun Plain(string code, params string[] writeFamilies)
    {
        var compiled = Compile(code, Families(writeFamilies));
        var log = new ScriptLog(64000);
        var trace = new Trace(log);
        var state = compiled.Script.RunAsync(new HostGlobals(FakeModel.Create<ETABSv1.cSapModel>(trace), log, new ScriptChecks()), _ => true).GetAwaiter().GetResult();
        return new FakeRun(state.ReturnValue, state.Exception, trace, log, null, null);
    }

    /// <summary>The instrumented script, with the host receipts installed.</summary>
    public static FakeRun Run(string code, string[] writeFamilies, int maxReceipts = 200000, MemberPolicy? members = null, string? nonce = null, Action<Trace>? configure = null)
    {
        var families = Families(writeFamilies);
        var compiled = Compile(code, families);
        var inst = CallRewriter.Instrument(compiled, members ?? MemberPolicy.Committed, nonce);
        var log = new ScriptLog(64000);
        var trace = new Trace(log);
        configure?.Invoke(trace);
        if (inst.Refused)
        {
            return new FakeRun(null, null, trace, log, null, inst);
        }
        var model = FakeModel.Create<ETABSv1.cSapModel>(trace);
        var receipts = new Receipts(inst.Sites, TablePolicy.Committed, families, maxReceipts, model: model);
        using (__Observe.Install(new TracingSink(receipts, trace)))
        {
            var state = inst.Script!.RunAsync(new HostGlobals(model, log, new ScriptChecks()), _ => true).GetAwaiter().GetResult();
            return new FakeRun(state.ReturnValue, state.Exception, trace, log, receipts, inst);
        }
    }

    /// <summary>Instrumentation must not change what the fake sees, what the script logs, returns or throws.</summary>
    public static void AssertSameBehaviour(FakeRun plain, FakeRun instrumented, string name)
    {
        Assert.True(instrumented.Instrumented is { Refused: false }, $"{name}: refused: {instrumented.Describe()}");
        Assert.Equal(plain.FakeView, instrumented.FakeView);
        Assert.Equal(plain.Log.Text, instrumented.Log.Text);
        Assert.Equal(Convert.ToString(plain.ReturnValue, CultureInfo.InvariantCulture), Convert.ToString(instrumented.ReturnValue, CultureInfo.InvariantCulture));
        Assert.Equal(plain.Thrown?.GetType(), instrumented.Thrown?.GetType());
    }

    /// <summary>Every fake call is IMMEDIATELY preceded by its entry receipt and followed by its completion receipt.</summary>
    public static int AssertEveryCallIsReceipted(FakeRun run, string name)
    {
        var items = run.Trace.Items.Select(i => i[..i.LastIndexOf("@log", StringComparison.Ordinal)]).ToList();
        var calls = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].StartsWith("call:", StringComparison.Ordinal))
            {
                continue;
            }
            calls++;
            Assert.True(i > 0 && items[i - 1].StartsWith("enter:", StringComparison.Ordinal), $"{name}: call {items[i]} has no entry receipt right before it: {run.Describe()}");
            var ticket = items[i - 1].Split(':')[1];
            var after = items.Skip(i + 1).SkipWhile(x => x.StartsWith("ret:", StringComparison.Ordinal) || x.StartsWith("changed", StringComparison.Ordinal)).FirstOrDefault();
            Assert.True(after is not null && (after.StartsWith($"status:{ticket}=", StringComparison.Ordinal) || after == $"done:{ticket}" || after == $"threw:{ticket}"), $"{name}: call {items[i]} has no completion receipt right after it: {run.Describe()}");
        }
        Assert.Equal(calls, run.Receipts!.Entries.Count);
        return calls;
    }
}
