[CmdletBinding()]
param([Parameter(Mandatory)][string] $ResultsPath)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Core') { throw 'Run with PowerShell 7.' }
$out = (Resolve-Path -LiteralPath $ResultsPath).Path
$report = @(Get-ChildItem -LiteralPath $out -Filter coverage.json -File -Recurse | Group-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } | ForEach-Object { $_.Group[0] })
if ($report.Count -ne 1) { throw "Expected one Coverlet JSON report, got $($report.Count) in $out" }
$coverage = Get-Content -LiteralPath $report[0].FullName -Raw | ConvertFrom-Json -AsHashtable
$classes = foreach ($assembly in $coverage.Keys) {
    foreach ($file in $coverage[$assembly].Keys) {
        foreach ($type in $coverage[$assembly][$file].Keys) {
            $lineHit = 0; $lineCount = 0; $branchHit = 0; $branchCount = 0
            foreach ($method in $coverage[$assembly][$file][$type].Values) {
                foreach ($hits in $method.Lines.Values) { $lineCount++; if ($hits -gt 0) { $lineHit++ } }
                foreach ($branch in $method.Branches) { $branchCount++; if ($branch.Hits -gt 0) { $branchHit++ } }
            }
            [pscustomobject] @{ Assembly=$assembly; Class=$type; File=$file;
                LinesCovered=$lineHit; LinesValid=$lineCount; BranchesCovered=$branchHit; BranchesValid=$branchCount;
                UncoveredLines=$lineCount-$lineHit; UncoveredBranches=$branchCount-$branchHit }
        }
    }
}
function Sum-Measure($name, $rows) {
    [pscustomobject] @{ Assembly=$name; LinesCovered=[int]($rows | Measure-Object LinesCovered -Sum).Sum;
        LinesValid=[int]($rows | Measure-Object LinesValid -Sum).Sum; BranchesCovered=[int]($rows | Measure-Object BranchesCovered -Sum).Sum;
        BranchesValid=[int]($rows | Measure-Object BranchesValid -Sum).Sum }
}
$metrics = @($classes | Group-Object Assembly | ForEach-Object { Sum-Measure $_.Name $_.Group })
$metrics += Sum-Measure 'Coverlet overall (measured assemblies)' $classes
$unmeasured = @('LanChat.Domain.dll','LanChat.Application.dll','LanChat.Infrastructure.dll','LanChat.WinForms.exe','LanChat.Signing.exe') |
    Where-Object { $_ -notin $metrics.Assembly }
$metrics | Export-Csv -LiteralPath (Join-Path $out 'coverage-summary.csv') -NoTypeInformation
$classes | Sort-Object UncoveredLines -Descending | Export-Csv -LiteralPath (Join-Path $out 'uncovered-by-class.csv') -NoTypeInformation
$metrics | Format-Table -AutoSize
if ($unmeasured) { Write-Output ('Not measured by this collector: ' + ($unmeasured -join ', ')) }
