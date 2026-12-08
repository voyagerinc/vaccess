using Voyager.Shared.Models;

namespace Voyager.ControlApi.Data;

public sealed class OrganizationEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "Active";
    public LicensePlan Plan { get; set; } = LicensePlan.FreeTrial;
    public int SubnetThirdOctet { get; set; }
    public int NextHostOctet { get; set; } = 10;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string SubnetCidr => $"100.64.{SubnetThirdOctet}.0/24";
}

public sealed class UserEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public bool MfaEnabled { get; set; }
    public string? MfaSecretBase32 { get; set; }
    public string RecoveryCodesJson { get; set; } = "[]";
    public string? PasswordResetTokenHash { get; set; }
    public DateTimeOffset? PasswordResetExpiresAt { get; set; }
    public string Status { get; set; } = "Active";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class MembershipEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public OrganizationRole Role { get; set; } = OrganizationRole.StandardUser;
    public string Status { get; set; } = "Active";
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RefreshSessionEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid OrganizationId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string DeviceInfo { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class DeviceEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = "1.0.0";
    public string HardwareFingerprint { get; set; } = string.Empty;
    public string DeviceSecretHash { get; set; } = string.Empty;
    public DeviceStatus Status { get; set; } = DeviceStatus.Pending;
    public string PrivateOverlayIp { get; set; } = string.Empty;
    public string? PublicEndpoint { get; set; }
    public string? LocalEndpoint { get; set; }
    public string? NatType { get; set; }
    public ConnectionType ConnectionType { get; set; } = ConnectionType.None;
    public int? LatencyMs { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string TagsJson { get; set; } = "[]";
    public bool UpdateRequested { get; set; }
    public string? TargetVersion { get; set; }
    /// <summary>Last update version offered to this device and when (prevents re-offering every heartbeat after a failed update).</summary>
    public string? UpdateOfferedVersion { get; set; }
    public DateTimeOffset? UpdateOfferedAt { get; set; }
    /// <summary>Remote Desktop port reported by the agent (null = not reported yet, use 3389).</summary>
    public int? RdpPort { get; set; }
}

public sealed class DeviceIdentityEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeviceId { get; set; }
    public string WireGuardPublicKey { get; set; } = string.Empty;
    public string EnrollmentStatus { get; set; } = "Pending";
    public int KeyVersion { get; set; } = 1;
    public DateTimeOffset RotatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class EnrollmentTokenEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string TokenPreview { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public bool AutoApprove { get; set; }
    public int MaxUses { get; set; } = 5;
    public int UsesCount { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AccessPolicyEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string AllowedUserIdsJson { get; set; } = "[]";
    public string AllowedDeviceIdsJson { get; set; } = "[]";
    public string AllowedTagsJson { get; set; } = "[]";
    public bool AllowRdp { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class LicenseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public LicensePlan Plan { get; set; } = LicensePlan.FreeTrial;
    public LicenseStatus Status { get; set; } = LicenseStatus.Trial;
    public int DeviceLimit { get; set; } = 5;
    public DateTimeOffset StartsAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddDays(14);
    public int OfflineGraceHours { get; set; } = 72;
    public string LicenseKeyHash { get; set; } = string.Empty;
    public string MaskedKey { get; set; } = "VOY-TRIAL-****";
    public bool AllowAuditExport { get; set; } = true;
    public bool AllowRelayFallback { get; set; } = true;
    public bool AllowSelfHosted { get; set; }
}

public sealed class ConnectionEventEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string UserEmail { get; set; } = string.Empty;
    public Guid SourceDeviceId { get; set; }
    public string SourceDeviceName { get; set; } = string.Empty;
    public Guid TargetDeviceId { get; set; }
    public string TargetDeviceName { get; set; } = string.Empty;
    public ConnectionType ConnectionType { get; set; }
    public string Result { get; set; } = string.Empty;
    public string? FailureReason { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuditEventEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string ActorEmail { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string TargetType { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public string SourceIp { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RelayNodeEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string WebSocketEndpoint { get; set; } = string.Empty;
    public int ActiveSessions { get; set; }
    public long BytesRelayed { get; set; }
    public DateTimeOffset LastHeartbeatUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class IssuedLicenseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string LicenseKey { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerEmail { get; set; } = string.Empty;
    public LicensePlan Plan { get; set; } = LicensePlan.SmallBusiness;
    public int DeviceLimit { get; set; } = 25;
    public int DurationDays { get; set; } = 365;
    public int OfflineGraceHours { get; set; } = 72;
    public bool AllowSelfHosted { get; set; }
    public Guid? TargetOrganizationId { get; set; }
    public Guid? RedeemedOrganizationId { get; set; }
    public bool Revoked { get; set; }
    public string IssuedByEmail { get; set; } = string.Empty;
    public DateTimeOffset IssuedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RedeemedAt { get; set; }
    public LicenseProduct Product { get; set; } = LicenseProduct.RemoteAccessVpn;
}

public sealed class TunnelSessionEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid SourceDeviceId { get; set; }
    public Guid TargetDeviceId { get; set; }
    public string RelayEndpoint { get; set; } = string.Empty;
    public string RelayWebSocketEndpoint { get; set; } = string.Empty;
    public string RelayToken { get; set; } = string.Empty;
    public int TargetRdpPort { get; set; } = 3389;
    public bool DeliveredToHost { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddMinutes(5);
}

public sealed class AgentReleaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Version { get; set; } = "1.0.0";
    public string MinimumSupportedVersion { get; set; } = "1.0.0";
    public string ReleaseNotes { get; set; } = "Voyager Remote Access Windows Agent (WireGuardNT + Cloud Relay + Auto-Update)";
    public string? PackageUrl { get; set; }
    public string? DesktopDownloadUrl { get; set; }
    public bool AutoUpdateEnabled { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string UpdatedByEmail { get; set; } = "system@voyager.local";
}

/// <summary>
/// RDP license (RemoteApp Server Manager) of an organization. Independent of the VPN LicenseEntity:
/// own period, server limit and status.
/// </summary>
public sealed class RemoteAppLicenseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public int ServerLimit { get; set; } = 1;
    public DateTimeOffset StartsAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddDays(365);
    public int OfflineGraceHours { get; set; } = 72;
    public bool Suspended { get; set; }
    public string LicenseKeyHash { get; set; } = string.Empty;
    public string MaskedKey { get; set; } = string.Empty;
}

/// <summary>One Windows server running the RemoteApp Server Manager, bound to an organization's license.</summary>
public sealed class RemoteAppActivationEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string MachineIdHash { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string SecretHash { get; set; } = string.Empty;
    public string ActivatedByEmail { get; set; } = string.Empty;
    public string AppVersion { get; set; } = string.Empty;
    public string LastIp { get; set; } = string.Empty;
    public DateTimeOffset ActivatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastValidatedAt { get; set; }
    public bool Revoked { get; set; }
    /// <summary>The company admin asked this server to install the latest published Server Manager.</summary>
    public bool UpdateRequested { get; set; }
    public DateTimeOffset? UpdateRequestedAt { get; set; }
    /// <summary>Version the server ran before its last version change, and when it changed.</summary>
    public string? PreviousVersion { get; set; }
    public DateTimeOffset? VersionChangedAt { get; set; }
}

/// <summary>Platform-wide key/value secrets persisted in the database (e.g. the license signing key).</summary>
public sealed class PlatformSecretEntity
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SupportTicketEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid? ActivationId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Status { get; set; } = "Open";
    public string CreatedByEmail { get; set; } = string.Empty;
    public string Diagnostics { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SupportMessageEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TicketId { get; set; }
    public string Author { get; set; } = string.Empty;
    public bool FromVendor { get; set; }
    public string Body { get; set; } = string.Empty;
    public string? Action { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A user's laptop connected by VPN to an office device (the gateway). Short-lived; the app renews it.</summary>
public sealed class VpnSessionEntity
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string UserEmail { get; set; } = string.Empty;
    public Guid GatewayDeviceId { get; set; }
    /// <summary>Relay identity of the laptop end (the laptop is not an enrolled device).</summary>
    public Guid ClientPeerId { get; set; }
    public string ClientPublicKey { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    /// <summary>Laptop's VPN address, e.g. 100.96.12.5.</summary>
    public string ClientAddress { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Revoked { get; set; }
}
