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
    SoftwareStoreService softwareStore,
    SupportTicketService supportTickets,
    AuditService auditService) : ControllerBase
{
    private const string ActivationInvalid =
        "This server's activation is not recognized. Open License... and sign in again.";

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

    /// <summary>Is a newer Server Manager published? Called by the activated server.</summary>
    [HttpPost("update/check")]
    [AllowAnonymous]
    public async Task<IActionResult> CheckForUpdate([FromBody] RemoteAppValidateRequest request, CancellationToken ct)
    {
        var activation = await remoteAppLicenses.AuthenticateServerAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return Unauthorized(new { error = ActivationInvalid, code = "activation_invalid" });

        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        var available = pkg is not null && IsNewer(pkg.Version, request.AppVersion);

        // Remember the version this server runs (shows "updated from X" in the portal) and clear a finished request.
        RemoteAppLicenseService.RecordVersion(activation, request.AppVersion, pkg?.Version);
        activation.LastValidatedAt = DateTimeOffset.UtcNow;
        await remoteAppLicenses.SaveAsync(ct);

        string? notes = null;
        if (available)
            notes = (await softwareStore.HistoryAsync(SoftwareStoreService.RemoteAppServerManager, ct))
                .FirstOrDefault(r => string.Equals(r.Version, pkg!.Version, StringComparison.OrdinalIgnoreCase))?.Notes;
        return Ok(new RemoteAppUpdateInfoDto(available, pkg?.Version, request.AppVersion, pkg?.SizeBytes ?? 0, pkg?.Sha256, pkg?.UpdatedAt,
            available && activation.UpdateRequested, notes));
    }

    /// <summary>Downloads the published Server Manager to an activated server with a usable RDP license.</summary>
    [HttpPost("update/download")]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadUpdate([FromBody] RemoteAppValidateRequest request, CancellationToken ct)
    {
        var activation = await remoteAppLicenses.AuthenticateServerAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return Unauthorized(new { error = ActivationInvalid, code = "activation_invalid" });
        var (usable, reason, _) = await remoteAppLicenses.CheckOrganizationAsync(activation.OrganizationId, ct);
        if (!usable) return StatusCode(StatusCodes.Status403Forbidden, new { error = reason, code = "license_invalid" });

        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        if (pkg is null) return NotFound(new { error = "No Server Manager update has been published yet." });

        await auditService.LogAuditAsync(
            activation.OrganizationId, activation.ActivatedByEmail, "SoftwareUpdated", "RemoteAppActivation", activation.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Server '{activation.Hostname}' downloaded Server Manager {pkg.Version} (from {request.AppVersion}).", ct);
        Response.Headers["X-Content-SHA256"] = pkg.Sha256;
        Response.Headers["X-Version"] = pkg.Version ?? string.Empty;
        return PhysicalFile(pkg.FilePath, "application/octet-stream", SoftwareStoreService.RemoteAppServerManager);
    }

    /// <summary>The server opens a support ticket (works even when the license has expired).</summary>
    [HttpPost("support/tickets")]
    [AllowAnonymous]
    public async Task<IActionResult> OpenTicket([FromBody] RemoteAppTicketCreateRequest request, CancellationToken ct)
    {
        var activation = await remoteAppLicenses.AuthenticateServerAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return Unauthorized(new { error = ActivationInvalid, code = "activation_invalid" });
        if (string.IsNullOrWhiteSpace(request.Subject) || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { error = "Subject and message are required." });

        var ticket = await supportTickets.CreateAsync(
            activation.OrganizationId, activation.Id, activation.Hostname, activation.ActivatedByEmail,
            $"{activation.Hostname} (server)", request.Subject, request.Message, request.Diagnostics, ct);
        await auditService.LogAuditAsync(
            activation.OrganizationId, activation.ActivatedByEmail, "SupportTicketOpened", "SupportTicket", ticket.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Server '{activation.Hostname}' opened support ticket '{ticket.Subject}'.", ct);
        return Ok(new { id = ticket.Id });
    }

    /// <summary>The company's tickets with Voyager's answers and suggested fixes.</summary>
    [HttpPost("support/tickets/list")]
    [AllowAnonymous]
    public async Task<IActionResult> ListTickets([FromBody] RemoteAppValidateRequest request, CancellationToken ct)
    {
        var activation = await remoteAppLicenses.AuthenticateServerAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return Unauthorized(new { error = ActivationInvalid, code = "activation_invalid" });
        return Ok(await supportTickets.ListAsync(activation.OrganizationId, ct));
    }

    /// <summary>The server answers a ticket (for example the result of a suggested fix, or new diagnostics).</summary>
    [HttpPost("support/tickets/{ticketId:guid}/messages")]
    [AllowAnonymous]
    public async Task<IActionResult> AddTicketMessage(Guid ticketId, [FromBody] RemoteAppTicketMessageRequest request, CancellationToken ct)
    {
        var activation = await remoteAppLicenses.AuthenticateServerAsync(request.ActivationId, request.ActivationSecret, request.MachineId, ct);
        if (activation is null) return Unauthorized(new { error = ActivationInvalid, code = "activation_invalid" });
        var ticket = await supportTickets.FindAsync(ticketId, ct);
        if (ticket is null || ticket.OrganizationId != activation.OrganizationId) return NotFound();
        if (string.IsNullOrWhiteSpace(request.Message)) return BadRequest(new { error = "Message is required." });

        await supportTickets.AddMessageAsync(ticket, $"{activation.Hostname} (server)", false, request.Message, null, request.Diagnostics, false, ct);
        return NoContent();
    }

    private static bool IsNewer(string? published, string? current)
    {
        if (string.IsNullOrWhiteSpace(published)) return false;
        if (string.IsNullOrWhiteSpace(current)) return true;
        return Version.TryParse(published.Trim().TrimStart('v', 'V'), out var p) && Version.TryParse(current.Trim().TrimStart('v', 'V'), out var c)
            ? p > c
            : !string.Equals(published.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);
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
        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        return Ok(await remoteAppLicenses.ListAsync(User.GetOrgId(), pkg?.Version, ct));
    }

    /// <summary>
    /// Company admin: install the latest published Server Manager on one server ({activationId}) or on all
    /// outdated servers (no id). The server installs it at its next check (within the hour).
    /// </summary>
    [HttpPost("activations/{activationId:guid}/request-update")]
    [HttpPost("activations/request-update")]
    [Authorize]
    public async Task<IActionResult> RequestUpdate(Guid? activationId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var (usable, reason, _) = await remoteAppLicenses.CheckOrganizationAsync(User.GetOrgId(), ct);
        if (!usable) return BadRequest(new { error = reason });
        var pkg = await softwareStore.GetAsync(SoftwareStoreService.RemoteAppServerManager, ct);
        if (pkg?.Version is null) return BadRequest(new { error = "No Server Manager update has been published yet." });

        var count = await remoteAppLicenses.RequestUpdateAsync(User.GetOrgId(), activationId, pkg.Version, ct);
        if (count == 0)
            return BadRequest(new { error = activationId is null
                ? $"All servers already run {pkg.Version}."
                : $"This server already runs {pkg.Version} or newer." });

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "SoftwareUpdateRequested", "RemoteAppActivation", activationId?.ToString() ?? "all",
            "Success", HttpContext.GetClientIp(), $"Requested Server Manager {pkg.Version} on {count} server(s).", ct);
        return Ok(new { requested = count, version = pkg.Version,
            message = $"Server Manager {pkg.Version} will be installed on {count} server(s) at their next check (within the hour)." });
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
