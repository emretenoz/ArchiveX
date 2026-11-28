# ArchiveX — V1 UI Redesign (design)

Date: 2026-11-28. Milestone: **V1 UI Redesign**, after Phase 20 and before Check #2 (not Phase 21, which is reserved for local AI).
Owner brief: "ArchiveX — V1 Visual Design Direction" (quiet premium, professional Windows 11 software) plus the owner's
clarification of 2026-11-28.

## 1. Intent

Check #2 must audit the interface that ships in V1, so the visual work happens now. The current UI (Phase 11, Phase 18) is
good: this milestone **refines and unifies** it. It is not a reset. Success means the app reads as a mature, calm, premium
Windows productivity application, with clearer hierarchy, more consistent spacing and a Library that is the most polished
screen. Nothing it could do before is lost.

## 2. Goals, non-goals, anti-goals

**Goals**
- A small, explicit design system (typography, spacing, colour, radii, component states, motion) in `Styles/`, used by every
  page through shared keys.
- Refined shell (title bar, sidebar grouping, content surface), Library (density, columns, details pane) and Dashboard
  (fewer, quieter boxes).
- Every page uses the same header, section, surface, settings-row and empty-state conventions.
- Each significant visual change is documented with the usability reason (`docs/UI_UX.md` §2a).

**Non-goals**
- New features, new view models, changed commands, changed shortcuts, changed confirmations or wording of safety texts.
- Replacing working WinUI controls with custom controls "to look different".
- New fonts, icon sets or a custom theming engine. Brand artwork stays a Check #2 item.

**Anti-goals** (a failure even if it builds)
- Lower information density in the Library, or a hidden action that was visible before.
- Acrylic/glass surfaces on working areas, glow, gradients, decorative motion, bouncy transitions.
- Any regression in keyboard navigation, Narrator names, high contrast, text scaling to 200 %, localization (en-US, tr-TR) or
  the UI-thread discipline.

## 3. Constraints

WinUI 3 / Windows App SDK as today; MVVM boundaries unchanged (XAML and resources only, plus code-behind only where a
visual state already lives there); all static XAML tests (`XamlAccessibilityTests`, `XamlBindingRulesTests`) keep passing; new
user-visible text goes into both `Resources.resw` files; high contrast uses system brushes (no hard-coded colour without a
HighContrast dictionary entry); verification in the running app with synthetic data only (`%TEMP%\ArchiveX.Tests`).

## 4. Approaches considered

1. **Refine through shared resources, then targeted page edits (chosen).** The 17 pages already route most styling through
   `CardStyle`, `SectionHeaderStyle`, `CardLabelStyle`, `MutedBodyStyle`, `PagePadding` (300+ uses). Redefining those keys on a token
   layer and adding a few component styles changes the whole app consistently; page edits are limited to structure that
   tokens cannot express (Library rows and details pane, Dashboard overview, shell). Lowest risk to behaviour and
   accessibility; matches "do not rebuild working components".
2. **Per-page restyle.** Each page edited by hand. Rejected: the brief forbids per-page invention, and it multiplies the risk of
   accessibility regressions.
3. **Custom control library (templated `PageHeader`, `SettingsCard`, `DataTable` controls).** Rejected for V1: new control
   code, new automation peers and new tests for no visible gain over styles; it would also replace working components.

## 5. Design system

Files: `Styles/Tokens.xaml` (values and theme brushes), `Styles/Components.xaml` (styles), `Styles/Theme.xaml` (converters and
the existing syntax brushes; merges nothing itself). `App.xaml` merges Tokens → Components → Theme.

### 5.1 Typography (Segoe UI Variable, the WinUI default; no new fonts)

| Role | Key | Size / weight | Notes |
|---|---|---|---|
| Page title | `PageTitleStyle` | 24 / SemiBold (Display optical size) | was 28 (`TitleTextBlockStyle`); 24 leaves more rows visible and matches Settings-class Windows apps |
| Page subtitle | `MutedBodyStyle` | 14 / Regular, secondary | unchanged key |
| Section header | `SectionHeaderStyle` | 14 / SemiBold | spacing 24 above, 8 below (was 20/8): sections separate by space, not lines |
| Panel title | `PanelTitleStyle` | 16 / SemiBold | details pane name, dialog-like panels (was `SubtitleTextBlockStyle` 20) |
| File name | Body | 14 / Regular, primary | |
| Metadata, labels | `CardLabelStyle` | 12 / Regular, secondary | unchanged key |
| Column header | `ColumnHeaderStyle` | 12 / SemiBold, secondary | table columns in the Library |
| Statistic value | `StatValueStyle` | 20 / SemiBold | Dashboard overview |
| Sizes in the Library list | Body 13, right-aligned | | Segoe UI digits are tabular by default, so sizes align by digit without a separate style |

### 5.2 Spacing (4 px grid)

`SpaceXS 4`, `SpaceS 8`, `SpaceM 12`, `SpaceL 16`, `SpaceXL 24`, `SpaceXXL 32`. Page padding `32,20,32,32` (was
`36,24,36,36`); narrow library `16,12,16,16` unchanged. Surface padding 16 (`CardStyle`), compact rows 12,8.

### 5.3 Radii

Controls 4 (WinUI `ControlCornerRadius`), surfaces 8 (`SurfaceCornerRadius`, = `OverlayCornerRadius`), thumbnails 4, chips fully
rounded. Hard-coded radii (3, 5, 6) are replaced by these.

### 5.4 Colour

- Neutral surfaces from the system brushes. Shell: Mica behind the title bar and sidebar only; the content area is an
  opaque layer (`LayerFillColorDefaultBrush`) with a 1 px `CardStrokeColorDefaultBrush` edge and an 8 px top-left radius, the
  standard Windows 11 arrangement (Settings, File Explorer). Working surfaces are opaque; no acrylic is added.
  *As built:* WinUI 2.6's NavigationView already draws this layer, so the screen did not change; `Tokens.xaml` now states the
  values explicitly (including a high-contrast dictionary) so a future WinUI default cannot silently change them.
- One accent: the existing teal ramp, unchanged. Accent use is limited to the primary action per view, selection, focus, links
  and progress. Kind and storage icons in lists become **secondary text colour** (they were accent, which made every row
  compete with the selection).
- Semantic: `SystemFillColorSuccess/Caution/Critical` brushes, always with an icon or text (never colour alone). Favourite star
  keeps the caution (gold) colour; it has a text equivalent in the accessible name.
- Dividers: `DividerStrokeColorDefaultBrush`, 1 px.

### 5.5 Component states

WinUI default control states are kept (hover, pressed, disabled, focus). Additions: `ToolbarIconButtonStyle` / `ToolbarIconToggleStyle`
(32 × 32 icon buttons; the toggle keeps a visible checked state), list row hover/selection from `ListViewItem` defaults (calm
accent pill). Focus visuals are never switched off (test-enforced).

### 5.6 Motion

Durations `MotionFast 0:0:0.083`, `MotionNormal 0:0:0.167` (WinUI's own `ControlFastAnimationDuration` / `ControlNormal…`). Uses:
existing filter-panel fade/slide (167 ms), `RepositionThemeTransition`, default page navigation (`EntranceNavigationTransition`
– subtle). No new decorative motion. Animations already stop when Windows animations are off (`UISettings.AnimationsEnabled`),
and theme transitions follow that setting.

## 6. Shell

- Title bar: 18 px app mark (was 20; small radius token 4), app name in Caption, unchanged drag region.
- Sidebar: unchanged items, order, separators and width (`AdaptiveLayout.SidebarWidth`, which grows with the Windows text size).
  *Tried and rejected:* section headers ("Library", "Organize", "Maintenance") in place of the separators. WinUI's
  `NavigationViewItemHeader` has a fixed 40 px height and is hidden from UI Automation (`AccessibilityView="Raw"`), so the
  three headers pushed Recovery, Activity and Diagnostics below the fold at 900 px and gave Narrator users nothing.
- Content: opaque layer surface as in §5.4.

## 7. Library (most attention)

- Header: title (24) with the item count on the same baseline line as secondary text; subtitle unchanged.
- Toolbar: search, Filters, sort, direction | spacer | grid toggle, refresh as 32 × 32 toolbar buttons, Import as the one
  accent button. Same controls, names, shortcuts.
- List: column header row (`ColumnHeaderStyle`) with a divider below; rows 36 px thumbnail (was 44) and 4 px vertical padding,
  ≈ 46 px row height (was ≈ 56) → about 20 % more rows on screen; kind/storage icons in secondary colour; size in tabular
  figures right-aligned; added date in secondary text. Columns: Name, Size, Added (unchanged set).
- Vertical rhythm: the page grid had `RowSpacing="12"` across five rows, three of which are usually empty (filter panel,
  import progress, message), so 36 px of blank space sat between the toolbar and the list. Each block now owns its bottom
  margin, and the InfoBars collapse when closed.
- Selection bar: unchanged (subtle fill, count, select all, clear), slightly tighter padding.
- Details pane: a plain panel with a leading 1 px divider instead of a boxed card; name in `PanelTitleStyle`; preview frame
  radius 8; primary actions (Preview accent, Open) in one row; metadata as a label/value grid (label column 104 px);
  sections (Content, Tags, Collections, Similar, Locations) separated by space and section headers; file operations grouped
  at the bottom. Every existing control stays.
- Grid view: tile radius 8, 4 px tile padding, icons in secondary colour, badge unchanged.
- Empty state: shared `EmptyState` layout (glyph 32 secondary, title, one sentence, action).

## 8. Dashboard

- The four statistic cards become one **overview strip**: one surface, four cells separated by dividers, label above, value in
  `StatValueStyle`, hint below. Same numbers and texts.
- The status sections (recent imports, sources, background tasks, integrity, backups) keep their two-column layout and links,
  with the shared section header and surface.
- "Application data" (folder paths, version, schema) moves into a collapsed `Expander` at the bottom: support information
  stays one click away and stops taking a fifth of the first screen.

## 9. Other pages

Settings, Collections, Tags, Sources, Duplicates, Automation, Device Sync, Plugins, Integrity, Background Tasks,
Operations, Recovery, Activity, Diagnostics, Preview overlay and dialogs: page title → `PageTitleStyle`; literal radii and
icon sizes → tokens; accent-coloured decorative glyphs → secondary (accent stays on primary actions and status); empty
states → shared layout. Structure is otherwise unchanged.

## 10. Verification

1. `dotnet build`, full `dotnet test --solution ArchiveX.sln`, 0 failed.
2. Real app with a synthetic library (CrashHelper `seed-walk`): screenshots of every page, light and dark, before and after,
   at 1440 × 900; Library at narrow width and 200 % text; high contrast spot-check.
3. Axe.Windows scan (`scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1`) with the same 0-error result as Phase 18.
4. Local release pipeline `scripts/release/Build-ArchiveXRelease.ps1`.

## 11. Left to the builder

Exact pixel values within the token scale, which pages need an empty-state conversion, and the wording of the three sidebar
headers (en-US / tr-TR), as long as §2 holds.

Process note: the owner authorised autonomous execution, so this document serves as both design and implementation order
(§5 → §6 → §7 → §8 → §9 → §10). No separate plan document was written. Results and evidence: `docs/PROGRESS.md`
(V1 UI Redesign entry) and `docs/images/v1-ui-redesign-before-after.png`.
