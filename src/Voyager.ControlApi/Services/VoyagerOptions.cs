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

    /// <summary>Folder holding uploaded software builds (mount a persistent volume here in Docker).</summary>
    public string? SoftwareStorePath { get; set; }

    /// <summary>
    /// Shared secret that lets the GitHub Actions build publish a new Server Manager EXE without a portal login
    /// (header X-Voyager-Release-Token). At least 32 characters; leave empty to disable automatic publishing.
    /// </summary>
    public string? ReleaseUploadToken { get; set; }

    /// <summary>Public address of the admin portal (e.g. https://vaccess.voyager.co.in), used for links in emails.
    /// Links are never built from the request's Host header.</summary>
    public string? PortalUrl { get; set; }

    /// <summary>Outgoing mail for password-reset emails. Leave Host empty to disable email.</summary>
    public SmtpOptions Smtp { get; set; } = new();
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }
    /// <summary>587 (STARTTLS) or 25. Port 465 (implicit TLS) is not supported by the .NET SMTP client.</summary>
    public int Port { get; set; } = 587;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }
    public string FromName { get; set; } = "Voyager";
    public bool EnableSsl { get; set; } = true;
}
