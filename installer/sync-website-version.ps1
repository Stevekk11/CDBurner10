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

function Format-CommitHtml([string]$text) {
    $encoded = [System.Net.WebUtility]::HtmlEncode($text)
    return [regex]::Replace($encoded, '`([^`]+)`', '<code>$1</code>')
}

function Get-ReleaseTagsWithDates([string]$repositoryRoot) {
    $rawRefs = @(& git -C $repositoryRoot for-each-ref --sort=-v:refname --format="%(refname:short)|%(creatordate:short)" "refs/tags/v*" 2>$null)
    $list = [System.Collections.Generic.List[pscustomobject]]::new()
    foreach ($line in $rawRefs) {
        if ($line -match '^(v\d+\.\d+\.\d+)\|(\d{4}-\d{2}-\d{2})$') {
            $list.Add([pscustomobject]@{
                Tag     = $Matches[1]
                Version = $Matches[1].TrimStart('v')
                IsoDate = $Matches[2]
            })
        }
    }
    return @($list | Sort-Object { [version]$_.Version } -Descending)
}

function Get-ReleaseCardData([string]$targetRef, [string]$displayVer, [string]$prevTag, [string]$isoDate, [string]$repositoryRoot) {
    if ([string]::IsNullOrWhiteSpace($isoDate)) {
        $isoDate = (& git -C $repositoryRoot log -1 --format="%cs" $targetRef 2>$null).Trim()
    }
    if ([string]::IsNullOrWhiteSpace($isoDate)) {
        $isoDate = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
    }
    $parsedDate = [datetime]::ParseExact($isoDate, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
    $displayDate = $parsedDate.ToString("MMM d, yyyy", [System.Globalization.CultureInfo]::InvariantCulture)

    $range = if ($prevTag) { "$prevTag..$targetRef" } else { $targetRef }
    $subjects = @(& git -C $repositoryRoot log $range --no-merges --format="%s" 2>$null)

    $skipRegex = '^(?:Merge\b|Bump\b.*\bversion(?:\s+to)?\s+v?\d+\.\d+\.\d+(?:\.\d+)?$|Update website (?:links|release notes)\b|Sync website\b|Release v?\d+\.\d+\.\d+\b)'
    $fixedRegex = '^(?:fix(?:e[ds])?|resolve[ds]?|repair(?:ed)?|prevent(?:s|ed)?|correct(?:s|ed)?|patch(?:ed)?|avoid(?:s|ed)?|handle(?:s|d)?|recover(?:s|ed)?|hotfix)(?:\([^)]*\))?:?\b|\bfix(?:es|ed)?\b|\bfreeze[sd]?\b|\bcrash(?:es|ed)?\b|\bpersist(?:s|ed|ing)?\b'
    $newRegex = '^(?:feat(?:\([^)]*\))?:|add(?:s|ed|ing)?\b|implement(?:s|ed)?\b|introduce(?:s|d)?\b|create(?:s|d)?\b|support(?:s|ed)?\b|enable(?:s|d)?\b|new\b)'

    $newItems = [System.Collections.Generic.List[string]]::new()
    $improvedItems = [System.Collections.Generic.List[string]]::new()
    $fixedItems = [System.Collections.Generic.List[string]]::new()

    foreach ($subject in $subjects) {
        $trimmed = $subject.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed -match $skipRegex) {
            continue
        }

        $clean = $trimmed -replace ',\s*(?:bump|release)\s+(?:to\s+)?v?\d+\.\d+\.\d+.*$', '' -replace '\s+and\s+release\s+v?\d+\.\d+\.\d+.*$', ''
        $clean = $clean.Trim()
        if ([string]::IsNullOrWhiteSpace($clean)) {
            continue
        }

        $category = if ($clean -match $fixedRegex) {
            'Fixed'
        } elseif ($clean -match $newRegex) {
            'New'
        } else {
            'Improved'
        }

        $clean = $clean -replace '^(?:feat|fix|perf|refactor|docs|style|chore|improve)(?:\([^)]*\))?:\s*', ''
        if ($clean.Length -gt 1) {
            $clean = $clean.Substring(0, 1).ToUpperInvariant() + $clean.Substring(1)
        }

        switch ($category) {
            'New'   { $newItems.Add($clean) }
            'Fixed' { $fixedItems.Add($clean) }
            default { $improvedItems.Add($clean) }
        }
    }

    if ($newItems.Count -eq 0 -and $improvedItems.Count -eq 0 -and $fixedItems.Count -eq 0) {
        $improvedItems.Add("Maintenance and stability release for v$displayVer.")
    }

    $summaryParts = [System.Collections.Generic.List[string]]::new()
    if ($newItems.Count -gt 0) { $summaryParts.Add("$($newItems.Count) new") }
    if ($improvedItems.Count -gt 0) { $summaryParts.Add("$($improvedItems.Count) improved") }
    if ($fixedItems.Count -gt 0) { $summaryParts.Add("$($fixedItems.Count) fixed") }
    $sinceLabel = if ($prevTag) { " since $prevTag" } else { "" }
    $summaryText = "Changes shipped in CDBurner10 v$displayVer$sinceLabel ($($summaryParts -join ', '))."

    return [pscustomobject]@{
        Version     = $displayVer
        IsoDate     = $isoDate
        DisplayDate = $displayDate
        SummaryText = $summaryText
        NewItems    = $newItems
        Improved    = $improvedItems
        FixedItems  = $fixedItems
    }
}

function Format-ReleaseCardInnerHtml($cardData, [string]$headingId, [string]$headingTitle, [bool]$animateBadge, [string]$indent = "              ") {
    $badgeClass = if ($animateBadge) { "release-badge" } else { "release-badge release-badge--static" }
    $listLines = [System.Collections.Generic.List[string]]::new()
    foreach ($item in $cardData.NewItems) {
        $listLines.Add("$indent  <li class=`"release-change-item`">")
        $listLines.Add("$indent    <span class=`"release-tag new`">New</span>")
        $listLines.Add("$indent    <span>$(Format-CommitHtml $item)</span>")
        $listLines.Add("$indent  </li>")
    }
    foreach ($item in $cardData.Improved) {
        $listLines.Add("$indent  <li class=`"release-change-item`">")
        $listLines.Add("$indent    <span class=`"release-tag improved`">Improved</span>")
        $listLines.Add("$indent    <span>$(Format-CommitHtml $item)</span>")
        $listLines.Add("$indent  </li>")
    }
    foreach ($item in $cardData.FixedItems) {
        $listLines.Add("$indent  <li class=`"release-change-item`">")
        $listLines.Add("$indent    <span class=`"release-tag fixed`">Fixed</span>")
        $listLines.Add("$indent    <span>$(Format-CommitHtml $item)</span>")
        $listLines.Add("$indent  </li>")
    }

    $lines = @(
        "$indent<header class=`"release-card-header`">"
        "$indent  <div>"
        "$indent    <div class=`"release-meta-row`">"
        "$indent      <span class=`"release-version-pill`">v$($cardData.Version)</span>"
        "$indent      <time class=`"release-date`" datetime=`"$($cardData.IsoDate)`">$($cardData.DisplayDate)</time>"
        "$indent    </div>"
        "$indent    <h2 class=`"release-card-title`" id=`"$headingId`">$headingTitle</h2>"
        "$indent  </div>"
        "$indent  <div class=`"$badgeClass`" aria-hidden=`"true`">"
        "$indent    <span class=`"release-balloon`">🎈</span>"
        "$indent  </div>"
        "$indent</header>"
        ""
        "$indent<p class=`"release-summary`">"
        "$indent  $(Format-CommitHtml $cardData.SummaryText)"
        "$indent</p>"
        ""
        "$indent<ul class=`"release-changes`">"
    ) + $listLines + @(
        "$indent</ul>"
    )
    return ($lines -join "`r`n")
}

function Get-ReleaseNotesBlock([string]$targetShortVersion, [string]$repositoryRoot, $releaseTags) {
    $desiredTag = "v$targetShortVersion"
    $targetRef = "HEAD"
    $prevTag = $null
    $isoDate = $null

    for ($i = 0; $i -lt $releaseTags.Count; $i++) {
        if ($releaseTags[$i].Tag -eq $desiredTag) {
            $targetRef = $desiredTag
            $isoDate = $releaseTags[$i].IsoDate
            if (($i + 1) -lt $releaseTags.Count) {
                $prevTag = $releaseTags[$i + 1].Tag
            }
            break
        }
    }
    if ($targetRef -eq "HEAD" -and $releaseTags.Count -gt 0) {
        $prevTag = $releaseTags[0].Tag
    }

    $cardData = Get-ReleaseCardData -targetRef $targetRef -displayVer $targetShortVersion -prevTag $prevTag -isoDate $isoDate -repositoryRoot $repositoryRoot
    $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId "release-heading" -headingTitle "Latest Release Notes" -animateBadge $true -indent "              "
    return "<!-- RELEASE_NOTES_START -->`r`n$innerHtml`r`n              <!-- RELEASE_NOTES_END -->"
}

function Get-ReleaseHistoryBlock([string]$targetShortVersion, [string]$repositoryRoot, $releaseTags) {
    $entries = [System.Collections.Generic.List[pscustomobject]]::new()
    $desiredTag = "v$targetShortVersion"
    $hasDesiredTag = @($releaseTags | Where-Object { $_.Tag -eq $desiredTag }).Count -gt 0

    if (-not $hasDesiredTag) {
        $prevForHead = if ($releaseTags.Count -gt 0) { $releaseTags[0].Tag } else { $null }
        $entries.Add([pscustomobject]@{
            Ref     = "HEAD"
            Version = $targetShortVersion
            PrevTag = $prevForHead
            IsoDate = $null
        })
    }

    for ($i = 0; $i -lt $releaseTags.Count; $i++) {
        $prev = if (($i + 1) -lt $releaseTags.Count) { $releaseTags[$i + 1].Tag } else { $null }
        $entries.Add([pscustomobject]@{
            Ref     = $releaseTags[$i].Tag
            Version = $releaseTags[$i].Version
            PrevTag = $prev
            IsoDate = $releaseTags[$i].IsoDate
        })
    }

    $cardBlocks = [System.Collections.Generic.List[string]]::new()
    for ($idx = 0; $idx -lt $entries.Count; $idx++) {
        $entry = $entries[$idx]
        $isLatest = ($idx -eq 0)
        $cardData = Get-ReleaseCardData -targetRef $entry.Ref -displayVer $entry.Version -prevTag $entry.PrevTag -isoDate $entry.IsoDate -repositoryRoot $repositoryRoot
        $slug = $entry.Version -replace '\.', '-'
        $headingId = "release-v$slug"
        $title = "CDBurner10 v$($entry.Version)"
        $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId $headingId -headingTitle $title -animateBadge $isLatest -indent "              "

        $ctaHtml = if ($isLatest) {
            "<a href=`"https://github.com/Stevekk11/CDBurner10/releases/download/v$($entry.Version)/CDBurner10-$($entry.Version)-win-x64.msi`" class=`"release-cta-btn`">Download v$($entry.Version) 🎈</a>"
        } else {
            "<a href=`"#v$($entry.Version)`" class=`"release-changelog-link`">#v$($entry.Version)</a>"
        }

        $cardHtml = @(
            "          <div class=`"release-card-frame`" id=`"v$($entry.Version)`">"
            "            <article class=`"release-card`" aria-labelledby=`"$headingId`">"
            "              <div class=`"release-accent-banner`" aria-hidden=`"true`"></div>"
            "              <div class=`"release-card-body`">"
            $innerHtml
            "                <footer class=`"release-card-footer`">"
            "                  <div class=`"release-footer-links`">"
            "                    <a href=`"https://github.com/Stevekk11/CDBurner10/releases/tag/v$($entry.Version)`" class=`"release-changelog-link`">View on GitHub &rarr;</a>"
            "                  </div>"
            "                  $ctaHtml"
            "                </footer>"
            "              </div>"
            "            </article>"
            "          </div>"
        ) -join "`r`n"

        $cardBlocks.Add($cardHtml)
    }

    return "<!-- RELEASE_HISTORY_START -->`r`n$($cardBlocks -join "`r`n")`r`n          <!-- RELEASE_HISTORY_END -->"
}

function Get-UpscalerReleaseTagsWithDates([string]$repositoryRoot) {
    $rawRefs = @(& git -C $repositoryRoot for-each-ref --sort=-v:refname --format="%(refname:short)|%(creatordate:short)" "refs/tags/upscaler-v*" 2>$null)
    $list = [System.Collections.Generic.List[pscustomobject]]::new()
    foreach ($line in $rawRefs) {
        if ($line -match '^(upscaler-v(\d+\.\d+\.\d+))\|(\d{4}-\d{2}-\d{2})$') {
            $list.Add([pscustomobject]@{
                Tag     = $Matches[1]
                Version = $Matches[2]
                IsoDate = $Matches[3]
            })
        }
    }
    return @($list | Sort-Object { [version]$_.Version } -Descending)
}

function Get-UpscalerReleaseNotesBlock([string]$repositoryRoot, $upscalerTags) {
    $latest = if ($upscalerTags.Count -gt 0) { $upscalerTags[0] } else { $null }
    if ($null -eq $latest) {
        return "<!-- UPSCALER_RELEASE_NOTES_START -->`r`n<!-- UPSCALER_RELEASE_NOTES_END -->"
    }
    $prevTag = if ($upscalerTags.Count -gt 1) { $upscalerTags[1].Tag } else { $null }
    $isoDate = $latest.IsoDate
    $parsedDate = [datetime]::ParseExact($isoDate, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
    $displayDate = $parsedDate.ToString("MMM d, yyyy", [System.Globalization.CultureInfo]::InvariantCulture)

    $range = if ($prevTag) { "$prevTag..$($latest.Tag)" } else { $latest.Tag }
    $subjects = @(& git -C $repositoryRoot log $range --no-merges --format="%s" -- "src/CDBurner10.Upscaler" "installer/build-upscaler-msi.ps1" "installer/Upscaler.wxs" ".github/workflows/release-upscaler-msi.yml" 2>$null)

    $fixedRegex = '^(?:fix(?:e[ds])?|resolve[ds]?|repair(?:ed)?|prevent(?:s|ed)?|correct(?:s|ed)?|patch(?:ed)?|avoid(?:s|ed)?|handle(?:s|d)?|recover(?:s|ed)?|hotfix)(?:\([^)]*\))?:?\b|\bfix(?:es|ed)?\b|\bfreeze[sd]?\b|\bcrash(?:es|ed)?\b|\bpersist(?:s|ed|ing)?\b'
    $newRegex = '^(?:feat(?:\([^)]*\))?:|add(?:s|ed|ing)?\b|implement(?:s|ed)?\b|introduce(?:s|d)?\b|create(?:s|d)?\b|support(?:s|ed)?\b|enable(?:s|d)?\b|new\b)'

    $newItems = [System.Collections.Generic.List[string]]::new()
    $improvedItems = [System.Collections.Generic.List[string]]::new()
    $fixedItems = [System.Collections.Generic.List[string]]::new()

    foreach ($subject in $subjects) {
        $clean = $subject.Trim()
        if ([string]::IsNullOrWhiteSpace($clean) -or $clean -match '^Merge\b') { continue }
        $category = if ($clean -match $fixedRegex) { 'Fixed' } elseif ($clean -match $newRegex) { 'New' } else { 'Improved' }
        $clean = $clean -replace '^(?:feat|fix|perf|refactor|docs|style|chore|improve)(?:\([^)]*\))?:\s*', ''
        if ($clean.Length -gt 1) { $clean = $clean.Substring(0, 1).ToUpperInvariant() + $clean.Substring(1) }
        switch ($category) {
            'New'   { $newItems.Add($clean) }
            'Fixed' { $fixedItems.Add($clean) }
            default { $improvedItems.Add($clean) }
        }
    }
    if ($newItems.Count -eq 0 -and $improvedItems.Count -eq 0 -and $fixedItems.Count -eq 0) {
        $improvedItems.Add("Maintenance and stability release for upscaler-v$($latest.Version).")
    }

    $summaryParts = [System.Collections.Generic.List[string]]::new()
    if ($newItems.Count -gt 0) { $summaryParts.Add("$($newItems.Count) new") }
    if ($improvedItems.Count -gt 0) { $summaryParts.Add("$($improvedItems.Count) improved") }
    if ($fixedItems.Count -gt 0) { $summaryParts.Add("$($fixedItems.Count) fixed") }
    $sinceLabel = if ($prevTag) { " since $prevTag" } else { "" }
    $summaryText = "Changes shipped in CDBurner10 Upscaler v$($latest.Version)$sinceLabel ($($summaryParts -join ', '))."

    $cardData = [pscustomobject]@{
        Version     = $latest.Version
        IsoDate     = $isoDate
        DisplayDate = $displayDate
        SummaryText = $summaryText
        NewItems    = $newItems
        Improved    = $improvedItems
        FixedItems  = $fixedItems
    }

    $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId "upscaler-release-heading" -headingTitle "Upscaler Release Notes" -animateBadge $true -indent "                "
    $innerHtml = $innerHtml -replace '<span class="release-version-pill">v', '<span class="release-version-pill">upscaler-v'
    $innerHtml = $innerHtml -replace '<span class="release-balloon">🎈</span>', '<span class="release-balloon">✨</span>'
    return "<!-- UPSCALER_RELEASE_NOTES_START -->`r`n$innerHtml`r`n                <!-- UPSCALER_RELEASE_NOTES_END -->"
}

$releaseTags = Get-ReleaseTagsWithDates -repositoryRoot $repoRoot
$upscalerTags = Get-UpscalerReleaseTagsWithDates -repositoryRoot $repoRoot
$releaseNotesBlock = Get-ReleaseNotesBlock -targetShortVersion $shortVersion -repositoryRoot $repoRoot -releaseTags $releaseTags
$upscalerReleaseNotesBlock = Get-UpscalerReleaseNotesBlock -repositoryRoot $repoRoot -upscalerTags $upscalerTags
$releaseHistoryBlock = Get-ReleaseHistoryBlock -targetShortVersion $shortVersion -repositoryRoot $repoRoot -releaseTags $releaseTags

Get-ChildItem -Path $docsDir -Recurse -Filter "*.html" | ForEach-Object {
    $orig = [System.IO.File]::ReadAllText($_.FullName, $utf8NoBom)
    $updated = $orig

    $updated = [regex]::Replace($updated, 'https://stevekk11\.github\.io/CDBurner10', $normalizedSiteUrl)
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/download/v\d+\.\d+\.\d+/CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "https://github.com/Stevekk11/CDBurner10/releases/download/v$shortVersion/CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/download/v\d+\.\d+\.\d+/CDBurner10-\d+\.\d+\.\d+-win-x64-portable\.zip', "https://github.com/Stevekk11/CDBurner10/releases/download/v$shortVersion/CDBurner10-$shortVersion-win-x64-portable.zip")
    $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/tag/v\d+\.\d+\.\d+', "https://github.com/Stevekk11/CDBurner10/releases/tag/v$shortVersion")
    $updated = [regex]::Replace($updated, '"softwareVersion"\s*:\s*"\d+\.\d+\.\d+"', "`"softwareVersion`": `"$shortVersion`"")
    $updated = [regex]::Replace($updated, 'CDBurner10-\d+\.\d+\.\d+-win-x64\.msi', "CDBurner10-$shortVersion-win-x64.msi")
    $updated = [regex]::Replace($updated, 'CDBurner10-\d+\.\d+\.\d+-win-x64-portable\.zip', "CDBurner10-$shortVersion-win-x64-portable.zip")
    $updated = [regex]::Replace($updated, '(\.(?:css|js))\?v=\d+\.\d+\.\d+', "`$1?v=$shortVersion")
    $updated = [regex]::Replace($updated, '(?<!upscaler-)\bv\d+\.\d+\.\d+\b', "v$shortVersion")
    if ($upscalerTags.Count -gt 0) {
        $uv = $upscalerTags[0].Version
        $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/download/upscaler-v\d+\.\d+\.\d+/CDBurner10-Upscaler-\d+\.\d+\.\d+-win-x64\.msi', "https://github.com/Stevekk11/CDBurner10/releases/download/upscaler-v$uv/CDBurner10-Upscaler-$uv-win-x64.msi")
        $updated = [regex]::Replace($updated, 'https://github\.com/Stevekk11/CDBurner10/releases/tag/upscaler-v\d+\.\d+\.\d+', "https://github.com/Stevekk11/CDBurner10/releases/tag/upscaler-v$uv")
    }

    if ($_.FullName -eq (Join-Path $docsDir "index.html") -and $updated -match '(?s)<!-- RELEASE_NOTES_START -->.*?<!-- RELEASE_NOTES_END -->') {
        $updated = [regex]::Replace($updated, '(?s)<!-- RELEASE_NOTES_START -->.*?<!-- RELEASE_NOTES_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $releaseNotesBlock })
    }
    if ($_.FullName -eq (Join-Path $docsDir "index.html") -and $updated -match '(?s)<!-- UPSCALER_RELEASE_NOTES_START -->.*?<!-- UPSCALER_RELEASE_NOTES_END -->') {
        $updated = [regex]::Replace($updated, '(?s)<!-- UPSCALER_RELEASE_NOTES_START -->.*?<!-- UPSCALER_RELEASE_NOTES_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $upscalerReleaseNotesBlock })
    }
    if ($_.FullName -eq (Join-Path $docsDir "releases\index.html") -and $updated -match '(?s)<!-- RELEASE_HISTORY_START -->.*?<!-- RELEASE_HISTORY_END -->') {
        $updated = [regex]::Replace($updated, '(?s)<!-- RELEASE_HISTORY_START -->.*?<!-- RELEASE_HISTORY_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $releaseHistoryBlock })
    }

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
