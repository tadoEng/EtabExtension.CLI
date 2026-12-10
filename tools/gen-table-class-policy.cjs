// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

const { createHash } = require('node:crypto');
const { readFileSync, writeFileSync } = require('node:fs');
const { resolve } = require('node:path');

const [inventoryPath] = process.argv.slice(2);
if (!inventoryPath) throw new Error('Usage: node tools/gen-table-class-policy.cjs <tables.json>');

const inventoryBytes = readFileSync(inventoryPath);
const inventory = JSON.parse(inventoryBytes.toString('utf8').replace(/^\uFEFF/, ''));
const definitions = [
    ['Material Properties', 'material'],
    ['Frame Section Property Definitions', 'frameSection'],
    ['Area Section Property Definitions', 'areaProperty'],
    ['Wall Property Definitions', 'areaProperty'],
    ['Slab Property Definitions', 'areaProperty'],
    ['Load Pattern Definitions', 'loadPattern'],
    ['Load Case Definitions', 'loadCase'],
    ['Modal Case Definitions', 'loadCase'],
    ['Functions', 'function'],
    ['Mass Source Definition', 'options'],
    ['P-Delta Option Definition', 'options'],
    ['Diaphragm Definitions', 'diaphragm'],
    ['Analysis Options', 'options'],
    ['Shell Uniform Load Sets', 'areaObject'],
    ['Pier Label Definitions', 'label'],
    ['Spandrel Label Definitions', 'label'],
    ['Group Definitions', 'group'],
    ['Load Combination Definitions', 'combo'],
];
const assignments = [
    ['Frame Assignments', 'frameObject'],
    ['Area Assignments', 'areaObject'],
    ['Joint Assignments', 'pointObject'],
    ['Frame Loads Assignments', 'frameObject'],
    ['Area Loads Assignments', 'areaObject'],
    ['Area Load Assignments', 'areaObject'],
    ['Joint Loads Assignments', 'pointObject'],
];

const grid = 'Grid Definitions - Grid Lines';
const uniformLoadSetAssignments = 'Area Load Assignments - Uniform Load Sets';
const gridValues = new Set(['Ordinate', 'BubbleLoc', 'Visible']);
const slabRibs = 'Area Assignments - Slab Rib Locations';
const releases = 'Frame Assignments - Releases and Partial Fixity';
const releaseFlags = new Set(['PI', 'PJ', 'V2I', 'V2J', 'V3I', 'V3J', 'TI', 'TJ', 'M2I', 'M2J', 'M3I', 'M3J']);
const modelAnalysisValues = new Map([
    ['Analysis Options - Active Degrees of Freedom', new Set(['UX', 'UY', 'UZ', 'RX', 'RY', 'RZ'])],
    ['Analysis Options - Automatic Mesh Settings for Floors', new Set(['MeshOpt', 'Localized', 'MergeJoints', 'MaxMeshSize'])],
    ['Analysis Options - Automatic Rectangular Mesh Options for Walls', new Set(['MaxMeshSize'])],
    ['Analysis Options - Cracking Analysis Options', new Set(['ReinfSource', 'TopSpacing', 'BotSpacing', 'MinTenRat', 'MinCompRat'])],
]);
const closedComponent = /(?:^| - )(?:Area Springs|Line Springs|Springs|(?:Wall )?Hinges?(?: |$)|Analysis Model for Nonlinear Hinges|Section Designer)/;
const matches = (table, prefix) => table === prefix || table.startsWith(prefix + ' - ');

// ETABS uses abbreviated field keys for named references. Preserve these, including
// display-only references, as part of the row identity throughout the inventory.
const namedReferences = new Set([
    'BasePattern', 'LoadPattern', 'LoadName', 'BaseCase', 'ModalCase', 'NonlinCase', 'MassSource',
    'Function', 'RSFunc', 'TgtRS', 'RefTH', 'GenDispl',
    'Story', 'TopStory', 'BotStory', 'OverStory', 'Diaphragm', 'OverDiaph', 'Group',
    'CoordSys', 'GridSys', 'OffsetCSys', 'JointTemp', 'UserPoint1', 'UserPoint2', 'UserPoint3',
    'Material', 'EncaseMat', 'FillMat', 'RebarMatL', 'RebarMatC', 'TPMaterial', 'BPMaterial',
    'BarSizeLong', 'BarSizeCorn', 'BarSizeConf', 'TopBarSize', 'BotBarSize',
    'SectProp', 'AutoSelect', 'StartSect', 'EndSect', 'IncludedSec', 'SectInFile', 'EmbedISect',
    'ISection', 'TopRootISection', 'BottomRootISection', 'TopChord', 'BottomChord', 'Struts',
    'StartProp', 'IncludedPrp', 'ColumnDropPanelSlabProperty', 'LoadSet', 'PanelZone', 'GenPanelZone',
    'PierName', 'SpandName', 'PierLabel', 'SpandLabel',
]);

// A reference can change only when it is the target of this specific assignment.
// The object receiving the assignment and any references selecting the row stay locked.
const assignmentTargets = new Map([
    ['Area Assignments - Diaphragms', new Set(['Diaphragm'])],
    ['Area Assignments - Material Overwrites', new Set(['Material'])],
    ['Area Assignments - Pier Labels', new Set(['PierName'])],
    ['Area Assignments - Section Properties', new Set(['SectProp'])],
    ['Area Assignments - Spandrel Labels', new Set(['SpandName'])],
    ['Frame Assignments - Material Overwrites', new Set(['Material'])],
    ['Frame Assignments - Pier Labels', new Set(['PierLabel'])],
    ['Frame Assignments - Section Properties', new Set(['AutoSelect', 'SectProp'])],
    ['Frame Assignments - Spandrel Labels', new Set(['SpandLabel'])],
    ['Joint Assignments - Diaphragms', new Set(['Diaphragm'])],
    ['Joint Assignments - Panel Zone', new Set(['PanelZone'])],
]);

const identifier = /(?:Name|Label|GUID|Type|Case|Object|LoadPat(?:tern)?)$/i;
const direction = /^(?:Direction|Dir|LoadDir|[XYZ]Dir(?:PlusE|MinusE)?|DOF)$/i;
const rowSelectors = new Set([
    'ID', 'IsAuto', 'IsDefault',
    'Set', 'SetNumber', 'Point', 'PointID', 'PointNumber', 'PointLabels', 'UniquePoint', 'EdgeNumber',
    'Stage', 'Operation', 'OverMode', 'Mode',
]);
// These existing inputs choose how ETABS computes a value on the same row.
const valueOptions = new Set(['ASCECase', 'ExpType', 'WidthType', 'PeriodType']);

// The inventory supplies dimensions, but some selectors and modifiers are unitless.
// The distributed load magnitudes listed in the README share units with spring values.
const assignmentValueExceptions = new Map([
    ['Frame Loads Assignments - Distributed', new Set(['ForceA', 'ForceB', 'MomentA', 'MomentB'])],
]);
const lengthUnit = /^(?:mm|cm|m|in|ft)$/i;
const stiffnessUnit = /^(?:n|kn|kgf|tf|lb|kip)(?:-(?:mm|cm|m|in|ft))?\/(?:rad|(?:mm|cm|m|in|ft)(?:\/(?:mm|cm|m|in|ft))?)$/i;
const geometryKey = /^(?:[xyz](?:[ij]|\d+)?|Ordinate|(?:Abs|Rel)Dist[AB]?)$|(?:Coord|Offset|Length|Spacing|Thick|Stiffness|Spring)/i;
const assignmentGeometry = new Map([
    ['Area Assignments - Edge Releases', new Set(['SInShear', 'SDirForce', 'SOutShear', 'SBending', 'STwisting'])],
    ['Area Assignments - Stiffness Modifiers', new Set(['f11Mod', 'f22Mod', 'f12Mod', 'm11Mod', 'm22Mod', 'm12Mod', 'v13Mod', 'v23Mod'])],
    ['Frame Assignments - Column Splice Overwrites', new Set(['SpliceOpt'])],
    ['Frame Assignments - End Length Offsets', new Set(['RigidFact'])],
    ['Frame Assignments - Moment Frame Beam Connection Type', new Set(['ConnLoc'])],
    ['Frame Assignments - Property Modifiers', new Set(['AMod', 'A2Mod', 'A3Mod', 'JMod', 'I2Mod', 'I3Mod'])],
    ['Joint Loads Assignments - Ground Displacement', new Set(['UX', 'UY', 'UZ', 'RX', 'RY', 'RZ'])],
]);

function isIdentity(table, { key: field, units }, tableClass) {
    if (table === grid) return !gridValues.has(field);
    if (table === uniformLoadSetAssignments) return true;
    if (table === releases) return !releaseFlags.has(field);
    if (modelAnalysisValues.has(table)) return !modelAnalysisValues.get(table).has(field);
    if (assignmentTargets.get(table)?.has(field)) return false;
    if (namedReferences.has(field)) return true;
    if (tableClass === 'assignments' && !assignmentValueExceptions.get(table)?.has(field)
        && (lengthUnit.test(units) || stiffnessUnit.test(units) || geometryKey.test(field)
            || assignmentGeometry.get(table)?.has(field))) return true;
    if (table.startsWith('Functions - ') && ['Period', 'Time', 'Frequency'].includes(field)) return true;
    if (table === 'Load Case Definitions - Damping - Hysteretic' && field === 'Frequency') return true;
    if (table.startsWith('Material Properties - Time Dependence - User ') && ['Age', 'AgeAtLoad', 'Days'].includes(field)) return true;
    return rowSelectors.has(field) || direction.test(field) || (identifier.test(field) && !valueOptions.has(field));
}

const tables = [];
const closedTables = [];
const seen = new Set();
const counts = { definitions: [0, 0], assignments: [0, 0], gridLines: [0, 0], uniformLoadSetAssignments: [0, 0], closed: [0, 0] };
for (const { table, importType, ret, fields } of inventory) {
    if (typeof table !== 'string' || !table || seen.has(table)) throw new Error(`Invalid or duplicate table key: ${table}`);
    seen.add(table);
    const definition = definitions.find(([prefix]) => matches(table, prefix));
    const assignment = assignments.find(([prefix]) => matches(table, prefix));
    const rule = table === grid ? ['gridLines', 'grid']
        : table === uniformLoadSetAssignments ? ['uniformLoadSetAssignments', 'areaObject']
        : definition ? ['definitions', definition[1]]
        : assignment ? ['assignments', assignment[1]]
        : null;
    if (!rule || ![2, 3].includes(importType) || closedComponent.test(table) || table === slabRibs
        || (matches(table, 'Analysis Options') && !modelAnalysisValues.has(table))) {
        closedTables.push(table);
        counts.closed[0]++;
        continue;
    }
    if (ret !== 0 || !fields.length || new Set(fields.map(f => f.key)).size !== fields.length
        || fields.some(f => typeof f.key !== 'string' || !f.key || typeof f.importable !== 'boolean'
            || (assignment && typeof f.units !== 'string'))) {
        throw new Error(`Missing or malformed inventory fields: ${table}`);
    }

    const [tableClass, family] = rule;
    const identityFields = fields.filter(f => isIdentity(table, f, tableClass)).map(f => f.key);
    const readOnlyFields = fields.filter(f => !f.importable).map(f => f.key);
    const editable = fields.filter(f => f.importable && !identityFields.includes(f.key)).map(f => f.key);
    if (tableClass === 'assignments' && editable.length === 0) {
        closedTables.push(table);
        counts.closed[0]++;
        continue;
    }
    const row = { tableKey: table, tableClass, family, identityFields, readOnlyFields, fields: editable };
    if (tableClass === 'gridLines') row.gridSystemSource = 'cGridSys.GetNameList';
    tables.push(row);
    counts[tableClass][0]++;
    counts[tableClass][1] += editable.length;
}

tables.sort((a, b) => a.tableKey < b.tableKey ? -1 : a.tableKey > b.tableKey ? 1 : 0);
const header = {
    schema: 'scripthost.table-policy.v2',
    etabsApi: 'ETABS 23.3.2 CRSI template, GetAvailableTables and GetAllFieldsInTable',
    inventorySha256: createHash('sha256').update(inventoryBytes).digest('hex'),
    keyCount: tables.length,
    fieldCount: tables.reduce((sum, t) => sum + t.fields.length, 0),
};
const formattedRows = tables.map(row => {
    const properties = Object.entries(row).map(([key, value]) => {
        const formattedValue = Array.isArray(value)
            ? '[' + value.map(field => JSON.stringify(field)).join(', ') + ']'
            : JSON.stringify(value);
        return `      "${key}": ${formattedValue}`;
    });
    return '    {\n' + properties.join(',\n') + '\n    }';
});
const json = JSON.stringify(header, null, 2).slice(0, -2)
    + ',\n  "tables": [\n' + formattedRows.join(',\n')
    + '\n  ],\n  "closedTables": [\n' + closedTables.sort().map(t => '    ' + JSON.stringify(t)).join(',\n') + '\n  ]\n}\n';
writeFileSync(resolve(__dirname, '../src/EtabExtension.ScriptHost/Policy/table-policy.v23.json'), json);
console.table(Object.fromEntries(Object.entries(counts).map(([name, [keys, fields]]) => [name, { tables: keys, fields }])));
