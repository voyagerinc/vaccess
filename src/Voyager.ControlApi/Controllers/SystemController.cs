using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/system")]
public sealed class SystemController(
    VoyagerDbContext db,
    SystemHealthService healthService,
    IOptions<VoyagerOptions> options) : ControllerBase
{
    private readonly VoyagerOptions _options = options.Value;

    [HttpGet("status")]
    [Authorize]
    public async Task<ActionResult<SystemHealthDto>> GetStatus(CancellationToken ct)
        => Ok(await healthService.BuildHealthAsync(ct));

    [HttpGet("/health")]
    [AllowAnonymous]
    public async Task<IActionResult> HealthCheck(CancellationToken ct)
    {
        var canConnect = await db.Database.CanConnectAsync(ct);
        return canConnect
            ? Ok(new { status = "Healthy", version = "1.0.0", timestampUtc = DateTimeOffset.UtcNow })
            : StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "Unhealthy" });
    }

    [HttpPost("relay/heartbeat")]
    [AllowAnonymous]
    public async Task<IActionResult> RelayHeartbeat([FromBody] RelayRegisterRequest request, CancellationToken ct)
    {
        if (!SecurityHelpers.ConstantTimeEqualsHex(
            SecurityHelpers.Sha256Hex(request.SharedSecret ?? ""),
            SecurityHelpers.Sha256Hex(_options.RelaySharedSecret)))
        {
            return Unauthorized(new { error = "Invalid relay shared secret." });
        }

        var relay = await db.RelayNodes.FirstOrDefaultAsync(r => r.Name == request.Name, ct);
        if (relay is null)
        {
            relay = new RelayNodeEntity { Name = request.Name };
            db.RelayNodes.Add(relay);
        }

        relay.Endpoint = request.Endpoint;
        relay.WebSocketEndpoint = request.WebSocketEndpoint;
        relay.ActiveSessions = request.ActiveSessions;
        relay.BytesRelayed = request.BytesRelayed;
        relay.LastHeartbeatUtc = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        return Ok(new { accepted = true });
    }

    [HttpGet("agent-manifest")]
    [AllowAnonymous]
    public IActionResult GetAgentManifest()
    {
        return Ok(new
        {
            latestVersion = _options.LatestAgentVersion,
            minimumSupportedVersion = "1.0.0",
            releaseNotes = "Voyager Remote Access Windows Agent v1.0.0 (WireGuardNT + Relay fallback + Auto-Update)",
            rollbackSupported = true
        });
    }
}
