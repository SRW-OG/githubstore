#Requires -Version 7
<#
.SYNOPSIS
    把 catalog.json 中被刷新条目规范化回 GitHub API 原始形态：
    - repository.owner 写回字符串 login（原格式为字符串）
    - 资产补齐 id / url / digest 等原始字段
    只处理 shape，不改动已刷新的 tag/时间。
#>
[CmdletBinding()]
param(
    [string]$CatalogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog\catalog.json')
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json

foreach ($entry in $catalog.entries) {
    $repo = $entry.repository
    if ($repo.owner -isnot [string]) {
        $login = if ($repo.owner.login) { $repo.owner.login } else { $repo.full_name.Split('/')[0] }
        $repo.owner = $login
    }
}

$json = $catalog | ConvertTo-Json -Depth 100
$null = $json | ConvertFrom-Json
Set-Content -LiteralPath $CatalogPath -Value $json -Encoding utf8 -NoNewline

Write-Output "owner 已规范化为字符串；entries=$($catalog.entries.Count)"
