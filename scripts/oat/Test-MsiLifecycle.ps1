# MSI lifecycle acceptance for one edition: install the previous release, upgrade to the build under test, refuse a
# downgrade, repair a deleted file, optionally install the other edition beside it, then uninstall and check what is
# left. The installed app is driven over MCP with the signed-in user's real profile, so preferences and drawings are
# checked across the upgrade and the uninstall.
#
# This changes the machine: it installs and removes per-machine products. It needs an elevated shell and
# -AllowMachineChanges, and refuses to start when the edition (or the other edition) is already installed. Meant for
# disposable machines such as GitHub-hosted runners (.github/workflows/acceptance.yml), not a developer's computer.
param(
    # MSI of the build under test.
    [Parameter(Mandatory)][string]$Msi,
    # MSI of the previous release of the same edition. Adds the upgrade and downgrade checks.
    [string]$PreviousMsi,
    # MSI of the other edition (WPF beside Avalonia or the reverse). Adds the side-by-side check.
    [string]$OtherEditionMsi,
    # A fresh folder for logs, drawings and results. Defaults to TestResults/msi-<time> under the repository.
    [string]$OutputDirectory,
    [int]$Port = 39556,
    [switch]$AllowMachineChanges
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module (Join-Path $PSScriptRoot 'OatCommon.psm1') -Force
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = 'TestResults/msi-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') }
$root = [IO.Path]::GetFullPath([IO.Path]::Combine($repoRoot, $OutputDirectory))
if (Test-Path -LiteralPath $root) { throw "Use a fresh output folder: $root" }
if (!$AllowMachineChanges) { throw 'This script installs and removes per-machine products. Pass -AllowMachineChanges on a disposable machine.' }
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run from an elevated shell: per-machine MSI packages need administrator rights.' }
$resultsDirectory = Join-Path $root 'results'
$uninstallRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'

function Resolve-InputPath([string]$Path) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path) }

# The release version a program file reports, without a "+commit" suffix that SourceLink builds may add.
function Get-FileReleaseVersion([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return $null }
    return ((Get-Item -LiteralPath $Path).VersionInfo.ProductVersion -split '\+')[0]
}

# Runs a query on an MSI database and returns each row as an array of strings (an empty list when the table is absent).
function Read-MsiTable($Database, [string]$Query, [int]$Columns) {
    try { $view = $Database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $Database, @($Query)) }
    catch { return ,@() }
    $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
    $rows = New-Object System.Collections.Generic.List[object]
    while ($record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)) {
        $rows.Add(@(1..$Columns | ForEach-Object { $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, $_) }))
        $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($record)
    }
    $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    return ,$rows.ToArray()
}

# Reads the Property and Registry tables through the Windows Installer automation object, releasing it so msiexec can
# open the file. Releases before 0.2.3 do not register the .d2cad "Open with" entry, so it is only expected of a
# package that writes it.
function Get-MsiInfo([string]$Path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    $properties = @{}
    foreach ($row in (Read-MsiTable $database 'SELECT `Property`, `Value` FROM `Property`' 2)) { $properties[$row[0]] = $row[1] }
    $registryKeys = @((Read-MsiTable $database 'SELECT `Key` FROM `Registry`' 1) | ForEach-Object { $_[0] })
    foreach ($item in $database, $installer) { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($item) }
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    return [pscustomobject]@{
        Path = $Path; Name = $properties['ProductName']; ProductCode = $properties['ProductCode']; UpgradeCode = $properties['UpgradeCode']
        ProductVersion = $properties['ProductVersion']; ReleaseVersion = $properties['ARPVERSION']
        RegistersAssociation = @($registryKeys | Where-Object { $_ -eq 'Software\Classes\.d2cad\OpenWithProgids' }).Count -gt 0
    }
}

# Always an array: Windows PowerShell 5.1 unrolls a one-item array returned from a function into the item itself, and
# a single [pscustomobject] there has no Count. Callers wrap the call in @() as well.
function Get-InstalledEntries([string]$ProductName) {
    @(Get-ChildItem -LiteralPath $uninstallRoot | ForEach-Object { Get-ItemProperty -LiteralPath $_.PSPath } |
        Where-Object { $_.DisplayName -eq $ProductName } | ForEach-Object { [pscustomobject]@{ ProductCode = $_.PSChildName; DisplayVersion = $_.DisplayVersion } })
}

function Invoke-Msiexec([string]$Operation, [string]$Package, [string]$Label) {
    $log = Join-Path $resultsDirectory "msiexec-$Label.log"
    $process = Start-Process -FilePath msiexec.exe -ArgumentList @($Operation, "`"$Package`"", '/qn', '/norestart', '/l*v', "`"$log`"") -Wait -PassThru
    Write-OatLog "msiexec $Operation $(Split-Path -Leaf $Package) ($Label) -> $($process.ExitCode)"
    return $process.ExitCode
}

# Where the shortcuts of an edition live and what they point at. Both MSIs name their shortcuts after the product.
function Get-Shortcuts($Info) {
    $shell = New-Object -ComObject WScript.Shell
    $paths = @(
        (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\$($Info.Name)\$($Info.Name).lnk"),
        (Join-Path $env:PUBLIC "Desktop\$($Info.Name).lnk"))
    $found = foreach ($path in $paths) { if (Test-Path -LiteralPath $path) { [pscustomobject]@{ Path = $path; Target = $shell.CreateShortcut($path).TargetPath } } }
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    return @($found)
}

# Everything the program keeps for the user: settings under the roaming profile, and AI settings, recovery copies and
# logs under the local one.
function Get-ProfileFiles {
    $files = foreach ($folder in (Join-Path $env:APPDATA 'Direct2dCad'), (Join-Path $env:LOCALAPPDATA 'Direct2dCad')) {
        if (Test-Path -LiteralPath $folder) { Get-ChildItem -LiteralPath $folder -Recurse -File | ForEach-Object FullName }
    }
    @($files | Sort-Object)
}

# The .d2cad "Open with" registration of an edition (Product.wxs): its ProgId's open command and its entry in
# .d2cad\OpenWithProgids.
function Get-Association($Info) {
    $progId = if ($Info.Name -like '*Avalonia*') { 'Direct2dCad.Drawing.Avalonia' } else { 'Direct2dCad.Drawing.Wpf' }
    $commandKey = "HKLM:\SOFTWARE\Classes\$progId\shell\open\command"
    $command = if (Test-Path -LiteralPath $commandKey) { (Get-Item -LiteralPath $commandKey).GetValue('') } else { $null }
    $listKey = 'HKLM:\SOFTWARE\Classes\.d2cad\OpenWithProgids'
    $listed = (Test-Path -LiteralPath $listKey) -and @((Get-Item -LiteralPath $listKey).GetValueNames()) -contains $progId
    return [pscustomobject]@{ ProgId = $progId; Command = $command; Listed = $listed; ProgIdKey = (Test-Path -LiteralPath "HKLM:\SOFTWARE\Classes\$progId") }
}

# Whether the edition's "Open with" entry is as its package says: listed and opening the installed program when the
# package registers it, absent when it does not (releases before 0.2.3).
function Test-ExpectedAssociation($Info, [string]$Executable, $Association) {
    if ($Info.RegistersAssociation) { return [bool]($Executable -and $Association.Listed -and $Association.Command -eq ('"' + $Executable + '" "%1"')) }
    return !$Association.Listed
}

# Checks that the edition is installed at exactly the expected version and returns the installed executable.
function Assert-Installed([string]$Scenario, [string]$Step, $Info, [int]$ExitCode) {
    $entries = @(Get-InstalledEntries $Info.Name)
    $shortcuts = @(Get-Shortcuts $Info)
    $targets = @($shortcuts | ForEach-Object Target | Sort-Object -Unique)
    $executable = if ($targets.Count -eq 1) { $targets[0] } else { $null }
    $fileVersion = if ($executable) { Get-FileReleaseVersion $executable } else { $null }
    $association = Get-Association $Info
    $associated = Test-ExpectedAssociation $Info $executable $association
    $passed = ($ExitCode -in 0, 3010) -and $entries.Count -eq 1 -and $entries[0].ProductCode -eq $Info.ProductCode -and
        $entries[0].DisplayVersion -eq $Info.ProductVersion -and $shortcuts.Count -eq 2 -and $executable -and $fileVersion -eq $Info.ReleaseVersion -and $associated
    Add-OatResult $Scenario $Step $passed @{ exitCode = $ExitCode; entries = $entries; shortcuts = $shortcuts; executable = $executable; fileVersion = $fileVersion; expected = $Info.ReleaseVersion; association = $association; associationExpected = $Info.RegistersAssociation }
    return $executable
}

function Assert-Removed([string]$Scenario, [string]$Step, $Info, [string]$Executable, [int]$ExitCode, [string]$ProductKey, [string[]]$ProfileBefore, [string]$Drawing) {
    $installFolder = if ($Executable) { Split-Path -Parent $Executable } else { $null }
    $leftFiles = if ($installFolder -and (Test-Path -LiteralPath $installFolder)) { @(Get-ChildItem -LiteralPath $installFolder -Recurse -File | ForEach-Object FullName) } else { @() }
    $entries = @(Get-InstalledEntries $Info.Name)
    $shortcuts = @(Get-Shortcuts $Info)
    $values = if (Test-Path -LiteralPath $ProductKey) { @((Get-Item -LiteralPath $ProductKey).GetValueNames()) } else { @() }
    $association = Get-Association $Info
    $passed = ($ExitCode -in 0, 3010) -and $entries.Count -eq 0 -and $shortcuts.Count -eq 0 -and $leftFiles.Count -eq 0 -and $values.Count -eq 0 -and
        !$association.Listed -and !$association.ProgIdKey
    Add-OatResult $Scenario $Step $passed @{ exitCode = $ExitCode; entries = $entries; shortcuts = $shortcuts; leftFiles = @($leftFiles | Select-Object -First 20); registryValues = $values; association = $association }
    $profileAfter = Get-ProfileFiles
    $lost = @($ProfileBefore | Where-Object { $profileAfter -notcontains $_ })
    $drawingKept = !$Drawing -or (Test-Path -LiteralPath $Drawing)
    Add-OatResult $Scenario 'uninstall keeps user settings and drawings' ($lost.Count -eq 0 -and $drawingKept) @{ lostProfileFiles = $lost; drawingKept = $drawingKept }
}

# The registry key that holds the shortcut components' key paths (Product.wxs): the WPF edition's values are in
# Software\Direct2dCad, the Avalonia edition's in Software\Direct2dCad\Avalonia.
function Get-ProductKey($Info) {
    if ($Info.Name -like '*Avalonia*') { 'HKLM:\SOFTWARE\Direct2dCad\Avalonia' } else { 'HKLM:\SOFTWARE\Direct2dCad' }
}

function Invoke-EditionLifecycle($Current, $Previous, $Other) {
    $scenario = 'msi'
    $drawings = Join-Path $root 'drawings'
    $null = New-Item -ItemType Directory -Force -Path $drawings
    $drawing = Join-Path $drawings 'msi-upgrade.d2cad'
    $budget = 613
    $saved = $null

    if ($Previous) {
        $exit = Invoke-Msiexec '/i' $Previous.Path 'install-previous'
        $executable = Assert-Installed $scenario "install the previous release ($($Previous.ReleaseVersion))" $Previous $exit
        if (!$executable) { throw 'The previous release did not install.' }
        $app = Start-OatApp -Executable $executable
        Open-OatEmptyDocument
        Invoke-OatTool 'add_line' @{ x1 = 0; y1 = 0; x2 = 80; y2 = 0 } | Out-Null
        Invoke-OatTool 'add_circle' @{ center_x = 40; center_y = 20; radius = 8 } | Out-Null
        Invoke-OatTool 'set_application_settings' @{ settings = @{ general = @{ history_budget_megabytes = $budget } } } | Out-Null
        Invoke-OatTool 'save_document' @{ file_path = $drawing; interactive = $false } | Out-Null
        $saved = Get-OatCounts
        Stop-OatApp $app
        Add-OatResult $scenario 'previous release runs and saves' ((Test-Path -LiteralPath $drawing) -and $saved.Total -eq 2) @{ seconds = $app.Seconds; counts = $saved.Key }
    }

    $label = if ($Previous) { 'upgrade' } else { 'install' }
    $exit = Invoke-Msiexec '/i' $Current.Path $label
    $executable = Assert-Installed $scenario $(if ($Previous) { "upgrade to the build under test ($($Current.ReleaseVersion))" } else { "install the build under test ($($Current.ReleaseVersion))" }) $Current $exit
    if (!$executable) { throw 'The build under test did not install.' }
    $app = Start-OatApp -Executable $executable
    Add-OatResult $scenario 'installed build starts' (([string]$app.Server.version -split '\+')[0] -eq $Current.ReleaseVersion) @{ seconds = $app.Seconds; server = $app.Server }
    if ($Previous) {
        $settingsJson = (Invoke-OatTool 'get_application_settings') | ConvertTo-Json -Depth 12 -Compress
        Add-OatResult $scenario 'preference survives the upgrade' ($settingsJson -match ('"history_budget_megabytes":\s*' + $budget + '\b')) @{ expected = "history_budget_megabytes=$budget" }
        $open = Open-OatFromDisk $drawing
        $opened = Get-OatCounts
        Add-OatResult $scenario 'drawing from the previous release opens' ($open.FromDisk -and $opened.Key -eq $saved.Key) @{ opened = $opened.Key; expected = $saved.Key }
    }
    Stop-OatApp $app

    if ($Previous) {
        $exit = Invoke-Msiexec '/i' $Previous.Path 'downgrade'
        $entries = @(Get-InstalledEntries $Current.Name)
        $stillCurrent = $entries.Count -eq 1 -and $entries[0].ProductCode -eq $Current.ProductCode -and
            (Get-FileReleaseVersion $executable) -eq $Current.ReleaseVersion
        # Refused by MajorUpgrade's downgrade check (fatal error 1603 after FindRelatedProducts found the newer
        # product), not by something else such as another installation in progress (1618) or a bad package (1619).
        $log = Join-Path $resultsDirectory 'msiexec-downgrade.log'
        $detected = (Test-Path -LiteralPath $log) -and (Get-Content -LiteralPath $log -Raw) -match 'WIX_DOWNGRADE_DETECTED'
        Add-OatResult $scenario 'downgrade is refused' ($exit -eq 1603 -and $detected -and $stillCurrent) @{ exitCode = $exit; downgradeDetected = $detected; entries = $entries }
    }

    Remove-Item -LiteralPath $executable -Force
    $exit = Invoke-Msiexec '/fa' $Current.Path 'repair'
    $restored = (Get-FileReleaseVersion $executable) -eq $Current.ReleaseVersion
    Add-OatResult $scenario 'repair restores a deleted program file' ($exit -in 0, 3010 -and $restored) @{ exitCode = $exit; restored = $restored }

    $otherExecutable = $null
    if ($Other) {
        $exit = Invoke-Msiexec '/i' $Other.Path 'install-other-edition'
        $otherExecutable = Assert-Installed 'side-by-side' "install $($Other.Name) beside $($Current.Name)" $Other $exit
        $currentStill = @(Get-InstalledEntries $Current.Name).Count -eq 1 -and @(Get-Shortcuts $Current).Count -eq 2
        Add-OatResult 'side-by-side' "$($Current.Name) stays installed" $currentStill @{ entries = @(Get-InstalledEntries $Current.Name) }
    }

    $profileBefore = Get-ProfileFiles
    $exit = Invoke-Msiexec '/x' $Current.Path 'uninstall'
    Assert-Removed $scenario 'uninstall removes the program, shortcuts and registry values' $Current $executable $exit (Get-ProductKey $Current) $profileBefore $(if ($Previous) { $drawing })

    if ($Other -and $otherExecutable) {
        $otherAssociation = Get-Association $Other
        $otherIntact = @(Get-InstalledEntries $Other.Name).Count -eq 1 -and @(Get-Shortcuts $Other).Count -eq 2 -and (Test-Path -LiteralPath $otherExecutable) -and
            (Test-ExpectedAssociation $Other $otherExecutable $otherAssociation)
        $app = Start-OatApp -Executable $otherExecutable
        Stop-OatApp $app
        Add-OatResult 'side-by-side' "$($Other.Name) still installed and starts after removing $($Current.Name)" $otherIntact @{ seconds = $app.Seconds; server = $app.Server; association = $otherAssociation; associationExpected = $Other.RegistersAssociation }
        $profileBefore = Get-ProfileFiles
        $exit = Invoke-Msiexec '/x' $Other.Path 'uninstall-other-edition'
        Assert-Removed 'side-by-side' "uninstall $($Other.Name)" $Other $otherExecutable $exit (Get-ProductKey $Other) $profileBefore $null
    }
}

# After a failure, removes whatever this run left installed, so the next edition's run on the same machine reports its
# own result instead of refusing to start. The run refuses to start when either edition is installed, so anything
# installed now was installed by it.
function Remove-LeftoverProducts($Infos) {
    foreach ($info in @($Infos | Where-Object { $_ })) {
        foreach ($entry in @(Get-InstalledEntries $info.Name)) {
            $exit = Invoke-Msiexec '/x' $entry.ProductCode "cleanup-$($entry.ProductCode.Trim('{}'))"
            Add-OatResult 'run' "remove $($info.Name) $($entry.DisplayVersion) left installed by the failed run" ($exit -in 0, 3010) @{ exitCode = $exit; productCode = $entry.ProductCode }
        }
    }
}

$failed = 1
$current = $null
$other = $null
$started = $false
try {
    Initialize-OatRun $resultsDirectory $Port
    $current = Get-MsiInfo (Resolve-InputPath $Msi)
    $previous = if ($PreviousMsi) { Get-MsiInfo (Resolve-InputPath $PreviousMsi) } else { $null }
    $other = if ($OtherEditionMsi) { Get-MsiInfo (Resolve-InputPath $OtherEditionMsi) } else { $null }
    Add-OatResult 'package' 'build under test' $true $current
    if ($previous) {
        $valid = $previous.UpgradeCode -eq $current.UpgradeCode -and $previous.ProductCode -ne $current.ProductCode -and
            [version]$previous.ProductVersion -lt [version]$current.ProductVersion
        Add-OatResult 'package' 'previous release of the same edition' $valid $previous
        if (!$valid) { throw 'The previous MSI must be an older version of the same product (same UpgradeCode).' }
    }
    if ($other) {
        $valid = $other.UpgradeCode -ne $current.UpgradeCode
        Add-OatResult 'package' 'other edition' $valid $other
        if (!$valid) { throw 'The other-edition MSI has the same UpgradeCode as the build under test.' }
    }
    $alreadyInstalled = @(@($current) + @($other | Where-Object { $_ }) | ForEach-Object { Get-InstalledEntries $_.Name } | Where-Object { $_ })
    if ($alreadyInstalled.Count -gt 0) { throw "Refusing to run: already installed on this machine: $(($alreadyInstalled | ForEach-Object ProductCode) -join ', ')." }
    $started = $true
    Invoke-EditionLifecycle $current $previous $other
}
catch { Add-OatResult 'run' 'aborted' $false @{ error = "$_"; line = $_.InvocationInfo.ScriptLineNumber } }
finally {
    Stop-OatApps
    if ($started) {
        try { Remove-LeftoverProducts @($current, $other) }
        catch { Add-OatResult 'run' 'remove products left installed' $false @{ error = "$_" } }
    }
    if (Test-Path -LiteralPath $resultsDirectory) {
        $name = if ($current) { $current.Name } else { 'MSI' }
        $failed = Complete-OatRun $resultsDirectory "MSI lifecycle: $name"
        "Results: $resultsDirectory"
    }
}
if ($failed) { exit 1 }
