param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$docsDir = Join-Path $repoRoot "docs"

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

    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/download/v\d+\.\d+\.\d+/CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "https://github.com/Stevekk11/CDBurner10/releases/download/v$shortVersion/CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/tag/v\d+\.\d+\.\d+', "https://github.com/Stevekk11/CDBurner10/releases/tag/v$shortVersion")
    $updated = [regex]::Replace($updated, '"softwareVersion"\s*:\s*"\d+\.\d+\.\d+"', "`"softwareVersion`": `"$shortVersion`"")
    $updated = [regex]::Replace($updated, 'CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, '\bv\d+\.\d+\.\d+\b', "v$shortVersion")

    if ($updated -ne $orig) {
        [System.IO.File]::WriteAllText($_.FullName, $updated, $utf8NoBom)
        $changedFiles++
        Write-Host "Updated $($_.FullName) -> v$shortVersion"
    }
}

if ($changedFiles -gt 0) {
    $sitemapPath = Join-Path $docsDir "sitemap.xml"
    if (Test-Path $sitemapPath) {
        $today = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
        $sitemap = [System.IO.File]::ReadAllText($sitemapPath, $utf8NoBom)
        $updatedSitemap = [regex]::Replace($sitemap, '<lastmod>\d{4}-\d{2}-\d{2}</lastmod>', "<lastmod>$today</lastmod>")
        if ($updatedSitemap -ne $sitemap) {
            [System.IO.File]::WriteAllText($sitemapPath, $updatedSitemap, $utf8NoBom)
            Write-Host "Updated sitemap lastmod -> $today"
        }
    }
}

Write-Host "Website sync complete for v$shortVersion ($changedFiles HTML file(s) updated)."
