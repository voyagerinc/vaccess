"""Voyager Universal Printer - print from RemoteApps to any printer on the user's PC.

How a print job travels:
  1. Program on the server prints to "Voyager Universal Printer" (built-in Microsoft Print To PDF
     driver) whose port is the named pipe \\\\.\\pipe\\VoyagerPrint.
  2. print_server.ps1 (scheduled task, SYSTEM) reads the PDF from the pipe, looks up the job owner
     and saves it to C:\\ProgramData\\VoyagerRemoteApp\\Spool\\<user>\\.
  3. print_session.ps1 (runs in each user's remote session) copies it over drive redirection to
     \\\\tsclient\\C\\Users\\Public\\Documents\\VoyagerPrint on the user's PC.
  4. voyager_print_client.ps1 (client PC) shows a printer-choice dialog and prints with SumatraPDF.
"""
import json, os, shutil, subprocess, sys, tempfile
import winreg

PRINTER_NAME = 'Voyager Universal Printer'
TASK_NAME = 'Voyager Print Service'
RUN_VALUE = 'VoyagerPrintSession'
PROGRAM_DIR = os.path.join(os.environ.get('ProgramFiles', r'C:\Program Files'), 'VoyagerRemoteApp')
DATA_DIR = os.path.join(os.environ.get('ProgramData', r'C:\ProgramData'), 'VoyagerRemoteApp')
RUN_KEY = r'SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
HKLM = winreg.HKEY_LOCAL_MACHINE
VIEW64 = winreg.KEY_WOW64_64KEY
NO_WINDOW = 0x08000000

RUN_HIDDEN_VBS = ('Set sh = CreateObject("WScript.Shell")\r\n'
                  'sh.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & WScript.Arguments(0) & """", 0, False\r\n')

# ------------------------------------------------------------------ server: SYSTEM service
PRINT_SERVER_PS1 = r'''$ErrorActionPreference = 'Continue'
$printer = 'Voyager Universal Printer'
$base = Join-Path $env:ProgramData 'VoyagerRemoteApp'
$spool = Join-Path $base 'Spool'
$log = Join-Path $base 'print_service.log'
function Write-Log($m) {
  try {
    if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt 1MB) { Move-Item -LiteralPath $log ($log + '.old') -Force }
    Add-Content -LiteralPath $log -Value "$(Get-Date -Format s) $m"
  } catch {}
}
New-Item -ItemType Directory -Force -Path $spool | Out-Null
$sec = New-Object System.IO.Pipes.PipeSecurity
$sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')), 'FullControl', 'Allow')))
$sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')), 'FullControl', 'Allow')))
Write-Log 'service started'
while ($true) {
  $srv = $null
  try {
    $srv = New-Object System.IO.Pipes.NamedPipeServerStream('VoyagerPrint', 'In', 1, 'Byte', 'None', 1048576, 1048576, $sec)
    $srv.WaitForConnection()
    $jobs = @(Get-PrintJob -PrinterName $printer -ErrorAction SilentlyContinue)
    $job = $jobs | Where-Object { "$($_.JobStatus)" -match 'Printing' } | Select-Object -First 1
    if (-not $job) { $job = $jobs | Where-Object { "$($_.JobStatus)" -notmatch 'Retained|Printed|Deleting' } | Sort-Object Id | Select-Object -First 1 }
    $tmp = Join-Path $spool ('incoming_' + [guid]::NewGuid().ToString('N') + '.tmp')
    $fs = [System.IO.File]::Create($tmp)
    try { $srv.CopyTo($fs) } finally { $fs.Close() }
    $srv.Dispose(); $srv = $null
    if (-not $job -or -not $job.UserName) { Write-Log 'job without owner dropped'; Remove-Item -LiteralPath $tmp -Force; continue }
    $user = ("$($job.UserName)" -split '\\')[-1]
    $udir = Join-Path $spool $user
    if (-not (Test-Path -LiteralPath $udir)) {
      New-Item -ItemType Directory -Path $udir | Out-Null
      & icacls.exe $udir /grant "$($user):(OI)(CI)M" | Out-Null
    }
    $doc = ("$($job.DocumentName)" -replace '[\\/:*?"<>|\r\n\t]', '_').Trim()
    if (-not $doc) { $doc = 'Document' }
    if ($doc.Length -gt 60) { $doc = $doc.Substring(0, 60) }
    $name = (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + '_' + $doc + '.pdf'
    Move-Item -LiteralPath $tmp -Destination (Join-Path $udir $name)
    Write-Log "'$doc' for $user ($((Get-Item -LiteralPath (Join-Path $udir $name)).Length) bytes)"
  } catch {
    Write-Log "error: $($_.Exception.Message)"
    Start-Sleep -Seconds 1
  } finally {
    if ($srv) { $srv.Dispose() }
  }
}
'''

# ------------------------------------------------------------------ server: per remote session
PRINT_SESSION_PS1 = r'''$ErrorActionPreference = 'Continue'
if (-not $env:SESSIONNAME -or $env:SESSIONNAME -eq 'Console') { exit }
Add-Type -AssemblyName System.Windows.Forms
$created = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\VoyagerPrintSession', [ref]$created)
if (-not $created) { exit }
$printer = 'Voyager Universal Printer'
$base = Join-Path $env:ProgramData 'VoyagerRemoteApp'
$spool = Join-Path $base ('Spool\' + $env:USERNAME)
$makeDefault = $false
try { $makeDefault = [bool]((Get-Content -LiteralPath (Join-Path $base 'print.json') -Raw | ConvertFrom-Json).make_default) } catch {}
$net = New-Object -ComObject WScript.Network
$defaultAt = @(0, 15, 45)   # seconds after logon; redirected printers can change the default meanwhile
$start = Get-Date
$warned = $false
while ($true) {
  if ($makeDefault -and $defaultAt.Count -gt 0 -and ((Get-Date) - $start).TotalSeconds -ge $defaultAt[0]) {
    try { $net.SetDefaultPrinter($printer) } catch {}
    $defaultAt = @($defaultAt | Select-Object -Skip 1)
  }
  if (Test-Path -LiteralPath $spool) {
    $files = @(Get-ChildItem -LiteralPath $spool -Filter *.pdf -File -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($files.Count -gt 0) {
      $target = $null
      foreach ($d in 'C', 'D', 'E', 'F') {
        $t = "\\tsclient\$d\Users\Public\Documents\VoyagerPrint"
        if (Test-Path -LiteralPath $t) { $target = $t; break }
      }
      if ($target) {
        foreach ($f in $files) {
          try {
            $tmp = Join-Path $target ($f.BaseName + '.tmp')
            Copy-Item -LiteralPath $f.FullName -Destination $tmp -Force
            Rename-Item -LiteralPath $tmp -NewName $f.Name -Force
            Remove-Item -LiteralPath $f.FullName -Force
          } catch {}
        }
        $warned = $false
      } elseif (-not $warned) {
        $warned = $true
        [System.Windows.Forms.MessageBox]::Show("Your document could not be sent to your computer.`n`nInstall the latest Voyager client on your PC and keep 'Drives' sharing enabled.", $printer, 'OK', 'Warning') | Out-Null
      }
    }
  }
  Start-Sleep -Milliseconds 700
}
'''

# ------------------------------------------------------------------ server: install / remove
SETUP_PS1 = r'''$ErrorActionPreference = 'Stop'
try {
  $printer = 'Voyager Universal Printer'; $port = '\\.\pipe\VoyagerPrint'; $driver = 'Microsoft Print To PDF'
  $dir = $env:VR_DIR
  $spool = Join-Path $env:ProgramData 'VoyagerRemoteApp\Spool'
  Set-Service -Name Spooler -StartupType Automatic
  Start-Service -Name Spooler
  if (-not (Get-PrinterDriver -Name $driver -ErrorAction SilentlyContinue)) {
    Write-Output 'Enabling Microsoft Print To PDF...'
    try { Enable-WindowsOptionalFeature -Online -FeatureName 'Printing-PrintToPDFServices-Features' -All -NoRestart | Out-Null } catch {}
    if (-not (Get-PrinterDriver -Name $driver -ErrorAction SilentlyContinue)) { throw "The '$driver' printer driver is not available on this server." }
  }
  New-Item -ItemType Directory -Force -Path $spool | Out-Null
  & icacls.exe $spool /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(RX)' | Out-Null

  $t = Get-ScheduledTask -TaskName 'Voyager Print Service' -ErrorAction SilentlyContinue
  if ($t) { Stop-ScheduledTask -TaskName 'Voyager Print Service' -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }

  if (-not (Get-PrinterPort -Name $port -ErrorAction SilentlyContinue)) { Add-PrinterPort -Name $port }
  if (Get-Printer -Name $printer -ErrorAction SilentlyContinue) { Set-Printer -Name $printer -DriverName $driver -PortName $port }
  else { Add-Printer -Name $printer -DriverName $driver -PortName $port }
  try { Set-Printer -Name $printer -KeepPrintedJobs $false } catch {}

  $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ('-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $dir 'print_server.ps1') + '"')
  $trigger = New-ScheduledTaskTrigger -AtStartup
  $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew
  $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
  Register-ScheduledTask -TaskName 'Voyager Print Service' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
  Start-ScheduledTask -TaskName 'Voyager Print Service'
  Start-Sleep -Seconds 3
  Write-Output ("Service: " + (Get-ScheduledTask -TaskName 'Voyager Print Service').State)
  exit 0
} catch {
  Write-Output ("ERROR: " + $_.Exception.Message)
  exit 1
}
'''

REMOVE_PS1 = r'''$ErrorActionPreference = 'Continue'
$printer = 'Voyager Universal Printer'; $port = '\\.\pipe\VoyagerPrint'
Stop-ScheduledTask -TaskName 'Voyager Print Service' -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'Voyager Print Service' -Confirm:$false -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like '*print_server.ps1*' -or $_.CommandLine -like '*print_session.ps1*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-PrintJob -PrinterName $printer -ErrorAction SilentlyContinue | Remove-PrintJob -ErrorAction SilentlyContinue
Remove-Printer -Name $printer -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Remove-PrinterPort -Name $port -ErrorAction SilentlyContinue
Write-Output 'removed'
exit 0
'''

# ------------------------------------------------------------------ client PC agent
CLIENT_AGENT_PS1 = r'''$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$created = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\VoyagerPrintClient', [ref]$created)
if (-not $created) { exit }
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$sumatra = Join-Path $here 'SumatraPDF.exe'
$inbox = Join-Path $env:PUBLIC 'Documents\VoyagerPrint'
$lastFile = Join-Path $here 'last_printer.txt'
New-Item -ItemType Directory -Force -Path $inbox | Out-Null

function Show-PrintDialog([string]$file) {
  $title = [IO.Path]::GetFileNameWithoutExtension($file) -replace '^\d{8}_\d{6}_\d{3}_', ''
  $f = New-Object System.Windows.Forms.Form
  $f.Text = 'Print from server'
  $f.StartPosition = 'CenterScreen'
  $f.TopMost = $true
  $f.FormBorderStyle = 'FixedDialog'
  $f.MaximizeBox = $false; $f.MinimizeBox = $false; $f.ShowInTaskbar = $true
  $f.Font = New-Object System.Drawing.Font('Segoe UI', 10)
  $f.ClientSize = New-Object System.Drawing.Size(460, 180)
  $l1 = New-Object System.Windows.Forms.Label; $l1.Text = "Document:  $title"; $l1.AutoEllipsis = $true; $l1.SetBounds(16, 14, 428, 24)
  $l2 = New-Object System.Windows.Forms.Label; $l2.Text = 'Printer:'; $l2.SetBounds(16, 52, 70, 24)
  $cb = New-Object System.Windows.Forms.ComboBox; $cb.DropDownStyle = 'DropDownList'; $cb.SetBounds(90, 49, 354, 28)
  foreach ($p in [System.Drawing.Printing.PrinterSettings]::InstalledPrinters) { [void]$cb.Items.Add($p) }
  $def = (New-Object System.Drawing.Printing.PrinterSettings).PrinterName
  $last = if (Test-Path -LiteralPath $lastFile) { (Get-Content -LiteralPath $lastFile -Raw).Trim() } else { '' }
  if ($last -and $cb.Items.Contains($last)) { $cb.SelectedItem = $last }
  elseif ($def -and $cb.Items.Contains($def)) { $cb.SelectedItem = $def }
  elseif ($cb.Items.Count -gt 0) { $cb.SelectedIndex = 0 }
  $l3 = New-Object System.Windows.Forms.Label; $l3.Text = 'Copies:'; $l3.SetBounds(16, 92, 70, 24)
  $nu = New-Object System.Windows.Forms.NumericUpDown; $nu.Minimum = 1; $nu.Maximum = 99; $nu.Value = 1; $nu.SetBounds(90, 89, 70, 28)
  $bp = New-Object System.Windows.Forms.Button; $bp.Text = 'Print'; $bp.DialogResult = 'OK'; $bp.SetBounds(178, 134, 84, 32)
  $bv = New-Object System.Windows.Forms.Button; $bv.Text = 'Preview'; $bv.DialogResult = 'Retry'; $bv.SetBounds(270, 134, 84, 32)
  $bc = New-Object System.Windows.Forms.Button; $bc.Text = 'Cancel'; $bc.DialogResult = 'Cancel'; $bc.SetBounds(362, 134, 84, 32)
  $f.Controls.AddRange(@($l1, $l2, $cb, $l3, $nu, $bp, $bv, $bc))
  $f.AcceptButton = $bp; $f.CancelButton = $bc
  $f.Add_Shown({ $f.Activate() })
  $r = $f.ShowDialog()
  $res = @{ Result = "$r"; Printer = [string]$cb.SelectedItem; Copies = [int]$nu.Value }
  $f.Dispose()
  return $res
}

while ($true) {
  try {
    foreach ($item in @(Get-ChildItem -LiteralPath $inbox -Filter *.pdf -File -ErrorAction SilentlyContinue | Sort-Object Name)) {
      $file = $item.FullName
      try { $s = [IO.File]::Open($file, 'Open', 'Read', 'None'); $s.Close() } catch { continue }
      $r = Show-PrintDialog $file
      if ($r.Result -eq 'OK' -and $r.Printer) {
        Set-Content -LiteralPath $lastFile -Value $r.Printer
        Start-Process -FilePath $sumatra -ArgumentList @('-print-to', ('"' + $r.Printer + '"'), '-print-settings', ('"' + $r.Copies + 'x"'), '-silent', ('"' + $file + '"')) -Wait
      } elseif ($r.Result -eq 'Retry') {
        Start-Process -FilePath $sumatra -ArgumentList @('-reuse-instance', ('"' + $file + '"')) -Wait
      }
      Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
    }
    Get-ChildItem -LiteralPath $inbox -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-2) } | Remove-Item -Force -ErrorAction SilentlyContinue
  } catch {}
  Start-Sleep -Seconds 1
}
'''


# ------------------------------------------------------------------ python helpers
def resource_path(rel):
    base = getattr(sys, '_MEIPASS', os.path.dirname(os.path.abspath(__file__)))
    return os.path.join(base, rel)


def sumatra_path():
    p = resource_path(os.path.join('vendor', 'SumatraPDF.exe'))
    return p if os.path.isfile(p) else ''


def _write(path, text, encoding):
    with open(path, 'w', encoding=encoding, newline='\r\n') as f:
        f.write(text)


def run_ps(script, extra_env=None, timeout=600):
    tmp = tempfile.mkdtemp(prefix='voyager_ps_')
    path = os.path.join(tmp, 'step.ps1')
    _write(path, script, 'utf-8-sig')
    try:
        r = subprocess.run(['powershell', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', path],
                           env=dict(os.environ, **(extra_env or {})), creationflags=NO_WINDOW,
                           capture_output=True, text=True, errors='replace', timeout=timeout)
        return r.returncode == 0, (r.stdout + r.stderr).strip()
    except Exception as e:
        return False, str(e)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def is_installed():
    try:
        winreg.OpenKey(HKLM, r'SYSTEM\CurrentControlSet\Control\Print\Printers' + '\\' + PRINTER_NAME, 0,
                       winreg.KEY_READ | VIEW64).Close()
        return True
    except OSError:
        return False


def service_state():
    try:
        r = subprocess.run(['schtasks', '/Query', '/TN', TASK_NAME, '/FO', 'CSV', '/NH'], creationflags=NO_WINDOW,
                           capture_output=True, text=True, errors='replace', timeout=20)
        if r.returncode != 0:
            return 'not installed'
        return r.stdout.strip().split('\n')[0].split('","')[-1].strip('"\r ') or '?'
    except Exception:
        return '?'


def status_text():
    if not is_installed():
        return 'Not installed'
    return f'Installed  |  Service: {service_state()}'


def install(make_default):
    os.makedirs(PROGRAM_DIR, exist_ok=True)
    os.makedirs(DATA_DIR, exist_ok=True)
    _write(os.path.join(PROGRAM_DIR, 'print_server.ps1'), PRINT_SERVER_PS1, 'utf-8-sig')
    _write(os.path.join(PROGRAM_DIR, 'print_session.ps1'), PRINT_SESSION_PS1, 'utf-8-sig')
    with open(os.path.join(PROGRAM_DIR, 'run_hidden.vbs'), 'w', encoding='ascii', newline='') as f:
        f.write(RUN_HIDDEN_VBS)
    with open(os.path.join(DATA_DIR, 'print.json'), 'w', encoding='utf-8') as f:
        json.dump({'make_default': bool(make_default)}, f)
    ok, out = run_ps(SETUP_PS1, {'VR_DIR': PROGRAM_DIR})
    if ok:
        cmd = (f'wscript.exe //B //Nologo "{os.path.join(PROGRAM_DIR, "run_hidden.vbs")}" '
               f'"{os.path.join(PROGRAM_DIR, "print_session.ps1")}"')
        with winreg.CreateKeyEx(HKLM, RUN_KEY, 0, winreg.KEY_WRITE | VIEW64) as k:
            winreg.SetValueEx(k, RUN_VALUE, 0, winreg.REG_SZ, cmd)
    return ok, out


def uninstall():
    ok, out = run_ps(REMOVE_PS1)
    try:
        with winreg.OpenKey(HKLM, RUN_KEY, 0, winreg.KEY_WRITE | VIEW64) as k:
            winreg.DeleteValue(k, RUN_VALUE)
    except OSError:
        pass
    for p in ('print_server.ps1', 'print_session.ps1', 'run_hidden.vbs'):
        try:
            os.remove(os.path.join(PROGRAM_DIR, p))
        except OSError:
            pass
    for p in (os.path.join(DATA_DIR, 'print.json'),):
        try:
            os.remove(p)
        except OSError:
            pass
    shutil.rmtree(os.path.join(DATA_DIR, 'Spool'), ignore_errors=True)
    return ok, out


def add_client_files(payload_dir):
    """Copy the client print agent into a client package. Returns False if SumatraPDF is missing."""
    s = sumatra_path()
    if not s:
        return False
    shutil.copy2(s, os.path.join(payload_dir, 'SumatraPDF.exe'))
    lic = resource_path(os.path.join('vendor', 'SumatraPDF_LICENSE.txt'))
    if os.path.isfile(lic):
        shutil.copy2(lic, os.path.join(payload_dir, 'SumatraPDF_LICENSE.txt'))
    _write(os.path.join(payload_dir, 'voyager_print_client.ps1'), CLIENT_AGENT_PS1, 'utf-8-sig')
    with open(os.path.join(payload_dir, 'run_hidden.vbs'), 'w', encoding='ascii', newline='') as f:
        f.write(RUN_HIDDEN_VBS)
    return True
