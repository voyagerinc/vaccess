"""Support & updates for the RDP Server Manager.

* Diagnostics: a plain-text report of this server (sent with support tickets, never contains passwords).
* Repairs: the fixes Voyager support can suggest (see SupportActions in the cloud API), run only after
  the local administrator confirms.
* Self-update: the new EXE is downloaded from the licensing server, checked (SHA-256 + "MZ"), then swapped in
  by a small script after this program exits; the previous version is kept as .bak.
"""
import json, os, platform, socket, subprocess, sys, tempfile, time
import voyager_sys as vsys

ACTIONS = {
    'repair_remoteapps': 'Repair published programs',
    'repair_printing': 'Repair printing',
    'restart_rds': 'Restart Remote Desktop Services (disconnects all users)',
    'gpupdate': 'Re-apply server policies',
    'install_update': 'Install the latest Server Manager',
    'send_diagnostics': 'Send fresh diagnostics',
}
UPDATE_DIR = os.path.join(vsys.DATA_DIR, 'updates')


def _section(title, body):
    return f'\n== {title} ==\n{(body or "").strip()}\n'


def _ps_text(script, timeout=60):
    try:
        return vsys.ps(script, timeout=timeout)
    except vsys.CommandError as e:
        return f'(unavailable: {e})'


def collect_diagnostics(app_version, license_summary, cfg, apps, extra=None):
    """Plain-text report for Voyager support. No passwords or license secrets are included."""
    parts = [f'Voyager RDP Server Manager {app_version}', f'Host: {socket.gethostname()}',
             f'Collected: {time.strftime("%Y-%m-%d %H:%M:%S %z")}', f'License: {license_summary}']
    parts.append(_section('Windows', _ps_text(
        "$o=Get-CimInstance Win32_OperatingSystem; \"$($o.Caption) $($o.Version) build $($o.BuildNumber)\"; "
        "\"Uptime: $([int]((Get-Date)-$o.LastBootUpTime).TotalHours) h\"; "
        "\"Memory free: $([int]($o.FreePhysicalMemory/1024)) MB of $([int]($o.TotalVisibleMemorySize/1024)) MB\"; "
        "Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { \"Disk $($_.DeviceID) free $([int]($_.FreeSpace/1GB)) GB of $([int]($_.Size/1GB)) GB\" }")))
    parts.append(_section('Remote Desktop', _ps_text(
        "$ts='HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server'; "
        "\"RDP enabled: $(-not (Get-ItemProperty $ts).fDenyTSConnections)\"; "
        "\"Port: $((Get-ItemProperty \"$ts\\WinStations\\RDP-Tcp\").PortNumber)\"; "
        "\"TermService: $((Get-Service TermService).Status)\"; "
        "try { \"RDS role: $((Get-WindowsFeature RDS-RD-Server).InstallState)\" } catch { 'RDS role: n/a (not Windows Server)' }; "
        "$p='HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\Terminal Services'; "
        "if (Test-Path $p) { (Get-ItemProperty $p | Select-Object * -ExcludeProperty PS* | Out-String).Trim() } else { 'No RDS policies set' }")))
    pub = [f"{a.get('display')} | {a.get('alias')} | {a.get('program')} | {'OK' if os.path.isfile(a.get('program', '')) else 'EXE MISSING'}"
           for a in apps]
    parts.append(_section('Published programs', '\n'.join(pub) or 'none'))
    safe_cfg = {k: v for k, v in (cfg or {}).items() if k not in ('apps', 'sign_thumb')}
    parts.append(_section('Server Manager settings', json.dumps(safe_cfg, indent=1)))
    try:
        sessions = vsys.run(['query', 'session'])[1]
    except vsys.CommandError as e:
        sessions = f'(unavailable: {e})'
    parts.append(_section('Sessions', sessions))
    parts.append(_section('Recent Remote Desktop errors (24 h)', _ps_text(
        "$logs='Microsoft-Windows-TerminalServices-LocalSessionManager/Operational','Microsoft-Windows-TerminalServices-RemoteConnectionManager/Admin','Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational'; "
        "Get-WinEvent -FilterHashtable @{LogName=$logs; Level=1,2,3; StartTime=(Get-Date).AddHours(-24)} -MaxEvents 40 -ErrorAction SilentlyContinue | "
        "ForEach-Object { \"$($_.TimeCreated.ToString('MM-dd HH:mm')) [$($_.Id)] $(($_.Message -split \"`n\")[0])\" }", timeout=90)))
    parts.append(_section('Printing', _ps_text(
        "Get-Printer | ForEach-Object { \"$($_.Name) | $($_.DriverName) | $($_.PortName)\" }; "
        "\"Spooler: $((Get-Service Spooler).Status)\"")))
    for title, body in (extra or {}).items():
        parts.append(_section(title, body))
    return '\n'.join(parts)[:500000]


# ---------------------------------------------------------------- repairs
def restart_remote_desktop():
    vsys.ps('Restart-Service -Name TermService -Force', timeout=240)


def refresh_policy():
    vsys.run(['gpupdate', '/force'], timeout=300, check=False)


# ---------------------------------------------------------------- self-update
def current_exe():
    return sys.executable if getattr(sys, 'frozen', False) else None


def apply_update(new_exe):
    """Swap the running EXE for ``new_exe`` after this process exits, then start it. Returns False when not
    running as a built EXE (development), True when the swap was scheduled (the caller must exit now)."""
    target = current_exe()
    if not target:
        return False
    backup = target + '.bak'
    script = os.path.join(tempfile.gettempdir(), f'voyager_update_{os.getpid()}.cmd')
    with open(script, 'w', encoding='mbcs', newline='\r\n') as f:
        f.write('@echo off\n'
                f'set PID={os.getpid()}\n'
                ':wait\n'
                'tasklist /FI "PID eq %PID%" 2>NUL | find "%PID%" >NUL && (timeout /t 1 /nobreak >NUL & goto wait)\n'
                f'copy /y "{target}" "{backup}" >NUL\n'
                f'copy /y "{new_exe}" "{target}" >NUL || copy /y "{backup}" "{target}" >NUL\n'
                f'start "" "{target}"\n'
                'del "%~f0"\n')
    subprocess.Popen(['cmd.exe', '/c', script], creationflags=vsys.NO_WINDOW | 0x00000008, close_fds=True)
    return True


def rollback_available():
    t = current_exe()
    return bool(t and os.path.isfile(t + '.bak'))


def platform_summary():
    return f'{platform.system()} {platform.release()} ({platform.version()})'
