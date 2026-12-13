// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Compile;

/// <summary>What the host does at a call site beyond the plain entry / completion receipts (§6.3 tables, CM1-L2).</summary>
public enum CallSiteKind
{
    /// <summary>Entry + completion receipts only.</summary>
    Plain,

    /// <summary>An in-memory table EDIT: key/intent/schema and the trusted row-identity multiset pass before staging.</summary>
    TableEdit,

    /// <summary>A table READ: a completed read of a key marks earlier applied edits of that key as read back.</summary>
    TableRead,

    /// <summary>Applies the staged edits (an edit counts as APPLIED after this completes with status 0).</summary>
    TableApply,

    /// <summary>Discards the staged edits that were not applied.</summary>
    TableCancel,

    /// <summary>Captures the table key for status diagnostics.</summary>
    KeyedTableRead,
}

/// <summary>One instrumented call site: a direct ETABSv1 method call or property read in the user's text.</summary>
public sealed record CallSite(int Id, string Member, int Line, int Column, ApiFamily Family, MemberAccess Access, ReturnClass Returns, CallSiteKind Kind);

/// <summary>How an entered call ended.</summary>
public enum ReceiptOutcome
{
    /// <summary>Entered; no completion receipt (still running, or the run ended first).</summary>
    Pending,

    /// <summary>Returned normally (a trustworthy completion).</summary>
    Returned,

    /// <summary>An exception came out of the call (NOT a trustworthy completion: CM1-L3).</summary>
    Threw,
}

/// <summary>One entry receipt and its completion, in host-owned memory.</summary>
public sealed class Receipt(int sequence, CallSite site)
{
    public int Sequence { get; } = sequence;

    public CallSite Site { get; } = site;

    public ReceiptOutcome Outcome { get; internal set; } = ReceiptOutcome.Pending;

    /// <summary>The CSI status, for a <c>csiStatus</c> member that returned; else null.</summary>
    public int? Code { get; internal set; }
    internal string? TableKey { get; set; }
    internal bool ApplyErrors { get; set; }

    /// <summary>The exception type, for a call that threw; else null.</summary>
    public string? ExceptionType { get; internal set; }
}

public enum AnalysisAdmission { Open, Protected, Scale, FinalSolve, ExistingModel }

/// <summary>
/// The host's receipt book for ONE run (card §6.4, CM1-L3, L4, L5; the run-time table guard of §6.3, CM1-L2 / M1).
/// <para>
/// Entry receipts are written after the receiver and the arguments were evaluated and before the member is
/// invoked; completion receipts after it returned or threw. A table edit's key, fields and row identities are checked
/// in its entry receipt: a trip refuses the call (it never reaches ETABS), LATCHES (every later ETABS call of
/// the run is refused and counted in <c>calls.refused</c>) and is recorded as <c>observed.tableGuard</c>. At
/// <c>limits.maxReceipts</c> entries the same latch stops admitting calls and sets <c>trace.truncated</c>.
/// </para>
/// <para>
/// <c>trace.receipts</c> counts ENTRY receipts (each entered call has exactly one); <c>maxReceipts</c> caps the
/// entered calls, so with a cap of 3 the 4th call is refused (T15 d).
/// </para>
/// </summary>
public sealed class Receipts : IObserveSink
{
    private readonly object gate;
    private readonly object? model;
    private readonly RunGate run;
    private readonly Dictionary<int, CallSite> sites;
    private readonly TablePolicy tables;
    private readonly IReadOnlySet<ApiFamily> writeFamilies;
    private readonly int maxReceipts;
    private readonly int maxAnalysisRuns;
    private int analysisRuns;
    private AnalysisAdmission admission;
    private readonly List<Receipt> entries = [];
    private readonly List<EditState> edits = [];
    private readonly Dictionary<int, EditState> editByTicket = [];
    private readonly Dictionary<int, ApiFamily> editFamilies = [];
    private int refused;
    private ComFailureInfo? comFailure;
    private GuardRefusal? guardRefusal;
    private EtabsCallRefusedException? initialGuardException;
    private bool sawInitialGuardThrow;
    private bool exceptionAfterGuard;
    private bool latched;
    // Successful, checked, unconsumed stages. A failed attempt poisons apply until a successful cancel.
    private readonly List<EditState> stages = [];
    private bool stageFailed;

    /// <param name="run">The run's terminal state (CM1-C1 ruling 2); a new one when the book stands alone (tests).</param>
    public Receipts(IEnumerable<CallSite> sites, TablePolicy tables, IReadOnlySet<ApiFamily> writeFamilies, int maxReceipts, RunGate? run = null, object? model = null, int maxAnalysisRuns = 2, AnalysisAdmission admission = AnalysisAdmission.Open)
    {
        ArgumentNullException.ThrowIfNull(sites);
        this.run = run ?? new RunGate();
        this.model = model;
        gate = this.run.Sync;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReceipts, 1);
        this.sites = sites.ToDictionary(s => s.Id);
        this.tables = tables;
        this.writeFamilies = writeFamilies;
        this.maxReceipts = maxReceipts;
        this.maxAnalysisRuns = maxAnalysisRuns;
        this.admission = admission;
    }

    /// <summary>Installs this book as the receipt sink of the calling flow (the script runs inside the scope).</summary>
    public IDisposable Install() => __Observe.Install(this);

    /// <summary>The run-time guard trip, or null (CM1-M1: a HOST fact; non-null makes the run uncertain / hostFailure).</summary>
    public TableGuardTrip? TableGuard { get; private set; }

    /// <summary>True once the cap stopped admitting calls.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Every entry receipt, in sequence order.</summary>
    public IReadOnlyList<Receipt> Entries
    {
        get
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    public CallCounts Calls
    {
        get
        {
            lock (gate)
            {
                return new CallCounts(
                    Entered: entries.Count,
                    Completed: entries.Count(e => e.Outcome == ReceiptOutcome.Returned),
                    Threw: entries.Count(e => e.Outcome == ReceiptOutcome.Threw),
                    Incomplete: entries.Count(e => e.Outcome == ReceiptOutcome.Pending),
                    Refused: refused,
                    Read: entries.Count(e => e.Site.Access == MemberAccess.Read),
                    Write: entries.Count(e => e.Site.Access == MemberAccess.Write),
                    NonZeroStatus: entries.Count(e => e.Code is { } c && c != 0));
            }
        }
    }

    /// <summary><c>complete</c> = every entry has a trustworthy (normal) completion AND nothing was dropped (CM1-L5).</summary>
    public TraceInfo Trace
    {
        get
        {
            lock (gate)
            {
                var complete = !Truncated && entries.All(e => e.Outcome == ReceiptOutcome.Returned);
                return new TraceInfo(entries.Count, complete, Truncated);
            }
        }
    }

    /// <summary>Only <c>csiStatus</c> members, one line per (member, code), ordered by member then code.</summary>
    public IReadOnlyList<ReturnCodeLine> ReturnCodes
    {
        get
        {
            lock (gate)
            {
                return [.. entries
                    .Where(e => e.Site.Returns == ReturnClass.CsiStatus && e.Code is not null)
                    .GroupBy(e => (e.Site.Member, Code: e.Code!.Value))
                    .Select(g => new ReturnCodeLine(g.Key.Member, g.Key.Code, g.Count(), g.MinBy(e => e.Sequence)!.Site.Line))
                    .OrderBy(l => l.Member, StringComparer.Ordinal)
                    .ThenBy(l => l.Code)];
            }
        }
    }

    /// <summary>
    /// Every edit attempt that reached ETABS, in call order. Only an edit whose setter returned 0 (staged) and that
    /// no successful cancel discarded is eligible for <c>applied</c> (a later <c>ApplyEditedTables</c> returning 0;
    /// it does not prove the imported values). <c>readBackObserved</c> needs a later read of the same key returning
    /// 0 after that apply. A nonzero or throwing setter is listed and never becomes applied (Sol r1 P2, CM1-B1).
    /// </summary>
    public IReadOnlyList<TableEdit> TableEdits
    {
        get
        {
            lock (gate)
            {
                return [.. edits.Select(e => new TableEdit(e.Key, e.FieldCount, e.Applied, e.ReadBack))];
            }
        }
    }

    public bool ScopeGuardFailed { get; private set; }

    int IObserveSink.Enter(int site)
    {
        var s = Site(site);
        if (s.Family == ApiFamily.Design && s.Access == MemberAccess.Read && !HasAnalyzedModel())
            return RefuseTarget(s, "designReadRequiresAnalysis");
        return Admit(site);
    }

    private bool HasAnalyzedModel()
    {
        lock (gate)
        {
            RefuseIfClosed();
            RefuseIfLatched();
        }
        try
        {
            return model is not null && ComSession.HasAnalyzedModel(model, run);
        }
        catch (Exception exception)
        {
            var detail = ComFailureInfo.FromComException(exception);
            lock (gate)
            {
                if (!run.Terminal)
                {
                    comFailure ??= detail;
                    ScopeGuardFailed = true;
                    latched = true;
                }
            }
            throw;
        }
    }

    int IObserveSink.EnterTargeted(int site, bool invalidItemType, string? proposedGuid) =>
        Admit(site, invalidItemType, proposedGuid);

    private int RefuseTarget(CallSite site, string reason, string? field = null)
    {
        lock (gate)
        {
            RefuseIfClosed();
            RefuseIfLatched();
            ScopeGuardFailed = true;
            latched = true;
            refused++;
            throw RecordGuardRefusal(new GuardRefusal(site.Member, reason, field, null, site.Line, entries.Count + 1), reason);
        }
    }

    int IObserveSink.EnterChecked(int site, object receiver, object?[] arguments)
    {
        var s = Site(site);
        lock (gate)
        {
            RefuseIfClosed();
            RefuseIfLatched();
            CheckAnalysisWrite(s);
        }
        (TableGuardReason Reason, string? Field)? trip = null;
        Exception? failure = null;
        ComFailureInfo? dispatchFailure = null;
        var key = (arguments[0] as string)?.Trim();
        var policy = key is null ? null : tables.Find(key);
        if (key is not null) arguments[0] = key = policy?.TableKey ?? key;
        trip = Guard(key, policy, arguments[2] as string[]);
        if (trip is null)
        {
            try
            {
                trip = EditScopeGuard.CheckTable(key!, policy, model, receiver, arguments, run);
            }
            catch (Exception e)
            {
                failure = e;
                dispatchFailure = ComFailureInfo.FromComException(e);
                trip = (TableGuardReason.TrustedReadFailed, null);
            }
        }
        lock (gate)
        {
            RefuseIfClosed(); // a late read cannot admit a setter after timeout
            RefuseIfLatched();
            if (trip is { } t)
            {
                comFailure ??= dispatchFailure;
                if (s.Kind == CallSiteKind.TableEdit) stageFailed = true;
                latched = true;
                ScopeGuardFailed = true;
                refused++;
                var sequence = entries.Count + 1;
                TableGuard = new TableGuardTrip(key ?? string.Empty, t.Reason, t.Field, s.Line, sequence);
                var detail = t.Field is null ? t.Reason.ToString() : $"{t.Reason}: {t.Field}";
                throw RecordGuardRefusal(new GuardRefusal(s.Member, "tableGuard", null, null, s.Line, sequence),
                    "edit scope guard: " + (dispatchFailure?.Message ?? failure?.Message ?? detail));
            }
            var ticket = Admit(site);
            Entry(ticket).TableKey = key;
            editByTicket[ticket] = new EditState(key!, ((string[])arguments[2]!).Length);
            editFamilies[ticket] = policy?.Family ?? ApiFamily.Model;
            return ticket;
        }
    }

    int IObserveSink.EnterTableRead(int site, string? tableKey)
    {
        lock (gate)
        {
            var ticket = Admit(site);
            Entry(ticket).TableKey = tableKey;
            return ticket;
        }
    }

    void IObserveSink.Status(int ticket, int code) => RecordStatus(ticket, code, applyErrors: false);

    void IObserveSink.TableApplyStatus(int ticket, int code, int fatalErrors, int errors) =>
        RecordStatus(ticket, code, applyErrors: fatalErrors != 0 || errors != 0);

    private void RecordStatus(int ticket, int code, bool applyErrors)
    {
        lock (gate)
        {
            if (run.Terminal)
            {
                return; // a late completion after the run closed: the receipt stays pending in the snapshot
            }
            var e = Entry(ticket);
            e.Outcome = ReceiptOutcome.Returned;
            e.Code = code;
            e.ApplyErrors = applyErrors;
            if (applyErrors) ScopeGuardFailed = true;
            Completed(e, code, applyErrors);
        }
    }

    void IObserveSink.Done(int ticket)
    {
        lock (gate)
        {
            if (run.Terminal)
            {
                return; // a late completion after the run closed: the receipt stays pending in the snapshot
            }
            var e = Entry(ticket);
            e.Outcome = ReceiptOutcome.Returned;
            Completed(e, null);
        }
    }

    void IObserveSink.Threw(int ticket, Exception exception)
    {
        lock (gate)
        {
            if (run.Terminal)
            {
                return; // a late completion after the run closed: the receipt stays pending in the snapshot
            }
            var e = Entry(ticket);
            e.Outcome = ReceiptOutcome.Threw;
            e.ExceptionType = exception.GetType().FullName;
            if (editByTicket.Remove(ticket, out var edit))
            {
                edits.Add(edit); // it reached ETABS: listed; a throwing setter never staged, so it can never be applied
                stageFailed = true;
            }
            if (e.Site.Kind is CallSiteKind.TableApply or CallSiteKind.TableCancel)
                ClearStages(failed: true);
        }
        var detail = ComFailureInfo.FromComException(exception);
        if (detail is not null)
        {
            lock (gate)
            {
                if (!run.Terminal) comFailure ??= detail;
            }
        }
    }

    private int Admit(int site, bool invalidItemType = false, string? proposedGuid = null)
    {
        lock (gate)
        {
            var s = Site(site);
            RefuseIfClosed();
            CheckAnalysisWrite(s);
            // A cancel may clean up a refused stage, but cannot erase the run's guard failure/latch.
            if (s.Kind != CallSiteKind.TableCancel) RefuseIfLatched();
            if (invalidItemType) return RefuseTarget(s, "namedTargetsRequired", "ItemType");
            if (!string.IsNullOrEmpty(proposedGuid)) return RefuseTarget(s, "guidReadOnly", "GUID");
            if (s.Kind == CallSiteKind.TableApply && (stageFailed || stages.Count == 0 || editByTicket.Count != 0))
            {
                ScopeGuardFailed = true;
                refused++;
                throw RecordGuardRefusal(new GuardRefusal(s.Member, "applyWithoutCheckedStages", null, null, s.Line, entries.Count + 1),
                    "apply requires successful, checked, unconsumed table stages and no failed stage since cancel");
            }
            if (entries.Count >= maxReceipts)
            {
                Truncated = true;
                latched = true;
                refused++;
                throw new EtabsCallRefusedException("limits.maxReceipts reached: no further ETABS call is admitted");
            }
            if (s.Member == "cAnalyze.RunAnalysis")
            {
                if (analysisRuns >= maxAnalysisRuns) return RefuseTarget(s, "analysisRunLimit");
                analysisRuns++;
                admission = AnalysisAdmission.Protected;
            }
            var r = new Receipt(entries.Count + 1, s);
            entries.Add(r);
            return r.Sequence;
        }
    }

    private void CheckAnalysisWrite(CallSite site)
    {
        if (site.Access != MemberAccess.Write || ApiFamilies.IsViewRefresh(site.Member)) return;
        var allowed = admission switch
        {
            AnalysisAdmission.Open or AnalysisAdmission.ExistingModel => true,
            AnalysisAdmission.Scale => site.Member == "cCaseResponseSpectrum.SetLoads",
            AnalysisAdmission.FinalSolve => site.Member == "cAnalyze.RunAnalysis",
            _ => false,
        };
        if (!allowed) RefuseTarget(site, "postAnalysisWrite");
    }

    /// <summary>One consistent copy of every receipt fact, taken under the run's lock (CM1-C1 ruling 2).</summary>
    public ReceiptSnapshot Snapshot()
    {
        lock (gate)
        {
            var families = entries.Where(e => e.Site.Access == MemberAccess.Write)
                .GroupBy(e => e.Site.Kind == CallSiteKind.TableEdit && editFamilies.TryGetValue(e.Sequence, out var family)
                    ? family : e.Site.Family)
                .OrderBy(g => g.Key)
                .Select(g => new FamilyWriteCounts(g.Key,
                    Successful: g.Count(e => e.Outcome == ReceiptOutcome.Returned
                        && !e.ApplyErrors && (e.Site.Returns != ReturnClass.CsiStatus || e.Code == 0)),
                    Failed: g.Count(e => e.Outcome == ReceiptOutcome.Returned
                        && (e.ApplyErrors || e.Site.Returns == ReturnClass.CsiStatus && e.Code is not null and not 0)),
                    Uncertain: g.Count(e => e.Outcome != ReceiptOutcome.Returned
                        || (e.Site.Returns == ReturnClass.CsiStatus && e.Code is null))))
                .ToArray();
            return new ReceiptSnapshot(Calls, Trace, ReturnCodes, TableEdits, TableGuard, families, ScopeGuardFailed)
            {
                GuardRefusal = exceptionAfterGuard && guardRefusal?.Reason != "postAnalysisWrite" ? null : guardRefusal,
                ComFailure = comFailure,
                NonZeroStatuses = [.. entries.Where(e => e.Code is not null and not 0).Take(8)
                    .Select(e => new NonZeroStatusReceipt(e.Site.Member,
                        e.TableKey is { Length: > 96 } key ? key[..93] + "..." : e.TableKey,
                        e.Code!.Value))],
            };
        }
    }

    private EtabsCallRefusedException RecordGuardRefusal(GuardRefusal refusal, string message)
    {
        var exception = new EtabsCallRefusedException(message);
        if (guardRefusal is null)
        {
            guardRefusal = refusal;
            initialGuardException = exception;
        }
        return exception;
    }

    internal void ObserveScriptException(Exception exception, string? scriptAssemblyName)
    {
        lock (gate)
        {
            if (run.Terminal || guardRefusal is null || exceptionAfterGuard) return;
            if (!ReferenceEquals(exception, initialGuardException))
            {
                exceptionAfterGuard = true;
                return;
            }
            // Roslyn can propagate the same object after the script unwinds. A throw of that object
            // while the script still has a frame is a later script throw, even if it gets caught again.
            if (sawInitialGuardThrow && new StackTrace().GetFrames().Any(frame =>
                frame.GetMethod()?.Module.Assembly.GetName().Name == scriptAssemblyName))
                exceptionAfterGuard = true;
            sawInitialGuardThrow = true;
        }
    }

    private void RefuseIfClosed()
    {
        if (run.Terminal)
        {
            throw new EtabsCallRefusedException("the run is closed: no further ETABS call is admitted");
        }
    }

    private void RefuseIfLatched()
    {
        if (latched)
        {
            refused++;
            throw new EtabsCallRefusedException("an earlier refusal latched: no further ETABS call is admitted");
        }
    }

    private (TableGuardReason Reason, string? Field)? Guard(string? tableKey, TablePolicyRow? row, string[]? fields)
    {
        if (string.IsNullOrWhiteSpace(tableKey))
        {
            return (TableGuardReason.UnknownKey, null);
        }
        if (tables.IsDenied(tableKey)) return (TableGuardReason.DeniedKey, null);
        if (!writeFamilies.Contains(row?.Family ?? ApiFamily.Model))
        {
            return (TableGuardReason.FamilyOutsideIntent, null);
        }
        if (fields is null || fields.Length == 0)
        {
            return (TableGuardReason.RowIdentityChanged, "FieldsKeysIncluded");
        }
        foreach (var f in fields)
        {
            if (string.IsNullOrEmpty(f))
            {
                return (TableGuardReason.UnknownField, f);
            }
        }
        return null;
    }

    private void Completed(Receipt e, int? code, bool applyErrors = false)
    {
        switch (e.Site.Kind)
        {
            case CallSiteKind.TableEdit when editByTicket.Remove(e.Sequence, out var edit):
                edit.Staged = code == 0; // only a setter that returned 0 staged anything (Sol r1 P2)
                edits.Add(edit);
                if (edit.Staged) stages.Add(edit);
                else stageFailed = true;
                break;
            case CallSiteKind.TableApply:
                foreach (var pending in stages)
                {
                    if (code == 0 && !applyErrors)
                    {
                        pending.Applied = true;
                        pending.AppliedAt = e.Sequence;
                    }
                }
                ClearStages(failed: code != 0 || applyErrors);
                break;
            case CallSiteKind.TableCancel:
                ClearStages(failed: code != 0);
                break;
            case CallSiteKind.TableRead when code == 0 && e.TableKey is { } key:
                foreach (var applied in edits.Where(x => x.Applied && x.AppliedAt < e.Sequence && string.Equals(x.Key, key.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    applied.ReadBack = true;
                }
                break;
        }
    }

    private void ClearStages(bool failed)
    {
        foreach (var pending in stages.Where(x => !x.Applied)) pending.Cancelled = true;
        stages.Clear();
        stageFailed = failed;
    }

    private CallSite Site(int site) =>
        sites.TryGetValue(site, out var s) ? s : throw new InvalidOperationException($"unknown call site {site}");

    private Receipt Entry(int ticket) =>
        ticket >= 1 && ticket <= entries.Count ? entries[ticket - 1] : throw new InvalidOperationException($"unknown ticket {ticket}");

    private sealed class EditState(string key, int fieldCount)
    {
        public string Key { get; } = key;

        public int FieldCount { get; } = fieldCount;

        /// <summary>The setter completed with status 0: only a staged edit is eligible for <c>applied</c>.</summary>
        public bool Staged { get; set; }

        public bool Applied { get; set; }

        public int AppliedAt { get; set; }

        public bool Cancelled { get; set; }

        public bool ReadBack { get; set; }
    }
}

/// <summary>The receipt facts of one run, frozen when the run closed.</summary>
public sealed record ReceiptSnapshot(CallCounts Calls, TraceInfo Trace, IReadOnlyList<ReturnCodeLine> ReturnCodes, IReadOnlyList<TableEdit> TableEdits, TableGuardTrip? TableGuard, IReadOnlyList<FamilyWriteCounts> FamiliesWritten, bool ScopeGuardFailed = false)
{
    internal GuardRefusal? GuardRefusal { get; init; }
    internal ComFailureInfo? ComFailure { get; init; }
    internal IReadOnlyList<NonZeroStatusReceipt> NonZeroStatuses { get; init; } = [];
}
