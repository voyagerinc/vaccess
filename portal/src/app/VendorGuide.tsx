"use client";

import React, { useState } from "react";
import { ArrowRight, Copy } from "lucide-react";

type GoTo = "licensing" | "users" | "support" | "system" | "audit";

const ENV_SETUP = `VOYAGER_ADMIN_EMAIL=your-sysadmin@email
VOYAGER_ADMIN_PASSWORD=a-strong-password
VOYAGER_PLATFORM_ADMIN_EMAIL=your-sysadmin@email

# Password-reset emails (port 587)
SMTP_HOST=smtp.your-provider.com
SMTP_PORT=587
SMTP_USERNAME=...
SMTP_PASSWORD=...
SMTP_FROM=no-reply@your-domain`;

function Tag({ kind, children }: { kind: "vpn" | "rdp" | "both"; children: React.ReactNode }) {
  const cls =
    kind === "vpn"
      ? "bg-sky-500/15 text-sky-700"
      : kind === "rdp"
        ? "bg-rose-500/15 text-rose-700"
        : "bg-violet-500/15 text-violet-700";
  return <span className={`inline-block rounded-full px-2 py-0.5 text-[11px] font-bold ${cls}`}>{children}</span>;
}

function Section({
  n,
  title,
  go,
  goLabel,
  onGo,
  children,
}: {
  n: number;
  title: string;
  go?: GoTo;
  goLabel?: string;
  onGo: (t: GoTo) => void;
  children: React.ReactNode;
}) {
  return (
    <section className="rounded-2xl border border-slate-200 bg-white p-5">
      <div className="flex flex-wrap items-start justify-between gap-3 mb-3">
        <h3 className="font-semibold text-base text-slate-900 flex items-center gap-3">
          <span className="flex h-7 w-7 items-center justify-center rounded-full bg-sky-600 text-xs font-bold text-white">{n}</span>
          {title}
        </h3>
        {go && (
          <button
            onClick={() => onGo(go)}
            className="inline-flex items-center gap-1 rounded-lg border border-sky-500/40 px-3 py-1.5 text-xs text-sky-700 hover:bg-sky-500/10"
          >
            {goLabel} <ArrowRight className="w-3.5 h-3.5" />
          </button>
        )}
      </div>
      <div className="text-sm text-slate-700 space-y-3">{children}</div>
    </section>
  );
}

function Steps({ children }: { children: React.ReactNode }) {
  return <ol className="list-decimal pl-5 space-y-1.5 marker:text-sky-400 marker:font-bold">{children}</ol>;
}

function Note({ children }: { children: React.ReactNode }) {
  return (
    <div className="rounded-r-lg border-l-4 border-slate-300 bg-slate-50 px-3 py-2 text-xs text-slate-500">{children}</div>
  );
}

/** Voyager sysadmin's own checklist: issuing licenses, publishing builds, support and password help. */
export function VendorGuide({ onNavigate, serverManagerVersion }: { onNavigate: (t: GoTo) => void; serverManagerVersion?: string | null }) {
  const [copied, setCopied] = useState(false);

  return (
    <div className="space-y-5 max-w-5xl">
      <div className="rounded-xl border border-sky-500/30 bg-gradient-to-br from-sky-50 to-white p-6">
        <div className="text-xs font-bold uppercase tracking-wider text-sky-600 mb-1">Voyager&apos;s part</div>
        <h2 className="text-xl font-bold text-slate-900 mb-2">Sysadmin guide: from new customer to connected staff</h2>
        <p className="text-sm text-slate-700 max-w-3xl">
          You issue the license and the company admin login. The customer&apos;s admin installs the software and creates their
          staff logins. Staff then connect from anywhere. Two products are licensed separately: a customer can buy{" "}
          <Tag kind="vpn">VPN</Tag> Remote Access (no port forwarding), <Tag kind="rdp">RDP</Tag> RemoteApp Server
          (published programs), or <Tag kind="both">VPN + RDP</Tag>.
        </p>
        <div className="mt-4 grid gap-2 sm:grid-cols-3 text-xs">
          {[
            ["Voyager (you)", "Create customer & license, send login details"],
            ["Customer admin", "Installs server software, publishes programs, adds users"],
            ["Staff", "Install the client once, then click to work"],
          ].map(([who, what], i) => (
            <div key={who} className="rounded-lg border border-slate-300 bg-slate-50 p-3">
              <div className="font-semibold text-slate-900">
                {i + 1}. {who}
              </div>
              <div className="text-slate-500">{what}</div>
            </div>
          ))}
        </div>
      </div>

      <Section n={1} title="New customer: issue the license and the login" go="licensing" goLabel="Open Licensing" onGo={onNavigate}>
        <Steps>
          <li>
            Open <strong>Licensing → Generate License Key for Customer</strong> and choose <Tag kind="vpn">VPN only</Tag>{" "}
            <Tag kind="rdp">RDP only</Tag> or <Tag kind="both">VPN + RDP</Tag>.
          </li>
          <li>
            Fill in the customer name and the <strong>customer email, which becomes their login ID</strong>. Then enter the limit
            (VPN devices or RDP servers) and the valid days. For VPN + RDP, a second row sets the RDP servers and days.
          </li>
          <li>
            Keep <strong>Create company admin login &amp; activate license now</strong> ticked. Leave the password blank to
            generate a strong one.
          </li>
          <li>
            Click <strong>Generate Customer License</strong>, then <strong>Copy login details</strong>. The password is shown
            only once. Send it with the portal link.
          </li>
        </Steps>
        <Note>
          Already a customer? Use the same email. No new login is created, and the new key is added to their existing company.
          Renewal works the same way. To stop a license, click <strong>Revoke</strong> beside that key in the issued list. Only
          that product stops.
        </Note>
        <Note>
          Each email can belong to one company only. A customer admin can&apos;t add a login that another company already
          uses. To remove a customer completely, use <strong>Licensing → Customers → Delete customer</strong> and type the
          company name. This deletes all its logins, keys, devices and RDP servers, and frees the emails for reuse. It
          can&apos;t be undone.
        </Note>
      </Section>

      <Section n={2} title="RDP Server Manager: publish builds and updates" go="licensing" goLabel="Publish a build" onGo={onNavigate}>
        <Steps>
          <li>
            Raise <code className="text-sky-700">APP_VERSION</code> in{" "}
            <code className="text-sky-700">voyager_build\voyager_license.py</code> and push to GitHub. GitHub Actions builds
            the EXE and publishes it here automatically, with the commit message as the note (needs the{" "}
            <code className="text-sky-700">VOYAGER_RELEASE_TOKEN</code> secret). A push that doesn&apos;t raise the version
            publishes nothing.
          </li>
          <li>
            Or by hand: build with <code className="text-sky-700">voyager_build\build_exe.bat</code> and upload it at{" "}
            <strong>Licensing → Publish new build (vendor only)</strong> with the same version number and a
            short &quot;What&apos;s new&quot; note (up to 300 MB). A version that isn&apos;t higher than the last one, or that
            differs from the EXE&apos;s own, is refused.
            {serverManagerVersion ? (
              <>
                {" "}
                Published now: <strong>{serverManagerVersion}</strong>.
              </>
            ) : (
              <> No build is published yet.</>
            )}
          </li>
          <li>
            Customer admins see each server&apos;s version in <strong>Licensing → Activated servers</strong> and click{" "}
            <strong>Update</strong> or <strong>Update all</strong>. Servers install it within the hour, even with the Server
            Manager closed (checksum verified, old version kept for rollback). On the server itself:{" "}
            <strong>Support &amp; Updates → Install update</strong>.
          </li>
        </Steps>
        <Note>
          Customers see the last versions with your notes under <strong>Recent Server Manager versions</strong>. Servers on
          v1.2.0 or older need one manual update before portal updates reach them.
        </Note>
      </Section>

      <Section n={3} title="VPN server agent & client app: versions and updates" go="system" goLabel="Open System" onGo={onNavigate}>
        <Steps>
          <li>
            Raise <code className="text-sky-700">VoyagerClientVersion</code> in{" "}
            <code className="text-sky-700">Directory.Build.props</code> and push to GitHub.
          </li>
          <li>
            <strong>System &amp; Relays → Pull from GitHub &amp; Restart Services</strong>. The new version appears as{" "}
            <strong>Built on this server</strong>.
          </li>
          <li>
            Click <strong>Release vX to customers</strong>. Then turn on <strong>Automatic updates</strong>, or click{" "}
            <strong>Update all outdated</strong> (or <strong>Update</strong> for one customer).
          </li>
          <li>
            Client apps show an <strong>Update</strong> button and replace themselves after the checksum check.
          </li>
        </Steps>
        <Note>Versions only go up. The release history and each customer&apos;s installed versions are listed on the same card.</Note>
      </Section>

      <Section n={4} title="Customer issues: support tickets and suggested fixes" go="support" goLabel="Open Support" onGo={onNavigate}>
        <Steps>
          <li>
            Customer servers open tickets from the Server Manager with diagnostics attached (no passwords). Company admins can
            also open them in the portal.
          </li>
          <li>
            In <strong>Support</strong>, read the ticket and download the diagnostics. Reply, and if a repair helps, attach a{" "}
            <strong>suggested fix</strong>: repair programs, repair printing, restart Remote Desktop Services, re-apply policies,
            install update, or send fresh diagnostics.
          </li>
          <li>
            The server&apos;s admin runs the fix with one click after confirming. The result comes back into the ticket. Close
            the ticket when it&apos;s solved.
          </li>
        </Steps>
      </Section>

      <Section n={5} title="Password help for customers" go="users" goLabel="Customer accounts" onGo={onNavigate}>
        <Steps>
          <li>
            Users can click <strong>Forgot password?</strong> on the sign-in page to get a reset link by email (needs SMTP, see
            step 6).
          </li>
          <li>
            For a customer&apos;s admin login, click <strong>Reset password</strong> in <strong>Licensing → Customers</strong>{" "}
            (or beside the license key). For any other customer login, open{" "}
            <strong>Users &amp; RBAC → Customer accounts</strong>, search by email, name or company, and click{" "}
            <strong>Reset password</strong>. Set a new password (shown once) or email a reset link. You can
            also turn off two-factor sign-in when a user lost their phone.
          </li>
          <li>
            Company admins can reset their own users&apos; passwords themselves under <strong>Users &amp; RBAC</strong>.
          </li>
        </Steps>
        <Note>Every reset signs the user out everywhere and is recorded in Audit &amp; Logs.</Note>
      </Section>

      <Section n={6} title="One-time cloud server setup" go="system" goLabel="Open System" onGo={onNavigate}>
        <p className="text-xs text-slate-500">
          In <code className="text-sky-700">deploy/.env</code> on the cloud server. The admin password is re-applied on every
          restart, so this also fixes a forgotten sysadmin password.
        </p>
        <div className="relative">
          <button
            type="button"
            onClick={() =>
              navigator.clipboard.writeText(ENV_SETUP).then(() => {
                setCopied(true);
                setTimeout(() => setCopied(false), 1500);
              })
            }
            className="absolute right-2 top-2 inline-flex items-center gap-1 rounded border border-slate-300 bg-white px-2 py-1 text-xs text-slate-700 hover:bg-slate-100"
          >
            <Copy className="w-3 h-3" /> {copied ? "Copied" : "Copy"}
          </button>
          <pre className="overflow-x-auto rounded-lg bg-white border border-slate-200 p-4 text-xs text-slate-800">{ENV_SETUP}</pre>
        </div>
        <Steps>
          <li>
            <strong>System &amp; Relays → Pull from GitHub &amp; Restart Services</strong> (or{" "}
            <code className="text-sky-700">./deploy-cloud.sh</code>). This builds the VPN server and client software.
          </li>
          <li>Publish the RDP Server Manager build (step 2).</li>
        </Steps>
      </Section>

      <Section n={7} title="Common customer messages and fixes" onGo={onNavigate}>
        <div className="overflow-x-auto">
          <table className="w-full text-left text-xs">
            <thead className="text-slate-500 uppercase">
              <tr>
                <th className="py-2 pr-3">Message</th>
                <th className="py-2 pr-3">Fix</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-100">
              {[
                ["This company has no VPN license (RDP only)", "Generate a VPN key with the same email"],
                ["License device limit reached (x/y)", "Customer revokes an unused device, or issue a key with a higher limit"],
                ["VPN license is Expired / Suspended", "Issue a renewal key with the same email"],
                ["RDP download button greyed out", "Check the customer's RDP license is active, and that a build is published (step 2)"],
                ["Server Manager: server limit reached", "Customer deactivates an old server under Licensing, or issue a higher limit"],
                ["User forgot their password", "Users & RBAC → Customer accounts → Reset password"],
              ].map(([m, f]) => (
                <tr key={m}>
                  <td className="py-2 pr-3 font-semibold text-slate-800">{m}</td>
                  <td className="py-2 pr-3 text-slate-500">{f}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </Section>
    </div>
  );
}
