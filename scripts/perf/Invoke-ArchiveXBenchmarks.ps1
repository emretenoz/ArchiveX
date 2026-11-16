<#
.SYNOPSIS
  Runs the Phase 8 benchmark suite (opt-in tests) and writes one Markdown report.

.DESCRIPTION
  Benchmarks are ordinary test methods in the "Benchmark" category that skip themselves unless ARCHIVEX_BENCH=1 (or
  ARCHIVEX_STRESS=1). This script sets the variables, builds Release, runs the selected suites one after another and
  collects their Markdown tables in -Output. Nothing touches the user's ArchiveX data:
    * catalog benchmarks use synthetic records in isolated %TEMP%\ArchiveX.Tests\<guid> libraries, copied from cached
      templates in %TEMP%\ArchiveX.Bench (synthetic data only; delete the folder to regenerate);
    * scan benchmarks generate files under %TEMP%\ArchiveX.Tests\<guid> and delete them afterwards;
    * the thumbnail cache benchmark writes synthetic entries into an isolated cache folder.
  See docs/PERFORMANCE.md for methodology and interpretation.

.PARAMETER Sizes     Catalog sizes (records). Default 10000,100000; -Stress adds 500000,1000000.
.PARAMETER Files     Files generated for the scan benchmark. Default 20000 (100000 with -Stress).
.PARAMETER Stress    Also run 500k/1M catalogs, 100k files and 100k cache entries (tens of minutes, ~4 GB temp disk).
.PARAMETER Suites    Any of Catalog, Plans, Scan, Thumbnails, Stress (default: all but Stress).
.PARAMETER Output    Report file (default: artifacts\perf\benchmarks-<UTC stamp>.md, ignored by git).
.PARAMETER NoBuild   Use the existing Release build.

.EXAMPLE
  .\scripts\perf\Invoke-ArchiveXBenchmarks.ps1
.EXAMPLE
  .\scripts\perf\Invoke-ArchiveXBenchmarks.ps1 -Stress -Suites Catalog,Scan
#>
[CmdletBinding()]
param(
    [int[]]$Sizes,
    [int]$Files,
    [switch]$Stress,
    [ValidateSet('Catalog', 'Plans', 'Scan', 'Thumbnails', 'Stress')]
    [string[]]$Suites = @('Catalog', 'Plans', 'Scan', 'Thumbnails'),
    [string]$Output,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
if (-not $Output) {
    $Output = Join-Path $root ("artifacts\perf\benchmarks-{0:yyyyMMdd-HHmmss}.md" -f [DateTime]::UtcNow)
}

New-Item -ItemType Directory -Force -Path (Split-Path $Output) | Out-Null
$env:ARCHIVEX_BENCH = '1'
$env:ARCHIVEX_PERF_OUT = $Output
$env:DOTNET_CLI_UI_LANGUAGE = 'en'
if ($Stress) { $env:ARCHIVEX_STRESS = '1' } else { Remove-Item Env:ARCHIVEX_STRESS -ErrorAction SilentlyContinue }
if ($Sizes) { $env:ARCHIVEX_BENCH_SIZES = ($Sizes -join ',') } else { Remove-Item Env:ARCHIVEX_BENCH_SIZES -ErrorAction SilentlyContinue }
if ($Files) { $env:ARCHIVEX_BENCH_FILES = "$Files" } else { Remove-Item Env:ARCHIVEX_BENCH_FILES -ErrorAction SilentlyContinue }

$cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name
$ram = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
$commit = (& git -C $root rev-parse --short HEAD 2>$null)
@(
    "# ArchiveX benchmark run",
    "",
    "- UTC: $([DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm'))  commit: $commit",
    "- Machine: $cpu, $([Environment]::ProcessorCount) logical CPUs, $ram GB RAM, $([Environment]::OSVersion.VersionString)",
    "- Suites: $($Suites -join ', ')  stress: $([bool]$Stress)",
    ""
) | Set-Content -Path $Output -Encoding utf8

Push-Location $root
try {
    if (-not $NoBuild) {
        & dotnet build ArchiveX.sln -c Release -warnaserror | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Release build failed ($LASTEXITCODE)." }
    }

    $runs = @{
        Catalog    = @('tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj', '*CatalogBenchmarks')
        Plans      = @('tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj', '*QueryPlanReport')
        Scan       = @('tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj', '*ScanBenchmarks')
        Thumbnails = @('tests\ArchiveX.Preview.Tests\ArchiveX.Preview.Tests.csproj', '*ThumbnailCacheBenchmarks')
        Stress     = @('tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj', '*StressTests')
    }
    $failed = @()
    foreach ($suite in $Suites) {
        $project, $class = $runs[$suite]
        Write-Host "== $suite ($class)" -ForegroundColor Cyan
        & dotnet test --project $project -c Release --no-build -- --filter-class $class | Out-Host
        if ($LASTEXITCODE -ne 0) { $failed += $suite }
    }

    Write-Host "Report: $Output"
    if ($failed.Count -gt 0) { throw "Benchmark suites failed: $($failed -join ', ')" }
}
finally {
    Pop-Location
}
