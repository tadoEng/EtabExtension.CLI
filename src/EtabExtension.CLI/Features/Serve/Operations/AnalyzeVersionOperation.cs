using System.Text.Json;
using EtabExtension.CLI.Features.AnalyzeVersion;
using EtabExtension.CLI.Features.AnalyzeVersion.Models;
using EtabExtension.CLI.Features.GetStatus;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Analysis;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Session;

namespace EtabExtension.CLI.Features.Serve.Operations;

/// <summary>
/// <c>analyze-version</c>: a NEW operation kind next to <c>analyze-and-extract</c>, which stays
/// exactly as it is (card A6). It never starts ETABS, never opens a file and never saves.
/// </summary>
public sealed class AnalyzeVersionOperation(
    IEtabsSession session,
    IAnalyzeVersionService analyze,
    IAnalyzeVersionApiFactory apiFactory,
    IGetStatusService status,
    ICachedSessionStatus cachedStatus) : IOperationDefinition
{
    public string Kind => "analyze-version";
    public TimeSpan OperationBudget => TimeSpan.FromMinutes(60);
    public TimeSpan StepBudget => TimeSpan.FromMinutes(15);

    public async Task<object> ExecuteAsync(JsonElement payload, OperationExecutionContext context)
    {
        // Everything that can be refused without ETABS is refused first: zero COM calls and
        // zero session touches for a request with no units, policy or document.
        // JSON object enumeration preserves duplicate keys. Match the deserializer's
        // case-insensitive property binding before it can collapse them into a single value.
        var modes = payload.ValueKind == JsonValueKind.Object
            ? payload.EnumerateObject()
                .Where(property => property.Name.Equals("caseSelection", StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray()
            : [];
        if (modes.Length > 1)
        {
            return AnalyzeVersionService.Refusal(CaseSelectionEvidence.ModelFlags,
                "Invalid analyze-version request: caseSelection appears more than once.");
        }

        string? mode = null;
        if (modes.Length == 1)
        {
            if (modes[0].Value.ValueKind != JsonValueKind.String)
            {
                return AnalyzeVersionService.Refusal(CaseSelectionEvidence.ModelFlags,
                    "Invalid analyze-version request: caseSelection must be a string.");
            }

            mode = modes[0].Value.GetString();
        }

        AnalyzeVersionRequest? request;
        try
        {
            request = payload.Deserialize<AnalyzeVersionRequest>(ServeJson.Options);
        }
        catch (JsonException exception)
        {
            return AnalyzeVersionService.Refusal(mode,
                $"Invalid analyze-version request: the payload could not be read ({exception.Message}).");
        }

        var valid = AnalyzeVersionRequestValidator.Validate(request, out var invalid);
        if (valid is null)
        {
            return AnalyzeVersionService.Refusal(request?.CaseSelection, invalid!);
        }

        // A visible instance belongs to the user (card A1): refused here, before any COM call
        // and whatever the policy, so the daemon enforces it rather than trusting the host.
        if (session.IsUserVisible)
        {
            return AnalyzeVersionService.Refusal(request!.CaseSelection,
                "Invalid analyze-version request: the ETABS instance is visible to the user; " +
                "analyze-version only runs against a hidden, daemon-owned instance.");
        }

        if (!File.Exists(valid.FilePath))
        {
            return AnalyzeVersionService.Refusal(request!.CaseSelection, $"File not found: {valid.FilePath}");
        }

        // The instance must already be running: this operation never cold-starts ETABS.
        if (!session.IsStarted)
        {
            return AnalyzeVersionService.Refusal(request!.CaseSelection,
                $"[{AnalyzeVersionCodes.NotStarted}] No managed ETABS session is running; analyze-version never starts one.");
        }

        EtabSharp.Core.ETABSApplication app;
        try
        {
            app = session.GetOrStart();
        }
#pragma warning disable CA1031 // preserve selection evidence if setup fails before analysis
        catch (Exception exception) when (mode == CaseSelectionEvidence.ModelFlags
            && exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return AnalyzeVersionService.Refusal(mode, $"Preparing Analyze Version failed: {exception.Message}");
        }

        UpdateCachedStatus(app);
        try
        {
            IAnalyzeVersionApi api;
            try
            {
                api = apiFactory.Create(app);
            }
#pragma warning disable CA1031 // the analysis has not been dispatched
            catch (Exception exception) when (mode == CaseSelectionEvidence.ModelFlags
                && exception is not OperationCanceledException)
#pragma warning restore CA1031
            {
                return AnalyzeVersionService.Refusal(mode, $"Creating the Analyze Version adapter failed: {exception.Message}");
            }

            return await analyze.AnalyzeOnApiAsync(api, request!, context);
        }
        finally
        {
            UpdateCachedStatus(app);
        }
    }

    private void UpdateCachedStatus(EtabSharp.Core.ETABSApplication app)
    {
        try
        {
            cachedStatus.Update(status.GetStatusOnApp(app, session.ProcessId));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"⚠ Could not refresh cached daemon status: {ex.Message}");
        }
    }
}
