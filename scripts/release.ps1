<#
.SYNOPSIS
    一键更新 AIToolManager 版本号并推送 Git Tag，触发 GitHub Actions 自动构建与发布 Release。
.EXAMPLE
    .\scripts\release.ps1 -Version 1.0.0.17
    .\scripts\release.ps1 -Version 1.1.0 -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^v?\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,

    [switch]$NoPush,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot 'src\AIToolManager\AIToolManager.csproj'

$cleanVer = $Version.TrimStart('v', 'V')
$tag = "v$cleanVer"

if ($cleanVer -notmatch '^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?$') {
    throw "无效版本号：$Version"
}
$asmVer = if ([string]::IsNullOrEmpty($Matches[4])) {
    "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
} else {
    "$($Matches[1]).$($Matches[2]).$($Matches[3]).$($Matches[4])"
}

$dirty = git -C $repoRoot status --porcelain
if ($dirty) {
    throw "工作区存在未提交改动，请先提交或清理后再执行发版。`n$dirty"
}

$existingTag = git -C $repoRoot tag -l $tag
if ($existingTag) {
    throw "本地已存在标签 $tag，请更换版本号。"
}

Write-Host "准备发布版本：$tag（AssemblyVersion=$asmVer）" -ForegroundColor Cyan

$xmlText = Get-Content -Path $csprojPath -Raw -Encoding utf8
$updated = $xmlText `
    -replace '<Version>[^<]+</Version>', "<Version>$cleanVer</Version>" `
    -replace '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$asmVer</AssemblyVersion>" `
    -replace '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$asmVer</FileVersion>"

if ($DryRun) {
    Write-Host "[DryRun] 将更新 $csprojPath 中的版本为 $cleanVer / $asmVer，创建提交与标签 $tag，并推送到 origin。" -ForegroundColor Yellow
    return
}

if ($updated -ne $xmlText) {
    Set-Content -Path $csprojPath -Value $updated -Encoding utf8 -NoNewline
    git -C $repoRoot add $csprojPath
    git -C $repoRoot commit -m "chore(release): bump version to $tag"
    if ($LASTEXITCODE -ne 0) { throw "git commit 失败" }
}

git -C $repoRoot tag -a $tag -m "Release $tag"
if ($LASTEXITCODE -ne 0) { throw "git tag 失败" }

if ($NoPush) {
    Write-Host "已创建本地标签 $tag（未推送）。执行以下命令即可触发 GitHub Actions 自动发版：" -ForegroundColor Green
    Write-Host "  git push origin HEAD && git push origin $tag"
    return
}

git -C $repoRoot push origin HEAD
if ($LASTEXITCODE -ne 0) { throw "git push HEAD 失败" }
git -C $repoRoot push origin $tag
if ($LASTEXITCODE -ne 0) { throw "git push tag 失败" }

Write-Host "✓ 已推送标签 $tag，GitHub Actions Release 流水线已自动启动！" -ForegroundColor Green
