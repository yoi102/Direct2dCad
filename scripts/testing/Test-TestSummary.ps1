$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot 'fixtures/trx'
$work = Join-Path ([IO.Path]::GetTempPath()) ('direct2dcad-test-summary-' + [Guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $work)
try {
    # Dumps are ignored by git, so the fixture copy gets one here.
    Copy-Item -Path (Join-Path $fixtures '*') -Destination $work -Recurse
    [IO.File]::WriteAllBytes((Join-Path $work 'integration/testhost_crashdump.dmp'), [byte[]]::new(16))
    $floors = Join-Path $work 'floors.json'
    @{ 'Direct2dCad.Fixture' = 70; 'Direct2dCad.Other' = 80; 'Direct2dCad.Missing' = 10 } | ConvertTo-Json | Set-Content -LiteralPath $floors -Encoding ascii
    $summary = Join-Path $work 'summary.md'
    Set-Content -LiteralPath $summary -Value '# Existing' -Encoding ascii
    $null = & (Join-Path $PSScriptRoot 'Write-TestSummary.ps1') -ResultsDirectory $work -Title 'Fixture' -SummaryPath $summary -FloorsFile $floors
    $text = Get-Content -LiteralPath $summary -Raw -Encoding UTF8
    $expected = @(
        '# Existing',
        '## Fixture (failed)',
        '| Direct2dCad.Fixture.Tests | 3 | 1 | 1 | 1 | 12.5 s |',
        '| Direct2dCad.Fixture.IntegrationTests | 1 | 1 | 0 | 0 | 2.0 s |',
        '| **All** | 4 | 2 | 1 | 1 | |',
        '### Failed tests (1)',
        '| Direct2dCad.Fixture.Tests | Direct2dCad.Fixture.Tests.Sample.Fails(value: "a\|b") | Assert.Equal() Failure: List&lt;int&gt; differs Expected: 1 \| Actual: 2 |',
        '- Direct2dCad.Fixture.IntegrationTests: The active test run was aborted. Reason: Test host process crashed',
        '- Dump: testhost_crashdump.dmp (0 MB)',
        '| Direct2dCad.Fixture | 2 | 3 | 66.67 | 70 (below) |',
        '| Direct2dCad.Other | 9 | 10 | 90 | 80 |',
        '| Direct2dCad.Missing | | | no data | 10 (below) |')
    foreach ($line in $expected) {
        if (!$text.Contains($line)) { throw "The test summary lacks: $line`n--- summary ---`n$text" }
    }
    if ($text.Contains('Sample.Passes') -or $text.Contains('Sample.Skipped')) { throw 'The test summary lists tests that did not fail.' }
    if ($text.Contains('[FAIL]')) { throw 'The test summary repeats xUnit [FAIL] log lines as test host errors.' }

    $empty = Join-Path $work 'empty'
    [void] (New-Item -ItemType Directory -Path $empty)
    $emptyText = (& (Join-Path $PSScriptRoot 'Write-TestSummary.ps1') -ResultsDirectory $empty, (Join-Path $work 'missing') -SummaryPath '') -join "`n"
    if (!$emptyText.Contains('## Test results (no results)') -or !$emptyText.Contains('No test results (TRX) were found.')) {
        throw "An empty results directory is not reported as such: $emptyText"
    }
}
finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
Write-Output 'Test summary regression passed.'
