# Uninstall-Local.ps1 removes the desktop shortcut that Install-Local.ps1 -CreateShortcut created, and keeps a
# shortcut of the same name that launches something else. Runs in isolated temporary folders, never the desktop.
# With PowerShell 7 available, the real Install-Local.ps1 installs a generated package; otherwise (Install-Local
# needs PowerShell 7) the installation it would create is written directly.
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
    if ($pwsh) {
        $package = Join-Path $root ('package-' + [Guid]::NewGuid().ToString('N'))
        $app = Join-Path $package 'app'
        New-Item -ItemType Directory -Path $app | Out-Null
        $exe = Join-Path $app 'Direct2dCad.exe'
        [IO.File]::WriteAllBytes($exe, [byte[]](1, 2, 3, 4))
        $file = Get-Item -LiteralPath $exe
        @{ appId = 'Direct2dCad'; version = '0.0.1'; files = @(@{ path = 'Direct2dCad.exe'; bytes = $file.Length
            sha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash }) } |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $package 'manifest.json') -Encoding utf8
        Invoke-Lifecycle 'Install-Local.ps1' @('-PackageDirectory', $package, '-InstallRoot', $InstallRoot,
            '-CreateShortcut', '-ShortcutDirectory', $ShortcutDirectory) | Out-Null
        return
    }
    $app = Join-Path $InstallRoot 'versions/0.0.1-test/app'
    New-Item -ItemType Directory -Path $app | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $app 'Direct2dCad.exe'), [byte[]](1, 2, 3, 4))
    [IO.File]::WriteAllText((Join-Path $InstallRoot 'installation.json'), '{"appId":"Direct2dCad","schema":1}')
    @{ appId = 'Direct2dCad'; version = '0.0.1'; appDirectory = $app } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $InstallRoot 'current.json')
    [IO.File]::WriteAllText((Join-Path $InstallRoot 'Launch.ps1'), '# launcher')
    # The shortcut exactly as Install-Local.ps1 -CreateShortcut writes it.
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $ShortcutDirectory 'Direct2dCad.lnk'))
    $shortcut.TargetPath = $shellPath
    $shortcut.Arguments = '-NoProfile -WindowStyle Hidden -File "' + (Join-Path ([IO.Path]::GetFullPath($InstallRoot)) 'Launch.ps1') + '"'
    $shortcut.Save()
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
    $mode = if ($pwsh) { 'Install-Local.ps1' } else { 'a written installation (PowerShell 7 not found)' }
    Write-Output "Local shortcut regression passed with $mode."
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
