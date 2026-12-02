"""Sign .rdp files so Windows shows a verified publisher instead of
"Caution: Unknown remote connection", and let client PCs trust that publisher.

Server side uses Windows' own rdpsign.exe (Windows Server / Windows 10-11 Pro) with a
self-signed certificate kept in Cert:\\LocalMachine\\My. The client installer imports the
public certificate and (with admin rights) adds its thumbprint to the
"trusted .rdp publishers" policy so no warning is shown at all.
"""
import os, subprocess
import voyager_printer as vp

CERT_SUBJECT_PREFIX = 'Voyager RemoteApp Publisher'
NO_WINDOW = 0x08000000

ENSURE_CERT_PS1 = r'''$ErrorActionPreference = 'Stop'
try {
  $thumb = $env:VR_THUMB
  $cert = $null
  if ($thumb) { $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $thumb -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } | Select-Object -First 1 }
  if (-not $cert) {
    $cert = New-SelfSignedCertificate -Subject ('CN=' + $env:VR_SUBJECT) -FriendlyName $env:VR_SUBJECT `
      -CertStoreLocation Cert:\LocalMachine\My -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 `
      -KeyUsage DigitalSignature, KeyEncipherment -Type SSLServerAuthentication -NotAfter (Get-Date).AddYears(15)
  }
  Export-Certificate -Cert $cert -FilePath $env:VR_CER -Type CERT | Out-Null
  $sha = New-Object System.Security.Cryptography.SHA256Managed
  $sha256 = ([BitConverter]::ToString($sha.ComputeHash($cert.RawData))) -replace '-', ''
  Write-Output ("THUMB=" + $cert.Thumbprint)
  Write-Output ("SHA256=" + $sha256)
  exit 0
} catch { Write-Output ("ERROR: " + $_.Exception.Message); exit 1 }
'''

# runs elevated on the client PC (optional - user may decline UAC)
CLIENT_TRUST_PS1 = r'''param([string]$Cer, [string]$Thumb)
$ErrorActionPreference = 'Stop'
try {
  Import-Certificate -FilePath $Cer -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
  Import-Certificate -FilePath $Cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
  $key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
  if (-not (Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
  $cur = (Get-ItemProperty -Path $key -Name TrustedCertThumbprints -ErrorAction SilentlyContinue).TrustedCertThumbprints
  $list = @("$cur" -split '[,;\s]+' | Where-Object { $_ })
  if ($list -notcontains $Thumb) { $list += $Thumb }
  Set-ItemProperty -Path $key -Name TrustedCertThumbprints -Value ($list -join ',') -Type String
  exit 0
} catch { exit 1 }
'''


def rdpsign_path():
    p = os.path.join(os.environ.get('SystemRoot', r'C:\Windows'), 'System32', 'rdpsign.exe')
    return p if os.path.isfile(p) else ''


def ensure_certificate(thumb, subject, cer_out):
    """Create (once) or reuse the signing certificate; export public part to cer_out.
    Returns (sha1_thumbprint, sha256_thumbprint, error)."""
    ok, out = vp.run_ps(ENSURE_CERT_PS1, {'VR_THUMB': thumb or '', 'VR_SUBJECT': subject, 'VR_CER': cer_out}, timeout=120)
    vals = dict(line.split('=', 1) for line in out.splitlines() if '=' in line and line[:6] in ('THUMB=', 'SHA256'))
    if not ok or 'THUMB' not in vals:
        return '', '', out or 'certificate could not be created'
    return vals['THUMB'].strip(), vals.get('SHA256', '').strip(), ''


def sign_files(sha256, files):
    """Sign .rdp files in place with rdpsign.exe. Returns error text or ''."""
    tool = rdpsign_path()
    if not tool:
        return 'rdpsign.exe is not available on this Windows edition'
    errors = []
    for f in files:
        try:
            r = subprocess.run([tool, '/sha256', sha256, f], creationflags=NO_WINDOW, capture_output=True,
                               text=True, errors='replace', timeout=60)
            if r.returncode != 0:
                errors.append(f'{os.path.basename(f)}: {(r.stdout + r.stderr).strip()}')
        except Exception as e:
            errors.append(f'{os.path.basename(f)}: {e}')
    return '\n'.join(errors)


def is_signed(path):
    try:
        with open(path, encoding='utf-16') as fh:
            return any(line.startswith('signature:s:') for line in fh)
    except Exception:
        return False
