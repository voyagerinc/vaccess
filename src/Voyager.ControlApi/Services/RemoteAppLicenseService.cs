using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Licenses the Voyager RemoteApp Server Manager: a company administrator signs in from the Windows server,
/// the server is bound (by machine id) to the organization's license, and the app receives a signed license
/// document that states the license period and how long it may be used offline.
/// </summary>
public sealed partial class RemoteAppLicenseService(
    VoyagerDbContext db,
    LicenseSigningService signer)
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public sealed record Result<T>(int StatusCode, string? Error, string? Code, T? Value);

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex MachineIdPattern();

    public static string StatusOf(RemoteAppLicenseEntity lic)
    {
        if (lic.Suspended) return "Suspended";
        var now = DateTimeOffset.UtcNow;
        if (now <= lic.ExpiresAt) return "Active";
        return now <= lic.ExpiresAt.AddHours(lic.OfflineGraceHours) ? "GracePeriod" : "Expired";
    }

    /// <summary>Whether the organization's RDP license (separate from the VPN license) allows using the Server Manager.</summary>
    public async Task<(bool Usable, string? Reason, RemoteAppLicenseEntity? License)> CheckOrganizationAsync(Guid organizationId, CancellationToken ct = default)
    {
        var lic = await db.RemoteAppLicenses.FirstOrDefaultAsync(l => l.OrganizationId == organizationId, ct);
        if (lic is null)
            return (false, "This company has no RDP license (RemoteApp Server Manager). Please contact Voyager, or activate your VOY-RDP key in the portal (Licensing).", null);

        return StatusOf(lic) switch
        {
            "Suspended" => (false, "The RDP license for this company has been suspended or revoked. Please contact Voyager.", lic),
            "Expired" => (false, $"The RDP license for this company expired on {lic.ExpiresAt:dd MMM yyyy}. Please contact Voyager to renew.", lic),
            _ => (true, null, lic)
        };
    }

    public async Task<RemoteAppLicenseDto> GetLicenseDtoAsync(Guid organizationId, CancellationToken ct = default)
    {
        var lic = await db.RemoteAppLicenses.AsNoTracking().FirstOrDefaultAsync(l => l.OrganizationId == organizationId, ct);
        var active = await db.RemoteAppActivations.CountAsync(a => a.OrganizationId == organizationId && !a.Revoked, ct);
        return lic is null
            ? new RemoteAppLicenseDto(false, "None", 0, active, null, null, 0, null)
            : new RemoteAppLicenseDto(true, StatusOf(lic), lic.ServerLimit, active, lic.StartsAt, lic.ExpiresAt, lic.OfflineGraceHours, lic.MaskedKey);
    }

    public async Task<Result<RemoteAppActivateResponse>> ActivateAsync(
        UserEntity user,
        RemoteAppActivateRequest request,
        string clientIp,
        CancellationToken ct = default)
    {
        if (!MachineIdPattern().IsMatch(request.MachineId ?? string.Empty))
            return new(400, "Invalid machine id.", "bad_request", null);

        var adminOrgIds = await db.Memberships
            .Where(m => m.UserId == user.Id && m.Status == "Active" &&
                        (m.Role == OrganizationRole.Owner || m.Role == OrganizationRole.Admin))
            .Select(m => m.OrganizationId)
            .ToListAsync(ct);

        if (adminOrgIds.Count == 0)
            return new(403, "Only company administrators can activate the RemoteApp Server Manager.", "not_admin", null);

        // Pick the organization whose license is usable and runs the longest.
        (Guid OrgId, RemoteAppLicenseEntity License)? chosen = null;
        string? firstReason = null;
        foreach (var orgId in adminOrgIds)
        {
            var (usable, reason, lic) = await CheckOrganizationAsync(orgId, ct);
            if (!usable)
            {
                firstReason ??= reason;
                continue;
            }
            if (chosen is null || lic!.ExpiresAt > chosen.Value.License.ExpiresAt)
                chosen = (orgId, lic!);
        }

        if (chosen is null)
            return new(403, firstReason, "license_invalid", null);

        var (organizationId, license) = chosen.Value;
        var machineHash = SecurityHelpers.Sha256Hex(request.MachineId!);

        var activation = await db.RemoteAppActivations.FirstOrDefaultAsync(
            a => a.OrganizationId == organizationId && a.MachineIdHash == machineHash && !a.Revoked, ct);

        if (activation is null)
        {
            var activeServers = await db.RemoteAppActivations.CountAsync(
                a => a.OrganizationId == organizationId && !a.Revoked, ct);
            if (activeServers >= license.ServerLimit)
            {
                return new(403,
                    $"Server limit reached ({activeServers}/{license.ServerLimit}). Deactivate an unused server in the portal (Licensing > Activated servers) or contact Voyager.",
                    "server_limit", null);
            }

            activation = new RemoteAppActivationEntity
            {
                OrganizationId = organizationId,
                MachineIdHash = machineHash
            };
            db.RemoteAppActivations.Add(activation);
        }

        var secret = SecurityHelpers.GenerateSecureToken(32);
        activation.SecretHash = SecurityHelpers.Sha256Hex(secret);
        activation.Hostname = Truncate(request.Hostname, 128);
        activation.ActivatedByEmail = user.Email;
        RecordVersion(activation, request.AppVersion);
        activation.LastIp = clientIp;
        activation.ActivatedAt = DateTimeOffset.UtcNow;
        activation.LastValidatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        var doc = await BuildDocumentAsync(activation, license, true, null, ct);
        var key = await signer.GetPublicKeyAsync(db, ct);
        return new(200, null, null, new RemoteAppActivateResponse(activation.Id, secret, doc, key));
    }

    public async Task<Result<RemoteAppValidateResponse>> ValidateAsync(
        RemoteAppValidateRequest request,
        string clientIp,
        CancellationToken ct = default)
    {
        var activation = await FindActivationAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null)
            return new(401, "This server's activation is not recognized. Please sign in again.", "activation_invalid", null);

        var (usable, reason, license) = await CheckOrganizationAsync(activation.OrganizationId, ct);
        if (activation.Revoked)
        {
            usable = false;
            reason = "This server was deactivated by your administrator. Sign in again to re-activate it.";
        }
        else
        {
            activation.LastValidatedAt = DateTimeOffset.UtcNow;
            activation.LastIp = clientIp;
            RecordVersion(activation, request.AppVersion);
            await db.SaveChangesAsync(ct);
        }

        var doc = await BuildDocumentAsync(activation, license, usable, reason, ct);
        var key = await signer.GetPublicKeyAsync(db, ct);
        return new(200, null, null, new RemoteAppValidateResponse(doc, key));
    }

    public async Task<bool> DeactivateSelfAsync(RemoteAppValidateRequest request, CancellationToken ct = default)
    {
        var activation = await FindActivationAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return false;
        activation.Revoked = true;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The server's (non-revoked) activation when its activation secret and machine id match.</summary>
    public async Task<RemoteAppActivationEntity?> AuthenticateServerAsync(
        Guid activationId, string? secret, string? machineId, CancellationToken ct = default)
    {
        var activation = await FindActivationAsync(activationId, secret, machineId, ct);
        return activation is { Revoked: false } ? activation : null;
    }

    /// <summary>
    /// Stores the version a server reports. A change is remembered (previous version + time) so admins can see
    /// when each server was last updated; reaching the requested update clears the request.
    /// </summary>
    public static void RecordVersion(RemoteAppActivationEntity activation, string? reported, string? latestPublished = null)
    {
        if (string.IsNullOrWhiteSpace(reported)) return;
        var version = Truncate(reported.Trim(), 32);
        if (!string.IsNullOrWhiteSpace(activation.AppVersion) &&
            !string.Equals(activation.AppVersion, version, StringComparison.OrdinalIgnoreCase))
        {
            activation.PreviousVersion = activation.AppVersion;
            activation.VersionChangedAt = DateTimeOffset.UtcNow;
        }
        activation.AppVersion = version;
        if (activation.UpdateRequested && latestPublished is not null && !Voyager.Shared.VoyagerVersion.IsNewer(latestPublished, version))
            activation.UpdateRequested = false;
    }

    public async Task<List<RemoteAppActivationDto>> ListAsync(Guid organizationId, string? latestPublished = null, CancellationToken ct = default)
    {
        var rows = await db.RemoteAppActivations
            .Where(a => a.OrganizationId == organizationId)
            .ToListAsync(ct);

        return rows
            .OrderBy(a => a.Revoked)
            .ThenByDescending(a => a.LastValidatedAt ?? a.ActivatedAt)
            .Select(a =>
            {
                var available = !a.Revoked && latestPublished is not null && Voyager.Shared.VoyagerVersion.IsNewer(latestPublished, a.AppVersion);
                return new RemoteAppActivationDto(
                    a.Id, a.Hostname, a.ActivatedByEmail, a.AppVersion, a.ActivatedAt, a.LastValidatedAt, a.LastIp, a.Revoked,
                    available, available && a.UpdateRequested, a.PreviousVersion, a.VersionChangedAt);
            })
            .ToList();
    }

    /// <summary>Company admin asks one server (or all outdated ones) to install the latest build. Returns how many.</summary>
    public async Task<int> RequestUpdateAsync(Guid organizationId, Guid? activationId, string latestPublished, CancellationToken ct = default)
    {
        var rows = await db.RemoteAppActivations
            .Where(a => a.OrganizationId == organizationId && !a.Revoked && (activationId == null || a.Id == activationId))
            .ToListAsync(ct);
        var outdated = rows.Where(a => Voyager.Shared.VoyagerVersion.IsNewer(latestPublished, a.AppVersion)).ToList();
        foreach (var a in outdated)
        {
            a.UpdateRequested = true;
            a.UpdateRequestedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return outdated.Count;
    }

    public async Task SaveAsync(CancellationToken ct = default) => await db.SaveChangesAsync(ct);

    public async Task<bool> RevokeAsync(Guid organizationId, Guid activationId, CancellationToken ct = default)
    {
        var activation = await db.RemoteAppActivations.FirstOrDefaultAsync(
            a => a.Id == activationId && a.OrganizationId == organizationId, ct);
        if (activation is null) return false;
        activation.Revoked = true;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<RemoteAppActivationEntity?> FindActivationAsync(
        Guid activationId,
        string? secret,
        string? machineId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(machineId)) return null;

        var activation = await db.RemoteAppActivations.FirstOrDefaultAsync(a => a.Id == activationId, ct);
        if (activation is null) return null;

        var secretOk = SecurityHelpers.ConstantTimeEqualsHex(SecurityHelpers.Sha256Hex(secret), activation.SecretHash);
        var machineOk = SecurityHelpers.ConstantTimeEqualsHex(SecurityHelpers.Sha256Hex(machineId), activation.MachineIdHash);
        return secretOk && machineOk ? activation : null;
    }

    private async Task<SignedLicenseDocument> BuildDocumentAsync(
        RemoteAppActivationEntity activation,
        RemoteAppLicenseEntity? license,
        bool valid,
        string? reason,
        CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().FirstAsync(o => o.Id == activation.OrganizationId, ct);
        var now = DateTimeOffset.UtcNow;
        valid = valid && license is not null;

        // How long the app may keep working without reaching the license server.
        var graceHours = license?.OfflineGraceHours ?? 0;
        var expiresAt = license?.ExpiresAt ?? now;
        var offlineWindow = TimeSpan.FromHours(Math.Max(graceHours, 1));
        var validUntil = valid ? Min(now + offlineWindow, expiresAt.AddHours(graceHours)) : now;

        var payload = new
        {
            v = 1,
            product = "RemoteAppServerManager",
            activationId = activation.Id,
            organizationId = org.Id,
            organizationName = org.Name,
            hostname = activation.Hostname,
            machine = activation.MachineIdHash,
            plan = "RDP License",
            status = license is null ? "None" : StatusOf(license),
            valid,
            reason,
            maskedKey = license?.MaskedKey ?? "",
            serverLimit = license?.ServerLimit ?? 0,
            startsAt = (license?.StartsAt ?? now).ToUniversalTime(),
            expiresAt = expiresAt.ToUniversalTime(),
            issuedAt = now,
            validUntil = validUntil.ToUniversalTime()
        };

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, PayloadJson));
        return await signer.SignAsync(db, bytes, ct);
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static string Truncate(string? value, int max)
    {
        var v = (value ?? string.Empty).Trim();
        return v.Length <= max ? v : v[..max];
    }
}
