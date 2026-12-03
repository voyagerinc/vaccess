"""Remote Desktop server policies (machine) and session lockdown for non-administrators (user policy).

Machine settings are the documented Remote Desktop Services policy values under
HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\Terminal Services ("not configured" = value removed).
Lockdown is written as the local multi-user Group Policy for *Non-Administrators*
(%SystemRoot%\\System32\\GroupPolicyUsers\\S-1-5-32-545), so administrators are never locked out.
"""
import os, struct
import winreg
import voyager_sys as vsys

TS_POLICY = r'SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
HKLM = winreg.HKEY_LOCAL_MACHINE
VIEW64 = winreg.KEY_WOW64_64KEY

# (value name, label, kind, on value, off value). kind: minutes | count | bool
# bool: ticked writes "on", unticked writes "off" when given, otherwise removes the value (not configured).
SETTINGS = [
    ('MaxIdleTime', 'Disconnect idle sessions after (minutes)', 'minutes', None, None),
    ('MaxDisconnectionTime', 'End disconnected sessions after (minutes)', 'minutes', None, None),
    ('MaxConnectionTime', 'Maximum session length (minutes)', 'minutes', None, None),
    ('RemoteAppLogoffTimeLimit', 'Log off RemoteApp sessions after the last program closes (minutes)', 'minutes', None, None),
    ('MaxInstanceCount', 'Maximum simultaneous connections', 'count', None, None),
    ('fResetBroken', 'End the session (log off) when a time limit is reached', 'bool', 1, None),
    ('fSingleSessionPerUser', 'Restrict each user to a single session', 'bool', 1, 0),
    ('fDisableClip', 'Block clipboard redirection', 'bool', 1, None),
    ('fDisableCdm', 'Block drive redirection (also stops the Voyager Universal Printer)', 'bool', 1, None),
    ('fDisableCpm', "Block users' own printers", 'bool', 1, None),
    ('fDisableCcm', 'Block COM port redirection', 'bool', 1, None),
    ('fDisableLPT', 'Block LPT port redirection', 'bool', 1, None),
    ('fDisableAudioCapture', 'Block microphone redirection', 'bool', 1, None),
    ('fDisablePNPRedir', 'Block plug-and-play device redirection', 'bool', 1, None),
    ('UserAuthentication', 'Require Network Level Authentication (NLA)', 'bool', 1, None),
    ('SecurityLayer', 'Require TLS for Remote Desktop connections', 'bool', 2, None),
    ('MinEncryptionLevel', 'Require high encryption', 'bool', 3, None),
    ('fPromptForPassword', 'Always ask for the password on connect', 'bool', 1, None),
    ('fNoRemoteDesktopWallpaper', 'Remove the desktop wallpaper in sessions', 'bool', 1, None),
]
GROUPS = [
    ('Session time limits', ['MaxIdleTime', 'MaxDisconnectionTime', 'MaxConnectionTime', 'RemoteAppLogoffTimeLimit', 'fResetBroken']),
    ('Connections', ['MaxInstanceCount', 'fSingleSessionPerUser']),
    ('Device redirection', ['fDisableClip', 'fDisableCdm', 'fDisableCpm', 'fDisableCcm', 'fDisableLPT', 'fDisableAudioCapture', 'fDisablePNPRedir']),
    ('Security', ['UserAuthentication', 'SecurityLayer', 'MinEncryptionLevel', 'fPromptForPassword']),
    ('Appearance', ['fNoRemoteDesktopWallpaper']),
]
BY_NAME = {s[0]: s for s in SETTINGS}
RECOMMENDED = {'MaxDisconnectionTime': 120, 'fResetBroken': True, 'UserAuthentication': True, 'SecurityLayer': True,
               'MinEncryptionLevel': True, 'RemoteAppLogoffTimeLimit': 5}


def read_policies():
    """{name: minutes|count|bool|None}. None = not configured."""
    raw = {}
    try:
        with winreg.OpenKey(HKLM, TS_POLICY, 0, winreg.KEY_READ | VIEW64) as k:
            for name, *_ in SETTINGS:
                try:
                    raw[name] = winreg.QueryValueEx(k, name)[0]
                except OSError:
                    raw[name] = None
    except OSError:
        raw = {s[0]: None for s in SETTINGS}
    out = {}
    for name, _, kind, on, _off in SETTINGS:
        v = raw.get(name)
        if v is None:
            out[name] = None
        elif kind == 'minutes':
            out[name] = int(v) // 60000
        elif kind == 'count':
            out[name] = int(v)
        else:
            out[name] = int(v) == on
    return out


def apply_policies(values):
    """values: {name: int minutes / int count / bool / None}. Returns list of changes for the log."""
    changes = []
    with winreg.CreateKeyEx(HKLM, TS_POLICY, 0, winreg.KEY_ALL_ACCESS | VIEW64) as k:
        for name, label, kind, on, off in SETTINGS:
            v = values.get(name)
            if kind in ('minutes', 'count'):
                if v is None or v == '':
                    data = None
                else:
                    n = int(v)
                    if n < 0 or n > 10 ** 6:
                        raise ValueError(f'{label}: enter a number between 0 and 1000000.')
                    data = n * 60000 if kind == 'minutes' else n
            else:
                data = on if v else off
            if data is None:
                try:
                    winreg.DeleteValue(k, name)
                    changes.append(f'{label}: not configured')
                except OSError:
                    pass
            else:
                winreg.SetValueEx(k, name, 0, winreg.REG_DWORD, int(data))
                changes.append(f'{label}: {v if kind != "bool" else ("on" if v else "off")}')
    return changes


# ---------------------------------------------------------------- session lockdown (non-administrators)
EXPLORER = r'Software\Microsoft\Windows\CurrentVersion\Policies\Explorer'
SYSTEM = r'Software\Microsoft\Windows\CurrentVersion\Policies\System'
WIN_SYSTEM = r'Software\Policies\Microsoft\Windows\System'
LOCKDOWN = [
    ('no_control_panel', 'Hide Control Panel and Settings', [(EXPLORER, 'NoControlPanel', 1)]),
    ('no_run', 'Remove the Run command', [(EXPLORER, 'NoRun', 1)]),
    ('no_taskmgr', 'Disable Task Manager', [(SYSTEM, 'DisableTaskMgr', 1)]),
    ('no_regedit', 'Disable the registry editor', [(SYSTEM, 'DisableRegistryTools', 1)]),
    ('no_cmd', 'Disable Command Prompt (logon scripts still run)', [(WIN_SYSTEM, 'DisableCMD', 2)]),
    ('hide_c', 'Hide and block drive C: in Explorer', [(EXPLORER, 'NoDrives', 4), (EXPLORER, 'NoViewOnDrive', 4)]),
    ('no_shutdown', 'Remove Shut down / Restart from the Start menu', [(EXPLORER, 'NoClose', 1)]),
]
_SYSROOT = os.environ.get('SystemRoot', r'C:\Windows')
_SYS32 = os.path.join(_SYSROOT, 'Sysnative' if os.path.isdir(os.path.join(_SYSROOT, 'Sysnative')) else 'System32')
NONADMIN_GPO = os.path.join(_SYS32, 'GroupPolicyUsers', 'S-1-5-32-545')
REG_CSE = '[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F73-3407-48AE-BA88-E8213C6761F1}]'


def pol_bytes(entries):
    """Registry.pol (PReg v1) for [(key, value, dword)]."""
    def u(s):
        return (s + '\0').encode('utf-16-le')
    out = bytearray(b'PReg' + struct.pack('<I', 1))
    for key, name, dword in entries:
        out += '['.encode('utf-16-le') + u(key) + ';'.encode('utf-16-le') + u(name) + ';'.encode('utf-16-le')
        out += struct.pack('<I', winreg.REG_DWORD) + ';'.encode('utf-16-le') + struct.pack('<I', 4)
        out += ';'.encode('utf-16-le') + struct.pack('<I', int(dword)) + ']'.encode('utf-16-le')
    return bytes(out)


def parse_pol(data):
    """[(key, value, type, data bytes)] from Registry.pol bytes."""
    if data[:4] != b'PReg':
        raise ValueError('Not a Registry.pol file')
    i, entries = 8, []

    def read_str(i):
        j = i
        while data[j:j + 2] != b'\0\0':
            j += 2
        return data[i:j].decode('utf-16-le'), j + 2

    while i + 2 <= len(data):
        if data[i:i + 2] != '['.encode('utf-16-le'):
            break
        key, i = read_str(i + 2)
        name, i = read_str(i + 2)
        typ = struct.unpack('<I', data[i + 2:i + 6])[0]
        size = struct.unpack('<I', data[i + 8:i + 12])[0]
        val = data[i + 14:i + 14 + size]
        i = i + 14 + size + 2
        entries.append((key, name, typ, val))
    return entries


def read_lockdown():
    path = os.path.join(NONADMIN_GPO, 'User', 'Registry.pol')
    try:
        with open(path, 'rb') as f:
            present = {(k.lower(), n.lower(), struct.unpack('<I', v)[0] if len(v) == 4 else None) for k, n, _, v in parse_pol(f.read())}
    except (OSError, ValueError, struct.error):
        return set()
    return {key for key, _, regs in LOCKDOWN if all((r.lower(), n.lower(), d) in present for r, n, d in regs)}


def write_lockdown(selected):
    """Write the Non-Administrators policy for the selected lockdown keys and refresh Group Policy."""
    entries = [reg for key, _, regs in LOCKDOWN if key in selected for reg in regs]
    user_dir = os.path.join(NONADMIN_GPO, 'User')
    os.makedirs(user_dir, exist_ok=True)
    with open(os.path.join(user_dir, 'Registry.pol'), 'wb') as f:
        f.write(pol_bytes(entries))
    ini = os.path.join(NONADMIN_GPO, 'gpt.ini')
    version = 0
    try:
        with open(ini, encoding='utf-8', errors='ignore') as f:
            for line in f:
                if line.lower().startswith('version='):
                    version = int(line.split('=', 1)[1].strip() or 0)
    except (OSError, ValueError):
        pass
    version = ((version >> 16) + 1) << 16 | (version & 0xFFFF)
    with open(ini, 'w', encoding='ascii', newline='\r\n') as f:
        f.write(f'[General]\ngPCUserExtensionNames={REG_CSE}\nVersion={version}\n')
    vsys.run(['gpupdate', '/target:user', '/force'], timeout=180)
    return len(entries)
