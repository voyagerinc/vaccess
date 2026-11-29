using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/licenses")]
public sealed class LicensesController(
    LicenseService licenseService,
    AuditService auditService) : ControllerBase
{
    [HttpGet("current")]
    public async Task<ActionResult<LicenseDto>> GetCurrentLicense(CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var entity = await licenseService.EnsureOrganizationLicenseAsync(orgId, ct);
        return Ok(await licenseService.ToDtoAsync(entity, ct));
    }

    [HttpPost("activate")]
    public async Task<ActionResult<LicenseDto>> ActivateLicense([FromBody] ActivateLicenseRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var (success, error, dto) = await licenseService.ActivateKeyAsync(orgId, request.LicenseKey, ct);
        if (!success) return BadRequest(new { error });

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "LicenseActivated", "License", dto!.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Activated plan {dto.Plan} (limit={dto.DeviceLimit}).", ct);

        return Ok(dto);
    }

    [HttpPost("generate")]
    public async Task<ActionResult<IssuedLicenseDto>> GenerateCustomerLicense([FromBody] GenerateLicenseRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        if (string.IsNullOrWhiteSpace(request.CustomerName) || string.IsNullOrWhiteSpace(request.CustomerEmail))
            return BadRequest(new { error = "Customer name and customer email are required." });

        var issued = await licenseService.GenerateCustomerLicenseAsync(request, User.GetEmail(), ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "LicenseGenerated", "IssuedLicense", issued.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Generated {issued.Plan} key for {issued.CustomerName} ({issued.DeviceLimit} devices).", ct);

        return Ok(issued);
    }

    [HttpGet("issued")]
    public async Task<ActionResult<List<IssuedLicenseDto>>> ListIssuedLicenses(CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        return Ok(await licenseService.ListIssuedLicensesAsync(ct));
    }

    [HttpPost("issued/{issuedLicenseId:guid}/revoke")]
    public async Task<IActionResult> RevokeIssuedLicense(Guid issuedLicenseId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var ok = await licenseService.RevokeIssuedLicenseAsync(issuedLicenseId, ct);
        if (!ok) return NotFound();

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "IssuedLicenseRevoked", "IssuedLicense", issuedLicenseId.ToString(),
            "Success", HttpContext.GetClientIp(), "Revoked customer license key.", ct);

        return NoContent();
    }
}
