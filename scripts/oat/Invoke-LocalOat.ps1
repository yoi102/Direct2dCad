# Operational acceptance run on this machine, without installing anything. The portable package under test runs
# from a fresh folder with its own settings and recovery directories (DIRECT2DCAD_SETTINGS_DIRECTORY and
# DIRECT2DCAD_RECOVERY_DIRECTORY) and is driven over its loopback MCP endpoint, so the installed copies, the user's
# settings and the user's recovery copies are never touched. Works with both editions (Direct2dCad.exe or
# Direct2dCad.Avalonia.exe). Verified on Windows PowerShell 5.1; written to run on PowerShell 7 but not yet run there.
#
# Scenarios:
#   lifecycle  draw and save; make unsaved edits; wait for the recovery capture; kill the process; relaunch; the
#              recovery copy holds the unsaved state and the saved file holds the saved state; a drawing passed on
#              the command line (what a file association does) opens at start.
#   upgrade    (with -PreviousPackage) an older release draws a mixed drawing on its own layer, changes a
#              preference, saves, then is killed with an unsaved edit. The package under test starts on the same
#              profile and must keep the preference, list and open the older recovery copy, open the older file
#              with the same entity and layer counts, and save it again in its own format.
#
# Windows appear on the desktop while the app runs; the script never sends mouse or keyboard input.
# MSI install, upgrade and uninstall are covered by Test-MsiLifecycle.ps1, which changes the machine.
param(
    # Portable ZIP or unpacked folder of the build under test (relative paths start at the current folder).
    [Parameter(Mandatory)][string]$Package,
    # Portable ZIP or unpacked folder of an earlier release of the same edition. Adds the upgrade scenario.
    [string]$PreviousPackage,
    # A fresh folder for the unpacked packages, profiles, drawings and results. Defaults to TestResults/oat-<time>
    # under the repository.
    [string]$OutputDirectory,
    [int]$Port = 39555,
    # The app captures recovery copies every 60 seconds; the wait must cover one capture.
    [int]$RecoveryWaitSeconds = 80
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module (Join-Path $PSScriptRoot 'OatCommon.psm1') -Force
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = 'TestResults/oat-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') }
$root = [IO.Path]::GetFullPath([IO.Path]::Combine($repoRoot, $OutputDirectory))
if (Test-Path -LiteralPath $root) { throw "Use a fresh output folder: $root" }
$resultsDirectory = Join-Path $root 'results'

function Expand-OatPackage([string]$Source, [string]$Target) {
    $fullSource = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Source)
    if (Test-Path -LiteralPath $fullSource -PathType Container) { $directory = $fullSource }
    else { Expand-Archive -LiteralPath $fullSource -DestinationPath $Target; $directory = $Target }
    # The WPF ZIP holds the program at its root; the Avalonia ZIP holds one folder named after the build.
    $folders = @($directory) + @(Get-ChildItem -LiteralPath $directory -Directory | ForEach-Object FullName)
    foreach ($folder in $folders) {
        foreach ($name in 'Direct2dCad.Avalonia.exe', 'Direct2dCad.exe') {
            $candidate = Join-Path $folder $name
            if (Test-Path -LiteralPath $candidate) {
                return [pscustomobject]@{ Executable = $candidate; Version = (Get-Item -LiteralPath $candidate).VersionInfo.ProductVersion; Source = $fullSource }
            }
        }
    }
    throw "No Direct2dCad.exe or Direct2dCad.Avalonia.exe at the top of $fullSource or in its top-level folders."
}

function New-OatProfile([string]$Name) {
    $directory = Join-Path $root "profiles/$Name"
    $oatProfile = [pscustomobject]@{ Settings = (Join-Path $directory 'settings'); Recovery = (Join-Path $directory 'recovery') }
    $null = New-Item -ItemType Directory -Force -Path $oatProfile.Settings, $oatProfile.Recovery
    return $oatProfile
}

function Start-OatProfileApp($Build, $OatProfile, [string[]]$Files = @()) {
    Start-OatApp -Executable $Build.Executable -SettingsDirectory $OatProfile.Settings -RecoveryDirectory $OatProfile.Recovery -Files $Files
}

function Get-OatCrashLogs($OatProfile) {
    @(Get-ChildItem -LiteralPath (Join-Path $OatProfile.Settings 'logs') -Filter 'crash-*.log' -ErrorAction SilentlyContinue | ForEach-Object Name)
}

function Wait-OatRecoveryCapture($OatProfile) {
    Write-OatLog "waiting $RecoveryWaitSeconds s for the recovery capture"
    Start-Sleep -Seconds $RecoveryWaitSeconds
    return @(Get-ChildItem -LiteralPath $OatProfile.Recovery -Filter '*.d2cad' -File | ForEach-Object Name)
}

function Invoke-LifecycleScenario($Build) {
    $scenario = 'lifecycle'
    $oatProfile = New-OatProfile $scenario
    $drawing = Join-Path $root "drawings/$scenario.d2cad"
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $drawing)

    $app = Start-OatProfileApp $Build $oatProfile
    Add-OatResult $scenario 'launch and MCP ready' $true @{ seconds = $app.Seconds; server = $app.Server }
    Open-OatEmptyDocument
    Invoke-OatTool 'add_line' @{ x1 = 0; y1 = 0; x2 = 100; y2 = 0 } | Out-Null
    Invoke-OatTool 'add_line' @{ x1 = 100; y1 = 0; x2 = 100; y2 = 50 } | Out-Null
    Invoke-OatTool 'add_circle' @{ center_x = 50; center_y = 25; radius = 10 } | Out-Null
    Invoke-OatTool 'save_document' @{ file_path = $drawing; interactive = $false } | Out-Null
    $saved = Get-OatCounts
    Add-OatResult $scenario 'draw and save' ((Test-Path -LiteralPath $drawing) -and $saved.Total -eq 3) @{ entities = $saved.Total; bytes = (Get-Item -LiteralPath $drawing).Length }

    Invoke-OatTool 'add_line' @{ x1 = 0; y1 = 50; x2 = 100; y2 = 50 } | Out-Null
    Invoke-OatTool 'add_circle' @{ center_x = 20; center_y = 25; radius = 5 } | Out-Null
    $dirty = Get-OatCounts
    $captured = Wait-OatRecoveryCapture $oatProfile
    Add-OatResult $scenario 'recovery copy written while running' ($captured.Count -ge 1) @{ files = $captured }
    Stop-OatApp $app
    Add-OatResult $scenario 'kill with unsaved edits' $true @{ entitiesAtKill = $dirty.Total }

    $app = Start-OatProfileApp $Build $oatProfile
    Add-OatResult $scenario 'relaunch after the kill' $true @{ seconds = $app.Seconds }
    $copies = @((Invoke-OatTool 'list_recovery_copies').copies | Where-Object { $_ })
    Add-OatResult $scenario 'recovery copy listed' ($copies.Count -eq 1) @{ copies = @($copies | ForEach-Object { @{ name = $_.name; source_path = $_.source_path; saved_at = $_.saved_at } }) }
    if ($copies.Count -ge 1) {
        Invoke-OatTool 'open_recovery_copy' @{ recovery_id = $copies[0].recovery_id } | Out-Null
        $recovered = Get-OatCounts
        Add-OatResult $scenario 'recovery copy holds the unsaved state' ($recovered.Key -eq $dirty.Key) @{ recovered = $recovered.Key; expected = $dirty.Key }
    }
    $open = Open-OatFromDisk $drawing
    $reopened = Get-OatCounts
    Add-OatResult $scenario 'saved file holds the saved state' ($open.FromDisk -and $reopened.Key -eq $saved.Key) @{ reopened = $reopened.Key; expected = $saved.Key; fromDisk = $open.FromDisk }
    Stop-OatApp $app

    # What double-clicking an associated .d2cad file does: the path arrives as the only file argument.
    $app = Start-OatProfileApp $Build $oatProfile @($drawing)
    $documents = @()
    for ($attempt = 0; $attempt -lt 40 -and $documents.Count -eq 0; $attempt++) {
        $documents = @((Invoke-OatTool 'list_documents').documents | Where-Object { $_ -and $_.file_path -and [string]::Equals([IO.Path]::GetFullPath($_.file_path), $drawing, [StringComparison]::OrdinalIgnoreCase) })
        if ($documents.Count -eq 0) { Start-Sleep -Milliseconds 250 }
    }
    if ($documents.Count -gt 0) { Invoke-OatTool 'activate_document' @{ document_id = $documents[0].document_id } | Out-Null }
    $fromCommandLine = if ($documents.Count -gt 0) { Get-OatCounts } else { $null }
    Add-OatResult $scenario 'drawing passed on the command line opens' ($documents.Count -eq 1 -and $fromCommandLine.Key -eq $saved.Key) @{ opened = $documents.Count; counts = $(if ($fromCommandLine) { $fromCommandLine.Key }) }
    Stop-OatApp $app
    $crashLogs = Get-OatCrashLogs $oatProfile
    Add-OatResult $scenario 'no crash logs' ($crashLogs.Count -eq 0) @{ crashLogs = $crashLogs }
}

function Invoke-UpgradeScenario($Previous, $Current) {
    $scenario = 'upgrade'
    $oatProfile = New-OatProfile $scenario
    $drawings = Join-Path $root 'drawings'
    $null = New-Item -ItemType Directory -Force -Path $drawings
    $olderFile = Join-Path $drawings 'upgrade-previous.d2cad'
    $resaved = Join-Path $drawings 'upgrade-resaved.d2cad'
    # Non-ASCII names and text without non-ASCII source literals (this file stays ASCII for Windows PowerShell 5.1).
    $layerName = 'OAT ' + (-join [char[]](0x56FE, 0x5C42))
    $textValue = 'OAT ' + (-join [char[]](0x6D4B, 0x8BD5, 0x56F3, 0x9762))
    $budget = 777

    $app = Start-OatProfileApp $Previous $oatProfile
    Add-OatResult $scenario 'previous release launches' $true @{ version = $Previous.Version; seconds = $app.Seconds; server = $app.Server }
    Open-OatEmptyDocument
    Invoke-OatTool 'create_layer' @{ name = $layerName } | Out-Null
    Invoke-OatTool 'add_line' @{ x1 = 0; y1 = 0; x2 = 120; y2 = 0 } | Out-Null
    Invoke-OatTool 'add_circle' @{ center_x = 60; center_y = 40; radius = 15 } | Out-Null
    Invoke-OatTool 'add_rectangle' @{ min_x = 0; min_y = 0; max_x = 120; max_y = 80; corner_radius = 5 } | Out-Null
    Invoke-OatTool 'add_polyline' @{ points = @(@{ x = 10; y = 10 }, @{ x = 40; y = 30 }, @{ x = 70; y = 10 }); closed = $false; layer = $layerName } | Out-Null
    Invoke-OatTool 'add_arc' @{ center_x = 90; center_y = 40; radius = 12; start_angle_degrees = 30; sweep_angle_degrees = 200 } | Out-Null
    Invoke-OatTool 'add_ellipse' @{ center_x = 30; center_y = 60; radius_x = 14; radius_y = 6 } | Out-Null
    Invoke-OatTool 'add_spline' @{ fit_points = @(@{ x = 5; y = 70 }, @{ x = 30; y = 78 }, @{ x = 60; y = 66 }, @{ x = 100; y = 75 }) } | Out-Null
    Invoke-OatTool 'add_text' @{ text = $textValue; x = 10; y = -12; height = 5 } | Out-Null
    Invoke-OatTool 'set_application_settings' @{ settings = @{ general = @{ history_budget_megabytes = $budget } } } | Out-Null
    Invoke-OatTool 'save_document' @{ file_path = $olderFile; interactive = $false } | Out-Null
    $olderSaved = Get-OatCounts
    Add-OatResult $scenario 'previous release saves a mixed drawing' ((Test-Path -LiteralPath $olderFile) -and $olderSaved.Total -eq 8) @{ counts = $olderSaved.Key; bytes = (Get-Item -LiteralPath $olderFile).Length }
    Invoke-OatTool 'add_line' @{ x1 = 0; y1 = 80; x2 = 120; y2 = 80 } | Out-Null
    $olderDirty = Get-OatCounts
    $captured = Wait-OatRecoveryCapture $oatProfile
    Add-OatResult $scenario 'previous release writes a recovery copy' ($captured.Count -ge 1) @{ files = $captured }
    Stop-OatApp $app

    $app = Start-OatProfileApp $Current $oatProfile
    Add-OatResult $scenario 'current build starts on the older profile' $true @{ version = $Current.Version; seconds = $app.Seconds }
    $settingsJson = (Invoke-OatTool 'get_application_settings') | ConvertTo-Json -Depth 12 -Compress
    $kept = $settingsJson -match ('"history_budget_megabytes":\s*' + $budget + '\b')
    Add-OatResult $scenario 'preference from the previous release kept' $kept @{ expected = "history_budget_megabytes=$budget" }
    $copies = @((Invoke-OatTool 'list_recovery_copies').copies | Where-Object { $_ })
    Add-OatResult $scenario 'older recovery copy listed' ($copies.Count -eq 1) @{ copies = @($copies | ForEach-Object { @{ name = $_.name; source_path = $_.source_path; document_version = $_.document_version } }) }
    if ($copies.Count -ge 1) {
        Invoke-OatTool 'open_recovery_copy' @{ recovery_id = $copies[0].recovery_id } | Out-Null
        $recovered = Get-OatCounts
        Add-OatResult $scenario 'older recovery copy opens with the unsaved state' ($recovered.Key -eq $olderDirty.Key) @{ recovered = $recovered.Key; expected = $olderDirty.Key }
    }
    $open = Open-OatFromDisk $olderFile
    $opened = Get-OatCounts
    Add-OatResult $scenario 'older file opens with the same entities and layers' ($open.FromDisk -and $opened.Key -eq $olderSaved.Key) @{ opened = $opened.Key; expected = $olderSaved.Key; fromDisk = $open.FromDisk }
    Invoke-OatTool 'save_document' @{ file_path = $resaved; interactive = $false } | Out-Null
    $open = Open-OatFromDisk $resaved
    $reopened = Get-OatCounts
    Add-OatResult $scenario 'resaved in the current format and reopened' ($open.FromDisk -and $reopened.Key -eq $olderSaved.Key) @{ reopened = $reopened.Key; fromDisk = $open.FromDisk; bytes = (Get-Item -LiteralPath $resaved).Length }
    Stop-OatApp $app
    $crashLogs = Get-OatCrashLogs $oatProfile
    Add-OatResult $scenario 'no crash logs' ($crashLogs.Count -eq 0) @{ crashLogs = $crashLogs }
}

$savedEnvironment = @{ Settings = $env:DIRECT2DCAD_SETTINGS_DIRECTORY; Recovery = $env:DIRECT2DCAD_RECOVERY_DIRECTORY; UpdateCheck = $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK }
$failed = 1
try {
    Initialize-OatRun $resultsDirectory $Port
    $current = Expand-OatPackage $Package (Join-Path $root 'packages/current')
    Add-OatResult 'package' 'build under test' $true @{ executable = $current.Executable; version = $current.Version; source = $current.Source }
    $previous = $null
    if ($PreviousPackage) {
        $previous = Expand-OatPackage $PreviousPackage (Join-Path $root 'packages/previous')
        $sameEdition = (Split-Path -Leaf $previous.Executable) -eq (Split-Path -Leaf $current.Executable)
        Add-OatResult 'package' 'previous release' $sameEdition @{ executable = $previous.Executable; version = $previous.Version; sameEdition = $sameEdition }
        if (!$sameEdition) { throw 'The previous package must be the same edition as the package under test.' }
    }
    foreach ($scenario in @('lifecycle') + @(if ($previous) { 'upgrade' })) {
        try {
            if ($scenario -eq 'lifecycle') { Invoke-LifecycleScenario $current } else { Invoke-UpgradeScenario $previous $current }
        }
        catch { Add-OatResult $scenario 'aborted' $false @{ error = "$_"; line = $_.InvocationInfo.ScriptLineNumber } }
        finally { Stop-OatApps }
    }
}
catch { Add-OatResult 'run' 'aborted' $false @{ error = "$_"; line = $_.InvocationInfo.ScriptLineNumber } }
finally {
    Stop-OatApps
    $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $savedEnvironment.Settings
    $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $savedEnvironment.Recovery
    $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK = $savedEnvironment.UpdateCheck
    if (Test-Path -LiteralPath $resultsDirectory) {
        $edition = if ($current) { Split-Path -Leaf $current.Executable } else { 'package' }
        $failed = Complete-OatRun $resultsDirectory "Portable acceptance: $edition"
        "Results: $resultsDirectory"
    }
}
if ($failed) { exit 1 }
