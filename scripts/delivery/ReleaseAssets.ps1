# Release asset helpers for Build-GitHubRelease.ps1 and .github/workflows/release.yml. Dot-source this file; it only
# defines functions. Test-ReleaseAssets.ps1 checks them.

# Moves every PDB out of a publish folder into a symbols folder (keeping relative paths) and zips it, so the shipped
# folder, MSI and ZIP contain no PDBs while the symbols stay available as a separate asset. Returns the PDB count.
function Export-ReleaseSymbols([string] $PublishDirectory, [string] $SymbolsDirectory, [string] $ZipPath) {
    $publish = [IO.Path]::GetFullPath($PublishDirectory).TrimEnd('\', '/')
    $symbols = [IO.Path]::GetFullPath($SymbolsDirectory)
    if (Test-Path -LiteralPath $symbols) { throw "The symbols directory already exists: $symbols" }
    $pdbs = @(Get-ChildItem -LiteralPath $publish -Filter *.pdb -File -Recurse)
    if ($pdbs.Count -eq 0) { throw "The publish output contains no PDBs: $publish" }
    foreach ($pdb in $pdbs) {
        $destination = Join-Path $symbols $pdb.FullName.Substring($publish.Length + 1)
        [void] (New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination))
        Move-Item -LiteralPath $pdb.FullName -Destination $destination
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($symbols, [IO.Path]::GetFullPath($ZipPath), [IO.Compression.CompressionLevel]::Optimal, $false)
    return $pdbs.Count
}

# Recomputes the hashes in every SHA256SUMS*.txt of a folder, e.g. after signing changed the MSI bytes. Each line is
# "<sha256>  <file name>"; a listed file that is missing fails instead of keeping a stale hash.
function Update-ReleaseChecksums([string] $AssetsDirectory) {
    $updated = 0
    foreach ($sums in @(Get-ChildItem -LiteralPath $AssetsDirectory -Filter 'SHA256SUMS*.txt' -File)) {
        $lines = foreach ($line in @(Get-Content -LiteralPath $sums.FullName | Where-Object { $_.Trim() })) {
            if ($line -notmatch '^[0-9a-fA-F]{64}  (?<name>.+)$') { throw "Unexpected checksum line in $($sums.Name): $line" }
            $file = Join-Path $AssetsDirectory $Matches.name
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "$($sums.Name) lists $($Matches.name), which is not in $AssetsDirectory." }
            '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(), $Matches.name
            $updated++
        }
        $lines | Set-Content -LiteralPath $sums.FullName -Encoding ascii
    }
    return $updated
}

# The body of a CHANGELOG.md section (Keep a Changelog: "## [0.3.0] - 2026-12-01"), or of [Unreleased] when the
# version has no section yet, or $null.
function Get-ChangelogSection([string] $ChangelogPath, [string] $Version) {
    if (!(Test-Path -LiteralPath $ChangelogPath -PathType Leaf)) { return $null }
    $sections = @{}
    $current = $null
    foreach ($line in (Get-Content -LiteralPath $ChangelogPath -Encoding UTF8)) {
        if ($line -match '^## \[(?<name>[^\]]+)\]') { $current = $Matches.name; $sections[$current] = [Collections.Generic.List[string]]::new(); continue }
        # Link reference definitions at the end ([0.2.1]: https://...) are not part of the last section.
        if ($line -match '^\[[^\]]+\]:\s') { $current = $null; continue }
        if ($current) { $sections[$current].Add($line) }
    }
    foreach ($name in @($Version, 'Unreleased')) {
        if ($sections.ContainsKey($name)) {
            $body = ($sections[$name] -join "`n").Trim()
            if ($body) { return $body }
        }
    }
    return $null
}

# Markdown release notes. Signed means the MSI installers carry an Authenticode signature; the notes say "unsigned"
# whenever the signing step was skipped.
function New-ReleaseNotes([string] $Version, [bool] $Signed, [string[]] $AssetNames, [string] $ChangelogPath) {
    $notes = [Collections.Generic.List[string]]::new()
    $hasAvalonia = @($AssetNames | Where-Object { $_ -like 'Direct2dCad-Avalonia-*' }).Count -gt 0
    if ($hasAvalonia) {
        $notes.Add("Direct2dCad $Version for Windows x64: the WPF edition (self-contained .NET runtime) and the Avalonia edition (NativeAOT). The editions install side by side.")
    } else {
        $notes.Add("Direct2dCad $Version for Windows x64: the WPF edition (self-contained .NET runtime).")
    }
    $notes.Add('')
    if ($Signed) {
        $notes.Add('The MSI installers are Authenticode-signed. The program files inside them and the portable ZIPs are not signed.')
    } else {
        $notes.Add('**This build is unsigned.** Neither the installers nor the program files carry a code signature, so Windows may warn about an unknown publisher. Compare downloads with the SHA256SUMS files.')
    }
    $notes.Add('')
    $notes.Add('## Assets')
    $notes.Add('')
    foreach ($name in @($AssetNames | Sort-Object)) {
        $description = switch -Regex ($name) {
            '-symbols\.zip$' { 'PDB symbols for crash analysis; not needed to run the app'; break }
            '^Direct2dCad-Wpf-.*\.msi$' { 'WPF edition installer'; break }
            '^Direct2dCad-Wpf-.*\.zip$' { 'WPF edition, portable'; break }
            '^Direct2dCad-Avalonia-.*\.msi$' { 'Avalonia edition installer'; break }
            '^Direct2dCad-Avalonia-.*\.zip$' { 'Avalonia edition, portable'; break }
            '^SHA256SUMS' { 'SHA-256 checksums'; break }
            '\.spdx\.json$' { 'SPDX 2.2 software bill of materials'; break }
            default { '' }
        }
        $notes.Add("- ``$name``$(if ($description) { " - $description" })")
    }
    $changes = Get-ChangelogSection $ChangelogPath $Version
    if ($changes) {
        $notes.Add('')
        $notes.Add('## Changes')
        $notes.Add('')
        $notes.Add($changes)
    }
    return ($notes -join "`n") + "`n"
}
