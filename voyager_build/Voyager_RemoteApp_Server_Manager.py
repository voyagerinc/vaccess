"""Voyager RemoteApp Server Manager

Run on the Remote Desktop server (as Administrator). It:
  * publishes applications as RemoteApps (TSAppAllowList registry), incl. a Logout app,
  * builds a client package (self-extracting EXE + ZIP) that puts one desktop icon
    per application plus a Logout icon on each user's PC,
  * manages Windows users and sessions, Remote Desktop server policy and session lockdown,
    security (account lockout, password rules, brute-force defender, RDP port),
  * installs HTML5 web access (browser portal), and
  * talks to Voyager: support tickets with suggested fixes and verified self-updates.
Built into a standalone EXE with PyInstaller - Python is not needed on the server.
Licensed: a company administrator signs in once per server (see voyager_license.py).
"""
import ctypes, json, os, queue, re, shutil, subprocess, sys, tempfile, threading, zipfile
import tkinter as tk
from tkinter import ttk, filedialog, messagebox
import winreg
import voyager_printer as vp
import voyager_signing as vs
import voyager_license as vl
import voyager_tabs as vt
import voyager_webaccess as vweb
import voyager_support as vsup

APP_TITLE = 'Voyager RemoteApp Server Manager'
CONFIG_DIR = os.path.join(os.environ.get('ProgramData', r'C:\ProgramData'), 'VoyagerRemoteApp')
CONFIG_FILE = os.path.join(CONFIG_DIR, 'server_config.json')
TS_KEY = r'SOFTWARE\Microsoft\Windows NT\CurrentVersion\Terminal Server\TSAppAllowList'
APPS_KEY = TS_KEY + r'\Applications'
LOGOUT_ALIAS = 'VoyagerLogout'
LOGOUT_ICON = 'shell32:27'  # power-button icon present on every Windows PC
HKLM = winreg.HKEY_LOCAL_MACHINE
VIEW64 = winreg.KEY_WOW64_64KEY
NO_WINDOW = 0x08000000
RESOURCES = [('redirectdrives', 'Drives'), ('redirectclipboard', 'Clipboard'), ('redirectprinters', 'Printers'),
             ('redirectcomports', 'COM/LPT Ports'), ('redirectsmartcards', 'Smart Cards'),
             ('audiocapturemode', 'Microphone'), ('usbdevicestoredirect', 'USB Devices'), ('devicestoredirect', 'Other Devices')]


# ---------------------------------------------------------------- helpers
def is_admin():
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def relaunch_as_admin():
    if getattr(sys, 'frozen', False):
        exe, params = sys.executable, ' '.join(f'"{a}"' for a in sys.argv[1:])
    else:
        exe, params = sys.executable, ' '.join(f'"{a}"' for a in sys.argv)
    return ctypes.windll.shell32.ShellExecuteW(None, 'runas', exe, params, None, 1) > 32


def safe_name(s, fallback='App'):
    return re.sub(r'[^A-Za-z0-9_-]+', '_', s.strip()).strip('_') or fallback


def link_name(s):
    return re.sub(r'[\\/:*?"<>|]+', ' ', s).strip() or 'App'


def reg_read(path, name, default=None):
    try:
        with winreg.OpenKey(HKLM, path, 0, winreg.KEY_READ | VIEW64) as k:
            return winreg.QueryValueEx(k, name)[0]
    except OSError:
        return default


def reg_list_apps():
    apps = {}
    try:
        with winreg.OpenKey(HKLM, APPS_KEY, 0, winreg.KEY_READ | VIEW64) as k:
            i = 0
            while True:
                try:
                    alias = winreg.EnumKey(k, i)
                except OSError:
                    break
                i += 1
                sub = APPS_KEY + '\\' + alias
                apps[alias.lower()] = {'alias': alias, 'name': reg_read(sub, 'Name', alias), 'path': reg_read(sub, 'Path', '')}
    except OSError:
        pass
    return apps


def reg_publish(alias, name, path, args=''):
    winreg.CreateKeyEx(HKLM, TS_KEY, 0, winreg.KEY_WRITE | VIEW64).Close()
    with winreg.CreateKeyEx(HKLM, APPS_KEY + '\\' + alias, 0, winreg.KEY_WRITE | VIEW64) as k:
        winreg.SetValueEx(k, 'Name', 0, winreg.REG_SZ, name)
        winreg.SetValueEx(k, 'Path', 0, winreg.REG_SZ, path)
        winreg.SetValueEx(k, 'IconPath', 0, winreg.REG_SZ, path)
        winreg.SetValueEx(k, 'IconIndex', 0, winreg.REG_DWORD, 0)
        winreg.SetValueEx(k, 'ShowInTSWA', 0, winreg.REG_DWORD, 1)
        winreg.SetValueEx(k, 'CommandLineSetting', 0, winreg.REG_DWORD, 1)
        winreg.SetValueEx(k, 'RequiredCommandLine', 0, winreg.REG_SZ, args)


def reg_unpublish(alias):
    try:
        winreg.DeleteKeyEx(HKLM, APPS_KEY + '\\' + alias, VIEW64, 0)
    except FileNotFoundError:
        pass


def extract_icon(exe_path, ico_path):
    """Save the exe's icon as .ico using Windows' own PowerShell/.NET (no extra software)."""
    ps = ("Add-Type -AssemblyName System.Drawing;"
          "$i=[System.Drawing.Icon]::ExtractAssociatedIcon($env:VR_SRC);"
          "$f=[System.IO.File]::Create($env:VR_DST);$i.Save($f);$f.Close()")
    env = dict(os.environ, VR_SRC=exe_path, VR_DST=ico_path)
    try:
        subprocess.run(['powershell', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', ps],
                       env=env, creationflags=NO_WINDOW, timeout=60, capture_output=True)
    except Exception:
        pass
    if os.path.isfile(ico_path) and os.path.getsize(ico_path) > 0:
        return True
    if os.path.exists(ico_path):
        os.remove(ico_path)
    return False


TS_POLICY = r'SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'


def apply_print_policy(easy_print, all_printers, client_default):
    """Universal printing: users' own printers appear in the session through the
    Remote Desktop Easy Print driver, so no printer drivers are needed on the server."""
    with winreg.CreateKeyEx(HKLM, TS_POLICY, 0, winreg.KEY_WRITE | VIEW64) as k:
        winreg.SetValueEx(k, 'fDisableCpm', 0, winreg.REG_DWORD, 0)                       # allow client printer redirection
        winreg.SetValueEx(k, 'UseUniversalPrinterDriverFirst', 0, winreg.REG_DWORD, 4 if easy_print else 3)
        winreg.SetValueEx(k, 'RedirectOnlyDefaultClientPrinter', 0, winreg.REG_DWORD, 0 if all_printers else 1)
        winreg.SetValueEx(k, 'fForceClientLptDef', 0, winreg.REG_DWORD, 1 if client_default else 0)


def print_status():
    easy = reg_read(TS_POLICY, 'UseUniversalPrinterDriverFirst')
    blocked = reg_read(TS_POLICY, 'fDisableCpm', 0)
    try:
        r = subprocess.run(['sc', 'query', 'Spooler'], creationflags=NO_WINDOW, capture_output=True, text=True, timeout=15)
        spooler = 'Running' if 'RUNNING' in r.stdout else 'STOPPED'
    except Exception:
        spooler = '?'
    if blocked:
        mode = 'BLOCKED by policy'
    elif easy == 4:
        mode = 'Universal (Easy Print)'
    else:
        mode = 'Not set'
    return f'Printing: {mode}  |  Print Spooler: {spooler}'


def write_utf16(path, text):
    with open(path, 'w', encoding='utf-16', newline='\r\n') as f:
        f.write(text)


def write_text(path, text, encoding='utf-8'):
    with open(path, 'w', encoding=encoding, newline='\r\n') as f:
        f.write(text)


# ---------------------------------------------------------------- client scripts
INSTALL_PS1 = r'''$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
try {
  $src = Split-Path -Parent $MyInvocation.MyCommand.Path
  $m = Get-Content -LiteralPath (Join-Path $src 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
  $dest = Join-Path $env:LOCALAPPDATA ('VoyagerRemoteApp\' + $m.package)
  $desktop = [Environment]::GetFolderPath('Desktop')
  $startDir = Join-Path ([Environment]::GetFolderPath('Programs')) $m.title

  # remove shortcuts of a previous installation
  $old = Join-Path $dest 'manifest.json'
  if (Test-Path -LiteralPath $old) {
    $om = Get-Content -LiteralPath $old -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($s in $om.shortcuts) { Remove-Item -LiteralPath (Join-Path $desktop ($s.name + '.lnk')) -Force -ErrorAction SilentlyContinue }
  }
  # stop a running print agent / PDF viewer from a previous installation so its folder can be replaced
  Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like '*voyager_print_client.ps1*' -or ($_.ExecutablePath -and $_.ExecutablePath -like ($dest + '\*')) } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  if (Test-Path -LiteralPath $startDir) { Remove-Item -LiteralPath $startDir -Recurse -Force }
  if (Test-Path -LiteralPath $dest) { Start-Sleep -Milliseconds 500; Remove-Item -LiteralPath $dest -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  New-Item -ItemType Directory -Force -Path $startDir | Out-Null
  Copy-Item -Path (Join-Path $src '*') -Destination $dest -Force

  $wsh = New-Object -ComObject WScript.Shell
  $mstsc = Join-Path $env:SystemRoot 'System32\mstsc.exe'
  foreach ($s in $m.shortcuts) {
    if ($s.icon -like 'shell32:*') { $icon = (Join-Path $env:SystemRoot 'System32\shell32.dll') + ',' + $s.icon.Substring(8) }
    elseif ($s.icon) { $icon = (Join-Path $dest $s.icon) + ',0' }
    else { $icon = $mstsc + ',0' }
    foreach ($dir in @($desktop, $startDir)) {
      $lnk = $wsh.CreateShortcut((Join-Path $dir ($s.name + '.lnk')))
      $lnk.TargetPath = $mstsc
      $lnk.Arguments = '"' + (Join-Path $dest $s.rdp) + '"'
      $lnk.WorkingDirectory = $dest
      $lnk.IconLocation = $icon
      $lnk.Description = $s.description
      $lnk.Save()
    }
  }
  $u = $wsh.CreateShortcut((Join-Path $startDir ('Uninstall ' + $m.title + '.lnk')))
  $u.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
  $u.Arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $dest 'uninstall.ps1') + '"'
  $u.IconLocation = (Join-Path $env:SystemRoot 'System32\shell32.dll') + ',31'
  $u.Save()

  # trust the publisher certificate of the signed .rdp files
  $trustMsg = ''
  if ($m.cert -and $m.thumb) {
    $cer = Join-Path $dest $m.cert
    $machineTrusted = Test-Path ('Cert:\LocalMachine\Root\' + $m.thumb)
    $policy = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -Name TrustedCertThumbprints -ErrorAction SilentlyContinue).TrustedCertThumbprints
    if (-not ($machineTrusted -and "$policy" -match $m.thumb)) {
      [System.Windows.Forms.MessageBox]::Show("Windows will now ask for administrator permission to trust the publisher of the remote programs.`n`nClick Yes to stop the 'Unknown remote connection' warning for all users of this PC.", $m.title, 'OK', 'Information') | Out-Null
      try {
        $p = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + (Join-Path $dest 'client_trust.ps1') + '"'), '-Cer', ('"' + $cer + '"'), '-Thumb', $m.thumb)
        $machineTrusted = ($p.ExitCode -eq 0) -and (Test-Path ('Cert:\LocalMachine\Root\' + $m.thumb))
      } catch { $machineTrusted = $false }
    }
    if (-not $machineTrusted -and -not (Test-Path ('Cert:\CurrentUser\Root\' + $m.thumb))) {
      # no admin rights: trust for this user only (Windows shows its own confirmation - click Yes)
      try { Import-Certificate -FilePath $cer -CertStoreLocation Cert:\CurrentUser\Root -ErrorAction Stop | Out-Null } catch {}
    }
    if (-not $machineTrusted) {
      $trustMsg = "`n`nThe first time you open a program, tick 'Don't ask me again' and click Connect."
    }
  }

  $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
  $printMsg = ''
  if ($m.print_agent) {
    New-Item -ItemType Directory -Force -Path (Join-Path $env:PUBLIC 'Documents\VoyagerPrint') | Out-Null
    $vbs = Join-Path $dest 'run_hidden.vbs'; $agent = Join-Path $dest 'voyager_print_client.ps1'
    Set-ItemProperty -Path $runKey -Name 'VoyagerPrintClient' -Value ('wscript.exe //B //Nologo "' + $vbs + '" "' + $agent + '"')
    Start-Process -FilePath 'wscript.exe' -ArgumentList @('//B', '//Nologo', ('"' + $vbs + '"'), ('"' + $agent + '"'))
    $printMsg = "`nPrinting from the server to any printer on this PC is enabled."
  } else {
    Remove-ItemProperty -Path $runKey -Name 'VoyagerPrintClient' -ErrorAction SilentlyContinue
  }

  [System.Windows.Forms.MessageBox]::Show("$($m.shortcuts.Count) icons were added to your desktop.`n`nDouble-click an icon to open the program from the server.`nUse the '$($m.logout)' icon to sign out of the server.$printMsg$trustMsg", $m.title, 'OK', 'Information') | Out-Null
} catch {
  [System.Windows.Forms.MessageBox]::Show("Installation failed:`n`n$($_.Exception.Message)", 'Voyager RemoteApp', 'OK', 'Error') | Out-Null
  exit 1
}
'''

UNINSTALL_PS1 = r'''$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms
$dest = Split-Path -Parent $MyInvocation.MyCommand.Path
$m = Get-Content -LiteralPath (Join-Path $dest 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$desktop = [Environment]::GetFolderPath('Desktop')
foreach ($s in $m.shortcuts) { Remove-Item -LiteralPath (Join-Path $desktop ($s.name + '.lnk')) -Force -ErrorAction SilentlyContinue }
Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath('Programs')) $m.title) -Recurse -Force -ErrorAction SilentlyContinue
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'VoyagerPrintClient' -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like '*voyager_print_client.ps1*' -or ($_.ExecutablePath -and $_.ExecutablePath -like ($dest + '\*')) } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 500
Set-Location $env:TEMP
Remove-Item -LiteralPath $dest -Recurse -Force -ErrorAction SilentlyContinue
[System.Windows.Forms.MessageBox]::Show('Remote application icons have been removed.', $m.title, 'OK', 'Information') | Out-Null
'''

INSTALL_BAT = '@echo off\r\npowershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "%~dp0install.ps1"\r\n'
UNINSTALL_BAT = ('@echo off\r\nif exist "%LOCALAPPDATA%\\VoyagerRemoteApp\\{pkg}\\uninstall.ps1" (\r\n'
                 ' powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "%LOCALAPPDATA%\\VoyagerRemoteApp\\{pkg}\\uninstall.ps1"\r\n'
                 ') else echo Not installed for this user.\r\n')


def build_setup_exe(payload_dir, target_exe, friendly):
    """Pack payload into a self-extracting EXE with Windows' built-in IExpress."""
    iexpress = os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'System32', 'iexpress.exe')
    if not os.path.isfile(iexpress):
        return False, 'iexpress.exe not found on this server'
    files = sorted(f for f in os.listdir(payload_dir) if os.path.isfile(os.path.join(payload_dir, f)))
    strings = [f'FILE{i}="{f}"' for i, f in enumerate(files)]
    sed = ['[Version]', 'Class=IEXPRESS', 'SEDVersion=3', '[Options]', 'PackagePurpose=InstallApp',
           'ShowInstallProgramWindow=1', 'HideExtractAnimation=1', 'UseLongFileName=1', 'InsideCompressed=0',
           'CAB_FixedSize=0', 'CAB_ResvCodeSigning=0', 'RebootMode=N', 'InstallPrompt=%InstallPrompt%',
           'DisplayLicense=%DisplayLicense%', 'FinishMessage=%FinishMessage%', 'TargetName=%TargetName%',
           'FriendlyName=%FriendlyName%', 'AppLaunched=%AppLaunched%', 'PostInstallCmd=%PostInstallCmd%',
           'AdminQuietInstCmd=%AdminQuietInstCmd%', 'UserQuietInstCmd=%UserQuietInstCmd%', 'SourceFiles=SourceFiles',
           '[Strings]', 'InstallPrompt=', 'DisplayLicense=', 'FinishMessage=', f'TargetName={target_exe}',
           f'FriendlyName={friendly}', 'AppLaunched=cmd /c install.bat', 'PostInstallCmd=<None>',
           'AdminQuietInstCmd=', 'UserQuietInstCmd='] + strings + \
          ['[SourceFiles]', f'SourceFiles0={payload_dir}\\', '[SourceFiles0]'] + [f'%FILE{i}%=' for i in range(len(files))]
    tmp = tempfile.mkdtemp(prefix='voyager_sed_')
    sed_path = os.path.join(tmp, 'client.sed')
    with open(sed_path, 'w', encoding='mbcs', errors='replace', newline='\r\n') as f:
        f.write('\n'.join(sed) + '\n')
    if os.path.exists(target_exe):
        os.remove(target_exe)
    try:
        subprocess.run([iexpress, '/N', '/Q', sed_path], creationflags=NO_WINDOW, timeout=300, capture_output=True)
    except Exception as e:
        return False, str(e)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    return os.path.isfile(target_exe), 'IExpress did not create the file'


# ---------------------------------------------------------------- config
def default_config():
    return {'address': '', 'port': '3389', 'username': '', 'package': 'Voyager RemoteApps',
            'logout_enabled': True, 'logout_name': 'Logout', 'resources': {k: True for k, _ in RESOURCES}, 'apps': []}


def load_config():
    cfg = default_config()
    try:
        with open(CONFIG_FILE, encoding='utf-8') as f:
            cfg.update(json.load(f))
    except Exception:
        pass
    return cfg


def save_config(cfg):
    os.makedirs(CONFIG_DIR, exist_ok=True)
    with open(CONFIG_FILE, 'w', encoding='utf-8') as f:
        json.dump(cfg, f, indent=2)


# ---------------------------------------------------------------- GUI
class App:
    def __init__(self, root, license_manager):
        self.root = root
        self.lm = license_manager
        root.title(APP_TITLE)
        root.geometry('1180x960')
        root.minsize(1020, 720)
        self._jobs = queue.Queue()
        self._busy = 0
        self.cfg = load_config()
        self.apps = self.cfg.get('apps', [])
        self.editing = None  # index being edited
        self._merge_registry_apps()
        self._build()
        self.refresh_tree()
        self.clear_editor()
        self.update_server_status()
        self.update_vup_status()
        self.update_license_status()
        self.root.after(vl.RECHECK_SECONDS * 1000, self.periodic_license_check)
        self.root.after(150, self._pump_jobs)
        # Updates the company admin starts in the portal: checked soon after start, then every 30 minutes
        # (the hourly scheduled task covers the time when this window is closed).
        threading.Thread(target=vsup.register_updater_task, daemon=True).start()
        self.root.after(5 * 1000, self.periodic_update_check)

    # -- background work (keeps the window responsive)
    def run_bg(self, work, done=None, busy='Working...', quiet_errors=False):
        """Run ``work()`` on a thread; call ``done(result)`` on the UI thread. Errors are shown unless quiet."""
        self._busy += 1
        self.status.set(busy)
        self.root.config(cursor='watch')

        def target():
            try:
                self._jobs.put(('done', done, work(), quiet_errors))
            except Exception as e:  # reported on the UI thread
                self._jobs.put(('error', busy, e, quiet_errors))
        threading.Thread(target=target, daemon=True).start()

    def progress(self, text):
        """Thread-safe status line update."""
        self._jobs.put(('progress', None, text, False))

    def _pump_jobs(self):
        try:
            while True:
                kind, cb, value, quiet = self._jobs.get_nowait()
                if kind == 'progress':
                    self.status.set(value)
                    continue
                self._busy = max(0, self._busy - 1)
                if not self._busy:
                    self.root.config(cursor='')
                if kind == 'done':
                    if self.status.get().endswith('...'):
                        self.status.set('Ready.')
                    if cb:
                        try:
                            cb(value)
                        except Exception as e:
                            messagebox.showerror(APP_TITLE, str(e))
                else:
                    msg = str(value) or value.__class__.__name__
                    self.status.set(f'{cb.rstrip(".")} failed: {msg}')
                    if not quiet:
                        messagebox.showerror(APP_TITLE, msg)
        except queue.Empty:
            pass
        try:
            self.root.after(150, self._pump_jobs)
        except tk.TclError:
            pass

    # -- repairs used by Voyager support fixes
    def repair_programs(self):
        for a in self.apps:
            reg_publish(a['alias'], a['display'], a['program'], a.get('args', ''))
        if self.cfg.get('logout_enabled', True):
            logoff = os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'System32', 'logoff.exe')
            reg_publish(LOGOUT_ALIAS, link_name(self.cfg.get('logout_name') or 'Logout'), logoff)

    def repair_printing(self):
        if vp.is_installed():
            ok, out = vp.install(self.cfg.get('vup_default', True))
            if not ok:
                raise RuntimeError(out)
        client_default = self.cfg.get('print_default', True) and not (vp.is_installed() and self.cfg.get('vup_default', True))
        apply_print_policy(self.cfg.get('print_easy', True), self.cfg.get('print_all', True), client_default)
        subprocess.run(['powershell.exe', '-NoProfile', '-Command', 'Restart-Service Spooler -Force'],
                       capture_output=True, creationflags=NO_WINDOW, timeout=120)

    @staticmethod
    def extract_icon(exe_path, ico_path):
        return extract_icon(exe_path, ico_path)

    def _web_portal_sync(self):
        """Keep the HTML5 portal's program tiles in step with the published programs."""
        try:
            if hasattr(self, 'web_tab') and vweb.status()['gateway']:
                self.web_tab.update_portal(quiet=True)
        except Exception:
            pass

    # -- license
    def update_license_status(self):
        st = self.lm.state
        self.license_text.set(st.summary())
        self.license_label.configure(foreground=('#b00020' if not st.ok else ('#b36b00' if st.warn else '#245a24')))
        root_title = APP_TITLE + (f'  -  {st.organization}' if st.organization else '')
        self.root.title(root_title)

    def show_update_banner(self, info):
        """Show or hide the update bar from an /update/check answer."""
        if info and info.get('updateAvailable'):
            notes = f"  -  {info['releaseNotes']}" if info.get('releaseNotes') else ''
            self.update_bar_text.set(f"New version {info.get('latestVersion')} is available (you have {vl.APP_VERSION}).{notes}")
            if not self.update_bar.winfo_ismapped():
                self.update_bar.pack(fill='x', pady=(0, 4), before=self.nb)
        elif self.update_bar.winfo_ismapped():
            self.update_bar.pack_forget()

    def periodic_update_check(self):
        try:
            self.support_tab.check_update(quiet=True)
        finally:
            self.root.after(30 * 60 * 1000, self.periodic_update_check)

    def periodic_license_check(self):
        self.lm.refresh(timeout=10)
        self.update_license_status()
        if not self.lm.state.ok:
            self.status.set('License problem: ' + self.lm.state.message)
        self.root.after(vl.RECHECK_SECONDS * 1000, self.periodic_license_check)

    def require_license(self):
        """True when the license allows changes; otherwise explain and offer to sign in."""
        st = self.lm.current()
        self.update_license_status()
        if st.ok:
            return True
        if messagebox.askyesno('License required', f'{st.message}\n\nSign in with your company administrator account now?'):
            vl.SignInDialog(self.root, self.lm, 'Voyager License - Sign in', st.message)
            self.update_license_status()
            return self.lm.state.ok
        return False

    def open_license(self):
        vl.show_license_info(self.root, self.lm, self.update_license_status)

    # -- data
    def _merge_registry_apps(self):
        known = {a['alias'].lower() for a in self.apps}
        for key, r in reg_list_apps().items():
            if key not in known and key != LOGOUT_ALIAS.lower():
                self.apps.append({'display': r['name'], 'alias': r['alias'], 'program': r['path'],
                                  'workdir': os.path.dirname(r['path']), 'args': '', 'icon': ''})

    def _collect_cfg(self):
        self.cfg.update({'address': self.address.get().strip(), 'port': self.port.get().strip(),
                         'username': self.username.get().strip(), 'package': self.package.get().strip() or 'Voyager RemoteApps',
                         'logout_enabled': self.logout_enabled.get(), 'logout_name': self.logout_name.get().strip() or 'Logout',
                         'resources': {k: v.get() for k, v in self.resource_vars.items()}, 'apps': self.apps,
                         'print_easy': self.print_easy.get(), 'print_all': self.print_all.get(),
                         'print_default': self.print_default.get(), 'vup_default': self.vup_default.get(),
                         'sign_rdp': self.sign_rdp.get()})
        return self.cfg

    def apply_printing(self, quiet=False):
        if not quiet and not self.require_license():
            return
        self._collect_cfg()
        if not self.resource_vars['redirectprinters'].get():
            if not quiet:
                messagebox.showinfo('Printing', 'Tick "Printers" under "Redirect to server" first.')
            return
        # when the Voyager printer is the session default, the client's default printer must not override it
        client_default = self.print_default.get() and not (vp.is_installed() and self.vup_default.get())
        try:
            apply_print_policy(self.print_easy.get(), self.print_all.get(), client_default)
        except PermissionError:
            messagebox.showerror('Administrator required', 'Run this program as Administrator.')
            return
        self.save()
        self.update_server_status()
        if not quiet:
            messagebox.showinfo('Printing', "Printing settings applied.\n\nUsers' own printers will appear in the remote programs "
                                            'the next time they connect (use the Logout icon first if already connected).')

    def update_vup_status(self):
        self.vup_status.set(vp.status_text())

    def install_vup(self):
        if not self.require_license():
            return
        self.status.set(f'Installing {vp.PRINTER_NAME}...')
        self.root.config(cursor='watch')
        self.root.update()
        try:
            ok, out = vp.install(self.vup_default.get())
        except PermissionError:
            ok, out = False, 'Run this program as Administrator.'
        except Exception as e:
            ok, out = False, str(e)
        finally:
            self.root.config(cursor='')
        self.save()
        self.update_vup_status()
        if ok:
            self.apply_printing(quiet=True)
            self.status.set(f'{vp.PRINTER_NAME} installed.')
            messagebox.showinfo(vp.PRINTER_NAME, f'{vp.PRINTER_NAME} is installed.\n\n{out}\n\n'
                                'Next: click "Generate Client Installer" and run the new installer on each user PC '
                                '(it adds the print agent). Users must log out and connect again.')
        else:
            self.status.set('Printer installation failed.')
            messagebox.showerror(vp.PRINTER_NAME, f'Installation failed:\n\n{out}')

    def uninstall_vup(self):
        if not self.require_license():
            return
        if not messagebox.askyesno(vp.PRINTER_NAME, f'Remove {vp.PRINTER_NAME} from this server?'):
            return
        self.root.config(cursor='watch')
        self.root.update()
        try:
            vp.uninstall()
        finally:
            self.root.config(cursor='')
        self.update_vup_status()
        self.apply_printing(quiet=True)
        self.status.set(f'{vp.PRINTER_NAME} removed.')

    def save(self):
        try:
            save_config(self._collect_cfg())
        except Exception as e:
            messagebox.showerror('Save failed', str(e))

    # -- layout
    def _build(self):
        outer = ttk.Frame(self.root, padding=12)
        outer.pack(fill='both', expand=True)
        head = ttk.Frame(outer)
        head.pack(fill='x')
        ttk.Label(head, text=APP_TITLE, font=('Segoe UI', 18, 'bold')).pack(side='left')
        self.server_status = tk.StringVar()
        ttk.Label(head, textvariable=self.server_status, foreground='#555', justify='right').pack(side='right')
        lic = ttk.Frame(outer)
        lic.pack(fill='x', pady=(2, 4))
        self.license_text = tk.StringVar()
        self.license_label = ttk.Label(lic, textvariable=self.license_text, font=('Segoe UI', 9, 'bold'))
        self.license_label.pack(side='left')
        ttk.Button(lic, text='License...', command=self.open_license).pack(side='left', padx=8)
        self.status = tk.StringVar(value='Ready.')
        ttk.Label(outer, textvariable=self.status, foreground='#245a24').pack(side='bottom', anchor='w', pady=(6, 0))
        # "New version available" bar: shown above the tabs while an update is waiting.
        self.update_bar = tk.Frame(outer, bg='#fff4e0', highlightbackground='#e0a030', highlightthickness=1, padx=10, pady=3)
        self.update_bar_text = tk.StringVar()
        tk.Label(self.update_bar, textvariable=self.update_bar_text, bg='#fff4e0', fg='#7a4a00',
                 font=('Segoe UI', 10, 'bold'), anchor='w', justify='left').pack(side='left', fill='x', expand=True)
        ttk.Button(self.update_bar, text="What's new", command=lambda: self.nb.select(self.support_tab.page)).pack(side='right', padx=(6, 0))
        ttk.Button(self.update_bar, text='Update now', command=lambda: self.support_tab.install_update()).pack(side='right')
        self.nb = ttk.Notebook(outer)
        self.nb.pack(fill='both', expand=True)
        page = ttk.Frame(self.nb, padding=8)
        self.nb.add(page, text='Programs')
        ttk.Label(page, text='1) Publish programs on this server   2) Generate the client installer   3) Run it on each user PC - icons appear on the desktop.',
                  foreground='#555').pack(anchor='w', pady=(0, 8))

        conn = ttk.LabelFrame(page, text='How users reach this server', padding=10)
        conn.pack(fill='x')
        self.address = tk.StringVar(value=self.cfg['address'])
        self.port = tk.StringVar(value=self.cfg['port'])
        self.username = tk.StringVar(value=self.cfg['username'])
        self.package = tk.StringVar(value=self.cfg['package'])
        self._field(conn, 'Public address (IP / DynDNS)', self.address, 0, 0, 34)
        self._field(conn, 'Port', self.port, 0, 2, 10)
        self._field(conn, 'Username (optional)', self.username, 1, 0, 34)
        self._field(conn, 'Package name', self.package, 1, 2, 26)

        opts = ttk.Frame(page)
        opts.pack(fill='x', pady=8)
        res = ttk.LabelFrame(opts, text='Redirect to server', padding=8)
        res.pack(side='left', fill='x', expand=True)
        self.resource_vars = {}
        for i, (key, label) in enumerate(RESOURCES):
            v = tk.BooleanVar(value=self.cfg['resources'].get(key, True))
            self.resource_vars[key] = v
            ttk.Checkbutton(res, text=label, variable=v).grid(row=i // 4, column=i % 4, sticky='w', padx=8, pady=2)
        lo = ttk.LabelFrame(opts, text='Logout icon', padding=8)
        lo.pack(side='left', fill='y', padx=(8, 0))
        self.logout_enabled = tk.BooleanVar(value=self.cfg['logout_enabled'])
        self.logout_name = tk.StringVar(value=self.cfg['logout_name'])
        ttk.Checkbutton(lo, text='Add Logout icon', variable=self.logout_enabled).grid(row=0, column=0, columnspan=2, sticky='w')
        ttk.Label(lo, text='Icon name').grid(row=1, column=0, sticky='w', pady=(4, 0))
        ttk.Entry(lo, textvariable=self.logout_name, width=16).grid(row=1, column=1, sticky='w', padx=4, pady=(4, 0))
        pr = ttk.LabelFrame(opts, text='Printing (any printer)', padding=8)
        pr.pack(side='left', fill='y', padx=(8, 0))
        self.print_easy = tk.BooleanVar(value=self.cfg.get('print_easy', True))
        self.print_all = tk.BooleanVar(value=self.cfg.get('print_all', True))
        self.print_default = tk.BooleanVar(value=self.cfg.get('print_default', True))
        ttk.Checkbutton(pr, text='Universal driver (Easy Print)', variable=self.print_easy).grid(row=0, column=0, sticky='w')
        ttk.Checkbutton(pr, text="All of user's printers", variable=self.print_all).grid(row=1, column=0, sticky='w')
        ttk.Checkbutton(pr, text="User's default = default", variable=self.print_default).grid(row=2, column=0, sticky='w')
        ttk.Button(pr, text='Apply to server', command=self.apply_printing).grid(row=3, column=0, sticky='ew', pady=(4, 0))

        vu = ttk.LabelFrame(page, text=f'{vp.PRINTER_NAME}  (prints on any printer at the user PC - shows a printer choice)', padding=8)
        vu.pack(fill='x')
        self.vup_status = tk.StringVar()
        self.vup_default = tk.BooleanVar(value=self.cfg.get('vup_default', True))
        ttk.Label(vu, text='Status:').pack(side='left')
        ttk.Label(vu, textvariable=self.vup_status, foreground='#245a24', width=34).pack(side='left', padx=(4, 12))
        ttk.Checkbutton(vu, text='Default printer in remote programs', variable=self.vup_default).pack(side='left')
        ttk.Button(vu, text='Uninstall', command=self.uninstall_vup).pack(side='right')
        ttk.Button(vu, text='Install / Repair', command=self.install_vup).pack(side='right', padx=6)

        box = ttk.LabelFrame(page, text='Published programs', padding=8)
        box.pack(fill='both', expand=True)
        cols = [('display', 'Icon Name', 160), ('alias', 'Alias', 120), ('program', 'Program Path on this Server', 360),
                ('workdir', 'Working Folder', 200), ('status', 'Status', 110)]
        self.tree = ttk.Treeview(box, columns=[c[0] for c in cols], show='headings', height=6, selectmode='browse')
        for c, t, w in cols:
            self.tree.heading(c, text=t)
            self.tree.column(c, width=w)
        self.tree.pack(fill='both', expand=True)
        self.tree.bind('<<TreeviewSelect>>', self.on_select)

        ed = ttk.LabelFrame(box, text='Program details', padding=8)
        ed.pack(fill='x', pady=(8, 0))
        self.e_display, self.e_alias, self.e_program = tk.StringVar(), tk.StringVar(), tk.StringVar()
        self.e_workdir, self.e_args, self.e_icon = tk.StringVar(), tk.StringVar(), tk.StringVar()
        self._field(ed, 'Program (.exe)', self.e_program, 0, 0, 56)
        ttk.Button(ed, text='Browse...', command=self.browse_program).grid(row=0, column=2, padx=4, sticky='w')
        self._field(ed, 'Icon name', self.e_display, 1, 0, 30)
        self._field(ed, 'Alias (no spaces)', self.e_alias, 1, 3, 20)
        self._field(ed, 'Working folder', self.e_workdir, 2, 0, 56)
        self._field(ed, 'Arguments', self.e_args, 2, 3, 20)
        self._field(ed, 'Custom icon (.ico)', self.e_icon, 3, 0, 56)
        ttk.Button(ed, text='Browse...', command=self.browse_icon).grid(row=3, column=2, padx=4, sticky='w')
        ttk.Label(ed, text='(blank = icon taken from the program)', foreground='#777').grid(row=3, column=3, columnspan=2, sticky='w')
        btns = ttk.Frame(ed)
        btns.grid(row=4, column=0, columnspan=5, sticky='ew', pady=(8, 0))
        ttk.Button(btns, text='Publish / Update Program', command=self.publish).pack(side='left')
        ttk.Button(btns, text='New', command=self.clear_editor).pack(side='left', padx=6)
        ttk.Button(btns, text='Remove Selected', command=self.remove).pack(side='left')

        bottom = ttk.Frame(page)
        bottom.pack(fill='x', pady=(10, 0))
        ttk.Button(bottom, text='Save Settings', command=lambda: (self.save(), self.status.set('Settings saved.'))).pack(side='left')
        ttk.Button(bottom, text='Generate Client Installer', command=self.generate).pack(side='right')
        self.sign_rdp = tk.BooleanVar(value=self.cfg.get('sign_rdp', True))
        ttk.Checkbutton(bottom, text='Sign RDP files (no "Unknown publisher" warning)',
                        variable=self.sign_rdp).pack(side='right', padx=12)

        self.rdp_tab = vt.RemoteDesktopTab(self.nb, self)
        vt.UsersTab(self.nb, self)
        vt.PolicyTab(self.nb, self)
        vt.SecurityTab(self.nb, self)
        self.web_tab = vt.WebAccessTab(self.nb, self)
        self.support_tab = vt.SupportTab(self.nb, self)

    def _field(self, parent, label, var, row, col, width):
        ttk.Label(parent, text=label).grid(row=row, column=col, sticky='w', padx=4, pady=3)
        ttk.Entry(parent, textvariable=var, width=width).grid(row=row, column=col + 1, sticky='w', padx=4, pady=3)

    # -- tree / editor
    def refresh_tree(self):
        published = reg_list_apps()
        self.tree.delete(*self.tree.get_children())
        for i, a in enumerate(self.apps):
            r = published.get(a['alias'].lower())
            if not r:
                st = 'Not published'
            elif os.path.normcase(r['path']) != os.path.normcase(a['program']):
                st = 'Path differs'
            elif not os.path.isfile(a['program']):
                st = 'EXE missing'
            else:
                st = 'Published'
            self.tree.insert('', 'end', iid=str(i), values=(a['display'], a['alias'], a['program'], a.get('workdir', ''), st))

    def update_server_status(self):
        # A policy value (Group Policy) wins over the plain setting, as in Windows.
        deny = reg_read(r'SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services', 'fDenyTSConnections', None)
        if deny is None:
            deny = reg_read(r'SYSTEM\CurrentControlSet\Control\Terminal Server', 'fDenyTSConnections', 0)
        port = reg_read(r'SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp', 'PortNumber', 3389)
        self.server_status.set(f"Remote Desktop: {'DISABLED' if deny else 'Enabled'}  |  Listening port on server: {port}\n{print_status()}")

    def clear_editor(self):
        self.editing = None
        for v in (self.e_display, self.e_alias, self.e_program, self.e_workdir, self.e_args, self.e_icon):
            v.set('')
        if self.tree.selection():
            self.tree.selection_remove(self.tree.selection())

    def on_select(self, _=None):
        sel = self.tree.selection()
        if not sel:
            return
        self.editing = int(sel[0])
        a = self.apps[self.editing]
        for v, k in ((self.e_display, 'display'), (self.e_alias, 'alias'), (self.e_program, 'program'),
                     (self.e_workdir, 'workdir'), (self.e_args, 'args'), (self.e_icon, 'icon')):
            v.set(a.get(k, ''))

    def browse_program(self):
        p = filedialog.askopenfilename(title='Select the program on this server',
                                       filetypes=[('Programs', '*.exe'), ('All files', '*.*')])
        if not p:
            return
        p = os.path.normpath(p)
        self.e_program.set(p)
        self.e_workdir.set(os.path.dirname(p))
        stem = os.path.splitext(os.path.basename(p))[0]
        if not self.e_display.get().strip():
            self.e_display.set(stem.upper() if len(stem) <= 5 else stem.title())
        if not self.e_alias.get().strip():
            self.e_alias.set(safe_name(stem))

    def browse_icon(self):
        p = filedialog.askopenfilename(filetypes=[('Icon files', '*.ico')])
        if p:
            self.e_icon.set(os.path.normpath(p))

    def publish(self):
        if not self.require_license():
            return
        prog = os.path.normpath(self.e_program.get().strip()) if self.e_program.get().strip() else ''
        display = self.e_display.get().strip()
        alias = safe_name(self.e_alias.get().strip() or os.path.splitext(os.path.basename(prog))[0], '')
        if not prog or not display or not alias:
            messagebox.showwarning('Missing details', 'Program, Icon name and Alias are required.')
            return
        if not os.path.isfile(prog) and not messagebox.askyesno('Program not found',
                                                                 f'{prog}\n\nThis file does not exist on this server. Publish anyway?'):
            return
        if alias.lower() == LOGOUT_ALIAS.lower():
            messagebox.showwarning('Alias', f'"{LOGOUT_ALIAS}" is reserved for the Logout icon.')
            return
        for i, a in enumerate(self.apps):
            if i == self.editing:
                continue
            if a['alias'].lower() == alias.lower():
                messagebox.showwarning('Duplicate', f'Alias "{alias}" is already used by {a["display"]}.')
                return
            if link_name(a['display']).lower() == link_name(display).lower() or safe_name(a['display']).lower() == safe_name(display).lower():
                messagebox.showwarning('Duplicate', f'Icon name "{display}" is too similar to "{a["display"]}".')
                return
        data = {'display': display, 'alias': alias, 'program': prog, 'workdir': self.e_workdir.get().strip(),
                'args': self.e_args.get().strip(), 'icon': self.e_icon.get().strip()}
        try:
            if self.editing is not None and self.apps[self.editing]['alias'].lower() != alias.lower():
                reg_unpublish(self.apps[self.editing]['alias'])
            reg_publish(alias, display, prog, data['args'])
        except PermissionError:
            messagebox.showerror('Administrator required', 'Run this program as Administrator to publish programs.')
            return
        except Exception as e:
            messagebox.showerror('Publish failed', str(e))
            return
        if self.editing is None:
            self.apps.append(data)
        else:
            self.apps[self.editing] = data
        self.save()
        self.refresh_tree()
        self.clear_editor()
        self.status.set(f'"{display}" published on this server as ||{alias}.')
        self._web_portal_sync()

    def remove(self):
        sel = self.tree.selection()
        if not sel:
            messagebox.showinfo('Remove', 'Select a program in the list first.')
            return
        if not self.require_license():
            return
        a = self.apps[int(sel[0])]
        if not messagebox.askyesno('Remove', f'Unpublish "{a["display"]}" from this server?\nUsers with the old icon will no longer be able to open it.'):
            return
        try:
            reg_unpublish(a['alias'])
        except Exception as e:
            messagebox.showerror('Remove failed', str(e))
            return
        self.apps.pop(int(sel[0]))
        self.save()
        self.refresh_tree()
        self.clear_editor()
        self.status.set(f'"{a["display"]}" removed.')
        self._web_portal_sync()

    # -- client package
    def rdp_text(self, alias, name, workdir='', args=''):
        c = self.cfg
        port = c['port']
        addr = c['address'] if port in ('', '3389') else f"{c['address']}:{port}"
        L = ['screen mode id:i:2', 'use multimon:i:0', 'session bpp:i:32', 'prompt for credentials:i:1',
             'promptcredentialonce:i:1', f'full address:s:{addr}', 'remoteapplicationmode:i:1',
             f'remoteapplicationprogram:s:||{alias}', f'remoteapplicationname:s:{name}', f'remoteapplicationcmdline:s:{args}',
             'remoteapplicationexpandcmdline:i:1', 'remoteapplicationexpandworkingdir:i:1',
             'alternate shell:s:rdpinit.exe', 'disableremoteappcapscheck:i:1', 'allow font smoothing:i:1']
        if workdir:
            L.append(f'remoteapplicationworkingdir:s:{workdir}')
        if c['username']:
            L.append(f"username:s:{c['username']}")
        r = c['resources']
        L += [f"redirectdrives:i:{int(r.get('redirectdrives', True))}",
              f"drivestoredirect:s:{'*' if r.get('redirectdrives', True) else ''}",
              f"redirectclipboard:i:{int(r.get('redirectclipboard', True))}",
              f"redirectprinters:i:{int(r.get('redirectprinters', True))}",
              f"redirectcomports:i:{int(r.get('redirectcomports', True))}",
              f"redirectsmartcards:i:{int(r.get('redirectsmartcards', True))}",
              f"audiocapturemode:i:{int(r.get('audiocapturemode', True))}",
              f"usbdevicestoredirect:s:{'*' if r.get('usbdevicestoredirect', True) else ''}",
              f"devicestoredirect:s:{'*' if r.get('devicestoredirect', True) else ''}",
              'audiomode:i:0', 'compression:i:1', 'authentication level:i:2', 'autoreconnection enabled:i:1',
              'redirectwebauthn:i:1', '']
        return '\n'.join(L)

    def generate(self):
        if not self.require_license():
            return
        c = self._collect_cfg()
        if not c['address']:
            messagebox.showwarning('Address', 'Enter the public address users connect to (IP or DynDNS name).')
            return
        if not c['port'].isdigit():
            messagebox.showwarning('Port', 'Port must be a number.')
            return
        if not self.apps:
            messagebox.showwarning('Programs', 'Publish at least one program first.')
            return
        out = filedialog.askdirectory(title='Choose where to save the client installer')
        if not out:
            return
        self.save()
        pkg = safe_name(c['package'], 'RemoteApps')
        logout_name = link_name(c['logout_name'])
        try:
            # make sure the server side matches what the icons will ask for
            for a in self.apps:
                reg_publish(a['alias'], a['display'], a['program'], a.get('args', ''))
            if c['logout_enabled']:
                logoff = os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'System32', 'logoff.exe')
                reg_publish(LOGOUT_ALIAS, logout_name, logoff)
            else:
                reg_unpublish(LOGOUT_ALIAS)
        except PermissionError:
            messagebox.showerror('Administrator required', 'Run this program as Administrator.')
            return
        self.apply_printing(quiet=True)

        payload = os.path.join(out, pkg + '_Client')
        if os.path.exists(payload):
            shutil.rmtree(payload)
        os.makedirs(payload)
        shortcuts, icon_warn = [], []
        for a in self.apps:
            s = safe_name(a['display'])
            write_utf16(os.path.join(payload, s + '.rdp'), self.rdp_text(a['alias'], a['display'], a.get('workdir', ''), a.get('args', '')))
            ico = s + '.ico'
            if a.get('icon') and os.path.isfile(a['icon']):
                shutil.copy2(a['icon'], os.path.join(payload, ico))
            elif not extract_icon(a['program'], os.path.join(payload, ico)):
                ico = ''
                icon_warn.append(a['display'])
            shortcuts.append({'name': link_name(a['display']), 'rdp': s + '.rdp', 'icon': ico,
                              'description': f"{a['display']} on {c['address']}"})
        if c['logout_enabled']:
            write_utf16(os.path.join(payload, 'Logout.rdp'), self.rdp_text(LOGOUT_ALIAS, logout_name))
            shortcuts.append({'name': logout_name, 'rdp': 'Logout.rdp', 'icon': LOGOUT_ICON,
                              'description': 'Sign out of the remote server (closes all remote programs)'})
        print_agent = False
        if vp.is_installed():
            print_agent = vp.add_client_files(payload)
        # sign the .rdp files so users don't get "Unknown remote connection" with all sharing unticked
        cert_file, cert_thumb, sign_msg = '', '', ''
        if c.get('sign_rdp', True):
            self.status.set('Signing RDP files...')
            self.root.update()
            cer = os.path.join(payload, 'VoyagerPublisher.cer')
            thumb, sha256, err = vs.ensure_certificate(c.get('sign_thumb', ''), f"{vs.CERT_SUBJECT_PREFIX} ({c['address']})", cer)
            if err:
                sign_msg = f'RDP files NOT signed - certificate error:\n{err}'
            else:
                c['sign_thumb'] = thumb
                self.save()
                rdps = [os.path.join(payload, f) for f in os.listdir(payload) if f.lower().endswith('.rdp')]
                err = vs.sign_files(sha256, rdps)
                if err or not all(vs.is_signed(p) for p in rdps):
                    sign_msg = f'RDP files NOT signed:\n{err or "rdpsign did not add a signature"}'
                    os.remove(cer)
                else:
                    cert_file, cert_thumb = 'VoyagerPublisher.cer', thumb
                    write_text(os.path.join(payload, 'client_trust.ps1'), vs.CLIENT_TRUST_PS1, 'utf-8-sig')
                    sign_msg = f'RDP files signed (publisher certificate {thumb[:8]}...).'
        manifest = {'package': pkg, 'title': c['package'], 'logout': logout_name if c['logout_enabled'] else '',
                    'print_agent': print_agent, 'cert': cert_file, 'thumb': cert_thumb, 'shortcuts': shortcuts}
        with open(os.path.join(payload, 'manifest.json'), 'w', encoding='utf-8') as f:
            json.dump(manifest, f, indent=2)
        write_text(os.path.join(payload, 'install.ps1'), INSTALL_PS1, 'utf-8-sig')
        write_text(os.path.join(payload, 'uninstall.ps1'), UNINSTALL_PS1, 'utf-8-sig')
        with open(os.path.join(payload, 'install.bat'), 'w', encoding='ascii', newline='') as f:
            f.write(INSTALL_BAT)
        with open(os.path.join(payload, 'uninstall.bat'), 'w', encoding='ascii', newline='') as f:
            f.write(UNINSTALL_BAT.format(pkg=pkg))
        write_text(os.path.join(payload, 'README.txt'),
                   f"{c['package']} - client installer\n\n"
                   f"Run {pkg}_Client.exe (or install.bat in this folder) on the user's PC.\n"
                   f"Icons appear on the desktop and in the Start menu. No administrator rights needed.\n"
                   f"Uninstall: Start menu > {c['package']} > Uninstall, or run uninstall.bat.\n")

        zip_path = os.path.join(out, pkg + '_Client.zip')
        with zipfile.ZipFile(zip_path, 'w', zipfile.ZIP_DEFLATED) as z:
            for f in os.listdir(payload):
                z.write(os.path.join(payload, f), os.path.join(pkg + '_Client', f))
        self.status.set('Building installer EXE...')
        self.root.update()
        exe_path = os.path.join(out, pkg + '_Client.exe')
        ok, err = build_setup_exe(payload, exe_path, c['package'])
        self.refresh_tree()
        msg = 'Client installer created:\n\n'
        msg += (exe_path + '\n   (send this one file to users and run it on their PC)\n\n') if ok else f'EXE could not be built ({err}).\n\n'
        msg += f'{zip_path}\n   (same content as a ZIP: extract and run install.bat)\n\n'
        msg += f"Icons: {', '.join(s['name'] for s in shortcuts)}"
        if print_agent:
            msg += f"\nPrinting: {vp.PRINTER_NAME} client agent included."
        elif vp.is_installed():
            msg += '\n\nWARNING: print agent not included (SumatraPDF missing from this build).'
        if sign_msg:
            msg += '\n\n' + sign_msg
        if icon_warn:
            msg += f"\n\nNo icon could be read from: {', '.join(icon_warn)} (Remote Desktop icon will be used)."
        messagebox.showinfo('Client installer ready', msg)
        self.status.set('Client installer created in ' + out)


def auto_update_main():
    """`--auto-update`: run by the hourly scheduled task (as SYSTEM, no window)."""
    try:
        lm = vl.LicenseManager()
        result = vsup.auto_update(lm)
    except Exception as e:  # never show UI from the scheduled task
        result = f'error: {e}'
    vsup._log(f'auto-update check: {result}')


def main():
    if '--auto-update' in sys.argv:
        auto_update_main()
        return
    if not is_admin():
        if relaunch_as_admin():
            return
        r = tk.Tk(); r.withdraw()
        messagebox.showerror(APP_TITLE, 'Administrator rights are required to publish programs on this server.')
        return
    root = tk.Tk()
    root.withdraw()
    lm = vl.LicenseManager()
    state = lm.refresh()
    if not state.ok:
        msg = '' if not lm.is_activated() and not lm.data.get('document') else state.message
        vl.SignInDialog(root, lm, f'{APP_TITLE} - License', msg)
        if not lm.state.ok:
            root.destroy()
            return
    elif not state.online and state.message:
        messagebox.showwarning(APP_TITLE, f'Working offline: {state.message}\n\n'
                               f'The license allows offline use until {vl.fmt_date(state.valid_until)}.')
    root.deiconify()
    App(root, lm)
    root.mainloop()


if __name__ == '__main__':
    main()
