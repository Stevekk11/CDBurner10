param(
    [string]$Version = "",
    [switch]$Deploy,
    [switch]$SkipDeploy,
    [string]$ProjectName = "cdburner10",
    [string]$Branch = "main",
    [string]$AccountId = $env:CLOUDFLARE_ACCOUNT_ID,
    [string]$SiteUrl = "https://cdburner10.com"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$docsDir = Join-Path $repoRoot "docs"
$normalizedSiteUrl = $SiteUrl.TrimEnd('/')

if ([string]::IsNullOrWhiteSpace($Version)) {
    $buildScript = Get-Content -Raw (Join-Path $PSScriptRoot "build-msi.ps1")
    if ($buildScript -notmatch '\[string\]\$Version\s*=\s*"([0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?)"') {
        throw "Could not extract default `$Version from installer/build-msi.ps1"
    }
    $Version = $Matches[1]
}

$parts = $Version.Trim().TrimStart('v', 'V') -split '\.'
if ($parts.Count -lt 3) {
    throw "Expected at least 3 version components in '$Version'."
}
$shortVersion = ($parts[0..2]) -join '.'
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$changedFiles = 0

Get-ChildItem -Path $docsDir -Recurse -Filter "*.html" | ForEach-Object {
    $orig = [System.IO.File]::ReadAllText($_.FullName, $utf8NoBom)
    $updated = $orig

    $updated = [regex]::Replace($updated, 'https://stevekk11\.github\.io/CDBurner10', $normalizedSiteUrl)
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/download/v\d+\.\d+\.\d+/CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "https://github.com/Stevekk11/CDBurner10/releases/download/v$shortVersion/CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/tag/v\d+\.\d+\.\d+', "https://github.com/Stevekk11/CDBurner10/releases/tag/v$shortVersion")
    $updated = [regex]::Replace($updated, '"softwareVersion"\s*:\s*"\d+\.\d+\.\d+"', "`"softwareVersion`": `"$shortVersion`"")
    $updated = [regex]::Replace($updated, 'CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, '(\.(?:css|js))\?v=\d+\.\d+\.\d+', "`$1?v=$shortVersion")
    $updated = [regex]::Replace($updated, '\bv\d+\.\d+\.\d+\b', "v$shortVersion")

    if ($updated -ne $orig) {
        [System.IO.File]::WriteAllText($_.FullName, $updated, $utf8NoBom)
        $changedFiles++
        Write-Host "Updated $($_.FullName) -> v$shortVersion"
    }
}

$robotsPath = Join-Path $docsDir "robots.txt"
if (Test-Path $robotsPath) {
    $origRobots = [System.IO.File]::ReadAllText($robotsPath, $utf8NoBom)
    $updatedRobots = [regex]::Replace($origRobots, 'https://stevekk11\.github\.io/CDBurner10', $normalizedSiteUrl)
    if ($updatedRobots -ne $origRobots) {
        [System.IO.File]::WriteAllText($robotsPath, $updatedRobots, $utf8NoBom)
        $changedFiles++
        Write-Host "Updated $robotsPath -> $normalizedSiteUrl"
    }
}

$shouldDeploy = (-not $SkipDeploy) -and ($Deploy -or -not [string]::IsNullOrWhiteSpace($env:CLOUDFLARE_API_TOKEN))

$sitemapPath = Join-Path $docsDir "sitemap.xml"
if (Test-Path $sitemapPath) {
    $sitemap = [System.IO.File]::ReadAllText($sitemapPath, $utf8NoBom)
    $updatedSitemap = [regex]::Replace($sitemap, 'https://stevekk11\.github\.io/CDBurner10', $normalizedSiteUrl)
    if ($changedFiles -gt 0 -or $shouldDeploy) {
        $today = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
        $updatedSitemap = [regex]::Replace($updatedSitemap, '<lastmod>\d{4}-\d{2}-\d{2}</lastmod>', "<lastmod>$today</lastmod>")
    }
    if ($updatedSitemap -ne $sitemap) {
        [System.IO.File]::WriteAllText($sitemapPath, $updatedSitemap, $utf8NoBom)
        Write-Host "Updated sitemap -> $normalizedSiteUrl (lastmod refreshed)"
    }
}

Write-Host "Website sync complete for v$shortVersion ($changedFiles file(s) updated)."

if ($shouldDeploy) {
    Write-Host "Deploying '$docsDir' to Cloudflare Pages project '$ProjectName' (branch '$Branch')..." -ForegroundColor Cyan

    $prevAccountId = $env:CLOUDFLARE_ACCOUNT_ID
    $prevErrorAction = $ErrorActionPreference
    try {
        if (-not [string]::IsNullOrWhiteSpace($AccountId)) {
            $env:CLOUDFLARE_ACCOUNT_ID = $AccountId
        }

        $ErrorActionPreference = "Continue"
        $wranglerCmd = Get-Command "wrangler" -ErrorAction SilentlyContinue
        if ($wranglerCmd) {
            & $wranglerCmd.Source pages deploy $docsDir "--project-name=$ProjectName" "--branch=$Branch" --commit-dirty=true
        } else {
            $npxCmd = Get-Command "npx.cmd" -ErrorAction SilentlyContinue
            if (-not $npxCmd) { $npxCmd = Get-Command "npx" -ErrorAction Stop }
            & $npxCmd.Source --yes wrangler pages deploy $docsDir "--project-name=$ProjectName" "--branch=$Branch" --commit-dirty=true
        }

        $deployExitCode = $LASTEXITCODE
        $ErrorActionPreference = $prevErrorAction
        if ($deployExitCode -ne 0) {
            throw "Cloudflare Pages deploy failed with exit code $deployExitCode."
        }
    }
    finally {
        $ErrorActionPreference = $prevErrorAction
        $env:CLOUDFLARE_ACCOUNT_ID = $prevAccountId
    }
} elseif (-not $SkipDeploy) {
    Write-Host "Skipping Cloudflare Pages deploy (pass -Deploy or set CLOUDFLARE_API_TOKEN to upload '$docsDir' to '$ProjectName')."
}
