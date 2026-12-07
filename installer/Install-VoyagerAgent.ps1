<#
.SYNOPSIS
    Installs or upgrades the Voyager Remote Access Windows Agent service and Desktop Client.
    Supports OS prerequisite checks, backup/rollback on failed upgrade, service recovery, and enrollment.
#>
[CmdletBinding()]
param(
    [string]$SourcePublishDir = "$PSScriptRoot\..\publish",
    [string]$InstallDir = "$env:ProgramFiles\VoyagerRemoteAccess",
    [string]$ControlApiUrl = "https://vaccess.voyager.co.in",
    [string]$EnrollmentToken = ""
)

$ErrorActionPreference = "Stop"
$ServiceName = "VoyagerRemoteAgent"
$LogDir = "$env:ProgramData\VoyagerRemoteAccess\logs"
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogFile = Join-Path $LogDir "install-$(Get-Date -Format 'yyyyMMdd-HHmmss').log"

function Write-Log([string]$Message) {
    $line = "[$(Get-Date -Format 'u')] $Message"
    Write-Host $line
    Add-Content -Path $LogFile -Value $line
}

# 1. Administrator check
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Install-VoyagerAgent.ps1 must be run from an elevated Administrator PowerShell prompt."
}

# 2. OS compatibility check (PRD Section 12.1 & 13)
$os = Get-CimInstance Win32_OperatingSystem
$build = [int]$os.BuildNumber
Write-Log "Detected OS: $($os.Caption) (Build $build)"
if ($build -lt 14393) {
    Write-Warning "Legacy Windows OS detected (build < 14393). Windows 10/11 and Windows Server 2016+ are the supported targets."
}

$agentSrc = Join-Path $SourcePublishDir "agent"
$desktopSrc = Join-Path $SourcePublishDir "desktop"
if (-not (Test-Path (Join-Path $agentSrc "Voyager.Agent.exe"))) {
    throw "Published agent binaries not found at '$agentSrc'. Run 'dotnet publish' first."
}

# Closes Voyager programs (agent and client app, in every user session) that run from the install folder,
# so their files can be replaced.
function Stop-VoyagerProcesses([string]$Dir) {
    $prefix = (Join-Path $Dir '').ToLowerInvariant()
    $procs = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($prefix) })
    foreach ($p in $procs) {
        Write-Log "Closing $($p.Name) (process $($p.ProcessId)) so it can be updated..."
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($procs.Count -gt 0) { Start-Sleep -Seconds 2 }
}

# Puts the backup back over the install folder. Copies over the files instead of deleting the folder first,
# so a locked file can't break the rollback.
function Restore-VoyagerBackup([string]$Backup, [string]$Dir) {
    Stop-VoyagerProcesses $Dir
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    Copy-Item "$Backup\*" "$Dir\" -Recurse -Force
}

# 3. Backup existing installation for rollback
$BackupDir = "$InstallDir.bak"
$existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existingSvc) {
    Write-Log "Stopping existing service '$ServiceName' for upgrade..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}
if (Test-Path $InstallDir) { Stop-VoyagerProcesses $InstallDir }

if (Test-Path $InstallDir) {
    if (Test-Path $BackupDir) { Remove-Item $BackupDir -Recurse -Force }
    Copy-Item $InstallDir $BackupDir -Recurse -Force
    Write-Log "Created upgrade backup at '$BackupDir'."
}

try {
    New-Item -ItemType Directory -Force -Path "$InstallDir\agent" | Out-Null
    Copy-Item "$agentSrc\*" "$InstallDir\agent\" -Recurse -Force

    if (Test-Path $desktopSrc) {
        New-Item -ItemType Directory -Force -Path "$InstallDir\desktop" | Out-Null
        Copy-Item "$desktopSrc\*" "$InstallDir\desktop\" -Recurse -Force

        # Start Menu shortcut for every user: Start > Voyager Remote Access
        try {
            $desktopExe = Join-Path $InstallDir "desktop\Voyager.Desktop.exe"
            $lnkPath = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Voyager Remote Access.lnk"
            $wsh = New-Object -ComObject WScript.Shell
            $lnk = $wsh.CreateShortcut($lnkPath)
            $lnk.TargetPath = $desktopExe
            $lnk.WorkingDirectory = Join-Path $InstallDir "desktop"
            $lnk.IconLocation = $desktopExe
            $lnk.Save()
            Write-Log "Added Start Menu shortcut 'Voyager Remote Access'."
        } catch {
            Write-Log "Could not add Start Menu shortcut: $_"
        }
    }

    $agentExe = Join-Path $InstallDir "agent\Voyager.Agent.exe"

    if (-not $existingSvc) {
        Write-Log "Creating Windows Service '$ServiceName'..."
        sc.exe create $ServiceName binPath= "`"$agentExe`"" start= auto DisplayName= "Voyager Remote Access Agent" | Out-Null
    } else {
        sc.exe config $ServiceName binPath= "`"$agentExe`"" start= auto | Out-Null
    }

    # Configure automatic recovery on failure
    sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
    sc.exe description $ServiceName "Maintains Voyager private WireGuard overlay connectivity and RDP tunnel coordination." | Out-Null

    if (-not [string]::IsNullOrWhiteSpace($EnrollmentToken)) {
        Write-Log "Enrolling device with Control Plane '$ControlApiUrl'..."
        & $agentExe --enroll $EnrollmentToken --api $ControlApiUrl
        if ($LASTEXITCODE -ne 0) {
            throw "Agent enrollment exited with code $LASTEXITCODE."
        }
    }

    Write-Log "Starting '$ServiceName'..."
    Start-Service -Name $ServiceName
    Write-Log "Installation succeeded."
}
catch {
    Write-Log "ERROR during install/upgrade: $_"
    if (Test-Path $BackupDir) {
        Write-Log "Rolling back to previous version from '$BackupDir'..."
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try {
            Restore-VoyagerBackup $BackupDir $InstallDir
            Write-Log "Rollback complete."
        } catch {
            Write-Log "Rollback could not restore every file: $_. The previous version is kept at '$BackupDir'."
        }
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    }
    throw
}
