#requires -Version 7.0
<#
.SYNOPSIS
Binds RecoveryMeasurement output to a validated nine-case Reopen run in memory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [Collections.IDictionary] $Ledger,
    [Parameter(Mandatory)] [Xml.XmlElement[]] $Results,
    [switch] $RequireMetrics
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(5)
if ($Results.Count -ne 9 -or $Ledger.cases.Count -ne 9) { throw 'Expected all nine reopen results.' }
$measurements = @{}
$summary = [ordered]@{ recoveryMs = 0D; walBytes = 0L; temporaryBytes = 0L; peakWorkingSetBytes = 0L }
foreach ($result in $Results) {
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Recovery measurement import timed out.' }
    $id = $result.testName
    $stdout = $result.SelectNodes("./*[local-name()='Output']/*[local-name()='StdOut']")
    if ($stdout.Count -gt 1) { throw "Multiple TRX stdout elements for $id." }
    if ($stdout.Count -eq 0 -or $stdout[0].InnerText -notmatch 'G1-METRICS') { continue }
    $text = $stdout[0].InnerText
    if ($text.Length -gt 64KB -or [regex]::Matches($text, '(?i)G1-METRICS').Count -ne 1 -or
        $text -cnotmatch '(?m)^G1-METRICS-v1 ([0-9]{1,19}) ([0-9]{1,19}) ([0-9]{1,19}) ([0-9]{1,19})\r?$') {
        throw "Malformed or duplicate recovery measurement for $id."
    }
    $ticks = [long]$Matches[1]
    $sample = [ordered]@{
        recoveryMs = [decimal]$ticks / [TimeSpan]::TicksPerMillisecond
        walBytes = [long]$Matches[2]
        temporaryBytes = [long]$Matches[3]
        peakWorkingSetBytes = [long]$Matches[4]
    }
    if ($sample.peakWorkingSetBytes -le 0) { throw "Missing process high-water mark for $id." }
    $measurements.Add($id, $sample)
    # 计时按各用例求和。目录快照和进程高水位各取单项最大值。
    $summary.recoveryMs += $sample.recoveryMs
    foreach ($key in 'walBytes','temporaryBytes','peakWorkingSetBytes') {
        $summary[$key] = [Math]::Max($summary[$key], $sample[$key])
    }
}
if ($measurements.Count -eq 0 -and -not $RequireMetrics) { return }
if ($measurements.Count -ne $Results.Count) { throw 'Expected one recovery measurement for each of the nine cases.' }
foreach ($case in $Ledger.cases) {
    $id = $case.caseId
    if (-not $measurements.ContainsKey($id)) { throw "Missing measurement for $id." }
    $case.resourceMetrics = $measurements[$id]
    $measurements.Remove($id)
}
$Ledger.resourceMetrics = $summary
