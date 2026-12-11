// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

/// <summary>CM-1b (checkpoint A2): the per-call-site forwarding rewrite and its receipts (§6.4 + CM1-A1.2), on the fake.</summary>
public sealed class InstrumentationTests
{
    private static readonly string[] Build = ["story", "material", "frameSection", "frameObject"];

    /// <summary>
    /// T15: 5 base calls (2 non-zero statuses): the fake's view (calls, ref / out values, order against the
    /// script log), the log and the return value are EQUAL with and without instrumentation, and every call
    /// has an entry receipt right before it and a completion receipt right after it. + 4 controls (CM1-L5):
    /// (a) nested A(B()): the inner call's entry AND completion come before the outer call's entry;
    /// (b) an int DATA return (Count = 7) is no code: no returnCodes line, nonZeroStatus 0;
    /// (c) a call that changes the fake then throws, caught by the script: entry present, completion = exception,
    ///     trace.complete == false (the class uncertain / incompleteCall is CM-1c's classifier: T16);
    /// (d) maxReceipts = 3 with 5 calls: truncated, complete == false, calls 4 and 5 never reach the fake.
    /// 9 cases.
    /// Mutations it catches: base: leave one shape uninstrumented (CallRewriter.Instrument skips property sites);
    /// dispatch positionally instead of by name (AppendWrapper). (a) instrument only the outermost call.
    /// (b) classify by Int32 (AppendWrapper emits Status for every int return). (c) write the receipt only after
    /// the call returns (Enter moved after the dispatch). (d) drop receipts at the cap and keep complete = true
    /// (Receipts.Admit lets the call through without an entry).
    /// </summary>
    [Fact]
    public void every_etabs_call_has_an_entry_and_a_completion_receipt_and_the_instrumentation_changes_nothing()
    {
        var cases = 0;

        // ---- base: 5 calls, 2 non-zero statuses ----
        const string baseCalls = """
            int n = 0; string[] a = null;
            var r1 = SapModel.FrameObj.GetNameList(ref n, ref a);
            string nm = "N";
            var r2 = SapModel.FrameObj.AddByCoord(0, 0, 0, 0, 0, 12, ref nm, "C24");
            var r3 = SapModel.FrameObj.SetSection(nm, "C24");
            int sn = 0; string[] st = null;
            var r4 = SapModel.Story.GetNameList(ref sn, ref st);
            int pn = 0; string[] pf = null;
            var r5 = SapModel.PropFrame.GetNameList(ref pn, ref pf);
            return $"{r1} {n} {a[1]} {r2} {nm} {r3} {r4} {sn} {st[0]} {r5}";
            """;
        var plain = Instrumented.Plain(baseCalls, Build);
        var run = Instrumented.Run(baseCalls, Build);
        Instrumented.AssertSameBehaviour(plain, run, "base");
        Assert.Equal("0 2 F2 0 F-new:N:C24:Global 0 3 1 L1 5", run.ReturnValue);
        Assert.Equal(10, Instrumented.AssertEveryCallIsReceipted(run, "base")); // 5 methods + 5 property reads
        Assert.Equal(5, run.Receipts!.Entries.Count(e => e.Site.Returns == ReturnClass.CsiStatus));
        Assert.Equal(2, run.Receipts.Calls.NonZeroStatus);
        Assert.Equal(
            ["cFrameObj.AddByCoord=0x1", "cFrameObj.GetNameList=0x1", "cFrameObj.SetSection=0x1", "cPropFrame.GetNameList=5x1", "cStory.GetNameList=3x1"],
            run.Receipts.ReturnCodes.Select(l => $"{l.Member}={l.Code}x{l.Count}"));
        Assert.True(run.Receipts.Trace.Complete);
        cases++;

        // ---- (a) nested A(B()) ----
        const string nested = "return SapModel.FrameObj.SetSection(\"F\" + SapModel.FrameObj.Count(), \"C24\");";
        var na = Instrumented.Run(nested, Build);
        Instrumented.AssertSameBehaviour(Instrumented.Plain(nested, Build), na, "nested");
        var methods = na.Receipts!.Entries.Where(e => e.Site.Member is "cFrameObj.Count" or "cFrameObj.SetSection").ToList();
        Assert.Equal(["cFrameObj.Count", "cFrameObj.SetSection"], methods.Select(e => e.Site.Member));
        Assert.All(methods, e => Assert.Equal(ReceiptOutcome.Returned, e.Outcome));
        var items = na.Trace.Items;
        var countDone = items.FindIndex(i => i.StartsWith($"done:{methods[0].Sequence}@", StringComparison.Ordinal));
        var setEnter = items.FindIndex(i => i.StartsWith($"enter:{methods[1].Sequence}:", StringComparison.Ordinal));
        Assert.True(countDone >= 0 && countDone < setEnter, na.Describe());
        Assert.Equal(4, Instrumented.AssertEveryCallIsReceipted(na, "nested"));
        cases++;

        // ---- (b) an int DATA return ----
        var data = Instrumented.Run("return SapModel.FrameObj.Count();", Build);
        Assert.Equal(7, data.ReturnValue);
        Assert.DoesNotContain(data.Receipts!.ReturnCodes, l => l.Member == "cFrameObj.Count");
        Assert.Equal(0, data.Receipts.Calls.NonZeroStatus);
        Assert.Contains(data.Receipts.Entries, e => e.Site.Member == "cFrameObj.Count" && e.Outcome == ReceiptOutcome.Returned && e.Code is null);
        cases++;

        // ---- (c) changes the fake, then throws; the script catches it ----
        const string boom = """
            try { SapModel.FrameObj.SetSection("BOOM", "C24"); return "no"; }
            catch (Exception e) { return "caught:" + e.Message; }
            """;
        var thrown = Instrumented.Run(boom, Build);
        Instrumented.AssertSameBehaviour(Instrumented.Plain(boom, Build), thrown, "throw");
        Assert.Equal("caught:fake RPC failure", thrown.ReturnValue);
        Assert.Contains("changed-then-throw", string.Join(" ", thrown.Trace.Items), StringComparison.Ordinal);
        var set = Assert.Single(thrown.Receipts!.Entries, e => e.Site.Member == "cFrameObj.SetSection");
        Assert.Equal(ReceiptOutcome.Threw, set.Outcome);
        Assert.Equal("System.Runtime.InteropServices.COMException", set.ExceptionType);
        Assert.Equal(new ComFailureInfo(set.ExceptionType!, unchecked((int)0x80010105), "fake RPC failure"),
            thrown.Receipts.Snapshot().ComFailure);
        Assert.Equal(1, thrown.Receipts.Calls.Threw);
        Assert.False(thrown.Receipts.Trace.Complete);
        cases++;

        // ---- (d) the trace cap ----
        const string five = """
            var f = SapModel.FrameObj;
            int C() { try { return f.Count(); } catch (Exception) { return -1; } }
            return $"{C()} {C()} {C()} {C()}";
            """;
        var capped = Instrumented.Run(five, Build, maxReceipts: 3);
        Assert.Equal("7 7 -1 -1", capped.ReturnValue);
        Assert.Equal(["cSapModel.get_FrameObj", "cFrameObj.Count", "cFrameObj.Count"], capped.Trace.Calls); // calls 4 and 5 never reach the fake
        Assert.True(capped.Receipts!.Trace.Truncated);
        Assert.False(capped.Receipts.Trace.Complete);
        Assert.Equal(3, capped.Receipts.Trace.Receipts);
        Assert.Equal(2, capped.Receipts.Calls.Refused);
        cases++;

        Assert.Equal(5, cases); // base + 4 controls
        Assert.Equal(9, 5 + 4); // 5 base calls + 4 controls = the card's 9 cases
    }

    /// <summary>The 12 call shapes of probe A0 (docs/cm1-a0-probe.md section 6), adapted to the reviewed member policy.</summary>
    public static readonly (string Name, string Code)[] A0Shapes =
    [
        ("0 helpers", "Log.Info(\"hi\"); return SapModel.FrameObj.Count();"),
        ("1 value args + omitted optionals", "return SapModel.PropMaterial.SetMaterial(\"C1\", eMatType.Concrete);"),
        ("2 ref args read back", "int n = 0; string[] a = null; var r = SapModel.FrameObj.GetNameList(ref n, ref a); return $\"{r} {n} {string.Join(\",\", a)}\";"),
        ("3 evaluation order + ref element + named args out of order", """
            string[] nm = { "a", "b" };
            int I() { Log.Info("eval:idx"); return 1; }
            double X(string t, double v) { Log.Info("eval:" + t); return v; }
            string S(string t) { Log.Info("eval:" + t); return t; }
            var fo = SapModel.FrameObj;
            var r = fo.AddByCoord(X("xi", 0), X("yi", 0), 0, X("xj", 1), 0, 0, ref nm[I()], CSys: S("cs"), PropName: S("prop"));
            return r + ":" + nm[1];
            """),
        ("4 nested A(B()) with a chained receiver", "return SapModel.FrameObj.SetSection(\"F\" + SapModel.FrameObj.Count(), \"C24\");"),
        ("5 a throwing call caught by the script", "try { SapModel.FrameObj.SetSection(\"BOOM\", \"X\"); return \"no\"; } catch (Exception e) { return \"caught:\" + e.Message; }"),
        ("6 an int DATA return", "return SapModel.FrameObj.Count();"),
        ("7 inside a LINQ lambda", "var names = new[] { \"F1\", \"F2\" }; return string.Join(\",\", names.Select(n => { string p = \"\", s = \"\"; SapModel.FrameObj.GetSection(n, ref p, ref s); return p; }));"),
        ("8 a ref PARAMETER of a local function", "int Get(ref int k) { string[] a = null; return SapModel.FrameObj.GetNameList(ref k, ref a); } int n = 0; Get(ref n); return n;"),
        ("9 an instance method of a script class", """
            class Q
            {
                private readonly cSapModel m;
                public Q(cSapModel m) { this.m = m; }
                public int N() { int n = 0; string[] a = null; m.FrameObj.GetNameList(ref n, ref a); return n; }
            }
            return new Q(SapModel).N();
            """),
        ("10 ten ref arguments (8 arrays) + a non-zero status", """
            double b = 0; int ns = 0; string[] sn = null; double[] el = null, h = null; bool[] ms = null; string[] sim = null; bool[] sp = null; double[] sph = null; int[] col = null;
            var r2 = SapModel.Story.GetStories_2(ref b, ref ns, ref sn, ref el, ref h, ref ms, ref sim, ref sp, ref sph, ref col);
            int n = 0; string[] s = null;
            var r = SapModel.Story.GetNameList(ref n, ref s);
            return $"{r2} {r} {n} {s[0]}";
            """),
        ("11 short circuit and side effects", """
            bool L(string t) { Log.Info("eval:" + t); return true; }
            var x = L("left") && SapModel.FrameObj.Count() == 7 && L("after");
            var y = L("never-left") == false && SapModel.FrameObj.Count() == 7;
            return x + ":" + y;
            """),
    ];

    /// <summary>
    /// T15 corpus: the 12 A0 shapes run identically with and without instrumentation, and every ETABS call that
    /// reached the fake is receipted (entry right before, completion right after). Shape 3 also proves the
    /// evaluation order: every argument marker is logged BEFORE the AddByCoord entry receipt; shape 11 proves a
    /// short-circuited call never enters. 12 shapes, calls counted.
    /// Mutations it catches: dispatch positionally (AppendWrapper) breaks shape 3; Enter written at the start
    /// of the site (before the arguments) breaks the shape 3 order assertion; property sites skipped breaks the
    /// receipt check.
    /// </summary>
    [Fact]
    public void the_twelve_a0_call_shapes_run_identically_and_every_call_is_receipted()
    {
        var shapes = 0;
        var calls = 0;
        foreach (var (name, code) in A0Shapes)
        {
            var plain = Instrumented.Plain(code, Build);
            var run = Instrumented.Run(code, Build);
            Instrumented.AssertSameBehaviour(plain, run, name);
            calls += Instrumented.AssertEveryCallIsReceipted(run, name);
            shapes++;
        }
        Assert.Equal(12, shapes);
        Assert.Equal(30, calls); // 2+2+2+2+4+2+2+4+2+2+4+2, property reads included

        // shape 3: the arguments (incl. the ref element index) are evaluated before the entry receipt; named args keep their meaning
        var order = Instrumented.Run(A0Shapes[3].Code, Build);
        Assert.Equal("0:F-new:b:prop:cs", order.ReturnValue);
        var entry = order.Trace.Items.Single(i => i.StartsWith("enter:", StringComparison.Ordinal) && order.Receipts!.Entries[int.Parse(i.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture) - 1].Site.Member == "cFrameObj.AddByCoord");
        var logLinesAtEntry = int.Parse(entry[(entry.LastIndexOf("@log", StringComparison.Ordinal) + 4)..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(["eval:xi", "eval:yi", "eval:xj", "eval:idx", "eval:cs", "eval:prop"], order.Log.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(6, logLinesAtEntry);

        // shape 11: the short-circuited call is never entered
        var sc = Instrumented.Run(A0Shapes[11].Code, Build);
        Assert.Equal(1, sc.Receipts!.Entries.Count(e => e.Site.Member == "cFrameObj.Count"));
    }

    /// <summary>
    /// Unsupported shapes are refused BEFORE attach (CM1-A1.2): conditional access on an ETABS receiver (2 forms)
    /// and a property pattern pass the walk but are refused by the instrumenter with SH0101 at the user's line;
    /// nothing runs (no script object). 3 cases.
    /// Mutation it catches: treat a MemberBinding (?.) as a supported site / skip the operation scan (only rewrite
    /// what the syntax rewriter finds) — the pattern read would then run unobserved.
    /// </summary>
    [Fact]
    public void an_unsupported_etabs_call_shape_is_refused_before_attach()
    {
        var shapes = new (string Name, string Code, int Line)[]
        {
            ("?. on the model", "var x = 1;\nvar n = SapModel?.FrameObj.Count();", 2),
            ("?. on a member", "var f = SapModel.FrameObj;\n\nvar n = f?.Count();", 3),
            ("property pattern", "if (SapModel is { FrameObj: var f })\n{\n    Log.Info(\"x\");\n}", 1),
        };
        foreach (var (name, code, line) in shapes)
        {
            var run = Instrumented.Run(code, Build);
            Assert.True(run.Instrumented!.Refused, $"{name}: {run.Describe()}");
            Assert.Null(run.Instrumented.Script);
            Assert.Contains(run.Instrumented.Refusals, r => r.Id == CallRewriter.UnsupportedShapeId && r.Line == line);
            Assert.Empty(run.Trace.Calls);
        }
        Assert.Equal(3, shapes.Length);
    }

    /// <summary>
    /// Ruling 6 (Sol r1 on #49): a call on a NULL ETABS receiver is entered (the entry receipt comes before the
    /// dispatch), then gets a Threw receipt, and the ORIGINAL NullReferenceException is rethrown unchanged:
    /// (1) caught by the script: same log as the uninstrumented run, nothing reaches the fake, 1 entry with outcome
    /// Threw and type System.NullReferenceException, trace incomplete; (2) uncaught: the run's exception is exactly
    /// a NullReferenceException (not wrapped), with the same message as the uninstrumented run. 2 cases.
    /// Mutations it catches: test the receiver for null in the wrapper before the entry receipt (no entry, so the
    /// incomplete call is invisible); wrap the exception instead of <c>throw;</c>.
    /// </summary>
    [Fact]
    public void a_null_receiver_is_entered_then_threw_and_the_original_exception_is_rethrown()
    {
        const string caught = """
            cFrameObj f = null;
            try { f.Count(); Log.Info("no"); } catch (Exception e) { Log.Info("caught:" + e.Message); }
            return 1;
            """;
        const string uncaught = """
            cFrameObj g = null;
            return g.Count();
            """;
        var plain = Instrumented.Plain(caught, Build);
        var run = Instrumented.Run(caught, Build);
        Instrumented.AssertSameBehaviour(plain, run, "caught");
        Assert.StartsWith("caught:", run.Log.Text, StringComparison.Ordinal);
        Assert.Empty(run.Trace.Calls);
        var entry = Assert.Single(run.Receipts!.Entries);
        Assert.Equal("cFrameObj.Count", entry.Site.Member);
        Assert.Equal(ReceiptOutcome.Threw, entry.Outcome);
        Assert.Equal("System.NullReferenceException", entry.ExceptionType);
        Assert.False(run.Receipts.Trace.Complete);

        var plainU = Instrumented.Plain(uncaught, Build);
        var runU = Instrumented.Run(uncaught, Build);
        Assert.IsType<NullReferenceException>(plainU.Thrown);
        Assert.IsType<NullReferenceException>(runU.Thrown);
        Assert.Equal(plainU.Thrown!.Message, runU.Thrown!.Message);
        Assert.Equal(ReceiptOutcome.Threw, Assert.Single(runU.Receipts!.Entries).Outcome);
    }

    /// <summary>
    /// Generated names resist user names and bind to the intended hooks (CM1-A1.2): (1) a user class named
    /// <c>__Observe</c> does not capture the receipts (the wrappers name the hook global::-qualified); (2) a user
    /// class that takes the wrapper class name (nonce forced by the test) is refused (SH0102), never run.
    /// 2 cases. Mutation it catches: emit an unqualified hook name (<c>__Observe.Enter</c>); drop the binding check.
    /// </summary>
    [Fact]
    public void generated_names_resist_user_names_and_bind_to_the_host_hooks()
    {
        const string shadow = """
            static class __Observe { public static int Enter(int s) => 0; public static void Done(int t) { } public static void Status(int t, int c) { } public static void Threw(int t, Exception e) { } }
            return SapModel.FrameObj.Count();
            """;
        var run = Instrumented.Run(shadow, Build);
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Equal(2, Instrumented.AssertEveryCallIsReceipted(run, "shadow"));

        const string squat = """
            static class __ShW_feedfacefeedface { public static cFrameObj p1(cSapModel r) => null; public static int c2(cFrameObj r) => 0; }
            return SapModel.FrameObj.Count();
            """;
        var taken = Instrumented.Run(squat, Build, nonce: "feedfacefeedface");
        Assert.True(taken.Instrumented!.Refused, taken.Describe());
        Assert.Contains(taken.Instrumented.Refusals, r => r.Id == CallRewriter.InstrumentationFailedId);
        Assert.Empty(taken.Trace.Calls);
    }
}
