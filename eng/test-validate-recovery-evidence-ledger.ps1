#requires -Version 7.0
[CmdletBinding()]
param([switch] $Smoke)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$timer = [Diagnostics.Stopwatch]::StartNew()
$validator = Join-Path $PSScriptRoot 'validate-recovery-evidence-ledger.ps1'
$base = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$directory = Join-Path $base ('sonnetdb-ledger-' + [Guid]::NewGuid().ToString('N'))
$receipt = Join-Path $directory 'recovery.trx'
$path = Join-Path $directory 'ledger.json'
$empty = Join-Path $directory 'empty.log'

function Test-LedgerVariant([string] $Name, [scriptblock] $Change, [switch] $Accept) {
    if ($timer.Elapsed.TotalSeconds -gt 45) { throw 'Ledger contract test timed out.' }
    $data = [ordered]@{
        schemaVersion = 1
        contractVersion = 'g1-recovery-1'
        sourceCommit = '75d297297a375a32c04e74c72eba698e49734730'
        generatedUtc = '2026-12-13T00:00:02.1234567Z'
        environment = @{ name = 'fixture'; tier = 'automated'; machine = 'test'; os = 'test'; runtime = 'pwsh' }
        scope = @(@{ model = 'kv'; resource = 'devices'; persistenceScope = 'database' })
        cases = @(@{
            caseId = 'devices-1'; model = 'kv'; phase = 'reopen'; outcome = 'PASS'
            startedUtc = '2026-12-13T00:00:00+00:00'; durationMs = 2.5; reopened = $true; readback = 'matched'
        })
        artifacts = @(@{ kind = 'trx'; path = 'recovery.trx'; sha256 = $digest })
        resourceMetrics = @{ recoveryMs = $null; walBytes = $null; temporaryBytes = $null; peakWorkingSetBytes = $null }
        evidenceLayers = @{ code = 'NOT_RUN'; automated = 'PASS'; runtime = 'NOT_RUN'; release = 'NOT_RUN'; field = 'NOT_RUN' }
    }
    & $Change
    [IO.File]::WriteAllText($path, ($data | ConvertTo-Json -Depth 10))
    try {
        $result = & $validator -Path $path
        $success = $LASTEXITCODE -eq 0 -and $result -like 'PASS recovery ledger structure*'
    }
    catch {
        if ($Accept) { throw }
        $success = $false
    }
    if ($success -ne [bool]$Accept) { throw "Unexpected validation result for '$Name'." }
    $script:checked++
}

$script:checked = 0
$created = New-Item -ItemType Directory -Path $directory
try {
    [IO.File]::WriteAllText($receipt, '<TestRun name="structural fixture only" />')
    [IO.File]::WriteAllText($empty, '')
    $digest = (Get-FileHash -LiteralPath $receipt -Algorithm SHA256).Hash.ToLowerInvariant()
    Test-LedgerVariant 'real local file' {} -Accept
    Test-LedgerVariant 'plausible hash, wrong content' { $data.artifacts[0].sha256 = 'a' * 64 }
    if ($Smoke) { Write-Output "PASS $checked recovery ledger smoke checks."; return }

    Test-LedgerVariant 'valid report of failed recovery' {
        $data.evidenceLayers.automated = 'FAIL'
        $data.cases[0].outcome = 'FAIL'
        $data.cases[0].reopened = $false
        $data.cases[0].readback = 'mismatch'
    } -Accept
    Test-LedgerVariant 'multiple scoped models' {
        $data.scope += @{ model = 'mq'; resource = 'events'; persistenceScope = 'instance' }
        $item = $data.cases[0].Clone()
        $item.model = 'mq'
        $item.caseId = 'events-1'
        $data.cases += $item
    } -Accept
    Test-LedgerVariant 'missing commit' { $data.Remove('sourceCommit') }
    Test-LedgerVariant 'zero commit' { $data.sourceCommit = '0' * 40 }
    Test-LedgerVariant 'null commit' { $data.sourceCommit = $null }
    Test-LedgerVariant 'string version' { $data.schemaVersion = '1' }
    Test-LedgerVariant 'wrong contract' { $data.contractVersion = 'g2' }
    Test-LedgerVariant 'invalid calendar date' { $data.generatedUtc = '2026-02-30T12:00:00Z' }
    Test-LedgerVariant 'local timestamp' { $data.cases[0].startedUtc = '2026-12-13T00:00:00' }
    Test-LedgerVariant 'late start' { $data.cases[0].startedUtc = '2026-12-13T01:00:00Z' }
    Test-LedgerVariant 'whitespace name' { $data.environment.name = '  ' }
    Test-LedgerVariant 'invalid tier' { $data.environment.tier = 'lab' }
    Test-LedgerVariant 'missing scope' { $data.scope = @() }
    Test-LedgerVariant 'non-array scope' { $data.scope = $data.scope[0] }
    Test-LedgerVariant 'unknown model' { $data.scope[0].model = 'other'; $data.cases[0].model = 'other' }
    Test-LedgerVariant 'unknown persistence' { $data.scope[0].persistenceScope = 'server' }
    Test-LedgerVariant 'null resource' { $data.scope[0].resource = $null }
    Test-LedgerVariant 'uncovered scope' { $data.scope += @{ model = 'mq'; resource = 'events'; persistenceScope = 'instance' } }
    Test-LedgerVariant 'wrong case scope' { $data.cases[0].model = 'mq' }
    Test-LedgerVariant 'no cases' { $data.cases = @() }
    Test-LedgerVariant 'duplicate case' { $data.cases += $data.cases[0] }
    Test-LedgerVariant 'blank caseId' { $data.cases[0].caseId = ' ' }
    Test-LedgerVariant 'unknown result' { $data.cases[0].outcome = 'UNKNOWN' }
    Test-LedgerVariant 'bad duration' { $data.cases[0].durationMs = -1 }
    Test-LedgerVariant 'negative metric' { $data.resourceMetrics.recoveryMs = -1 }
    Test-LedgerVariant 'missing metrics' { $data.resourceMetrics = $null }
    $sample = @{ recoveryMs = 1.25; walBytes = 11; temporaryBytes = 0; peakWorkingSetBytes = 200 }
    Test-LedgerVariant 'one measured case' {
        $data.cases[0].resourceMetrics = $sample
        $data.resourceMetrics = $sample
    } -Accept
    Test-LedgerVariant 'aggregate mismatch' {
        $data.cases[0].resourceMetrics = $sample
        $data.resourceMetrics = $sample.Clone()
        $data.resourceMetrics.walBytes++
    }
    Test-LedgerVariant 'partial sample' {
        $data.cases += $data.cases[0].Clone()
        $data.cases[1].caseId = 'devices-2'
        $data.cases[0].resourceMetrics = $sample
        $data.resourceMetrics = $sample
    }
    Test-LedgerVariant 'fractional bytes' {
        $data.resourceMetrics = $sample.Clone()
        $data.resourceMetrics.temporaryBytes = 0.5
        $data.cases[0].resourceMetrics = $data.resourceMetrics
    }
    Test-LedgerVariant 'elapsed longer than test' {
        $data.cases[0].resourceMetrics = $sample
        $data.resourceMetrics = $sample
        $data.cases[0].durationMs = 0.1
    }
    Test-LedgerVariant 'wrong readback' { $data.cases[0].readback = 'unverified' }
    Test-LedgerVariant 'string reopened flag' { $data.cases[0].reopened = 'true' }
    Test-LedgerVariant 'no reopen' { $data.cases[0].reopened = $false }
    Test-LedgerVariant 'false field pass' { $data.evidenceLayers.field = 'PASS' }
    Test-LedgerVariant 'invalid status' { $data.evidenceLayers.automated = 'partial' }
    Test-LedgerVariant 'missing tier' { $data.evidenceLayers.Remove('code') }
    Test-LedgerVariant 'extra layer' { $data.evidenceLayers.unknown = 'PASS' }
    Test-LedgerVariant 'mixed results' {
        $item = $data.cases[0].Clone()
        $item.caseId = 'second'
        $item.outcome = 'UNKNOWN'
        $data.cases += $item
        $data.evidenceLayers.automated = 'UNKNOWN'
    } -Accept
    Test-LedgerVariant 'null artifacts' { $data.artifacts = $null }
    Test-LedgerVariant 'empty artifacts' { $data.artifacts = @() }
    Test-LedgerVariant 'null digest' { $data.artifacts[0].sha256 = $null }
    Test-LedgerVariant 'malformed digest' { $data.artifacts[0].sha256 = 'bad' }
    Test-LedgerVariant 'missing file' { $data.artifacts[0].path = 'missing.trx' }
    Test-LedgerVariant 'absolute path' { $data.artifacts[0].path = $receipt }
    Test-LedgerVariant 'parent reference' { $data.artifacts[0].path = '../' + $created.Name + '/recovery.trx' }
    Test-LedgerVariant 'zero byte artifact' {
        $data.artifacts[0].path = 'empty.log'
        $data.artifacts[0].sha256 = (Get-FileHash -LiteralPath $empty).Hash
    }
    Test-LedgerVariant 'modified file' { [IO.File]::AppendAllText($receipt, 'modified') }
    Write-Output "PASS $checked recovery ledger contract checks."
}
finally {
    if ($created.FullName -ne $directory -or $created.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Unexpected test directory identity: $directory"
    }
    foreach ($file in $path, $receipt, $empty) {
        if ([IO.File]::Exists($file)) { Remove-Item -LiteralPath $file }
    }
    [IO.Directory]::Delete($directory)
}
