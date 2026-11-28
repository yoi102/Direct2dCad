$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseAssets.ps1')

function Assert-Throws([scriptblock] $Action, [string] $Because) {
    try { & $Action | Out-Null }
    catch { return }
    throw "Expected a failure: $Because"
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('direct2dcad-release-assets-' + [Guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $work)
try {
    # Symbols leave the shipped folder, keep their relative paths and land in their own ZIP.
    $publish = Join-Path $work 'publish'
    [void] (New-Item -ItemType Directory -Force -Path (Join-Path $publish 'runtimes/win-x64'))
    foreach ($file in @('Direct2dCad.exe', 'Direct2dCad.dll', 'Direct2dCad.pdb', 'runtimes/win-x64/Native.dll', 'runtimes/win-x64/Native.pdb')) {
        Set-Content -LiteralPath (Join-Path $publish $file) -Value $file -Encoding ascii
    }
    $zip = Join-Path $work 'symbols.zip'
    $count = Export-ReleaseSymbols -PublishDirectory $publish -SymbolsDirectory (Join-Path $work 'symbols') -ZipPath $zip
    if ($count -ne 2) { throw "Expected 2 exported PDBs, got $count." }
    if (@(Get-ChildItem -LiteralPath $publish -Filter *.pdb -File -Recurse).Count -ne 0) { throw 'PDBs were left in the shipped folder.' }
    if (@(Get-ChildItem -LiteralPath $publish -File -Recurse).Count -ne 3) { throw 'Export-ReleaseSymbols touched files other than PDBs.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try { $entries = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') } | Sort-Object) } finally { $archive.Dispose() }
    if (($entries -join ',') -ne 'Direct2dCad.pdb,runtimes/win-x64/Native.pdb') { throw "Unexpected symbols ZIP entries: $($entries -join ', ')" }
    Assert-Throws { Export-ReleaseSymbols -PublishDirectory $publish -SymbolsDirectory (Join-Path $work 'symbols-again') -ZipPath (Join-Path $work 'again.zip') } 'a publish without PDBs'
    Assert-Throws { Export-ReleaseSymbols -PublishDirectory $publish -SymbolsDirectory (Join-Path $work 'symbols') -ZipPath (Join-Path $work 'again.zip') } 'an existing symbols directory'

    # Checksums follow the files after signing changed them; a missing listed file fails.
    $assets = Join-Path $work 'assets'
    [void] (New-Item -ItemType Directory -Path $assets)
    Set-Content -LiteralPath (Join-Path $assets 'Direct2dCad.msi') -Value 'unsigned' -Encoding ascii
    Set-Content -LiteralPath (Join-Path $assets 'Direct2dCad.zip') -Value 'zip' -Encoding ascii
    $stale = ('0' * 64) + '  Direct2dCad.msi'
    Set-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt') -Value @($stale, (('1' * 64) + '  Direct2dCad.zip')) -Encoding ascii
    Set-Content -LiteralPath (Join-Path $assets 'Direct2dCad.msi') -Value 'signed' -Encoding ascii
    if ((Update-ReleaseChecksums $assets) -ne 2) { throw 'Expected two refreshed checksums.' }
    $sums = @(Get-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt'))
    foreach ($name in @('Direct2dCad.msi', 'Direct2dCad.zip')) {
        $expected = '{0}  {1}' -f (Get-FileHash -LiteralPath (Join-Path $assets $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
        if ($sums -notcontains $expected) { throw "SHA256SUMS.txt does not hold the current hash of ${name}: $($sums -join ' / ')" }
    }
    Set-Content -LiteralPath (Join-Path $assets 'SHA256SUMS-Avalonia.txt') -Value (('2' * 64) + '  Missing.msi') -Encoding ascii
    Assert-Throws { Update-ReleaseChecksums $assets } 'a checksum file listing a missing asset'

    # Release notes say "unsigned" unless signing ran, and carry the version's changelog section or Unreleased.
    $changelog = Join-Path $work 'CHANGELOG.md'
    Set-Content -LiteralPath $changelog -Encoding utf8 -Value @(
        '# Changelog', '', '## [Unreleased]', '', '### Fixed', '', '- Pending fix.', '',
        '## [0.2.1] - 2026-10-20', '', '- Released change.', '', '[Unreleased]: https://example.invalid/compare', '[0.2.1]: https://example.invalid/tag')
    if ((Get-ChangelogSection $changelog '0.2.1') -ne '- Released change.') { throw 'The 0.2.1 section was not extracted without its link definitions.' }
    if ((Get-ChangelogSection $changelog '0.3.0') -notmatch '^### Fixed\s+- Pending fix\.$') { throw 'A version without a section does not fall back to Unreleased.' }
    if ($null -ne (Get-ChangelogSection (Join-Path $work 'missing.md') '0.3.0')) { throw 'A missing changelog yields a section.' }
    $assetNames = @('Direct2dCad-Wpf-0.3.0-win-x64.msi', 'Direct2dCad-Wpf-0.3.0-win-x64.zip', 'Direct2dCad-Avalonia-0.3.0-win-x64.msi', 'Direct2dCad-Avalonia-0.3.0-win-x64.zip',
        'Direct2dCad-Avalonia-0.3.0-symbols.zip', 'Direct2dCad-Wpf-0.3.0-symbols.zip', 'SHA256SUMS.txt', 'Direct2dCad-0.3.0.spdx.json')
    $unsigned = New-ReleaseNotes -Version '0.3.0' -Signed $false -AssetNames $assetNames -ChangelogPath $changelog
    foreach ($expected in @('**This build is unsigned.**', '- `Direct2dCad-Avalonia-0.3.0-symbols.zip` - PDB symbols', '- `Direct2dCad-Avalonia-0.3.0-win-x64.zip` - Avalonia edition, portable',
        '- `Direct2dCad-Wpf-0.3.0-symbols.zip` - PDB symbols', '- `Direct2dCad-Wpf-0.3.0-win-x64.msi` - WPF edition installer',
        '- `Direct2dCad-Wpf-0.3.0-win-x64.zip` - WPF edition, portable', '- `SHA256SUMS.txt` - SHA-256 checksums',
        '- `Direct2dCad-0.3.0.spdx.json` - SPDX 2.2', "## Changes`n`n### Fixed")) {
        if (!$unsigned.Contains($expected)) { throw "Unsigned release notes lack '$expected':`n$unsigned" }
    }
    $signed = New-ReleaseNotes -Version '0.2.1' -Signed $true -AssetNames $assetNames -ChangelogPath $changelog
    if ($signed -match 'unsigned' -or !$signed.Contains('Authenticode-signed') -or !$signed.Contains('- Released change.')) {
        throw "Signed release notes are wrong:`n$signed"
    }
    $wpfOnly = New-ReleaseNotes -Version '0.3.0' -Signed $false -AssetNames @('Direct2dCad-Wpf-0.3.0-win-x64.msi', 'Direct2dCad-Wpf-0.3.0-win-x64.zip', 'SHA256SUMS.txt') -ChangelogPath $changelog
    if ($wpfOnly.Contains('Avalonia edition')) {
        throw "WPF-only release notes mention Avalonia:`n$wpfOnly"
    }
}
finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
Write-Output 'Release asset regression passed.'
