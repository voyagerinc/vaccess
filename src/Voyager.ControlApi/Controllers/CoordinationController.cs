using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Authorize]
[Route("api/coordination")]
public sealed class CoordinationController(
    VoyagerDbContext db,
    LicenseService licenseService,
    AccessEvaluationService accessEvaluator,
    AuditService auditService,
    IOptions<VoyagerOptions> options) : ControllerBase
{
    private readonly VoyagerOptions _options = options.Value;

    [HttpPost("connect")]
    public async Task<ActionResult<ConnectDeviceResponse>> RequestConnect([FromBody] ConnectDeviceRequest request, CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var userId = User.GetUserId();
        var userEmail = User.GetEmail();
        var role = User.GetOrgRole();

        var target = await db.Devices.FirstOrDefaultAsync(d => d.Id == request.TargetDeviceId && d.OrganizationId == orgId, ct);
        if (target is null)
            return NotFound(new { error = "Target device not found in this organization." });

        var source = request.SourceDeviceId != Guid.Empty
            ? await db.Devices.FirstOrDefaultAsync(d => d.Id == request.SourceDeviceId && d.OrganizationId == orgId, ct)
            : null;

        if (source is not null && source.Status == DeviceStatus.Revoked)
        {
            await auditService.LogConnectionAsync(
                orgId, userId, userEmail, source.Id, source.Hostname, target.Id, target.Hostname,
                ConnectionType.None, "Denied", "Source device is revoked.", ct);

            return Ok(new ConnectDeviceResponse(
                Guid.Empty, false, "Your client device has been revoked.", null, null, null, null, null, ConnectionType.None));
        }

        var (licenseAllowed, licenseReason) = await licenseService.CanEstablishConnectionAsync(orgId, ct);
        if (!licenseAllowed)
        {
            await auditService.LogConnectionAsync(
                orgId, userId, userEmail, request.SourceDeviceId, source?.Hostname ?? "DesktopClient",
                target.Id, target.Hostname, ConnectionType.None, "Denied", licenseReason, ct);

            return Ok(new ConnectDeviceResponse(
                Guid.Empty, false, licenseReason, null, null, null, null, null, ConnectionType.None));
        }

        var (accessAllowed, accessReason) = await accessEvaluator.EvaluateRdpAccessAsync(orgId, userId, role, target, ct);
        if (!accessAllowed)
        {
            await auditService.LogConnectionAsync(
                orgId, userId, userEmail, request.SourceDeviceId, source?.Hostname ?? "DesktopClient",
                target.Id, target.Hostname, ConnectionType.None, "Denied", accessReason, ct);

            await auditService.LogAuditAsync(
                orgId, userEmail, "RdpConnectDenied", "Device", target.Id.ToString(),
                "Denied", HttpContext.GetClientIp(), accessReason ?? "Access denied", ct);

            return Ok(new ConnectDeviceResponse(
                Guid.Empty, false, accessReason, null, null, null, null, null, ConnectionType.None));
        }

        var org = await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
        var targetIdentity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == target.Id, ct);
        var relay = await db.RelayNodes.OrderBy(r => r.ActiveSessions).FirstOrDefaultAsync(ct);

        var sessionId = Guid.NewGuid();
        var expUnix = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds();
        var effectiveSourceId = request.SourceDeviceId == Guid.Empty ? Guid.NewGuid() : request.SourceDeviceId;
        var relayToken = RelayTokenHelper.SignToken(
            new RelayTokenPayload(sessionId, orgId, effectiveSourceId, target.Id, expUnix),
            _options.RelaySharedSecret);

        var relayUdp = relay?.Endpoint ?? _options.DefaultRelayEndpoint;
        var relayWs = relay?.WebSocketEndpoint ?? _options.DefaultRelayWebSocketEndpoint;

        db.TunnelSessions.Add(new TunnelSessionEntity
        {
            Id = sessionId,
            OrganizationId = orgId,
            SourceDeviceId = effectiveSourceId,
            TargetDeviceId = target.Id,
            RelayEndpoint = relayUdp,
            RelayWebSocketEndpoint = relayWs,
            RelayToken = relayToken,
            TargetRdpPort = target.RdpPort ?? 3389,
            DeliveredToHost = false,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        });
        await db.SaveChangesAsync(ct);

        bool canTryDirect = request.PreferDirect && !string.IsNullOrWhiteSpace(target.PublicEndpoint);
        var recommendedPath = canTryDirect ? ConnectionType.Direct : ConnectionType.Relay;

        var targetDto = DevicesController.ToDto(target, org.Name, targetIdentity?.WireGuardPublicKey ?? "");
        var peerConfig = new PeerConfigDto(
            target.Id,
            target.Hostname,
            target.PrivateOverlayIp,
            targetIdentity?.WireGuardPublicKey ?? "",
            target.PublicEndpoint,
            target.LocalEndpoint,
            25,
            relayUdp,
            relayToken);

        await auditService.LogConnectionAsync(
            orgId, userId, userEmail, effectiveSourceId, source?.Hostname ?? "DesktopClient",
            target.Id, target.Hostname, recommendedPath, "Authorized", null, ct);

        await auditService.LogAuditAsync(
            orgId, userEmail, "RdpConnectAuthorized", "Device", target.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Authorized {recommendedPath} tunnel to '{target.Hostname}' ({target.PrivateOverlayIp}).", ct);

        return Ok(new ConnectDeviceResponse(
            sessionId,
            true,
            null,
            targetDto,
            peerConfig,
            relayUdp,
            relayWs,
            relayToken,
            recommendedPath,
            target.RdpPort ?? 3389));
    }
}
