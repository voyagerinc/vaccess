using System.Net.Http.Json;
using System.Text.Json;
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
    AgentReleaseService releaseService,
    AuditService auditService,
    PlatformAdminService platformAdmins,
    IHttpClientFactory httpClientFactory,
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
    public async Task<ActionResult<AgentReleaseDto>> GetAgentManifest(CancellationToken ct)
    {
        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        return Ok(await releaseService.ToDtoAsync(release, baseUrl, ct));
    }

    [HttpPost("agent-release")]
    [Authorize]
    public async Task<ActionResult<AgentReleaseDto>> PublishAgentRelease([FromBody] PublishAgentReleaseRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Version))
            return BadRequest(new { error = "Release version is required (e.g. 1.0.1)." });

        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        release.Version = request.Version.Trim();
        release.ReleaseNotes = string.IsNullOrWhiteSpace(request.ReleaseNotes)
            ? release.ReleaseNotes
            : request.ReleaseNotes.Trim();
        release.AutoUpdateEnabled = request.AutoUpdateEnabled;
        if (!string.IsNullOrWhiteSpace(request.PackageUrl)) release.PackageUrl = request.PackageUrl.Trim();
        if (!string.IsNullOrWhiteSpace(request.DesktopDownloadUrl)) release.DesktopDownloadUrl = request.DesktopDownloadUrl.Trim();
        release.UpdatedAtUtc = DateTimeOffset.UtcNow;
        release.UpdatedByEmail = User.GetEmail();

        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(),
            User.GetEmail(),
            "AgentReleasePublished",
            "AgentRelease",
            release.Version,
            "Success",
            HttpContext.GetClientIp(),
            $"Published client/agent version {release.Version} (AutoUpdate={release.AutoUpdateEnabled}).",
            ct);

        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        return Ok(await releaseService.ToDtoAsync(release, baseUrl, ct));
    }

    [HttpGet("deploy-status")]
    [Authorize]
    public async Task<IActionResult> GetDeployStatus(CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        if (string.IsNullOrWhiteSpace(_options.UpdaterUrl))
        {
            return Ok(new
            {
                available = false,
                status = "Unavailable",
                currentCommit = "local",
                logs = new[] { "Host updater sidecar is available when running via Docker Compose." }
            });
        }

        try
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_options.UpdaterUrl.TrimEnd('/')}/status");
            req.Headers.Add("X-Updater-Secret", _options.RelaySharedSecret);
            using var resp = await client.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            return Content(json, "application/json");
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                available = false,
                status = "Unreachable",
                currentCommit = "unknown",
                logs = new[] { $"Cannot reach updater sidecar: {ex.Message}" }
            });
        }
    }

    [HttpPost("deploy-update")]
    [Authorize]
    public Task<IActionResult> TriggerPullAndRestart(CancellationToken ct)
        => TriggerUpdaterAsync("/pull-and-restart", "SystemPullAndRestart", ct);

    [HttpPost("deploy-restart")]
    [Authorize]
    public Task<IActionResult> TriggerRestartOnly(CancellationToken ct)
        => TriggerUpdaterAsync("/restart", "SystemServicesRestart", ct);

    private async Task<IActionResult> TriggerUpdaterAsync(string endpoint, string auditAction, CancellationToken ct)
    {
        if (User.GetOrgRole() != OrganizationRole.Owner || !await platformAdmins.IsPlatformAdminAsync(User, ct))
            return Forbid();

        if (string.IsNullOrWhiteSpace(_options.UpdaterUrl))
            return BadRequest(new { error = "Host updater sidecar is not configured on this instance." });

        await auditService.LogAuditAsync(
            User.GetOrgId(),
            User.GetEmail(),
            auditAction,
            "System",
            "docker-compose",
            "Triggered",
            HttpContext.GetClientIp(),
            $"Sysadmin triggered {endpoint} from Admin Portal.",
            ct);

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_options.UpdaterUrl.TrimEnd('/')}{endpoint}");
        req.Headers.Add("X-Updater-Secret", _options.RelaySharedSecret);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            return StatusCode((int)resp.StatusCode, JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body).RootElement);
        }

        return Accepted(JsonDocument.Parse(body).RootElement);
    }
}
