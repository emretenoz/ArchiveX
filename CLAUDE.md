# ArchiveX — rules for Claude

## Testing and CI (ADR-142)
- CI (`.github/workflows/build.yml`) does **not** run on pushes to `main`. It runs only on pull requests (skipped when a PR changes
  only `docs/**` or Markdown files) and when started by hand. A push to `main` is therefore unverified unless you verify it.
- Before every push that changes code, tests, scripts, project files or the workflow, run the full suite locally and confirm
  0 failed: `dotnet test --solution ArchiveX.sln` (about 2 minutes on the development machine). Before a phase is merged, run the
  release pipeline locally: `powershell -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1`.
- Documentation-only commits need no test run.
- Start a CI run only when it is needed as evidence (end of a phase, before a merge into `main`) and the owner agrees:
  `gh workflow run build.yml --ref <branch>`. One run takes about 30 minutes and counts double against the private-repository
  Windows minutes; do not start runs to "just check".
- Never cancel or restart a running CI run unless the owner asks.
- Uploaded artifacts are kept 3 days (each package is about 63 MB; the Actions storage quota has been exhausted once).
- The repository stays private until Check #2; revisit these rules when it becomes public.
