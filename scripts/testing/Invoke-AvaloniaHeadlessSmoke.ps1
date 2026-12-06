# Runs the Avalonia app's headless smoke (--smoke-test-headless) against an executable, normally the NativeAOT
# publish, with settings and recovery in empty folders, so the user's own settings are never read or written. Fails
# unless the app exits with 0 and its report says "Failure": null. It shows no window and needs no input.
param(
    [Parameter(Mandatory)] [string] $Executable,
    # Must be new or empty: the smoke writes its fixtures (e.g. smoke.dxf) beside the report and fails if they exist.
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [int] $TimeoutSeconds = 900,
    # Also require the report to say the executable is a NativeAOT build.
    [switch] $RequireNativeAot,
    # Extra app arguments after the report path, e.g. --allow-managed-smoke for a managed (non-AOT) Debug build.
    [string[]] $ExtraArguments = @()
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$root = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $root) -and @(Get-ChildItem -LiteralPath $root -Force).Count -gt 0) {
    throw "Use a new or empty output directory; the smoke refuses to overwrite its fixtures: $root"
}
$smokeDirectory = Join-Path $root 'smoke'
$settingsDirectory = Join-Path $root 'settings'
$recoveryDirectory = Join-Path $root 'recovery'
[void] (New-Item -ItemType Directory -Force -Path $smokeDirectory, $settingsDirectory, $recoveryDirectory)
$report = Join-Path $smokeDirectory 'report.json'

$oldSettings = $env:DIRECT2DCAD_SETTINGS_DIRECTORY
$oldRecovery = $env:DIRECT2DCAD_RECOVERY_DIRECTORY
$oldUpdateCheck = $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK
try {
    $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $settingsDirectory
    $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $recoveryDirectory
    # The smoke switch already keeps the app from asking GitHub for updates; this makes it explicit.
    $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK = '1'
    $started = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $exe -ArgumentList (@('--smoke-test-headless', ('"' + $report + '"')) + $ExtraArguments) -WindowStyle Hidden -PassThru
    if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.Kill()
        throw "The headless smoke did not finish within $TimeoutSeconds seconds."
    }
    $exitCode = $process.ExitCode
}
finally {
    $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $oldSettings
    $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $oldRecovery
    $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK = $oldUpdateCheck
}

if (!(Test-Path -LiteralPath $report -PathType Leaf)) { throw "The headless smoke exited with $exitCode and wrote no report: $report" }
$result = Get-Content -LiteralPath $report -Raw -Encoding UTF8 | ConvertFrom-Json
if (@($result.PSObject.Properties.Name) -notcontains 'Failure') { throw "The smoke report has no Failure entry: $report" }
if ($null -ne $result.Failure) { throw "The headless smoke failed: $($result.Failure)" }
if ($exitCode -ne 0) { throw "The headless smoke reported no failure but exited with $exitCode." }
if ($RequireNativeAot -and !$result.NativeAot) { throw 'The smoke report says the executable is not a NativeAOT build.' }
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
if ($result.ExecutableSha256 -and $result.ExecutableSha256 -ne $hash) {
    throw "The smoke report belongs to another executable ($($result.ExecutableSha256), expected $hash)."
}
# A managed run (-ExtraArguments --allow-managed-smoke) passes one check fewer than a NativeAOT one: the report says so.
$skipped = @($result.Skipped | Where-Object { $_ })
Write-Output "Headless smoke passed: $(@($result.Passed).Count) checks ($($skipped.Count) skipped) in $([math]::Round($started.Elapsed.TotalSeconds)) s; NativeAOT $([bool] $result.NativeAot); SHA256 $hash"
foreach ($reason in $skipped) { Write-Output "Skipped: $reason" }
Write-Output "Report: $report"
