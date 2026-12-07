# Voyager RemoteApp Utility Generator

Windows desktop utility to create deployment packages for multiple RemoteApps.

## What it does
- Configure server/hostname and RDP port.
- Add multiple RemoteApp entries (display name, RemoteApp alias/program, working directory, arguments).
- Optional custom `.ico` for each shortcut.
- Enable/disable remote-resource redirection options (all enabled by default).
- Save/load JSON profiles.
- Generate individual `.rdp` files and a deployment script to create shortcuts on a user's desktop.

## Build a Windows EXE
The GitHub Actions workflow automatically builds a standalone EXE on a Windows runner when code is pushed to `main` or manually run:
1. Create a GitHub repository and upload all package contents.
2. Open **Actions** and run **Build Windows EXE** (or push to `main`).
3. Download the workflow artifact named `Voyager-RemoteApp-EXE`.
4. Artifact contains `Voyager_RemApp_Utility_Generator.exe`.

Alternatively, on Windows with Python installed, double-click `build_exe.bat`.

## Use the app
Run the EXE, enter the server and port, add applications, and click **Generate Deployment Package**. Copy the generated package to each user PC or a shared folder. Run `Deploy_To_User_Desktop.bat` on each user's PC to create the shortcuts. Keep the RDP files in the same folder as the generated shortcuts expect.

## Notes
- Application paths/RemoteApp aliases are remote server configuration values. Verify the RemoteApp program alias on the RDS server.
- RDP resource redirection may be restricted by server policy or client configuration.
- RDP publisher warning prompts are not bypassed by this utility. For trusted publisher display, use a properly configured RDP signing certificate and distribute trust through policy.

## Server Manager (recommended) — `Voyager_RemoteApp_Server_Manager.exe`
Runs on the Remote Desktop server itself. No Python needed on the server (standalone EXE, asks for Administrator).

1. Copy `dist\Voyager_RemoteApp_Server_Manager.exe` to the server and run it.
2. Enter the public address users connect to (e.g. `company.dyndns.org`) and port.
3. For each program: **Browse...** to its `.exe` on the server → **Publish / Update Program**.
   The program is registered as a RemoteApp automatically (no `.reg` files).
4. Keep **Add Logout icon** ticked — it publishes `logoff.exe`, so users can sign out of the server with one click.
5. Click **Generate Client Installer**. You get:
   - `<Package>_Client.exe` — send this single file to users; running it puts all icons + Logout on their desktop and Start menu (no admin rights needed).
   - `<Package>_Client.zip` — the same content; extract and run `install.bat`.
   Uninstall on a user PC: Start menu → *<Package>* → *Uninstall*.

### License (sign in once per server)
On first start the Server Manager asks a **company administrator** to sign in with their Voyager portal email + password
(license server `https://vaccess.voyager.co.in`). This activates the server against the company license. The header shows the
company, plan and expiry date. Click **License...** to re-check, sign in with another account or deactivate this server.
Publishing, printing setup and **Generate Client Installer** need a valid license. Already-installed client icons keep working.
The license is cached encrypted (DPAPI) in `C:\ProgramData\VoyagerRemoteApp\license.dat`. It is signed and bound to this server,
and it allows offline use for the license's grace hours (default 72). See `voyager_license.py`.

Settings are saved in `C:\ProgramData\VoyagerRemoteApp\server_config.json`. Programs already published on the server are listed automatically.

### Admin tabs (users, policy, security, HTML5, support)
Changes made in any of these tabs require a valid license. Some features need Windows Server: the session list, web access, and
more than 2 simultaneous users.

| Tab | What it does |
|---|---|
| **Users & Sessions** | Create local Windows users (with or without Remote Desktop access, optional *must change password*), reset passwords, enable or disable users, allow or deny Remote Desktop, set **working hours** (`net user /times`, optional forced log-off when the hours end), and delete users. Connected sessions can be messaged, disconnected or logged off. |
| **Remote Desktop** | **Enable / Disable Remote Desktop** (local Group Policy *Allow users to connect remotely*, the Terminal Server setting, the TermService service and the built-in Remote Desktop firewall rules, plus the custom port rule). **Sessions per user**: single session (reconnect to the same one) or multiple sessions, saved in the local computer Group Policy (`gpedit.msc` > ... > Remote Desktop Session Host > Connections) without touching other local policy settings. Shows how many people can work at once and offers to install the Remote Desktop Session Host role on Windows Server. Links to browser (HTML5) access. A domain Group Policy still overrides these and the tab says so. |
| **Server Policy** | Remote Desktop policies (`HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services`): idle, disconnected and maximum session time limits, RemoteApp log-off delay, maximum connections, blocking of clipboard, drive, printer, COM/LPT, microphone and PnP redirection, NLA/TLS/high encryption, always prompt for password, and no wallpaper. **Recommended settings** fills in sensible values. **Session lockdown** applies only to non-administrators, as a local GPO stored in `GroupPolicyUsers\S-1-5-32-545`: it hides Control Panel, removes Run, and disables Task Manager, the registry editor and the Command Prompt. It also hides drive C: and removes Shut down. |
| **Security** | Account lockout and password rules (length, expiry, complexity). The **brute-force defender** is a scheduled task *Voyager RDP Defender* that runs as SYSTEM every 2 minutes. It reads failed sign-ins (event 4625) and blocks attacking IPs with firewall rules *Voyager Block &lt;ip&gt;*. Blocks expire after the hours you set and can be unblocked manually; you can also list IPs that are never blocked. This tab can also **change the RDP port**, which updates the firewall rules too. |
| **Web Access (HTML5)** | One click installs IIS plus the open-source [Myrtille](https://github.com/myrtille-rdp/myrtille) 2.9.2 HTML5 gateway (Apache-2.0; the MSI's SHA-256 is pinned in `voyager_webaccess.py`) and opens port 443. Users browse to `https://<address>/voyager/`, sign in with their Windows user and click a program tile or **Full desktop** (full RDP in the browser; works without any published program). If Remote Desktop is off, setup offers to turn it on. The tiles follow the published programs automatically. The gateway starts with a self-signed certificate, so bind a real certificate in IIS to avoid browser warnings. |
| **Support & Updates** | Check for and install updates from the licensing server: the download is checked by SHA-256, the EXE is swapped after a restart, and **Roll back** restores the `.bak` copy. This tab also has repair tools, diagnostics, and tickets to Voyager support. When support attaches a suggested fix, **Run suggested fix** runs it after you confirm and reports the result to the ticket. |

All PowerShell commands receive user input through environment variables, never through string concatenation.
Modules: `voyager_users.py`, `voyager_policy.py`, `voyager_security.py`, `voyager_webaccess.py`, `voyager_support.py`,
`voyager_tabs.py` (UI) and `voyager_sys.py`.

### Voyager Universal Printer (print on any printer at the user's PC)
In the Server Manager: **Voyager Universal Printer → Install / Repair**, then **Generate Client Installer** and reinstall the client on user PCs.

- Server: adds the printer *Voyager Universal Printer* (built-in *Microsoft Print To PDF* driver, port `\.\pipe\VoyagerPrint`),
  a scheduled task *Voyager Print Service* (SYSTEM) and a per-session helper (HKLM Run `VoyagerPrintSession`).
  Files: `C:\Program Files\VoyagerRemoteApp\`, spool + log: `C:\ProgramData\VoyagerRemoteApp\`.
- Client: a print agent (HKCU Run `VoyagerPrintClient`) shows a printer-choice dialog (Print / Preview / Cancel) and prints with the bundled SumatraPDF (GPLv3).
- Requires **Drives** redirection enabled (the PDF travels via `\tsclient\C\Users\Public\Documents\VoyagerPrint`).
