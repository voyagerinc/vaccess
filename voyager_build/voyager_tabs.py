"""Server Manager tabs: Remote Desktop, Users & Sessions, Server Policy, Security, Web Access (HTML5), Support & Updates.

Each tab gets the main App, which provides: root, status, cfg, apps, lm (license manager), require_license(),
run_bg(work, done, busy), progress(text), save(), and the repair helpers used by support fixes.
"""
import os, secrets, string, webbrowser
import tkinter as tk
from tkinter import ttk, messagebox, simpledialog
import voyager_sys as vsys
import voyager_users as vu
import voyager_policy as vpol
import voyager_security as vsec
import voyager_webaccess as vweb
import voyager_rdp as vrdp
import voyager_support as vsup
import voyager_license as vl

MUTED = '#555'
OK = '#245a24'
BAD = '#b00020'


def random_password(n=14):
    alphabet = string.ascii_letters + string.digits
    while True:
        pw = ''.join(secrets.choice(alphabet) for _ in range(n - 2)) + secrets.choice('!@#$%*-+') + secrets.choice(string.digits)
        if any(c.islower() for c in pw) and any(c.isupper() for c in pw):
            return pw


def tree(parent, cols, height=8):
    frame = ttk.Frame(parent)
    t = ttk.Treeview(frame, columns=[c[0] for c in cols], show='headings', height=height, selectmode='browse')
    for key, title, width in cols:
        t.heading(key, text=title)
        t.column(key, width=width, anchor='w')
    sb = ttk.Scrollbar(frame, orient='vertical', command=t.yview)
    t.configure(yscrollcommand=sb.set)
    t.pack(side='left', fill='both', expand=True)
    sb.pack(side='right', fill='y')
    return frame, t


def entry(parent, label, var, row, col=0, width=12, hint=''):
    ttk.Label(parent, text=label).grid(row=row, column=col, sticky='w', padx=4, pady=3)
    e = ttk.Entry(parent, textvariable=var, width=width)
    e.grid(row=row, column=col + 1, sticky='w', padx=4, pady=3)
    if hint:
        ttk.Label(parent, text=hint, foreground=MUTED).grid(row=row, column=col + 2, sticky='w', padx=4)
    return e


# ====================================================================== Users & Sessions
class UsersTab:
    def __init__(self, nb, app):
        self.app = app
        page = ttk.Frame(nb, padding=8)
        nb.add(page, text='Users & Sessions')
        ttk.Label(page, text='Windows accounts on this server. Users sign in with these to the program icons, the web portal and the desktop.',
                  foreground=MUTED).pack(anchor='w')

        top = ttk.Frame(page)
        top.pack(fill='both', expand=True, pady=(6, 0))
        left = ttk.LabelFrame(top, text='Users', padding=6)
        left.pack(side='left', fill='both', expand=True)
        f, self.users = tree(left, [('name', 'User name', 120), ('full', 'Full name', 150), ('enabled', 'Enabled', 60),
                                    ('rdp', 'Remote Desktop', 100), ('admin', 'Admin', 50), ('last', 'Last sign-in', 120)], 9)
        f.pack(fill='both', expand=True)
        btns = ttk.Frame(left)
        btns.pack(fill='x', pady=(6, 0))
        for text, cmd in (('Refresh', self.refresh), ('Reset password...', self.reset_password), ('Enable / Disable', self.toggle_enabled),
                          ('Allow / Deny Remote Desktop', self.toggle_rdp), ('Working hours...', self.working_hours), ('Delete', self.delete)):
            ttk.Button(btns, text=text, command=cmd).pack(side='left', padx=(0, 6))

        new = ttk.LabelFrame(top, text='New user', padding=8)
        new.pack(side='left', fill='y', padx=(8, 0))
        self.n_name, self.n_full, self.n_pw = tk.StringVar(), tk.StringVar(), tk.StringVar()
        self.n_rdp, self.n_change = tk.BooleanVar(value=True), tk.BooleanVar(value=False)
        entry(new, 'User name', self.n_name, 0, width=22)
        entry(new, 'Full name', self.n_full, 1, width=22)
        entry(new, 'Password', self.n_pw, 2, width=22)
        ttk.Button(new, text='Generate', command=lambda: self.n_pw.set(random_password())).grid(row=3, column=1, sticky='w', padx=4)
        ttk.Checkbutton(new, text='Allow Remote Desktop / RemoteApp', variable=self.n_rdp).grid(row=4, column=0, columnspan=2, sticky='w')
        ttk.Checkbutton(new, text='Must change password at first sign-in', variable=self.n_change).grid(row=5, column=0, columnspan=2, sticky='w')
        ttk.Button(new, text='Create user', command=self.create).grid(row=6, column=0, columnspan=2, sticky='ew', pady=(8, 0))
        self.force_logoff = tk.BooleanVar(value=False)
        ttk.Checkbutton(new, text='Log users off when their working hours end', variable=self.force_logoff,
                        command=self.apply_force_logoff).grid(row=7, column=0, columnspan=2, sticky='w', pady=(12, 0))

        ses = ttk.LabelFrame(page, text='Connected sessions', padding=6)
        ses.pack(fill='both', expand=True, pady=(8, 0))
        f, self.sessions = tree(ses, [('id', 'ID', 50), ('user', 'User', 160), ('state', 'State', 100), ('session', 'Session', 140)], 5)
        f.pack(fill='both', expand=True)
        sb = ttk.Frame(ses)
        sb.pack(fill='x', pady=(6, 0))
        for text, cmd in (('Refresh', self.refresh_sessions), ('Send message...', self.message), ('Disconnect', self.disconnect), ('Log off', self.logoff)):
            ttk.Button(sb, text=text, command=cmd).pack(side='left', padx=(0, 6))
        self.loaded = False
        page.bind('<Visibility>', lambda _e: self._first_load())

    def _first_load(self):
        if not self.loaded:
            self.loaded = True
            self.refresh()
            self.refresh_sessions()

    def selected(self):
        sel = self.users.selection()
        if not sel:
            messagebox.showinfo('Users', 'Select a user first.')
            return None
        return self.users.item(sel[0], 'values')

    def refresh(self):
        def done(rows):
            self.users.delete(*self.users.get_children())
            for u in rows:
                self.users.insert('', 'end', iid=u['Name'], values=(u['Name'], u.get('FullName') or '', 'Yes' if u.get('Enabled') else 'No',
                                                                   'Allowed' if u.get('Rdp') or u.get('Admin') else 'No',
                                                                   'Yes' if u.get('Admin') else '', u.get('LastLogon') or ''))
            self.app.status.set(f'{len(rows)} user accounts.')
        self.app.run_bg(vu.list_users, done, 'Reading user accounts...')

    def create(self):
        if not self.app.require_license():
            return
        name, pw = self.n_name.get().strip(), self.n_pw.get()
        if not vu.valid_name(name):
            messagebox.showwarning('New user', 'User name: 1-20 letters, digits, dot, dash or underscore (no spaces).')
            return

        def done(_):
            messagebox.showinfo('User created', f'User: {name}\nPassword: {pw}\n\nGive these to the user. '
                                f'{"They can sign in to the programs and the web portal now." if self.n_rdp.get() else ""}')
            self.n_name.set(''); self.n_full.set(''); self.n_pw.set('')
            self.refresh()
        self.app.run_bg(lambda: vu.create_user(name, self.n_full.get().strip(), pw, self.n_rdp.get(), self.n_change.get()),
                        done, f'Creating {name}...')

    def reset_password(self):
        row = self.selected()
        if not row or not self.app.require_license():
            return
        pw = simpledialog.askstring('Reset password', f'New password for {row[0]} (blank = generate):', parent=self.app.root)
        if pw is None:
            return
        pw = pw or random_password()
        self.app.run_bg(lambda: vu.set_password(row[0], pw),
                        lambda _: messagebox.showinfo('Password reset', f'User: {row[0]}\nNew password: {pw}'), 'Resetting password...')

    def toggle_enabled(self):
        row = self.selected()
        if not row or not self.app.require_license():
            return
        if row[0].lower() == os.environ.get('USERNAME', '').lower():
            messagebox.showwarning('Users', 'You cannot disable the account you are signed in with.')
            return
        self.app.run_bg(lambda: vu.set_enabled(row[0], row[2] != 'Yes'), lambda _: self.refresh(), 'Updating user...')

    def toggle_rdp(self):
        row = self.selected()
        if not row or not self.app.require_license():
            return
        if row[4] == 'Yes':
            messagebox.showinfo('Users', 'Administrators can always use Remote Desktop.')
            return
        self.app.run_bg(lambda: vu.set_rdp(row[0], row[3] != 'Allowed'), lambda _: self.refresh(), 'Updating Remote Desktop access...')

    def delete(self):
        row = self.selected()
        if not row or not self.app.require_license():
            return
        if row[0].lower() == os.environ.get('USERNAME', '').lower() or row[4] == 'Yes':
            messagebox.showwarning('Users', 'Administrator accounts are not deleted from here.')
            return
        if messagebox.askyesno('Delete user', f'Delete the Windows account "{row[0]}"? Their profile files stay on disk.'):
            self.app.run_bg(lambda: vu.delete_user(row[0]), lambda _: self.refresh(), 'Deleting user...')

    def working_hours(self):
        row = self.selected()
        if not row or not self.app.require_license():
            return
        WorkingHoursDialog(self.app, row[0])

    def apply_force_logoff(self):
        if not self.app.require_license():
            self.force_logoff.set(not self.force_logoff.get())
            return
        on = self.force_logoff.get()
        self.app.run_bg(lambda: vu.set_force_logoff(on), lambda _: self.app.status.set(
            'Users are logged off when their hours end.' if on else 'Users are no longer logged off at the end of their hours.'), 'Saving...')

    # sessions
    def refresh_sessions(self):
        def done(rows):
            self.sessions.delete(*self.sessions.get_children())
            for s in rows:
                self.sessions.insert('', 'end', iid=str(s['id']), values=(s['id'], s['user'], s['state'], s['session']))
        self.app.run_bg(vu.list_sessions, done, 'Reading sessions...')

    def _session(self):
        sel = self.sessions.selection()
        if not sel:
            messagebox.showinfo('Sessions', 'Select a session first.')
            return None
        return self.sessions.item(sel[0], 'values')

    def message(self):
        s = self._session()
        if s:
            text = simpledialog.askstring('Message', f'Message to {s[1]}:', parent=self.app.root)
            if text:
                self.app.run_bg(lambda: vu.message_session(s[0], text), lambda _: self.app.status.set('Message sent.'), 'Sending...')

    def disconnect(self):
        s = self._session()
        if s and messagebox.askyesno('Disconnect', f'Disconnect {s[1]}? Their programs keep running.'):
            self.app.run_bg(lambda: vu.disconnect_session(s[0]), lambda _: self.refresh_sessions(), 'Disconnecting...')

    def logoff(self):
        s = self._session()
        if s and messagebox.askyesno('Log off', f'Log off {s[1]}? Unsaved work in their programs is lost.'):
            self.app.run_bg(lambda: vu.logoff_session(s[0]), lambda _: self.refresh_sessions(), 'Logging off...')


class WorkingHoursDialog:
    def __init__(self, app, name):
        self.app, self.name = app, name
        w = self.w = tk.Toplevel(app.root)
        w.title(f'Working hours - {name}')
        w.transient(app.root)
        w.grab_set()
        f = ttk.Frame(w, padding=14)
        f.pack(fill='both', expand=True)
        ttk.Label(f, text=f'When may {name} sign in?').grid(row=0, column=0, columnspan=7, sticky='w')
        self.any = tk.BooleanVar(value=False)
        ttk.Checkbutton(f, text='Any time (no restriction)', variable=self.any).grid(row=1, column=0, columnspan=7, sticky='w', pady=4)
        self.days = {}
        for i, (d, label) in enumerate(zip(vu.DAYS, ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'])):
            v = tk.BooleanVar(value=i < 5)
            self.days[d] = v
            ttk.Checkbutton(f, text=label, variable=v).grid(row=2, column=i, sticky='w')
        self.start, self.end = tk.IntVar(value=8), tk.IntVar(value=19)
        ttk.Label(f, text='From').grid(row=3, column=0, sticky='w', pady=6)
        ttk.Spinbox(f, from_=0, to=23, textvariable=self.start, width=4).grid(row=3, column=1, sticky='w')
        ttk.Label(f, text='to').grid(row=3, column=2, sticky='w')
        ttk.Spinbox(f, from_=1, to=24, textvariable=self.end, width=4).grid(row=3, column=3, sticky='w')
        ttk.Label(f, text='(hours, server time)', foreground=MUTED).grid(row=3, column=4, columnspan=3, sticky='w')
        ttk.Button(f, text='Save', command=self.save).grid(row=4, column=0, columnspan=3, sticky='ew', pady=(10, 0))
        ttk.Button(f, text='Cancel', command=w.destroy).grid(row=4, column=3, columnspan=3, sticky='ew', pady=(10, 0))

    def save(self):
        days = () if self.any.get() else tuple(d for d, v in self.days.items() if v.get())
        try:
            start, end = int(self.start.get()), int(self.end.get())
            vu.logon_hours_arg(days, start, end)
        except (vsys.CommandError, ValueError, tk.TclError) as e:
            messagebox.showwarning('Working hours', str(e), parent=self.w)
            return
        name = self.name
        self.w.destroy()
        self.app.run_bg(lambda: vu.set_logon_hours(name, days, start, end),
                        lambda _: self.app.status.set(f'Working hours saved for {name}.'), 'Saving working hours...')


# ====================================================================== Server Policy
class RemoteDesktopTab:
    """Turn RDP on/off, single or multiple sessions (Local Group Policy) and the way to browser (HTML5) access."""

    def __init__(self, nb, app):
        self.app = app
        page = ttk.Frame(nb, padding=10)
        nb.add(page, text='Remote Desktop')
        ttk.Label(page, text='Turn Remote Desktop on, choose how sessions work, and let users connect from a web browser.',
                  foreground=MUTED).pack(anchor='w')

        # --- 1. Remote Desktop on/off
        on = ttk.LabelFrame(page, text='1. Remote Desktop (RDP)', padding=10)
        on.pack(fill='x', pady=(8, 0))
        self.rdp_state = tk.StringVar(value='Checking...')
        self.rdp_label = ttk.Label(on, textvariable=self.rdp_state, font=('Segoe UI', 11, 'bold'))
        self.rdp_label.grid(row=0, column=0, columnspan=4, sticky='w')
        self.rdp_detail = tk.StringVar()
        ttk.Label(on, textvariable=self.rdp_detail, foreground=MUTED, justify='left').grid(row=1, column=0, columnspan=4, sticky='w', pady=(2, 6))
        btns = ttk.Frame(on)
        btns.grid(row=2, column=0, columnspan=4, sticky='w')
        ttk.Button(btns, text='Enable Remote Desktop', command=self.enable).pack(side='left')
        ttk.Button(btns, text='Disable Remote Desktop', command=self.disable).pack(side='left', padx=6)
        ttk.Button(btns, text='Refresh', command=self.refresh).pack(side='left')
        ttk.Label(on, text='Enabling also starts the Remote Desktop service and opens the RDP port in Windows Firewall. '
                  'Users need "Remote Desktop" ticked on the Users & Sessions tab.', foreground=MUTED, wraplength=900
                  ).grid(row=3, column=0, columnspan=4, sticky='w', pady=(6, 0))

        # --- 2. Single or multiple sessions (Group Policy)
        ses = ttk.LabelFrame(page, text='2. Sessions per user (Local Group Policy)', padding=10)
        ses.pack(fill='x', pady=(8, 0))
        self.mode = tk.StringVar(value=vrdp.SINGLE)
        ttk.Radiobutton(ses, text='Single session - a user who connects again goes back to the same session (recommended)',
                        variable=self.mode, value=vrdp.SINGLE).grid(row=0, column=0, columnspan=3, sticky='w')
        ttk.Radiobutton(ses, text='Multiple sessions - every connection opens a new, separate session for the same user',
                        variable=self.mode, value=vrdp.MULTI).grid(row=1, column=0, columnspan=3, sticky='w')
        ttk.Button(ses, text='Apply session mode', command=self.apply_mode).grid(row=2, column=0, sticky='w', pady=(6, 0))
        self.mode_note = tk.StringVar()
        ttk.Label(ses, textvariable=self.mode_note, foreground=MUTED, wraplength=900, justify='left').grid(row=3, column=0, columnspan=3, sticky='w', pady=(6, 0))
        ttk.Label(ses, text='Saved as "Restrict Remote Desktop Services users to a single Remote Desktop Services session" in '
                  + vrdp.GPO_PATH_HINT + '.', foreground=MUTED, wraplength=900).grid(row=4, column=0, columnspan=3, sticky='w', pady=(4, 0))
        self.capacity = tk.StringVar()
        ttk.Label(ses, textvariable=self.capacity, wraplength=900, justify='left').grid(row=5, column=0, columnspan=3, sticky='w', pady=(8, 0))
        self.rdsh_btn = ttk.Button(ses, text='Install Remote Desktop Session Host role (many users)', command=self.install_rdsh)
        self.rdsh_btn.grid(row=6, column=0, sticky='w', pady=(4, 0))
        self.rdsh_btn.grid_remove()

        # --- 3. Browser access
        web = ttk.LabelFrame(page, text='3. Browser access (HTML5) - Remote Desktop in Chrome, Edge, Safari, phones and tablets', padding=10)
        web.pack(fill='x', pady=(8, 0))
        self.web_state = tk.StringVar()
        ttk.Label(web, textvariable=self.web_state, justify='left').grid(row=0, column=0, columnspan=3, sticky='w')
        wb = ttk.Frame(web)
        wb.grid(row=1, column=0, columnspan=3, sticky='w', pady=(6, 0))
        ttk.Button(wb, text='Set up browser access...', command=self.open_web).pack(side='left')
        ttk.Button(wb, text='Open in browser', command=lambda: webbrowser.open('https://localhost/voyager/')).pack(side='left', padx=6)
        ttk.Label(web, text='Users sign in with their Windows user and click "Full desktop" (or a published program). Nothing to install on their device.',
                  foreground=MUTED, wraplength=900).grid(row=2, column=0, columnspan=3, sticky='w', pady=(6, 0))

        self.loaded = False
        page.bind('<Visibility>', lambda _e: self._first_load())

    def _first_load(self):
        if not self.loaded:
            self.loaded = True
            self.refresh()

    def refresh(self):
        self.app.run_bg(vrdp.status, self.show, 'Reading Remote Desktop settings...', quiet_errors=True)

    def show(self, st):
        if not st:
            return
        if st['enabled']:
            self.rdp_state.set('Remote Desktop is ON')
            self.rdp_label.configure(foreground=OK)
        else:
            self.rdp_state.set('Remote Desktop is OFF - nobody can connect')
            self.rdp_label.configure(foreground=BAD)
        detail = (f"Service: {st['service']} ({st['start_mode'] or '-'})     Port: {st['port']}     "
                  f"Firewall: {'open' if st['firewall_open'] else 'closed'}     "
                  f"Network Level Authentication: {'on' if st['nla'] else 'off'}")
        if st['os']:
            detail += f"\n{st['os']}"
        if st['deny_from_other_policy']:
            detail += '\nA domain Group Policy turns Remote Desktop off - it overrides this server.'
        self.rdp_detail.set(detail)

        self.mode.set(vrdp.SINGLE if st['single'] else vrdp.MULTI)
        note = f"Now: {'single session per user' if st['single'] else 'multiple sessions per user'}."
        if st['single_from_other_policy']:
            note += ' (Set by a domain Group Policy, which overrides the choice here.)'
        self.mode_note.set(note)
        self.capacity.set(vrdp.capacity_text(st))
        if st['server'] and st['rdsh'] is False:
            self.rdsh_btn.grid()
        else:
            self.rdsh_btn.grid_remove()

        w = vweb.status()
        if w['gateway'] and w['portal']:
            self.web_state.set(f"Browser access is ready: {vweb.portal_url(self.app.address.get().strip())}")
        elif w['gateway']:
            self.web_state.set('The HTML5 gateway is installed - click "Set up browser access" and then "Update portal".')
        else:
            self.web_state.set('Browser access is not installed yet.')
        self.app.update_server_status()

    def enable(self):
        if not self.app.require_license():
            return
        self.app.run_bg(vrdp.enable_rdp, lambda st: (self.show(st), self.app.status.set('Remote Desktop is on.')),
                        'Turning Remote Desktop on...')

    def disable(self):
        if not self.app.require_license():
            return
        if not messagebox.askyesno('Disable Remote Desktop',
                                   'Turn Remote Desktop OFF?\n\nNobody can connect any more - including published programs, '
                                   'the client installer and browser access. People already connected stay connected until they sign out.\n\n'
                                   'If you are connected to this server by Remote Desktop yourself, you will not be able to reconnect.'):
            return
        self.app.run_bg(vrdp.disable_rdp, lambda st: (self.show(st), self.app.status.set('Remote Desktop is off.')),
                        'Turning Remote Desktop off...')

    def apply_mode(self):
        if not self.app.require_license():
            return
        mode = self.mode.get()
        label = 'single session per user' if mode == vrdp.SINGLE else 'multiple sessions per user'
        self.app.run_bg(lambda: vrdp.set_session_mode(mode), lambda st: (
            self.show(st), self.app.status.set(f'Session mode: {label} (Local Group Policy). Applies to new sign-ins.')),
            'Updating Group Policy...')

    def install_rdsh(self):
        if not self.app.require_license():
            return
        if not messagebox.askyesno('Remote Desktop Session Host',
                                   'Install the Remote Desktop Session Host role?\n\nIt lets many users work on this server at the same time. '
                                   'Windows asks for a restart afterwards. After a 120-day grace period Windows needs Remote Desktop '
                                   'client access licences (RDS CALs) from Microsoft.'):
            return

        def done(restart):
            self.refresh()
            messagebox.showinfo('Remote Desktop Session Host', 'The role is installed.' +
                                ('\n\nRestart the server to finish.' if restart else ''))
        self.app.run_bg(lambda: vrdp.install_session_host(self.app.progress), done, 'Installing Remote Desktop Session Host...')

    def open_web(self):
        web_tab = getattr(self.app, 'web_tab', None)
        if web_tab is not None:
            self.app.nb.select(web_tab.page)


class PolicyTab:
    def __init__(self, nb, app):
        self.app = app
        page = ttk.Frame(nb, padding=8)
        nb.add(page, text='Server Policy')
        ttk.Label(page, text='Remote Desktop rules for every session on this server. Empty number = not configured (Windows default).',
                  foreground=MUTED).pack(anchor='w')
        grid = ttk.Frame(page)
        grid.pack(fill='both', expand=True, pady=(6, 0))
        self.vars = {}
        for i, (title, names) in enumerate(vpol.GROUPS):
            box = ttk.LabelFrame(grid, text=title, padding=8)
            box.grid(row=i // 2 if i < 4 else 2, column=i % 2 if i < 4 else 1, sticky='nsew', padx=4, pady=4)
            for r, name in enumerate(names):
                _, label, kind, _, _ = vpol.BY_NAME[name]
                if kind == 'bool':
                    v = tk.BooleanVar()
                    ttk.Checkbutton(box, text=label, variable=v).grid(row=r, column=0, columnspan=2, sticky='w')
                else:
                    v = tk.StringVar()
                    ttk.Entry(box, textvariable=v, width=8).grid(row=r, column=0, sticky='w', pady=2)
                    ttk.Label(box, text=label).grid(row=r, column=1, sticky='w', padx=6)
                self.vars[name] = v
        grid.columnconfigure(0, weight=1)
        grid.columnconfigure(1, weight=1)

        lock = ttk.LabelFrame(grid, text='Session lockdown (users who are not administrators)', padding=8)
        lock.grid(row=2, column=0, sticky='nsew', padx=4, pady=4)
        self.lock_vars = {}
        for r, (key, label, _) in enumerate(vpol.LOCKDOWN):
            v = tk.BooleanVar()
            ttk.Checkbutton(lock, text=label, variable=v).grid(row=r, column=0, sticky='w')
            self.lock_vars[key] = v
        ttk.Button(lock, text='Apply lockdown', command=self.apply_lockdown).grid(row=len(vpol.LOCKDOWN), column=0, sticky='w', pady=(6, 0))
        ttk.Label(lock, text='Takes effect at the users\' next sign-in. Administrators are not affected.',
                  foreground=MUTED).grid(row=len(vpol.LOCKDOWN) + 1, column=0, sticky='w')

        btns = ttk.Frame(page)
        btns.pack(fill='x', pady=(6, 0))
        ttk.Button(btns, text='Apply to server', command=self.apply).pack(side='left')
        ttk.Button(btns, text='Recommended settings', command=self.recommended).pack(side='left', padx=6)
        ttk.Button(btns, text='Reload', command=self.load).pack(side='left')
        self.load()

    def load(self):
        cur = vpol.read_policies()
        for name, v in self.vars.items():
            val = cur.get(name)
            if isinstance(v, tk.BooleanVar):
                v.set(bool(val))
            else:
                v.set('' if val is None else str(val))
        locked = vpol.read_lockdown()
        for key, v in self.lock_vars.items():
            v.set(key in locked)

    def recommended(self):
        for name, val in vpol.RECOMMENDED.items():
            v = self.vars[name]
            v.set(val if isinstance(v, tk.BooleanVar) else str(val))
        self.app.status.set('Recommended values filled in - click "Apply to server".')

    def apply(self):
        if not self.app.require_license():
            return
        values = {}
        for name, v in self.vars.items():
            raw = v.get()
            if isinstance(v, tk.BooleanVar):
                values[name] = raw
            elif str(raw).strip() == '':
                values[name] = None
            elif not str(raw).strip().isdigit():
                messagebox.showwarning('Server policy', f'"{vpol.BY_NAME[name][1]}" must be a whole number (or empty).')
                return
            else:
                values[name] = int(str(raw).strip())
        if values.get('fDisableCdm') and self.app.cfg.get('vup_default') is not None:
            if not messagebox.askyesno('Server policy', 'Blocking drive redirection also stops the Voyager Universal Printer. Continue?'):
                return
        try:
            vpol.apply_policies(values)
        except PermissionError:
            messagebox.showerror('Administrator required', 'Run this program as Administrator.')
            return
        except ValueError as e:
            messagebox.showwarning('Server policy', str(e))
            return
        self.app.update_server_status()
        self.app.status.set('Server policy applied. New and reconnecting sessions use it.')
        messagebox.showinfo('Server policy', 'Applied. Sessions that are already connected pick up the new rules when they reconnect.')

    def apply_lockdown(self):
        if not self.app.require_license():
            return
        selected = {k for k, v in self.lock_vars.items() if v.get()}
        self.app.run_bg(lambda: vpol.write_lockdown(selected), lambda n: self.app.status.set(
            f'Lockdown applied ({len(selected)} rules) for non-administrators - effective at next sign-in.'), 'Applying lockdown...')


# ====================================================================== Security
class SecurityTab:
    def __init__(self, nb, app):
        self.app = app
        page = ttk.Frame(nb, padding=8)
        nb.add(page, text='Security')
        cols = ttk.Frame(page)
        cols.pack(fill='both', expand=True)
        left, right = ttk.Frame(cols), ttk.Frame(cols)
        left.pack(side='left', fill='both', expand=True)
        right.pack(side='left', fill='both', expand=True, padx=(8, 0))

        lo = ttk.LabelFrame(left, text='Account lockout (stops password guessing per account)', padding=8)
        lo.pack(fill='x')
        self.lk_threshold, self.lk_duration, self.lk_window = tk.StringVar(value='5'), tk.StringVar(value='30'), tk.StringVar(value='30')
        entry(lo, 'Lock after failed attempts', self.lk_threshold, 0, width=6, hint='0 = never')
        entry(lo, 'Lock for (minutes)', self.lk_duration, 1, width=6)
        entry(lo, 'Reset counter after (minutes)', self.lk_window, 2, width=6)
        ttk.Button(lo, text='Apply', command=self.apply_lockout).grid(row=3, column=0, sticky='w', pady=(6, 0))

        pw = ttk.LabelFrame(left, text='Password rules (local accounts)', padding=8)
        pw.pack(fill='x', pady=(8, 0))
        self.pw_len, self.pw_age, self.pw_complex = tk.StringVar(value='10'), tk.StringVar(value='0'), tk.BooleanVar(value=True)
        entry(pw, 'Minimum length', self.pw_len, 0, width=6, hint='0-14')
        entry(pw, 'Expire after (days)', self.pw_age, 1, width=6, hint='0 = never')
        ttk.Checkbutton(pw, text='Require complex passwords (upper, lower, digit/symbol)', variable=self.pw_complex).grid(row=2, column=0, columnspan=3, sticky='w')
        ttk.Button(pw, text='Apply', command=self.apply_passwords).grid(row=3, column=0, sticky='w', pady=(6, 0))

        port = ttk.LabelFrame(left, text='Remote Desktop port', padding=8)
        port.pack(fill='x', pady=(8, 0))
        self.port_now = tk.StringVar()
        self.port_new = tk.StringVar()
        ttk.Label(port, textvariable=self.port_now).grid(row=0, column=0, columnspan=3, sticky='w')
        entry(port, 'New port', self.port_new, 1, width=8)
        ttk.Button(port, text='Change port', command=self.change_port).grid(row=1, column=2, sticky='w', padx=4)
        ttk.Label(port, text='Disconnects everyone. Update the router forwarding and regenerate the client installer afterwards.',
                  foreground=MUTED, wraplength=420).grid(row=2, column=0, columnspan=3, sticky='w')

        bf = ttk.LabelFrame(right, text='Brute-force defender (blocks attacking IP addresses)', padding=8)
        bf.pack(fill='both', expand=True)
        self.bf_status = tk.StringVar()
        ttk.Label(bf, textvariable=self.bf_status, font=('Segoe UI', 9, 'bold')).grid(row=0, column=0, columnspan=4, sticky='w')
        cfg = vsec.load_defender_config()
        self.bf_threshold, self.bf_window, self.bf_hours = (tk.StringVar(value=str(cfg['threshold'])), tk.StringVar(value=str(cfg['window_minutes'])),
                                                            tk.StringVar(value=str(cfg['block_hours'])))
        self.bf_white = tk.StringVar(value=', '.join(w for w in cfg['whitelist'] if w not in ('127.0.0.1', '::1')))
        entry(bf, 'Block after failed sign-ins', self.bf_threshold, 1, width=6)
        entry(bf, 'within (minutes)', self.bf_window, 2, width=6)
        entry(bf, 'Block for (hours)', self.bf_hours, 3, width=6)
        entry(bf, 'Never block (IPs)', self.bf_white, 4, width=34)
        ttk.Label(bf, text='Comma separated, e.g. 203.0.113.10, 192.168.1.*', foreground=MUTED).grid(row=5, column=1, columnspan=3, sticky='w')
        b = ttk.Frame(bf)
        b.grid(row=6, column=0, columnspan=4, sticky='w', pady=(6, 4))
        ttk.Button(b, text='Turn on / Update', command=self.enable_defender).pack(side='left')
        ttk.Button(b, text='Turn off', command=self.disable_defender).pack(side='left', padx=6)
        f, self.blocked = tree(bf, [('ip', 'Blocked IP', 130), ('since', 'Since', 140), ('until', 'Until', 140), ('n', 'Attempts', 70)], 6)
        f.grid(row=7, column=0, columnspan=4, sticky='nsew')
        b2 = ttk.Frame(bf)
        b2.grid(row=8, column=0, columnspan=4, sticky='w', pady=(6, 0))
        self.manual_ip = tk.StringVar()
        ttk.Button(b2, text='Unblock selected', command=self.unblock).pack(side='left')
        ttk.Entry(b2, textvariable=self.manual_ip, width=18).pack(side='left', padx=(12, 4))
        ttk.Button(b2, text='Block this IP', command=self.block).pack(side='left')
        ttk.Button(b2, text='Refresh', command=self.refresh).pack(side='left', padx=6)
        self.log = tk.Text(bf, height=6, wrap='none', font=('Consolas', 8))
        self.log.grid(row=9, column=0, columnspan=4, sticky='nsew', pady=(6, 0))
        bf.rowconfigure(7, weight=1)
        bf.columnconfigure(3, weight=1)
        self.loaded = False
        page.bind('<Visibility>', lambda _e: self._first_load())

    def _first_load(self):
        if not self.loaded:
            self.loaded = True
            self.refresh()

    def refresh(self):
        def work():
            return (vsec.read_account_policy(), vsec.read_complexity(), vsec.defender_installed())

        def done(res):
            acc, complexity, installed = res
            if acc.get('lockout_threshold') is not None:
                self.lk_threshold.set(str(acc['lockout_threshold']))
            if acc.get('lockout_duration') is not None:
                self.lk_duration.set(str(acc['lockout_duration']))
            if acc.get('lockout_window') is not None:
                self.lk_window.set(str(acc['lockout_window']))
            if acc.get('min_length') is not None:
                self.pw_len.set(str(acc['min_length']))
            if acc.get('max_age') is not None:
                self.pw_age.set(str(acc['max_age']))
            if complexity is not None:
                self.pw_complex.set(complexity)
            self.bf_status.set('Status: ON - checks every 2 minutes' if installed else 'Status: OFF')
            self.blocked.delete(*self.blocked.get_children())
            for ip, info in sorted(vsec.blocked_ips().items()):
                info = info if isinstance(info, dict) else {}
                self.blocked.insert('', 'end', iid=ip, values=(ip, str(info.get('since', ''))[:16].replace('T', ' '),
                                                               str(info.get('until', ''))[:16].replace('T', ' '), info.get('attempts', '')))
            self.log.delete('1.0', 'end')
            self.log.insert('end', vsec.defender_log_tail() or 'No blocks yet.')
            port = vsys.run(['reg', 'query', r'HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp', '/v', 'PortNumber'])[1]
            num = port.split()[-1] if 'PortNumber' in port else ''
            self.port_now.set(f'Current port: {int(num, 16) if num.startswith("0x") else num or "?"}')
        self.app.run_bg(work, done, 'Reading security settings...')

    def apply_lockout(self):
        if self.app.require_license():
            self.app.run_bg(lambda: vsec.set_lockout(self.lk_threshold.get(), self.lk_duration.get(), self.lk_window.get()),
                            lambda _: self.app.status.set('Account lockout applied.'), 'Applying account lockout...')

    def apply_passwords(self):
        if self.app.require_license():
            self.app.run_bg(lambda: vsec.set_password_policy(self.pw_len.get(), self.pw_age.get(), self.pw_complex.get()),
                            lambda _: self.app.status.set('Password rules applied (new and changed passwords).'), 'Applying password rules...')

    def enable_defender(self):
        if not self.app.require_license():
            return
        white = [w.strip() for w in self.bf_white.get().split(',') if w.strip()]
        self.app.run_bg(lambda: vsec.install_defender(self.bf_threshold.get(), self.bf_window.get(), self.bf_hours.get(), white),
                        lambda _: (self.refresh(), self.app.status.set('Brute-force defender is on.')), 'Turning on the defender...')

    def disable_defender(self):
        if self.app.require_license() and messagebox.askyesno('Defender', 'Turn off the defender and unblock all blocked IPs?'):
            self.app.run_bg(vsec.uninstall_defender, lambda _: self.refresh(), 'Turning off the defender...')

    def unblock(self):
        sel = self.blocked.selection()
        if sel and self.app.require_license():
            self.app.run_bg(lambda: vsec.unblock_ip(sel[0]), lambda _: self.refresh(), f'Unblocking {sel[0]}...')

    def block(self):
        ip = self.manual_ip.get().strip()
        if ip and self.app.require_license():
            self.app.run_bg(lambda: vsec.block_ip(ip), lambda _: (self.manual_ip.set(''), self.refresh()), f'Blocking {ip}...')

    def change_port(self):
        new = self.port_new.get().strip()
        if not new.isdigit() or not self.app.require_license():
            return
        if messagebox.askyesno('Change port', f'Change the Remote Desktop port to {new}?\n\nAll users are disconnected. If you are connected '
                               'remotely, reconnect on the new port.'):
            def done(_):
                self.app.port.set(new)
                self.app.save()
                self.refresh()
                self.app.update_server_status()
                messagebox.showinfo('Port changed', f'Remote Desktop now listens on {new}.\nForward this port on the router, then '
                                    'click "Generate Client Installer" again.')
            self.app.run_bg(lambda: vsec.change_rdp_port(new), done, 'Changing the Remote Desktop port...')


# ====================================================================== Web Access (HTML5)
class WebAccessTab:
    def __init__(self, nb, app):
        self.app = app
        page = ttk.Frame(nb, padding=10)
        self.page = page
        nb.add(page, text='Web Access (HTML5)')
        ttk.Label(page, text='Users open the published programs in any web browser (Chrome, Edge, Safari, phones and tablets) - nothing to install.',
                  foreground=MUTED).pack(anchor='w')
        st = ttk.LabelFrame(page, text='Status', padding=10)
        st.pack(fill='x', pady=(8, 0))
        self.st_text = tk.StringVar()
        self.url = tk.StringVar()
        ttk.Label(st, textvariable=self.st_text, justify='left').pack(anchor='w')
        row = ttk.Frame(st)
        row.pack(anchor='w', pady=(6, 0))
        ttk.Label(row, text='Users go to:').pack(side='left')
        ttk.Entry(row, textvariable=self.url, width=50, state='readonly').pack(side='left', padx=6)
        ttk.Button(row, text='Copy', command=lambda: (app.root.clipboard_clear(), app.root.clipboard_append(self.url.get()))).pack(side='left')
        ttk.Button(row, text='Open', command=lambda: webbrowser.open('https://localhost/voyager/')).pack(side='left', padx=6)

        act = ttk.LabelFrame(page, text='Set up', padding=10)
        act.pack(fill='x', pady=(8, 0))
        self.desktop = tk.BooleanVar(value=app.cfg.get('web_desktop_tile', True))
        ttk.Checkbutton(act, text='Show a "Full desktop" tile in the portal', variable=self.desktop).pack(anchor='w')
        b = ttk.Frame(act)
        b.pack(anchor='w', pady=(6, 0))
        ttk.Button(b, text='Install / Repair web access', command=self.install).pack(side='left')
        ttk.Button(b, text='Update portal (after publishing programs)', command=self.update_portal).pack(side='left', padx=6)
        ttk.Button(b, text='Uninstall', command=self.uninstall).pack(side='left')

        notes = ('How it works\n'
                 f'  1. Install: enables IIS on this server and installs the open-source Myrtille HTML5 gateway {vweb.MYRTILLE_VERSION} '
                 '(Apache-2.0, checksum verified), then opens port 443 in Windows Firewall.\n'
                 '  2. Forward TCP port 443 on the router to this server (like the RDP port).\n'
                 '  3. Users open the address above, sign in with their Windows user (Users & Sessions tab) and click a program.\n\n'
                 'The gateway starts with a self-signed certificate, so browsers show a warning once. For no warning, bind a real '
                 'certificate for your address to the "Default Web Site" HTTPS binding in IIS Manager.\n'
                 'Requires Windows Server 2012 R2 or newer. The Remote Desktop Session Host role is needed for more than 2 users.')
        ttk.Label(page, text=notes, justify='left', wraplength=980, foreground='#333').pack(anchor='w', pady=(10, 0))
        self.refresh()

    def refresh(self):
        s = vweb.status()
        self.url.set(vweb.portal_url(self.app.address.get().strip()))
        self.st_text.set(f"HTML5 gateway: {'installed ' + s['version'] if s['gateway'] else 'not installed'}     "
                         f"IIS web server: {'installed' if s['iis'] else 'not installed'}     "
                         f"Voyager portal page: {'ready' if s['portal'] else 'not created'}")

    def _portal_apps(self):
        apps = []
        icon_dir = os.path.join(vsys.DATA_DIR, 'web_icons')
        os.makedirs(icon_dir, exist_ok=True)
        for i, a in enumerate(self.app.apps):
            ico = a.get('icon') if a.get('icon') and os.path.isfile(a.get('icon')) else os.path.join(icon_dir, f'app{i}.ico')
            if ico.startswith(icon_dir) and not self.app.extract_icon(a['program'], ico):
                ico = ''
            apps.append({'display': a['display'], 'program': a['program'], 'args': a.get('args', ''), 'icon_file': ico})
        return apps

    def update_portal(self, quiet=False):
        if not quiet and not self.app.require_license():
            return
        if not vweb.status()['gateway'] and not quiet:
            messagebox.showinfo('Web access', 'Install web access first.')
            return
        self.app.cfg['web_desktop_tile'] = self.desktop.get()
        self.app.save()
        vweb.write_portal(self.app.cfg.get('package') or 'Remote programs', self._portal_apps(), self._rdp_port(), self.desktop.get())
        self.refresh()
        if not quiet:
            self.app.status.set('Web portal updated with the published programs.')

    def _rdp_port(self):
        out = vsys.run(['reg', 'query', r'HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp', '/v', 'PortNumber'])[1]
        num = out.split()[-1] if 'PortNumber' in out else '0xd3d'
        return int(num, 16) if num.startswith('0x') else int(num)

    def install(self):
        if not self.app.require_license():
            return
        self.app.cfg['web_desktop_tile'] = self.desktop.get()
        if not self.app.apps and not self.desktop.get():
            messagebox.showinfo('Web access', 'Publish a program on the Programs tab, or tick "Show a Full desktop tile" '
                                'so users get the whole Remote Desktop in the browser.')
            return
        if not vrdp.status()['enabled']:
            if not messagebox.askyesno('Web access', 'Remote Desktop is turned off on this server, so browser access cannot '
                                       'connect.\n\nTurn Remote Desktop on now?'):
                return
            vrdp.enable_rdp()
        if not messagebox.askyesno('Web access', 'Install HTML5 web access on this server?\n\nThis enables the IIS web server, downloads the '
                                   'Myrtille gateway (~42 MB) from GitHub and opens port 443. It can take 5-15 minutes.'):
            return

        def done(result):
            self.update_portal(quiet=True)
            msg = f'Web access is installed.\n\nUsers go to:\n{self.url.get()}\n\nForward TCP port 443 on the router to this server.'
            if result == 'restart required':
                msg += '\n\nWindows asks for a restart to finish the installation.'
            messagebox.showinfo('Web access', msg)
        self.app.run_bg(lambda: vweb.install(self.app.progress), done, 'Installing web access...')

    def uninstall(self):
        if self.app.require_license() and messagebox.askyesno('Web access', 'Remove HTML5 web access from this server? (IIS stays installed.)'):
            self.app.run_bg(vweb.uninstall, lambda _: self.refresh(), 'Removing web access...')


# ====================================================================== Support & Updates
class SupportTab:
    def __init__(self, nb, app):
        self.app = app
        self.tickets = []
        page = ttk.Frame(nb, padding=8)
        self.page = page
        nb.add(page, text='Support & Updates')

        upd = ttk.LabelFrame(page, text='Software updates from Voyager', padding=8)
        upd.pack(fill='x')
        self.upd_text = tk.StringVar(value=f'Installed version: {vl.APP_VERSION}')
        ttk.Label(upd, textvariable=self.upd_text).pack(side='left')
        self.install_btn = ttk.Button(upd, text='Install update', command=self.install_update, state='disabled')
        self.install_btn.pack(side='right')
        ttk.Button(upd, text='Check for updates', command=self.check_update).pack(side='right', padx=6)
        if vsup.rollback_available():
            ttk.Button(upd, text='Roll back to previous version', command=self.rollback).pack(side='right')
        self.update_info = None

        rep = ttk.LabelFrame(page, text='Repair tools', padding=8)
        rep.pack(fill='x', pady=(8, 0))
        for key in ('repair_remoteapps', 'repair_printing', 'gpupdate', 'restart_rds'):
            ttk.Button(rep, text=vsup.ACTIONS[key].split(' (')[0], command=lambda k=key: self.run_fix(k)).pack(side='left', padx=(0, 6))
        ttk.Button(rep, text='View diagnostics...', command=self.view_diagnostics).pack(side='right')

        body = ttk.Frame(page)
        body.pack(fill='both', expand=True, pady=(8, 0))
        left = ttk.LabelFrame(body, text='Support tickets', padding=6)
        left.pack(side='left', fill='both', expand=False)
        f, self.tree = tree(left, [('subject', 'Subject', 210), ('status', 'Status', 80), ('updated', 'Updated', 110)], 12)
        f.pack(fill='both', expand=True)
        self.tree.bind('<<TreeviewSelect>>', lambda _e: self.show_ticket())
        ttk.Button(left, text='Refresh', command=self.refresh).pack(anchor='w', pady=(6, 0))

        right = ttk.Frame(body)
        right.pack(side='left', fill='both', expand=True, padx=(8, 0))
        conv = ttk.LabelFrame(right, text='Conversation', padding=6)
        conv.pack(fill='both', expand=True)
        self.thread = tk.Text(conv, height=10, wrap='word', state='disabled', font=('Segoe UI', 9))
        self.thread.pack(fill='both', expand=True)
        row = ttk.Frame(conv)
        row.pack(fill='x', pady=(4, 0))
        self.fix_btn = ttk.Button(row, text='Run suggested fix', command=self.run_suggested, state='disabled')
        self.fix_btn.pack(side='left')
        self.fix_label = tk.StringVar()
        ttk.Label(row, textvariable=self.fix_label, foreground=OK).pack(side='left', padx=6)
        self.reply = tk.Text(conv, height=3, wrap='word', font=('Segoe UI', 9))
        self.reply.pack(fill='x', pady=(4, 0))
        r2 = ttk.Frame(conv)
        r2.pack(fill='x', pady=(4, 0))
        self.reply_diag = tk.BooleanVar(value=False)
        ttk.Checkbutton(r2, text='Attach fresh diagnostics', variable=self.reply_diag).pack(side='left')
        ttk.Button(r2, text='Send reply', command=self.send_reply).pack(side='right')

        new = ttk.LabelFrame(right, text='New ticket to Voyager support', padding=6)
        new.pack(fill='x', pady=(8, 0))
        self.new_subject = tk.StringVar()
        entry(new, 'Subject', self.new_subject, 0, width=60)
        self.new_msg = tk.Text(new, height=3, wrap='word', font=('Segoe UI', 9))
        self.new_msg.grid(row=1, column=0, columnspan=3, sticky='ew', padx=4)
        self.new_diag = tk.BooleanVar(value=True)
        ttk.Checkbutton(new, text='Attach diagnostics of this server (recommended, no passwords)', variable=self.new_diag).grid(row=2, column=0, columnspan=2, sticky='w')
        ttk.Button(new, text='Open ticket', command=self.open_ticket).grid(row=2, column=2, sticky='e')
        new.columnconfigure(1, weight=1)
        self.loaded = False
        page.bind('<Visibility>', lambda _e: self._first_load())

    def _first_load(self):
        if not self.loaded:
            self.loaded = True
            self.refresh()
            self.check_update(quiet=True)

    # updates
    def check_update(self, quiet=False):
        def done(info):
            self.update_info = info
            banner = getattr(self.app, 'show_update_banner', None)
            if banner:
                banner(info)
            if info.get('updateAvailable'):
                notes = f"  -  {info['releaseNotes']}" if info.get('releaseNotes') else ''
                self.upd_text.set(f"Installed version: {vl.APP_VERSION}   ->   new version {info.get('latestVersion')} available "
                                  f"({(info.get('sizeBytes') or 0) // (1024 * 1024)} MB){notes}")
                self.install_btn.configure(state='normal')
                if info.get('updateRequested') and not getattr(self, '_auto_installing', False) and vsup.current_exe():
                    # The company admin started this update from the portal: install without asking.
                    sha = info.get('sha256') or ''
                    if vsup.should_attempt(info.get('latestVersion'), sha):
                        self._auto_installing = True
                        self.install_update(requested=True)
            else:
                self.upd_text.set(f'Installed version: {vl.APP_VERSION} (up to date)')
                self.install_btn.configure(state='disabled')
        self.app.run_bg(lambda: self.app.lm.call('/api/remoteapp/update/check'), done, 'Checking for updates...',
                        quiet_errors=quiet)

    def install_update(self, requested=False):
        info = self.update_info or {}
        if not info.get('updateAvailable'):
            self.check_update()
            return
        if not vsup.current_exe():
            messagebox.showinfo('Update', 'Updates install into the built EXE only (this is a development run).')
            return
        if requested:
            self.app.status.set(f"Your administrator started the update to {info.get('latestVersion')}. Installing - the program restarts.")
        elif not messagebox.askyesno('Update', f"Install Server Manager {info.get('latestVersion')}?\n\nThe program closes, updates itself and "
                                     'starts again. Published programs and users keep working.'):
            return
        os.makedirs(vsup.UPDATE_DIR, exist_ok=True)
        dest = os.path.join(vsup.UPDATE_DIR, f"Voyager_RemoteApp_Server_Manager_{info.get('latestVersion')}.exe")

        def work():
            self.app.lm.download_update(dest, info.get('sha256'), progress=lambda p: self.app.progress(f'Downloading update... {p}%'))
            return dest

        def done(path):
            if vsup.apply_update(path):
                self.app.root.destroy()
        self.app.run_bg(work, done, 'Downloading update...')

    def rollback(self):
        exe = vsup.current_exe()
        if exe and messagebox.askyesno('Roll back', 'Go back to the previously installed version? The program restarts.'):
            if vsup.apply_update(exe + '.bak'):
                self.app.root.destroy()

    # tickets
    def refresh(self):
        def done(rows):
            self.tickets = rows or []
            sel = self.tree.selection()
            self.tree.delete(*self.tree.get_children())
            for t in self.tickets:
                self.tree.insert('', 'end', iid=t['id'], values=(t['subject'], t['status'], t['updatedAt'][:16].replace('T', ' ')))
            if sel and self.tree.exists(sel[0]):
                self.tree.selection_set(sel[0])
            self.show_ticket()
            open_answered = sum(1 for t in self.tickets if t['status'] == 'Answered')
            if open_answered:
                self.app.status.set(f'Voyager support answered {open_answered} ticket(s) - see Support & Updates.')
        self.app.run_bg(lambda: self.app.lm.call('/api/remoteapp/support/tickets/list'), done, 'Loading support tickets...')

    def current_ticket(self):
        sel = self.tree.selection()
        return next((t for t in self.tickets if t['id'] == sel[0]), None) if sel else None

    def show_ticket(self):
        t = self.current_ticket()
        self.thread.configure(state='normal')
        self.thread.delete('1.0', 'end')
        self.fix_btn.configure(state='disabled')
        self.fix_label.set('')
        if t:
            self.thread.insert('end', f"{t['subject']}  [{t['status']}]\n\n")
            for m in t['messages']:
                who = 'VOYAGER SUPPORT' if m['fromVendor'] else m['author']
                self.thread.insert('end', f"{who}  {m['createdAt'][:16].replace('T', ' ')}\n{m['body']}\n")
                if m.get('action'):
                    self.thread.insert('end', f"Suggested fix: {vsup.ACTIONS.get(m['action'], m['action'])}\n")
                self.thread.insert('end', '\n')
            last = next((m for m in reversed(t['messages']) if m['fromVendor']), None)
            if last and last.get('action') and t['status'] != 'Closed':
                self.fix_btn.configure(state='normal')
                self.fix_label.set(vsup.ACTIONS.get(last['action'], last['action']))
            self.thread.see('end')
        self.thread.configure(state='disabled')

    def _diagnostics(self):
        return vsup.collect_diagnostics(vl.APP_VERSION, self.app.lm.state.summary(), self.app.cfg, self.app.apps)

    def open_ticket(self):
        subject, msg = self.new_subject.get().strip(), self.new_msg.get('1.0', 'end').strip()
        if not subject or not msg:
            messagebox.showwarning('Support', 'Write a subject and describe the problem.')
            return
        attach = self.new_diag.get()

        def work():
            diag = self._diagnostics() if attach else None
            return self.app.lm.call('/api/remoteapp/support/tickets', {'subject': subject, 'message': msg, 'diagnostics': diag}, timeout=60)

        def done(_):
            self.new_subject.set('')
            self.new_msg.delete('1.0', 'end')
            messagebox.showinfo('Support', 'Ticket sent to Voyager support. Answers appear here and in the web portal (Support).')
            self.refresh()
        self.app.run_bg(work, done, 'Collecting diagnostics and sending the ticket...' if attach else 'Sending the ticket...')

    def send_reply(self, text=None, diagnostics=None):
        t = self.current_ticket()
        if not t:
            messagebox.showinfo('Support', 'Select a ticket first.')
            return
        msg = text or self.reply.get('1.0', 'end').strip()
        if not msg:
            return
        attach = diagnostics is not None or self.reply_diag.get()

        def work():
            diag = diagnostics if diagnostics is not None else (self._diagnostics() if attach else None)
            self.app.lm.call(f"/api/remoteapp/support/tickets/{t['id']}/messages", {'message': msg, 'diagnostics': diag}, timeout=60)

        def done(_):
            if text is None:
                self.reply.delete('1.0', 'end')
            self.refresh()
        self.app.run_bg(work, done, 'Sending...')

    def run_suggested(self):
        t = self.current_ticket()
        last = next((m for m in reversed(t['messages']) if m['fromVendor']), None) if t else None
        if not last or not last.get('action'):
            return
        self.run_fix(last['action'], ticket=t)

    def run_fix(self, action, ticket=None):
        label = vsup.ACTIONS.get(action, action)
        if action == 'install_update':
            self.check_update()
            self.install_update()
            return
        if action == 'send_diagnostics':
            if ticket:
                self.app.run_bg(self._diagnostics, lambda d: self.send_reply('Fresh diagnostics attached.', d), 'Collecting diagnostics...')
            return
        warn = '\n\nAll connected users are disconnected.' if action == 'restart_rds' else ''
        if not messagebox.askyesno('Repair', f'Run "{label}" on this server now?{warn}'):
            return
        funcs = {'repair_remoteapps': self.app.repair_programs, 'repair_printing': self.app.repair_printing,
                 'gpupdate': vsup.refresh_policy, 'restart_rds': vsup.restart_remote_desktop}
        fn = funcs.get(action)
        if not fn:
            messagebox.showwarning('Repair', f'This version does not know the fix "{action}". Install the latest update first.')
            return

        def report(ok, detail=''):
            if ticket:
                self.send_reply(f'Fix "{label}" {"applied successfully" if ok else "FAILED: " + detail}.')

        def work():
            try:
                fn()
                return True, ''
            except Exception as e:
                return False, str(e)

        def done(res):
            ok, detail = res
            report(ok, detail)
            (messagebox.showinfo if ok else messagebox.showerror)('Repair', f'{label}: {"done" if ok else detail}')
        self.app.run_bg(work, done, f'{label}...')

    def view_diagnostics(self):
        def done(text):
            w = tk.Toplevel(self.app.root)
            w.title('Diagnostics of this server')
            w.geometry('900x600')
            t = tk.Text(w, wrap='none', font=('Consolas', 9))
            t.pack(fill='both', expand=True)
            t.insert('end', text)
            ttk.Button(w, text='Copy', command=lambda: (w.clipboard_clear(), w.clipboard_append(text))).pack(anchor='e', padx=8, pady=6)
        self.app.run_bg(self._diagnostics, done, 'Collecting diagnostics...')
