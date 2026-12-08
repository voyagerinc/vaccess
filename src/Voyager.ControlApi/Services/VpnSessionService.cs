using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// VPN tunnels from a signed-in user's laptop to an office device (the gateway).
///
/// The laptop gets an address in 100.96.{org}.0/24 and a WireGuard peer for the gateway; the gateway learns
/// the laptop's key and address on its next heartbeat (every 5 seconds). Both ends meet in a relay room whose
/// id is the session id, authorised by a token signed for exactly that session and pair. Sessions last
/// <see cref="Lifetime"/> and the laptop app renews them; an expired session drops off the gateway and the relay.
/// </summary>
public sealed class VpnSessionService(
    VoyagerDbContext db,
    AccessEvaluationService accessEvaluator,
    LicenseService licenseService,
    IOptions<VoyagerOptions> options)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const int FirstClientHost = 2, LastClientHost = 254;
    private readonly VoyagerOptions _options = options.Value;

    public static string ClientSubnet(OrganizationEntity org) => $"100.96.{org.SubnetThirdOctet}.0/24";

    public static bool IsValidPublicKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        try { return Convert.FromBase64String(key.Trim()).Length == 32; }
        catch (FormatException) { return false; }
    }

    public sealed record CreateResult(VpnSessionResponse? Session, string? Error, int StatusCode);

    public async Task<CreateResult> CreateAsync(Guid orgId, Guid userId, string userEmail, OrganizationRole role,
        VpnSessionRequest request, CancellationToken ct)
    {
        if (!IsValidPublicKey(request.ClientPublicKey))
            return new(null, "The VPN key from this PC is not valid. Restart the Voyager agent and try again.", 400);

        var gateway = await db.Devices.FirstOrDefaultAsync(d => d.Id == request.GatewayDeviceId && d.OrganizationId == orgId, ct);
        if (gateway is null) return new(null, "Office device not found in this organization.", 404);

        var (licenseOk, licenseReason) = await licenseService.CanEstablishConnectionAsync(orgId, ct);
        if (!licenseOk) return new(null, licenseReason, 403);

        var (allowed, reason) = await accessEvaluator.EvaluateRdpAccessAsync(orgId, userId, role, gateway, ct);
        if (!allowed) return new(null, reason, 403);

        var gatewayKey = await db.DeviceIdentities.Where(i => i.DeviceId == gateway.Id).Select(i => i.WireGuardPublicKey).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(gatewayKey)) return new(null, "The office device has no VPN key yet. Update its Voyager agent.", 409);

        var org = await db.Organizations.FirstAsync(o => o.Id == orgId, ct);
        var now = DateTimeOffset.UtcNow;
        var clientKey = request.ClientPublicKey.Trim();

        // The same laptop reconnecting replaces its previous session and keeps its address.
        var previous = await db.VpnSessions
            .Where(v => v.OrganizationId == orgId && v.ClientPublicKey == clientKey && !v.Revoked && v.ExpiresAt > now)
            .ToListAsync(ct);
        var address = previous.Select(p => p.ClientAddress).FirstOrDefault();
        foreach (var p in previous) p.Revoked = true;

        if (address is null)
        {
            var used = (await db.VpnSessions
                    .Where(v => v.OrganizationId == orgId && !v.Revoked && v.ExpiresAt > now)
                    .Select(v => v.ClientAddress)
                    .ToListAsync(ct))
                .ToHashSet();
            var prefix = $"100.96.{org.SubnetThirdOctet}.";
            for (var host = FirstClientHost; host <= LastClientHost && address is null; host++)
            {
                if (!used.Contains(prefix + host)) address = prefix + host;
            }
            if (address is null) return new(null, "All VPN addresses of this organization are in use. Try again later.", 409);
        }

        var session = new VpnSessionEntity
        {
            Id = Guid.NewGuid(),
            OrganizationId = orgId,
            UserId = userId,
            UserEmail = userEmail,
            GatewayDeviceId = gateway.Id,
            ClientPeerId = Guid.NewGuid(),
            ClientPublicKey = clientKey,
            ClientName = Clip(request.ClientName, 80) ?? "Laptop",
            ClientAddress = address,
            CreatedAt = now,
            ExpiresAt = now.Add(Lifetime)
        };
        db.VpnSessions.Add(session);
        await db.SaveChangesAsync(ct);

        return new(await ToResponseAsync(session, gateway, gatewayKey, ct), null, 200);
    }

    public async Task<VpnSessionResponse?> RenewAsync(Guid sessionId, Guid orgId, Guid userId, OrganizationRole role, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var session = await db.VpnSessions.FirstOrDefaultAsync(v => v.Id == sessionId && v.OrganizationId == orgId && v.UserId == userId, ct);
        if (session is null || session.Revoked || session.ExpiresAt <= now) return null;

        var gateway = await db.Devices.FirstOrDefaultAsync(d => d.Id == session.GatewayDeviceId, ct);
        if (gateway is null) return null;
        // Access is checked again on every renewal, so removing a user's policy ends their VPN within minutes.
        var (licenseOk, _) = await licenseService.CanEstablishConnectionAsync(orgId, ct);
        var (allowed, _) = await accessEvaluator.EvaluateRdpAccessAsync(orgId, userId, role, gateway, ct);
        if (!licenseOk || !allowed)
        {
            session.Revoked = true;
            await db.SaveChangesAsync(ct);
            return null;
        }

        session.ExpiresAt = now.Add(Lifetime);
        await db.SaveChangesAsync(ct);
        var gatewayKey = await db.DeviceIdentities.Where(i => i.DeviceId == gateway.Id).Select(i => i.WireGuardPublicKey).FirstAsync(ct);
        return await ToResponseAsync(session, gateway, gatewayKey, ct);
    }

    public async Task<bool> EndAsync(Guid sessionId, Guid orgId, Guid? userId, CancellationToken ct)
    {
        var session = await db.VpnSessions.FirstOrDefaultAsync(v => v.Id == sessionId && v.OrganizationId == orgId
                                                                    && (userId == null || v.UserId == userId), ct);
        if (session is null || session.Revoked) return false;
        session.Revoked = true;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<List<VpnSessionDto>> ListActiveAsync(Guid orgId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await (from v in db.VpnSessions
                          join d in db.Devices on v.GatewayDeviceId equals d.Id
                          where v.OrganizationId == orgId && !v.Revoked && v.ExpiresAt > now
                          select new { v, d.Hostname })
            .ToListAsync(ct);
        return rows.OrderByDescending(r => r.v.CreatedAt)
            .Select(r => new VpnSessionDto(r.v.Id, r.v.UserEmail, r.v.ClientName, r.v.ClientAddress, r.v.GatewayDeviceId,
                r.Hostname, r.v.CreatedAt, r.v.ExpiresAt))
            .ToList();
    }

    /// <summary>Laptops currently allowed to connect to this gateway (sent on its heartbeat).</summary>
    public async Task<List<VpnClientPeerDto>> ListForGatewayAsync(DeviceEntity gateway, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = await db.VpnSessions
            .Where(v => v.GatewayDeviceId == gateway.Id && !v.Revoked && v.ExpiresAt > now)
            .ToListAsync(ct);
        if (sessions.Count == 0) return [];
        var relayEndpoint = await RelayEndpointAsync(ct);
        return sessions.Select(s => new VpnClientPeerDto(
                s.Id, s.ClientPeerId, s.ClientPublicKey, s.ClientAddress, s.UserEmail, relayEndpoint, Token(s), s.ExpiresAt))
            .ToList();
    }

    private async Task<VpnSessionResponse> ToResponseAsync(VpnSessionEntity s, DeviceEntity gateway, string gatewayKey, CancellationToken ct)
        => new(
            s.Id,
            s.ClientPeerId,
            s.ClientAddress,
            gateway.Id,
            gateway.Hostname,
            gateway.DisplayName,
            gateway.PrivateOverlayIp,
            gatewayKey,
            gateway.RdpPort ?? 3389,
            [$"{gateway.PrivateOverlayIp}/32"],
            await RelayEndpointAsync(ct),
            Token(s),
            s.ExpiresAt);

    /// <summary>One token per session, valid until the session expires, naming exactly the gateway and the laptop.</summary>
    private string Token(VpnSessionEntity s) => RelayTokenHelper.SignToken(
        new RelayTokenPayload(s.Id, s.OrganizationId, s.GatewayDeviceId, s.ClientPeerId, s.ExpiresAt.ToUnixTimeSeconds()),
        _options.RelaySharedSecret);

    private async Task<string> RelayEndpointAsync(CancellationToken ct)
    {
        var relay = await db.RelayNodes.OrderBy(r => r.ActiveSessions).Select(r => r.Endpoint).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(relay) ? _options.DefaultRelayEndpoint : relay;
    }

    private static string? Clip(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length <= max ? s : s[..max];
    }
}
