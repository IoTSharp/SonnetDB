#requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(60)
$validator = Join-Path $PSScriptRoot 'validate-fourteen-capability-index.ps1'
$updateScript = Join-Path $PSScriptRoot 'update-fourteen-capability-index.ps1'
$original = & $validator -PassThru
$expectedCommit = if ($original.sourceCommit -eq ('a' * 40)) { 'b' * 40 } else { 'a' * 40 }
$tempIndex = [IO.Path]::GetTempFileName()
$fixedTime = '2026-12-13T00:00:00Z'
$updateArgs = @{ IndexPath = $tempIndex; SourceCommit = $expectedCommit; GeneratedAtUtc = $fixedTime }

function Assert-RejectedChange([hashtable]$Arguments, [string]$Reason) {
    $hash = (Get-FileHash -LiteralPath $tempIndex).Hash
    foreach ($write in $false, $true) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Updater tests timed out.' }
        try { $null = & $updateScript @Arguments -Write:$write }
        catch {
            if ($_.Exception.Message -notlike "*$Reason*") { throw }
            if ((Get-FileHash -LiteralPath $tempIndex).Hash -ne $hash) { throw "Invalid update modified the original ($Reason)." }
            continue
        }
        throw "Expected rejection for $Reason with Write=$write."
    }
}

function Assert-UnverifiedLayers($Document) {
    if ($Document.capabilities.Count -ne 14) { throw 'Wrong number of capabilities.' }
    foreach ($item in $Document.capabilities) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Updater tests timed out.' }
        $status = $item.evidenceStatus
        if ($status.code -cne 'UNKNOWN' -or $status.automated -cne 'UNKNOWN' -or
            $status.runtime -cne 'NOT_RUN' -or $status.release -cne 'NOT_RUN' -or $status.field -cne 'NOT_RUN') {
            throw "Unexpected default or stale evidence for $($item.id)."
        }
    }
}

try {
    $original.externalRuntimeEvidence = @(
        @{id='past'; sourceCommit=$original.sourceCommit; source='README.md'; currentSourceAligned=$true; status='PASS'; scope=@('mq')}
        @{id='next'; sourceCommit=$expectedCommit; source='README.md'; currentSourceAligned=$false; status='PASS'; scope=@('kv')}
        @{id='unknown'; sourceCommit=$null; source='README.md'; currentSourceAligned=$false; status='UNKNOWN'; scope=@()}
    )
    $original.capabilities[0].evidenceStatus.runtime = 'PASS'
    $original.capabilities[1].evidenceStatus.field = 'FAIL'
    $original.capabilities[2].evidenceStatus.code = 'PASS'
    $original | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $tempIndex -Encoding utf8
    $initialHash = (Get-FileHash -LiteralPath $tempIndex).Hash
    $null = & $updateScript @updateArgs
    if ((Get-FileHash -LiteralPath $tempIndex).Hash -ne $initialHash) { throw 'Dry run wrote to disk.' }
    Assert-RejectedChange @{IndexPath=$tempIndex; SourceCommit='not-a-sha'} 'sourceCommit'
    Assert-RejectedChange @{IndexPath=$tempIndex; SourceCommit=$expectedCommit; GeneratedAtUtc='2026-02-29T01:02:03Z'} 'generatedAtUtc'

    $null = & $updateScript -IndexPath $tempIndex -SourceCommit $original.sourceCommit -GeneratedAtUtc $fixedTime -Write
    $same = & $validator -IndexPath $tempIndex -PassThru
    if ($same.capabilities[0].evidenceStatus.runtime -cne 'PASS' -or $same.capabilities[1].evidenceStatus.field -cne 'FAIL') {
        throw 'Same-commit refresh lost recorded evidence.'
    }

    $null = & $updateScript @updateArgs -Write
    $updated = & $validator -IndexPath $tempIndex -PassThru
    Assert-UnverifiedLayers $updated
    if ($updated.sourceCommit -cne $expectedCommit -or $updated.generatedAtUtc -cne $fixedTime) { throw 'Metadata mismatch.' }
    $raw = [IO.File]::ReadAllText($tempIndex)
    if ($raw.Contains([char]13) -or -not $raw.EndsWith([char]10)) { throw 'Expected LF-only output with a final newline.' }
    $external = $updated.externalRuntimeEvidence
    if ($external.Count -ne 3 -or $external[0].currentSourceAligned -or -not $external[1].currentSourceAligned -or
        $external[2].currentSourceAligned -or $external[0].status -cne 'PASS' -or $external[0].sourceCommit -cne $original.sourceCommit) {
        throw 'External observations were lost or realigned incorrectly.'
    }
    $null = & $updateScript @updateArgs -Write
    if ([IO.File]::ReadAllText($tempIndex) -cne $raw) { throw 'Reapplying the same update changed the index.' }

    $same.capabilities[0].evidenceStatus.runtime = 'INVALID'
    $same | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $tempIndex -Encoding utf8
    Assert-RejectedChange $updateArgs 'Invalid evidence status'

    $fresh = $updated | ConvertTo-Json -Depth 40 | ConvertFrom-Json
    $fresh.workingTree.digest = 'invalid'
    $fresh | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $tempIndex -Encoding utf8
    Assert-RejectedChange $updateArgs 'Invalid workingTree metadata'

    $fresh.workingTree.digest = $updated.workingTree.digest
    $fresh.evidenceFreshness.asOfUtc = '2026-12-13T00:00:01Z'
    $fresh | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $tempIndex -Encoding utf8
    Assert-RejectedChange $updateArgs 'evidenceFreshness.asOfUtc must equal generatedAtUtc'

    $original.schemaVersion = '1.0'
    foreach ($key in 'sourceCommit','generatedAtUtc','evidenceLayers','evidenceStatusContract','externalRuntimeEvidence','workingTree','evidenceFreshness') {
        $original.PSObject.Properties.Remove($key)
    }
    foreach ($item in $original.capabilities) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Updater tests timed out.' }
        $item.PSObject.Properties.Remove('evidenceStatus')
    }
    $original | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $tempIndex -Encoding utf8
    $null = & $updateScript @updateArgs -Write
    $migrated = & $validator -IndexPath $tempIndex -PassThru
    if ($migrated.schemaVersion -cne '1.1') { throw 'Schema 1.0 migration failed.' }
    Assert-UnverifiedLayers $migrated
    Write-Output 'Fourteen-capability index updater contract tests passed.'
}
finally {
    $absolute = [IO.Path]::GetFullPath($tempIndex)
    if ($absolute -ceq $tempIndex -and [IO.Path]::GetDirectoryName($absolute) -ceq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        [IO.File]::Delete($absolute)
    }
}
