$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')

function Assert-Throws([scriptblock]$Action, [string]$Because) {
    try { & $Action | Out-Null }
    catch { return }
    throw "Expected a failure: $Because"
}

# Every shipped release keeps the MSI version it was released with.
$shipped = [ordered]@{
    '0.1.3' = '1.0.3'; '0.1.4' = '1.0.4'; '0.1.5' = '1.0.5'; '0.1.6' = '1.0.6'; '0.1.7' = '1.0.7'
    '0.1.8' = '1.0.8'; '0.1.9' = '1.0.9'; '0.2.0' = '1.1.0'; '0.2.1' = '1.1.1'
}
foreach ($release in $shipped.Keys) {
    $actual = ConvertTo-InstallerVersion $release
    if ($actual -ne $shipped[$release]) { throw "Release $release maps to $actual instead of its shipped MSI version $($shipped[$release])." }
}

# A new release without -InstallerVersion gets a higher MSI version instead of the previous release's.
$tags = @('0.0.0.2') + @($shipped.Keys)
if ((Resolve-InstallerVersion -ReleaseVersion '0.3.0' -ReleaseTags $tags) -ne '1.2.0') { throw 'Release 0.3.0 does not derive MSI version 1.2.0.' }
if ((Resolve-InstallerVersion -ReleaseVersion '0.2.2' -ReleaseTags $tags) -ne '1.1.2') { throw 'Release 0.2.2 does not derive MSI version 1.1.2.' }
if ((Resolve-InstallerVersion -ReleaseVersion '0.2.1' -InstallerVersion '1.1.1' -ReleaseTags $tags) -ne '1.1.1') { throw 'Rebuilding 0.2.1 with its own MSI version failed.' }
Assert-Throws { Resolve-InstallerVersion -ReleaseVersion '0.3.0' -InstallerVersion '1.1.1' -ReleaseTags $tags } 'an explicit MSI version of an earlier release'
Assert-Throws { Resolve-InstallerVersion -ReleaseVersion '0.3.0' -InstallerVersion '1.3.0' -ReleaseTags $tags } 'an explicit MSI version that does not belong to the release'
if ((Get-PreviousReleaseVersion '0.3.0' $tags) -ne '0.2.1') { throw 'The previous release of 0.3.0 is not 0.2.1.' }
if ((Get-PreviousReleaseVersion '0.3.0' ($tags + @('v0.2.2'))) -ne '0.2.2') { throw 'A v-prefixed release tag is ignored by Get-PreviousReleaseVersion.' }
if ((Get-PreviousReleaseVersion '0.2.1' $tags) -ne '0.2.0') { throw 'The previous release of 0.2.1 is not 0.2.0.' }
if ($null -ne (Get-PreviousReleaseVersion '0.1.0' $tags)) { throw 'A release before every tag has a previous release.' }

# The rule stays monotonic across minor, major and the 0.x to 1.0 boundary.
$ordered = @('0.1.0', '0.1.9', '0.2.0', '0.2.10', '0.10.0', '0.255.0', '1.0.0', '1.0.1', '1.1.0', '2.0.0', '254.255.65535')
for ($index = 1; $index -lt $ordered.Count; $index++) {
    if ([version](ConvertTo-InstallerVersion $ordered[$index]) -le [version](ConvertTo-InstallerVersion $ordered[$index - 1])) {
        throw "MSI versions are not increasing from $($ordered[$index - 1]) to $($ordered[$index])."
    }
}
foreach ($invalid in @('0.0.5', '1.2', '0.3.0-beta', 'v0.3.0', '01.2.3', '255.0.0', '0.257.0', '1.0.65536', '')) {
    Assert-Throws { ConvertTo-InstallerVersion $invalid } "release version '$invalid'"
}

# The MSI check compares the built ProductVersion with the intended release, not with the build's own variable.
Assert-InstallerVersion -ProductVersion '1.2.0' -ReleaseVersion '0.3.0'
Assert-Throws { Assert-InstallerVersion -ProductVersion '1.1.1' -ReleaseVersion '0.3.0' } 'an MSI built with the previous release version'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$repositoryVersion = Get-RepositoryReleaseVersion $repoRoot
$null = ConvertTo-InstallerVersion $repositoryVersion
foreach ($script in @('Build-GitHubRelease.ps1', 'Validate-GitHubRelease.ps1')) {
    $text = Get-Content -LiteralPath (Join-Path $PSScriptRoot $script) -Raw
    if ($text -match "InstallerVersion\s*=\s*'") { throw "$script hard-codes an MSI version." }
}
Write-Output "Release version regression passed (repository release $repositoryVersion, MSI $(ConvertTo-InstallerVersion $repositoryVersion))."
