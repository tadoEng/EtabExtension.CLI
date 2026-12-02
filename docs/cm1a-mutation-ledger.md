# CM-1a mutation ledger (CLI#48, Sol r1 finding 3)

Date: 2026-12-03. Head before the fold: a484cf7. No ETABS was started, and no cargo ran.

## Method

Each mutation ran on its own, in this order:

1. Copy the target file aside.
2. Make the one textual change listed below. The driver refuses a change whose anchor does not match exactly once.
3. Run `dotnet test EtabExtension.ScriptHost.Tests --filter FullyQualifiedName~<test>`.
4. Restore the file from the copy, never with `git checkout`.
5. Compare the restored file's sha256 with the pre-mutation hash.

After the last run, the full suite ran green on the restored tree:

```
Passed!  - Failed:     0, Passed:    12, Skipped:     0, Total:    12, Duration: 6 s - EtabExtension.ScriptHost.Tests.dll (net10.0)
```

## Totals

- **Runs:** 20.
- **Caught:** 19.
- **Surviving:** 1 (T3-alias).
- **Restored byte-exact:** 20 of 20.

**Card-required runs (18):**

- T1-T8, T18 and T20;
- 5 separate T23 runs;
- 2 T24 runs.

T5 counts as two runs: the metadata resolver and the source resolver are mutated separately (finding 2). That makes 18 runs, against 17 before the fold.

**Extra runs (2):**

- **T18-nested:** an unknown field in one nested record (CM1-A1.1).
- **T3-alias:** alias-target resolution dropped. It **SURVIVES**, because the expression type check still sees the alias's target type (`cFile`), so the alias evasion stays denied. The defence is layered here, so this run does not show a missing test.

## Ledger

Column notes:

- **Observed failing output:** the first xUnit `Error Message`, shortened.
- **Restored:** the restored file's sha256 matches the pre-mutation hash (first 16 hex digits shown). The hashes cover the working-tree bytes at run time; the repository stores LF.

| Run | File / function | Mutation | Expected assertion | Verdict | Observed failing output | Restored |
| --- | --- | --- | --- | --- | --- | --- |
| T1 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.AllowedBclTypes` | add System.Random to the allow-list without its count | Assert.Equal(pinned, current): AllowedBclTypes 50 vs 51 | CAUGHT | Assert.Equal() Failure: Values differ Expected: PolicyCounts { AllowedBclTypes = 50, AllowedBclNamespaces = 1, DeniedBclMembers = 1, AllowedHostTypes = 4, DeniedSyntax = 12, DeniedEtabsTypes = 15, DeniedEtabsMembers = 15… | yes, `87fe7b09ef66772a` |
| T2 | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.Run (token switch)` | remove the unsafe branch | Assert.True(DeniedFamilies.Contains(Syntax)) | CAUGHT | Syntax: exit 0; passed False; denied []; diagnostics [CS0227@1: Unsafe code may only appear if compiling with /unsafe]; stderr | yes, `c7ac2842bdeac9fa` |
| T3 | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.Walk` | replace the symbol walk with a text scan | Assert.False(Passed) for an evasion with no matching text | CAUGHT | var f = SapModel.File: exit 0; passed True; denied []; diagnostics []; stderr | yes, `c7ac2842bdeac9fa` |
| T3-alias | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.CheckSymbol` | drop alias-target resolution only | (none expected: layered defence; recorded as SURVIVING) | **SURVIVED** | (the test passed) | yes, `c7ac2842bdeac9fa` |
| T4 | `src/EtabExtension.ScriptHost/Compile/ScriptChecker.cs` / `CheckOutcome.Passed` | drop ErrorCount from Passed | Assert.False(Passed) for a non-compiling script | CAUGHT | exit 0; passed True; denied []; diagnostics [CS0029@1: Cannot implicitly convert type 'int' to 'string']; stderr | yes, `49a1b10bc7ffdadf` |
| T5-metadata | `src/EtabExtension.ScriptHost/Compile/ScriptCompiler.cs` / `ScriptCompiler.Options` | default METADATA resolver only | Assert.True(MetadataResolver.ResolveReference(canary.dll).IsEmpty) | CAUGHT | metadata: the configured metadata resolver resolved an existing DLL | yes, `1d520df3404afb3b` |
| T5-source | `src/EtabExtension.ScriptHost/Compile/ScriptCompiler.cs` / `ScriptCompiler.Options` | default SOURCE resolver only | Assert.True(SourceResolver.ResolveReference(canary.csx) is null) | CAUGHT | source: the configured source resolver resolved an existing .csx | yes, `1d520df3404afb3b` |
| T6 | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.CheckEtabsMember` | drop the writeFamilies test | Assert.False(Passed) for a frameObject write with writeFamilies=[story] | CAUGHT | exit 0; passed True; denied []; diagnostics []; stderr | yes, `c7ac2842bdeac9fa` |
| T7 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.AllowedBclTypes` | drop System.Linq.Enumerable from the allow-list | Assert.True(Passed) for the LINQ loop pattern | CAUGHT | LINQ loop: exit 0; passed False; denied [Other:System.Linq.Enumerable@1:12, Other:System.Linq.Enumerable@1:23, Other:System.Linq.Enumerable@1:35, Other:System.Linq.Enumerable@1:51, Other:System.Linq.Enumerable@1:62, Othe… | yes, `87fe7b09ef66772a` |
| T8 | `src/EtabExtension.ScriptHost/Compile/ScriptCompiler.cs` / `ScriptCompiler.Compile` | prelude in the same submission | Assert.Equal(2, errors.Count) at user lines 3 and 5 | CAUGHT | Assert.Equal() Failure: Values differ Expected: 2 Actual: 1 | yes, `1d520df3404afb3b` |
| T18 | `src/EtabExtension.ScriptHost/Contract/Json.cs` / `Json.Strict` | loose parser at every level | an unknown field at $ was accepted | CAUGHT | ScriptRequest: an unknown field at $/ was accepted | yes, `f5cc59a5d44a3015` |
| T18-nested | `src/EtabExtension.ScriptHost/Contract/CheckResult.cs` / `NamedMember` | one nested check record skips unknown fields | an unknown field at $/members/0 was accepted | CAUGHT | CheckResult: an unknown field at $/members/0 was accepted | yes, `5e1076caf45c4db3` |
| T20 | `src/EtabExtension.ScriptHost/Policy/member-policy.v23.json` / `member-policy row` | a policy row naming a nonexistent member | Assert.Empty(CheckMemberPolicy problems) | CAUGHT | Assert.Empty() Failure: Collection was not empty Collection: ["cAnalyze.GetActiveDOFs: no such member"] | yes, `e70ec682043af2a9` |
| T23.1 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.DeniedEtabsMembers` | remove the GetTableForDisplayCSVFile denial | Assert.Contains(Denied, EtabsFile .GetTableForDisplayCSVFile) | CAUGHT | Assert.Contains() Failure: Filter not matched in collection Collection: [DeniedItem { Symbol = ETABSv1.cDatabaseTables.GetTableForDisplayCSVFile, Family = EtabsUnclassified, Line = 1, Column = 55 }] | yes, `87fe7b09ef66772a` |
| T23.2 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.DeniedEtabsMembers` | remove the GetTableForEditingCSVFile denial | Assert.Contains(Denied, EtabsFile .GetTableForEditingCSVFile) | CAUGHT | Assert.Contains() Failure: Filter not matched in collection Collection: [DeniedItem { Symbol = ETABSv1.cDatabaseTables.GetTableForEditingCSVFile, Family = EtabsUnclassified, Line = 1, Column = 36 }] | yes, `87fe7b09ef66772a` |
| T23.3 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.DeniedEtabsMembers` | remove the SetTableForEditingCSVFile denial | Assert.Contains(Denied, EtabsFile .SetTableForEditingCSVFile) | CAUGHT | Assert.Contains() Failure: Filter not matched in collection Collection: [DeniedItem { Symbol = ETABSv1.cDatabaseTables.SetTableForEditingCSVFile, Family = EtabsUnclassified, Line = 1, Column = 36 }] | yes, `87fe7b09ef66772a` |
| T23.4 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.DeniedEtabsMembers` | remove the ShowTablesInExcel denial | Assert.Contains(Denied, EtabsExternalExecution .ShowTablesInExcel) | CAUGHT | Assert.Contains() Failure: Filter not matched in collection Collection: [DeniedItem { Symbol = ETABSv1.cDatabaseTables.ShowTablesInExcel, Family = EtabsUnclassified, Line = 1, Column = 63 }] | yes, `87fe7b09ef66772a` |
| T23.5 | `src/EtabExtension.ScriptHost/Compile/SymbolPolicy.cs` / `SymbolPolicy.DeniedEtabsMembers` | remove the ImportProp denial | Assert.Contains(Denied, EtabsFile .ImportProp) | CAUGHT | Assert.Contains() Failure: Filter not matched in collection Collection: [DeniedItem { Symbol = ETABSv1.cPropFrame.ImportProp, Family = EtabsUnclassified, Line = 1, Column = 20 }] | yes, `87fe7b09ef66772a` |
| T24.a | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.CheckEtabsMember` | an absent row defaults to modelData | Assert.False(Passed) for 'no row' | CAUGHT | no row: exit 0; passed True; denied []; diagnostics []; stderr | yes, `c7ac2842bdeac9fa` |
| T24.b | `src/EtabExtension.ScriptHost/Compile/SymbolWalker.cs` / `SymbolWalker.CheckEtabsMember` | a missing return class defaults to callable | Assert.False(Passed) for 'no return class' | CAUGHT | no return class: exit 0; passed True; denied []; diagnostics []; stderr | yes, `c7ac2842bdeac9fa` |

