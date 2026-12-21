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

function Escape-XmlText([string]$text) {
    return [System.Security.SecurityElement]::Escape($text)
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

function Get-ReleaseCardData {
    param(
        [string]$targetRef,
        [string]$displayVer,
        [string]$prevTag,
        [string]$isoDate,
        [string]$repositoryRoot,
        [string]$productName = "CDBurner10",
        [string[]]$pathFilters = @()
    )

    if ([string]::IsNullOrWhiteSpace($isoDate)) {
        $isoDate = (& git -C $repositoryRoot log -1 --format="%cs" $targetRef 2>$null).Trim()
    }
    if ([string]::IsNullOrWhiteSpace($isoDate)) {
        $isoDate = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
    }
    $parsedDate = [datetime]::ParseExact($isoDate, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
    $displayDate = $parsedDate.ToString("MMM d, yyyy", [System.Globalization.CultureInfo]::InvariantCulture)

    $range = if ($prevTag) { "$prevTag..$targetRef" } else { $targetRef }
    $logArgs = @('-C', $repositoryRoot, 'log', $range, '--no-merges', '--format=%s')
    if ($pathFilters.Count -gt 0) {
        $logArgs += '--'
        $logArgs += $pathFilters
    }
    $subjects = @(& git @logArgs 2>$null)

    $skipRegex = '^(?:Merge\b|Bump\b.*\bversion(?:\s+to)?\s+v?\d+\.\d+\.\d+(?:\.\d+)?$|Update website (?:links|release notes)\b|Sync website\b|Release v?\d+\.\d+\.\d+\b|Add token$|Update README(?:\.md)?$|Minor styling$|Add CONTRIBUTING\.md$|Add Star History\b|(?:Add|Simplify) GitHub issue templates\b)'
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
        $improvedItems.Add("Maintenance and stability release for $productName v$displayVer.")
    }

    $summaryParts = [System.Collections.Generic.List[string]]::new()
    if ($newItems.Count -gt 0) { $summaryParts.Add("$($newItems.Count) new") }
    if ($improvedItems.Count -gt 0) { $summaryParts.Add("$($improvedItems.Count) improved") }
    if ($fixedItems.Count -gt 0) { $summaryParts.Add("$($fixedItems.Count) fixed") }
    $sinceLabel = if ($prevTag) { " since $prevTag" } else { "" }
    $summaryText = "Changes shipped in $productName v$displayVer$sinceLabel ($($summaryParts -join ', '))."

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

function Format-ReleaseCardInnerHtml {
    param(
        $cardData,
        [string]$headingId,
        [string]$headingTitle,
        [bool]$animateBadge,
        [string]$indent = "              ",
        [string]$headingTag = "h2",
        [string]$versionPrefix = "v",
        [string]$badgeIcon = "🎈"
    )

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
        "$indent      <span class=`"release-version-pill`">$versionPrefix$($cardData.Version)</span>"
        "$indent      <time class=`"release-date`" datetime=`"$($cardData.IsoDate)`">$($cardData.DisplayDate)</time>"
        "$indent    </div>"
        "$indent    <$headingTag class=`"release-card-title`" id=`"$headingId`">$headingTitle</$headingTag>"
        "$indent  </div>"
        "$indent  <div class=`"$badgeClass`" aria-hidden=`"true`">"
        "$indent    <span class=`"release-balloon`">$badgeIcon</span>"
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

function Get-MainReleaseEntries([string]$targetShortVersion, $releaseTags) {
    $entries = [System.Collections.Generic.List[pscustomobject]]::new()
    $desiredTag = "v$targetShortVersion"
    $hasDesiredTag = @($releaseTags | Where-Object { $_.Tag -eq $desiredTag }).Count -gt 0

    if (-not $hasDesiredTag) {
        $prevForHead = if ($releaseTags.Count -gt 0) { $releaseTags[0].Tag } else { $null }
        $entries.Add([pscustomobject]@{
            Ref     = "HEAD"
            Tag     = $desiredTag
            Version = $targetShortVersion
            PrevTag = $prevForHead
            IsoDate = $null
        })
    }

    for ($i = 0; $i -lt $releaseTags.Count; $i++) {
        $prev = if (($i + 1) -lt $releaseTags.Count) { $releaseTags[$i + 1].Tag } else { $null }
        $entries.Add([pscustomobject]@{
            Ref     = $releaseTags[$i].Tag
            Tag     = $releaseTags[$i].Tag
            Version = $releaseTags[$i].Version
            PrevTag = $prev
            IsoDate = $releaseTags[$i].IsoDate
        })
    }
    return @($entries)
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
    $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId "release-heading" -headingTitle "Latest Release Notes" -animateBadge $true -indent "              " -headingTag "h2" -versionPrefix "v" -badgeIcon "🎈"
    return "<!-- RELEASE_NOTES_START -->`r`n$innerHtml`r`n              <!-- RELEASE_NOTES_END -->"
}

function Get-UpscalerReleaseNotesBlock([string]$repositoryRoot, $upscalerTags) {
    $latest = if ($upscalerTags.Count -gt 0) { $upscalerTags[0] } else { $null }
    if ($null -eq $latest) {
        return "<!-- UPSCALER_RELEASE_NOTES_START -->`r`n<!-- UPSCALER_RELEASE_NOTES_END -->"
    }
    $prevTag = if ($upscalerTags.Count -gt 1) { $upscalerTags[1].Tag } else { $null }
    $pathFilters = @("src/CDBurner10.Upscaler", "installer/build-upscaler-msi.ps1", "installer/Upscaler.wxs", ".github/workflows/release-upscaler-msi.yml")
    $cardData = Get-ReleaseCardData -targetRef $latest.Tag -displayVer $latest.Version -prevTag $prevTag -isoDate $latest.IsoDate -repositoryRoot $repositoryRoot -productName "CDBurner10 Upscaler" -pathFilters $pathFilters
    $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId "upscaler-release-heading" -headingTitle "Upscaler Release Notes" -animateBadge $true -indent "                " -headingTag "h2" -versionPrefix "upscaler-v" -badgeIcon "✨"
    return "<!-- UPSCALER_RELEASE_NOTES_START -->`r`n$innerHtml`r`n                <!-- UPSCALER_RELEASE_NOTES_END -->"
}

function Get-ReleaseIndexBlock($mainEntries, $upscalerTags) {
    $mainLinks = [System.Collections.Generic.List[string]]::new()
    foreach ($entry in $mainEntries) {
        $mainLinks.Add("              <li><a href=`"#v$($entry.Version)`" class=`"release-index-link`">v$($entry.Version)</a></li>")
    }

    $upscalerGroup = @()
    if ($upscalerTags.Count -gt 0) {
        $upscalerLinks = [System.Collections.Generic.List[string]]::new()
        foreach ($ut in $upscalerTags) {
            $upscalerLinks.Add("              <li><a href=`"#upscaler-v$($ut.Version)`" class=`"release-index-link release-index-link--upscaler`">upscaler-v$($ut.Version)</a></li>")
        }
        $upscalerGroup = @(
            "            <div class=`"release-index-group`">"
            "              <a href=`"#upscaler-releases`" class=`"release-index-label release-index-label--upscaler`">Upscaler ($($upscalerTags.Count))</a>"
            "              <ul class=`"release-index-list`">"
        ) + $upscalerLinks + @(
            "              </ul>"
            "            </div>"
        )
    }

    $lines = @(
        "<!-- RELEASE_INDEX_START -->"
        "          <nav class=`"release-index`" aria-label=`"Jump to version`">"
        "            <div class=`"release-index-group`">"
        "              <a href=`"#main-releases`" class=`"release-index-label`">CDBurner10 ($($mainEntries.Count))</a>"
        "              <ul class=`"release-index-list`">"
    ) + $mainLinks + @(
        "              </ul>"
        "            </div>"
    ) + $upscalerGroup + @(
        "          </nav>"
        "          <!-- RELEASE_INDEX_END -->"
    )
    return ($lines -join "`r`n")
}

function Get-ReleaseHistoryDataAndBlock($mainEntries, [string]$repositoryRoot) {
    $cardBlocks = [System.Collections.Generic.List[string]]::new()
    $feedRecords = [System.Collections.Generic.List[pscustomobject]]::new()

    for ($idx = 0; $idx -lt $mainEntries.Count; $idx++) {
        $entry = $mainEntries[$idx]
        $isLatest = ($idx -eq 0)
        $cardData = Get-ReleaseCardData -targetRef $entry.Ref -displayVer $entry.Version -prevTag $entry.PrevTag -isoDate $entry.IsoDate -repositoryRoot $repositoryRoot
        $feedRecords.Add([pscustomobject]@{
            Product  = "CDBurner10"
            Tag      = "v$($entry.Version)"
            Anchor   = "v$($entry.Version)"
            Version  = $entry.Version
            CardData = $cardData
            GitHub   = "https://github.com/Stevekk11/CDBurner10/releases/tag/v$($entry.Version)"
        })

        $slug = $entry.Version -replace '\.', '-'
        $headingId = "release-v$slug"
        $title = "CDBurner10 v$($entry.Version)"
        $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId $headingId -headingTitle $title -animateBadge $isLatest -indent "                " -headingTag "h3" -versionPrefix "v" -badgeIcon "🎈"

        $extraLinks = if ($isLatest) {
            "`r`n                    <a href=`"https://github.com/Stevekk11/CDBurner10/releases/download/v$($entry.Version)/CDBurner10-$($entry.Version)-win-x64-portable.zip`" class=`"release-changelog-link`">Portable ZIP &rarr;</a>"
        } else {
            ""
        }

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
            "                    <a href=`"https://github.com/Stevekk11/CDBurner10/releases/tag/v$($entry.Version)`" class=`"release-changelog-link`">View on GitHub &rarr;</a>$extraLinks"
            "                  </div>"
            "                  $ctaHtml"
            "                </footer>"
            "              </div>"
            "            </article>"
            "          </div>"
        ) -join "`r`n"

        $cardBlocks.Add($cardHtml)
    }

    $block = "<!-- RELEASE_HISTORY_START -->`r`n$($cardBlocks -join "`r`n")`r`n          <!-- RELEASE_HISTORY_END -->"
    return [pscustomobject]@{
        Block       = $block
        FeedRecords = @($feedRecords)
    }
}

function Get-UpscalerHistoryDataAndBlock($upscalerTags, [string]$repositoryRoot) {
    $cardBlocks = [System.Collections.Generic.List[string]]::new()
    $feedRecords = [System.Collections.Generic.List[pscustomobject]]::new()
    $pathFilters = @("src/CDBurner10.Upscaler", "installer/build-upscaler-msi.ps1", "installer/Upscaler.wxs", ".github/workflows/release-upscaler-msi.yml")

    for ($idx = 0; $idx -lt $upscalerTags.Count; $idx++) {
        $entry = $upscalerTags[$idx]
        $prevTag = if (($idx + 1) -lt $upscalerTags.Count) { $upscalerTags[$idx + 1].Tag } else { $null }
        $isLatest = ($idx -eq 0)
        $cardData = Get-ReleaseCardData -targetRef $entry.Tag -displayVer $entry.Version -prevTag $prevTag -isoDate $entry.IsoDate -repositoryRoot $repositoryRoot -productName "CDBurner10 Upscaler" -pathFilters $pathFilters
        $feedRecords.Add([pscustomobject]@{
            Product  = "CDBurner10 Upscaler"
            Tag      = $entry.Tag
            Anchor   = $entry.Tag
            Version  = $entry.Version
            CardData = $cardData
            GitHub   = "https://github.com/Stevekk11/CDBurner10/releases/tag/$($entry.Tag)"
        })

        $slug = $entry.Version -replace '\.', '-'
        $headingId = "release-upscaler-v$slug"
        $title = "CDBurner10 Upscaler v$($entry.Version)"
        $innerHtml = Format-ReleaseCardInnerHtml -cardData $cardData -headingId $headingId -headingTitle $title -animateBadge $isLatest -indent "                " -headingTag "h3" -versionPrefix "upscaler-v" -badgeIcon "✨"

        $ctaHtml = if ($isLatest) {
            "<a href=`"https://github.com/Stevekk11/CDBurner10/releases/download/$($entry.Tag)/CDBurner10-Upscaler-$($entry.Version)-win-x64.msi`" class=`"release-cta-btn`">Download Upscaler ✨</a>"
        } else {
            "<a href=`"#$($entry.Tag)`" class=`"release-changelog-link`">#$($entry.Tag)</a>"
        }

        $cardHtml = @(
            "          <div class=`"release-card-frame release-card-frame--green`" id=`"$($entry.Tag)`">"
            "            <article class=`"release-card`" aria-labelledby=`"$headingId`">"
            "              <div class=`"release-accent-banner`" aria-hidden=`"true`"></div>"
            "              <div class=`"release-card-body`">"
            $innerHtml
            "                <footer class=`"release-card-footer`">"
            "                  <div class=`"release-footer-links`">"
            "                    <a href=`"https://github.com/Stevekk11/CDBurner10/releases/tag/$($entry.Tag)`" class=`"release-changelog-link`">View on GitHub &rarr;</a>"
            "                  </div>"
            "                  $ctaHtml"
            "                </footer>"
            "              </div>"
            "            </article>"
            "          </div>"
        ) -join "`r`n"

        $cardBlocks.Add($cardHtml)
    }

    $block = "<!-- UPSCALER_HISTORY_START -->`r`n$($cardBlocks -join "`r`n")`r`n          <!-- UPSCALER_HISTORY_END -->"
    return [pscustomobject]@{
        Block       = $block
        FeedRecords = @($feedRecords)
    }
}

function Get-RssFeedXml([string]$siteRootUrl, $records, [int]$maxItems = 25) {
    $sorted = @($records | Sort-Object -Property @{ Expression = { $_.CardData.IsoDate }; Descending = $true }, @{ Expression = { [version]$_.Version }; Descending = $true } | Select-Object -First $maxItems)

    $lastBuildDate = if ($sorted.Count -gt 0) {
        [datetime]::ParseExact($sorted[0].CardData.IsoDate, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture).ToString("ddd, dd MMM yyyy 00:00:00 'GMT'", [System.Globalization.CultureInfo]::InvariantCulture)
    } else {
        (Get-Date).ToUniversalTime().ToString("r", [System.Globalization.CultureInfo]::InvariantCulture)
    }

    $itemsXml = [System.Collections.Generic.List[string]]::new()
    foreach ($rec in $sorted) {
        $cd = $rec.CardData
        $pubDate = [datetime]::ParseExact($cd.IsoDate, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture).ToString("ddd, dd MMM yyyy 00:00:00 'GMT'", [System.Globalization.CultureInfo]::InvariantCulture)
        $link = "$siteRootUrl/releases/#$($rec.Anchor)"
        $title = "$($rec.Product) v$($rec.Version)"

        $descLines = [System.Collections.Generic.List[string]]::new()
        $descLines.Add("<p>$([System.Net.WebUtility]::HtmlEncode($cd.SummaryText))</p>")
        $descLines.Add("<ul>")
        foreach ($item in $cd.NewItems) {
            $descLines.Add("<li><strong>New:</strong> $(Format-CommitHtml $item)</li>")
        }
        foreach ($item in $cd.Improved) {
            $descLines.Add("<li><strong>Improved:</strong> $(Format-CommitHtml $item)</li>")
        }
        foreach ($item in $cd.FixedItems) {
            $descLines.Add("<li><strong>Fixed:</strong> $(Format-CommitHtml $item)</li>")
        }
        $descLines.Add("</ul>")
        $descLines.Add("<p><a href=`"$($rec.GitHub)`">View release on GitHub</a></p>")
        $descHtml = $descLines -join ""

        $itemsXml.Add("    <item>")
        $itemsXml.Add("      <title>$(Escape-XmlText $title)</title>")
        $itemsXml.Add("      <link>$(Escape-XmlText $link)</link>")
        $itemsXml.Add("      <guid isPermaLink=`"true`">$(Escape-XmlText $link)</guid>")
        $itemsXml.Add("      <pubDate>$pubDate</pubDate>")
        $itemsXml.Add("      <category>$(Escape-XmlText $rec.Product)</category>")
        $itemsXml.Add("      <description>$(Escape-XmlText $descHtml)</description>")
        $itemsXml.Add("    </item>")
    }

    $lines = @(
        '<?xml version="1.0" encoding="UTF-8"?>'
        '<rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom">'
        '  <channel>'
        '    <title>CDBurner10 Changelog &amp; Release Notes</title>'
        "    <link>$(Escape-XmlText "$siteRootUrl/releases/")</link>"
        '    <description>Latest CDBurner10 and CDBurner10 Upscaler releases — New, Improved, and Fixed notes for Windows 10 and 11.</description>'
        '    <language>en-us</language>'
        "    <lastBuildDate>$lastBuildDate</lastBuildDate>"
        "    <atom:link href=`"$(Escape-XmlText "$siteRootUrl/releases/feed.xml")`" rel=`"self`" type=`"application/rss+xml`" />"
    ) + $itemsXml + @(
        '  </channel>'
        '</rss>'
    )
    return ($lines -join "`r`n") + "`r`n"
}

$releaseTags = Get-ReleaseTagsWithDates -repositoryRoot $repoRoot
$upscalerTags = Get-UpscalerReleaseTagsWithDates -repositoryRoot $repoRoot
$mainEntries = Get-MainReleaseEntries -targetShortVersion $shortVersion -releaseTags $releaseTags
$releaseNotesBlock = Get-ReleaseNotesBlock -targetShortVersion $shortVersion -repositoryRoot $repoRoot -releaseTags $releaseTags
$upscalerReleaseNotesBlock = Get-UpscalerReleaseNotesBlock -repositoryRoot $repoRoot -upscalerTags $upscalerTags
$releaseIndexBlock = Get-ReleaseIndexBlock -mainEntries $mainEntries -upscalerTags $upscalerTags
$mainHistoryResult = Get-ReleaseHistoryDataAndBlock -mainEntries $mainEntries -repositoryRoot $repoRoot
$upscalerHistoryResult = Get-UpscalerHistoryDataAndBlock -upscalerTags $upscalerTags -repositoryRoot $repoRoot
$allFeedRecords = @($mainHistoryResult.FeedRecords) + @($upscalerHistoryResult.FeedRecords)
$latestReleaseIsoDate = @($allFeedRecords | Sort-Object -Property @{ Expression = { $_.CardData.IsoDate }; Descending = $true } | Select-Object -First 1).CardData.IsoDate
if ([string]::IsNullOrWhiteSpace($latestReleaseIsoDate)) {
    $latestReleaseIsoDate = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd")
}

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
    if ($_.FullName -eq (Join-Path $docsDir "releases\index.html")) {
        $updated = [regex]::Replace($updated, '"dateModified"\s*:\s*"\d{4}-\d{2}-\d{2}"', "`"dateModified`": `"$latestReleaseIsoDate`"")
        if ($updated -match '(?s)<!-- RELEASE_INDEX_START -->.*?<!-- RELEASE_INDEX_END -->') {
            $updated = [regex]::Replace($updated, '(?s)<!-- RELEASE_INDEX_START -->.*?<!-- RELEASE_INDEX_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $releaseIndexBlock })
        }
        if ($updated -match '(?s)<!-- RELEASE_HISTORY_START -->.*?<!-- RELEASE_HISTORY_END -->') {
            $updated = [regex]::Replace($updated, '(?s)<!-- RELEASE_HISTORY_START -->.*?<!-- RELEASE_HISTORY_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $mainHistoryResult.Block })
        }
        if ($updated -match '(?s)<!-- UPSCALER_HISTORY_START -->.*?<!-- UPSCALER_HISTORY_END -->') {
            $updated = [regex]::Replace($updated, '(?s)<!-- UPSCALER_HISTORY_START -->.*?<!-- UPSCALER_HISTORY_END -->', [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $upscalerHistoryResult.Block })
        }
    }

    if ($updated -ne $orig) {
        [System.IO.File]::WriteAllText($_.FullName, $updated, $utf8NoBom)
        $changedFiles++
        Write-Host "Updated $($_.FullName) -> v$shortVersion"
    }
}

$feedPath = Join-Path $docsDir "releases\feed.xml"
$feedXml = Get-RssFeedXml -siteRootUrl $normalizedSiteUrl -records $allFeedRecords -maxItems 25
$origFeed = if (Test-Path -LiteralPath $feedPath) { [System.IO.File]::ReadAllText($feedPath, $utf8NoBom) } else { "" }
if ($feedXml -ne $origFeed) {
    $feedDir = Split-Path -Parent $feedPath
    if (-not (Test-Path -LiteralPath $feedDir)) {
        New-Item -ItemType Directory -Path $feedDir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($feedPath, $feedXml, $utf8NoBom)
    $changedFiles++
    Write-Host "Updated $feedPath ($($allFeedRecords.Count) total releases indexed)"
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
