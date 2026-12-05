param(
    [string]$ReleaseVersion = '0.2.2',
    [string]$InstallerVersion = '1.1.2',
    [switch]$SkipValidation,
    [switch]$HeadlessValidation,
    # Only for hosts without a physical GPU (hosted CI runners): -HeadlessValidation alone still checks the GPU path,
    # as a developer machine rebuilding the package must.
    [switch]$SkipGpuValidation,
    [int]$SmokeTimeoutSeconds = 600,
    [int]$GpuTimeoutSeconds = 180,
    [string]$OutputDirectory = '.artifacts')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$artifactRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($repo, $OutputDirectory))
$buildDirectory = Join-Path $artifactRoot 'build'
$publish = Join-Path $artifactRoot ('avalonia-native-' + [Guid]::NewGuid().ToString('N'))
$validation = Join-Path $artifactRoot 'avalonia-native-validation'
$archive = Join-Path $artifactRoot 'Direct2dCad-Avalonia-win-x64.zip'
New-Item -ItemType Directory -Force -Path $artifactRoot, $validation | Out-Null
# NativeAOT stores string literals as UTF-16. The markers are literals that only the harness's code (inside
# SMOKE_TESTS) contains; the launch switches themselves are not markers, because the shared start-file parser
# names them to refuse opening a drawing passed beside a diagnostic switch.
function Test-SmokeHarness([string]$Executable) {
    $bytes = [IO.File]::ReadAllBytes($Executable)
    foreach ($offset in 0, 1) {
        $text = [Text.Encoding]::Unicode.GetString($bytes, $offset, $bytes.Length - $offset)
        if ($text.Contains('smoke-profile') -or $text.Contains('native-smoke.json')) { return $true }
    }
    return $false
}
Push-Location $repo
try {
    & dotnet restore (Join-Path $PSScriptRoot 'Direct2dCad.Avalonia.csproj') --locked-mode -p:ContinuousIntegrationBuild=true "-p:ArtifactsPath=$buildDirectory" -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'Locked Avalonia restore failed.' }
    # The client declares win-x64 itself. A global -r would also rewrite every shared project's lock file.
    # The shipped executable excludes the smoke harness; SmokeTests=false also overrides an environment variable.
    & dotnet publish (Join-Path $PSScriptRoot 'Direct2dCad.Avalonia.csproj') -c Release --no-restore -p:ContinuousIntegrationBuild=true -p:SmokeTests=false `
        "-p:ArtifactsPath=$buildDirectory" `
        -p:Version=$ReleaseVersion -p:InformationalVersion=$ReleaseVersion -p:AssemblyVersion=$ReleaseVersion -p:FileVersion=$ReleaseVersion `
        -p:UseSharedCompilation=false -nodeReuse:false -m:1 -p:TrimmerSingleWarn=false -o $publish *> (Join-Path $artifactRoot 'avalonia-native-publish.log')
    if ($LASTEXITCODE -ne 0) { throw "NativeAOT publication failed. See $(Join-Path $artifactRoot 'avalonia-native-publish.log')." }
    if (Test-Path -LiteralPath (Join-Path $publish 'Direct2dCad.Ole.Native.dll')) { throw 'Publication still contains the removed custom C++ bridge.' }
    if (Test-SmokeHarness (Join-Path $publish 'Direct2dCad.Avalonia.exe')) { throw 'The shipped executable contains the smoke harness.' }
    $hash = (Get-FileHash -LiteralPath (Join-Path $publish 'Direct2dCad.Avalonia.exe') -Algorithm SHA256).Hash
    if (!$SkipValidation) {
        # The checks run in a second NativeAOT publication of the same sources with the harness compiled in.
        # Its own artifacts path keeps the two configurations' intermediate files apart.
        $smokeBuildDirectory = Join-Path $artifactRoot 'build-smoke'
        $smokePublish = Join-Path $artifactRoot ('avalonia-native-smoke-' + [Guid]::NewGuid().ToString('N'))
        & dotnet restore (Join-Path $PSScriptRoot 'Direct2dCad.Avalonia.csproj') --locked-mode -p:ContinuousIntegrationBuild=true -p:SmokeTests=true "-p:ArtifactsPath=$smokeBuildDirectory" -v minimal
        if ($LASTEXITCODE -ne 0) { throw 'Locked Avalonia smoke restore failed.' }
        & dotnet publish (Join-Path $PSScriptRoot 'Direct2dCad.Avalonia.csproj') -c Release --no-restore -p:ContinuousIntegrationBuild=true -p:SmokeTests=true `
            "-p:ArtifactsPath=$smokeBuildDirectory" `
            -p:Version=$ReleaseVersion -p:InformationalVersion=$ReleaseVersion -p:AssemblyVersion=$ReleaseVersion -p:FileVersion=$ReleaseVersion `
            -p:UseSharedCompilation=false -nodeReuse:false -m:1 -p:TrimmerSingleWarn=false -o $smokePublish *> (Join-Path $artifactRoot 'avalonia-native-smoke-publish.log')
        if ($LASTEXITCODE -ne 0) { throw "NativeAOT smoke publication failed. See $(Join-Path $artifactRoot 'avalonia-native-smoke-publish.log')." }
        $smokeExe = Join-Path $smokePublish 'Direct2dCad.Avalonia.exe'
        if (!(Test-SmokeHarness $smokeExe)) { throw 'The smoke publication does not contain the smoke harness.' }
        # Only the executable may differ: every bundled DLL must be the one the shipped publication carries.
        $shippedDlls = @(Get-ChildItem -LiteralPath $publish -File -Filter *.dll | Sort-Object Name | ForEach-Object { $_.Name + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash })
        $smokeDlls = @(Get-ChildItem -LiteralPath $smokePublish -File -Filter *.dll | Sort-Object Name | ForEach-Object { $_.Name + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash })
        if (($shippedDlls -join "`n") -ne ($smokeDlls -join "`n")) { throw 'The smoke publication bundles different DLLs from the shipped one.' }
        $smokeHash = (Get-FileHash -LiteralPath $smokeExe -Algorithm SHA256).Hash
        $oldSettings = $env:DIRECT2DCAD_SETTINGS_DIRECTORY
        $oldRecovery = $env:DIRECT2DCAD_RECOVERY_DIRECTORY
        try {
            $run = Join-Path $validation ('runs/' + [Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $run | Out-Null
            $env:DIRECT2DCAD_SETTINGS_DIRECTORY = Join-Path $run 'settings'
            $env:DIRECT2DCAD_RECOVERY_DIRECTORY = Join-Path $run 'recovery'
            $report = Join-Path $run 'report.json'
            $smokeFlag = if ($HeadlessValidation) { '--smoke-test-headless' } else { '--smoke-test' }
            $process = Start-Process -FilePath $smokeExe -ArgumentList @($smokeFlag, ('"' + $report + '"')) -WindowStyle Hidden -PassThru
            if (!$process.WaitForExit($SmokeTimeoutSeconds * 1000)) { $process.Kill(); throw "Native smoke exceeded $SmokeTimeoutSeconds seconds." }
            if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw "Native smoke failed. Report: $report" }
            $result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
            if (!$result.NativeAot -or $result.Failure -or $result.ExecutableSha256 -ne $smokeHash) { throw 'Native smoke evidence does not match the smoke executable.' }
            $gpuResult = $null
            if ($SkipGpuValidation) {
                Write-Host 'Offscreen GPU: skipped by -SkipGpuValidation (a host without a physical GPU cannot share frames).'
            } else {
                $gpuReport = Join-Path $run 'gpu-report.json'
                $gpuProcess = Start-Process -FilePath $smokeExe -ArgumentList @('--gpu-test-offscreen', ('"' + $gpuReport + '"')) -WindowStyle Hidden -PassThru
                if (!$gpuProcess.WaitForExit($GpuTimeoutSeconds * 1000)) { $gpuProcess.Kill(); throw "Offscreen GPU validation exceeded $GpuTimeoutSeconds seconds." }
                if ($gpuProcess.ExitCode -ne 0 -or !(Test-Path -LiteralPath $gpuReport)) { throw "Offscreen GPU validation failed. Report: $gpuReport" }
                $gpuResult = Get-Content -LiteralPath $gpuReport -Raw | ConvertFrom-Json
                if (!$gpuResult.NativeAot -or $gpuResult.Failure -or $gpuResult.ExecutableSha256 -ne $smokeHash -or $gpuResult.SharedFrames -lt 12 -or $gpuResult.CpuReadbacks -ne 0 -or $gpuResult.ApplicationWindowsCreated) { throw 'Shared GPU evidence is incomplete or differs from the smoke executable.' }
                Copy-Item -LiteralPath $gpuReport -Destination (Join-Path $validation 'gpu-report.json') -Force
                Write-Host "Offscreen GPU: $($gpuResult.SharedFrames) actual Avalonia imported frames; zero CPU readbacks."
            }
            Copy-Item -LiteralPath $report -Destination (Join-Path $validation 'report.json') -Force
            Write-Host "Native smoke: $($result.Passed.Count) checks passed; smoke SHA256 $smokeHash; shipped SHA256 $hash"
        } finally { $env:DIRECT2DCAD_SETTINGS_DIRECTORY = $oldSettings; $env:DIRECT2DCAD_RECOVERY_DIRECTORY = $oldRecovery }
    }
    # Keep previous running builds intact. Each module set gets its own output folder.
    $modules = Get-ChildItem -LiteralPath $publish -File | Where-Object { $_.Extension -in '.exe', '.dll' } | Sort-Object Name
    $moduleHashes = ($modules | ForEach-Object { $_.Name + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join "`n"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $packageId = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($moduleHashes)))).Replace('-', '').Substring(0, 12).ToLowerInvariant() } finally { $sha.Dispose() }
    $portable = Join-Path $artifactRoot ('Direct2dCad-Avalonia-win-x64-' + $packageId)
    New-Item -ItemType Directory -Force -Path $portable | Out-Null
    foreach ($module in $modules) {
        $destination = Join-Path $portable $module.Name
        if (!(Test-Path -LiteralPath $destination)) { Copy-Item -LiteralPath $module.FullName -Destination $destination }
        elseif ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $module.FullName -Algorithm SHA256).Hash) { throw "Portable module differs: $destination" }
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $repo 'Direct2dCad.wpf/Direct2dCad.ico') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $repo 'docs/AVALONIA-WINDOWS.md') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $repo 'docs/AVALONIA-UI-PARITY.md') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $repo 'docs/AVALONIA-UI-LIBRARIES.md') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-UI-LICENSES.txt') -Destination $portable
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-INTEROP-LICENSES.txt') -Destination $portable
    if (!$SkipValidation) {
        # Keep internal smoke-test screenshots in the validation evidence directory, never in the shipped user ZIP.
        $validationPreviews = Join-Path $validation 'previews'
        New-Item -ItemType Directory -Force -Path $validationPreviews | Out-Null
        foreach ($preview in @('preview-light.png', 'preview-dark.png', 'dialog-light.png', 'dialog-dark.png','dock-auto-hide.png','dock-split.png','dock-guides.png','dock-drag.png','dock-floating-borderless.png','exit-confirmation.png','exit-unsaved.png','print-light.png','print-dark.png','radial-overlay.png','radial-control-stationary.png','radial-released-stationary.png','canvas-context-menu.png','canvas-scrollbar-pressed.png','print-scrollbar-pressed.png','property-compact.png','choices-light.png','choices-dark.png','choices-color-popup.png','choices-list-popup.png','file-menu-compact.png','layer-menu-compact.png','explicit-color-source.png','chinese-menu.png','chinese-unsaved-dialog.png','drawing-icons-light.png','drawing-icons-dark.png','radial-icon-atlas.png')) {
            $previewPath = Join-Path $run $preview
            if (Test-Path -LiteralPath $previewPath) { Copy-Item -LiteralPath $previewPath -Destination $validationPreviews -Force }
        }
        $documentedEvidence = Join-Path $repo 'docs/avalonia-native-verification.json'
        $documentedResult = if (Test-Path -LiteralPath $documentedEvidence) { Get-Content -LiteralPath $documentedEvidence -Raw | ConvertFrom-Json } else { $null }
        if ($documentedResult.ProductExecutableSha256 -eq $hash) {
            Copy-Item -LiteralPath $documentedEvidence -Destination (Join-Path $portable 'validation.json') -Force
            $uiEvidencePath = Join-Path $repo 'docs/avalonia-ui-parity-verification.json'
            if (Test-Path -LiteralPath $uiEvidencePath) {
                $uiEvidence = Get-Content -LiteralPath $uiEvidencePath -Raw | ConvertFrom-Json
                if ($uiEvidence.ExecutableSha256 -eq $hash) {
                    Copy-Item -LiteralPath $uiEvidencePath -Destination $validation -Force
                    # Preserve the reviewed screenshot/report pair in the validation directory, not the user ZIP.
                    foreach ($previewEvidence in $uiEvidence.Screenshots) {
                        $reviewedPreview = Join-Path $repo $previewEvidence.SourcePath
                        if ([IO.Path]::GetFileName($previewEvidence.File) -ne $previewEvidence.File -or
                            (Get-FileHash -LiteralPath $reviewedPreview -Algorithm SHA256).Hash -ne $previewEvidence.Sha256) { throw 'Reviewed UI screenshot differs from its evidence.' }
                        Copy-Item -LiteralPath $reviewedPreview -Destination (Join-Path $validationPreviews $previewEvidence.File) -Force
                    }
                }
            }
        } else {
            $result | Add-Member -NotePropertyName HeadlessValidation -NotePropertyValue ([bool]$HeadlessValidation) -Force
            $result | Add-Member -NotePropertyName GpuValidationSkipped -NotePropertyValue ([bool]$SkipGpuValidation) -Force
            $result | Add-Member -NotePropertyName Gpu -NotePropertyValue $gpuResult -Force
            # ExecutableSha256 names the smoke executable that ran the checks; this names the shipped one they certify.
            $result | Add-Member -NotePropertyName ProductExecutableSha256 -NotePropertyValue $hash -Force
            $result | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $portable 'validation.json') -Encoding utf8
        }
    }
    Get-ChildItem -LiteralPath $portable -File | Where-Object { $_.Name -ne 'manifest.json' } | ForEach-Object { [PSCustomObject]@{ File = $_.Name; Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $portable 'manifest.json') -Encoding utf8
    Compress-Archive -LiteralPath $portable -DestinationPath $archive -Force
    if (!$SkipValidation) { & (Join-Path $PSScriptRoot 'verify-package.ps1') -PackageDirectory $portable -SkipGpuValidation:$SkipGpuValidation }
    if (!$SkipValidation) {
        $releaseZip = Join-Path $artifactRoot "Direct2dCad-Avalonia-$ReleaseVersion-win-x64.zip"
        Copy-Item -LiteralPath $archive -Destination $releaseZip -Force
        & (Join-Path $PSScriptRoot 'build-installer.ps1') -PackageDirectory $portable -ReleaseVersion $ReleaseVersion -InstallerVersion $InstallerVersion -OutputDirectory $artifactRoot
        if (!$?) { throw 'Avalonia MSI package was not created.' }
        $installer = Join-Path $artifactRoot "Direct2dCad-Avalonia-$ReleaseVersion-win-x64.msi"
        if (!(Test-Path -LiteralPath $installer -PathType Leaf)) { throw 'Avalonia MSI package was not created.' }
        $checksums = foreach ($file in @(Get-Item -LiteralPath $releaseZip,$installer)) {
            '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(),$file.Name
        }
        $checksumsPath = Join-Path $artifactRoot "SHA256SUMS-Avalonia-$ReleaseVersion.txt"
        $checksums | Set-Content -LiteralPath $checksumsPath -Encoding ascii
        Write-Host "ZIP: $releaseZip"
        Write-Host "MSI: $installer"
        Write-Host "SHA256: $checksumsPath"
    } else {
        Write-Warning 'Validation was skipped; no versioned release assets or MSI were created.'
    }
    Write-Host "Portable: $portable"
    if (!$SkipValidation) { Write-Host "ZIP: $releaseZip" }
} finally { Pop-Location }

