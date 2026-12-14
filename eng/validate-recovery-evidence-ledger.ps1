#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $Path,
    [switch] $RequireMetrics
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$timer = [Diagnostics.Stopwatch]::StartNew()
$tiers = 'code', 'automated', 'runtime', 'release', 'field'
$models = 'timeseries', 'relational', 'kv', 'document', 'fulltext', 'vector', 'object', 'mq', 'graph'
$statuses = 'PASS', 'FAIL', 'UNKNOWN', 'NOT_RUN', 'BLOCKED'

function Assert-LedgerTime {
    if ($timer.Elapsed.TotalSeconds -gt 30) { throw 'Recovery ledger validation timed out.' }
}

function Assert-LedgerObject($Item, $Location) {
    Assert-LedgerTime
    if ($Item.ValueKind -ne 'Object') { throw "$Location must be an object." }
    $keys = @{}
    foreach ($property in $Item.EnumerateObject()) {
        if ($keys.Count -ge 64 -or $keys.ContainsKey($property.Name)) {
            throw "$Location has duplicate fields or exceeds 64 fields."
        }
        $keys.Add($property.Name, $true)
    }
}

function Get-LedgerText($Item, $Key) {
    $value = $Item.GetProperty($Key).GetString()
    if ([string]::IsNullOrWhiteSpace($value) -or $value.Trim() -cne $value) {
        throw "Expected non-empty, trimmed string in $Key."
    }
    return $value
}

function Get-LedgerTimestamp($Item, $Key) {
    $value = Get-LedgerText $Item $Key
    if ($value -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|\+00:00)\z') {
        throw "$Key must be an ISO 8601 timestamp in UTC."
    }
    return $Item.GetProperty($Key).GetDateTimeOffset()
}

function Get-LedgerArray($Key, $Maximum) {
    $array = $ledger.GetProperty($Key)
    $count = $array.GetArrayLength()
    if ($count -lt 1 -or $count -gt $Maximum) { throw "$Key must contain 1 to $Maximum entries." }
    return $array
}

function Assert-LedgerNumber($Item, $Key, [switch] $Nullable) {
    $value = $Item.GetProperty($Key)
    if ($Nullable -and $value.ValueKind -eq 'Null') { return }
    $number = $value.GetDouble()
    if (-not [double]::IsFinite($number) -or $number -lt 0) {
        throw "$Key must be finite and non-negative."
    }
}

function Assert-RecoveryTrxMetrics([IO.Stream] $Stream) {
    if ($Stream.Length -gt 4MB) { throw 'Metric TRX exceeds 4 MiB.' }
    $Stream.Position = 0
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = 4MB
    $reader = [Xml.XmlReader]::Create($Stream, $settings)
    try { $xml = [Xml.XmlDocument]::new(); $xml.Load($reader) }
    finally { $reader.Dispose() }
    $results = @($xml.TestRun.Results.UnitTestResult)
    if ($xml.TestRun.NamespaceURI -cne 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' -or
        $results.Count -ne 9 -or $xml.TestRun.ResultSummary.outcome -cne 'Completed' -or
        @($results | Where-Object outcome -CNE 'Passed').Count -ne 0) {
        throw 'Expected a successful nine-case TRX for measured recovery.'
    }
    $bound = @{ cases = @($cases.EnumerateArray() | ForEach-Object { @{ caseId = $_.GetProperty('caseId').GetString() } }) }
    $methods = @(& (Join-Path $PSScriptRoot 'new-recovery-evidence-ledger.ps1') -Suite Reopen -CaseMap)
    if ($methods.Count -ne $models.Count) { throw 'Unexpected Reopen suite size.' }
    & (Join-Path $PSScriptRoot 'add-recovery-test-metrics.ps1') -Ledger $bound -Results $results -RequireMetrics
    for ($i = 0; $i -lt 9; $i++) {
        Assert-LedgerTime
        $model = Get-LedgerText $cases[$i] 'model'
        $expected = @($methods | Where-Object model -CEQ $model)
        if ($expected.Count -ne 1 -or $bound.cases[$i].caseId -cne $expected[0].name) {
            throw "Wrong Reopen test for model $model."
        }
        $actual = $cases[$i].GetProperty('resourceMetrics')
        foreach ($key in $metricKeys) {
            if ($actual.GetProperty($key).GetDecimal() -ne $bound.cases[$i].resourceMetrics[$key]) {
                throw "Metric $key differs from its TRX sample."
            }
        }
    }
}

function Assert-LedgerArtifacts {
    $totalBytes = 0L
    $verifiedTrx = 0
    $artifacts = Get-LedgerArray 'artifacts' 32
    foreach ($artifact in $artifacts.EnumerateArray()) {
        Assert-LedgerObject $artifact 'artifact'
        [void](Get-LedgerText $artifact 'kind')
        $relative = Get-LedgerText $artifact 'path'
        $expected = Get-LedgerText $artifact 'sha256'
        if ($expected -notmatch '^[0-9a-fA-F]{64}\z') { throw 'Expected a SHA-256 digest.' }

        # Check path components before following any links or opening a file.
        $parts = $relative -split '[/\\]'
        if ($parts.Count -gt 16 -or $relative.Contains(':') -or [IO.Path]::IsPathRooted($relative)) {
            throw 'Artifact paths must be local and relative to the ledger directory.'
        }
        $file = $ledgerFile.DirectoryName
        foreach ($part in $parts) {
            Assert-LedgerTime
            if ([string]::IsNullOrWhiteSpace($part) -or $part -match '[. ]\z') {
                throw 'Artifact path contains an ambiguous component.'
            }
            $file = [IO.Path]::Combine($file, $part)
            if ([IO.File]::GetAttributes($file) -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Artifact paths cannot contain links.'
            }
        }
        if ($file -eq $ledgerFile.FullName -or -not [IO.File]::Exists($file)) {
            throw 'Expected a separate local artifact file.'
        }
        $stream = [IO.File]::OpenRead($file)
        try {
            $totalBytes += $stream.Length
            if ($stream.Length -eq 0 -or $totalBytes -gt 256MB) { throw 'Empty or oversized evidence.' }
            if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $expected) {
                throw "Artifact SHA-256 mismatch for '$relative'."
            }
            if ($RequireMetrics -and (Get-LedgerText $artifact 'kind') -ceq 'trx') {
                if (++$verifiedTrx -gt 1) { throw 'Expected one measured TRX.' }
                Assert-RecoveryTrxMetrics $stream
            }
        }
        finally { $stream.Dispose() }
        Assert-LedgerTime
    }
    if ($RequireMetrics -and $verifiedTrx -ne 1) { throw 'A measured recovery ledger needs a TRX.' }
}

$ledgerFile = Get-Item -LiteralPath $Path
if ($ledgerFile -isnot [IO.FileInfo] -or $ledgerFile.Length -lt 1 -or $ledgerFile.Length -gt 4MB) {
    throw 'Expected a recovery ledger file up to 4 MiB.'
}
$document = [System.Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($ledgerFile.FullName, [Text.UTF8Encoding]::new($false, $true)))
try {
    $ledger = $document.RootElement
    Assert-LedgerObject $ledger 'ledger'
    if ($ledger.GetProperty('schemaVersion').GetInt32() -ne 1 -or
        (Get-LedgerText $ledger 'contractVersion') -cne 'g1-recovery-1') {
        throw 'Unsupported recovery ledger version.'
    }
    if ((Get-LedgerText $ledger 'sourceCommit') -notmatch '^(?!0{40})[0-9a-fA-F]{40}\z') {
        throw 'sourceCommit must be a non-zero 40-character Git SHA.'
    }
    $generated = Get-LedgerTimestamp $ledger 'generatedUtc'
    $environment = $ledger.GetProperty('environment')
    Assert-LedgerObject $environment 'environment'
    foreach ($field in 'name', 'machine', 'os', 'runtime') { [void](Get-LedgerText $environment $field) }
    $tier = Get-LedgerText $environment 'tier'
    if ($tier -cnotin $tiers) { throw 'Invalid environment tier.' }

    $layers = $ledger.GetProperty('evidenceLayers')
    Assert-LedgerObject $layers 'evidenceLayers'
    if (@($layers.EnumerateObject()).Count -ne $tiers.Count) { throw 'Expected exactly five evidence layers.' }
    foreach ($name in $tiers) {
        $state = Get-LedgerText $layers $name
        if ($state -cnotin $statuses) { throw "Invalid evidence status for $name." }
        if ($name -cne $tier -and $state -ceq 'PASS') { throw "No $name run in this ledger." }
    }
    $metrics = $ledger.GetProperty('resourceMetrics')
    Assert-LedgerObject $metrics 'resourceMetrics'
    $metricKeys = 'recoveryMs', 'walBytes', 'temporaryBytes', 'peakWorkingSetBytes'
    foreach ($field in $metricKeys) {
        Assert-LedgerNumber $metrics $field -Nullable
    }

    $scope = Get-LedgerArray 'scope' 100
    $covered = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $scope.EnumerateArray()) {
        Assert-LedgerObject $entry 'scope entry'
        $model = Get-LedgerText $entry 'model'
        [void](Get-LedgerText $entry 'resource')
        $persistence = Get-LedgerText $entry 'persistenceScope'
        if ($model -cnotin $models -or $persistence -cnotin 'database', 'instance') {
            throw 'Unknown native model or persistence scope.'
        }
        [void]$covered.Add($model)
    }

    $cases = Get-LedgerArray 'cases' 100
    $measured = 0
    $totals = @{ recoveryMs = 0D; walBytes = 0L; temporaryBytes = 0L; peakWorkingSetBytes = 0L }
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $outcomes = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($case in $cases.EnumerateArray()) {
        Assert-LedgerObject $case 'case'
        $id = Get-LedgerText $case 'caseId'
        if (-not $ids.Add($id)) { throw "Duplicate caseId '$id'." }
        $model = Get-LedgerText $case 'model'
        if (-not $covered.Contains($model)) { throw "Case '$id' has no matching model in scope." }
        [void]$seen.Add($model)
        $phase = Get-LedgerText $case 'phase'
        $outcome = Get-LedgerText $case 'outcome'
        if ($outcome -cnotin $statuses) { throw "Invalid outcome for '$id'." }
        [void]$outcomes.Add($outcome)
        if ((Get-LedgerTimestamp $case 'startedUtc') -gt $generated) { throw "Case '$id' starts after ledger generation." }
        Assert-LedgerNumber $case 'durationMs'
        $sample = [System.Text.Json.JsonElement]::new()
        if ($case.TryGetProperty('resourceMetrics', [ref]$sample)) {
            $measured++
            Assert-LedgerObject $sample 'case resource metrics'
            foreach ($key in $metricKeys) {
                Assert-LedgerNumber $sample $key
                if ($key -eq 'recoveryMs') {
                    $elapsed = $sample.GetProperty($key).GetDecimal()
                    if ($elapsed -gt $case.GetProperty('durationMs').GetDecimal()) {
                        throw "Recovery duration exceeds test duration for '$id'."
                    }
                    $totals.recoveryMs += $elapsed
                }
                else {
                    $totals[$key] = [Math]::Max($totals[$key], $sample.GetProperty($key).GetInt64())
                }
            }
            if ($sample.GetProperty('peakWorkingSetBytes').GetInt64() -eq 0) { throw 'Missing process peak.' }
        }
        if ($RequireMetrics -and ($phase -cne 'reopen' -or $outcome -cne 'PASS')) {
            throw 'Expected successful reopen cases for measured recovery.'
        }
        if ($outcome -ceq 'PASS' -and $phase -match 'reopen' -and
            (-not $case.GetProperty('reopened').GetBoolean() -or (Get-LedgerText $case 'readback') -cne 'matched')) {
            throw "A successful reopen requires matched readback for '$id'."
        }
    }
    if (-not $seen.SetEquals($covered)) { throw 'Every scoped model needs a case.' }
    if ($RequireMetrics -and ($tier -cne 'automated' -or $measured -ne 9 -or $seen.Count -ne 9)) {
        throw 'Expected nine measured models in the automated layer.'
    }
    if ($measured -gt 0) {
        if ($measured -ne $ids.Count) { throw 'Incomplete per-case metrics.' }
        foreach ($key in $metricKeys) {
            if ($metrics.GetProperty($key).GetDecimal() -ne $totals[$key]) {
                throw "Inconsistent aggregate $key."
            }
        }
    }

    $status = Get-LedgerText $layers $tier
    $aggregate = if ($outcomes.Contains('FAIL')) { 'FAIL' }
    elseif ($outcomes.Contains('UNKNOWN')) { 'UNKNOWN' }
    elseif ($outcomes.Contains('BLOCKED')) { 'BLOCKED' }
    elseif ($outcomes.Contains('NOT_RUN')) { 'NOT_RUN' }
    else { 'PASS' }
    if ($status -cne $aggregate) {
        throw "Case outcomes are inconsistent with the $tier status."
    }
    Assert-LedgerArtifacts
    Write-Output "PASS recovery ledger structure and file digests ($tier result $status, $($ids.Count) cases)."
}
finally { $document.Dispose() }
exit 0
