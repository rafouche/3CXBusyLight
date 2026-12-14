<#
.SYNOPSIS
    Installs, pre-configures, or removes 3CX Busy Light for the CURRENT user.

.DESCRIPTION
    Per-user install, no admin rights needed:
      - copies 3CXBusyLight.exe to %LOCALAPPDATA%\Programs\3CXBusyLight
      - optionally writes settings (relay URL and key, extension, light model)
      - adds a "start with Windows" entry under HKCU
      - starts the tray app

    Must run as the person who will use the light, NOT as SYSTEM: the API key is encrypted
    for that Windows user and the tray icon lives in their session. In NinjaOne set
    "Run As" to "Current Logged on User".

    Every value resolves in this order: command-line parameter, then NinjaOne script
    variable (environment variable), then default. Settings that are left blank are not
    touched, so re-running the script to upgrade the exe keeps the existing configuration.

.PARAMETER SourcePath
    Full path to 3CXBusyLight.exe. Default: next to this script. Env: busylightSourcePath

.PARAMETER RelayUrl
    Address of the busylight relay, for example https://busylight-relay.example.workers.dev
    Env: busylightRelayUrl

.PARAMETER RelayKey
    Relay key for this client site (from the password manager). Env: busylightRelayKey.
    Pass it from a secure NinjaOne script variable; do not save it in this file.

.PARAMETER Extension
    Extension number to watch. Env: busylightExtension

.PARAMETER ConnectionMode
    sip (default for new installs), relay or direct. Env: busylightConnectionMode

.PARAMETER SipServer
    SIP mode only. PBX host name, optionally host:port. For example mycompany.3cx.us
    Env: busylightSipServer

.PARAMETER SipTransport
    SIP mode only. tcp (default, port 5060), tls (port 5061) or udp (port 5060; use with an SBC).
    Env: busylightSipTransport

.PARAMETER SipProxy
    SIP mode only. LAN address of a 3CX SBC to connect through, for example 192.168.1.50.
    SipServer stays the PBX name. Blank = connect straight to the PBX. Env: busylightSipProxy

.PARAMETER SipAuthId
    SIP mode only. The extension's SIP authentication ID (not the extension number).
    Env: busylightSipAuthId

.PARAMETER SipPassword
    SIP mode only. The extension's SIP authentication password. Env: busylightSipPassword.
    Pass it from a secure NinjaOne script variable; do not save it in this file.

.PARAMETER SipFromExtension
    SIP mode only. Extension the SIP credentials belong to, when it is not the extension
    being watched. Blank = same extension. Env: busylightSipFromExtension

.PARAMETER SipRegister
    SIP mode only. auto (default: register only if the PBX refuses subscribe-only), never or always.
    Env: busylightSipRegister

.PARAMETER LightScheme
    flashing (default: flashes while ringing, lit on a call, otherwise off), simple (lit while on
    a call only) or full (a color per state).
    Env: busylightLightScheme

.PARAMETER PbxUrl
    Direct mode only. For example https://mycompany.3cx.us  Env: busylightPbxUrl

.PARAMETER ClientId
    Direct mode only. 3CX API client ID. Env: busylightClientId

.PARAMETER ApiKey
    Direct mode only. 3CX API key (client secret). Env: busylightApiKey.

.PARAMETER DeviceModel
    Light make/model: screen (default: on-screen demo light, no hardware), luxafor_flag, luxafor_other, kuando_omega, kuando_alpha,
    embrava_blynclight, blink1, shelly_rgb, wled, luxafor_webhook, custom_http, none.
    Env: busylightDeviceModel

.PARAMETER WebhookHost
    IP or host name of a network light (shelly_rgb, wled, custom_http). Env: busylightWebhookHost

.PARAMETER NoAutoStart
    Do not add the start-with-Windows entry. Env: busylightNoAutoStart = true

.PARAMETER Uninstall
    Stop the app and remove the program and its start-with-Windows entry. Env: busylightUninstall = true

.PARAMETER RemoveData
    With -Uninstall: also delete settings and logs in %LOCALAPPDATA%\3CXBusyLight.

.EXAMPLE
    .\Install-3CXBusyLight.ps1 -RelayUrl https://busylight-relay.example.workers.dev -RelayKey '<key>' -Extension 105 -DeviceModel luxafor_flag

.EXAMPLE
    .\Install-3CXBusyLight.ps1 -ConnectionMode direct -PbxUrl https://mycompany.3cx.us -ClientId busylight105 -ApiKey '<key>' -Extension 105

.EXAMPLE
    .\Install-3CXBusyLight.ps1 -ConnectionMode sip -SipServer mycompany.3cx.us -SipAuthId '<auth id>' -SipPassword '<password>' -Extension 105 -LightScheme flashing -DeviceModel luxafor_flag

.EXAMPLE
    .\Install-3CXBusyLight.ps1 -Uninstall

.NOTES
    Exit codes (for RMM alerting):
      0  = success
      1  = unexpected error
      2  = 3CXBusyLight.exe not found at SourcePath
      3  = the app rejected a setting (bad value or unknown device model)
      4  = file copy failed (exe locked or no disk space)
      10 = running as SYSTEM; re-run as the logged-on user
#>
[CmdletBinding()]
param(
    [string]$SourcePath,
    [string]$RelayUrl,
    [string]$RelayKey,
    [string]$Extension,
    [ValidateSet('', 'sip', 'relay', 'direct')]
    [string]$ConnectionMode,
    [string]$SipServer,
    [ValidateSet('', 'tcp', 'tls', 'udp')]
    [string]$SipTransport,
    [string]$SipProxy,
    [string]$SipAuthId,
    [string]$SipPassword,
    [string]$SipFromExtension,
    [ValidateSet('', 'auto', 'never', 'always')]
    [string]$SipRegister,
    [ValidateSet('', 'flashing', 'simple', 'full')]
    [string]$LightScheme,
    [string]$PbxUrl,
    [string]$ClientId,
    [string]$ApiKey,
    [string]$DeviceModel,
    [string]$WebhookHost,
    [switch]$NoAutoStart,
    [switch]$Uninstall,
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'

function Resolve-Setting {
    param([string]$CliValue, [string]$EnvName, [string]$Default = '')
    if (-not [string]::IsNullOrWhiteSpace($CliValue)) { return $CliValue }
    $envValue = [Environment]::GetEnvironmentVariable($EnvName)
    if (-not [string]::IsNullOrWhiteSpace($envValue)) { return $envValue }
    return $Default
}

function Resolve-Switch {
    param([bool]$CliValue, [string]$EnvName)
    if ($CliValue) { return $true }
    $envValue = [Environment]::GetEnvironmentVariable($EnvName)
    return ($envValue -match '^(1|true|yes)$')
}

$scriptDir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$SourcePath  = Resolve-Setting $SourcePath  'busylightSourcePath' (Join-Path $scriptDir '3CXBusyLight.exe')
$RelayUrl    = Resolve-Setting $RelayUrl    'busylightRelayUrl'
$RelayKey    = Resolve-Setting $RelayKey    'busylightRelayKey'
$ConnectionMode = Resolve-Setting $ConnectionMode 'busylightConnectionMode'
$SipServer   = Resolve-Setting $SipServer   'busylightSipServer'
$SipTransport = Resolve-Setting $SipTransport 'busylightSipTransport'
$SipProxy    = Resolve-Setting $SipProxy    'busylightSipProxy'
$SipAuthId   = Resolve-Setting $SipAuthId   'busylightSipAuthId'
$SipPassword = Resolve-Setting $SipPassword 'busylightSipPassword'
$SipFromExtension = Resolve-Setting $SipFromExtension 'busylightSipFromExtension'
$SipRegister = Resolve-Setting $SipRegister 'busylightSipRegister'
$LightScheme = Resolve-Setting $LightScheme 'busylightLightScheme'
$PbxUrl      = Resolve-Setting $PbxUrl      'busylightPbxUrl'
$ClientId    = Resolve-Setting $ClientId    'busylightClientId'
$ApiKey      = Resolve-Setting $ApiKey      'busylightApiKey'
$Extension   = Resolve-Setting $Extension   'busylightExtension'
$DeviceModel = Resolve-Setting $DeviceModel 'busylightDeviceModel'
$WebhookHost = Resolve-Setting $WebhookHost 'busylightWebhookHost'
$skipAutoStart = Resolve-Switch $NoAutoStart.IsPresent 'busylightNoAutoStart'
$doUninstall   = Resolve-Switch $Uninstall.IsPresent   'busylightUninstall'
$doRemoveData  = Resolve-Switch $RemoveData.IsPresent  'busylightRemoveData'

$installDir = Join-Path $env:LOCALAPPDATA 'Programs\3CXBusyLight'
$installExe = Join-Path $installDir '3CXBusyLight.exe'
$dataDir    = Join-Path $env:LOCALAPPDATA '3CXBusyLight'
$runKey     = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runName    = '3CXBusyLight'

function Stop-BusyLight {
    # Only stop the copy installed by this script, never an unrelated process.
    Get-Process -Name '3CXBusyLight' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -eq $installExe } catch { $false }
    } | ForEach-Object {
        Write-Host "Stopping running instance (PID $($_.Id))."
        $_ | Stop-Process -Force
        $_ | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    }
}

try {
    if ([Security.Principal.WindowsIdentity]::GetCurrent().IsSystem) {
        Write-Host 'ERROR: running as SYSTEM. Run this script as the logged-on user (NinjaOne: Run As = Current Logged on User).'
        exit 10
    }

    if ($doUninstall) {
        Stop-BusyLight
        Remove-ItemProperty -Path $runKey -Name $runName -ErrorAction SilentlyContinue
        Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\3CXBusyLight' -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
        if ($doRemoveData -and (Test-Path $dataDir)) {
            Remove-Item $dataDir -Recurse -Force
            Write-Host 'Settings and logs removed.'
        }
        Write-Host '3CX Busy Light removed.'
        exit 0
    }

    if (-not (Test-Path $SourcePath -PathType Leaf)) {
        Write-Host "ERROR: 3CXBusyLight.exe not found at $SourcePath"
        exit 2
    }

    Stop-BusyLight
    try {
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
        Copy-Item $SourcePath $installExe -Force
    }
    catch {
        Write-Host "ERROR: could not copy the program to $installDir - $($_.Exception.Message)"
        exit 4
    }
    Write-Host "Installed to $installExe"

    # Only values that were supplied are written; everything else keeps its current setting.
    $settings = [ordered]@{
        connection_mode  = $ConnectionMode
        relay_url        = $RelayUrl
        relay_key        = $RelayKey
        sip_server       = $SipServer
        sip_transport    = $SipTransport
        sip_proxy        = $SipProxy
        sip_auth_id      = $SipAuthId
        sip_password     = $SipPassword
        sip_from_extension = $SipFromExtension
        sip_register     = $SipRegister
        light_scheme     = $LightScheme
        pbx_url          = $PbxUrl
        client_id        = $ClientId
        client_secret    = $ApiKey
        extension_number = $Extension
        device_model     = $DeviceModel
        webhook_host     = $WebhookHost
    }
    $setArgs = @()
    foreach ($key in $settings.Keys) {
        if (-not [string]::IsNullOrWhiteSpace($settings[$key])) {
            $setArgs += '--set'
            $setArgs += ('"{0}={1}"' -f $key, $settings[$key])
        }
    }
    if ($setArgs.Count -gt 0) {
        $proc = Start-Process -FilePath $installExe -ArgumentList $setArgs -Wait -PassThru -WindowStyle Hidden
        if ($proc.ExitCode -ne 0) {
            Write-Host "ERROR: the app rejected the settings (exit code $($proc.ExitCode)). See $dataDir\logs."
            exit 3
        }
        $written = ($settings.Keys | Where-Object { -not [string]::IsNullOrWhiteSpace($settings[$_]) }) -join ', '
        Write-Host "Settings written: $written"
    }

    if ($skipAutoStart) {
        Remove-ItemProperty -Path $runKey -Name $runName -ErrorAction SilentlyContinue
    }
    else {
        if (-not (Test-Path $runKey)) { New-Item -Path $runKey -Force | Out-Null }
        Set-ItemProperty -Path $runKey -Name $runName -Value ('"{0}"' -f $installExe)
        Write-Host 'Start with Windows: enabled.'
    }

    Start-Process -FilePath $installExe
    Write-Host '3CX Busy Light started. Look for the round icon in the system tray.'
    exit 0
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)"
    exit 1
}
