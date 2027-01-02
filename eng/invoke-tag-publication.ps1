#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Review','Apply','Verify')][string]$Mode,
    [Parameter(Mandatory)][ValidateLength(2,80)]
    [ValidatePattern('\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?\z')][string]$Tag,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$SourceSha,
    [Parameter(Mandatory)][ValidateRange(1,[long]::MaxValue)][long]$PublishRun,
    [Parameter(Mandatory)][ValidateRange(1,[long]::MaxValue)][long]$ConnectorsRun,
    [string]$ApprovedPlanSha256, [string]$FrozenRoot, [string]$PlanPath = 'artifacts/recovery/plan.json'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'tag-publication-source.ps1')
. (Join-Path $PSScriptRoot 'tag-publication-state.ps1')
. (Join-Path $PSScriptRoot 'tag-publication-writer.ps1')

if ($env:GITHUB_REPOSITORY -cne 'IoTSharp/SonnetDB' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REF -cne 'refs/heads/main' -or $env:GITHUB_SHA -cnotmatch '\A[0-9a-f]{40}\z' -or
    $env:GITHUB_RUN_ATTEMPT -cne '1' -or $env:GITHUB_WORKFLOW_REF -cne 'IoTSharp/SonnetDB/.github/workflows/resume-tag-publication.yml@refs/heads/main') {
    throw 'Recovery requires a fresh manual run of the main workflow.'
}
if ($Tag[0] -cne 'v' -or $PublishRun -eq $ConnectorsRun -or $SourceSha -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Invalid source coordinates.' }
if (($Mode -ne 'Review' -or $ApprovedPlanSha256) -and $ApprovedPlanSha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw 'An independent lowercase SHA-256 approval is required.' }
$mainRoot = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$head = & git -C $mainRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $env:GITHUB_SHA) { throw 'Wrong recovery policy checkout.' }
if ($Mode -eq 'Apply') { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value 'journal=not-started' }
$ref = Get-PublicationRef $Tag -Anonymous:($Mode -eq 'Verify')
if ($ref.commitSha -cne $SourceSha) { throw 'The frozen source does not match the tag.' }
$target = [ordered]@{ repository = $env:GITHUB_REPOSITORY; tag = $Tag; version = $Tag.Substring(1); tagObject = $ref.tagObject;
    commitSha = $SourceSha; currentMainCommit = $head; publishRun = $PublishRun; connectorsRun = $ConnectorsRun }
$null = Assert-PublicationRef $target -Public:($Mode -eq 'Verify')
$planFile = [IO.Path]::GetFullPath($PlanPath)
$reportRoot = [IO.Path]::GetDirectoryName($planFile)
$root = Join-Path $env:RUNNER_TEMP ('sonnetdb-recovery-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
try {
    if ($Mode -eq 'Review') {
        if (-not $FrozenRoot -or (Test-Path -LiteralPath $planFile)) { throw 'Review requires a frozen checkout and a fresh output.' }
        $FrozenRoot = (Get-Item -LiteralPath $FrozenRoot).FullName
        $frozenHead = & git -C $FrozenRoot rev-parse HEAD
        if ($LASTEXITCODE -ne 0 -or $frozenHead -cne $SourceSha) { throw 'Wrong frozen verifier checkout.' }
    }
    else {
        if ($FrozenRoot -or (Get-FileHash -LiteralPath $planFile).Hash.ToLowerInvariant() -cne $ApprovedPlanSha256) { throw 'Recovery plan approval mismatch.' }
        $approved = Read-TaggedPublicationManifest -Path $planFile -ExpectedSha256 $ApprovedPlanSha256
        if ($approved.schemaVersion -ne 2 -or (Get-PublicationDigest $approved.target) -cne (Get-PublicationDigest $target)) { throw 'Approved target changed.' }
    }
    # Apply re-downloads the six bound IDs. Only Review runs frozen code.
    # Verify uses the approved hashes and anonymous endpoints exclusively.
    $candidate = if ($Mode -eq 'Verify') { Get-PublicationReadbackCandidate $approved }
    else { Get-PublicationCandidate $target $root $mainRoot $FrozenRoot }
    if ($Mode -eq 'Review') {
        $current = Invoke-PublicationReadiness $target $candidate $mainRoot 'current-main' $reportRoot
        $frozen = Invoke-PublicationReadiness $target $candidate $FrozenRoot 'frozen-tag' $reportRoot
    }
    else {
        if ($Mode -eq 'Apply' -and (Get-PublicationDigest $approved.manifest) -cne (Get-PublicationDigest $candidate.manifest)) { throw 'Source run, attempt, artifact or file manifest changed.' }
        $current = $approved.currentReadiness
        $frozen = $approved.frozenReadiness
    }
    $null = Assert-TaggedPublicationPolicyBoundary $current $frozen $target.repository $SourceSha $target.version $head
    if ((Get-PublicationDigest $current.workflows) -cne (Get-PublicationDigest $frozen.workflows)) {
        throw 'Current and frozen gates observed different candidate runs. Review again.'
    }
    if ($Mode -eq 'Verify') {
        if ($env:RELEASE_ID -cnotmatch '\A[1-9][0-9]{0,18}\z') { throw 'Missing release identity.' }
        $null = Assert-PublicationRef $target -Public
        $observed = Get-PublicationState $target $candidate $root -Public -ReleaseId ([long]$env:RELEASE_ID)
        if (@(Get-PublicationOperations $candidate $observed | Where-Object missing).Count -or
            (Get-PublicationDigest $observed.release) -cne $env:RELEASE_DIGEST) { throw 'Public readback differs from authenticated recovery.' }
        $observed | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $reportRoot 'public.json') -Encoding utf8
        & (Join-Path $PSScriptRoot 'verify-package-consumers.ps1') -Version $target.version -PackageSource $root `
            -FromNuGetOrg -OutputRoot (Join-Path $reportRoot 'consumers')
        $null = Assert-PublicationRef $target -Public
        return
    }
    $state = Get-PublicationState $target $candidate $root
    $null = Assert-PublicationRef $target
    if ($Mode -eq 'Review') {
        $operations = @(Get-PublicationOperations $candidate $state)
        Assert-PublicationHistory $target $candidate $state $operations
        $plan = [ordered]@{ schemaVersion = 2; target = $target; manifest = $candidate.manifest;
            currentReadiness = $current; frozenReadiness = $frozen; state = $state }
        [IO.File]::WriteAllText($planFile, ($plan | ConvertTo-Json -Depth 32), [Text.UTF8Encoding]::new($false))
        $hash = (Get-FileHash -LiteralPath $planFile).Hash.ToLowerInvariant()
        $missing = @($operations | Where-Object missing).Count
        Write-Host "Review plan SHA-256 $hash. Missing operations $missing."
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "Review plan SHA-256 ``$hash``. Missing operations $missing. Inspect plan.json before authorizing a new run."
        if ($ApprovedPlanSha256 -and $ApprovedPlanSha256 -cne $hash) { throw 'Approved plan changed. Review the new evidence before proceeding.' }
        return
    }
    if ((Get-PublicationDigest $approved.state) -cne (Get-PublicationDigest $state)) { throw 'Remote results changed after approval. Review again.' }
    $final = Invoke-PublicationRecovery $target $candidate $state $root
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "release_id=$($final.id)"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "release_digest=$(Get-PublicationDigest $final)"
}
finally {
    $directory = Get-Item -LiteralPath $root -Force
    if ($directory.Parent.FullName -cne [IO.Path]::TrimEndingDirectorySeparator((Get-Item -LiteralPath $env:RUNNER_TEMP).FullName) -or
        $directory.Name -cnotmatch '\Asonnetdb-recovery-[a-f0-9]{32}\z' -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to remove an unowned recovery directory.'
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}
