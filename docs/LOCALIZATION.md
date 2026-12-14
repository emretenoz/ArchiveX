# Localization (Phase 18)

How ArchiveX's user-interface text is organized, checked and extended. Shipped languages: **English (en-US)** and **Turkish (tr-TR)**.
No other language is shipped; right-to-left languages are assessed in ADR-141 only. Decisions: ADR-139 (fallback), ADR-140
(pseudo-localization), ADR-141 (RTL). Accessibility: `docs/ACCESSIBILITY.md`.

## 1. Resource architecture

- One MRT resource file per language: `src/ArchiveX.App/Strings/<language>/Resources.resw` (en-US is the default language,
  `NeutralLanguage`). 1,914 entries per language (2026-11-22; 1,879 before Phase 18), identical keys in both files.
- **XAML** uses `x:Uid="Key"`; the file holds `Key.Property` entries (`Library_ImportButton.Content`,
  `Library_ImportButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name`, `…ToolTipService.ToolTip`).
- **Code** uses `ILocalizer.GetString("Key")` / `Format("Key", args)` (Presentation; App implementation `ResourceLocalizer`, test
  implementation `ResourceFileLocalizer` that reads the same files and fails on a missing key). Formatting uses the current culture.
- **Keys built from enums** (`JobState_Running`, `Sync_Problem_OwnPackage`, `Plugins_Status_…`) are listed in
  `LocalizationResourceTests.Every_enum_derived_key_exists`; add the enum there when a new one becomes visible.
- Naming: `Page_Purpose[Kind]` — `Library_…`, `Sources_…`, `Sync_…`, `Plugins_…`, `Common_…` (shared), `A11y_…` (texts that only
  screen readers get), `Error_…`, `Menu_…`. Property suffixes follow the XAML property.
- Only text is localized. Numbers, dates, sizes and durations are formatted with `CultureInfo.CurrentCulture` (Windows regional format),
  which can differ from the display language: an English UI on a Turkish-region PC shows "1,5 KB" and "22.11.2026". This is the Windows
  convention and intended.

## 2. Language selection and persistence

`Settings → Display language`: System (default), English, Türkçe. Stored as `Language` in `settings.json` (`"System"`, `"English"`,
`"Turkish"`). Applied at startup before any XAML loads (`LanguageSetup` sets `PrimaryLanguageOverride`; "System" resolves to Turkish when
the Windows display language is Turkish, otherwise English). Changing it shows "Restart required" and takes effect after a restart — MRT
resolves `x:Uid` resources when pages are created, so a live switch would leave already-built pages in the old language. Unrelated
setting changes never touch `Language` (`SettingsService` updates are `with` copies; tested).

## 3. Fallback for a missing resource (ADR-139)

1. MRT picks the best candidate for the UI language; a key missing in tr-TR resolves to the en-US value (the default language).
2. A key missing in every language is a defect: `ResourceLocalizer` returns `[Key]`, logs a warning with the key (never a crash —
   Phase 15 learned that), and the tests below fail long before a release. The bracketed key is deliberately visible: hiding it would
   hide the defect.
3. Errors from lower layers are shown through `ErrorText` (localized per error kind). Known gap: messages of `ErrorKind.Domain`
   exceptions are shown as written (English) — see §9.

## 4. Adding a language

1. Copy `Strings/en-US` to `Strings/<bcp47>` (for example `de-DE`) and translate every value. Keep every format item exactly (`{0}`,
   `{1:N0}`), keep `{{`/`}}`, keep line breaks.
2. Add the language to `LanguagePreference`, `LanguageSetup.ToTag`, the Settings combo box (`Settings_Language…` resources) and
   `Package.appxmanifest` `<Resources>`.
3. Extend the tests: `LocalizationResourceTests` (parity uses en-US and tr-TR by name), `LocalizationQualityTests.Languages`, and
   the en/tr theory data of the presentation tests that assert localized text.
4. Run the pseudo-localization walk (§5) and the accessibility scan on the new language.
5. Review terminology with a native speaker; record the glossary in §6.
RTL languages need the work in ADR-141 first.

## 5. Pseudo-localization (ADR-140)

`PseudoLocalizer` (in `tools/ArchiveX.AccessibilityScan`, linked into the tests) turns English into a bracketed, accented, 40 % longer
variant: `Add folder…` → `⟦Àďď ƒöľďéŕ…····⟧`. Format items and escaped braces are left untouched.

Run it against the real app:
```powershell
dotnet build tools\ArchiveX.AccessibilityScan
tools\ArchiveX.AccessibilityScan\bin\Debug\net10.0-windows\ArchiveX.AccessibilityScan.exe pseudo src\ArchiveX.App\Strings\en-US\Resources.resw artifacts\pseudo-localization\tr-TR\Resources.resw
dotnet build src\ArchiveX.App -p:Platform=x64 -p:ArchiveXPseudoLocalization=true
```
Then start that build with an isolated `ARCHIVEX_DATA_DIR` whose `settings.json` says `"Language": "Turkish"`: every resource string is
pseudo text. Any visible text without `⟦ ⟧` is either data (file names, paths, versions, sizes) or a hard-coded string. Rebuild without
the property afterwards. The property replaces only the Turkish resources of that build, is refused together with a package build and
never appears in a release (the release script does not set it; `artifacts/` is git-ignored).

**Results (2026-11-22)** — UI Automation names and help texts of all 18 pages and seven deeper states (filter panel, item details, grid,
new-collection, new-tag, new-rule, new-schedule dialogs) were collected: hard-coded text found and fixed — the title-bar "X" logo
(now hidden from UI Automation), "px" in image dimensions and "WAL" in the Diagnostics database size. Remaining unmarked text is data or
belongs to Windows/WinUI (caption buttons, "Back", "Close navigation", system menu, scroll bar names — provided and localized by the
platform). Format strings survived pseudo-localization of every resource (`Every_resource_survives_pseudo_localization`). The walk does
not reach text that appears only in states it did not open (for example a failing plugin or a damaged database); those come from
resources by construction and are covered by the static tests below.

## 6. Turkish terminology

| English | Turkish | Note |
|---|---|---|
| favorite(s) | favori(ler) | Phase 18 replaced the mixed "sık kullanılan"; the search field is `favori:` |
| collection | koleksiyon | |
| tag | etiket | |
| referenced folder | başvurulan klasör | |
| managed archive / vault | yönetilen arşiv / kasa | |
| device | cihaz | not "aygıt" |
| plugin | eklenti | |
| backup | yedek | |
| conflict | çakışma | |
| duplicate | yinelenen | "{0} yinelenen öğe" |
| metadata | meta veri | |
| thumbnail | küçük resim | |

Casing follows Turkish rules (İ/i, I/ı): `LocalizationQualityTests` rejects typical invariant-casing mistakes ("Iptal"). The Phase 12
search keeps its own documented case handling (`ToUpperInvariant("ı")` stays `ı`, so "Kırmızı" and "KIRMIZI" are different tag keys);
Phase 18 did not change search semantics.

## 7. Upgrade compatibility

`SettingsUpgradeTests` read `settings.json` files **written by the real code** of earlier versions (fixtures and the program that wrote
them: `tests/ArchiveX.Infrastructure.Tests/Fixtures/Settings/README.md`): 0.1.0-preview (`20982c2`, the first distributable build),
Phase 11 (`9a1e29e`) and Phase 17 (`6477eac`, the parent of this phase). Language, theme, cache size, layout, onboarding and LAN settings
survive; newer settings get their defaults; changing the theme afterwards keeps the language. In the real app, the Phase 18 build started
with the 0.1.0-preview file showed the Turkish UI on every page. Not run: an installed-package (MSIX) upgrade — no package was installed.

## 8. Tests

| Test | What |
|---|---|
| `LocalizationResourceTests` (Phase 1+) | identical keys, no empty value, `{n}` parity, every `x:Uid`, every code key in the App, every enum-derived key |
| `LocalizationQualityTests` (Phase 18) | format items incl. alignment/format string, formatting with hostile arguments (braces, quotes, RTL text, 200+ characters) in both languages, no invisible/bidi characters, line-break parity, untranslated values (reviewed allow-list), Turkish dotted İ, glossary, every Presentation key, accessible names localized, pseudo-localization of every resource |
| `XamlAccessibilityTests.No_hard_coded_visible_text` | literal text in XAML attributes (reviewed allow-list: brand, units, separators) |
| `SettingsUpgradeTests` | §7 |
| Presentation tests in en-US and tr-TR | localized messages, row names, conflict rows, refused packages |

```powershell
dotnet test --project tests\ArchiveX.Integration.Tests -- --filter-class "*Localization*"
```

## 9. Known limitations

- Messages of `ErrorKind.Domain` exceptions (catalog rules, some job failures, `InvalidOperationException`/`ArgumentException` texts)
  are shown as written, in English, also in the Turkish UI. Most are guard clauses that users never see; the user-facing ones found in
  this phase (refused sync packages) were localized. A general fix needs error codes on those exceptions (Phase 19 candidate).
- Plural forms use "item(s)" / neutral Turkish forms; there is no plural rule engine. Turkish needs none for counts ("3 öğe").
- Dates and numbers follow the Windows regional format, not the display language (§1).
- Live language switching is not supported (restart).

## 10. Phase 19 terms

| English | Turkish | Note |
|---|---|---|
| file operation | dosya işlemi | Operations page: "İşlemler" |
| Recycle Bin | Geri Dönüşüm Kutusu | Windows name; never "çöp kutusu" (that is ArchiveX Trash) |
| roll back | geri al | only for unfinished operations |
| original | asıl dosya / aslı | |
| keep both | ikisini de koru | conflict choice |

174 new keys (en-US and tr-TR; 2,088 per language), including one sentence per `OperationIssue`, `OperationItemOutcome`, `OperationItemAction`,
`PlanProblem`, `ContentVerdict` and `StoragePresence` value (`Every_enum_derived_key_exists`). Activity rows `fileop.finished` and
`fileop.rolledback` have templates in both languages; the operation kind argument is localized.

## 11. Phase 20 terms (power tools)

| English | Turkish | Note |
|---|---|---|
| power tools | gelişmiş araçlar | Settings section and switch |
| rename (files on disk) | yeniden adlandır / yeniden adlandırma | not "ad değiştir" (Edit details changes the display name only) |
| naming template | adlandırma şablonu | |
| token | simge | `{name}`, `{n}` … stay untranslated |
| undo (a finished operation) | işlemi geri al / geri alma | distinct from roll back of an unfinished operation (*geri al*); states say "İşlem geri alındı" |
| redo | işlemi yinele / yineleme | "İşlem yinelendi" |
| preset | hazır ayar | |
| related file (RAW + JPEG, sidecar) | ilişkili dosya | |
| cannot be undone | geri alınamaz | |

125 new keys per language (2,213 per language), including one text per new `OperationIssue`, `PlanProblem`, `TemplateProblem` and
`WorkflowProblem` value. Texts that show literal tokens (`{name}`) write them as `{{name}}` and are read with `Format` (the
format-items test treats every value as a format string). Letter case in rename uses the UI language (`tr-TR`: `i → İ`, `ı → I`);
culture-independent casing would leave `ı` unchanged, so it is not the default.

## Check #2 remediation (2026-11-28)
- Turkish: **Undo = "Geri al"**, **Roll back (of an interrupted operation) = "Geri sar"** — every roll-back string uses "Geri sar"
  (CHECK2-014, `Check2WordingTests`).
- Turkish: "Analiz et" is the only term for Analyze ("Çözümle" removed, CHECK2-016).
- New strings (Trash, row action names, publisher change, executable-extension rename issue) exist in both languages.
- English internal error texts in some Turkish flows (CHECK2-015) are still open. See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).

### Round 2 (2026-11-28)
English application messages (approve, sync import, plugin install/update/export, file-operation row details — 38 messages) are shown
in the UI language through `DomainText` (CHECK2-015); an unmapped message gets a Turkish frame. A test fails when a mapped message no
longer exists in the source.
