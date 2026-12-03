using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(
    VoyagerDbContext db,
    JwtTokenService jwtService,
    OverlayIpAllocator ipAllocator,
    LicenseService licenseService,
    AuditService auditService,
    UserCredentialService credentialService,
    PasswordResetService passwordReset,
    IOptions<VoyagerOptions> options) : ControllerBase
{
    private readonly VoyagerOptions _options = options.Value;

    [HttpPost("register")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 8)
            return BadRequest(new { error = "Valid email and password (minimum 8 characters) are required." });

        var normEmail = request.Email.Trim().ToUpperInvariant();
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normEmail, ct))
            return Conflict(new { error = "An account with this email already exists." });

        var orgName = string.IsNullOrWhiteSpace(request.OrganizationName)
            ? $"{request.FullName.Trim()}'s Organization"
            : request.OrganizationName.Trim();

        var thirdOctet = await ipAllocator.AllocateOrgThirdOctetAsync(ct);
        var org = new OrganizationEntity
        {
            Name = orgName,
            Status = "Active",
            Plan = LicensePlan.FreeTrial,
            SubnetThirdOctet = thirdOctet,
            NextHostOctet = 10
        };
        db.Organizations.Add(org);

        var user = new UserEntity
        {
            Email = request.Email.Trim(),
            NormalizedEmail = normEmail,
            FullName = string.IsNullOrWhiteSpace(request.FullName) ? request.Email.Trim() : request.FullName.Trim(),
            Status = "Active"
        };
        user.PasswordHash = SecurityHelpers.HashPassword(user, request.Password);
        db.Users.Add(user);

        db.Memberships.Add(new MembershipEntity
        {
            OrganizationId = org.Id,
            UserId = user.Id,
            Role = OrganizationRole.Owner,
            Status = "Active"
        });

        await db.SaveChangesAsync(ct);
        await licenseService.EnsureOrganizationLicenseAsync(org.Id, ct);

        await auditService.LogAuditAsync(
            org.Id, user.Email, "AccountRegistered", "Organization", org.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Created organization '{org.Name}' with FreeTrial license.", ct);

        return Ok(await IssueAuthResponseAsync(user, org.Id, OrganizationRole.Owner, ct));
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var (outcome, user) = await credentialService.VerifyAsync(request.Email, request.Password, request.TotpCode, ct);
        switch (outcome)
        {
            case CredentialCheckOutcome.InvalidCredentials:
                return Unauthorized(new { error = "Invalid email or password." });
            case CredentialCheckOutcome.MfaRequired:
                return Ok(new AuthResponse(true, null, null, null, null, []));
            case CredentialCheckOutcome.InvalidMfaCode:
                return Unauthorized(new { error = "Invalid MFA verification code." });
        }

        if (user is null) return Unauthorized(new { error = "Invalid email or password." });
        var memberships = await GetUserMembershipsAsync(user.Id, ct);
        if (memberships.Count == 0)
            return Forbid();

        var selected = request.OrganizationId.HasValue
            ? memberships.FirstOrDefault(m => m.OrganizationId == request.OrganizationId.Value) ?? memberships[0]
            : memberships[0];

        await auditService.LogAuditAsync(
            selected.OrganizationId, user.Email, "UserSignIn", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Signed in to '{selected.OrganizationName}'.", ct);

        return Ok(await IssueAuthResponseAsync(user, selected.OrganizationId, selected.Role, ct, memberships));
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<AuthResponse>> Refresh([FromBody] RefreshTokenRequest request, CancellationToken ct)
    {
        var hash = SecurityHelpers.Sha256Hex(request.RefreshToken);
        var session = await db.RefreshSessions.FirstOrDefaultAsync(
            s => s.TokenHash == hash && s.RevokedAt == null && s.ExpiresAt > DateTimeOffset.UtcNow, ct);

        if (session is null)
            return Unauthorized(new { error = "Invalid or expired refresh session." });

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == session.UserId && u.Status == "Active", ct);
        if (user is null)
            return Unauthorized(new { error = "Account is inactive." });

        var memberships = await GetUserMembershipsAsync(user.Id, ct);
        var targetOrgId = request.OrganizationId ?? session.OrganizationId;
        var selected = memberships.FirstOrDefault(m => m.OrganizationId == targetOrgId);
        if (selected is null)
            return Forbid();

        // Rotate refresh token
        session.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Ok(await IssueAuthResponseAsync(user, selected.OrganizationId, selected.Role, ct, memberships));
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequest? request, CancellationToken ct)
    {
        var userId = User.GetUserId();
        if (request is not null && !string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            var hash = SecurityHelpers.Sha256Hex(request.RefreshToken);
            var session = await db.RefreshSessions.FirstOrDefaultAsync(s => s.UserId == userId && s.TokenHash == hash, ct);
            if (session is not null) session.RevokedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            var sessions = await db.RefreshSessions.Where(s => s.UserId == userId && s.RevokedAt == null).ToListAsync(ct);
            foreach (var s in sessions) s.RevokedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return Ok(new { message = "Signed out." });
    }

    [Authorize]
    [HttpGet("sessions")]
    public async Task<ActionResult<List<SessionDto>>> GetSessions(CancellationToken ct)
    {
        var userId = User.GetUserId();
        var sessions = await db.RefreshSessions
            .Where(s => s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > DateTimeOffset.UtcNow)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new SessionDto(s.Id, s.DeviceInfo, s.IpAddress, s.CreatedAt, s.ExpiresAt, false))
            .ToListAsync(ct);

        return Ok(sessions);
    }

    [Authorize]
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSession(Guid sessionId, CancellationToken ct)
    {
        var userId = User.GetUserId();
        var session = await db.RefreshSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
        if (session is null) return NotFound();

        session.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "SessionRevoked", "Session", sessionId.ToString(),
            "Success", HttpContext.GetClientIp(), "Revoked active refresh session.", ct);

        return NoContent();
    }

    /// <summary>Lets the sign-in page know whether "Forgot password?" can send an email.</summary>
    [HttpGet("password-reset/options")]
    public ActionResult<PasswordResetOptionsDto> PasswordResetOptions() =>
        Ok(new PasswordResetOptionsDto(passwordReset.EmailEnabled));

    [HttpPost("password-reset/request")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> RequestPasswordReset([FromBody] PasswordResetRequest request, CancellationToken ct)
    {
        const string generic = "If an account exists for this email, a reset link has been sent. Check your inbox (and spam folder).";
        var normEmail = (request.Email ?? string.Empty).Trim().ToUpperInvariant();
        var user = normEmail.Length == 0 ? null
            : await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail && u.Status == "Active", ct);
        if (user is null)
            return Ok(new { message = generic }); // do not reveal whether the account exists

        var resetToken = await passwordReset.IssueTokenAsync(user, ct);
        if (resetToken is not null)
        {
            var sent = await passwordReset.SendResetEmailAsync(user, resetToken, null, ct);
            var orgId = await db.Memberships.Where(m => m.UserId == user.Id).Select(m => (Guid?)m.OrganizationId).FirstOrDefaultAsync(ct);
            await auditService.LogAuditAsync(
                orgId ?? Guid.Empty, user.Email, "PasswordResetRequested", "User", user.Id.ToString(),
                sent ? "Success" : "Failure", HttpContext.GetClientIp(),
                sent ? "Reset link emailed." : "Reset requested but the email could not be sent (SMTP not configured or failed).", ct);
        }

        // The code is only returned to the caller on a local development API, for testing without email.
        var env = HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>();
        return Ok(new { message = generic, devResetToken = env.IsDevelopment() ? resetToken : null });
    }

    [HttpPost("password-reset/confirm")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ConfirmPasswordReset([FromBody] PasswordResetConfirmRequest request, CancellationToken ct)
    {
        if (PasswordResetService.ValidateNewPassword(request.NewPassword) is { } bad)
            return BadRequest(new { error = bad });

        var normEmail = (request.Email ?? string.Empty).Trim().ToUpperInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail, ct);
        if (user is null || !await passwordReset.ConfirmAsync(user, request.ResetToken ?? string.Empty, request.NewPassword, ct))
            return BadRequest(new { error = "This reset link or code is invalid or has expired. Request a new one." });

        var orgId = await db.Memberships.Where(m => m.UserId == user.Id).Select(m => (Guid?)m.OrganizationId).FirstOrDefaultAsync(ct);
        await auditService.LogAuditAsync(
            orgId ?? Guid.Empty, user.Email, "PasswordReset", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), "Password reset with an emailed code; all sessions signed out.", ct);
        return Ok(new { message = "Password updated. Sign in with your new password." });
    }

    [Authorize]
    [HttpPost("change-password")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (PasswordResetService.ValidateNewPassword(request.NewPassword) is { } bad)
            return BadRequest(new { error = bad });

        var userId = User.GetUserId();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Unauthorized();
        if (!SecurityHelpers.VerifyPassword(user, request.CurrentPassword ?? string.Empty))
            return BadRequest(new { error = "Current password is wrong." });

        await passwordReset.SetPasswordAsync(user, request.NewPassword, disableMfa: false, ct);
        await auditService.LogAuditAsync(
            User.GetOrgId(), user.Email, "PasswordChanged", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), "User changed their password; all sessions signed out.", ct);
        return Ok(new { message = "Password changed. Sign in again with the new password." });
    }

    [Authorize]
    [HttpPost("mfa/setup")]
    public async Task<ActionResult<MfaSetupResponse>> SetupMfa(CancellationToken ct)
    {
        var userId = User.GetUserId();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Unauthorized();

        var secret = TotpHelper.GenerateSecretBase32();
        var recoveryCodes = Enumerable.Range(0, 6)
            .Select(_ => SecurityHelpers.GenerateSecureToken(6).ToUpperInvariant())
            .ToList();

        user.MfaSecretBase32 = secret;
        user.RecoveryCodesJson = JsonSerializer.Serialize(recoveryCodes.Select(SecurityHelpers.Sha256Hex).ToList());
        await db.SaveChangesAsync(ct);

        var uri = TotpHelper.BuildOtpAuthUri("Voyager Remote Access", user.Email, secret);
        return Ok(new MfaSetupResponse(secret, uri, recoveryCodes));
    }

    [Authorize]
    [HttpPost("mfa/verify")]
    public async Task<IActionResult> VerifyAndEnableMfa([FromBody] MfaVerifyRequest request, CancellationToken ct)
    {
        var userId = User.GetUserId();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || string.IsNullOrWhiteSpace(user.MfaSecretBase32))
            return BadRequest(new { error = "MFA setup has not been initiated." });

        if (!TotpHelper.VerifyCode(user.MfaSecretBase32, request.Code))
            return BadRequest(new { error = "Invalid TOTP verification code." });

        user.MfaEnabled = true;
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), user.Email, "MfaEnabled", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), "Enabled TOTP multi-factor authentication.", ct);

        return Ok(new { mfaEnabled = true });
    }

    [Authorize]
    [HttpPost("mfa/disable")]
    public async Task<IActionResult> DisableMfa([FromBody] MfaVerifyRequest request, CancellationToken ct)
    {
        var userId = User.GetUserId();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || !user.MfaEnabled || string.IsNullOrWhiteSpace(user.MfaSecretBase32))
            return BadRequest(new { error = "MFA is not currently enabled." });

        if (!TotpHelper.VerifyCode(user.MfaSecretBase32, request.Code))
            return BadRequest(new { error = "Invalid TOTP verification code." });

        user.MfaEnabled = false;
        user.MfaSecretBase32 = null;
        user.RecoveryCodesJson = "[]";
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), user.Email, "MfaDisabled", "User", user.Id.ToString(),
            "Success", HttpContext.GetClientIp(), "Disabled TOTP multi-factor authentication.", ct);

        return Ok(new { mfaEnabled = false });
    }

    private async Task<List<OrganizationMembershipDto>> GetUserMembershipsAsync(Guid userId, CancellationToken ct)
    {
        return await (from m in db.Memberships
                      join o in db.Organizations on m.OrganizationId equals o.Id
                      where m.UserId == userId && m.Status == "Active"
                      select new OrganizationMembershipDto(o.Id, o.Name, m.Role, m.Status))
            .ToListAsync(ct);
    }

    private async Task<AuthResponse> IssueAuthResponseAsync(
        UserEntity user,
        Guid organizationId,
        OrganizationRole role,
        CancellationToken ct,
        List<OrganizationMembershipDto>? memberships = null)
    {
        memberships ??= await GetUserMembershipsAsync(user.Id, ct);
        var (accessToken, expiresAt) = jwtService.CreateAccessToken(user, organizationId, role);

        var rawRefresh = SecurityHelpers.GenerateSecureToken(32);
        db.RefreshSessions.Add(new RefreshSessionEntity
        {
            UserId = user.Id,
            OrganizationId = organizationId,
            TokenHash = SecurityHelpers.Sha256Hex(rawRefresh),
            DeviceInfo = Request.Headers.UserAgent.ToString(),
            IpAddress = HttpContext.GetClientIp(),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(_options.RefreshTokenDays)
        });
        await db.SaveChangesAsync(ct);

        var userDto = new UserDto(user.Id, user.Email, user.FullName, user.MfaEnabled, user.Status);
        return new AuthResponse(false, accessToken, rawRefresh, expiresAt, userDto, memberships);
    }
}
