# Check #2 — Remediation ledger

Branch `check-2-remediation`, from `main` = `origin/main` = `d0f9c50` (verified: clean tree, one worktree, the audit report and
probes untracked). Started and recorded 2026-11-28. Local commits only: nothing was pushed, merged, installed, signed or
published.

This ledger tracks what was changed in answer to the independent audit
[CHECK_2_FABLE_5_2.md](CHECK_2_FABLE_5_2.md). It does **not** amend that report. **The audit's NO-GO decision stands** until
an independent re-audit says otherwise. "Locally verified" below means verified by the author of the fix on this PC; it never
means "independently re-verified" — only the follow-up audit can establish that (column *Re-audit*: all "pending").

## 1. Evidence preserved

| File | How it is tracked |
|---|---|
| `CHECK_2_FABLE_5_2.md`, `check2-probes/*.cs` | Committed as received (`1ba984b`) |
| `check2-probes/live-tab-walk-en-redacted.txt`, `live-tr-duplicates-1320px-redacted.png` | Committed copies with the Windows account name replaced (`%USERPROFILE%`) or painted over |
| `check2-probes/live-tab-walk-en.txt`, `live-tr-duplicates-1320px.png` (originals) | Kept in place, unaltered, untracked; excluded locally through `.git/info/exclude` because they contain the account name |
| `check2-remediation/walk-results-redacted.txt` | Result of the remediation walk (§5), account name redacted |

## 2. Status legend
*Fixed* = code changed and regression-tested · *Test* = automated regression test (✓ = it fails against the original code,
checked by running it against the unfixed file where marked "red→green") · *Live* = checked in the running app (§5) ·
*Open* = not fixed, with the reason.

## 3. Finding matrix

| ID | Sev. (audit) | Status | Root cause | Correction | Tests | Live | Commit |
|---|---|---|---|---|---|---|---|
| **CHECK2-032** | High | Fixed, locally verified | Roll-back of a committed plain copy deleted the verified copy without probing the original | Copy is deleted only when the original exists and matches recorded size/time/id; otherwise kept and recorded as a completed copy (gone / drive not connected / changed) | `FileOperations.Check2RegressionTests` (audit probe + original-changed + original-unchanged), red→green ✓ | — (crash window; not reproducible by UI) | `0b74036` |
| **CHECK2-001** | High | Fixed, locally verified | `RestoreFromTrashAsync` had no caller; no view listed trashed items; re-adding a removed folder kept its items in Trash, contradicting the dialog | New **ArchiveX Trash** page (reason, full path, time, availability, tag/collection counts; multi-select Restore, keyboard reachable); `ListTrashAsync`; restore refuses items whose only copies are in a removed folder and names the folder; **re-adding the folder brings back exactly the items its removal trashed**; restored items still in the Recycle Bin are reported | `MultiStorageTests` (+5: listing/reason/paging, refusal with folder, re-add with tags/collections/search/rescan + integrity_check/foreign_key_check, recycle-bin case, restart), `TrashViewModelTests` (en, tr) | ✓ en, tr (listing, reason, refusal message, focus after Restore) | `7814dc9` |
| **CHECK2-002** | High | Fixed, locally verified | `fileExtension` only had a character pattern; export wrote any type, no MotW, picker showed the plugin's label only | Allow-list of data/text types in the manifest **and** in `PluginExportService` (backend boundary); export written with Internet zone; picker label shows the real extension | `Plugins.Check2RegressionTests` (audit probe inverted + html/svg/wsf/jar, backend refusal incl. `export.csv.exe`, MotW) | — | `0b67057` |
| **CHECK2-003** | High (release) | Fixed in the package, **not verified on a clean machine** | App, worker and plugin host were framework-dependent; MSIX cannot declare .NET | Package builds publish all three self-contained (dev builds unchanged); `Test-ArchiveXPackage.ps1` fails a package without the runtime or with a framework-dependent runtimeconfig | Package check (now part of every pipeline run); packaged worker started from the bundled runtime with `DOTNET_ROOT` pointing nowhere | Clean-VM install still required | `b56c5e9` |
| CHECK2-004 | Medium | Fixed, locally verified | Scans catalogued a moved file as a new item before Resume | `BeginScanAsync` loads paths of started, unfinished rows of approved operations; the scan leaves new files at those paths to Resume/Roll back | Audit probe (4 cases) | — | `0b74036` |
| CHECK2-005 | Medium | Fixed, locally verified | Zone stream written after the write time | Zone first, write time last | Audit probe (copy, cross-volume move) | — | `0b74036` |
| CHECK2-006 | Medium | Fixed, locally verified | Vault blobs have no zone stream; LAN finalize wrote none | Vault copy-out writes the zone recorded at import (`IItemMetadataStore`); LAN-received files get Internet zone before their final name | `A_copy_out_of_the_vault_carries...` (2 cases), `FileTransferTests` assertion | — | `d7591e6` |
| CHECK2-007 | Medium | **Open** | `ThreeWay` treats a package-supplied base as proof that the local value is unchanged | Not changed: a correct fix needs a local ledger of exported values to validate base claims (schema 14 + upgrade tests). Dropping the package base would turn legitimate round trips into conflicts and, in other flows, concurrent edits into overwrites. Proposal recorded as ADR-159 (Proposed). Mitigations unchanged: deletions opt-in, paired-device packages authenticated, review step before apply | — | — | — |
| CHECK2-008 | Medium | Fixed, locally verified | Offer sizes bounded per file only; checked sum overflowed later | Each size and the total capped at 16 TiB in the parser (protocol error otherwise) | `TransferOfferLimitTests` (audit case at the old bound, over/at limit) | — | `0f48f9b` |
| CHECK2-009 | Medium | Fixed, locally verified | Gate checked before waiting for a host slot | Registry re-read and gate re-checked after the session is registered; handle uses the fresh grants | `A_plugin_disabled_while_its_call_waits...` red→green ✓ | — | `cb7c514` |
| CHECK2-010 | Medium | Fixed, locally verified | Update matched by id only | Another publisher: no grants carried over, disabled, approval needed; preview names both publishers (en, tr) | `An_update_from_another_publisher...` | — | `bcc91bb` |
| CHECK2-011 | Medium | Fixed, locally verified | Breaker-open / start failure threw `NotSupported`, which was cached | Those failures are transient (not cached); real decoding failures still cached | `DecoderUnavailableThumbnailTests` red→green ✓ | — | `ea5cc89` |
| CHECK2-012 | Medium | **Open (documented)** | Low integrity falls back silently | Not changed. Needs a design decision (refuse to decode vs. degrade) and installed-MSIX testing | — | — | — |
| CHECK2-013 | Medium | Fixed, locally verified (live in part) | `ConfirmAsync` defaulted to the primary button | Every confirmation starts on Cancel / Enter = Cancel; focus put back when closing leaves none; Tags/Collections move focus after a delete | `DialogSafetyTests` (shared default, allow-list of Save/Move form dialogs, all plugin dialogs consequential) | ✓ dialog opens with focus on Cancel; Cancel keeps the tag; Delete removes it. Focus after the last tag's deletion **not verifiable** in this session (desktop in use, §5) | `1cedf82` |
| CHECK2-014 | Medium | Fixed, locally verified | Turkish used "Geri al" for both | Roll back = "Geri sar" everywhere (button, title, confirm, status, outcome, count, activity); Undo keeps "Geri al"; English roll-back tooltip no longer says "Undo" | `Check2WordingTests` (en, tr) | ✓ tr Operations | `aefabf8` |
| CHECK2-015 | Medium | **Open** | English internal error texts in Turkish flows | Not changed in this pass | — | — | — |
| CHECK2-016 | Medium | Fixed for Duplicates; **text scaling unverified** | Toolbar in a non-wrapping horizontal panel | Wrapping grid; switch on its own row with wrapping texts; one Turkish term ("Analiz et") | Static XAML/localization suites | ✓ en 1320/1000 px, tr 1320/1000/820 px (captures) | `d6d9b8e` |
| CHECK2-017 | Medium | Fixed, locally verified | Preview rows showed raw names | `FileOperationRowView` neutralises bidi/control characters (never shortens); destination in titles too; duplicate rows too | `Check2WordingTests` | — | `0ca084d`, `d6d9b8e` |
| CHECK2-018 | Medium | **Open (owner decision)** | Version still `0.1.0.0` | Not changed: the version number and distribution channel are a release decision | — | — | — |
| CHECK2-019 | Medium/Low | Open | — | Not changed in this pass | — | — | — |
| CHECK2-020 | Medium/Low | Open (hardware) | — | Needs real removable media | — | — | — |
| CHECK2-021 | Low | Fixed, locally verified | Device prefix checked before separator normalisation | Prefixes recognised in any separator mix and again after `\\?\UNC\` | `Check2PathPolicyTests` (audit probe + 2 variants + valid controls) | — | `de88baf` |
| CHECK2-022 | Low | Fixed, locally verified | `string.Trim()` removed U+00A0 | Only ASCII white space trimmed (PathPolicy and PathKey). Side effect: a catalogued name ending in a Unicode space gets a new key; the next scan sees it as moved/new | `Check2PathPolicyTests` | — | `de88baf` |
| CHECK2-023 | Low | Fixed, locally verified | No rule on the resulting extension | Rename refuses a new program/script/shortcut type the file did not have (new issue `ExecutableExtension`, en/tr) | Rename regression (2 cases) | — | `de88baf` |
| CHECK2-024 | Medium (unverified) | Open (environment) | — | Needs real Recycle Bin edge cases (system settings) | — | — | — |
| CHECK2-025 | Low (unverified) | Open (hardware) | — | FAT/exFAT media | — | — | — |
| CHECK2-026 | Low | Open | — | — | — | — | — |
| CHECK2-027 | Low | Fixed, locally verified | Row buttons named by resource only | Row buttons on Background Tasks, Recovery and Operations name their row (display-safe, bounded) | `Check2WordingTests` | ✓ "Resume: …", "Roll back: …", "Geri sar: …" | `aefabf8` |
| CHECK2-028 | Low | Open | — | — | — | — | — |
| CHECK2-029 | Low | Open | — | — | — | — | — |
| CHECK2-030 | Low | Open | — | — | — | — | — |
| CHECK2-031 | Info | Open (docs) | — | Doc wording to be corrected with the release docs | — | — | — |
| **CHECK2-033** | Medium | Fixed, locally verified | Restore brought approved file-operation jobs back as Pending | Restored copy: such jobs become Interrupted (user decides Resume/Roll back) before verification | `RestoreHoldsFileOperationsTests` | — | `43294d2` |
| CHECK2-034 | Low/Medium | Open | — | — | — | — | — |
| CHECK2-035 | Low | Open | — | — | — | — | — |
| CHECK2-036 | Low | Open | — | — | — | — | — |
| **CHECK2-037** | Medium | Fixed, locally verified | Copy paths end-trimmed to one line | Full path always visible (wraps), kind/availability below; clean-up preview names the copy that stays | `DuplicateIdentificationTests` (en, tr, real analysis + preview) | ✓ en 1000 px capture: both full paths visible and distinguishable | `d6d9b8e` |

Totals: 37 findings in the report (CHECK2-001 … 037). **Fixed in code: 21** — all four High (001, 002, 003, 032), 13 Medium
(004, 005, 006, 008, 009, 010, 011, 013, 014, 016, 017, 033, 037) and 4 Low (021, 022, 023, 027).
**Open: 16** — Medium: 007, 012, 015, 018, 024 (unverified); Medium/Low: 019, 020, 034; Low: 025, 026, 028, 029, 030, 035, 036;
Informational: 031. CHECK2-020, 024 and 025 need hardware or system-setting changes; 018 needs an owner decision. None of the open
ones is High.

## 4. Changes in behaviour worth knowing
- An item restored from ArchiveX Trash appears in the library again; restoring **never** touches files. Items of a removed folder
  are restored by adding the folder again (the dialog's promise is now true).
- Every yes/no confirmation now starts on Cancel. Save/Move form dialogs (tag/automation edit, collection move, edit details)
  keep Enter on Save, by design.
- The MSIX now carries the .NET runtime: 457 → 643 files, 65.0 MB → 101.3 MB.
- Renames that would add a program/script extension are skipped with a reason.
- An exporter plugin whose manifest names any type outside the data allow-list no longer installs (it is invalid).
- Received LAN files and vault copy-outs now carry Mark-of-the-Web.

## 5. Real-app walk
`scripts/walk/Invoke-Check2RemediationWalk.ps1`, Debug build at `ea5cc89`, isolated `ARCHIVEX_DATA_DIR` under
`%TEMP%\ArchiveX.Tests\Check2Remediation`, synthetic files only. Driven by UI Automation patterns and `PrintWindow` captures;
**no keyboard or mouse input was sent** and no Windows setting was changed. Result: 24 PASS, 2 FAIL
(`check2-remediation/walk-results-redacted.txt`).

The two FAIL lines are measurement failures, not product failures: the system focus read at those moments belonged to other
processes (a browser window and another app — the desktop was in use), so ArchiveX was not the foreground window and its
keyboard focus could not be observed. An earlier run of the same script, with ArchiveX in front, read focus on "Cancel" when the
delete dialog opened. **Focus after deleting the last tag remains unverified live.** Captures were inspected (Duplicates en
1320/1000, tr 1320/1000/820 px; Trash en/tr; Operations tr) and are kept outside the repository because they show the account
name. Axe.Windows: 0 errors in 10 scans (Recovery, Operations, Tags delete dialog, Duplicates en/tr, Trash empty/listed/tr,
Operations tr).

Not verified (unchanged from the audit): Narrator speech, high contrast, 200 % text, 200 % display scaling, light theme, the
rename/plugin/pairing/transfer/conflict dialogs live, re-adding a folder through the system folder picker (covered by tests),
clean-VM install, two-PC LAN, removable media, the real Recycle Bin.

## 6. Test totals and pipeline
- `dotnet test --solution ArchiveX.sln`: 2392 total, 2343 passed, 0 failed, 49 skipped (baseline 2301).
- Local release pipeline: **passed** at `2e0f857` (184 s): clean Release build with `-warnaserror`; tests total=2392, failed=0, succeeded=2343, skipped=49; unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix`, 101,324,435 bytes, 643 files, package verification passed (incl. the new runtime check), SHA-256 `bac3fbba751e33c4d5069151c3bf7af2a56074a0e639e71d5fa1a0726e9e3f2e`. Not installed, not signed. An earlier run at `023a694` failed two tests (persisted-enum pin, two orphaned x:Uid) that the targeted runs had not covered; fixed in `e1f3327`.
- Performance benchmarks were not re-run; the only added cost on a hot path is one small query per scan start (CHECK2-004).

## 7. Re-audit readiness
**Partially ready.** All four High findings and the live-confirmed findings are fixed and locally verified; CHECK2-003 still
needs the clean-machine install the audit asked for. Sixteen findings remain open (§3), none High, several of them needing
hardware, OS-setting changes or owner decisions. The NO-GO decision is the auditor's and stands.
