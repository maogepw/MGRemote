#Requires -Version 5.1
param(
  [Parameter(Mandatory=$true)][string]$Output,
  [string]$Repo = $PSScriptRoot\..
)
$ErrorActionPreference = 'Stop'
$repoFull = (Resolve-Path $Repo).Path
$outFull = [System.IO.Path]::GetFullPath($Output)
if (Test-Path $outFull) { Remove-Item -Recurse -Force $outFull }
New-Item -ItemType Directory -Path $outFull | Out-Null

# 只打包源码、文档、解决方案与关键脚本
$includes = @('src', 'tests', 'docs', 'tools', 'MGRemote.sln', 'README.md', 'LICENSE', 'AGENTS.md', '.gitignore')
foreach ($item in $includes) {
  $src = Join-Path $repoFull $item
  if (-not (Test-Path $src)) { continue }
  if (Test-Path $src -PathType Container) {
    Copy-Item -Recurse -Force $src (Join-Path $outFull $item)
  } else {
    Copy-Item -Force $src (Join-Path $outFull $item)
  }
}

# 删除构建缓存与过程性脚本（只留 gen-mstsclib-interop.ps1 与 pack-repo.ps1）
Get-ChildItem -Recurse -Directory -Force $outFull | Where-Object { $_.Name -eq 'bin' -or $_.Name -eq 'obj' -or $_.Name -eq '.vs' } | Remove-Item -Recurse -Force
Get-ChildItem -Path (Join-Path $outFull 'tools') -Filter '*.ps1' -File | Where-Object { $_.Name -notin @('gen-mstsclib-interop.ps1', 'pack-repo.ps1') } | Remove-Item -Force
Write-Host "Packed clean repo to: $outFull"