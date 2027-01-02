#requires -Version 7.2
# No ambient credentials, automatic redirects on writes, or application-level write retries.
Set-StrictMode -Version Latest

function Invoke-PublicationRequest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][uri]$Uri,
        [ValidateSet('GET', 'POST', 'PATCH', 'PUT')][string]$Method = 'GET',
        [string]$Destination, [string]$Upload, [object]$Body, [switch]$Anonymous,
        [ValidateRange(1, 3221225472)][long]$MaxBytes = 8388608,
        [ValidateRange(1, 180)][int]$TimeoutSeconds = 45
    )
    $github = $Uri.Host -cin @('api.github.com', 'uploads.github.com')
    if ($Uri.Scheme -cne 'https' -or -not $Uri.IsDefaultPort -or $Uri.UserInfo -or
        ($github -and -not $Uri.AbsolutePath.StartsWith('/repos/IoTSharp/SonnetDB/', [StringComparison]::Ordinal)) -or
        (-not $github -and $Uri.Host -cne 'api.nuget.org' -and $Uri.AbsoluteUri -cne 'https://www.nuget.org/api/v2/package')) {
        throw 'Unexpected publication endpoint.'
    }
    $reading = $Method -ceq 'GET'
    if (-not $reading -and ($Anonymous -or $Destination -or ($github -and $Method -ceq 'PUT') -or
        (-not $github -and ($Method -cne 'PUT' -or $Uri.Host -cne 'www.nuget.org')))) { throw 'Invalid publication request.' }
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseCookies = $false
    # HttpClient clears Authorization on redirects. Signed artifact redirect URLs never enter the evidence.
    $handler.AllowAutoRedirect = $reading -and [bool]$Destination
    $handler.MaxAutomaticRedirections = 3
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds($TimeoutSeconds)
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Uri)
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($TimeoutSeconds))
    $response = $null
    try {
        $request.Headers.UserAgent.ParseAdd('SonnetDB-publication-recovery/1')
        $request.Headers.CacheControl = [Net.Http.Headers.CacheControlHeaderValue]::new()
        $request.Headers.CacheControl.NoCache = $true
        if ($github) {
            $request.Headers.Add('X-GitHub-Api-Version', '2022-11-28')
            $request.Headers.Accept.ParseAdd('application/vnd.github+json')
            if (-not $Anonymous) {
                if (-not $env:GITHUB_TOKEN) { throw 'Authenticated GitHub access is required.' }
                $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $env:GITHUB_TOKEN)
            }
        }
        if ($Upload) {
            $part = [Net.Http.StreamContent]::new([IO.File]::OpenRead($Upload))
            $part.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/octet-stream')
            if ($github) { $request.Content = $part }
            else {
                $request.Content = [Net.Http.MultipartFormDataContent]::new()
                $request.Content.Add($part, 'package', [IO.Path]::GetFileName($Upload))
                if (-not $env:NUGET_API_KEY) { throw 'Missing NuGet credential.' }
                $request.Headers.Add('X-NuGet-ApiKey', $env:NUGET_API_KEY)
                $request.Headers.Add('X-NuGet-Protocol-Version', '4.1.0')
            }
        }
        elseif ($null -ne $Body) {
            $request.Content = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Compress -Depth 8), [Text.Encoding]::UTF8, 'application/json')
        }
        try {
            $response = $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeout.Token).GetAwaiter().GetResult()
            $code = [int]$response.StatusCode
            $value = $null
            if ($response.IsSuccessStatusCode -and ($Destination -or $reading -or $github)) {
                if ($response.Content.Headers.ContentLength -gt $MaxBytes) { throw 'Response size limit exceeded.' }
                $stream = $response.Content.ReadAsStreamAsync($timeout.Token).GetAwaiter().GetResult()
                $output = if ($Destination) { [IO.File]::Open($Destination, 'CreateNew', 'Write', 'None') } else { [IO.MemoryStream]::new() }
                try {
                    $buffer = [byte[]]::new(65536)
                    for ($i = 0; $i -le $MaxBytes; $i++) {
                        $timeout.Token.ThrowIfCancellationRequested()
                        $count = $stream.ReadAsync($buffer, 0, $buffer.Length, $timeout.Token).GetAwaiter().GetResult()
                        if ($count -eq 0) { break }
                        if ($output.Length + $count -gt $MaxBytes) { throw 'Response size limit exceeded.' }
                        $output.Write($buffer, 0, $count)
                    }
                    if ($null -ne $response.Content.Headers.ContentLength -and $output.Length -ne $response.Content.Headers.ContentLength) { throw 'Incomplete response.' }
                    if (-not $Destination -and $output.Length -gt 0) {
                        $json = [Text.UTF8Encoding]::new($false, $true).GetString($output.ToArray())
                        $value = ConvertFrom-Json -InputObject $json -NoEnumerate -Depth 48
                    }
                }
                finally { $output.Dispose(); $stream.Dispose() }
            }
            return [pscustomobject]@{ code = $code; value = $value }
        }
        catch {
            # The exception may contain a signed redirect URL or an untrusted response body.
            throw "Publication $Method failed at $($Uri.Host) ($($_.Exception.GetType().Name))."
        }
    }
    finally {
        if ($null -ne $response) { $response.Dispose() }
        $request.Dispose(); $client.Dispose(); $timeout.Dispose()
    }
}

function Get-PublicationApi {
    param([string]$Path, [switch]$Anonymous)
    $response = Invoke-PublicationRequest -Uri "https://api.github.com/repos/IoTSharp/SonnetDB/$Path" -Anonymous:$Anonymous
    if ($response.code -ne 200 -or $null -eq $response.value) {
        throw "GitHub read failed for $Path ($(Get-TaggedPublicationReadState -StatusCode $response.code))."
    }
    return ,$response.value
}

function Get-PublicationRef {
    param([string]$Tag, [switch]$Anonymous)
    $ref = Get-PublicationApi "git/ref/tags/$Tag" -Anonymous:$Anonymous
    if ($ref.ref -cne "refs/tags/$Tag" -or $ref.object.sha -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Tag ref identity conflict.' }
    $target = $ref.object
    if ($target.type -ceq 'tag') {
        $annotated = Get-PublicationApi "git/tags/$($target.sha)" -Anonymous:$Anonymous
        if ($annotated.sha -cne $target.sha -or $annotated.tag -cne $Tag) { throw 'Annotated tag identity conflict.' }
        $target = $annotated.object
    }
    if ($target.type -cne 'commit' -or $target.sha -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Expected a direct or single annotated commit tag.' }
    return [ordered]@{ readState = 'FOUND'; repository = 'IoTSharp/SonnetDB'; tag = $Tag; tagObject = $ref.object.sha; commitSha = $target.sha }
}

function Assert-PublicationRef {
    param($Target, [switch]$Public)
    if (-not $Public) {
        $main = Get-PublicationApi 'git/ref/heads/main'
        if ($main.ref -cne 'refs/heads/main' -or $main.object.type -cne 'commit' -or $main.object.sha -cne $Target.currentMainCommit) { throw 'Current main policy changed.' }
    }
    $observed = Get-PublicationRef $Target.tag -Anonymous:$Public
    if ($observed.commitSha -cne $Target.commitSha -or $observed.tagObject -cne $Target.tagObject) { throw 'Remote tag object or commit changed.' }
    return $observed
}
