# Uninstall-Local.ps1 removes the desktop shortcut that Install-Local.ps1 -CreateShortcut created, and keeps a
# shortcut of the same name that launches something else. Runs in isolated temporary folders, never the desktop.
# The real Install-Local.ps1 installs a generated package, under PowerShell 7 when it is found and under Windows
# PowerShell otherwise; installing again and rolling back replace the installed version pointer on that shell.
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('d2cad-shortcut-' + [Guid]::NewGuid().ToString('N'))
$pwsh = Get-Command pwsh -ErrorAction SilentlyContinue
$shellPath = if ($pwsh) { $pwsh.Source } else { (Get-Command powershell).Source }

function Invoke-Lifecycle([string]$Script, [string[]]$Arguments) {
    $output = & $shellPath -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $Script) @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Script failed: $output" }
    return $output
}

function New-Installation([string]$InstallRoot, [string]$ShortcutDirectory) {
    $package = Join-Path $root ('package-' + [Guid]::NewGuid().ToString('N'))
    $app = Join-Path $package 'app'
    New-Item -ItemType Directory -Path $app | Out-Null
    $exe = Join-Path $app 'Direct2dCad.exe'
    [IO.File]::WriteAllBytes($exe, [byte[]](1, 2, 3, 4))
    $file = Get-Item -LiteralPath $exe
    @{ appId = 'Direct2dCad'; version = '0.0.1'; files = @(@{ path = 'Direct2dCad.exe'; bytes = $file.Length
        sha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash }) } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $package 'manifest.json') -Encoding utf8
    $arguments = @('-PackageDirectory', $package, '-InstallRoot', $InstallRoot,
        '-CreateShortcut', '-ShortcutDirectory', $ShortcutDirectory)
    Invoke-Lifecycle 'Install-Local.ps1' $arguments | Out-Null
    # Again over itself, then back: both replace current.json, which only the first installation creates.
    Invoke-Lifecycle 'Install-Local.ps1' $arguments | Out-Null
    Invoke-Lifecycle 'Install-Local.ps1' @('-InstallRoot', $InstallRoot, '-Rollback') | Out-Null
    $current = Get-Content -LiteralPath (Join-Path $InstallRoot 'current.json') -Raw | ConvertFrom-Json
    if (!(Test-Path -LiteralPath (Join-Path $current.appDirectory 'Direct2dCad.exe'))) { throw 'The rolled-back version is missing.' }
    $target = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $ShortcutDirectory 'Direct2dCad.lnk')).TargetPath
    if ($target -ne $shellPath) { throw "The shortcut starts $target, not the shell that installed it ($shellPath)." }
}

try {
    $desktop = Join-Path $root 'desktop'
    New-Item -ItemType Directory -Path $desktop | Out-Null
    $link = Join-Path $desktop 'Direct2dCad.lnk'

    $installed = Join-Path $root 'installed'
    New-Installation $installed $desktop
    if (!(Test-Path -LiteralPath $link)) { throw 'The installation did not create its shortcut.' }
    Invoke-Lifecycle 'Uninstall-Local.ps1' @('-InstallRoot', $installed, '-ShortcutDirectory', $desktop) | Out-Null
    if (Test-Path -LiteralPath $installed) { throw 'Uninstall left the application files.' }
    if (Test-Path -LiteralPath $link) { throw 'Uninstall left the desktop shortcut of the installation.' }

    # A shortcut of the same name that launches something else is not this installation's.
    $other = Join-Path $root 'other'
    New-Installation $other $desktop
    $foreign = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
    $foreign.TargetPath = (Get-Command notepad).Source
    $foreign.Arguments = ''
    $foreign.Save()
    Invoke-Lifecycle 'Uninstall-Local.ps1' @('-InstallRoot', $other, '-ShortcutDirectory', $desktop) | Out-Null
    if (Test-Path -LiteralPath $other) { throw 'Uninstall left the application files.' }
    if (!(Test-Path -LiteralPath $link)) { throw 'Uninstall removed a shortcut that does not launch the installation.' }
    Write-Output "Local shortcut regression passed with Install-Local.ps1 under $([IO.Path]::GetFileName($shellPath))."
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
