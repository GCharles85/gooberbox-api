<#
  Publish the C# API into an Elastic Beanstalk deployment bundle.
  Produces .\publish\ (the published app + a Procfile) and .\api-deploy.zip (the eb artifact).
  Usage:  powershell -ExecutionPolicy Bypass -File .\publish.ps1
#>
param([string]$OutDir = "publish")
$ErrorActionPreference = 'Stop'
$dotnet = "C:\Program Files\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$root = $PSScriptRoot
$out  = Join-Path $root $OutDir
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

Write-Host "Publishing GooberBox.Api (Release)..." -ForegroundColor Cyan
& $dotnet publish (Join-Path $root "src/GooberBox.Api") -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# EB (.NET on Linux) runs the app from this Procfile. LF line ending for Linux.
[IO.File]::WriteAllText((Join-Path $out "Procfile"), "web: dotnet GooberBox.Api.dll`n")

# Include .ebextensions in the bundle so EB applies env/launch config.
$ebext = Join-Path $root ".ebextensions"
if (Test-Path $ebext) { Copy-Item $ebext (Join-Path $out ".ebextensions") -Recurse -Force }

$zip = Join-Path $root "api-deploy.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip
Write-Host "Done. Bundle: $out  |  Artifact: $zip" -ForegroundColor Green
