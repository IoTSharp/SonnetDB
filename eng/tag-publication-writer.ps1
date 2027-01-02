#requires -Version 7.2
Set-StrictMode -Version Latest

function Write-PublicationJournal {
    param($Journal)
    # Persist intent before sending. The always() step exposes the last value on the
    # attempt-specific jobs API, even on a script failure. Missing receipt blocks reuse.
    $receipt = "$($Journal.manifest) $($Journal.releaseId) $(-join $Journal.sent)"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "journal=$receipt" -Encoding utf8
}

function Test-PublicationAction {
    param($Target, $Candidate, $Operation, $Journal, [string]$Root)
    if ($Operation.kind -ceq 'nuget') {
        return (Get-PublicationPackageState $Operation.item $Root).state -ceq 'ALREADY_PRESENT_SAME_PAYLOAD'
    }
    $release = Get-PublicationReleaseState $Target $Candidate $Journal.releaseId
    if ($release.id -eq 0) { return $false }
    if ($Journal.releaseId -eq 0) {
        $Journal.releaseId = $release.id
        Write-PublicationJournal $Journal
    }
    foreach ($asset in $release.assets) {
        if ($asset.id) { $Journal.assetIds[$asset.name] = $asset.id }
    }
    foreach ($asset in $Candidate.assets) {
        if ($Journal.assetIds.ContainsKey($asset.name)) {
            $asset | Add-Member -NotePropertyName assetId -NotePropertyValue $Journal.assetIds[$asset.name] -Force
            if (@($release.assets | Where-Object { $_.name -ceq $asset.name -and $_.id -eq $asset.assetId }).Count -ne 1) {
                throw 'Previously reconciled asset disappeared or changed identity.'
            }
        }
    }
    switch ($Operation.kind) {
        'create' { return $true }
        'asset' { return $Journal.assetIds.ContainsKey($Operation.item.name) }
        'publish' {
            if (@($release.assets | Where-Object state -CNE 'ALREADY_PRESENT_SAME_PAYLOAD').Count) { throw 'Release is incomplete.' }
            return -not $release.draft
        }
        default { throw 'Unsupported recovery operation.' }
    }
}

function Send-PublicationAction {
    param($Target, $Operation, $Journal)
    $api = "https://api.github.com/repos/$($Target.repository)/releases"
    $preview = $Target.version.Contains('-')
    switch ($Operation.kind) {
        'nuget' {
            $response = Invoke-PublicationRequest -Uri 'https://www.nuget.org/api/v2/package' -Method PUT -Upload $Operation.item.file.path -TimeoutSeconds 180
            if ($response.code -notin @(201,202)) { throw "NuGet push returned HTTP $($response.code)." }
        }
        'create' {
            $body = @{ tag_name = $Target.tag; target_commitish = $Target.commitSha; name = "SonnetDB $($Target.version)";
                body = "Release notes: https://github.com/$($Target.repository)/tree/$($Target.commitSha)/docs/releases";
                draft = $true; prerelease = $preview }
            $response = Invoke-PublicationRequest -Uri $api -Method POST -Body $body
            if ($response.code -ne 201 -or $response.value.id -le 0 -or $response.value.tag_name -cne $Target.tag -or
                $response.value.draft -ne $true) { throw 'Unconfirmed draft creation.' }
            $Journal.releaseId = $response.value.id
        }
        'asset' {
            $uri = "https://uploads.github.com/repos/$($Target.repository)/releases/$($Journal.releaseId)/assets?name=$([uri]::EscapeDataString($Operation.item.name))"
            $response = Invoke-PublicationRequest -Uri $uri -Method POST -Upload $Operation.item.path -TimeoutSeconds 180
            if ($response.code -ne 201 -or $response.value.id -le 0 -or $response.value.name -cne $Operation.item.name) { throw 'Unconfirmed upload.' }
            $Operation.item | Add-Member -NotePropertyName assetId -NotePropertyValue $response.value.id -Force
        }
        'publish' {
            $response = Invoke-PublicationRequest -Uri "$api/$($Journal.releaseId)" -Method PATCH `
                -Body @{ draft = $false; prerelease = $preview; make_latest = 'false' }
            if ($response.code -ne 200 -or $response.value.id -ne $Journal.releaseId) { throw 'Unconfirmed draft publication.' }
        }
        default { throw 'Unsupported recovery operation.' }
    }
}

function Invoke-PublicationRecovery {
    param($Target, $Candidate, $State, [string]$Root,
        [ValidateRange(1,20)][int]$ReadbackAttempts = 12, [ValidateRange(1,45)][int]$DelaySeconds = 15,
        [Threading.CancellationToken]$CancellationToken = [Threading.CancellationToken]::None)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $operations = @(Get-PublicationOperations $Candidate $State)
    if ($operations.Count -gt 96) { throw 'Unexpected recovery operation count.' }
    $journal = @{ manifest = Get-PublicationDigest $Candidate.manifest; releaseId = $State.release.id;
        assetIds = @{}; sent = ('0' * $operations.Count).ToCharArray() }
    foreach ($asset in $State.release.assets) {
        if ($asset.id) {
            $journal.assetIds[$asset.name] = $asset.id
            $approved = @($Candidate.assets | Where-Object name -CEQ $asset.name)
            if ($approved.Count -ne 1) { throw 'Existing asset is outside the approved manifest.' }
            $approved[0] | Add-Member -NotePropertyName assetId -NotePropertyValue $asset.id -Force
        }
    }
    Write-PublicationJournal $journal
    Assert-PublicationHistory $Target $Candidate $State $operations
    if (-not $env:NUGET_API_KEY -and @($operations | Where-Object { $_.kind -ceq 'nuget' -and $_.missing }).Count) {
        throw 'A NuGet credential is required for missing packages.'
    }
    for ($index = 0; $index -lt $operations.Count; $index++) {
        Assert-PublicationBudget $clock 3000 $CancellationToken
        $operation = $operations[$index]
        if (-not $operation.missing) { continue }
        Write-Host "Checking operation $index ($($operation.kind))."
        if (Test-PublicationAction $Target $Candidate $operation $journal $Root) { continue }
        $file = switch ($operation.kind) { 'nuget' { $operation.item.file } 'asset' { $operation.item } default { $null } }
        $result = Invoke-TaggedPublicationWriteFence -Repository $Target.repository -Tag $Target.tag -CommitSha $Target.commitSha `
            -TimeoutSeconds 90 -CancellationToken $CancellationToken -VerifyContent {
                if ($null -ne $file) {
                    $path = Assert-PublicationContainedFile $Root $file.path
                    if ((Get-Item -LiteralPath $path).Length -ne $file.bytes -or
                        (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $file.sha256) { throw 'Approved file bytes changed before write.' }
                }
                Assert-PublicationAttempts $Candidate.manifest
                return $true
            } -ResolveRemoteTag { Assert-PublicationRef $Target } -Action {
                $journal.sent[$index] = '1'
                Write-PublicationJournal $journal
                Send-PublicationAction $Target $operation $journal
            }
        # A lost response and a successful response both require a separate GET.
        # Only the reads are polled. No path back to Send-PublicationAction exists here.
        $verified = $false
        $watch = [Diagnostics.Stopwatch]::StartNew()
        for ($poll = 1; $poll -le $ReadbackAttempts -and $watch.Elapsed.TotalSeconds -lt 900; $poll++) {
            Assert-PublicationBudget $clock 3000 $CancellationToken
            if (Test-PublicationAction $Target $Candidate $operation $journal $Root) { $verified = $true; break }
            if ($poll -lt $ReadbackAttempts) {
                Write-Host "Waiting for independent readback of operation $index ($poll/$ReadbackAttempts, $($result.state))."
                if ($CancellationToken.WaitHandle.WaitOne($DelaySeconds * 1000)) { $CancellationToken.ThrowIfCancellationRequested() }
            }
        }
        if (-not $verified) { throw "UNKNOWN_WRITE_PENDING: operation $index ($($operation.kind))." }
        Write-PublicationJournal $journal
    }
    $null = Assert-PublicationRef $Target
    $final = Get-PublicationReleaseState $Target $Candidate $journal.releaseId
    if (-not $final.id -or $final.draft -or @($final.assets | Where-Object state -CNE 'ALREADY_PRESENT_SAME_PAYLOAD').Count) {
        throw 'Release recovery did not produce the complete asset inventory.'
    }
    return $final
}
