#requires -Version 7.0
<#
.SYNOPSIS
Validates the current index and the replacement before an optional atomic write.
.DESCRIPTION
The generation time dates the index only. A new source SHA starts with unknown
code and automated evidence and no runtime, release or field execution. Existing
external observations retain their original SHA, scope and status.
#>
[CmdletBinding()]
param(
    [string] $IndexPath = (Join-Path $PSScriptRoot '../docs/audits/fourteen-capability-evidence-index.json'),
    [ValidateNotNullOrEmpty()] [string] $SourceCommit,
    [ValidateNotNullOrEmpty()] [string] $GeneratedAtUtc,
    [switch] $Write
)

$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(45)
$validator = Join-Path $PSScriptRoot 'validate-fourteen-capability-index.ps1'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$resolvedIndexPath = [IO.Path]::GetFullPath($IndexPath)
if ([IO.FileInfo]::new($resolvedIndexPath).Length -gt 1MB) { throw 'Index exceeds 1 MiB.' }
$originalHash = (Get-FileHash -LiteralPath $resolvedIndexPath -Algorithm SHA256).Hash
$index = & $validator -IndexPath $resolvedIndexPath -PassThru
if (-not $PSBoundParameters.ContainsKey('SourceCommit')) {
    $SourceCommit = & git -C $repoRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine source commit.' }
}
if (-not $PSBoundParameters.ContainsKey('GeneratedAtUtc')) {
    $GeneratedAtUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
}

function Get-WorkingTreeMetadata {
    $statusLines = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine working tree status.' }
    if ($statusLines.Count -gt 2048) { throw 'Working tree status exceeds 2048 entries.' }
    $records = [Collections.Generic.List[string]]::new()
    foreach ($line in $statusLines) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Index update timed out.' }
        if ([string]::IsNullOrEmpty($line) -or $line.Length -lt 3) { throw 'Unexpected git status record.' }
        $pathText = $line.Substring(3)
        if ($pathText -match ' -> ') { $pathText = ($pathText -split ' -> ')[-1] }
        $candidate = [IO.Path]::GetFullPath((Join-Path $repoRoot $pathText))
        $prefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        if (-not $candidate.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Working tree path escapes repository root: $pathText"
        }
        if ($candidate -ceq $resolvedIndexPath) { continue }
        $contentDigest = 'missing'
        if ([IO.File]::Exists($candidate)) {
            $contentDigest = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
        } elseif ([IO.Directory]::Exists($candidate)) {
            $nestedHead = & git -C $candidate rev-parse HEAD 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($nestedHead)) {
                $contentDigest = 'directory:' + $nestedHead.Trim().ToLowerInvariant()
            } else {
                $contentDigest = 'directory'
            }
        }
        $records.Add($line + "`t" + $contentDigest)
    }
    $payload = (($records | Sort-Object) -join "`n")
    $payloadBytes = [Text.UTF8Encoding]::new($false).GetBytes($payload)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($sha.ComputeHash($payloadBytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
    [ordered]@{
        state = if ($statusLines.Count -eq 0) { 'clean' } else { 'dirty' }
        digest = $digest
        trackedChanges = @($statusLines | Where-Object { $_.Length -lt 2 -or $_.Substring(0, 2) -cne '??' }).Count
        untrackedChanges = @($statusLines | Where-Object { $_.Length -ge 2 -and $_.Substring(0, 2) -ceq '??' }).Count
    }
}

$workingTree = Get-WorkingTreeMetadata

$newSnapshot = $index.schemaVersion -eq '1.0' -or $index.sourceCommit -cne $SourceCommit
if ($index.schemaVersion -eq '1.0') {
    $index.schemaVersion = '1.1'
    $index | Add-Member -NotePropertyMembers ([ordered]@{
        sourceCommit = $SourceCommit
        generatedAtUtc = $GeneratedAtUtc
        evidenceLayers = @('code', 'automated', 'runtime', 'release', 'field')
        evidenceStatusContract = [ordered]@{
            PASS = 'Current evidence satisfies the named contract.'
            FAIL = 'The check ran and failed.'
            UNKNOWN = 'The result cannot be established.'
            NOT_RUN = 'The check has not run for this source commit.'
            BLOCKED = 'An external prerequisite is missing.'
        }
        workingTree = $workingTree
        evidenceFreshness = [ordered]@{
            status = 'UNKNOWN'
            asOfUtc = $GeneratedAtUtc
            policy = 'No automatic expiry policy is configured.'
        }
    })
}
$index.generatedAtUtc = $GeneratedAtUtc
$index.sourceCommit = $SourceCommit
$index.workingTree = $workingTree
$index.evidenceFreshness = [ordered]@{
    status = 'UNKNOWN'
    asOfUtc = $GeneratedAtUtc
    policy = 'No automatic expiry policy is configured.'
}
if ($newSnapshot) {
    foreach ($capability in $index.capabilities) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Index update timed out.' }
        $capability | Add-Member -NotePropertyName evidenceStatus -Force -NotePropertyValue ([ordered]@{
            code = 'UNKNOWN'
            automated = 'UNKNOWN'
            runtime = 'NOT_RUN'
            release = 'NOT_RUN'
            field = 'NOT_RUN'
        })
    }
    foreach ($record in $index.externalRuntimeEvidence) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Index update timed out.' }
        $record.currentSourceAligned = $record.sourceCommit -ceq $SourceCommit
    }
}

$json = ($index | ConvertTo-Json -Depth 40 -WarningAction Stop).Replace([Environment]::NewLine, [string][char]10) + [char]10
$null = & $validator -IndexJson $json
if ([DateTime]::UtcNow -ge $deadline) { throw 'Index update timed out.' }
if (-not $Write) {
    Write-Output "Would update 14 capabilities in $resolvedIndexPath"
    Write-Output "sourceCommit=$SourceCommit generatedAtUtc=$GeneratedAtUtc resetEvidence=$newSnapshot"
    return
}

# A failed validation or write must leave the original index available.
$tempPath = $resolvedIndexPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
$stream = [IO.File]::Open($tempPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    }
    finally { $stream.Dispose() }
    if ((Get-FileHash -LiteralPath $resolvedIndexPath -Algorithm SHA256).Hash -ne $originalHash) {
        throw 'The index changed during validation. Refresh it before updating.'
    }
    [IO.File]::Move($tempPath, $resolvedIndexPath, $true)
}
finally {
    if ([IO.File]::Exists($tempPath) -and [IO.Path]::GetFullPath($tempPath) -ceq $tempPath) {
        [IO.File]::Delete($tempPath)
    }
}
Write-Output "Updated 14 capabilities in $resolvedIndexPath"
