<#
.SYNOPSIS
  UVLivePainter (WinUI 3) を Windows 向けに発行します。
.EXAMPLE
  .\build.ps1                    # フレームワーク依存版 (.NET 8 + Windows App Runtime 1.8 が必要)
  .\build.ps1 -SelfContained     # ランタイム同梱版
  .\build.ps1 -Runtime win-arm64 # ARM64 版
#>
param(
    [switch]$SelfContained,
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Output = "publish"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$selfContainedValue = if ($SelfContained) { "true" } else { "false" }

dotnet publish src\UVLivePainter\UVLivePainter.csproj `
    -c Release `
    -r $Runtime `
    --self-contained $selfContainedValue `
    -o $Output

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# resources.pri が生成されていないと起動時に落ちる (0xc000027b) ため確認する。
if (-not (Test-Path (Join-Path $Output "resources.pri"))) {
    Write-Warning "resources.pri が $Output にありません。このままでは起動できない可能性があります。"
}

$size = [math]::Round(((Get-ChildItem $Output -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 2)
Write-Host "Built $Output\UVLivePainter.exe (folder $size MB, $Runtime, self-contained=$selfContainedValue)"
