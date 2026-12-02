#Requires -Version 7
<#
.SYNOPSIS
    对 catalog.json 中指定仓库强制刷新 repository/release，带重试。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json'),
    [string[]]$Repositories,
    [int]$MaxAttempts = 4
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json
$now = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss+08:00')
$updated = [System.Collections.Generic.List[string]]::new()
$failed = [System.Collections.Generic.List[string]]::new()

function Get-Json([string]$path, [int]$attempts) {
    for ($i = 1; $i -le $attempts; $i++) {
        $raw = gh api $path 2>$null
        if ($raw) {
            try { return ($raw | ConvertFrom-Json) } catch { }
        }
        Start-Sleep -Milliseconds (400 * $i)
    }
    return $null
}

foreach ($full in $Repositories) {
    $entry = $catalog.entries | Where-Object { $_.repository.full_name -eq $full } | Select-Object -First 1
    if ($null -eq $entry) { $failed.Add("$full :: not in catalog"); continue }

    $channel = if ($entry.packagePolicy) { $entry.packagePolicy.releaseChannel } else { 'Stable' }
    $repo = Get-Json "repos/$full" $MaxAttempts
    if ($null -eq $repo) { $failed.Add("$full :: repository unavailable"); continue }

    if ($channel -eq 'LatestPrerelease') {
        $list = @()
        for ($i = 1; $i -le $MaxAttempts -and $list.Count -eq 0; $i++) {
            $raw = gh api "repos/$full/releases?per_page=30" 2>$null
            if ($raw) { $list = @($raw | ConvertFrom-Json) } else { Start-Sleep -Milliseconds (400 * $i) }
        }
        $rel = $list | Where-Object { $_.prerelease -and -not $_.draft } |
            Sort-Object { [datetimeoffset]$_.published_at } -Descending | Select-Object -First 1
    }
    else {
        $rel = Get-Json "repos/$full/releases/latest" $MaxAttempts
    }
    if ($null -eq $rel) { $failed.Add("$full :: release unavailable"); continue }

    $entry.repository = [pscustomobject]([ordered]@{
        owner = $repo.owner.login; name = $repo.name; description = $repo.description
        homepage = $repo.homepage
        license = if ($repo.license) { [ordered]@{ key = $repo.license.key; name = $repo.license.name; spdx_id = $repo.license.spdx_id; url = $repo.license.url } } else { $null }
        language = $repo.language; topics = @($repo.topics)
        stargazers_count = $repo.stargazers_count; forks_count = $repo.forks_count
        open_issues_count = $repo.open_issues_count; archived = $repo.archived
        is_template = $repo.is_template; default_branch = $repo.default_branch
        pushed_at = $repo.pushed_at; created_at = $repo.created_at
        html_url = $repo.html_url; id = $repo.id; node_id = $repo.node_id; full_name = $repo.full_name
    })
    $entry.release = [pscustomobject]([ordered]@{
        tag_name = $rel.tag_name; name = $rel.name; published_at = $rel.published_at
        prerelease = $rel.prerelease; draft = $rel.draft; html_url = $rel.html_url
        assets = @($rel.assets | ForEach-Object {
            [ordered]@{ name = $_.name; size = $_.size; content_type = $_.content_type
                download_count = $_.download_count; browser_download_url = $_.browser_download_url }
        })
    })
    $entry.fetchedAt = $now
    $updated.Add("$full -> $($rel.tag_name)")
    Start-Sleep -Milliseconds 300
}

$catalog.curatedAt = $now
$json = $catalog | ConvertTo-Json -Depth 100
$null = $json | ConvertFrom-Json
Set-Content -LiteralPath $CatalogPath -Value $json -Encoding utf8 -NoNewline

[ordered]@{ updated = @($updated); failed = @($failed); curatedAt = $now } | ConvertTo-Json -Depth 4
