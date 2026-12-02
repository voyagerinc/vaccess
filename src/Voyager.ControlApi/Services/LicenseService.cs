using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class LicenseService(VoyagerDbContext db)
{
    /// <summary>Masked key of a company that has no VPN license (vendor-provisioned RDP-only customer).</summary>
    public const string NoVpnLicenseMaskedKey = "NO-VPN-LICENSE";

    private const string NoVpnLicenseReason =
        "This company has no VPN license (it is licensed for RDP only). Ask Voyager for a VPN license key (VOY-BIZ-...).";

    public static bool HasVpnLicense(LicenseEntity license) => license.MaskedKey != NoVpnLicenseMaskedKey;

    /// <summary>
    /// Marks a company as RDP-only: no 14-day VPN trial is created, VPN devices cannot enroll or connect
    /// until a VPN key is activated.
    /// </summary>
    public async Task MarkNoVpnLicenseAsync(Guid organizationId, CancellationToken ct = default)
    {
        if (await db.Licenses.AnyAsync(l => l.OrganizationId == organizationId, ct)) return;
        var now = DateTimeOffset.UtcNow;
        db.Licenses.Add(new LicenseEntity
        {
            OrganizationId = organizationId,
            Plan = LicensePlan.FreeTrial,
            Status = LicenseStatus.Expired,
            DeviceLimit = 0,
            StartsAt = now,
            ExpiresAt = now,
            OfflineGraceHours = 0,
            LicenseKeyHash = SecurityHelpers.Sha256Hex($"NOVPN-{organizationId:N}"),
            MaskedKey = NoVpnLicenseMaskedKey,
            AllowAuditExport = true,
            AllowRelayFallback = false,
            AllowSelfHosted = false
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<LicenseEntity> EnsureOrganizationLicenseAsync(Guid organizationId, CancellationToken ct = default)
    {
        var license = await db.Licenses.FirstOrDefaultAsync(l => l.OrganizationId == organizationId, ct);
        if (license is not null)
        {
            RefreshDynamicStatus(license);
            return license;
        }

        license = new LicenseEntity
        {
            OrganizationId = organizationId,
            Plan = LicensePlan.FreeTrial,
            Status = LicenseStatus.Trial,
            DeviceLimit = 5,
            StartsAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(14),
            OfflineGraceHours = 72,
            LicenseKeyHash = SecurityHelpers.Sha256Hex($"TRIAL-{organizationId:N}"),
            MaskedKey = "VOY-TRIAL-14DAY",
            AllowAuditExport = true,
            AllowRelayFallback = true,
            AllowSelfHosted = false
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync(ct);
        return license;
    }

    public LicenseStatus RefreshDynamicStatus(LicenseEntity license)
    {
        if (license.Status == LicenseStatus.Suspended) return LicenseStatus.Suspended;

        var now = DateTimeOffset.UtcNow;
        if (now <= license.ExpiresAt)
        {
            license.Status = license.Plan == LicensePlan.FreeTrial ? LicenseStatus.Trial : LicenseStatus.Active;
            return license.Status;
        }

        var graceEnd = license.ExpiresAt.AddHours(license.OfflineGraceHours);
        license.Status = now <= graceEnd ? LicenseStatus.GracePeriod : LicenseStatus.Expired;
        return license.Status;
    }

    public async Task<(bool Allowed, string? Reason)> CanEnrollOrApproveDeviceAsync(Guid organizationId, CancellationToken ct = default)
    {
        var license = await EnsureOrganizationLicenseAsync(organizationId, ct);
        if (!HasVpnLicense(license)) return (false, NoVpnLicenseReason);
        var status = RefreshDynamicStatus(license);

        if (status is LicenseStatus.Expired or LicenseStatus.Suspended)
            return (false, $"VPN license is {status}. Please activate or renew a VPN license.");

        var activeDevices = await db.Devices.CountAsync(
            d => d.OrganizationId == organizationId && d.Status != DeviceStatus.Revoked,
            ct);

        if (activeDevices >= license.DeviceLimit)
            return (false, $"License device limit reached ({activeDevices}/{license.DeviceLimit}).");

        return (true, null);
    }

    public async Task<(bool Allowed, string? Reason)> CanEstablishConnectionAsync(Guid organizationId, CancellationToken ct = default)
    {
        var license = await EnsureOrganizationLicenseAsync(organizationId, ct);
        if (!HasVpnLicense(license)) return (false, $"Connections blocked: {NoVpnLicenseReason}");
        var status = RefreshDynamicStatus(license);

        if (status is LicenseStatus.Expired or LicenseStatus.Suspended)
            return (false, $"Connections blocked: VPN license is {status}.");

        return (true, null);
    }

    public async Task<IssuedLicenseDto> GenerateCustomerLicenseAsync(
        GenerateLicenseRequest request,
        string issuedByEmail,
        CancellationToken ct = default)
    {
        var prefix = request.Product == LicenseProduct.RemoteAppRdp
            ? "VOY-RDP"
            : request.Plan switch
            {
                LicensePlan.SmallBusiness => "VOY-SB",
                LicensePlan.Business => "VOY-BIZ",
                LicensePlan.MspReseller => "VOY-MSP",
                LicensePlan.SelfHosted => "VOY-SELF",
                _ => "VOY-TRIAL"
            };

        var seg1 = SecurityHelpers.GenerateSecureToken(3).ToUpperInvariant()[..4];
        var seg2 = SecurityHelpers.GenerateSecureToken(3).ToUpperInvariant()[..4];
        var seg3 = SecurityHelpers.GenerateSecureToken(3).ToUpperInvariant()[..4];
        var rawKey = $"{prefix}-{seg1}-{seg2}-{seg3}";

        var entity = new IssuedLicenseEntity
        {
            LicenseKey = rawKey,
            KeyHash = SecurityHelpers.Sha256Hex(rawKey),
            CustomerName = request.CustomerName.Trim(),
            CustomerEmail = request.CustomerEmail.Trim(),
            Plan = request.Plan,
            DeviceLimit = Math.Clamp(request.DeviceLimit, 1, 10000),
            DurationDays = Math.Clamp(request.DurationDays, 1, 3650),
            OfflineGraceHours = Math.Clamp(request.OfflineGraceHours, 0, 720),
            AllowSelfHosted = request.AllowSelfHosted || request.Plan == LicensePlan.SelfHosted,
            TargetOrganizationId = request.TargetOrganizationId,
            IssuedByEmail = issuedByEmail,
            Product = request.Product
        };

        db.IssuedLicenses.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToIssuedDto(entity);
    }

    public async Task<List<IssuedLicenseDto>> ListIssuedLicensesAsync(CancellationToken ct = default)
    {
        var rows = await db.IssuedLicenses.OrderByDescending(l => l.IssuedAt).ToListAsync(ct);
        return rows.Select(ToIssuedDto).ToList();
    }

    public async Task<bool> RevokeIssuedLicenseAsync(Guid issuedLicenseId, CancellationToken ct = default)
    {
        var entity = await db.IssuedLicenses.FirstOrDefaultAsync(l => l.Id == issuedLicenseId, ct);
        if (entity is null) return false;
        entity.Revoked = true;

        if (entity.RedeemedOrganizationId is Guid rdpOrgId && entity.Product == LicenseProduct.RemoteAppRdp)
        {
            var rdpLic = await db.RemoteAppLicenses.FirstOrDefaultAsync(l => l.OrganizationId == rdpOrgId, ct);
            if (rdpLic is not null && rdpLic.LicenseKeyHash == entity.KeyHash)
                rdpLic.Suspended = true;
        }
        else if (entity.RedeemedOrganizationId is Guid redeemedOrgId)
        {
            var orgLic = await db.Licenses.FirstOrDefaultAsync(l => l.OrganizationId == redeemedOrgId, ct);
            if (orgLic is not null && orgLic.LicenseKeyHash == entity.KeyHash)
            {
                orgLic.Status = LicenseStatus.Suspended;
            }
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<(bool Success, string? Error, LicenseDto? License)> ActivateKeyAsync(
        Guid organizationId,
        string licenseKey,
        CancellationToken ct = default)
    {
        var clean = licenseKey.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean) || clean.Length < 10)
            return (false, "Invalid license key format.", null);

        var keyHash = SecurityHelpers.Sha256Hex(clean);
        var issued = await db.IssuedLicenses.FirstOrDefaultAsync(l => l.KeyHash == keyHash, ct);

        LicensePlan plan;
        int limit;
        int days;
        int graceHours = 72;
        bool selfHosted;

        if (issued is not null)
        {
            if (issued.Revoked)
                return (false, "This license key has been revoked.", null);
            if (issued.RedeemedOrganizationId.HasValue && issued.RedeemedOrganizationId.Value != organizationId)
                return (false, "This license key has already been activated by another organization.", null);
            if (issued.TargetOrganizationId.HasValue && issued.TargetOrganizationId.Value != organizationId)
                return (false, "This license key is bound to a different organization.", null);

            if (issued.Product == LicenseProduct.RemoteAppRdp)
            {
                await ApplyRemoteAppLicenseAsync(organizationId, issued, clean, keyHash, ct);
                var vpn = await EnsureOrganizationLicenseAsync(organizationId, ct);
                return (true, null, await ToDtoAsync(vpn, ct));
            }

            plan = issued.Plan;
            limit = issued.DeviceLimit;
            days = issued.DurationDays;
            graceHours = issued.OfflineGraceHours;
            selfHosted = issued.AllowSelfHosted;

            issued.RedeemedOrganizationId = organizationId;
            issued.RedeemedAt ??= DateTimeOffset.UtcNow;
        }
        else
        {
            (LicensePlan Plan, int Limit, int Days, bool SelfHosted)? parsed = clean switch
            {
                _ when clean.StartsWith("VOY-SB-") => (LicensePlan.SmallBusiness, 25, 365, false),
                _ when clean.StartsWith("VOY-BIZ-") => (LicensePlan.Business, 100, 365, false),
                _ when clean.StartsWith("VOY-MSP-") => (LicensePlan.MspReseller, 500, 365, false),
                _ when clean.StartsWith("VOY-SELF-") => (LicensePlan.SelfHosted, 250, 365, true),
                _ => null
            };

            if (parsed is null)
                return (false, "Unrecognized or unissued license key.", null);

            plan = parsed.Value.Plan;
            limit = parsed.Value.Limit;
            days = parsed.Value.Days;
            selfHosted = parsed.Value.SelfHosted;
        }

        var license = await EnsureOrganizationLicenseAsync(organizationId, ct);
        var org = await db.Organizations.FirstAsync(o => o.Id == organizationId, ct);

        license.Plan = plan;
        license.Status = LicenseStatus.Active;
        license.DeviceLimit = limit;
        license.StartsAt = DateTimeOffset.UtcNow;
        license.ExpiresAt = DateTimeOffset.UtcNow.AddDays(days);
        license.OfflineGraceHours = graceHours;
        license.AllowAuditExport = true;
        license.AllowRelayFallback = true;
        license.AllowSelfHosted = selfHosted;
        license.LicenseKeyHash = keyHash;
        license.MaskedKey = clean.Length > 8 ? $"{clean[..8]}****{clean[^4..]}" : "VOY-****";

        org.Plan = plan;
        await db.SaveChangesAsync(ct);

        var dto = await ToDtoAsync(license, ct);
        return (true, null, dto);
    }

    /// <summary>Activates an RDP (RemoteApp) key on the organization - the VPN license is not touched.</summary>
    private async Task ApplyRemoteAppLicenseAsync(
        Guid organizationId,
        IssuedLicenseEntity issued,
        string cleanKey,
        string keyHash,
        CancellationToken ct)
    {
        var rdp = await db.RemoteAppLicenses.FirstOrDefaultAsync(l => l.OrganizationId == organizationId, ct);
        if (rdp is null)
        {
            rdp = new RemoteAppLicenseEntity { OrganizationId = organizationId };
            db.RemoteAppLicenses.Add(rdp);
        }

        // Re-activating the same key keeps its original period; a new key starts a new period.
        if (rdp.LicenseKeyHash != keyHash)
        {
            rdp.StartsAt = DateTimeOffset.UtcNow;
            rdp.ExpiresAt = DateTimeOffset.UtcNow.AddDays(issued.DurationDays);
        }
        rdp.ServerLimit = issued.DeviceLimit;
        rdp.OfflineGraceHours = issued.OfflineGraceHours;
        rdp.Suspended = false;
        rdp.LicenseKeyHash = keyHash;
        rdp.MaskedKey = cleanKey.Length > 8 ? $"{cleanKey[..8]}****{cleanKey[^4..]}" : "VOY-****";

        issued.RedeemedOrganizationId = organizationId;
        issued.RedeemedAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static IssuedLicenseDto ToIssuedDto(IssuedLicenseEntity e)
    {
        var status = e.Revoked
            ? "Revoked"
            : (e.RedeemedOrganizationId.HasValue ? "Redeemed" : "Available");

        return new IssuedLicenseDto(
            e.Id,
            e.LicenseKey,
            e.CustomerName,
            e.CustomerEmail,
            e.Plan,
            e.DeviceLimit,
            e.DurationDays,
            e.OfflineGraceHours,
            e.AllowSelfHosted,
            e.TargetOrganizationId,
            e.RedeemedOrganizationId,
            status,
            e.IssuedByEmail,
            e.IssuedAt,
            e.RedeemedAt,
            Product: e.Product);
    }

    public async Task<LicenseDto> ToDtoAsync(LicenseEntity license, CancellationToken ct = default)
    {
        RefreshDynamicStatus(license);
        var activeCount = await db.Devices.CountAsync(
            d => d.OrganizationId == license.OrganizationId && d.Status != DeviceStatus.Revoked,
            ct);

        return new LicenseDto(
            license.Id,
            license.OrganizationId,
            license.Plan,
            license.Status,
            license.DeviceLimit,
            activeCount,
            license.StartsAt,
            license.ExpiresAt,
            license.OfflineGraceHours,
            license.MaskedKey,
            license.AllowAuditExport,
            license.AllowRelayFallback,
            license.AllowSelfHosted
        );
    }
}
