"""Small helpers shared by the Server Manager modules: run PowerShell / programs without a console window.

User-supplied values are never pasted into PowerShell source: they are passed as environment variables
(``$env:V_NAME``) so names or passwords containing quotes cannot inject commands.
"""
import json, os, subprocess

NO_WINDOW = 0x08000000
PROGRAM_DATA = os.environ.get('ProgramData', r'C:\ProgramData')
DATA_DIR = os.path.join(PROGRAM_DATA, 'VoyagerRemoteApp')
INSTALL_DIR = os.path.join(os.environ.get('ProgramFiles', r'C:\Program Files'), 'VoyagerRemoteApp')
_PS_PRELUDE = "$ErrorActionPreference='Stop';[Console]::OutputEncoding=[Text.Encoding]::UTF8;$ProgressPreference='SilentlyContinue';"


class CommandError(Exception):
    pass


def run(args, timeout=120, check=False):
    """Run a program (argument list, no shell). Returns (exit code, combined output)."""
    try:
        p = subprocess.run(args, capture_output=True, timeout=timeout, creationflags=NO_WINDOW)
    except FileNotFoundError:
        raise CommandError(f'{args[0]} was not found on this server.')
    except subprocess.TimeoutExpired:
        raise CommandError(f'{os.path.basename(args[0])} did not finish within {timeout} seconds.')
    out = _decode(p.stdout) + _decode(p.stderr)
    if check and p.returncode != 0:
        raise CommandError(out.strip() or f'{args[0]} failed (exit code {p.returncode}).')
    return p.returncode, out


def ps(script, env=None, timeout=180):
    """Run a PowerShell script; values in ``env`` are readable as $env:NAME. Raises CommandError on failure."""
    full_env = dict(os.environ)
    for k, v in (env or {}).items():
        full_env[k] = '' if v is None else str(v)
    try:
        p = subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                            '-Command', _PS_PRELUDE + script],
                           capture_output=True, timeout=timeout, creationflags=NO_WINDOW, env=full_env)
    except subprocess.TimeoutExpired:
        raise CommandError(f'PowerShell did not finish within {timeout} seconds.')
    out, err = _decode(p.stdout), _decode(p.stderr)
    if p.returncode != 0:
        raise CommandError(_clean_ps_error(err) or out.strip() or f'PowerShell failed (exit code {p.returncode}).')
    return out


def ps_json(script, env=None, timeout=180):
    """Run a script whose last statement outputs JSON (use ConvertTo-Json -InputObject @(...) for lists)."""
    out = ps(script, env, timeout).strip()
    if not out:
        return None
    try:
        return json.loads(out)
    except ValueError:
        # anything printed before the JSON (warnings) is ignored
        start = min([i for i in (out.find('['), out.find('{')) if i >= 0], default=-1)
        if start < 0:
            raise CommandError(f'Unexpected PowerShell output: {out[:300]}')
        return json.loads(out[start:])


def _decode(b):
    if not b:
        return ''
    for enc in ('utf-8', 'mbcs'):
        try:
            return b.decode(enc)
        except (UnicodeDecodeError, LookupError):
            continue
    return b.decode('latin-1', 'replace')


def _clean_ps_error(err):
    lines = [l.strip() for l in err.splitlines() if l.strip()]
    keep = [l for l in lines if not l.startswith(('At line:', '+ ', 'CategoryInfo', 'FullyQualifiedErrorId', '+'))]
    return ' '.join(keep)[:600]
