# CM-1d mutation ledger (build script and lock inputs, card §4 and §10)

Date: 2026-12-03. The runs used f85a674 (#50, CM-1c) plus this work. The branch was then rebased onto ec61452 (the
#50 Sol r1 fold), which touches neither the script nor the csproj target. No ETABS was started, and no cargo ran.
The only program run from a published folder is `ScriptHost version`.

## Method

This is the same driver as the CM-1a, CM-1b and CM-1c ledgers. Each mutation ran on its own:

1. Copy the target file aside.
2. Apply the textual change. The driver refuses an anchor that does not match exactly once.
3. Run `dotnet test EtabExtension.ScriptHost.Tests --filter FullyQualifiedName~<test>`.
4. Restore the file from the copy, never with `git checkout`.
5. Compare the sha256 with the hash taken before the mutation.

The bad inputs in the tests (a missing, empty or blank build id; a folder that is not empty) are NEGATIVE FIXTURES,
not mutations.

## Totals

12 mutations: 12 caught, 12 restored byte-exact.

| # | Test | File (where) | Mutation | Verdict | Restored |
| --- | --- | --- | --- | --- | --- |
| D1 | B1 `no_build_id_means_no_build` | `build-scripthost.ps1` (param BuildId) | drop the blank-id validation | CAUGHT | yes |
| D2 | B1 `no_build_id_means_no_build` | `src/EtabExtension.ScriptHost/EtabExtension.ScriptHost.csproj` (target RequireScriptHostBuildId) | delete the Release refusal target | CAUGHT | yes |
| D3 | B2 `the_publish_is_framework_dependent_and_not_single_file` | `build-scripthost.ps1` (dotnet publish) | publish self-contained | CAUGHT | yes |
| D4 | B2 `the_publish_is_framework_dependent_and_not_single_file` | `build-scripthost.ps1` (dotnet publish) | publish single-file | CAUGHT | yes |
| D5 | B3 `the_manifest_lists_every_published_file_sorted_with_its_sha256` | `build-scripthost.ps1` (manifest) | enumerate the top folder only | CAUGHT | yes |
| D6 | B3 `the_manifest_lists_every_published_file_sorted_with_its_sha256` | `build-scripthost.ps1` (manifest) | drop the ordinal sort | CAUGHT | yes |
| D7 | B3 `the_manifest_lists_every_published_file_sorted_with_its_sha256` | `build-scripthost.ps1` (Get-Sha256Hex) | write uppercase hex | CAUGHT | yes |
| D8 | B3 `the_manifest_lists_every_published_file_sorted_with_its_sha256` | `build-scripthost.ps1` (manifest) | write CRLF line ends | CAUGHT | yes |
| D9 | B4 `the_lock_inputs_match_the_published_files_and_the_host` | `build-scripthost.ps1` (lock inputs) | print ScriptHost.dll's hash as sha256 | CAUGHT | yes |
| D10 | B4 `the_lock_inputs_match_the_published_files_and_the_host` | `build-scripthost.ps1` (lock inputs) | print another file's hash as files-sha256 | CAUGHT | yes |
| D11 | B4 `the_lock_inputs_match_the_published_files_and_the_host` | `build-scripthost.ps1` (dotnet publish) | drop -p:ScriptHostBuildId from the publish | CAUGHT | yes |
| D12 | B5 `a_non_empty_output_folder_is_refused_and_left_untouched` | `build-scripthost.ps1` (output folder check) | drop the empty-folder check | CAUGHT | yes |

D3, D4 and D11 also make the script's own checks fail, so `dotnet publish` or the script exits nonzero. The test
asserts exit 0 first, which catches them.
