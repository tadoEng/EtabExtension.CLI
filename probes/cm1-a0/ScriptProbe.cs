// CM-1 probe A0, part 2: closed compile, run-time assembly identity, helpers, call-shape instrumentation.
// Every script is compiled against the REAL ETABSv1 DLL; the "model" is a managed DispatchProxy that
// implements the real ETABSv1 interfaces, so no ETABS process is started or attached.
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;

public sealed class HostGlobals
{
    public object __sap = null!;
    public ScriptLog Log = new();
}

public sealed class ScriptLog
{
    public void Info(string s) => ProbeTrace.Add("log:" + s);
}

/// Host-owned receipts (probe version of the hook the CM-1b rewriter emits calls to).
public static class __Observe
{
    static int seq;
    public static List<string> Receipts { get; } = new();
    public static int Enter(int id, int line) { var s = ++seq; Receipts.Add($"enter#{s} id{id} L{line}"); ProbeTrace.Add($"enter:{id}"); return s; }
    public static void Status(int s, int code) { Receipts.Add($"done#{s} status={code}"); ProbeTrace.Add($"done:{s}"); }
    public static void Data(int s) { Receipts.Add($"done#{s} data"); ProbeTrace.Add($"done:{s}"); }
    public static void Threw(int s, Exception e) { Receipts.Add($"threw#{s} {e.GetType().Name}"); ProbeTrace.Add($"threw:{s}"); }
    public static void Reset() { seq = 0; Receipts.Clear(); }
}

public static class ProbeTrace
{
    public static List<string> Items { get; } = new();
    public static void Add(string s) => Items.Add(s);
    public static string Tag(string tag) { Items.Add("eval:" + tag); return tag; }
    public static int Int(string tag, int v) { Items.Add("eval:" + tag); return v; }
    public static double Dbl(string tag, double v) { Items.Add("eval:" + tag); return v; }
}

/// A managed stand-in for the COM object: implements any REAL ETABSv1 interface, logs each call,
/// fills some ref arguments, and throws on request.
public class FakeModel : DispatchProxy
{
    public static Assembly Etabs = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        var name = m!.DeclaringType!.Name + "." + m.Name;
        ProbeTrace.Add("call:" + name);
        if (m.Name.StartsWith("get_", StringComparison.Ordinal))
            return Create(m.ReturnType);
        switch (name)
        {
            case "cFrameObj.GetNameList": a![0] = 2; a[1] = new[] { "F1", "F2" }; return 0;
            case "cFrameObj.AddByCoord": a![6] = "F-new:" + a[6]; return 0;
            case "cFrameObj.GetSection": a![1] = "SEC-" + a[0]; a[2] = ""; return 0;
            case "cFrameObj.Count": return 7;
            case "cFrameObj.SetSection" when (string?)a![0] == "BOOM":
                ProbeTrace.Add("changed-then-throw");
                throw new COMException("fake RPC failure", unchecked((int)0x80010105));
            case "cSapModel.GetModelFilename": return @"C:\scratch\m.edb";
            case "cStory.GetStories": a![0] = 1; a[1] = new[] { "L1" }; return 3; // a non-zero status
        }
        return m.ReturnType == typeof(void) ? null : m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null;
    }

    public static object Create(Type iface) => DispatchProxy.Create(iface, typeof(FakeModel));
}

sealed class RefuseMetadata : MetadataReferenceResolver
{
    public override bool Equals(object? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => 1;
    public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties) => ImmutableArray<PortableExecutableReference>.Empty;
}

sealed class RefuseSource : SourceReferenceResolver
{
    public override bool Equals(object? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => 2;
    public override string? NormalizePath(string path, string? baseFilePath) => null;
    public override string? ResolveReference(string path, string? baseFilePath) => null;
    public override Stream OpenRead(string resolvedPath) => throw new FileNotFoundException();
}

static class ScriptProbe
{
    const string Prelude = "ETABSv1.cSapModel SapModel = (ETABSv1.cSapModel)__sap;\n#line 1\n";
    static Assembly etabs = null!;
    static int shapesTried, shapesOk, shapesFailed;

    static ScriptOptions Options(string dll) => ScriptOptions.Default
        .WithReferences(Closed.References(dll, typeof(HostGlobals).Assembly.Location))
        .WithImports("System", "System.Collections.Generic", "System.Linq", "ETABSv1")
        .WithMetadataResolver(new RefuseMetadata())
        .WithSourceResolver(new RefuseSource())
        .WithAllowUnsafe(false)
        .WithLanguageVersion(LanguageVersion.CSharp14)
        .WithEmitDebugInformation(false);

    public static async Task Run(string dll)
    {
        // ---- run-time identity (STOP 3) ----
        etabs = Assembly.LoadFrom(dll);
        FakeModel.Etabs = etabs;
        Console.WriteLine($"\n## identity\nhost loaded: {etabs.FullName} ctx={System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(etabs)?.Name}");
        foreach (var register in new[] { true, false })
        {
            using var loader = new InteractiveAssemblyLoader();
            if (register) loader.RegisterDependency(etabs);
            var s = CSharpScript.Create<object>(Prelude + "return typeof(ETABSv1.cSapModel).Assembly;", Options(dll), typeof(HostGlobals), loader);
            var diags = s.Compile();
            var sap = FakeModel.Create(etabs.GetType("ETABSv1.cSapModel")!);
            var got = (Assembly)(await s.RunAsync(new HostGlobals { __sap = sap })).ReturnValue;
            Console.WriteLine($"RegisterDependency={register}: diagnostics {diags.Length}; script's ETABSv1 same object as host's: {ReferenceEquals(got, etabs)}; ctx={System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(got)?.Name}; location {got.Location}");
        }

        // ---- the prelude and a user `using` directive ----
        Console.WriteLine("\n## prelude placement");
        {
            const string user = "using System.Text;\nvar sb = new StringBuilder(); sb.Append(SapModel.GetModelFilename(true)); return sb.ToString();";
            var same = CSharpScript.Create<object>(Prelude + user, Options(dll), typeof(HostGlobals)).Compile().Where(x => x.Severity == DiagnosticSeverity.Error).ToList();
            Console.WriteLine($"  prelude + #line 1 + user text in ONE submission, user code starts with a using: {(same.Count == 0 ? "compiles" : string.Join(" | ", same.Select(e => $"{e.Id} mapped L{e.Location.GetMappedLineSpan().StartLinePosition.Line + 1}: {e.GetMessage()}")))}");
            var chained = CSharpScript.Create("ETABSv1.cSapModel SapModel = (ETABSv1.cSapModel)__sap;", Options(dll), typeof(HostGlobals)).ContinueWith<object>(user, Options(dll));
            var cd = chained.Compile().Where(x => x.Severity == DiagnosticSeverity.Error).ToList();
            var ret = cd.Count == 0 ? (await chained.RunAsync(new HostGlobals { __sap = FakeModel.Create(etabs.GetType("ETABSv1.cSapModel")!) })).ReturnValue : null;
            Console.WriteLine($"  prelude as its own submission, user code as the next submission (ContinueWith): {(cd.Count == 0 ? "compiles; returns " + ret : string.Join(" | ", cd.Select(e => e.Id + ": " + e.GetMessage())))}");
            var errAt3 = CSharpScript.Create("ETABSv1.cSapModel SapModel = (ETABSv1.cSapModel)__sap;", Options(dll), typeof(HostGlobals)).ContinueWith<object>("using System;\nint a = 1;\nint c = undefinedName;", Options(dll)).Compile();
            foreach (var e in errAt3) Console.WriteLine($"  chained: {e.Id} at line {e.Location.GetLineSpan().StartLinePosition.Line + 1} of the user's text (3 expected)");
        }

        // ---- closed references ----
        Console.WriteLine("\n## closed reference set");
        var closed = CSharpScript.Create<object>(Prelude + "return 1;", Options(dll), typeof(HostGlobals)).GetCompilation();
        foreach (var r in closed.References) Console.WriteLine($"  ref {Path.GetFileName(r.Display)}");
        foreach (var (label, code) in new[]
        {
            ("System.IO.File (in CoreLib: resolves; the WALK must deny it)", "System.IO.File.Exists(\"x\");"),
            ("System.Net.Http.HttpClient (not referenced)", "var h = new System.Net.Http.HttpClient();"),
            ("System.Diagnostics.Process (not referenced)", "System.Diagnostics.Process.Start(\"x\");"),
            ("System.Reflection.Emit.AssemblyBuilder", "System.Reflection.Emit.AssemblyBuilder b = null;"),
            ("System.Console (not referenced)", "System.Console.WriteLine(1);"),
            ("Microsoft.Win32.Registry (ETABSv1's own reference, left out)", "Microsoft.Win32.Registry.GetValue(\"a\",\"b\",null);"),
            ("#r directive", "#r \"System.Net.Http\"\nreturn 1;"),
            ("#load directive", "#load \"x.csx\"\nreturn 1;"),
            ("unsafe block", "unsafe { int* p = null; }"),
            ("ETABSv1 use with the closed set (no CS0012)", "int n = 0; string[] a = null; SapModel.FrameObj.GetNameList(ref n, ref a); return SapModel.GetModelFilename(true);"),
            ("Helper class (uses Microsoft.Win32.Registry internally)", "ETABSv1.cHelper h = new ETABSv1.Helper(); return h;"),
        })
        {
            var d = CSharpScript.Create<object>(Prelude + code, Options(dll), typeof(HostGlobals)).Compile();
            var errs = d.Where(x => x.Severity == DiagnosticSeverity.Error).ToList();
            Console.WriteLine($"  {label}: {(errs.Count == 0 ? "compiles" : string.Join(" | ", errs.Select(e => $"{e.Id} L{e.Location.GetLineSpan().StartLinePosition.Line + 1}: {e.GetMessage()}")))}");
        }

        // ---- line mapping (#line 1 after the prelude) ----
        Console.WriteLine("\n## line mapping");
        var lm = CSharpScript.Create<object>(Prelude + "int a = 1;\nint b = 2;\nint c = undefinedName;\n", Options(dll), typeof(HostGlobals)).Compile();
        foreach (var e in lm) Console.WriteLine($"  {e.Id} mapped line {e.Location.GetMappedLineSpan().StartLinePosition.Line + 1} (user line 3 expected)");

        // ---- helpers ----
        Console.WriteLine("\n## helpers");
        await Shape("helpers: Log via globals, SapModel via prelude cast of an object global",
            "Log.Info(\"hi\"); return SapModel.GetModelFilename(true);",
            "Log.Info(\"hi\"); return __W.c1(SapModel, true);",
            "public static string c1(ETABSv1.cSapModel r, bool a0) { var t = __Observe.Enter(1, 1); try { var v = r.GetModelFilename(a0); __Observe.Data(t); return v; } catch (System.Exception e) { __Observe.Threw(t, e); throw; } }", dll);

        // ---- call shapes ----
        Console.WriteLine("\n## call shapes (original vs wrapper-instrumented; trace without receipts must be equal)");
        const string W = "public static int {0}({1}) {{ var t = __Observe.Enter({2}, {3}); try {{ var v = {4}; __Observe.Status(t, v); return v; }} catch (System.Exception e) {{ __Observe.Threw(t, e); throw; }} }}";
        static string Wi(string name, string pars, int id, int line, string call) => string.Format(W, name, pars, id, line, call);
        static string Wg(string name, string type, string recv, string member, int id, int line) =>
            $"public static {type} {name}({recv} r) {{ var t = __Observe.Enter({id}, {line}); try {{ var v = r.{member}; __Observe.Data(t); return v; }} catch (System.Exception e) {{ __Observe.Threw(t, e); throw; }} }}";

        await Shape("1 value args + optional args omitted (cPropMaterial.SetMaterial)",
            "return SapModel.PropMaterial.SetMaterial(\"C4000\", eMatType.Concrete);",
            "return __W.c2(__W.g1(SapModel), \"C4000\", eMatType.Concrete);",
            Wg("g1", "ETABSv1.cPropMaterial", "ETABSv1.cSapModel", "PropMaterial", 1, 1) + Wi("c2", "ETABSv1.cPropMaterial r, string a0, ETABSv1.eMatType a1", 2, 1, "r.SetMaterial(a0, a1)"), dll);

        await Shape("2 ref args (cFrameObj.GetNameList) + values read back",
            "int n = 0; string[] a = null; int r = SapModel.FrameObj.GetNameList(ref n, ref a); return $\"{r} {n} {string.Join(\",\", a)}\";",
            "int n = 0; string[] a = null; int r = __W.c2(__W.g1(SapModel), ref n, ref a); return $\"{r} {n} {string.Join(\",\", a)}\";",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, ref int a0, ref string[] a1", 2, 1, "r.GetNameList(ref a0, ref a1)"), dll);

        await Shape("3 evaluation order: value args with side effects + ref to an array element with a side-effecting index + named optional args",
            "var fo = SapModel.FrameObj; string[] nm = { \"a\", \"b\" }; int r = fo.AddByCoord(ProbeTrace.Dbl(\"xi\",0), ProbeTrace.Dbl(\"yi\",0), 0, ProbeTrace.Dbl(\"xj\",1), 0, 0, ref nm[ProbeTrace.Int(\"idx\",1)], CSys: ProbeTrace.Tag(\"cs\"), PropName: ProbeTrace.Tag(\"prop\")); return nm[1];",
            "var fo = __W.g1(SapModel); string[] nm = { \"a\", \"b\" }; int r = __W.c2(fo, ProbeTrace.Dbl(\"xi\",0), ProbeTrace.Dbl(\"yi\",0), 0, ProbeTrace.Dbl(\"xj\",1), 0, 0, ref nm[ProbeTrace.Int(\"idx\",1)], ProbeTrace.Tag(\"cs\"), ProbeTrace.Tag(\"prop\")); return nm[1];",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, double a0, double a1, double a2, double a3, double a4, double a5, ref string a6, string a7, string a8", 2, 1, "r.AddByCoord(a0, a1, a2, a3, a4, a5, ref a6, CSys: a7, PropName: a8)"), dll);

        await Shape("4 nested A(B()) with a chained receiver",
            "return SapModel.FrameObj.SetSection(SapModel.GetModelFilename(false), ProbeTrace.Tag(\"p\"));",
            "return __W.c3(__W.g1(SapModel), __W.c2(SapModel, false), ProbeTrace.Tag(\"p\"));",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1)
            + "public static string c2(ETABSv1.cSapModel r, bool a0) { var t = __Observe.Enter(2, 1); try { var v = r.GetModelFilename(a0); __Observe.Data(t); return v; } catch (System.Exception e) { __Observe.Threw(t, e); throw; } }"
            + Wi("c3", "ETABSv1.cFrameObj r, string a0, string a1", 3, 1, "r.SetSection(a0, a1)"), dll);

        await Shape("5 a throwing call (changes the fake, then throws a COMException) caught by the script's catch (Exception)",
            "string caught = \"none\"; try { SapModel.FrameObj.SetSection(\"BOOM\", \"S\"); } catch (Exception e) { caught = e.GetType().Name + \":\" + e.Message; } return caught;",
            "string caught = \"none\"; try { __W.c2(__W.g1(SapModel), \"BOOM\", \"S\"); } catch (Exception e) { caught = e.GetType().Name + \":\" + e.Message; } return caught;",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, string a0, string a1", 2, 1, "r.SetSection(a0, a1)"), dll);

        await Shape("6 an int DATA return (cFrameObj.Count) recorded as data, not as a status",
            "return SapModel.FrameObj.Count();",
            "return __W.c2(__W.g1(SapModel));",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1)
            + "public static int c2(ETABSv1.cFrameObj r) { var t = __Observe.Enter(2, 1); try { var v = r.Count(); __Observe.Data(t); return v; } catch (System.Exception e) { __Observe.Threw(t, e); throw; } }", dll);

        await Shape("7 inside a LINQ lambda, ref args to locals declared in the lambda",
            "var names = new[] { \"F1\", \"F2\" }; var fo = SapModel.FrameObj; return string.Join(\",\", names.Select(x => { string p = \"\", s = \"\"; fo.GetSection(x, ref p, ref s); return p; }));",
            "var names = new[] { \"F1\", \"F2\" }; var fo = __W.g1(SapModel); return string.Join(\",\", names.Select(x => { string p = \"\", s = \"\"; __W.c2(fo, x, ref p, ref s); return p; }));",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, string a0, ref string a1, ref string a2", 2, 1, "r.GetSection(a0, ref a1, ref a2)"), dll);

        await Shape("8 a ref PARAMETER of a script local function forwarded to an ETABS ref parameter",
            "var fo = SapModel.FrameObj; int Get(ref int k) { string[] a = null; return fo.GetNameList(ref k, ref a); } int n = 0; Get(ref n); return n;",
            "var fo = __W.g1(SapModel); int Get(ref int k) { string[] a = null; return __W.c2(fo, ref k, ref a); } int n = 0; Get(ref n); return n;",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, ref int a0, ref string[] a1", 2, 1, "r.GetNameList(ref a0, ref a1)"), dll);

        await Shape("9 a call inside an instance method of a class declared in the script (D-CM1-6)",
            "class B { readonly ETABSv1.cFrameObj f; public B(ETABSv1.cFrameObj f) { this.f = f; } public int N() { int n = 0; string[] a = null; f.GetNameList(ref n, ref a); return n; } } return new B(SapModel.FrameObj).N();",
            "class B { readonly ETABSv1.cFrameObj f; public B(ETABSv1.cFrameObj f) { this.f = f; } public int N() { int n = 0; string[] a = null; __W.c2(f, ref n, ref a); return n; } } return new B(__W.g1(SapModel)).N();",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1) + Wi("c2", "ETABSv1.cFrameObj r, ref int a0, ref string[] a1", 2, 1, "r.GetNameList(ref a0, ref a1)"), dll);

        await Shape("10 eight ref arrays + a NON-ZERO status (cStory.GetStories)",
            "int n = 0; string[] s = null, sim = null; double[] e = null, h = null, sh = null; bool[] m = null, sp = null; int r = SapModel.Story.GetStories(ref n, ref s, ref e, ref h, ref m, ref sim, ref sp, ref sh); return $\"{r} {n} {s[0]}\";",
            "int n = 0; string[] s = null, sim = null; double[] e = null, h = null, sh = null; bool[] m = null, sp = null; int r = __W.c2(__W.g1(SapModel), ref n, ref s, ref e, ref h, ref m, ref sim, ref sp, ref sh); return $\"{r} {n} {s[0]}\";",
            Wg("g1", "ETABSv1.cStory", "ETABSv1.cSapModel", "Story", 1, 1) + Wi("c2", "ETABSv1.cStory r, ref int a0, ref string[] a1, ref double[] a2, ref double[] a3, ref bool[] a4, ref string[] a5, ref bool[] a6, ref double[] a7", 2, 1, "r.GetStories(ref a0, ref a1, ref a2, ref a3, ref a4, ref a5, ref a6, ref a7)"), dll);

        await Shape("11 short-circuit and side effects around the call (left operand, &&, string concat)",
            "bool go = ProbeTrace.Int(\"left\", 1) > 0; var s = ProbeTrace.Tag(\"before\") + (go && SapModel.FrameObj.Count() > 0) + ProbeTrace.Tag(\"after\"); bool no = false && SapModel.FrameObj.Count() > 0; return s + no;",
            "bool go = ProbeTrace.Int(\"left\", 1) > 0; var s = ProbeTrace.Tag(\"before\") + (go && __W.c2(__W.g1(SapModel)) > 0) + ProbeTrace.Tag(\"after\"); bool no = false && __W.c2(__W.g1(SapModel)) > 0; return s + no;",
            Wg("g1", "ETABSv1.cFrameObj", "ETABSv1.cSapModel", "FrameObj", 1, 1)
            + "public static int c2(ETABSv1.cFrameObj r) { var t = __Observe.Enter(2, 1); try { var v = r.Count(); __Observe.Data(t); return v; } catch (System.Exception e) { __Observe.Threw(t, e); throw; } }", dll);

        // ---- the r1 candidate shape (thunk lambda) on the shapes where it cannot work ----
        Console.WriteLine("\n## the card's candidate thunk shape `__Observe.Invoke(id, line, () => call)` (compile only)");
        const string Thunk = "public static class __T { public static TR Invoke<TR>(int id, int line, System.Func<TR> f) { var t = __Observe.Enter(id, line); try { var v = f(); __Observe.Data(t); return v; } catch (System.Exception e) { __Observe.Threw(t, e); throw; } } }\n";
        foreach (var (label, code) in new[]
        {
            ("thunk: ref local captured in the lambda", "var fo = SapModel.FrameObj; int n = 0; string[] a = null; __T.Invoke(2, 1, () => fo.GetNameList(ref n, ref a)); return n;"),
            ("thunk: a ref PARAMETER forwarded (shape 8)", "var fo = SapModel.FrameObj; int Get(ref int k) { string[] a = null; return __T.Invoke(2, 1, () => fo.GetNameList(ref k, ref a)); } int n = 0; Get(ref n); return n;"),
            ("thunk: evaluation order of shape 3 (index evaluated INSIDE the thunk, after the entry receipt)", "var fo = SapModel.FrameObj; string[] nm = { \"a\", \"b\" }; return __T.Invoke(2, 1, () => fo.AddByCoord(0,0,0,1,0,0, ref nm[ProbeTrace.Int(\"idx\",1)]));"),
        })
        {
            var d = CSharpScript.Create<object>(Prelude + code + "\n" + Thunk, Options(dll), typeof(HostGlobals)).Compile().Where(x => x.Severity == DiagnosticSeverity.Error).ToList();
            Console.WriteLine($"  {label}: {(d.Count == 0 ? "compiles" : string.Join(" | ", d.Select(e => $"{e.Id}: {e.GetMessage()}")))}");
        }

        Console.WriteLine($"\n## shapes: tried {shapesTried}, equal and fully receipted {shapesOk}, failed {shapesFailed}");
    }

    static async Task<(string? ret, List<string> trace, Exception? ex, int errors)> RunOne(string code, string dll)
    {
        ProbeTrace.Items.Clear(); __Observe.Reset();
        using var loader = new InteractiveAssemblyLoader();
        loader.RegisterDependency(etabs);
        var s = CSharpScript.Create<object>(Prelude + code, Options(dll), typeof(HostGlobals), loader);
        var diags = s.Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (diags.Count > 0)
        {
            foreach (var d in diags) Console.WriteLine($"    compile error {d.Id}: {d.GetMessage()}");
            return (null, new(), null, diags.Count);
        }
        try
        {
            var st = await s.RunAsync(new HostGlobals { __sap = FakeModel.Create(etabs.GetType("ETABSv1.cSapModel")!) });
            return (st.ReturnValue?.ToString(), new(ProbeTrace.Items), null, 0);
        }
        catch (Exception e) { return (null, new(ProbeTrace.Items), e, 0); }
    }

    static async Task Shape(string label, string original, string instrumented, string wrappers, string dll)
    {
        shapesTried++;
        var a = await RunOne(original, dll);
        var b = await RunOne(instrumented + "\npublic static class __W {\n" + wrappers + "\n}\n", dll);
        var receipts = new List<string>(__Observe.Receipts);
        var bNoReceipts = b.trace.Where(t => !t.StartsWith("enter:", StringComparison.Ordinal) && !t.StartsWith("done:", StringComparison.Ordinal) && !t.StartsWith("threw:", StringComparison.Ordinal)).ToList();
        bool sameTrace = a.trace.SequenceEqual(bNoReceipts);
        int calls = b.trace.Count(t => t.StartsWith("call:", StringComparison.Ordinal));
        int enters = receipts.Count(r => r.StartsWith("enter", StringComparison.Ordinal));
        int completions = receipts.Count - enters;
        // every call must be immediately preceded by its entry receipt
        bool enterBeforeEachCall = true;
        for (int i = 0; i < b.trace.Count; i++)
            if (b.trace[i].StartsWith("call:", StringComparison.Ordinal) && (i == 0 || !b.trace[i - 1].StartsWith("enter:", StringComparison.Ordinal))) enterBeforeEachCall = false;
        bool ok = a.errors == 0 && b.errors == 0 && a.ret == b.ret && sameTrace && calls == enters && enters == completions && enterBeforeEachCall
                  && (a.ex?.GetType() == b.ex?.GetType());
        if (ok) shapesOk++; else shapesFailed++;
        Console.WriteLine($"- {label}\n    {(ok ? "OK" : "FAILED")}: return '{a.ret}' vs '{b.ret}'; trace equal {sameTrace}; ETABS calls {calls}, entries {enters}, completions {completions}; entry right before each call {enterBeforeEachCall}");
        Console.WriteLine($"    trace: {string.Join(" ", b.trace)}");
        Console.WriteLine($"    receipts: {string.Join("; ", receipts)}");
    }
}
