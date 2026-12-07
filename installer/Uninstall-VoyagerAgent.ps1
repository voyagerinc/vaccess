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
    # Close the client app (any user session) and any leftover agent process so the files can be removed.
    $prefix = (Join-Path $InstallDir '').ToLowerInvariant()
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($prefix) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
    Remove-Item $InstallDir -Recurse -Force
    Write-Host "Removed installation directory '$InstallDir'."
}

Remove-Item (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Voyager Remote Access.lnk") -Force -ErrorAction SilentlyContinue

if ($PurgeState) {
    $stateDir = "$env:ProgramData\VoyagerRemoteAccess"
    if (Test-Path $stateDir) {
        Remove-Item $stateDir -Recurse -Force
        Write-Host "Purged local device state at '$stateDir'."
    }
}
