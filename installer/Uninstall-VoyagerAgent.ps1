[CmdletBinding()]
param(
    [string]$InstallDir = "$env:ProgramFiles\VoyagerRemoteAccess",
    [switch]$PurgeState
)

$ServiceName = "VoyagerRemoteAgent"
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    Write-Host "Removed service '$ServiceName'."
}

if (Test-Path $InstallDir) {
    Remove-Item $InstallDir -Recurse -Force
    Write-Host "Removed installation directory '$InstallDir'."
}

if ($PurgeState) {
    $stateDir = "$env:ProgramData\VoyagerRemoteAccess"
    if (Test-Path $stateDir) {
        Remove-Item $stateDir -Recurse -Force
        Write-Host "Purged local device state at '$stateDir'."
    }
}
