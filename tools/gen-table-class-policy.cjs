// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

const { createHash } = require('node:crypto');
const { readFileSync, writeFileSync } = require('node:fs');
const { resolve } = require('node:path');

const [inventoryPath] = process.argv.slice(2);
if (!inventoryPath) throw new Error('Usage: node tools/gen-table-class-policy.cjs <tables.json>');

const inventoryBytes = readFileSync(inventoryPath);
const inventory = JSON.parse(inventoryBytes.toString('utf8').replace(/^\uFEFF/, ''));
const readme = readFileSync(resolve(__dirname, '../src/EtabExtension.ScriptHost/README.md'), 'utf8');
const exceptionBlock = /^### Editable reference exceptions\r?\n\r?\n```json\r?\n([\s\S]*?)^```$/m.exec(readme);
if (!exceptionBlock) throw new Error('Missing editable reference exceptions in the ScriptHost README');
const editableReferences = new Map(Object.entries(JSON.parse(exceptionBlock[1])));
for (const [table, references] of editableReferences) {
    if (!Array.isArray(references) || references.length === 0 || new Set(references).size !== references.length) {
        throw new Error(`Invalid editable reference exception: ${table}`);
    }
}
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
    ['Story Definitions', 'story'],
    ['Grid Definitions', 'grid'],
    ['Section Designer Shapes', 'frameSection'],
    ['Plot Function', 'function'],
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
    ['Frame Object Connectivity', 'frameObject'],
    ['Area Object Connectivity', 'areaObject'],
    ['Point Object Connectivity', 'pointObject'],
    ['Joint Object Connectivity', 'pointObject'],
];

const grid = 'Grid Definitions - Grid Lines';
const uniformLoadSetAssignments = 'Area Load Assignments - Uniform Load Sets';
const gridValues = new Set(['Ordinate', 'BubbleLoc', 'Visible']);
const deniedPrefixes = ['Program', 'Project Information', 'Design Optimization - '];
const deniedKeys = [
    'Design and Response Recovery Options', 'SAPFire Options',
    'Analysis Options - Design and Response Recovery Options', 'Analysis Options - SAPFire Options',
    'Analysis Options - Active Degrees of Freedom', 'Analysis Options - Analysis Model for Nonlinear Hinges',
    'Analysis Options - Cracking Analysis Options', 'Preferences - Tolerance', 'Strip Object Connectivity',
    'Section Cut Definitions', 'Generalized Displacement Definitions',
];
// Table families corresponding to protected API writes. Keep these rules in the generated
// policy so an unrecognized standard or table is subject to the same guard at runtime.
const deniedFamilies = {
    design: [
        '\\bDesign\\s+(?:Preferences|Overwrites|Load Combination Data)\\b',
        '^Concrete\\s+(?:Beam|Column|Shell)\\s+(?:Preferences|Overwrites)\\b',
    ],
    linkTendonObject: ['^(?:Link|Tendon)\\b'],
    otherProperty: [
        '^Spring Property Definitions\\b',
        '^(?:Area|Frame|Joint|Point) Assignments\\s*-\\s*(?:(?:Area|Line|Point)\\s+)?Springs?\\b',
    ],
    constraint: [
        '^(?:(?:Joint|Point)\\s+)?Constraint Definitions\\b',
        '^(?:Joint|Point) Assignments\\s*-\\s*(?:Joint\\s+)?Constraints?\\b',
    ],
};
const deniedPatterns = Object.values(deniedFamilies).flat();
const familyPatterns = Object.entries(deniedFamilies)
    .map(([family, patterns]) => [family, patterns.map(pattern => new RegExp(pattern, 'i'))]);
const matches = (table, prefix) => table === prefix || table.startsWith(prefix + ' - ');
const selector = /^(?:Name|UniqueName|ID|GUID|LoadPattern|LoadPat|LoadCase|Combo|Case|Story|Set|SetNumber|EdgeNumber|Stage|Mode|Shape|PointNumber|Row|Step|Item|OverMode)$/i;
const namedSelector = /(?:Name|Label)$/i;
// Match the ID acronym in field keys such as PointID without swallowing words such as RelHumid.
const idSelector = /I[Dd]$/;
const componentSelector = /^(?:LoadName|LoadSet|Component(?:A|D|Force|Stress|Strain)?|StepNumber|Ordinal|Point|MRPoint|MRCurveNum|Curve)$/i;
const seriesCoordinate = /^(?:Period|Time|Frequency|Age|AgeAtLoad|Days)$/;
const caseComponent = /^(?:LoadType|LoadName|Function|SpecFreq|OverStory|OverDiaph|IntTimeVal|Operation|ObjectType|ObjectName|ItemType|ItemName|ArrivalTime|Angle)$/;

function isComponentSelector(field) {
    return selector.test(field) || namedSelector.test(field) || idSelector.test(field) || componentSelector.test(field);
}

function isTableIdentity(table, family, field, keys) {
    if (table === grid) return !gridValues.has(field);
    if (table === uniformLoadSetAssignments) return field === 'UniqueName' || field === 'LoadSet';
    if (table === 'Group Assignments') return ['GroupName', 'ObjectType', 'UniqueName'].includes(field);
    if (matches(table, 'Options - Colors') && field === 'DeviceType') return true;
    if (selector.test(field) && !(field === 'Story' && keys.includes('UniqueName'))) return true;
    if (family === 'loadCase' && caseComponent.test(field)) return true;
    if (family === 'combo' && /^(?:LoadName|LoadType|CaseType)$/.test(field)) return true;
    if (matches(table, 'Plot Function') && field === 'PlotFunc') return true;
    if (/^(?:Area|Frame|Joint) Loads? Assignments/.test(table)
        && /^(?:LoadName|LoadSet|LoadType|Dir|Direction|DOF|RelDistA|RelDistB|AbsDistA|AbsDistB)$/.test(field)) return true;
    if (/^(?:Functions|Plot Function|Material Properties - Time Dependence - User|Load Case Definitions - Damping)/.test(table)
        && seriesCoordinate.test(field)) return true;
    if (!keys.some(key => selector.test(key))
        && /^(?:Material|Label|CaseName|ComboName|PatternName|LoadPatName|TableKey|TowerName|GridSys|UniquePoint|GroupName|SpringName|PanelZoneName|ShapeName)$/.test(field)) return true;
    return false;
}

const tables = [];
const closedTables = [];
const seen = new Set();
const deniedFamilyCounts = Object.fromEntries(familyPatterns.map(([family]) => [family, { tables: 0, interactive: 0 }]));
const counts = { definitions: [0, 0], assignments: [0, 0], gridLines: [0, 0], uniformLoadSetAssignments: [0, 0], other: [0, 0], closed: [0, 0] };
for (const { table, importType, ret, fields } of inventory) {
    if (typeof table !== 'string' || !table || seen.has(table)) throw new Error(`Invalid or duplicate table key: ${table}`);
    seen.add(table);
    const definition = definitions.find(([prefix]) => matches(table, prefix));
    const assignment = assignments.find(([prefix]) => matches(table, prefix));
    const rule = table === grid ? ['gridLines', 'grid']
        : table === uniformLoadSetAssignments ? ['uniformLoadSetAssignments', 'areaObject']
        : definition ? ['definitions', definition[1]]
        : assignment ? ['assignments', assignment[1]]
        : ['other', 'model'];
    const key = table.trim();
    const interactive = [2, 3].includes(importType);
    const protectedFamily = familyPatterns.find(([, patterns]) => patterns.some(pattern => pattern.test(key)))?.[0];
    if (protectedFamily) {
        deniedFamilyCounts[protectedFamily].tables++;
        if (interactive) deniedFamilyCounts[protectedFamily].interactive++;
    }
    if (protectedFamily || deniedKeys.includes(key) || deniedPrefixes.some(prefix => key.startsWith(prefix)) || !interactive) {
        closedTables.push(table);
        counts.closed[0]++;
        continue;
    }
    if (ret !== 0 || !fields.length || new Set(fields.map(f => f.key)).size !== fields.length
        || fields.some(f => typeof f.key !== 'string' || !f.key || typeof f.importable !== 'boolean'
           )) {
        throw new Error(`Missing or malformed inventory fields: ${table}`);
    }

    const [tableClass, family] = rule;
    const importableKeys = fields.filter(f => f.importable && !/GUID$/i.test(f.key)
        && !(/^(?:Load|Modal) Case Definitions/.test(table) && f.key === 'DesignType')).map(f => f.key);
    const references = editableReferences.get(table) ?? [];
    const identityFields = importableKeys.filter(field => isTableIdentity(table, family, field, importableKeys)
        || (isComponentSelector(field) && !references.includes(field)));
    const readOnlyFields = fields.filter(f => !importableKeys.includes(f.key)).map(f => f.key);
    const editable = importableKeys.filter(field => !identityFields.includes(field));
    const row = { tableKey: table, tableClass, family, identityFields, readOnlyFields, fields: editable };
    if (tableClass === 'gridLines') row.gridSystemSource = 'cGridSys.GetNameList';
    tables.push(row);
    counts[tableClass][0]++;
    counts[tableClass][1] += editable.length;
}

for (const [table, references] of editableReferences) {
    const row = tables.find(row => row.tableKey === table);
    if (!row || references.some(field => !row.fields.includes(field) || !isComponentSelector(field))) {
        throw new Error(`Invalid editable reference exception: ${table}`);
    }
}

tables.sort((a, b) => a.tableKey < b.tableKey ? -1 : a.tableKey > b.tableKey ? 1 : 0);
const header = {
    schema: 'scripthost.table-policy.v2',
    etabsApi: 'ETABS 23.3.2 CRSI template, GetAvailableTables and GetAllFieldsInTable',
    inventorySha256: createHash('sha256').update(inventoryBytes).digest('hex'),
    keyCount: tables.length,
    fieldCount: tables.reduce((sum, t) => sum + t.fields.length, 0),
    deniedKeys, deniedPrefixes, deniedPatterns,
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
console.table(deniedFamilyCounts);
