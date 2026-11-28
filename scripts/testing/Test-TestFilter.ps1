$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestFilter.ps1')

function Assert-Equal($Actual, $Expected, [string] $Because) {
    if ($Actual -cne $Expected) { throw "${Because}: expected '$Expected', got '$Actual'." }
}
function Assert-Throws([scriptblock] $Action, [string] $Because) {
    try { & $Action | Out-Null }
    catch { return }
    throw "Expected a failure: $Because"
}

$clipboard = 'FullyQualifiedName!~CadImageAndOleClipboardContentEnterMovablePasteAndCanBePlaced'
Assert-Equal (Get-TestFilter) $null 'No categories and no clauses filter nothing'
Assert-Equal (Get-TestFilter -ExcludeCategories 'Scale,Perf') 'Category!=Scale&Category!=Perf' 'A comma-separated exclusion list'
Assert-Equal (Get-TestFilter -ExcludeCategories @('Scale', 'Perf')) 'Category!=Scale&Category!=Perf' 'An exclusion array'
Assert-Equal (Get-TestFilter -ExcludeCategories @('Scale, Perf', 'Scale', '')) 'Category!=Scale&Category!=Perf' 'Mixed, padded and repeated names'
Assert-Equal (Get-TestFilter -IncludeCategories 'Scale,Perf') '(Category=Scale|Category=Perf)' 'Included categories are ORed'
Assert-Equal (Get-TestFilter -IncludeCategories 'Perf' -AdditionalClauses $clipboard) "(Category=Perf)&$clipboard" 'Inclusion keeps the clipboard exclusion'
Assert-Equal (Get-TestFilter -ExcludeCategories 'Scale' -AdditionalClauses @($clipboard, $null)) "Category!=Scale&$clipboard" 'Exclusion keeps the clipboard exclusion'
Assert-Throws { Get-TestFilter -IncludeCategories 'Scale' -ExcludeCategories 'Perf,Scale' } 'a category both included and excluded'
Assert-Throws { Get-TestFilter -ExcludeCategories 'Scale|Perf' } 'a category containing a filter operator'
Assert-Throws { Get-TestFilter -IncludeCategories 'Category=Scale' } 'a category written as a filter clause'

Assert-Equal (@(Get-BlameArguments '')).Count 0 'Blame is off by default'
Assert-Equal ((Get-BlameArguments '5m') -join ' ') '--blame-crash --blame-crash-dump-type mini --blame-hang-timeout 5m --blame-hang-dump-type mini' 'Blame arguments'
Assert-Equal ((Get-BlameArguments '90s') -join ' ') '--blame-crash --blame-crash-dump-type mini --blame-hang-timeout 90s --blame-hang-dump-type mini' 'Blame timeout in seconds'
Assert-Throws { Get-BlameArguments '5 minutes' } 'an unparseable hang timeout'
Write-Output 'Test filter regression passed.'
