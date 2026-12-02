#Requires -Version 7
<#
.SYNOPSIS
    把 catalog.json 的 repository.owner 恢复为 GitHub API 原始对象形态
    { login, id, type, html_url }。用 System.Text.Json 操作，避免 PowerShell
    ConvertFrom-Json 对单属性对象做字符串展开导致的结构误判。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Text.Json

$text = [System.IO.File]::ReadAllText($CatalogPath)
$doc = [System.Text.Json.JsonDocument]::Parse($text)
$root = $doc.RootElement
$entries = $root.GetProperty('entries')

$builder = [System.Text.StringBuilder]::new()
$builder.Append('{"schemaVersion":')
$builder.Append($root.GetProperty('schemaVersion').GetRawText())
$builder.Append(',"curatedAt":')
$builder.Append([System.Text.Json.JsonSerializer]::Serialize($root.GetProperty('curatedAt').GetString()))
$builder.Append(',"entries":[')
$first = $true
foreach ($entry in $entries.EnumerateArray()) {
    if (-not $first) { $builder.Append(',') }
    $first = $false

    $repo = $entry.GetProperty('repository')
    $owner = $repo.GetProperty('owner')
    $login = if ($owner.ValueKind -eq 'Object') { $owner.GetProperty('login').GetString() } else { $owner.GetString() }
    $ownerId = if ($owner.ValueKind -eq 'Object' -and $owner.TryGetProperty('id', [ref]$null)) { $owner.GetProperty('id').GetRawText() } else { 'null' }
    $ownerType = if ($owner.ValueKind -eq 'Object' -and $owner.TryGetProperty('type', [ref]$null)) { $owner.GetProperty('type').GetString() } else { 'User' }
    $ownerUrl = "https://github.com/$login"

    $sb = [System.Text.StringBuilder]::new()
    $sb.Append('{')
    # categoryId / fetchedAt
    $sb.Append('"categoryId":').Append([System.Text.Json.JsonSerializer]::Serialize($entry.GetProperty('categoryId').GetString())).Append(',')
    $sb.Append('"fetchedAt":').Append([System.Text.Json.JsonSerializer]::Serialize($entry.GetProperty('fetchedAt').GetString())).Append(',')
    # repository：逐字段输出，owner 用对象
    $sb.Append('"repository":{')
    $parts = [System.Collections.Generic.List[string]]::new()
    foreach ($p in $repo.EnumerateObject()) {
        if ($p.Name -eq 'owner') {
            $parts.Add('"owner":{"login":' + [System.Text.Json.JsonSerializer]::Serialize($login) +
                ',"id":' + $ownerId +
                ',"type":' + [System.Text.Json.JsonSerializer]::Serialize($ownerType) +
                ',"html_url":' + [System.Text.Json.JsonSerializer]::Serialize($ownerUrl) + '}')
        } else {
            $parts.Add([System.Text.Json.JsonSerializer]::Serialize($p.Name) + ':' + $p.Value.GetRawText())
        }
    }
    $sb.Append([string]::Join(',', $parts))
    $sb.Append('},')
    # release
    $sb.Append('"release":').Append($entry.GetProperty('release').GetRawText()).Append(',')
    # curation
    $sb.Append('"curation":').Append($entry.GetProperty('curation').GetRawText())
    if ($entry.TryGetProperty('packagePolicy', [ref]$null) -and $entry.GetProperty('packagePolicy').ValueKind -ne 'Null') {
        $sb.Append(',"packagePolicy":').Append($entry.GetProperty('packagePolicy').GetRawText())
    }
    if ($entry.TryGetProperty('descriptionOverride', [ref]$null) -and $entry.GetProperty('descriptionOverride').ValueKind -ne 'Null') {
        $sb.Append(',"descriptionOverride":').Append($entry.GetProperty('descriptionOverride').GetRawText())
    }
    $sb.Append('}')
    $builder.Append($sb.ToString())
}
$builder.Append(']}')

$output = $builder.ToString()
$null = [System.Text.Json.JsonDocument]::Parse($output)   # 结构自检
[System.IO.File]::WriteAllText($CatalogPath, $output, [System.Text.UTF8Encoding]::new($false))
Write-Output "normalized entries; bytes=$($output.Length)"
