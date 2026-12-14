# Accessibility (Phase 18)

What ArchiveX does for keyboard, screen-reader, high-contrast, scaling and reduced-motion users, how it is checked, and what was and was
not verified. Automated evidence and manual evidence are kept apart. Nothing here is a certification or a claim of full compliance with
any standard.

Status: **implemented; five of six acceptance criteria met, one partly** (200 % display scaling could only be run at 175 %, the
maximum of the test display) — see §8. Record: `docs/PROGRESS.md` (Phase 18 entry), ADR-136 …
ADR-141. Localization: `docs/LOCALIZATION.md`.

## 1. Approach

- **Native WinUI controls and their automation peers** do the work: no custom accessibility framework (ADR-137). ArchiveX adds names,
  help texts and announcements where the controls cannot know them.
- **Every interactive control has a localized accessible name** from the resources (`x:Uid` → `…AutomationProperties.Name`, `Content`,
  `Header`, …) or from bound data. Rows in lists expose a concise name that carries what the row shows only with icons or colour
  (storage, availability, favourite, media badge; ADR-138 for announcements).
- **Announcements** (ADR-138): `IAnnouncer` (Presentation) → `UiaAnnouncer` (App) raises UI Automation `NotificationEvent`s on the
  window content. Used for search results ("12 matches", "No matching files") and for an `InfoBar` whose message changes while it is
  already open (WinUI itself announces an InfoBar only when it opens). `AnnouncementThrottle`: the same text is not repeated within 3 s, a
  status of one activity is spoken at most every 1.5 s and only the newest text of a burst is spoken; important announcements are never
  deferred. Rapid progress values are not announced.
- **Focus management** (ADR-136): dialogs put focus on their first field (or on Cancel for consequential confirmations) and WinUI returns
  it to the invoking control; after a system file/folder picker focus returns to the control that opened it (also when that control was
  disabled while its work ran); after a navigation that started inside a page (Ctrl+, Alt+Left, a link) focus moves to the first control
  of the new page; sidebar navigation keeps focus in the sidebar. Background refreshes never move focus.
- **Visible focus**: system focus visuals everywhere; a static test forbids turning them off.
- **Reduced motion**: with Windows "Animation effects" off, page and drill-in transitions are suppressed (`Motion`), list reposition
  motion and the filter-panel animation are not attached. Status is always text as well.
- **High contrast**: theme resources and `SystemColor*` brushes; no fixed colours except tag colours (always next to the tag name) and
  syntax colours (a HighContrast theme dictionary maps them to system colours). Caption buttons fall back to system colours in a contrast
  theme. Status is never colour alone (glyph + text: health, availability, conflicts, plugin state, failures).

## 2. Tools and how to run them

| Check | Kind | Runs in CI | Command |
|---|---|---|---|
| `XamlAccessibilityTests` | static XAML + resources rules (names, icon-only buttons, hard-coded text, duplicate names on a page, focus visuals, no ItemsControl tab stops) | yes | `dotnet test --project tests\ArchiveX.Integration.Tests -- --filter-class "*XamlAccessibilityTests"` |
| `AccessibilityPresentationTests`, `AnnouncementThrottleTests` | view-model level: row names, remove-button names, search announcements, throttling (ViewModel stand-ins, no WinUI) | yes | `dotnet test --project tests\ArchiveX.Presentation.Tests -- --filter-namespace "*Accessibility*"` |
| Axe.Windows scan | rules engine of Accessibility Insights for Windows (Axe.Windows **2.4.2**, NuGet, developer tool only) on the running app | no (needs a desktop) | `scripts\accessibility\Invoke-ArchiveXAccessibilityScan.ps1 -DataDir %TEMP%\ArchiveX.Tests\<name>` |
| UIA walks (tab matrix, keyboard workflow, pseudo-localization walk) | scripted UI Automation + keyboard input against the real app | no | procedure in §5; scripts were session tools (PROGRESS.md) |

`tools\ArchiveX.AccessibilityScan` is not part of `ArchiveX.sln`, is never packaged and only reads the UI Automation tree. It writes one
JSON line per scan (`scan-results.jsonl`) and an `.a11ytest` file per window (openable in Accessibility Insights).

**Scanner limitations.** Axe.Windows reports rule *errors* only; it does not expose warnings through its automation API, so no warning
count is recorded. It scans what is in the UI Automation tree at that moment: collapsed panels, closed menus and unrealized list rows are
not scanned (the static tests cover templates and collapsed parts). It does not judge whether a name is *meaningful* (a button named
"Belge" passed); the walks did.

## 3. Page inventory and verification matrix

18 sidebar destinations (the actual `NavigationCatalog`): Dashboard, All Files, Managed Archive, Favorites, Recent Files (one
`LibraryPage` with scopes, also used for a single collection or tag), Referenced Folders, Collections, Tags, Duplicates, Automation,
Devices & sync, Plugins, Integrity Center, Background Tasks, Recovery, Activity, Diagnostics, Settings (Settings includes About and the
content-index / media-analysis sections). Plus: preview overlay, item details pane, filter panel, context menu, tag/collection dialogs,
edit-details dialog, plugin install/permission/remove dialogs, sync review/conflicts, automation rule and schedule editors, consequential
confirmations, InfoBars, empty states.

Legend: ✔ verified in the real app (Debug x64, isolated data, synthetic files) · ✔s verified by static tests only · — not applicable ·
○ not verified. "Tab stops" = stops in one full Tab cycle of the page after the fixes (0 invisible, 0 unnamed on every page).

| Page | Tab stops | Focus order | Names (Axe, en + tr) | Row names | Keyboard workflow | Narrator | High contrast | 200 % scale | Pseudo-loc walk |
|---|---:|---|---|---|---|---|---|---|---|
| Dashboard | 4 | ✔ | ✔ 0 errors | — | ✔ (links) | ○ | ✔ | ✔ T200 · D175 | ✔ |
| All Files / Managed / Favorites / Recent | 10 | ✔ | ✔ 0 (+ filters, details, grid states) | ✔ | ✔ search, preview, context menu, import, F2 | ✔ owner | ✔ | ✔ T200 · D175 | ✔ |
| Referenced Folders | 4 | ✔ | ✔ 0 | ✔ | ✔ add folder | ✔ owner | ✔ | ✔ T200 · D175 | ✔ |
| Collections | 5 | ✔ | ✔ 0 (+ new-collection dialog) | ✔ | ✔ Ctrl+N, create | ✔ owner | ✔ | ✔ T200 · D175 | ✔ |
| Tags | 4 | ✔ | ✔ 0 (+ new-tag dialog after fix) | ✔ | ✔ Ctrl+N dialog | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Duplicates | 3 | ✔ | ✔ 0 | — (no duplicates in the data) | ✔ reachable | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Automation | 7 | ✔ | ✔ 0 (+ rule and schedule editors) | ✔ | ✔ editors open/cancel | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Devices & sync | 25 | ✔ | ✔ 0 | ✔ conflicts (after fix) | ✔ export, new identity, open package, conflict decision | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Plugins | 4 | ✔ | ✔ 0 | ✔ | ✔ install, permission dialog | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Integrity Center | 9 | ✔ | ✔ 0 | — | ✔ reachable | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Background Tasks | 4 | ✔ | ✔ 0 | — (no tasks) | ✔ reachable | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Recovery | 8 | ✔ | ✔ 0 | — | ✔ reachable | ✔ owner | ✔ | ✔ T200 · D175 | ✔ |
| Activity | 5 | ✔ | ✔ 0 | ✔ | ✔ reachable | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Diagnostics | 8 | ✔ | ✔ 0 | — | ✔ reachable | ○ | ✔ | ✔ T200 · D175 | ✔ |
| Settings | 17 | ✔ | ✔ 0 | — | ✔ Ctrl+, language change | ○ | ✔ | ✔ T200 · D175 | ✔ |

Localization of every name: ✔s (static tests: every accessible-name resource exists in both languages and differs from English) and ✔
(the Turkish scan and the pseudo-localization walk). Narrator "✔ owner" = the five core flows run with Narrator on, heard and confirmed by
the owner (§6); ○ = that page was not part of the Narrator pass. "T200 · D175" = checked with Windows text size 200 % and display scale
175 %, the maximum this 1920 × 1080 display offers (§7).

## 4. Automated scan results (Axe.Windows 2.4.2)

| Run | Scope | Errors |
|---|---|---|
| Baseline (Phase 17 code + scan tool), 2026-11-22 | 18 pages, default state, English | 0 |
| Deep states, before fixes | filters open, item selected (details), grid, new-collection, new-tag, new-rule, new-schedule dialogs | **9** (`NameNotNull`: the nine tag-colour radio buttons) |
| Deep states, after fixes | same | 0 |
| All pages after fixes, English | 18 pages | 0 |
| All pages after fixes, Turkish (settings.json written by 0.1.0-preview) | 18 pages | 0 |

Configuration: default Axe.Windows rule set, scan root = the ArchiveX main window (ContentDialogs and flyouts are part of it), one scan
per state. No rule was disabled and no error was suppressed. One intermediate run reported a `BoundingRectangleNotNull` error while the
page was still being navigated (the scan ran during the transition); it did not reproduce once navigation was awaited.

The scanner found the colour-button defect; most other defects below were found by the walks (Axe does not judge meaning or focus order).

## 5. Keyboard-only verification

Input only through the keyboard (SendKeys, and virtual-key events for Ctrl+letter shortcuts: SendKeys maps letters through the active
Turkish Q layout, so "^i" is not Ctrl+I there — a test artefact, not an app defect). Each step logged the UI Automation focused element.
Isolated data `%TEMP%\ArchiveX.Tests\Phase18Walk\K` (copy of a synthetic seed), keyboard input only while the desktop had been idle for
more than ten minutes and only into ArchiveX windows (each key checked the foreground window's process).

| # | Step | Result |
|---:|---|---|
| 1 | Launch | ✔ focus on the pane toggle |
| 2 | Library | ✔ Tab → sidebar, ↓ to All Files, Enter |
| 3 | Focus search | ✔ Ctrl+F → search box |
| 4 | Search | ✔ typed, Enter; result count announced (log shows the notification) |
| 5 | Select an item | ✔ Tab to the list, ↓ selects (Tab alone focuses without selecting — Windows extended-selection convention; Space selects) |
| 6 | Open preview | ✔ Enter → preview, focus on "Close preview" |
| 7 | Close preview | ✔ Esc → focus back on the same row |
| 8 | Create a collection | ✔ Ctrl+N on Collections, typed name, Enter |
| 9 | Add an item to it | ✔ Shift+F10 context menu, ↓ to "Add to collection", → submenu, Enter; confirmation message |
| 10 | Import a synthetic file | ✔ Import button (Space; Ctrl+I by virtual key also opens the picker), path typed into the picker, read back, Enter; "1 imported" |
| 11 | Register a synthetic folder | ✔ Add folder, path typed, Tab to "Select folder", Space; scan "3 new" |
| 12 | Review background jobs | ✔ reachable (no task was running) |
| 13 | Recovery | ✔ reachable, all actions in order |
| 14 | Settings | ✔ Ctrl+, from inside a page → focus on the first Settings control (after the fix) |
| 15 | Change language | ✔ Display language combo, Alt+↓, ↓ Türkçe, Enter; restart notice; after restart the UI is Turkish |
| 16 | Plugin Manager | ✔ Install from file…, path typed, permission summary dialog (default focus Cancel), Shift+Tab → Install |
| 17 | Plugin permissions | ✔ Enable… dialog: required permissions checked and locked, optional unchecked, focus on the first optional one, Esc cancels (not enabled: enabling would create a real AppContainer profile in the user's registry) |
| 18 | Devices & sync | ✔ export package (save picker typed, read back), new device identity (confirmation defaults to Cancel) |
| 19 | Sync conflict | ✔ package opened on the second data folder; conflict row, "Keep this device's value" by keyboard; 0 undecided; import not applied |
| 20 | Exit | ✔ Alt+F4, clean shutdown ("ArchiveX stopped") on both data folders |

Shortcuts verified in the real app: Ctrl+F, Enter, Esc (preview, dialogs), Shift+F10, F2, Ctrl+N (Collections, Tags), Ctrl+I, Ctrl+,,
Alt+Left (also from RadioButtons after the fix), Alt+F4, Alt+↓ in combo boxes, arrow keys in sidebar and menus. Not re-verified in this
phase (unchanged since Phase 11 and covered by view-model tests): Ctrl+A/Ctrl+C/Delete in lists, F5, preview zoom and page keys.
Shortcuts do not fire while a dialog is open (`Dialogs.IsOpen`) and typing in text fields is not intercepted (Ctrl+F/Ctrl+I/F5 are page
accelerators, Alt+Left is never a text-editing key).

**Defects found by the walks and fixed** (commits in PROGRESS.md):
1. Startup crash introduced and fixed within the phase: subscribing to `AccessibilitySettings.HighContrastChanged` throws in a desktop app.
2. Invisible tab stops: every plain `ItemsControl` was a tab stop with no UI Automation element (Dashboard 2, Recovery 3).
3. Focus after a system picker landed on the Back button (Import, Add folder, Export, Open package, Install).
4. Focus after Ctrl+, / Alt+Left / in-page links landed on the Back button.
5. Alt+Left did nothing while a RadioButton had focus.
6. Library rows announced only the file name; remove-tag / remove-from-collection buttons announced only the tag/collection name; tag
   colours were read as "#E74856"; the nine colour radio buttons had no name.
7. Two "Refresh" buttons on Settings, two "Cancel" buttons on Library, two "Items" boxes on Plugins.
8. Sync conflict rows did not say which value was local and which incoming; a refused package showed an English reason in Turkish.
9. Plugin permission check boxes: spoken name lacked the visible "(required)".
10. At 200 % text size the sidebar cut off its labels, and the library toolbar then cut off the Import button (found in the text-size
    check, §7).

## 6. Screen reader (Narrator)

**Owner-verified Narrator pass, 2026-11-22 23:16–23:20.** Narrator (Windows 11, Turkish Windows display language) was started by the
walk script, which then drove the five core flows with the keyboard only on an isolated synthetic library (English UI): (1) add a
referenced folder, (2) search and move into the results, (3) import a file, (4) create a collection, (5) Recovery actions and creating a
verified backup. The owner listened and confirmed that every flow was announced meaningfully (control name and role, outcome messages).
Their remark: some speech was Turkish although the app was English — Narrator speaks role names ("düğme") in the Windows display
language, and the file and folder pickers are Turkish Windows dialogs; ArchiveX's own texts were English. Narrator was stopped with
Win+Ctrl+Enter afterwards (its process cannot be ended from a normal process). Not covered by this pass: adding an item to a collection
from the context menu (a script error sent those keys to the sidebar; the same steps are verified by keyboard in §5), scan-mode reading,
verbosity settings, the Plugins and Devices & sync dialogs (their full UIA text was checked, §5). No audio was recorded.

What else is verified without listening: every control exposes a name, role and state through UI Automation (§3–§5); dialogs expose
title, explanation, consequences and button names as text; notifications are raised (log evidence, §1).

Checklist for a repeat or extended pass (Win+Ctrl+Enter; 15–20 minutes, synthetic data):
1. Add a referenced folder (Referenced Folders → Add folder…): button name, picker, scan-complete message.
2. Search the library (Ctrl+F, type, Enter): the result count is spoken without leaving the box; ↓ into the list reads "name, storage,
   availability".
3. Import a file (Import files…): "1 imported …" is spoken.
4. Create a collection (Ctrl+N) and add an item (Shift+F10 → Add to collection): dialog title and field, confirmation message.
5. Recovery: section headers, buttons, "Create a verified database backup" confirmation.
6. Plugins: install dialog (identity, unverified publisher, permissions, "stays disabled"), permission dialog (required/optional, state).
7. Devices & sync: conflict row ("on this device …, in the package …, decision needed"), decision buttons.

## 7. High contrast, display scaling, text scaling, reduced motion

With the owner's permission the global settings were changed for the duration of each check and restored right after (verified):

| Setting | How | Pages | Result |
|---|---|---|---|
| High contrast (Windows contrast theme, black) | `SystemParametersInfo(SPI_SETHIGHCONTRAST)` while ArchiveX was running | 18 + new-tag dialog, English | Theme applied live (no restart); 0 Axe errors; screenshots: text, borders, links, selection, disabled buttons, focus border of the text box readable; caption buttons in system colours; status keeps glyph + text. Tag colour dots stay coloured (always next to the tag name). |
| Text size 200 % | `HKCU\Software\Microsoft\Accessibility\TextScaleFactor` = 200 before start (title text 38 → 50 px confirmed the setting took effect) | 18 + dialog, English and Turkish | **Before the fix:** sidebar labels cut off ("Referenced Folde", "Background Task"); after widening the sidebar, the library toolbar cut off the Import button. **After the fix** (sidebar follows the text size; library details pane and compact toolbar follow page width and text size): 0 Axe errors, no interactive control outside the window, all labels readable in both languages; content text wraps. |
| Display scale | DisplayConfig DPI scale of the primary display; 200 % requested, Windows applied **175 %** (168 DPI) — the maximum for this 1920 × 1080 display | 18 + dialog, English and Turkish | 0 Axe errors, no control outside the window; the window (1,049 × 617 effective px) uses the compact sidebar, full toolbar, details pane; dialog fully visible. |
| Text 100 % after the fixes | default | 18, English | unchanged layout (details pane and full toolbar as before). |

**200 % display scaling itself could not be tested** on this machine (no display that offers it). The 175 % run with its 1,049 × 617
effective window is the closest available; together with the 200 % text run it exercises the same layout limits, but it is not the
200 % configuration the milestone names.

Reduced motion: implemented (§1) but not toggled in a walk; page transitions read `UISettings.AnimationsEnabled` at each navigation.
Visible focus: system focus visuals (never disabled, static test); seen in the screenshots of focused text boxes in dialogs (normal,
high contrast, 200 %). A screenshot series of keyboard focus on every control type was not taken (the desktop was in use by then).

## 8. Acceptance criteria (Phase 18)

| Criterion | Status | Evidence |
|---|---|---|
| Every page keyboard-operable with visible focus | **Met for operability** (all 18 pages, 20-step workflow); visible focus relies on the system focus visuals (static test) and was not judged on screenshots | §3, §5 |
| Automated scan: no errors on any page | **Met** for the scanned states (18 pages × 2 languages + 7 deep states), with the scanner limits in §2 | §4 |
| Narrator walkthrough of the core flows | **Met** (owner listened and confirmed all five flows; context-menu step of the collection flow not part of the Narrator run) | §6 |
| High contrast, 200 % display, 200 % text: no clipped/hidden controls | **Partly met**: high contrast ✔, 200 % text ✔ (after two fixes), display scaling ✔ at 175 % only — 200 % display not available on the test machine | §7 |
| Pseudo-localization reveals no hard-coded strings; en/tr parity | **Met** | LOCALIZATION.md §5 |
| Stored language preference survives upgrade (test) | **Met** (file written by 0.1.0-preview, Phase 11 and Phase 17 code; real app opened Turkish from the 0.1.0 file); MSIX upgrade itself not run | LOCALIZATION.md §7 |

## 9. Privacy and security of accessibility metadata

Accessible names contain what is visible anyway (file names, tag and collection names, device names). No secret is placed in a name or
help text: the pairing code is shown on screen by design and is spoken only when focused; LAN keys, tokens and passwords are never in the
UI tree. Untrusted names keep the Phase 9 treatment (`UntrustedText.ForDisplay`: bidi and control characters become visible markers),
also inside composed accessible names. Announcement texts are never logged. Keyboard and screen-reader paths go through the same
confirmations as the mouse (consequential dialogs default to Cancel; plugin install shows permissions and enables nothing; sync imports
need a decision per conflict; picker paths are only what the user typed).

## 10. Phase 19 additions (file operations)

New: Operations page, preview and comparison dialogs, Duplicates check boxes and clean-up button, background switch. Every control has a
localized accessible name (`XamlAccessibilityTests` pass for the new page); list rows in the dialogs are focusable items whose name is the
whole row ("photo.jpg, Copy and verify, D:\Archive\photo.jpg"); each copy's check box is named with its path ("Mark for the Recycle Bin:
…"); headings are marked (level 1 page title, level 2 counts and details). Cancel is the default button of every consequential dialog.
Announcements: plan summary when a preview opens, "started" on approval, the result when an operation finishes (Important when it did not
fully succeed), resume/roll back/pause/cancel. Progress updates are not announced. The 200 % display-scaling item of Phase 18 stays open.

## 11. Phase 20 additions (power tools)

- Rename dialog: every input has a header (its accessible name) and an AutomationId; the token reference is the template box's help
  text; validation and preset messages are polite live regions; check boxes carry their full text as names. The acknowledgement check
  box in previews has the sentence as its name; the approve button stays disabled (and is announced so) until it is ticked.
- Operations page: Undo…/Redo… buttons have visible text; the undo state is part of the row's accessible name; Ctrl+Z / Ctrl+Y work
  only on the selected row and never while a dialog is open. Settings → Power tools: a toggle with a header; presets list rows have
  names; the delete button's name includes the preset name.
- Verified: Axe.Windows scan of all 19 pages with power tools on (English): **0 errors**. Real-app UIA walk (scripts/walk) drove the
  rename dialog, previews and undo/redo by UI Automation patterns only. Not verified in Phase 20: Narrator speech, a keyboard-only walk
  of the new dialog with real key presses, high contrast and 200 % scaling of the new controls (the dialog uses standard controls and
  wraps its texts; the Phase 18 200 % display-scaling gap stays open).

## 12. V1 UI Redesign (between Phase 20 and Check #2; ADR-155)

- Every page title is a level-1 heading and every section header a level-2 heading (set once in `PageTitleStyle` and
  `SectionHeaderStyle`); before, only the Operations page marked its title. No accessible name, AutomationId or keyboard
  accelerator changed. The Dashboard's application data moved into an Expander (one new tab stop at the end of the page, opened
  with Enter or Space) whose header is its accessible name (`Dashboard_EnvExpander.Header`, en-US and tr-TR); the values inside are
  unchanged and still selectable.
- Colour is still never the only signal: icons that lost the accent colour (kind, storage, collection glyphs) always had a text
  equivalent in the row's accessible name or next to them. The content layer and side-panel brushes have high-contrast entries
  (`Tokens.xaml`).
- Verified: static XAML accessibility tests (all files) pass; Axe.Windows scan of all 19 pages (English, dark theme, synthetic library
  with 209 files): **0 errors**. Real-app screenshots of every page in dark and light theme, the Library at 860 px width (compact
  sidebar, details hidden) and in grid view.
- Not verified in this milestone: Narrator speech, a keyboard-only walk with real key presses, high contrast and 200 % text size
  (both need a change of Windows settings on the development PC). The changes are within shared styles and standard controls; these
  belong to the Check #2 accessibility verification, together with a visual check of the Turkish UI (no tr-TR screenshots were taken).

## Check #2 remediation (2026-11-28)
- **Confirmations (CHECK2-013, ADR-158):** every yes/no confirmation starts on Cancel and Enter means Cancel; focus is put back when a
  closing dialog leaves none; after deleting a tag or collection focus moves to the neighbouring row (or "New" when the list is empty).
  Live: the delete dialog opened with focus on Cancel. Focus after the last tag's deletion is not yet verified live.
- **Row buttons (CHECK2-027):** buttons inside Background Tasks, Recovery and Operations rows are named with their row
  ("Resume: Move of 3 file(s) to …").
- **Duplicates (CHECK2-016, CHECK2-037):** full paths wrap instead of being cut off; the toolbar wraps.
- **ArchiveX Trash:** keyboard path: arrows/Shift/Ctrl+A select rows, Tab reaches Restore; focus stays in the page after Restore.
- Axe.Windows: 0 errors on the pages and dialog states visited by the remediation walk. Narrator speech, high contrast, 200 % text and
  200 % display scaling are still **not verified**.
See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
