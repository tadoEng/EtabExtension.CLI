// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;
using System.Runtime.Loader;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Etabs;

/// <summary>The 7 reviewed host COM members (§6 "Host COM surface", counted; CM1-L8).</summary>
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

/// <summary>A host COM dispatch outside the 7-member table (T22).</summary>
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
/// The ONLY file of the host that touches COM (§4, CM1-L8). Every host dispatch goes through
/// <see cref="Dispatch"/> and the ONE <see cref="Table"/> of 7 reviewed entries; a name outside the table is
/// refused (<see cref="DispatchByName"/>). The API DLL is loaded at run time from the request's path into the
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
    };

    private readonly Assembly etabs;

    private ComSession(Assembly etabs, object sapModel)
    {
        this.etabs = etabs;
        SapModel = sapModel;
    }

    public object SapModel { get; }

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

    /// <summary>Step 8: <c>new Helper()</c> → <c>GetObjectProcess(ProgID, pid)</c> → <c>SapModel</c>. Nothing else.</summary>
    public static ComSession Attach(string etabsApiDll, int pid)
    {
        var etabs = LoadApi(etabsApiDll);
        var helper = Dispatch(etabs, HostComMember.HelperCtor, null, []) ?? throw new InvalidOperationException("Helper..ctor returned null");
        var app = Dispatch(etabs, HostComMember.GetObjectProcess, helper, [EtabsProgId, pid]) ?? throw new InvalidOperationException($"GetObjectProcess found no ETABS for pid {pid}");
        var model = Dispatch(etabs, HostComMember.SapModel, app, []) ?? throw new InvalidOperationException("cOAPI.SapModel is null");
        return new ComSession(etabs, model);
    }

    public string GetModelFilename() =>
        Dispatch(etabs, HostComMember.GetModelFilename, SapModel, [true]) as string ?? string.Empty;

    public (int Status, UnitsEcho Units) GetPresentUnits()
    {
        var args = new object?[] { Enum(etabs, "eForce", 0), Enum(etabs, "eLength", 0), Enum(etabs, "eTemperature", 0) };
        var status = (int)Dispatch(etabs, HostComMember.GetPresentUnits, SapModel, args)!;
        return (status, new UnitsEcho(args[0]!.ToString()!, args[1]!.ToString()!, args[2]!.ToString()!));
    }

    public int SetPresentUnits(UnitsEcho units)
    {
        ArgumentNullException.ThrowIfNull(units);
        object?[] args = [Enum(etabs, "eForce", units.Force), Enum(etabs, "eLength", units.Length), Enum(etabs, "eTemperature", units.Temperature)];
        return (int)Dispatch(etabs, HostComMember.SetPresentUnits, SapModel, args)!;
    }

    public bool GetModelIsLocked() => (bool)Dispatch(etabs, HostComMember.GetModelIsLocked, SapModel, [])!;

    /// <summary>A dispatch requested by NAME: resolved through the table, refused outside it.</summary>
    public static object? DispatchByName(Assembly etabs, string qualified, object? target, object?[] args) =>
        TryResolve(qualified, out var member)
            ? Dispatch(etabs, member, target, args)
            : throw new HostComRefusedException($"{qualified} is not one of the {MembersCount} reviewed host COM members");

    /// <summary>The ONE host COM dispatch site. COM exceptions surface unwrapped.</summary>
    private static object? Dispatch(Assembly etabs, HostComMember member, object? target, object?[] args)
    {
        var e = Table[member];
        var type = etabs.GetType("ETABSv1." + e.Type, throwOnError: true)!;
        try
        {
            return e.Kind switch
            {
                HostComKind.Constructor => Activator.CreateInstance(type),
                HostComKind.PropertyGet => (type.GetProperty(e.Member) ?? throw Missing(e)).GetValue(target),
                _ => (type.GetMethod(e.Member) ?? throw Missing(e)).Invoke(target, args),
            };
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable
        }
    }

    private static object Enum(Assembly etabs, string enumName, object value)
    {
        var t = etabs.GetType("ETABSv1." + enumName, throwOnError: true)!;
        return value is string s ? System.Enum.Parse(t, s, ignoreCase: false) : System.Enum.ToObject(t, value);
    }

    private static MissingMemberException Missing(HostComEntry e) => new($"ETABSv1.{e.Type} has no {e.Member}");
}
