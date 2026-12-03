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

    /// <summary>Releases a new version of the VPN server agent and client app to customers. The version must be higher
    /// than the current release and, when packages are built on this server, equal to the built version.</summary>
    [HttpPost("agent-release")]
    [Authorize]
    public async Task<ActionResult<AgentReleaseDto>> PublishAgentRelease([FromBody] PublishAgentReleaseRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();

        var built = releaseService.BuiltVersion;
        var requested = string.IsNullOrWhiteSpace(request.Version) ? built : request.Version;
        if (!Voyager.Shared.VoyagerVersion.IsValid(requested))
            return BadRequest(new { error = "Enter a version like 1.2.0." });
        var version = Voyager.Shared.VoyagerVersion.Normalize(requested);

        var current = await releaseService.GetOrCreateCurrentAsync(ct);
        if (!Voyager.Shared.VoyagerVersion.IsNewer(version, current.Version))
            return BadRequest(new { error = $"v{version} is not newer than the current release v{current.Version}. Versions must go up." });
        if (built is not null && !string.Equals(version, built, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new
            {
                error = $"The software built on this server is v{built}, not v{version}. Raise VoyagerClientVersion in " +
                        "Directory.Build.props, push it to GitHub and run Pull from GitHub & Restart Services first."
            });

        var release = new AgentReleaseEntity
        {
            Version = version,
            MinimumSupportedVersion = current.MinimumSupportedVersion,
            ReleaseNotes = string.IsNullOrWhiteSpace(request.ReleaseNotes) ? $"Voyager v{version}" : request.ReleaseNotes.Trim(),
            AutoUpdateEnabled = request.AutoUpdateEnabled,
            PackageUrl = string.IsNullOrWhiteSpace(request.PackageUrl) ? null : request.PackageUrl.Trim(),
            DesktopDownloadUrl = string.IsNullOrWhiteSpace(request.DesktopDownloadUrl) ? null : request.DesktopDownloadUrl.Trim(),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedByEmail = User.GetEmail()
        };
        db.AgentReleases.Add(release);
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "AgentReleasePublished", "AgentRelease", release.Version,
            "Success", HttpContext.GetClientIp(),
            $"Released server agent / client app v{release.Version} (previous v{current.Version}, auto-update {(release.AutoUpdateEnabled ? "on" : "off")}).", ct);

        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        return Ok(await releaseService.ToDtoAsync(release, baseUrl, ct));
    }

    /// <summary>Turns automatic updates of the current release on or off (and edits its notes) without a new version.</summary>
    [HttpPost("agent-release/settings")]
    [Authorize]
    public async Task<ActionResult<AgentReleaseDto>> UpdateAgentReleaseSettings([FromBody] AgentReleaseSettingsRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        release.AutoUpdateEnabled = request.AutoUpdateEnabled;
        if (!string.IsNullOrWhiteSpace(request.ReleaseNotes)) release.ReleaseNotes = request.ReleaseNotes.Trim();
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "AgentReleaseSettings", "AgentRelease", release.Version,
            "Success", HttpContext.GetClientIp(), $"Auto-update for v{release.Version} turned {(release.AutoUpdateEnabled ? "on" : "off")}.", ct);

        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        return Ok(await releaseService.ToDtoAsync(release, baseUrl, ct));
    }

    [HttpGet("agent-releases")]
    [Authorize]
    public async Task<ActionResult<List<AgentReleaseHistoryDto>>> AgentReleaseHistory(CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        return Ok(await releaseService.HistoryAsync(ct));
    }

    /// <summary>Versions installed on every customer's VPN server agents, against the current release.</summary>
    [HttpGet("fleet-versions")]
    [Authorize]
    public async Task<ActionResult<FleetVersionsDto>> FleetVersions(CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        var rows = await (from d in db.Devices
                          join o in db.Organizations on d.OrganizationId equals o.Id
                          where d.Status != DeviceStatus.Revoked
                          select new { d.OrganizationId, o.Name, d.AgentVersion, d.UpdateRequested }).ToListAsync(ct);

        static Dictionary<string, int> Count(IEnumerable<string> versions) => versions
            .GroupBy(v => string.IsNullOrWhiteSpace(v) ? "unknown" : v)
            .OrderByDescending(g => Voyager.Shared.VoyagerVersion.Parse(g.Key) ?? new Version(0, 0))
            .ToDictionary(g => g.Key, g => g.Count());
        bool Outdated(string v) => Voyager.Shared.VoyagerVersion.IsNewer(release.Version, v);

        var customers = rows.GroupBy(r => new { r.OrganizationId, r.Name })
            .Select(g => new FleetCustomerVersionsDto(g.Key.OrganizationId, g.Key.Name, g.Count(),
                g.Count(r => Outdated(r.AgentVersion)), Count(g.Select(r => r.AgentVersion))))
            .OrderByDescending(c => c.Outdated).ThenBy(c => c.OrganizationName).ToList();

        return Ok(new FleetVersionsDto(release.Version, releaseService.BuiltVersion, release.AutoUpdateEnabled, rows.Count,
            rows.Count(r => Outdated(r.AgentVersion)), rows.Count(r => r.UpdateRequested),
            Count(rows.Select(r => r.AgentVersion)), customers));
    }

    /// <summary>Queues the current release for every outdated server agent - of all customers, or of one customer.</summary>
    [HttpPost("fleet-update")]
    [Authorize]
    public async Task<IActionResult> FleetUpdate([FromBody] FleetUpdateRequest request, CancellationToken ct)
    {
        if (!await platformAdmins.IsPlatformAdminAsync(User, ct)) return Forbid();
        var release = await releaseService.GetOrCreateCurrentAsync(ct);
        var query = db.Devices.Where(d => d.Status != DeviceStatus.Revoked);
        if (request.OrganizationId is Guid orgId) query = query.Where(d => d.OrganizationId == orgId);
        var outdated = (await query.ToListAsync(ct))
            .Where(d => Voyager.Shared.VoyagerVersion.IsNewer(release.Version, d.AgentVersion)).ToList();
        foreach (var d in outdated)
        {
            d.UpdateRequested = true;
            d.TargetVersion = release.Version;
            d.UpdateOfferedAt = null;
        }
        await db.SaveChangesAsync(ct);

        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "FleetUpdateQueued", "AgentRelease", release.Version,
            "Success", HttpContext.GetClientIp(),
            $"Queued v{release.Version} for {outdated.Count} outdated device(s){(request.OrganizationId is null ? " of all customers" : "")}.", ct);
        return Ok(new { queuedCount = outdated.Count, targetVersion = release.Version });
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
