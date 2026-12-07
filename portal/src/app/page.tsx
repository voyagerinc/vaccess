"use client";

import React, { useEffect, useState, useCallback } from "react";
import {
  Shield,
  Monitor,
  Users,
  Lock,
  KeyRound,
  Activity,
  FileText,
  Download,
  CheckCircle2,
  XCircle,
  Clock,
  Plus,
  RefreshCw,
  LogOut,
  Server,
  Copy,
  Trash2,
  Upload,
  LifeBuoy,
  BookOpen,
} from "lucide-react";
import {
  API_BASE,
  getApiBase,
  apiRequest,
  AuthResponse,
  DeviceDto,
  EnrollmentTokenDto,
  MemberDto,
  AccessPolicyDto,
  LicenseDto,
  IssuedLicenseDto,
  AuditEventDto,
  ConnectionEventDto,
  SystemHealthDto,
  AgentReleaseDto,
  LicenseCapabilitiesDto,
  RemoteAppActivationDto,
  SoftwareReleaseDto,
  RemoteAppLicenseDto,
  SoftwarePackageDto,
  LICENSE_PRODUCT_LABELS,
  SUPPORT_ACTION_LABELS,
  SupportTicketDto,
  AdminCustomerDto,
  isNewerVersion,
  hasVpnLicense,
  downloadAuthenticated,
  uploadAuthenticated,
  DEVICE_STATUS_LABELS,
  ROLE_LABELS,
  CONNECTION_TYPE_LABELS,
  LICENSE_PLAN_LABELS,
  LICENSE_STATUS_LABELS,
} from "@/lib/api";
import {
  ChangePasswordDialog,
  CustomerAccountsPanel,
  PasswordRecovery,
  ResetPasswordDialog,
  ResetTarget,
  readResetLink,
} from "./PasswordTools";
import { VendorGuide } from "./VendorGuide";
import { CustomersPanel, DeleteCustomerDialog } from "./CustomerAdmin";
import { ReleaseManager } from "./ReleaseManager";

type TabKey =
  | "overview"
  | "devices"
  | "users"
  | "policies"
  | "licensing"
  | "audit"
  | "support"
  | "system"
  | "guide";

export default function VoyagerAdminPortal() {
  const [auth, setAuth] = useState<AuthResponse | null>(null);
  const [activeOrgId, setActiveOrgId] = useState<string>("");
  const [tab, setTab] = useState<TabKey>("overview");
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  // Login / Register state
  const [isRegisterMode, setIsRegisterMode] = useState(false);
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [fullName, setFullName] = useState("");
  const [orgName, setOrgName] = useState("");
  const [totpCode, setTotpCode] = useState("");
  const [mfaRequired, setMfaRequired] = useState(false);
  // Password recovery on the sign-in page (null = normal sign-in form)
  const [recovery, setRecovery] = useState<{ email: string; code?: string } | null>(null);
  const [loginNotice, setLoginNotice] = useState<string | null>(null);
  const [resetEmailEnabled, setResetEmailEnabled] = useState(false);
  const [resetTarget, setResetTarget] = useState<ResetTarget | null>(null);
  const [changingPassword, setChangingPassword] = useState(false);
  // Vendor: customer companies (Licensing), password reset of a customer login, delete a customer
  const [customers, setCustomers] = useState<AdminCustomerDto[]>([]);
  const [vendorResetTarget, setVendorResetTarget] = useState<ResetTarget | null>(null);
  const [deleteCustomerTarget, setDeleteCustomerTarget] = useState<AdminCustomerDto | null>(null);

  // Data state
  const [devices, setDevices] = useState<DeviceDto[]>([]);
  const [selectedDevice, setSelectedDevice] = useState<DeviceDto | null>(null);
  const [deviceSearch, setDeviceSearch] = useState("");
  const [tokens, setTokens] = useState<EnrollmentTokenDto[]>([]);
  const [members, setMembers] = useState<MemberDto[]>([]);
  const [policies, setPolicies] = useState<AccessPolicyDto[]>([]);
  const [license, setLicense] = useState<LicenseDto | null>(null);
  const vpnLicensed = hasVpnLicense(license);
  const [issuedLicenses, setIssuedLicenses] = useState<IssuedLicenseDto[]>([]);
  const [auditEvents, setAuditEvents] = useState<AuditEventDto[]>([]);
  const [connectionEvents, setConnectionEvents] = useState<ConnectionEventDto[]>([]);
  const [health, setHealth] = useState<SystemHealthDto | null>(null);
  const [deployStatus, setDeployStatus] = useState<{
    available: boolean;
    status: string;
    currentCommit?: string;
    lastAction?: string;
    startedAt?: string;
    finishedAt?: string;
    exitCode?: number | null;
    logs: string[];
  } | null>(null);
  const [deployPolling, setDeployPolling] = useState(false);
  const [agentManifest, setAgentManifest] = useState<AgentReleaseDto | null>(null);

  // Action forms
  const [newTokenLabel, setNewTokenLabel] = useState("Windows Server Onboarding");
  const [newTokenAutoApprove, setNewTokenAutoApprove] = useState(false);
  const [createdRawToken, setCreatedRawToken] = useState<string | null>(null);

  const [inviteEmail, setInviteEmail] = useState("");
  const [inviteName, setInviteName] = useState("");
  const [inviteRole, setInviteRole] = useState(3);
  const [invitePassword, setInvitePassword] = useState("");
  const [inviteAllServers, setInviteAllServers] = useState(true);
  const [lastAddedUser, setLastAddedUser] = useState<{ email: string; password: string | null; existing: boolean } | null>(null);

  const [policyName, setPolicyName] = useState("");
  const [policyUserId, setPolicyUserId] = useState("");
  const [policyTag, setPolicyTag] = useState("");

  const [licenseKeyInput, setLicenseKeyInput] = useState("VOY-BIZ-2026-ACME");
  const [genCustomerName, setGenCustomerName] = useState("");
  const [genCustomerEmail, setGenCustomerEmail] = useState("");
  const [genPlan, setGenPlan] = useState(2);
  // 0 = VPN only, 1 = RDP only, 2 = VPN + RDP (two separate keys for the same customer)
  const [genProduct, setGenProduct] = useState(0);
  const [genRdpServers, setGenRdpServers] = useState(1);
  const [genRdpDays, setGenRdpDays] = useState(365);
  const [rdpLicense, setRdpLicense] = useState<RemoteAppLicenseDto | null>(null);
  const [genDeviceLimit, setGenDeviceLimit] = useState(50);
  const [genDays, setGenDays] = useState(365);
  const [lastGeneratedKey, setLastGeneratedKey] = useState<string | null>(null);
  const [lastGeneratedRdpKey, setLastGeneratedRdpKey] = useState<string | null>(null);
  const [genCreateAccount, setGenCreateAccount] = useState(true);
  const [genAdminPassword, setGenAdminPassword] = useState("");
  const [lastGeneratedAccount, setLastGeneratedAccount] = useState<{
    email: string;
    password?: string | null;
    note?: string | null;
  } | null>(null);

  // Vendor vs. company admin, RemoteApp Server Manager software & activations
  const [isPlatformAdmin, setIsPlatformAdmin] = useState(false);
  const [tickets, setTickets] = useState<SupportTicketDto[]>([]);
  const [selectedTicketId, setSelectedTicketId] = useState<string | null>(null);
  const [supportFilter, setSupportFilter] = useState("Open");
  const [supportReply, setSupportReply] = useState("");
  const [supportAction, setSupportAction] = useState("");
  const [supportClose, setSupportClose] = useState(false);
  const [newTicketSubject, setNewTicketSubject] = useState("");
  const [newTicketMessage, setNewTicketMessage] = useState("");
  const selectedTicket = tickets.find((t) => t.id === selectedTicketId) ?? null;
  const [serverManagerInfo, setServerManagerInfo] = useState<SoftwarePackageDto | null>(null);
  const [remoteActivations, setRemoteActivations] = useState<RemoteAppActivationDto[]>([]);
  const [downloadingServerManager, setDownloadingServerManager] = useState(false);
  const [uploadFile, setUploadFile] = useState<File | null>(null);
  const [uploadVersion, setUploadVersion] = useState("");
  const [uploadNotes, setUploadNotes] = useState("");
  const [rdpHistory, setRdpHistory] = useState<SoftwareReleaseDto[]>([]);
  const [uploading, setUploading] = useState(false);

  const [mfaSetup, setMfaSetup] = useState<{
    secretBase32: string;
    otpAuthUri: string;
    recoveryCodes: string[];
  } | null>(null);
  const [mfaVerifyInput, setMfaVerifyInput] = useState("");

  const token = auth?.accessToken || null;

  const loadDashboardData = useCallback(async () => {
    if (!token) return;
    try {
      const [devs, lic, sys, aud, conns, pols, mems] = await Promise.all([
        apiRequest<DeviceDto[]>("/api/devices", {}, token),
        apiRequest<LicenseDto>("/api/licenses/current", {}, token),
        apiRequest<SystemHealthDto>("/api/system/status", {}, token),
        apiRequest<AuditEventDto[]>("/api/audit/events?limit=50", {}, token),
        apiRequest<ConnectionEventDto[]>("/api/audit/connections?limit=50", {}, token),
        apiRequest<AccessPolicyDto[]>("/api/policies", {}, token),
        apiRequest<MemberDto[]>("/api/organizations/current/members", {}, token),
      ]);
      setDevices(devs);
      setLicense(lic);
      setHealth(sys);
      setAuditEvents(aud);
      setConnectionEvents(conns);
      setPolicies(pols);
      setMembers(mems);

      try {
        const toks = await apiRequest<EnrollmentTokenDto[]>(
          "/api/devices/enrollment-tokens",
          {},
          token
        );
        setTokens(toks);
      } catch {
        setTokens([]);
      }

      let platformAdmin = false;
      try {
        const caps = await apiRequest<LicenseCapabilitiesDto>("/api/licenses/capabilities", {}, token);
        platformAdmin = caps.isPlatformAdmin;
      } catch {
        platformAdmin = false;
      }
      setIsPlatformAdmin(platformAdmin);

      if (platformAdmin) {
        try {
          const issued = await apiRequest<IssuedLicenseDto[]>(
            "/api/licenses/issued",
            {},
            token
          );
          setIssuedLicenses(issued);
        } catch {
          setIssuedLicenses([]);
        }
        try {
          setCustomers(await apiRequest<AdminCustomerDto[]>("/api/admin/customers", {}, token));
        } catch {
          setCustomers([]);
        }
      } else {
        setIssuedLicenses([]);
        setCustomers([]);
      }

      try {
        setServerManagerInfo(
          await apiRequest<SoftwarePackageDto>("/api/downloads/remoteapp-server-manager/info", {}, token)
        );
      } catch {
        setServerManagerInfo(null);
      }

      try {
        setTickets(await apiRequest<SupportTicketDto[]>("/api/support/tickets", {}, token));
      } catch {
        setTickets([]);
      }

      try {
        setRdpLicense(await apiRequest<RemoteAppLicenseDto>("/api/remoteapp/license", {}, token));
      } catch {
        setRdpLicense(null);
      }

      try {
        setRemoteActivations(
          await apiRequest<RemoteAppActivationDto[]>("/api/remoteapp/activations", {}, token)
        );
      } catch {
        setRemoteActivations([]);
      }

      try {
        setRdpHistory(await apiRequest<SoftwareReleaseDto[]>("/api/downloads/remoteapp-server-manager/history", {}, token));
      } catch {
        setRdpHistory([]);
      }

      try {
        const dep = await apiRequest<{
          available: boolean;
          status: string;
          currentCommit?: string;
          lastAction?: string;
          startedAt?: string;
          finishedAt?: string;
          exitCode?: number | null;
          logs: string[];
        }>("/api/system/deploy-status", {}, token);
        setDeployStatus(dep);
      } catch {
        setDeployStatus(null);
      }

      try {
        const man = await apiRequest<AgentReleaseDto>("/api/system/agent-manifest", {}, token);
        setAgentManifest(man);
      } catch {
        setAgentManifest(null);
      }
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to load data");
    }
  }, [token]);

  useEffect(() => {
    if (token) loadDashboardData();
  }, [token, loadDashboardData]);

  // Opened from a password-reset email link (#reset=CODE&email=EMAIL)
  useEffect(() => {
    const apply = () => {
      const link = readResetLink();
      if (link) {
        setAuth(null); // a reset link always opens the reset form, even when someone is signed in
        setRecovery({ email: link.email, code: link.code });
      }
    };
    apply();
    window.addEventListener("hashchange", apply); // link opened in a tab where the portal is already open
    return () => window.removeEventListener("hashchange", apply);
  }, []);

  useEffect(() => {
    if (!token) return;
    apiRequest<{ emailEnabled: boolean }>("/api/auth/password-reset/options")
      .then((o) => setResetEmailEnabled(o.emailEnabled))
      .catch(() => setResetEmailEnabled(false));
  }, [token]);

  const myRole = auth?.organizations.find((o) => o.organizationId === activeOrgId)?.role ?? auth?.organizations[0]?.role;
  const canManageUsers = myRole === 0 || myRole === 1;

  useEffect(() => {
    if (!deployPolling || !token) return;
    const id = setInterval(async () => {
      try {
        const dep = await apiRequest<{
          available: boolean;
          status: string;
          currentCommit?: string;
          lastAction?: string;
          startedAt?: string;
          finishedAt?: string;
          exitCode?: number | null;
          logs: string[];
        }>("/api/system/deploy-status", {}, token);
        setDeployStatus(dep);
        if (dep.status !== "Running") {
          setDeployPolling(false);
          await loadDashboardData();
        }
      } catch {
        // control-api may briefly restart during deployment; keep polling
      }
    }, 3000);
    return () => clearInterval(id);
  }, [deployPolling, token, loadDashboardData]);

  async function handleTriggerDeploy(action: "deploy-update" | "deploy-restart") {
    setError(null);
    try {
      await apiRequest(`/api/system/${action}`, { method: "POST" }, token);
      setNotice(
        action === "deploy-update"
          ? "Triggered git pull & service rebuild. Containers will restart shortly."
          : "Triggered service restart."
      );
      setDeployPolling(true);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to trigger server action");
    }
  }

  async function handlePushDeviceUpdate(deviceId: string) {
    setError(null);
    try {
      const res = await apiRequest<{ queued: boolean; targetVersion: string }>(
        `/api/devices/${deviceId}/request-update`,
        { method: "POST" },
        token
      );
      setNotice(`Queued agent update to v${res.targetVersion}. It will install on the device's next heartbeat.`);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to queue device update");
    }
  }

  async function handlePushFleetUpdate() {
    setError(null);
    try {
      const res = await apiRequest<{ queuedCount: number; targetVersion: string }>(
        "/api/devices/request-update-all",
        { method: "POST" },
        token
      );
      setNotice(`Queued update to v${res.targetVersion} for ${res.queuedCount} outdated device(s).`);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to queue fleet update");
    }
  }

  async function handleAuthSubmit(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      if (isRegisterMode) {
        const res = await apiRequest<AuthResponse>("/api/auth/register", {
          method: "POST",
          body: JSON.stringify({
            email,
            password,
            fullName,
            organizationName: orgName,
          }),
        });
        setAuth(res);
        setActiveOrgId(res.organizations[0]?.organizationId || "");
      } else {
        const res = await apiRequest<AuthResponse>("/api/auth/login", {
          method: "POST",
          body: JSON.stringify({
            email,
            password,
            totpCode: mfaRequired ? totpCode : null,
          }),
        });
        if (res.requiresMfa) {
          setMfaRequired(true);
          return;
        }
        setAuth(res);
        setActiveOrgId(res.organizations[0]?.organizationId || "");
        setMfaRequired(false);
        setTotpCode("");
      }
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Authentication failed");
    }
  }

  async function handleSwitchOrg(newOrgId: string) {
    if (!auth?.refreshToken) return;
    try {
      const res = await apiRequest<AuthResponse>("/api/auth/refresh", {
        method: "POST",
        body: JSON.stringify({
          refreshToken: auth.refreshToken,
          organizationId: newOrgId,
        }),
      });
      setAuth(res);
      setActiveOrgId(newOrgId);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to switch org");
    }
  }

  async function handleCreateToken(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const res = await apiRequest<EnrollmentTokenDto>(
        "/api/devices/enrollment-tokens",
        {
          method: "POST",
          body: JSON.stringify({
            label: newTokenLabel,
            autoApprove: newTokenAutoApprove,
            maxUses: 10,
            expiresInHours: 48,
          }),
        },
        token
      );
      setCreatedRawToken(res.token);
      setNotice("Created new enrollment token.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to create token");
    }
  }

  async function handleDeviceAction(
    deviceId: string,
    action: "approve" | "revoke" | "delete"
  ) {
    setError(null);
    try {
      if (action === "delete") {
        await apiRequest(`/api/devices/${deviceId}`, { method: "DELETE" }, token);
        setSelectedDevice(null);
      } else {
        const updated = await apiRequest<DeviceDto>(
          `/api/devices/${deviceId}/${action}`,
          { method: "POST" },
          token
        );
        if (selectedDevice?.id === deviceId) setSelectedDevice(updated);
      }
      setNotice(`Device ${action} completed.`);
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Action failed");
    }
  }

  async function handleSupportReply(e: React.FormEvent) {
    e.preventDefault();
    if (!selectedTicketId) return;
    setError(null);
    try {
      await apiRequest(
        `/api/support/tickets/${selectedTicketId}/reply`,
        {
          method: "POST",
          body: JSON.stringify({ message: supportReply, action: supportAction || null, close: supportClose }),
        },
        token
      );
      setSupportReply("");
      setSupportAction("");
      setSupportClose(false);
      setNotice("Reply sent.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to send reply");
    }
  }

  async function handleTicketStatus(status: string) {
    if (!selectedTicketId) return;
    setError(null);
    try {
      await apiRequest(
        `/api/support/tickets/${selectedTicketId}/status`,
        { method: "POST", body: JSON.stringify({ status }) },
        token
      );
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to update ticket");
    }
  }

  async function handleCreateTicket(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const created = await apiRequest<SupportTicketDto>(
        "/api/support/tickets",
        { method: "POST", body: JSON.stringify({ subject: newTicketSubject, message: newTicketMessage }) },
        token
      );
      setNewTicketSubject("");
      setNewTicketMessage("");
      setSupportFilter("Open");
      setSelectedTicketId(created.id);
      setNotice("Ticket opened. Voyager support will answer here.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to open ticket");
    }
  }

  async function handleInviteMember(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const added = await apiRequest<MemberDto>(
        "/api/organizations/current/members",
        {
          method: "POST",
          body: JSON.stringify({
            email: inviteEmail,
            fullName: inviteName,
            role: inviteRole,
            temporaryPassword: invitePassword || null,
            grantAllServers: inviteAllServers,
          }),
        },
        token
      );
      setLastAddedUser({
        email: added.email,
        password: added.initialPassword ?? null,
        existing: !!added.existingAccount,
      });
      setInviteEmail("");
      setInviteName("");
      setInvitePassword("");
      setNotice("User added. Give them the login details below.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to invite member");
    }
  }

  async function handleCreatePolicy(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      await apiRequest(
        "/api/policies",
        {
          method: "POST",
          body: JSON.stringify({
            name: policyName,
            description: "Created via Voyager Admin Portal",
            isEnabled: true,
            allowedUserIds: policyUserId ? [policyUserId] : [],
            allowedDeviceIds: [],
            allowedTags: policyTag
              .split(",")
              .map((t) => t.trim())
              .filter(Boolean),
            allowRdp: true,
          }),
        },
        token
      );
      setPolicyName("");
      setPolicyTag("");
      setNotice("Access policy created.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Failed to create policy");
    }
  }

  async function handleActivateLicense(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const updated = await apiRequest<LicenseDto>(
        "/api/licenses/activate",
        {
          method: "POST",
          body: JSON.stringify({ licenseKey: licenseKeyInput }),
        },
        token
      );
      setLicense(updated);
      setNotice("License key activated.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "License activation failed");
    }
  }

  async function handleGenerateCustomerLicense(e: React.FormEvent) {
    e.preventDefault();
    setError(null);
    try {
      const generated = await apiRequest<IssuedLicenseDto>(
        "/api/licenses/generate",
        {
          method: "POST",
          body: JSON.stringify({
            customerName: genCustomerName,
            customerEmail: genCustomerEmail,
            plan: genPlan,
            deviceLimit: genDeviceLimit,
            durationDays: genDays,
            offlineGraceHours: 72,
            allowSelfHosted: genPlan === 4,
            createCompanyAccount: genCreateAccount,
            product: genProduct === 1 ? 1 : 0,
            alsoIssueRdp: genProduct === 2,
            rdpServerLimit: genRdpServers,
            rdpDurationDays: genRdpDays,
            adminPassword: genCreateAccount && genAdminPassword ? genAdminPassword : null,
          }),
        },
        token
      );
      setLastGeneratedKey(generated.licenseKey);
      setLastGeneratedRdpKey(generated.companionLicense?.licenseKey ?? null);
      setLastGeneratedAccount(
        genCreateAccount
          ? {
              email: generated.customerEmail,
              password: generated.initialAdminPassword,
              note: generated.accountNote,
            }
          : null
      );
      setGenCustomerName("");
      setGenCustomerEmail("");
      setGenAdminPassword("");
      setNotice(`Generated license ${generated.licenseKey} for ${generated.customerName}.`);
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "License generation failed");
    }
  }

  async function handleDownloadServerManager() {
    if (!token) return;
    setError(null);
    setDownloadingServerManager(true);
    try {
      await downloadAuthenticated(
        "/api/downloads/remoteapp-server-manager",
        token,
        "Voyager_RemoteApp_Server_Manager.exe"
      );
      setNotice("Download started. Copy the EXE to your Remote Desktop server and run it as Administrator.");
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Download failed");
    } finally {
      setDownloadingServerManager(false);
    }
  }

  async function handleUploadServerManager(e: React.FormEvent) {
    e.preventDefault();
    if (!token || !uploadFile) return;
    setError(null);
    setUploading(true);
    try {
      const form = new FormData();
      form.append("file", uploadFile);
      form.append("version", uploadVersion);
      form.append("notes", uploadNotes);
      const info = await uploadAuthenticated<SoftwarePackageDto>(
        "/api/downloads/remoteapp-server-manager",
        form,
        token
      );
      setServerManagerInfo(info);
      setUploadFile(null);
      setUploadVersion("");
      setUploadNotes("");
      setNotice(`Published RemoteApp Server Manager ${info.version ?? ""}. Customer admins can now update their servers.`);
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Upload failed");
    } finally {
      setUploading(false);
    }
  }

  async function handleRequestRdpUpdate(id: string | null, hostname?: string) {
    if (!token) return;
    const what = id ? `server ${hostname}` : "all outdated servers";
    if (!confirm(`Install Server Manager ${serverManagerInfo?.version ?? ""} on ${what}? It installs within the hour and restarts the Server Manager; published programs and connected users keep working.`)) return;
    setError(null);
    try {
      const res = await apiRequest<{ message: string }>(
        id ? `/api/remoteapp/activations/${id}/request-update` : "/api/remoteapp/activations/request-update",
        { method: "POST" },
        token
      );
      setNotice(res.message);
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Update request failed");
    }
  }

  async function handleRevokeActivation(id: string, hostname: string) {
    if (!confirm(`Deactivate the RemoteApp Server Manager on ${hostname}? It will stop working there until an administrator signs in again.`)) return;
    setError(null);
    try {
      await apiRequest(`/api/remoteapp/activations/${id}/revoke`, { method: "POST" }, token);
      setNotice(`Server ${hostname} deactivated.`);
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Deactivation failed");
    }
  }

  async function handleRevokeIssuedLicense(id: string) {
    setError(null);
    try {
      await apiRequest(`/api/licenses/issued/${id}/revoke`, { method: "POST" }, token);
      setNotice("Issued license revoked.");
      await loadDashboardData();
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Revoke failed");
    }
  }

  async function handleExportDiagnostics() {
    setError(null);
    try {
      const bundle = await apiRequest<unknown>(
        "/api/audit/diagnostics-export",
        {},
        token
      );
      const blob = new Blob([JSON.stringify(bundle, null, 2)], {
        type: "application/json",
      });
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = `voyager-support-diagnostics-${new Date()
        .toISOString()
        .slice(0, 10)}.json`;
      a.click();
      URL.revokeObjectURL(url);
      setNotice("Exported redacted diagnostics bundle.");
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "Export failed");
    }
  }

  async function handleStartMfaSetup() {
    try {
      const setup = await apiRequest<{
        secretBase32: string;
        otpAuthUri: string;
        recoveryCodes: string[];
      }>("/api/auth/mfa/setup", { method: "POST" }, token);
      setMfaSetup(setup);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "MFA setup failed");
    }
  }

  async function handleVerifyMfa() {
    try {
      await apiRequest(
        "/api/auth/mfa/verify",
        { method: "POST", body: JSON.stringify({ code: mfaVerifyInput }) },
        token
      );
      setMfaSetup(null);
      setMfaVerifyInput("");
      setNotice("MFA enabled on your account.");
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : "MFA verification failed");
    }
  }

  if (!auth?.accessToken) {
    return (
      <div className="min-h-screen flex items-center justify-center bg-slate-950 p-6">
        <div className="w-full max-w-md rounded-2xl border border-slate-800 bg-slate-900 p-8 shadow-2xl">
          <div className="flex items-center gap-2 text-sky-400 text-xs font-bold tracking-wider uppercase mb-2">
            <Shield className="w-4 h-4" /> Voyager Remote Access
          </div>
          <h1 className="text-2xl font-bold text-white mb-1">
            {recovery ? "Reset Password" : isRegisterMode ? "Create Organization" : "Admin Portal Sign In"}
          </h1>
          <p className="text-sm text-slate-400 mb-6">
            Manage private WireGuard overlay devices, policies, MFA, and RDP access.
          </p>

          {recovery ? (
            <>
              <PasswordRecovery
                key={`${recovery.email}|${recovery.code ?? ""}`}
                initialEmail={recovery.email}
                initialCode={recovery.code}
                onDone={(doneEmail, message) => {
                  setRecovery(null);
                  setEmail(doneEmail);
                  setPassword("");
                  setError(null);
                  setLoginNotice(message);
                }}
              />
              <button
                onClick={() => setRecovery(null)}
                className="mt-5 text-xs text-sky-400 hover:underline"
              >
                Back to Sign In
              </button>
            </>
          ) : (
          <>
          {error && (
            <div className="mb-4 rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-sm text-red-300">
              {error}
            </div>
          )}
          {loginNotice && !isRegisterMode && (
            <div className="mb-4 rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-sm text-emerald-300">
              {loginNotice}
            </div>
          )}

          <form onSubmit={handleAuthSubmit} className="space-y-4">
            {isRegisterMode && (
              <>
                <div>
                  <label className="block text-xs text-slate-400 mb-1">Full Name</label>
                  <input
                    className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
                    value={fullName}
                    onChange={(e) => setFullName(e.target.value)}
                    required
                  />
                </div>
                <div>
                  <label className="block text-xs text-slate-400 mb-1">Organization Name</label>
                  <input
                    className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
                    value={orgName}
                    onChange={(e) => setOrgName(e.target.value)}
                    required
                  />
                </div>
              </>
            )}

            <div>
              <label className="block text-xs text-slate-400 mb-1">Email</label>
              <input
                type="email"
                className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
                value={email}
                onChange={(e) => setEmail(e.target.value)}
                required
              />
            </div>

            <div>
              <label className="block text-xs text-slate-400 mb-1">Password</label>
              <input
                type="password"
                className="w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 text-sm text-white"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                required
              />
            </div>

            {mfaRequired && (
              <div>
                <label className="block text-xs text-amber-400 mb-1">
                  TOTP 6-Digit MFA Code
                </label>
                <input
                  className="w-full rounded-lg border border-amber-500/50 bg-slate-950 px-3 py-2 text-sm text-white"
                  value={totpCode}
                  onChange={(e) => setTotpCode(e.target.value)}
                  placeholder="123456"
                  required
                />
              </div>
            )}

            <button
              type="submit"
              className="w-full rounded-lg bg-sky-600 hover:bg-sky-500 py-2.5 text-sm font-semibold text-white transition"
            >
              {isRegisterMode ? "Create Organization" : "Sign In"}
            </button>
          </form>

          <div className="mt-5 flex items-center justify-between text-xs text-slate-400">
            <button
              onClick={() => {
                setIsRegisterMode(!isRegisterMode);
                setError(null);
              }}
              className="text-sky-400 hover:underline"
            >
              {isRegisterMode ? "Back to Sign In" : "Create new organization"}
            </button>
            {!isRegisterMode && (
              <button
                onClick={() => {
                  setRecovery({ email });
                  setError(null);
                  setLoginNotice(null);
                }}
                className="text-sky-400 hover:underline"
              >
                Forgot password?
              </button>
            )}
          </div>
          <div className="mt-2 text-right text-[10px] text-slate-600">API: {API_BASE}</div>
          </>
          )}
        </div>
      </div>
    );
  }

  const filteredDevices = devices.filter((d) => {
    const q = deviceSearch.trim().toLowerCase();
    if (!q) return true;
    return (
      d.hostname.toLowerCase().includes(q) ||
      d.displayName.toLowerCase().includes(q) ||
      d.privateOverlayIp.includes(q) ||
      d.tags.some((t) => t.toLowerCase().includes(q))
    );
  });

  const onlineCount = devices.filter((d) => d.status === 2).length;
  const offlineCount = devices.filter((d) => d.status === 3).length;
  const pendingCount = devices.filter((d) => d.status === 0).length;

  return (
    <div className="min-h-screen flex bg-slate-950 text-slate-100">
      {/* Sidebar */}
      <aside className="w-64 border-r border-slate-800 bg-slate-900/70 flex flex-col justify-between p-4">
        <div>
          <div className="flex items-center gap-2.5 px-2 py-2 mb-6">
            <Shield className="w-6 h-6 text-sky-400" />
            <div>
              <div className="font-bold text-sm tracking-wide">VOYAGER</div>
              <div className="text-[11px] text-slate-400">Remote Access Portal</div>
            </div>
          </div>

          <div className="mb-5">
            <label className="text-[11px] text-slate-400 uppercase px-2 block mb-1">
              Organization
            </label>
            <select
              className="w-full rounded-lg border border-slate-700 bg-slate-950 px-2.5 py-2 text-xs text-white"
              value={activeOrgId}
              onChange={(e) => handleSwitchOrg(e.target.value)}
            >
              {auth.organizations.map((o) => (
                <option key={o.organizationId} value={o.organizationId}>
                  {o.organizationName} ({ROLE_LABELS[o.role]})
                </option>
              ))}
            </select>
          </div>

          <nav className="space-y-1 text-sm">
            {(
              [
                ["overview", "Dashboard", Activity],
                ...(isPlatformAdmin ? [["guide", "Sysadmin Guide", BookOpen]] : []),
                ["devices", "Devices", Monitor],
                ["users", "Users & RBAC", Users],
                ["policies", "Access Policies", Lock],
                ["licensing", "Licensing", KeyRound],
                ["audit", "Audit & Logs", FileText],
                ["support", "Support", LifeBuoy],
                ["system", "System & Relays", Server],
              ] as [TabKey, string, React.ElementType][]
            ).map(([key, label, Icon]) => (
              <button
                key={key}
                onClick={() => setTab(key)}
                className={`w-full flex items-center gap-2.5 px-3 py-2 rounded-lg text-left transition ${
                  tab === key
                    ? "bg-sky-600/20 text-sky-300 font-medium border border-sky-500/30"
                    : "text-slate-400 hover:bg-slate-800/60 hover:text-slate-200"
                }`}
              >
                <Icon className="w-4 h-4" />
                {label}
              </button>
            ))}
          </nav>
        </div>

        <div className="border-t border-slate-800 pt-4 space-y-2">
          <div className="px-2 text-xs text-slate-400 truncate">
            {auth.user?.email}
          </div>
          {!auth.user?.mfaEnabled && (
            <button
              onClick={handleStartMfaSetup}
              className="w-full text-left px-2 py-1.5 text-xs text-amber-400 hover:bg-slate-800 rounded"
            >
              Enable TOTP MFA
            </button>
          )}
          <button
            onClick={() => setChangingPassword(true)}
            className="w-full flex items-center gap-2 px-2 py-1.5 text-xs text-slate-400 hover:text-white hover:bg-slate-800 rounded"
          >
            <KeyRound className="w-3.5 h-3.5" /> Change password
          </button>
          <button
            onClick={() => {
              setIsPlatformAdmin(false);
              setTab("overview");
              setError(null);
              setNotice(null);
              setAuth(null);
            }}
            className="w-full flex items-center gap-2 px-2 py-1.5 text-xs text-slate-400 hover:text-white hover:bg-slate-800 rounded"
          >
            <LogOut className="w-3.5 h-3.5" /> Sign Out
          </button>
        </div>
      </aside>

      {/* Main Content */}
      <main className="flex-1 p-6 overflow-y-auto">
        <div className="flex items-center justify-between mb-6">
          <h2 className="text-xl font-bold capitalize">
            {tab === "overview" ? "Operations Dashboard" : tab === "guide" ? "Sysadmin Guide" : tab}
          </h2>
          <div className="flex items-center gap-2">
            <button
              onClick={handleExportDiagnostics}
              className="flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-900 px-3 py-1.5 text-xs hover:bg-slate-800"
            >
              <Download className="w-3.5 h-3.5" /> Export Redacted Diagnostics
            </button>
            <button
              onClick={loadDashboardData}
              className="flex items-center gap-1.5 rounded-lg bg-sky-600 hover:bg-sky-500 px-3 py-1.5 text-xs font-medium text-white"
            >
              <RefreshCw className="w-3.5 h-3.5" /> Refresh
            </button>
          </div>
        </div>

        {error && (
          <div className="mb-4 rounded-lg border border-red-500/40 bg-red-500/10 px-4 py-2.5 text-sm text-red-300 flex justify-between">
            <span>{error}</span>
            <button onClick={() => setError(null)} className="text-xs underline">
              Dismiss
            </button>
          </div>
        )}
        {notice && (
          <div className="mb-4 rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-4 py-2.5 text-sm text-emerald-300 flex justify-between">
            <span>{notice}</span>
            <button onClick={() => setNotice(null)} className="text-xs underline">
              Dismiss
            </button>
          </div>
        )}

        {changingPassword && (
          <ChangePasswordDialog
            token={token}
            onClose={() => setChangingPassword(false)}
            onChanged={(message) => {
              setChangingPassword(false);
              setPassword("");
              setLoginNotice(message);
              setAuth(null);
            }}
          />
        )}
        {vendorResetTarget && (
          <ResetPasswordDialog
            target={vendorResetTarget}
            endpoint={`/api/admin/users/${vendorResetTarget.userId}/reset-password`}
            token={token}
            emailEnabled={resetEmailEnabled}
            allowDisableMfa
            onClose={() => setVendorResetTarget(null)}
          />
        )}
        {deleteCustomerTarget && (
          <DeleteCustomerDialog
            customer={deleteCustomerTarget}
            token={token}
            onClose={() => setDeleteCustomerTarget(null)}
            onDeleted={(message) => {
              setDeleteCustomerTarget(null);
              setNotice(message);
              loadDashboardData();
            }}
          />
        )}
        {resetTarget && (
          <ResetPasswordDialog
            target={resetTarget}
            endpoint={`/api/organizations/current/members/${resetTarget.userId}/reset-password`}
            token={token}
            emailEnabled={resetEmailEnabled}
            allowDisableMfa={myRole === 0}
            onClose={() => setResetTarget(null)}
          />
        )}

        {mfaSetup && (
          <div className="mb-6 rounded-xl border border-amber-500/40 bg-slate-900 p-5">
            <h3 className="font-semibold text-amber-300 mb-2">
              Complete TOTP MFA Setup
            </h3>
            <p className="text-xs text-slate-300 mb-2">
              Add this secret key to Microsoft Authenticator / Google Authenticator:{" "}
              <code className="bg-slate-950 px-2 py-1 rounded text-sky-300">
                {mfaSetup.secretBase32}
              </code>
            </p>
            <p className="text-xs text-slate-400 mb-3">
              Recovery codes: {mfaSetup.recoveryCodes.join(", ")}
            </p>
            <div className="flex gap-2">
              <input
                value={mfaVerifyInput}
                onChange={(e) => setMfaVerifyInput(e.target.value)}
                placeholder="Enter 6-digit code"
                className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
              />
              <button
                onClick={handleVerifyMfa}
                className="rounded bg-amber-600 px-4 py-1.5 text-xs font-semibold text-white"
              >
                Verify & Enable
              </button>
            </div>
          </div>
        )}

        {/* SYSADMIN GUIDE (Voyager platform admins only) */}
        {tab === "guide" && isPlatformAdmin && (
          <VendorGuide onNavigate={setTab} serverManagerVersion={serverManagerInfo?.available ? serverManagerInfo.version : null} />
        )}

        {/* OVERVIEW TAB */}
        {tab === "overview" && (
          <div className="space-y-6">
            <div className="grid grid-cols-1 md:grid-cols-4 gap-4">
              <StatCard label="Total Devices" value={devices.length} />
              <StatCard label="Online" value={onlineCount} tone="emerald" />
              <StatCard label="Pending Approval" value={pendingCount} tone="amber" />
              <StatCard label="Offline" value={offlineCount} tone="slate" />
            </div>

            <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
              <div className="rounded-xl border border-slate-800 bg-slate-900 p-5">
                <h3 className="font-semibold mb-3 text-sm">Recent RDP Connections</h3>
                <div className="space-y-2 text-xs">
                  {connectionEvents.slice(0, 6).map((c) => (
                    <div
                      key={c.id}
                      className="flex items-center justify-between border-b border-slate-800/80 pb-2"
                    >
                      <div>
                        <span className="font-medium text-white">{c.userEmail}</span>{" "}
                        <span className="text-slate-400">
                          → {c.targetDeviceName} ({CONNECTION_TYPE_LABELS[c.connectionType]})
                        </span>
                      </div>
                      <span
                        className={
                          c.result === "Authorized"
                            ? "text-emerald-400"
                            : "text-red-400"
                        }
                      >
                        {c.result}
                      </span>
                    </div>
                  ))}
                  {connectionEvents.length === 0 && (
                    <p className="text-slate-500">No connection events recorded yet.</p>
                  )}
                </div>
              </div>

              <div className="rounded-xl border border-slate-800 bg-slate-900 p-5">
                <h3 className="font-semibold mb-3 text-sm">
                  Control Plane & Relay Health
                </h3>
                {health && (
                  <div className="space-y-2 text-xs">
                    <div className="flex justify-between">
                      <span className="text-slate-400">Control API</span>
                      <span className="text-emerald-400">{health.status}</span>
                    </div>
                    <div className="flex justify-between">
                      <span className="text-slate-400">Database</span>
                      <span>
                        {health.databaseProvider} ({health.databaseHealthy ? "Healthy" : "Down"})
                      </span>
                    </div>
                    {health.relays.map((r) => (
                      <div
                        key={r.name}
                        className="flex justify-between border-t border-slate-800 pt-2"
                      >
                        <span className="text-slate-300">
                          {r.name} ({r.endpoint})
                        </span>
                        <span className={r.healthy ? "text-emerald-400" : "text-amber-400"}>
                          {r.healthy ? "Online" : "Stale"} · {r.activeSessions} sessions
                        </span>
                      </div>
                    ))}
                  </div>
                )}
              </div>
            </div>
          </div>
        )}

        {/* DEVICES TAB */}
        {tab === "devices" && (
          <div className="space-y-6">
            {license && !vpnLicensed && (
              <div className="rounded-xl border border-amber-500/40 bg-amber-500/10 p-4 text-sm text-amber-300">
                Devices belong to the <strong>VPN</strong> product, and your company has no VPN license (RDP only).
                Servers and laptops cannot be enrolled until a VPN license key is activated under Licensing.
              </div>
            )}
            <div className="rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-5">
              <div>
                <h3 className="font-semibold text-sm">
                  Download Software (Server / Target PC &amp; Remote Laptop)
                </h3>
                <p className="text-xs text-slate-400 mt-1">
                  Download and run the installer on the target office server/desktop, and install the Remote Client on your laptop.
                </p>
              </div>

              <div className="grid grid-cols-1 md:grid-cols-2 gap-4">
                <div className="rounded-lg border border-slate-800 bg-slate-950 p-4 space-y-2.5">
                  <div className="text-xs font-semibold text-sky-300 uppercase tracking-wide">
                    1. Target Server / Office Computer
                  </div>
                  <p className="text-xs text-slate-400">
                    Runs unattended as a Windows Service so this server/desktop can be accessed via RDP without a static IP.
                  </p>
                  <a
                    href={`${getApiBase()}/api/downloads/server-setup.zip${createdRawToken ? `?token=${encodeURIComponent(createdRawToken)}` : ""}`}
                    className="inline-flex items-center gap-1.5 rounded-lg bg-sky-600 hover:bg-sky-500 px-3.5 py-2 text-xs font-semibold text-white"
                  >
                    <Download className="w-3.5 h-3.5" />
                    {createdRawToken
                      ? "Download Pre-Configured Server Installer (.zip)"
                      : "Download Server Installer (.zip)"}
                  </a>
                  <div className="text-[11px] text-slate-400">
                    Extract the zip and double-click <code>Install-VoyagerServer.cmd</code>.
                  </div>
                  <div className="text-[11px] text-slate-500">
                    To remove Voyager (VPN and/or RDP Server Manager):{" "}
                    <a href={`${getApiBase()}/api/downloads/uninstaller.zip`} className="text-sky-400 hover:underline">
                      Download Uninstaller (.zip)
                    </a>
                    , extract it and double-click <code>Uninstall-Voyager.cmd</code>.
                  </div>
                </div>

                <div className="rounded-lg border border-slate-800 bg-slate-950 p-4 space-y-2.5">
                  <div className="text-xs font-semibold text-emerald-300 uppercase tracking-wide">
                    2. Remote Laptop / Travel Client
                  </div>
                  <p className="text-xs text-slate-400">
                    Install on any Windows laptop to sign in from anywhere and launch RDP to your approved servers.
                  </p>
                  <div className="flex flex-wrap gap-2">
                    <a
                      href={`${getApiBase()}/api/downloads/Voyager.Desktop.exe`}
                      className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-600 hover:bg-emerald-500 px-3.5 py-2 text-xs font-semibold text-white"
                    >
                      <Download className="w-3.5 h-3.5" /> Download Laptop Client (.exe)
                    </a>
                    <a
                      href={`${getApiBase()}/api/downloads/remote-client.zip`}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-900 hover:bg-slate-800 px-3 py-2 text-xs font-medium text-slate-200"
                    >
                      <Download className="w-3.5 h-3.5" /> .zip
                    </a>
                  </div>
                  <div className="text-[11px] text-slate-400">
                    Double-click <code>Voyager.Desktop.exe</code>, sign in with the login ID &amp; password you create under{" "}
                    <strong>Users</strong>, and click <strong>Connect via RDP</strong>.
                  </div>
                </div>
              </div>

              <div className="border-t border-slate-800 pt-4">
                <div className="text-xs font-semibold text-slate-300 mb-2">
                  Generate Server Enrollment Token (Optional: auto-embeds into the Server Installer download above)
                </div>
                <form onSubmit={handleCreateToken} className="flex flex-wrap gap-3 items-center">
                <input
                  value={newTokenLabel}
                  onChange={(e) => setNewTokenLabel(e.target.value)}
                  placeholder="Token label"
                  className="rounded-lg border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                />
                <label className="flex items-center gap-2 text-xs text-slate-300">
                  <input
                    type="checkbox"
                    checked={newTokenAutoApprove}
                    onChange={(e) => setNewTokenAutoApprove(e.target.checked)}
                  />
                  Auto-approve enrolled devices
                </label>
                <button
                  type="submit"
                  className="flex items-center gap-1 rounded-lg bg-sky-600 px-3 py-1.5 text-xs font-semibold text-white"
                >
                  <Plus className="w-3.5 h-3.5" /> Generate Enrollment Token
                </button>
              </form>
              </div>

              {createdRawToken && (
                <div className="mt-4 rounded-lg border border-sky-500/40 bg-slate-950 p-3 text-xs space-y-2">
                  <div className="text-sky-300 font-semibold">
                    Enrollment Token: <code>{createdRawToken}</code>
                  </div>
                  <div className="text-slate-300">
                    Click <strong>Download Pre-Configured Server Installer (.zip)</strong> above — this token is already embedded inside the download, or copy it below if running <code>Install-VoyagerServer.cmd</code> manually.
                  </div>
                  <div className="flex flex-wrap items-center gap-4 pt-1">
                    <button
                      type="button"
                      onClick={() => navigator.clipboard.writeText(createdRawToken)}
                      className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                    >
                      <Copy className="w-3 h-3" /> Copy Token
                    </button>
                    <a
                      href={`${getApiBase()}/api/downloads/server-setup.zip?token=${encodeURIComponent(createdRawToken)}`}
                      className="inline-flex items-center gap-1 text-emerald-400 hover:underline"
                    >
                      <Download className="w-3 h-3" /> Direct Server Setup Link (with token)
                    </a>
                  </div>
                </div>
              )}
            </div>

            <div className="flex gap-3">
              <input
                value={deviceSearch}
                onChange={(e) => setDeviceSearch(e.target.value)}
                placeholder="Search hostname, overlay IP, or tag..."
                className="w-full max-w-md rounded-lg border border-slate-700 bg-slate-900 px-3 py-2 text-sm"
              />
            </div>

            {(() => {
              const outdated = agentManifest
                ? devices.filter((d) => d.status !== 4 && isNewerVersion(agentManifest.version, d.agentVersion)).length
                : 0;
              return canManageUsers && outdated > 0 ? (
                <div className="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-amber-500/30 bg-amber-500/5 px-4 py-3 text-xs">
                  <span className="text-amber-200">
                    {outdated} server agent(s) can be updated to v{agentManifest!.version}
                    {agentManifest!.releaseNotes ? ` - ${agentManifest!.releaseNotes.replace(/\.+$/, "")}` : ""}.
                  </span>
                  <button
                    onClick={async () => {
                      await handlePushFleetUpdate();
                      loadDashboardData();
                    }}
                    className="rounded-lg bg-sky-600 hover:bg-sky-500 px-3 py-1.5 font-semibold text-white"
                  >
                    Update all outdated
                  </button>
                </div>
              ) : null;
            })()}
            <div className="rounded-xl border border-slate-800 bg-slate-900 overflow-hidden">
              <table className="w-full text-left text-xs">
                <thead className="bg-slate-950 text-slate-400 uppercase">
                  <tr>
                    <th className="p-3">Device</th>
                    <th className="p-3">Status</th>
                    <th className="p-3">Private IP</th>
                    <th className="p-3">Path</th>
                    <th className="p-3">OS / Agent</th>
                    <th className="p-3 text-right">Actions</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-800">
                  {filteredDevices.map((d) => (
                    <tr
                      key={d.id}
                      onClick={() => setSelectedDevice(d)}
                      className="hover:bg-slate-800/50 cursor-pointer"
                    >
                      <td className="p-3">
                        <div className="font-semibold text-white">{d.displayName}</div>
                        <div className="text-slate-400">{d.hostname}</div>
                      </td>
                      <td className="p-3">
                        <StatusBadge status={d.status} />
                      </td>
                      <td className="p-3 font-mono text-sky-300">{d.privateOverlayIp}</td>
                      <td className="p-3">{CONNECTION_TYPE_LABELS[d.connectionType]}</td>
                      <td className="p-3 text-slate-400">
                        {d.osVersion} · v{d.agentVersion}
                        {agentManifest && isNewerVersion(agentManifest.version, d.agentVersion) && d.status !== 4 && (
                          <span className="ml-2 rounded bg-amber-500/20 px-1.5 py-0.5 text-[10px] text-amber-300">
                            Update v{agentManifest.version}
                          </span>
                        )}
                      </td>
                      <td
                        className="p-3 text-right space-x-2"
                        onClick={(e) => e.stopPropagation()}
                      >
                        {agentManifest && isNewerVersion(agentManifest.version, d.agentVersion) && d.status !== 4 && (
                          <button
                            onClick={() => handlePushDeviceUpdate(d.id)}
                            className="rounded bg-sky-600 px-2.5 py-1 text-white"
                          >
                            Update Agent
                          </button>
                        )}
                        {d.status === 0 && (
                          <button
                            onClick={() => handleDeviceAction(d.id, "approve")}
                            className="rounded bg-emerald-600 px-2.5 py-1 text-white"
                          >
                            Approve
                          </button>
                        )}
                        {d.status !== 4 && (
                          <button
                            onClick={() => handleDeviceAction(d.id, "revoke")}
                            className="rounded bg-amber-600/80 px-2.5 py-1 text-white"
                          >
                            Revoke
                          </button>
                        )}
                        <button
                          onClick={() => handleDeviceAction(d.id, "delete")}
                          className="rounded bg-red-600/70 px-2 py-1 text-white"
                        >
                          Remove
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            {selectedDevice && (
              <div className="rounded-xl border border-sky-500/30 bg-slate-900 p-5 text-xs space-y-2">
                <div className="flex justify-between items-center">
                  <h4 className="font-bold text-sm text-white">
                    Device Details: {selectedDevice.displayName}
                  </h4>
                  <button
                    onClick={() => setSelectedDevice(null)}
                    className="text-slate-400 hover:text-white"
                  >
                    Close
                  </button>
                </div>
                <div className="grid grid-cols-2 md:grid-cols-4 gap-3 pt-2">
                  <div>
                    <span className="text-slate-400 block">Hostname</span>
                    {selectedDevice.hostname}
                  </div>
                  <div>
                    <span className="text-slate-400 block">Private Overlay IP</span>
                    <span className="font-mono text-sky-300">
                      {selectedDevice.privateOverlayIp}
                    </span>
                  </div>
                  <div>
                    <span className="text-slate-400 block">NAT / Connection</span>
                    {selectedDevice.natType || "Unknown"} ({CONNECTION_TYPE_LABELS[selectedDevice.connectionType]})
                  </div>
                  <div>
                    <span className="text-slate-400 block">Last Seen</span>
                    {selectedDevice.lastSeen
                      ? new Date(selectedDevice.lastSeen).toLocaleString()
                      : "Never"}
                  </div>
                </div>
                <div className="pt-1">
                  <span className="text-slate-400">WireGuard Public Key: </span>
                  <code className="text-slate-200">{selectedDevice.wireGuardPublicKey}</code>
                </div>
                <div>
                  <span className="text-slate-400">Tags: </span>
                  {selectedDevice.tags.join(", ") || "None"}
                </div>
              </div>
            )}

            {tokens.length > 0 && (
              <div className="rounded-xl border border-slate-800 bg-slate-900 p-5">
                <h3 className="font-semibold text-sm mb-3">Active Enrollment Tokens</h3>
                <div className="space-y-2 text-xs">
                  {tokens.map((t) => (
                    <div key={t.id} className="flex justify-between border-b border-slate-800 pb-2">
                      <span>
                        {t.label} (<code className="text-sky-300">{t.token}</code>) · AutoApprove:{" "}
                        {t.autoApprove ? "Yes" : "No"}
                      </span>
                      <span className="text-slate-400">
                        Uses {t.usesCount}/{t.maxUses}
                      </span>
                    </div>
                  ))}
                </div>
              </div>
            )}
          </div>
        )}

        {/* USERS TAB */}
        {tab === "users" && (
          <div className="space-y-6">
            <form
              onSubmit={handleInviteMember}
              className="rounded-xl border border-slate-800 bg-slate-900 p-5 flex flex-wrap gap-3 items-end"
            >
              <div>
                <label className="block text-xs text-slate-400 mb-1">Email</label>
                <input
                  value={inviteEmail}
                  onChange={(e) => setInviteEmail(e.target.value)}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                  required
                />
              </div>
              <div>
                <label className="block text-xs text-slate-400 mb-1">Full Name</label>
                <input
                  value={inviteName}
                  onChange={(e) => setInviteName(e.target.value)}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                  required
                />
              </div>
              <div>
                <label className="block text-xs text-slate-400 mb-1">Role</label>
                <select
                  value={inviteRole}
                  onChange={(e) => setInviteRole(Number(e.target.value))}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                >
                  {Object.entries(ROLE_LABELS).map(([k, v]) => (
                    <option key={k} value={k}>
                      {v}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="block text-xs text-slate-400 mb-1">Password</label>
                <input
                  type="text"
                  value={invitePassword}
                  onChange={(e) => setInvitePassword(e.target.value)}
                  placeholder="blank = auto-generate"
                  minLength={8}
                  autoComplete="new-password"
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                />
              </div>
              <label className="flex items-center gap-2 text-xs text-slate-300 pb-2">
                <input
                  type="checkbox"
                  checked={inviteAllServers}
                  onChange={(e) => setInviteAllServers(e.target.checked)}
                />
                Can connect to all servers
              </label>
              <button
                type="submit"
                className="rounded-lg bg-sky-600 px-4 py-2 text-xs font-semibold text-white"
              >
                Add User
              </button>
              <p className="basis-full text-[11px] text-slate-500">
                Users sign in to the <strong>VPN Client App</strong> on their PC with this email and password. Without
                &quot;all servers&quot;, grant access per server under <strong>Policies</strong>.
              </p>
            </form>

            {lastAddedUser && (
              <div className="rounded-xl border border-emerald-500/40 bg-emerald-500/5 p-4 text-sm space-y-2">
                <div className="font-semibold text-emerald-300">Client login details</div>
                <div className="text-xs">
                  Login ID: <code className="text-slate-100">{lastAddedUser.email}</code>
                </div>
                {lastAddedUser.existing ? (
                  <div className="text-xs text-slate-400">
                    This person already had a Voyager account and signs in with their existing password.
                  </div>
                ) : (
                  <div className="text-xs">
                    Password (shown once): <code className="text-slate-100">{lastAddedUser.password}</code>
                  </div>
                )}
                <div className="flex flex-wrap gap-3 text-xs pt-1">
                  {!lastAddedUser.existing && (
                    <button
                      type="button"
                      onClick={() =>
                        navigator.clipboard.writeText(
                          `Voyager VPN login\nDownload the client: ${getApiBase()}/api/downloads/Voyager.Desktop.exe\n` +
                            `Login ID: ${lastAddedUser.email}\nPassword: ${lastAddedUser.password}`
                        )
                      }
                      className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                    >
                      <Copy className="w-3 h-3" /> Copy login details
                    </button>
                  )}
                  <a
                    href={`${getApiBase()}/api/downloads/Voyager.Desktop.exe`}
                    className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                  >
                    <Download className="w-3 h-3" /> VPN Client App (.exe)
                  </a>
                  <button
                    type="button"
                    onClick={() => setLastAddedUser(null)}
                    className="text-slate-500 hover:text-slate-300"
                  >
                    Dismiss
                  </button>
                </div>
              </div>
            )}

            <div className="rounded-xl border border-slate-800 bg-slate-900 overflow-hidden">
              <table className="w-full text-left text-xs">
                <thead className="bg-slate-950 text-slate-400 uppercase">
                  <tr>
                    <th className="p-3">User</th>
                    <th className="p-3">Role</th>
                    <th className="p-3">MFA</th>
                    <th className="p-3">Status</th>
                    {canManageUsers && <th className="p-3"></th>}
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-800">
                  {members.map((m) => (
                    <tr key={m.userId}>
                      <td className="p-3">
                        <div className="font-semibold text-white">{m.fullName}</div>
                        <div className="text-slate-400">{m.email}</div>
                      </td>
                      <td className="p-3">{ROLE_LABELS[m.role]}</td>
                      <td className="p-3">
                        {m.mfaEnabled ? (
                          <span className="text-emerald-400">Enabled</span>
                        ) : (
                          <span className="text-amber-400">Not Configured</span>
                        )}
                      </td>
                      <td className="p-3">{m.status}</td>
                      {canManageUsers && (
                        <td className="p-3 text-right">
                          {m.userId !== auth.user?.id && (
                            <button
                              onClick={() => setResetTarget({ userId: m.userId, email: m.email, fullName: m.fullName })}
                              className="text-sky-400 hover:underline"
                            >
                              Reset password
                            </button>
                          )}
                        </td>
                      )}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            {isPlatformAdmin && <CustomerAccountsPanel token={token} emailEnabled={resetEmailEnabled} />}
          </div>
        )}

        {/* POLICIES TAB */}
        {tab === "policies" && (
          <div className="space-y-6">
            <form
              onSubmit={handleCreatePolicy}
              className="rounded-xl border border-slate-800 bg-slate-900 p-5 flex flex-wrap gap-3 items-end"
            >
              <div>
                <label className="block text-xs text-slate-400 mb-1">Policy Name</label>
                <input
                  value={policyName}
                  onChange={(e) => setPolicyName(e.target.value)}
                  placeholder="e.g. Support -> Production"
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                  required
                />
              </div>
              <div>
                <label className="block text-xs text-slate-400 mb-1">User</label>
                <select
                  value={policyUserId}
                  onChange={(e) => setPolicyUserId(e.target.value)}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                  required
                >
                  <option value="">Select user...</option>
                  {members.map((m) => (
                    <option key={m.userId} value={m.userId}>
                      {m.email}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="block text-xs text-slate-400 mb-1">
                  Allowed Device Tags (comma-separated)
                </label>
                <input
                  value={policyTag}
                  onChange={(e) => setPolicyTag(e.target.value)}
                  placeholder="finance, production"
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-1.5 text-sm"
                />
              </div>
              <button
                type="submit"
                className="rounded-lg bg-sky-600 px-4 py-2 text-xs font-semibold text-white"
              >
                Create Policy
              </button>
            </form>

            <div className="space-y-3">
              {policies.map((p) => (
                <div
                  key={p.id}
                  className="rounded-xl border border-slate-800 bg-slate-900 p-4 flex justify-between items-center text-xs"
                >
                  <div>
                    <div className="font-semibold text-sm text-white">{p.name}</div>
                    <div className="text-slate-400">
                      Users: {p.allowedUserIds.length} · Tags:{" "}
                      {p.allowedTags.join(", ") || "None"} · Devices:{" "}
                      {p.allowedDeviceIds.length}
                    </div>
                  </div>
                  <button
                    onClick={async () => {
                      await apiRequest(`/api/policies/${p.id}`, { method: "DELETE" }, token);
                      await loadDashboardData();
                    }}
                    className="text-red-400 hover:text-red-300 flex items-center gap-1"
                  >
                    <Trash2 className="w-3.5 h-3.5" /> Delete
                  </button>
                </div>
              ))}
            </div>
          </div>
        )}

        {/* LICENSING TAB */}
        {tab === "licensing" && license && (
          <div className="space-y-6 max-w-4xl">
            {/* PRODUCTS: two separately licensed products, each with its own software */}
            <div className="grid grid-cols-1 md:grid-cols-2 gap-6">
              <div className="rounded-xl border border-sky-500/30 bg-slate-900 p-5 space-y-3 text-sm">
                <div className="flex items-start justify-between gap-2">
                  <div>
                    <div className="text-[11px] font-semibold uppercase tracking-wide text-sky-400">Product 1</div>
                    <h3 className="font-semibold text-base">Voyager VPN – Remote Access</h3>
                  </div>
                  <span
                    className={`rounded-full px-2 py-0.5 text-[11px] font-semibold ${
                      vpnLicensed && license.status !== 4 && license.status !== 3
                        ? "bg-emerald-500/15 text-emerald-300"
                        : "bg-red-500/15 text-red-300"
                    }`}
                  >
                    {vpnLicensed ? LICENSE_STATUS_LABELS[license.status] : "Not licensed"}
                  </span>
                </div>
                <p className="text-xs text-slate-400">
                  No port forwarding, no static IP. Install the server software on your office server; your users
                  connect from anywhere with the client app (peer-to-peer WireGuard, relay fallback).
                </p>
                {vpnLicensed ? (
                  <>
                    <div className="text-xs text-slate-300">
                      {license.activeDevices} / {license.deviceLimit} devices · valid until{" "}
                      {new Date(license.expiresAt).toLocaleDateString()}
                    </div>
                    <div className="flex flex-wrap gap-2">
                      <a
                        href={`${getApiBase()}/api/downloads/server-setup.zip`}
                        className="inline-flex items-center gap-1.5 rounded-lg bg-sky-600 hover:bg-sky-500 px-3 py-2 text-xs font-semibold text-white"
                      >
                        <Download className="w-3.5 h-3.5" /> VPN Server Software (.zip)
                      </a>
                      <a
                        href={`${getApiBase()}/api/downloads/Voyager.Desktop.exe`}
                        className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-600 hover:bg-emerald-500 px-3 py-2 text-xs font-semibold text-white"
                      >
                        <Download className="w-3.5 h-3.5" /> VPN Client App (.exe)
                      </a>
                    </div>
                    <div className="text-[11px] text-slate-500">
                      Create an enrollment token under <strong>Devices</strong> to get a pre-configured server installer.
                    </div>
                  </>
                ) : (
                  <div className="rounded-lg border border-amber-500/40 bg-amber-500/10 p-2.5 text-xs text-amber-300">
                    Your company is not licensed for the VPN. Contact Voyager for a VPN license key (VOY-BIZ-…).
                  </div>
                )}
              </div>

              <div className="rounded-xl border border-violet-500/30 bg-slate-900 p-5 space-y-3 text-sm">
                <div className="flex items-start justify-between gap-2">
                  <div>
                    <div className="text-[11px] font-semibold uppercase tracking-wide text-violet-400">Product 2</div>
                    <h3 className="font-semibold text-base">Voyager RDP – RemoteApp Server</h3>
                  </div>
                  <span
                    className={`rounded-full px-2 py-0.5 text-[11px] font-semibold ${
                      rdpLicense?.status === "Active" || rdpLicense?.status === "GracePeriod"
                        ? "bg-emerald-500/15 text-emerald-300"
                        : "bg-red-500/15 text-red-300"
                    }`}
                  >
                    {rdpLicense?.hasLicense ? rdpLicense.status : "Not licensed"}
                  </span>
                </div>
                <p className="text-xs text-slate-400">
                  Publish Windows programs from your Remote Desktop server as RemoteApps. Users get a client installer
                  and open the programs like local apps.
                </p>
                {rdpLicense?.hasLicense ? (
                  <>
                    <div className="text-xs text-slate-300">
                      {rdpLicense.activeServers} / {rdpLicense.serverLimit} servers · valid until{" "}
                      {rdpLicense.expiresAt ? new Date(rdpLicense.expiresAt).toLocaleDateString() : "-"}
                    </div>
                    <button
                      type="button"
                      onClick={handleDownloadServerManager}
                      disabled={!serverManagerInfo?.downloadAllowed || downloadingServerManager}
                      className="inline-flex items-center gap-1.5 rounded-lg bg-violet-600 hover:bg-violet-500 disabled:bg-slate-700 disabled:text-slate-400 px-3 py-2 text-xs font-semibold text-white"
                    >
                      <Download className="w-3.5 h-3.5" />
                      {downloadingServerManager ? "Downloading..." : "RDP Server Manager (.exe)"}
                    </button>
                    <div className="text-[11px] text-slate-500">
                      The client installer for your users is generated by the Server Manager on your server.
                    </div>
                  </>
                ) : (
                  <div className="rounded-lg border border-amber-500/40 bg-amber-500/10 p-2.5 text-xs text-amber-300">
                    Your company is not licensed for RDP. Contact Voyager for an RDP license key (VOY-RDP-…).
                  </div>
                )}
              </div>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-2 gap-6">
              <div className="rounded-xl border border-slate-800 bg-slate-900 p-6 space-y-3 text-sm">
                <h3 className="font-semibold text-base mb-1">VPN License (Remote Access)</h3>
                {!vpnLicensed ? (
                  <div className="text-xs text-slate-400">
                    No VPN license. This company is licensed for RDP only.
                  </div>
                ) : (
                <>
                <div className="flex justify-between">
                  <span className="text-slate-400">Current Plan</span>
                  <span className="font-bold text-sky-300">
                    {LICENSE_PLAN_LABELS[license.plan]}
                  </span>
                </div>
                <div className="flex justify-between">
                  <span className="text-slate-400">Status</span>
                  <span className="font-semibold text-emerald-400">
                    {LICENSE_STATUS_LABELS[license.status]}
                  </span>
                </div>
                <div className="flex justify-between">
                  <span className="text-slate-400">Device Quota</span>
                  <span>
                    {license.activeDevices} / {license.deviceLimit} devices
                  </span>
                </div>
                <div className="flex justify-between">
                  <span className="text-slate-400">License Key</span>
                  <code className="text-slate-300">{license.maskedKey}</code>
                </div>
                <div className="flex justify-between">
                  <span className="text-slate-400">Expires</span>
                  <span>{new Date(license.expiresAt).toLocaleDateString()}</span>
                </div>
                </>
                )}
              </div>

              <form
                onSubmit={handleActivateLicense}
                className="rounded-xl border border-slate-800 bg-slate-900 p-6 space-y-3"
              >
                <h3 className="font-semibold text-base">Activate License Key (VPN or RDP)</h3>
                <p className="text-xs text-slate-400">
                  Paste a key from Voyager: <code>VOY-BIZ-…</code> / <code>VOY-SB-…</code> keys activate the VPN license,{" "}
                  <code>VOY-RDP-…</code> keys activate the RDP license (RemoteApp Server Manager).
                </p>
                <div className="flex gap-2 pt-2">
                  <input
                    value={licenseKeyInput}
                    onChange={(e) => setLicenseKeyInput(e.target.value)}
                    className="flex-1 rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm font-mono"
                  />
                  <button
                    type="submit"
                    className="rounded-lg bg-sky-600 px-4 py-2 text-xs font-semibold text-white"
                  >
                    Activate
                  </button>
                </div>
              </form>
            </div>

            {/* REMOTEAPP SERVER MANAGER: licensed download + activated servers */}
            <div className="rounded-xl border border-slate-800 bg-slate-900 p-6 space-y-4 text-sm">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div>
                  <h3 className="font-semibold text-base">RDP License – RemoteApp Server Manager</h3>
                  <p className="text-xs text-slate-400 mt-1 max-w-xl">
                    Publish programs on your Remote Desktop server and generate the client installer for your users.
                    Run it on the server as Administrator and sign in with this same portal login (email + password).
                  </p>
                </div>
                <button
                  type="button"
                  onClick={handleDownloadServerManager}
                  disabled={!serverManagerInfo?.downloadAllowed || downloadingServerManager}
                  className="inline-flex items-center gap-1.5 rounded-lg bg-sky-600 hover:bg-sky-500 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2 text-xs font-semibold text-white"
                >
                  <Download className="w-3.5 h-3.5" />
                  {downloadingServerManager ? "Downloading..." : "Download Server Manager (.exe)"}
                </button>
              </div>

              <div className="grid grid-cols-2 md:grid-cols-4 gap-3 text-xs">
                <div className="rounded-lg bg-slate-950 border border-slate-800 p-3">
                  <div className="text-slate-400">Status</div>
                  <div
                    className={`font-semibold ${
                      rdpLicense?.status === "Active"
                        ? "text-emerald-400"
                        : rdpLicense?.status === "GracePeriod"
                        ? "text-amber-400"
                        : "text-red-400"
                    }`}
                  >
                    {rdpLicense?.hasLicense ? rdpLicense.status : "No RDP license"}
                  </div>
                </div>
                <div className="rounded-lg bg-slate-950 border border-slate-800 p-3">
                  <div className="text-slate-400">Servers</div>
                  <div className="font-semibold">
                    {rdpLicense?.activeServers ?? 0} / {rdpLicense?.serverLimit ?? 0}
                  </div>
                </div>
                <div className="rounded-lg bg-slate-950 border border-slate-800 p-3">
                  <div className="text-slate-400">Valid until</div>
                  <div className="font-semibold">
                    {rdpLicense?.expiresAt ? new Date(rdpLicense.expiresAt).toLocaleDateString() : "-"}
                  </div>
                </div>
                <div className="rounded-lg bg-slate-950 border border-slate-800 p-3">
                  <div className="text-slate-400">License key</div>
                  <code className="text-slate-300">{rdpLicense?.maskedKey ?? "-"}</code>
                </div>
              </div>

              {serverManagerInfo && !serverManagerInfo.downloadAllowed && serverManagerInfo.downloadBlockedReason && (
                <div className="rounded-lg border border-amber-500/40 bg-amber-500/10 p-3 text-xs text-amber-300">
                  {serverManagerInfo.downloadBlockedReason}
                </div>
              )}

              {serverManagerInfo?.available && (
                <div className="text-xs text-slate-400 space-y-0.5">
                  <div>
                    Version <span className="text-slate-200">{serverManagerInfo.version ?? "-"}</span>
                    {serverManagerInfo.updatedAt && <> · published {new Date(serverManagerInfo.updatedAt).toLocaleDateString()}</>}
                    {" "}· {(serverManagerInfo.sizeBytes / (1024 * 1024)).toFixed(1)} MB
                  </div>
                  {serverManagerInfo.sha256 && (
                    <div className="break-all">
                      SHA-256: <code className="text-slate-300">{serverManagerInfo.sha256}</code>
                    </div>
                  )}
                </div>
              )}

              <ol className="list-decimal list-inside text-xs text-slate-300 space-y-1">
                <li>Download the Server Manager and copy it to your Remote Desktop server.</li>
                <li>Run it (it asks for Administrator rights) and sign in with your company admin email &amp; password.</li>
                <li>Publish your programs, then click <strong>Generate Client Installer</strong> and give it to your users.</li>
              </ol>
              <p className="text-xs text-slate-500">
                The license period is checked online every few hours. The server keeps working offline for up to{" "}
                {rdpLicense?.offlineGraceHours ?? 72} hours. Each activated server uses one slot of your RDP
                license ({rdpLicense?.serverLimit ?? 0} servers). The RDP license is separate from the VPN license.
              </p>

              <div>
                <div className="flex flex-wrap items-center justify-between gap-2 mb-2">
                  <h4 className="font-semibold text-xs uppercase text-slate-400">
                    Activated servers ({remoteActivations.filter((a) => !a.revoked).length} / {rdpLicense?.serverLimit ?? 0})
                  </h4>
                  {remoteActivations.some((a) => a.updateAvailable && !a.updateRequested) && (
                    <button
                      onClick={() => handleRequestRdpUpdate(null)}
                      className="rounded bg-emerald-600 hover:bg-emerald-500 px-3 py-1 text-xs font-semibold text-white"
                    >
                      Update all to v{serverManagerInfo?.version} (
                      {remoteActivations.filter((a) => a.updateAvailable).length})
                    </button>
                  )}
                </div>
                {remoteActivations.length === 0 ? (
                  <div className="text-xs text-slate-500">No server has been activated yet.</div>
                ) : (
                  <table className="w-full text-left text-xs">
                    <thead className="text-slate-400 uppercase">
                      <tr>
                        <th className="py-2">Server</th>
                        <th className="py-2">Activated by</th>
                        <th className="py-2">Last check</th>
                        <th className="py-2">Version</th>
                        <th className="py-2 text-right">Actions</th>
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-slate-800">
                      {remoteActivations.map((a) => (
                        <tr key={a.id} className={a.revoked ? "opacity-50" : ""}>
                          <td className="py-2 font-medium text-white">{a.hostname}</td>
                          <td className="py-2">{a.activatedByEmail}</td>
                          <td className="py-2">
                            {a.lastValidatedAt ? new Date(a.lastValidatedAt).toLocaleString() : "-"}
                            <div className="text-slate-500">{a.lastIp}</div>
                          </td>
                          <td className="py-2">
                            <span className="font-medium text-slate-200">{a.appVersion ? `v${a.appVersion}` : "-"}</span>
                            {a.updateRequested ? (
                              <span className="ml-2 rounded-full bg-sky-500/15 px-2 py-0.5 text-[11px] text-sky-300">
                                Updating to v{serverManagerInfo?.version}
                              </span>
                            ) : a.updateAvailable ? (
                              <span className="ml-2 rounded-full bg-amber-500/15 px-2 py-0.5 text-[11px] text-amber-300">
                                v{serverManagerInfo?.version} available
                              </span>
                            ) : (
                              !a.revoked && a.appVersion && <span className="ml-2 text-[11px] text-emerald-400">up to date</span>
                            )}
                            {a.previousVersion && a.versionChangedAt && (
                              <div className="text-slate-500">
                                Updated from v{a.previousVersion} on {new Date(a.versionChangedAt).toLocaleDateString()}
                              </div>
                            )}
                          </td>
                          <td className="py-2 text-right space-x-1.5 whitespace-nowrap">
                            {a.revoked ? (
                              <span className="text-slate-500">Deactivated</span>
                            ) : (
                              <>
                                {a.updateAvailable && !a.updateRequested && (
                                  <button
                                    onClick={() => handleRequestRdpUpdate(a.id, a.hostname)}
                                    className="rounded bg-emerald-600 hover:bg-emerald-500 px-2.5 py-1 text-white"
                                  >
                                    Update
                                  </button>
                                )}
                                <button
                                  onClick={() => handleRevokeActivation(a.id, a.hostname)}
                                  className="rounded bg-red-600/70 px-2.5 py-1 text-white"
                                >
                                  Deactivate
                                </button>
                              </>
                            )}
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )}
                {remoteActivations.some((a) => a.updateRequested) && (
                  <p className="mt-2 text-[11px] text-slate-500">
                    Servers install a requested update within the hour, even when the Server Manager window is closed (it must be
                    v1.3.0 or newer; older servers need one manual update under Support &amp; Updates).
                  </p>
                )}
              </div>

              {rdpHistory.length > 0 && (
                <div>
                  <h4 className="font-semibold text-xs uppercase text-slate-400 mb-2">Recent Server Manager versions</h4>
                  <table className="w-full text-left text-xs">
                    <thead className="text-slate-400 uppercase">
                      <tr>
                        <th className="py-1.5">Version</th>
                        <th className="py-1.5">Released</th>
                        <th className="py-1.5">What&apos;s new</th>
                        {isPlatformAdmin && <th className="py-1.5">Published by</th>}
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-slate-800">
                      {rdpHistory.slice(0, 5).map((r, i) => (
                        <tr key={r.version + r.publishedAt}>
                          <td className="py-1.5 font-medium text-white">
                            v{r.version}
                            {i === 0 && (
                              <span className="ml-2 rounded-full bg-emerald-500/15 px-2 py-0.5 text-[11px] text-emerald-300">latest</span>
                            )}
                          </td>
                          <td className="py-1.5 text-slate-300">{new Date(r.publishedAt).toLocaleDateString()}</td>
                          <td className="py-1.5 text-slate-400">{r.notes || "-"}</td>
                          {isPlatformAdmin && <td className="py-1.5 text-slate-500">{r.publishedBy}</td>}
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}

              {isPlatformAdmin && (
                <form
                  onSubmit={handleUploadServerManager}
                  className="rounded-lg border border-slate-700 bg-slate-950 p-4 space-y-2"
                >
                  <div className="font-semibold text-xs">Publish new build (vendor only)</div>
                  <div className="flex flex-wrap items-center gap-2 text-xs">
                    <input
                      type="file"
                      accept=".exe"
                      onChange={(e) => setUploadFile(e.target.files?.[0] ?? null)}
                      className="text-xs text-slate-300"
                    />
                    <input
                      value={uploadVersion}
                      onChange={(e) => setUploadVersion(e.target.value)}
                      placeholder={serverManagerInfo?.version ? `> ${serverManagerInfo.version}` : "Version"}
                      className="rounded border border-slate-700 bg-slate-900 px-2 py-1.5 w-24"
                    />
                    <input
                      value={uploadNotes}
                      onChange={(e) => setUploadNotes(e.target.value)}
                      placeholder="What's new (shown to customers)"
                      maxLength={300}
                      className="rounded border border-slate-700 bg-slate-900 px-2 py-1.5 flex-1 min-w-[200px]"
                    />
                    <button
                      type="submit"
                      disabled={!uploadFile || !uploadVersion.trim() || uploading}
                      className="inline-flex items-center gap-1 rounded bg-emerald-600 hover:bg-emerald-500 disabled:bg-slate-700 px-3 py-1.5 font-semibold text-white"
                    >
                      <Upload className="w-3 h-3" /> {uploading ? "Uploading..." : "Upload"}
                    </button>
                  </div>
                  <div className="text-xs text-slate-500">
                    Raise <code>APP_VERSION</code> in <code>voyager_build\voyager_license.py</code>, build with{" "}
                    <code>build_exe.bat</code> and upload <code>dist\Voyager_RemoteApp_Server_Manager.exe</code> with that version.
                    Every build needs a higher version than{" "}
                    {serverManagerInfo?.version ? <strong>v{serverManagerInfo.version}</strong> : "the last one"}; the version
                    built into the EXE must match.
                  </div>
                </form>
              )}
            </div>


            {/* CUSTOMER LICENSE GENERATOR (vendor only) */}
            {isPlatformAdmin && (
            <form
              onSubmit={handleGenerateCustomerLicense}
              className="rounded-xl border border-slate-800 bg-slate-900 p-6 space-y-4"
            >
              <div>
                <h3 className="font-semibold text-base">Generate License Key for Customer</h3>
                <p className="text-xs text-slate-400">
                  VPN and RDP are separate licenses. A customer who needs both gets two keys (generate the second one
                  with the same email: it is added to their existing company).
                </p>
              </div>
              <div className="flex gap-2 text-xs">
                {[
                  [0, "VPN only (Remote Access, no port forwarding)"],
                  [1, "RDP only (RemoteApp Server Manager)"],
                  [2, "VPN + RDP (both)"],
                ].map(([value, label]) => (
                  <button
                    key={value}
                    type="button"
                    onClick={() => setGenProduct(value as number)}
                    className={`rounded-lg border px-3 py-2 font-semibold ${
                      genProduct === value
                        ? "border-sky-500 bg-sky-600/20 text-sky-300"
                        : "border-slate-700 text-slate-400 hover:text-slate-200"
                    }`}
                  >
                    {label}
                  </button>
                ))}
              </div>
              <div className="grid grid-cols-1 md:grid-cols-5 gap-3 text-xs">
                <input
                  value={genCustomerName}
                  onChange={(e) => setGenCustomerName(e.target.value)}
                  placeholder="Customer Name"
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                  required
                />
                <input
                  type="email"
                  value={genCustomerEmail}
                  onChange={(e) => setGenCustomerEmail(e.target.value)}
                  placeholder="Customer Email"
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                  required
                />
                <select
                  value={genPlan}
                  onChange={(e) => setGenPlan(Number(e.target.value))}
                  disabled={genProduct === 1}
                  title={genProduct === 1 ? "Plans apply to VPN licenses only" : undefined}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm disabled:opacity-40"
                >
                  <option value={1}>Small Business</option>
                  <option value={2}>Business</option>
                  <option value={3}>MSP / Reseller</option>
                  <option value={4}>Self-Hosted</option>
                </select>
                <input
                  type="number"
                  min={1}
                  max={5000}
                  value={genDeviceLimit}
                  onChange={(e) => setGenDeviceLimit(Number(e.target.value))}
                  placeholder={genProduct === 1 ? "Max Servers" : "Device Limit"}
                  title={genProduct === 1 ? "Max servers" : "Device limit"}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                />
                <input
                  type="number"
                  min={1}
                  max={3650}
                  value={genDays}
                  onChange={(e) => setGenDays(Number(e.target.value))}
                  placeholder={genProduct === 2 ? "VPN Valid Days" : "Valid Days"}
                  title={genProduct === 2 ? "VPN valid days" : "Valid days"}
                  className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                />
              </div>
              {genProduct === 2 && (
                <div className="flex flex-wrap items-center gap-3 text-xs rounded-lg border border-violet-500/30 bg-violet-500/5 p-3">
                  <span className="font-semibold text-violet-300">RDP License</span>
                  <label className="inline-flex items-center gap-2 text-slate-300">
                    Max servers
                    <input
                      type="number"
                      min={1}
                      max={1000}
                      value={genRdpServers}
                      onChange={(e) => setGenRdpServers(Number(e.target.value))}
                      className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm w-24"
                    />
                  </label>
                  <label className="inline-flex items-center gap-2 text-slate-300">
                    Valid days
                    <input
                      type="number"
                      min={1}
                      max={3650}
                      value={genRdpDays}
                      onChange={(e) => setGenRdpDays(Number(e.target.value))}
                      className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm w-24"
                    />
                  </label>
                  <span className="text-slate-500">Two separate keys are issued for the same customer (VPN + RDP).</span>
                </div>
              )}
              <div className="flex flex-wrap items-center gap-3 text-xs">
                <label className="inline-flex items-center gap-2 text-slate-300">
                  <input
                    type="checkbox"
                    checked={genCreateAccount}
                    onChange={(e) => setGenCreateAccount(e.target.checked)}
                  />
                  Create company admin login &amp; activate license now
                </label>
                {genCreateAccount && (
                  <input
                    type="text"
                    value={genAdminPassword}
                    onChange={(e) => setGenAdminPassword(e.target.value)}
                    placeholder="Admin password (blank = auto-generate)"
                    className="rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm w-72"
                    minLength={8}
                  />
                )}
                <span className="text-slate-500">
                  Customer email becomes the login ID. Validity days = license period;{" "}
                  {genProduct === 1 ? "number = max RDP servers." : "number = max VPN devices."}
                  {genProduct === 2 ? " Both licenses are activated on the same company account." : ""}
                </span>
              </div>
              <button
                type="submit"
                className="rounded-lg bg-emerald-600 hover:bg-emerald-500 px-4 py-2 text-xs font-semibold text-white"
              >
                Generate Customer License
              </button>

              {lastGeneratedKey && (
                <div className="rounded-lg border border-emerald-500/40 bg-slate-950 p-3 text-xs flex items-center justify-between">
                  <div>
                    <span className="text-slate-400">
                      {lastGeneratedKey.startsWith("VOY-RDP-") ? "RDP Key: " : "VPN Key: "}
                    </span>
                    <code className="text-emerald-300 font-bold">{lastGeneratedKey}</code>
                  </div>
                  <button
                    type="button"
                    onClick={() => navigator.clipboard.writeText(lastGeneratedKey)}
                    className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                  >
                    <Copy className="w-3 h-3" /> Copy
                  </button>
                </div>
              )}

              {lastGeneratedRdpKey && (
                <div className="rounded-lg border border-violet-500/40 bg-slate-950 p-3 text-xs flex items-center justify-between">
                  <div>
                    <span className="text-slate-400">RDP Key: </span>
                    <code className="text-violet-300 font-bold">{lastGeneratedRdpKey}</code>
                  </div>
                  <button
                    type="button"
                    onClick={() => navigator.clipboard.writeText(lastGeneratedRdpKey)}
                    className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                  >
                    <Copy className="w-3 h-3" /> Copy
                  </button>
                </div>
              )}

              {lastGeneratedAccount && (
                <div className="rounded-lg border border-sky-500/40 bg-slate-950 p-3 text-xs space-y-1">
                  <div className="text-slate-300">{lastGeneratedAccount.note}</div>
                  <div>
                    <span className="text-slate-400">Login ID: </span>
                    <code className="text-sky-300">{lastGeneratedAccount.email}</code>
                  </div>
                  {lastGeneratedAccount.password && (
                    <div className="flex items-center gap-3">
                      <span>
                        <span className="text-slate-400">Password (shown once): </span>
                        <code className="text-sky-300 font-bold">{lastGeneratedAccount.password}</code>
                      </span>
                      <button
                        type="button"
                        onClick={() =>
                          navigator.clipboard.writeText(
                            `Portal: ${typeof window !== "undefined" ? window.location.origin : ""}\nLogin ID: ${lastGeneratedAccount.email}\nPassword: ${lastGeneratedAccount.password}`
                          )
                        }
                        className="inline-flex items-center gap-1 text-sky-400 hover:underline"
                      >
                        <Copy className="w-3 h-3" /> Copy login details
                      </button>
                    </div>
                  )}
                  <div className="text-slate-500">
                    Send these to the company admin. They sign in to this portal, open Licensing, download the
                    RemoteApp Server Manager and sign in with the same login on their server.
                  </div>
                </div>
              )}
            </form>
            )}

            {isPlatformAdmin && (
              <CustomersPanel
                customers={customers}
                onReset={(a) => setVendorResetTarget({ userId: a.userId, email: a.email, fullName: a.fullName })}
                onDelete={setDeleteCustomerTarget}
              />
            )}

            {isPlatformAdmin && issuedLicenses.length > 0 && (
              <div className="rounded-xl border border-slate-800 bg-slate-900 overflow-hidden">
                <table className="w-full text-left text-xs">
                  <thead className="bg-slate-950 text-slate-400 uppercase">
                    <tr>
                      <th className="p-3">License Key</th>
                      <th className="p-3">Customer</th>
                      <th className="p-3">Product / Quota</th>
                      <th className="p-3">Status</th>
                      <th className="p-3 text-right">Actions</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-slate-800">
                    {issuedLicenses.map((lic) => (
                      <tr key={lic.id}>
                        <td className="p-3 font-mono text-sky-300">{lic.licenseKey}</td>
                        <td className="p-3">
                          <div className="font-medium text-white">{lic.customerName}</div>
                          <div className="text-slate-400">{lic.customerEmail}</div>
                        </td>
                        <td className="p-3">
                          <span className={lic.product === 1 ? "text-violet-300 font-semibold" : "text-sky-300 font-semibold"}>
                            {LICENSE_PRODUCT_LABELS[lic.product ?? 0]}
                          </span>{" "}
                          · {lic.product === 1 ? `${lic.deviceLimit} servers` : `${LICENSE_PLAN_LABELS[lic.plan]} · ${lic.deviceLimit} devices`}{" "}
                          · {lic.durationDays}d
                        </td>
                        <td className="p-3">{lic.status}</td>
                        <td className="p-3 text-right">
                          {(() => {
                            const orgId = lic.redeemedOrganizationId ?? lic.targetOrganizationId;
                            const customer =
                              customers.find((c) => c.id === orgId) ??
                              customers.find((c) =>
                                c.admins.some((a) => a.email.toLowerCase() === lic.customerEmail.toLowerCase())
                              );
                            const login =
                              customer?.admins.find((a) => a.email.toLowerCase() === lic.customerEmail.toLowerCase()) ??
                              customer?.admins[0];
                            return (
                              <div className="flex flex-wrap justify-end gap-1.5">
                                {login && (
                                  <button
                                    onClick={() =>
                                      setVendorResetTarget({ userId: login.userId, email: login.email, fullName: login.fullName })
                                    }
                                    className="rounded border border-slate-700 px-2.5 py-1 text-sky-300 hover:bg-slate-800"
                                    title={`Reset the password of ${login.email}`}
                                  >
                                    Reset password
                                  </button>
                                )}
                                {lic.status !== "Revoked" && (
                                  <button
                                    onClick={() => handleRevokeIssuedLicense(lic.id)}
                                    className="rounded bg-red-600/70 px-2.5 py-1 text-white"
                                  >
                                    Revoke
                                  </button>
                                )}
                                {customer && !customer.isVendor && (
                                  <button
                                    onClick={() => setDeleteCustomerTarget(customer)}
                                    className="rounded bg-red-800 px-2.5 py-1 text-white"
                                    title={`Delete ${customer.name} with all its users, licenses and devices`}
                                  >
                                    Delete customer
                                  </button>
                                )}
                              </div>
                            );
                          })()}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        )}

        {/* AUDIT TAB */}
        {/* SUPPORT TAB */}
        {tab === "support" && (
          <div className="space-y-6">
            {!isPlatformAdmin && (
              <form
                onSubmit={handleCreateTicket}
                className="rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-3 max-w-4xl"
              >
                <h3 className="font-semibold text-base">Ask Voyager for help</h3>
                <p className="text-xs text-slate-400">
                  Tickets can also be opened from the RDP Server Manager (Support &amp; Updates tab), which attaches the
                  server&apos;s diagnostics automatically.
                </p>
                <input
                  value={newTicketSubject}
                  onChange={(e) => setNewTicketSubject(e.target.value)}
                  placeholder="Subject"
                  maxLength={200}
                  required
                  className="w-full rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                />
                <textarea
                  value={newTicketMessage}
                  onChange={(e) => setNewTicketMessage(e.target.value)}
                  placeholder="What is happening? Which server, which users, since when?"
                  required
                  rows={3}
                  className="w-full rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                />
                <button type="submit" className="rounded-lg bg-sky-600 px-4 py-2 text-xs font-semibold text-white">
                  Open ticket
                </button>
              </form>
            )}

            <div className="grid grid-cols-1 lg:grid-cols-3 gap-6">
              <div className="rounded-xl border border-slate-800 bg-slate-900 p-4 space-y-3">
                <div className="flex gap-1.5 text-xs flex-wrap">
                  {["Open", "Answered", "Closed", "All"].map((f) => (
                    <button
                      key={f}
                      type="button"
                      onClick={() => setSupportFilter(f)}
                      className={`rounded px-2.5 py-1 border ${
                        supportFilter === f
                          ? "border-sky-500 bg-sky-600/20 text-sky-300"
                          : "border-slate-700 text-slate-400"
                      }`}
                    >
                      {f} ({f === "All" ? tickets.length : tickets.filter((t) => t.status === f).length})
                    </button>
                  ))}
                </div>
                {tickets.filter((t) => supportFilter === "All" || t.status === supportFilter).length === 0 ? (
                  <div className="text-xs text-slate-500">No tickets.</div>
                ) : (
                  tickets
                    .filter((t) => supportFilter === "All" || t.status === supportFilter)
                    .map((t) => (
                      <button
                        key={t.id}
                        type="button"
                        onClick={() => setSelectedTicketId(t.id)}
                        className={`w-full text-left rounded-lg border p-3 text-xs ${
                          selectedTicketId === t.id ? "border-sky-500 bg-sky-600/10" : "border-slate-800 hover:border-slate-600"
                        }`}
                      >
                        <div className="flex justify-between gap-2">
                          <span className="font-semibold text-slate-100 truncate">{t.subject}</span>
                          <span
                            className={
                              t.status === "Open"
                                ? "text-amber-400"
                                : t.status === "Answered"
                                ? "text-emerald-400"
                                : "text-slate-500"
                            }
                          >
                            {t.status}
                          </span>
                        </div>
                        <div className="text-slate-400 mt-1">
                          {isPlatformAdmin ? `${t.organizationName} · ` : ""}
                          {t.hostname} · {new Date(t.updatedAt).toLocaleString()}
                        </div>
                      </button>
                    ))
                )}
              </div>

              <div className="lg:col-span-2 rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-4">
                {!selectedTicket ? (
                  <div className="text-sm text-slate-500">Select a ticket.</div>
                ) : (
                  <>
                    <div className="flex flex-wrap items-start justify-between gap-3">
                      <div>
                        <h3 className="font-semibold text-base">{selectedTicket.subject}</h3>
                        <div className="text-xs text-slate-400">
                          {selectedTicket.organizationName} · {selectedTicket.hostname} · opened by{" "}
                          {selectedTicket.createdByEmail} · {new Date(selectedTicket.createdAt).toLocaleString()}
                        </div>
                      </div>
                      <div className="flex gap-2 text-xs">
                        {selectedTicket.hasDiagnostics && (
                          <button
                            type="button"
                            onClick={() =>
                              token &&
                              downloadAuthenticated(
                                `/api/support/tickets/${selectedTicket.id}/diagnostics`,
                                token,
                                `diagnostics-${selectedTicket.hostname}.txt`
                              ).catch((err) => setError(err instanceof Error ? err.message : "Download failed"))
                            }
                            className="inline-flex items-center gap-1 rounded border border-slate-700 px-2.5 py-1.5 text-slate-200"
                          >
                            <Download className="w-3.5 h-3.5" /> Diagnostics
                          </button>
                        )}
                        <button
                          type="button"
                          onClick={() => handleTicketStatus(selectedTicket.status === "Closed" ? "Open" : "Closed")}
                          className="rounded border border-slate-700 px-2.5 py-1.5 text-slate-200"
                        >
                          {selectedTicket.status === "Closed" ? "Reopen" : "Close ticket"}
                        </button>
                      </div>
                    </div>

                    <div className="space-y-3 max-h-[420px] overflow-y-auto pr-1">
                      {selectedTicket.messages.map((m) => (
                        <div
                          key={m.id}
                          className={`rounded-lg p-3 text-sm ${
                            m.fromVendor ? "bg-sky-600/10 border border-sky-500/30" : "bg-slate-950 border border-slate-800"
                          }`}
                        >
                          <div className="text-xs text-slate-400 mb-1">
                            {m.author} · {new Date(m.createdAt).toLocaleString()}
                          </div>
                          <div className="whitespace-pre-wrap text-slate-100">{m.body}</div>
                          {m.action && (
                            <div className="mt-2 text-xs text-emerald-300">
                              Suggested fix: <strong>{SUPPORT_ACTION_LABELS[m.action] ?? m.action}</strong>
                              {!isPlatformAdmin && " – run it from Support & Updates in the RDP Server Manager."}
                            </div>
                          )}
                        </div>
                      ))}
                    </div>

                    <form onSubmit={handleSupportReply} className="space-y-2">
                      <textarea
                        value={supportReply}
                        onChange={(e) => setSupportReply(e.target.value)}
                        placeholder="Write a reply"
                        rows={3}
                        className="w-full rounded border border-slate-700 bg-slate-950 px-3 py-2 text-sm"
                      />
                      <div className="flex flex-wrap items-center gap-3 text-xs">
                        {isPlatformAdmin && (
                          <select
                            value={supportAction}
                            onChange={(e) => setSupportAction(e.target.value)}
                            className="rounded border border-slate-700 bg-slate-950 px-2 py-1.5"
                          >
                            <option value="">No suggested fix</option>
                            {Object.entries(SUPPORT_ACTION_LABELS).map(([k, v]) => (
                              <option key={k} value={k}>
                                Suggest fix: {v}
                              </option>
                            ))}
                          </select>
                        )}
                        <label className="inline-flex items-center gap-1.5 text-slate-300">
                          <input type="checkbox" checked={supportClose} onChange={(e) => setSupportClose(e.target.checked)} />
                          Close after sending
                        </label>
                        <button type="submit" className="rounded-lg bg-sky-600 px-4 py-2 font-semibold text-white">
                          Send
                        </button>
                      </div>
                    </form>
                  </>
                )}
              </div>
            </div>
          </div>
        )}

        {tab === "audit" && (
          <div className="rounded-xl border border-slate-800 bg-slate-900 overflow-hidden">
            <table className="w-full text-left text-xs">
              <thead className="bg-slate-950 text-slate-400 uppercase">
                <tr>
                  <th className="p-3">Time</th>
                  <th className="p-3">Actor</th>
                  <th className="p-3">Action</th>
                  <th className="p-3">Outcome</th>
                  <th className="p-3">Details</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-800">
                {auditEvents.map((a) => (
                  <tr key={a.id}>
                    <td className="p-3 text-slate-400">
                      {new Date(a.timestamp).toLocaleString()}
                    </td>
                    <td className="p-3">{a.actorEmail}</td>
                    <td className="p-3 font-medium text-sky-300">{a.action}</td>
                    <td className="p-3">{a.outcome}</td>
                    <td className="p-3 text-slate-300">{a.details}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}

        {/* SYSTEM TAB */}
        {tab === "system" && health && (
          <div className="space-y-4 max-w-3xl text-sm">
            <div className="rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-2">
              <div>Control API Version: {health.controlApiVersion}</div>
              <div>
                Database: {health.databaseProvider} (
                {health.databaseHealthy ? "Healthy" : "Unhealthy"})
              </div>
              <div>
                Organizations: {health.totalOrganizations} · Devices:{" "}
                {health.totalDevices} ({health.onlineDevices} online,{" "}
                {health.pendingDevices} pending)
              </div>
            </div>
            <div className="rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-2">
              <h3 className="font-semibold">Relay Nodes</h3>
              {health.relays.map((r) => (
                <div key={r.name} className="text-xs border-t border-slate-800 pt-2">
                  <div className="font-semibold">{r.name}</div>
                  <div className="text-slate-400">
                    UDP: {r.endpoint} · WS: {r.webSocketEndpoint} · Bytes Relayed:{" "}
                    {r.bytesRelayed}
                  </div>
                </div>
              ))}
            </div>

            {deployStatus && (
              <div className="rounded-xl border border-slate-800 bg-slate-900 p-5 space-y-4">
                <div className="flex flex-wrap items-center justify-between gap-3">
                  <div>
                    <h3 className="font-semibold">
                      Sysadmin Server Control (Git Pull &amp; Service Restart)
                    </h3>
                    <div className="text-xs text-slate-400 mt-1">
                      Current Commit:{" "}
                      <code className="text-sky-300">
                        {deployStatus.currentCommit || "unknown"}
                      </code>{" "}
                      · Status:{" "}
                      <span
                        className={
                          deployStatus.status === "Completed"
                            ? "text-emerald-400 font-semibold"
                            : deployStatus.status === "Failed"
                            ? "text-red-400 font-semibold"
                            : deployStatus.status === "Running" || deployPolling
                            ? "text-amber-400 font-semibold"
                            : "text-slate-300"
                        }
                      >
                        {deployPolling && deployStatus.status !== "Running"
                          ? "Restarting..."
                          : deployStatus.status}
                      </span>
                    </div>
                  </div>
                  <div className="flex flex-wrap gap-2">
                    <button
                      onClick={() => handleTriggerDeploy("deploy-update")}
                      disabled={!deployStatus.available || deployPolling}
                      className="rounded-lg bg-sky-600 hover:bg-sky-500 disabled:opacity-50 px-3.5 py-2 text-xs font-semibold text-white"
                    >
                      Pull from GitHub &amp; Restart Services
                    </button>
                    <button
                      onClick={() => handleTriggerDeploy("deploy-restart")}
                      disabled={!deployStatus.available || deployPolling}
                      className="rounded-lg border border-slate-700 bg-slate-950 hover:bg-slate-800 disabled:opacity-50 px-3.5 py-2 text-xs font-semibold text-slate-200"
                    >
                      Restart Services Only
                    </button>
                  </div>
                </div>

                {deployStatus.logs && deployStatus.logs.length > 0 && (
                  <pre className="max-h-64 overflow-y-auto rounded-lg border border-slate-800 bg-slate-950 p-3 text-[11px] font-mono text-slate-300 whitespace-pre-wrap">
                    {deployStatus.logs.join("\n")}
                  </pre>
                )}
              </div>
            )}

            {isPlatformAdmin && (
              <ReleaseManager
                token={token}
                manifest={agentManifest}
                onChanged={(msg) => {
                  setNotice(msg);
                  loadDashboardData();
                }}
                onError={setError}
              />
            )}
          </div>
        )}
      </main>
    </div>
  );
}

function StatCard({
  label,
  value,
  tone = "sky",
}: {
  label: string;
  value: number;
  tone?: "sky" | "emerald" | "amber" | "slate";
}) {
  const color =
    tone === "emerald"
      ? "text-emerald-400"
      : tone === "amber"
      ? "text-amber-400"
      : tone === "slate"
      ? "text-slate-400"
      : "text-sky-400";
  return (
    <div className="rounded-xl border border-slate-800 bg-slate-900 p-5">
      <div className="text-xs text-slate-400">{label}</div>
      <div className={`text-2xl font-bold mt-1 ${color}`}>{value}</div>
    </div>
  );
}

function StatusBadge({ status }: { status: number }) {
  const label = DEVICE_STATUS_LABELS[status] || "Unknown";
  if (status === 2) {
    return (
      <span className="inline-flex items-center gap-1 rounded-full bg-emerald-500/15 px-2.5 py-0.5 text-emerald-400">
        <CheckCircle2 className="w-3 h-3" /> {label}
      </span>
    );
  }
  if (status === 0) {
    return (
      <span className="inline-flex items-center gap-1 rounded-full bg-amber-500/15 px-2.5 py-0.5 text-amber-400">
        <Clock className="w-3 h-3" /> {label}
      </span>
    );
  }
  if (status === 4) {
    return (
      <span className="inline-flex items-center gap-1 rounded-full bg-red-500/15 px-2.5 py-0.5 text-red-400">
        <XCircle className="w-3 h-3" /> {label}
      </span>
    );
  }
  return (
    <span className="inline-flex items-center gap-1 rounded-full bg-slate-700/50 px-2.5 py-0.5 text-slate-300">
      {label}
    </span>
  );
}
