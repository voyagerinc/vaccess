<#
.SYNOPSIS
  Removes Voyager software from this Windows computer:
    - Voyager Remote Access (VPN): server agent service + client app
    - Voyager RDP Server Manager: published programs, printer, defender, web access, lockdown policy,
      signing certificate, and releases this server's RDP license seat
    - Voyager RemoteApp icons installed for the current user (client PCs)

.EXAMPLE
  Uninstall-Voyager.cmd                      (double-click: asks what to remove)
  .\Uninstall-Voyager.ps1 -Product All -Yes  (no questions)
  .\Uninstall-Voyager.ps1 -Product Rdp -KeepData
#>
[CmdletBinding()]
param(
    [ValidateSet('Ask', 'All', 'Vpn', 'Rdp')]
    [string]$Product = 'Ask',
    [switch]$Yes,          # don't ask for confirmation
    [switch]$KeepData      # keep settings, logs and device identity under C:\ProgramData
)

$ErrorActionPreference = 'Continue'
$LogDir = Join-Path $env:ProgramData 'VoyagerUninstall'
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogFile = Join-Path $LogDir ("uninstall-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))

function Write-Log([string]$Message, [string]$Color = 'Gray') {
    $line = "[{0:yyyy-MM-dd HH:mm:ss}] {1}" -f (Get-Date), $Message
    Add-Content -Path $LogFile -Value $line
    Write-Host $Message -ForegroundColor $Color
}

function Stop-ProcessesUnder([string]$Dir) {
    if (-not $Dir) { return }
    $prefix = (Join-Path $Dir '').ToLowerInvariant()
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($prefix) } |
        ForEach-Object {
            Write-Log "  Closing $($_.Name) (process $($_.ProcessId))"
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
}

function Remove-Folder([string]$Dir) {
    if (-not (Test-Path -LiteralPath $Dir)) { return }
    for ($i = 1; $i -le 3; $i++) {
        Remove-Item -LiteralPath $Dir -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $Dir)) { Write-Log "  Removed $Dir"; return }
        Start-Sleep -Seconds 2
    }
    Write-Log "  Could not remove every file in $Dir (in use). Restart Windows and run the uninstaller again." 'Yellow'
}

# ---------------------------------------------------------------- admin check
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host 'Please run the uninstaller as Administrator (right-click > Run as administrator).' -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------- what is installed
$VpnDir      = Join-Path $env:ProgramFiles 'VoyagerRemoteAccess'
$VpnData     = Join-Path $env:ProgramData 'VoyagerRemoteAccess'
$VpnService  = 'VoyagerRemoteAgent'
$RdpDir      = Join-Path $env:ProgramFiles 'VoyagerRemoteApp'
$RdpData     = Join-Path $env:ProgramData 'VoyagerRemoteApp'
$ClientPkgs  = Join-Path $env:LOCALAPPDATA 'VoyagerRemoteApp'

$hasVpn = (Get-Service $VpnService -ErrorAction SilentlyContinue) -or (Test-Path $VpnDir) -or (Test-Path $VpnData)
$hasRdp = (Test-Path $RdpData) -or (Test-Path $RdpDir) -or
          (Get-ScheduledTask -TaskName 'Voyager Print Service' -ErrorAction SilentlyContinue) -or
          (Get-ScheduledTask -TaskName 'Voyager RDP Defender' -ErrorAction SilentlyContinue)
$hasClient = Test-Path $ClientPkgs

Write-Host ''
Write-Host '  Voyager Uninstaller' -ForegroundColor Cyan
Write-Host '  -------------------'
Write-Host ("  [1] Voyager Remote Access (VPN agent + client app) : " + ($(if ($hasVpn) { 'installed' } else { 'not found' })))
Write-Host ("  [2] Voyager RDP Server Manager                      : " + ($(if ($hasRdp) { 'installed' } else { 'not found' })))
Write-Host ("      RemoteApp icons for this user (client PC)       : " + ($(if ($hasClient) { 'installed' } else { 'not found' })))
Write-Host ''

if ($Product -eq 'Ask') {
    $choice = Read-Host 'Remove which? 1 = VPN, 2 = RDP Server Manager, 3 = Both, Q = quit'
    switch ($choice.Trim().ToUpperInvariant()) {
        '1' { $Product = 'Vpn' }
        '2' { $Product = 'Rdp' }
        '3' { $Product = 'All' }
        default { Write-Host 'Nothing removed.'; exit 0 }
    }
}
$doVpn = $Product -in 'All', 'Vpn'
$doRdp = $Product -in 'All', 'Rdp'

if (-not $Yes) {
    $what = @()
    if ($doVpn) { $what += 'Voyager Remote Access (VPN)' }
    if ($doRdp) { $what += 'Voyager RDP Server Manager' }
    Write-Host ("This removes: " + ($what -join ' and ')) -ForegroundColor Yellow
    if ($doRdp) { Write-Host 'Users connected through published programs will be disconnected from those programs.' -ForegroundColor Yellow }
    if ((Read-Host 'Type YES to continue') -cne 'YES') { Write-Host 'Nothing removed.'; exit 0 }
}

# ================================================================= VPN: agent service + client app
if ($doVpn) {
    Write-Log 'Removing Voyager Remote Access (VPN)...' 'Cyan'
    if (Get-Service $VpnService -ErrorAction SilentlyContinue) {
        Stop-Service $VpnService -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        sc.exe delete $VpnService | Out-Null
        Write-Log '  Removed service VoyagerRemoteAgent'
    }
    # The agent normally removes its tunnel on stop; remove a leftover one just in case.
    $tunnel = Get-Service -Name 'WireGuardTunnel$voyager0' -ErrorAction SilentlyContinue
    if ($tunnel) {
        Stop-Service $tunnel.Name -Force -ErrorAction SilentlyContinue
        sc.exe delete $tunnel.Name | Out-Null
        Write-Log '  Removed leftover VPN tunnel service'
    }
    Stop-ProcessesUnder $VpnDir
    Start-Sleep -Seconds 1
    Remove-Folder $VpnDir
    Remove-Folder "$VpnDir.bak"
    Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Voyager Remote Access.lnk') -Force -ErrorAction SilentlyContinue
    # Client app started from another folder (e.g. Downloads)
    Get-Process -Name 'Voyager.Desktop' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (-not $KeepData) {
        Remove-Folder $VpnData
        Remove-Folder (Join-Path $env:LOCALAPPDATA 'VoyagerRemoteAccess')
    }
    Write-Log '  Voyager Remote Access removed. Also click Remove for this device in the portal (Devices).' 'Green'
}

# ================================================================= RDP Server Manager
if ($doRdp) {
    Write-Log 'Removing Voyager RDP Server Manager...' 'Cyan'
    Get-Process -Name 'Voyager_RemoteApp_Server_Manager*' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

    # 1. Release this server's license seat on the license server
    $licFile = Join-Path $RdpData 'license.dat'
    if (Test-Path $licFile) {
        try {
            Add-Type -AssemblyName System.Security
            $entropy = [Text.Encoding]::ASCII.GetBytes('Voyager.RemoteApp.License.v1')
            $plain = [Security.Cryptography.ProtectedData]::Unprotect(
                [IO.File]::ReadAllBytes($licFile), $entropy, [Security.Cryptography.DataProtectionScope]::LocalMachine)
            $lic = [Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json
            if ($lic.activation_id -and $lic.secret -and $lic.server) {
                $guid = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
                $sha = [Security.Cryptography.SHA256]::Create()
                $machineId = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes('voyager-remoteapp|' + $guid.Trim().ToLowerInvariant())) |
                    ForEach-Object { $_.ToString('x2') })
                $url = $lic.server.TrimEnd('/') + '/api/remoteapp/deactivate'
                if ($url -match '^https://' -or $url -match '^http://(localhost|127\.0\.0\.1)[:/]') {
                    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
                    $body = @{ activationId = $lic.activation_id; activationSecret = $lic.secret; machineId = $machineId; appVersion = 'uninstaller' } | ConvertTo-Json
                    Invoke-RestMethod -Method Post -Uri $url -Body $body -ContentType 'application/json' -TimeoutSec 15 | Out-Null
                    Write-Log '  Released this server''s RDP license seat'
                }
            }
        } catch {
            Write-Log "  Could not release the license seat online ($($_.Exception.Message)). The company admin can deactivate this server in the portal (Licensing)." 'Yellow'
        }
    }

    # 2. Published programs (RemoteApps) created by Voyager, and the Logout app
    $appsKey = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Terminal Server\TSAppAllowList\Applications'
    $aliases = @('VoyagerLogout')
    $cfgFile = Join-Path $RdpData 'server_config.json'
    if (Test-Path $cfgFile) {
        try { $aliases += @((Get-Content $cfgFile -Raw -Encoding UTF8 | ConvertFrom-Json).apps | ForEach-Object { $_.alias }) } catch {}
    }
    foreach ($a in ($aliases | Where-Object { $_ } | Select-Object -Unique)) {
        if (Test-Path "$appsKey\$a") {
            Remove-Item "$appsKey\$a" -Recurse -Force -ErrorAction SilentlyContinue
            Write-Log "  Unpublished program '$a'"
        }
    }

    # 3. Voyager Universal Printer
    Stop-ScheduledTask -TaskName 'Voyager Print Service' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'Voyager Print Service' -Confirm:$false -ErrorAction SilentlyContinue
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*print_server.ps1*' -or $_.CommandLine -like '*print_session.ps1*' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    if (Get-Printer -Name 'Voyager Universal Printer' -ErrorAction SilentlyContinue) {
        Get-PrintJob -PrinterName 'Voyager Universal Printer' -ErrorAction SilentlyContinue | Remove-PrintJob -ErrorAction SilentlyContinue
        Remove-Printer -Name 'Voyager Universal Printer' -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        Remove-PrinterPort -Name '\\.\pipe\VoyagerPrint' -ErrorAction SilentlyContinue
        Write-Log '  Removed Voyager Universal Printer'
    }

    # Hourly updater task (installs updates the company admin starts in the portal)
    if (Get-ScheduledTask -TaskName 'Voyager Server Manager Updater' -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName 'Voyager Server Manager Updater' -Confirm:$false -ErrorAction SilentlyContinue
        Write-Log '  Removed Server Manager updater task'
    }

    # 4. Brute-force defender and its IP blocks
    if (Get-ScheduledTask -TaskName 'Voyager RDP Defender' -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName 'Voyager RDP Defender' -Confirm:$false -ErrorAction SilentlyContinue
        Write-Log '  Removed RDP defender task'
    }
    $blocks = @(Get-NetFirewallRule -DisplayName 'Voyager Block *' -ErrorAction SilentlyContinue)
    if ($blocks.Count -gt 0) {
        $blocks | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        Write-Log "  Removed $($blocks.Count) blocked-IP firewall rule(s)"
    }

    # 5. HTML5 web access (Myrtille) and the Voyager web page
    foreach ($root in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
        Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object {
            $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
            if ($p.DisplayName -like 'Myrtille*' -and $_.PSChildName -match '^\{.+\}$') {
                Write-Log '  Removing HTML5 web access (Myrtille)... this can take a few minutes'
                Start-Process msiexec.exe -ArgumentList @('/x', $_.PSChildName, '/qn', '/norestart') -Wait
            }
        }
    }
    Remove-Folder (Join-Path $env:SystemDrive 'inetpub\wwwroot\voyager')
    Remove-NetFirewallRule -DisplayName 'Voyager Web Access (HTTPS)' -ErrorAction SilentlyContinue

    # 6. Session lockdown for non-administrators (local group policy written by Voyager)
    $gpo = Join-Path $env:SystemRoot 'System32\GroupPolicyUsers\S-1-5-32-545'
    if (Test-Path $gpo) {
        Remove-Folder $gpo
        gpupdate /target:user /force | Out-Null
        Write-Log '  Removed non-administrator lockdown policy'
    }

    # 7. Program signing certificate
    foreach ($store in 'My', 'Root', 'TrustedPublisher') {
        Get-ChildItem "Cert:\LocalMachine\$store" -ErrorAction SilentlyContinue |
            Where-Object { $_.Subject -like 'CN=Voyager RemoteApp Publisher*' } |
            ForEach-Object { Remove-Item $_.PSPath -Force -ErrorAction SilentlyContinue; Write-Log "  Removed certificate from $store" }
    }

    # 8. Files
    Stop-ProcessesUnder $RdpDir
    Remove-Folder $RdpDir
    if (-not $KeepData) { Remove-Folder $RdpData }

    # Kept on purpose: changing these back could lock people out.
    $port = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name PortNumber -ErrorAction SilentlyContinue).PortNumber
    Write-Log '  Kept (Windows settings): RDP port, Remote Desktop policies, password/lockout rules and local users.' 'Gray'
    if ($port -and $port -ne 3389) {
        Write-Log "  Remote Desktop still listens on port $port (changed with the Server Manager). Its firewall rule is kept." 'Yellow'
    }
    Write-Log '  Voyager RDP Server Manager removed. Delete Voyager_RemoteApp_Server_Manager.exe wherever you saved it.' 'Green'
}

# ================================================================= RemoteApp icons for this user (client PC)
if ($hasClient -and ($doRdp -or $doVpn)) {
    Get-ChildItem $ClientPkgs -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        $dest = $_.FullName
        try {
            $m = Get-Content (Join-Path $dest 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $desktop = [Environment]::GetFolderPath('Desktop')
            foreach ($s in $m.shortcuts) { Remove-Item -LiteralPath (Join-Path $desktop ($s.name + '.lnk')) -Force -ErrorAction SilentlyContinue }
            if ($m.title) { Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath('Programs')) $m.title) -Recurse -Force -ErrorAction SilentlyContinue }
        } catch {}
        Stop-ProcessesUnder $dest
        Remove-Folder $dest
    }
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'VoyagerPrintClient' -ErrorAction SilentlyContinue
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like '*voyager_print_client.ps1*' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Remove-Folder $ClientPkgs
    Write-Log '  Removed RemoteApp icons for this user' 'Green'
}

Write-Host ''
Write-Log "Done. Log: $LogFile" 'Green'
