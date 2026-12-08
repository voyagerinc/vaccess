namespace Voyager.Shared.Models;

public sealed record RegisterRequest(
    string Email,
    string Password,
    string FullName,
    string OrganizationName
);

public sealed record LoginRequest(
    string Email,
    string Password,
    string? TotpCode = null,
    Guid? OrganizationId = null
);

public sealed record AuthResponse(
    bool RequiresMfa,
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiresAt,
    UserDto? User,
    List<OrganizationMembershipDto> Organizations
);

public sealed record RefreshTokenRequest(string RefreshToken, Guid? OrganizationId = null);

public sealed record PasswordResetRequest(string Email);

public sealed record PasswordResetConfirmRequest(string Email, string ResetToken, string NewPassword);

public sealed record MfaSetupResponse(string SecretBase32, string OtpAuthUri, List<string> RecoveryCodes);

public sealed record MfaVerifyRequest(string Code);

public sealed record SessionDto(
    Guid Id,
    string DeviceInfo,
    string IpAddress,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool IsCurrent
);

public sealed record UserDto(
    Guid Id,
    string Email,
    string FullName,
    bool MfaEnabled,
    string Status
);

public sealed record OrganizationDto(
    Guid Id,
    string Name,
    string Status,
    LicensePlan Plan,
    string SubnetCidr,
    DateTimeOffset CreatedAt
);

public sealed record OrganizationMembershipDto(
    Guid OrganizationId,
    string OrganizationName,
    OrganizationRole Role,
    string Status
);

public sealed record CreateOrganizationRequest(string Name);

public sealed record InviteMemberRequest(
    string Email,
    string FullName,
    OrganizationRole Role,
    string? TemporaryPassword = null,
    // Adds the user to the company's "All servers" access policy so they can connect right away.
    bool GrantAllServers = false
);

public sealed record UpdateMemberRoleRequest(OrganizationRole Role, string Status);

public sealed record MemberDto(
    Guid UserId,
    string Email,
    string FullName,
    OrganizationRole Role,
    bool MfaEnabled,
    string Status,
    DateTimeOffset JoinedAt,
    // Set only when the account was created by this request: shown once to the admin.
    string? InitialPassword = null,
    bool ExistingAccount = false
);

public sealed record CreateEnrollmentTokenRequest(
    string Label,
    bool AutoApprove = false,
    int MaxUses = 5,
    int ExpiresInHours = 24
);

public sealed record EnrollmentTokenDto(
    Guid Id,
    string Token,
    string Label,
    bool AutoApprove,
    int MaxUses,
    int UsesCount,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt
);

public sealed record DeviceEnrollRequest(
    string Hostname,
    string DisplayName,
    string OsVersion,
    string AgentVersion,
    string HardwareFingerprint,
    string WireGuardPublicKey,
    string? EnrollmentToken = null,
    string? PublicEndpoint = null,
    List<string>? Tags = null
);

public sealed record DeviceEnrollResponse(
    Guid DeviceId,
    Guid OrganizationId,
    string OrganizationName,
    string DeviceSecret,
    DeviceStatus Status,
    string PrivateOverlayIp,
    string SubnetCidr
);

public sealed record DeviceHeartbeatRequest(
    Guid DeviceId,
    string DeviceSecret,
    string AgentVersion,
    string OsVersion,
    string? PublicEndpoint,
    string? LocalEndpoint,
    string? NatType,
    ConnectionType ActiveConnectionType,
    int? LatencyMs,
    /// <summary>Port Windows Remote Desktop listens on at this device (null from agents older than 1.2).</summary>
    int? RdpPort = null
);

public sealed record PendingTunnelInstruction(
    Guid SessionId,
    Guid SourceDeviceId,
    string RelayEndpoint,
    string RelayWebSocketEndpoint,
    string RelayToken,
    int TargetRdpPort = 3389
);

public sealed record AgentUpdateInstruction(
    string Version,
    string PackageUrl,
    string? Sha256,
    string? ReleaseNotes
);

public sealed record AgentReleaseDto(
    string Version,
    string MinimumSupportedVersion,
    string ReleaseNotes,
    string PackageUrl,
    string DesktopDownloadUrl,
    string? Sha256,
    bool AutoUpdateEnabled,
    DateTimeOffset UpdatedAtUtc,
    string UpdatedByEmail,
    string? DesktopSha256 = null,
    /// <summary>Version of the server/client packages built on this license server (null when no package is built).</summary>
    string? BuiltVersion = null
);

public sealed record PublishAgentReleaseRequest(
    string Version,
    string ReleaseNotes,
    bool AutoUpdateEnabled,
    string? PackageUrl = null,
    string? DesktopDownloadUrl = null
);

public sealed record DeviceHeartbeatResponse(
    DeviceStatus Status,
    string PrivateOverlayIp,
    bool Revoked,
    List<PeerConfigDto> Peers,
    string? LatestAgentVersion,
    DateTimeOffset ServerTimeUtc,
    List<PendingTunnelInstruction>? PendingTunnels = null,
    AgentUpdateInstruction? PendingUpdate = null,
    /// <summary>Laptops connected to this device by VPN (this device is their office gateway).</summary>
    List<VpnClientPeerDto>? VpnClients = null,
    /// <summary>Address range of this organization's VPN laptops, e.g. 100.96.12.0/24.</summary>
    string? VpnClientSubnet = null
);

// ---------------------------------------------------------------- VPN (laptop <-> office) sessions
/// <summary>A signed-in user's laptop asks for a VPN tunnel to an office device.</summary>
public sealed record VpnSessionRequest(Guid GatewayDeviceId, string ClientPublicKey, string? ClientName);

/// <summary>Everything the laptop needs to bring the tunnel up (WireGuard settings + relay path).</summary>
public sealed record VpnSessionResponse(
    Guid SessionId,
    Guid ClientPeerId,
    string ClientAddress,
    Guid GatewayDeviceId,
    string GatewayHostname,
    string GatewayDisplayName,
    string GatewayOverlayIp,
    string GatewayPublicKey,
    int GatewayRdpPort,
    List<string> AllowedIps,
    string RelayEndpoint,
    string RelayToken,
    DateTimeOffset ExpiresAt);

/// <summary>Sent to the office gateway on heartbeat: a laptop allowed to connect, and how to reach it.</summary>
public sealed record VpnClientPeerDto(
    Guid SessionId,
    Guid ClientPeerId,
    string ClientPublicKey,
    string ClientAddress,
    string UserEmail,
    string RelayEndpoint,
    string RelayToken,
    DateTimeOffset ExpiresAt);

/// <summary>Active VPN connection, as shown to admins.</summary>
public sealed record VpnSessionDto(
    Guid Id,
    string UserEmail,
    string ClientName,
    string ClientAddress,
    Guid GatewayDeviceId,
    string GatewayHostname,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

/// <summary>Desktop app -> local agent: bring the laptop's VPN tunnel up with this session.</summary>
public sealed record AgentVpnUpCommand(VpnSessionResponse Session);

/// <summary>State of the laptop's VPN tunnel, from the local agent.</summary>
public sealed record AgentVpnStatus(
    bool Connected,
    string State,
    Guid? SessionId,
    string? GatewayHostname,
    string? GatewayOverlayIp,
    int? GatewayRdpPort,
    string? ClientAddress,
    bool RelayRegistered,
    long BytesSent,
    long BytesReceived,
    DateTimeOffset? LastReceivedUtc,
    string? Error,
    string? ClientPublicKey);

public sealed record DeviceDto(
    Guid Id,
    Guid OrganizationId,
    string OrganizationName,
    string Hostname,
    string DisplayName,
    string OsVersion,
    string AgentVersion,
    DeviceStatus Status,
    string PrivateOverlayIp,
    string WireGuardPublicKey,
    string? PublicEndpoint,
    string? LocalEndpoint,
    string? NatType,
    ConnectionType ConnectionType,
    int? LatencyMs,
    DateTimeOffset? LastSeen,
    DateTimeOffset CreatedAt,
    List<string> Tags,
    int RdpPort = 3389
);

public sealed record UpdateDeviceRequest(
    string? DisplayName,
    List<string>? Tags
);

public sealed record PeerConfigDto(
    Guid DeviceId,
    string Hostname,
    string PrivateOverlayIp,
    string WireGuardPublicKey,
    string? PublicEndpoint,
    string? LocalEndpoint,
    int PersistentKeepaliveSeconds,
    string? RelayEndpoint,
    string? RelayToken
);

public sealed record ConnectDeviceRequest(
    Guid SourceDeviceId,
    Guid TargetDeviceId,
    bool PreferDirect = true
);

public sealed record ConnectDeviceResponse(
    Guid ConnectionSessionId,
    bool Authorized,
    string? DenialReason,
    DeviceDto? TargetDevice,
    PeerConfigDto? PeerConfig,
    string? RelayEndpoint,
    string? RelayWebSocketEndpoint,
    string? RelayToken,
    ConnectionType RecommendedPath,
    int TargetRdpPort = 3389
);

public sealed record AccessPolicyDto(
    Guid Id,
    Guid OrganizationId,
    string Name,
    string Description,
    bool IsEnabled,
    List<Guid> AllowedUserIds,
    List<Guid> AllowedDeviceIds,
    List<string> AllowedTags,
    bool AllowRdp,
    DateTimeOffset CreatedAt
);

public sealed record UpsertAccessPolicyRequest(
    string Name,
    string Description,
    bool IsEnabled,
    List<Guid> AllowedUserIds,
    List<Guid> AllowedDeviceIds,
    List<string> AllowedTags,
    bool AllowRdp = true
);

public sealed record LicenseDto(
    Guid Id,
    Guid OrganizationId,
    LicensePlan Plan,
    LicenseStatus Status,
    int DeviceLimit,
    int ActiveDevices,
    DateTimeOffset StartsAt,
    DateTimeOffset ExpiresAt,
    int OfflineGraceHours,
    string MaskedKey,
    bool AllowAuditExport,
    bool AllowRelayFallback,
    bool AllowSelfHosted
);

public sealed record ActivateLicenseRequest(string LicenseKey);

public sealed record GenerateLicenseRequest(
    string CustomerName,
    string CustomerEmail,
    LicensePlan Plan,
    int DeviceLimit,
    int DurationDays = 365,
    int OfflineGraceHours = 72,
    bool AllowSelfHosted = false,
    Guid? TargetOrganizationId = null,
    bool CreateCompanyAccount = false,
    string? AdminPassword = null,
    LicenseProduct Product = LicenseProduct.RemoteAccessVpn,
    // VPN + RDP bundle: with Product = RemoteAccessVpn, also issue an RDP key for the same customer.
    bool AlsoIssueRdp = false,
    int RdpServerLimit = 1,
    int RdpDurationDays = 365
);

public sealed record IssuedLicenseDto(
    Guid Id,
    string LicenseKey,
    string CustomerName,
    string CustomerEmail,
    LicensePlan Plan,
    int DeviceLimit,
    int DurationDays,
    int OfflineGraceHours,
    bool AllowSelfHosted,
    Guid? TargetOrganizationId,
    Guid? RedeemedOrganizationId,
    string Status,
    string IssuedByEmail,
    DateTimeOffset IssuedAt,
    DateTimeOffset? RedeemedAt,
    string? InitialAdminPassword = null,
    string? AccountNote = null,
    LicenseProduct Product = LicenseProduct.RemoteAccessVpn,
    IssuedLicenseDto? CompanionLicense = null
);

/// <summary>The organization's RDP (RemoteApp Server Manager) license - separate from the VPN license.</summary>
public sealed record RemoteAppLicenseDto(
    bool HasLicense,
    string Status,
    int ServerLimit,
    int ActiveServers,
    DateTimeOffset? StartsAt,
    DateTimeOffset? ExpiresAt,
    int OfflineGraceHours,
    string? MaskedKey
);

public sealed record LicenseCapabilitiesDto(bool IsPlatformAdmin);

// ---------------------------------------------------------------- RemoteApp Server Manager licensing

public sealed record RemoteAppActivateRequest(
    string Email,
    string Password,
    string? TotpCode,
    string MachineId,
    string Hostname,
    string? AppVersion
);

public sealed record RemoteAppValidateRequest(
    Guid ActivationId,
    string ActivationSecret,
    string MachineId,
    string? AppVersion
);

/// <summary>Base64 JSON payload + RSA-SHA256 (PKCS#1 v1.5) signature over the decoded payload bytes.</summary>
public sealed record SignedLicenseDocument(string Payload, string Signature, string KeyId);

public sealed record LicensePublicKeyDto(string KeyId, string Modulus, string Exponent);

public sealed record RemoteAppActivateResponse(
    Guid ActivationId,
    string ActivationSecret,
    SignedLicenseDocument License,
    LicensePublicKeyDto PublicKey
);

public sealed record RemoteAppValidateResponse(
    SignedLicenseDocument License,
    LicensePublicKeyDto PublicKey
);

public sealed record RemoteAppActivationDto(
    Guid Id,
    string Hostname,
    string ActivatedByEmail,
    string AppVersion,
    DateTimeOffset ActivatedAt,
    DateTimeOffset? LastValidatedAt,
    string LastIp,
    bool Revoked,
    bool UpdateAvailable = false,
    bool UpdateRequested = false,
    string? PreviousVersion = null,
    DateTimeOffset? VersionChangedAt = null
);

/// <summary>One published build of a licensed program (newest first in lists).</summary>
public sealed record SoftwareReleaseDto(
    string Version,
    DateTimeOffset PublishedAt,
    long SizeBytes,
    string Sha256,
    string? Notes,
    string? PublishedBy
);

public sealed record SoftwarePackageDto(
    string Name,
    bool Available,
    string? Version,
    long SizeBytes,
    string? Sha256,
    DateTimeOffset? UpdatedAt,
    bool DownloadAllowed,
    string? DownloadBlockedReason
);

public sealed record AuditEventDto(
    Guid Id,
    Guid OrganizationId,
    string ActorEmail,
    string Action,
    string TargetType,
    string TargetId,
    string Outcome,
    string SourceIp,
    string Details,
    DateTimeOffset Timestamp
);

public sealed record ConnectionEventDto(
    Guid Id,
    Guid OrganizationId,
    string UserEmail,
    Guid SourceDeviceId,
    string SourceDeviceName,
    Guid TargetDeviceId,
    string TargetDeviceName,
    ConnectionType ConnectionType,
    string Result,
    string? FailureReason,
    DateTimeOffset Timestamp
);

public sealed record SystemHealthDto(
    string Status,
    string ControlApiVersion,
    string DatabaseProvider,
    bool DatabaseHealthy,
    int TotalOrganizations,
    int TotalDevices,
    int OnlineDevices,
    int PendingDevices,
    List<RelayStatusDto> Relays,
    Dictionary<string, int> AgentVersionDistribution,
    DateTimeOffset CheckedAtUtc
);

public sealed record RelayStatusDto(
    string Name,
    string Endpoint,
    string WebSocketEndpoint,
    bool Healthy,
    int ActiveSessions,
    long BytesRelayed,
    DateTimeOffset LastHeartbeatUtc
);

public sealed record RelayRegisterRequest(
    string Name,
    string Endpoint,
    string WebSocketEndpoint,
    string SharedSecret,
    int ActiveSessions,
    long BytesRelayed
);

public sealed record RedactedDiagnosticsBundle(
    DateTimeOffset ExportedAtUtc,
    Guid OrganizationId,
    string OrganizationName,
    SystemHealthDto SystemHealth,
    LicenseDto License,
    List<DeviceDto> Devices,
    List<ConnectionEventDto> RecentConnections,
    List<AuditEventDto> RecentAuditEvents,
    string Note
);

public sealed record AgentStatusSnapshot(
    bool ServiceRunning,
    Guid? DeviceId,
    Guid? OrganizationId,
    string Hostname,
    string AgentVersion,
    DeviceStatus Status,
    string PrivateOverlayIp,
    string PublicKey,
    string? PublicEndpoint,
    string? NatType,
    bool WireGuardInstalled,
    string TransportMode,
    ConnectionType ActiveConnectionType,
    DateTimeOffset? LastHeartbeatUtc,
    string? LastError,
    List<ActiveTunnelInfo> ActiveTunnels,
    List<string> RecentLogs
);

public sealed record ActiveTunnelInfo(
    Guid TargetDeviceId,
    string TargetHostname,
    string TargetOverlayIp,
    string LocalForwardEndpoint,
    ConnectionType ConnectionType,
    int? LatencyMs,
    DateTimeOffset EstablishedAtUtc
);

public sealed record AgentConnectCommand(
    Guid TargetDeviceId,
    string TargetHostname,
    string TargetOverlayIp,
    string TargetPublicKey,
    string? DirectEndpoint,
    string? RelayEndpoint,
    string? RelayWebSocketEndpoint,
    string? RelayToken,
    int TargetRdpPort = 3389
);

public sealed record AgentEnrollCommand(
    string ControlApiUrl,
    string EnrollmentToken,
    string? DisplayName,
    List<string>? Tags
);

// ---------------------------------------------------------------- RDP Server Manager: updates & support
public sealed record RemoteAppUpdateInfoDto(
    bool UpdateAvailable,
    string? LatestVersion,
    string? CurrentVersion,
    long SizeBytes,
    string? Sha256,
    DateTimeOffset? PublishedAt,
    bool UpdateRequested = false,
    string? ReleaseNotes = null
);

/// <summary>Sent by an activated server (authenticated with its activation secret).</summary>
public sealed record RemoteAppTicketCreateRequest(
    Guid ActivationId,
    string ActivationSecret,
    string MachineId,
    string? AppVersion,
    string Subject,
    string Message,
    string? Diagnostics
);

public sealed record RemoteAppTicketMessageRequest(
    Guid ActivationId,
    string ActivationSecret,
    string MachineId,
    string? AppVersion,
    string Message,
    string? Diagnostics
);

public sealed record SupportMessageDto(Guid Id, string Author, bool FromVendor, string Body, string? Action, DateTimeOffset CreatedAt);

public sealed record SupportTicketDto(
    Guid Id,
    Guid OrganizationId,
    string OrganizationName,
    string Hostname,
    string Subject,
    string Status,
    string CreatedByEmail,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool HasDiagnostics,
    List<SupportMessageDto> Messages
);

public sealed record SupportTicketCreateRequest(string Subject, string Message);

public sealed record SupportReplyRequest(string Message, string? Action = null, bool Close = false);

public sealed record SupportStatusRequest(string Status);

public static class SupportTicketStatus
{
    public const string Open = "Open";
    public const string Answered = "Answered";
    public const string Closed = "Closed";
}

/// <summary>Fixes Voyager support may suggest; the RDP Server Manager runs them only after the local admin confirms.</summary>
public static class SupportActions
{
    public const string RepairRemoteApps = "repair_remoteapps";
    public const string RepairPrinting = "repair_printing";
    public const string RestartRemoteDesktop = "restart_rds";
    public const string RefreshPolicy = "gpupdate";
    public const string InstallUpdate = "install_update";
    public const string SendDiagnostics = "send_diagnostics";

    public static readonly string[] All =
        [RepairRemoteApps, RepairPrinting, RestartRemoteDesktop, RefreshPolicy, InstallUpdate, SendDiagnostics];
}

// ---- Password reset & change
public sealed record PasswordResetOptionsDto(bool EmailEnabled);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public static class AdminPasswordResetModes
{
    /// <summary>Set a new password now (given, or generated and shown once to the administrator).</summary>
    public const string SetPassword = "set";
    /// <summary>Email the user a one-time reset link.</summary>
    public const string EmailLink = "email";
}

public sealed record AdminPasswordResetRequest(string Mode = AdminPasswordResetModes.SetPassword, string? NewPassword = null, bool DisableMfa = false);
public sealed record AdminPasswordResetResult(string? TemporaryPassword, bool EmailSent, string Message);
public sealed record AdminUserOrgDto(Guid OrganizationId, string OrganizationName, OrganizationRole Role);
public sealed record AdminUserDto(Guid Id, string Email, string FullName, string Status, bool MfaEnabled,
    DateTimeOffset CreatedAt, List<AdminUserOrgDto> Organizations);

// ---- Vendor: customer companies
public sealed record AdminCustomerLoginDto(Guid UserId, string Email, string FullName, OrganizationRole Role);
public sealed record AdminCustomerDto(Guid Id, string Name, string Status, DateTimeOffset CreatedAt, int UserCount,
    int DeviceCount, int RdpServerCount, List<AdminCustomerLoginDto> Admins, bool IsVendor);
public sealed record DeleteCustomerRequest(string ConfirmName);
public sealed record DeleteCustomerResult(string Message);

// ---- VPN server agent / client app releases (vendor)
public sealed record AgentReleaseHistoryDto(string Version, string ReleaseNotes, bool AutoUpdateEnabled,
    DateTimeOffset ReleasedAt, string ReleasedByEmail, bool IsCurrent);
public sealed record AgentReleaseSettingsRequest(bool AutoUpdateEnabled, string? ReleaseNotes = null);
public sealed record FleetCustomerVersionsDto(Guid OrganizationId, string OrganizationName, int Devices, int Outdated,
    Dictionary<string, int> Versions);
public sealed record FleetVersionsDto(string? ReleasedVersion, string? BuiltVersion, bool AutoUpdateEnabled, int Devices,
    int Outdated, int UpdatesQueued, Dictionary<string, int> Versions, List<FleetCustomerVersionsDto> Customers);
public sealed record FleetUpdateRequest(Guid? OrganizationId = null);
