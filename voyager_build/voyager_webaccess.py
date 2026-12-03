"""HTML5 web access on this server: users open the published programs in a web browser.

Uses Myrtille (open source HTML5 RDP gateway, Apache-2.0, https://github.com/myrtille-rdp/myrtille) on IIS.
The installer is downloaded from the project's GitHub release and checked against a pinned SHA-256.
Voyager adds a branded portal at https://<server>/voyager/ with one tile per published program; signing in
POSTs the Windows user name and password to the gateway over HTTPS (never in the URL).
"""
import hashlib, html, json, os, shutil, urllib.request, ssl
import winreg
import voyager_sys as vsys

MYRTILLE_VERSION = '2.9.2'
MYRTILLE_URL = ('https://github.com/myrtille-rdp/myrtille/releases/download/v2.9.2/'
                'Myrtille_2.9.2_x86_x64_Setup.msi')
MYRTILLE_SHA256 = '37291ed1d6c3513d2245c6a8e657fe2735a146af1a5f97ad655631644f2d13b4'
MYRTILLE_SIZE = 43665408
IIS_FEATURES = ['Web-Server', 'Web-WebSockets', 'Web-Asp-Net45', 'Web-Mgmt-Console', 'NET-WCF-HTTP-Activation45']
WWWROOT = os.path.join(os.environ.get('SystemDrive', 'C:') + os.sep, 'inetpub', 'wwwroot')
PORTAL_DIR = os.path.join(WWWROOT, 'voyager')
FIREWALL_RULE = 'Voyager Web Access (HTTPS)'
UNINSTALL_KEYS = [r'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
                  r'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall']


def myrtille_product():
    """(product code, version) of the installed Myrtille, or (None, None)."""
    for path in UNINSTALL_KEYS:
        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, path, 0, winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as root:
                for i in range(winreg.QueryInfoKey(root)[0]):
                    sub = winreg.EnumKey(root, i)
                    try:
                        with winreg.OpenKey(root, sub) as k:
                            name = winreg.QueryValueEx(k, 'DisplayName')[0]
                            if str(name).lower().startswith('myrtille'):
                                try:
                                    ver = winreg.QueryValueEx(k, 'DisplayVersion')[0]
                                except OSError:
                                    ver = ''
                                return sub, ver
                    except OSError:
                        continue
        except OSError:
            continue
    return None, None


def iis_installed():
    code, _ = vsys.run(['sc', 'query', 'W3SVC'])
    return code == 0


def status():
    code, ver = myrtille_product()
    return {'gateway': bool(code), 'version': ver or '', 'iis': iis_installed(),
            'portal': os.path.isfile(os.path.join(PORTAL_DIR, 'index.html'))}


def portal_url(address):
    return f'https://{address or "<server address>"}/voyager/'


def is_windows_server():
    try:
        return vsys.ps("(Get-CimInstance Win32_OperatingSystem).ProductType").strip() in ('2', '3')
    except vsys.CommandError:
        return False


def download_installer(dest_dir, progress=None):
    os.makedirs(dest_dir, exist_ok=True)
    dest = os.path.join(dest_dir, os.path.basename(MYRTILLE_URL))
    if os.path.isfile(dest) and _sha256(dest) == MYRTILLE_SHA256:
        return dest
    tmp = dest + '.part'
    req = urllib.request.Request(MYRTILLE_URL, headers={'User-Agent': 'VoyagerRemoteAppServerManager'})
    h = hashlib.sha256()
    with urllib.request.urlopen(req, timeout=60, context=ssl.create_default_context()) as r, open(tmp, 'wb') as f:
        done = 0
        while True:
            chunk = r.read(1 << 16)
            if not chunk:
                break
            f.write(chunk)
            h.update(chunk)
            done += len(chunk)
            if progress:
                progress(f'Downloading the web gateway... {done * 100 // MYRTILLE_SIZE}%')
    if h.hexdigest() != MYRTILLE_SHA256:
        os.remove(tmp)
        raise vsys.CommandError('The downloaded web gateway installer failed its checksum and was deleted. Try again later.')
    os.replace(tmp, dest)
    return dest


def install(progress=print):
    """Install IIS features + Myrtille + firewall rule. Returns a summary."""
    if not is_windows_server():
        raise vsys.CommandError('HTML5 web access needs Windows Server (IIS on desktop Windows allows only 10 connections).')
    progress('Enabling IIS, WebSockets and ASP.NET 4.5 (this can take several minutes)...')
    vsys.ps('Install-WindowsFeature -Name $env:V_FEATURES.Split(",") -IncludeManagementTools | Out-Null',
            {'V_FEATURES': ','.join(IIS_FEATURES)}, timeout=1800)
    msi = download_installer(os.path.join(vsys.DATA_DIR, 'downloads'), progress)
    progress('Installing the HTML5 gateway...')
    log = os.path.join(vsys.DATA_DIR, 'webaccess_install.log')
    code, out = vsys.run(['msiexec', '/i', msi, '/qn', '/norestart', 'SSLCERT=1', 'PDFPRINTER=1',
                          'SERVICESPORT=8080', 'ADMINSERVICESPORT=8008', '/l*v', log], timeout=1800)
    if code not in (0, 3010):
        raise vsys.CommandError(f'The gateway installer failed (code {code}). Log: {log}')
    progress('Opening HTTPS (port 443) in Windows Firewall...')
    vsys.ps(r"""
Remove-NetFirewallRule -DisplayName $env:V_RULE -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName $env:V_RULE -Direction Inbound -Protocol TCP -LocalPort 443 -Action Allow | Out-Null
""", {'V_RULE': FIREWALL_RULE})
    return 'restart required' if code == 3010 else 'ok'


def uninstall():
    code, _ = myrtille_product()
    if code:
        vsys.run(['msiexec', '/x', code, '/qn', '/norestart'], timeout=1800)
    shutil.rmtree(PORTAL_DIR, ignore_errors=True)
    vsys.ps('Remove-NetFirewallRule -DisplayName $env:V_RULE -ErrorAction SilentlyContinue', {'V_RULE': FIREWALL_RULE})


def _sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(1 << 16), b''):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------- the Voyager web portal page
PORTAL_HTML = r'''<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>__TITLE__</title>
<style>
:root{color-scheme:light dark;--bg:light-dark(#f4f6f9,#0f1217);--card:light-dark(#fff,#171c24);--ink:light-dark(#10131a,#e8eaf0);--mute:light-dark(#596173,#a3a9b6);--acc:#0b4f8a;--line:light-dark(#dfe2e8,#2a303a)}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:16px/1.5 "Segoe UI",system-ui,sans-serif}
header{background:var(--acc);color:#fff;padding:22px max(5vw,16px)}header h1{margin:0;font-size:26px}header p{margin:4px 0 0;opacity:.85}
main{max-width:1000px;margin:0 auto;padding:24px max(4vw,16px)}
.login{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:18px;display:flex;flex-wrap:wrap;gap:12px;align-items:end}
label{display:block;font-size:14px;color:var(--mute);margin-bottom:4px}input{font:inherit;padding:10px 12px;border-radius:8px;border:1px solid var(--line);background:var(--bg);color:var(--ink);min-width:220px}
.apps{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:14px;margin-top:22px}
.app{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:18px 12px;text-align:center;cursor:pointer;font:inherit;color:var(--ink);min-height:44px}
.app:hover,.app:focus-visible{border-color:var(--acc);outline:none;box-shadow:0 0 0 2px var(--acc)}
.app img{width:48px;height:48px;display:block;margin:0 auto 10px}.app .ph{width:48px;height:48px;margin:0 auto 10px;border-radius:10px;background:var(--acc)}
.msg{color:#c1121f;min-height:1.5em;margin-top:10px}.foot{color:var(--mute);font-size:13px;margin-top:28px}
</style></head><body>
<header><h1>__TITLE__</h1><p>Sign in with your Windows user name and password, then choose a program.</p></header>
<main>
<form class="login" id="login" autocomplete="on" onsubmit="return false">
<div><label for="u">User name</label><input id="u" autocomplete="username" required></div>
<div><label for="p">Password</label><input id="p" type="password" autocomplete="current-password" required></div>
</form>
<div class="msg" id="msg" role="alert"></div>
<div class="apps" id="apps"></div>
<p class="foot">Opens in this browser tab (one program at a time). Use the browser's Back button to return here.</p>
</main>
<form id="go" method="post" action="/Myrtille/" style="display:none">
<input name="__EVENTTARGET" value=""><input name="__EVENTARGUMENT" value=""><input name="server" id="f_server">
<input name="domain" value=""><input name="user" id="f_user"><input name="password" id="f_password">
<input name="program" id="f_program"><input name="width" id="f_width"><input name="height" id="f_height">
<input name="connect" value="Connect!">
</form>
<script>
{
const APPS = __APPS__, SERVER = __SERVER__;
const box = document.getElementById('apps');
for (const a of APPS) {
  const b = document.createElement('button');
  b.className = 'app'; b.type = 'button';
  if (a.icon) { const i = document.createElement('img'); i.src = a.icon; i.alt = ''; b.appendChild(i); }
  else { const d = document.createElement('div'); d.className = 'ph'; b.appendChild(d); }
  b.appendChild(document.createTextNode(a.name));
  b.addEventListener('click', () => openApp(a));
  box.appendChild(b);
}
const u = document.getElementById('u');
try { u.value = localStorage.getItem('voyagerUser') || ''; } catch (e) {}
function openApp(a) {
  const p = document.getElementById('p'), msg = document.getElementById('msg');
  if (!u.value.trim() || !p.value) { msg.textContent = 'Enter your user name and password first.'; (u.value ? p : u).focus(); return; }
  try { localStorage.setItem('voyagerUser', u.value.trim()); } catch (e) {}
  document.getElementById('f_server').value = SERVER;
  document.getElementById('f_user').value = u.value.trim();
  document.getElementById('f_password').value = p.value;
  document.getElementById('f_program').value = a.program;
  document.getElementById('f_width').value = window.innerWidth;
  document.getElementById('f_height').value = window.innerHeight;
  p.value = '';
  document.getElementById('go').submit();
}
}
</script></body></html>
'''


def write_portal(title, apps, rdp_port=3389, include_desktop=True):
    """apps: [{'display', 'program', 'args', 'icon_file'}]. Writes https://<server>/voyager/."""
    os.makedirs(PORTAL_DIR, exist_ok=True)
    entries = []
    for i, a in enumerate(apps):
        icon = ''
        src = a.get('icon_file')
        if src and os.path.isfile(src):
            icon = f'icon{i}.ico'
            shutil.copy2(src, os.path.join(PORTAL_DIR, icon))
        prog = a['program'] if not a.get('args') else f"{a['program']} {a['args']}"
        entries.append({'name': a['display'], 'program': prog, 'icon': icon})
    if include_desktop:
        entries.append({'name': 'Full desktop', 'program': '', 'icon': ''})
    server = 'localhost' if str(rdp_port) in ('', '3389') else f'localhost:{int(rdp_port)}'
    page = (PORTAL_HTML.replace('__TITLE__', html.escape(title or 'Remote programs'))
            .replace('__APPS__', json.dumps(entries).replace('</', '<\\/'))
            .replace('__SERVER__', json.dumps(server)))
    with open(os.path.join(PORTAL_DIR, 'index.html'), 'w', encoding='utf-8') as f:
        f.write(page)
    return os.path.join(PORTAL_DIR, 'index.html')
