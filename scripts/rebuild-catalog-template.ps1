#Requires -Version 7
<#
.SYNOPSIS
    以原始 seed 为结构模板，把每个条目的 release（最新发行）与
    repository 的易变字段（stars/forks/issues/pushed_at 等）更新为最新值，
    其余结构逐字节保留，避免 PowerShell 序列化改变 JSON 形态。
#>
[CmdletBinding()]
param(
    [string]$SourcePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\seed-head.json'),
    [string]$RefreshPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\release-refresh.json'),
    [string]$OutputPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json')
)

$ErrorActionPreference = 'Stop'


# 安全读取可选属性：不存在或为 null 时返回 $null
function Get-OptionalRaw($element, [string]$name) {
    foreach ($p in $element.EnumerateObject()) {
        if ($p.Name -eq $name -and $p.Value.ValueKind -ne 'Null') { return $p.Value.GetRawText() }
    }
    return $null
}
# JSON 字符串转义（PowerShell 调用泛型 Serialize 会有重载歧义）
function ConvertTo-JsonString([string]$value) {
    $sb = [System.Text.StringBuilder]::new('"')
    foreach ($ch in $value.ToCharArray()) {
        switch ($ch) {
            '"'  { $sb.Append('\"') | Out-Null }
            '\'  { $sb.Append('\\') | Out-Null }
            "`n" { $sb.Append('\n') | Out-Null }
            "`r" { $sb.Append('\r') | Out-Null }
            "`t" { $sb.Append('\t') | Out-Null }
            default {
                if ([int]$ch -lt 32) { $sb.Append(('\u{0:x4}' -f [int]$ch)) | Out-Null }
                else { $sb.Append($ch) | Out-Null }
            }
        }
    }
    $sb.Append('"') | Out-Null
    return $sb.ToString()
}

# 取每个仓库的最新 release 原始 JSON（直接来自 API，保留完整结构）
$refresh = Get-Content -LiteralPath $RefreshPath -Raw | ConvertFrom-Json
$targets = @{}
foreach ($item in $refresh.entries) {
    if ($item.status -ne 'ok') { continue }
    $targets[$item.repository.ToLowerInvariant()] = $item
}

Write-Host "模板: $SourcePath"
Write-Host "需更新: $($targets.Count) 条"

$template = Get-Content -LiteralPath $SourcePath -Raw
$doc = [System.Text.Json.JsonDocument]::Parse($template)
$root = $doc.RootElement
$entriesJson = [System.Collections.Generic.List[string]]::new()
$updated = 0
$idx = 0

foreach ($entry in $root.GetProperty('entries').EnumerateArray()) {
    $idx++
    $repoJson = $entry.GetProperty('repository').GetRawText()
    $repo = $repoJson | ConvertFrom-Json
    $full = $repo.full_name
    $key = $full.ToLowerInvariant()
    $relJson = $entry.GetProperty('release').GetRawText()
    $fetched = $entry.GetProperty('fetchedAt').GetString()

    if (-not $targets.ContainsKey($key)) {
        $entriesJson.Add($entry.GetRawText())
        continue
    }

    # 拉取最新 release 原始 JSON，并替换 text 中的 release 区块
    $channel = $targets[$key].channel
    $newRelRaw = $null
    for ($attempt = 1; $attempt -le 3 -and -not $newRelRaw; $attempt++) {
        if ($channel -eq 'LatestPrerelease') {
            $listRaw = gh api "repos/$full/releases?per_page=30" 2>$null
            if ($listRaw) {
                $list = $listRaw | ConvertFrom-Json
                $pick = $list | Where-Object { $_.prerelease -and -not $_.draft } |
                    Sort-Object { [datetimeoffset]$_.published_at } -Descending | Select-Object -First 1
                if ($pick) { $newRelRaw = gh api "repos/$full/releases/tags/$($pick.tag_name)" 2>$null }
            }
        } else {
            $newRelRaw = gh api "repos/$full/releases/latest" 2>$null
        }
        if (-not $newRelRaw) { Start-Sleep -Milliseconds (500 * $attempt) }
    }
    if (-not $newRelRaw) {
        Write-Warning "跳过 $full（发行获取失败）"
        $entriesJson.Add($entry.GetRawText())
        continue
    }

    # 只保留 catalog 使用的 release 字段
    $newRel = $newRelRaw | ConvertFrom-Json
    $relObj = [ordered]@{
        tag_name     = $newRel.tag_name
        name         = $newRel.name
        published_at = $newRel.published_at
        prerelease   = $newRel.prerelease
        draft        = $newRel.draft
        html_url     = $newRel.html_url
        assets       = @($newRel.assets | ForEach-Object {
            $o = [ordered]@{
                id                   = $_.id
                name                 = $_.name
                size                 = $_.size
                content_type         = $_.content_type
                browser_download_url = $_.browser_download_url
                url                  = $_.url
                download_count       = $_.download_count
            }
            if ($_.PSObject.Properties['digest'] -and $_.digest) { $o['digest'] = $_.digest }
            $o
        })
    }

    # repository 易变字段
    $repoNew = $repoJson | ConvertFrom-Json
    try {
        $apiRepo = (gh api "repos/$full" 2>$null) | ConvertFrom-Json
        if ($apiRepo) {
            foreach ($f in @('stargazers_count','forks_count','open_issues_count','pushed_at','archived','description','homepage','topics','license')) {
                if ($apiRepo.PSObject.Properties[$f]) { $repoNew.$f = $apiRepo.$f }
            }
        }
    } catch { }

    # 重新拼装该条目，保持字段顺序：categoryId, fetchedAt, repository, release, curation, ...
    $sb = [System.Text.StringBuilder]::new()
    $sb.Append('{')
    $sb.Append('"categoryId":').Append($entry.GetProperty('categoryId').GetRawText()).Append(',')
    $fetchedEscaped = ConvertTo-JsonString $entry.GetProperty('fetchedAt').GetString()
    $sb.Append('"fetchedAt":').Append($fetchedEscaped).Append(',')
    $sb.Append('"repository":').Append(($repoNew | ConvertTo-Json -Depth 20 -Compress)).Append(',')
    $sb.Append('"release":').Append(($relObj | ConvertTo-Json -Depth 20 -Compress)).Append(',')
    $sb.Append('"curation":').Append($entry.GetProperty('curation').GetRawText())
    $policyRaw = Get-OptionalRaw $entry 'packagePolicy'
    if ($policyRaw) { $sb.Append(',"packagePolicy":').Append($policyRaw) }
    $descRaw = Get-OptionalRaw $entry 'descriptionOverride'
    if ($descRaw) { $sb.Append(',"descriptionOverride":').Append($descRaw) }
    $sb.Append('}')
    $entriesJson.Add($sb.ToString())
    $updated++
    if ($idx % 20 -eq 0) { Write-Host "[$idx] ..." }
    Start-Sleep -Milliseconds 90
}

$now = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss+08:00')
$out = '{"schemaVersion":1,"curatedAt":"' + $now + '","entries":[' + [string]::Join(',', $entriesJson) + ']}'
$null = [System.Text.Json.JsonDocument]::Parse($out)
[System.IO.File]::WriteAllText($OutputPath, $out, [System.Text.UTF8Encoding]::new($false))
Write-Output "updated=$updated total=$($entriesJson.Count) bytes=$($out.Length)"
