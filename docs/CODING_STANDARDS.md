# Coding Standards

- C# latest, nullable enabled, file-scoped namespaces, `_camelCase` private fields (enforced by `.editorconfig`).
- Analyzers: `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, warnings are errors
  (the WinUI app project relaxes this only because generated XAML code is outside our control).
- Libraries use `ConfigureAwait(false)`; UI code does not.
- Format strings and logs use `CultureInfo.InvariantCulture` unless the text is user-facing (CA1305 is on).
- No user-visible strings in code or XAML: use `x:Uid` / `ILocalizer` with keys in both `en-US` and `tr-TR`.
- Never log file contents or secrets. Log paths only when needed for diagnostics.
- Filesystem code: stream large data with bounded buffers, never load whole files; never delete or overwrite user
  files; write-temp-then-replace for anything we own.
- Tests: one behaviour per test, descriptive `Snake_case_names`, filesystem tests only inside `TestDirectory`.
- No placeholder business logic that pretends to work. Unimplemented UI states say so explicitly.
- Persisted enum values are explicit and pinned by tests.
- Every dependency version lives in `Directory.Packages.props` and is documented in `docs/DEPENDENCIES.md`.
