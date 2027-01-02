#requires -Version 7.2
Set-StrictMode -Version Latest

function Get-PublicationDigest {
    param($Value)
    $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Value -Depth 32 -Compress))
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

# The public verifier needs only approved identity, payload and asset digests.
# It cannot obtain a local upload path or invoke a publisher from this projection.
function Get-PublicationReadbackCandidate {
    param($Plan)
    $target = $Plan.target
    $manifest = $Plan.manifest
    if ($manifest.repository -cne $target.repository -or $manifest.tag -cne $target.tag -or
        $manifest.commitSha -cne $target.commitSha -or $manifest.sources.Count -ne 2) { throw 'Invalid readback manifest.' }
    $assets = @(foreach ($source in $manifest.sources) {
        foreach ($artifact in $source.artifacts) {
            foreach ($entry in $artifact.files) {
                Assert-PublicationAssetName $entry.assetName
                [pscustomobject]@{ name = $entry.assetName; sha256 = $entry.sha256; bytes = $entry.bytes }
            }
        }
    })
    $packages = @(foreach ($package in $Plan.state.packages) {
        $name = "$($package.id).$($target.version).nupkg"
        if ($package.id -cnotin $Plan.currentReadiness.packageIds -or @($assets | Where-Object name -CEQ $name).Count -ne 1) {
            throw 'Public package is outside the approved inventory.'
        }
        [pscustomobject]@{ identity = @{ id = $package.id; version = $target.version; commitSha = $target.commitSha;
                payloadSha256 = $package.payloadSha256 }; file = @{ name = $name } }
    })
    if ($packages.Count -ne $Plan.currentReadiness.packageIds.Count -or $assets.Count -ne (2 * $packages.Count + 32)) {
        throw 'Incomplete public verification inventory.'
    }
    return [pscustomobject]@{ packages = $packages; assets = $assets }
}

function Get-PublicationPackageState {
    param($Package, [string]$Root, [switch]$KeepPublicCopy)
    $candidate = $Package.identity
    $id = $candidate.id.ToLowerInvariant()
    $version = $candidate.version.ToLowerInvariant()
    $base = "https://api.nuget.org/v3-flatcontainer/$id"
    $name = if ($KeepPublicCopy) { $Package.file.name } else { [Guid]::NewGuid().ToString('N') + '.nupkg' }
    Assert-PublicationAssetName $name
    $path = Join-Path $Root $name
    if (Test-Path -LiteralPath $path) { throw 'Public package evidence must be fresh.' }
    try {
        $response = Invoke-PublicationRequest -Uri "$base/$version/$id.$version.nupkg" -Anonymous -Destination $path -MaxBytes 268435456 -TimeoutSeconds 90
        $published = $null
        $missing = $false
        if ($response.code -eq 404 -or $KeepPublicCopy) {
            $index = Invoke-PublicationRequest -Uri "$base/index.json" -Anonymous
            if ($index.code -ne 200 -or $index.value.versions -isnot [array] -or $index.value.versions.Count -eq 0) {
                throw "NuGet index unavailable for $id."
            }
            $missing = $version -notin $index.value.versions
            if (($response.code -eq 404) -ne $missing) { throw "NuGet index and content disagree for $id." }
        }
        if ($response.code -eq 200) {
            $published = Get-TaggedNuGetPayloadIdentity $path $candidate.id $candidate.version $candidate.commitSha
        }
        $read = Get-TaggedPublicationReadState -StatusCode $response.code -AuthoritativeNotFound:$missing
        $state = Compare-TaggedNuGetPublication $candidate $read $published
        if ($state -cnotin @('ALREADY_PRESENT_SAME_PAYLOAD','MISSING_CONFIRMED')) { throw "Unsafe NuGet state for $id ($state)." }
        return [ordered]@{ id = $candidate.id; payloadSha256 = $candidate.payloadSha256; state = $state;
            publicSha256 = if ($null -ne $published) { $published.fileSha256 } else { $null } }
    }
    finally {
        if (-not $KeepPublicCopy -and (Test-Path -LiteralPath $path)) {
            $owned = Assert-PublicationContainedFile $Root $path
            Remove-Item -LiteralPath $owned
        }
    }
}

function Find-PublicationRelease {
    param($Target, [switch]$Public)
    $lookup = Invoke-PublicationRequest -Uri "https://api.github.com/repos/$($Target.repository)/releases/tags/$($Target.tag)" -Anonymous:$Public
    if ($lookup.code -eq 200) {
        if ($null -eq $lookup.value -or $lookup.value.tag_name -cne $Target.tag) { throw 'Invalid release lookup response.' }
        return $lookup.value
    }
    if ($lookup.code -ne 404 -or $Public) { throw "Release lookup failed ($(Get-TaggedPublicationReadState $lookup.code))." }
    # A by-tag 404 alone does not exclude drafts. Require an authenticated, complete list.
    $found = @()
    for ($page = 1; $page -le 5; $page++) {
        $list = Get-PublicationApi "releases?per_page=100&page=$page"
        if ($list -isnot [array] -or $list.Count -gt 100) { throw 'Invalid releases page.' }
        $found += @($list | Where-Object tag_name -CEQ $Target.tag)
        if ($found.Count -gt 1) { throw 'Ambiguous release for this tag.' }
        if ($list.Count -lt 100) {
            if ($found.Count -eq 1) { return $found[0] }
            return $null
        }
    }
    throw 'Cannot prove release absence from a partial listing.'
}

function Get-PublicationReleaseState {
    param($Target, $Candidate, [long]$ReleaseId = 0, [switch]$Public)
    $release = if ($ReleaseId -and -not $Public) { Get-PublicationApi "releases/$ReleaseId" } else { Find-PublicationRelease $Target -Public:$Public }
    if ($null -eq $release) {
        if ($ReleaseId -ne 0 -or $Public) { throw 'Previously observed release disappeared.' }
        return [ordered]@{ id = 0; draft = $true; assets = @() }
    }
    if ($release.id -le 0 -or ($ReleaseId -and $release.id -ne $ReleaseId) -or $release.tag_name -cne $Target.tag -or
        $release.draft -isnot [bool] -or $release.prerelease -isnot [bool] -or ($Public -and $release.draft) -or
        (-not $release.draft -and $release.prerelease -ne $Target.version.Contains('-'))) { throw 'Release identity or publication state conflict.' }
    $assets = Get-PublicationApi "releases/$($release.id)/assets?per_page=100" -Anonymous:$Public
    if ($assets -isnot [array] -or $assets.Count -ge 100) { throw 'Incomplete release asset inventory.' }
    $checked = Compare-TaggedReleaseAssets -ReadState FOUND -Tag $Target.tag -ExpectedReleaseId $release.id `
        -ExpectedAssets $Candidate.assets -Release $release -ExistingAssets $assets
    return [ordered]@{ id = $release.id; draft = $release.draft; assets = $checked.assets }
}

function Get-PublicationState {
    param($Target, $Candidate, [string]$Root, [switch]$Public, [long]$ReleaseId = 0)
    $packages = @(foreach ($package in $Candidate.packages) { Get-PublicationPackageState $package $Root -KeepPublicCopy:$Public })
    $release = Get-PublicationReleaseState $Target $Candidate $ReleaseId -Public:$Public
    return [ordered]@{ packages = $packages; release = $release }
}

function Get-PublicationOperations {
    param($Candidate, $State)
    # Stable order is also the index of every request in the durable run receipt.
    foreach ($package in $Candidate.packages) {
        $observed = @($State.packages | Where-Object id -CEQ $package.identity.id)
        if ($observed.Count -ne 1) { throw 'Missing package observation.' }
        [pscustomobject]@{ kind = 'nuget'; item = $package; missing = $observed[0].state -ceq 'MISSING_CONFIRMED' }
    }
    [pscustomobject]@{ kind = 'create'; item = $null; missing = $State.release.id -eq 0 }
    foreach ($asset in $Candidate.assets) {
        $observed = @($State.release.assets | Where-Object name -CEQ $asset.name)
        if ($State.release.id -and $observed.Count -ne 1) { throw 'Missing asset observation.' }
        [pscustomobject]@{ kind = 'asset'; item = $asset; missing = -not $State.release.id -or $observed[0].state -ceq 'MISSING_CONFIRMED' }
    }
    [pscustomobject]@{ kind = 'publish'; item = $null; missing = $State.release.draft }
}

function Assert-PublicationHistory {
    param($Target, $Candidate, $State, [object[]]$Operations)
    $digest = Get-PublicationDigest $Candidate.manifest
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $seen = 0
    for ($page = 1; $page -le 10; $page++) {
        Assert-PublicationBudget $clock 180 ([Threading.CancellationToken]::None)
        $runs = Get-PublicationApi "actions/workflows/resume-tag-publication.yml/runs?branch=main&event=workflow_dispatch&per_page=100&page=$page"
        if ($runs.total_count -gt 1000 -or $runs.workflow_runs.Count -gt 100) { throw 'Incomplete recovery history.' }
        foreach ($run in $runs.workflow_runs) {
            if ($run.display_title -cne "Recover $($Target.tag)" -or [string]$run.id -ceq $env:GITHUB_RUN_ID) { continue }
            Assert-PublicationBudget $clock 180 ([Threading.CancellationToken]::None)
            if (++$seen -gt 32 -or $run.status -cne 'completed' -or $run.run_attempt -ne 1) { throw 'Unresolved or excessive previous recovery attempts.' }
            $jobs = @(Get-PublicationJobs $run.id 1 | Where-Object name -CEQ 'Apply approved recovery')
            if ($jobs.Count -eq 0 -or ($jobs.Count -eq 1 -and $jobs[0].conclusion -ceq 'skipped')) { continue }
            if ($jobs.Count -ne 1) { throw 'Ambiguous prior recovery job.' }
            $receipts = @($jobs[0].steps | Where-Object name -CLike 'SonnetDB journal v1 *')
            if ($receipts.Count -eq 1 -and $receipts[0].conclusion -ceq 'success' -and
                $receipts[0].name -ceq 'SonnetDB journal v1 not-started') { continue }
            if ($receipts.Count -ne 1 -or $receipts[0].conclusion -cne 'success' -or
                $receipts[0].name -cnotmatch '\ASonnetDB journal v1 ([0-9a-f]{64}) ([0-9]{1,19}) ([01]{1,96})\z') {
                throw 'UNKNOWN_WRITE_PENDING: prior recovery receipt unavailable.'
            }
            $bits = $Matches[3]
            if ($Matches[1] -cne $digest -or ([long]$Matches[2] -ne 0 -and [long]$Matches[2] -ne $State.release.id) -or $bits.Length -ne $Operations.Count) {
                throw 'Previous recovery manifest or release ID changed.'
            }
            for ($i = 0; $i -lt $Operations.Count; $i++) {
                if ($bits[$i] -eq '1' -and $Operations[$i].missing) { throw "UNKNOWN_WRITE_PENDING: run $($run.id), operation $i. Refusing replay." }
            }
        }
        if ($runs.workflow_runs.Count -lt 100 -or $page * 100 -eq $runs.total_count) {
            if (($page - 1) * 100 + $runs.workflow_runs.Count -ne $runs.total_count) { throw 'Truncated recovery history.' }
            return
        }
    }
    throw 'Recovery history pagination limit reached.'
}
