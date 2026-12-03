using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;

/// <summary>Where and how one launch failed, for the stderr line L1 (cloud-licence card R10).</summary>
/// <param name="Stage">The launch step that was running when the failure happened.</param>
/// <param name="SinceStart">Monotonic time since the launch began.</param>
/// <param name="ExceptionType">The full type name of the underlying exception, or null when none.</param>
/// <param name="HResult">Its HRESULT, or null when none.</param>
public sealed record LaunchFailureContext(
    string Stage,
    TimeSpan SinceStart,
    string? ExceptionType,
    int? HResult)
{
    public static LaunchFailureContext Of(string stage, TimeSpan sinceStart, Exception? exception) => new(
        stage,
        sinceStart,
        exception is null ? null : exception.GetType().FullName ?? exception.GetType().Name,
        exception?.HResult);
}

/// <summary>
/// THE terminal-detail finalizer of a launch failure (cloud-licence card R9). Every launch
/// boundary - (a) preflight census and executable resolution, (b) the launcher's catch, (c)
/// the session's initialize / wrap / hidden-confirmation failures, (d) record-write and commit
/// failures, (e) aborted-while-launching - builds its failure here and nowhere else.
///
/// <para>The message ends with exactly one <c> detail={...}</c> object holding
/// <c>phase:"launch"</c>, <c>ownedExitConfirmed</c>, <c>recordRetained</c>, <c>ownedPid</c>
/// (number or null) and <c>processCreated</c>. Every fact is read from the ACTUAL cleanup
/// result of that boundary; an unknown cleanup is <c>ownedExitConfirmed:false</c> and
/// <c>recordRetained:true</c> (card C4), never a guess in the other direction. A null
/// <c>ownedPid</c> is never "not created": creation is its own explicit field.</para>
///
/// <para>Before the failure is returned, the evidence line L1 is written to the diagnostics
/// stream: <c>launch failed: code=..; stage=..; msSinceStart=..; exceptionType=..; hresult=..;
/// message</c>.</para>
/// </summary>
public static class LaunchFailureFinalizer
{
    /// <summary>The <c>detail.phase</c> of every launch failure.</summary>
    public const string Phase = StartBlockerPhases.Launch;

    /// <summary><c>detail.reason</c> of a launch-phase block on a licence/sign-in window (card R7).</summary>
    public const string ReasonLicenceSignIn = "licenceSignIn";

    /// <summary>The L1 bound on the message part of the line.</summary>
    public const int L1MessageLimit = 512;

    private static readonly JsonSerializerOptions DetailJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>The wire value of <paramref name="evidence"/>.</summary>
    public static string Wire(ProcessCreationEvidence evidence) => evidence switch
    {
        ProcessCreationEvidence.Created => "created",
        ProcessCreationEvidence.NotCreated => "notCreated",
        _ => "unknown"
    };

    /// <summary>
    /// Builds the one typed failure of a launch boundary and writes line L1. <paramref name="prose"/>
    /// must not contain a detail; <paramref name="detail"/> holds the code's own fields (for example
    /// a block's title and class) and is completed here.
    /// </summary>
    public static EtabsLaunchException Finalize(
        string code,
        string prose,
        JsonObject? detail,
        Exception? innerException,
        ManagedEtabsShutdownResult? cleanup,
        ProcessCreationEvidence creation,
        LaunchFailureContext context,
        TextWriter diagnostics)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var (cleanProse, embedded) = SplitDetail(prose ?? string.Empty);
        var facts = detail ?? embedded ?? new JsonObject();
        if (code == EtabsLaunchErrorCodes.StartBlocked)
        {
            facts["dismissed"] = false;
        }

        facts["phase"] = Phase;
        // Unknown cleanup = ownedExitConfirmed:false / recordRetained:true (card C4). An exit
        // that is not confirmed is unknown cleanup however the record looks now: a startup
        // worker that still holds the handle writes its record later.
        var exitConfirmed = cleanup?.Data.ProcessExitConfirmed ?? false;
        facts["ownedExitConfirmed"] = exitConfirmed;
        facts["recordRetained"] = !exitConfirmed || cleanup!.Data.RecordRetained;
        facts["ownedPid"] = cleanup?.Data.OwnedPid is { } pid ? JsonValue.Create(pid) : null;
        facts["processCreated"] = Wire(creation);

        WriteL1(diagnostics, code, cleanProse, context);
        return new EtabsLaunchException(
            code,
            cleanProse + EtabsTypedFailureCodes.DetailMarker + facts.ToJsonString(DetailJson),
            innerException)
        {
            Cleanup = cleanup
        };
    }

    /// <summary>
    /// Splits a message into its prose and its trailing <c> detail={json}</c> object. Text after
    /// the first complete object (a diagnostic appended later) stays with the prose.
    /// </summary>
    public static (string Prose, JsonObject? Detail) SplitDetail(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var marker = EtabsTypedFailureCodes.DetailMarker;
        var at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return (message, null);
        }

        var start = at + marker.Length;
        var depth = 0;
        var inString = false;
        for (var index = start; index < message.Length; index++)
        {
            var c = message[index];
            if (inString)
            {
                if (c == '\\')
                {
                    index++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && --depth == 0)
            {
                var json = message[start..(index + 1)];
                var rest = message[(index + 1)..];
                try
                {
                    return (message[..at] + rest, JsonNode.Parse(json) as JsonObject);
                }
                catch (JsonException)
                {
                    return (message[..at] + rest, null);
                }
            }
        }

        return (message[..at], null);
    }

    /// <summary>L1, exactly as the card writes it.</summary>
    private static void WriteL1(TextWriter diagnostics, string code, string prose, LaunchFailureContext context)
    {
        var hresult = context.HResult is { } value
            ? "0x" + unchecked((uint)value).ToString("X8", CultureInfo.InvariantCulture)
            : "none";
        var message = EtabsApiDiagnosticFormatter.Bounded(prose);
        if (message.Length > L1MessageLimit)
        {
            message = string.Concat(message.AsSpan(0, L1MessageLimit - 1), "…");
        }

        diagnostics.WriteLine(
            $"launch failed: code={code}; " +
            $"stage={EtabsApiDiagnosticFormatter.Bounded(context.Stage)}; " +
            $"msSinceStart={(long)context.SinceStart.TotalMilliseconds}; " +
            $"exceptionType={context.ExceptionType ?? "none"}; " +
            $"hresult={hresult}; " +
            message);
    }
}
