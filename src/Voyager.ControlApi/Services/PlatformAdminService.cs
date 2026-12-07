using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Distinguishes the vendor (Voyager platform administrators, who issue licenses and operate the cloud)
/// from customer company administrators, who only manage their own organization.
/// </summary>
public sealed class PlatformAdminService(VoyagerDbContext db, IOptions<VoyagerOptions> options)
{
    private readonly VoyagerOptions _options = options.Value;

    public async Task<bool> IsPlatformAdminAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        if (!user.GetOrgRole().IsAdminOrOwner()) return false;

        var email = user.GetEmail().Trim();
        var configured = _options.PlatformAdminEmails
            .Append(_options.BootstrapAdminEmail ?? string.Empty)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .ToList();

        if (configured.Count > 0)
            return configured.Any(e => string.Equals(e, email, StringComparison.OrdinalIgnoreCase));

        // Fallback: Owners of the oldest (vendor) organization.
        var vendorOrgId = await db.Organizations
            .OrderBy(o => o.CreatedAt)
            .Select(o => (Guid?)o.Id)
            .FirstOrDefaultAsync(ct);

        return vendorOrgId == user.GetOrgId() && user.GetOrgRole() == OrganizationRole.Owner;
    }

    /// <summary>The oldest organization (the vendor's), used to file audit entries for automated actions.</summary>
    public Task<Guid?> GetVendorOrganizationIdAsync(CancellationToken ct = default) =>
        db.Organizations.OrderBy(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);

    /// <summary>The vendor's own organizations (any member is a configured platform admin, or the oldest organization)
    /// - these can never be deleted as "customers".</summary>
    public async Task<bool> IsVendorOrganizationAsync(Guid organizationId, CancellationToken ct = default)
    {
        var oldest = await db.Organizations.OrderBy(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        if (oldest == organizationId) return true;

        var configured = _options.PlatformAdminEmails
            .Append(_options.BootstrapAdminEmail ?? string.Empty)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToUpperInvariant())
            .ToList();
        if (configured.Count == 0) return false;

        return await (from m in db.Memberships
                      join u in db.Users on m.UserId equals u.Id
                      where m.OrganizationId == organizationId && configured.Contains(u.NormalizedEmail)
                      select m.Id).AnyAsync(ct);
    }
}
