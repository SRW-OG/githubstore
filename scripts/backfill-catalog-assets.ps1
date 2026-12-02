#Requires -Version 7
<#
.SYNOPSIS
    为 catalog.json 中缺少 id/url 的资产补齐 GitHub API 原始字段。
    只补字段，不改 tag/时间/顺序。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json')
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json
$patched = 0
$failed = [System.Collections.Generic.List[string]]::new()

function Get-Json([string]$path, [int]$attempts = 3) {
    for ($i = 1; $i -le $attempts; $i++) {
        $raw = gh api $path 2>$null
        if ($raw) { try { return ($raw | ConvertFrom-Json) } catch { } }
        Start-Sleep -Milliseconds (350 * $i)
    }
    return $null
}

foreach ($entry in $catalog.entries) {
    $needFix = $false
    foreach ($as in @($entry.release.assets)) { if (-not $as.id -or -not $as.url) { $needFix = $true; break } }
    if (-not $needFix) { continue }

    $full = $entry.repository.full_name
    $tag = $entry.release.tag_name
    $rel = Get-Json "repos/$full/releases/tags/$tag"
    if ($null -eq $rel) { $failed.Add("$full@$tag"); continue }

    $byName = @{}
    foreach ($a in $rel.assets) { $byName[$a.name] = $a }

    foreach ($as in @($entry.release.assets)) {
        $src = $byName[$as.name]
        if ($null -eq $src) { continue }
        $ordered = [ordered]@{}
        $ordered['id'] = $src.id
        $ordered['name'] = $as.name
        $ordered['size'] = $as.size
        $ordered['content_type'] = $as.content_type
        $ordered['browser_download_url'] = $as.browser_download_url
        $ordered['url'] = $src.url
        if ($src.digest) { $ordered['digest'] = $src.digest }
        $ordered['download_count'] = $as.download_count
        $as.PSObject.Properties.Remove('PSStandardMembers')
        foreach ($p in @($as.PSObject.Properties.Name)) { $as.PSObject.Properties.Remove($p) }
        foreach ($k in $ordered.Keys) { $as | Add-Member -NotePropertyName $k -NotePropertyValue $ordered[$k] }
        $patched++
    }
    Start-Sleep -Milliseconds 120
}

$json = $catalog | ConvertTo-Json -Depth 100
$null = $json | ConvertFrom-Json
Set-Content -LiteralPath $CatalogPath -Value $json -Encoding utf8 -NoNewline

[ordered]@{ patchedAssets = $patched; failed = @($failed) } | ConvertTo-Json -Depth 4
