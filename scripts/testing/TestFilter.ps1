# Test selection and hang/crash diagnostics for dotnet test. Dot-source this file; it only defines functions.
# Run-Regression.ps1 uses it and Test-TestFilter.ps1 checks it.
#
# Categories are xUnit traits, [Trait("Category", "Scale")]. A category list may be an array, a comma-separated
# string ("Scale,Perf", as `pwsh -File` passes it) or both.

function ConvertTo-CategoryList([string[]] $Categories) {
    $names = @($Categories | ForEach-Object { "$_".Split(',') } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    foreach ($name in $names) {
        # VSTest filter syntax treats ( ) & | = ! ~ \ as operators.
        if ($name -notmatch '^[A-Za-z0-9_.-]+$') { throw "Invalid test category '$name'." }
    }
    return @($names | Select-Object -Unique)
}

# The --filter expression, or $null when nothing is filtered. Included categories are ORed; excluded categories and
# additional clauses are ANDed with them, e.g. (Category=Scale|Category=Perf)&FullyQualifiedName!~X.
# Category!=X also keeps tests that have no Category trait at all.
function Get-TestFilter([string[]] $IncludeCategories, [string[]] $ExcludeCategories, [string[]] $AdditionalClauses) {
    $include = @(ConvertTo-CategoryList $IncludeCategories)
    $exclude = @(ConvertTo-CategoryList $ExcludeCategories)
    $overlap = @($include | Where-Object { $exclude -contains $_ })
    if ($overlap.Count -gt 0) { throw "Test categories are both included and excluded: $($overlap -join ', ')" }
    $clauses = [System.Collections.Generic.List[string]]::new()
    if ($include.Count -gt 0) { $clauses.Add('(' + (@($include | ForEach-Object { "Category=$_" }) -join '|') + ')') }
    foreach ($name in $exclude) { $clauses.Add("Category!=$name") }
    foreach ($clause in @($AdditionalClauses | Where-Object { $_ })) { $clauses.Add($clause) }
    if ($clauses.Count -eq 0) { return $null }
    return $clauses -join '&'
}

# dotnet test arguments that write a mini dump and fail the test host when one test runs longer than the timeout
# (e.g. '5m') or the host crashes. The test name in progress is recorded in Sequence_*.xml beside the TRX.
function Get-BlameArguments([string] $HangTimeout) {
    if (!$HangTimeout) { return @() }
    if ($HangTimeout -notmatch '^[0-9]+(\.[0-9]+)?(ms|s|m|h)?$') { throw "Invalid blame hang timeout '$HangTimeout'; use e.g. 5m or 90s." }
    return @('--blame-crash', '--blame-crash-dump-type', 'mini',
        '--blame-hang-timeout', $HangTimeout, '--blame-hang-dump-type', 'mini')
}
