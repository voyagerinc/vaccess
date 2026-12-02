namespace Voyager.Shared.Models;

public enum OrganizationRole
{
    Owner = 0,
    Admin = 1,
    ItOperator = 2,
    StandardUser = 3,
    ReadOnlyAuditor = 4
}

public enum DeviceStatus
{
    Pending = 0,
    Approved = 1,
    Online = 2,
    Offline = 3,
    Revoked = 4,
    Error = 5
}

public enum ConnectionType
{
    None = 0,
    Direct = 1,
    Relay = 2
}

public enum TransportMode
{
    WireGuardNT = 0,
    RelayTunnelFallback = 1
}

/// <summary>Separately licensed products.</summary>
public enum LicenseProduct
{
    /// <summary>Voyager Remote Access (WireGuard VPN / relay): device quota per organization.</summary>
    RemoteAccessVpn = 0,
    /// <summary>Voyager RemoteApp Server Manager (RDP RemoteApps): server activations per organization.</summary>
    RemoteAppRdp = 1
}

public enum LicensePlan
{
    FreeTrial = 0,
    SmallBusiness = 1,
    Business = 2,
    MspReseller = 3,
    SelfHosted = 4
}

public enum LicenseStatus
{
    Trial = 0,
    Active = 1,
    GracePeriod = 2,
    Suspended = 3,
    Expired = 4
}
