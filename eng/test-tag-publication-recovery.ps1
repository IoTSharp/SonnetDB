#requires -Version 7.3
[CmdletBinding()]
param([switch]$Smoke)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'tag-publication-source.ps1')
. (Join-Path $PSScriptRoot 'tag-publication-state.ps1')
. (Join-Path $PSScriptRoot 'tag-publication-writer.ps1')

$script:passed = 0
$script:timer = [Diagnostics.Stopwatch]::StartNew()
function Confirm-RecoveryCheck([bool]$Result, [string]$Name) {
    Assert-PublicationBudget $script:timer 120 ([Threading.CancellationToken]::None)
    if (-not $Result) { throw "Failed recovery check: $Name" }
    $script:passed++
    Write-Host "PASS $Name"
}
function Assert-RecoveryRejected([scriptblock]$Action, [string]$Expected) {
    $rejected = $false
    try { $null = & $Action } catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        $rejected = $true
    }
    Confirm-RecoveryCheck $rejected "rejected $Expected"
}
function New-RecoveryZip([string]$Path, [string[]]$Names, [string]$Nuspec) {
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($name in $Names) {
            $entry = $zip.CreateEntry($name)
            $stream = $entry.Open()
            try {
                $bytes = if ($name.EndsWith('.nuspec')) { [Text.Encoding]::UTF8.GetBytes($Nuspec) } else { [byte]42 }
                $stream.Write([byte[]]$bytes, 0, ([byte[]]$bytes).Length)
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
}
function Write-RecoveryChecksum([string]$Path) {
    $sha = (Get-FileHash -LiteralPath $Path).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$Path.sha256", "$sha  $([IO.Path]::GetFileName($Path))")
}
function New-RecoveryGroup($Group, [string]$Folder, [string]$Version, [string]$Commit) {
    $rid = $Group.rid
    $null = [IO.Directory]::CreateDirectory($Folder)
    $packages = @('SonnetDB.Protocol','SonnetDB.Client','SonnetDB.Core','SonnetDB','SonnetDB.Quartz')
    if ($Group.stage -ceq 'nuget') {
        foreach ($id in $packages + @('SonnetDB.CAP','SonnetDB.Cli','SonnetDB.EntityFrameworkCore','SonnetDB.Caching.Distributed','SonnetDB.Caching.EasyCaching','SonnetDB.Testcontainers')) {
            $path = Join-Path $Folder "$id.$Version.nupkg"
            $xml = "<package><metadata><id>$id</id><version>$Version</version><repository commit='$Commit'/></metadata></package>"
            New-RecoveryZip $path @("$id.nuspec", "lib/net10.0/$id.dll") $xml
            Write-RecoveryChecksum $path
            $script:remote.packages[$id.ToLowerInvariant()] = $path
        }
    }
    elseif ($Group.stage -ceq 'bundles') {
        $windows = $rid -ceq 'win-x64'
        $exe = if ($windows) { '.exe' } else { '' }
        $bundles = Join-Path $Folder "bundles/$rid"
        $installers = Join-Path $Folder "installers/$rid"
        $null = [IO.Directory]::CreateDirectory($bundles)
        $null = [IO.Directory]::CreateDirectory($installers)
        foreach ($prefix in 'sndb-sdk','sonnetdb-full') {
            $names = @('README.md','LICENSE',"cli/SonnetDB.Cli$exe") + @($packages | ForEach-Object { "packages/$_.$Version.nupkg" })
            if ($prefix -ceq 'sonnetdb-full') { $names += @("SonnetDB$exe", 'appsettings.json') }
            $base = "$prefix-$Version-$rid"
            if ($windows) {
                $path = Join-Path $bundles "$base.zip"
                New-RecoveryZip $path $names
            }
            else {
                $stage = Join-Path $script:root "tar/$base"
                foreach ($name in $names) {
                    $file = Join-Path $stage $name
                    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
                    [IO.File]::WriteAllText($file, 'x')
                }
                $path = Join-Path $bundles "$base.tar.gz"
                & tar -czf $path -C (Join-Path $script:root 'tar') $base
                if ($LASTEXITCODE -ne 0) { throw 'tar fixture failed.' }
            }
            Write-RecoveryChecksum $path
        }
        if ($windows) {
            $studio = Join-Path $bundles "sonnetdb-studio-$Version-$rid.zip"
            New-RecoveryZip $studio @('README.md','LICENSE','SonnetDB.Studio.exe','server/SonnetDB.exe')
            Write-RecoveryChecksum $studio
            $files = @("sonnetdb-$Version-$rid.msi","sonnetdb-studio-$Version-$rid.msi")
        }
        else { $files = @("sonnetdb-$Version-$rid.deb","sonnetdb-$Version-$rid.rpm") }
        foreach ($name in $files) {
            $path = Join-Path $installers $name
            [IO.File]::WriteAllText($path, 'installer')
            Write-RecoveryChecksum $path
        }
    }
    else {
        $languages = if ($rid -ceq 'win-x86') { @('c','vb6') } else { @('c','java','go','rust','python','purebasic') }
        $native = if ($rid -ceq 'linux-x64') { 'SonnetDB.Native.so' } else { 'SonnetDB.Native.dll' }
        foreach ($lang in $languages) {
            $prefix = "sonnetdb-connector-$lang-$Version-$rid"
            $names = @("$prefix/README.md","$prefix/LICENSE","$prefix/VERSION","$prefix/native/$native")
            if ($lang -ceq 'vb6') { $names += "$prefix/native/SonnetDB.VB6.Native.dll" }
            if ($lang -ceq 'java') {
                $jni = if ($rid -ceq 'linux-x64') { 'libSonnetDB.Java.Native.so' } else { 'SonnetDB.Java.Native.dll' }
                $names += @("$prefix/native/$jni","$prefix/lib/sonnetdb-java.jar")
            }
            New-RecoveryZip (Join-Path $Folder "$prefix.zip") $names
        }
    }
}

# Exercise the real source, IO, policy, reconciliation and writer functions. Only HTTP is replaced.
function Invoke-PublicationRequest {
    param([uri]$Uri, [string]$Method = 'GET', $Destination, $Upload, $Body, [switch]$Anonymous, $MaxBytes, $TimeoutSeconds)
    Assert-PublicationBudget $recoveryTestClock 120 ([Threading.CancellationToken]::None)
    $mock = $recoveryTestServer
    $key = $Uri.PathAndQuery.Replace('/repos/IoTSharp/SonnetDB/', '')
    if ($Method -cne 'GET') {
        if ($mock.last -cne "git/ref/tags/$($mock.tag)") { throw 'The tag was not the last observation before write.' }
        $mock.sent.Add("$Method $key")
        if ($mock.drop) { throw 'Lost response, service did not persist.' }
        if ($Method -ceq 'PUT' -and $key -ceq '/api/v2/package') { $mock.missing = '' }
        elseif ($Method -ceq 'POST' -and $key -ceq 'releases' -and $Body.draft -and $Body.tag_name -ceq $mock.tag) {
            $mock.release = @{ id = 77; tag_name = $mock.tag; draft = $true; prerelease = $true }
        }
        elseif ($Method -ceq 'POST' -and $key -clike 'releases/77/assets?name=*') {
            $name = $Uri.Query.Substring(6)
            if ($name -cne [IO.Path]::GetFileName($Upload)) { throw 'Asset upload path conflict.' }
            $record = @{ id = 1000 + $mock.assets.Count; name = $name; size = (Get-Item -LiteralPath $Upload).Length;
                digest = 'sha256:' + (Get-FileHash -LiteralPath $Upload).Hash.ToLowerInvariant(); state = 'uploaded' }
            $mock.assets += $record
            if (-not $mock.lose) { return @{code = 201; value = $record} }
        }
        elseif ($Method -ceq 'PATCH' -and $key -ceq 'releases/77' -and -not $Body.draft -and $Body.prerelease -and $mock.assets.Count -eq 54) {
            $mock.release.draft = $false
        }
        else { throw "Unexpected mock write $Method $key" }
        if ($mock.lose) { throw 'Response lost after persisting the intended change.' }
        return @{ code = if ($Method -ceq 'PATCH') { 200 } else { 201 }; value = $mock.release }
    }
    $mock.last = $key
    if ($mock.routes.ContainsKey($key)) { return @{code = 200; value = $mock.routes[$key]} }
    if ($key -cmatch '\Aactions/artifacts/(\d+)/zip\z') {
        [IO.File]::Copy($mock.zips[$Matches[1]], $Destination)
        return @{ code = 200 }
    }
    if ($key -cmatch '\A/v3-flatcontainer/([^/]+)/') {
        if (-not $Anonymous) { throw 'NuGet read must be public.' }
        $id = $Matches[1]
        if ($key.EndsWith('index.json')) {
            $versions = @('4.0.0')
            if ($id -cne $mock.missing -or $mock.staleIndex) { $versions += $mock.version }
            return @{ code = 200; value = @{versions = $versions} }
        }
        if ($id -ceq $mock.missing) { return @{code = 404} }
        [IO.File]::Copy($mock.packages[$id], $Destination)
        return @{code = 200}
    }
    if ($key -ceq "releases/tags/$($mock.tag)") {
        if ($mock.lookupError) { return @{code = $mock.lookupError} }
        if ($null -eq $mock.release -or $mock.release.draft) { return @{code = 404} }
        return @{code = 200; value = $mock.release}
    }
    if ($key -ceq 'releases?per_page=100&page=1') {
        $rows = @()
        if ($null -ne $mock.release) { $rows += $mock.release }
        return @{code = 200; value = $rows}
    }
    if ($key -ceq 'releases/77') { return @{code = 200; value = $mock.release} }
    if ($key -ceq 'releases/77/assets?per_page=100') { return @{code = 200; value = $mock.assets} }
    throw "Unrecognized mock read $key"
}

function Test-RecoveryEntryPoint($Target) {
    # Run the actual command line in a disposable runner. Stub only the checkout
    # identity, HTTP boundary and the separately tested readiness/consumer programs.
    $runner = Join-Path $script:root 'runner'
    $frozen = Join-Path $script:root 'frozen'
    $eng = (New-Item -ItemType Directory -Path (Join-Path $runner 'eng') -Force).FullName
    $frozenEng = (New-Item -ItemType Directory -Path (Join-Path $frozen 'eng') -Force).FullName
    foreach ($file in 'invoke-tag-publication','tag-publication-source','tag-publication-state','tag-publication-writer') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "$file.ps1") -Destination $eng
    }
    # Inherit the test transport, policy and reconciliation functions from this session.
    foreach ($file in 'tag-publication-transport','tag-publication-reconciliation','release-readiness-policy') {
        [IO.File]::WriteAllText((Join-Path $eng "$file.ps1"), '# inherited')
    }
    foreach ($dir in $eng, $frozenEng) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'verify-release-artifacts.ps1') -Destination $dir
        @'
param($Repository, $CommitSha, $Version, $OutputPath, $Token)
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($OutputPath))
@{schemaVersion=1; status='READY'; source='github'; repository=$Repository; commitSha=$CommitSha; version=$Version;
  policyRevision='tag-publication-v1'; issues=@(); workflows=@(Get-ReleaseWorkflowPolicy $Version | ForEach-Object { @{workflow=$_.File;ready=$true;runId=1} })} |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath
'@ | Set-Content -LiteralPath (Join-Path $dir 'verify-release-readiness.ps1')
    }
    @'
param($Version, $PackageSource, $OutputRoot, [switch]$FromNuGetOrg)
if (-not $FromNuGetOrg -or -not (Test-Path -LiteralPath (Join-Path $PackageSource "SonnetDB.Protocol.$Version.nupkg"))) { throw 'Public consumer input missing.' }
[IO.File]::WriteAllText("$OutputRoot.verified", $Version)
'@ | Set-Content -LiteralPath (Join-Path $eng 'verify-package-consumers.ps1')
    function git {
        if ($args.Count -ne 4 -or $args[0] -cne '-C' -or $args[2] -cne 'rev-parse' -or $args[3] -cne 'HEAD') { throw 'Unexpected git operation.' }
        $global:LASTEXITCODE = 0
        if ($args[1] -ceq $frozen) { return $Target.commitSha }
        if ($args[1] -ceq $runner) { return $Target.currentMainCommit }
        throw 'Wrong git root.'
    }
    $context = @{ GITHUB_REPOSITORY = $Target.repository; GITHUB_EVENT_NAME = 'workflow_dispatch'; GITHUB_REF = 'refs/heads/main';
        GITHUB_SHA = $Target.currentMainCommit; GITHUB_RUN_ATTEMPT = '1'; RUNNER_TEMP = $script:root;
        GITHUB_WORKFLOW_REF = 'IoTSharp/SonnetDB/.github/workflows/resume-tag-publication.yml@refs/heads/main';
        GITHUB_STEP_SUMMARY = Join-Path $runner 'summary'; GITHUB_OUTPUT = Join-Path $runner 'outputs'; RELEASE_ID = ''; RELEASE_DIGEST = '' }
    $old = @{}
    foreach ($key in $context.Keys) { $old[$key] = [Environment]::GetEnvironmentVariable($key) }
    try {
        foreach ($key in $context.Keys) { [Environment]::SetEnvironmentVariable($key, $context[$key]) }
        $entry = Join-Path $eng 'invoke-tag-publication.ps1'
        $plan = Join-Path $runner 'review/plan.json'
        $arguments = @{ Tag = $Target.tag; SourceSha = $Target.commitSha; PublishRun = 101; ConnectorsRun = 102; PlanPath = $plan }
        $before = $script:remote.sent.Count
        & $entry @arguments -Mode Review -FrozenRoot $frozen 6>$null
        $pin = (Get-FileHash -LiteralPath $plan).Hash.ToLowerInvariant()
        $record = Read-TaggedPublicationManifest $plan $pin
        Confirm-RecoveryCheck ($record.currentReadiness.policyCommit -ceq $Target.currentMainCommit -and $record.frozenReadiness.policyCommit -ceq $Target.commitSha) 'review binds two actual checkout identities'
        $cli = Join-Path $PSScriptRoot 'recover-tagged-release.ps1'
        $admission = & $cli -Tag $Target.tag -Resume -Offline -RecoveryEvidencePath $plan -ApprovedPlanSha256 $pin
        Confirm-RecoveryCheck ($admission.state -ceq 'PLAN_DIGEST_VERIFIED' -and -not $admission.externalWriteAuthorized) 'local v2 plan cannot authorize offline writes'
        Assert-RecoveryRejected { & $cli -Tag $Target.tag -Resume -Offline -RecoveryEvidencePath $plan } 'independent -ApprovedPlanSha256'
        Assert-RecoveryRejected { & $entry @arguments -Mode Apply -ApprovedPlanSha256 ('0' * 64) } 'approval mismatch'
        & $entry @arguments -Mode Apply -ApprovedPlanSha256 $pin 6>$null
        $values = Get-Content -LiteralPath $env:GITHUB_OUTPUT
        $env:RELEASE_ID = ($values | Where-Object { $_ -clike 'release_id=*' }).Split('=')[1]
        $env:RELEASE_DIGEST = ($values | Where-Object { $_ -clike 'release_digest=*' }).Split('=')[1]
        & $entry @arguments -Mode Verify -ApprovedPlanSha256 $pin 6>$null
        Confirm-RecoveryCheck ($script:remote.sent.Count -eq $before -and (Test-Path -LiteralPath (Join-Path $runner 'review/consumers.verified'))) 'review, approved no-op apply, anonymous verify and consumer handoff'
    }
    finally { foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key]) } }
}

$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$script:root = Join-Path $parent ('sonnetdb-tag-recovery-' + [Guid]::NewGuid().ToString('N'))
$oldOutput = $env:GITHUB_OUTPUT
$oldKey = $env:NUGET_API_KEY
$null = New-Item -ItemType Directory -Path $script:root
try {
    $env:GITHUB_OUTPUT = Join-Path $script:root 'output.txt'
    $env:NUGET_API_KEY = 'offline-only'
    $target = [ordered]@{ repository = 'IoTSharp/SonnetDB'; tag = 'v5.5.0-test.1'; version = '5.5.0-test.1';
        commitSha = 'a' * 40; tagObject = 'a' * 40; currentMainCommit = 'b' * 40; publishRun = 101; connectorsRun = 102 }
    $script:remote = @{ tag = $target.tag; version = $target.version; routes = @{}; zips = @{}; packages = @{}; assets = @(); release = $null;
        sent = [Collections.Generic.List[string]]::new(); missing = 'sonnetdb.core'; staleIndex = $false; lookupError = 0; last = ''; drop = $false; lose = $false }
    $recoveryTestClock = $script:timer
    $recoveryTestServer = $script:remote
    $routes = $script:remote.routes
    $routes['git/ref/heads/main'] = @{ ref = 'refs/heads/main'; object = @{ type = 'commit'; sha = $target.currentMainCommit } }
    $tagKey = "git/ref/tags/$($target.tag)"
    $routes[$tagKey] = @{ ref = "refs/tags/$($target.tag)"; object = @{ type = 'commit'; sha = $target.commitSha } }
    $historyKey = 'actions/workflows/resume-tag-publication.yml/runs?branch=main&event=workflow_dispatch&per_page=100&page=1'
    $routes[$historyKey] = @{total_count = 0; workflow_runs = @()}
    $null = Assert-PublicationRef $target
    Confirm-RecoveryCheck ($script:remote.last -ceq $tagKey) 'exact tag ref'
    $groups = @(Get-PublicationGroups $target.version)
    $id = 200
    foreach ($group in $groups) {
        $id++
        $runId = if ($group.workflow -ceq 'publish.yml') { 101 } else { 102 }
        $routes["actions/runs/$runId"] = @{ id = $runId; head_repository = @{full_name = $target.repository}; repository = @{full_name = $target.repository};
            path = ".github/workflows/$($group.workflow)"; status = 'completed'; event = 'push'; head_sha = $target.commitSha;
            head_branch = $target.tag; conclusion = 'failure'; run_attempt = 2 }
        $folder = Join-Path $script:root "fixture-$id"
        $zip = "$folder.zip"
        New-RecoveryGroup $group $folder $target.version $target.commitSha
        [IO.Compression.ZipFile]::CreateFromDirectory($folder, $zip)
        $sha = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant()
        $script:remote.zips["$id"] = $zip
        $routes["actions/artifacts/$id"] = @{id = $id; expired = $false; name = $group.name; digest = "sha256:$sha";
            workflow_run = @{ id = $runId; head_sha = $target.commitSha }; size_in_bytes = (Get-Item -LiteralPath $zip).Length }
        $steps = @(Get-RequiredReleaseSteps $group.job | ForEach-Object { @{name = $_; conclusion = 'success'} })
        $steps += @{ name = "SonnetDB artifact v1 $id $sha"; status = 'completed'; conclusion = 'success' }
        $job = @{ id = $id + 800; run_id = $runId; run_attempt = 2; name = $group.job; status = 'completed'; conclusion = 'success'; steps = $steps }
        $key = "actions/runs/$runId/attempts/2/jobs?per_page=100"
        if (-not $routes.ContainsKey($key)) { $routes[$key] = @{ jobs = @(); total_count = 0 } }
        $routes[$key].jobs += $job
        $routes[$key].total_count++
        $binding = Get-PublicationUploadBinding $job $group
        Confirm-RecoveryCheck ($binding.id -eq $id -and $binding.sha256 -ceq $sha) "attempt receipt $($group.name)"
        if ($Smoke) { return }
    }
    $work = (New-Item -ItemType Directory -Path (Join-Path $script:root 'work')).FullName
    $policy = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
    $candidate = Get-PublicationCandidate $target $work $policy $policy
    Confirm-RecoveryCheck ($candidate.assets.Count -eq 54 -and $candidate.packages.Count -eq 11) 'both validators agree on six archives, eleven packages and 54 exact assets'
    $manifest = $candidate.manifest
    $stored = $manifest | ConvertTo-Json -Depth 32 | ConvertFrom-Json -AsHashtable -Depth 32
    Confirm-RecoveryCheck ((Get-PublicationDigest $manifest) -ceq (Get-PublicationDigest $stored)) 'stable source digest after JSON round-trip'
    $routes['actions/runs/101'].run_attempt++
    Assert-RecoveryRejected { Assert-PublicationAttempts $manifest } 'attempt changed'
    $routes['actions/runs/101'].run_attempt--
    $previous = $job.steps
    $job.steps = $job.steps[0..1]
    Assert-RecoveryRejected { Get-PublicationUploadBinding $job $group } 'upload provenance'
    $job.steps = $previous + $previous[-1]
    Assert-RecoveryRejected { Get-PublicationUploadBinding $job $group } 'upload provenance'
    $job.steps = $previous
    $routes['actions/artifacts/201'].expired = $true
    Assert-RecoveryRejected { Receive-PublicationArtifact $target @{run = $routes['actions/runs/101']} $manifest.sources[0].artifacts[0] $work } 'retention conflict'
    $routes['actions/artifacts/201'].expired = $false
    $script:remote.staleIndex = $true
    Assert-RecoveryRejected { Get-PublicationState $target $candidate $work } 'index and content disagree'
    $script:remote.staleIndex = $false
    $script:remote.lookupError = 403
    Assert-RecoveryRejected { Find-PublicationRelease $target } 'AUTHORIZATION_ERROR'
    $script:remote.lookupError = 0
    $state = Get-PublicationState $target $candidate $work
    $operations = @(Get-PublicationOperations $candidate $state)
    Confirm-RecoveryCheck (@($operations | Where-Object missing).Count -eq 57 -and $script:remote.sent.Count -eq 0) 'review has no side effects, ten packages already present'
    $routes[$tagKey].object.sha = 'f' * 40
    Assert-RecoveryRejected { Invoke-PublicationRecovery $target $candidate $state $work 1 } 'tag object or commit changed'
    Confirm-RecoveryCheck ($script:remote.sent.Count -eq 0) 'tag move prevents every write'
    $routes[$tagKey].object.sha = $target.commitSha
    $script:remote.drop = $true
    Assert-RecoveryRejected { Invoke-PublicationRecovery $target $candidate $state $work 1 } 'UNKNOWN_WRITE_PENDING'
    $receipt = (Get-Content -LiteralPath $env:GITHUB_OUTPUT -Tail 1).Substring(8)
    $routes[$historyKey] = @{ total_count = 1; workflow_runs = @(@{id = 999; run_attempt = 1; display_title = "Recover $($target.tag)"; status = 'completed'}) }
    $prior = @{id = 501; run_id = 999; run_attempt = 1; name = 'Apply approved recovery'; conclusion = 'failure'; steps = @()}
    $routes['actions/runs/999/attempts/1/jobs?per_page=100'] = @{ total_count = 1; jobs = @($prior) }
    Assert-RecoveryRejected { Assert-PublicationHistory $target $candidate $state $operations } 'receipt unavailable'
    $prior.steps = @(@{name = "SonnetDB journal v1 $receipt"; conclusion = 'success'})
    Assert-RecoveryRejected { Invoke-PublicationRecovery $target $candidate $state $work 1 } 'Refusing replay'
    Confirm-RecoveryCheck ($script:remote.sent.Count -eq 1) 'one request only across failed recovery and repeat run'
    # Independent scenario: a response is lost but all server-side changes were persisted.
    $routes[$historyKey] = @{total_count = 0; workflow_runs = @()}
    $script:remote.sent.Clear()
    $script:remote.drop = $false
    $script:remote.lose = $true
    $result = Invoke-PublicationRecovery $target $candidate $state $work 1
    Confirm-RecoveryCheck (-not $result.draft -and $result.assets.Count -eq 54 -and $script:remote.sent.Count -eq 57) 'unknown push, create, upload and edit reconciled by GET without replay'
    $script:remote.lose = $false
    $review = [ordered]@{ target = $target; manifest = $manifest; state = $state; currentReadiness = @{packageIds = @($candidate.packages.identity.id)} }
    $readback = Get-PublicationReadbackCandidate ($review | ConvertTo-Json -Depth 32 | ConvertFrom-Json -AsHashtable -Depth 32)
    Confirm-RecoveryCheck ($readback.packages.Count -eq 11 -and $readback.assets.Count -eq 54) 'public verification uses only approved digests'
    $public = Get-PublicationState $target $readback $work -Public -ReleaseId $result.id
    Confirm-RecoveryCheck ((Get-PublicationDigest $result) -ceq (Get-PublicationDigest $public.release)) 'anonymous package content and release identities match'
    $null = Invoke-PublicationRecovery $target $candidate $public $work 1
    Confirm-RecoveryCheck ($script:remote.sent.Count -eq 57) 'fully recovered inventory sends nothing'
    $script:remote.release.draft = $true
    $script:remote.assets = $script:remote.assets[0..52]
    $candidate.assets[-1].PSObject.Properties.Remove('assetId')
    $partial = Get-PublicationState $target $candidate $work
    $null = Invoke-PublicationRecovery $target $candidate $partial $work 1
    Confirm-RecoveryCheck ($script:remote.sent.Count -eq 59 -and $script:remote.sent[-1] -ceq 'PATCH releases/77') 'resume a draft with exactly one missing asset'
    Test-RecoveryEntryPoint $target
    Write-Host "Tagged recovery integration: $script:passed checks passed. External requests: 0."
}
finally {
    $env:GITHUB_OUTPUT = $oldOutput
    $env:NUGET_API_KEY = $oldKey
    $owned = Get-Item -LiteralPath $script:root -Force
    if ($owned.Parent.FullName -cne [IO.Path]::TrimEndingDirectorySeparator((Get-Item -LiteralPath $parent).FullName) -or $owned.Name -cnotmatch '\Asonnetdb-tag-recovery-[0-9a-f]{32}\z' -or
        ($owned.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected test directory.' }
    Remove-Item -LiteralPath $owned.FullName -Recurse -Force
}
