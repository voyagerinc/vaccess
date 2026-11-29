using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class DemoSeedService(
    VoyagerDbContext db,
    IOptions<VoyagerOptions> options,
    ILogger<DemoSeedService> logger)
{
    private readonly VoyagerOptions _options = options.Value;

    public async Task SeedIfEmptyAsync(CancellationToken ct = default)
    {
        if (!await db.RelayNodes.AnyAsync(ct))
        {
            db.RelayNodes.Add(new RelayNodeEntity
            {
                Name = _options.DefaultRelayName,
                Endpoint = _options.DefaultRelayEndpoint,
                WebSocketEndpoint = _options.DefaultRelayWebSocketEndpoint,
                ActiveSessions = 0,
                BytesRelayed = 0,
                LastHeartbeatUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }

        if (!string.IsNullOrWhiteSpace(_options.BootstrapAdminEmail) &&
            !string.IsNullOrWhiteSpace(_options.BootstrapAdminPassword))
        {
            await EnsureBootstrapAdminAsync(_options.BootstrapAdminEmail, _options.BootstrapAdminPassword, _options.BootstrapOrganizationName, ct);
        }

        if (!_options.SeedDemoData || await db.Organizations.AnyAsync(ct))
            return;

        var org = new OrganizationEntity
        {
            Name = "Voyager Demo Corp",
            Status = "Active",
            Plan = LicensePlan.Business,
            SubnetThirdOctet = 10,
            NextHostOctet = 12
        };
        db.Organizations.Add(org);

        var adminEmail = string.IsNullOrWhiteSpace(_options.BootstrapAdminEmail)
            ? "sales@voyager.co.in"
            : _options.BootstrapAdminEmail.Trim();
        var adminPassword = string.IsNullOrWhiteSpace(_options.BootstrapAdminPassword)
            ? "Diya@1978#"
            : _options.BootstrapAdminPassword;

        var admin = new UserEntity
        {
            Email = adminEmail,
            NormalizedEmail = adminEmail.ToUpperInvariant(),
            FullName = "Voyager Administrator",
            Status = "Active"
        };
        admin.PasswordHash = SecurityHelpers.HashPassword(admin, adminPassword);

        var standardUser = new UserEntity
        {
            Email = "remote@voyager.local",
            NormalizedEmail = "REMOTE@VOYAGER.LOCAL",
            FullName = "Remote Employee",
            Status = "Active"
        };
        standardUser.PasswordHash = SecurityHelpers.HashPassword(standardUser, "VoyagerUser!2026");

        db.Users.AddRange(admin, standardUser);

        db.Memberships.AddRange(
            new MembershipEntity { OrganizationId = org.Id, UserId = admin.Id, Role = OrganizationRole.Owner, Status = "Active" },
            new MembershipEntity { OrganizationId = org.Id, UserId = standardUser.Id, Role = OrganizationRole.StandardUser, Status = "Active" }
        );

        db.Licenses.Add(new LicenseEntity
        {
            OrganizationId = org.Id,
            Plan = LicensePlan.Business,
            Status = LicenseStatus.Active,
            DeviceLimit = 100,
            StartsAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(365),
            OfflineGraceHours = 72,
            LicenseKeyHash = SecurityHelpers.Sha256Hex("VOY-BIZ-DEMO-2026"),
            MaskedKey = "VOY-BIZ-****2026",
            AllowAuditExport = true,
            AllowRelayFallback = true,
            AllowSelfHosted = false
        });

        // Pre-seed one sample enrollment token for quick onboarding
        db.EnrollmentTokens.Add(new EnrollmentTokenEntity
        {
            OrganizationId = org.Id,
            TokenHash = SecurityHelpers.Sha256Hex("VOY-DEMO-ENROLL-2026"),
            TokenPreview = "VOY-DEMO-...2026",
            Label = "Default Demo Enrollment Token",
            AutoApprove = true,
            MaxUses = 25,
            UsesCount = 0,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });

        // Seed a sample Windows Server target device (Online in demo, or pending real agent)
        var serverKeys = WireGuardKeyPair.Generate();
        var serverDevice = new DeviceEntity
        {
            OrganizationId = org.Id,
            Hostname = "PROD-WIN-SRV01",
            DisplayName = "Finance ERP Windows Server",
            OsVersion = "Windows Server 2022 Standard",
            AgentVersion = "1.0.0",
            HardwareFingerprint = "DEMO-SRV-01-FINGERPRINT",
            DeviceSecretHash = SecurityHelpers.Sha256Hex("demo-server-secret"),
            Status = DeviceStatus.Online,
            PrivateOverlayIp = "100.64.10.10",
            PublicEndpoint = null, // No static IP / behind strict NAT -> demonstrates Relay fallback cleanly
            LocalEndpoint = "192.168.10.25:51820",
            NatType = "Symmetric NAT",
            ConnectionType = ConnectionType.Relay,
            LatencyMs = 28,
            LastSeen = DateTimeOffset.UtcNow,
            TagsJson = JsonSerializer.Serialize(new[] { "production", "finance", "windows-server" })
        };
        db.Devices.Add(serverDevice);
        db.DeviceIdentities.Add(new DeviceIdentityEntity
        {
            DeviceId = serverDevice.Id,
            WireGuardPublicKey = serverKeys.PublicKeyBase64,
            EnrollmentStatus = "Approved",
            KeyVersion = 1
        });

        var pendingKeys = WireGuardKeyPair.Generate();
        var pendingDevice = new DeviceEntity
        {
            OrganizationId = org.Id,
            Hostname = "WAREHOUSE-PC04",
            DisplayName = "Warehouse Workstation 04",
            OsVersion = "Windows 11 Pro 24H2",
            AgentVersion = "1.0.0",
            HardwareFingerprint = "DEMO-PC-04-FINGERPRINT",
            DeviceSecretHash = SecurityHelpers.Sha256Hex("demo-pc04-secret"),
            Status = DeviceStatus.Pending,
            PrivateOverlayIp = "100.64.10.11",
            NatType = "Port-Restricted NAT",
            ConnectionType = ConnectionType.None,
            LastSeen = DateTimeOffset.UtcNow.AddMinutes(-2),
            TagsJson = JsonSerializer.Serialize(new[] { "warehouse", "workstation" })
        };
        db.Devices.Add(pendingDevice);
        db.DeviceIdentities.Add(new DeviceIdentityEntity
        {
            DeviceId = pendingDevice.Id,
            WireGuardPublicKey = pendingKeys.PublicKeyBase64,
            EnrollmentStatus = "Pending",
            KeyVersion = 1
        });

        db.AccessPolicies.Add(new AccessPolicyEntity
        {
            OrganizationId = org.Id,
            Name = "Remote Employees -> Finance Server",
            Description = "Allows remote employees to initiate RDP to production finance servers.",
            IsEnabled = true,
            AllowedUserIdsJson = JsonSerializer.Serialize(new[] { standardUser.Id }),
            AllowedDeviceIdsJson = JsonSerializer.Serialize(new[] { serverDevice.Id }),
            AllowedTagsJson = JsonSerializer.Serialize(new[] { "finance" }),
            AllowRdp = true
        });

        db.AuditEvents.Add(new AuditEventEntity
        {
            OrganizationId = org.Id,
            ActorEmail = "system@voyager.local",
            Action = "OrganizationSeeded",
            TargetType = "Organization",
            TargetId = org.Id.ToString(),
            Outcome = "Success",
            SourceIp = "127.0.0.1",
            Details = "Initialized Voyager Demo Corp with Business license and sample devices."
        });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded demo organization 'Voyager Demo Corp' ({AdminEmail}).", adminEmail);
    }

    private async Task EnsureBootstrapAdminAsync(string email, string password, string orgName, CancellationToken ct)
    {
        var cleanEmail = email.Trim();
        var normEmail = cleanEmail.ToUpperInvariant();

        var org = await db.Organizations.FirstOrDefaultAsync(ct);
        if (org is null)
        {
            org = new OrganizationEntity
            {
                Name = string.IsNullOrWhiteSpace(orgName) ? "Voyager" : orgName.Trim(),
                Status = "Active",
                Plan = LicensePlan.Business,
                SubnetThirdOctet = 10,
                NextHostOctet = 10
            };
            db.Organizations.Add(org);
            await db.SaveChangesAsync(ct);

            db.Licenses.Add(new LicenseEntity
            {
                OrganizationId = org.Id,
                Plan = LicensePlan.Business,
                Status = LicenseStatus.Active,
                DeviceLimit = 100,
                StartsAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(365),
                OfflineGraceHours = 72,
                LicenseKeyHash = SecurityHelpers.Sha256Hex($"BOOTSTRAP-{org.Id:N}"),
                MaskedKey = "VOY-BIZ-ADMIN",
                AllowAuditExport = true,
                AllowRelayFallback = true,
                AllowSelfHosted = true
            });
            await db.SaveChangesAsync(ct);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail, ct);
        if (user is null)
        {
            user = new UserEntity
            {
                Email = cleanEmail,
                NormalizedEmail = normEmail,
                FullName = "Voyager Administrator",
                Status = "Active"
            };
            user.PasswordHash = SecurityHelpers.HashPassword(user, password);
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            user.PasswordHash = SecurityHelpers.HashPassword(user, password);
            user.Status = "Active";
            await db.SaveChangesAsync(ct);
        }

        var membership = await db.Memberships.FirstOrDefaultAsync(
            m => m.OrganizationId == org.Id && m.UserId == user.Id, ct);
        if (membership is null)
        {
            db.Memberships.Add(new MembershipEntity
            {
                OrganizationId = org.Id,
                UserId = user.Id,
                Role = OrganizationRole.Owner,
                Status = "Active"
            });
            await db.SaveChangesAsync(ct);
        }
        else if (membership.Role != OrganizationRole.Owner || membership.Status != "Active")
        {
            membership.Role = OrganizationRole.Owner;
            membership.Status = "Active";
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("Bootstrapped admin user '{AdminEmail}' for organization '{OrgName}'.", cleanEmail, org.Name);
    }
}
