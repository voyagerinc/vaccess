using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

/// <summary>
/// License activation/validation for the Voyager RemoteApp Server Manager (runs on customer Windows servers),
/// plus the company-admin view of activated servers.
/// </summary>
[ApiController]
[Route("api/remoteapp")]
public sealed class RemoteAppController(
    VoyagerDbContext db,
    RemoteAppLicenseService remoteAppLicenses,
    UserCredentialService credentialService,
    LicenseSigningService signer,
    AuditService auditService) : ControllerBase
{
    /// <summary>Company admin signs in from the server: binds this server to the company license.</summary>
    [HttpPost("activate")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Activate([FromBody] RemoteAppActivateRequest request, CancellationToken ct)
    {
        var (outcome, user) = await credentialService.VerifyAsync(request.Email, request.Password, request.TotpCode, ct);
        switch (outcome)
        {
            case CredentialCheckOutcome.InvalidCredentials:
                return Unauthorized(new { error = "Invalid email or password.", code = "invalid_credentials" });
            case CredentialCheckOutcome.MfaRequired:
                return Unauthorized(new { error = "Enter the 6-digit code from your authenticator app.", code = "mfa_required" });
            case CredentialCheckOutcome.InvalidMfaCode:
                return Unauthorized(new { error = "Invalid MFA verification code.", code = "invalid_mfa" });
        }

        var result = await remoteAppLicenses.ActivateAsync(user!, request, HttpContext.GetClientIp(), ct);
        if (result.Value is null)
            return StatusCode(result.StatusCode, new { error = result.Error, code = result.Code });

        var orgId = (await db.RemoteAppActivations.FindAsync([result.Value.ActivationId], ct))!.OrganizationId;
        await auditService.LogAuditAsync(
            orgId, user!.Email, "RemoteAppServerActivated", "RemoteAppActivation", result.Value.ActivationId.ToString(),
            "Success", HttpContext.GetClientIp(), $"Activated RemoteApp Server Manager on '{request.Hostname}'.", ct);

        return Ok(result.Value);
    }

    /// <summary>Periodic check from an activated server; always answers with a signed license document.</summary>
    [HttpPost("validate")]
    [AllowAnonymous]
    public async Task<IActionResult> Validate([FromBody] RemoteAppValidateRequest request, CancellationToken ct)
    {
        var result = await remoteAppLicenses.ValidateAsync(request, HttpContext.GetClientIp(), ct);
        if (result.Value is null)
            return StatusCode(result.StatusCode, new { error = result.Error, code = result.Code });
        return Ok(result.Value);
    }

    /// <summary>Release this server's activation (frees a server slot), called from the app.</summary>
    [HttpPost("deactivate")]
    [AllowAnonymous]
    public async Task<IActionResult> Deactivate([FromBody] RemoteAppValidateRequest request, CancellationToken ct)
    {
        var ok = await remoteAppLicenses.DeactivateSelfAsync(request, ct);
        return ok ? NoContent() : Unauthorized(new { error = "Activation not recognized.", code = "activation_invalid" });
    }

    [HttpGet("public-key")]
    [AllowAnonymous]
    public async Task<ActionResult<LicensePublicKeyDto>> GetPublicKey(CancellationToken ct)
        => Ok(await signer.GetPublicKeyAsync(db, ct));

    /// <summary>The organization's RDP license (separate from the VPN license).</summary>
    [HttpGet("license")]
    [Authorize]
    public async Task<ActionResult<RemoteAppLicenseDto>> GetLicense(CancellationToken ct)
        => Ok(await remoteAppLicenses.GetLicenseDtoAsync(User.GetOrgId(), ct));

    [HttpGet("activations")]
    [Authorize]
    public async Task<ActionResult<List<RemoteAppActivationDto>>> ListActivations(CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        return Ok(await remoteAppLicenses.ListAsync(User.GetOrgId(), ct));
    }

    [HttpPost("activations/{activationId:guid}/revoke")]
    [Authorize]
    public async Task<IActionResult> RevokeActivation(Guid activationId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var ok = await remoteAppLicenses.RevokeAsync(User.GetOrgId(), activationId, ct);
        if (!ok) return NotFound();

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "RemoteAppServerDeactivated", "RemoteAppActivation", activationId.ToString(),
            "Success", HttpContext.GetClientIp(), "Deactivated RemoteApp Server Manager activation.", ct);
        return NoContent();
    }
}
