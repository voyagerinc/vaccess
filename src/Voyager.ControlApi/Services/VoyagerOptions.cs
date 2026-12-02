namespace Voyager.ControlApi.Services;

public sealed class VoyagerOptions
{
    public string JwtIssuer { get; set; } = "VoyagerControlPlane";
    public string JwtAudience { get; set; } = "VoyagerClients";
    public string JwtSigningKey { get; set; } = "Voyager-Dev-Signing-Key-Change-In-Production-2026-Minimum-32-Chars!";
    public int AccessTokenMinutes { get; set; } = 60;
    public int RefreshTokenDays { get; set; } = 14;
    public string RelaySharedSecret { get; set; } = "Voyager-Relay-HMAC-Secret-Change-In-Prod-2026!";
    public string DefaultRelayName { get; set; } = "relay-primary-1";
    public string DefaultRelayEndpoint { get; set; } = "127.0.0.1:51821";
    public string DefaultRelayWebSocketEndpoint { get; set; } = "ws://127.0.0.1:51822/relay";
    public string LatestAgentVersion { get; set; } = "1.0.0";
    public bool SeedDemoData { get; set; } = true;
    public string? BootstrapAdminEmail { get; set; }
    public string? BootstrapAdminPassword { get; set; }
    public string BootstrapOrganizationName { get; set; } = "Voyager";
    public string? UpdaterUrl { get; set; }

    /// <summary>
    /// Vendor (platform) administrators who may generate customer licenses, publish software builds
    /// and control the cloud deployment. BootstrapAdminEmail is always included. When both are empty,
    /// the Owner(s) of the oldest organization are treated as platform administrators.
    /// </summary>
    public string[] PlatformAdminEmails { get; set; } = [];

    /// <summary>Allow organizations on the 14-day FreeTrial (no purchased key) to use the RemoteApp Server Manager.</summary>
    public bool RemoteAppAllowTrial { get; set; }

    /// <summary>Folder holding uploaded software builds (mount a persistent volume here in Docker).</summary>
    public string? SoftwareStorePath { get; set; }
}
