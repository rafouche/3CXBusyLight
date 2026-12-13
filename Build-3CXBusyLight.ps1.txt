<#
.SYNOPSIS
    Runs the unit tests and publishes 3CXBusyLight.exe as a single self-contained file.

.DESCRIPTION
    Output: .\dist\3CXBusyLight.exe (about 65 MB). The target PC does not need .NET installed.
    Requires the .NET 8 SDK on the build machine:  winget install Microsoft.DotNet.SDK.8

    Code signing (Azure Artifact Signing, formerly Trusted Signing) is driven by signing.config.json
    next to this script. If CodeSigningAccountName is filled in there, the exe is signed and the
    signature verified. One-time setup on the build PC:
      winget install -e --id Microsoft.Azure.ArtifactSigningClientTools   (SignTool + signing dlib)
      winget install -e --id Microsoft.AzureCLI
      az login        (an account with the certificate profile signer role on the signing account)

.PARAMETER SkipTests
    Publish without running the unit tests first.

.PARAMETER Sign
    Require signing: fail instead of producing an unsigned exe when signing is not configured.
    Env: busylightSign = true

.PARAMETER NoSign
    Build unsigned even if signing.config.json is filled in.

.PARAMETER SigningConfigPath
    Path of the signing settings file. Default: signing.config.json next to this script.
    Env: busylightSigningConfigPath

.PARAMETER UpdateRelease
    After a successful build, copy the exe to .\release\ and rewrite its SHA-256 file, ready to
    commit. Refused for an unsigned exe unless -NoSign was given on purpose.

.NOTES
    Exit codes: 0 = success, 1 = .NET SDK missing, 2 = tests failed, 3 = publish failed,
                4 = signing not configured or signing tools not found, 5 = signing or verification failed.
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$Sign,
    [switch]$NoSign,
    [string]$SigningConfigPath,
    [switch]$UpdateRelease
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

$exe = Join-Path $dist '3CXBusyLight.exe'

# ---------------------------------------------------------------- code signing (Azure Artifact Signing)
# Resolution order: command-line parameter, then environment variable, then default.
$requireSign = $Sign.IsPresent -or ($env:busylightSign -match '^(1|true|yes)$')
if ([string]::IsNullOrWhiteSpace($SigningConfigPath)) { $SigningConfigPath = $env:busylightSigningConfigPath }
if ([string]::IsNullOrWhiteSpace($SigningConfigPath)) { $SigningConfigPath = Join-Path $root 'signing.config.json' }

function Find-SigningTool {
    param([string]$Configured, [string]$FileName, [string[]]$SearchRoots)
    if (-not [string]::IsNullOrWhiteSpace($Configured)) {
        if (Test-Path $Configured) { return (Resolve-Path $Configured).Path }
        return $null
    }
    foreach ($searchRoot in $SearchRoots) {
        if ([string]::IsNullOrWhiteSpace($searchRoot) -or -not (Test-Path $searchRoot)) { continue }
        # Prefer an x64 build, newest path last.
        $found = Get-ChildItem -Path $searchRoot -Filter $FileName -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '(\\|/)x64(\\|/)' } | Sort-Object FullName | Select-Object -Last 1
        if (-not $found) {
            $found = Get-ChildItem -Path $searchRoot -Filter $FileName -Recurse -ErrorAction SilentlyContinue |
                Sort-Object FullName | Select-Object -Last 1
        }
        if ($found) { return $found.FullName }
    }
    return $null
}

$signed = $false
$signConfig = $null
if (-not $NoSign) {
    if (Test-Path $SigningConfigPath) {
        try { $signConfig = Get-Content $SigningConfigPath -Raw | ConvertFrom-Json }
        catch {
            Write-Host "ERROR: $SigningConfigPath is not valid JSON - $($_.Exception.Message)"
            exit 4
        }
    }
    $configured = $signConfig -and -not [string]::IsNullOrWhiteSpace($signConfig.CodeSigningAccountName)
    if (-not $configured) {
        if ($requireSign) {
            Write-Host "ERROR: -Sign was given but CodeSigningAccountName is blank or $SigningConfigPath is missing."
            exit 4
        }
        Write-Host 'Signing is not configured (signing.config.json). Building UNSIGNED.'
    }
    else {
        foreach ($field in 'Endpoint', 'CertificateProfileName') {
            if ([string]::IsNullOrWhiteSpace($signConfig.$field)) {
                Write-Host "ERROR: $field is blank in $SigningConfigPath."
                exit 4
            }
        }
        $clientTools = @(
            (Join-Path $env:LOCALAPPDATA 'Microsoft\MicrosoftArtifactSigningClientTools'),
            (Join-Path $env:LOCALAPPDATA 'Microsoft\MicrosoftTrustedSigningClientTools')
        )
        $kits = @()
        if (${env:ProgramFiles(x86)}) { $kits += (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin') }
        $dlib = Find-SigningTool $signConfig.DlibPath 'Azure.CodeSigning.Dlib.dll' $clientTools
        $signTool = Find-SigningTool $signConfig.SignToolPath 'signtool.exe' ($clientTools + $kits)
        if (-not $signTool) {
            $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
            if ($onPath) { $signTool = $onPath.Source }
        }
        if (-not $dlib -or -not $signTool) {
            Write-Host 'ERROR: signing tools not found.'
            Write-Host "  signtool.exe:               $(if ($signTool) { $signTool } else { 'NOT FOUND' })"
            Write-Host "  Azure.CodeSigning.Dlib.dll: $(if ($dlib) { $dlib } else { 'NOT FOUND' })"
            Write-Host '  Install: winget install -e --id Microsoft.Azure.ArtifactSigningClientTools'
            Write-Host '  or set SignToolPath and DlibPath in signing.config.json.'
            exit 4
        }

        # The dlib reads the account details from a small JSON file; write it from the config each time.
        $metadataPath = Join-Path ([System.IO.Path]::GetTempPath()) ('busylight-signing-{0}.json' -f [guid]::NewGuid().ToString('N'))
        $timestampUrl = if ([string]::IsNullOrWhiteSpace($signConfig.TimestampUrl)) { 'http://timestamp.acs.microsoft.com' } else { $signConfig.TimestampUrl }
        try {
            [ordered]@{
                Endpoint               = $signConfig.Endpoint
                CodeSigningAccountName = $signConfig.CodeSigningAccountName
                CertificateProfileName = $signConfig.CertificateProfileName
            } | ConvertTo-Json | Set-Content -Path $metadataPath -Encoding ASCII

            Write-Host "Signing with Artifact Signing account '$($signConfig.CodeSigningAccountName)', profile '$($signConfig.CertificateProfileName)'..."
            & $signTool sign /v /fd SHA256 /tr $timestampUrl /td SHA256 /dlib $dlib /dmdf $metadataPath $exe
            if ($LASTEXITCODE -ne 0) {
                Write-Host 'ERROR: signing failed. Common causes: not signed in (run az login), the account lacks the'
                Write-Host '       certificate profile signer role, or Endpoint does not match the signing account region.'
                exit 5
            }
        }
        finally {
            Remove-Item $metadataPath -Force -ErrorAction SilentlyContinue
        }

        & $signTool verify /pa /v $exe
        if ($LASTEXITCODE -ne 0) {
            Write-Host 'ERROR: the signature did not verify.'
            exit 5
        }
        $signed = $true
        Write-Host 'Signed and verified.'
    }
}

Copy-Item (Join-Path $root 'Install-3CXBusyLight.ps1') $dist -Force

if ($UpdateRelease) {
    if (-not $signed -and -not $NoSign) {
        Write-Host 'ERROR: -UpdateRelease refused: the exe is unsigned. Configure signing, or add -NoSign to publish unsigned on purpose.'
        exit 4
    }
    $release = Join-Path $root 'release'
    New-Item -ItemType Directory -Path $release -Force | Out-Null
    Copy-Item $exe $release -Force
    $hash = (Get-FileHash (Join-Path $release '3CXBusyLight.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path (Join-Path $release '3CXBusyLight.exe.sha256.txt') -Value "$hash  3CXBusyLight.exe" -Encoding ASCII
    Write-Host "release\3CXBusyLight.exe updated ($(if ($signed) { 'signed' } else { 'UNSIGNED' })). Commit and push it."
}

Write-Host "Done: $exe ($(if ($signed) { 'signed' } else { 'unsigned' }))"
exit 0
