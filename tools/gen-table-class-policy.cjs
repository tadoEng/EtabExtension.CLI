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
const gridValues = new Set(['Ordinate', 'BubbleLoc', 'Visible']);
const closedComponent = /(?:^| - )(?:Area Springs|Line Springs|Springs|(?:Wall )?Hinges?(?: |$)|Analysis Model for Nonlinear Hinges|Section Designer)/;
const matches = (table, prefix) => table === prefix || table.startsWith(prefix + ' - ');

// Names, references that select records, object topology, and discriminators.
// TopStory and BotStory are extent parameters on load patterns. A table's
// primary Story (and OverStory for override rows) is an identity field.
const identifier = /(?:Name|Label|GUID|Type|Case|Object|LoadPat(?:tern)?)$/i;
const direction = /^(?:Direction|Dir|LoadDir|[XYZ]Dir(?:PlusE|MinusE)?|DOF)$/i;
const rowSelectors = new Set([
    'ID', 'Story', 'OverStory', 'OverDiaph', 'IsAuto', 'IsDefault',
    'Set', 'SetNumber', 'Point', 'PointID', 'PointNumber', 'PointLabels', 'UniquePoint', 'EdgeNumber',
    'Stage', 'Operation', 'OverMode', 'Mode', 'Group', 'Function', 'CoordSys', 'GridSys', 'OffsetCSys',
    'IncludedPrp', 'IncludedSec', 'StartSect', 'EndSect', 'SectInFile',
]);
// These existing inputs choose how ETABS computes a value on the same row.
const valueOptions = new Set(['ASCECase', 'ExpType', 'WidthType', 'PeriodType']);

function isIdentity(table, field) {
    if (table === grid) return !gridValues.has(field);
    if (table.startsWith('Material Properties') && field === 'Material') return true;
    if (table.startsWith('Load Pattern Definitions - ') && field === 'Diaphragm') return true;
    if (table.startsWith('Functions - ') && ['Period', 'Time', 'Frequency'].includes(field)) return true;
    if (table === 'Load Case Definitions - Damping - Hysteretic' && field === 'Frequency') return true;
    if (table === 'Frame Assignments - Advanced Nonprismatic Section Parameters' && field === 'RelDist') return true;
    if (table.startsWith('Material Properties - Time Dependence - User ') && ['Age', 'AgeAtLoad', 'Days'].includes(field)) return true;
    if (table.startsWith('Frame Loads Assignments - ') && /^(?:RelDist|AbsDist)[AB]?$/.test(field)) return true;
    return rowSelectors.has(field) || direction.test(field) || (identifier.test(field) && !valueOptions.has(field));
}

const tables = [];
const closedTables = [];
const seen = new Set();
const counts = { definitions: [0, 0], assignments: [0, 0], gridLines: [0, 0], closed: [0, 0] };
for (const { table, importType, ret, fields } of inventory) {
    if (typeof table !== 'string' || !table || seen.has(table)) throw new Error(`Invalid or duplicate table key: ${table}`);
    seen.add(table);
    const definition = definitions.find(([prefix]) => matches(table, prefix));
    const assignment = assignments.find(([prefix]) => matches(table, prefix));
    const rule = table === grid ? ['gridLines', 'grid']
        : definition ? ['definitions', definition[1]]
        : assignment ? ['assignments', assignment[1]]
        : null;
    if (!rule || ![2, 3].includes(importType) || closedComponent.test(table)) {
        closedTables.push(table);
        counts.closed[0]++;
        continue;
    }
    if (ret !== 0 || !fields.length || new Set(fields.map(f => f.key)).size !== fields.length
        || fields.some(f => typeof f.key !== 'string' || !f.key || typeof f.importable !== 'boolean')) {
        throw new Error(`Missing or malformed inventory fields: ${table}`);
    }

    const [tableClass, family] = rule;
    const identityFields = fields.filter(f => isIdentity(table, f.key)).map(f => f.key);
    const readOnlyFields = fields.filter(f => !f.importable).map(f => f.key);
    const editable = fields.filter(f => f.importable && !identityFields.includes(f.key)).map(f => f.key);
    tables.push({ tableKey: table, tableClass, family, identityFields, readOnlyFields, fields: editable });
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
