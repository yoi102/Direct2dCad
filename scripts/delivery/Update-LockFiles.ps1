param(
    [string] $RepositoryRoot = (Join-Path $PSScriptRoot '../..'),
    # Restores in locked mode instead and fails when any lock file is out of date.
    [switch] $Check
)

# Regenerates every packages.lock.json after a package version changes in Directory.Packages.props, for example
# on a Dependabot pull request: CI restores in locked mode (Directory.Build.props), and NU1004 fails a build whose
# lock files are stale. Restoring the solution is not enough: the mutation projects and the installer projects have
# lock files but are not in Direct2dCad.slnx. Works in Windows PowerShell 5.1 and PowerShell 7.
$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath($RepositoryRoot)
$solution = Join-Path $root 'Direct2dCad.slnx'
$mode = if ($Check) { '--locked-mode' } else { '--force-evaluate' }

$inSolution = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($project in ([xml] (Get-Content -LiteralPath $solution -Raw)).SelectNodes('//Project/@Path')) {
    [void] $inSolution.Add([System.IO.Path]::GetFullPath((Join-Path $root $project.Value)))
}

$outside = @()
$lockFiles = @(& git -C $root ls-files -- '*packages.lock.json')
if ($LASTEXITCODE -ne 0) { throw 'Listing the lock files failed.' }
foreach ($lockFile in $lockFiles) {
    $directory = Split-Path -Parent (Join-Path $root $lockFile)
    $projects = @(Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Extension -in '.csproj', '.wixproj' })
    if ($projects.Count -ne 1) { throw "Expected one project beside $lockFile, found $($projects.Count)." }
    if (!$inSolution.Contains($projects[0].FullName)) { $outside += $projects[0].FullName }
}

dotnet restore $solution $mode --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Restoring Direct2dCad.slnx ($mode) failed." }
foreach ($project in $outside) {
    dotnet restore $project $mode --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Restoring $project ($mode) failed." }
}
if (!$Check) { & git -C $root status --short -- '*packages.lock.json' }
