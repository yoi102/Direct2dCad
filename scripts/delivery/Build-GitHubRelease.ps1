# ReleaseVersion defaults to Direct2dCadVersion in Directory.Build.props. The MSI ProductVersion is derived
# from it (see ReleaseVersion.ps1); an explicit -InstallerVersion must match the derived version.
param(
    [string]$OutputDirectory,
    [string]$ReleaseVersion,
    [string]$InstallerVersion
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
. (Join-Path $PSScriptRoot 'ReleaseAssets.ps1')
if (!$ReleaseVersion) { $ReleaseVersion = Get-RepositoryReleaseVersion $repoRoot }
if (!$OutputDirectory) { $OutputDirectory = "TestResults/github-release-$ReleaseVersion" }
# Keep MSI upgrades monotonic; ARPVERSION displays the app release version.
$wixVersion = Resolve-InstallerVersion -ReleaseVersion $ReleaseVersion -InstallerVersion $InstallerVersion `
    -ReleaseTags (Get-ReleaseTags $repoRoot)
$releaseRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($repoRoot, $OutputDirectory))
if (Test-Path -LiteralPath $releaseRoot) {
    throw "Release output already exists. Choose a fresh OutputDirectory: $releaseRoot"
}

# Isolate all intermediates, including ReadyToRun images of upgraded packages.
$buildDirectory = Join-Path $releaseRoot 'build'
$publishDirectory = Join-Path $releaseRoot 'publish'
$installerDirectory = Join-Path $releaseRoot 'installer'
$distDirectory = Join-Path $releaseRoot 'dist'
$null = New-Item -ItemType Directory -Path $installerDirectory,$distDirectory

dotnet restore (Join-Path $repoRoot 'Direct2dCad.wpf/Direct2dCad.wpf.csproj') `
    --locked-mode -p:ContinuousIntegrationBuild=true "-p:ArtifactsPath=$buildDirectory" -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Locked application package restore failed.' }

dotnet publish (Join-Path $repoRoot 'Direct2dCad.wpf/Direct2dCad.wpf.csproj') `
    -c Release --no-restore --self-contained true `
    "-p:ArtifactsPath=$buildDirectory" `
    -p:RestoreLockedMode=true -p:ContinuousIntegrationBuild=true -p:DebugType=portable -p:DebugSymbols=true `
    -p:UseSharedCompilation=false -nodeReuse:false -m:1 `
    "-p:Version=$ReleaseVersion" "-p:InformationalVersion=$ReleaseVersion" `
    "-p:AssemblyVersion=$ReleaseVersion" "-p:FileVersion=$ReleaseVersion" `
    --output "$publishDirectory" -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Self-contained Windows x64 application publish failed.' }

# Portable PDBs (with SourceLink) leave the shipped folder before packaging and become their own release asset.
$symbolsZip = Join-Path $releaseRoot "Direct2dCad-Wpf-$ReleaseVersion-symbols.zip"
$symbolCount = Export-ReleaseSymbols -PublishDirectory $publishDirectory -SymbolsDirectory (Join-Path $releaseRoot 'symbols') -ZipPath $symbolsZip
if (!(Test-Path -LiteralPath (Join-Path $releaseRoot 'symbols/Direct2dCad.pdb') -PathType Leaf)) { throw 'The application PDB is missing from the symbols.' }

$appExe = Join-Path $publishDirectory 'Direct2dCad.exe'
$appIcon = Join-Path $publishDirectory 'Direct2dCad.ico'
$runtimeConfigPath = Join-Path $publishDirectory 'Direct2dCad.runtimeconfig.json'
foreach ($requiredFile in @($appExe,$appIcon,$runtimeConfigPath)) {
    if (-not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) { throw "Required self-contained publish file is missing: $requiredFile" }
}
$runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
if ($runtimeConfig.runtimeOptions.framework -or $runtimeConfig.runtimeOptions.frameworks) {
    throw 'The publish references a locally installed .NET runtime instead of bundling it.'
}
if (-not $runtimeConfig.runtimeOptions.includedFrameworks) {
    throw 'The publish does not declare its bundled .NET runtime frameworks.'
}

@"
Direct2dCad $ReleaseVersion (WPF)
Windows x64. Extract this ZIP and run Direct2dCad.exe.
This package contains its own .NET 11 runtime and does not require a separately installed .NET Desktop Runtime.
"@ | Set-Content -LiteralPath (Join-Path $publishDirectory 'README.txt') -Encoding utf8

$installerProject = Join-Path $repoRoot 'installer/Direct2dCad.Msi/Direct2dCad.Msi.wixproj'
$wixIntermediate = Join-Path $buildDirectory 'wix'
dotnet restore $installerProject --locked-mode -p:ContinuousIntegrationBuild=true `
    "-p:BaseIntermediateOutputPath=$wixIntermediate/" "-p:MSBuildProjectExtensionsPath=$wixIntermediate/" -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Locked WiX restore failed.' }
# Rebuild the cabinet even when filenames match an earlier release.
dotnet build $installerProject -t:Rebuild `
    -c Release --no-restore -p:RestoreLockedMode=true `
    "-p:BaseIntermediateOutputPath=$wixIntermediate/" "-p:MSBuildProjectExtensionsPath=$wixIntermediate/" `
    "-p:IntermediateOutputPath=$wixIntermediate/release/" `
    "-p:Version=$wixVersion" "-p:ReleaseVersion=$ReleaseVersion" "-p:PublishDirectory=$publishDirectory" `
    "-p:ReleaseArtifactsDirectory=$installerDirectory" -v minimal
if ($LASTEXITCODE -ne 0) { throw 'WiX installer build failed.' }

$builtMsi = Get-ChildItem -LiteralPath $installerDirectory -Filter 'Direct2dCad.msi' -File -Recurse |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
if (-not $builtMsi) { throw 'The WiX build completed without producing Direct2dCad.msi.' }
$releaseMsi = Join-Path $distDirectory 'Direct2dCad.msi'
Copy-Item -LiteralPath $builtMsi.FullName -Destination $releaseMsi

$portableZip = Join-Path $distDirectory 'Direct2dCad.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($publishDirectory,$portableZip,[IO.Compression.CompressionLevel]::Optimal,$false)

$checksums = foreach ($file in @(Get-Item -LiteralPath $releaseMsi,$portableZip)) {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(),$file.Name
}
$checksums | Set-Content -LiteralPath (Join-Path $distDirectory 'SHA256SUMS.txt') -Encoding ascii

$releaseFiles = foreach ($file in @(Get-Item -LiteralPath $releaseMsi,$portableZip,(Join-Path $distDirectory 'SHA256SUMS.txt'))) {
    [ordered]@{name=$file.Name;bytes=$file.Length;sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
}
$manifest = [ordered]@{
    releaseVersion = $ReleaseVersion
    installerProductVersion = $wixVersion
    displayVersion = $ReleaseVersion
    runtime = 'win-x64 self-contained; .NET 11 included'
    icon = 'Direct2dCad.ico; embedded in application and registered in MSI'
    shortcuts = @('Start menu','Desktop')
    installDirectorySelection = 'WixUI_InstallDir'
    signed = $false
    symbols = [ordered]@{name=(Split-Path -Leaf $symbolsZip);pdbs=$symbolCount;sha256=(Get-FileHash -LiteralPath $symbolsZip -Algorithm SHA256).Hash}
    files = @($releaseFiles)
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $releaseRoot 'release-manifest.json') -Encoding utf8

Write-Output "Release files: $distDirectory"
Write-Output "Symbols: $symbolsZip"
$releaseFiles | ConvertTo-Json -Depth 4
# The validation derives the expected MSI version from the release version itself, so a wrong $wixVersion
# cannot validate itself.
& (Join-Path $PSScriptRoot 'Validate-GitHubRelease.ps1') `
    -ReleaseDirectory $releaseRoot `
    -ExpectedReleaseVersion $ReleaseVersion
if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw 'Release package self-validation failed.' }
