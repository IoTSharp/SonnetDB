#requires -Version 7.0
<#
.SYNOPSIS
Validates the uncalibrated H01 template and optionally recomputes one v2 server report
or a set of three comparable local reports. Results never grant performance qualification.
.EXAMPLE
./eng/validate-m42-hot-write-thresholds.ps1 -ReportPath ./quick/server-report.json
.EXAMPLE
./eng/validate-m42-hot-write-thresholds.ps1 -ReportPath $threeLocalReports -ExpectedSourceCommit $revision
.EXAMPLE
./eng/validate-m42-hot-write-thresholds.ps1 -ReportPath $threeLocalReports -SummarizeBaseline | ConvertTo-Json -Depth 8
The summary describes the observed spread of three independent local runs. It defaults
to the reviewed template revision. Use -ExpectedSourceCommit for another revision.
#>
[CmdletBinding()]
param(
    [string] $Path = (Join-Path $PSScriptRoot '../docs/audits/m42-hot-write-thresholds-20261213.json'),
    [ValidateCount(1,3)] [string[]] $ReportPath,
    [ValidatePattern('^[0-9a-f]{40}$')] [string] $ExpectedSourceCommit,
    [switch] $SummarizeBaseline
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$timer = [Diagnostics.Stopwatch]::StartNew()

function Read-ProbeFile([string] $FileName, [int] $MaxBytes) {
    $file = Get-Item -LiteralPath $FileName
    if ($file -isnot [IO.FileInfo] -or $file.Length -gt $MaxBytes) { throw 'Expected a bounded JSON file.' }
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
    [pscustomobject]@{
        sha256 = $digest
        data = [Text.UTF8Encoding]::new($false, $true).GetString($bytes) | ConvertFrom-Json -Depth 16
    }
}

function Assert-ProbeDuration($Value) {
    if (($Value -isnot [long] -and $Value -isnot [double]) -or ![double]::IsFinite($Value) -or $Value -lt 0) {
        throw 'Invalid duration.'
    }
}

function Get-ProbeTarget($Target) {
    "$($Target.database)/$($Target.table)/$($Target.key)"
}

function Get-BaselineSpread([ValidateCount(3,3)][double[]] $Values) {
    [Array]::Sort($Values)
    $relativeRange = if ($Values[1] -gt 0) { ($Values[2] - $Values[0]) / $Values[1] * 100 }
    if ($null -ne $relativeRange -and ![double]::IsFinite($relativeRange)) { throw 'Invalid relative range.' }
    [pscustomobject]@{
        minimum = $Values[0]
        median = $Values[1]
        maximum = $Values[2]
        relativeRangePercent = $relativeRange
    }
}

$templateFile = Read-ProbeFile $Path 32768
$template = $templateFile.data
if ($template.contractVersion -cne 'm42-hot-write-thresholds-1' -or $template.reportSchema -cne 'm42-hot-write-h01-server-v2' -or
    $template.sourceCommit -cnotmatch '^[0-9a-f]{40}$' -or $template.requiredLocalRuns -ne 3 -or $template.status -cne 'NOT_READY') {
    throw 'Expected uncalibrated H01 v2 threshold template.'
}
$limits = $template.perScenarioThresholdTemplate
if ($limits.allowedCorrectnessMismatches -isnot [long] -or $limits.allowedCorrectnessMismatches -ne 0) {
    throw 'Correctness mismatches are forbidden.'
}
$unfrozen = 'minimumThroughputImprovementPercent','maximumThroughputRegressionPercent','maximumP95Ms','maximumP99Ms',
    'maximumOrdinaryTrafficP99RegressionPercent','maximumQueueDepth','maximumQueueBytes','maximumWorkingSetBytes',
    'maximumCpuPercent','maximumRejectionRate'
foreach ($field in $unfrozen) {
    if ($null -ne $limits.$field) { throw "Uncalibrated limit $field must be null." }
}
$names = 'same-key-admission','same-key','same-table-different-key','same-database-different-table','different-database','mixed-read-write'
if ($template.scenarios.Count -ne 6 -or ($template.scenarios.id -join ',') -cne ($names -join ',')) {
    throw 'Expected six ordered H01 scenarios.'
}
foreach ($scenario in $template.scenarios) {
    $count = if ($scenario.id -in $names[2..4]) { 2 } else { 1 }
    if ($scenario.targets -isnot [array] -or $scenario.targets.Count -ne $count -or
        @($scenario.targets | Sort-Object -Unique).Count -ne $count -or
        @($scenario.targets -cnotmatch '^m42_[a-z_]+/(hot|cold)/[01]$').Count -ne 0) { throw 'Invalid H01 targets.' }
}
if ($SummarizeBaseline) {
    if (!$PSBoundParameters.ContainsKey('ReportPath') -or $ReportPath.Count -ne 3) {
        throw 'Baseline summary requires three local reports.'
    }
    if (!$ExpectedSourceCommit) { $ExpectedSourceCommit = $template.sourceCommit }
}
if (!$PSBoundParameters.ContainsKey('ReportPath')) {
    if ($ExpectedSourceCommit) { throw 'A source check requires a report.' }
    Write-Output 'Validated H01 template. No reports checked. Thresholds NOT_READY.'
    return
}
if ($ReportPath.Count -notin 1,3) { throw 'Supply one report or three local reports.' }

$seen = @{}
$runs = [Collections.Generic.List[object]]::new()
$results = [Collections.Generic.List[object]]::new()
foreach ($fileName in $ReportPath) {
    if ($timer.Elapsed.TotalSeconds -gt 15) { throw 'H01 validation deadline exceeded.' }
    $inputFile = Read-ProbeFile $fileName 2MB
    $report = $inputFile.data
    if ($report.schema -cne $template.reportSchema -or $report.status -cne 'PASS' -or $report.thresholdStatus -cne 'NOT_READY' -or
        $report.cleanupComplete -isnot [bool] -or !$report.cleanupComplete -or $null -ne $report.error -or
        $report.transport -cne $template.transport -or $report.durability -cne $template.durability -or
        $report.queueLimit -ne $template.queueLimit -or $report.queueTimeoutMilliseconds -ne $template.queueTimeoutMilliseconds -or
        $report.quick -isnot [bool] -or ($ReportPath.Count -gt 1 -and $report.quick)) { throw 'Incompatible H01 report or incomplete run.' }
    $n = if ($report.quick) { 8 } else { 32 }
    if ($report.plannedRequests -ne $n -or $report.scenes.Count -ne 6 -or ($report.scenes.name -join ',') -cne ($names -join ',')) {
        throw 'Scenario list or workload mismatch.'
    }
    $runId = "$($report.processId)/$($report.processStartedUtc)/$($report.startedUtc)"
    if ($seen.ContainsKey($runId)) { throw 'Duplicate H01 run.' }
    $seen[$runId] = $true
    $revision = ($report.benchmark.informationalVersion -split '\+')[-1]
    if ($revision -cnotmatch '^[a-f0-9]{40}$' -or ($ExpectedSourceCommit -and $revision -cne $ExpectedSourceCommit)) {
        throw 'Assembly revision mismatch.'
    }
    foreach ($binary in $report.benchmark,$report.server,$report.core) {
        if ($binary.sha256 -cnotmatch '^[a-f0-9]{64}$' -or ($binary.informationalVersion -split '\+')[-1] -cne $revision) {
            throw 'Inconsistent assembly identity.'
        }
    }
    foreach ($field in 'framework','operatingSystem','architecture','fileSystem') {
        if ([string]::IsNullOrWhiteSpace($report.$field)) { throw 'Missing H01 environment.' }
    }
    if ($report.processors -lt 1 -or $report.processId -lt 1) { throw 'Invalid H01 environment.' }
    $identity = $report | Select-Object framework,operatingSystem,architecture,processors,fileSystem,benchmark,server,core | ConvertTo-Json -Depth 4 -Compress
    if ($seen.Count -eq 1) { $firstIdentity = $identity }
    elseif ($identity -cne $firstIdentity) { throw 'Mismatched baseline environment or binary.' }
    if ($SummarizeBaseline) {
        # v2 每个进程运行一次。正规化到 UTC 后检查区间，避免将重叠负载或同一次运行计入多次。
        foreach ($key in 'processStartedUtc','startedUtc','finishedUtc') {
            if ($report.$key -isnot [datetime] -or $report.$key.Kind -eq 'Unspecified') {
                throw 'Expected a timestamp with UTC offset.'
            }
        }
        $created = $report.processStartedUtc.ToUniversalTime()
        $start = $report.startedUtc.ToUniversalTime()
        $finish = $report.finishedUtc.ToUniversalTime()
        if ($report.processId -isnot [long] -or $created -gt $start -or $start -ge $finish -or
            $report.runTimeoutSeconds -ne 60 -or ($finish - $start).TotalSeconds -gt 60) {
            throw 'Invalid local run interval.'
        }
        foreach ($previous in $runs) {
            if (($previous.processId -eq $report.processId -and $previous.processStartedUtc -eq $created) -or
                ($previous.startedUtc -lt $finish -and $start -lt $previous.finishedUtc)) {
                throw 'Repeated process or overlapping local runs.'
            }
        }
        $runs.Add([pscustomobject]@{
            reportSha256 = $inputFile.sha256
            processId = $report.processId
            processStartedUtc = $created
            startedUtc = $start
            finishedUtc = $finish
        })
    }

    $measuredMs = 0.0
    for ($i = 0; $i -lt 6; $i++) {
        if ($timer.Elapsed.TotalSeconds -gt 15) { throw 'H01 validation deadline exceeded.' }
        $scene = $report.scenes[$i]
        $targets = $template.scenarios[$i].targets
        $marker = if ($i -eq 0) { 'm42-h01' } else { "m42-h01-$($scene.name)" }
        $permit = if ($i -eq 0) { 1 } else { 4 }
        $initial = if ($i -eq 5) { 100 } else { 0 }
        if ($scene.status -cne 'PASS' -or $null -ne $scene.error -or $scene.verifiedDiagnostics -isnot [bool] -or !$scene.verifiedDiagnostics -or
            $scene.plannedRequests -ne $n -or $scene.acknowledgedRequests -ne $n -or $scene.requests.Count -ne $n -or
            $scene.diagnostics.Count -ne $n -or $scene.permitLimit -ne $permit -or $scene.holdPermit -ne ($i -eq 0) -or
            $targets.Count -notin 1,2 -or $scene.rows.Count -ne $targets.Count) { throw "Invalid scenario $($scene.name)." }
        Assert-ProbeDuration $scene.workloadElapsedMs
        if ($scene.workloadElapsedMs -le 0 -or ![double]::IsFinite($n * 1000 / $scene.workloadElapsedMs)) {
            throw 'Missing or invalid workload duration.'
        }
        $measuredMs += $scene.workloadElapsedMs
        if ($SummarizeBaseline -and $measuredMs -gt ($finish - $start).TotalMilliseconds) {
            throw 'Workloads exceed the local run interval.'
        }
        $diagnostics = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach ($sample in $scene.diagnostics) { $diagnostics.Add($sample.sql, $sample) }
        $durations = [double[]]::new($n)
        $writes = @(0,0)
        $maxWait = 0.0
        for ($id = 0; $id -lt $n; $id++) {
            $request = $scene.requests[$id]
            $rowId = $id % $targets.Count
            $isRead = $i -eq 5 -and $id % 4 -eq 3
            $operation = if ($isRead) { 'select' } else { 'update' }
            $expectedSql = if ($isRead) { "SELECT val FROM $($request.target.table)" } else { "UPDATE $($request.target.table) SET val = val + 1" }
            $expectedSql += " WHERE id = $($request.target.key) /* $marker-$id */"
            if ($request.id -ne $id -or $request.status -cne 'PASS' -or $request.operation -cne $operation -or
                (Get-ProbeTarget $request.target) -cne $targets[$rowId] -or $request.sql -cne $expectedSql -or
                $null -ne $request.error -or !$diagnostics.ContainsKey($request.sql)) {
                throw "Invalid request $id in $($scene.name)."
            }
            $sample = $diagnostics[$request.sql]
            [void]$diagnostics.Remove($request.sql)
            if ($sample.database -cne $request.target.database -or $sample.failed -isnot [bool] -or $sample.failed -or
                $sample.recordsAffected -ne $request.rowsAffected) { throw 'Diagnostic mismatch.' }
            Assert-ProbeDuration $request.elapsedMs
            $durations[$id] = $request.elapsedMs
            foreach ($key in 'queueWaitMs','tableLockWaitMs','kvLockWaitMs','walFsyncMs','executionElapsedMs') {
                Assert-ProbeDuration $sample.$key
            }
            $maxWait = [Math]::Max($maxWait, [double]$sample.queueWaitMs)
            if ($isRead) {
                if ($request.rowsAffected -ne -1 -or $sample.rowCount -ne 1 -or $sample.walFsyncCount -ne 0 -or
                    $request.readValue -isnot [long] -or $request.readValue -lt $initial -or $request.readValue -gt $scene.rows[$rowId].finalValue) {
                    throw 'SELECT readback mismatch.'
                }
            } else {
                if ($request.rowsAffected -ne 1 -or $sample.rowCount -ne 0 -or $sample.walFsyncCount -lt 1 -or $sample.physicalWriteBytes -lt 1) {
                    throw 'UPDATE durability or affected rows mismatch.'
                }
                foreach ($key in 'parseMs','bindMs','executeMs','responseMs') { Assert-ProbeDuration $sample.stageTimings.$key }
                $writes[$rowId]++
            }
        }
        if ($i -eq 0 -and ($scene.observedQueuedRequests -lt 1 -or $maxWait -le 0)) { throw 'Queue contention not observed.' }
        for ($rowId = 0; $rowId -lt $targets.Count; $rowId++) {
            $row = $scene.rows[$rowId]
            $final = $initial + $writes[$rowId]
            if ((Get-ProbeTarget $row.target) -cne $targets[$rowId] -or $row.initialValue -ne $initial -or
                $row.seedValue -ne $initial -or $row.expectedFinalValue -ne $final -or $row.finalValue -ne $final) { throw 'Final readback mismatch.' }
        }
        [Array]::Sort($durations)
        if ($durations[-1] -gt $scene.workloadElapsedMs) { throw 'A request exceeds the workload duration.' }
        foreach ($p in 50,95,99) {
            Assert-ProbeDuration $scene."p${p}Ms"
            if ([double]$scene."p${p}Ms" -ne $durations[[Math]::Ceiling($n * $p / 100) - 1]) { throw "P$p mismatch." }
        }
        $results.Add([pscustomobject]@{
            reportSha256 = $inputFile.sha256
            assemblyRevision = $revision
            scenario = $scene.name
            requests = $n
            requestsPerSecond = $n * 1000 / $scene.workloadElapsedMs
            p50Ms = $scene.p50Ms
            p95Ms = $scene.p95Ms
            p99Ms = $scene.p99Ms
            maxQueueWaitMs = $maxWait
            thresholdStatus = 'NOT_READY'
        })
    }
}
if (!$SummarizeBaseline) { return $results }

# 分别计算每轮延迟分位数的波动，不能把 3 × 32 条请求混合重排。
$summaries = foreach ($name in $names) {
    if ($timer.Elapsed.TotalSeconds -gt 15) { throw 'H01 validation deadline exceeded.' }
    $samples = @($results | Where-Object scenario -CEQ $name)
    [pscustomobject]@{
        scenario = $name
        requestsPerRun = $n
        requestsPerSecond = Get-BaselineSpread $samples.requestsPerSecond
        p50Ms = Get-BaselineSpread $samples.p50Ms
        p95Ms = Get-BaselineSpread $samples.p95Ms
        p99Ms = Get-BaselineSpread $samples.p99Ms
        maxQueueWaitMs = Get-BaselineSpread $samples.maxQueueWaitMs
    }
}
[pscustomobject]@{
    schema = 'm42-hot-write-h01-local-spread-1'
    thresholdStatus = 'NOT_READY'
    templateSha256 = $templateFile.sha256
    assemblyRevision = $revision
    environment = $firstIdentity | ConvertFrom-Json
    transport = $report.transport
    durability = $report.durability
    queueLimit = $report.queueLimit
    queueTimeoutMilliseconds = $report.queueTimeoutMilliseconds
    runs = @($runs | Sort-Object startedUtc)
    totalRequests = $n * $results.Count
    method = 'Three per-run observations. Relative range = 100 * (max - min) / median, null at zero median. Nearest-rank P99 is the maximum of 32 requests.'
    scenarios = $summaries
    unfrozenThresholds = $unfrozen
    missingEvidence = @(
        'Target workload, service objectives and resource budgets'
        'Ordinary traffic control and overload rejection measurements'
        'Peak queue depth and bytes, working set and CPU measurements'
        'Independent candidate runs against predeclared thresholds'
    )
}
