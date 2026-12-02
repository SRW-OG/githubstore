#Requires -Version 7
<#
.SYNOPSIS
    用 GitHub API 拉取每个条目当前的最新发行版，输出对比结果 JSON（不修改任何文件）。
.DESCRIPTION
    Stable（或无 packagePolicy）走 /releases/latest；
    LatestPrerelease 走 releases 列表取最新非草稿预发布；
    Pinned 沿用 pinnedTag，只核对不替换。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json'),
    [string]$OutputPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\release-refresh.json'),
    [int]$ThrottleMs = 120
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json
$results = [System.Collections.Generic.List[object]]::new()
$index = 0
$total = $catalog.entries.Count

foreach ($entry in $catalog.entries) {
    $index++
    $full = $entry.repository.full_name
    $channel = if ($entry.packagePolicy) { $entry.packagePolicy.releaseChannel } else { 'Stable' }
    $currentTag = $entry.release.tag_name
    $currentPublished = if ($entry.release.publishedAt) { $entry.release.publishedAt } else { $null }

    $status = 'ok'
    $newTag = $currentTag
    $newPublished = $currentPublished
    try {
        if ($channel -eq 'Pinned') {
            $status = 'pinned'
        }
        elseif ($channel -eq 'LatestPrerelease') {
            $list = gh api "repos/$full/releases?per_page=30" 2>$null | ConvertFrom-Json
            $pick = $list | Where-Object { $_.prerelease -and -not $_.draft } |
                Sort-Object { [datetimeoffset]$_.published_at } -Descending | Select-Object -First 1
            if ($pick) { $newTag = $pick.tag_name; $newPublished = $pick.published_at }
            else { $status = 'no-releases' }
        }
        else {
            $latest = gh api "repos/$full/releases/latest" 2>$null | ConvertFrom-Json
            if ($latest) { $newTag = $latest.tag_name; $newPublished = $latest.published_at }
            else { $status = 'no-releases' }
        }
    }
    catch {
        $status = 'error: ' + ($_.Exception.Message -replace '\s+', ' ').Substring(0, [Math]::Min(90, $_.Exception.Message.Length))
        $newTag = $currentTag
    }

    $changed = ($newTag -ne $currentTag)
    $results.Add([pscustomobject]@{
        repository = $full
        channel    = $channel
        status     = $status
        oldTag     = $currentTag
        newTag     = $newTag
        oldPub     = $currentPublished
        newPub     = $newPublished
        changed    = $changed
    })

    if ($index % 10 -eq 0 -or $index -eq $total) {
        Write-Host "[$index/$total] ..."
    }
    Start-Sleep -Milliseconds $ThrottleMs
}

[ordered]@{
    generatedAt = (Get-Date).ToString('o')
    total       = $total
    changed     = @($results | Where-Object changed).Count
    unchanged   = @($results | Where-Object { -not $_.changed -and $_.status -in @('ok', 'pinned') }).Count
    failed      = @($results | Where-Object { $_.status -like 'error*' -or $_.status -eq 'no-releases' }).Count
    entries     = $results
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutputPath -Encoding utf8

Write-Host "written: $OutputPath"
