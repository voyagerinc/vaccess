# Voyager Remote Access

Secure remote connectivity and RDP access to Windows servers and desktops **without static public IP addresses, manual router port-forwarding, or exposing TCP 3389 to the public internet**.

## Products (licensed separately or together)

| Product | What the customer installs | License key | Quota |
| --- | --- | --- | --- |
| **Voyager VPN - Remote Access** (like Tailscale) | VPN server software (`server-setup.zip`, Windows service) on the office server + client app (`Voyager.Desktop.exe`) on laptops. No port forwarding / static IP: WireGuard peer-to-peer with relay fallback. | `VOY-SB/BIZ/MSP/SELF-...` | devices |
| **Voyager RDP - RemoteApp Server** (like TSplus) | `Voyager_RemoteApp_Server_Manager.exe` on the Remote Desktop server; it generates the client installer for users. | `VOY-RDP-...` | servers |

The vendor generates **VPN only**, **RDP only**, or **VPN + RDP** for a customer under **Licensing > Generate License Key for Customer**.
Each license has its own period and quota and can be revoked independently. A vendor-provisioned RDP-only company has no VPN
license (no VPN trial): its devices cannot enroll or connect until a VPN key is activated. The customer admin sees both
products with their status and downloads at the top of the **Licensing** page.

## Architecture

Voyager separates the **Control Plane** from the **Data Plane**:

| Component | Path | Technology | Responsibility |
| --- | --- | --- | --- |
| **Shared Library** | `src/Voyager.Shared` | .NET 8 / BouncyCastle | DTOs, RFC 7748 X25519 WireGuard keys, RFC 6238 TOTP MFA, HMAC-SHA256 relay tokens, WireGuard INI builder |
| **Control API** | `src/Voyager.ControlApi` | ASP.NET Core 8 + EF Core | Auth/JWT/MFA, Organizations & RBAC, Device enrollment/approval/revocation, `100.64.x.y` overlay IP allocator, Access Policies, Licensing, Audit logs, Redacted diagnostics |
| **Relay Service** | `src/Voyager.Relay` | ASP.NET Core 8 + UDP/WS | Zero-knowledge encrypted UDP (`:51821`) and WebSocket (`/relay` on `:51822`) packet relay with HMAC session authorization |
| **Windows Agent** | `src/Voyager.Agent` | .NET 8 Windows Service | DPAPI-protected keys, hardware fingerprint, 30s heartbeat with outage backoff, WireGuardNT config sync, direct/relay tunnel bridge, Named Pipe IPC |
| **Desktop Client** | `src/Voyager.Desktop` | .NET 8 WPF + System Tray | Sign-in/MFA, org switcher, device list & search, one-click `mstsc.exe` RDP launcher, tray quick-connect, live diagnostics |
| **Web Admin Portal** | `portal/` | Next.js 15 + React + Tailwind | Dashboard, device enrollment/approval/revocation, users & RBAC, policies, licensing, audit logs, system health |
| **Deployment & Installer** | `deploy/`, `installer/` | Docker Compose + Inno Setup + PowerShell | Production PostgreSQL/Redis/API/Relay/Portal stack and Windows Service installer with upgrade backup/rollback |

---

## Quick Start (Local Development)

### 1. Start the Control API (SQLite dev mode, port 5100)
```powershell
dotnet run --project src/Voyager.ControlApi --urls http://localhost:5100
```
Default seeded demo organization (**Voyager Demo Corp**):
- **Owner**: `admin@voyager.local` / `VoyagerAdmin!2026`
- **Standard User**: `remote@voyager.local` / `VoyagerUser!2026`
- **Demo Enrollment Token**: `VOY-DEMO-ENROLL-2026`

### 2. Start the Encrypted Relay Service (UDP 51821 + WebSocket 51822)
```powershell
dotnet run --project src/Voyager.Relay
```

### 3. Start the Web Admin Portal (port 3000)
```powershell
cd portal
npm install
npm run dev
```
Open `http://localhost:3000`.

### 4. Start the Windows Agent & Desktop Client
```powershell
# Enroll & run agent in console mode (or install as Windows Service via installer/Install-VoyagerAgent.ps1)
dotnet run --project src/Voyager.Agent -- --enroll VOY-DEMO-ENROLL-2026 --api http://localhost:5100
dotnet run --project src/Voyager.Agent

# Launch Desktop Client + System Tray
dotnet run --project src/Voyager.Desktop
```

---

## Production Cloud Server Deployment (Linux VPS + Automatic HTTPS)

1. Point DNS (`vaccess.voyager.co.in`) to your Linux cloud server and open ports `80/tcp`, `443/tcp`, and `51821/udp`.
2. Deploy the full stack (PostgreSQL + Redis + Control API + Relay + Next.js Portal + Caddy HTTPS reverse proxy):
```bash
cd deploy
cp .env.example .env
# Edit .env with strong database/JWT/relay secrets (domain defaults to vaccess.voyager.co.in)
chmod +x deploy-cloud.sh
./deploy-cloud.sh
```

## Customer License Generation & Onboarding Flow

1. **Generate Customer License (Cloud Portal -> Licensing)**:
   - Sign in to `https://vaccess.voyager.co.in`, open **Licensing**, enter customer name, email, plan (`SmallBusiness`, `Business`, `MspReseller`, `SelfHosted`), device limit, and validity days.
   - Click **Generate Customer License** to issue a tracked key (`VOY-BIZ-XXXX-XXXX-XXXX`).
2. **Customer Activates License**:
   - Customer registers/signs in at `https://vaccess.voyager.co.in`, opens **Licensing**, and activates their key.
3. **Install on Target Windows Server / Office Desktop**:
   - In **Devices**, customer creates an Enrollment Token and runs on the target machine:
     ```powershell
     .\installer\Install-VoyagerAgent.ps1 -ControlApiUrl "https://vaccess.voyager.co.in" -EnrollmentToken "VOY-..."
     ```
   - Or re-enroll an existing installation via cloud bootstrap:
     ```powershell
     irm "https://vaccess.voyager.co.in/api/downloads/install.ps1?token=VOY-..." | iex
     ```
4. **Access from Laptop / Travel Location**:
   - Customer launches `Voyager.Desktop.exe` on their laptop (defaults to `https://vaccess.voyager.co.in`), signs in, selects their approved office server/desktop, and clicks **Connect via RDP** (`mstsc.exe` launches over the encrypted Cloud Relay / WireGuard overlay with zero open router ports).

## RemoteApp Server Manager Licensing (vendor -> company admin -> server)

**VPN and RDP are separate license systems.** VPN keys (`VOY-SB/BIZ/MSP/SELF-...`) license Voyager Remote Access devices;
RDP keys (`VOY-RDP-...`) license the RemoteApp Server Manager (number = max servers). Each has its own period, quota and
status, and revoking one does not affect the other. A customer who buys both gets two keys; generate the second one with
the same email and it is activated on their existing company.

1. **Vendor publishes the build (once per release)**: build `voyager_build\build_exe.bat`, then in the portal open
   **Licensing > RemoteApp Server Manager > Publish new build** and upload `dist\Voyager_RemoteApp_Server_Manager.exe`.
2. **Vendor creates the license**: **Licensing > Generate License Key for Customer**, choose **RDP License**: company name,
   admin email (= login ID), max servers and **valid days** (= license period). Keep **Create company admin login & activate
   license now** ticked. The portal shows the login ID and a one-time password to send to the company admin.
3. **Company admin** signs in to the portal with that login, opens **Licensing** and clicks **Download Server Manager (.exe)**
   (only allowed while the company RDP license is valid).
4. **On the Remote Desktop server** the admin runs the EXE and signs in with the same email/password. The server is bound to the
   company RDP license (counts against its server limit) and the admin can publish programs and **Generate Client Installer**.
5. The app re-checks the license online every 6 hours and works offline for the license's offline grace hours (default 72).
   After expiry, revocation or deactivation, publishing and generating stop until the license is renewed.
6. Company admins see **Activated servers** in Licensing and can deactivate a server to free its slot.

### Server Manager admin tools (TSplus-style) and Voyager support

The Server Manager has these tabs: **Programs**, **Remote Desktop** (enable RDP, single or multiple sessions per user via local Group Policy, browser access), **Users & Sessions**, **Server Policy**, **Security**, **Web Access (HTML5)** and **Support & Updates**.
See `voyager_build/README.md` for details.

- **Updates**: publish a new build as in step 1. Servers see it under **Support & Updates > Check for updates**. The EXE is downloaded
  from the licensing server, checked by SHA-256, swapped in after a restart, and the previous version is kept as `.bak` for rollback.
- **Issue resolution**: a server opens a ticket (diagnostics attached, no passwords). Vendors answer in the portal (**Support** tab)
  and can attach a *suggested fix*. The fix is chosen from a fixed list: repair programs, repair printing, restart Remote Desktop
  Services, re-apply policies, install update, or send diagnostics. The server's administrator runs the fix with one click, and the
  result is posted back to the ticket. Company admins see their own tickets in the portal and can open new ones.

Only **platform admins** (`VOYAGER_PLATFORM_ADMIN_EMAIL` / `VOYAGER_ADMIN_EMAIL`, or, if neither is set, the Owner of the oldest
organization) can generate/revoke licenses, publish builds, publish agent releases and run cloud updates.
Uploaded builds are stored in the `voyager_software` Docker volume. License documents are signed with an RSA-3072 key that is
generated on first use and kept in the database (`PlatformSecrets`).

### Server Manager versions and updates

- **Automatic publishing:** raise `APP_VERSION` in `voyager_build/voyager_license.py` and push to `main`. The GitHub
  Actions workflow `.github/workflows/server-manager.yml` builds the EXE on Windows and uploads it to the license server
  with the commit message as the note. A push without a higher version only reports "already published". One-time setup:
  `deploy-cloud.sh` writes `VOYAGER_RELEASE_TOKEN` into `deploy/.env`; add the same value as the GitHub repository secret
  `VOYAGER_RELEASE_TOKEN` (optional repository variable `VOYAGER_PORTAL_URL`, default https://vaccess.voyager.co.in).
  Each run also keeps the EXE as a downloadable artifact for 30 days.
  Until the server runs the token code, the workflow can sign in instead with the secrets `VOYAGER_PUBLISH_EMAIL` and
  `VOYAGER_PUBLISH_PASSWORD` (a Voyager platform-admin login without two-factor sign-in).
- **Customers update from the utility:** the Server Manager checks for a new version 5 seconds after it starts and every
  30 minutes, and shows a "New version X is available - Update now" bar above the tabs. One click downloads it (SHA-256
  checked), restarts the program on the new version and keeps the old one for rollback.
- Every published build needs a new, higher version. Raise `APP_VERSION` in `voyager_build/voyager_license.py`
  and run `build_exe.bat`; the version is built into the EXE. Upload it under **Licensing -> Publish new build** with
  that version and a "What's new" note. Lower or equal versions, and versions that differ from the EXE's own, are
  refused.
- Customer admins see every activated server's version (and "updated from vX on date") under **Licensing ->
  Activated servers** and click **Update** or **Update all**. The server installs it within the hour through the
  scheduled task `Voyager Server Manager Updater` (runs `--auto-update` as SYSTEM), even with the window closed.
  Each build is tried at most twice, so a wrongly numbered build can't loop.
- **Recent Server Manager versions** lists the last releases with their notes.
- Servers on v1.2.0 or older don't have the updater yet. Update them once from **Support & Updates**.

## Passwords: forgot password, admin reset, change password

- **Forgot password?** on the portal sign-in page emails a one-time link (valid 30 minutes) to choose a new password.
  The answer never reveals whether an account exists, and one email per account per minute is sent at most.
  Set up SMTP in `deploy/.env` (`SMTP_HOST`, `SMTP_PORT=587`, `SMTP_USERNAME`, `SMTP_PASSWORD`, `SMTP_FROM`); links point to
  `PORTAL_ORIGIN`. Without SMTP the page tells users to ask their administrator.
- **Company admin**: **Users & RBAC > Reset password** for the company's own users (for example client PC logins). The admin can set a
  password, which is generated and shown once, or email a reset link. An account that also belongs to another company can't be reset by a
  company admin. Only an Owner can reset another Owner or turn off two-factor sign-in for administrators.
- **Voyager sysadmin**: **Users & RBAC > Customer accounts** searches every customer's users by email, name or company and
  resets the password (set or email link, optionally turning off two-factor sign-in for a lost phone).
- **Change password** in the portal sidebar, for the signed-in user.
- **Licensing > Customers** (sysadmin) lists every customer company with its admin login. **Reset password** works there and
  beside each issued key. **Delete customer** asks you to type the company name, then removes the company with all its
  logins, license keys, devices, RDP server activations, policies, tickets and logs. The emails become free to reuse.
  Voyager's own company can't be deleted.
- **One email = one company**: a login email belongs to one customer only. Adding a user whose email another company
  already uses is refused. The same customer keeps one email for both VPN and RDP.
- Every reset signs the user out everywhere and is written to the audit log.

## Versions & updates: VPN server agent and client app (from the license server)

One version number covers the VPN server agent (Windows service) and the client app: `VoyagerClientVersion` in
`Directory.Build.props`. Both programs report it, and the license server keeps a release history.

1. Raise `VoyagerClientVersion` (for example `1.1.0` -> `1.2.0`) and push to GitHub.
2. Portal **System & Relays -> Pull from GitHub & Restart Services**. The server rebuilds the packages; the release card
   shows **Built on this server: v1.2.0**.
3. **Release v1.2.0 to customers** (with notes). Versions only go up: you can't release an older or equal version, or a
   version that isn't the one built on the server.
4. Server agents update in either of two ways:
   - Turn on **Automatic updates**, and every server agent installs the release at its next check-in. The package
     checksum is verified, and the update is rolled back if the service doesn't start.
   - Or push it yourself with **Update** per customer or **Update all outdated**. Customer admins also see a
     "server agent(s) can be updated" banner under **Devices**.
5. Client apps show **Update vX -> vY** and replace themselves after the checksum check. If the install folder isn't
   writable, the download opens in the browser instead.

The **Customers' versions** table shows which versions each customer runs.

## VPN to the office: shared folders and Remote Desktop

Besides **Connect via RDP**, a user can **Connect VPN** to an office PC from the Voyager desktop app. That gives a real
encrypted network tunnel (WireGuard), so the laptop can open the office PC's **shared folders** (`\\<office IP>\share`),
use Remote Desktop on whatever port that PC uses, ping it, and so on. No port forwarding or static IP is needed: the
tunnel runs through the Voyager UDP relay (`51821/udp` on the cloud server) and stays end-to-end encrypted.

* **Who may connect:** the same rules as RDP. Admins can reach every device; other users need an access policy for
  that device. Access is checked again every 10 minutes, so removing someone's policy ends their VPN.
* **Office PC (gateway):** nothing to do. Its Voyager agent installs WireGuard for Windows (official MSI, checksum
  pinned) the first time someone connects, runs the tunnel `voyager-gw`, and adds the firewall group **Voyager VPN**
  allowing only VPN laptops (`100.96.<org>.0/24`) to reach Remote Desktop, file sharing (445/139) and ping.
* **Laptop:** download **Voyager client with VPN** in the portal (Devices → downloads), run
  `Install-VoyagerClient.cmd` once as administrator (this installs the app and its background service without
  adding the laptop as a managed device), sign in, then click **Connect VPN** on an office PC. The bar at the top
  shows the status and has **Remote Desktop**, **Open shared folders** and **Disconnect VPN** buttons.
  Closing the app or signing out disconnects the VPN.
* **Addresses:** each laptop gets `100.96.<org>.x` and sees the office PC at its Voyager address (`100.64.<org>.y`,
  shown in the device list). Only that one address is routed into the tunnel; the laptop's internet traffic is untouched.
* **Admins** can list live VPN connections with `GET /api/vpn/sessions`; connects and refusals are in the audit log
  (`VpnConnected`, `VpnConnectDenied`, `VpnDisconnected`).
* Reaching other machines on the office LAN (not just the office PC itself) is planned as a next step.

## Windows Service Installation & Upgrade

Publish Agent + Desktop and install as an auto-starting Windows Service (`VoyagerRemoteAgent`):
```powershell
dotnet publish src/Voyager.Agent -c Release -o publish/agent
dotnet publish src/Voyager.Desktop -c Release -o publish/desktop
powershell -ExecutionPolicy Bypass -File .\installer\Install-VoyagerAgent.ps1 -ControlApiUrl "https://api.example.com" -EnrollmentToken "VOY-..."
```

## Uninstalling (VPN and RDP Server Manager)

Portal **Devices -> Download Uninstaller (.zip)** (also included in the server setup zip). Extract it and double-click
`Uninstall-Voyager.cmd`, then choose **1** VPN, **2** RDP Server Manager or **3** both. Unattended:
`Uninstall-Voyager.ps1 -Product All -Yes` (add `-KeepData` to keep settings and logs under `C:\ProgramData`).

- **VPN:** removes the agent service, the client app, the Start Menu shortcut and the device identity. Also remove the
  device under **Devices** in the portal.
- **RDP Server Manager:** frees the server's license seat and unpublishes Voyager's programs and Logout app. It also
  removes the Voyager printer, the brute-force defender and its IP blocks, HTML5 web access (Myrtille), the
  non-administrator lockdown policy, the signing certificate and its data.
- **Kept on purpose:** the RDP port, Remote Desktop policies, password and lockout rules, and local users. Changing
  these back could lock people out.
- The log is saved in `C:\ProgramData\VoyagerUninstall`.

## Running Tests

```powershell
dotnet test VoyagerRemoteAccess.sln
```
#   v a c c e s s 
 
 