"use client";

import React, { useState } from "react";
import { KeyRound, Trash2, X } from "lucide-react";
import { AdminCustomerDto, ROLE_LABELS, apiRequest } from "@/lib/api";

type Login = AdminCustomerDto["admins"][number];

/** Voyager sysadmin: every customer company with its admin login(s), password reset and delete. */
export function CustomersPanel({
  customers,
  onReset,
  onDelete,
}: {
  customers: AdminCustomerDto[];
  onReset: (login: Login) => void;
  onDelete: (customer: AdminCustomerDto) => void;
}) {
  const [q, setQ] = useState("");
  const term = q.trim().toLowerCase();
  const shown = customers.filter(
    (c) =>
      !term ||
      c.name.toLowerCase().includes(term) ||
      c.admins.some((a) => a.email.toLowerCase().includes(term) || a.fullName.toLowerCase().includes(term))
  );

  return (
    <div className="rounded-2xl border border-slate-200 bg-white overflow-hidden">
      <div className="flex flex-wrap items-center justify-between gap-3 p-4 border-b border-slate-200">
        <div>
          <h3 className="font-semibold text-base">Customers</h3>
          <p className="text-xs text-slate-500">
            Each customer company with its admin login. Reset a login&apos;s password, or delete the whole customer.
          </p>
        </div>
        <input
          value={q}
          onChange={(e) => setQ(e.target.value)}
          placeholder="Filter by company or email"
          className="rounded border border-slate-300 bg-white px-3 py-1.5 text-xs w-64"
        />
      </div>
      <table className="w-full text-left text-xs">
        <thead className="bg-white text-slate-500 uppercase">
          <tr>
            <th className="p-3">Company</th>
            <th className="p-3">Admin login (ID)</th>
            <th className="p-3">Users · Devices · RDP servers</th>
            <th className="p-3">Created</th>
            <th className="p-3 text-right">Actions</th>
          </tr>
        </thead>
        <tbody className="divide-y divide-slate-100">
          {shown.length === 0 && (
            <tr>
              <td colSpan={5} className="p-3 text-slate-500">
                No customers found.
              </td>
            </tr>
          )}
          {shown.map((c) => (
            <tr key={c.id}>
              <td className="p-3">
                <div className="font-medium text-slate-900">{c.name}</div>
                {c.isVendor && <div className="text-[11px] text-sky-600">Voyager (your company)</div>}
              </td>
              <td className="p-3 space-y-1.5">
                {c.admins.length === 0 && <span className="text-slate-500">No admin login</span>}
                {c.admins.map((a) => (
                  <div key={a.userId} className="flex items-center gap-2">
                    <div>
                      <div className="text-slate-800">{a.email}</div>
                      <div className="text-[11px] text-slate-500">{ROLE_LABELS[a.role]}</div>
                    </div>
                    <button
                      onClick={() => onReset(a)}
                      className="ml-auto inline-flex items-center gap-1 rounded border border-slate-300 px-2 py-1 text-sky-700 hover:bg-slate-100"
                    >
                      <KeyRound className="w-3 h-3" /> Reset password
                    </button>
                  </div>
                ))}
              </td>
              <td className="p-3 text-slate-700">
                {c.userCount} · {c.deviceCount} · {c.rdpServerCount}
              </td>
              <td className="p-3 text-slate-500">{new Date(c.createdAt).toLocaleDateString()}</td>
              <td className="p-3 text-right">
                {!c.isVendor && (
                  <button
                    onClick={() => onDelete(c)}
                    className="inline-flex items-center gap-1 rounded bg-red-700/80 px-2.5 py-1 text-white hover:bg-red-600"
                  >
                    <Trash2 className="w-3 h-3" /> Delete customer
                  </button>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** Confirm by typing the company name; deletes the customer and everything under it. */
export function DeleteCustomerDialog({
  customer,
  token,
  onClose,
  onDeleted,
}: {
  customer: AdminCustomerDto;
  token: string | null;
  onClose: () => void;
  onDeleted: (message: string) => void;
}) {
  const [confirm, setConfirm] = useState("");
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const matches = confirm.trim() === customer.name.trim();

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!matches) return;
    setErr(null);
    setBusy(true);
    try {
      const res = await apiRequest<{ message: string }>(
        `/api/admin/customers/${customer.id}`,
        { method: "DELETE", body: JSON.stringify({ confirmName: confirm.trim() }) },
        token
      );
      onDeleted(res.message);
    } catch (e) {
      setErr(e instanceof Error ? e.message : "Delete failed");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4" onClick={onClose}>
      <div
        className="w-full max-w-md rounded-2xl border border-red-500/40 bg-white p-6 shadow-2xl"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-center justify-between mb-4">
          <h3 className="font-semibold text-slate-900 flex items-center gap-2">
            <Trash2 className="w-4 h-4 text-red-600" /> Delete customer
          </h3>
          <button onClick={onClose} className="text-slate-500 hover:text-slate-900" aria-label="Close">
            <X className="w-4 h-4" />
          </button>
        </div>
        <form onSubmit={submit} className="space-y-3 text-sm">
          {err && <div className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-red-700">{err}</div>}
          <p className="text-slate-700">
            This permanently deletes <strong className="text-slate-900">{customer.name}</strong> and everything in it:
          </p>
          <ul className="list-disc pl-5 text-xs text-slate-500 space-y-0.5">
            <li>{customer.userCount} login(s), including the admin. Their emails become free to use again.</li>
            <li>All VPN and RDP license keys of this customer.</li>
            <li>
              {customer.deviceCount} VPN device(s) and {customer.rdpServerCount} activated RDP server(s). They stop working.
            </li>
            <li>Access policies, support tickets and the company&apos;s logs.</li>
          </ul>
          <p className="text-xs text-red-700">This can&apos;t be undone.</p>
          <div>
            <label className="block text-xs text-slate-500 mb-1">
              Type <strong className="text-slate-800">{customer.name}</strong> to confirm
            </label>
            <input
              autoFocus
              value={confirm}
              onChange={(e) => setConfirm(e.target.value)}
              className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900"
            />
          </div>
          <button
            type="submit"
            disabled={!matches || busy}
            className="w-full rounded-lg bg-red-600 hover:bg-red-500 disabled:opacity-40 py-2.5 font-semibold text-white"
          >
            {busy ? "Deleting..." : "Delete customer permanently"}
          </button>
        </form>
      </div>
    </div>
  );
}
