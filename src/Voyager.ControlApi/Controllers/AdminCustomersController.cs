using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

/// <summary>Vendor (platform admin) view of customer companies: list them and delete a whole customer.</summary>
[ApiController]
[Authorize]
[Route("api/admin/customers")]
public sealed class AdminCustomersController(
    VoyagerDbContext db,
    PlatformAdminService platformAdmins,
    AuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<AdminCustomerDto>>> List(CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();

        var orgs = await db.Organizations.OrderBy(o => o.Name).ToListAsync(ct);
        var members = await (from m in db.Memberships
                             join u in db.Users on m.UserId equals u.Id
                             select new { m.OrganizationId, m.Role, u.Id, u.Email, u.FullName }).ToListAsync(ct);
        var devices = await db.Devices.GroupBy(d => d.OrganizationId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var servers = await db.RemoteAppActivations.Where(a => !a.Revoked)
            .GroupBy(a => a.OrganizationId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);

        var result = new List<AdminCustomerDto>();
        foreach (var o in orgs)
        {
            var mine = members.Where(m => m.OrganizationId == o.Id).ToList();
            result.Add(new AdminCustomerDto(
                o.Id, o.Name, o.Status, o.CreatedAt, mine.Count,
                devices.FirstOrDefault(d => d.Key == o.Id)?.N ?? 0,
                servers.FirstOrDefault(s => s.Key == o.Id)?.N ?? 0,
                mine.Where(m => m.Role is OrganizationRole.Owner or OrganizationRole.Admin)
                    .OrderBy(m => m.Role)
                    .Select(m => new AdminCustomerLoginDto(m.Id, m.Email, m.FullName, m.Role)).ToList(),
                await platformAdmins.IsVendorOrganizationAsync(o.Id, ct)));
        }
        return Ok(result);
    }

    /// <summary>Deletes the company with all its users, licenses, devices, RDP servers, tickets and logs. Cannot be undone.</summary>
    [HttpDelete("{organizationId:guid}")]
    public async Task<ActionResult<DeleteCustomerResult>> Delete(
        Guid organizationId, [FromBody] DeleteCustomerRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();

        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == organizationId, ct);
        if (org is null) return NotFound();
        if (organizationId == User.GetOrgId() || await platformAdmins.IsVendorOrganizationAsync(organizationId, ct))
            return BadRequest(new { error = "This is Voyager's own company. It can't be deleted." });
        if (!string.Equals((request.ConfirmName ?? string.Empty).Trim(), org.Name.Trim(), StringComparison.Ordinal))
            return BadRequest(new { error = $"Type the company name exactly (\"{org.Name}\") to confirm." });

        var orgId = org.Id;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Users who belong only to this company are deleted; anyone also in another company only loses this membership.
        var memberIds = await db.Memberships.Where(m => m.OrganizationId == orgId).Select(m => m.UserId).ToListAsync(ct);
        var sharedIds = await db.Memberships.Where(m => memberIds.Contains(m.UserId) && m.OrganizationId != orgId)
            .Select(m => m.UserId).Distinct().ToListAsync(ct);
        var deleteUserIds = memberIds.Except(sharedIds).ToList();
        var deviceIds = await db.Devices.Where(d => d.OrganizationId == orgId).Select(d => d.Id).ToListAsync(ct);
        var ticketIds = await db.SupportTickets.Where(t => t.OrganizationId == orgId).Select(t => t.Id).ToListAsync(ct);

        await db.SupportMessages.Where(m => ticketIds.Contains(m.TicketId)).ExecuteDeleteAsync(ct);
        await db.SupportTickets.Where(t => t.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.TunnelSessions.Where(t => t.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.ConnectionEvents.Where(e => e.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.DeviceIdentities.Where(i => deviceIds.Contains(i.DeviceId)).ExecuteDeleteAsync(ct);
        var devices = await db.Devices.Where(d => d.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.EnrollmentTokens.Where(t => t.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.AccessPolicies.Where(p => p.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.Licenses.Where(l => l.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.RemoteAppLicenses.Where(l => l.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        var servers = await db.RemoteAppActivations.Where(a => a.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        var keys = await db.IssuedLicenses
            .Where(l => l.RedeemedOrganizationId == orgId || l.TargetOrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.AuditEvents.Where(e => e.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        await db.RefreshSessions.Where(s => s.OrganizationId == orgId || deleteUserIds.Contains(s.UserId)).ExecuteDeleteAsync(ct);
        await db.Memberships.Where(m => m.OrganizationId == orgId).ExecuteDeleteAsync(ct);
        var users = await db.Users.Where(u => deleteUserIds.Contains(u.Id)).ExecuteDeleteAsync(ct);
        await db.Organizations.Where(o => o.Id == orgId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);

        var message = $"Customer '{org.Name}' deleted: {users} login(s), {keys} license key(s), {devices} device(s), {servers} RDP server(s)."
                      + (sharedIds.Count > 0 ? $" {sharedIds.Count} login(s) also used by another company were kept there." : "");
        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "CustomerDeleted", "Organization", orgId.ToString(),
            "Success", HttpContext.GetClientIp(), message, ct);
        return Ok(new DeleteCustomerResult(message));
    }
}
