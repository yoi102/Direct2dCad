# Removes the Direct2dCad.lnk that Install-Local.ps1 -CreateShortcut wrote to -ShortcutDirectory (the desktop by
# default), but only when it still launches this installation; any other shortcut of that name is left alone.
param([string]$InstallRoot=(Join-Path $env:LOCALAPPDATA 'Programs/Direct2dCad'),[string]$ShortcutDirectory=[Environment]::GetFolderPath('Desktop'))
$ErrorActionPreference='Stop'
$installPath=[IO.Path]::GetFullPath($InstallRoot)
if($installPath -eq [IO.Path]::GetPathRoot($installPath) -or $installPath -eq [Environment]::GetFolderPath('UserProfile')){throw 'Unsafe uninstall root.'}
$pointer=Get-Content -LiteralPath (Join-Path $installPath 'current.json') -Raw | ConvertFrom-Json
if($pointer.appId -ne 'Direct2dCad'){throw 'This is not a managed Direct2dCad installation.'}
if((Get-Content -LiteralPath (Join-Path $installPath 'installation.json') -Raw | ConvertFrom-Json).appId -ne 'Direct2dCad'){throw 'Installation marker is missing.'}
if((Get-ChildItem -LiteralPath $installPath -Force | Where-Object Name -NotIn @('versions','current.json','previous.json','installation.json','Launch.ps1')).Count -gt 0){throw 'Installation contains unrelated files; refusing recursive removal.'}
if(@(Get-ChildItem -LiteralPath $installPath -Force -Recurse | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0){throw 'Installation contains links; refusing recursive removal.'}
$versions=[IO.Path]::GetFullPath((Join-Path $installPath 'versions'))
$appPath=[IO.Path]::GetFullPath($pointer.appDirectory)
if(!$appPath.StartsWith($versions+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Installation marker escapes the version directory.'}
# Only a Direct2dCad started from this installation blocks it; one whose image path cannot be read might be.
if(@(Get-Process -Name Direct2dCad -ErrorAction SilentlyContinue | Where-Object { !$_.Path -or ([IO.Path]::GetFullPath($_.Path)).StartsWith($installPath+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) }).Count -gt 0){throw 'Close Direct2dCad before uninstalling.'}
$shortcutPath=Join-Path $ShortcutDirectory 'Direct2dCad.lnk'
if(Test-Path -LiteralPath $shortcutPath -PathType Leaf){
    $launcher=Join-Path $installPath 'Launch.ps1'
    $shortcut=(New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
    if($shortcut.Arguments.IndexOf('"'+$launcher+'"',[StringComparison]::OrdinalIgnoreCase) -ge 0){Remove-Item -LiteralPath $shortcutPath -Force}
    else{Write-Warning ('Kept '+$shortcutPath+': it does not launch this installation.')}
}
Remove-Item -LiteralPath $installPath -Recurse -Force
Write-Output 'Application files removed. User settings and recovery files were preserved.'
