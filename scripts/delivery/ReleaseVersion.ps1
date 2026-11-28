# Release and MSI versions. Dot-source this file; it only defines functions.
#
# Windows Installer decides whether MajorUpgrade replaces an installed Direct2dCad by comparing the MSI
# ProductVersion, not the app's release version (ARPVERSION only displays it). Every MSI shipped so far
# used 1.(minor-1).patch for release 0.minor.patch: 0.1.3 -> 1.0.3, 0.2.0 -> 1.1.0, 0.2.1 -> 1.1.1. The MSI
# version is derived from the release version with that rule, so a new release can no longer ship an old
# ProductVersion by accident. From 1.0.0 on it is (major+1).minor.patch, which stays above every 0.x MSI.

function ConvertTo-InstallerVersion([string]$ReleaseVersion) {
    if ($ReleaseVersion -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw "The release version must be major.minor.patch, not '$ReleaseVersion'."
    }
    $major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]
    if ($major -eq 0 -and $minor -eq 0) { throw "Release $ReleaseVersion predates the MSI versioning rule, which starts at minor version 1." }
    $installer = if ($major -eq 0) { [version]::new(1, $minor - 1, $patch) } else { [version]::new($major + 1, $minor, $patch) }
    # ProductVersion allows at most 255.255.65535.
    if ($installer.Major -gt 255 -or $installer.Minor -gt 255 -or $installer.Build -gt 65535) {
        throw "Release $ReleaseVersion maps to MSI version $installer, which Windows Installer cannot represent."
    }
    return $installer.ToString(3)
}

# The highest release tag (major.minor.patch, with optional leading 'v') below the given release, or $null.
function Get-PreviousReleaseVersion([string]$ReleaseVersion, [string[]]$ReleaseTags) {
    $current = [version]$ReleaseVersion
    $previous = @($ReleaseTags | Where-Object { $_ -match '^v?([0-9]+\.[0-9]+\.[0-9]+)$' } | ForEach-Object { [version]($_ -replace '^v', '') } |
        Where-Object { $_ -lt $current } | Sort-Object -Descending | Select-Object -First 1)
    if ($previous.Count -eq 0) { return $null }
    return $previous[0].ToString(3)
}

# The MSI version for a release. An explicit -InstallerVersion must equal the derived one, and the result must
# be higher than the MSI version of the previous tagged release, or MajorUpgrade would not replace that install.
function Resolve-InstallerVersion([string]$ReleaseVersion, [string]$InstallerVersion, [string[]]$ReleaseTags = @()) {
    $derived = ConvertTo-InstallerVersion $ReleaseVersion
    if ($InstallerVersion -and $InstallerVersion -ne $derived) {
        throw "InstallerVersion $InstallerVersion does not belong to release $ReleaseVersion; its MSI version is $derived. Omit -InstallerVersion to derive it."
    }
    $previous = Get-PreviousReleaseVersion $ReleaseVersion $ReleaseTags
    if ($previous) {
        $previousInstaller = ConvertTo-InstallerVersion $previous
        if ([version]$derived -le [version]$previousInstaller) {
            throw "MSI version $derived for release $ReleaseVersion is not higher than $previousInstaller of release $previous; the upgrade would not replace it."
        }
    }
    return $derived
}

# Fails unless a built MSI's ProductVersion is the one the intended release version requires.
function Assert-InstallerVersion([string]$ProductVersion, [string]$ReleaseVersion) {
    $expected = ConvertTo-InstallerVersion $ReleaseVersion
    if ($ProductVersion -ne $expected) {
        throw "The MSI ProductVersion is $ProductVersion, but release $ReleaseVersion requires $expected so that it upgrades earlier installs."
    }
}

# The release version the repository builds by default (Directory.Build.props Direct2dCadVersion).
function Get-RepositoryReleaseVersion([string]$RepositoryRoot) {
    $props = [xml](Get-Content -LiteralPath (Join-Path $RepositoryRoot 'Directory.Build.props') -Raw)
    $version = @($props.Project.PropertyGroup | ForEach-Object { $_.Direct2dCadVersion } | Where-Object { $_ }) | Select-Object -First 1
    if (!$version) { throw 'Directory.Build.props does not define Direct2dCadVersion.' }
    return $version.Trim()
}

# Release tags from git, or none (with a warning) when the history is unavailable, as in a shallow CI checkout.
function Get-ReleaseTags([string]$RepositoryRoot) {
    try {
        $tags = @(& git -C $RepositoryRoot tag --list 2>$null)
        if ($LASTEXITCODE -eq 0 -and $tags.Count -gt 0) { return $tags }
    }
    catch { }
    Write-Warning 'No release tags are available; the MSI version is not compared with the previous release.'
    return @()
}
