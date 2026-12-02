#Requires -Version 7
<#
.SYNOPSIS
    按 refresh-catalog-releases.json 的结果，把 catalog.json 里每个条目的
    repository（元数据）、release（最新发行）与 fetchedAt 更新为当前状态。
    curation / packagePolicy / descriptionOverride / categoryId 保持不变。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json'),
    [string]$RefreshPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\release-refresh.json')
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json
$refresh = Get-Content -LiteralPath $RefreshPath -Raw | ConvertFrom-Json
$byKey = @{}
foreach ($item in $refresh.entries) { $byKey[$item.repository.ToLowerInvariant()] = $item }

$now = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss+08:00')
$updated = 0; $skipped = 0; $failed = [System.Collections.Generic.List[string]]::new()

foreach ($entry in $catalog.entries) {
    $full = $entry.repository.full_name
    $info = $byKey[$full.ToLowerInvariant()]
    if ($null -eq $info -or $info.status -ne 'ok') { $skipped++; continue }

    try {
        # 仓库元数据
        $repo = gh api "repos/$full" 2>$null | ConvertFrom-Json
        if ($null -eq $repo) { throw 'repository fetch returned null' }

        # 最新发行：按渠道决定
        if ($info.channel -eq 'LatestPrerelease') {
            $list = gh api "repos/$full/releases?per_page=30" 2>$null | ConvertFrom-Json
            $rel = $list | Where-Object { $_.prerelease -and -not $_.draft } |
                Sort-Object { [datetimeoffset]$_.published_at } -Descending | Select-Object -First 1
        }
        else {
            $rel = gh api "repos/$full/releases/latest" 2>$null | ConvertFrom-Json
        }
        if ($null -eq $rel) { throw 'release fetch returned null' }

        # 保留原始 JSON 结构，只替换字段
        $newRepository = [ordered]@{
            owner               = $repo.owner.login
            name                = $repo.name
            description         = $repo.description
            homepage            = $repo.homepage
            license             = if ($repo.license) { [ordered]@{ key = $repo.license.key; name = $repo.license.name; spdx_id = $repo.license.spdx_id; url = $repo.license.url } } else { $null }
            language            = $repo.language
            topics              = @($repo.topics)
            stargazers_count    = $repo.stargazers_count
            forks_count         = $repo.forks_count
            open_issues_count   = $repo.open_issues_count
            archived            = $repo.archived
            is_template         = $repo.is_template
            default_branch      = $repo.default_branch
            pushed_at           = $repo.pushed_at
            created_at          = $repo.created_at
            html_url            = $repo.html_url
            id                  = $repo.id
            node_id             = $repo.node_id
            full_name           = $repo.full_name
        }

        $newRelease = [ordered]@{
            tag_name     = $rel.tag_name
            name         = $rel.name
            published_at = $rel.published_at
            prerelease   = $rel.prerelease
            draft        = $rel.draft
            html_url     = $rel.html_url
            assets       = @($rel.assets | ForEach-Object {
                [ordered]@{
                    name                 = $_.name
                    size                 = $_.size
                    content_type         = $_.content_type
                    download_count       = $_.download_count
                    browser_download_url = $_.browser_download_url
                }
            })
        }

        $entry.repository = [pscustomobject]$newRepository
        $entry.release = [pscustomobject]$newRelease
        $entry.fetchedAt = $now
        $updated++
    }
    catch {
        $failed.Add("$full :: $($_.Exception.Message)")
        $skipped++
    }
    Start-Sleep -Milliseconds 100
}

$catalog.curatedAt = $now
$json = $catalog | ConvertTo-Json -Depth 100
$null = $json | ConvertFrom-Json   # 结构自检
Set-Content -LiteralPath $CatalogPath -Value $json -Encoding utf8 -NoNewline

[ordered]@{
    updated  = $updated
    skipped  = $skipped
    failed   = @($failed)
    total    = $catalog.entries.Count
    curatedAt = $now
} | ConvertTo-Json -Depth 4
