[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string]$Repository = 'IoTSharp/SonnetDB',
    [Parameter(Mandatory)]
    [ValidatePattern('^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$')]
    [string]$Tag,
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$')]
    [string]$Version,
    [ValidateRange(1, 180)]
    [int]$DiscoveryTimeoutMinutes = 10,
    [switch]$Resume,
    [switch]$ReuseSuccessfulPreflight,
    [Alias('OfflineEvidencePath', 'PublicationEvidencePath')]
    [string]$RecoveryEvidencePath,
    [ValidatePattern('\A[0-9a-f]{64}\z')][string]$ApprovedPlanSha256,
    [Alias('NoExternalWrites', 'DryRun')]
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script:GitHubCliPath = $null
. (Join-Path $PSScriptRoot 'tag-publication-reconciliation.ps1')

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $Tag.Substring(1)
}
if ($Tag -cne "v$Version") {
    throw "Tag '$Tag' and version '$Version' do not identify the same release."
}

function Read-RecoveryEvidence {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)

    $file = Get-Item -LiteralPath $Path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        $file.Length -le 0 -or $file.Length -gt 2097152) {
        throw 'Recovery evidence must be a regular UTF-8 JSON file no larger than 2 MiB.'
    }

    try {
        $bytes = [IO.File]::ReadAllBytes($file.FullName)
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
        return ($text.TrimStart([char]0xfeff) | ConvertFrom-Json -AsHashtable -Depth 32)
    }
    catch {
        throw "Recovery evidence is not valid strict UTF-8 JSON: $($_.Exception.Message)"
    }
}

function Resolve-RecoveryEvidencePath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$EvidenceFile,
        [Parameter(Mandatory)][string]$Path,
        [switch]$Directory
    )

    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Recovery evidence path is empty.' }
    $base = (Get-Item -LiteralPath $EvidenceFile -Force).Directory.FullName
    $candidate = if ([IO.Path]::IsPathRooted($Path)) { $Path } else { Join-Path $base $Path }
    $full = [IO.Path]::GetFullPath($candidate)
    $item = Get-Item -LiteralPath $full -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        ($Directory -and -not $item.PSIsContainer) -or (-not $Directory -and $item.PSIsContainer)) {
        throw "Recovery evidence path has an invalid type or reparse point: $Path"
    }
    return $item.FullName
}

function Assert-RecoveryOfflineEvidence {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$ExpectedRepository,
        [Parameter(Mandatory)][string]$ExpectedTag,
        [Parameter(Mandatory)][string]$ExpectedVersion,
        [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedCommitSha
    )

    $evidenceFile = (Get-Item -LiteralPath $Path -Force).FullName
    $evidence = Read-RecoveryEvidence -Path $evidenceFile
    if ((Get-PublicationProperty $evidence 'schemaVersion') -ne 1) { throw 'Recovery evidence schemaVersion must be 1.' }
    if ((Get-PublicationProperty $evidence 'repository') -cne $ExpectedRepository -or
        (Get-PublicationProperty $evidence 'tag') -cne $ExpectedTag -or
        (Get-PublicationProperty $evidence 'version') -cne $ExpectedVersion -or
        (Get-PublicationProperty $evidence 'commitSha') -cne $ExpectedCommitSha) {
        throw 'Recovery evidence identity does not match the resolved repository, tag, version and commit.'
    }

    $manifestSpec = Get-PublicationProperty $evidence 'manifest'
    $manifestPath = Resolve-RecoveryEvidencePath -EvidenceFile $evidenceFile -Path ([string](Get-PublicationProperty $manifestSpec 'path'))
    $manifestSha256 = [string](Get-PublicationProperty $manifestSpec 'sha256')
    if ($manifestSha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Recovery evidence manifest SHA-256 is invalid.' }
    $manifest = Read-TaggedPublicationManifest -Path $manifestPath -ExpectedSha256 $manifestSha256
    if ($manifest.repository -cne $ExpectedRepository -or $manifest.tag -cne $ExpectedTag -or
        $manifest.commitSha -cne $ExpectedCommitSha) { throw 'Approved manifest identity does not match the recovery target.' }

    $artifactRoot = Resolve-RecoveryEvidencePath -EvidenceFile $evidenceFile -Path ([string](Get-PublicationProperty $evidence 'artifactRoot')) -Directory
    $downloads = @((Get-PublicationProperty $evidence 'downloads'))
    foreach ($download in $downloads) {
        $download.archivePath = Resolve-RecoveryEvidencePath -EvidenceFile $evidenceFile -Path ([string](Get-PublicationProperty $download 'archivePath'))
    }
    $artifactPlan = Assert-TaggedPublicationArtifactSet -Manifest $manifest `
        -Sources @((Get-PublicationProperty $evidence 'sources')) `
        -Artifacts @((Get-PublicationProperty $evidence 'artifacts')) `
        -Downloads $downloads `
        -ArtifactRoot $artifactRoot
    if ($artifactPlan.externalWriteAuthorized) { throw 'Offline artifact reconciliation unexpectedly authorized an external write.' }

    $currentMainCommit = [string](Get-PublicationProperty $evidence 'currentMainCommit')
    if ($currentMainCommit -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Current main commit identity is invalid.' }
    $policyState = Assert-TaggedPublicationPolicyBoundary `
        -Current (Get-PublicationProperty $evidence 'currentReadiness') `
        -Frozen (Get-PublicationProperty $evidence 'frozenReadiness') `
        -Repository $ExpectedRepository `
        -CommitSha $ExpectedCommitSha `
        -Version $ExpectedVersion `
        -CurrentMainCommit $currentMainCommit

    $nugetPlans = [Collections.Generic.List[object]]::new()
    $nugetEvidence = @((Get-PublicationProperty $evidence 'nuget'))
    if ($nugetEvidence.Count -lt 1 -or $nugetEvidence.Count -gt 32) { throw 'Recovery evidence must contain between one and 32 NuGet reconciliation records.' }
    foreach ($record in $nugetEvidence) {
        $state = [string](Get-PublicationProperty $record 'readState')
        $candidate = Get-PublicationProperty $record 'candidate'
        $published = Get-PublicationProperty $record 'published' -Optional
        $previousWriteUnknown = [bool](Get-PublicationProperty $record 'previousWriteUnknown' -Optional)
        $decision = Compare-TaggedNuGetPublication -Candidate $candidate -ReadState $state -Published $published `
            -PreviousWriteUnknown:$previousWriteUnknown
        if ($decision -notin @('ALREADY_PRESENT_SAME_PAYLOAD', 'MISSING_CONFIRMED')) {
            throw "NuGet reconciliation is not safe to resume: $decision"
        }
        $nugetPlans.Add([pscustomobject]@{ state = $decision; id = $candidate.id; version = $candidate.version })
    }

    $releaseEvidence = Get-PublicationProperty $evidence 'release'
    $releaseState = [string](Get-PublicationProperty $releaseEvidence 'readState')
    $releasePlan = Compare-TaggedReleaseAssets `
        -ReadState $releaseState `
        -Tag $ExpectedTag `
        -ExpectedReleaseId ([long](Get-PublicationProperty $releaseEvidence 'releaseId')) `
        -ExpectedAssets @((Get-PublicationProperty $releaseEvidence 'expectedAssets')) `
        -Release (Get-PublicationProperty $releaseEvidence 'release') `
        -ExistingAssets @((Get-PublicationProperty $releaseEvidence 'existingAssets')) `
        -PreviousWriteUnknown:([bool](Get-PublicationProperty $releaseEvidence 'previousWriteUnknown' -Optional))
    if ($releasePlan.state -notin @('MISSING_CONFIRMED', 'RECONCILED_REQUIRES_WRITE_FENCE')) {
        throw "Release reconciliation is not safe to resume: $($releasePlan.state)"
    }

    return [pscustomobject]@{
        state = 'OFFLINE_ADMISSION_VERIFIED'
        repository = $ExpectedRepository
        tag = $ExpectedTag
        version = $ExpectedVersion
        commitSha = $ExpectedCommitSha
        currentMainCommit = $currentMainCommit
        policy = $policyState
        artifact = $artifactPlan.state
        nuget = $nugetPlans.ToArray()
        release = $releasePlan
        externalWriteAuthorized = $false
        retryAllowed = $false
    }
}

function Get-RemoteTagCommit {
    param(
        [Parameter(Mandatory)]
        [string]$TargetRepository,
        [Parameter(Mandatory)]
        [string]$TargetTag
    )

    $remote = "https://github.com/$TargetRepository.git"
    $refs = @(& git ls-remote $remote "refs/tags/$TargetTag" "refs/tags/$TargetTag^{}")
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to resolve tag '$TargetTag' from '$TargetRepository'."
    }

    $parsedRefs = @($refs | ForEach-Object {
        $parts = $_ -split "`t", 2
        if ($parts.Count -ne 2) { return }
        [pscustomobject]@{ Sha = $parts[0]; Ref = $parts[1] }
    })
    $peeled = @($parsedRefs | Where-Object Ref -ceq "refs/tags/$TargetTag^{}")
    $direct = @($parsedRefs | Where-Object Ref -ceq "refs/tags/$TargetTag")
    $target = if ($peeled.Count -eq 1) { $peeled[0] } elseif ($direct.Count -eq 1) { $direct[0] } else { $null }
    if ($null -eq $target -or $target.Sha -notmatch '^[0-9a-f]{40}$') {
        throw "Tag '$TargetTag' is missing, ambiguous, or does not resolve to a commit."
    }

    return $target.Sha
}

function Resolve-GitHubCliPath {
    $command = Get-Command gh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $command -and (Test-Path -LiteralPath $command.Source -PathType Leaf)) {
        return $command.Source
    }

    $candidatePaths = [Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $candidatePaths.Add((Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\gh.exe'))
        $candidatePaths.Add((Join-Path $env:LOCALAPPDATA 'Programs\GitHub CLI\gh.exe'))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $candidatePaths.Add((Join-Path $env:ProgramFiles 'GitHub CLI\gh.exe'))
    }
    if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        $candidatePaths.Add((Join-Path ${env:ProgramFiles(x86)} 'GitHub CLI\gh.exe'))
    }

    foreach ($candidate in $candidatePaths) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

function Assert-GitHubCli {
    $script:GitHubCliPath = Resolve-GitHubCliPath
    if ([string]::IsNullOrWhiteSpace($script:GitHubCliPath)) {
        throw 'GitHub CLI (gh) is required for -Resume. Install it and authenticate with repository Actions write access.'
    }

    Write-Host "Using GitHub CLI: $script:GitHubCliPath"
    & $script:GitHubCliPath auth status --hostname github.com
    if ($LASTEXITCODE -ne 0) {
        throw 'GitHub CLI is not authenticated for github.com.'
    }
}

function Get-WorkflowRuns {
    param(
        [Parameter(Mandatory)]
        [string]$Workflow,
        [Parameter(Mandatory)]
        [string]$Event,
        [Parameter(Mandatory)]
        [string]$CommitSha
    )

    $jsonLines = @(& $script:GitHubCliPath run list --repo $Repository --workflow $Workflow --event $Event --commit $CommitSha --limit 100 `
        --json databaseId,headSha,headBranch,displayTitle,status,conclusion,createdAt,url
    )
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to list $Event runs for '$Workflow'."
    }
    $json = [string]::Join("`n", [string[]]$jsonLines)
    if ([string]::IsNullOrWhiteSpace($json)) { return }

    $runs = @($json | ConvertFrom-Json)
    foreach ($run in $runs) {
        if ($run -is [Array]) {
            throw "GitHub CLI returned a nested run collection for '$Workflow'."
        }
        if ($Workflow -ceq 'resume-tag-publication.yml' -and
            ($run.headBranch -cne 'main' -or $run.displayTitle -cne "Recover $Tag")) { continue }
        if ($run.headSha -ceq $CommitSha) {
            Write-Output $run
        }
    }
}

function Get-WorkflowRunCreatedAt {
    param(
        [Parameter(Mandatory)]
        [object]$Run
    )

    if ($Run -is [Array]) {
        throw 'A nested run collection cannot be ordered.'
    }
    $values = @($Run.createdAt)
    if ($values.Count -ne 1 -or [string]::IsNullOrWhiteSpace([string]$values[0])) {
        throw 'A workflow run must have exactly one createdAt timestamp.'
    }
    try {
        return [DateTimeOffset]::Parse(
            [string]$values[0],
            [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind)
    }
    catch {
        throw "Workflow run has an invalid createdAt timestamp: $($values[0])"
    }
}

function Invoke-RecoveryWriteFence {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][scriptblock]$Action
    )

    if ([string]::IsNullOrWhiteSpace($RecoveryEvidencePath)) {
        throw "$Description requires an approved offline evidence bundle. No external action was attempted."
    }
    $result = Invoke-TaggedPublicationWriteFence `
        -Repository $Repository `
        -Tag $Tag `
        -CommitSha $commitSha `
        -VerifyContent {
            if ($ApprovedPlanSha256) {
                $null = Read-TaggedPublicationManifest -Path $RecoveryEvidencePath -ExpectedSha256 $ApprovedPlanSha256
                return $true
            }
            $null = Assert-RecoveryOfflineEvidence `
                -Path $RecoveryEvidencePath `
                -ExpectedRepository $Repository `
                -ExpectedTag $Tag `
                -ExpectedVersion $Version `
                -ExpectedCommitSha $commitSha
            return $true
        } `
        -ResolveRemoteTag {
            param($targetRepository, $targetTag)
            try {
                $observedCommit = Get-RemoteTagCommit -TargetRepository $targetRepository -TargetTag $targetTag
                return @{ readState = 'FOUND'; repository = $targetRepository; tag = $targetTag; commitSha = $observedCommit }
            }
            catch {
                return @{ readState = 'TRANSPORT_ERROR'; repository = $targetRepository; tag = $targetTag; commitSha = '' }
            }
        } `
        -Action $Action -TimeoutSeconds 90
    if ($result.state -cne 'WRITE_RETURNED_REQUIRES_READBACK' -or $result.retryAllowed) {
        throw "$Description did not reach a reconciliable write state: $($result.state)"
    }
    return $result
}

function Start-Preflight {
    param(
        [Parameter(Mandatory)]
        [string]$Workflow,
        [string[]]$Fields = @(),
        [string]$Ref = $Tag,
        [string]$RunCommit = $commitSha
    )

    $knownIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($run in Get-WorkflowRuns -Workflow $Workflow -Event 'workflow_dispatch' -CommitSha $RunCommit) {
        $null = $knownIds.Add([string]$run.databaseId)
    }

    $arguments = @('workflow', 'run', $Workflow, '--repo', $Repository, '--ref', $Ref)
    foreach ($field in $Fields) {
        $arguments += @('--field', $field)
    }
    $null = Invoke-RecoveryWriteFence -Description "Dispatch '$Workflow' preflight" -Action {
        & $script:GitHubCliPath @arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Unable to dispatch '$Workflow' preflight." }
    }

    $deadline = [DateTimeOffset]::UtcNow.AddMinutes($DiscoveryTimeoutMinutes)
    $maxPolls = $DiscoveryTimeoutMinutes * 12
    for ($poll = 0; $poll -lt $maxPolls -and [DateTimeOffset]::UtcNow -lt $deadline; $poll++) {
        $newRuns = @(Get-WorkflowRuns -Workflow $Workflow -Event 'workflow_dispatch' -CommitSha $RunCommit |
            Where-Object { -not $knownIds.Contains([string]$_.databaseId) } |
            Sort-Object @{ Expression = { Get-WorkflowRunCreatedAt -Run $_ }; Descending = $true })
        if ($newRuns.Count -eq 1) {
            return $newRuns[0]
        }
        if ($newRuns.Count -gt 1) {
            throw "More than one new '$Workflow' preflight was discovered. Refusing to select an ambiguous run."
        }
        Start-Sleep -Seconds 5
    }

    throw "Timed out waiting for GitHub to create the '$Workflow' preflight run."
}

function Get-SuccessfulPreflight {
    param(
        [Parameter(Mandatory)]
        [string]$Workflow
    )

    $runs = @(Get-WorkflowRuns -Workflow $Workflow -Event 'workflow_dispatch' -CommitSha $commitSha |
        Sort-Object @{ Expression = { Get-WorkflowRunCreatedAt -Run $_ }; Descending = $true })
    if ($runs.Count -eq 0) {
        throw "No successful '$Workflow' preflight exists for '$commitSha'."
    }

    $run = $runs[0]
    if ($run.status -ne 'completed' -or $run.conclusion -ne 'success') {
        throw "The latest '$Workflow' preflight is not successful: $($run.url)"
    }
    Write-Host "Reusing successful '$Workflow' preflight: $($run.url)"
    return $run
}

function Wait-ForSuccessfulRun {
    param(
        [Parameter(Mandatory)]
        [object]$Run,
        [Parameter(Mandatory)]
        [string]$Description
    )

    $deadline = [DateTimeOffset]::UtcNow.AddMinutes($DiscoveryTimeoutMinutes)
    $maxPolls = [Math]::Max(1, [Math]::Min(2160, $DiscoveryTimeoutMinutes * 12))
    for ($attempt = 1; $attempt -le $maxPolls -and [DateTimeOffset]::UtcNow -lt $deadline; $attempt++) {
        $jsonLines = @(& $script:GitHubCliPath run view $Run.databaseId --repo $Repository --json status,conclusion,url)
        if ($LASTEXITCODE -ne 0) {
            throw "Unable to read $Description status: $($Run.url)"
        }
        try {
            $view = ([string]::Join("`n", [string[]]$jsonLines) | ConvertFrom-Json)
        }
        catch {
            throw "GitHub returned invalid $Description status JSON: $($_.Exception.Message)"
        }
        if ($view -is [Array] -or $null -eq $view -or [string]::IsNullOrWhiteSpace([string]$view.status)) {
            throw "GitHub returned an invalid $Description status response."
        }
        if ([string]$view.status -ceq 'completed') {
            if ([string]$view.conclusion -ceq 'success') { return }
            throw "$Description failed: $($view.url)"
        }
        $remainingSeconds = [int][Math]::Floor(($deadline - [DateTimeOffset]::UtcNow).TotalSeconds)
        if ($remainingSeconds -gt 0) { Start-Sleep -Seconds ([Math]::Min(5, $remainingSeconds)) }
    }
    throw "$Description timed out after $DiscoveryTimeoutMinutes minute(s): $($Run.url)"
}

function Assert-ReleaseReadiness {
    $reportPath = Join-Path $PSScriptRoot "../artifacts/tagged-release-recovery/$Tag-readiness.json"
    $previousToken = $env:GITHUB_TOKEN
    try {
        $token = (& $script:GitHubCliPath auth token).Trim()
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) {
            throw 'Unable to obtain an authenticated GitHub token for release readiness verification.'
        }
        $env:GITHUB_TOKEN = $token
        try {
            & (Join-Path $PSScriptRoot 'verify-release-readiness.ps1') `
                -Repository $Repository `
                -CommitSha $commitSha `
                -Version $Version `
                -Token $token `
                -OutputPath $reportPath
        }
        catch {
            throw "Release readiness verification failed. Inspect '$reportPath'. $($_.Exception.Message)"
        }
        if ($LASTEXITCODE -ne 0) {
            throw "Release readiness verification failed. Inspect '$reportPath'."
        }
    }
    finally {
        $env:GITHUB_TOKEN = $previousToken
    }
}

function Start-PublicationRecovery {
    param([long]$PublishRun, [long]$ConnectorsRun, [string]$MainCommit, [string]$Approval)
    if ($Repository -cne 'IoTSharp/SonnetDB' -or $PublishRun -le 0 -or $ConnectorsRun -le 0 -or
        $PublishRun -eq $ConnectorsRun -or $MainCommit -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Incomplete recovery source coordinates.' }
    $workflow = 'resume-tag-publication.yml'
    $fields = @("tag=$Tag", "source_sha=$commitSha", "publish_run=$PublishRun", "connectors_run=$ConnectorsRun")
    if ($Approval) { $fields += "approved_plan_sha256=$Approval" }
    $run = Start-Preflight -Workflow $workflow -Fields $fields -Ref 'main' -RunCommit $MainCommit
    Wait-ForSuccessfulRun -Run $run -Description 'Tag publication recovery'
    if ($Approval) { Write-Host "Inspect the public readback and consumer receipts at $($run.url)." }
    else { Write-Host "Review only. Inspect plan.json at $($run.url) before independently approving its digest." }
}

if (($Resume -or $Offline) -and [string]::IsNullOrWhiteSpace($RecoveryEvidencePath)) {
    throw 'Resume and offline recovery require an approved -RecoveryEvidencePath. No external action was attempted.'
}
$evidence = if ($RecoveryEvidencePath) { Read-RecoveryEvidence $RecoveryEvidencePath }
$v2 = $null -ne $evidence -and $evidence.schemaVersion -eq 2
$commitSha = if (-not $Offline) { Get-RemoteTagCommit -TargetRepository $Repository -TargetTag $Tag }
elseif ($v2) { $evidence.target.commitSha } else { $evidence.commitSha }
if ($v2) {
    if (-not $ApprovedPlanSha256) { throw 'A v2 recovery plan requires independent -ApprovedPlanSha256.' }
    $approved = Read-TaggedPublicationManifest -Path $RecoveryEvidencePath -ExpectedSha256 $ApprovedPlanSha256
    $target = $approved.target
    if ($target.repository -cne $Repository -or $target.tag -cne $Tag -or $target.version -cne $Version -or
        $target.commitSha -cne $commitSha -or $target.commitSha -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Approved recovery target conflict.' }
    $null = Assert-TaggedPublicationPolicyBoundary $approved.currentReadiness $approved.frozenReadiness $Repository $commitSha $Version $target.currentMainCommit
    if ($Offline -or -not $Resume) {
        return [pscustomobject]@{ state = 'PLAN_DIGEST_VERIFIED'; target = $target; externalWriteAuthorized = $false }
    }
    Assert-GitHubCli
    Start-PublicationRecovery $target.publishRun $target.connectorsRun $target.currentMainCommit $ApprovedPlanSha256
    return
}
if ($ApprovedPlanSha256) { throw 'Only a verified v2 plan can authorize recovery.' }
$plan = [pscustomobject]@{
    Repository = $Repository
    Tag = $Tag
    Version = $Version
    CommitSha = $commitSha
    PreflightWorkflows = @('publish.yml', 'connectors-release.yml', 'docker-publish.yml')
    RecoveryWorkflow = 'resume-tag-publication.yml'
    MutatesTag = $false
    ExternalWriteAuthorized = $false
    OfflineOnly = [bool]$Offline
}

Write-Host "Recovery target $Tag at $commitSha (offline = $Offline)."
Write-Host 'Recovery always reuses this exact tag and commit; it never creates, deletes, or moves tags.'

$offlineAdmission = $null
if (-not [string]::IsNullOrWhiteSpace($RecoveryEvidencePath)) {
    $offlineAdmission = Assert-RecoveryOfflineEvidence `
        -Path $RecoveryEvidencePath `
        -ExpectedRepository $Repository `
        -ExpectedTag $Tag `
        -ExpectedVersion $Version `
        -ExpectedCommitSha $commitSha
    $plan | Add-Member -NotePropertyName OfflineAdmission -NotePropertyValue $offlineAdmission
}

if (-not $Resume) {
    Write-Host 'Plan only. Legacy evidence can dispatch a review. Only a separately approved v2 plan enables publication.'
    $plan
    return
}

if ($Offline) {
    Write-Host 'Offline recovery admission verified. No GitHub CLI, workflow dispatch, rerun, release or NuGet write was attempted.'
    $offlineAdmission
    return
}

$publishSource = @($evidence.sources | Where-Object { $_.run.path -ceq '.github/workflows/publish.yml' })
$connectorSource = @($evidence.sources | Where-Object { $_.run.path -ceq '.github/workflows/connectors-release.yml' })
if ($publishSource.Count -ne 1 -or $connectorSource.Count -ne 1) { throw 'Review requires both original tag-push sources.' }
Assert-GitHubCli
$preflights = if ($ReuseSuccessfulPreflight) {
    @(
        Get-SuccessfulPreflight -Workflow 'publish.yml'
        Get-SuccessfulPreflight -Workflow 'connectors-release.yml'
        Get-SuccessfulPreflight -Workflow 'docker-publish.yml'
    )
}
else {
    @(
        Start-Preflight -Workflow 'publish.yml' -Fields @("version=$Version")
        Start-Preflight -Workflow 'connectors-release.yml' -Fields @("version=$Version")
        Start-Preflight -Workflow 'docker-publish.yml'
    )
}
foreach ($preflight in $preflights) {
    Wait-ForSuccessfulRun -Run $preflight -Description 'Release preflight'
}
Assert-ReleaseReadiness

# The tag-push runs are immutable sources. Never replay their bulk publication jobs.
Start-PublicationRecovery $publishSource[0].run.id $connectorSource[0].run.id $offlineAdmission.currentMainCommit ''
