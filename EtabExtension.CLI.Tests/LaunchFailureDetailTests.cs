using System.Text.Json.Nodes;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;
using Xunit;

namespace EtabExtension.CLI.Tests;

/// <summary>
/// Cloud-licence start card, slice S1, rules R9 and R10 (L1): ONE terminal-detail finalizer at
/// every launch boundary - (a) preflight census and executable resolution, (b) the launcher's
/// catch, (c) the session's initialize / wrap / hidden-confirmation failures, (d) record-write and
/// commit failures, (e) aborted-while-launching - each ending its message with one decodable
/// <c>detail</c> whose facts are the cleanup that boundary actually ran. ETABS-free.
/// </summary>
public sealed class LaunchFailureDetailTests
{
    private static readonly ManagedProcessIdentity Identity = Kit.Identity;

    private sealed record Trigger(string Name, Action<SessionRig> Arm, ProcessCreationEvidence Creation, bool PidKnown);

    private sealed class ThrowingResolver(string code) : IEtabsExecutableResolver
    {
        public string Resolve() => throw new EtabsLaunchException(code, "no ETABS.exe here");
    }

    /// <summary>One named trigger per boundary and launch code.</summary>
    private static Trigger[] Triggers()
    {
        var licence = new StartupWindow(0x300, " License Message", "WindowsForms10");
        return
        [
            new("a: an outside ETABS is running", rig => rig.L.Census.Preflight = [Identity with { Pid = 99 }], ProcessCreationEvidence.NotCreated, false),
            new("b: Process.Start throws", rig => rig.L.Spawner.Failure = new InvalidOperationException("no such file"), ProcessCreationEvidence.NotCreated, false),
            new("b: identity read fails", rig => rig.L.Process.BeforeReadIdentity = () => throw new InvalidOperationException("no main module"), ProcessCreationEvidence.Created, false),
            new("b: provisional record write fails", rig => rig.L.Records.WriteException = new IOException("disk full"), ProcessCreationEvidence.Created, false),
            new("b: window guard unavailable", rig => rig.L.Guards.OnActivated = _ => throw new InvalidOperationException("no hook"), ProcessCreationEvidence.Created, true),
            new("b: process exits before the attach", rig => rig.L.Guards.OnActivated = _ => rig.L.Process.MarkExited(), ProcessCreationEvidence.Created, true),
            new("b: a fatal Hide", rig => rig.L.Api.HideFault = _ => new InvalidOperationException("Hide refused"), ProcessCreationEvidence.Created, true),
            new("b: a licence window that stays", rig => rig.L.Windows.Windows.Add((Identity.Pid, licence)), ProcessCreationEvidence.Created, true),
            new("b: never attachable", rig => rig.L.Attach.NullsBeforeSuccess = int.MaxValue, ProcessCreationEvidence.Created, true),
            new("b: a shutdown takes the launch", rig =>
            {
                var once = 0;
                rig.L.Attach.OnAttach = () =>
                {
                    if (Interlocked.Exchange(ref once, 1) == 0)
                    {
                        _ = rig.L.Cell.CurrentAttempt!.TerminateLaunch(TimeSpan.FromSeconds(5));
                    }
                };
            }, ProcessCreationEvidence.Created, true),
            new("b: SapModel gone after the Hide", rig => rig.L.Api.SapModelAvailable = read => read == 1, ProcessCreationEvidence.Created, true),
            new("b: an untyped failure", rig => rig.L.Guards.OnActivated = guard => guard.OnConfirmSuppressed = _ => throw new FormatException("census broke"), ProcessCreationEvidence.Created, true),
            new("c: InitializeNewModel returns non-zero", rig => rig.L.Api.InitializeReturnCode = 1, ProcessCreationEvidence.Created, true),
            new("c: the second suppression proof fails", rig => rig.L.Guards.OnActivated = guard => guard.OnConfirmSuppressed = n =>
            {
                if (n == 2)
                {
                    guard.StillVisible = [(nint)0x123];
                }
            }, ProcessCreationEvidence.Created, true),
            new("c: the second suppression proof throws", rig => rig.L.Guards.OnActivated = guard => guard.OnConfirmSuppressed = n =>
            {
                if (n == 2)
                {
                    throw new InvalidOperationException("window census failed");
                }
            }, ProcessCreationEvidence.Created, true),
            new("d: the commit's record write fails", rig => rig.L.Records.OnWrite = record =>
            {
                if (record.Phase == ManagedEtabsRecordPhase.Ready)
                {
                    throw new IOException("disk full at commit");
                }
            }, ProcessCreationEvidence.Created, true),
            new("e: aborted after the launch returned", rig => rig.L.Api.OnInitialize = () =>
                _ = rig.L.Cell.CurrentAttempt!.TerminateLaunch(TimeSpan.FromSeconds(5)), ProcessCreationEvidence.Created, true),
        ];
    }

    private static readonly (string Boundary, string Code)[] Expected =
    [
        ("a", EtabsLaunchErrorCodes.ExternalOrAmbiguousInstance),
        ("a", EtabsLaunchErrorCodes.ExecutableNotFound),
        ("a", EtabsLaunchErrorCodes.ExecutableUnresolved),
        ("b", EtabsLaunchErrorCodes.ProcessStartFailed),
        ("b", EtabsLaunchErrorCodes.ProcessIdentityFailed),
        ("b", EtabsLaunchErrorCodes.RecoveryRecordWriteFailed),
        ("b", EtabsLaunchErrorCodes.WindowSuppressionUnavailable),
        ("b", EtabsLaunchErrorCodes.ApiObjectCreationFailed),
        ("b", EtabsLaunchErrorCodes.HiddenStateNotEstablished),
        ("b", EtabsLaunchErrorCodes.StartBlocked),
        ("b", EtabsLaunchErrorCodes.StartTimeout),
        ("b", EtabsLaunchErrorCodes.LaunchAborted),
        ("b", EtabsLaunchErrorCodes.ApiModelUnavailable),
        ("b", EtabsLaunchErrorCodes.LaunchFailed),
        ("c", EtabsLaunchErrorCodes.ModelInitializationFailed),
        ("c", EtabsLaunchErrorCodes.HiddenStateNotEstablished),
        ("c", EtabsLaunchErrorCodes.HiddenStateNotEstablished),
        ("d", EtabsLaunchErrorCodes.RecoveryRecordWriteFailed),
        ("e", EtabsLaunchErrorCodes.LaunchAborted),
    ];

    // T13. Mutations caught: a boundary that throws without the finalizer (no detail, or no L1
    // line, or a pair missing from the set; Sol r1 F1: a hidden-confirmation proof that THROWS
    // escaping cleanup and the finalizer), and invented facts (a detail that disagrees with the
    // fakes' own end state - whether OUR process exited, whether a record is on disk, the pid).
    [Fact]
    public void EveryBoundaryAndLaunchCodeEndsWithOneDetailWhoseFactsAreTheActualCleanup()
    {
        var runs = new List<(string Name, SessionRig Rig, StringWriter Session, ProcessCreationEvidence Creation, bool PidKnown)>();
        foreach (var trigger in Triggers())
        {
            var rig = NewRig(out var sessionLog);
            trigger.Arm(rig);
            runs.Add((trigger.Name, rig, sessionLog, trigger.Creation, trigger.PidKnown));
        }

        foreach (var code in new[] { EtabsLaunchErrorCodes.ExecutableNotFound, EtabsLaunchErrorCodes.ExecutableUnresolved })
        {
            var rig = NewRig(out var sessionLog, new ThrowingResolver(code));
            runs.Add(($"a: {code}", rig, sessionLog, ProcessCreationEvidence.NotCreated, false));
        }

        var ran = new List<(string Boundary, string Code)>();
        foreach (var (name, rig, sessionLog, creation, pidKnown) in runs)
        {
            var error = Assert.IsType<EtabsLaunchException>(Record.Exception(() => rig.Session.GetOrStartOwned()));
            var launcherL1 = L1Lines(rig.L.Diagnostics.ToString());
            var sessionL1 = L1Lines(sessionLog.ToString());
            Assert.True(launcherL1.Count + sessionL1.Count == 1, $"{name}: {launcherL1.Count + sessionL1.Count} L1 lines");

            // The boundary is DERIVED from who wrote L1 and at which stage, never declared.
            string boundary;
            if (launcherL1.Count == 1)
            {
                boundary = launcherL1[0].Contains("stage=preflight census;", StringComparison.Ordinal)
                    || launcherL1[0].Contains("stage=executable resolution;", StringComparison.Ordinal)
                        ? "a"
                        : "b";
            }
            else
            {
                boundary = error.Code switch
                {
                    EtabsLaunchErrorCodes.RecoveryRecordWriteFailed => "d",
                    EtabsLaunchErrorCodes.LaunchAborted or EtabsLaunchErrorCodes.StartTimeout => "e",
                    _ => "c"
                };
            }

            ran.Add((boundary, error.Code));
            var l1 = launcherL1.Concat(sessionL1).Single();
            Assert.StartsWith($"launch failed: code={error.Code}; stage=", l1, StringComparison.Ordinal);

            // Exactly one detail, last, decodable.
            Assert.Equal(1, CountOf(error.Message, EtabsTypedFailureCodes.DetailMarker));
            var (_, detail) = LaunchFailureFinalizer.SplitDetail(error.Message);
            Assert.NotNull(detail);
            Assert.EndsWith(detail!.ToJsonString(), error.Message, StringComparison.Ordinal);
            Assert.Equal("launch", (string?)detail["phase"]);

            // The facts are the fakes' own end state.
            var notCreated = creation == ProcessCreationEvidence.NotCreated;
            var facts = $"{name} ({error.Code}): {detail.ToJsonString()}";
            Assert.True(LaunchFailureFinalizer.Wire(creation) == (string?)detail["processCreated"], facts);
            var exitConfirmed = notCreated || rig.L.Process.HasExited;
            Assert.True(exitConfirmed == (bool)detail["ownedExitConfirmed"]!, facts);
            Assert.True((!exitConfirmed || rig.L.Records.Record is not null) == (bool)detail["recordRetained"]!, facts);
            Assert.True((pidKnown ? Identity.Pid : (int?)null) == (int?)detail["ownedPid"], facts);
            Assert.Equal(0, rig.L.Census.TerminateExactCalls);
            if (error.Code == EtabsLaunchErrorCodes.StartBlocked)
            {
                Assert.Equal(LaunchFailureFinalizer.ReasonLicenceSignIn, (string?)detail["reason"]);
            }
        }

        // Two triggers reach (c, HIDDEN_STATE_NOT_ESTABLISHED) - a proof that answers "no" and
        // one that throws - so the pairs are compared as a multiset.
        Assert.Equal(Expected.Length, runs.Count);
        Assert.Equal(Expected.Length, ran.Count);
        Assert.True(
            Expected.Order().SequenceEqual(ran.Order()),
            "ran: " + string.Join(", ", ran.Select(pair => $"({pair.Boundary}, {pair.Code})")));
    }

    // T13a, four cases asserted. Mutations caught: a null owned pid written as "notCreated", and
    // (Sol r1 F3) an unknown cleanup reported as recordRetained:false.
    [Fact]
    public void CreationEvidenceIsExplicitAndANullPidIsNeverNotCreated()
    {
        var cases = new List<(string Name, JsonObject Detail, string Expected, int? Pid)>();

        // 1. Process.Start throws.
        var failedStart = new LauncherRig();
        failedStart.Spawner.Failure = new InvalidOperationException("no such file");
        cases.Add(("Process.Start throws", DetailOf(failedStart, failedStart.NewState()), "notCreated", null));

        // 2. The identity read fails after the process exists; the kill is confirmed, pid unknown.
        var noIdentity = new LauncherRig();
        noIdentity.Process.BeforeReadIdentity = () => throw new InvalidOperationException("no main module");
        cases.Add(("identity read fails", DetailOf(noIdentity, noIdentity.NewState()), "created", null));
        Assert.Equal(1, noIdentity.Process.KillCount);

        // 3. A late handle killed by the worker itself (KilledConfirmed): created, no pid.
        // The terminator waits up to the forced-exit budget for the worker's answer; it is long
        // here so that answer (KilledConfirmed) arrives even on a loaded machine.
        var late = new LauncherRig(Quick(forcedExitMs: 5000), SystemManagedEtabsClock.Instance);
        var lateState = late.NewState();
        late.Spawner.BeforeReturn = () => Kit.WaitUntil(
            () => lateState.Lifecycle != LaunchLifecycle.Launching,
            "the start timeout to take the launch");
        cases.Add(("late handle killed by the worker", DetailOf(late, lateState), "created", null));
        Assert.Equal(1, late.Process.KillCount);

        // 4. The worker never reports.
        var stuck = new LauncherRig(Quick(), SystemManagedEtabsClock.Instance);
        var release = new ManualResetEventSlim(false);
        stuck.Spawner.BeforeReturn = () => release.Signalled("the test to release the stuck start");
        try
        {
            var error = FailureOf(stuck, stuck.NewState());
            Assert.Equal(EtabsLaunchErrorCodes.StartTimeout, error.Code);
            var (prose, detail) = LaunchFailureFinalizer.SplitDetail(error.Message);
            AssertUnconfirmedCleanupProse(prose, stuck.Diagnostics.ToString());
            cases.Add(("worker never reports", Assert.IsType<JsonObject>(detail), "unknown", null));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(4, cases.Count);
        foreach (var (name, detail, expected, pid) in cases)
        {
            Assert.True(expected == (string?)detail["processCreated"], $"{name}: {detail.ToJsonString()}");
            Assert.Equal(pid, (int?)detail["ownedPid"]);
        }

        Assert.True(!(bool)cases[3].Detail["ownedExitConfirmed"]!, cases[3].Detail.ToJsonString());
        // Unknown cleanup = ownedExitConfirmed:false / recordRetained:true (card C4): the worker
        // that still holds the start writes its record later, whatever is on disk now.
        Assert.True((bool)cases[3].Detail["recordRetained"]!, cases[3].Detail.ToJsonString());
    }

    [Fact]
    public void AnUnconfirmedBlockedLaunchKeepsItsReasonWithoutClaimingCleanup()
    {
        var rig = new LauncherRig(process: new FakeSpawnedProcess(Identity) { RefusesToExit = true });
        var licence = new StartupWindow(0x300, " License Message", "WindowsForms10");
        rig.Windows.Windows.Add((Identity.Pid, licence));

        var error = FailureOf(rig, rig.NewState());

        Assert.Equal(EtabsLaunchErrorCodes.StartBlocked, error.Code);
        var (prose, rawDetail) = LaunchFailureFinalizer.SplitDetail(error.Message);
        AssertUnconfirmedCleanupProse(prose, rig.Diagnostics.ToString());
        var detail = Assert.IsType<JsonObject>(rawDetail);
        Assert.Equal("launch", (string?)detail["phase"]);
        Assert.Equal(LaunchFailureFinalizer.ReasonLicenceSignIn, (string?)detail["reason"]);
        Assert.False((bool)detail["dismissed"]!);
        Assert.Equal("created", (string?)detail["processCreated"]);
        Assert.Equal(Identity.Pid, (int?)detail["ownedPid"]);
        Assert.False((bool)detail["ownedExitConfirmed"]!);
        Assert.True((bool)detail["recordRetained"]!);
    }

    // Model the state visible immediately after the terminator wins the lifecycle CAS,
    // before it publishes launch-phase ownership or finishes cleaning up the handle.
    [Fact]
    public void AnAbortBeforeTerminationPublishesCleanupNeverClaimsTheProcessExited()
    {
        var rig = new LauncherRig(new ManagedEtabsLauncherOptions
        {
            ForcedExitTimeout = TimeSpan.FromMilliseconds(25),
        });
        var state = rig.NewState();
        var transitionWon = false;
        rig.Api.OnVisible = () =>
        {
            transitionWon = state.TryTransition(LaunchLifecycle.Launching, LaunchLifecycle.Terminating);
        };

        var error = Assert.Throws<EtabsLaunchException>(() => rig.Launcher.Launch(state));

        Assert.True(transitionWon, "the fake must stop the launch while its probe is in flight");
        Assert.Equal(EtabsLaunchErrorCodes.LaunchAborted, error.Code);
        Assert.False(rig.Process.HasExited);
        Assert.NotNull(rig.Records.Record);
        Assert.Equal(0, rig.Api.HideCalls);

        var (_, rawDetail) = LaunchFailureFinalizer.SplitDetail(error.Message);
        var detail = Assert.IsType<JsonObject>(rawDetail);
        Assert.Equal("created", (string?)detail["processCreated"]);
        Assert.False((bool)detail["ownedExitConfirmed"]!, detail.ToJsonString());
        Assert.True((bool)detail["recordRetained"]!, detail.ToJsonString());
    }

    // Sol r1 F3, four cases asserted, each with a CONFIRMED exit so the fact comes from the record
    // alone. Mutations caught: a null Read() taken as absence (cases 1, 3), and a Clear() assumed
    // to have succeeded (cases 2, 4: the launch state's and the shutdown machine's clears).
    [Fact]
    public void RecordRetainedIsFalseOnlyForAConfirmedAbsence()
    {
        var cases = new List<(string Name, SessionRig Rig)>();

        var unreadableAtPreflight = NewRig(out _);
        unreadableAtPreflight.L.Census.Preflight = [Identity with { Pid = 99 }];
        unreadableAtPreflight.L.Records.Unreadable = true;
        cases.Add(("a: an unreadable record at preflight", unreadableAtPreflight));

        var failedClearInLauncher = NewRig(out _);
        failedClearInLauncher.L.Attach.NullsBeforeSuccess = int.MaxValue;
        failedClearInLauncher.L.Records.ClearFails = true;
        cases.Add(("b: the launch state's Clear fails", failedClearInLauncher));

        var unreadableInLauncher = NewRig(out _);
        unreadableInLauncher.L.Attach.NullsBeforeSuccess = int.MaxValue;
        unreadableInLauncher.L.Records.Unreadable = true;
        cases.Add(("b: the record becomes unreadable", unreadableInLauncher));

        var failedClearInSession = NewRig(out _);
        failedClearInSession.L.Api.InitializeReturnCode = 1;
        failedClearInSession.L.Records.ClearFails = true;
        cases.Add(("c: the shutdown machine's Clear fails", failedClearInSession));

        Assert.Equal(4, cases.Count);
        foreach (var (name, rig) in cases)
        {
            var error = Assert.IsType<EtabsLaunchException>(Record.Exception(() => rig.Session.GetOrStartOwned()));
            var (_, detail) = LaunchFailureFinalizer.SplitDetail(error.Message);
            var facts = $"{name} ({error.Code}): {detail!.ToJsonString()}";
            Assert.True((bool)detail["ownedExitConfirmed"]!, facts);
            Assert.True((bool)detail["recordRetained"]!, facts);
        }
    }

    // Sol r1 F3 (card R9 / C4), five cleanups asserted at the finalizer itself, because a launch
    // cannot deterministically produce an unconfirmed exit whose answer says "no record".
    // Mutation caught: an unknown cleanup that reports recordRetained from its own answer.
    [Fact]
    public void AnUnknownCleanupIsAlwaysReportedAsRetained()
    {
        var cases = new (string Name, ManagedEtabsShutdownResult? Cleanup, bool Exited, bool Retained)[]
        {
            ("unconfirmed, answer says no record", EtabsLaunchState.Failed("E", "x", 7, forced: true, recordRetained: false), false, true),
            ("unconfirmed, answer says retained", EtabsLaunchState.Failed("E", "x", 7, forced: true, recordRetained: true), false, true),
            ("no cleanup at all", null, false, true),
            ("confirmed, no record", EtabsLaunchState.Succeeded(7, forced: true, recordRetained: false), true, false),
            ("confirmed, record retained", EtabsLaunchState.Succeeded(7, forced: true, recordRetained: true), true, true),
        };

        foreach (var (name, cleanup, exited, retained) in cases)
        {
            var error = LaunchFailureFinalizer.Finalize(
                EtabsLaunchErrorCodes.StartTimeout,
                "ETABS did not become ready.",
                detail: null,
                innerException: null,
                cleanup,
                ProcessCreationEvidence.Created,
                LaunchFailureContext.Of("test", TimeSpan.Zero, null),
                TextWriter.Null);
            var (_, detail) = LaunchFailureFinalizer.SplitDetail(error.Message);
            Assert.True(exited == (bool)detail!["ownedExitConfirmed"]!, name);
            Assert.True(retained == (bool)detail["recordRetained"]!, name);
        }

        Assert.Equal(5, cases.Length);
    }

    // L1 for a boundary-(c) failure carries the session's stage and the exception identity.
    [Fact]
    public void TheSessionsL1LineNamesTheStageCodeAndExceptionIdentity()
    {
        var rig = NewRig(out var sessionLog);
        rig.L.Api.OnInitialize = () => throw new System.Runtime.InteropServices.COMException("RPC gone", unchecked((int)0x800706BA));

        var error = Assert.IsType<EtabsLaunchException>(Record.Exception(() => rig.Session.GetOrStartOwned()));

        var line = Assert.Single(L1Lines(sessionLog.ToString()));
        Assert.Equal(EtabsLaunchErrorCodes.ModelInitializationFailed, error.Code);
        Assert.StartsWith(
            "launch failed: code=ETABS_MODEL_INITIALIZATION_FAILED; stage=cSapModel.InitializeNewModel; msSinceStart=",
            line,
            StringComparison.Ordinal);
        Assert.Contains("; exceptionType=System.Runtime.InteropServices.COMException; hresult=0x800706BA; ", line, StringComparison.Ordinal);
    }

    private static ManagedEtabsLauncherOptions Quick(int forcedExitMs = 300) => new()
    {
        StartupDeadline = TimeSpan.FromMilliseconds(200),
        AttachPollInterval = TimeSpan.FromMilliseconds(10),
        ForcedExitTimeout = TimeSpan.FromMilliseconds(forcedExitMs),
        GracefulCleanupWait = TimeSpan.Zero
    };

    private static JsonObject DetailOf(LauncherRig rig, EtabsLaunchState state)
    {
        var (_, detail) = LaunchFailureFinalizer.SplitDetail(FailureOf(rig, state).Message);
        return Assert.IsType<JsonObject>(detail);
    }

    private static EtabsLaunchException FailureOf(LauncherRig rig, EtabsLaunchState state) =>
        Assert.IsType<EtabsLaunchException>(
            Task.Run(() => Record.Exception(() => rig.Launcher.Launch(state))).Within("the launch to fail"));

    private static void AssertUnconfirmedCleanupProse(string prose, string diagnostics)
    {
        foreach (var text in new[] { prose, Assert.Single(L1Lines(diagnostics)) })
        {
            Assert.Contains("cleanup=ProcessExitUnconfirmed", text, StringComparison.Ordinal);
            Assert.DoesNotContain("was ended", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("has stopped", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("retry", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("recordRetained=False", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static SessionRig NewRig(out StringWriter sessionLog, IEtabsExecutableResolver? resolver = null)
    {
        sessionLog = new StringWriter();
        return new SessionRig(new LauncherRig(resolver: resolver), diagnostics: sessionLog);
    }

    private static List<string> L1Lines(string log) => log
        .Split(Environment.NewLine)
        .Where(line => line.StartsWith("launch failed: ", StringComparison.Ordinal))
        .ToList();

    private static int CountOf(string text, string marker)
    {
        var count = 0;
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + marker.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
