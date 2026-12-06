using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.CLI.Shared.Infrastructure.Etabs;
using Microsoft.Extensions.Configuration;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;

public interface IManagedEtabsLauncher
{
    /// <summary>
    /// Starts and attaches to one managed ETABS. <paramref name="state"/> is the session's
    /// shared view of this attempt: the launcher writes the provisional record and publishes
    /// the identity through it the instant <c>Process.Start</c> returns, so the watchdog
    /// watches this pid from then on and a concurrent shutdown can end the launch.
    /// </summary>
    IManagedEtabsApplication Launch(EtabsLaunchState state);
}

/// <summary>Timing of the managed start. Tests shorten it; production uses the defaults.</summary>
public sealed record ManagedEtabsLauncherOptions
{
    /// <summary>
    /// Total budget from before <c>Process.Start</c> to a committed attach (card W2). The
    /// session's own initialization after the launch is not part of it. Ruling LR2 of the
    /// cloud-licence card: THIS is the only place the number lives, so it can be raised (to
    /// 120 s) in one edit if a slow hand start is reported.
    /// </summary>
    public TimeSpan StartupDeadline { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a launch-phase startup blocker (a licence/auth window, or a known main window
    /// disabled behind another visible window) must be seen on EVERY poll before it is
    /// <c>ETABS_START_BLOCKED</c> (cloud-licence card R4). Monotonic; it restarts when the
    /// window clears. The sign-in view looks the same while "checking" as while "waiting for
    /// you", so only duration tells them apart.
    /// </summary>
    public TimeSpan LicenceGrace { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the main window and the attach are retried.</summary>
    public TimeSpan AttachPollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Bounded wait for our own handle to confirm exit after a kill.</summary>
    public TimeSpan ForcedExitTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the TERMINATOR (a shutdown, the supervisor or a failed start) waits for the
    /// startup worker's kill to be confirmed (review P3-F). It is one second longer than the
    /// worker's own <see cref="ForcedExitTimeout"/>, so a kill the worker confirms right at its
    /// limit is never reported unconfirmed by a terminator that gave up a moment earlier.
    /// </summary>
    public TimeSpan TerminatorExitTimeout => ForcedExitTimeout + ManagedEtabsLauncher.TerminatorMargin;

    /// <summary>Bounded wait after a raw <c>ApplicationExit</c> request before the kill.</summary>
    public TimeSpan GracefulCleanupWait { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Starts and takes exclusive ownership of one managed ETABS instance by CONSTRUCTION
/// (card v3): this daemon creates the process with <c>Process.Start</c>, the returned
/// handle is the only authority, and <c>cHelper.GetObjectProcess</c> attaches to that exact
/// pid once its main window exists (card Z1).
///
/// <para>There is no census-based attribution and no census-based kill. The census stays
/// only for classification and reporting (the preflight refusal). Whatever fails, only the
/// handle this launch created is ever killed, and a record is cleared only after that exit
/// is confirmed.</para>
///
/// <para>Sequence: preflight census (no external or ambiguous instance) →
/// <c>Process.Start</c> (handle into the slot) → identity from the handle → provisional
/// record → identity published → window guard armed → wait for the main window, failing
/// typed on a startup-blocking window → <c>GetObjectProcess(pid)</c> → hide → SapModel.
/// <c>cOAPI.ApplicationStart</c> is never called: the L5 live run proved the attached object
/// is already started and that the call returns -1.</para>
/// </summary>
public sealed class ManagedEtabsLauncher : IManagedEtabsLauncher
{
    public static readonly TimeSpan ForcedExitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The terminator's extra second over the worker's kill wait (review P3-F).</summary>
    public static readonly TimeSpan TerminatorMargin = TimeSpan.FromSeconds(1);

    /// <summary>The terminator's kill-confirmation wait: 11 s (review P3-F).</summary>
    public static readonly TimeSpan TerminatorExitTimeout = ForcedExitTimeout + TerminatorMargin;

    private static readonly JsonSerializerOptions DetailJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IProcessInspector _processes;
    private readonly IEtabsExecutableResolver _executableResolver;
    private readonly IEtabsRawApiFactory _apiFactory;
    private readonly IEtabsVersionProbe _versionProbe;
    private readonly TextWriter _diagnostics;
    private readonly IManagedEtabsWindowGuardFactory _windowGuards;
    private readonly IManagedEtabsClock _clock;
    private readonly IEtabsProcessSpawner _spawner;
    private readonly IEtabsStartupWindowSource _startupWindows;
    private readonly ManagedEtabsLauncherOptions _options;

    public ManagedEtabsLauncher(
        IProcessInspector processes,
        IConfiguration configuration) : this(
            processes,
            new EtabsExecutableResolver(configuration, new WindowsEtabsInstallDiscovery()),
            new EtabsRawApiFactory(),
            new FileEtabsVersionProbe(),
            Console.Error,
            WindowsManagedEtabsWindowGuardFactory.Instance,
            SystemManagedEtabsClock.Instance,
            new WindowsEtabsProcessSpawner(),
            PlatformWindows(),
            new ManagedEtabsLauncherOptions())
    {
    }

    public ManagedEtabsLauncher(
        IProcessInspector processes,
        IEtabsExecutableResolver executableResolver,
        IEtabsRawApiFactory apiFactory,
        IEtabsVersionProbe versionProbe,
        TextWriter diagnostics,
        IManagedEtabsWindowGuardFactory windowGuards,
        IManagedEtabsClock clock,
        IEtabsProcessSpawner spawner,
        IEtabsStartupWindowSource startupWindows,
        ManagedEtabsLauncherOptions options)
    {
        _processes = processes;
        _executableResolver = executableResolver;
        _apiFactory = apiFactory;
        _versionProbe = versionProbe;
        _diagnostics = diagnostics;
        _windowGuards = windowGuards;
        _clock = clock;
        _spawner = spawner;
        _startupWindows = startupWindows;
        _options = options;
    }

    private static Win32EtabsDialogWindowSource PlatformWindows() => OperatingSystem.IsWindows()
        ? new Win32EtabsDialogWindowSource()
        : throw new PlatformNotSupportedException("The ETABS launcher requires Windows.");

    public IManagedEtabsApplication Launch(EtabsLaunchState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // StartupDeadline starts BEFORE Process.Start (card W2).
        var startedAt = _clock.Timestamp;
        var progress = new LaunchProgress(new StartupWindowTrace(_diagnostics));
        string executablePath;
        TimeSpan remaining;
        try
        {
            progress.Stage = "preflight census";
            CaptureCrossCheckBaseline();
            progress.Stage = "executable resolution";
            executablePath = _executableResolver.Resolve();
            remaining = RequireStartupTimeBeforeSpawning(startedAt);
        }
        catch (Exception failure)
        {
            // Boundary (a), cloud-licence card R9: nothing was started, so this launch has no
            // process of its own; the record fact is what is on disk right now.
            throw FinalizedFailure(
                failure,
                EtabsLaunchState.Succeeded(null, forced: false, recordRetained: state.RecordPresent()),
                ProcessCreationEvidence.NotCreated,
                progress,
                startedAt,
                detail: null);
        }

        // The supervisor is a real-time timer, independent of the (possibly blocked) calling
        // thread: when the deadline passes it wins Terminating and kills OUR handle, which
        // is also what releases a COM call stuck on a half-initialised instance (card R3:
        // the readiness probe and the Hide run under it too). Preflight used part of the
        // same deadline, so the supervisor gets only the time still available.
        using var supervisor = new Timer(
            _ => ExpireStartup(state),
            null,
            remaining,
            Timeout.InfiniteTimeSpan);

        IEtabsRawApi? rawApi = null;
        IManagedEtabsWindowGuard? windowGuard = null;
        HandleLease? mine = null;
        try
        {
            progress.Stage = "Process.Start";
            var started = StartProcess(state, executablePath, startedAt);
            mine = started.Lease;
            var identity = started.Identity;

            // The process exists and is ours: hold its windows down from here.
            progress.Stage = "window guard";
            windowGuard = ActivateWindowGuard(new LeasedOwnedProcess(started.Lease, identity));
            windowGuard.MarkStage("cHelper.GetObjectProcess");

            // Attach, prove the object usable (R1), and have CSI hide it exactly once (R2) -
            // all inside the startup deadline, and never while a graced blocker is up (R5).
            rawApi = Attach(state, started, startedAt, progress);

            // Windows certifies AND the startup-consent interval closes, in one
            // indivisible step (CLI #24).
            progress.Stage = "window suppression certification";
            RequireWindowsSuppressed(windowGuard, "after cHelper.GetObjectProcess", () =>
            {
                RequireStillLaunching(state);
                var blocked = GracedBlockerPresent(state, identity.Pid, startedAt, progress);
                RequireStillLaunching(state);
                if (_clock.ElapsedSince(startedAt) >= _options.StartupDeadline)
                {
                    throw StartTimeout(state);
                }

                return blocked;
            });
            progress.Stage = "startup window check";
            AwaitNoStartupBlocker(state, identity.Pid, startedAt, progress);
            RequireStillLaunching(state);

            progress.Stage = "cOAPI.SapModel";
            RequireSapModel(rawApi);

            progress.Stage = "ETABS version";
            var version = ReadVersion(identity.ExecutablePath);
            var managed = new ManagedEtabsApplication(
                rawApi,
                identity,
                state.LaunchRecordId,
                started.Lease,
                windowGuard,
                new ManagedEtabsApiVersion(
                    version.MajorVersion,
                    ReadApiVersion(rawApi),
                    version.FullVersion));
            windowGuard = null; // the guard's lifetime moved to the managed application
            WriteReadinessTimes(progress);
            return managed;
        }
        catch (Exception failure)
        {
            windowGuard?.Dispose();

            // R8: only an object that PASSED the readiness probe is ever asked to exit. One that
            // failed the probe was dropped inside the loop and never reaches here.
            rawApi ??= progress.Usable;
            var timedOut = state.TimedOut
                || failure is EtabsLaunchException { Code: EtabsLaunchErrorCodes.StartTimeout };
            var cleanup = failure is EtabsLaunchException { Cleanup: not null } carried
                ? carried.Cleanup
                : CleanUpFailedStart(state, rawApi, timedOut);

            var code = timedOut
                ? (state.BlockerEvidence is not null
                    ? EtabsLaunchErrorCodes.StartBlocked
                    : EtabsLaunchErrorCodes.StartTimeout)
                : failure is EtabsLaunchException typed
                    ? typed.Code
                    : EtabsLaunchErrorCodes.LaunchFailed;
            var message = failure is EtabsLaunchException original
                ? StripCode(original)
                : failure.Message;

            // Card C4: the typed detail is ONE json object that runs to the end of the string,
            // and (card R9) every launch failure carries one, not only the start codes.
            var (prose, detail) = LaunchFailureFinalizer.SplitDetail(message);
            if (code == EtabsLaunchErrorCodes.StartBlocked)
            {
                detail = BlockedDetail(detail, state.BlockerEvidence);
            }

            if (cleanup is not { Success: true })
            {
                prose = EtabsApiDiagnosticFormatter.AppendTerminalFacts(
                    prose,
                    $"cleanup={cleanup?.Data.State}; " +
                    $"processExitConfirmed={cleanup?.Data.ProcessExitConfirmed}; " +
                    $"forced={cleanup?.Data.Forced}; " +
                    $"recordRetained={cleanup?.Data.RecordRetained}; " +
                    $"ownedPid={cleanup?.Data.OwnedPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}");
            }

            throw FinalizedFailure(
                failure,
                cleanup,
                state.ProcessCreation,
                progress,
                startedAt,
                detail,
                code,
                prose);
        }
        finally
        {
            mine?.Release();
        }
    }

    /// <summary>
    /// One launch failure through THE finalizer (card R9), with the exception identity for L1:
    /// a structured Hide failure first, then the cause the typed failure wraps, then the last
    /// not-ready failure the attach loop saw.
    /// </summary>
    private EtabsLaunchException FinalizedFailure(
        Exception failure,
        ManagedEtabsShutdownResult? cleanup,
        ProcessCreationEvidence creation,
        LaunchProgress progress,
        long startedAt,
        System.Text.Json.Nodes.JsonObject? detail,
        string? code = null,
        string? prose = null)
    {
        var cause = failure is EtabsLaunchException typed ? typed.InnerException : failure;
        var context = new LaunchFailureContext(
            progress.Stage,
            _clock.ElapsedSince(startedAt),
            progress.FailureType ?? TypeName(cause) ?? progress.LastFailure?.Type,
            progress.FailureHResult ?? cause?.HResult ?? progress.LastFailure?.HResult);
        return LaunchFailureFinalizer.Finalize(
            code ?? (failure is EtabsLaunchException known ? known.Code : EtabsLaunchErrorCodes.LaunchFailed),
            prose ?? (failure is EtabsLaunchException original ? StripCode(original) : failure.Message),
            detail,
            failure.InnerException ?? failure,
            cleanup,
            creation,
            context,
            _diagnostics);
    }

    private static string? TypeName(Exception? exception) =>
        exception is null ? null : exception.GetType().FullName ?? exception.GetType().Name;

    /// <summary>L3: the four readiness times of a launch that succeeded (card R10).</summary>
    private void WriteReadinessTimes(LaunchProgress progress) =>
        _diagnostics.WriteLine(
            "startup readiness: " +
            $"mainWindowMs={Ms(progress.MainWindowAt)}; " +
            $"attachMs={Ms(progress.AttachAt)}; " +
            $"sapModelMs={Ms(progress.SapModelAt)}; " +
            $"visibleMs={Ms(progress.VisibleAt)}");

    private static string Ms(TimeSpan? at) =>
        at is { } value ? ((long)value.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown";

    /// <summary>What one launch has learned so far: where it is, and what L1/L3 will report.</summary>
    private sealed class LaunchProgress(StartupWindowTrace trace)
    {
        public string Stage { get; set; } = "preflight census";

        public StartupWindowTrace Trace { get; } = trace;

        /// <summary>An object that passed the readiness probe and is held when a fatal Hide failed (R8).</summary>
        public IEtabsRawApi? Usable { get; set; }

        /// <summary>The structured identity of a FATAL Hide failure (LR1), for L1.</summary>
        public string? FailureType { get; set; }

        public int? FailureHResult { get; set; }

        /// <summary>The last "not attachable yet" failure the loop retried past.</summary>
        public LoopFailure? LastFailure { get; set; }

        /// <summary>When the current graced blocker was first seen; null while none is up.</summary>
        public long? GraceSince { get; set; }

        public TimeSpan? MainWindowAt { get; set; }

        public TimeSpan? AttachAt { get; set; }

        public TimeSpan? SapModelAt { get; set; }

        public TimeSpan? VisibleAt { get; set; }
    }

    /// <summary>A failure the attach loop retried past (R1, LR1), kept for the timeout message.</summary>
    private sealed record LoopFailure(string Diagnostic, string? Type, int? HResult, Exception? Exception)
    {
        public static LoopFailure From(string operation, Exception exception) => new(
            EtabsApiDiagnosticFormatter.Exception(operation, exception),
            TypeName(exception),
            exception.HResult,
            exception);
    }

    // ── start (card W2, X2, Y2) ─────────────────────────────────────────────

    private sealed record StartedProcess(
        ManagedProcessIdentity Identity,
        HandleLease Lease,
        ISpawnedEtabsProcess Process);

    private TimeSpan RequireStartupTimeBeforeSpawning(long startedAt)
    {
        var remaining = _options.StartupDeadline - _clock.ElapsedSince(startedAt);
        if (remaining <= TimeSpan.Zero)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.StartTimeout,
                "The ETABS startup deadline expired before Process.Start. This attempt created no process.");
        }

        return remaining;
    }

    private StartedProcess StartProcess(
        EtabsLaunchState state,
        string executablePath,
        long startedAt)
    {
        // The supervisor may have been armed with very little time left.
        _ = RequireStartupTimeBeforeSpawning(startedAt);
        state.MarkWorkerStarted();
        var worker = Task.Run(() => StartWorker(state, executablePath));
        var remaining = _options.StartupDeadline - _clock.ElapsedSince(startedAt);
        // WaitAny, not Wait: a faulted worker must surface its own typed exception below,
        // not an AggregateException.
        if (Task.WaitAny([worker], remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) < 0)
        {
            // Process.Start, the identity read or the provisional write is still running.
            // A late handle is the worker's to kill (Y2); a handle already in the slot is
            // taken and killed here.
            throw StartTimeout(state);
        }

        StartedProcess? started;
        try
        {
            started = worker.GetAwaiter().GetResult();
        }
        catch (EtabsLaunchException)
        {
            throw;
        }

        return started ?? throw AbortedOrTimedOut(state);
    }

    private StartedProcess? StartWorker(EtabsLaunchState state, string executablePath)
    {
        ISpawnedEtabsProcess process;
        try
        {
            process = _spawner.Start(executablePath);
        }
        catch (Exception ex) when (ex is not EtabsLaunchException)
        {
            state.MarkProcessNotCreated();
            state.ReportWorkerOutcome(EtabsLaunchState.WorkerOutcome.NoProcess);
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ProcessStartFailed,
                EtabsApiDiagnosticFormatter.InfrastructureException("Process.Start", ex),
                ex);
        }

        // Card R9: from here on this launch DID create a process, whether or not its pid is
        // ever read or published.
        state.MarkProcessCreated();
        var lease = new HandleLease(process);
        _ = lease.TryAcquire(); // the worker's own reference
        if (!state.TryStoreHandle(lease))
        {
            // CLOSED: a supervisor or shutdown already took the launch. This worker owns
            // the cleanup of the handle it just created, and publishes nothing.
            var confirmed = KillOwnHandle(lease);
            if (!confirmed)
            {
                // The kill is not confirmed: an unrecorded orphan must not be possible, so
                // the creation proof (the provisional record) is written now (card P2-1).
                try
                {
                    state.WriteProvisionalRecord(process.ReadIdentity());
                }
#pragma warning disable CA1031 // best effort: the unconfirmed outcome is reported either way
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _diagnostics.WriteLine(EtabsApiDiagnosticFormatter.InfrastructureException(
                        "ManagedEtabsSessionRecord.Write(provisional, late unconfirmed kill)",
                        ex));
                }
            }
            else
            {
                lease.ReleaseOwner();
            }

            lease.Release();
            state.ReportWorkerOutcome(confirmed
                ? EtabsLaunchState.WorkerOutcome.KilledConfirmed
                : EtabsLaunchState.WorkerOutcome.KillUnconfirmed);
            return null;
        }

        ManagedProcessIdentity identity;
        try
        {
            identity = process.ReadIdentity();
        }
        catch (Exception ex) when (ex is not EtabsLaunchException)
        {
            lease.Release();
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ProcessIdentityFailed,
                EtabsApiDiagnosticFormatter.InfrastructureException(
                    "Process identity from the Process.Start handle",
                    ex),
                ex);
        }

        if (state.Lifecycle != LaunchLifecycle.Launching)
        {
            lease.Release();
            return null;
        }

        try
        {
            state.WriteProvisionalRecord(identity);
        }
        catch (Exception ex) when (ex is not EtabsLaunchException)
        {
            lease.Release();
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.RecoveryRecordWriteFailed,
                EtabsApiDiagnosticFormatter.InfrastructureException(
                    "ManagedEtabsSessionRecord.Write(provisional)",
                    ex),
                ex);
        }

        if (state.Lifecycle != LaunchLifecycle.Launching)
        {
            // A late record write after the launch was taken: the terminator owns the kill,
            // and this record is cleared only once that exit is confirmed (card Y1).
            _ = lease.WaitForExit(_options.ForcedExitTimeout);
            _ = state.ClearRecordAfterConfirmedExit(lease);
            lease.Release();
            return null;
        }

        state.Publish(identity, lease);
        _diagnostics.WriteLine(
            $"ℹ ETABS process started and recorded (PID {identity.Pid}); attaching once its window exists.");
        return new StartedProcess(identity, lease, process);
    }

    private bool KillOwnHandle(HandleLease lease)
    {
        try
        {
            lease.Kill();
            return lease.WaitForExit(_options.ForcedExitTimeout) || lease.ExitConfirmed;
        }
#pragma warning disable CA1031 // an unconfirmed exit leaves nothing cleared and nothing guessed
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _diagnostics.WriteLine(EtabsApiDiagnosticFormatter.InfrastructureException(
                "Process.Kill(own late handle)",
                ex));
            return false;
        }
    }

    /// <summary>
    /// The supervisor's expiry (card W2, X2, Y3). A launch still Launching is taken; one in a
    /// short Committing window is given the bounded commit wait and then taken if stalled;
    /// one already Ready, or already ended, is left alone - it finished in time.
    /// </summary>
    internal void ExpireStartup(EtabsLaunchState state)
    {
        try
        {
            var current = state.Lifecycle;
            if (current is LaunchLifecycle.Ready or LaunchLifecycle.Ended or LaunchLifecycle.Terminating)
            {
                return;
            }

            if (current == LaunchLifecycle.Committing
                && state.WaitForCommitOrRelease(EtabsLaunchState.CommitWait))
            {
                return;
            }

            CaptureBlockerWithoutMainWindow(state);
            _diagnostics.WriteLine(
                $"⚠ {EtabsLaunchErrorCodes.StartTimeout}: the ETABS start did not commit within " +
                $"{_options.StartupDeadline.TotalSeconds:0.###}s; ending the process this attempt created.");
            _ = state.TerminateLaunch(
                _options.TerminatorExitTimeout,
                TimeSpan.Zero,
                timedOut: true);
        }
#pragma warning disable CA1031 // a timer callback must never throw
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _diagnostics.WriteLine(EtabsApiDiagnosticFormatter.InfrastructureException(
                "ManagedEtabsLauncher.ExpireStartup",
                ex));
        }
    }

    /// <summary>
    /// Before an expiry kills the process, remember a visible window of it that held the
    /// startup (card P3-B): after the kill the evidence is gone, and the engineer needs
    /// "sign in" rather than "timeout". A graced blocker still present when the deadline
    /// passes is exactly this case (cloud-licence card R4).
    /// </summary>
    private void CaptureBlockerWithoutMainWindow(EtabsLaunchState state)
    {
        if (state.BlockerEvidence is not null
            || state.Publication.Identity is not { } identity)
        {
            return;
        }

        try
        {
            // The same narrowed rule (card v2.5a A3): only a licence/auth window, or a disabled
            // known main window with another visible window, counts as what held the startup.
            var assessment = EtabsStartupBlockerRule.Assess(
                _startupWindows.VisibleTopLevelWindows(identity.Pid),
                state.MainWindow,
                main => _startupWindows.IsLiveWindowOf(main, identity.Pid),
                _startupWindows.IsWindowEnabled);
            if (assessment.Blocker is { } blocker)
            {
                state.RecordBlockerEvidence(StartupBlockerEvidence.Of(blocker));
            }
        }
#pragma warning disable CA1031 // evidence only: a failed scan changes nothing
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _diagnostics.WriteLine($"⚠ ETABS startup window scan at expiry failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The block-specific detail fields: title and class of the window that held the startup,
    /// never dismissed, and <c>reason: licenceSignIn</c> when it is a licence/sign-in window
    /// (card R7). The finalizer adds the launch facts.
    /// </summary>
    private static System.Text.Json.Nodes.JsonObject BlockedDetail(
        System.Text.Json.Nodes.JsonObject? existing,
        StartupBlockerEvidence? evidence)
    {
        var detail = existing ?? new System.Text.Json.Nodes.JsonObject();
        if (!detail.ContainsKey("title") && evidence is not null)
        {
            detail["title"] = EtabsApiDiagnosticFormatter.Bounded(evidence.Title);
            detail["class"] = EtabsApiDiagnosticFormatter.Bounded(evidence.ClassName);
        }

        detail["dismissed"] = false;
        if (evidence is { Licence: true } && !detail.ContainsKey("reason"))
        {
            detail["reason"] = LaunchFailureFinalizer.ReasonLicenceSignIn;
        }

        return detail;
    }

    private static EtabsLaunchException StartBlocked(StartupBlockerEvidence evidence)
    {
        var boundedTitle = EtabsApiDiagnosticFormatter.Bounded(evidence.Title);
        var boundedClass = EtabsApiDiagnosticFormatter.Bounded(evidence.ClassName);
        var detail = BlockedDetail(null, evidence).ToJsonString(DetailJson);
        return new EtabsLaunchException(
            EtabsLaunchErrorCodes.StartBlocked,
            $"ETABS is waiting on a window it cannot continue past: title='{boundedTitle}', " +
            $"class='{boundedClass}'. It was left alone and the process this attempt created was " +
            $"ended. The engineer must act (for example sign in to the ETABS licence).{EtabsTypedFailureCodes.DetailMarker}{detail}");
    }

    private EtabsLaunchException StartTimeout(EtabsLaunchState state)
    {
        CaptureBlockerWithoutMainWindow(state);
        _diagnostics.WriteLine(
            $"⚠ {EtabsLaunchErrorCodes.StartTimeout}: the ETABS start did not commit within " +
            $"{_options.StartupDeadline.TotalSeconds:0.###}s.");
        var cleanup = state.TerminateLaunch(
            _options.TerminatorExitTimeout,
            TimeSpan.Zero,
            timedOut: true);
        if (state.BlockerEvidence is { } evidence)
        {
            var blocked = StartBlocked(evidence);
            return new EtabsLaunchException(blocked.Code, StripCode(blocked))
            {
                Cleanup = cleanup
            };
        }

        return new EtabsLaunchException(
            EtabsLaunchErrorCodes.StartTimeout,
            "ETABS did not become ready within " +
            $"{_options.StartupDeadline.TotalSeconds:0.###}s of starting; the process this " +
            "attempt created was ended and nothing else was touched. Retry.")
        {
            Cleanup = cleanup
        };
    }

    private EtabsLaunchException AbortedOrTimedOut(EtabsLaunchState state) =>
        state.TimedOut
            ? StartTimeout(state)
            : new EtabsLaunchException(
                EtabsLaunchErrorCodes.LaunchAborted,
                "The ETABS launch was ended by a shutdown before it committed.")
            {
                Cleanup = state.TerminateLaunch(_options.TerminatorExitTimeout)
            };

    private void RequireStillLaunching(EtabsLaunchState state)
    {
        if (state.Lifecycle != LaunchLifecycle.Launching)
        {
            throw AbortedOrTimedOut(state);
        }
    }

    // ── attach, readiness, hide (card Z1, Z2; cloud-licence card R1-R5) ─────

    /// <summary>
    /// The attach loop, which ends only with an object that is attached, USABLE and hidden.
    ///
    /// <para>Per poll: no graced startup blocker is up (R4/R5: while one is, nothing is
    /// attached, probed or hidden); the main window exists (Z1); <c>GetObjectProcess(pid)</c>
    /// returns an object; the read-only readiness probe passes - <c>cOAPI.SapModel</c> is not
    /// null and <c>cOAPI.Visible()</c> returns (R1); the blocker assessment is repeated
    /// immediately before the Hide (R5); and <c>cOAPI.Hide()</c> completes (R2). An object that
    /// fails the probe is dropped - never asked to exit (R8) - and the loop retries inside the
    /// same deadline. A Hide that throws with the structured null-reference identity (ruling
    /// LR1) is "not ready yet" and goes back to the loop; every other Hide throw is fatal.</para>
    ///
    /// <para>Fences (R3): <see cref="RequireStillLaunching"/> runs after the attach (before the
    /// probe), after the probe, and after the Hide, so a late result after a terminator won is
    /// discarded (card V1.4). The probe and the Hide can block; the startup supervisor ends our
    /// own handle at the deadline, which releases them.</para>
    ///
    /// <para>KNOWN RESIDUAL (card P3-A): the COM calls run on the session STA thread because the
    /// RCW is apartment-bound, and the supervisor can only release a hung call by ending the
    /// process. If that process cannot be killed the STA stays inside the call: the launch never
    /// returns, the expiry is written to stderr, and the blocked-shutdown path takes over.</para>
    /// </summary>
    private IEtabsRawApi Attach(
        EtabsLaunchState state,
        StartedProcess started,
        long startedAt,
        LaunchProgress progress)
    {
        var pid = started.Identity.Pid;
        while (true)
        {
            RequireStillLaunching(state);
            if (_clock.ElapsedSince(startedAt) >= _options.StartupDeadline)
            {
                throw StartTimeoutWithFailure(state, progress.LastFailure);
            }

            if (started.Process.HasExited)
            {
                throw new EtabsLaunchException(
                    EtabsLaunchErrorCodes.ApiObjectCreationFailed,
                    $"The started ETABS process (pid={pid}) exited before it could be attached.");
            }

            // R4/R5: a licence/sign-in window, or a known main window disabled behind another
            // visible window, is NOT a blocker at first sight in the launch phase - but while
            // one is up, nothing is attached, probed or hidden. The main window is captured by
            // the rule, never from Process.MainWindowHandle (card v2.5a A3).
            progress.Stage = "startup window check";
            if (GracedBlockerPresent(state, pid, startedAt, progress))
            {
                _clock.Wait(_options.AttachPollInterval);
                continue;
            }

            // Z1: never attach to a half-initialised instance. Until the main window
            // exists, GetObjectProcess hands back an object whose OpenFile never returns.
            progress.Stage = "main window";
            if (started.Process.RefreshMainWindowHandle() == nint.Zero)
            {
                _clock.Wait(_options.AttachPollInterval);
                continue;
            }

            progress.MainWindowAt ??= _clock.ElapsedSince(startedAt);
            progress.Stage = "cHelper.GetObjectProcess";
            IEtabsRawApi? api;
            try
            {
                api = _apiFactory.TryAttach(pid);
            }
#pragma warning disable CA1031 // a not-yet-attachable instance is retried inside the deadline
            catch (Exception ex)
#pragma warning restore CA1031
            {
                progress.LastFailure = LoopFailure.From("cHelper.GetObjectProcess", ex);
                api = null;
            }

            if (api is null)
            {
                _clock.Wait(_options.AttachPollInterval);
                continue;
            }

            // R3 fence before the probe: a late attach result is DISCARDED - no probe, no
            // hide, no publish, no record write (card V1.4).
            RequireStillLaunching(state);
            var attachedAt = _clock.ElapsedSince(startedAt);

            progress.Stage = "readiness probe";
            var probe = Probe(api, startedAt);

            // R3 fence after the probe.
            RequireStillLaunching(state);
            if (probe.Failure is not null)
            {
                // "Not attachable yet": the object is dropped (never ApplicationExit, R1/R8).
                progress.LastFailure = probe.Failure;
                _clock.Wait(_options.AttachPollInterval);
                continue;
            }

            // R5: the blocker assessment is repeated immediately before the Hide.
            progress.Stage = "startup window check";
            if (GracedBlockerPresent(state, pid, startedAt, progress))
            {
                _clock.Wait(_options.AttachPollInterval);
                continue;
            }

            // R3 fence and the deadline, after that scan and immediately before the Hide: a
            // scan that outlived a terminator, or the deadline, never leads to a Hide.
            RequireStillLaunching(state);
            if (_clock.ElapsedSince(startedAt) >= _options.StartupDeadline)
            {
                throw StartTimeoutWithFailure(state, progress.LastFailure);
            }

            progress.Stage = ManagedEtabsVisibility.HideOperation;
            var outcome = AskCsiToHide(api);

            // R3 fence after the Hide: a late Hide after a terminator won is discarded.
            RequireStillLaunching(state);
            if (!outcome.Issued)
            {
                if (IsNotReadyYet(outcome))
                {
                    // Ruling LR1: the API object exists before its main form; the call did not
                    // happen, so retrying asks nothing twice.
                    progress.LastFailure = new LoopFailure(
                        outcome.Diagnostic ?? "cOAPI.Hide could not be issued.",
                        outcome.FailureType,
                        outcome.FailureHResult,
                        null);
                    _clock.Wait(_options.AttachPollInterval);
                    continue;
                }

                // Every other Hide throw is fatal (CLI #22). The object passed the probe, so
                // the failed start may ask it to exit before the kill (R8).
                progress.Usable = api;
                progress.FailureType = outcome.FailureType;
                progress.FailureHResult = outcome.FailureHResult;
                throw new EtabsLaunchException(
                    EtabsLaunchErrorCodes.HiddenStateNotEstablished,
                    EtabsApiDiagnosticFormatter.AppendTerminalFacts(
                        outcome.Diagnostic ?? "cOAPI.Hide could not be issued.",
                        "stage=after cHelper.GetObjectProcess; csiTransitionIssued=false"));
            }

            _diagnostics.WriteLine(outcome.Diagnostic is null
                ? $"ℹ cOAPI.Hide issued (returnCode={outcome.ReturnCode})."
                : $"ℹ cOAPI.Hide issued (returnCode={outcome.ReturnCode}); " +
                    $"Windows state is the authority. {outcome.Diagnostic}");
            progress.AttachAt = attachedAt;
            progress.SapModelAt = probe.SapModelAt;
            progress.VisibleAt = probe.VisibleAt;
            return api;
        }
    }

    /// <summary>
    /// Asks CSI to take the application it just attached to off screen. Called once per
    /// usable object; a non-zero return is recorded and the Windows census decides, and a throw
    /// is classified by the caller (ruling LR1). The only hide site of the launcher.
    /// </summary>
    private static ManagedEtabsVisibilityOutcome AskCsiToHide(IEtabsRawApi rawApi) =>
        ManagedEtabsVisibility.ApplyHidden(rawApi);

    /// <summary>
    /// The structured null-reference identity of ruling LR1: exception type
    /// <see cref="NullReferenceException"/>, or HRESULT 0x80004003 (E_POINTER). Read from the
    /// outcome's FIELDS, never from its text.
    /// </summary>
    internal static bool IsNotReadyYet(ManagedEtabsVisibilityOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return !outcome.Issued
            && (string.Equals(outcome.FailureType, typeof(NullReferenceException).FullName, StringComparison.Ordinal)
                || outcome.FailureHResult == EPointer);
    }

    /// <summary>E_POINTER.</summary>
    internal const int EPointer = unchecked((int)0x80004003);

    private sealed record ProbeResult(LoopFailure? Failure, TimeSpan? SapModelAt, TimeSpan? VisibleAt);

    /// <summary>
    /// R1, read-only: <c>cOAPI.SapModel</c> must not be null (a SapModel that throws counts as
    /// failed), and <c>cOAPI.Visible()</c> must return without throwing. Passing it does NOT
    /// prove the Hide is safe (R2 decides that).
    /// </summary>
    private ProbeResult Probe(IEtabsRawApi api, long startedAt)
    {
        try
        {
            if (!api.HasSapModel)
            {
                return new(
                    new LoopFailure("cOAPI.SapModel was null on the attached application object.", null, null, null),
                    null,
                    null);
            }
        }
#pragma warning disable CA1031 // a probe failure is "not attachable yet", retried in the deadline
        catch (Exception ex)
        {
            return new(LoopFailure.From("cOAPI.SapModel", ex), null, null);
        }

        var sapModelAt = _clock.ElapsedSince(startedAt);
        try
        {
            _ = api.Visible();
        }
        catch (Exception ex)
        {
            return new(LoopFailure.From(ManagedEtabsVisibility.ReadOperation, ex), sapModelAt, null);
        }
#pragma warning restore CA1031

        return new(null, sapModelAt, _clock.ElapsedSince(startedAt));
    }

    private EtabsLaunchException StartTimeoutWithFailure(EtabsLaunchState state, LoopFailure? lastFailure)
    {
        var timeout = StartTimeout(state);
        return lastFailure is null
            ? timeout
            : new EtabsLaunchException(
                timeout.Code,
                StripCode(timeout) + " Last failure: " + lastFailure.Diagnostic,
                lastFailure.Exception)
            {
                Cleanup = timeout.Cleanup
            };
    }

    /// <summary>
    /// One look at the owned pid's visible windows under the startup-blocker rule of card
    /// v2.5a A3, with the launch-phase grace of cloud-licence card R4. True while a graced
    /// blocker is up (the caller waits; nothing is attached, probed or hidden). The blocker
    /// becomes <c>ETABS_START_BLOCKED</c> once it was seen on every poll for
    /// <see cref="ManagedEtabsLauncherOptions.LicenceGrace"/>; a poll without it - or a scan that
    /// could not be taken - restarts the grace. Nothing is ever dismissed, clicked or hidden.
    /// The captured main window is kept in <paramref name="state"/>, and every change of the
    /// window set is traced (L2).
    /// </summary>
    private bool GracedBlockerPresent(
        EtabsLaunchState state,
        int pid,
        long startedAt,
        LaunchProgress progress)
    {
        StartupBlockerAssessment assessment;
        try
        {
            var visible = _startupWindows.VisibleTopLevelWindows(pid);
            progress.Trace.Observe(visible, _startupWindows.IsWindowEnabled, _clock.ElapsedSince(startedAt));
            assessment = EtabsStartupBlockerRule.Assess(
                visible,
                state.MainWindow,
                main => _startupWindows.IsLiveWindowOf(main, pid),
                _startupWindows.IsWindowEnabled);
        }
#pragma warning disable CA1031 // no evidence either way: the deadline still bounds the start (K4)
        catch (Exception ex)
#pragma warning restore CA1031
        {
            progress.Trace.ScanFailed(ex);
            progress.GraceSince = null;
            return false;
        }

        state.SetMainWindow(assessment.Main);
        if (assessment.Blocker is not { } blocker)
        {
            progress.GraceSince = null;
            return false;
        }

        progress.GraceSince ??= _clock.Timestamp;
        if (_clock.ElapsedSince(progress.GraceSince.Value) >= _options.LicenceGrace)
        {
            var evidence = StartupBlockerEvidence.Of(blocker);
            state.RecordBlockerEvidence(evidence);
            throw StartBlocked(evidence);
        }

        return true;
    }

    /// <summary>
    /// After the Hide: waits out a graced blocker without asking CSI for anything again, and
    /// fails it as the attach loop does - <c>ETABS_START_BLOCKED</c> after the grace, or at the
    /// deadline while it is present.
    /// </summary>
    private void AwaitNoStartupBlocker(
        EtabsLaunchState state,
        int pid,
        long startedAt,
        LaunchProgress progress)
    {
        while (GracedBlockerPresent(state, pid, startedAt, progress))
        {
            RequireStillLaunching(state);
            if (_clock.ElapsedSince(startedAt) >= _options.StartupDeadline)
            {
                throw StartTimeout(state);
            }

            _clock.Wait(_options.AttachPollInterval);
        }
    }

    // ── unchanged lifecycle steps ───────────────────────────────────────────

    /// <summary>
    /// Activates Windows-level observation of the exact owned process's windows, for the
    /// whole of the background life of the session it is about to create. Not defended
    /// against failure on purpose: an exception here fails the launch.
    /// </summary>
    private IManagedEtabsWindowGuard ActivateWindowGuard(LeasedOwnedProcess ownedProcess)
    {
        IManagedEtabsWindowGuard guard;
        try
        {
            guard = _windowGuards.Activate(ownedProcess);
        }
        catch (Exception exception) when (exception is not EtabsLaunchException)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.WindowSuppressionUnavailable,
                EtabsApiDiagnosticFormatter.InfrastructureException(
                    "IManagedEtabsWindowGuardFactory.Activate",
                    exception),
                exception);
        }

        _diagnostics.WriteLine(
            "ℹ ETABS window suppression armed for owned " +
            $"pid={ownedProcess.Identity.Pid} (released only by an explicit open-model).");
        return guard;
    }

    private void RequireWindowsSuppressed(
        IManagedEtabsWindowGuard guard,
        string stage,
        Func<bool> pauseForStartupBlocker)
    {
        var confirmation = guard.ConfirmSuppressedAndCloseConsentInterval(pauseForStartupBlocker);
        if (!confirmation.Confirmed)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.HiddenStateNotEstablished,
                EtabsApiDiagnosticFormatter.AppendTerminalFacts(
                    confirmation.Diagnostic
                        ?? "Managed ETABS window suppression could not be confirmed.",
                    $"stage={stage}"));
        }

        _diagnostics.WriteLine(
            $"✓ ETABS background UI suppression confirmed {stage} " +
            $"(observations={confirmation.Observations}, " +
            $"waitedMs={(long)confirmation.Waited.TotalMilliseconds}).");
    }

    private static void RequireSapModel(IEtabsRawApi rawApi)
    {
        bool available;
        try
        {
            available = rawApi.HasSapModel;
        }
        catch (Exception ex)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ApiModelUnavailable,
                EtabsApiDiagnosticFormatter.Exception("cOAPI.SapModel", ex),
                ex);
        }

        if (!available)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ApiModelUnavailable,
                "cOAPI.SapModel was unavailable on the attached application object.");
        }
    }

    private (int MajorVersion, string FullVersion) ReadVersion(string executablePath)
    {
        try
        {
            return _versionProbe.Read(executablePath);
        }
        catch (Exception ex)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ProcessIdentityFailed,
                EtabsApiDiagnosticFormatter.InfrastructureException(
                    "FileVersionInfo.GetVersionInfo(ETABS.exe)",
                    ex),
                ex);
        }
    }

    private double ReadApiVersion(IEtabsRawApi rawApi)
    {
        try
        {
            return rawApi.GetOapiVersionNumber();
        }
        catch (Exception ex)
        {
            _diagnostics.WriteLine(
                EtabsApiDiagnosticFormatter.Exception("cHelper.GetOAPIVersionNumber", ex));
            return 0;
        }
    }

    /// <summary>
    /// Classification and refusal only: an external or ambiguous ETABS already running means
    /// this start is refused. The census never decides what to terminate.
    /// </summary>
    private void CaptureCrossCheckBaseline()
    {
        EtabsProcessObservation observation;
        try
        {
            observation = _processes.ObserveEtabs();
        }
        catch (Exception ex)
        {
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ExternalOrAmbiguousInstance,
                $"Could not verify that ETABS is absent before launch: {ex.Message}",
                ex);
        }

        var nonSibling = observation.NonSibling;
        if (nonSibling.Count > 0 || observation.UnidentifiedCount > 0)
        {
            var pids = nonSibling
                .Select(identity => identity.Pid)
                .Distinct()
                .Order()
                .ToList();
            throw new EtabsLaunchException(
                EtabsLaunchErrorCodes.ExternalOrAmbiguousInstance,
                "Refusing to start managed ETABS because an external or ambiguous " +
                $"instance already exists: observedPids=[{string.Join(", ", pids)}], " +
                $"unidentifiedCount={observation.UnidentifiedCount}.");
        }
    }

    private static string StripCode(EtabsLaunchException failure)
    {
        var prefix = $"[{failure.Code}] ";
        return failure.Message.StartsWith(prefix, StringComparison.Ordinal)
            ? failure.Message[prefix.Length..]
            : failure.Message;
    }

    /// <summary>
    /// A failed start ends the launch through the shared state: our own handle only, the
    /// raw exit requested first when an object exists, the record cleared after a confirmed
    /// exit and otherwise retained.
    /// </summary>
    private ManagedEtabsShutdownResult? CleanUpFailedStart(
        EtabsLaunchState state,
        IEtabsRawApi? rawApi,
        bool timedOut)
    {
        var applicationExitReturnCode = RequestRawExit(rawApi);
        var graceful = applicationExitReturnCode == 0
            ? _options.GracefulCleanupWait
            : TimeSpan.Zero;
        var result = state.TerminateLaunch(_options.TerminatorExitTimeout, graceful, timedOut);
        if (result is null)
        {
            return null;
        }

        var reported = result with
        {
            Data = result.Data with { ApplicationExitReturnCode = applicationExitReturnCode }
        };
        if (!reported.Success)
        {
            _diagnostics.WriteLine(EtabsApiDiagnosticFormatter.AppendTerminalFacts(
                reported.Error ?? "Managed ETABS start failed and its process exit is unconfirmed.",
                $"code={reported.ErrorCode}; state={reported.Data.State}; forced={reported.Data.Forced}"));
        }

        return reported;
    }

    /// <summary>Requests the raw exit when an object exists; a missing object is not an error.</summary>
    private int? RequestRawExit(IEtabsRawApi? rawApi)
    {
        if (rawApi is null)
        {
            return null;
        }

        try
        {
            var returnCode = rawApi.ApplicationExit(false);
            if (returnCode != 0)
            {
                _diagnostics.WriteLine(
                    EtabsApiDiagnosticFormatter.ApiReturn("cOAPI.ApplicationExit(false)", returnCode));
            }

            return returnCode;
        }
        catch (Exception ex)
        {
            _diagnostics.WriteLine(
                EtabsApiDiagnosticFormatter.Exception("cOAPI.ApplicationExit(false)", ex));
            return null;
        }
    }
}
