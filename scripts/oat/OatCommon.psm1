# Shared helpers for the operational acceptance scripts in this folder: step results, a log, and a minimal client for
# the app's loopback MCP endpoint (streamable HTTP). Windows PowerShell 5.1 compatible; keep this file ASCII.

$script:LogPath = $null
$script:Rows = [System.Collections.Generic.List[object]]::new()
$script:Started = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$script:Port = 39555
$script:Token = $null
$script:Session = $null
$script:RequestId = 0

function Initialize-OatRun([string]$ResultsDirectory, [int]$Port) {
    $null = New-Item -ItemType Directory -Force -Path $ResultsDirectory
    $script:LogPath = Join-Path $ResultsDirectory 'oat.log'
    $script:Rows.Clear()
    $script:Started.Clear()
    $script:Port = $Port
    $script:Token = -join ((48..57) + (97..122) | Get-Random -Count 32 | ForEach-Object { [char]$_ })
    if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port $Port is already in use; pass -Port." }
}

function Write-OatLog([string]$Text) {
    # Someone may be reading the log at the same moment; retry instead of failing the run.
    for ($attempt = 1; ; $attempt++) {
        try { [IO.File]::AppendAllText($script:LogPath, "$([DateTime]::Now.ToString('HH:mm:ss.fff')) $Text`r`n", [Text.Encoding]::UTF8); return }
        catch [IO.IOException] { if ($attempt -ge 20) { throw }; Start-Sleep -Milliseconds 50 }
    }
}

function Add-OatResult([string]$Scenario, [string]$Step, [bool]$Passed, $Detail) {
    $script:Rows.Add([pscustomobject]@{ scenario = $Scenario; step = $Step; passed = $Passed; detail = $Detail })
    $mark = if ($Passed) { 'PASS' } else { 'FAIL' }
    Write-OatLog ("[{0}] {1} / {2}: {3}" -f $mark, $Scenario, $Step, ($Detail | ConvertTo-Json -Compress -Depth 8))
}

# Writes results.json next to the log, prints one line per step and, on GitHub Actions, adds a table to the job
# summary. Returns the number of failed steps.
function Complete-OatRun([string]$ResultsDirectory, [string]$Title) {
    $failed = @($script:Rows | Where-Object { !$_.passed }).Count
    [pscustomobject]@{ title = $Title; recorded = [DateTimeOffset]::Now.ToString('O'); passed = ($failed -eq 0); failed = $failed; results = $script:Rows } |
        ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'results.json') -Encoding UTF8
    $script:Rows | ForEach-Object { '{0} {1,-12} {2}' -f ($(if ($_.passed) { 'PASS' } else { 'FAIL' })), $_.scenario, $_.step } | Write-Host
    if ($env:GITHUB_STEP_SUMMARY) {
        $lines = @("## $Title", '', '| Result | Scenario | Step |', '| --- | --- | --- |')
        $lines += $script:Rows | ForEach-Object { '| {0} | {1} | {2} |' -f ($(if ($_.passed) { 'pass' } else { '**FAIL**' })), $_.scenario, $_.step }
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($lines + '') -Encoding UTF8
    }
    return $failed
}

function Invoke-OatMcp([string]$Method, $Params, [switch]$Notification) {
    $body = [ordered]@{ jsonrpc = '2.0'; method = $Method }
    if ($null -ne $Params) { $body.params = $Params }
    if (!$Notification) { $script:RequestId++; $body.id = $script:RequestId }
    $headers = @{ Authorization = "Bearer $script:Token"; Accept = 'application/json, text/event-stream'; 'MCP-Protocol-Version' = '2025-06-18' }
    if ($script:Session) { $headers['Mcp-Session-Id'] = $script:Session }
    $json = $body | ConvertTo-Json -Depth 12 -Compress
    $response = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:$script:Port/mcp" -Headers $headers `
        -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($json)) -TimeoutSec 120
    $sessionHeader = $response.Headers['Mcp-Session-Id']
    if ($sessionHeader) { $script:Session = @($sessionHeader)[0] }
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

# Starts the app with MCP on the run's port and connects. With no settings or recovery directory the app uses the
# signed-in user's real folders (the variables are cleared, not inherited from an earlier start). The app never asks
# GitHub for updates during a run (DIRECT2DCAD_DISABLE_UPDATE_CHECK).
function Start-OatApp([string]$Executable, [string]$SettingsDirectory, [string]$RecoveryDirectory, [string[]]$Files = @()) {
    if ($SettingsDirectory) { $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $SettingsDirectory } else { Remove-Item Env:DIRECT2DCAD_SETTINGS_DIRECTORY -ErrorAction SilentlyContinue }
    if ($RecoveryDirectory) { $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $RecoveryDirectory } else { Remove-Item Env:DIRECT2DCAD_RECOVERY_DIRECTORY -ErrorAction SilentlyContinue }
    $env:DIRECT2DCAD_DISABLE_UPDATE_CHECK = '1'
    $arguments = @('--mcp-port', "$script:Port", '--mcp-token', $script:Token) + @($Files | ForEach-Object { '"' + $_ + '"' })
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $Executable -ArgumentList $arguments -WorkingDirectory (Split-Path -Parent $Executable) -PassThru
    $script:Started.Add($process)
    $ready = $false
    while ($clock.Elapsed.TotalSeconds -lt 180 -and !$process.HasExited) {
        $client = [Net.Sockets.TcpClient]::new()
        try { $client.Connect('127.0.0.1', $script:Port); $ready = $true; break } catch { Start-Sleep -Milliseconds 250 } finally { $client.Dispose() }
    }
    if (!$ready) {
        $exit = if ($process.HasExited) { $process.ExitCode } else { 'still running' }
        throw "$Executable did not open MCP port $script:Port within 180 s (exit: $exit)."
    }
    $script:Session = $null
    $initialize = Invoke-OatMcp 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'Direct2dCad OAT'; version = '1' } }
    Invoke-OatMcp 'notifications/initialized' $null -Notification | Out-Null
    return [pscustomobject]@{ Process = $process; Seconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1); Server = $initialize.serverInfo }
}

function Stop-OatApp($App) {
    if (!$App.Process.HasExited) { Stop-Process -Id $App.Process.Id -Force }
    if (!$App.Process.WaitForExit(30000)) { throw "Process $($App.Process.Id) did not exit after being killed." }
}

function Stop-OatApps {
    foreach ($process in $script:Started) { if (!$process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } }
}

# Entity counts of the active document by type and by layer, plus a comparable key.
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

# open_document only activates a document that is already open from the same path, so a check that must read the
# file from disk first closes any such document. FromDisk tells whether the opened document is a new one.
function Open-OatFromDisk([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $closed = @()
    foreach ($document in @((Invoke-OatTool 'list_documents').documents | Where-Object { $_ -and $_.file_path })) {
        if ([string]::Equals([IO.Path]::GetFullPath($document.file_path), $full, [StringComparison]::OrdinalIgnoreCase)) {
            Invoke-OatTool 'close_document' @{ document_id = $document.document_id; on_unsaved = 'discard' } | Out-Null
            $closed += $document.document_id
        }
    }
    $opened = (Invoke-OatTool 'open_document' @{ file_path = $full }).document
    return [pscustomobject]@{ DocumentId = $opened.document_id; FromDisk = ($closed -notcontains $opened.document_id) }
}

Export-ModuleMember -Function Initialize-OatRun, Write-OatLog, Add-OatResult, Complete-OatRun, Invoke-OatMcp, Invoke-OatTool,
    Start-OatApp, Stop-OatApp, Stop-OatApps, Get-OatCounts, Open-OatEmptyDocument, Open-OatFromDisk
