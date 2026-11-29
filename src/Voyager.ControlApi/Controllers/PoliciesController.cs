using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/policies")]
public sealed class PoliciesController(
    VoyagerDbContext db,
    AuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<AccessPolicyDto>>> ListPolicies(CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var policies = await db.AccessPolicies
            .Where(p => p.OrganizationId == orgId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);

        return Ok(policies.Select(ToDto).ToList());
    }

    [HttpPost]
    public async Task<ActionResult<AccessPolicyDto>> CreatePolicy([FromBody] UpsertAccessPolicyRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Name)) return BadRequest(new { error = "Policy name is required." });

        var orgId = User.GetOrgId();
        var entity = new AccessPolicyEntity
        {
            OrganizationId = orgId,
            Name = request.Name.Trim(),
            Description = request.Description?.Trim() ?? "",
            IsEnabled = request.IsEnabled,
            AllowedUserIdsJson = JsonSerializer.Serialize(request.AllowedUserIds ?? []),
            AllowedDeviceIdsJson = JsonSerializer.Serialize(request.AllowedDeviceIds ?? []),
            AllowedTagsJson = JsonSerializer.Serialize(request.AllowedTags ?? []),
            AllowRdp = request.AllowRdp
        };
        db.AccessPolicies.Add(entity);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "PolicyCreated", "AccessPolicy", entity.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Created policy '{entity.Name}'.", ct);

        return Ok(ToDto(entity));
    }

    [HttpPut("{policyId:guid}")]
    public async Task<ActionResult<AccessPolicyDto>> UpdatePolicy(Guid policyId, [FromBody] UpsertAccessPolicyRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var entity = await db.AccessPolicies.FirstOrDefaultAsync(p => p.Id == policyId && p.OrganizationId == orgId, ct);
        if (entity is null) return NotFound();

        entity.Name = request.Name.Trim();
        entity.Description = request.Description?.Trim() ?? "";
        entity.IsEnabled = request.IsEnabled;
        entity.AllowedUserIdsJson = JsonSerializer.Serialize(request.AllowedUserIds ?? []);
        entity.AllowedDeviceIdsJson = JsonSerializer.Serialize(request.AllowedDeviceIds ?? []);
        entity.AllowedTagsJson = JsonSerializer.Serialize(request.AllowedTags ?? []);
        entity.AllowRdp = request.AllowRdp;

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "PolicyUpdated", "AccessPolicy", entity.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Updated policy '{entity.Name}'.", ct);

        return Ok(ToDto(entity));
    }

    [HttpDelete("{policyId:guid}")]
    public async Task<IActionResult> DeletePolicy(Guid policyId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var entity = await db.AccessPolicies.FirstOrDefaultAsync(p => p.Id == policyId && p.OrganizationId == orgId, ct);
        if (entity is null) return NotFound();

        db.AccessPolicies.Remove(entity);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "PolicyDeleted", "AccessPolicy", policyId.ToString(),
            "Success", HttpContext.GetClientIp(), $"Deleted policy '{entity.Name}'.", ct);

        return NoContent();
    }

    private static AccessPolicyDto ToDto(AccessPolicyEntity e) => new(
        e.Id,
        e.OrganizationId,
        e.Name,
        e.Description,
        e.IsEnabled,
        JsonSerializer.Deserialize<List<Guid>>(e.AllowedUserIdsJson) ?? [],
        JsonSerializer.Deserialize<List<Guid>>(e.AllowedDeviceIdsJson) ?? [],
        JsonSerializer.Deserialize<List<string>>(e.AllowedTagsJson) ?? [],
        e.AllowRdp,
        e.CreatedAt
    );
}
