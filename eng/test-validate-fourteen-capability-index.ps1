#requires -Version 7.0
[CmdletBinding()]
param([string]$IndexPath = (Join-Path $PSScriptRoot '../docs/audits/fourteen-capability-evidence-index.json'))

$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(60)
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$validator = Join-Path $PSScriptRoot 'validate-fourteen-capability-index.ps1'
$valid = & $validator -IndexPath $IndexPath -PassThru
$historicCommit = if ($valid.sourceCommit -eq ('a' * 40)) { 'b' * 40 } else { 'a' * 40 }
$fixture = @(
    @{ id = 'historic'; status = 'PASS'; sourceCommit = $historicCommit; scope = @('mq'); source = 'README.md'; currentSourceAligned = $false }
    @{ id = 'unbound'; status = 'UNKNOWN'; sourceCommit = $null; scope = @(); source = 'README.md'; currentSourceAligned = $false }
    @{ id = 'current'; status = 'PASS'; sourceCommit = $valid.sourceCommit; scope = @('geo'); source = 'README.md'; currentSourceAligned = $true }
)
$valid | Add-Member -NotePropertyName externalRuntimeEvidence -NotePropertyValue $fixture -Force
$json = $valid | ConvertTo-Json -Depth 40
$null = & $validator -IndexJson $json
$options = @{}
if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $options.DateKind = 'String' }

function Assert-InvalidIndex([string]$Reason, [scriptblock]$Mutation) {
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Validation tests timed out.' }
    $doc = ConvertFrom-Json @options -InputObject $json
    & $Mutation
    $badJson = $doc | ConvertTo-Json -Depth 40
    try { $null = & $validator -IndexJson $badJson }
    catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Invalid index accepted. Expected error containing $Reason."
}

Assert-InvalidIndex 'repository-relative' { $doc.capabilities[0].evidence[0] = (Join-Path $root 'README.md') }
Assert-InvalidIndex 'escapes' { $doc.journeyIndex = '../outside/journey.json' }
Assert-InvalidIndex 'description' { $doc.statusContract.supported = ' ' }
Assert-InvalidIndex 'Missing evidence path' { $doc.capabilities[0].evidence[0] = 'docs/missing-index-evidence.json' }
Assert-InvalidIndex 'Missing entry point' { $doc.capabilities[0].entryPoints[0] = 'src/missing-index-entry' }
Assert-InvalidIndex 'Expected 14' { $doc.capabilities = @() }
Assert-InvalidIndex 'Unknown capability' { $doc.capabilities[0].id = 'new-model' }
Assert-InvalidIndex 'duplicate capability' { $doc.capabilities[0].id = $doc.capabilities[1].id }
Assert-InvalidIndex 'Expected category' {
    $doc.capabilities[0].category = 'cross_model'
    $doc.capabilities[9].category = 'native_model'
}
Assert-InvalidIndex 'Expected category' { $doc.capabilities[10].category = 'cross_model' }
Assert-InvalidIndex 'Invalid maturity' { $doc.capabilities[0].maturity = 'PASS' }
Assert-InvalidIndex 'sourceCommit' { $doc.sourceCommit = 'bad' }
Assert-InvalidIndex 'generatedAtUtc' { $doc.generatedAtUtc = '2026-02-29T00:00:00Z' }
Assert-InvalidIndex 'generatedAtUtc' { $doc.generatedAtUtc = '2026-12-13T00:00:00+08:00' }
Assert-InvalidIndex 'evidenceLayers' { $doc.evidenceLayers[1] = 'code' }
Assert-InvalidIndex 'evidenceLayers' { $doc.evidenceLayers[1] = 'AUTOMATED' }
Assert-InvalidIndex 'evidenceStatusContract' { $doc.evidenceStatusContract | Add-Member -NotePropertyName PARTIAL -NotePropertyValue 'wrong' }
Assert-InvalidIndex 'evidenceStatus for' { $doc.capabilities[0].evidenceStatus.PSObject.Properties.Remove('code') }
Assert-InvalidIndex 'evidenceStatus for' { $doc.capabilities[0].evidenceStatus | Add-Member -NotePropertyName extra -NotePropertyValue 'PASS' }
Assert-InvalidIndex 'Invalid evidence status' { $doc.capabilities[0].evidenceStatus.field = 'PARTIAL' }
Assert-InvalidIndex 'Invalid evidence status' { $doc.capabilities[0].evidenceStatus.field = @('PASS') }
Assert-InvalidIndex 'Invalid evidence status' { $doc.capabilities[0].evidenceStatus.release = $true }
Assert-InvalidIndex 'Invalid external runtime evidence status' { $doc.externalRuntimeEvidence[0].status = 'pass' }
Assert-InvalidIndex 'sourceCommit' { $doc.externalRuntimeEvidence[0].sourceCommit = $null }
Assert-InvalidIndex 'sourceCommit' { $doc.externalRuntimeEvidence[1].sourceCommit = 'bad' }
Assert-InvalidIndex 'scope' { $doc.externalRuntimeEvidence[0].scope = @() }
Assert-InvalidIndex 'scope' { $doc.externalRuntimeEvidence[0].scope = @('mq', 'mq') }
Assert-InvalidIndex 'scope' { $doc.externalRuntimeEvidence[1].scope = @('MQ') }
Assert-InvalidIndex 'scope' { $doc.externalRuntimeEvidence[1].scope = 'mq' }
Assert-InvalidIndex 'currentSourceAligned' { $doc.externalRuntimeEvidence[0].currentSourceAligned = $true }
Assert-InvalidIndex 'currentSourceAligned' { $doc.externalRuntimeEvidence[1].currentSourceAligned = 'false' }
Assert-InvalidIndex 'currentSourceAligned' { $doc.externalRuntimeEvidence[2].currentSourceAligned = $false }
Assert-InvalidIndex 'currentSourceAligned' { $doc.externalRuntimeEvidence[1].PSObject.Properties.Remove('currentSourceAligned') }
Assert-InvalidIndex 'Missing external runtime evidence source' { $doc.externalRuntimeEvidence[0].source = 'docs/missing-index-evidence.json' }
Assert-InvalidIndex 'Duplicate external' { $doc.externalRuntimeEvidence[1].id = 'current' }

# Exercise the on-disk journey lookup using one exclusively owned file.
$journey = Get-Content -Raw -LiteralPath (Join-Path $root $valid.journeyIndex) | ConvertFrom-Json
$journey.stages[0] = $journey.stages[1]
$journeyName = 'capability-journey-' + [Guid]::NewGuid().ToString('N') + '.json'
$journeyPath = Join-Path $PSScriptRoot $journeyName
$stream = [IO.File]::Open($journeyPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($journey | ConvertTo-Json -Depth 32))
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
    Assert-InvalidIndex 'Journey stages' { $doc.journeyIndex = "eng/$journeyName" }
}
finally {
    if ([IO.Path]::GetFullPath($journeyPath) -ceq (Join-Path $PSScriptRoot $journeyName)) { [IO.File]::Delete($journeyPath) }
}
Write-Output 'Fourteen-capability index validator contract tests passed.'
