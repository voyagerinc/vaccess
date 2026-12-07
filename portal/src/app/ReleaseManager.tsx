"use client";

import React, { useCallback, useEffect, useState } from "react";
import { RefreshCw, Rocket } from "lucide-react";
import {
  AgentReleaseDto,
  AgentReleaseHistoryDto,
  FleetVersionsDto,
  apiRequest,
  isNewerVersion,
} from "@/lib/api";

/** Voyager sysadmin: release the VPN server agent + client app, see versions of every customer and push updates. */
export function ReleaseManager({
  token,
  manifest,
  onChanged,
  onError,
}: {
  token: string | null;
  manifest: AgentReleaseDto | null;
  onChanged: (notice: string) => void;
  onError: (message: string) => void;
}) {
  const [fleet, setFleet] = useState<FleetVersionsDto | null>(null);
  const [history, setHistory] = useState<AgentReleaseHistoryDto[]>([]);
  const [notes, setNotes] = useState("");
  const [autoUpdate, setAutoUpdate] = useState(true);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    try {
      const [f, h] = await Promise.all([
        apiRequest<FleetVersionsDto>("/api/system/fleet-versions", {}, token),
        apiRequest<AgentReleaseHistoryDto[]>("/api/system/agent-releases", {}, token),
      ]);
      setFleet(f);
      setHistory(h);
    } catch (e) {
      onError(e instanceof Error ? e.message : "Could not load versions");
    }
  }, [token, onError]);

  useEffect(() => {
    load();
  }, [load]);

  const released = manifest?.version ?? fleet?.releasedVersion ?? null;
  const built = manifest?.builtVersion ?? fleet?.builtVersion ?? null;
  const canRelease = !!built && isNewerVersion(built, released);

  async function run<T>(work: () => Promise<T>, done: (r: T) => string) {
    setBusy(true);
    try {
      const r = await work();
      onChanged(done(r));
      await load();
    } catch (e) {
      onError(e instanceof Error ? e.message : "Request failed");
    } finally {
      setBusy(false);
    }
  }

  const release = (e: React.FormEvent) => {
    e.preventDefault();
    if (!built) return;
    run(
      () =>
        apiRequest<AgentReleaseDto>(
          "/api/system/agent-release",
          { method: "POST", body: JSON.stringify({ version: built, releaseNotes: notes, autoUpdateEnabled: autoUpdate }) },
          token
        ),
      (r) => {
        setNotes("");
        return `Released v${r.version} to customers.${r.autoUpdateEnabled ? " Server agents update automatically at their next check-in." : ""}`;
      }
    );
  };

  const toggleAuto = (on: boolean) =>
    run(
      () =>
        apiRequest<AgentReleaseDto>(
          "/api/system/agent-release/settings",
          { method: "POST", body: JSON.stringify({ autoUpdateEnabled: on }) },
          token
        ),
      (r) => `Automatic updates to v${r.version} turned ${r.autoUpdateEnabled ? "on" : "off"}.`
    );

  const pushUpdate = (organizationId?: string, name?: string) =>
    run(
      () =>
        apiRequest<{ queuedCount: number; targetVersion: string }>(
          "/api/system/fleet-update",
          { method: "POST", body: JSON.stringify({ organizationId: organizationId ?? null }) },
          token
        ),
      (r) =>
        `Queued v${r.targetVersion} for ${r.queuedCount} outdated server agent(s)${name ? ` of ${name}` : " of all customers"}. They install at the next check-in (about a minute).`
    );

  const versionChips = (versions: Record<string, number>) =>
    Object.entries(versions).map(([v, n]) => (
      <span
        key={v}
        className={`mr-1.5 inline-block rounded px-1.5 py-0.5 text-[11px] ${
          isNewerVersion(released, v) ? "bg-amber-500/20 text-amber-700" : "bg-emerald-500/15 text-emerald-700"
        }`}
      >
        v{v} × {n}
      </span>
    ));

  return (
    <div className="rounded-2xl border border-slate-200 bg-white p-5 space-y-5">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 className="font-semibold">VPN server agent &amp; client app updates</h3>
          <p className="text-xs text-slate-500 mt-1 max-w-2xl">
            Release new versions of the VPN server software and the client app from this license server. Server agents
            update themselves (checksum verified, rollback if the service does not start). Client apps show an
            <strong> Update</strong> button and update themselves.
          </p>
        </div>
        <button
          onClick={load}
          className="inline-flex items-center gap-1 rounded-lg border border-slate-300 px-3 py-1.5 text-xs hover:bg-slate-100"
        >
          <RefreshCw className="w-3.5 h-3.5" /> Refresh
        </button>
      </div>

      <div className="grid gap-3 sm:grid-cols-4 text-xs">
        <div className="rounded-lg border border-slate-200 bg-white p-3">
          <div className="text-slate-500">Released to customers</div>
          <div className="text-lg font-bold text-sky-700">{released ? `v${released}` : "-"}</div>
        </div>
        <div className="rounded-lg border border-slate-200 bg-white p-3">
          <div className="text-slate-500">Built on this server</div>
          <div className={`text-lg font-bold ${canRelease ? "text-amber-700" : "text-slate-800"}`}>
            {built ? `v${built}` : "not built"}
          </div>
        </div>
        <div className="rounded-lg border border-slate-200 bg-white p-3">
          <div className="text-slate-500">Server agents (all customers)</div>
          <div className="text-lg font-bold">{fleet?.devices ?? "-"}</div>
        </div>
        <div className="rounded-lg border border-slate-200 bg-white p-3">
          <div className="text-slate-500">Outdated / update queued</div>
          <div className="text-lg font-bold text-amber-700">
            {fleet ? `${fleet.outdated} / ${fleet.updatesQueued}` : "-"}
          </div>
        </div>
      </div>

      <form onSubmit={release} className="rounded-lg border border-slate-200 bg-white p-4 space-y-3 text-xs">
        <div className="font-semibold text-sm flex items-center gap-2">
          <Rocket className="w-4 h-4 text-sky-600" /> Release a new version
        </div>
        {!built && (
          <p className="text-slate-500">
            No packages are built on this server yet. Deploy with <strong>Pull from GitHub &amp; Restart Services</strong>.
          </p>
        )}
        {built && !canRelease && (
          <p className="text-slate-500">
            v{built} is already released. To release a new version: raise <code className="text-sky-700">VoyagerClientVersion</code>{" "}
            in <code className="text-sky-700">Directory.Build.props</code>, push to GitHub, then click{" "}
            <strong>Pull from GitHub &amp; Restart Services</strong> above. The new version appears here, ready to release.
          </p>
        )}
        {canRelease && (
          <>
            <p className="text-slate-700">
              v{built} is built and ready. Customers now get v{released}.
            </p>
            <input
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
              placeholder="What's new (shown to users in the client app)"
              className="w-full rounded border border-slate-300 bg-white px-3 py-2 text-sm"
            />
            <label className="flex items-center gap-2 text-slate-700">
              <input type="checkbox" checked={autoUpdate} onChange={(e) => setAutoUpdate(e.target.checked)} />
              Update all customers&apos; server agents automatically
            </label>
            <button
              type="submit"
              disabled={busy}
              className="rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 px-4 py-2 font-semibold text-white"
            >
              Release v{built} to customers
            </button>
          </>
        )}
      </form>

      {fleet && (
        <div className="space-y-2">
          <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
            <div className="flex items-center gap-3">
              <span className="font-semibold text-sm">Customers&apos; versions</span>
              <label className="flex items-center gap-2 text-slate-700">
                <input
                  type="checkbox"
                  checked={fleet.autoUpdateEnabled}
                  disabled={busy}
                  onChange={(e) => toggleAuto(e.target.checked)}
                />
                Automatic updates
              </label>
            </div>
            <button
              disabled={busy || fleet.outdated === 0}
              onClick={() => pushUpdate()}
              className="rounded-lg bg-emerald-600 hover:bg-emerald-500 disabled:opacity-40 px-3.5 py-1.5 font-semibold text-white"
            >
              Update all outdated ({fleet.outdated})
            </button>
          </div>
          <div className="overflow-hidden rounded-lg border border-slate-200">
            <table className="w-full text-left text-xs">
              <thead className="bg-white text-slate-500 uppercase">
                <tr>
                  <th className="p-3">Customer</th>
                  <th className="p-3">Server agents</th>
                  <th className="p-3">Installed versions</th>
                  <th className="p-3 text-right"></th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {fleet.customers.length === 0 && (
                  <tr>
                    <td colSpan={4} className="p-3 text-slate-500">
                      No server agents installed yet.
                    </td>
                  </tr>
                )}
                {fleet.customers.map((c) => (
                  <tr key={c.organizationId}>
                    <td className="p-3 font-medium text-slate-900">{c.organizationName}</td>
                    <td className="p-3">
                      {c.devices}
                      {c.outdated > 0 && <span className="text-amber-700"> · {c.outdated} outdated</span>}
                    </td>
                    <td className="p-3">{versionChips(c.versions)}</td>
                    <td className="p-3 text-right">
                      {c.outdated > 0 && (
                        <button
                          disabled={busy}
                          onClick={() => pushUpdate(c.organizationId, c.organizationName)}
                          className="rounded border border-slate-300 px-2.5 py-1 text-sky-700 hover:bg-slate-100"
                        >
                          Update {c.outdated}
                        </button>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {history.length > 0 && (
        <div className="space-y-2">
          <div className="font-semibold text-sm">Release history</div>
          <div className="overflow-hidden rounded-lg border border-slate-200">
            <table className="w-full text-left text-xs">
              <thead className="bg-white text-slate-500 uppercase">
                <tr>
                  <th className="p-3">Version</th>
                  <th className="p-3">Notes</th>
                  <th className="p-3">Released</th>
                  <th className="p-3">By</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {history.map((h, i) => (
                  <tr key={`${h.version}-${i}`}>
                    <td className="p-3 font-mono">
                      v{h.version}
                      {h.isCurrent && (
                        <span className="ml-2 rounded bg-sky-500/20 px-1.5 py-0.5 text-[10px] text-sky-700">current</span>
                      )}
                    </td>
                    <td className="p-3 text-slate-700">{h.releaseNotes}</td>
                    <td className="p-3 text-slate-500">{new Date(h.releasedAt).toLocaleString()}</td>
                    <td className="p-3 text-slate-500">{h.releasedByEmail}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {manifest?.sha256 && (
        <div className="text-[11px] text-slate-500 break-all">
          Server package SHA-256: <code>{manifest.sha256}</code>
          {manifest.desktopSha256 && (
            <>
              {" "}
              · Client app SHA-256: <code>{manifest.desktopSha256}</code>
            </>
          )}
        </div>
      )}
    </div>
  );
}
