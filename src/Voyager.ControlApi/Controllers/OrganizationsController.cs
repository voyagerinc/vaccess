using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/organizations")]
public sealed class OrganizationsController(
    VoyagerDbContext db,
    OverlayIpAllocator ipAllocator,
    LicenseService licenseService,
    PasswordResetService passwordReset,
    AuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<OrganizationDto>>> ListMyOrganizations(CancellationToken ct)
    {
        var userId = User.GetUserId();
        var orgs = await (from m in db.Memberships
                          join o in db.Organizations on m.OrganizationId equals o.Id
                          where m.UserId == userId && m.Status == "Active"
                          select new OrganizationDto(o.Id, o.Name, o.Status, o.Plan, o.SubnetCidr, o.CreatedAt))
            .ToListAsync(ct);

        return Ok(orgs);
    }

    [HttpPost]
    public async Task<ActionResult<OrganizationDto>> CreateOrganization([FromBody] CreateOrganizationRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Organization name is required." });

        var userId = User.GetUserId();
        var org = new OrganizationEntity
        {
            Name = request.Name.Trim(),
            Status = "Active",
            Plan = LicensePlan.FreeTrial,
            SubnetThirdOctet = await ipAllocator.AllocateOrgThirdOctetAsync(ct),
            NextHostOctet = 10
        };
        db.Organizations.Add(org);

        db.Memberships.Add(new MembershipEntity
        {
            OrganizationId = org.Id,
            UserId = userId,
            Role = OrganizationRole.Owner,
            Status = "Active"
        });
        await db.SaveChangesAsync(ct);

        await licenseService.EnsureOrganizationLicenseAsync(org.Id, ct);
        await auditService.LogAuditAsync(
            org.Id, User.GetEmail(), "OrganizationCreated", "Organization", org.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Created organization '{org.Name}'.", ct);

        return Ok(new OrganizationDto(org.Id, org.Name, org.Status, org.Plan, org.SubnetCidr, org.CreatedAt));
    }

    [HttpGet("current/members")]
    public async Task<ActionResult<List<MemberDto>>> ListMembers(CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var members = await (from m in db.Memberships
                             join u in db.Users on m.UserId equals u.Id
                             where m.OrganizationId == orgId
                             orderby m.JoinedAt
                             select new MemberDto(u.Id, u.Email, u.FullName, m.Role, u.MfaEnabled, m.Status, m.JoinedAt, null, false))
            .ToListAsync(ct);

        return Ok(members);
    }

    [HttpPost("current/members")]
    public async Task<ActionResult<MemberDto>> InviteMember([FromBody] InviteMemberRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Email)) return BadRequest(new { error = "Email is required." });

        var orgId = User.GetOrgId();
        var normEmail = request.Email.Trim().ToUpperInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail, ct);
        var existingAccount = user is not null;
        string? initialPassword = null;

        if (user is null)
        {
            if (!string.IsNullOrWhiteSpace(request.TemporaryPassword) && request.TemporaryPassword.Length < 8)
                return BadRequest(new { error = "Password must be at least 8 characters." });

            initialPassword = string.IsNullOrWhiteSpace(request.TemporaryPassword)
                ? $"Voy-{SecurityHelpers.GenerateSecureToken(9)}"
                : request.TemporaryPassword;

            user = new UserEntity
            {
                Email = request.Email.Trim(),
                NormalizedEmail = normEmail,
                FullName = string.IsNullOrWhiteSpace(request.FullName) ? request.Email.Trim() : request.FullName.Trim(),
                Status = "Active"
            };
            user.PasswordHash = SecurityHelpers.HashPassword(user, initialPassword);
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }

        if (await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == user.Id, ct))
            return Conflict(new { error = "User is already a member of this organization." });
        // One email = one company: a login that belongs to another company cannot be added here.
        if (existingAccount && await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.OrganizationId != orgId, ct))
            return Conflict(new { error = "This email is already used as a login by another company. Each email can belong to one company only - use a different email." });

        var membership = new MembershipEntity
        {
            OrganizationId = orgId,
            UserId = user.Id,
            Role = request.Role,
            Status = "Active"
        };
        db.Memberships.Add(membership);

        if (request.GrantAllServers)
        {
            const string allServersPolicy = "All servers";
            var policy = await db.AccessPolicies.FirstOrDefaultAsync(
                p => p.OrganizationId == orgId && p.Name == allServersPolicy, ct);
            if (policy is null)
            {
                policy = new AccessPolicyEntity
                {
                    OrganizationId = orgId,
                    Name = allServersPolicy,
                    Description = "Users in this policy can connect to every server of the company.",
                    AllowedTagsJson = System.Text.Json.JsonSerializer.Serialize(new[] { AccessEvaluationService.AllDevicesTag }),
                    AllowRdp = true
                };
                db.AccessPolicies.Add(policy);
            }
            var users = System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(policy.AllowedUserIdsJson) ?? [];
            if (!users.Contains(user.Id)) users.Add(user.Id);
            policy.AllowedUserIdsJson = System.Text.Json.JsonSerializer.Serialize(users);
        }

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "MemberAdded", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(),
            $"Added {user.Email} with role {request.Role}{(request.GrantAllServers ? " (access to all servers)" : "")}.", ct);

        return Ok(new MemberDto(user.Id, user.Email, user.FullName, membership.Role, user.MfaEnabled, membership.Status,
            membership.JoinedAt, initialPassword, existingAccount));
    }

    [HttpPatch("current/members/{targetUserId:guid}")]
    public async Task<IActionResult> UpdateMemberRole(Guid targetUserId, [FromBody] UpdateMemberRoleRequest request, CancellationToken ct)
    {
        var actorRole = User.GetOrgRole();
        if (!actorRole.IsAdminOrOwner()) return Forbid();
        if (request.Role == OrganizationRole.Owner && actorRole != OrganizationRole.Owner)
            return Forbid();

        var orgId = User.GetOrgId();
        var membership = await db.Memberships.FirstOrDefaultAsync(
            m => m.OrganizationId == orgId && m.UserId == targetUserId, ct);
        if (membership is null) return NotFound();

        membership.Role = request.Role;
        membership.Status = string.IsNullOrWhiteSpace(request.Status) ? membership.Status : request.Status;
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "MemberUpdated", "User", targetUserId.ToString(),
            "Success", HttpContext.GetClientIp(), $"Updated role={membership.Role}, status={membership.Status}.", ct);

        return NoContent();
    }

    /// <summary>Company admin resets the password of one of the company's own users (e.g. a client PC login).</summary>
    [HttpPost("current/members/{targetUserId:guid}/reset-password")]
    public async Task<ActionResult<AdminPasswordResetResult>> ResetMemberPassword(
        Guid targetUserId, [FromBody] AdminPasswordResetRequest request, CancellationToken ct)
    {
        var actorRole = User.GetOrgRole();
        if (!actorRole.IsAdminOrOwner()) return Forbid();
        if (targetUserId == User.GetUserId())
            return BadRequest(new { error = "Use \"Change my password\" for your own account." });

        var orgId = User.GetOrgId();
        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.OrganizationId == orgId && m.UserId == targetUserId, ct);
        if (membership is null) return NotFound();
        if (membership.Role == OrganizationRole.Owner && actorRole != OrganizationRole.Owner)
            return BadRequest(new { error = "Only an Owner can reset another Owner's password." });
        // An account that also belongs to another company is not this company's to reset.
        if (await db.Memberships.AnyAsync(m => m.UserId == targetUserId && m.OrganizationId != orgId, ct))
            return BadRequest(new { error = "This person's account is also used by another company. They can use \"Forgot password?\" on the sign-in page, or contact Voyager support." });
        if (request.DisableMfa && actorRole != OrganizationRole.Owner && membership.Role != OrganizationRole.StandardUser
            && membership.Role != OrganizationRole.ReadOnlyAuditor)
            return BadRequest(new { error = "Only an Owner can turn off two-factor sign-in for administrators." });

        var user = await db.Users.FirstAsync(u => u.Id == targetUserId, ct);
        var (result, error) = await PasswordResetActions.ApplyAsync(passwordReset, user, request, User.GetEmail(), ct);
        if (error is not null) return BadRequest(new { error });

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "MemberPasswordReset", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), result!.Message, ct);
        return Ok(result);
    }

    [HttpDelete("current/members/{targetUserId:guid}")]
    public async Task<IActionResult> RemoveMember(Guid targetUserId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();

        var orgId = User.GetOrgId();
        var membership = await db.Memberships.FirstOrDefaultAsync(
            m => m.OrganizationId == orgId && m.UserId == targetUserId, ct);
        if (membership is null) return NotFound();
        if (targetUserId == User.GetUserId()) return BadRequest(new { error = "Cannot remove yourself." });

        db.Memberships.Remove(membership);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "MemberRemoved", "User", targetUserId.ToString(),
            "Success", HttpContext.GetClientIp(), "Removed member from organization.", ct);

        return NoContent();
    }
}
