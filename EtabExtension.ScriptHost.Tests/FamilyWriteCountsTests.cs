// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using System.Text.Json.Nodes;

namespace EtabExtension.ScriptHost.Tests;

public sealed class FamilyWriteCountsTests
{
    /// <summary>
    /// Examines 3 exported families and 5 writes (3 success, 1 failed, 1 threw).
    /// Mutations: "drop a family from the snapshot"; "count a failed call as success".
    /// </summary>
    [Fact]
    public void exported_families_separate_success_failed_and_uncertain_calls()
    {
        using var h = new RunHarness();
        var run = h.Run("""
            SapModel.PropFrame.SetRectangle("S", "M", 1, 1);
            SapModel.PropFrame.SetRectangle("T", "M", 1, 1);
            string n = "";
            SapModel.FrameObj.AddByCoord(0, 0, 0, 1, 0, 0, ref n);
            int version = 0;
            string[] fields = { "Name", "Ordinate", "LineType", "ID", "Angle", "X1", "Y1", "X2", "Y2" };
            string[] data = { "A", "NONZERO", "X (Cartesian)", "1", "", "", "", "", "" };
            SapModel.DatabaseTables.SetTableForEditingArray("Grid Definitions - Grid Lines", ref version, ref fields, 1, ref data);
            try { SapModel.FrameObj.SetSection("BOOM", "S"); } catch { }
            SapModel.FrameObj.Count();
            """, "frameSection", "frameObject", "tables", "grid");
        Assert.Equal(0, run.Exit);
        Assert.NotNull(run.Result);
        Assert.Equal("scripthost.result.v2", run.Result.Schema);
        var families = run.Result.Observed.FamiliesWritten;
        Assert.Equal(3, families.Count);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.FrameSection, 2, 0, 0), families[0]);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.FrameObject, 1, 0, 1), families[1]);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.Tables, 0, 1, 0), families[2]);
        Assert.Equal(5, families.Sum(f => f.Successful + f.Failed + f.Uncertain));
        Assert.Equal(5, run.Result.Observed.Calls.Write);
        Assert.Equal(3, families.Sum(f => f.Successful));
        Assert.Equal(1, families.Sum(f => f.Failed));
        Assert.Equal(1, families.Sum(f => f.Uncertain));
        Assert.Equal(3, JsonNode.Parse(run.ResultText!)!["observed"]!["familiesWritten"]!.AsArray().Count);
        Assert.Equal("scripthost.v2", Cli.Contract);
    }

    /// <summary>
    /// Examines 3 entered writes across 2 families, plus 1 read and 1 refused write.
    /// Mutation: accept late completion into a closed snapshot.
    /// </summary>
    [Fact]
    public void closed_snapshot_keeps_pending_and_thrown_writes_uncertain()
    {
        var gate = new RunGate();
        var sites = new[]
        {
            new CallSite(1, "cFrameObj.SetSection", 1, 1, ApiFamily.FrameObject, MemberAccess.Write, ReturnClass.CsiStatus, CallSiteKind.Plain),
            new CallSite(2, "cPropFrame.SetRectangle", 2, 1, ApiFamily.FrameSection, MemberAccess.Write, ReturnClass.CsiStatus, CallSiteKind.Plain),
            new CallSite(3, "cFrameObj.Count", 3, 1, ApiFamily.FrameObject, MemberAccess.Read, ReturnClass.Data, CallSiteKind.Plain),
        };
        var receipts = new Receipts(sites, TablePolicy.Committed, new HashSet<ApiFamily> { ApiFamily.FrameObject, ApiFamily.FrameSection }, 4, gate);
        var sink = (IObserveSink)receipts;
        sink.Status(sink.Enter(1), 0);
        var pending = sink.Enter(2);
        sink.Threw(sink.Enter(2), new InvalidOperationException("failed dispatch"));
        sink.Done(sink.Enter(3));
        Assert.Throws<EtabsCallRefusedException>(() => sink.Enter(1));
        ReceiptSnapshot? frozen = null;
        Assert.True(gate.Close(() => frozen = receipts.Snapshot()));
        Assert.NotNull(frozen);
        sink.Status(pending, 0); // completion arrives after closure
        Assert.Equal(2, frozen.FamiliesWritten.Count);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.FrameSection, 0, 0, 2), frozen.FamiliesWritten[0]);
        Assert.Equal(new FamilyWriteCounts(ApiFamily.FrameObject, 1, 0, 0), frozen.FamiliesWritten[1]);
        Assert.Equal(frozen.FamiliesWritten, receipts.Snapshot().FamiliesWritten);
        Assert.Equal(3, frozen.Calls.Write);
        Assert.Equal(1, frozen.Calls.Read);
        Assert.Equal(1, frozen.Calls.Refused);
        Assert.Equal(4, frozen.Calls.Entered);
        Assert.Equal(2, sites.Count(s => s.Access == MemberAccess.Write));
    }

    /// <summary>Examines 2 empty outcomes. Mutation: export reads as written families.</summary>
    [Fact]
    public void read_only_and_rejected_runs_export_no_written_families()
    {
        using var h = new RunHarness();
        var read = h.Run("SapModel.FrameObj.Count();", "frameObject");
        var rejected = h.Run("SapModel.SetPresentUnits_2(eForce.kip, eLength.ft, eTemperature.F);", "application");
        Assert.NotNull(read.Result);
        Assert.NotNull(rejected.Result);
        Assert.Empty(read.Result.Observed.FamiliesWritten);
        Assert.Empty(rejected.Result.Observed.FamiliesWritten);
        Assert.Equal(2, new[] { read, rejected }.Length);
    }
}
