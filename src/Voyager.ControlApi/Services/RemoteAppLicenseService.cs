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
    LicenseService licenseService,
    LicenseSigningService signer,
    IOptions<VoyagerOptions> options)
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);
    private readonly VoyagerOptions _options = options.Value;

    public sealed record Result<T>(int StatusCode, string? Error, string? Code, T? Value);

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex MachineIdPattern();

    /// <summary>Whether the organization's license currently allows using the RemoteApp Server Manager.</summary>
    public async Task<(bool Usable, string? Reason, LicenseEntity License)> CheckOrganizationAsync(Guid organizationId, CancellationToken ct = default)
    {
        var lic = await licenseService.EnsureOrganizationLicenseAsync(organizationId, ct);
        var status = licenseService.RefreshDynamicStatus(lic);

        if (status == LicenseStatus.Suspended)
            return (false, "The license for this company has been suspended or revoked. Please contact Voyager.", lic);
        if (status == LicenseStatus.Expired)
            return (false, $"The license for this company expired on {lic.ExpiresAt:dd MMM yyyy}. Please contact Voyager to renew.", lic);
        if (lic.Plan == LicensePlan.FreeTrial && !_options.RemoteAppAllowTrial)
            return (false, "No purchased license is active for this company. Activate the license key from Voyager in the portal (Licensing).", lic);

        return (true, null, lic);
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
        (Guid OrgId, LicenseEntity License)? chosen = null;
        string? firstReason = null;
        foreach (var orgId in adminOrgIds)
        {
            var (usable, reason, lic) = await CheckOrganizationAsync(orgId, ct);
            if (!usable)
            {
                firstReason ??= reason;
                continue;
            }
            if (chosen is null || lic.ExpiresAt > chosen.Value.License.ExpiresAt)
                chosen = (orgId, lic);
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
            if (activeServers >= license.DeviceLimit)
            {
                return new(403,
                    $"Server limit reached ({activeServers}/{license.DeviceLimit}). Deactivate an unused server in the portal (Licensing > Activated servers) or contact Voyager.",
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
        activation.AppVersion = Truncate(request.AppVersion, 32);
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
            if (!string.IsNullOrWhiteSpace(request.AppVersion))
                activation.AppVersion = Truncate(request.AppVersion, 32);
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

    public async Task<List<RemoteAppActivationDto>> ListAsync(Guid organizationId, CancellationToken ct = default)
    {
        var rows = await db.RemoteAppActivations
            .Where(a => a.OrganizationId == organizationId)
            .ToListAsync(ct);

        return rows
            .OrderBy(a => a.Revoked)
            .ThenByDescending(a => a.LastValidatedAt ?? a.ActivatedAt)
            .Select(a => new RemoteAppActivationDto(
                a.Id, a.Hostname, a.ActivatedByEmail, a.AppVersion, a.ActivatedAt, a.LastValidatedAt, a.LastIp, a.Revoked))
            .ToList();
    }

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
        LicenseEntity license,
        bool valid,
        string? reason,
        CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().FirstAsync(o => o.Id == activation.OrganizationId, ct);
        var now = DateTimeOffset.UtcNow;

        // How long the app may keep working without reaching the license server.
        var offlineWindow = TimeSpan.FromHours(Math.Max(license.OfflineGraceHours, 1));
        var hardStop = license.ExpiresAt.AddHours(license.OfflineGraceHours);
        var validUntil = valid ? Min(now + offlineWindow, hardStop) : now;

        var payload = new
        {
            v = 1,
            product = "RemoteAppServerManager",
            activationId = activation.Id,
            organizationId = org.Id,
            organizationName = org.Name,
            hostname = activation.Hostname,
            machine = activation.MachineIdHash,
            plan = license.Plan.ToString(),
            status = license.Status.ToString(),
            valid,
            reason,
            maskedKey = license.MaskedKey,
            serverLimit = license.DeviceLimit,
            startsAt = license.StartsAt.ToUniversalTime(),
            expiresAt = license.ExpiresAt.ToUniversalTime(),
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
