using EtabExtension.CLI.Features.AnalyzeVersion.Models;
using EtabExtension.CLI.Features.ExtractResults.Models;
using EtabExtension.CLI.Features.RunAnalysis.Models;
using EtabExtension.CLI.Features.SaveModel;
using EtabExtension.CLI.Shared.Common;
using EtabExtension.CLI.Shared.Infrastructure.Etabs;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Metadata;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Metrics;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Unit;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Analysis;
using System.Text.Json.Serialization;

namespace EtabExtension.CLI.Features.AnalyzeVersion;

public interface IAnalyzeVersionService
{
    /// <summary>
    /// The <c>analyze-version</c> body against an already-open, caller-owned model. Never
    /// starts, opens, saves or closes anything.
    /// </summary>
    Task<Result<AnalyzeVersionData>> AnalyzeOnApiAsync(
        IAnalyzeVersionApi api,
        AnalyzeVersionRequest request,
        IEtabsOperationProgress? progress = null);
}

/// <summary>
/// The daemon's <c>analyze-version</c> (analyze-version card M3, ten ordered steps):
///
/// <list type="number">
/// <item>the open document equals <c>expectedDocument</c> (no <c>OpenFile</c>);</item>
/// <item>checked <c>GetDatabaseUnits_2</c> = <c>database</c>;</item>
/// <item><c>database</c> must equal the host's <c>expectedUnits</c>, else nothing is analysed;</item>
/// <item><c>AnalysisRunner.Run</c> (no save);</item>
/// <item>checked <c>GetPresentUnits_2</c> = <c>presentBefore</c>;</item>
/// <item>equal: no set. Different: <c>checkOnly</c> refuses; <c>setAndRestore</c> ARMS the
/// restore obligation, THEN sets <c>database</c> and reads it back (AV-R2);</item>
/// <item>extract every selected table, metadata and metrics;</item>
/// <item><c>finally</c>, outside every cancellation check: restore <c>presentBefore</c> and verify
/// force, length AND temperature by a fresh read;</item>
/// <item>terminal success only after the verified restore.</item>
/// </list>
///
/// <para>No unit conversion happens here (card I-8): the tables simply come out in the units
/// ETABS presents, which this operation has verified equal the model's own.</para>
/// </summary>
public sealed class AnalyzeVersionService : IAnalyzeVersionService
{
    private static readonly JsonSerializerOptions DetailJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly ISavedFileStampReader _stamps;
    private readonly Func<string, string, FileIdentityResult> _compareIdentity;

    public AnalyzeVersionService(ISavedFileStampReader stamps)
        : this(stamps, WindowsFileIdentity.Compare)
    {
    }

    internal AnalyzeVersionService(
        ISavedFileStampReader stamps,
        Func<string, string, FileIdentityResult> compareIdentity)
    {
        _stamps = stamps;
        _compareIdentity = compareIdentity;
    }

    public async Task<Result<AnalyzeVersionData>> AnalyzeOnApiAsync(
        IAnalyzeVersionApi api,
        AnalyzeVersionRequest request,
        IEtabsOperationProgress? progress = null)
    {
        var valid = AnalyzeVersionRequestValidator.Validate(request, out var invalid);
        if (valid is null)
        {
            return Refusal(request?.CaseSelection, invalid!);
        }

        var modelFlags = request.CaseSelection == CaseSelectionEvidence.ModelFlags;
        var tables = ExtractionProfiles.Resolve(
            request.Tables ?? new TableSelections(),
            request.ExtractionProfile,
            ExtractionProfiles.Full);
        int plannedTables;
        try
        {
            plannedTables = api.CountPlannedTables(tables);
        }
#pragma warning disable CA1031 // preserve selection evidence for model-flags setup failures
        catch (Exception exception) when (modelFlags && exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return Refusal(request.CaseSelection, $"Planning extraction failed: {exception.Message}");
        }

        if (plannedTables == 0)
        {
            return Refusal(request.CaseSelection,
                "No tables selected - all TableSelections properties are null. " +
                "Set at least one table filter in the request.");
        }

        if (!modelFlags)
        {
            Directory.CreateDirectory(valid.OutputDir);
        }

        var run = new RunState(valid, tables, new RunMetricsBuilder("analyze-version", valid.FilePath, valid.OutputDir), progress);

        BodyOutcome? body = null;
        Exception? thrown = null;
        try
        {
            // No ConfigureAwait(false) here or in the body: the restore below is COM work and
            // must resume on the daemon's owning STA worker (AV-L4 item 1).
            if (modelFlags)
            {
                Directory.CreateDirectory(valid.OutputDir);
            }

            Console.Error.WriteLine($"ℹ analyze-version: {valid.FilePath}");
            body = await BodyAsync(api, run);
        }
#pragma warning disable CA1031 // every exit, cancellation included, must reach the restore below
        catch (Exception exception)
#pragma warning restore CA1031
        {
            thrown = exception;
        }
        finally
        {
            // Outside every cancellation check: no token is consulted, and this never goes
            // through the progress lane (whose steps honour a cancel request).
            run.Restore = run.Armed && run.PresentBefore is not null
                ? RestorePresentUnits(api, run.PresentBefore)
                : null;
        }

        if (run.Restore is { Verified: false } unverified)
        {
            // Keep the earlier failure structured inside the restore failure detail.
            object? prior = thrown is not null
                ? new { message = $"The operation had stopped on: {thrown.Message}" }
                : body?.Failure;
            return RenderFailure(Fail(
                AnalyzeVersionCodes.UnitsRestoreUnverified,
                "The present units could not be verified as restored; the ETABS instance must not be reused.",
                new { restored = unverified.Unknown ? "unknown" : (object)false, prior }), run.CaseSelection);
        }

        if (thrown is not null)
        {
            if (thrown is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(thrown).Throw();
            }

            return RenderFailure(new FailureDetail(null, $"ETABS COM error: {thrown.Message}"), run.CaseSelection);
        }

        if (body!.Failure is { } failure)
        {
            return RenderFailure(failure, run.CaseSelection);
        }

        // Terminal success is built only now, after the verified restore (M3 step 10).
        var data = body.Data!;
        return Result.Ok(run.Restore is { Verified: true } restored
            ? data with { Units = data.Units with { Restored = true, PresentAfter = restored.ReadBack! } }
            : data);
    }

    private async Task<BodyOutcome> BodyAsync(IAnalyzeVersionApi api, RunState run)
    {
        var valid = run.Valid;

        // 1. The open document is the expected one. No OpenFile, ever (card I-2).
        var documentRefusal = await Step(run, 1, "cSapModel.GetModelFilename",
            () => Task.FromResult(CheckDocument(api, valid)));
        if (documentRefusal is not null)
        {
            return BodyOutcome.Failed(documentRefusal);
        }

        // 2. The model's own units.
        var databaseRead = await Step(run, 2, "cSapModel.GetDatabaseUnits_2",
            () => Task.FromResult(CheckedUnits.Read(api.GetDatabaseUnits, "cSapModel.GetDatabaseUnits_2")));
        if (!databaseRead.Success || databaseRead.Data is null)
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.UnitsReadFailed, databaseRead.Error ?? "The database units could not be read."));
        }

        var database = databaseRead.Data;

        // 3. database vs the text's units, BEFORE any analysis: a disagreement costs
        // seconds, not an hour, and set/restore can never repair it.
        if (!database.SameForceAndLength(valid.ExpectedUnits))
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.ModelUnitsDisagree,
                "The model's ETABS database units differ from the version text's units; nothing was analysed.",
                new { database, text = valid.ExpectedUnits }));
        }

        // 4. Run the analysis on the verified open document.
        Result<RunAnalysisData> analysis;
        try
        {
            analysis = await Step(run, 3, "cSapModel.Analyze.RunAnalysis", async () =>
            {
                var selection = run.CaseSelection;
                if (selection is not null)
                {
                    run.CaseSelection = selection with
                    {
                        FailureKind = CaseSelectionEvidence.OutcomeUnknown,
                        Submitted = null,
                        CasesFinished = null,
                        CasesNotFinished = null
                    };
                }

                var result = await api.RunAnalysisAsync(valid.FilePath, valid.Request.Cases, ToUnitInfo(database), selection is not null);
                run.CaseSelection = result.Data?.CaseSelection ?? run.CaseSelection;
                return result;
            });
        }
#pragma warning disable CA1031 // a COM fault is an analysis failure; cancellation is rethrown
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.Failed,
                $"The analysis threw: {exception.Message}",
                run.CaseSelection is null ? new { caseCount = 0L, finishedCaseCount = 0L } : null));
        }

        if (!analysis.Success || analysis.Data is null)
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.Failed,
                analysis.Error ?? "Analysis failed",
                run.CaseSelection is null ? new
                {
                    caseCount = analysis.Data?.CaseCount ?? 0L,
                    finishedCaseCount = analysis.Data?.FinishedCaseCount ?? 0L
                } : null));
        }

        // 5-6. Present units: read, compare, (arm, set, read back), and the tables read.
        var gate = await Step(run, 4, "cSapModel.GetPresentUnits_2", () => Task.FromResult(UnitsGate(api, run, database)));
        if (gate.Failure is not null)
        {
            return BodyOutcome.Failed(gate.Failure);
        }

        var tablesUnits = gate.Tables!;

        // 7. Extraction, metadata, metrics.
        var extractionSw = Stopwatch.StartNew();
        Dictionary<string, TableExtractionOutcome> outcomes;
        try
        {
            outcomes = await Step(run, 5, "cDatabaseTables.GetTableForDisplayArray", async () =>
            {
                var state = api.ReadModelState();
                return await run.Metrics.MeasureAsync(
                    "extractTables",
                    () => api.ExtractTablesAsync(run.Tables, valid.OutputDir, state.IsAnalyzed, state.IsLocked));
            });
        }
#pragma warning disable CA1031 // a COM fault is an extraction failure; cancellation is rethrown
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.ExtractFailed, $"Table extraction failed: {exception.Message}"));
        }

        extractionSw.Stop();

        var snapshot = new UnitSnapshot
        {
            Original = ToUnitInfo(run.PresentBefore!),
            Active = ToUnitInfo(tablesUnits),
            WasChanged = run.Armed
        };

        ModelMetadata? metadata = null;
        string? metadataPath = null;
        try
        {
            metadata = await Step(run, 6, "cDatabaseTables.GetAllTables", () => run.Metrics.MeasureAsync(
                "collectMetadata", () => api.CollectMetadataAsync(valid.FilePath, snapshot)));
            metadataPath = string.IsNullOrWhiteSpace(valid.Request.MetadataOutputPath)
                ? Path.Combine(valid.OutputDir, "model-metadata.json")
                : valid.Request.MetadataOutputPath;
            var metadataJson = JsonSerializer.Serialize(metadata, AnalyzeAndExtract.AnalyzeAndExtractService.MetadataJsonOptions);
            await Step(run, 7, "write-operation-artifacts", async () =>
            {
                EnsureDirectoryOf(metadataPath);
                await run.Metrics.MeasureAsync("writeMetadata", () => File.WriteAllTextAsync(metadataPath, metadataJson));
                return true;
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // legacy parity: a metadata failure never fails the run
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Console.Error.WriteLine($"⚠ Metadata collection failed: {exception.Message}");
            metadata = null;
            metadataPath = null;
        }

        // 7b. The units the tables were produced in are checked once more, AFTER the reads: a
        // change during extraction would otherwise leave tables in the wrong units unnoticed.
        var afterRead = CheckedUnits.Read(api.GetPresentUnits, "cSapModel.GetPresentUnits_2 (after extraction)");
        if (!afterRead.Success || afterRead.Data is null)
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.UnitsReadFailed,
                afterRead.Error ?? "The present units could not be read after extraction."));
        }

        var presentAfterExtraction = afterRead.Data;
        if (!presentAfterExtraction.SameForceAndLength(tablesUnits))
        {
            return BodyOutcome.Failed(Fail(
                AnalyzeVersionCodes.UnitsMismatch,
                "ETABS's present units changed while the tables were being extracted; the tables cannot be trusted.",
                new { tables = tablesUnits, present = presentAfterExtraction }));
        }

        run.TotalStopwatch.Stop();
        var metrics = run.Metrics.Build(run.TotalStopwatch.ElapsedMilliseconds);
        var metricsPath = string.IsNullOrWhiteSpace(valid.Request.MetricsOutputPath)
            ? Path.Combine(valid.OutputDir, "run-metrics.json")
            : valid.Request.MetricsOutputPath;
        EnsureDirectoryOf(metricsPath);
        await File.WriteAllTextAsync(
            metricsPath,
            JsonSerializer.Serialize(metrics, AnalyzeAndExtract.AnalyzeAndExtractService.MetadataJsonOptions));

        var succeeded = outcomes.Values.Count(o => o.Success);
        var failed = outcomes.Values.Count(o => !o.Success);
        return BodyOutcome.Completed(new AnalyzeVersionData
        {
            FilePath = valid.FilePath,
            OutputDir = valid.OutputDir,
            CasesRequested = analysis.Data.CasesRequested,
            CaseSelection = run.CaseSelection,
            CaseCount = analysis.Data.CaseCount,
            FinishedCaseCount = analysis.Data.FinishedCaseCount,
            AnalysisTimeMs = analysis.Data.AnalysisTimeMs,
            Tables = outcomes,
            TotalRowCount = outcomes.Values.Sum(o => o.RowCount),
            SucceededCount = succeeded,
            FailedCount = failed,
            ExtractionTimeMs = extractionSw.ElapsedMilliseconds,
            Metadata = metadata,
            MetadataPath = metadataPath,
            Metrics = metrics,
            MetricsPath = metricsPath,
            Units = new AnalyzeVersionUnits
            {
                Database = database,
                Expected = valid.ExpectedUnits,
                PresentBefore = run.PresentBefore!,
                Tables = tablesUnits,
                PresentAfter = presentAfterExtraction,
                Changed = run.Armed,
                Restored = null,
                Policy = valid.SetAndRestore
                    ? AnalyzeVersionRequest.PolicySetAndRestore
                    : AnalyzeVersionRequest.PolicyCheckOnly
            },
            TotalElapsedMs = run.TotalStopwatch.ElapsedMilliseconds
        });
    }

    /// <summary>
    /// Steps 5-6. Reads <c>presentBefore</c>, compares it with the database units, and either
    /// leaves the units alone, refuses (<c>checkOnly</c>), or arms the restore obligation and
    /// only THEN calls the setter (AV-R2). Returns the <c>tables</c> read taken immediately
    /// before extraction.
    /// </summary>
    private static UnitsGateResult UnitsGate(IAnalyzeVersionApi api, RunState run, UnitBlock database)
    {
        var beforeRead = CheckedUnits.Read(api.GetPresentUnits, "cSapModel.GetPresentUnits_2");
        if (!beforeRead.Success || beforeRead.Data is null)
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsReadFailed, beforeRead.Error ?? "The present units could not be read."));
        }

        var before = beforeRead.Data;
        run.PresentBefore = before;

        if (before.SameForceAndLength(database))
        {
            return Fresh(api, database);
        }

        if (!run.Valid.SetAndRestore)
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsMismatch,
                "ETABS presents different units from the model's own and the policy is checkOnly; nothing was extracted.",
                new { database, present = before }));
        }

        // The obligation exists from HERE: a setter that changes the units and then throws or
        // fails to confirm still leaves ETABS in a state only the restore can repair.
        run.Armed = true;
        try
        {
            var code = api.SetPresentUnits(database.RawForce, database.RawLength, database.RawTemperature!.Value);
            if (code != 0)
            {
                return UnitsGateResult.Fail(Fail(
                    AnalyzeVersionCodes.UnitsSetFailed, $"cSapModel.SetPresentUnits_2 returned {code}."));
            }
        }
#pragma warning disable CA1031 // a COM fault in the setter is a failed set; the armed restore follows
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsSetFailed, $"cSapModel.SetPresentUnits_2 threw: {exception.Message}"));
        }

        var readBack = CheckedUnits.Read(api.GetPresentUnits, "cSapModel.GetPresentUnits_2 (read-back)");
        if (!readBack.Success || readBack.Data is null)
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsSetFailed,
                $"The set could not be read back: {readBack.Error}"));
        }

        if (!readBack.Data.SameAll(database))
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsSetFailed,
                "The read-back after the set differs from the database units.",
                new { database, present = readBack.Data }));
        }

        return UnitsGateResult.Ok(readBack.Data);
    }

    // No set was needed: the tables read is a FRESH read, never a cached one.
    private static UnitsGateResult Fresh(IAnalyzeVersionApi api, UnitBlock database)
    {
        var read = CheckedUnits.Read(api.GetPresentUnits, "cSapModel.GetPresentUnits_2");
        if (!read.Success || read.Data is null)
        {
            return UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsReadFailed, read.Error ?? "The present units could not be read."));
        }

        return read.Data.SameForceAndLength(database)
            ? UnitsGateResult.Ok(read.Data)
            : UnitsGateResult.Fail(Fail(
                AnalyzeVersionCodes.UnitsMismatch,
                "ETABS presents different units from the model's own immediately before extraction.",
                new { database, present = read.Data }));
    }

    /// <summary>
    /// Sets <paramref name="target"/> (the present units found before the analysis) and
    /// verifies it by a fresh read of force, length AND temperature. Verified only when the
    /// setter returned 0 AND the read-back equals the target. A throw, or a read-back that
    /// cannot be read, is "unknown"; a difference (temperature alone counts) is "false".
    /// </summary>
    private static RestoreOutcome RestorePresentUnits(IAnalyzeVersionApi api, UnitBlock target)
    {
        var setterThrew = false;
        var setterCode = 0;
        try
        {
            setterCode = api.SetPresentUnits(target.RawForce, target.RawLength, target.RawTemperature!.Value);
        }
#pragma warning disable CA1031 // the restore must always get to its verification
        catch (Exception)
#pragma warning restore CA1031
        {
            setterThrew = true;
        }

        var read = CheckedUnits.Read(api.GetPresentUnits, "cSapModel.GetPresentUnits_2 (restore read-back)");
        if (!read.Success || read.Data is null)
        {
            return RestoreOutcome.NotVerified(unknown: true, null);
        }

        if (!read.Data.SameAll(target))
        {
            return RestoreOutcome.NotVerified(unknown: false, read.Data);
        }

        if (setterThrew)
        {
            return RestoreOutcome.NotVerified(unknown: true, read.Data);
        }

        return setterCode == 0
            ? RestoreOutcome.Ok(read.Data)
            : RestoreOutcome.NotVerified(unknown: false, read.Data);
    }

    private FailureDetail? CheckDocument(IAnalyzeVersionApi api, ValidAnalyzeVersionRequest valid)
    {
        string expectedFull;
        try
        {
            expectedFull = Path.GetFullPath(valid.ExpectedPath);
        }
#pragma warning disable CA1031 // an unusable path is a document mismatch
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fail(AnalyzeVersionCodes.DocumentMismatch, $"The expected document path is unusable: {exception.Message}");
        }

        string? reported;
        try
        {
            reported = api.GetModelFilename();
        }
#pragma warning disable CA1031 // an unreadable document is a document mismatch
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fail(AnalyzeVersionCodes.DocumentMismatch, $"The open document could not be read: {exception.Message}");
        }

        if (SaveModelService.ValidateOpenModelIs(reported, expectedFull, _compareIdentity) is not null)
        {
            return Fail(
                AnalyzeVersionCodes.DocumentMismatch,
                $"ETABS has '{EtabsCurrentModelPath.Describe(reported)}' open, not '{expectedFull}'; nothing was analysed.");
        }

        var found = _stamps.Read(expectedFull)?.FileId;
        if (!string.Equals(found, valid.ExpectedFileId, StringComparison.Ordinal))
        {
            return Fail(
                AnalyzeVersionCodes.DocumentMismatch,
                $"The expected document's file id differs (expected '{valid.ExpectedFileId}', found '{found ?? "none"}'); nothing was analysed.");
        }

        return null;
    }

    private static UnitInfo ToUnitInfo(UnitBlock block)
    {
        var us = block.Force is "kip" or "lb";
        return new UnitInfo
        {
            Force = block.Force,
            Length = block.Length,
            Temperature = block.Temperature ?? string.Empty,
            IsUs = us,
            IsMetric = !us,
            RawForce = block.RawForce,
            RawLength = block.RawLength,
            RawTemperature = block.RawTemperature ?? 0
        };
    }

    private static void EnsureDirectoryOf(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static Task<T> Step<T>(RunState run, int index, string csiOperation, Func<Task<T>> action) =>
        run.Progress is null ? action() : run.Progress.RunStepAsync(index, TotalSteps, csiOperation, action);

    private static FailureDetail Fail(string code, string prose, object? detail = null) =>
        new(code, prose, detail);

    internal static Result<AnalyzeVersionData> Refusal(string? mode, string error) =>
        RenderFailure(new FailureDetail(null, error),
            mode is null ? null : CaseSelectionEvidence.Refused with { Mode = mode });

    private static Result<AnalyzeVersionData> RenderFailure(FailureDetail failure, CaseSelectionEvidence? selection)
    {
        var message = failure.Code is null ? failure.Message : $"[{failure.Code}] {failure.Message}";
        object? detail = failure.Detail;
        if (selection is not null)
        {
            var payload = detail is null ? new JsonObject() : JsonSerializer.SerializeToNode(detail, DetailJson)!.AsObject();
            var evidence = selection with
            {
                FailureKind = selection.FailureKind ?? CaseSelectionEvidence.PostRunCheckFailed
            };
            payload["caseSelection"] = JsonSerializer.SerializeToNode(evidence, DetailJson);
            detail = payload;

            // Escape delimiter-shaped prose for existing wire readers. Exact names are in the JSON.
            message = message.Replace(" detail=", @" detail\u003d", StringComparison.Ordinal);
        }

        return Result.Fail<AnalyzeVersionData>(detail is null
            ? message
            : $"{message} detail={JsonSerializer.Serialize(detail, DetailJson)}");
    }

    private sealed record FailureDetail(string? Code, string Message, object? Detail = null);

    private sealed record BodyOutcome(AnalyzeVersionData? Data, FailureDetail? Failure)
    {
        public static BodyOutcome Completed(AnalyzeVersionData data) => new(data, null);
        public static BodyOutcome Failed(FailureDetail failure) => new(null, failure);
    }

    private const int TotalSteps = 7;

    private sealed class RunState(
        ValidAnalyzeVersionRequest valid,
        TableSelections tables,
        RunMetricsBuilder metrics,
        IEtabsOperationProgress? progress)
    {
        public ValidAnalyzeVersionRequest Valid { get; } = valid;
        public TableSelections Tables { get; } = tables;
        public RunMetricsBuilder Metrics { get; } = metrics;
        public IEtabsOperationProgress? Progress { get; } = progress;
        public Stopwatch TotalStopwatch { get; } = Stopwatch.StartNew();
        public UnitBlock? PresentBefore { get; set; }
        public CaseSelectionEvidence? CaseSelection { get; set; } =
            valid.Request.CaseSelection == CaseSelectionEvidence.ModelFlags ? CaseSelectionEvidence.Refused : null;

        /// <summary>True from before the setter is called until the operation ends.</summary>
        public bool Armed { get; set; }

        public RestoreOutcome? Restore { get; set; }
    }

    private readonly record struct UnitsGateResult(FailureDetail? Failure, UnitBlock? Tables)
    {
        public static UnitsGateResult Fail(FailureDetail failure) => new(failure, null);
        public static UnitsGateResult Ok(UnitBlock tables) => new(null, tables);
    }

    private sealed record RestoreOutcome(bool Verified, bool Unknown, UnitBlock? ReadBack)
    {
        public static RestoreOutcome Ok(UnitBlock readBack) => new(true, false, readBack);
        public static RestoreOutcome NotVerified(bool unknown, UnitBlock? readBack) => new(false, unknown, readBack);
    }
}
