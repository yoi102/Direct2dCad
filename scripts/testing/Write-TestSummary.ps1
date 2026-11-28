# Writes a Markdown summary of TRX results, failed tests, crash/hang dumps and the line-coverage table
# (coverage-projects.csv from Get-CoverageSummary.ps1) to the GitHub job summary, or to the console locally.
# It only reports: a failing test or coverage floor still fails the step that ran the tests.
param(
    [Parameter(Mandatory)] [string[]] $ResultsDirectory,
    [string] $Title = 'Test results',
    # Appended to; GitHub Actions sets GITHUB_STEP_SUMMARY. Without it the Markdown is only written to the output.
    [string] $SummaryPath = $env:GITHUB_STEP_SUMMARY,
    # Optional coverage-floors.json; adds a floor column to the coverage table.
    [string] $FloorsFile,
    [int] $MaximumFailures = 50
)

$ErrorActionPreference = 'Stop'

function Format-Cell([string] $Text, [int] $MaximumLength = 300) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return '' }
    $line = ($Text -replace '\s+', ' ').Trim()
    if ($line.Length -gt $MaximumLength) { $line = $line.Substring(0, $MaximumLength - 3) + '...' }
    return $line.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('|', '\|').Replace('`', "'")
}

function Get-ProjectName($File, $Run) {
    if ($File.Directory.Name -like '*Tests') { return $File.Directory.Name }
    $storage = @($Run.TestDefinitions.UnitTest | ForEach-Object { $_.storage } | Where-Object { $_ }) | Select-Object -First 1
    if ($storage) { return [IO.Path]::GetFileNameWithoutExtension($storage) }
    return $File.BaseName
}

$directories = @($ResultsDirectory | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Container) })
$trxFiles = @($directories | ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter *.trx -Recurse -File } | Sort-Object FullName)
$projects = [System.Collections.Generic.List[object]]::new()
$failures = [System.Collections.Generic.List[object]]::new()
$runErrors = [System.Collections.Generic.List[string]]::new()
foreach ($file in $trxFiles) {
    try { [xml] $xml = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 }
    catch { $runErrors.Add("$($file.Name): unreadable TRX ($($_.Exception.Message))"); continue }
    $run = $xml.TestRun
    $name = Get-ProjectName $file $run
    $counters = $run.ResultSummary.Counters
    $failed = 0
    foreach ($counter in @('failed', 'error', 'timeout', 'aborted')) { $failed += [int] $counters.$counter }
    $duration = ''
    if ($run.Times.start -and $run.Times.finish) {
        $seconds = ([DateTimeOffset]::Parse($run.Times.finish, [Globalization.CultureInfo]::InvariantCulture) -
            [DateTimeOffset]::Parse($run.Times.start, [Globalization.CultureInfo]::InvariantCulture)).TotalSeconds
        $duration = [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0:0.0} s', $seconds)
    }
    $projects.Add([pscustomobject]@{
        Project = $name; Total = [int] $counters.total; Passed = [int] $counters.passed; Failed = $failed
        Skipped = [int] $counters.notExecuted; Outcome = [string] $run.ResultSummary.outcome; Duration = $duration
    })
    foreach ($result in @($run.Results.UnitTestResult | Where-Object { $_ -and $_.outcome -in @('Failed', 'Error', 'Timeout', 'Aborted') })) {
        $failures.Add([pscustomobject]@{ Project = $name; Test = [string] $result.testName; Message = [string] $result.Output.ErrorInfo.Message })
    }
    # A crashed or hung test host is reported here rather than as a failed test. xUnit also logs every failed
    # test as an error line ending in [FAIL]; those are already in the failed-test table.
    foreach ($info in @($run.ResultSummary.RunInfos.RunInfo | Where-Object { $_ -and $_.outcome -eq 'Error' -and ([string] $_.Text) -notmatch '\[FAIL\]\s*$' })) {
        $runErrors.Add("${name}: $([string] $info.Text)")
    }
}
$dumps = @($directories | ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter *.dmp -Recurse -File })

$lines = [System.Collections.Generic.List[string]]::new()
$failedTotal = ($projects | Measure-Object Failed -Sum).Sum
$status = if ($trxFiles.Count -eq 0) { 'no results' } elseif ($failedTotal -gt 0 -or $runErrors.Count -gt 0) { 'failed' } else { 'passed' }
$lines.Add("## $Title ($status)")
$lines.Add('')
if ($trxFiles.Count -eq 0) {
    $lines.Add('No test results (TRX) were found.')
} else {
    $lines.Add('| Project | Total | Passed | Failed | Skipped | Duration |')
    $lines.Add('| --- | ---: | ---: | ---: | ---: | ---: |')
    foreach ($project in $projects) {
        $lines.Add("| $(Format-Cell $project.Project) | $($project.Total) | $($project.Passed) | $($project.Failed) | $($project.Skipped) | $($project.Duration) |")
    }
    $lines.Add("| **All** | $(($projects | Measure-Object Total -Sum).Sum) | $(($projects | Measure-Object Passed -Sum).Sum) | $failedTotal | $(($projects | Measure-Object Skipped -Sum).Sum) | |")
}
if ($failures.Count -gt 0) {
    $lines.Add('')
    $lines.Add("### Failed tests ($($failures.Count))")
    $lines.Add('')
    $lines.Add('| Project | Test | Message |')
    $lines.Add('| --- | --- | --- |')
    foreach ($failure in @($failures | Select-Object -First $MaximumFailures)) {
        $lines.Add("| $(Format-Cell $failure.Project) | $(Format-Cell $failure.Test 200) | $(Format-Cell $failure.Message) |")
    }
    if ($failures.Count -gt $MaximumFailures) { $lines.Add(''); $lines.Add("$($failures.Count - $MaximumFailures) more failed tests are in the TRX artifacts.") }
}
if ($runErrors.Count -gt 0 -or $dumps.Count -gt 0) {
    $lines.Add('')
    $lines.Add('### Test host errors')
    $lines.Add('')
    foreach ($runError in $runErrors) { $lines.Add("- $(Format-Cell $runError 500)") }
    foreach ($dump in $dumps) { $lines.Add("- Dump: $(Format-Cell $dump.Name) ($([math]::Round($dump.Length / 1MB, 1)) MB)") }
}

$coverageFiles = @($directories | ForEach-Object { Get-ChildItem -LiteralPath $_ -Filter coverage-projects.csv -Recurse -File })
if ($coverageFiles.Count -gt 0) {
    $floors = @{}
    if ($FloorsFile) {
        foreach ($floor in (Get-Content -LiteralPath $FloorsFile -Raw | ConvertFrom-Json).PSObject.Properties) { $floors[$floor.Name] = [double] $floor.Value }
    }
    foreach ($coverageFile in $coverageFiles) {
        $rows = @(Import-Csv -LiteralPath $coverageFile.FullName)
        $lines.Add('')
        $lines.Add("### Line coverage$(if ($coverageFiles.Count -gt 1) { " ($(Format-Cell $coverageFile.Directory.Name))" })")
        $lines.Add('')
        if ($floors.Count -gt 0) {
            $lines.Add('| Assembly | Covered | Lines | Line % | Floor % |')
            $lines.Add('| --- | ---: | ---: | ---: | ---: |')
        } else {
            $lines.Add('| Assembly | Covered | Lines | Line % |')
            $lines.Add('| --- | ---: | ---: | ---: |')
        }
        foreach ($row in $rows) {
            $cells = "| $(Format-Cell $row.Project) | $($row.Covered) | $($row.Lines) | $($row.Percent) |"
            if ($floors.Count -gt 0) {
                $floor = if ($floors.ContainsKey($row.Project)) {
                    $mark = if ([double] $row.Percent -lt $floors[$row.Project]) { ' (below)' } else { '' }
                    "$($floors[$row.Project])$mark"
                } else { '' }
                $cells += " $floor |"
            }
            $lines.Add($cells)
        }
        foreach ($missing in @($floors.Keys | Where-Object { $_ -notin @($rows | ForEach-Object { $_.Project }) } | Sort-Object)) {
            $lines.Add("| $(Format-Cell $missing) | | | no data | $($floors[$missing]) (below) |")
        }
    }
}

$markdown = ($lines -join "`n") + "`n"
if ($SummaryPath) { [IO.File]::AppendAllText($SummaryPath, $markdown, [Text.UTF8Encoding]::new($false)) }
Write-Output $markdown
