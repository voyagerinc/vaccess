export function getApiBase(): string {
  if (process.env.NEXT_PUBLIC_API_URL) return process.env.NEXT_PUBLIC_API_URL;
  if (typeof window !== "undefined") {
    const host = window.location.hostname;
    if (host !== "localhost" && host !== "127.0.0.1") {
      return window.location.origin;
    }
  }
  return "http://localhost:5100";
}

export const API_BASE = getApiBase();

export const ROLE_LABELS: Record<number, string> = {
  0: "Owner",
  1: "Admin",
  2: "IT Operator",
  3: "Standard User",
  4: "Read-Only Auditor",
};

export const DEVICE_STATUS_LABELS: Record<number, string> = {
  0: "Pending",
  1: "Approved",
  2: "Online",
  3: "Offline",
  4: "Revoked",
  5: "Error",
};

export const CONNECTION_TYPE_LABELS: Record<number, string> = {
  0: "None",
  1: "Direct",
  2: "Relay",
};

export const LICENSE_PLAN_LABELS: Record<number, string> = {
  0: "Free / Trial",
  1: "Small Business",
  2: "Business",
  3: "MSP / Reseller",
  4: "Self-Hosted",
};

/** Masked key the API returns for an RDP-only company that has no VPN license. */
export const NO_VPN_LICENSE = "NO-VPN-LICENSE";

export function hasVpnLicense(license?: { maskedKey: string } | null): boolean {
  return !!license && license.maskedKey !== NO_VPN_LICENSE;
}

export const LICENSE_PRODUCT_LABELS: Record<number, string> = {
  0: "VPN",
  1: "RDP",
};

export const LICENSE_STATUS_LABELS: Record<number, string> = {
  0: "Trial",
  1: "Active",
  2: "Grace Period",
  3: "Suspended",
  4: "Expired",
};

export interface AuthResponse {
  requiresMfa: boolean;
  accessToken?: string;
  refreshToken?: string;
  user?: {
    id: string;
    email: string;
    fullName: string;
    mfaEnabled: boolean;
    status: string;
  };
  organizations: {
    organizationId: string;
    organizationName: string;
    role: number;
    status: string;
  }[];
}

export interface DeviceDto {
  id: string;
  organizationId: string;
  organizationName: string;
  hostname: string;
  displayName: string;
  osVersion: string;
  agentVersion: string;
  status: number;
  privateOverlayIp: string;
  /** Port Windows Remote Desktop listens on at this device (reported by the agent). */
  rdpPort?: number;
  wireGuardPublicKey: string;
  publicEndpoint?: string;
  localEndpoint?: string;
  natType?: string;
  connectionType: number;
  latencyMs?: number;
  lastSeen?: string;
  createdAt: string;
  tags: string[];
}

export interface EnrollmentTokenDto {
  id: string;
  token: string;
  label: string;
  autoApprove: boolean;
  maxUses: number;
  usesCount: number;
  expiresAt: string;
  createdAt: string;
}

export interface MemberDto {
  userId: string;
  email: string;
  fullName: string;
  role: number;
  mfaEnabled: boolean;
  status: string;
  joinedAt: string;
  initialPassword?: string | null;
  existingAccount?: boolean;
}

export interface AccessPolicyDto {
  id: string;
  organizationId: string;
  name: string;
  description: string;
  isEnabled: boolean;
  allowedUserIds: string[];
  allowedDeviceIds: string[];
  allowedTags: string[];
  allowRdp: boolean;
  createdAt: string;
}

export interface LicenseDto {
  id: string;
  organizationId: string;
  plan: number;
  status: number;
  deviceLimit: number;
  activeDevices: number;
  startsAt: string;
  expiresAt: string;
  offlineGraceHours: number;
  maskedKey: string;
  allowAuditExport: boolean;
  allowRelayFallback: boolean;
  allowSelfHosted: boolean;
}

export interface IssuedLicenseDto {
  id: string;
  licenseKey: string;
  customerName: string;
  customerEmail: string;
  plan: number;
  deviceLimit: number;
  durationDays: number;
  offlineGraceHours: number;
  allowSelfHosted: boolean;
  targetOrganizationId?: string;
  redeemedOrganizationId?: string;
  status: string;
  issuedByEmail: string;
  issuedAt: string;
  redeemedAt?: string;
  initialAdminPassword?: string | null;
  accountNote?: string | null;
  product: number;
  companionLicense?: IssuedLicenseDto | null;
}

/** RDP (RemoteApp Server Manager) license - separate from the VPN license. */
export interface RemoteAppLicenseDto {
  hasLicense: boolean;
  status: string;
  serverLimit: number;
  activeServers: number;
  startsAt?: string | null;
  expiresAt?: string | null;
  offlineGraceHours: number;
  maskedKey?: string | null;
}

export interface LicenseCapabilitiesDto {
  isPlatformAdmin: boolean;
}

export interface RemoteAppActivationDto {
  id: string;
  hostname: string;
  activatedByEmail: string;
  appVersion: string;
  activatedAt: string;
  lastValidatedAt?: string | null;
  lastIp: string;
  revoked: boolean;
  /** A newer Server Manager is published than this server runs. */
  updateAvailable?: boolean;
  /** The company admin started the update; the server installs it at its next check. */
  updateRequested?: boolean;
  previousVersion?: string | null;
  versionChangedAt?: string | null;
}

/** One published Server Manager build (newest first). */
export interface SoftwareReleaseDto {
  version: string;
  publishedAt: string;
  sizeBytes: number;
  sha256: string;
  notes?: string | null;
  publishedBy?: string | null;
}

export interface SoftwarePackageDto {
  name: string;
  available: boolean;
  version?: string | null;
  sizeBytes: number;
  sha256?: string | null;
  updatedAt?: string | null;
  downloadAllowed: boolean;
  downloadBlockedReason?: string | null;
}

export interface AuditEventDto {
  id: string;
  actorEmail: string;
  action: string;
  targetType: string;
  targetId: string;
  outcome: string;
  sourceIp: string;
  details: string;
  timestamp: string;
}

export interface ConnectionEventDto {
  id: string;
  userEmail: string;
  sourceDeviceName: string;
  targetDeviceName: string;
  connectionType: number;
  result: string;
  failureReason?: string;
  timestamp: string;
}

export interface SystemHealthDto {
  status: string;
  controlApiVersion: string;
  databaseProvider: string;
  databaseHealthy: boolean;
  totalOrganizations: number;
  totalDevices: number;
  onlineDevices: number;
  pendingDevices: number;
  relays: {
    name: string;
    endpoint: string;
    webSocketEndpoint: string;
    healthy: boolean;
    activeSessions: number;
    bytesRelayed: number;
    lastHeartbeatUtc: string;
  }[];
  agentVersionDistribution: Record<string, number>;
  checkedAtUtc: string;
}

export interface AgentReleaseDto {
  version: string;
  minimumSupportedVersion: string;
  releaseNotes: string;
  packageUrl: string;
  desktopDownloadUrl: string;
  sha256?: string;
  autoUpdateEnabled: boolean;
  updatedAtUtc: string;
  updatedByEmail: string;
  desktopSha256?: string | null;
  /** Version of the packages built on the license server (null when none are built). */
  builtVersion?: string | null;
}

export interface AgentReleaseHistoryDto {
  version: string;
  releaseNotes: string;
  autoUpdateEnabled: boolean;
  releasedAt: string;
  releasedByEmail: string;
  isCurrent: boolean;
}

export interface FleetVersionsDto {
  releasedVersion?: string | null;
  builtVersion?: string | null;
  autoUpdateEnabled: boolean;
  devices: number;
  outdated: number;
  updatesQueued: number;
  versions: Record<string, number>;
  customers: {
    organizationId: string;
    organizationName: string;
    devices: number;
    outdated: number;
    versions: Record<string, number>;
  }[];
}

function parseVersion(v?: string | null): number[] | null {
  const m = (v ?? "").trim().replace(/^v/i, "").match(/^(\d+)(?:\.(\d+))?(?:\.(\d+))?/);
  return m ? [Number(m[1]), Number(m[2] ?? 0), Number(m[3] ?? 0)] : null;
}

/** Same rule as the API: true when candidate is a higher version than installed (unknown installed = older). */
export function isNewerVersion(candidate?: string | null, installed?: string | null): boolean {
  const c = parseVersion(candidate);
  if (!c) return false;
  const i = parseVersion(installed);
  if (!i) return true;
  for (let k = 0; k < 3; k++) if (c[k] !== i[k]) return c[k] > i[k];
  return false;
}

async function errorMessage(res: Response): Promise<string> {
  const txt = await res.text();
  try {
    const body = JSON.parse(txt);
    if (body?.error) return body.error;
  } catch {
    /* not JSON */
  }
  return txt || `HTTP ${res.status}`;
}

/** Authenticated file download (browser links cannot send the Bearer token). */
export async function downloadAuthenticated(path: string, token: string, fileName: string): Promise<void> {
  const res = await fetch(`${getApiBase()}${path}`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  if (!res.ok) throw new Error(await errorMessage(res));
  const blob = await res.blob();
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = fileName;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
}

/** Authenticated multipart upload. */
export async function uploadAuthenticated<T>(path: string, form: FormData, token: string): Promise<T> {
  const res = await fetch(`${getApiBase()}${path}`, {
    method: "POST",
    headers: { Authorization: `Bearer ${token}` },
    body: form,
  });
  if (!res.ok) throw new Error(await errorMessage(res));
  return res.json() as Promise<T>;
}

export async function apiRequest<T>(
  path: string,
  options: RequestInit = {},
  token?: string | null
): Promise<T> {
  const headers: Record<string, string> = {
    "Content-Type": "application/json",
    ...(options.headers as Record<string, string> | undefined),
  };
  if (token) {
    headers["Authorization"] = `Bearer ${token}`;
  }

  const res = await fetch(`${getApiBase()}${path}`, {
    ...options,
    headers,
  });

  if (!res.ok) {
    let message = `HTTP ${res.status}`;
    const txt = await res.text().catch(() => "");
    try {
      const body = JSON.parse(txt);
      if (body?.error) message = body.error;
    } catch {
      if (txt) message = txt;
    }
    throw new Error(message);
  }

  if (res.status === 204) return undefined as T;
  return res.json() as Promise<T>;
}

export interface SupportMessageDto {
  id: string;
  author: string;
  fromVendor: boolean;
  body: string;
  action?: string | null;
  createdAt: string;
}

export interface SupportTicketDto {
  id: string;
  organizationId: string;
  organizationName: string;
  hostname: string;
  subject: string;
  status: string;
  createdByEmail: string;
  createdAt: string;
  updatedAt: string;
  hasDiagnostics: boolean;
  messages: SupportMessageDto[];
}

/** Fixes Voyager support can attach to a reply; the RDP Server Manager runs them after the admin confirms. */
export const SUPPORT_ACTION_LABELS: Record<string, string> = {
  repair_remoteapps: "Repair published programs",
  repair_printing: "Repair printing",
  restart_rds: "Restart Remote Desktop Services",
  gpupdate: "Re-apply server policies",
  install_update: "Install the latest Server Manager",
  send_diagnostics: "Send fresh diagnostics",
};

export interface AdminUserDto {
  id: string;
  email: string;
  fullName: string;
  status: string;
  mfaEnabled: boolean;
  createdAt: string;
  organizations: { organizationId: string; organizationName: string; role: number }[];
}

export interface AdminPasswordResetResult {
  temporaryPassword?: string | null;
  emailSent: boolean;
  message: string;
}

export interface AdminCustomerDto {
  id: string;
  name: string;
  status: string;
  createdAt: string;
  userCount: number;
  deviceCount: number;
  rdpServerCount: number;
  admins: { userId: string; email: string; fullName: string; role: number }[];
  isVendor: boolean;
}
