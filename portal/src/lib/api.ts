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
    try {
      const body = await res.json();
      if (body?.error) message = body.error;
    } catch {
      const txt = await res.text();
      if (txt) message = txt;
    }
    throw new Error(message);
  }

  if (res.status === 204) return undefined as T;
  return res.json() as Promise<T>;
}
