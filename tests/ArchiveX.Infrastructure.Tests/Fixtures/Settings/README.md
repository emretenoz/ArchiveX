# Settings files written by earlier ArchiveX versions (Phase 18)

These `settings.json` files were **written by the real `JsonSettingsStore` of earlier commits**, not typed by hand. Each was produced on
2026-11-22 by compiling `SettingsWriter.cs.txt` (a ten-line program, stored here for reference) against a detached worktree of the
commit and running it once. The program sets Theme = Dark, Language = Turkish, a 1 GiB thumbnail cache and, where the version knew them,
a grid layout, a hidden "Get started" card and LAN transfer on.

| File | Commit | Version |
|---|---|---|
| `0.1.0-phase7-20982c2.settings.json` | `20982c2` | 0.1.0-preview as packaged in Phase 7 (first distributable build) |
| `phase11-9a1e29e.settings.json` | `9a1e29e` | Phase 11 (adds layout and onboarding preferences) |
| `phase17-6477eac.settings.json` | `6477eac` | Phase 17 on `main`, the parent of Phase 18 (adds LAN transfer) |

`SettingsUpgradeTests` loads each file with the current code and checks that the language (and every other stored preference) survives,
and that changing an unrelated setting afterwards keeps the language. This is a file-compatibility test: it does not install or upgrade
an MSIX package (see docs/LOCALIZATION.md, "Upgrade compatibility").
