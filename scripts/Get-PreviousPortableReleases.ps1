# Downloads verified portable releases for direct delta generation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $CurrentVersion,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $Repository,
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $GitHubRepository,
    [string] $GitCodeToken,
    [string] $GitHubToken,
    [ValidateRange(1, 10)]
    [int] $Count = 3
)

$ErrorActionPreference = 'Stop'
$artifactDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$downloadDirectory = Join-Path $artifactDirectory 'previous-packages'
$indexPath = Join-Path $artifactDirectory 'previous-packages.json'
$null = New-Item -ItemType Directory -Force -Path $downloadDirectory
$current = [version]$CurrentVersion
$minimumBaseVersion = [version]'1.1.0'
$releasesByVersion = @{}

$sources = @(
    @{ Name = 'GitCode'; Api = "https://api.gitcode.com/api/v5/repos/$Repository"; Token = $GitCodeToken },
    @{ Name = 'GitHub'; Api = "https://api.github.com/repos/$GitHubRepository"; Token = $GitHubToken }
)

foreach ($source in $sources) {
    $headers = @{ Accept = 'application/json'; 'User-Agent' = 'XXB-release-workflow' }
    if ($source.Token) { $headers['Authorization'] = "Bearer $($source.Token)" }
    $sourceVersions = [System.Collections.Generic.HashSet[string]]::new()
    try {
        for ($page = 1; $sourceVersions.Count -lt $Count; $page++) {
            $response = Invoke-WebRequest -Uri "$($source.Api)/releases?per_page=100&page=$page" `
                -Headers $headers -TimeoutSec 60
            $releases = ConvertFrom-Json -InputObject $response.Content -NoEnumerate
            if ($releases -isnot [array]) {
                throw 'The releases API did not return an array.'
            }
            if ($releases.Count -eq 0) { break }

            foreach ($release in $releases) {
                if ($release.draft -or $release.prerelease -or $release.release_status -eq 'pre' -or
                    $release.tag_name -notmatch '^v(?<version>\d+\.\d+\.\d+)$') {
                    continue
                }
                $baseVersion = $Matches.version
                if ([version]$baseVersion -lt $minimumBaseVersion -or [version]$baseVersion -ge $current) {
                    continue
                }
                if (!$sourceVersions.Add($baseVersion)) { continue }
                if (!$releasesByVersion.ContainsKey($baseVersion)) {
                    $releasesByVersion[$baseVersion] = @{}
                }
                $releasesByVersion[$baseVersion][$source.Name] = $release
            }
            if ($releases.Count -lt 100) { break }
        }
    }
    catch {
        $status = $_.Exception.Response.StatusCode
        Write-Warning "$($source.Name) release history is unavailable (HTTP status: $status)."
    }
}

function Get-ReleaseAsset {
    param($Source, $Release, [string] $Name, [string] $Destination)

    $assets = @($Release.assets | Where-Object name -CEQ $Name)
    if ($assets.Count -ne 1) {
        throw "$($Source.Name) $($Release.tag_name) is missing a unique $Name asset."
    }
    $tag = [Uri]::EscapeDataString($Release.tag_name)
    $asset = [Uri]::EscapeDataString($Name)
    $uri = if ($Source.Name -eq 'GitCode') {
        "$($Source.Api)/releases/$tag/attach_files/$asset/download"
    }
    else {
        "https://github.com/$GitHubRepository/releases/download/$tag/$asset"
    }
    Invoke-WebRequest -Uri $uri -OutFile $Destination -TimeoutSec 900
    return $assets[0]
}

$baseVersions = @($releasesByVersion.Keys | Sort-Object { [version]$_ } -Descending | Select-Object -First $Count)
if ($current -gt $minimumBaseVersion -and $baseVersions.Count -eq 0) {
    throw "No eligible portable release was found for v$CurrentVersion. Check both release histories."
}

$selected = @(
    foreach ($baseVersion in $baseVersions) {
        $directory = $null
        foreach ($source in $sources) {
            $release = $releasesByVersion[$baseVersion][$source.Name]
            if (!$release) { continue }
            try {
                $sourceDirectory = Join-Path $downloadDirectory "$($source.Name)-v$baseVersion"
                $null = New-Item -ItemType Directory -Force -Path $sourceDirectory
                $manifestPath = Join-Path $sourceDirectory 'XXB-update.json'
                $null = Get-ReleaseAsset $source $release 'XXB-update.json' $manifestPath
                $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
                $archiveName = "XXBv$baseVersion-win-x64-portable.zip"
                if ($manifest.schemaVersion -ne 1 -or $manifest.version -cne $baseVersion -or
                    $manifest.full.name -cne $archiveName -or $manifest.full.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or
                    $manifest.full.sizeBytes -le 0) {
                    throw 'Invalid baseline update manifest.'
                }

                $archivePath = Join-Path $sourceDirectory $archiveName
                $asset = Get-ReleaseAsset $source $release $archiveName $archivePath
                $actualSize = (Get-Item -LiteralPath $archivePath).Length
                $actualSha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
                $assetSha256 = [string]$asset.digest
                if ($asset.size -ne $actualSize) {
                    throw "Baseline archive size differs from the release asset metadata ($actualSize vs $($asset.size))."
                }
                if ($assetSha256 -match '^sha256:(?<hash>[a-fA-F0-9]{64})$' -and
                    $actualSha256 -cne $Matches.hash.ToLowerInvariant()) {
                    throw 'Baseline archive SHA-256 differs from the release asset metadata.'
                }
                if ($actualSize -ne $manifest.full.sizeBytes -or
                    $actualSha256 -cne $manifest.full.sha256.ToLowerInvariant()) {
                    Write-Warning "Baseline $baseVersion manifest hash/size is stale; using the downloaded release asset ($actualSize bytes, $actualSha256)."
                }

                $extractDirectory = Join-Path $sourceDirectory "extract-$([Guid]::NewGuid().ToString('N'))"
                Expand-Archive -LiteralPath $archivePath -DestinationPath $extractDirectory
                $portableDirectory = Join-Path $extractDirectory 'XXB'
                $assemblyPath = Join-Path $portableDirectory 'app/XXB.dll'
                $updaterPath = Join-Path $portableDirectory 'XXB.Updater.exe'
                if (!(Test-Path -LiteralPath $assemblyPath -PathType Leaf) -or
                    !(Test-Path -LiteralPath $updaterPath -PathType Leaf)) {
                    throw 'Baseline archive is not an update-capable portable package.'
                }
                $assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($assemblyPath).Version
                if ($assemblyVersion.ToString(3) -cne $baseVersion) {
                    throw "Baseline archive contains application version $assemblyVersion."
                }

                $directory = $portableDirectory
                Write-Host "Verified v$baseVersion baseline from $($source.Name)."
                break
            }
            catch {
                Write-Warning "$($source.Name) v$baseVersion baseline failed verification: $($_.Exception.Message)"
            }
        }
        if (!$directory) { throw "Could not verify the v$baseVersion baseline from either release host." }
        [ordered]@{ version = $baseVersion; directory = $directory }
    }
)

[IO.File]::WriteAllText($indexPath, (ConvertTo-Json -InputObject $selected -Depth 4))
Write-Host "Prepared $($selected.Count) incremental baselines."
