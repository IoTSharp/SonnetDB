#requires -Version 7.0
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$validator = Join-Path $PSScriptRoot 'validate-m42-hot-write-thresholds.ps1'
$source = Join-Path $PSScriptRoot '../docs/audits/m42-hot-write-thresholds-20261213.json'
$template = Get-Content -Raw -LiteralPath $source | ConvertFrom-Json
$timer = [Diagnostics.Stopwatch]::StartNew()
$tempRoot = Join-Path $PSScriptRoot '../.publishing/tmp'
if (!(Test-Path -LiteralPath $tempRoot -PathType Container)) { $tempRoot = [IO.Path]::GetTempPath() }
$testDir = [IO.Path]::GetFullPath((Join-Path $tempRoot ('m42-check-' + [guid]::NewGuid().ToString('N'))))
$caseFile = Join-Path $testDir 'case.json'
$localFiles = @(Join-Path $testDir 'one.json'; Join-Path $testDir 'two.json'; Join-Path $testDir 'three.json')
$rejections = 0

function Assert-ProbeRejected([scriptblock] $Run, [string] $Expected) {
    if ($timer.Elapsed.TotalSeconds -gt 30) { throw 'M42 test deadline exceeded.' }
    try { & $Run | Out-Null }
    catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        $script:rejections++
        return
    }
    throw "Expected rejection for $Expected."
}

function Save-ProbeExample($Data, [string] $Destination = $caseFile) {
    $Data | ConvertTo-Json -Depth 14 | Set-Content -LiteralPath $Destination -Encoding utf8
}

function New-ProbeExample([bool] $Quick) {
    # Small in-memory v2 fixture. No live host or captured business data.
    $n = if ($Quick) { 8 } else { 32 }
    $binary = @{ informationalVersion = "test+$($template.sourceCommit)"; sha256 = 'a' * 64 }
    $report = @{
        schema = $template.reportSchema; status = 'PASS'; thresholdStatus = 'NOT_READY'
        processId = 42; processStartedUtc = '2026-12-13T10:05:02Z'; startedUtc = '2026-12-13T10:05:03Z'
        finishedUtc = '2026-12-13T10:05:04Z'; runTimeoutSeconds = if ($Quick) { 20 } else { 60 }
        framework = '.NET'; operatingSystem = 'test'; architecture = 'test'; fileSystem = 'test'; processors = 1
        quick = $Quick; plannedRequests = $n; cleanupComplete = $true; error = $null
        benchmark = $binary; server = $binary; core = $binary
        transport = $template.transport; durability = $template.durability
        queueLimit = $template.queueLimit; queueTimeoutMilliseconds = $template.queueTimeoutMilliseconds
        scenes = @()
    }
    for ($i = 0; $i -lt 6; $i++) {
        if ($timer.Elapsed.TotalSeconds -gt 30) { throw 'M42 fixture deadline exceeded.' }
        $scenario = $template.scenarios[$i]
        $scene = @{
            name = $scenario.id; status = 'PASS'; error = $null; verifiedDiagnostics = $true
            plannedRequests = $n; acknowledgedRequests = $n; holdPermit = ($i -eq 0)
            permitLimit = if ($i -eq 0) { 1 } else { 4 }
            observedQueuedRequests = 1; workloadElapsedMs = $n * 1.25; p50Ms = $n / 2; p95Ms = [Math]::Ceiling($n * 0.95); p99Ms = $n
            requests = @(); diagnostics = @(); rows = @()
        }
        if ($scenario.targets.Count -notin 1,2) { throw 'Invalid target count.' }
        foreach ($name in $scenario.targets) {
            $db, $table, $key = $name.Split('/')
            $start = if ($i -eq 5) { 100 } else { 0 }
            $end = $start + $(if ($i -eq 5) { $n * 3 / 4 } else { $n / $scenario.targets.Count })
            $scene.rows += @{
                target = @{ database = $db; table = $table; key = [int]$key }
                seedValue = $start; initialValue = $start; expectedFinalValue = $end; finalValue = $end
            }
        }
        for ($id = 0; $id -lt $n; $id++) {
            $target = $scene.rows[$id % $scene.rows.Count].target
            $read = $i -eq 5 -and $id % 4 -eq 3
            $affected = if ($read) { -1 } else { 1 }
            $marker = if ($i -eq 0) { 'm42-h01' } else { "m42-h01-$($scenario.id)" }
            $sql = if ($read) { "SELECT val FROM $($target.table)" } else { "UPDATE $($target.table) SET val = val + 1" }
            $sql += " WHERE id = $($target.key) /* $marker-$id */"
            $scene.requests += @{
                id = $id; sql = $sql; target = $target; elapsedMs = $id + 1; status = 'PASS'; error = $null
                operation = if ($read) { 'select' } else { 'update' }
                rowsAffected = $affected; readValue = if ($read) { 101 } else { $null }
            }
            $scene.diagnostics += @{
                sql = $sql; database = $target.database; failed = $false
                recordsAffected = $affected; rowCount = [int]$read; walFsyncCount = [int](!$read)
                queueWaitMs = [int]($i -eq 0); walFsyncMs = 0; tableLockWaitMs = 0; kvLockWaitMs = 0
                physicalWriteBytes = 216; executionElapsedMs = 1
                stageTimings = @{ parseMs = 0; bindMs = 0; executeMs = 1; responseMs = 0 }
            }
        }
        $report.scenes += $scene
    }
    return $report
}

New-Item -Path $testDir -ItemType Directory | Out-Null
try {
    & $validator | Out-Null
    $template.status = 'PASS'
    Save-ProbeExample $template
    Assert-ProbeRejected { & $validator -Path $caseFile } 'uncalibrated'
    $template.status = 'NOT_READY'

    $report = New-ProbeExample $true
    Save-ProbeExample $report
    $verified = & $validator -ReportPath $caseFile -ExpectedSourceCommit $template.sourceCommit
    if ($verified.Count -ne 6 -or $verified[5].requestsPerSecond -ne 800 -or $verified[0].thresholdStatus -cne 'NOT_READY') {
        throw 'Unexpected recomputation.'
    }
    Assert-ProbeRejected { & $validator -ReportPath $caseFile -ExpectedSourceCommit ('b' * 40) } 'revision mismatch'
    Assert-ProbeRejected { & $validator -ReportPath @($caseFile,$caseFile,$caseFile) } 'incompatible'
    $report.scenes[5].requests[3].readValue = 0
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'SELECT readback'
    $report.scenes[4].rows[0].finalValue = 3
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'Final readback'
    $report.scenes[3].p99Ms = 7
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'P99 mismatch'
    $report.scenes[2].diagnostics[1].walFsyncCount = 0
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'UPDATE durability'
    $report.scenes[1].diagnostics[0].stageTimings.bindMs = $null
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'Invalid duration'
    $report.scenes[0].requests[1].status = 'UNKNOWN'
    Save-ProbeExample $report
    Assert-ProbeRejected { & $validator -ReportPath $caseFile } 'Invalid request'

    Assert-ProbeRejected { & $validator -ReportPath $caseFile -SummarizeBaseline } 'requires three'
    $local = New-ProbeExample $false
    for ($i = 0; $i -lt 3; $i++) {
        if ($timer.Elapsed.TotalSeconds -gt 30) { throw 'M42 fixture deadline exceeded.' }
        $local.processId = 100 + $i
        $local.processStartedUtc = "2026-12-13T10:0${i}:02Z"
        $local.startedUtc = "2026-12-13T10:0${i}:03Z"
        $local.finishedUtc = "2026-12-13T10:0${i}:04Z"
        $local.scenes[0].workloadElapsedMs = @(160,40,80)[$i]
        $local.scenes[0].requests[31].elapsedMs = 32 + $i
        $local.scenes[0].p99Ms = 32 + $i
        Save-ProbeExample $local $localFiles[$i]
    }
    $baseline = & $validator -ReportPath $localFiles -SummarizeBaseline
    $first = $baseline.scenarios[0]
    if ($baseline.thresholdStatus -cne 'NOT_READY' -or $baseline.totalRequests -ne 576 -or
        $baseline.runs.Count -ne 3 -or $baseline.runs[0].reportSha256 -cne (Get-FileHash $localFiles[0]).Hash.ToLowerInvariant() -or
        $baseline.scenarios.Count -ne 6 -or $baseline.unfrozenThresholds.Count -ne 10 -or
        $first.requestsPerSecond.minimum -ne 200 -or $first.requestsPerSecond.median -ne 400 -or
        $first.requestsPerSecond.maximum -ne 800 -or $first.requestsPerSecond.relativeRangePercent -ne 150 -or
        $first.p95Ms.median -ne 31 -or $first.p99Ms.median -ne 33 -or
        $null -ne $baseline.scenarios[1].maxQueueWaitMs.relativeRangePercent) { throw 'Unexpected local spread.' }
    Assert-ProbeRejected { & $validator -ReportPath $localFiles[0,0,2] -SummarizeBaseline } 'Duplicate H01 run'
    $local.scenes[0].workloadElapsedMs = 20
    Save-ProbeExample $local $localFiles[2]
    Assert-ProbeRejected { & $validator -ReportPath $localFiles -SummarizeBaseline } 'request exceeds'
    $local.scenes[0].workloadElapsedMs = 900
    Save-ProbeExample $local $localFiles[2]
    Assert-ProbeRejected { & $validator -ReportPath $localFiles -SummarizeBaseline } 'Workloads exceed'
    $local.scenes[0].workloadElapsedMs = 80
    $local.processors = 2
    Save-ProbeExample $local $localFiles[2]
    Assert-ProbeRejected { & $validator -ReportPath $localFiles -SummarizeBaseline } 'Mismatched baseline environment'
    $local.processors = 1
    $local.startedUtc = '2026-12-13T10:02:04Z'
    Save-ProbeExample $local $localFiles[2]
    Assert-ProbeRejected { & $validator -ReportPath $localFiles -SummarizeBaseline } 'Invalid local run interval'
    $local.processStartedUtc = '2026-12-13T10:01:02Z'
    $local.startedUtc = '2026-12-13T10:01:03Z'
    $local.finishedUtc = '2026-12-13T10:01:05Z'
    Save-ProbeExample $local $localFiles[2]
    Assert-ProbeRejected { & $validator -ReportPath $localFiles -SummarizeBaseline } 'overlapping local runs'

    $template.scenarios = $template.scenarios[0..4]
    Save-ProbeExample $template
    Assert-ProbeRejected { & $validator -Path $caseFile } 'six ordered'
    Write-Output "M42 template, quick report and three-run baseline validation passed, including $rejections rejection cases."
}
finally {
    if ((Resolve-Path -LiteralPath $testDir).Path -ceq $testDir) {
        foreach ($file in @($caseFile) + $localFiles) {
            if ([IO.File]::Exists($file) -and (Resolve-Path -LiteralPath $file).Path -ceq $file) {
                Remove-Item -LiteralPath $file
            }
        }
        [IO.Directory]::Delete($testDir)
    }
}
