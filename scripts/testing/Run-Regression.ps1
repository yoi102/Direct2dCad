# Runs the test projects one at a time. Excluded unless asked for:
# - Direct2dCad.Windows.IntegrationTests (-IncludeWindowsIntegration): real Direct2D, Direct3D (WARP on machines
#   without a GPU), WPF and OLE. CI runs it as its own job in managed-regression.yml, outside the coverage floors.
# - Direct2dCad.UiAutomation.Tests (-IncludeUiAutomation): starts the app and drives the real mouse and keyboard,
#   so it needs an unlocked interactive desktop nobody is using (windows-desktop.yml, self-hosted).
# - Its clipboard test CadImageAndOleClipboardContentEnterMovablePasteAndCanBePlaced (-IncludeClipboardTests):
#   it overwrites the system clipboard and cannot restore third-party OLE content, so it runs only on that
#   dedicated desktop.
#
# -ExcludeCategories / -IncludeCategories select xUnit Category traits, e.g. -ExcludeCategories Scale,Perf for pull
# requests and -IncludeCategories Scale,Perf for the scheduled run (scheduled-extended.yml). -BlameHangTimeout 5m
# makes a test that runs longer than that, or a crashing test host, fail with a mini dump beside its TRX.
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [switch] $CollectCoverage,
    [switch] $IncludeWindowsIntegration,
    [switch] $IncludeUiAutomation,
    [switch] $IsolateUiAutomation,
    [switch] $IncludeClipboardTests,
    [switch] $NoBuild,
    [string] $ResultsDirectory,
    [string[]] $ExcludeCategories,
    [string[]] $IncludeCategories,
    [string] $BlameHangTimeout
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
. (Join-Path $PSScriptRoot 'TestFilter.ps1')
$blameArguments = @(Get-BlameArguments $BlameHangTimeout)
$null = Get-TestFilter -IncludeCategories $IncludeCategories -ExcludeCategories $ExcludeCategories
& (Join-Path $PSScriptRoot 'Test-Architecture.ps1') -RepositoryRoot $root
& (Join-Path $PSScriptRoot 'Test-ArchitectureGuard.ps1')
& (Join-Path $PSScriptRoot 'Test-CoverageSummary.ps1')
& (Join-Path $PSScriptRoot 'Test-TestFilter.ps1')
& (Join-Path $PSScriptRoot 'Test-TestSummary.ps1')
& (Join-Path $root 'scripts/delivery/Test-ReleaseVersion.ps1')
& (Join-Path $root 'scripts/delivery/Test-ReleaseAssets.ps1')
& (Join-Path $root 'scripts/delivery/Test-LocalShortcut.ps1')
if (!$ResultsDirectory) {
    $ResultsDirectory = Join-Path $root "TestResults/regression-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
}
$ResultsDirectory = [System.IO.Path]::GetFullPath($ResultsDirectory)
if (!$NoBuild) {
    dotnet build (Join-Path $root 'Direct2dCad.slnx') -c $Configuration --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'The solution build failed.' }
}

$projects = @(Get-ChildItem -LiteralPath $root -Directory -Filter '*Tests' | ForEach-Object {
    Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj'
} | Sort-Object Name)
$failed = @()
foreach ($project in $projects) {
    $isUi = $project.BaseName -eq 'Direct2dCad.UiAutomation.Tests'
    if ($isUi -and !$IncludeUiAutomation) { continue }
    if ($project.BaseName -eq 'Direct2dCad.Windows.IntegrationTests' -and !$IncludeWindowsIntegration) { continue }
    $arguments = @('test', $project.FullName, '-c', $Configuration, '--no-build', '--nologo', '-v', 'minimal',
        '--logger', 'trx', '--results-directory', (Join-Path $ResultsDirectory $project.BaseName))
    if ($CollectCoverage -and !$isUi) { $arguments += '--collect:XPlat Code Coverage' }
    $clauses = @()
    if ($isUi -and !$IncludeClipboardTests) {
        Write-Warning 'Clipboard UI test excluded. Run it only in a dedicated test desktop with -IncludeClipboardTests.'
        $clauses += 'FullyQualifiedName!~CadImageAndOleClipboardContentEnterMovablePasteAndCanBePlaced'
    }
    $filter = Get-TestFilter -IncludeCategories $IncludeCategories -ExcludeCategories $ExcludeCategories -AdditionalClauses $clauses
    if ($filter) { $arguments += @('--filter', $filter) }
    $arguments += $blameArguments
    if ($isUi -and $IsolateUiAutomation) {
        $uiArguments = @{
            Configuration = $Configuration
            ResultsDirectory = (Join-Path $ResultsDirectory $project.BaseName)
        }
        if ($filter) { $uiArguments.Filter = $filter }
        try {
            & (Join-Path $PSScriptRoot 'Run-IsolatedUi.ps1') @uiArguments
        }
        catch {
            Write-Warning $_
            $failed += $project.BaseName
        }
        continue
    }
    dotnet @arguments
    if ($LASTEXITCODE -ne 0) { $failed += $project.BaseName }
}

$coverageFailure = $null
if ($CollectCoverage) {
    # The floors were measured without the Windows integration and UI projects, so the default run meets
    # them on its own; including those projects only raises coverage.
    try {
        & (Join-Path $PSScriptRoot 'Get-CoverageSummary.ps1') -ResultsDirectory $ResultsDirectory -OutputDirectory $ResultsDirectory `
            -FloorsFile (Join-Path $PSScriptRoot 'coverage-floors.json')
    }
    catch { $coverageFailure = $_.Exception.Message }
}
Write-Output "Results: $ResultsDirectory"
if ($failed.Count -gt 0) { throw "Failed test projects: $($failed -join ', ')" }
if ($coverageFailure) { throw $coverageFailure }
