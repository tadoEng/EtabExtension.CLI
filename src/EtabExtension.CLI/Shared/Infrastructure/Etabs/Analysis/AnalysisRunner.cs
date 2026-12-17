// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.CLI.Features.RunAnalysis.Models;
using EtabExtension.CLI.Shared.Common;
using EtabExtension.CLI.Shared.Infrastructure.Etabs.Unit;
using System.Diagnostics;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs.Analysis;

/// <summary>
/// One analysis run on an already-open model: establish the selection, run, then judge
/// the result against that selection.
///
/// <para>Shared by <c>run-analysis</c>, <c>analyze-and-extract</c> and <c>analyze-version</c>.
/// Analyze Version may request the saved run flags on its verified analysis copy.</para>
/// </summary>
internal static class AnalysisRunner
{
    internal static Result<RunAnalysisData> Run(
        IEtabsAnalysisApi api,
        string filePath,
        List<string>? cases,
        UnitInfo? units,
        bool modelFlags = false)
    {
        var requested = cases is { Count: > 0 } ? cases : null;

        ModelFlagCensus? savedFlags = null;
        Result<AnalysisRunSet> selection;
        try
        {
            if (modelFlags)
            {
                var census = AnalysisRunSelection.ReadModelFlags(api);
                savedFlags = census.Data;
                if (savedFlags is null)
                {
                    return Refuse(census.Error!);
                }

                if (savedFlags.Selected.Count == 0)
                {
                    return Refuse(AnalysisRunSelection.NoCasesMarkedRun);
                }
            }

            // A request this command will refuse must not cost anything first: ask the
            // read-only question before any earlier result is deleted (CLI #34 review).
            var precheck = AnalysisRunSelection.RefuseAbsentCases(api, requested);
            if (!precheck.Success)
            {
                return Refuse(precheck.Error!);
            }

            // CLI #34: clear earlier results so every case begins this run at status 1.
            var locked = api.GetModelIsLocked();
            if (locked && ClearEarlierResults(api) is { } clearError)
            {
                return Refuse(clearError);
            }

            selection = AnalysisRunSelection.Establish(api, requested, savedFlags, locked);
        }
#pragma warning disable CA1031 // preserve evidence after a CSI fault
        catch (Exception exception) when (modelFlags && exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return Refuse($"Preparing the analysis failed: {exception.Message}");
        }

        Result<RunAnalysisData> Refuse(string error) => Result.Fail<RunAnalysisData>(error) with
        {
            Data = modelFlags ? new RunAnalysisData
            {
                FilePath = filePath,
                Units = units,
                CaseSelection = savedFlags?.Refused() ?? CaseSelectionEvidence.Refused
            } : null
        };

        if (!selection.Success || selection.Data is null)
        {
            return Refuse(
                selection.Error ?? "The analysis run selection could not be established.");
        }

        var runSet = selection.Data;
        ReportSelection(runSet);

        Console.Error.WriteLine("ℹ Running analysis (this may take several minutes)...");
        var stopwatch = Stopwatch.StartNew();

        // RunAnalysis ALONE, as the CSI API documents it: "The analysis model is
        // automatically created as part of this function", and CreateAnalysisModel
        // "is not necessary ... before running an analysis" (Cardex, cAnalyze).
        // Calling CreateAnalysisModel first made ETABS 23.3 analyse NOTHING on a real
        // external model (a 16-storey concrete building, 2026-11-29): RunAnalysis returned 0 in 5.6 s
        // with 0 of 21 cases finished and no .LOG/.OUT written, while the same file
        // with RunAnalysis alone finished 21 of 21. The sample tower hid it.
        Result<AnalysisRunOutcome> evaluation;
        try
        {
            var analysisRet = api.RunAnalysis();
            stopwatch.Stop();
            if (analysisRet != 0)
            {
                return Unknown($"Analysis failed (ret={analysisRet})");
            }

            evaluation = AnalysisRunSelection.Evaluate(api, runSet);
        }
#pragma warning disable CA1031 // preserve the submitted selection after a CSI fault
        catch (Exception exception) when (modelFlags && exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            stopwatch.Stop();
            return Unknown($"The analysis outcome could not be read: {exception.Message}");
        }

        Result<RunAnalysisData> Unknown(string error) => Result.Fail<RunAnalysisData>(error) with
        {
            Data = Partial(filePath, requested, runSet, stopwatch, units)
        };
        if (evaluation.Data is null)
        {
            return Unknown(evaluation.Error ?? "The analysis outcome could not be read.");
        }

        var outcome = evaluation.Data;
        var data = new RunAnalysisData
        {
            FilePath = filePath,
            CasesRequested = requested,
            CaseCount = outcome.ModelCaseCount,
            FinishedCaseCount = outcome.ModelFinishedCaseCount,
            CasesRun = runSet.Cases,
            CasesRunFinishedCount = outcome.RunSetFinishedCount,
            CasesNotFinished = outcome.NotFinished,
            CaseSelection = outcome.CaseSelection,
            AnalysisTimeMs = stopwatch.ElapsedMilliseconds,
            Units = units
        };

        if (!evaluation.Success)
        {
            Console.Error.WriteLine($"✗ {evaluation.Error}");
            return Result.Fail<RunAnalysisData>(evaluation.Error!) with { Data = data };
        }

        Console.Error.WriteLine(
            $"✓ Analysis complete — {outcome.RunSetFinishedCount} of {runSet.Cases.Count} " +
            $"requested case(s) finished ({FormatDuration(stopwatch.Elapsed)})");

        // ── DO NOT call SaveFile() ────────────────────────────────────────────
        // ETABS writes analysis results to sidecar files (.Y*, .K_*, .msh) during
        // the run. Calling SaveFile() overwrites the .EDB from in-memory state and
        // deletes those sidecar files.
        Console.Error.WriteLine(
            "ℹ Results written to sidecar files — skipping SaveFile() to preserve them");

        return Result.Ok(data);
    }

    /// <summary>
    /// Makes a model that already holds results ready for a genuine re-run, or explains
    /// why it cannot be.
    ///
    /// <para><b>CLI #34.</b> ETABS locks a model when it analyses it, and an engineer's
    /// saved EDB is normally in that state. This used to be handled by UNLOCKING it
    /// (<c>SetModelIsLocked(false)</c>). Measured live on ETABS 23.3, driving the CSI API
    /// directly with no sidecar involved, on an analysed copy of the sanctioned model:
    /// the unlock shrinks the run-case census from 31 cases to 23 and resets the status
    /// report to 23 cases at "not run". The following <c>CreateAnalysisModel</c> (11.9 s)
    /// and <c>RunAnalysis</c> (6.1 s) both return 0, about 18 s together, having analysed
    /// nothing: every case stayed at status 1. The same model with its results DELETED
    /// instead (<c>DeleteResults(All)</c>) stays locked and keeps all 31 cases (the same
    /// 31 names before and after the delete). The identical <c>CreateAnalysisModel</c> +
    /// <c>RunAnalysis</c> then perform a full fresh analysis (160 s, 31 of 31 finished).</para>
    ///
    /// <para>Observed trigger, from one run of each variant: the unlock FOLLOWED BY
    /// <c>CreateAnalysisModel</c>. An unlock followed by <c>RunAnalysis</c> alone did run
    /// (155 s and 171 s). That is still not a usable repair: after the unlock the census
    /// reports 23 of the model's 31 cases, so the run set this command reports would
    /// misdescribe what was analysed. Evidence: <c>exp34</c> / <c>exp34b</c> on CLI #34.</para>
    ///
    /// <para>"Locked" is not proof that results exist: a model can be locked by hand. That
    /// case was measured too (<c>exp34c</c>): <c>DeleteResults(All)</c> returns 0 on a
    /// hand-locked model with no results and leaves it locked, so it never refuses a
    /// legitimate run.</para>
    ///
    /// <para>Deleting is also what makes the verdict honest. Leaving the results in place
    /// and simply re-running would let the previous analysis's status-4 cases answer for
    /// a run that may have done nothing. After a delete, every case starts at status 1,
    /// so only THIS run can mark it finished.</para>
    ///
    /// <para>A failed delete fails the request: the earlier results would still be there,
    /// and nothing could tell them apart from this run's.</para>
    /// </summary>
    private static string? ClearEarlierResults(IEtabsAnalysisApi api)
    {
        Console.Error.WriteLine(
            "ℹ The model holds results from an earlier analysis — deleting them so this run starts fresh");
        var ret = api.DeleteResults(string.Empty, all: true);
        return ret == 0
            ? null
            : $"cAnalyze.DeleteResults(All=True) failed (ret={ret}). The model's earlier analysis " +
              "results could not be cleared, so no analysis was run: its outcome could not be told " +
              "apart from the earlier one.";
    }

    private static void ReportSelection(AnalysisRunSet runSet)
    {
        Console.Error.WriteLine(runSet.IsAllCases
            ? $"ℹ Restored the all-cases run selection — running all {runSet.Cases.Count} case(s)"
            : $"ℹ Run selection established — running {runSet.Cases.Count} of " +
              $"{runSet.ModelCaseCount} case(s): {string.Join(", ", runSet.Cases)}");
    }

    /// <summary>
    /// The payload for a run that failed before its outcome could be read. It reports the
    /// selection that was established and nothing about results, because nothing about
    /// results is known.
    /// </summary>
    private static RunAnalysisData Partial(
        string filePath,
        List<string>? requested,
        AnalysisRunSet runSet,
        Stopwatch stopwatch,
        UnitInfo? units) => new()
        {
            FilePath = filePath,
            CasesRequested = requested,
            CaseCount = runSet.ModelCaseCount,
            CasesRun = runSet.Cases,
            CaseSelection = runSet.SavedFlags?.Submitted(),
            AnalysisTimeMs = stopwatch.ElapsedMilliseconds,
            Units = units
        };

    private static string FormatDuration(TimeSpan ts) =>
        ts.TotalMinutes >= 1
            ? $"{(int)ts.TotalMinutes}m {ts.Seconds}s"
            : $"{ts.TotalSeconds:F1}s";
}
