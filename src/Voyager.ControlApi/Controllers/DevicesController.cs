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
[Route("api/devices")]
public sealed class DevicesController(
    VoyagerDbContext db,
    OverlayIpAllocator ipAllocator,
    LicenseService licenseService,
    AgentReleaseService releaseService,
    AuditService auditService,
    VpnSessionService vpnSessions,
    IOptions<VoyagerOptions> options) : ControllerBase
{
    private readonly VoyagerOptions _options = options.Value;

    [Authorize]
    [HttpGet("enrollment-tokens")]
    public async Task<ActionResult<List<EnrollmentTokenDto>>> ListEnrollmentTokens(CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var tokens = await db.EnrollmentTokens
            .Where(t => t.OrganizationId == orgId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new EnrollmentTokenDto(t.Id, t.TokenPreview, t.Label, t.AutoApprove, t.MaxUses, t.UsesCount, t.ExpiresAt, t.CreatedAt))
            .ToListAsync(ct);

        return Ok(tokens);
    }

    [Authorize]
    [HttpPost("enrollment-tokens")]
    public async Task<ActionResult<EnrollmentTokenDto>> CreateEnrollmentToken([FromBody] CreateEnrollmentTokenRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var rawToken = $"VOY-{SecurityHelpers.GenerateSecureToken(12).ToUpperInvariant()}";
        var entity = new EnrollmentTokenEntity
        {
            OrganizationId = orgId,
            TokenHash = SecurityHelpers.Sha256Hex(rawToken),
            TokenPreview = $"{rawToken[..8]}...{rawToken[^4..]}",
            Label = string.IsNullOrWhiteSpace(request.Label) ? "Windows Agent Enrollment" : request.Label.Trim(),
            AutoApprove = request.AutoApprove,
            MaxUses = Math.Clamp(request.MaxUses, 1, 1000),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(Math.Clamp(request.ExpiresInHours, 1, 24 * 365))
        };
        db.EnrollmentTokens.Add(entity);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "EnrollmentTokenCreated", "EnrollmentToken", entity.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Label='{entity.Label}', AutoApprove={entity.AutoApprove}.", ct);

        return Ok(new EnrollmentTokenDto(
            entity.Id, rawToken, entity.Label, entity.AutoApprove,
            entity.MaxUses, entity.UsesCount, entity.ExpiresAt, entity.CreatedAt));
    }

    [Authorize]
    [HttpDelete("enrollment-tokens/{tokenId:guid}")]
    public async Task<IActionResult> DeleteEnrollmentToken(Guid tokenId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var token = await db.EnrollmentTokens.FirstOrDefaultAsync(t => t.Id == tokenId && t.OrganizationId == orgId, ct);
        if (token is null) return NotFound();

        db.EnrollmentTokens.Remove(token);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("enroll")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<DeviceEnrollResponse>> Enroll([FromBody] DeviceEnrollRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Hostname) ||
            string.IsNullOrWhiteSpace(request.HardwareFingerprint) ||
            !WireGuardKeyPair.IsValidWireGuardKey(request.WireGuardPublicKey))
        {
            return BadRequest(new { error = "Hostname, hardware fingerprint, and valid WireGuard X25519 public key are required." });
        }

        Guid orgId;
        bool autoApprove = false;
        string actorEmail;

        if (!string.IsNullOrWhiteSpace(request.EnrollmentToken))
        {
            var tokenHash = SecurityHelpers.Sha256Hex(request.EnrollmentToken.Trim());
            var token = await db.EnrollmentTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);
            if (token is null || token.ExpiresAt <= DateTimeOffset.UtcNow || token.UsesCount >= token.MaxUses)
                return Unauthorized(new { error = "Enrollment token is invalid, expired, or exhausted." });

            orgId = token.OrganizationId;
            autoApprove = token.AutoApprove;
            token.UsesCount += 1;
            actorEmail = $"enrollment-token:{token.Label}";
        }
        else if (User.Identity?.IsAuthenticated == true)
        {
            orgId = User.GetOrgId();
            autoApprove = User.GetOrgRole().IsAdminOrOwner();
            actorEmail = User.GetEmail();
        }
        else
        {
            return Unauthorized(new { error = "Provide an enrollment token or authenticate as an organization user." });
        }

        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null) return NotFound(new { error = "Organization not found." });

        // Duplicate enrollment detection by HardwareFingerprint within the organization (FR-004)
        var existing = await db.Devices.FirstOrDefaultAsync(
            d => d.OrganizationId == orgId && d.HardwareFingerprint == request.HardwareFingerprint.Trim(), ct);

        if (existing is not null)
        {
            if (existing.Status == DeviceStatus.Revoked)
            {
                await auditService.LogAuditAsync(
                    orgId, actorEmail, "DeviceEnrollRejected", "Device", existing.Id.ToString(),
                    "Denied", HttpContext.GetClientIp(), "Revoked hardware fingerprint attempted re-enrollment.", ct);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "This device has been revoked and cannot re-enroll automatically." });
            }

            // Re-issue device secret & rotate public key if authorized
            var newSecret = SecurityHelpers.GenerateSecureToken(32);
            existing.DeviceSecretHash = SecurityHelpers.Sha256Hex(newSecret);
            existing.Hostname = request.Hostname.Trim();
            existing.OsVersion = request.OsVersion.Trim();
            existing.AgentVersion = request.AgentVersion.Trim();
            existing.PublicEndpoint = request.PublicEndpoint;
            existing.LastSeen = DateTimeOffset.UtcNow;

            var identity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == existing.Id, ct);
            if (identity is not null && identity.WireGuardPublicKey != request.WireGuardPublicKey.Trim())
            {
                identity.WireGuardPublicKey = request.WireGuardPublicKey.Trim();
                identity.KeyVersion += 1;
                identity.RotatedAt = DateTimeOffset.UtcNow;
            }

            await db.SaveChangesAsync(ct);

            await auditService.LogAuditAsync(
                orgId, actorEmail, "DeviceReenrolled", "Device", existing.Id.ToString(),
                "Success", HttpContext.GetClientIp(), $"Duplicate hardware fingerprint detected; refreshed credentials for '{existing.Hostname}'.", ct);

            return Ok(new DeviceEnrollResponse(
                existing.Id, org.Id, org.Name, newSecret, existing.Status, existing.PrivateOverlayIp, org.SubnetCidr));
        }

        var (allowed, licenseReason) = await licenseService.CanEnrollOrApproveDeviceAsync(orgId, ct);
        if (!allowed)
        {
            return StatusCode(StatusCodes.Status402PaymentRequired, new { error = licenseReason });
        }

        var overlayIp = await ipAllocator.AllocateDeviceIpAsync(org, ct);
        var deviceSecret = SecurityHelpers.GenerateSecureToken(32);
        var initialStatus = autoApprove ? DeviceStatus.Online : DeviceStatus.Pending;

        var device = new DeviceEntity
        {
            OrganizationId = orgId,
            Hostname = request.Hostname.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? request.Hostname.Trim() : request.DisplayName.Trim(),
            OsVersion = request.OsVersion.Trim(),
            AgentVersion = request.AgentVersion.Trim(),
            HardwareFingerprint = request.HardwareFingerprint.Trim(),
            DeviceSecretHash = SecurityHelpers.Sha256Hex(deviceSecret),
            Status = initialStatus,
            PrivateOverlayIp = overlayIp,
            PublicEndpoint = request.PublicEndpoint,
            LastSeen = DateTimeOffset.UtcNow,
            TagsJson = JsonSerializer.Serialize(request.Tags ?? [])
        };
        db.Devices.Add(device);

        db.DeviceIdentities.Add(new DeviceIdentityEntity
        {
            DeviceId = device.Id,
            WireGuardPublicKey = request.WireGuardPublicKey.Trim(),
            EnrollmentStatus = autoApprove ? "Approved" : "Pending",
            KeyVersion = 1
        });

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, actorEmail, "DeviceEnrolled", "Device", device.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Enrolled '{device.Hostname}' ({overlayIp}) as {initialStatus}.", ct);

        return Ok(new DeviceEnrollResponse(
            device.Id, org.Id, org.Name, deviceSecret, device.Status, device.PrivateOverlayIp, org.SubnetCidr));
    }

    [HttpPost("heartbeat")]
    public async Task<ActionResult<DeviceHeartbeatResponse>> Heartbeat([FromBody] DeviceHeartbeatRequest request, CancellationToken ct)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == request.DeviceId, ct);
        if (device is null) return NotFound(new { error = "Device not found." });

        var providedHash = SecurityHelpers.Sha256Hex(request.DeviceSecret);
        if (!SecurityHelpers.ConstantTimeEqualsHex(device.DeviceSecretHash, providedHash))
            return Unauthorized(new { error = "Invalid device credentials." });

        if (device.Status == DeviceStatus.Revoked)
        {
            return Ok(new DeviceHeartbeatResponse(
                DeviceStatus.Revoked, device.PrivateOverlayIp, true, [], _options.LatestAgentVersion, DateTimeOffset.UtcNow));
        }

        device.AgentVersion = request.AgentVersion;
        device.OsVersion = request.OsVersion;
        device.PublicEndpoint = string.IsNullOrWhiteSpace(request.PublicEndpoint)
            ? device.PublicEndpoint
            : request.PublicEndpoint;
        device.LocalEndpoint = request.LocalEndpoint;
        device.NatType = request.NatType;
        device.ConnectionType = request.ActiveConnectionType;
        device.LatencyMs = request.LatencyMs;
        if (request.RdpPort is >= 1 and <= 65535) device.RdpPort = request.RdpPort;
        device.LastSeen = DateTimeOffset.UtcNow;

        if (device.Status is DeviceStatus.Approved or DeviceStatus.Offline or DeviceStatus.Error)
        {
            device.Status = DeviceStatus.Online;
        }

        await db.SaveChangesAsync(ct);

        // Return approved/online peers within the same organization if this device is approved/online
        var peers = new List<PeerConfigDto>();
        if (device.Status == DeviceStatus.Online)
        {
            var relay = await db.RelayNodes.OrderBy(r => r.ActiveSessions).FirstOrDefaultAsync(ct);
            var peerRows = await (from d in db.Devices
                                  join i in db.DeviceIdentities on d.Id equals i.DeviceId
                                  where d.OrganizationId == device.OrganizationId
                                        && d.Id != device.Id
                                        && (d.Status == DeviceStatus.Online || d.Status == DeviceStatus.Approved)
                                  select new { d, i.WireGuardPublicKey })
                .ToListAsync(ct);

            foreach (var row in peerRows)
            {
                var exp = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
                var relayToken = RelayTokenHelper.SignToken(
                    new RelayTokenPayload(Guid.NewGuid(), device.OrganizationId, device.Id, row.d.Id, exp),
                    _options.RelaySharedSecret);

                peers.Add(new PeerConfigDto(
                    row.d.Id,
                    row.d.Hostname,
                    row.d.PrivateOverlayIp,
                    row.WireGuardPublicKey,
                    row.d.PublicEndpoint,
                    row.d.LocalEndpoint,
                    25,
                    relay?.Endpoint,
                    relayToken));
            }
        }

        // Deliver any pending incoming RDP relay sessions for this host agent
        var pendingTunnels = new List<PendingTunnelInstruction>();
        if (device.Status == DeviceStatus.Online)
        {
            var now = DateTimeOffset.UtcNow;
            var pendingSessions = await db.TunnelSessions
                .Where(t => t.TargetDeviceId == device.Id && !t.DeliveredToHost && t.ExpiresAt > now)
                .ToListAsync(ct);

            foreach (var ts in pendingSessions)
            {
                ts.DeliveredToHost = true;
                pendingTunnels.Add(new PendingTunnelInstruction(
                    ts.Id,
                    ts.SourceDeviceId,
                    ts.RelayEndpoint,
                    ts.RelayWebSocketEndpoint,
                    ts.RelayToken,
                    ts.TargetRdpPort));
            }

            if (pendingSessions.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }
        }

        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        AgentUpdateInstruction? pendingUpdate = null;

        var offerAt = DateTimeOffset.UtcNow;
        if (AgentReleaseService.ShouldOffer(device, release, offerAt))
        {
            var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
            var dto = await releaseService.ToDtoAsync(release, baseUrl, ct);
            pendingUpdate = new AgentUpdateInstruction(dto.Version, dto.PackageUrl, dto.Sha256, dto.ReleaseNotes);
            device.UpdateOfferedVersion = release.Version;
            device.UpdateOfferedAt = offerAt;
            await db.SaveChangesAsync(ct);
        }
        else if (device.UpdateRequested && !Voyager.Shared.VoyagerVersion.IsNewer(release.Version, device.AgentVersion))
        {
            device.UpdateRequested = false; // the device reached the released version
            await db.SaveChangesAsync(ct);
        }

        List<VpnClientPeerDto>? vpnClients = null;
        string? vpnSubnet = null;
        if (device.Status == DeviceStatus.Online)
        {
            vpnClients = await vpnSessions.ListForGatewayAsync(device, ct);
            var deviceOrg = await db.Organizations.FirstAsync(o => o.Id == device.OrganizationId, ct);
            vpnSubnet = VpnSessionService.ClientSubnet(deviceOrg);
        }

        return Ok(new DeviceHeartbeatResponse(
            device.Status, device.PrivateOverlayIp, false, peers, release.Version, DateTimeOffset.UtcNow, pendingTunnels, pendingUpdate,
            vpnClients, vpnSubnet));
    }

    [Authorize]
    [HttpGet]
    public async Task<ActionResult<List<DeviceDto>>> ListDevices([FromQuery] string? search, [FromQuery] DeviceStatus? status, [FromQuery] string? tag, CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var org = await db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null) return NotFound();

        var rows = await (from d in db.Devices
                          join i in db.DeviceIdentities on d.Id equals i.DeviceId
                          where d.OrganizationId == orgId
                          orderby d.CreatedAt descending
                          select new { d, i.WireGuardPublicKey })
            .ToListAsync(ct);

        var result = new List<DeviceDto>();
        foreach (var row in rows)
        {
            var dto = ToDto(row.d, org.Name, row.WireGuardPublicKey);
            if (status.HasValue && dto.Status != status.Value) continue;
            if (!string.IsNullOrWhiteSpace(tag) && !dto.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase))) continue;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var q = search.Trim();
                bool match = dto.Hostname.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || dto.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || dto.PrivateOverlayIp.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || dto.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
            }
            result.Add(dto);
        }

        return Ok(result);
    }

    [Authorize]
    [HttpGet("{deviceId:guid}")]
    public async Task<ActionResult<DeviceDto>> GetDevice(Guid deviceId, CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var row = await (from d in db.Devices
                         join o in db.Organizations on d.OrganizationId equals o.Id
                         join i in db.DeviceIdentities on d.Id equals i.DeviceId
                         where d.Id == deviceId && d.OrganizationId == orgId
                         select new { d, o.Name, i.WireGuardPublicKey })
            .FirstOrDefaultAsync(ct);

        if (row is null) return NotFound();
        return Ok(ToDto(row.d, row.Name, row.WireGuardPublicKey));
    }

    [Authorize]
    [HttpPost("{deviceId:guid}/approve")]
    public async Task<ActionResult<DeviceDto>> ApproveDevice(Guid deviceId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.OrganizationId == orgId, ct);
        if (device is null) return NotFound();
        if (device.Status == DeviceStatus.Revoked)
            return BadRequest(new { error = "Revoked devices cannot be approved. Re-enroll after clearing revocation." });

        var (allowed, reason) = await licenseService.CanEnrollOrApproveDeviceAsync(orgId, ct);
        if (!allowed) return StatusCode(StatusCodes.Status402PaymentRequired, new { error = reason });

        var recentHeartbeat = device.LastSeen.HasValue && device.LastSeen.Value >= DateTimeOffset.UtcNow.AddSeconds(-90);
        device.Status = recentHeartbeat ? DeviceStatus.Online : DeviceStatus.Approved;

        var identity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == device.Id, ct);
        if (identity is not null) identity.EnrollmentStatus = "Approved";

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "DeviceApproved", "Device", device.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Approved '{device.Hostname}' ({device.PrivateOverlayIp}).", ct);

        var org = await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
        return Ok(ToDto(device, org.Name, identity?.WireGuardPublicKey ?? ""));
    }

    [Authorize]
    [HttpPost("{deviceId:guid}/revoke")]
    public async Task<ActionResult<DeviceDto>> RevokeDevice(Guid deviceId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.OrganizationId == orgId, ct);
        if (device is null) return NotFound();

        device.Status = DeviceStatus.Revoked;
        device.ConnectionType = ConnectionType.None;
        device.DeviceSecretHash = SecurityHelpers.Sha256Hex(SecurityHelpers.GenerateSecureToken(32));

        var identity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == device.Id, ct);
        if (identity is not null) identity.EnrollmentStatus = "Revoked";

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "DeviceRevoked", "Device", device.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Revoked device '{device.Hostname}' and invalidated credentials.", ct);

        var org = await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
        return Ok(ToDto(device, org.Name, identity?.WireGuardPublicKey ?? ""));
    }

    [Authorize]
    [HttpPatch("{deviceId:guid}")]
    public async Task<ActionResult<DeviceDto>> UpdateDevice(Guid deviceId, [FromBody] UpdateDeviceRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner() && User.GetOrgRole() != OrganizationRole.ItOperator)
            return Forbid();

        var orgId = User.GetOrgId();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.OrganizationId == orgId, ct);
        if (device is null) return NotFound();

        if (!string.IsNullOrWhiteSpace(request.DisplayName))
            device.DisplayName = request.DisplayName.Trim();

        if (request.Tags is not null)
            device.TagsJson = JsonSerializer.Serialize(request.Tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().ToList());

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "DeviceUpdated", "Device", device.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Updated displayName='{device.DisplayName}'.", ct);

        var org = await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
        var identity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == device.Id, ct);
        return Ok(ToDto(device, org.Name, identity?.WireGuardPublicKey ?? ""));
    }

    [Authorize]
    [HttpDelete("{deviceId:guid}")]
    public async Task<IActionResult> DeleteDevice(Guid deviceId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.OrganizationId == orgId, ct);
        if (device is null) return NotFound();

        var identity = await db.DeviceIdentities.FirstOrDefaultAsync(i => i.DeviceId == device.Id, ct);
        if (identity is not null) db.DeviceIdentities.Remove(identity);
        db.Devices.Remove(device);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "DeviceRemoved", "Device", deviceId.ToString(),
            "Success", HttpContext.GetClientIp(), $"Removed device '{device.Hostname}'.", ct);

        return NoContent();
    }

    [Authorize]
    [HttpPost("{deviceId:guid}/request-update")]
    public async Task<IActionResult> RequestDeviceUpdate(Guid deviceId, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();

        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && d.OrganizationId == orgId, ct);
        if (device is null) return NotFound();
        if (device.Status == DeviceStatus.Revoked)
            return BadRequest(new { error = "Cannot update a revoked device." });

        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        if (!Voyager.Shared.VoyagerVersion.IsNewer(release.Version, device.AgentVersion))
            return BadRequest(new { error = $"'{device.Hostname}' already runs v{device.AgentVersion} (released: v{release.Version})." });
        device.UpdateRequested = true;
        device.TargetVersion = release.Version;
        device.UpdateOfferedAt = null; // an admin request is delivered at the next heartbeat
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "AgentUpdateQueued", "Device", device.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Queued update to v{release.Version} for '{device.Hostname}'.", ct);

        return Ok(new { queued = true, targetVersion = release.Version });
    }

    [Authorize]
    [HttpPost("request-update-all")]
    public async Task<IActionResult> RequestUpdateAllOutdated(CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        var orgId = User.GetOrgId();
        var release = await releaseService.GetOrCreateCurrentAsync(ct);

        var outdated = (await db.Devices
                .Where(d => d.OrganizationId == orgId && d.Status != DeviceStatus.Revoked)
                .ToListAsync(ct))
            .Where(d => Voyager.Shared.VoyagerVersion.IsNewer(release.Version, d.AgentVersion))
            .ToList();

        foreach (var d in outdated)
        {
            d.UpdateRequested = true;
            d.TargetVersion = release.Version;
            d.UpdateOfferedAt = null;
        }
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            orgId, User.GetEmail(), "FleetUpdateQueued", "Organization", orgId.ToString(),
            "Success", HttpContext.GetClientIp(), $"Queued update to v{release.Version} for {outdated.Count} device(s).", ct);

        return Ok(new { queuedCount = outdated.Count, targetVersion = release.Version });
    }

    internal static DeviceDto ToDto(DeviceEntity d, string orgName, string publicKey)
    {
        var tags = JsonSerializer.Deserialize<List<string>>(d.TagsJson) ?? [];
        return new DeviceDto(
            d.Id, d.OrganizationId, orgName, d.Hostname, d.DisplayName,
            d.OsVersion, d.AgentVersion, d.Status, d.PrivateOverlayIp,
            publicKey, d.PublicEndpoint, d.LocalEndpoint, d.NatType,
            d.ConnectionType, d.LatencyMs, d.LastSeen, d.CreatedAt, tags, d.RdpPort ?? 3389);
    }
}
