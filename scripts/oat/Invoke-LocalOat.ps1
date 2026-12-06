# Operational acceptance run on this machine, without installing anything. The portable package under test runs
# from a fresh folder with its own settings and recovery directories (DIRECT2DCAD_SETTINGS_DIRECTORY and
# DIRECT2DCAD_RECOVERY_DIRECTORY) and is driven over its loopback MCP endpoint, so the installed copies, the user's
# settings and the user's recovery copies are never touched. Works with both editions (Direct2dCad.exe or
# Direct2dCad.Avalonia.exe). Verified on Windows PowerShell 5.1; written to run on PowerShell 7 but not yet run there.
#
# Scenarios:
#   lifecycle  draw and save; make unsaved edits; wait for the recovery capture; kill the process; relaunch; the
#              recovery copy holds the unsaved state and the saved file holds the saved state.
#   upgrade    (with -PreviousPackage) an older release draws a mixed drawing on its own layer, changes a
#              preference, saves, then is killed with an unsaved edit. The package under test starts on the same
#              profile and must keep the preference, list and open the older recovery copy, open the older file
#              with the same entity and layer counts, and save it again in its own format.
#
# Windows appear on the desktop while the app runs; the script never sends mouse or keyboard input.
# MSI install, upgrade and uninstall are not covered: they change the machine's installed copy and need elevation.
param(
    # Portable ZIP or unpacked folder of the build under test (relative paths start at the current folder).
    [Parameter(Mandatory)][string]$Package,
    # Portable ZIP or unpacked folder of an earlier release of the same edition. Adds the upgrade scenario.
    [string]$PreviousPackage,
    # A fresh folder for the unpacked packages, profiles, drawings and results. Defaults to TestResults/oat-<time>.
    [string]$OutputDirectory,
    [int]$Port = 39555,
    # The app captures recovery copies every 60 seconds; the wait must cover one capture.
    [int]$RecoveryWaitSeconds = 80
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = 'TestResults/oat-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') }
$root = [IO.Path]::GetFullPath([IO.Path]::Combine($repoRoot, $OutputDirectory))
if (Test-Path -LiteralPath $root) { throw "Use a fresh output folder: $root" }
$resultsDirectory = Join-Path $root 'results'
$null = New-Item -ItemType Directory -Path $resultsDirectory
$logPath = Join-Path $resultsDirectory 'oat.log'
$rows = [Collections.Generic.List[object]]::new()
$started = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()

function Write-OatLog([string]$Text) {
    # Someone may be reading the log at the same moment; retry instead of failing the run.
    for ($attempt = 1; ; $attempt++) {
        try { [IO.File]::AppendAllText($logPath, "$([DateTime]::Now.ToString('HH:mm:ss.fff')) $Text`r`n", [Text.Encoding]::UTF8); return }
        catch [IO.IOException] { if ($attempt -ge 20) { throw }; Start-Sleep -Milliseconds 50 }
    }
}

function Add-OatResult([string]$Scenario, [string]$Step, [bool]$Passed, $Detail) {
    $rows.Add([pscustomobject]@{ scenario = $Scenario; step = $Step; passed = $Passed; detail = $Detail })
    $mark = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-OatLog ("[{0}] {1} / {2}: {3}" -f $mark, $Scenario, $Step, ($Detail | ConvertTo-Json -Compress -Depth 8))
}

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

# --- Minimal MCP client (streamable HTTP, one session per app launch) ----------------------------------------------
$script:token = -join ((48..57) + (97..122) | Get-Random -Count 32 | ForEach-Object { [char]$_ })
$script:session = $null
$script:requestId = 0

function Invoke-OatMcp([string]$Method, $Params, [switch]$Notification) {
    $body = [ordered]@{ jsonrpc = '2.0'; method = $Method }
    if ($null -ne $Params) { $body.params = $Params }
    if (!$Notification) { $script:requestId++; $body.id = $script:requestId }
    $headers = @{ Authorization = "Bearer $script:token"; Accept = 'application/json, text/event-stream'; 'MCP-Protocol-Version' = '2025-06-18' }
    if ($script:session) { $headers['Mcp-Session-Id'] = $script:session }
    $json = $body | ConvertTo-Json -Depth 12 -Compress
    $response = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:$Port/mcp" -Headers $headers `
        -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($json)) -TimeoutSec 120
    $sessionHeader = $response.Headers['Mcp-Session-Id']
    if ($sessionHeader) { $script:session = @($sessionHeader)[0] }
    if ($Notification) { return $null }
    $text = [Text.Encoding]::UTF8.GetString($response.RawContentStream.ToArray())
    # Responses may arrive as a server-sent event stream; the JSON-RPC message is on the data lines.
    $data = ($text -split "`n" | Where-Object { $_ -like 'data:*' } | ForEach-Object { $_.Substring(5).Trim() }) -join ''
    if (!$data) { $data = $text }
    $message = $data | ConvertFrom-Json
    if ($message.error) { throw "MCP $Method failed: $($message.error.message)" }
    return $message.result
}

function Invoke-OatTool([string]$Name, $Arguments = @{}) {
    $result = Invoke-OatMcp 'tools/call' @{ name = $Name; arguments = $Arguments }
    $text = ($result.content | Where-Object { $_.type -eq 'text' } | Select-Object -First 1).text
    Write-OatLog "  $Name -> $($text.Substring(0, [Math]::Min(400, $text.Length)))"
    if ($result.isError) { throw "Tool $Name failed: $text" }
    $parsed = $text | ConvertFrom-Json
    if ($parsed.success -eq $false) { throw "Tool $Name failed: $($parsed.error)" }
    return $parsed.result
}

function Start-OatApp($Build, $OatProfile) {
    $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $OatProfile.Settings
    $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $OatProfile.Recovery
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $Build.Executable -ArgumentList @('--mcp-port', "$Port", '--mcp-token', $script:token) `
        -WorkingDirectory (Split-Path -Parent $Build.Executable) -PassThru
    $started.Add($process)
    $ready = $false
    while ($clock.Elapsed.TotalSeconds -lt 180 -and !$process.HasExited) {
        $client = [Net.Sockets.TcpClient]::new()
        try { $client.Connect('127.0.0.1', $Port); $ready = $true; break } catch { Start-Sleep -Milliseconds 250 } finally { $client.Dispose() }
    }
    if (!$ready) {
        $exit = if ($process.HasExited) { $process.ExitCode } else { 'still running' }
        throw "$($Build.Executable) did not open MCP port $Port within 180 s (exit: $exit)."
    }
    $script:session = $null
    $initialize = Invoke-OatMcp 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'Invoke-LocalOat'; version = '1' } }
    Invoke-OatMcp 'notifications/initialized' $null -Notification | Out-Null
    return [pscustomobject]@{ Process = $process; Seconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1); Server = $initialize.serverInfo }
}

function Stop-OatApp($App) {
    if (!$App.Process.HasExited) { Stop-Process -Id $App.Process.Id -Force }
    if (!$App.Process.WaitForExit(30000)) { throw "Process $($App.Process.Id) did not exit after being killed." }
}

function Get-OatCounts {
    $summary = (Invoke-OatTool 'get_entity_statistics').document
    $types = [ordered]@{}; foreach ($item in @($summary.type_counts | Sort-Object type)) { $types[$item.type] = [int]$item.count }
    $layers = [ordered]@{}; foreach ($item in @($summary.layer_counts | Sort-Object layer)) { $layers[$item.layer] = [int]$item.count }
    return [pscustomobject]@{ Total = [int]$summary.entity_count; Types = $types; Layers = $layers
        Key = (@($types.Keys | ForEach-Object { "$_=$($types[$_])" }) + @($layers.Keys | ForEach-Object { "layer:$_=$($layers[$_])" })) -join ';' }
}

function Open-OatEmptyDocument {
    if (@((Invoke-OatTool 'list_documents').documents).Count -eq 0) { Invoke-OatTool 'create_document' @{} | Out-Null }
}

function Get-OatCrashLogs($OatProfile) {
    @(Get-ChildItem -LiteralPath (Join-Path $OatProfile.Settings 'logs') -Filter 'crash-*.log' -ErrorAction SilentlyContinue | ForEach-Object Name)
}

function Wait-OatRecoveryCapture($OatProfile) {
    Write-OatLog "waiting $RecoveryWaitSeconds s for the recovery capture"
    Start-Sleep -Seconds $RecoveryWaitSeconds
    return @(Get-ChildItem -LiteralPath $OatProfile.Recovery -Filter '*.d2cad' -File | ForEach-Object Name)
}

# --- Scenarios ------------------------------------------------------------------------------------------------------
function Invoke-LifecycleScenario($Build) {
    $scenario = 'lifecycle'
    $oatProfile = New-OatProfile $scenario
    $drawing = Join-Path $root "drawings/$scenario.d2cad"
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $drawing)

    $app = Start-OatApp $Build $oatProfile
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

    $app = Start-OatApp $Build $oatProfile
    Add-OatResult $scenario 'relaunch after the kill' $true @{ seconds = $app.Seconds }
    $copies = @((Invoke-OatTool 'list_recovery_copies').copies | Where-Object { $_ })
    Add-OatResult $scenario 'recovery copy listed' ($copies.Count -eq 1) @{ copies = @($copies | ForEach-Object { @{ name = $_.name; source_path = $_.source_path; saved_at = $_.saved_at } }) }
    if ($copies.Count -ge 1) {
        Invoke-OatTool 'open_recovery_copy' @{ recovery_id = $copies[0].recovery_id } | Out-Null
        $recovered = Get-OatCounts
        Add-OatResult $scenario 'recovery copy holds the unsaved state' ($recovered.Key -eq $dirty.Key) @{ recovered = $recovered.Key; expected = $dirty.Key }
    }
    Invoke-OatTool 'open_document' @{ file_path = $drawing } | Out-Null
    $reopened = Get-OatCounts
    Add-OatResult $scenario 'saved file holds the saved state' ($reopened.Key -eq $saved.Key) @{ reopened = $reopened.Key; expected = $saved.Key }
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

    $app = Start-OatApp $Previous $oatProfile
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

    $app = Start-OatApp $Current $oatProfile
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
    Invoke-OatTool 'open_document' @{ file_path = $olderFile } | Out-Null
    $opened = Get-OatCounts
    Add-OatResult $scenario 'older file opens with the same entities and layers' ($opened.Key -eq $olderSaved.Key) @{ opened = $opened.Key; expected = $olderSaved.Key }
    Invoke-OatTool 'save_document' @{ file_path = $resaved; interactive = $false } | Out-Null
    Invoke-OatTool 'open_document' @{ file_path = $resaved } | Out-Null
    $reopened = Get-OatCounts
    Add-OatResult $scenario 'resaved in the current format and reopened' ($reopened.Key -eq $olderSaved.Key) @{ reopened = $reopened.Key; bytes = (Get-Item -LiteralPath $resaved).Length }
    Stop-OatApp $app
    $crashLogs = Get-OatCrashLogs $oatProfile
    Add-OatResult $scenario 'no crash logs' ($crashLogs.Count -eq 0) @{ crashLogs = $crashLogs }
}

# --- Run ------------------------------------------------------------------------------------------------------------
$savedEnvironment = @{ Settings = $env:DIRECT2DCAD_SETTINGS_DIRECTORY; Recovery = $env:DIRECT2DCAD_RECOVERY_DIRECTORY }
try {
    if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port $Port is already in use; pass -Port." }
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
        finally { foreach ($process in $started) { if (!$process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } } }
    }
}
catch { Add-OatResult 'run' 'aborted' $false @{ error = "$_"; line = $_.InvocationInfo.ScriptLineNumber } }
finally {
    $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $savedEnvironment.Settings
    $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $savedEnvironment.Recovery
    foreach ($process in $started) { if (!$process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } }
    $failed = @($rows | Where-Object { !$_.passed }).Count
    [pscustomobject]@{ recorded = [DateTimeOffset]::Now.ToString('O'); passed = ($failed -eq 0); failed = $failed; results = $rows } |
        ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $resultsDirectory 'results.json') -Encoding UTF8
    $rows | ForEach-Object { '{0} {1,-10} {2}' -f ($(if ($_.passed) { 'PASS' } else { 'FAIL' })), $_.scenario, $_.step }
    "Results: $resultsDirectory"
}
if ($failed) { exit 1 }
