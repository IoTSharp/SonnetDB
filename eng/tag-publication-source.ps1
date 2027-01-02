#requires -Version 7.2
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'tag-publication-reconciliation.ps1')
. (Join-Path $PSScriptRoot 'tag-publication-transport.ps1')
. (Join-Path $PSScriptRoot 'release-readiness-policy.ps1')

function Get-PublicationGroups {
    param([string]$Version)
    [ordered]@{ workflow = 'publish.yml'; job = 'NuGet Packages'; name = "nuget-packages-$Version"; stage = 'nuget'; rid = '' }
    foreach ($rid in 'linux-x64', 'win-x64') {
        [ordered]@{ workflow = 'publish.yml'; job = "Release Bundles ($rid)"; name = "release-$Version-$rid"; stage = 'bundles'; rid = $rid }
    }
    foreach ($rid in 'linux-x64', 'win-x64', 'win-x86') {
        [ordered]@{ workflow = 'connectors-release.yml'; job = "Connectors ($rid)"; name = "connectors-$Version-$rid"; stage = 'connectors'; rid = $rid }
    }
}

function Get-PublicationJobs {
    param([long]$RunId, [int]$Attempt)
    $page = Get-PublicationApi "actions/runs/$RunId/attempts/$Attempt/jobs?per_page=100"
    if ($page.total_count -ne $page.jobs.Count -or $page.total_count -notin (1..100)) { throw 'Missing or incomplete attempt jobs.' }
    foreach ($job in $page.jobs) {
        if ($job.run_id -ne $RunId -or $job.run_attempt -ne $Attempt -or $job.id -le 0) { throw 'Attempt-specific job identity conflict.' }
        $job
    }
}

function Get-PublicationUploadBinding {
    param($Job, $Group)
    # The artifact API has no attempt field. The successful step name is recorded by
    # the runner using outputs of the upload step in the same tag-push job.
    $markers = @($Job.steps | Where-Object name -CLike 'SonnetDB artifact v1 *')
    if ($markers.Count -ne 1 -or $markers[0].status -cne 'completed' -or $markers[0].conclusion -cne 'success' -or
        $markers[0].name -cnotmatch '\ASonnetDB artifact v1 ([1-9][0-9]{0,18}) (?:sha256:)?([0-9a-f]{64})\z') {
        throw "Missing or ambiguous upload provenance in $($Group.job)."
    }
    $id = [long]$Matches[1]
    $digest = $Matches[2]
    foreach ($step in Get-RequiredReleaseSteps $Group.job) {
        $contracts = @($Job.steps | Where-Object name -CEQ $step)
        if ($contracts.Count -ne 1 -or $contracts[0].conclusion -cne 'success') { throw "Unsuccessful source contract step $step." }
    }
    return [ordered]@{ id = $id; jobId = $Job.id; name = $Group.name; sha256 = $digest }
}

function Get-PublicationSource {
    param($Target, [string]$Workflow, [long]$RunId)
    $run = Get-PublicationApi "actions/runs/$RunId"
    if ($run.id -ne $RunId -or $run.run_attempt -lt 1 -or $run.conclusion -cnotin @('success','failure','cancelled') -or
        $run.head_repository.full_name -cne $Target.repository) { throw 'Source run identity or terminal state conflict.' }
    $jobs = @(Get-PublicationJobs $RunId $run.run_attempt)
    Assert-TaggedPublicationSource -Run $run -Jobs $jobs -Repository $Target.repository -Tag $Target.tag -CommitSha $Target.commitSha -Workflow $Workflow
    $bindings = foreach ($group in Get-PublicationGroups $Target.version | Where-Object workflow -CEQ $Workflow) {
        $job = @($jobs | Where-Object name -CEQ $group.job)[0]
        Get-PublicationUploadBinding $job $group
    }
    return [pscustomobject]@{ run = $run; jobs = $jobs; bindings = @($bindings) }
}

function Assert-PublicationAttempts {
    param($Manifest)
    foreach ($source in $Manifest.sources) {
        $run = Get-PublicationApi "actions/runs/$($source.runId)"
        if ($run.id -ne $source.runId -or $run.run_attempt -ne $source.runAttempt -or $run.status -cne 'completed' -or
            $run.event -cne 'push' -or $run.head_branch -cne $Manifest.tag -or $run.head_sha -cne $Manifest.commitSha -or
            $run.repository.full_name -cne $Manifest.repository -or $run.path -cne ".github/workflows/$($source.workflow)") {
            throw 'Approved tag-push run or attempt changed.'
        }
    }
}

function Receive-PublicationArtifact {
    param($Target, $Source, $Binding, [string]$Root)
    $bundle = $Binding.name -cin @("release-$($Target.version)-linux-x64", "release-$($Target.version)-win-x64")
    $limit = if ($bundle) { 3GB } else { 256MB }
    $artifact = Get-PublicationApi "actions/artifacts/$($Binding.id)"
    if ($artifact.id -ne $Binding.id -or $artifact.expired -ne $false -or $artifact.name -cne $Binding.name -or
        $artifact.digest -cne "sha256:$($Binding.sha256)" -or $artifact.workflow_run.id -ne $Source.run.id -or
        $artifact.workflow_run.head_sha -cne $Target.commitSha -or $artifact.size_in_bytes -le 0 -or $artifact.size_in_bytes -gt $limit) {
        throw 'Artifact ID, name, digest, origin or retention conflict.'
    }
    $archive = Join-Path $Root "$($Binding.id).zip"
    $response = Invoke-PublicationRequest -Uri "https://api.github.com/repos/$($Target.repository)/actions/artifacts/$($Binding.id)/zip" `
        -Destination $archive -MaxBytes $artifact.size_in_bytes -TimeoutSeconds 180
    if ($response.code -ne 200 -or (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant() -cne $Binding.sha256) {
        throw 'Artifact download does not match the attempt upload digest.'
    }
    $inventory = Get-PublicationArchiveInventory -Path $archive -TagPushBundle:$bundle -TimeoutSeconds 90
    if ($inventory.entries.Count -lt 1 -or $inventory.entries.Count -gt 64) { throw 'Unexpected publication artifact file count.' }
    $Binding.files = @(foreach ($entry in $inventory.entries | Sort-Object path -CaseSensitive -Culture 'en-US') {
        if ($entry.path -cnotmatch '\A(?:(?:bundles|installers)/(?:win-x64|linux-x64)/)?([A-Za-z0-9][A-Za-z0-9._+-]{0,199})\z') {
            throw 'Unexpected artifact directory structure.'
        }
        [ordered]@{ path = $entry.path; bytes = $entry.bytes; sha256 = $entry.sha256; assetName = $Matches[1] }
    })
    return [pscustomobject]@{ metadata = $artifact; download = @{ artifactId = $Binding.id; archivePath = $archive } }
}

function Expand-PublicationGroup {
    param([object[]]$Uploads, [string]$Directory)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $zip = [IO.Compression.ZipFile]::OpenRead($Uploads[0].archivePath)
    try {
        foreach ($item in $Uploads) {
            Assert-PublicationBudget $clock 90 ([Threading.CancellationToken]::None)
            Assert-PublicationRelativePath $item.entryPath
            $path = Join-Path $Directory $item.entryPath
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $entry = $zip.GetEntry($item.entryPath)
            if ($entry.Length -ne $item.bytes -or $entry.Name -cne $item.name) { throw 'Approved entry changed.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $false)
            if ((Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $item.sha256) { throw 'Staged bytes changed.' }
            $item | Add-Member -NotePropertyName path -NotePropertyValue $path
        }
    }
    finally { $zip.Dispose() }
}

function Test-PublicationInventory {
    param($Target, $Group, [object[]]$Uploads, [string]$Directory, [string]$PolicyRoot)
    $options = @{ Stage = $Group.stage; Version = $Target.version; ArtifactRoot = $Directory; PassThru = $true }
    if ($Group.rid) { $options.Rid = $Group.rid }
    $files = @(& (Join-Path $PolicyRoot 'eng/verify-release-artifacts.ps1') @options)
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $files) {
        $full = Assert-PublicationContainedFile $Directory $file
        if (-not $paths.Add($full)) { throw 'Duplicate verifier output.' }
    }
    if ($paths.Count -ne $Uploads.Count -or @($Uploads | Where-Object { -not $paths.Contains($_.path) }).Count) {
        throw "Verifier and approved file set differ for $($Group.name)."
    }
}

function Get-PublicationCandidate {
    param($Target, [string]$Root, [string]$MainRoot, [string]$FrozenRoot)
    $sources = @(
        Get-PublicationSource $Target 'publish.yml' $Target.publishRun
        Get-PublicationSource $Target 'connectors-release.yml' $Target.connectorsRun
    )
    $received = [Collections.Generic.List[object]]::new()
    $manifest = [ordered]@{ schemaVersion = 1; repository = $Target.repository; tag = $Target.tag; commitSha = $Target.commitSha; sources = @() }
    foreach ($source in $sources) {
        foreach ($binding in $source.bindings) { $received.Add((Receive-PublicationArtifact $Target $source $binding $Root)) }
        $manifest.sources += [ordered]@{ runId = $source.run.id; runAttempt = $source.run.run_attempt;
            workflow = $source.run.path.Split('/')[-1]; artifacts = $source.bindings }
    }
    $plan = Assert-TaggedPublicationArtifactSet -Manifest $manifest -Sources $sources -Artifacts $received.metadata `
        -Downloads $received.download -ArtifactRoot $Root -TagPush -TimeoutSeconds 540
    $packages = [Collections.Generic.List[object]]::new()
    foreach ($group in Get-PublicationGroups $Target.version) {
        $artifact = @($received.metadata | Where-Object name -CEQ $group.name)
        if ($artifact.Count -ne 1) { throw 'Required source artifact missing or duplicated.' }
        $items = @($plan.uploads | Where-Object artifactId -EQ $artifact[0].id)
        $directory = Join-Path $Root $group.name
        Expand-PublicationGroup $items $directory
        Test-PublicationInventory $Target $group $items $directory $MainRoot
        if ($FrozenRoot) { Test-PublicationInventory $Target $group $items $directory $FrozenRoot }
        if ($group.stage -ceq 'nuget') {
            $suffix = ".$($Target.version).nupkg"
            foreach ($item in $items) {
                if (-not $item.name.EndsWith($suffix, [StringComparison]::Ordinal)) { continue }
                $id = $item.name.Substring(0, $item.name.Length - $suffix.Length)
                $identity = Get-TaggedNuGetPayloadIdentity $item.path $id $Target.version $Target.commitSha
                if ($identity.fileSha256 -cne $item.sha256) { throw 'NuGet candidate bytes changed after verification.' }
                $packages.Add([pscustomobject]@{ identity = $identity; file = $item })
            }
        }
    }
    Assert-PublicationAttempts $manifest
    return [pscustomobject]@{ manifest = $manifest; packages = $packages.ToArray(); assets = $plan.uploads }
}

function Invoke-PublicationReadiness {
    param($Target, $Candidate, [string]$PolicyRoot, [ValidateSet('current-main','frozen-tag')][string]$Source, [string]$ReportRoot)
    $expected = if ($Source -ceq 'current-main') { $Target.currentMainCommit } else { $Target.commitSha }
    $head = & git -C $PolicyRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cne $expected) { throw "Wrong $Source policy checkout." }
    $reportPath = Join-Path $ReportRoot "$Source/readiness.json"
    if (Test-Path -LiteralPath $reportPath) { throw 'Readiness reports must be fresh.' }
    $null = & (Join-Path $PolicyRoot 'eng/verify-release-readiness.ps1') -Repository $Target.repository -CommitSha $Target.commitSha `
        -Version $Target.version -OutputPath $reportPath -Token $env:GITHUB_TOKEN
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    $required = @(Get-ReleaseWorkflowPolicy -Version $Target.version)
    if ($report.schemaVersion -ne 1 -or $report.issues.Count -or $report.workflows.Count -ne $required.Count -or
        @($report.workflows | Where-Object { $_.ready -isnot [bool] -or -not $_.ready -or $_.runId -le 0 }).Count) {
        throw "Incomplete $Source verification."
    }
    foreach ($policy in $required) {
        if (@($report.workflows | Where-Object workflow -CEQ $policy.File).Count -ne 1) {
            throw "Missing or ambiguous $Source gate $($policy.File)."
        }
    }
    return [ordered]@{ status = $report.status; repository = $report.repository; commitSha = $report.commitSha; version = $report.version;
        source = $report.source; policyRevision = $report.policyRevision; policySource = $Source; policyCommit = $head;
        packageIds = @($Candidate.packages.identity.id); workflows = @($report.workflows | Sort-Object workflow -Culture 'en-US' | Select-Object workflow, runId) }
}
