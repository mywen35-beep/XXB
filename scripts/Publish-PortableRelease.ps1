# Creates or completes a GitCode Release after all portable assets are ready.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $Repository,
    [Parameter(Mandatory)]
    [string] $ReleaseBodyPath
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($env:GITCODE_TOKEN)) {
    throw 'GITCODE_TOKEN is required to create a GitCode Release and upload its assets.'
}

$artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$packageName = "XXBv$Version-win-x64-portable.zip"
$requiredAssets = @(
    (Join-Path $artifacts $packageName),
    (Join-Path $artifacts 'XXB-update.json')
)
if (!(Test-Path -LiteralPath $requiredAssets[0] -PathType Leaf) -or
    !(Test-Path -LiteralPath $requiredAssets[1] -PathType Leaf)) {
    throw 'The full portable package or update manifest is missing.'
}

$patchAssets = @(
    Get-ChildItem -LiteralPath $artifacts -File -Filter "XXBv$Version-win-x64-portable-v$Version-from-v*.patch.zip"
)
$assetPaths = @($requiredAssets[0]) + @($patchAssets | ForEach-Object FullName) + @($requiredAssets[1])
foreach ($assetPath in $assetPaths) {
    if ((Get-Item -LiteralPath $assetPath).Length -le 0) {
        throw "Release asset is empty: $assetPath"
    }
}

$releaseBody = Get-Content -LiteralPath $ReleaseBodyPath -Raw
$headingPattern = "(?im)^##\s+V?$([regex]::Escape($Version))\s*$"
$heading = [regex]::Match($releaseBody, $headingPattern)
if (!$heading.Success) {
    throw "CHANGELOG.md has no release section for v$Version."
}
$bodyStart = $heading.Index + $heading.Length
$nextHeading = [regex]::Match($releaseBody.Substring($bodyStart), '(?m)^##\s+')
$bodyEnd = if ($nextHeading.Success) { $bodyStart + $nextHeading.Index } else { $releaseBody.Length }
$releaseNotes = $releaseBody.Substring($bodyStart, $bodyEnd - $bodyStart).Trim()
if ([string]::IsNullOrWhiteSpace($releaseNotes)) {
    throw "CHANGELOG.md release section for v$Version is empty."
}

$apiRoot = "https://api.gitcode.com/api/v5/repos/$Repository"
$apiToken = [Uri]::EscapeDataString($env:GITCODE_TOKEN)
$headers = @{
    Authorization = "Bearer $env:GITCODE_TOKEN"
    Accept = 'application/json'
    'User-Agent' = 'XXB-release-workflow'
}
$tag = "v$Version"
$encodedTag = [Uri]::EscapeDataString($tag)
$releaseByTagUri = "$apiRoot/releases/tags/$encodedTag"
$releaseUpdateUri = "$apiRoot/releases/$encodedTag"
$releaseUploadUri = "$apiRoot/releases/$encodedTag/upload_url"
$release = $null
try {
    # Invoke-RestMethod hides the response on some non-2xx replies in PowerShell 7.
    $lookup = Invoke-WebRequest -Uri $releaseByTagUri -Headers $headers -UseBasicParsing
    $release = $lookup.Content | ConvertFrom-Json
}
catch {
    $statusCode = 0
    if ($_.Exception.Response) {
        $statusCode = [int]$_.Exception.Response.StatusCode
    }
    if ($statusCode -ne 404) {
        throw "GitCode Release $tag lookup failed (HTTP $statusCode): $($_.Exception.Message)"
    }
}

if ($null -eq $release) {
    $payload = @{
        tag_name = $tag
        name = "XXB $tag"
        body = $releaseNotes
        release_status = 'pre'
    } | ConvertTo-Json -Depth 4
    try {
        $release = Invoke-RestMethod -Uri "$apiRoot/releases?access_token=$apiToken" -Method Post `
            -Headers $headers -ContentType 'application/json' -Body $payload
    }
    catch {
        $statusCode = 0
        if ($_.Exception.Response) {
            $statusCode = [int]$_.Exception.Response.StatusCode
        }
        throw "GitCode Release $tag creation failed (HTTP $statusCode): $($_.Exception.Message)"
    }
}

if ($release.release_status -eq 'latest') {
    throw "GitCode Release $tag is already public; refusing to add assets to a live release."
}
if ($release.release_status -and $release.release_status -ne 'pre') {
    throw "GitCode Release $tag has unsupported status '$($release.release_status)'."
}

$existingAssets = @($release.assets)
foreach ($assetPath in $assetPaths) {
    $assetName = [IO.Path]::GetFileName($assetPath)
    $existing = @($existingAssets | Where-Object name -EQ $assetName)
    if ($existing.Count -gt 1) {
        throw "GitCode Release $tag contains duplicate assets named $assetName."
    }

    $localFile = Get-Item -LiteralPath $assetPath
    if ($existing.Count -eq 1) {
        $remoteDigest = ([string]$existing[0].digest) -replace '^sha256:', ''
        $localDigest = (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash
        if ($existing[0].size -ne $localFile.Length -or
            !$remoteDigest.Equals($localDigest, [StringComparison]::OrdinalIgnoreCase)) {
            throw "GitCode Release $tag already contains a different or unverifiable asset named $assetName."
        }
        Write-Host "已验证已存在的资产：$assetName"
        continue
    }

    $encodedName = [Uri]::EscapeDataString($assetName)
    $uploadUrlUri = "${releaseUploadUri}?access_token=$apiToken&file_name=$encodedName"
    $upload = $null
    $maxUploadUrlAttempts = 6
    for ($attempt = 1; $attempt -le $maxUploadUrlAttempts; $attempt++) {
        $uploadResponse = $null
        $statusCode = 0
        $failureDetail = ''
        $retryAfterValue = ''
        try {
            $uploadResponse = Invoke-WebRequest -Uri $uploadUrlUri -Headers $headers `
                -SkipHttpErrorCheck
            $statusCode = [int]$uploadResponse.StatusCode
            if ($statusCode -ge 200 -and $statusCode -lt 300) {
                $upload = $uploadResponse.Content | ConvertFrom-Json -ErrorAction Stop
                break
            }
            $failureDetail = [string]$uploadResponse.Content
            $retryAfterValue = [string]$uploadResponse.Headers['Retry-After']
        }
        catch {
            $failureDetail = $_.Exception.Message
            $response = $_.Exception.Response
            if ($response -is [System.Net.Http.HttpResponseMessage]) {
                $statusCode = [int]$response.StatusCode
                $retryAfterValue = [string]$response.Headers.RetryAfter
                if ($response.Content) {
                    $failureDetail = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                }
            }
            elseif ($null -ne $response -and $null -ne $response.StatusCode) {
                $statusCode = [int]$response.StatusCode
            }
        }

        $failureDetail = $failureDetail.Replace($env:GITCODE_TOKEN, '[redacted]')
        $failureDetail = $failureDetail.Replace($apiToken, '[redacted]')
        $failureDetail = $failureDetail -replace '(?i)(access_token=)[^&\s"]+', '$1[redacted]'
        if ($failureDetail.Length -gt 500) {
            $failureDetail = $failureDetail.Substring(0, 500)
        }
        $retryableStatusCodes = @(0, 408, 429, 500, 502, 503, 504)
        if ($statusCode -notin $retryableStatusCodes -or $attempt -eq $maxUploadUrlAttempts) {
            $detail = if ([string]::IsNullOrWhiteSpace($failureDetail)) { '' } else { ": $failureDetail" }
            throw "GitCode did not provide an upload URL for $assetName (HTTP $statusCode)$detail."
        }

        $delaySeconds = [int][Math]::Min(60, [Math]::Pow(2, $attempt + 1))
        $retryAfterSeconds = 0
        if ([int]::TryParse($retryAfterValue, [ref]$retryAfterSeconds)) {
            $delaySeconds = [int][Math]::Min(300, [Math]::Max(1, $retryAfterSeconds))
        }
        else {
            $retryAfterDate = [DateTimeOffset]::MinValue
            if ([DateTimeOffset]::TryParse($retryAfterValue, [ref]$retryAfterDate)) {
                $remainingSeconds = [Math]::Ceiling(($retryAfterDate - [DateTimeOffset]::UtcNow).TotalSeconds)
                if ($remainingSeconds -gt 0) {
                    $delaySeconds = [int][Math]::Min(300, $remainingSeconds)
                }
            }
        }

        Write-Warning "GitCode upload URL request for $assetName returned HTTP $statusCode; retrying in $delaySeconds seconds (attempt $attempt of $maxUploadUrlAttempts)."
        Start-Sleep -Seconds $delaySeconds
    }
    if ([string]::IsNullOrWhiteSpace($upload.url)) {
        throw "GitCode returned an empty upload URL for $assetName."
    }

    $uploadHeaders = @{}
    $uploadContentType = 'application/octet-stream'
    foreach ($header in $upload.headers.PSObject.Properties) {
        if ($header.Name -ieq 'Content-Type') {
            $uploadContentType = [string]$header.Value
        }
        else {
            $uploadHeaders[$header.Name] = [string]$header.Value
        }
    }
    try {
        Invoke-WebRequest -Uri $upload.url -Method Put -Headers $uploadHeaders `
            -ContentType $uploadContentType -InFile $assetPath | Out-Null
    }
    catch {
        $statusCode = 0
        if ($_.Exception.Response) {
            $statusCode = [int]$_.Exception.Response.StatusCode
        }
        throw "GitCode upload failed for $assetName (HTTP $statusCode)."
    }
    Write-Host "已上传资产：$assetName"
}

try {
    $release = Invoke-RestMethod -Uri "${releaseByTagUri}?access_token=$apiToken" -Headers $headers
}
catch {
    $statusCode = 0
    if ($_.Exception.Response) {
        $statusCode = [int]$_.Exception.Response.StatusCode
    }
    throw "GitCode Release $tag could not be verified after asset upload (HTTP $statusCode)."
}
$publishedAssets = @($release.assets)
foreach ($assetPath in $assetPaths) {
    $assetName = [IO.Path]::GetFileName($assetPath)
    $asset = @($publishedAssets | Where-Object name -EQ $assetName)
    $localDigest = (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash
    if ($asset.Count -ne 1 -or $asset[0].size -ne (Get-Item -LiteralPath $assetPath).Length -or
        (([string]$asset[0].digest) -replace '^sha256:', '') -ne $localDigest) {
        throw "GitCode Release $tag asset $assetName failed size or SHA-256 verification."
    }
}

$payload = @{
    name = "XXB $tag"
    body = $releaseNotes
    release_status = 'latest'
} | ConvertTo-Json -Depth 4
try {
    $release = Invoke-RestMethod -Uri "${releaseUpdateUri}?access_token=$apiToken" -Method Patch `
        -Headers $headers -ContentType 'application/json' -Body $payload
}
catch {
    $statusCode = 0
    if ($_.Exception.Response) {
        $statusCode = [int]$_.Exception.Response.StatusCode
    }
    throw "GitCode Release $tag could not be marked as latest (HTTP $statusCode)."
}

if ($release.release_status -ne 'latest') {
    throw "GitCode Release $tag could not be marked as latest."
}
Write-Host "GitCode Release $tag 已公开。"
