"""Windows user accounts and Remote Desktop sessions on this server (local accounts).

Users created here sign in to the published programs, the HTML5 web portal and the full desktop.
Membership of "Remote Desktop Users" (well-known SID S-1-5-32-555) allows Remote Desktop sign-in.
"""
import re
import voyager_sys as vsys

RDP_USERS_SID = 'S-1-5-32-555'
ADMINS_SID = 'S-1-5-32-544'
NAME_RE = re.compile(r'^[A-Za-z0-9][A-Za-z0-9._-]{0,19}$')
DAYS = ['M', 'T', 'W', 'Th', 'F', 'Sa', 'Su']


def valid_name(name):
    return bool(NAME_RE.match(name or ''))


def is_domain_controller():
    try:
        role = vsys.ps('(Get-CimInstance Win32_ComputerSystem).DomainRole').strip()
        return role in ('4', '5')
    except vsys.CommandError:
        return False


def list_users():
    """[{Name, FullName, Enabled, LastLogon, Description, Rdp, Admin}] for local accounts."""
    script = r"""
$rdp = @(); $adm = @()
try { $rdp = @(Get-LocalGroupMember -SID 'S-1-5-32-555' | ForEach-Object { ($_.Name -split '\\')[-1] }) } catch {}
try { $adm = @(Get-LocalGroupMember -SID 'S-1-5-32-544' | ForEach-Object { ($_.Name -split '\\')[-1] }) } catch {}
$list = Get-LocalUser | ForEach-Object {
  [pscustomobject]@{
    Name = $_.Name; FullName = $_.FullName; Enabled = $_.Enabled; Description = $_.Description
    LastLogon = $(if ($_.LastLogon) { $_.LastLogon.ToString('yyyy-MM-dd HH:mm') } else { '' })
    Rdp = $rdp -contains $_.Name; Admin = $adm -contains $_.Name
  }
}
ConvertTo-Json -InputObject @($list) -Compress
"""
    return vsys.ps_json(script) or []


def create_user(name, full_name, password, rdp=True, must_change=False):
    if not valid_name(name):
        raise vsys.CommandError('User name: 1-20 letters, digits, dot, dash or underscore (no spaces).')
    if len(password or '') < 8:
        raise vsys.CommandError('Password must be at least 8 characters.')
    vsys.ps(r"""
$pw = ConvertTo-SecureString $env:V_PW -AsPlainText -Force
New-LocalUser -Name $env:V_NAME -Password $pw -FullName $env:V_FULL -Description 'Created by Voyager RemoteApp Server Manager' -PasswordNeverExpires:$true | Out-Null
if ($env:V_RDP -eq '1') { Add-LocalGroupMember -SID 'S-1-5-32-555' -Member $env:V_NAME }
Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $env:V_NAME -ErrorAction SilentlyContinue
""", {'V_NAME': name, 'V_FULL': full_name or name, 'V_PW': password, 'V_RDP': '1' if rdp else '0'})
    if must_change:
        vsys.run(['net', 'user', name, '/logonpasswordchg:yes'], check=True)


def set_password(name, password):
    if len(password or '') < 8:
        raise vsys.CommandError('Password must be at least 8 characters.')
    vsys.ps(r"Set-LocalUser -Name $env:V_NAME -Password (ConvertTo-SecureString $env:V_PW -AsPlainText -Force)",
            {'V_NAME': name, 'V_PW': password})


def set_enabled(name, enabled):
    vsys.ps(('Enable' if enabled else 'Disable') + r'-LocalUser -Name $env:V_NAME', {'V_NAME': name})


def set_rdp(name, allowed):
    if allowed:
        vsys.ps(r"Add-LocalGroupMember -SID 'S-1-5-32-555' -Member $env:V_NAME", {'V_NAME': name})
    else:
        vsys.ps(r"Remove-LocalGroupMember -SID 'S-1-5-32-555' -Member $env:V_NAME", {'V_NAME': name})


def delete_user(name):
    vsys.ps(r'Remove-LocalUser -Name $env:V_NAME', {'V_NAME': name})


def logon_hours_arg(days, start, end):
    """net user /times value, e.g. ('M','T','W','Th','F'), 8, 18 -> 'M,T,W,Th,F,08:00-18:00'. Empty days = 'all'."""
    if not days:
        return 'all'
    if not (0 <= start < end <= 24):
        raise vsys.CommandError('Working hours: the start hour must be before the end hour (0-24).')
    return ','.join(d for d in DAYS if d in days) + f',{start:02d}:00-{end:02d}:00'


def set_logon_hours(name, days, start, end):
    """Restrict when the user may sign in; with 'force logoff' the session ends when the hours run out."""
    if not valid_name(name):
        raise vsys.CommandError('Invalid user name.')
    vsys.run(['net', 'user', name, '/times:' + logon_hours_arg(days, start, end)], check=True)


def set_force_logoff(enabled):
    """Log users off when their allowed hours end (net accounts /forcelogoff)."""
    vsys.run(['net', 'accounts', '/forcelogoff:' + ('0' if enabled else 'no')], check=True)


# ---------------------------------------------------------------- sessions
def parse_qwinsta(text):
    """Parse `query session` output into [{id, user, state, session}] (user sessions only)."""
    rows = []
    for line in text.splitlines()[1:]:
        line = line.rstrip()
        if not line.strip():
            continue
        parts = line[1:].split()
        ids = [i for i, p in enumerate(parts) if p.isdigit()]
        if not ids:
            continue
        i = ids[0]
        sid = int(parts[i])
        before, after = parts[:i], parts[i + 1:]
        session = before[0] if len(before) >= 2 or (before and before[0].lower().startswith(('rdp-', 'console', 'services'))) else ''
        user = before[-1] if len(before) == 2 else (before[0] if before and not session else '')
        state = after[0] if after else ''
        if sid == 0 or (not user and state.lower() in ('listen', 'down')) or session.lower() == 'services':
            continue
        if not user:
            continue
        rows.append({'id': sid, 'user': user, 'state': state, 'session': session})
    return rows


def list_sessions():
    try:
        _, out = vsys.run(['query', 'session'])
    except vsys.CommandError:
        raise vsys.CommandError('Session list is not available: this Windows edition has no Remote Desktop host (use Windows Server).')
    return parse_qwinsta(out)


def logoff_session(sid):
    vsys.run(['logoff', str(int(sid))], check=True)


def disconnect_session(sid):
    vsys.run(['tsdiscon', str(int(sid))], check=True)


def message_session(sid, text):
    vsys.run(['msg', str(int(sid)), '/TIME:60', text[:250]], check=True)
