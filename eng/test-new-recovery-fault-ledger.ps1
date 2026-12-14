#requires -Version 7.0
<#
.SYNOPSIS
Tests the G1 importer against local Release TRX files before rebuilding the binaries.
.DESCRIPTION
Use a measured nine-case Reopen run. The full check also requires the exact Core and Crash runs.
Only scratch copies are modified. No existing ledger or original TRX is replaced.
#>
[CmdletBinding(DefaultParameterSetName = 'Full')]
param(
    [Parameter(Mandatory)] [string] $ReopenTrx,
    [Parameter(Mandatory, ParameterSetName = 'Full')] [string] $CoreTrx,
    [Parameter(Mandatory, ParameterSetName = 'Full')] [string] $CrashTrx,
    [Parameter(Mandatory, ParameterSetName = 'Smoke')] [switch] $Smoke
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(45)
$importer = Join-Path $PSScriptRoot 'new-recovery-evidence-ledger.ps1'
$base = Join-Path $PSScriptRoot '../.publishing/tmp'
if (-not (Test-Path -LiteralPath $base -PathType Container)) { $base = [IO.Path]::GetTempPath() }
$base = (Get-Item -LiteralPath $base).FullName.TrimEnd([IO.Path]::DirectorySeparatorChar)
$folder = Join-Path $base ('test-g1-import-' + [Guid]::NewGuid().ToString('N'))
$trx = Join-Path $folder 'test.trx'
$json = Join-Path $folder 'ledger.json'
$script:checks = 0

function Clear-RecoveryFixtures {
    $current = Get-Item -LiteralPath $folder
    if ($current.FullName -cne $folder -or $current.Parent.FullName -cne $base -or
        ($current.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected test directory.' }
    foreach ($file in $trx, $json) {
        if ([IO.File]::Exists($file)) {
            $item = Get-Item -LiteralPath $file
            if ($item.FullName -cne $file -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Unexpected fixture path.'
            }
            Remove-Item -LiteralPath $file
        }
    }
}

function Get-RecoveryFixture([string] $Path) {
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -gt 4MB) { throw 'TRX exceeds 4 MiB.' }
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = 4MB
    $reader = [Xml.XmlReader]::Create($file.FullName, $settings)
    try { $xml = [Xml.XmlDocument]::new(); $xml.Load($reader); return $xml }
    finally { $reader.Dispose() }
}

function Test-RecoveryImport([string] $Title, [scriptblock] $Change, [switch] $Accept,
                             [string] $Suite = 'Reopen', [switch] $Optional) {
    if ([DateTime]::UtcNow -ge $deadline -or $script:checks -ge 40) { throw 'Importer test budget exceeded.' }
    $copy = $fixture.CloneNode($true)
    $run = $copy.TestRun
    $results = $run.Results.UnitTestResult
    & $Change
    $copy.Save($trx)
    $parameters = @{ TrxPath = $trx; Suite = $Suite; RequireMetrics = ($Suite -eq 'Reopen' -and -not $Optional) }
    $succeeded = $false
    try {
        $null = & $importer @parameters
        $succeeded = $true
    }
    catch { if ($Accept) { throw } }
    if ($succeeded -ne [bool]$Accept -or [IO.File]::Exists($json) -ne [bool]$Accept) {
        throw "Unexpected import result for $Title."
    }
    if ($Accept) {
        $ledger = Get-Content -LiteralPath $json -Raw | ConvertFrom-Json -AsHashtable
        $models = @($ledger.cases.model | Sort-Object -Unique)
        $expected = switch ($Suite) { Reopen { 9 } Core { 19 } Crash { 9 } }
        $filter = (& $importer -Suite $Suite -FilterOnly) -split '\|' -replace '^FullyQualifiedName=', ''
        if ($ledger.cases.Count -ne $expected -or $filter.Count -ne $expected -or
            $models.Count -ne [Math]::Min(9, $expected) -or
            ($ledger.cases.caseId -join '|') -cne ($filter -join '|') -or
            $ledger.evidenceLayers.automated -cne 'PASS' -or
            $ledger.artifacts[0].sha256 -ine (Get-FileHash -LiteralPath $trx).Hash) {
            throw "Unexpected suite or receipt for $Title."
        }
        if ($parameters.RequireMetrics) {
            $validator = Join-Path $PSScriptRoot 'validate-recovery-evidence-ledger.ps1'
            $null = & $validator -Path $json -RequireMetrics
            $ledger.cases[0].model, $ledger.cases[1].model = $ledger.cases[1].model, $ledger.cases[0].model
            [IO.File]::WriteAllText($json, ($ledger | ConvertTo-Json -Depth 10))
            $detected = $false
            try { $null = & $validator -Path $json -RequireMetrics }
            catch { if ($_.Exception.Message -notlike '*Wrong Reopen test*') { throw }; $detected = $true }
            if (-not $detected) { throw 'Changed recovery model accepted.' }
            $script:checks++
            $ledger.cases[0].model, $ledger.cases[1].model = $ledger.cases[1].model, $ledger.cases[0].model
            # 同时篡改单项与总量，聚合仍一致时也必须由原始 TRX 检出。
            $originalTemporary = $ledger.cases[0].resourceMetrics.temporaryBytes
            $originalMaximum = $ledger.resourceMetrics.temporaryBytes
            $ledger.cases[0].resourceMetrics.temporaryBytes = [long]$ledger.resourceMetrics.temporaryBytes + 1
            $ledger.resourceMetrics.temporaryBytes = $ledger.cases[0].resourceMetrics.temporaryBytes
            [IO.File]::WriteAllText($json, ($ledger | ConvertTo-Json -Depth 10))
            $detected = $false
            try { $null = & $validator -Path $json -RequireMetrics }
            catch { if ($_.Exception.Message -notlike '*differs from its TRX sample*') { throw }; $detected = $true }
            if (-not $detected) { throw 'Changed recovery sample accepted.' }
            $script:checks++
            $ledger.cases[0].resourceMetrics.temporaryBytes = $originalTemporary
            $ledger.resourceMetrics.temporaryBytes = $originalMaximum
            $samples = @($ledger.cases.resourceMetrics)
            if ($samples.Count -ne 9 -or $ledger.resourceMetrics.peakWorkingSetBytes -le 0 -or
                [Math]::Abs(($samples.recoveryMs | Measure-Object -Sum).Sum - $ledger.resourceMetrics.recoveryMs) -gt 0.00001) {
                throw 'Missing metrics or recovery total mismatch.'
            }
            foreach ($key in 'walBytes','temporaryBytes','peakWorkingSetBytes') {
                if (($samples.$key | Measure-Object -Maximum).Maximum -ne $ledger.resourceMetrics[$key]) {
                    throw "Incorrect peak value for $key."
                }
            }
        }
        elseif ($null -ne $ledger.resourceMetrics.recoveryMs) { throw 'Unexpected metrics.' }
        if ($Suite -eq 'Core') {
            $timeouts = @($ledger.cases | Where-Object phase -CEQ 'lock-timeout')
            if ($timeouts.Count -ne 1 -or $timeouts[0].Contains('reopened') -or
                -not $ledger.binaries.Contains('SonnetDB.Data.dll')) { throw 'Unexpected Core case mapping.' }
        }
        if ($Suite -eq 'Crash' -and -not $ledger.binaries.Contains('SonnetDB.CrashTests.Child.dll')) {
            throw 'Missing crash worker identity.'
        }
    }
    Clear-RecoveryFixtures
    $script:checks++
}

$null = New-Item -Path $folder -ItemType Directory
try {
    $fixture = Get-RecoveryFixture $ReopenTrx
    Test-RecoveryImport 'measured reopen' {} -Accept
    Test-RecoveryImport 'negative bytes' { $results[0].Output.StdOut = 'G1-METRICS-v1 1 -2 3 4' }
    if ($Smoke) { Write-Output "PASS $checks recovery importer smoke checks."; return }
    Test-RecoveryImport 'missing sample' { $results[0].Output.StdOut = '' } -Optional
    Test-RecoveryImport 'duplicate sample' { $results[0].Output.StdOut += [char]10 + $results[0].Output.StdOut }
    Test-RecoveryImport 'wrong version' { $results[0].Output.StdOut = 'G1-METRICS-v2 1 2 3 4' }
    Test-RecoveryImport 'overflow' { $results[0].Output.StdOut = 'G1-METRICS-v1 9223372036854775808 1 0 4' }
    Test-RecoveryImport 'zero peak' { $results[0].Output.StdOut = 'G1-METRICS-v1 1 2 3 0' }
    Test-RecoveryImport 'trailing data' { $results[0].Output.StdOut = 'G1-METRICS-v1 1 2 3 4 other' }
    Test-RecoveryImport 'required absent' { foreach ($hit in $results) { $hit.Output.StdOut = '' } }
    Test-RecoveryImport 'legacy unmeasured' { foreach ($hit in $results) { $hit.Output.StdOut = '' } } -Optional -Accept
    Test-RecoveryImport 'wrong suite' {} -Suite Core
    Write-Verbose 'Measured and legacy checks finished.'
    $fixture = Get-RecoveryFixture $CoreTrx
    Test-RecoveryImport 'Core' {} -Suite Core -Accept
    Test-RecoveryImport 'wrong count' { $run.ResultSummary.Counters.total = '18' } -Suite Core
    Test-RecoveryImport 'aborted run' { $run.ResultSummary.Counters.aborted = '1' } -Suite Core
    Test-RecoveryImport 'failed result' { $results[0].outcome = 'Failed' } -Suite Core
    Test-RecoveryImport 'duplicate name' { $results[0].testName = $results[1].testName } -Suite Core
    Test-RecoveryImport 'duplicate execution ID across consistent links' {
        $id = $results[0].testId
        $duplicate = $results[1].executionId
        $results[0].executionId = $duplicate
        ($run.TestEntries.TestEntry | Where-Object testId -CEQ $id).executionId = $duplicate
        ($run.TestDefinitions.UnitTest | Where-Object id -CEQ $id).Execution.id = $duplicate
    } -Suite Core
    Test-RecoveryImport 'duplicate definition' {
        $definitions = $run.TestDefinitions.UnitTest
        $definitions[0].SetAttribute('name', $definitions[1].GetAttribute('name'))
    } -Suite Core
    Test-RecoveryImport 'wrong host' { $results[0].computerName = 'other-host' } -Suite Core
    Test-RecoveryImport 'wrong execution' { $run.TestEntries.TestEntry[0].executionId = [Guid]::NewGuid().ToString() } -Suite Core
    Test-RecoveryImport 'wrong assembly' { $run.TestDefinitions.UnitTest[0].TestMethod.codeBase = 'other.dll' } -Suite Core
    Test-RecoveryImport 'wrong method' { $run.TestDefinitions.UnitTest[0].TestMethod.name = 'Other' } -Suite Core
    Test-RecoveryImport 'run predates binary' { $run.Times.start = '2000-01-01T00:00:00Z' } -Suite Core
    Test-RecoveryImport 'outside run' { $results[0].startTime = '2000-01-01T00:00:00Z' } -Suite Core
    Test-RecoveryImport 'future finish' { $run.Times.finish = '2100-01-01T00:00:00Z' } -Suite Core
    Test-RecoveryImport 'missing offset' { $results[0].endTime = '2026-01-01T00:00:00' } -Suite Core
    Test-RecoveryImport 'negative duration' { $results[0].duration = '-00:00:00.001' } -Suite Core
    Write-Verbose 'Core checks finished.'
    $fixture = Get-RecoveryFixture $CrashTrx
    Test-RecoveryImport 'Crash' {} -Suite Crash -Accept
    Test-RecoveryImport 'partial crash run' { [void]$run.Results.RemoveChild($results[0]) } -Suite Crash
    Test-RecoveryImport 'Crash cannot certify Reopen' {}
    Write-Output "PASS $checks recovery importer contract checks."
}
finally {
    Clear-RecoveryFixtures
    [IO.Directory]::Delete($folder)
}
