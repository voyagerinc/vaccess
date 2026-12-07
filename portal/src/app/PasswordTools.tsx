"use client";

import React, { useEffect, useState } from "react";
import { Copy, KeyRound, Mail, Search, X } from "lucide-react";
import { AdminPasswordResetResult, AdminUserDto, ROLE_LABELS, apiRequest } from "@/lib/api";

const input = "w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900";
const errMsg = (e: unknown, fallback: string) => (e instanceof Error ? e.message : fallback);

/** Reads a reset link (#reset=CODE&email=EMAIL) from the address bar and removes it from history. */
export function readResetLink(): { email: string; code: string } | null {
  if (typeof window === "undefined" || !window.location.hash.startsWith("#reset=")) return null;
  const params = new URLSearchParams(window.location.hash.slice(1));
  window.history.replaceState(null, "", window.location.pathname + window.location.search);
  return { code: params.get("reset") ?? "", email: params.get("email") ?? "" };
}

/** Sign-in page: "Forgot password?" (email a link) and "I have a code" (set the new password). */
export function PasswordRecovery({
  initialEmail,
  initialCode,
  onDone,
}: {
  initialEmail: string;
  initialCode?: string;
  onDone: (email: string, message: string) => void;
}) {
  const [step, setStep] = useState<"request" | "reset">(initialCode ? "reset" : "request");
  const [email, setEmail] = useState(initialEmail);
  const [code, setCode] = useState(initialCode ?? "");
  const [pw, setPw] = useState("");
  const [pw2, setPw2] = useState("");
  const [busy, setBusy] = useState(false);
  const [msg, setMsg] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [emailEnabled, setEmailEnabled] = useState<boolean | null>(null);

  useEffect(() => {
    apiRequest<{ emailEnabled: boolean }>("/api/auth/password-reset/options")
      .then((o) => setEmailEnabled(o.emailEnabled))
      .catch(() => setEmailEnabled(null));
  }, []);

  async function requestLink(e: React.FormEvent) {
    e.preventDefault();
    setErr(null);
    setBusy(true);
    try {
      const res = await apiRequest<{ message: string; devResetToken?: string | null }>(
        "/api/auth/password-reset/request",
        { method: "POST", body: JSON.stringify({ email }) }
      );
      setMsg(res.message);
      if (res.devResetToken) setCode(res.devResetToken); // local development API only
      setStep("reset");
    } catch (e) {
      setErr(errMsg(e, "Request failed"));
    } finally {
      setBusy(false);
    }
  }

  async function confirm(e: React.FormEvent) {
    e.preventDefault();
    setErr(null);
    if (pw !== pw2) return setErr("The two passwords do not match.");
    if (pw.length < 8) return setErr("Use at least 8 characters.");
    setBusy(true);
    try {
      const res = await apiRequest<{ message: string }>("/api/auth/password-reset/confirm", {
        method: "POST",
        body: JSON.stringify({ email, resetToken: code.trim(), newPassword: pw }),
      });
      onDone(email, res.message);
    } catch (e) {
      setErr(errMsg(e, "Reset failed"));
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="space-y-4">
      {err && <div className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-sm text-red-700">{err}</div>}
      {msg && <div className="rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-sm text-emerald-700">{msg}</div>}

      {step === "request" ? (
        <form onSubmit={requestLink} className="space-y-4">
          <p className="text-sm text-slate-500">Enter your login email. We will email you a link to choose a new password.</p>
          {emailEnabled === false && (
            <p className="rounded-lg border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-700">
              Password emails are not set up on this server yet. Ask your company administrator (or Voyager support) to
              reset your password.
            </p>
          )}
          <div>
            <label className="block text-xs text-slate-500 mb-1">Email</label>
            <input type="email" className={input} value={email} onChange={(e) => setEmail(e.target.value)} required />
          </div>
          <button
            type="submit"
            disabled={busy}
            className="w-full rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 py-2.5 text-sm font-semibold text-white"
          >
            {busy ? "Sending..." : "Email me a reset link"}
          </button>
          <button type="button" onClick={() => setStep("reset")} className="text-xs text-sky-600 hover:underline">
            I already have a code
          </button>
        </form>
      ) : (
        <form onSubmit={confirm} className="space-y-4">
          <p className="text-sm text-slate-500">Choose a new password. The code from the email works once, for 30 minutes.</p>
          <div>
            <label className="block text-xs text-slate-500 mb-1">Email</label>
            <input type="email" className={input} value={email} onChange={(e) => setEmail(e.target.value)} required />
          </div>
          <div>
            <label className="block text-xs text-slate-500 mb-1">Code from the email</label>
            <input className={`${input} font-mono`} value={code} onChange={(e) => setCode(e.target.value)} required />
          </div>
          <div>
            <label className="block text-xs text-slate-500 mb-1">New password (min. 8 characters)</label>
            <input type="password" autoComplete="new-password" className={input} value={pw} onChange={(e) => setPw(e.target.value)} required />
          </div>
          <div>
            <label className="block text-xs text-slate-500 mb-1">Repeat new password</label>
            <input type="password" autoComplete="new-password" className={input} value={pw2} onChange={(e) => setPw2(e.target.value)} required />
          </div>
          <button
            type="submit"
            disabled={busy}
            className="w-full rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 py-2.5 text-sm font-semibold text-white"
          >
            {busy ? "Saving..." : "Set new password"}
          </button>
          <button type="button" onClick={() => setStep("request")} className="text-xs text-sky-600 hover:underline">
            Send me a new link
          </button>
        </form>
      )}
    </div>
  );
}

function Modal({ title, onClose, children }: { title: string; onClose: () => void; children: React.ReactNode }) {
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4" onClick={onClose}>
      <div
        className="w-full max-w-md rounded-2xl border border-slate-300 bg-white p-6 shadow-2xl"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-center justify-between mb-4">
          <h3 className="font-semibold text-slate-900 flex items-center gap-2">
            <KeyRound className="w-4 h-4 text-sky-600" /> {title}
          </h3>
          <button onClick={onClose} className="text-slate-500 hover:text-slate-900" aria-label="Close">
            <X className="w-4 h-4" />
          </button>
        </div>
        {children}
      </div>
    </div>
  );
}

export interface ResetTarget {
  userId: string;
  email: string;
  fullName: string;
}

/** Administrator resets someone's password: set one now (shown once) or email a reset link. */
export function ResetPasswordDialog({
  target,
  endpoint,
  token,
  emailEnabled,
  allowDisableMfa,
  onClose,
}: {
  target: ResetTarget;
  /** e.g. /api/admin/users/{id}/reset-password or /api/organizations/current/members/{id}/reset-password */
  endpoint: string;
  token: string | null;
  emailEnabled: boolean;
  allowDisableMfa: boolean;
  onClose: () => void;
}) {
  const [mode, setMode] = useState<"set" | "email">("set");
  const [pw, setPw] = useState("");
  const [disableMfa, setDisableMfa] = useState(false);
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const [result, setResult] = useState<AdminPasswordResetResult | null>(null);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setErr(null);
    if (mode === "set" && pw && pw.length < 8) return setErr("Use at least 8 characters, or leave it blank to generate one.");
    setBusy(true);
    try {
      setResult(
        await apiRequest<AdminPasswordResetResult>(
          endpoint,
          {
            method: "POST",
            body: JSON.stringify({ mode, newPassword: mode === "set" && pw ? pw : null, disableMfa: mode === "set" && disableMfa }),
          },
          token
        )
      );
    } catch (e) {
      setErr(errMsg(e, "Reset failed"));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Modal title="Reset password" onClose={onClose}>
      <div className="text-sm mb-4">
        <div className="font-semibold text-slate-900">{target.fullName}</div>
        <div className="text-slate-500 text-xs">{target.email}</div>
      </div>

      {result ? (
        <div className="space-y-3 text-sm">
          <div className="rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-emerald-700">{result.message}</div>
          {result.temporaryPassword && (
            <>
              <div className="text-xs text-slate-500">New password (shown once - give it to the user):</div>
              <div className="flex items-center gap-2">
                <code className="flex-1 rounded bg-white border border-slate-300 px-3 py-2 text-slate-900">
                  {result.temporaryPassword}
                </code>
                <button
                  type="button"
                  onClick={() =>
                    navigator.clipboard.writeText(`Login ID: ${target.email}\nNew password: ${result.temporaryPassword}`)
                  }
                  className="inline-flex items-center gap-1 text-xs text-sky-600 hover:underline"
                >
                  <Copy className="w-3 h-3" /> Copy
                </button>
              </div>
              <p className="text-[11px] text-slate-500">
                The user was signed out everywhere. They can change it under <i>Change password</i> after signing in. Client PCs
                and the RDP Server Manager ask for the new password at the next sign-in.
              </p>
            </>
          )}
          <button onClick={onClose} className="w-full rounded-lg border border-slate-300 py-2 text-sm hover:bg-slate-100">
            Done
          </button>
        </div>
      ) : (
        <form onSubmit={submit} className="space-y-3 text-sm">
          {err && <div className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-red-700">{err}</div>}
          <label className="flex items-start gap-2 cursor-pointer">
            <input type="radio" checked={mode === "set"} onChange={() => setMode("set")} className="mt-1" />
            <span>
              <span className="text-slate-900">Set a new password now</span>
              <span className="block text-xs text-slate-500">You see the password once and pass it to the user.</span>
            </span>
          </label>
          {mode === "set" && (
            <div className="pl-6 space-y-2">
              <input
                type="text"
                autoComplete="new-password"
                placeholder="blank = generate a strong password"
                value={pw}
                onChange={(e) => setPw(e.target.value)}
                className={input}
              />
              {allowDisableMfa && (
                <label className="flex items-center gap-2 text-xs text-slate-700">
                  <input type="checkbox" checked={disableMfa} onChange={(e) => setDisableMfa(e.target.checked)} />
                  Also turn off two-factor sign-in (lost authenticator phone)
                </label>
              )}
            </div>
          )}
          <label className={`flex items-start gap-2 ${emailEnabled ? "cursor-pointer" : "opacity-50"}`}>
            <input
              type="radio"
              disabled={!emailEnabled}
              checked={mode === "email"}
              onChange={() => setMode("email")}
              className="mt-1"
            />
            <span>
              <span className="text-slate-900 inline-flex items-center gap-1">
                <Mail className="w-3.5 h-3.5" /> Email a reset link to the user
              </span>
              <span className="block text-xs text-slate-500">
                {emailEnabled
                  ? "The user chooses their own password. The link works once, for 30 minutes."
                  : "Email is not set up on the licensing server (SMTP settings)."}
              </span>
            </span>
          </label>
          <button
            type="submit"
            disabled={busy}
            className="w-full rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 py-2.5 font-semibold text-white"
          >
            {busy ? "Working..." : mode === "set" ? "Reset password" : "Send reset email"}
          </button>
        </form>
      )}
    </Modal>
  );
}

/** Signed-in user changes their own password (all sessions are signed out afterwards). */
export function ChangePasswordDialog({
  token,
  onClose,
  onChanged,
}: {
  token: string | null;
  onClose: () => void;
  onChanged: (message: string) => void;
}) {
  const [current, setCurrent] = useState("");
  const [pw, setPw] = useState("");
  const [pw2, setPw2] = useState("");
  const [err, setErr] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setErr(null);
    if (pw !== pw2) return setErr("The two new passwords do not match.");
    if (pw.length < 8) return setErr("Use at least 8 characters.");
    setBusy(true);
    try {
      const res = await apiRequest<{ message: string }>(
        "/api/auth/change-password",
        { method: "POST", body: JSON.stringify({ currentPassword: current, newPassword: pw }) },
        token
      );
      onChanged(res.message);
    } catch (e) {
      setErr(errMsg(e, "Change failed"));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Modal title="Change my password" onClose={onClose}>
      <form onSubmit={submit} className="space-y-3 text-sm">
        {err && <div className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-red-700">{err}</div>}
        <div>
          <label className="block text-xs text-slate-500 mb-1">Current password</label>
          <input type="password" autoComplete="current-password" className={input} value={current} onChange={(e) => setCurrent(e.target.value)} required />
        </div>
        <div>
          <label className="block text-xs text-slate-500 mb-1">New password (min. 8 characters)</label>
          <input type="password" autoComplete="new-password" className={input} value={pw} onChange={(e) => setPw(e.target.value)} required />
        </div>
        <div>
          <label className="block text-xs text-slate-500 mb-1">Repeat new password</label>
          <input type="password" autoComplete="new-password" className={input} value={pw2} onChange={(e) => setPw2(e.target.value)} required />
        </div>
        <p className="text-[11px] text-slate-500">You will be signed out everywhere and sign in again with the new password.</p>
        <button
          type="submit"
          disabled={busy}
          className="w-full rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 py-2.5 font-semibold text-white"
        >
          {busy ? "Saving..." : "Change password"}
        </button>
      </form>
    </Modal>
  );
}

/** Voyager (sysadmin) view: find any customer's user and reset their password. */
export function CustomerAccountsPanel({ token, emailEnabled }: { token: string | null; emailEnabled: boolean }) {
  const [q, setQ] = useState("");
  const [users, setUsers] = useState<AdminUserDto[] | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [target, setTarget] = useState<AdminUserDto | null>(null);

  async function search(e?: React.FormEvent) {
    e?.preventDefault();
    setErr(null);
    try {
      setUsers(await apiRequest<AdminUserDto[]>(`/api/admin/users?q=${encodeURIComponent(q)}`, {}, token));
    } catch (e) {
      setErr(errMsg(e, "Search failed"));
    }
  }

  return (
    <div className="rounded-xl border border-sky-500/30 bg-white p-5 space-y-4">
      <div>
        <h3 className="font-semibold text-sky-700">Customer accounts (Voyager admin)</h3>
        <p className="text-xs text-slate-500">
          Find any customer&apos;s login - company admins and client PC users - and reset the password.
        </p>
      </div>
      <form onSubmit={search} className="flex gap-2">
        <input
          value={q}
          onChange={(e) => setQ(e.target.value)}
          placeholder="Email, name or company"
          className="flex-1 rounded border border-slate-300 bg-white px-3 py-1.5 text-sm"
        />
        <button type="submit" className="inline-flex items-center gap-1 rounded-lg bg-sky-600 px-4 py-1.5 text-xs font-semibold text-white">
          <Search className="w-3.5 h-3.5" /> Search
        </button>
      </form>
      {err && <div className="text-sm text-red-700">{err}</div>}
      {users && (
        <div className="overflow-hidden rounded-lg border border-slate-200">
          <table className="w-full text-left text-xs">
            <thead className="bg-white text-slate-500 uppercase">
              <tr>
                <th className="p-3">User</th>
                <th className="p-3">Company / role</th>
                <th className="p-3">MFA</th>
                <th className="p-3">Status</th>
                <th className="p-3"></th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-100">
              {users.length === 0 && (
                <tr>
                  <td colSpan={5} className="p-3 text-slate-500">No matching accounts (first 100 shown).</td>
                </tr>
              )}
              {users.map((u) => (
                <tr key={u.id}>
                  <td className="p-3">
                    <div className="font-semibold text-slate-900">{u.fullName}</div>
                    <div className="text-slate-500">{u.email}</div>
                  </td>
                  <td className="p-3">
                    {u.organizations.map((o) => (
                      <div key={o.organizationId}>
                        {o.organizationName} <span className="text-slate-500">· {ROLE_LABELS[o.role]}</span>
                      </div>
                    ))}
                  </td>
                  <td className="p-3">{u.mfaEnabled ? <span className="text-emerald-600">On</span> : "Off"}</td>
                  <td className="p-3">{u.status}</td>
                  <td className="p-3 text-right">
                    <button onClick={() => setTarget(u)} className="text-sky-600 hover:underline">
                      Reset password
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {target && (
        <ResetPasswordDialog
          target={{ userId: target.id, email: target.email, fullName: target.fullName }}
          endpoint={`/api/admin/users/${target.id}/reset-password`}
          token={token}
          emailEnabled={emailEnabled}
          allowDisableMfa
          onClose={() => setTarget(null)}
        />
      )}
    </div>
  );
}
