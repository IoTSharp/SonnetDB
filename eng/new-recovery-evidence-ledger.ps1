#requires -Version 7.0
<#
.SYNOPSIS
Selects a fixed recovery suite or binds its complete local TRX to its binaries.
.DESCRIPTION
Use -FilterOnly for dotnet test --filter and pass the same -Suite on import before rebuilding.
Reopen (default) and Core run in SonnetDB.Core.Tests. Crash runs in SonnetDB.CrashTests.
The ledger is created alongside the original TRX, without replacing an existing ledger.
#>
[CmdletBinding(DefaultParameterSetName = 'Import')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Filter')] [switch] $FilterOnly,
    [Parameter(Mandatory, ParameterSetName = 'Map')] [switch] $CaseMap,
    [Parameter(Mandatory, ParameterSetName = 'Import')] [string] $TrxPath,
    [Parameter(ParameterSetName = 'Import')] [string] $AssemblyDirectory,
    [Parameter(ParameterSetName = 'Import')] [switch] $RequireMetrics,
    [ValidateSet('Reopen', 'Core', 'Crash')] [string] $Suite = 'Reopen'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(30)
if ($RequireMetrics -and $Suite -ne 'Reopen') { throw 'Only the Reopen suite emits recovery metrics.' }
$project = if ($Suite -eq 'Crash') { 'SonnetDB.CrashTests' } else { 'SonnetDB.Core.Tests' }
if (-not $PSBoundParameters.ContainsKey('AssemblyDirectory')) {
    $AssemblyDirectory = Join-Path $PSScriptRoot "../tests/$project/bin/Release/net10.0"
}

# 只选无参数 Fact，按源码断言描述恢复阶段。取消和超时不自动代表完成重开。
function New-RecoveryCase($Model, $Phase, $Method) {
    return @{ model = $Model; phase = $Phase; name = "$project.$Method" }
}
$tests = switch ($Suite) {
    Reopen {
        New-RecoveryCase timeseries reopen Engine.DuplicateTimestampPolicyTests.KeepLast_FlushAndReopen_PreservesCollapsedMemTableValue
        New-RecoveryCase relational reopen Tables.SharedLsmTableTransactionTests.TwoTables_CommitOneWalRecordAndOneSync_WithIndexesAndReopen
        New-RecoveryCase kv reopen Kv.KvAtomicBatchTests.Delete_SyncFailureFaultsKeyspaceAndReopenRecoversCommittedRecord
        New-RecoveryCase document reopen Documents.DocumentIndexConsistencyTests.CorruptIndexEntry_DetectedAsMissing_HealsOnReopen
        New-RecoveryCase fulltext reopen FullText.PersistentFullTextIndexTests.Delete_tombstone_survives_reopen
        New-RecoveryCase vector reopen Documents.DocumentVectorIndexTests.Reopen_RebuildsGraphFromPersistedVectors
        New-RecoveryCase object reopen ObjectStorage.SndbObjectStoreTests.ObjectStorageRootDirectory_UsesExternalDirectoryAcrossReopen
        New-RecoveryCase mq reopen Mq.SonnetMqStoreTests.Publish_DuplicateMessageId_ReusesOffsetAfterReopen
        New-RecoveryCase graph reopen Graphs.GraphPreviewPhase1Tests.Crud_AtomicIndexesAndReopen_PreservesNativeGraph
    }
    Core {
        New-RecoveryCase timeseries recovery-cancel Wal.WalAtomicPointTests.RecoveryBudgetOrCancellation_LeavesFileUnchanged
        New-RecoveryCase timeseries append-cancel-replay Wal.WalAtomicPointTests.CancellationAfterWriteStarts_DoesNotUndoCompletePoint
        New-RecoveryCase timeseries append-unknown-reopen Wal.WalAtomicPointTests.UnknownAppend_SealsWriter_ReopenReconcilesCommittedWholePoint
        New-RecoveryCase relational lock-timeout Tables.TableRowLockManagerTests.Acquire_Timeout_DoesNotLeakPartialBatch
        New-RecoveryCase kv shared-batch-cancel Tables.SharedLsmTableTransactionTests.SharedBatch_EmptyCancelledAndOversized_LeaveAllDataAndSequencesUntouched
        New-RecoveryCase relational commit-unknown-reopen Tables.SharedLsmTableTransactionTests.LostAcknowledgement_IsUnknownAndNeverCompensated
        New-RecoveryCase kv batch-cancel Kv.KvConditionalBatchTests.ApplyConditionalBatch_CanceledBeforeAppend_LeavesStateUntouched
        New-RecoveryCase kv commit-unknown-reopen Kv.KvConditionalOperationsTests.SetAlways_SyncFailureFaultsKeyspaceAndReopenRecoversUnknownOutcome
        New-RecoveryCase document mutation-cancel Documents.SndbDocumentClientTests.DocumentClient_EmbeddedCancellation_IsObservedBeforeMutation
        New-RecoveryCase document corrupt-index-reopen Documents.DocumentAtomicMultikeyWildcardTests.ConsistencyCheck_DetectsWrongOwnerAndReopenRepairsIt
        New-RecoveryCase fulltext search-cancel Documents.DocumentFullTextFilteredSearchTests.SearchFullTextFiltered_WithCancellation_ThrowsBeforeReturningResults
        New-RecoveryCase fulltext repair-marker-reopen Documents.DocumentAtomicMultikeyWildcardTests.DerivedIndexRepairMarker_RebuildsStaleFullTextContentOnReopen
        New-RecoveryCase vector rebuild-cancel-retry Documents.DocumentVectorGraphRebuildTests.StartGraphRebuild_CancelBeforePublish_PreservesOldGraphAndAllowsRetry
        New-RecoveryCase vector corrupt-vector-rebuild Documents.DocumentVectorGraphRebuildTests.StartGraphRebuild_CorruptPersistedVector_RejectsCandidateAndPreservesOldGraph
        New-RecoveryCase object put-cancel ObjectStorage.SndbObjectStoreTests.PutObjectAsync_Cancellation_RemovesTemporaryAndFinalFiles
        New-RecoveryCase object metadata-sync-failure-reopen ObjectStorage.SndbObjectStoreTests.CompleteMultipartUploadAsync_MetadataSyncFailure_RecoversOneAtomicState
        New-RecoveryCase mq wait-cancel Mq.SonnetMqStoreTests.WaitForMessages_Cancellation_Throws
        New-RecoveryCase graph maintenance-cancel-reopen Graphs.GraphMaintenanceTests.Maintenance_CancelAndReopen_ResumesFromDurablePageAndKeepsUniqueSource
        New-RecoveryCase graph commit-unknown-reopen-retry Graphs.GraphTransactionTests.Commit_WalSyncFailure_ReopenAndRetryObservesWholeEdgeBatch
    }
    Crash {
        New-RecoveryCase timeseries kill-fsync-reopen CrashReliabilityTests.crash_kill9_during_fsync_ReopenReplaysOnlyValidWalRecords
        New-RecoveryCase relational kill-trigger-reopen CrashReliabilityTests.crash_kill9_betweenTriggerTableCommits_ReopenRollsBackBothTables
        New-RecoveryCase kv kill-after-ack-reopen-write CrashReliabilityTests.crash_kill9_afterKvAck_ReopenAndWriteAgain
        New-RecoveryCase document kill-cdc-capture-reopen CrashReliabilityTests.M43_CdcDocumentSourceCapture_HardKill_ReopensContinuesAndReconciles
        New-RecoveryCase fulltext kill-after-ack-reopen-write CrashReliabilityTests.crash_kill9_afterFullTextAck_ReopenAndWriteAgain
        New-RecoveryCase vector kill-after-ack-reopen-write CrashReliabilityTests.crash_kill9_afterVectorAck_ReopenAndWriteAgain
        New-RecoveryCase object kill-after-ack-reopen-write CrashReliabilityTests.crash_kill9_afterObjectAck_ReopenAndWriteAgain
        New-RecoveryCase mq kill-instance-lease-reopen CrashReliabilityTests.MqInstance_CrossProcessLifecycleLease_RejectsConcurrentOwnerAndReopensAfterTermination
        New-RecoveryCase graph kill-batch-fsync-reopen CrashReliabilityTests.crash_kill9_graph_batch_during_fsync_ReopenSeesOnlyCompletePreOrPostState
    }
}
if ($FilterOnly) { return 'FullyQualifiedName=' + ($tests.name -join '|FullyQualifiedName=') }
if ($CaseMap) { return $tests }

$file = Get-Item -LiteralPath $TrxPath
if ($file -isnot [IO.FileInfo] -or $file.Length -le 0 -or $file.Length -gt 4MB -or
    ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Expected a local TRX up to 4 MiB.' }
$output = Join-Path $file.DirectoryName 'ledger.json'
if (Test-Path -LiteralPath $output) { throw 'Ledger already exists. Use a new results directory.' }

$options = [Xml.XmlReaderSettings]::new()
$options.DtdProcessing = [Xml.DtdProcessing]::Prohibit
$options.XmlResolver = $null
$options.MaxCharactersInDocument = 4MB
$bytes = [IO.File]::ReadAllBytes($file.FullName)
$stream = [IO.MemoryStream]::new($bytes, $false)
try {
    $hash = (Get-FileHash -InputStream $stream).Hash.ToLowerInvariant()
    $stream.Position = 0
    $reader = [Xml.XmlReader]::Create($stream, $options)
    try { $xml = [Xml.XmlDocument]::new(); $xml.Load($reader) }
    finally { $reader.Dispose() }
}
finally { $stream.Dispose() }

function Get-TrxTimestamp([string] $Value) {
    if ($Value -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)\z') {
        throw 'Expected an ISO timestamp with offset in TRX.'
    }
    return [Xml.XmlConvert]::ToDateTimeOffset($Value).UtcDateTime
}

$run = $xml.TestRun
$results = @($run.Results.UnitTestResult)
$definitions = @($run.TestDefinitions.UnitTest)
$entries = @($run.TestEntries.TestEntry)
$counters = $run.ResultSummary.Counters
$expected = [string]$tests.Count
if ($run.NamespaceURI -cne 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' -or
    $results.Count -ne $tests.Count -or $definitions.Count -ne $tests.Count -or $entries.Count -ne $tests.Count -or
    $run.ResultSummary.outcome -cne 'Completed' -or
    $counters.total -cne $expected -or $counters.executed -cne $expected -or $counters.passed -cne $expected) {
    throw "Expected one complete successful $Suite run of $expected cases. Preserve the original TRX for investigation."
}
foreach ($key in 'failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable',
                 'notExecuted','disconnected','warning','completed','inProgress','pending') {
    if ($counters.$key -cne '0') { throw "Invalid $key counter for a successful run." }
}
$testHost = $results[0].computerName
if ($testHost -ine [Environment]::MachineName) { throw 'The TRX must be generated on this machine.' }
if ($run.ResultSummary.Output.StdOut -notmatch '\.NET (10\.\d+\.\d+)') { throw 'Missing .NET 10 test host version.' }
$runtime = '.NET ' + $Matches[1]
$runStart = Get-TrxTimestamp $run.Times.start
$runEnd = Get-TrxTimestamp $run.Times.finish
if ($runStart -gt $runEnd -or $runEnd -gt [DateTime]::UtcNow) { throw 'Invalid TRX run window.' }

# 仅读取明确配置的本地测试输出。运行开始后重建的程序集不能证明该批测试的版本。
$assemblyPath = (Get-Item -LiteralPath (Join-Path $AssemblyDirectory "$project.dll")).FullName
$names = @("$project.dll", 'SonnetDB.Core.dll')
if ($Suite -eq 'Core') { $names += 'SonnetDB.Data.dll' }
if ($Suite -eq 'Crash') { $names += 'SonnetDB.CrashTests.Child.dll' }
$build = [ordered]@{}
$revision = $null
foreach ($name in $names) {
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Binary verification timed out.' }
    $binary = Get-Item -LiteralPath (Join-Path $AssemblyDirectory $name)
    if ($binary -isnot [IO.FileInfo] -or $binary.Length -le 0 -or $binary.Length -gt 128MB -or
        ($binary.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $binary.LastWriteTimeUtc -gt $runStart) {
        throw "Expected a local binary up to 128 MiB built before this run ($name)."
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($binary.FullName).ProductVersion
    if ($version -cnotmatch '\+((?!0{40})[a-f0-9]{40})\z') { throw "Missing build revision for $name." }
    $revision ??= $Matches[1]
    if ($revision -cne $Matches[1]) { throw "Mismatched build revision for $name." }
    $build[$name] = @{ revision = $revision; sha256 = (Get-FileHash -LiteralPath $binary.FullName).Hash.ToLowerInvariant() }
}

$cases = @()
$scope = @()
$seenIds = @{}
$seenResources = @{}
foreach ($test in $tests) {
    if ([DateTime]::UtcNow -ge $deadline) { throw 'TRX import timed out.' }
    $name = $test.name
    $model = $test.model
    $hits = @($results | Where-Object testName -CEQ $name)
    $defs = @($definitions | Where-Object name -CEQ $name)
    if ($hits.Count -ne 1 -or $defs.Count -ne 1) { throw "Missing or duplicate test for $name." }
    $hit = $hits[0]
    $def = $defs[0]
    $links = @($entries | Where-Object testId -CEQ $hit.testId)
    if ($hit.outcome -cne 'Passed' -or $testHost -cne $hit.computerName -or $hit.testId -cne $def.id -or
        $hit.executionId -cne $def.Execution.id -or $links.Count -ne 1 -or $links[0].executionId -cne $hit.executionId -or
        ($def.TestMethod.className + '.' + $def.TestMethod.name) -cne $name -or
        $def.storage -ine $assemblyPath -or $def.TestMethod.codeBase -ine $assemblyPath) {
        throw "TRX binding mismatch for $name."
    }
    foreach ($id in $hit.testId, $hit.executionId) {
        if ([Guid]::ParseExact($id, 'D') -eq [Guid]::Empty -or $seenIds.ContainsKey($id)) {
            throw "Empty or duplicate TRX identity for $name."
        }
        $seenIds[$id] = $true
    }
    $start = Get-TrxTimestamp $hit.startTime
    $end = Get-TrxTimestamp $hit.endTime
    $duration = [TimeSpan]::ParseExact($hit.duration, 'c', [cultureinfo]::InvariantCulture)
    if ($start -lt $runStart -or $start -gt $end -or $end -gt $runEnd -or
        $duration -lt [TimeSpan]::Zero -or $duration -gt ($runEnd - $runStart)) {
        throw "Inconsistent TRX case window for $name."
    }
    $resource = $def.TestMethod.className
    if (-not $seenResources.ContainsKey("$model/$resource")) {
        $seenResources["$model/$resource"] = $true
        $scope += [ordered]@{ model = $model; resource = $resource
            persistenceScope = if ($model -eq 'mq') { 'instance' } else { 'database' } }
    }
    $case = [ordered]@{ caseId = $name; model = $model; phase = $test.phase; outcome = 'PASS'
        startedUtc = $start.ToString('o'); durationMs = $duration.TotalMilliseconds }
    if ($test.phase -match 'reopen') { $case.reopened = $true; $case.readback = 'matched' }
    $cases += $case
}

$environmentName = switch ($Suite) {
    Reopen { 'core-reopen' }
    Core { 'core-faults' }
    Crash { 'process-kill' }
}
$ledger = [ordered]@{
    schemaVersion = 1; contractVersion = 'g1-recovery-1'; sourceCommit = $revision
    generatedUtc = [DateTime]::UtcNow.ToString('o')
    environment = @{ name = $environmentName; tier = 'automated'; machine = $testHost
        os = [Runtime.InteropServices.RuntimeInformation]::OSDescription; runtime = $runtime }
    binaries = $build; scope = $scope; cases = $cases
    artifacts = @(@{ kind = 'trx'; path = $file.Name; sha256 = $hash })
    resourceMetrics = @{ recoveryMs = $null; walBytes = $null; temporaryBytes = $null; peakWorkingSetBytes = $null }
    evidenceLayers = @{ code = 'NOT_RUN'; automated = 'PASS'; runtime = 'NOT_RUN'; release = 'NOT_RUN'; field = 'NOT_RUN' }
}

if ($Suite -eq 'Reopen') {
    & (Join-Path $PSScriptRoot 'add-recovery-test-metrics.ps1') -Ledger $ledger -Results $results -RequireMetrics:$RequireMetrics
}

$tempPath = $output + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
$outStream = [IO.File]::Open($tempPath, 'CreateNew', 'Write')
try {
    try {
        $json = ($ledger | ConvertTo-Json -Depth 10).Replace([string][char]13, '') + [char]10
        $data = [Text.Encoding]::UTF8.GetBytes($json)
        $outStream.Write($data, 0, $data.Length)
    }
    finally { $outStream.Dispose() }
    & (Join-Path $PSScriptRoot 'validate-recovery-evidence-ledger.ps1') -Path $tempPath
    if ($LASTEXITCODE -ne 0 -or [DateTime]::UtcNow -ge $deadline) { throw 'Ledger validation failed or timed out.' }
    [IO.File]::Move($tempPath, $output)
    Write-Output "Generated $output ($revision)"
}
finally {
    if ([IO.File]::Exists($tempPath) -and [IO.Path]::GetFullPath($tempPath) -ceq $tempPath) { [IO.File]::Delete($tempPath) }
}
