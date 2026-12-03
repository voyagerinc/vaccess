"""Server security: account lockout, password rules, brute-force defender, RDP port.

The brute-force defender is a scheduled task (SYSTEM, every 2 minutes) that reads failed sign-ins
(Security event 4625), blocks source IPs over the threshold with Windows Firewall rules named
"Voyager Block <ip>", and removes the block after the configured time. Allow-listed addresses are never blocked.
"""
import ipaddress, json, os, re, tempfile, time
import voyager_sys as vsys

DEFENDER_TASK = 'Voyager RDP Defender'
DEFENDER_SCRIPT = os.path.join(vsys.INSTALL_DIR, 'VoyagerDefender.ps1')
DEFENDER_CONFIG = os.path.join(vsys.DATA_DIR, 'defender.json')
DEFENDER_STATE = os.path.join(vsys.DATA_DIR, 'defender_blocked.json')
DEFENDER_LOG = os.path.join(vsys.DATA_DIR, 'defender.log')
LOGON_AUDIT_GUID = '{0CCE9215-69AE-11D9-BED3-505054503030}'  # "Logon" audit subcategory (language independent)
RULE_PREFIX = 'Voyager Block '
DEFAULT_DEFENDER = {'threshold': 10, 'window_minutes': 10, 'block_hours': 24, 'whitelist': ['127.0.0.1', '::1']}

DEFENDER_PS1 = r'''# Voyager RDP Defender - blocks IPs with too many failed Windows sign-ins (event 4625).
$ErrorActionPreference = 'Continue'
$data = Join-Path $env:ProgramData 'VoyagerRemoteApp'
$cfg = Get-Content (Join-Path $data 'defender.json') -Raw | ConvertFrom-Json
$statePath = Join-Path $data 'defender_blocked.json'
$logPath = Join-Path $data 'defender.log'
function Log($m) { Add-Content -Path $logPath -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $m) }
function Allowed($ip) {
  foreach ($w in @($cfg.whitelist)) {
    if (-not $w) { continue }
    if ($w.EndsWith('*')) { if ($ip.StartsWith($w.TrimEnd('*'))) { return $true } }
    elseif ($ip -eq $w) { return $true }
  }
  return $false
}
$blocked = @{}
if (Test-Path $statePath) { (Get-Content $statePath -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $blocked[$_.Name] = $_.Value } }
$now = Get-Date
foreach ($ip in @($blocked.Keys)) {
  if ([datetime]$blocked[$ip].until -lt $now) {
    Remove-NetFirewallRule -DisplayName ("Voyager Block " + $ip) -ErrorAction SilentlyContinue
    $blocked.Remove($ip); Log "Unblocked $ip (block time over)"
  }
}
$since = $now.AddMinutes(-[int]$cfg.window_minutes)
$events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4625; StartTime = $since } -ErrorAction SilentlyContinue)
$counts = @{}
foreach ($e in $events) {
  $x = [xml]$e.ToXml()
  $ip = ($x.Event.EventData.Data | Where-Object { $_.Name -eq 'IpAddress' }).'#text'
  if (-not $ip -or $ip -eq '-' ) { continue }
  $counts[$ip] = 1 + [int]$counts[$ip]
}
foreach ($ip in $counts.Keys) {
  if ($counts[$ip] -ge [int]$cfg.threshold -and -not $blocked.ContainsKey($ip) -and -not (Allowed $ip)) {
    New-NetFirewallRule -DisplayName ("Voyager Block " + $ip) -Direction Inbound -Action Block -RemoteAddress $ip -Profile Any | Out-Null
    $blocked[$ip] = @{ since = $now.ToString('o'); until = $now.AddHours([int]$cfg.block_hours).ToString('o'); attempts = $counts[$ip] }
    Log ("Blocked {0} after {1} failed sign-ins in {2} minutes" -f $ip, $counts[$ip], $cfg.window_minutes)
  }
}
$blocked | ConvertTo-Json -Depth 3 | Set-Content -Path $statePath -Encoding UTF8
if ((Test-Path $logPath) -and (Get-Item $logPath).Length -gt 512KB) { Get-Content $logPath -Tail 2000 | Set-Content $logPath }
'''


# ---------------------------------------------------------------- account policy (net accounts)
def parse_net_accounts(text):
    """Map `net accounts` output (English or not: matched by position of known lines) to numbers."""
    vals = {}
    for line in text.splitlines():
        m = re.match(r'^(.*?):\s+(\S.*)$', line.strip())
        if not m:
            continue
        label, value = m.group(1).lower(), m.group(2).strip()
        num = int(value) if value.isdigit() else (0 if value.lower() in ('never', 'unlimited', 'none') else None)
        if 'lockout threshold' in label:
            vals['lockout_threshold'] = num
        elif 'lockout duration' in label:
            vals['lockout_duration'] = num
        elif 'lockout observation' in label:
            vals['lockout_window'] = num
        elif 'minimum password length' in label:
            vals['min_length'] = num
        elif 'maximum password age' in label:
            vals['max_age'] = num
    return vals


def read_account_policy():
    _, out = vsys.run(['net', 'accounts'])
    return parse_net_accounts(out)


def set_lockout(threshold, duration_min, window_min):
    threshold = int(threshold)
    if not 0 <= threshold <= 999:
        raise vsys.CommandError('Lockout threshold must be 0-999 (0 = never lock).')
    vsys.run(['net', 'accounts', f'/lockoutthreshold:{threshold}'], check=True)
    if threshold > 0:
        duration_min, window_min = int(duration_min), int(window_min)
        if window_min > duration_min:
            raise vsys.CommandError('The counter reset time cannot be longer than the lockout duration.')
        vsys.run(['net', 'accounts', f'/lockoutwindow:{window_min}'], check=True)
        vsys.run(['net', 'accounts', f'/lockoutduration:{duration_min}'], check=True)


def set_password_policy(min_length, max_age_days, complexity):
    min_length, max_age_days = int(min_length), int(max_age_days)
    if not 0 <= min_length <= 14:
        raise vsys.CommandError('Minimum password length must be 0-14.')
    vsys.run(['net', 'accounts', f'/minpwlen:{min_length}'], check=True)
    vsys.run(['net', 'accounts', '/maxpwage:' + ('unlimited' if max_age_days <= 0 else str(max_age_days))], check=True)
    set_complexity(bool(complexity))


def set_complexity(enabled):
    """Password complexity via secedit (export, change one line, re-import the security policy)."""
    tmp = tempfile.mkdtemp(prefix='voy_sec_')
    cfg, db = os.path.join(tmp, 'sec.inf'), os.path.join(tmp, 'sec.sdb')
    vsys.run(['secedit', '/export', '/cfg', cfg, '/areas', 'SECURITYPOLICY'], check=True)
    with open(cfg, encoding='utf-16') as f:
        text = f.read()
    text = re.sub(r'(?m)^PasswordComplexity\s*=\s*\d+', f'PasswordComplexity = {1 if enabled else 0}', text)
    with open(cfg, 'w', encoding='utf-16') as f:
        f.write(text)
    vsys.run(['secedit', '/configure', '/db', db, '/cfg', cfg, '/areas', 'SECURITYPOLICY'], check=True)


def read_complexity():
    tmp = tempfile.mkdtemp(prefix='voy_sec_')
    cfg = os.path.join(tmp, 'sec.inf')
    try:
        vsys.run(['secedit', '/export', '/cfg', cfg, '/areas', 'SECURITYPOLICY'], check=True)
        with open(cfg, encoding='utf-16') as f:
            m = re.search(r'(?m)^PasswordComplexity\s*=\s*(\d+)', f.read())
        return bool(m and m.group(1) == '1')
    except (vsys.CommandError, OSError):
        return None


# ---------------------------------------------------------------- brute-force defender
def valid_ip_entry(s):
    s = s.strip()
    if s.endswith('*'):
        return bool(re.match(r'^[0-9a-fA-F:.]+\*$', s))
    try:
        ipaddress.ip_address(s)
        return True
    except ValueError:
        return False


def load_defender_config():
    cfg = dict(DEFAULT_DEFENDER)
    try:
        with open(DEFENDER_CONFIG, encoding='utf-8') as f:
            cfg.update(json.load(f))
    except (OSError, ValueError):
        pass
    return cfg


def defender_installed():
    code, _ = vsys.run(['schtasks', '/query', '/tn', DEFENDER_TASK])
    return code == 0


def install_defender(threshold, window_minutes, block_hours, whitelist):
    bad = [w for w in whitelist if not valid_ip_entry(w)]
    if bad:
        raise vsys.CommandError('Not an IP address: ' + ', '.join(bad) + '  (use 1.2.3.4 or a prefix like 192.168.1.*)')
    cfg = {'threshold': max(3, int(threshold)), 'window_minutes': max(1, int(window_minutes)),
           'block_hours': max(1, int(block_hours)), 'whitelist': sorted(set(['127.0.0.1', '::1'] + whitelist))}
    os.makedirs(vsys.DATA_DIR, exist_ok=True)
    os.makedirs(vsys.INSTALL_DIR, exist_ok=True)
    with open(DEFENDER_CONFIG, 'w', encoding='utf-8') as f:
        json.dump(cfg, f, indent=2)
    with open(DEFENDER_SCRIPT, 'w', encoding='utf-8-sig') as f:
        f.write(DEFENDER_PS1)
    vsys.run(['auditpol', '/set', f'/subcategory:{LOGON_AUDIT_GUID}', '/failure:enable'], check=True)
    vsys.run(['schtasks', '/create', '/f', '/tn', DEFENDER_TASK, '/sc', 'minute', '/mo', '2', '/ru', 'SYSTEM', '/rl', 'HIGHEST',
              '/tr', f'powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "{DEFENDER_SCRIPT}"'], check=True)
    vsys.run(['schtasks', '/run', '/tn', DEFENDER_TASK])
    return cfg


def uninstall_defender(unblock_all=True):
    vsys.run(['schtasks', '/delete', '/f', '/tn', DEFENDER_TASK])
    if unblock_all:
        for ip in list(blocked_ips()):
            unblock_ip(ip)


def blocked_ips():
    """{ip: {since, until, attempts}} from the defender state plus manual blocks."""
    try:
        with open(DEFENDER_STATE, encoding='utf-8-sig') as f:
            data = json.load(f) or {}
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _save_blocked(data):
    os.makedirs(vsys.DATA_DIR, exist_ok=True)
    with open(DEFENDER_STATE, 'w', encoding='utf-8') as f:
        json.dump(data, f, indent=2)


def block_ip(ip, hours=24 * 365):
    if not valid_ip_entry(ip) or ip.endswith('*'):
        raise vsys.CommandError('Enter a single IP address.')
    vsys.ps(r"New-NetFirewallRule -DisplayName ('Voyager Block ' + $env:V_IP) -Direction Inbound -Action Block -RemoteAddress $env:V_IP -Profile Any | Out-Null",
            {'V_IP': ip})
    data = blocked_ips()
    now = time.time()
    data[ip] = {'since': time.strftime('%Y-%m-%dT%H:%M:%S', time.localtime(now)),
                'until': time.strftime('%Y-%m-%dT%H:%M:%S', time.localtime(now + hours * 3600)), 'attempts': 'manual'}
    _save_blocked(data)


def unblock_ip(ip):
    vsys.ps(r"Remove-NetFirewallRule -DisplayName ('Voyager Block ' + $env:V_IP) -ErrorAction SilentlyContinue", {'V_IP': ip})
    data = blocked_ips()
    data.pop(ip, None)
    _save_blocked(data)


def defender_log_tail(lines=40):
    try:
        with open(DEFENDER_LOG, encoding='utf-8', errors='replace') as f:
            return ''.join(f.readlines()[-lines:])
    except OSError:
        return ''


# ---------------------------------------------------------------- RDP port
def change_rdp_port(new_port):
    new_port = int(new_port)
    if not 1024 <= new_port <= 65535 and new_port != 3389:
        raise vsys.CommandError('Choose 3389 or a port between 1024 and 65535.')
    vsys.ps(r"""
$p = [int]$env:V_PORT
Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name PortNumber -Value $p
Remove-NetFirewallRule -DisplayName 'Voyager Remote Desktop (TCP)' -ErrorAction SilentlyContinue
Remove-NetFirewallRule -DisplayName 'Voyager Remote Desktop (UDP)' -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName 'Voyager Remote Desktop (TCP)' -Direction Inbound -Protocol TCP -LocalPort $p -Action Allow | Out-Null
New-NetFirewallRule -DisplayName 'Voyager Remote Desktop (UDP)' -Direction Inbound -Protocol UDP -LocalPort $p -Action Allow | Out-Null
Restart-Service -Name TermService -Force
""", {'V_PORT': str(new_port)}, timeout=240)
