using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/audit")]
public sealed class AuditController(
    VoyagerDbContext db,
    LicenseService licenseService,
    SystemHealthService healthService) : ControllerBase
{
    [HttpGet("events")]
    public async Task<ActionResult<List<AuditEventDto>>> GetAuditEvents([FromQuery] int limit = 100, CancellationToken ct = default)
    {
        var orgId = User.GetOrgId();
        var events = await db.AuditEvents
            .Where(a => a.OrganizationId == orgId)
            .OrderByDescending(a => a.Timestamp)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(a => new AuditEventDto(
                a.Id, a.OrganizationId, a.ActorEmail, a.Action, a.TargetType,
                a.TargetId, a.Outcome, a.SourceIp, a.Details, a.Timestamp))
            .ToListAsync(ct);

        return Ok(events);
    }

    [HttpGet("connections")]
    public async Task<ActionResult<List<ConnectionEventDto>>> GetConnectionEvents([FromQuery] int limit = 100, CancellationToken ct = default)
    {
        var orgId = User.GetOrgId();
        var events = await db.ConnectionEvents
            .Where(c => c.OrganizationId == orgId)
            .OrderByDescending(c => c.Timestamp)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(c => new ConnectionEventDto(
                c.Id, c.OrganizationId, c.UserEmail, c.SourceDeviceId, c.SourceDeviceName,
                c.TargetDeviceId, c.TargetDeviceName, c.ConnectionType, c.Result, c.FailureReason, c.Timestamp))
            .ToListAsync(ct);

        return Ok(events);
    }

    [HttpGet("diagnostics-export")]
    public async Task<ActionResult<RedactedDiagnosticsBundle>> ExportDiagnostics(CancellationToken ct)
    {
        var role = User.GetOrgRole();
        if (!role.IsAdminOrOwner() && role != OrganizationRole.ItOperator && role != OrganizationRole.ReadOnlyAuditor)
            return Forbid();

        var orgId = User.GetOrgId();
        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null) return NotFound();

        var licenseEntity = await licenseService.EnsureOrganizationLicenseAsync(orgId, ct);
        var licenseDto = await licenseService.ToDtoAsync(licenseEntity, ct);

        var devices = await (from d in db.Devices
                             join i in db.DeviceIdentities on d.Id equals i.DeviceId
                             where d.OrganizationId == orgId
                             select new { d, i.WireGuardPublicKey })
            .ToListAsync(ct);

        // Redact sensitive fields (device secrets, token hashes, MFA secrets are never included; endpoints masked)
        var redactedDevices = devices.Select(x =>
        {
            var dto = DevicesController.ToDto(x.d, org.Name, x.WireGuardPublicKey);
            return dto with
            {
                PublicEndpoint = string.IsNullOrEmpty(dto.PublicEndpoint) ? null : "[REDACTED-IP]:****",
                LocalEndpoint = string.IsNullOrEmpty(dto.LocalEndpoint) ? null : "[REDACTED-LAN]:****"
            };
        }).ToList();

        var connections = await db.ConnectionEvents
            .Where(c => c.OrganizationId == orgId)
            .OrderByDescending(c => c.Timestamp)
            .Take(50)
            .Select(c => new ConnectionEventDto(
                c.Id, c.OrganizationId, "[REDACTED-USER]", c.SourceDeviceId, c.SourceDeviceName,
                c.TargetDeviceId, c.TargetDeviceName, c.ConnectionType, c.Result, c.FailureReason, c.Timestamp))
            .ToListAsync(ct);

        var audits = await db.AuditEvents
            .Where(a => a.OrganizationId == orgId)
            .OrderByDescending(a => a.Timestamp)
            .Take(50)
            .Select(a => new AuditEventDto(
                a.Id, a.OrganizationId, "[REDACTED-ACTOR]", a.Action, a.TargetType,
                a.TargetId, a.Outcome, "[REDACTED-IP]", a.Details, a.Timestamp))
            .ToListAsync(ct);

        var health = await healthService.BuildHealthAsync(ct);

        return Ok(new RedactedDiagnosticsBundle(
            DateTimeOffset.UtcNow,
            org.Id,
            org.Name,
            health,
            licenseDto,
            redactedDevices,
            connections,
            audits,
            "Sensitive fields (secrets, private keys, IP endpoints, and actor identifiers) have been redacted for support export."
        ));
    }
}
