param(
    [string] $RepositoryRoot = (Join-Path $PSScriptRoot '../..'),
    [string] $Configuration = 'Debug'
)

# Runs tools/Direct2dCad.Avalonia.Generate into a temporary folder and fails when its output differs from
# the committed Avalonia views: a WPF view or generator change must be regenerated and committed, and no
# generated view may be left behind once the generator stops producing it. Line endings are ignored.
$ErrorActionPreference = 'Stop'
$repositoryPath = [System.IO.Path]::GetFullPath($RepositoryRoot)
$project = Join-Path $repositoryPath 'tools/Direct2dCad.Avalonia.Generate/Direct2dCad.Avalonia.Generate.csproj'
$output = Join-Path ([System.IO.Path]::GetTempPath()) ('d2c-generated-views-' + [guid]::NewGuid().ToString('N'))
# The files the generator writes outside Views/Generated.
$generatedFiles = @(
    'CadEnumLabelData.cs', 'CadIconData.cs', 'EnumValues.cs', 'GeneratedViews.cs',
    'LayoutOptions.source.xml', 'OleObjectPropertyView.xml', 'view-generation-audit.txt'
)

function Get-RelativeFiles([string] $clientRoot) {
    $files = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $generatedViews = Join-Path $clientRoot 'Views/Generated'
    if (Test-Path -LiteralPath $generatedViews) {
        foreach ($file in Get-ChildItem -LiteralPath $generatedViews -File) { [void] $files.Add('Views/Generated/' + $file.Name) }
    }
    foreach ($name in $generatedFiles) {
        if (Test-Path -LiteralPath (Join-Path $clientRoot $name) -PathType Leaf) { [void] $files.Add($name) }
    }
    return $files
}

function Read-Normalized([string] $path) {
    return [System.IO.File]::ReadAllText($path).Replace("`r`n", "`n")
}

try {
    New-Item -ItemType Directory -Path $output | Out-Null
    & dotnet run --project $project -c $Configuration -- $repositoryPath --output $output
    if ($LASTEXITCODE -ne 0) { throw "Generated views: the generator failed with exit code $LASTEXITCODE." }

    $committedRoot = Join-Path $repositoryPath 'Direct2dCad.Avalonia.UI'
    $generatedRoot = Join-Path $output 'Direct2dCad.Avalonia.UI'
    $committed = Get-RelativeFiles $committedRoot
    $generated = Get-RelativeFiles $generatedRoot
    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $committed) {
        if (!$generated.Contains($name)) { $failures.Add("Committed but no longer generated (delete it): Direct2dCad.Avalonia/$name") }
    }
    foreach ($name in $generated) {
        if (!$committed.Contains($name)) { $failures.Add("Generated but not committed: Direct2dCad.Avalonia/$name") }
        elseif ((Read-Normalized (Join-Path $committedRoot $name)) -cne (Read-Normalized (Join-Path $generatedRoot $name))) {
            $failures.Add("Differs from the generator output: Direct2dCad.Avalonia/$name")
        }
    }

    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host $_ }
        throw "Generated views: $($failures.Count) file(s) are out of date. Run 'dotnet run --project tools/Direct2dCad.Avalonia.Generate -- .' from the repository root and commit the result."
    }
    Write-Host "Generated views: $($generated.Count) files match the generator."
}
finally {
    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
}
