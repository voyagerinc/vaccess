using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/licenses")]
public sealed class LicensesController(
    VoyagerDbContext db,
    LicenseService licenseService,
    PlatformAdminService platformAdmins,
    OverlayIpAllocator ipAllocator,
    AuditService auditService) : ControllerBase
{
    [HttpGet("current")]
    public async Task<ActionResult<LicenseDto>> GetCurrentLicense(CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var entity = await licenseService.EnsureOrganizationLicenseAsync(orgId, ct);
        return Ok(await licenseService.ToDtoAsync(entity, ct));
    }

    [HttpGet("capabilities")]
    public async Task<ActionResult<LicenseCapabilitiesDto>> GetCapabilities(CancellationToken ct)
        => Ok(new LicenseCapabilitiesDto(await platformAdmins.IsPlatformAdminAsync(User, ct)));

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

    /// <summary>
    /// Vendor issues a license. With CreateCompanyAccount the customer's company + admin login are created
    /// (or the existing admin's company is used) and the license is activated immediately.
    /// </summary>
    [HttpPost("generate")]
    public async Task<ActionResult<IssuedLicenseDto>> GenerateCustomerLicense([FromBody] GenerateLicenseRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        if (string.IsNullOrWhiteSpace(request.CustomerName) || string.IsNullOrWhiteSpace(request.CustomerEmail))
            return BadRequest(new { error = "Customer name and customer email are required." });

        UserEntity? existingUser = null;
        Guid? existingAdminOrgId = null;
        if (request.CreateCompanyAccount)
        {
            if (!string.IsNullOrEmpty(request.AdminPassword) && request.AdminPassword.Length < 8)
                return BadRequest(new { error = "The company admin password must be at least 8 characters." });

            var normEmail = request.CustomerEmail.Trim().ToUpperInvariant();
            existingUser = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normEmail, ct);
            if (existingUser is not null)
            {
                existingAdminOrgId = await db.Memberships
                    .Where(m => m.UserId == existingUser.Id && m.Status == "Active" && m.Role == OrganizationRole.Owner)
                    .Select(m => (Guid?)m.OrganizationId)
                    .FirstOrDefaultAsync(ct);
                if (existingAdminOrgId is null)
                    return Conflict(new { error = "An account with this email already exists but does not own a company. Use a different email or untick 'Create company account'." });
            }
        }

        // VPN only, RDP only, or VPN + RDP for the same customer (each key has its own quota and period).
        var requests = new List<GenerateLicenseRequest> { request };
        if (request.AlsoIssueRdp && request.Product == LicenseProduct.RemoteAccessVpn)
        {
            requests.Add(request with
            {
                Product = LicenseProduct.RemoteAppRdp,
                DeviceLimit = request.RdpServerLimit,
                DurationDays = request.RdpDurationDays,
                AllowSelfHosted = false
            });
        }

        var issuedKeys = new List<IssuedLicenseDto>();
        foreach (var r in requests)
        {
            var issued = await licenseService.GenerateCustomerLicenseAsync(r, User.GetEmail(), ct);
            issuedKeys.Add(issued);
            await auditService.LogAuditAsync(
                User.GetOrgId(), User.GetEmail(), "LicenseGenerated", "IssuedLicense", issued.Id.ToString(),
                "Success", HttpContext.GetClientIp(), Describe(issued, "Generated"), ct);
        }

        if (!request.CreateCompanyAccount) return Ok(Combine(issuedKeys, null, null));

        string? initialPassword = null;
        string note;
        Guid companyOrgId;

        if (existingUser is not null)
        {
            companyOrgId = existingAdminOrgId!.Value;
            var orgName = await db.Organizations.Where(o => o.Id == companyOrgId).Select(o => o.Name).FirstAsync(ct);
            note = $"Existing account {existingUser.Email}: license activated on '{orgName}'. They sign in with their current password.";
        }
        else
        {
            initialPassword = string.IsNullOrEmpty(request.AdminPassword)
                ? $"Voy-{SecurityHelpers.GenerateSecureToken(9)}"
                : request.AdminPassword;

            var org = new OrganizationEntity
            {
                Name = request.CustomerName.Trim(),
                Status = "Active",
                Plan = request.Product == LicenseProduct.RemoteAppRdp ? LicensePlan.FreeTrial : request.Plan,
                SubnetThirdOctet = await ipAllocator.AllocateOrgThirdOctetAsync(ct),
                NextHostOctet = 10
            };
            db.Organizations.Add(org);

            var user = new UserEntity
            {
                Email = request.CustomerEmail.Trim(),
                NormalizedEmail = request.CustomerEmail.Trim().ToUpperInvariant(),
                FullName = $"{request.CustomerName.Trim()} Admin",
                Status = "Active"
            };
            user.PasswordHash = SecurityHelpers.HashPassword(user, initialPassword);
            db.Users.Add(user);
            db.Memberships.Add(new MembershipEntity
            {
                OrganizationId = org.Id,
                UserId = user.Id,
                Role = OrganizationRole.Owner,
                Status = "Active"
            });
            await db.SaveChangesAsync(ct);

            companyOrgId = org.Id;
            note = $"Company '{org.Name}' created. Admin login: {user.Email}";

            // RDP-only customer: no VPN trial, the VPN product stays locked until a VPN key is activated.
            if (issuedKeys.All(k => k.Product == LicenseProduct.RemoteAppRdp))
                await licenseService.MarkNoVpnLicenseAsync(org.Id, ct);

            await auditService.LogAuditAsync(
                org.Id, User.GetEmail(), "CompanyAccountProvisioned", "Organization", org.Id.ToString(),
                "Success", HttpContext.GetClientIp(), $"Vendor created company '{org.Name}' with admin {user.Email}.", ct);
        }

        var failures = new List<string>();
        foreach (var issued in issuedKeys)
        {
            var (ok, error, _) = await licenseService.ActivateKeyAsync(companyOrgId, issued.LicenseKey, ct);
            if (!ok)
            {
                failures.Add($"{(issued.Product == LicenseProduct.RemoteAppRdp ? "RDP" : "VPN")} license NOT activated: {error}");
                continue;
            }
            await auditService.LogAuditAsync(
                companyOrgId, User.GetEmail(), "LicenseActivated", "License", issued.Id.ToString(),
                "Success", HttpContext.GetClientIp(), Describe(issued, "Vendor activated"), ct);
        }

        var all = await licenseService.ListIssuedLicensesAsync(ct);
        var refreshed = issuedKeys.Select(k => all.First(l => l.Id == k.Id)).ToList();
        if (failures.Count > 0) note = $"{note}. {string.Join(" ", failures)}";
        return Ok(Combine(refreshed, initialPassword, note));
    }

    private static IssuedLicenseDto Combine(List<IssuedLicenseDto> keys, string? password, string? note)
        => keys[0] with
        {
            InitialAdminPassword = password,
            AccountNote = note,
            CompanionLicense = keys.Count > 1 ? keys[1] : null
        };

    private static string Describe(IssuedLicenseDto l, string verb)
        => l.Product == LicenseProduct.RemoteAppRdp
            ? $"{verb} RDP license for {l.CustomerName} ({l.DeviceLimit} servers, {l.DurationDays} days)."
            : $"{verb} VPN {l.Plan} license for {l.CustomerName} ({l.DeviceLimit} devices, {l.DurationDays} days).";

    [HttpGet("issued")]
    public async Task<ActionResult<List<IssuedLicenseDto>>> ListIssuedLicenses(CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        return Ok(await licenseService.ListIssuedLicensesAsync(ct));
    }

    [HttpPost("issued/{issuedLicenseId:guid}/revoke")]
    public async Task<IActionResult> RevokeIssuedLicense(Guid issuedLicenseId, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        var ok = await licenseService.RevokeIssuedLicenseAsync(issuedLicenseId, ct);
        if (!ok) return NotFound();

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "IssuedLicenseRevoked", "IssuedLicense", issuedLicenseId.ToString(),
            "Success", HttpContext.GetClientIp(), "Revoked customer license key.", ct);

        return NoContent();
    }
}
