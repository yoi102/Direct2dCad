$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot "../../TestResults/coverage-summary-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
& (Join-Path $PSScriptRoot 'Get-CoverageSummary.ps1') -ResultsDirectory (Join-Path $PSScriptRoot 'fixtures/coverage') -OutputDirectory $output
$files = @(Import-Csv -LiteralPath (Join-Path $output 'coverage-files.csv'))
$projects = @(Import-Csv -LiteralPath (Join-Path $output 'coverage-projects.csv'))
if ($files.Count -ne 1 -or $projects.Count -ne 1) { throw 'Source roots were not deduplicated or exclusions failed.' }
if ($files[0].Lines -ne 3 -or $files[0].Covered -ne 2 -or $files[0].Percent -ne 66.67) {
    throw 'Coverage hits from the same physical file were not merged correctly.'
}

# The fixture measures 66.67%: a floor below passes, a floor above or a floor for an assembly without
# data fails.
function Test-Floors([hashtable] $floors) {
    $floorsFile = Join-Path $output "floors-$([guid]::NewGuid().ToString('N')).json"
    $floors | ConvertTo-Json | Set-Content -LiteralPath $floorsFile -Encoding utf8
    try {
        & (Join-Path $PSScriptRoot 'Get-CoverageSummary.ps1') -ResultsDirectory (Join-Path $PSScriptRoot 'fixtures/coverage') -FloorsFile $floorsFile | Out-Null
        return $true
    }
    catch { return $false }
}
if (!(Test-Floors @{ 'Direct2dCad.Fixture' = 60 })) { throw 'A coverage floor below the measured value failed.' }
if (Test-Floors @{ 'Direct2dCad.Fixture' = 70 }) { throw 'A coverage floor above the measured value passed.' }
if (Test-Floors @{ 'Direct2dCad.Fixture' = 0; 'Direct2dCad.Missing' = 0 }) { throw 'A floor for an assembly without coverage data passed.' }
Write-Output 'Coverage summary regression passed.'
