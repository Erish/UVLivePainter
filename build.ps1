<#
.SYNOPSIS
  Publishes UVLivePainter (WinUI 3) for Windows.
  NOTE: keep this file ASCII-only. Windows PowerShell 5.1 reads a BOM-less
  .ps1 as the system code page (Shift-JIS), so non-ASCII text corrupts
  string literals and breaks parsing.
.EXAMPLE
  .\build.ps1                    # framework-dependent (.NET 8 + Windows App Runtime 1.8 required)
  .\build.ps1 -SelfContained     # self-contained publish
  .\build.ps1 -Runtime win-arm64 # ARM64 build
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

# Without resources.pri the app crashes on startup (0xc000027b), so check for it.
if (-not (Test-Path (Join-Path $Output "resources.pri"))) {
    Write-Warning "resources.pri is missing from $Output; the app may fail to start."
}

$size = [math]::Round(((Get-ChildItem $Output -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 2)
Write-Host "Built $Output\UVLivePainter.exe (folder $size MB, $Runtime, self-contained=$selfContainedValue)"
