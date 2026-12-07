"""Voyager licensing for the RemoteApp Server Manager.

A company administrator signs in (Voyager portal email + password) from the server. The license server
binds this server (Windows MachineGuid) to the company's license and returns a document signed with
RSA-3072 / SHA-256 that states the license period and how long the app may work offline.

Everything here uses the Python standard library only (urllib, hashlib, ctypes for Windows DPAPI).
The local cache is DPAPI-encrypted (machine scope), and signature + machine + clock checks protect
the offline copy from being edited or copied to another server.
"""
import base64, ctypes, hashlib, hmac, json, math, os, re, socket, ssl, time, urllib.error, urllib.request
from ctypes import wintypes
from datetime import datetime, timezone
import tkinter as tk
from tkinter import ttk, messagebox
import winreg

APP_VERSION = '1.3.0'
DEFAULT_SERVER = 'https://vaccess.voyager.co.in'
CONFIG_DIR = os.path.join(os.environ.get('ProgramData', r'C:\ProgramData'), 'VoyagerRemoteApp')
LICENSE_FILE = os.path.join(CONFIG_DIR, 'license.dat')
RECHECK_SECONDS = 6 * 3600        # re-validate online this often while the app is open
CLOCK_TOLERANCE = 15 * 60         # allowed backwards clock drift before we suspect tampering
WARN_DAYS = 15                    # show a renewal warning this many days before expiry

# Optional: pin the license server's signing key(s). Put the keyId(s) returned by
# GET <server>/api/remoteapp/public-key here before building to refuse any other key.
PINNED_KEY_IDS = ()

_ENTROPY = b'Voyager.RemoteApp.License.v1'
_SHA256_DIGESTINFO = bytes.fromhex('3031300d060960864801650304020105000420')


class LicenseError(Exception):
    def __init__(self, message, code=''):
        super().__init__(message)
        self.code = code


class NetworkError(Exception):
    pass


# ---------------------------------------------------------------- machine identity / DPAPI
def machine_id():
    """Stable per-installation id derived from the Windows MachineGuid (never sent in clear)."""
    guid = ''
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\Microsoft\Cryptography', 0,
                            winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as k:
            guid = str(winreg.QueryValueEx(k, 'MachineGuid')[0])
    except OSError:
        guid = socket.gethostname()
    return hashlib.sha256(('voyager-remoteapp|' + guid.strip().lower()).encode()).hexdigest()


class _Blob(ctypes.Structure):
    _fields_ = [('cbData', wintypes.DWORD), ('pbData', ctypes.POINTER(ctypes.c_char))]


def _blob(data):
    buf = ctypes.create_string_buffer(data, len(data))
    return _Blob(len(data), ctypes.cast(buf, ctypes.POINTER(ctypes.c_char))), buf


def _dpapi(data, protect):
    crypt32, kernel32 = ctypes.windll.crypt32, ctypes.windll.kernel32
    src, _k1 = _blob(data)
    ent, _k2 = _blob(_ENTROPY)
    out = _Blob()
    flags = 0x1 | 0x4  # UI_FORBIDDEN | LOCAL_MACHINE
    fn = crypt32.CryptProtectData if protect else crypt32.CryptUnprotectData
    ok = fn(ctypes.byref(src), None, ctypes.byref(ent), None, None, flags, ctypes.byref(out))
    if not ok:
        raise OSError('DPAPI failed')
    try:
        return ctypes.string_at(out.pbData, out.cbData)
    finally:
        kernel32.LocalFree(out.pbData)


# ---------------------------------------------------------------- signature / time helpers
def _b64(s):
    return base64.b64decode(s + '=' * (-len(s) % 4))


def key_id_for(modulus_b64):
    return hashlib.sha256(_b64(modulus_b64)).hexdigest()[:16]


def rsa_verify(public_key, message, signature):
    """RSASSA-PKCS1-v1_5 with SHA-256 (matches .NET RSA.SignData(..., SHA256, Pkcs1))."""
    n = int.from_bytes(_b64(public_key['modulus']), 'big')
    e = int.from_bytes(_b64(public_key['exponent']), 'big')
    k = (n.bit_length() + 7) // 8
    if n.bit_length() < 2048 or len(signature) != k:
        return False
    em = pow(int.from_bytes(signature, 'big'), e, n).to_bytes(k, 'big')
    t = _SHA256_DIGESTINFO + hashlib.sha256(message).digest()
    expected = b'\x00\x01' + b'\xff' * (k - len(t) - 3) + b'\x00' + t
    return hmac.compare_digest(em, expected)


def parse_time(s):
    """ISO-8601 from .NET (up to 7 fractional digits, +00:00 or Z) -> aware datetime."""
    s = s.strip().replace('Z', '+00:00')
    s = re.sub(r'(\.\d{6})\d+', r'\1', s)
    dt = datetime.fromisoformat(s)
    return dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)


def fmt_date(dt):
    return dt.astimezone().strftime('%d %b %Y')


# ---------------------------------------------------------------- license state
class LicenseState:
    def __init__(self, ok, message, payload=None, online=False):
        self.ok, self.message, self.payload, self.online = ok, message, payload or {}, online

    @property
    def organization(self):
        return self.payload.get('organizationName', '')

    @property
    def plan(self):
        return self.payload.get('plan', '')

    @property
    def expires(self):
        v = self.payload.get('expiresAt')
        return parse_time(v) if v else None

    @property
    def valid_until(self):
        v = self.payload.get('validUntil')
        return parse_time(v) if v else None

    @property
    def days_left(self):
        exp = self.expires
        return None if exp is None else math.ceil((exp - datetime.now(timezone.utc)).total_seconds() / 86400)

    def summary(self):
        if not self.payload:
            return 'Not licensed'
        if not self.ok:
            return f'LICENSE INVALID - {self.message}'
        d = self.days_left
        if d is not None and d < 0:
            when = f'expired {fmt_date(self.expires)} (grace period)'
        else:
            when = f'valid until {fmt_date(self.expires)} ({d} days left)'
        mode = '' if self.online else '  [offline]'
        return f'Licensed to {self.organization} - {self.plan} - {when}{mode}'

    @property
    def warn(self):
        d = self.days_left
        return (not self.ok) or (not self.online) or (d is not None and d <= WARN_DAYS)


class LicenseManager:
    def __init__(self):
        self.machine = machine_id()
        self.data = self._load()
        self.state = LicenseState(False, 'This server is not activated yet.')
        self.last_online_check = 0.0

    # -- storage
    def _load(self):
        try:
            with open(LICENSE_FILE, 'rb') as f:
                return json.loads(_dpapi(f.read(), False).decode('utf-8'))
        except Exception:
            return {}

    def _save(self):
        os.makedirs(CONFIG_DIR, exist_ok=True)
        tmp = LICENSE_FILE + '.tmp'
        with open(tmp, 'wb') as f:
            f.write(_dpapi(json.dumps(self.data).encode('utf-8'), True))
        os.replace(tmp, LICENSE_FILE)

    def _clear(self, keep_server=True):
        server, email = self.data.get('server'), self.data.get('email')
        self.data = {'server': server, 'email': email} if keep_server else {}
        try:
            self._save()
        except Exception:
            pass

    @property
    def server(self):
        return self.data.get('server') or DEFAULT_SERVER

    @property
    def email(self):
        return self.data.get('email', '')

    def is_activated(self):
        return bool(self.data.get('activation_id') and self.data.get('secret'))

    # -- http
    def _post(self, server, path, body, timeout=20):
        url = server.rstrip('/') + path
        if not url.lower().startswith('https://') and not re.match(r'^http://(localhost|127\.0\.0\.1)[:/]', url, re.I):
            raise LicenseError('The license server address must start with https://', 'bad_server')
        req = urllib.request.Request(url, data=json.dumps(body).encode('utf-8'), method='POST',
                                     headers={'Content-Type': 'application/json',
                                              'User-Agent': f'VoyagerRemoteAppServerManager/{APP_VERSION}'})
        try:
            with urllib.request.urlopen(req, timeout=timeout, context=ssl.create_default_context()) as r:
                raw = r.read()
                return r.status, (json.loads(raw) if raw else {})
        except urllib.error.HTTPError as e:
            try:
                err = json.loads(e.read() or b'{}')
            except Exception:
                err = {}
            if e.code >= 500 or e.code == 429:
                raise NetworkError(f'License server error (HTTP {e.code}).')
            raise LicenseError(err.get('error') or f'License server refused the request (HTTP {e.code}).', err.get('code', ''))
        except (urllib.error.URLError, socket.timeout, TimeoutError, ConnectionError, ssl.SSLError) as e:
            raise NetworkError(f'Cannot reach the license server ({getattr(e, "reason", e)}).')

    # -- document verification
    def _accept_key(self, key):
        kid = key_id_for(key['modulus'])
        if PINNED_KEY_IDS and kid not in PINNED_KEY_IDS:
            raise LicenseError('The license server presented an unknown signing key.', 'bad_key')
        return kid

    def _verify(self, doc, key):
        if not rsa_verify(key, _b64(doc['payload']), _b64(doc['signature'])):
            raise LicenseError('The license file signature is invalid.', 'bad_signature')
        payload = json.loads(_b64(doc['payload']).decode('utf-8'))
        if payload.get('product') != 'RemoteAppServerManager':
            raise LicenseError('This license is not for the RemoteApp Server Manager.', 'bad_product')
        if payload.get('machine') != hashlib.sha256(self.machine.encode()).hexdigest():
            raise LicenseError('This license belongs to a different server. Sign in again to activate this server.', 'wrong_machine')
        if str(payload.get('activationId', '')).lower() != str(self.data.get('activation_id', '')).lower():
            raise LicenseError('License does not match this activation.', 'bad_activation')
        return payload

    def _store_document(self, doc, key):
        payload = self._verify(doc, key)
        issued = parse_time(payload['issuedAt']).timestamp()
        self.data['document'] = doc
        self.data['public_key'] = key
        self.data['last_seen'] = max(float(self.data.get('last_seen', 0)), issued, time.time())
        self._save()
        return payload

    # -- operations
    def activate(self, server, email, password, totp=''):
        server = (server or DEFAULT_SERVER).strip().rstrip('/')
        _, res = self._post(server, '/api/remoteapp/activate', {
            'email': email.strip(), 'password': password, 'totpCode': totp.strip() or None,
            'machineId': self.machine, 'hostname': socket.gethostname(), 'appVersion': APP_VERSION})
        key = res['publicKey']
        self._accept_key(key)
        self.data = {'server': server, 'email': email.strip(), 'activation_id': res['activationId'],
                     'secret': res['activationSecret'], 'last_seen': float(self.data.get('last_seen', 0))}
        payload = self._store_document(res['license'], key)
        self.last_online_check = time.time()
        self.state = self._state_from(payload, online=True)
        return self.state

    def refresh(self, timeout=15):
        """Validate online; fall back to the signed offline copy if the server can't be reached."""
        if not self.is_activated():
            self.state = LicenseState(False, 'This server is not activated yet.')
            return self.state
        try:
            _, res = self._post(self.server, '/api/remoteapp/validate', {
                'activationId': self.data['activation_id'], 'activationSecret': self.data['secret'],
                'machineId': self.machine, 'appVersion': APP_VERSION}, timeout=timeout)
            key = res['publicKey']
            old = self.data.get('public_key')
            if old and key_id_for(old['modulus']) != key_id_for(key['modulus']):
                self._accept_key(key)  # key rotation is only accepted from a live server answer
            payload = self._store_document(res['license'], key)
            self.last_online_check = time.time()
            self.state = self._state_from(payload, online=True)
            if not self.state.ok and 'deactivated' in (self.state.message or ''):
                self._clear()
        except NetworkError as e:
            self.state = self.evaluate_offline(str(e))
        except LicenseError as e:
            if e.code == 'activation_invalid':
                self._clear()
            self.state = LicenseState(False, str(e))
        except Exception as e:  # malformed answer - treat like offline
            self.state = self.evaluate_offline(f'Unexpected license server answer ({e}).')
        return self.state

    def evaluate_offline(self, reason=''):
        doc, key = self.data.get('document'), self.data.get('public_key')
        if not (doc and key):
            return LicenseState(False, reason or 'This server is not activated yet.')
        try:
            payload = self._verify(doc, key)
        except LicenseError as e:
            return LicenseState(False, str(e))
        now = time.time()
        if now + CLOCK_TOLERANCE < float(self.data.get('last_seen', 0)):
            return LicenseState(False, 'The system clock was set back. Correct the date/time and connect to the internet.', payload)
        if now > self.data.get('last_seen', 0):
            self.data['last_seen'] = now
            try:
                self._save()
            except Exception:
                pass
        if not payload.get('valid'):
            return LicenseState(False, payload.get('reason') or 'License is not valid.', payload)
        until = parse_time(payload['validUntil'])
        if datetime.now(timezone.utc) > until:
            return LicenseState(False, 'Offline period ended - connect this server to the internet to re-check the license.'
                                + (f'\n\n{reason}' if reason else ''), payload)
        state = LicenseState(True, reason, payload, online=False)
        return state

    def current(self):
        """Fast check used before each protected action (re-validates online when due)."""
        if self.is_activated() and time.time() - self.last_online_check > RECHECK_SECONDS:
            return self.refresh(timeout=10)
        if self.state.online and self.state.ok:
            exp_until = self.state.valid_until
            if exp_until and datetime.now(timezone.utc) > exp_until:
                return self.refresh(timeout=10)
            return self.state
        self.state = self.evaluate_offline(self.state.message if not self.state.ok else '') if self.is_activated() else self.state
        return self.state

    def deactivate(self):
        if self.is_activated():
            try:
                self._post(self.server, '/api/remoteapp/deactivate', {
                    'activationId': self.data['activation_id'], 'activationSecret': self.data['secret'],
                    'machineId': self.machine, 'appVersion': APP_VERSION}, timeout=10)
            except Exception:
                pass
        self._clear()
        self.state = LicenseState(False, 'This server has been deactivated.')

    # -- calls to the licensing server as this activated server (support, updates)
    def credentials(self):
        if not self.is_activated():
            raise LicenseError('This server is not activated. Open License... and sign in first.', 'not_activated')
        return {'activationId': self.data['activation_id'], 'activationSecret': self.data['secret'],
                'machineId': self.machine, 'appVersion': APP_VERSION}

    def call(self, path, extra=None, timeout=30):
        """POST to the licensing server with this server's activation credentials; returns the JSON answer."""
        body = self.credentials()
        body.update(extra or {})
        _, res = self._post(self.server, path, body, timeout=timeout)
        return res

    def download_update(self, dest, expected_sha256, progress=None, timeout=60):
        """Download the published Server Manager to ``dest`` and verify its SHA-256 (deletes it on mismatch)."""
        url = self.server.rstrip('/') + '/api/remoteapp/update/download'
        if not url.lower().startswith('https://') and not re.match(r'^http://(localhost|127\.0\.0\.1)[:/]', url, re.I):
            raise LicenseError('The license server address must start with https://', 'bad_server')
        req = urllib.request.Request(url, data=json.dumps(self.credentials()).encode('utf-8'), method='POST',
                                     headers={'Content-Type': 'application/json',
                                              'User-Agent': f'VoyagerRemoteAppServerManager/{APP_VERSION}'})
        h, tmp, done = hashlib.sha256(), dest + '.part', 0
        try:
            with urllib.request.urlopen(req, timeout=timeout, context=ssl.create_default_context()) as r, open(tmp, 'wb') as f:
                total = int(r.headers.get('Content-Length') or 0)
                while True:
                    chunk = r.read(1 << 16)
                    if not chunk:
                        break
                    f.write(chunk)
                    h.update(chunk)
                    done += len(chunk)
                    if progress and total:
                        progress(done * 100 // total)
        except urllib.error.HTTPError as e:
            try:
                err = json.loads(e.read() or b'{}')
            except Exception:
                err = {}
            raise LicenseError(err.get('error') or f'Download refused (HTTP {e.code}).', err.get('code', ''))
        except (urllib.error.URLError, socket.timeout, TimeoutError, ConnectionError, ssl.SSLError) as e:
            raise NetworkError(f'Cannot reach the license server ({getattr(e, "reason", e)}).')
        if not hmac.compare_digest(h.hexdigest(), (expected_sha256 or '').lower()):
            os.remove(tmp)
            raise LicenseError('The downloaded update failed its SHA-256 check and was deleted.', 'bad_checksum')
        with open(tmp, 'rb') as f:
            if f.read(2) != b'MZ':
                os.remove(tmp)
                raise LicenseError('The downloaded update is not a Windows program.', 'bad_file')
        os.replace(tmp, dest)
        return dest

    def _state_from(self, payload, online):
        if not payload.get('valid'):
            return LicenseState(False, payload.get('reason') or 'License is not valid.', payload, online)
        return LicenseState(True, '', payload, online)


# ---------------------------------------------------------------- dialogs
class SignInDialog:
    """Company administrator signs in with their Voyager portal email + password to activate this server."""

    def __init__(self, parent, manager, title, message=''):
        self.manager, self.result = manager, None
        self.win = w = tk.Toplevel(parent)
        w.title(title)
        w.resizable(False, False)
        w.transient(parent)
        w.protocol('WM_DELETE_WINDOW', self.cancel)
        f = ttk.Frame(w, padding=16)
        f.pack(fill='both', expand=True)
        ttk.Label(f, text='Activate this server', font=('Segoe UI', 14, 'bold')).grid(row=0, column=0, columnspan=2, sticky='w')
        ttk.Label(f, text='Sign in with your company administrator login from the Voyager portal.\n'
                          'This binds this server to your company license.', foreground='#555',
                  justify='left').grid(row=1, column=0, columnspan=2, sticky='w', pady=(2, 10))
        if message:
            ttk.Label(f, text=message, foreground='#b00020', wraplength=420, justify='left').grid(
                row=2, column=0, columnspan=2, sticky='w', pady=(0, 10))
        self.server = tk.StringVar(value=manager.server)
        self.email = tk.StringVar(value=manager.email)
        self.password = tk.StringVar()
        self.totp = tk.StringVar()
        rows = [('License server', self.server, ''), ('Email (login ID)', self.email, ''),
                ('Password', self.password, '*'), ('MFA code (if enabled)', self.totp, '')]
        entries = []
        for i, (label, var, show) in enumerate(rows, start=3):
            ttk.Label(f, text=label).grid(row=i, column=0, sticky='w', pady=3)
            e = ttk.Entry(f, textvariable=var, width=40, show=show)
            e.grid(row=i, column=1, sticky='w', pady=3, padx=(8, 0))
            entries.append(e)
        self.status = tk.StringVar()
        ttk.Label(f, textvariable=self.status, foreground='#245a24').grid(row=7, column=0, columnspan=2, sticky='w', pady=(6, 0))
        b = ttk.Frame(f)
        b.grid(row=8, column=0, columnspan=2, sticky='e', pady=(10, 0))
        self.ok_btn = ttk.Button(b, text='Sign in & Activate', command=self.submit)
        self.ok_btn.pack(side='left')
        ttk.Button(b, text='Cancel', command=self.cancel).pack(side='left', padx=(6, 0))
        w.bind('<Return>', lambda _e: self.submit())
        (entries[2] if self.email.get() else entries[1]).focus_set()
        w.update_idletasks()
        x = parent.winfo_screenwidth() // 2 - w.winfo_width() // 2
        y = parent.winfo_screenheight() // 2 - w.winfo_height() // 2
        w.geometry(f'+{max(x, 0)}+{max(y, 0)}')
        w.grab_set()
        w.lift()
        w.focus_force()
        parent.wait_window(w)

    def submit(self):
        if not self.email.get().strip() or not self.password.get():
            self.status.set('Enter your email and password.')
            return
        self.status.set('Contacting the license server...')
        self.ok_btn.state(['disabled'])
        self.win.config(cursor='watch')
        self.win.update()
        try:
            state = self.manager.activate(self.server.get(), self.email.get(), self.password.get(), self.totp.get())
        except (LicenseError, NetworkError) as e:
            self.status.set('')
            messagebox.showerror('Activation failed', str(e), parent=self.win)
            return
        finally:
            self.win.config(cursor='')
            self.ok_btn.state(['!disabled'])
        if not state.ok:
            messagebox.showerror('License not valid', state.message, parent=self.win)
            return
        self.result = state
        self.win.destroy()

    def cancel(self):
        self.result = None
        self.win.destroy()


def show_license_info(parent, manager, on_change):
    """License details window: re-check, switch account, or release this server's activation."""
    st = manager.current()
    w = tk.Toplevel(parent)
    w.title('Voyager License')
    w.resizable(False, False)
    w.transient(parent)
    f = ttk.Frame(w, padding=16)
    f.pack(fill='both', expand=True)
    p = st.payload
    rows = [('Status', 'Valid' if st.ok else 'NOT VALID'),
            ('Company', p.get('organizationName', '-')),
            ('License', p.get('plan', 'RDP License')),
            ('License key', p.get('maskedKey', '-')),
            ('Valid from', fmt_date(parse_time(p['startsAt'])) if p.get('startsAt') else '-'),
            ('Valid until', fmt_date(st.expires) + (f'  ({st.days_left} days left)' if st.days_left is not None else '') if st.expires else '-'),
            ('Servers allowed', str(p.get('serverLimit', '-'))),
            ('This server', p.get('hostname', socket.gethostname())),
            ('Activated by', manager.email or '-'),
            ('License server', manager.server),
            ('Last online check', 'just now' if st.online else ('offline - works until ' + fmt_date(st.valid_until) if st.valid_until and st.ok else 'not reachable')),
            ('App version', APP_VERSION)]
    for i, (k, v) in enumerate(rows):
        ttk.Label(f, text=k, foreground='#555').grid(row=i, column=0, sticky='w', pady=2)
        ttk.Label(f, text=v, foreground=('#b00020' if (k == 'Status' and not st.ok) else '#000')).grid(row=i, column=1, sticky='w', padx=(12, 0), pady=2)
    if st.message:
        ttk.Label(f, text=st.message, foreground='#b00020', wraplength=420, justify='left').grid(
            row=len(rows), column=0, columnspan=2, sticky='w', pady=(8, 0))
    b = ttk.Frame(f)
    b.grid(row=len(rows) + 1, column=0, columnspan=2, sticky='ew', pady=(12, 0))

    def recheck():
        w.config(cursor='watch'); w.update()
        s = manager.refresh()
        w.config(cursor='')
        on_change()
        messagebox.showinfo('License', s.summary() + (f'\n\n{s.message}' if s.message else ''), parent=w)
        w.destroy()

    def switch():
        w.destroy()
        SignInDialog(parent, manager, 'Voyager License - Sign in')
        on_change()

    def release():
        if not messagebox.askyesno('Deactivate', 'Release this server from your company license?\n\n'
                                   'Publishing and generating client installers will stop until an administrator signs in again.',
                                   parent=w):
            return
        manager.deactivate()
        w.destroy()
        on_change()

    ttk.Button(b, text='Check now', command=recheck).pack(side='left')
    ttk.Button(b, text='Sign in again', command=switch).pack(side='left', padx=6)
    ttk.Button(b, text='Deactivate this server', command=release).pack(side='left')
    ttk.Button(b, text='Close', command=w.destroy).pack(side='right')
    w.grab_set()
