<#
.SYNOPSIS
    Runs the unit tests and publishes 3CXBusyLight.exe as a single self-contained file.

.DESCRIPTION
    Output: .\dist\3CXBusyLight.exe (about 65 MB). The target PC does not need .NET installed.
    Requires the .NET 8 SDK on the build machine:  winget install Microsoft.DotNet.SDK.8

.PARAMETER SkipTests
    Publish without running the unit tests first.

.NOTES
    Exit codes: 0 = success, 1 = .NET SDK missing, 2 = tests failed, 3 = publish failed.
#>
[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'ERROR: .NET SDK not found. Install with: winget install Microsoft.DotNet.SDK.8'
    exit 1
}

if (-not $SkipTests) {
    Write-Host 'Running unit tests...'
    & dotnet test (Join-Path $root 'tests\BusyLight.Tests') --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'ERROR: unit tests failed. Not publishing.'
        exit 2
    }
}

Write-Host 'Publishing...'
& dotnet publish (Join-Path $root 'src\BusyLight.App') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $dist --nologo -v q
if ($LASTEXITCODE -ne 0) {
    Write-Host 'ERROR: publish failed.'
    exit 3
}

Copy-Item (Join-Path $root 'Install-3CXBusyLight.ps1') $dist -Force
Write-Host "Done: $(Join-Path $dist '3CXBusyLight.exe')"
exit 0
