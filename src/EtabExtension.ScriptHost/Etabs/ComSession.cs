// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Etabs;

/// <summary>The 9 reviewed host COM members (§6 "Host COM surface", counted; CM1-L8).</summary>
public enum HostComMember
{
    /// <summary><c>Helper..ctor</c>.</summary>
    HelperCtor,

    /// <summary><c>cHelper.GetObjectProcess(typeName, pid)</c>: attach to ONE pid (I-2; never GetObject / CreateObject).</summary>
    GetObjectProcess,

    /// <summary><c>cOAPI.SapModel</c>.</summary>
    SapModel,

    /// <summary><c>cSapModel.GetModelFilename</c>.</summary>
    GetModelFilename,

    /// <summary><c>cSapModel.GetPresentUnits_2</c>.</summary>
    GetPresentUnits,

    /// <summary><c>cSapModel.SetPresentUnits_2</c>.</summary>
    SetPresentUnits,

    /// <summary><c>cSapModel.GetModelIsLocked</c>.</summary>
    GetModelIsLocked,

    /// <summary><c>cSapModel.DatabaseTables</c>.</summary>
    DatabaseTables,

    /// <summary><c>cDatabaseTables.CancelTableEditing</c>: own the run's staging session.</summary>
    CancelTableEditing,
}

/// <summary>How a host COM member is reached.</summary>
public enum HostComKind
{
    Constructor,
    Method,
    PropertyGet,
}

/// <summary>One row of the dispatch table: the ETABSv1 type and member it names.</summary>
public sealed record HostComEntry(string Type, string Member, HostComKind Kind)
{
    public string Qualified => Kind == HostComKind.Constructor ? Type + "..ctor" : Type + "." + Member;
}

/// <summary>A host COM dispatch outside the 9-member table (T22).</summary>
public sealed class HostComRefusedException : Exception
{
    public HostComRefusedException()
    {
    }

    public HostComRefusedException(string message)
        : base(message)
    {
    }

    public HostComRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A reviewed host COM dispatch failed inside ETABS (or its interop): the ONLY origin of <c>comFailure</c>
/// (Sol r1 P2-5 on #50). The original exception is <see cref="Exception.InnerException"/>, unchanged.
/// </summary>
public sealed class HostComDispatchException : Exception
{
    public HostComDispatchException()
    {
    }

    public HostComDispatchException(string message)
        : base(message)
    {
    }

    public HostComDispatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The ONLY file of the host that touches COM (§4, CM1-L8). Lifecycle dispatch goes through
/// <see cref="Dispatch"/> and the ONE <see cref="Table"/> of 9 reviewed entries; a name outside the table is
/// refused (<see cref="DispatchByName"/>). Edit validation uses the separate read-only GuardRead list.
/// The API DLL is loaded at run time from the request's path into the
/// default load context, so the script's <c>ETABSv1</c> reference and the host's are ONE assembly (STOP 3).
/// </summary>
public sealed class ComSession : IEtabsSession
{
    /// <summary>The count T1 pins: <see cref="Compile.SymbolPolicy.HostComMembers"/> is the same list (T22).</summary>
    public const int MembersCount = Compile.SymbolPolicy.HostComMembersCount;

    /// <summary>The ProgID <c>GetObjectProcess</c> is asked for.</summary>
    public const string EtabsProgId = "CSI.ETABS.API.ETABSObject";

    public static readonly IReadOnlyDictionary<HostComMember, HostComEntry> Table = new Dictionary<HostComMember, HostComEntry>
    {
        [HostComMember.HelperCtor] = new("Helper", ".ctor", HostComKind.Constructor),
        [HostComMember.GetObjectProcess] = new("cHelper", "GetObjectProcess", HostComKind.Method),
        [HostComMember.SapModel] = new("cOAPI", "SapModel", HostComKind.PropertyGet),
        [HostComMember.GetModelFilename] = new("cSapModel", "GetModelFilename", HostComKind.Method),
        [HostComMember.GetPresentUnits] = new("cSapModel", "GetPresentUnits_2", HostComKind.Method),
        [HostComMember.SetPresentUnits] = new("cSapModel", "SetPresentUnits_2", HostComKind.Method),
        [HostComMember.GetModelIsLocked] = new("cSapModel", "GetModelIsLocked", HostComKind.Method),
        [HostComMember.DatabaseTables] = new("cSapModel", "DatabaseTables", HostComKind.PropertyGet),
        [HostComMember.CancelTableEditing] = new("cDatabaseTables", "CancelTableEditing", HostComKind.Method),
    };

    private readonly Assembly etabs;
    private readonly RunGate? run;

    private ComSession(Assembly etabs, object sapModel, RunGate? run)
    {
        this.etabs = etabs;
        this.run = run;
        SapModel = sapModel;
    }

    public object SapModel { get; }

    /// <summary>Clear all stored edit tables; the caller must check the CSI status before running a script.</summary>
    public int CancelTableEditing()
    {
        var database = NotNull(HostComMember.DatabaseTables, Dispatch(etabs, HostComMember.DatabaseTables, SapModel, [], run));
        return (int)NotNull(HostComMember.CancelTableEditing, Dispatch(etabs, HostComMember.CancelTableEditing, database, [], run));
    }

    /// <summary>The table entry a qualified name (<c>cSapModel.GetModelFilename</c>, <c>Helper..ctor</c>) resolves to.</summary>
    public static bool TryResolve(string qualified, out HostComMember member)
    {
        foreach (var (m, e) in Table)
        {
            if (string.Equals(e.Qualified, qualified, StringComparison.Ordinal))
            {
                member = m;
                return true;
            }
        }
        member = default;
        return false;
    }

    /// <summary>Loads the API DLL named by the request into the default load context (once) and returns it.</summary>
    public static Assembly LoadApi(string etabsApiDll)
    {
        var full = Path.GetFullPath(etabsApiDll);
        var loaded = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == "ETABSv1");
        if (loaded is not null)
        {
            return string.Equals(Path.GetFullPath(loaded.Location), full, StringComparison.OrdinalIgnoreCase)
                ? loaded
                : throw new InvalidOperationException($"another ETABSv1 is already loaded ({loaded.Location}); the script and the host would not share one assembly");
        }
        return AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
    }

    /// <summary>
    /// Step 8: <c>new Helper()</c> → <c>GetObjectProcess(ProgID, pid)</c> → <c>SapModel</c>. Nothing else. Each
    /// dispatch is admitted by <paramref name="run"/> (none once the run is closed, CM1-C1 ruling 2).
    /// </summary>
    public static ComSession Attach(string etabsApiDll, int pid, RunGate? run = null)
    {
        var etabs = LoadApi(etabsApiDll);
        var helper = NotNull(HostComMember.HelperCtor, Dispatch(etabs, HostComMember.HelperCtor, null, [], run));
        var app = NotNull(HostComMember.GetObjectProcess, Dispatch(etabs, HostComMember.GetObjectProcess, helper, [EtabsProgId, pid], run));
        var model = NotNull(HostComMember.SapModel, Dispatch(etabs, HostComMember.SapModel, app, [], run));
        return new ComSession(etabs, model, run);
    }

    public string GetModelFilename() =>
        Dispatch(etabs, HostComMember.GetModelFilename, SapModel, [true], run) as string ?? string.Empty;

    public (int Status, UnitsEcho Units) GetPresentUnits()
    {
        var args = new object?[] { Enum(etabs, "eForce", 0), Enum(etabs, "eLength", 0), Enum(etabs, "eTemperature", 0) };
        var status = (int)NotNull(HostComMember.GetPresentUnits, Dispatch(etabs, HostComMember.GetPresentUnits, SapModel, args, run));
        return (status, new UnitsEcho(args[0]!.ToString()!, args[1]!.ToString()!, args[2]!.ToString()!));
    }

    public int SetPresentUnits(UnitsEcho units)
    {
        ArgumentNullException.ThrowIfNull(units);
        object?[] args = [Enum(etabs, "eForce", units.Force), Enum(etabs, "eLength", units.Length), Enum(etabs, "eTemperature", units.Temperature)];
        return (int)NotNull(HostComMember.SetPresentUnits, Dispatch(etabs, HostComMember.SetPresentUnits, SapModel, args, run));
    }

    public bool GetModelIsLocked() => (bool)NotNull(HostComMember.GetModelIsLocked, Dispatch(etabs, HostComMember.GetModelIsLocked, SapModel, [], run));

    /// <summary>A dispatch requested by NAME: resolved through the table, refused outside it.</summary>
    public static object? DispatchByName(Assembly etabs, string qualified, object? target, object?[] args) =>
        TryResolve(qualified, out var member)
            ? Dispatch(etabs, member, target, args, run: null)
            : throw new HostComRefusedException($"{qualified} is not one of the {MembersCount} reviewed host COM members");

    /// <summary>
    /// The lifecycle COM dispatch site. The run admits the dispatch first (a closed run throws
    /// <see cref="RunClosedException"/>, and nothing is dispatched). A failure of the invoked member itself is a
    /// <see cref="HostComDispatchException"/> carrying the original exception; a failure to resolve the member is
    /// not a COM dispatch and surfaces as it is (<c>hostFailure</c>).
    /// </summary>
    private static object? Dispatch(Assembly etabs, HostComMember member, object? target, object?[] args, RunGate? run)
    {
        var e = Table[member];
        var type = etabs.GetType("ETABSv1." + e.Type, throwOnError: true)!;
        MethodBase? invoked = e.Kind switch
        {
            HostComKind.Constructor => null,
            HostComKind.PropertyGet => (type.GetProperty(e.Member) ?? throw Missing(e)).GetMethod ?? throw Missing(e),
            _ => type.GetMethod(e.Member) ?? throw Missing(e),
        };
        run?.Admit();
        try
        {
            return invoked is null ? Activator.CreateInstance(type) : invoked.Invoke(target, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            throw new HostComDispatchException($"{e.Qualified} failed", tie.InnerException);
        }
        catch (COMException exception)
        {
            throw new HostComDispatchException($"{e.Qualified} failed", exception);
        }
    }

    /// <summary>A reviewed dispatch that returned null where ETABS must answer: a failure of that dispatch.</summary>
    private static object NotNull(HostComMember member, object? value) =>
        value ?? throw new HostComDispatchException($"{Table[member].Qualified} returned null", new InvalidOperationException($"{Table[member].Qualified} returned null"));

    private static object Enum(Assembly etabs, string enumName, object value)
    {
        var t = etabs.GetType("ETABSv1." + enumName, throwOnError: true)!;
        return value is string s ? System.Enum.Parse(t, s, ignoreCase: false) : System.Enum.ToObject(t, value);
    }

    /// <summary>Separate, read-only surface for pre-dispatch edit validation; never script-callable by name.</summary>
    internal static readonly IReadOnlySet<string> GuardReadMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "cSapModel.GetModelIsLocked", "cSapModel.Analyze", "cAnalyze.GetCaseStatus",
        "cDatabaseTables.GetTableForEditingArray",
        "cDatabaseTables.GetAllFieldsInTable",
        "cSapModel.GridSys", TablePolicy.GridSystemNameList,
        "cSapModel.AreaObj", TablePolicy.AreaObjectNameList,
    };

    internal static object? GuardRead(object target, string qualified, object?[] args, RunGate run)
    {
        if (!GuardReadMembers.Contains(qualified)) throw new HostComRefusedException(qualified);
        var split = qualified.Split('.');
        var api = GuardApi.GetType("ETABSv1." + split[0], throwOnError: true)!;
        var method = api.GetProperty(split[1])?.GetMethod ?? api.GetMethod(split[1])
            ?? throw new MissingMemberException(qualified);
        run.Admit(); // no COM under the terminal lock: the watcher can freeze a hung read
        return method.Invoke(target, args);
    }

    internal static bool HasAnalyzedModel(object model, RunGate run)
    {
        const int finished = 4; // CSI cAnalyze.GetCaseStatus
        if (GuardRead(model, "cSapModel.GetModelIsLocked", [], run) is not true
            || GuardRead(model, "cSapModel.Analyze", [], run) is not { } analysis)
            return false;

        object?[] args = [-1, null, null];
        return GuardRead(analysis, "cAnalyze.GetCaseStatus", args, run) is 0
            && args[1] is string[] names && args[2] is int[] statuses
            && Equals(args[0], names.Length) && names.Length == statuses.Length && statuses.Contains(finished);
    }

    private static Assembly GuardApi => AssemblyLoadContext.Default.Assemblies.Single(a => a.GetName().Name == "ETABSv1");

    private static MissingMemberException Missing(HostComEntry e) => new($"ETABSv1.{e.Type} has no {e.Member}");
}
