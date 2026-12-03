using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

/// <summary>Vendor (platform admin) tools for customer accounts: find any user and reset their password.</summary>
[ApiController]
[Authorize]
[Route("api/admin/users")]
public sealed class AdminUsersController(
    VoyagerDbContext db,
    PlatformAdminService platformAdmins,
    PasswordResetService passwordReset,
    AuditService auditService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<AdminUserDto>>> Search([FromQuery] string? q, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();

        var term = (q ?? string.Empty).Trim().ToUpperInvariant();
        var users = db.Users.AsQueryable();
        if (term.Length > 0)
        {
            var orgUserIds = from m in db.Memberships
                             join o in db.Organizations on m.OrganizationId equals o.Id
                             where o.Name.ToUpper().Contains(term)
                             select m.UserId;
            users = users.Where(u => u.NormalizedEmail.Contains(term) || u.FullName.ToUpper().Contains(term)
                                     || orgUserIds.Contains(u.Id));
        }

        var found = await users.OrderBy(u => u.Email).Take(100).ToListAsync(ct);
        var ids = found.Select(u => u.Id).ToList();
        var orgs = await (from m in db.Memberships
                          join o in db.Organizations on m.OrganizationId equals o.Id
                          where ids.Contains(m.UserId)
                          select new { m.UserId, o.Id, o.Name, m.Role }).ToListAsync(ct);

        return Ok(found.Select(u => new AdminUserDto(
            u.Id, u.Email, u.FullName, u.Status, u.MfaEnabled, u.CreatedAt,
            orgs.Where(o => o.UserId == u.Id).Select(o => new AdminUserOrgDto(o.Id, o.Name, o.Role)).ToList())).ToList());
    }

    [HttpPost("{userId:guid}/reset-password")]
    public async Task<ActionResult<AdminPasswordResetResult>> ResetPassword(
        Guid userId, [FromBody] AdminPasswordResetRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return NotFound();

        var result = await PasswordResetActions.ApplyAsync(passwordReset, user, request, User.GetEmail(), ct);
        if (result.Error is not null) return BadRequest(new { error = result.Error });

        var orgId = await db.Memberships.Where(m => m.UserId == user.Id).Select(m => (Guid?)m.OrganizationId).FirstOrDefaultAsync(ct);
        await auditService.LogAuditAsync(
            orgId ?? User.GetOrgId(), User.GetEmail(), "PasswordResetByVendor", "User", user.Id.ToString(),
            result.Result!.EmailSent || result.Result.TemporaryPassword is not null ? "Success" : "Failure",
            HttpContext.GetClientIp(), $"Voyager admin reset the password of {user.Email}: {result.Result.Message}", ct);
        return Ok(result.Result);
    }
}

/// <summary>Shared by the vendor and the company-admin reset endpoints.</summary>
internal static class PasswordResetActions
{
    public static async Task<(AdminPasswordResetResult? Result, string? Error)> ApplyAsync(
        PasswordResetService passwordReset, UserEntity user, AdminPasswordResetRequest request, string actorEmail, CancellationToken ct)
    {
        if (string.Equals(request.Mode, AdminPasswordResetModes.EmailLink, StringComparison.OrdinalIgnoreCase))
        {
            if (!passwordReset.EmailEnabled)
                return (null, "Email is not set up on the licensing server (Voyager:Smtp). Use \"Set a new password\" instead.");
            // An administrator may always send a fresh link (no resend throttle): clear the previous code first.
            user.PasswordResetExpiresAt = null;
            var token = await passwordReset.IssueTokenAsync(user, ct);
            var sent = token is not null && await passwordReset.SendResetEmailAsync(user, token, actorEmail, ct);
            return sent
                ? (new AdminPasswordResetResult(null, true, $"Reset link emailed to {user.Email} (valid {(int)PasswordResetService.LinkLifetime.TotalMinutes} minutes)."), null)
                : (null, "The email could not be sent. Check the SMTP settings, or use \"Set a new password\" instead.");
        }

        if (!string.Equals(request.Mode, AdminPasswordResetModes.SetPassword, StringComparison.OrdinalIgnoreCase))
            return (null, "Unknown reset mode.");

        var newPassword = string.IsNullOrWhiteSpace(request.NewPassword) ? PasswordResetService.GeneratePassword() : request.NewPassword;
        if (PasswordResetService.ValidateNewPassword(newPassword) is { } bad) return (null, bad);

        await passwordReset.SetPasswordAsync(user, newPassword, request.DisableMfa, ct);
        var note = request.DisableMfa ? " Two-factor sign-in was turned off." : string.Empty;
        return (new AdminPasswordResetResult(newPassword, false,
            $"New password set for {user.Email}; the user was signed out everywhere.{note}"), null);
    }
}
