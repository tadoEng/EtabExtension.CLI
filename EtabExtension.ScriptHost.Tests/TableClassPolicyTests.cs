// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;

namespace EtabExtension.ScriptHost.Tests;

public sealed class TableClassPolicyTests
{
    private const string Definition = "Material Properties - General";
    private const string Assignment = "Frame Loads Assignments - Distributed";
    private const string Releases = "Frame Assignments - Releases and Partial Fixity";
    private const string EdgeReleases = "Area Assignments - Edge Releases";
    private const string FrameInsertion = "Frame Assignments - Insertion Point";
    private const string AreaInsertion = "Area Assignments - Insertion Point";
    private const string Notional = "Load Pattern Definitions - Auto Notional Loads";
    private const string Setter = "cDatabaseTables.SetTableForEditingArray";
    private const string Apply = "cDatabaseTables.ApplyEditedTables";
    private const string TrustedRead = "cDatabaseTables.GetTableForEditingArray";
    private static readonly string[] DefinitionFields = ["Material", "Type", "SymType", "GUID", "Grade"];
    private static readonly string[] DefinedRow = ["STEEL", "Steel", "Isotropic", "material-guid", "A36"];
    private static readonly string[] AssignmentFields =
        ["Story", "UniqueName", "LoadPattern", "Dir", "GUID", "Label", "LoadType", "DistType", "RelDistA", "RelDistB", "AbsDistA", "AbsDistB", "ForceA"];
    private static readonly string[] AssignedRow =
        ["LEVEL1", "42", "LIVE", "Gravity", "load-guid", "B1", "Force", "Relative", "0", "1", "", "", "5"];
    private static readonly string[] EdgeFields = ["Story", "Label", "UniqueName", "EdgeNumber", "PointLabels",
        "RInShear", "RDirForce", "ROutShear", "RBending", "RTwisting", "SInShear", "SDirForce", "SOutShear", "SBending", "STwisting"];
    private static readonly string[] EdgeRow = ["LEVEL1", "A1", "42", "1", "P1 P2",
        "No", "No", "No", "No", "No", "0", "0", "0", "0", "0"];
    private static readonly string[] FrameInsertionFields = ["Story", "Label", "UniqueName", "CardinalPt", "Mirror2",
        "Mirror3", "OffsetCSys", "XI", "YI", "ZI", "XJ", "YJ", "ZJ", "NoTransform"];
    private static readonly string[] FrameInsertionRow = ["LEVEL1", "B1", "42", "10", "No", "No", "Local",
        "0", "0", "0", "0", "0", "0", "No"];
    private static readonly string[] AreaInsertionFields = ["Story", "Label", "UniqueName", "CardinalPt", "CoordSys",
        "PointNumber", "PointLabel", "PointName", "Offset1", "Offset2", "Offset3", "Transform"];
    private static readonly string[] AreaInsertionRow = ["LEVEL1", "A1", "42", "Middle", "Local",
        "1", "P1", "101", "0", "0", "0", "No"];

    [Theory]
    [InlineData(TableClass.Definitions, 286, 3733)]
    [InlineData(TableClass.Assignments, 84, 1153)]
    [InlineData(TableClass.Other, 71, 1198)]
    [InlineData(TableClass.GridLines, 1, 3)]
    [InlineData(TableClass.UniformLoadSetAssignments, 1, 0)]
    public void inventory_counts_are_pinned_by_class(TableClass tableClass, int keys, int fields)
    {
        var rows = TablePolicy.Committed.Rows.Where(row => row.TableClass == tableClass).ToArray();
        Assert.Equal(keys, rows.Length);
        Assert.Equal(fields, rows.Sum(row => row.Fields.Count));
    }

    [Fact]
    public void closed_inventory_count_is_pinned() => Assert.Equal(569, TablePolicy.Committed.ClosedKeyCount);

    [Fact]
    public void existing_definition_accepts_a_new_value_field()
    {
        var row = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Definition));
        Assert.Equal(TableClass.Definitions, row.TableClass);
        Assert.Equal(ApiFamily.Material, row.Family);
        Assert.Contains("Grade", row.Fields);
        var run = Run(Definition, "material", DefinitionFields, DefinedRow, [.. DefinedRow[..^1], "A50"], 1);
        AssertApplied(run);
    }

    [Fact]
    public void existing_assignment_projects_read_only_columns_out_of_the_setter()
    {
        var row = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Assignment));
        Assert.Equal(TableClass.Assignments, row.TableClass);
        Assert.DoesNotContain("Story", row.IdentityFields);
        Assert.Contains("Story", row.ReadOnlyFields);
        var run = Run(Assignment, "frameObject", AssignmentFields, AssignedRow, [.. AssignedRow[..^1], "7"], 1);
        AssertApplied(run);
        var dispatch = Assert.Single(run.Trace.Snapshot().Items, item => item.StartsWith($"call:{Setter}", StringComparison.Ordinal));
        Assert.StartsWith($"call:{Setter}({Assignment},0,[UniqueName;LoadPattern;Dir;LoadType;DistType;RelDistA;RelDistB;AbsDistA;AbsDistB;ForceA],1,[42;LIVE;Gravity;Force;Relative;0;1;;;7])", dispatch, StringComparison.Ordinal);
        Assert.Equal(10, Assert.Single(run.Receipts!.TableEdits).FieldCount);
        Assert.Contains("script arrays: 13/13", run.Log.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "LEVEL2", "Story")]
    [InlineData(1, "43", "UniqueName")]
    [InlineData(2, "DEAD", "LoadPattern")]
    [InlineData(3, "Global X", "Dir")]
    [InlineData(4, "other-guid", "GUID")]
    public void assignment_refusal_reports_the_changed_field_and_object(int column, string value, string field)
    {
        var data = AssignedRow.ToArray();
        data[column] = value;
        var run = Run(Assignment, "frameObject", AssignmentFields, AssignedRow, data, 1);
        AssertRefused(run, TableGuardReason.RowIdentityChanged, $"{field} (UniqueName=42)");
    }

    [Fact]
    public void adding_a_definition_row_is_admitted() => AssertApplied(
        Run(Definition, "material", DefinitionFields, DefinedRow, [.. DefinedRow, "NEW", "Steel", "Isotropic", "", "A50"], 2));

    [Fact]
    public void removing_an_assignment_row_is_refused() => AssertRefused(
        Run(Assignment, "frameObject", AssignmentFields, AssignedRow, [], 0),
        TableGuardReason.RowIdentityChanged, "UniqueName (UniqueName=42)");

    [Fact]
    public void an_uninventoried_table_uses_trusted_schema_and_model_intent()
    {
        var run = Run("Future Definition", "model", ["Name", "Value"], ["Existing", "1"], ["Existing", "2", "New", "3"], 2);
        AssertApplied(run);
        Assert.Contains("cDatabaseTables.GetAllFieldsInTable", run.Trace.Calls);
    }

    [Theory]
    [InlineData(" Program Control ")]
    [InlineData("project information - notes")]
    [InlineData("Analysis Options - Design and Response Recovery Options")]
    [InlineData("Analysis Options - SAPFire Options")]
    [InlineData("Analysis Options - Active Degrees of Freedom")]
    [InlineData("Analysis Options - Analysis Model for Nonlinear Hinges")]
    [InlineData("Analysis Options - Cracking Analysis Options")]
    [InlineData("Preferences - Tolerance")]
    [InlineData("Steel Frame Design Preferences - AISC 360-22")]
    [InlineData("Design Optimization - Time Period Targets")]
    [InlineData("Strip Object Connectivity")]
    [InlineData("Concrete Beam Overwrites - ACI 318-25")]
    [InlineData("Concrete Column Overwrites - Future Code")]
    [InlineData("Concrete Shell Overwrites - Eurocode 2-2004")]
    [InlineData("Composite Column Design Overwrites - AISC 360-22")]
    [InlineData("Tendon  - Total Elongation")]
    [InlineData("Tendon Load Assignments - Jacking Stress")]
    [InlineData("Link Assignments - Link Properties")]
    [InlineData("Spring Property Definitions - Soil Profiles")]
    [InlineData("Spring Property Definitions - Isolated Column Footings")]
    [InlineData("Joint Assignments - Constraints")]
    [InlineData("Constraint Definitions - Future Type")]
    public void denied_table_writes_stop_before_the_trusted_read(string key)
    {
        var run = Run(key, "model", ["Field"], ["1"], ["2"], 1);
        AssertRefused(run, TableGuardReason.DeniedKey, null);
        Assert.DoesNotContain(TrustedRead, run.Trace.Calls);
    }

    // Mutations: omit GroupName or ObjectType, or key membership by UniqueName alone.
    [Fact]
    public void adding_an_object_to_another_group_or_a_different_object_type_is_admitted()
    {
        string[] fields = ["GroupName", "ObjectType", "UniqueName"];
        string[] before = ["GRAVITY", "Frame", "42"];
        AssertApplied(Run("Group Assignments", "model", fields, before,
            [.. before, "LATERAL", "Frame", "42", "GRAVITY", "Area", "42"], 3));
    }

    // Mutation: preserve only the object multiset when a membership is replaced by another copy.
    [Theory]
    [InlineData("GroupName", "LATERAL", "Frame")]
    [InlineData("ObjectType", "GRAVITY", "Area")]
    public void swapped_group_membership_is_refused(string field, string secondGroup, string secondType)
    {
        string[] fields = ["GroupName", "ObjectType", "UniqueName"];
        string[] before = ["GRAVITY", "Frame", "42", secondGroup, secondType, "42"];
        AssertRefused(Run("Group Assignments", "model", fields, before,
            [secondGroup, secondType, "42", secondGroup, secondType, "42"], 2),
            TableGuardReason.RowIdentityChanged, $"{field} (UniqueName=42)");
    }

    // Mutations: omit either load selector, or make the component's scale factor part of a unique key.
    [Fact]
    public void distinct_load_case_components_can_be_added_and_rescaled()
    {
        const string key = "Load Case Definitions - Linear Static";
        string[] fields = ["Name", "LoadType", "LoadName", "LoadSF"];
        string[] before = ["SERVICE", "Load", "DEAD", "1"];
        AssertApplied(Run(key, "loadCase", fields, before,
            ["SERVICE", "Load", "DEAD", "1.2", "SERVICE", "Load", "UX", "1", "SERVICE", "Accel", "UX", "1"], 3));
    }

    // Mutation: preserve only the case-name multiset when one component is replaced.
    [Fact]
    public void replacing_a_load_case_component_with_a_duplicate_is_refused()
    {
        const string key = "Load Case Definitions - Linear Static";
        string[] fields = ["Name", "LoadType", "LoadName", "LoadSF"];
        string[] before = ["SERVICE", "Load", "DEAD", "1", "SERVICE", "Load", "LIVE", "2"];
        AssertRefused(Run(key, "loadCase", fields, before,
            ["SERVICE", "Load", "DEAD", "1", "SERVICE", "Load", "DEAD", "2"], 2),
            TableGuardReason.RowIdentityChanged, "LoadName (Name=SERVICE)");
    }

    // Mutation: accept a changed repeated component because the selector counts still match.
    [Fact]
    public void repeated_unkeyed_components_must_preserve_each_importable_row()
    {
        const string key = "Load Case Definitions - Linear Static";
        string[] fields = ["Name", "LoadType", "LoadName", "LoadSF"];
        string[] before = ["SERVICE", "Load", "DEAD", "1", "SERVICE", "Load", "DEAD", "2"];
        AssertApplied(Run(key, "loadCase", fields, before, [.. before[4..], .. before[..4]], 2));
        AssertRefused(Run(key, "loadCase", fields, before, [.. before[..4], .. before[..4]], 2),
            TableGuardReason.RowIdentityChanged, "TableData (Name=SERVICE)");
    }

    [Fact]
    public void wall_layers_can_be_added_but_the_existing_layer_cannot_be_renamed()
    {
        const string key = "Wall Property Definitions - Layers";
        string[] fields = ["Name", "LayerName", "Thickness"];
        string[] before = ["WALL1", "Core", "8"];
        AssertApplied(Run(key, "areaProperty", fields, before, [.. before, "WALL1", "Cover", "2"], 2));
        AssertRefused(Run(key, "areaProperty", fields, before, ["WALL1", "Cover", "8"], 1),
            TableGuardReason.RowIdentityChanged, "LayerName (Name=WALL1)");
    }

    [Fact]
    public void spandrel_criteria_can_be_added_but_the_existing_spandrel_cannot_be_replaced()
    {
        const string key = "Wall Spandrel Force Acceptance Criteria";
        string[] fields = ["SpandName", "Story", "IOV2Force"];
        string[] before = ["S1", "LEVEL1", "100"];
        AssertApplied(Run(key, "model", fields, before, [.. before, "S2", "LEVEL1", "120"], 2));
        AssertRefused(Run(key, "model", fields, before, ["S2", "LEVEL1", "100"], 1),
            TableGuardReason.RowIdentityChanged, "SpandName (SpandName=S1)");
    }

    [Theory]
    [InlineData("Area Assignments - Pier Labels", "areaObject", "PierName")]
    [InlineData("Area Assignments - Spandrel Labels", "areaObject", "SpandName")]
    [InlineData("Frame Assignments - Pier Labels", "frameObject", "PierLabel")]
    [InlineData("Frame Assignments - Spandrel Labels", "frameObject", "SpandLabel")]
    public void a_label_assignment_can_be_reassigned_on_the_same_object(string key, string family, string field) =>
        AssertApplied(Run(key, family, ["UniqueName", field], ["42", "L1"], ["42", "L2"], 1));

    // Mutations: omit the selector that distinguishes the colliding live rows.
    [Theory]
    [InlineData("Options - Colors - Display", "DeviceType")]
    [InlineData("Options - Colors - Output", "DeviceType")]
    [InlineData("Wall Pier Force Acceptance Criteria", "PierName Story")]
    [InlineData("Load Case Definitions - Response Spectrum", "Name LoadName Function Angle OverStory OverDiaph")]
    [InlineData("Load Case Definitions - Time History - Linear Modal", "Name LoadType LoadName Function ArrivalTime Angle")]
    [InlineData("Load Case Definitions - Nonlinear Staged Construction", "Name Stage StageName Operation ObjectType ObjectName ItemType ItemName")]
    [InlineData("Load Case Definitions - Damping - Modal", "Name IntTimeVal OverMode")]
    [InlineData("Load Combination Definitions", "Name LoadName Mode")]
    [InlineData("Functions - Response Spectrum - User Defined", "Name Period")]
    [InlineData("Functions - Time History - User Defined", "Name Time")]
    [InlineData("Functions - Steady State - User Defined", "Name Frequency")]
    public void component_selectors_are_pinned(string key, string fields) =>
        Assert.Equal(fields.Split(' '), TablePolicy.Committed.Find(key)!.IdentityFields);

    [Fact]
    public void changing_model_mesh_size_is_admitted() => AssertApplied(Run(
        "Analysis Options - Automatic Rectangular Mesh Options for Walls", "options", ["MaxMeshSize"], ["5"], ["4"], 1));

    // Mutation: make any end spring stiffness editable, or remove a release flag from the allowlist.
    [Fact]
    public void release_flags_and_partial_fixity_stiffness_are_editable()
    {
        string[] flags = ["PI", "PJ", "V2I", "V2J", "V3I", "V3J", "TI", "TJ", "M2I", "M2J", "M3I", "M3J"];
        var springs = flags.Select(flag => flag + "Spring").ToArray();
        var policy = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Releases));
        Assert.All(flags.Concat(springs), field => Assert.Contains(field, policy.Fields));
        Assert.Equal(["UniqueName"], policy.IdentityFields);
        string[] fields = ["Story", "Label", "UniqueName", .. flags, .. springs];
        string[] before = ["LEVEL1", "B1", "42", .. flags.Select(_ => "No"), .. springs.Select(_ => "0")];
        string[] after = [.. before];
        after[Array.IndexOf(fields, "M3J")] = "Yes";
        AssertApplied(Run(Releases, "frameObject", fields, before, after, 1));
        after[Array.IndexOf(fields, "M3JSpring")] = "100";
        AssertApplied(Run(Releases, "frameObject", fields, before, after, 1));
    }

    // Mutation: admit any of the five edge spring stiffness fields as an editable value.
    [Theory]
    [InlineData("SInShear")]
    [InlineData("SDirForce")]
    [InlineData("SOutShear")]
    [InlineData("SBending")]
    [InlineData("STwisting")]
    public void changing_edge_release_stiffness_is_admitted(string field) =>
        AssertAssignmentFieldEditable(EdgeReleases, "areaObject", EdgeFields, EdgeRow, field, "100");

    // Mutation: lock one or more reviewed release or insertion point controls.
    [Fact]
    public void edge_flags_and_insertion_point_controls_can_change()
    {
        AssertApplied(Run(EdgeReleases, "areaObject", EdgeFields, EdgeRow,
            [.. EdgeRow[..5], "Yes", "Yes", "Yes", "Yes", "Yes", .. EdgeRow[10..]], 1));
        AssertApplied(Run(FrameInsertion, "frameObject", FrameInsertionFields, FrameInsertionRow,
            [.. FrameInsertionRow[..3], "5", "Yes", "Yes", .. FrameInsertionRow[6..^1], "Yes"], 1));
        AssertApplied(Run(AreaInsertion, "areaObject", AreaInsertionFields, AreaInsertionRow,
            [.. AreaInsertionRow[..3], "Top", .. AreaInsertionRow[4..^1], "Yes"], 1));
    }

    // Mutation: admit a frame end-offset coordinate or its coordinate system.
    [Theory]
    [InlineData("OffsetCSys", "Global")]
    [InlineData("XI", "2")]
    [InlineData("YI", "2")]
    [InlineData("ZI", "2")]
    [InlineData("XJ", "2")]
    [InlineData("YJ", "2")]
    [InlineData("ZJ", "2")]
    public void changing_a_frame_end_offset_is_admitted(string field, string value) =>
        AssertAssignmentFieldEditable(FrameInsertion, "frameObject", FrameInsertionFields, FrameInsertionRow, field, value);

    // Mutation: admit a shell corner offset or its coordinate system.
    [Theory]
    [InlineData("CoordSys", "Global")]
    [InlineData("Offset1", "2")]
    [InlineData("Offset2", "2")]
    [InlineData("Offset3", "2")]
    public void changing_a_shell_corner_offset_is_admitted(string field, string value) =>
        AssertAssignmentFieldEditable(AreaInsertion, "areaObject", AreaInsertionFields, AreaInsertionRow, field, value);

    // Mutation: omit a length, unitless geometric selector, or stiffness modifier from identity.
    [Theory]
    [InlineData("Area Assignments - Floor Auto Mesh Options", "SubmeshSize")]
    [InlineData("Area Assignments - Stiffness Modifiers", "f11Mod f22Mod f12Mod m11Mod m22Mod m12Mod v13Mod v23Mod")]
    [InlineData("Frame Assignments - End Length Offsets", "OffsetOpt OffsetI OffsetJ RigidFact")]
    [InlineData("Frame Assignments - Frame Auto Mesh Options", "MaxLength SegLength")]
    [InlineData("Frame Assignments - Moment Frame Beam Connection Type", "ConnLoc x1 x2 x3 a b c")]
    [InlineData("Frame Assignments - Output Stations", "MaxSpacing")]
    [InlineData("Frame Assignments - Property Modifiers", "AMod A2Mod A3Mod JMod I2Mod I3Mod")]
    [InlineData("Frame Loads Assignments - Open Structure Wind Parameters", "IceThick")]
    [InlineData("Joint Loads Assignments - Force", "XDim YDim")]
    public void assignment_values_are_editable(string key, string fields)
    {
        var policy = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(key));
        Assert.All(fields.Split(' '), field => Assert.Contains(field, policy.Fields));
    }

    // Mutation: treat distributed load force and moment intensities as spring stiffness.
    [Fact]
    public void distributed_force_and_moment_intensities_are_editable()
    {
        var policy = Assert.IsType<TablePolicyRow>(TablePolicy.Committed.Find(Assignment));
        Assert.All(new[] { "ForceA", "ForceB", "MomentA", "MomentB" }, field => Assert.Contains(field, policy.Fields));
    }

    // Mutation: make BasePattern editable while keeping LoadPattern and LoadDir constant.
    [Fact]
    public void base_pattern_and_ratio_can_change_on_the_same_notional_load_row()
    {
        string[] fields = ["LoadPattern", "BasePattern", "LoadDir", "LoadRatio"];
        string[] before = ["NOTIONAL", "DEAD", "X", "0.002"];
        AssertApplied(Run(Notional, "loadPattern", fields, before, ["NOTIONAL", "DEAD", "X", "0.004"], 1));
        AssertApplied(Run(Notional, "loadPattern", fields, before, ["NOTIONAL", "LIVE", "X", "0.004"], 1));
    }

    [Fact]
    public void changing_the_assigned_section_is_admitted() => AssertApplied(Run(
        "Frame Assignments - Section Properties", "frameObject", ["Story", "Label", "UniqueName", "AutoSelect", "SectProp"],
        ["LEVEL1", "B1", "42", "", "W12X26"], ["LEVEL1", "B1", "42", "", "W14X30"], 1));

    // Mutation: accept an editing read that returns only a subset of the configured identity columns.
    [Fact]
    public void trusted_read_missing_combo_identity_load_name_refuses_stage_and_apply()
    {
        const string key = "Load Combination Definitions";
        string[] fields = ["Name", "Type", "IsAuto", "Mode", "GUID", "SF"];
        string[] before = ["SERVICE", "Linear Add", "No", "", "combo-guid", "1"];
        var run = Run(key, "combo", fields, before, [.. before[..^1], "1.2"], 1);
        AssertRefused(run, TableGuardReason.TrustedReadFailed, "LoadName");
        Assert.Single(run.Trace.Calls, call => call == TrustedRead);
    }

    // Mutation: require display-only Story, Label, or GenPanelZone in the live editing headers.
    [Fact]
    public void live_panel_zone_headers_admit_an_edit_without_display_columns()
    {
        const string key = "Joint Assignments - Panel Zone";
        string[] fields = ["UniqueName", "PanelZone"];
        AssertApplied(Run(key, "pointObject", fields, ["42", "PZ1"], ["42", "PZ2"], 1));
        AssertRefused(Run(key, "pointObject", fields, ["42", "PZ1"], ["43", "PZ1"], 1),
            TableGuardReason.RowIdentityChanged, "UniqueName (UniqueName=42)");
    }

    private static void AssertAssignmentFieldEditable(string key, string family, string[] fields, string[] before,
        string field, string value)
    {
        string[] after = [.. before];
        after[Array.IndexOf(fields, field)] = value;
        AssertApplied(Run(key, family, fields, before, after, 1));
    }

    private static FakeRun Run(string key, string family, string[] fields, string[] baseline, string[] data, int count) =>
        Instrumented.Run($$"""
            var db = SapModel.DatabaseTables;
            int version = 0;
            string[] f = {{JsonSerializer.Serialize(fields)}}, d = {{JsonSerializer.Serialize(data)}};
            try { db.SetTableForEditingArray(TableData: ref d, NumberRecords: {{count}}, FieldsKeysIncluded: ref f,
                    TableVersion: ref version, TableKey: {{JsonSerializer.Serialize(key)}}); } catch { }
            Log.Info("script arrays: " + f.Length + "/" + d.Length);
            try { int fe = 0, e = 0, w = 0, i = 0; string log = ""; db.ApplyEditedTables(false, ref fe, ref e, ref w, ref i, ref log); } catch { }
            """, ["tables", family], configure: trace =>
            {
                trace.TableFields = fields;
                trace.TableData = baseline;
                trace.TableRecords = baseline.Length / fields.Length;
            });

    private static void AssertApplied(FakeRun run)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.Null(run.Receipts!.TableGuard);
        Assert.Single(run.Trace.Calls, call => call == TrustedRead);
        Assert.Single(run.Trace.Calls, call => call == Setter);
        Assert.Single(run.Trace.Calls, call => call == Apply);
        Assert.True(Assert.Single(run.Receipts.TableEdits).Applied);
    }

    private static void AssertRefused(FakeRun run, TableGuardReason reason, string? field)
    {
        Assert.False(run.Instrumented!.Refused, run.Describe());
        Assert.Null(run.Thrown);
        Assert.DoesNotContain(Setter, run.Trace.Calls);
        Assert.DoesNotContain(Apply, run.Trace.Calls);
        var trip = Assert.IsType<TableGuardTrip>(run.Receipts!.TableGuard);
        Assert.Equal((reason, field), (trip.Reason, trip.Field));
        Assert.Empty(run.Receipts.TableEdits);
        Assert.Equal(2, run.Receipts.Calls.Refused);
    }
}
