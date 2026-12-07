"""Remote Desktop on this server: turn RDP on/off and choose single or multiple sessions per user.

Both settings are written to the Local Group Policy of the computer (gpedit.msc > Computer Configuration >
Administrative Templates > Windows Components > Remote Desktop Services > Remote Desktop Session Host >
Connections), so they show up in the Group Policy editor and survive "gpupdate". The matching registry
values are written too, so the change works at once. Other local policy settings are kept as they are.

A domain Group Policy still wins over the local one; status() reports the effective values so the
program can say when a domain policy overrides the choice made here.
"""
import os, struct
import winreg
import voyager_sys as vsys
import voyager_policy as vpol

TS_POLICY = vpol.TS_POLICY  # SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services
TS_SYSTEM = r'SYSTEM\CurrentControlSet\Control\Terminal Server'
RDP_TCP = TS_SYSTEM + r'\WinStations\RDP-Tcp'
HKLM = winreg.HKEY_LOCAL_MACHINE
VIEW64 = winreg.KEY_WOW64_64KEY
MACHINE_GPO = os.path.join(vpol._SYS32, 'GroupPolicy')
REG_CSE_GUID = '{35378EAC-683F-11D2-A89A-00C04FBBCFA2}'
# Registry client-side extension + its Computer Configuration editor snap-in.
MACHINE_REG_CSE = '[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]'
# Built-in "Remote Desktop" firewall rule group, named by resource id so it works in every Windows language.
RDP_FIREWALL_GROUP = '@FirewallAPI.dll,-28752'
SINGLE, MULTI = 'single', 'multi'

GPO_PATH_HINT = ('gpedit.msc > Computer Configuration > Administrative Templates > Windows Components > '
                 'Remote Desktop Services > Remote Desktop Session Host > Connections')


# ---------------------------------------------------------------- local machine Group Policy (Registry.pol)
def _pol_entry(key, name, typ, data):
    def u(s):
        return (s + '\0').encode('utf-16-le')
    semi = ';'.encode('utf-16-le')
    return ('['.encode('utf-16-le') + u(key) + semi + u(name) + semi + struct.pack('<I', typ) + semi
            + struct.pack('<I', len(data)) + semi + data + ']'.encode('utf-16-le'))


def _bump_gpt_ini(path):
    """Raise the computer part of the GPO version and make sure the registry extension is listed."""
    lines, version, ext = [], 0, ''
    try:
        with open(path, encoding='utf-8', errors='ignore') as f:
            lines = [ln.rstrip('\r\n') for ln in f]
    except OSError:
        pass
    kept = []
    for ln in lines:
        low = ln.lower()
        if low.startswith('version='):
            try:
                version = int(ln.split('=', 1)[1].strip() or 0)
            except ValueError:
                version = 0
        elif low.startswith('gpcmachineextensionnames='):
            ext = ln.split('=', 1)[1].strip()
        elif ln.strip():
            kept.append(ln)
    if REG_CSE_GUID.lower() not in ext.lower():
        ext += MACHINE_REG_CSE
    machine = ((version & 0xFFFF) + 1) & 0xFFFF
    version = (version & 0xFFFF0000) | machine
    if not any(k.strip().lower() == '[general]' for k in kept):
        kept.insert(0, '[General]')
    out = []
    for ln in kept:
        out.append(ln)
        if ln.strip().lower() == '[general]':
            out.append(f'gPCMachineExtensionNames={ext}')
            out.append(f'Version={version}')
    with open(path, 'w', encoding='ascii', errors='ignore', newline='\r\n') as f:
        f.write('\n'.join(out) + '\n')


def set_machine_policy(values):
    """values: {value name under TS_POLICY: dword, or None for "not configured"}.

    Updates the local computer policy file (keeping every other setting), the live registry value,
    and refreshes Group Policy.
    """
    machine_dir = os.path.join(MACHINE_GPO, 'Machine')
    os.makedirs(machine_dir, exist_ok=True)
    pol = os.path.join(machine_dir, 'Registry.pol')
    entries = []
    try:
        with open(pol, 'rb') as f:
            entries = vpol.parse_pol(f.read())
    except (OSError, ValueError, struct.error):
        entries = []
    managed = {n.lower() for n in values}
    managed |= {'**del.' + n for n in managed}
    keep = [e for e in entries if not (e[0].lower() == TS_POLICY.lower() and e[1].lower() in managed)]
    data = bytearray(b'PReg' + struct.pack('<I', 1))
    for key, name, typ, val in keep:
        data += _pol_entry(key, name, typ, val)
    for name, dword in values.items():
        if dword is not None:
            data += _pol_entry(TS_POLICY, name, winreg.REG_DWORD, struct.pack('<I', int(dword)))
    with open(pol, 'wb') as f:
        f.write(bytes(data))
    _bump_gpt_ini(os.path.join(MACHINE_GPO, 'gpt.ini'))

    with winreg.CreateKeyEx(HKLM, TS_POLICY, 0, winreg.KEY_ALL_ACCESS | VIEW64) as k:
        for name, dword in values.items():
            if dword is None:
                try:
                    winreg.DeleteValue(k, name)
                except OSError:
                    pass
            else:
                winreg.SetValueEx(k, name, 0, winreg.REG_DWORD, int(dword))
    try:
        vsys.run(['gpupdate', '/target:computer', '/force'], timeout=180)
    except vsys.CommandError:
        pass  # the registry values above already apply


def read_gpo_values(names):
    """{name: dword or None} as stored in the local computer policy file."""
    out = {n: None for n in names}
    try:
        with open(os.path.join(MACHINE_GPO, 'Machine', 'Registry.pol'), 'rb') as f:
            for key, name, typ, val in vpol.parse_pol(f.read()):
                if key.lower() == TS_POLICY.lower() and typ == winreg.REG_DWORD and len(val) == 4:
                    for n in names:
                        if n.lower() == name.lower():
                            out[n] = struct.unpack('<I', val)[0]
    except (OSError, ValueError, struct.error):
        pass
    return out


def _reg(path, name):
    try:
        with winreg.OpenKey(HKLM, path, 0, winreg.KEY_READ | VIEW64) as k:
            return winreg.QueryValueEx(k, name)[0]
    except OSError:
        return None


# ---------------------------------------------------------------- status
def status():
    """Everything the Remote Desktop tab shows. Policy values win over the plain settings, like in Windows."""
    deny_policy, deny_system = _reg(TS_POLICY, 'fDenyTSConnections'), _reg(TS_SYSTEM, 'fDenyTSConnections')
    single_policy, single_system = _reg(TS_POLICY, 'fSingleSessionPerUser'), _reg(TS_SYSTEM, 'fSingleSessionPerUser')
    deny = deny_policy if deny_policy is not None else (deny_system or 0)
    single = single_policy if single_policy is not None else (1 if single_system is None else single_system)
    gpo = read_gpo_values(['fDenyTSConnections', 'fSingleSessionPerUser'])
    info = {}
    try:
        info = vsys.ps_json(r"""
$svc = Get-CimInstance Win32_Service -Filter "Name='TermService'"
$os = Get-CimInstance Win32_OperatingSystem
$fw = @(Get-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -Direction Inbound -ErrorAction SilentlyContinue)
$rdsh = $null
if ($os.ProductType -ne 1) {
  try { $rdsh = [bool](Get-WindowsFeature -Name RDS-RD-Server).Installed } catch { $rdsh = $null }
}
[pscustomobject]@{
  service = if ($svc) { [string]$svc.State } else { 'Missing' }
  startMode = if ($svc) { [string]$svc.StartMode } else { '' }
  os = [string]$os.Caption
  server = ($os.ProductType -ne 1)
  firewallOpen = (@($fw | Where-Object { $_.Enabled -eq 'True' }).Count -gt 0)
  rdsh = $rdsh
} | ConvertTo-Json -Compress
""", timeout=120) or {}
    except vsys.CommandError:
        info = {}
    port = _reg(RDP_TCP, 'PortNumber') or 3389
    nla = _reg(RDP_TCP, 'UserAuthentication')
    nla_policy = _reg(TS_POLICY, 'UserAuthentication')
    return {
        'enabled': not deny,
        'deny_from_other_policy': bool(deny_policy) and not gpo['fDenyTSConnections'],
        'single': bool(single),
        'single_from_other_policy': single_policy is not None and gpo['fSingleSessionPerUser'] is None,
        'port': int(port),
        'nla': bool(nla_policy if nla_policy is not None else nla),
        'service': info.get('service', 'Unknown'),
        'start_mode': info.get('startMode', ''),
        'os': info.get('os', ''),
        'server': bool(info.get('server', True)),
        'firewall_open': bool(info.get('firewallOpen', False)),
        'rdsh': info.get('rdsh'),
    }


def capacity_text(st):
    """How many people can work at the same time, in plain words."""
    if 'home' in (st.get('os') or '').lower():
        return 'Windows Home edition cannot accept Remote Desktop connections. Use Windows Pro or Windows Server.'
    if not st.get('server'):
        return 'Windows desktop edition: one person at a time (a new sign-in disconnects the current user).'
    if st.get('rdsh'):
        return ('Remote Desktop Session Host role installed: many users at once. Windows needs RDS client '
                'access licences (CALs) after the 120-day grace period.')
    return ('Windows Server without the Remote Desktop Session Host role: at most 2 people at once, '
            'administrators only. Install the role below for more users.')


# ---------------------------------------------------------------- actions
def enable_rdp():
    """Turn Remote Desktop on: policy + setting, service automatic and running, firewall open on the RDP port."""
    set_machine_policy({'fDenyTSConnections': 0})
    vsys.ps(r"""
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0 -Type DWord
Set-Service -Name TermService -StartupType Automatic
if ((Get-Service TermService).Status -ne 'Running') { Start-Service TermService }
Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue
$p = [int](Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp').PortNumber
if ($p -ne 3389) {
  foreach ($proto in 'TCP','UDP') {
    $name = "Voyager Remote Desktop ($proto)"
    $r = Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue
    if ($r) { $r | Enable-NetFirewallRule } else {
      New-NetFirewallRule -DisplayName $name -Direction Inbound -Protocol $proto -LocalPort $p -Action Allow | Out-Null }
  }
}
""", timeout=240)
    st = status()
    if not st['enabled']:
        raise vsys.CommandError('Remote Desktop is still blocked by a domain Group Policy. Ask the domain administrator '
                                'to allow "Allow users to connect remotely by using Remote Desktop Services".')
    return st


def disable_rdp():
    """Turn Remote Desktop off for new connections (sessions already open stay until they sign out)."""
    set_machine_policy({'fDenyTSConnections': 1})
    vsys.ps(r"""
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 1 -Type DWord
Disable-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue
Get-NetFirewallRule -DisplayName 'Voyager Remote Desktop (*' -ErrorAction SilentlyContinue | Disable-NetFirewallRule
""", timeout=120)
    return status()


def set_session_mode(mode):
    """SINGLE: each user has one session and reconnects to it. MULTI: every connection opens a new session."""
    if mode not in (SINGLE, MULTI):
        raise ValueError('mode must be single or multi')
    value = 1 if mode == SINGLE else 0
    set_machine_policy({'fSingleSessionPerUser': value})
    with winreg.CreateKeyEx(HKLM, TS_SYSTEM, 0, winreg.KEY_ALL_ACCESS | VIEW64) as k:
        winreg.SetValueEx(k, 'fSingleSessionPerUser', 0, winreg.REG_DWORD, value)
    return status()


def install_session_host(progress=print):
    """Install the Remote Desktop Session Host role (Windows Server). Returns True when a restart is needed."""
    progress('Installing the Remote Desktop Session Host role (this can take several minutes)...')
    out = vsys.ps_json(r"""
$r = Install-WindowsFeature -Name RDS-RD-Server -IncludeManagementTools
[pscustomobject]@{ ok = [bool]$r.Success; restart = [string]$r.RestartNeeded } | ConvertTo-Json -Compress
""", timeout=1800) or {}
    if not out.get('ok'):
        raise vsys.CommandError('Windows could not install the Remote Desktop Session Host role.')
    return str(out.get('restart', '')).lower() == 'yes'
