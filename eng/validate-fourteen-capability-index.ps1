#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'File')]
param(
    [Parameter(ParameterSetName = 'File')]
    [string] $IndexPath = (Join-Path $PSScriptRoot '..\docs\audits\fourteen-capability-evidence-index.json'),
    [Parameter(ParameterSetName = 'Text', Mandatory)]
    [string] $IndexJson,
    [switch] $PassThru
)

$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(15)
function Assert-ValidationDeadline {
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Capability validation exceeded 15 seconds.' }
}

function Read-IndexFile([string]$Path) {
    $file = [IO.FileInfo]::new($Path)
    if (-not $file.Exists) { throw "Capability index was not found: $Path" }
    if ($file.Length -gt 1MB) { throw 'Index exceeds 1 MiB.' }
    [IO.File]::ReadAllText($file.FullName, [Text.UTF8Encoding]::new($false, $true))
}

if ($PSCmdlet.ParameterSetName -eq 'File') {
    $IndexJson = Read-IndexFile ([IO.Path]::GetFullPath($IndexPath))
}
if ([Text.Encoding]::UTF8.GetByteCount($IndexJson) -gt 1MB) { throw 'Index exceeds 1 MiB.' }
$jsonOptions = @{ Depth = 32; NoEnumerate = $true }
if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $jsonOptions.DateKind = 'String' }
$index = ConvertFrom-Json @jsonOptions -InputObject $IndexJson
if ($index -isnot [pscustomobject] -or $index.schemaVersion -isnot [string] -or
    $index.schemaVersion -cnotin '1.0', '1.1') { throw "Unsupported schemaVersion: $($index.schemaVersion)" }
if ($index.capabilities -isnot [array] -or $index.capabilities.Count -ne 14) {
    throw "Expected 14 capabilities, found $($index.capabilities.Count)"
}

$nativeIds = @('timeseries', 'relational', 'kv', 'document', 'fulltext', 'vector', 'object', 'mq', 'graph')
$platformIds = @('streaming', 'cdc', 'ai-rag', 'governance')
$allowedMaturity = @('supported', 'partial', 'planned', 'not_planned', 'beta')
$allowedEvidenceStatus = @('PASS', 'FAIL', 'UNKNOWN', 'NOT_RUN', 'BLOCKED')
$expectedEvidenceLayers = @('code', 'automated', 'runtime', 'release', 'field')
$allowedJourneyStatus = @('PASS', 'PARTIAL', 'NOT_READY', 'DEFERRED')
$ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repoRootPrefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar

function Resolve-RepositoryPath {
    param(
        [Parameter(Mandatory)] [string] $RelativePath,
        [Parameter(Mandatory)] [string] $Description,
        [switch] $AllowUrl
    )

    if ([string]::IsNullOrWhiteSpace($RelativePath)) {
        throw "$Description must not be empty"
    }

    if ($AllowUrl -and $RelativePath -match '^https?://') {
        return $null
    }

    # Recognize Windows drive/UNC paths explicitly so the contract remains strict
    # when the validator is run under PowerShell Core on a non-Windows host.
    $isRootedPath = [IO.Path]::IsPathRooted($RelativePath) -or $RelativePath -match '^(?:[A-Za-z]:[\\/]|[\\/]{2})'
    if ($isRootedPath) {
        throw "$Description must be repository-relative: $RelativePath"
    }

    Assert-ValidationDeadline
    $candidate = [IO.Path]::GetFullPath((Join-Path $repoRoot $RelativePath))
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (-not $candidate.StartsWith($repoRootPrefix, $comparison)) {
        throw "$Description escapes the repository root: $RelativePath"
    }

    return $candidate
}

function Assert-ExactNames($Names, [string[]]$Expected, [string]$Label) {
    if ($Names -isnot [array] -or $Names.Count -ne $Expected.Count -or
        (Compare-Object -ReferenceObject $Expected -DifferenceObject $Names -CaseSensitive)) {
        throw "$Label must contain exactly $($Expected -join ', ')."
    }
}

function Assert-StatusContract($Contract, [string[]]$Expected, [string]$Label) {
    Assert-ExactNames @($Contract.PSObject.Properties.Name) $Expected $Label
    foreach ($status in $Expected) {
        if ($Contract.$status -isnot [string] -or [string]::IsNullOrWhiteSpace($Contract.$status)) {
            throw "$Label description must not be empty: $status"
        }
    }
}

function Assert-UtcTimestamp([string]$Value, [string]$Label) {
    $parsed = [DateTime]::MinValue
    if ($Value -isnot [string] -or
        $Value -cnotmatch '\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z\z' -or
        -not [DateTime]::TryParseExact($Value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsed)) {
        throw "$Label must be a valid ISO 8601 UTC timestamp ending with Z."
    }
}

function Assert-WorkingTree($WorkingTree) {
    Assert-ExactNames @($WorkingTree.PSObject.Properties.Name) @('state', 'digest', 'trackedChanges', 'untrackedChanges') 'workingTree'
    if ($WorkingTree.state -cnotin @('clean', 'dirty') -or
        $WorkingTree.digest -isnot [string] -or $WorkingTree.digest -cnotmatch '\A[0-9a-f]{64}\z' -or
        $WorkingTree.trackedChanges -isnot [long] -or $WorkingTree.trackedChanges -lt 0 -or
        $WorkingTree.untrackedChanges -isnot [long] -or $WorkingTree.untrackedChanges -lt 0) {
        throw 'Invalid workingTree metadata.'
    }
    if ($WorkingTree.state -ceq 'clean' -and ($WorkingTree.trackedChanges -ne 0 -or $WorkingTree.untrackedChanges -ne 0)) {
        throw 'A clean workingTree cannot contain changes.'
    }
    if ($WorkingTree.state -ceq 'dirty' -and $WorkingTree.trackedChanges + $WorkingTree.untrackedChanges -lt 1) {
        throw 'A dirty workingTree must contain a change.'
    }
}

function Assert-EvidenceFreshness($Freshness, [string]$GeneratedAtUtc) {
    Assert-ExactNames @($Freshness.PSObject.Properties.Name) @('status', 'asOfUtc', 'policy') 'evidenceFreshness'
    if ($Freshness.status -isnot [string] -or $allowedEvidenceStatus -cnotcontains $Freshness.status -or
        [string]::IsNullOrWhiteSpace($Freshness.policy)) {
        throw 'Invalid evidenceFreshness metadata.'
    }
    Assert-UtcTimestamp $Freshness.asOfUtc 'evidenceFreshness.asOfUtc'
    if ($Freshness.asOfUtc -cne $GeneratedAtUtc) { throw 'evidenceFreshness.asOfUtc must equal generatedAtUtc.' }
}

Assert-StatusContract $index.statusContract $allowedMaturity 'statusContract'
if ($index.schemaVersion -eq '1.1') {
    if ($index.sourceCommit -isnot [string] -or $index.sourceCommit -cnotmatch '\A[0-9a-f]{40}\z') {
        throw 'schemaVersion 1.1 requires a full sourceCommit SHA.'
    }
    # Older pwsh versions parse dates eagerly. Validate the original JSON string, including the UTC suffix.
    if (-not $jsonOptions.ContainsKey('DateKind')) {
        $raw = [Text.Json.JsonDocument]::Parse($IndexJson)
        try { $index.generatedAtUtc = $raw.RootElement.GetProperty('generatedAtUtc').GetString() }
        finally { $raw.Dispose() }
    }
    $generatedAt = [DateTime]::MinValue
    if ($index.generatedAtUtc -isnot [string] -or
        $index.generatedAtUtc -cnotmatch '\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z\z' -or
        -not [DateTime]::TryParseExact($index.generatedAtUtc, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$generatedAt)) {
        throw 'generatedAtUtc must be a valid ISO 8601 UTC timestamp ending with Z.'
    }
    Assert-ExactNames $index.evidenceLayers $expectedEvidenceLayers 'evidenceLayers'
    Assert-StatusContract $index.evidenceStatusContract $allowedEvidenceStatus 'evidenceStatusContract'
    if (-not $index.PSObject.Properties['workingTree']) { throw 'schemaVersion 1.1 requires workingTree metadata.' }
    if (-not $index.PSObject.Properties['evidenceFreshness']) { throw 'schemaVersion 1.1 requires evidenceFreshness metadata.' }
    Assert-WorkingTree $index.workingTree
    Assert-EvidenceFreshness $index.evidenceFreshness $index.generatedAtUtc
} elseif ($index.PSObject.Properties.Name -match '^(sourceCommit|generatedAtUtc|evidenceLayers|evidenceStatusContract|externalRuntimeEvidence|workingTree|evidenceFreshness)$') {
    throw 'Layered evidence requires schemaVersion 1.1.'
}

foreach ($capability in $index.capabilities) {
    Assert-ValidationDeadline
    if ($capability.id -isnot [string] -or -not $ids.Add($capability.id)) { throw "Invalid or duplicate capability id: $($capability.id)" }
    $category = if ($capability.id -cin $nativeIds) { 'native_model' }
                elseif ($capability.id -ceq 'geo') { 'cross_model' }
                elseif ($capability.id -cin $platformIds) { 'platform_capability' }
                else { throw "Unknown capability id: $($capability.id)" }
    if ($capability.category -isnot [string] -or $capability.category -cne $category) {
        throw "Expected category $category for $($capability.id)."
    }
    if ([string]::IsNullOrWhiteSpace($capability.name)) { throw "Capability name must not be empty: $($capability.id)" }
    if ([string]::IsNullOrWhiteSpace($capability.boundary)) { throw "Capability boundary must not be empty: $($capability.id)" }
    if ($capability.maturity -isnot [string] -or $allowedMaturity -cnotcontains $capability.maturity) { throw "Invalid maturity for $($capability.id): $($capability.maturity)" }
    foreach ($key in 'roadmap', 'entryPoints', 'evidence') {
        if ($capability.$key -isnot [array] -or $capability.$key.Count -notin 1..100) { throw "Expected 1..100 $key for $($capability.id)" }
    }

    if ($index.schemaVersion -eq '1.1') {
        Assert-ExactNames @($capability.evidenceStatus.PSObject.Properties.Name) $expectedEvidenceLayers "evidenceStatus for $($capability.id)"
        foreach ($layer in $expectedEvidenceLayers) {
            $layerProperty = $capability.evidenceStatus.PSObject.Properties[$layer]
            if ($layerProperty.Value -isnot [string] -or $allowedEvidenceStatus -cnotcontains $layerProperty.Value) {
                throw "Invalid evidence status for $($capability.id)/${layer}: $($layerProperty.Value)"
            }
        }
    } elseif ($capability.PSObject.Properties['evidenceStatus']) { throw 'evidenceStatus requires schemaVersion 1.1.' }

    foreach ($relativePath in $capability.evidence) {
        if ($relativePath -isnot [string]) { throw 'Evidence paths must be strings.' }
        $candidate = Resolve-RepositoryPath -RelativePath ([string]$relativePath) -Description "Evidence path for $($capability.id)" -AllowUrl
        if ($null -eq $candidate) { continue }
        if (-not [IO.File]::Exists($candidate)) { throw "Missing evidence path for $($capability.id): $relativePath" }
    }

    foreach ($relativePath in $capability.entryPoints) {
        if ($relativePath -isnot [string]) { throw 'Entry point paths must be strings.' }
        $candidate = Resolve-RepositoryPath -RelativePath ([string]$relativePath) -Description "Entry point for $($capability.id)"
        if (-not [IO.Directory]::Exists($candidate) -and -not [IO.File]::Exists($candidate)) {
            throw "Missing entry point for $($capability.id): $relativePath"
        }
    }
}

if ($index.schemaVersion -eq '1.1' -and $index.PSObject.Properties['externalRuntimeEvidence']) {
    if ($index.externalRuntimeEvidence -isnot [array] -or $index.externalRuntimeEvidence.Count -gt 100) {
        throw 'externalRuntimeEvidence must be an array with up to 100 entries.'
    }
    $externalIds = @{}
    foreach ($external in @($index.externalRuntimeEvidence)) {
        Assert-ValidationDeadline
        if ($external.id -isnot [string] -or [string]::IsNullOrWhiteSpace($external.id)) { throw 'externalRuntimeEvidence id must not be empty' }
        if ($externalIds.ContainsKey([string]$external.id)) { throw "Duplicate external runtime evidence id: $($external.id)" }
        $externalIds[[string]$external.id] = $true
        if ($external.source -isnot [string] -or [string]::IsNullOrWhiteSpace($external.source)) { throw "External runtime evidence has no source: $($external.id)" }
        $sourcePath = Resolve-RepositoryPath -RelativePath ([string]$external.source) -Description "External runtime evidence source for $($external.id)"
        if (-not [IO.File]::Exists($sourcePath)) { throw "Missing external runtime evidence source for $($external.id): $($external.source)" }
        if ($external.status -isnot [string] -or $allowedEvidenceStatus -cnotcontains $external.status) {
            throw "Invalid external runtime evidence status for $($external.id): $($external.status)"
        }
        $unbound = $null -eq $external.sourceCommit
        if (-not $external.PSObject.Properties['sourceCommit'] -or
            ($unbound -and $external.status -eq 'PASS') -or
            (-not $unbound -and ($external.sourceCommit -isnot [string] -or $external.sourceCommit -cnotmatch '\A[0-9a-f]{40}\z'))) {
            throw "Invalid external runtime evidence sourceCommit for $($external.id)"
        }
        if ($external.currentSourceAligned -isnot [bool] -or
            $external.currentSourceAligned -ne ($external.sourceCommit -ceq $index.sourceCommit)) {
            throw "Invalid currentSourceAligned for $($external.id)."
        }
        if ($external.scope -isnot [array] -or $external.scope.Count -gt 14 -or
            ($external.scope.Count -eq 0 -and -not ($unbound -and $external.status -ceq 'UNKNOWN'))) {
            throw "Invalid external runtime evidence scope for $($external.id)."
        }
        $scopeIds = @{}
        foreach ($scopeId in $external.scope) {
            if ($scopeId -isnot [string] -or -not $ids.Contains($scopeId) -or $scopeIds.ContainsKey($scopeId)) {
                throw "Unknown or duplicate capability scope for $($external.id): $scopeId"
            }
            $scopeIds[$scopeId] = $true
        }
    }
}

if ([string]::IsNullOrWhiteSpace($index.journeyIndex)) { throw 'Capability index must reference journeyIndex' }
$journeyPath = Resolve-RepositoryPath -RelativePath ([string]$index.journeyIndex) -Description 'Journey index path'
if (-not [IO.File]::Exists($journeyPath)) { throw "Journey index was not found: $journeyPath" }
$journey = ConvertFrom-Json @jsonOptions -InputObject (Read-IndexFile $journeyPath)
if ($journey.schemaVersion -ne '1.0') { throw "Unsupported journey schemaVersion: $($journey.schemaVersion)" }
if ($journey.journeys -isnot [array] -or $journey.journeys.Count -ne 14) { throw "Expected 14 journeys, found $($journey.journeys.Count)" }
$expectedStages = @('local_contract', 'remote_parity', 'recovery', 'fixed_hardware', 'long_run')
Assert-ExactNames $journey.stages $expectedStages 'Journey stages'
$journeyIds = @{}
foreach ($item in $journey.journeys) {
    if ([string]::IsNullOrWhiteSpace($item.id)) { throw 'Journey id must not be empty' }
    if ($journeyIds.ContainsKey($item.id)) { throw "Duplicate journey id: $($item.id)" }
    $journeyIds[$item.id] = $true
    Assert-ValidationDeadline
    if ($item.id -isnot [string] -or -not $ids.Contains($item.id)) { throw "Journey has no capability mapping: $($item.id)" }
    foreach ($stage in $journey.stages) {
        $property = $item.PSObject.Properties[$stage]
        if ($null -eq $property) { throw "Journey $($item.id) is missing stage: ${stage}" }
        if ($property.Value -isnot [string] -or $allowedJourneyStatus -cnotcontains $property.Value) {
            throw "Invalid journey status for $($item.id)/${stage}: $($property.Value)"
        }
    }
}
Assert-ValidationDeadline
if ($PassThru) { return $index }
Write-Output 'Validated 14 capabilities (9 native, 1 cross-model, 4 platform) and their journeys.'
