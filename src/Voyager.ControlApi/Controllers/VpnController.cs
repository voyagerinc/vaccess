using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

/// <summary>VPN tunnels from users' laptops to office devices.</summary>
[ApiController]
[Route("api/vpn")]
[Authorize]
public sealed class VpnController(VpnSessionService vpn, AuditService auditService) : ControllerBase
{
    /// <summary>Start (or restart) this laptop's VPN to an office device.</summary>
    [HttpPost("sessions")]
    public async Task<ActionResult<VpnSessionResponse>> Create([FromBody] VpnSessionRequest request, CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var email = User.GetEmail();
        var result = await vpn.CreateAsync(orgId, User.GetUserId(), email, User.GetOrgRole(), request, ct);
        if (result.Session is null)
        {
            await auditService.LogAuditAsync(orgId, email, "VpnConnectDenied", "Device", request.GatewayDeviceId.ToString(),
                "Denied", HttpContext.GetClientIp(), result.Error ?? "Denied", ct);
            return StatusCode(result.StatusCode, new { error = result.Error });
        }

        var s = result.Session;
        await auditService.LogAuditAsync(orgId, email, "VpnConnected", "Device", s.GatewayDeviceId.ToString(),
            "Success", HttpContext.GetClientIp(), $"VPN from '{request.ClientName}' ({s.ClientAddress}) to '{s.GatewayHostname}'.", ct);
        return Ok(s);
    }

    /// <summary>Keep the VPN alive (the app calls this every few minutes). 410 = ended or no longer allowed.</summary>
    [HttpPost("sessions/{sessionId:guid}/renew")]
    public async Task<ActionResult<VpnSessionResponse>> Renew(Guid sessionId, CancellationToken ct)
    {
        var renewed = await vpn.RenewAsync(sessionId, User.GetOrgId(), User.GetUserId(), User.GetOrgRole(), ct);
        return renewed is null
            ? StatusCode(StatusCodes.Status410Gone, new { error = "This VPN session has ended or is no longer allowed." })
            : Ok(renewed);
    }

    /// <summary>Disconnect. Users end their own sessions; admins can end anyone's.</summary>
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> End(Guid sessionId, CancellationToken ct)
    {
        var orgId = User.GetOrgId();
        var isAdmin = User.GetOrgRole().IsAdminOrOwner();
        var ended = await vpn.EndAsync(sessionId, orgId, isAdmin ? null : User.GetUserId(), ct);
        if (!ended) return NotFound();
        await auditService.LogAuditAsync(orgId, User.GetEmail(), "VpnDisconnected", "VpnSession", sessionId.ToString(),
            "Success", HttpContext.GetClientIp(), "VPN session ended.", ct);
        return NoContent();
    }

    /// <summary>Who is connected by VPN right now (admins).</summary>
    [HttpGet("sessions")]
    public async Task<ActionResult<List<VpnSessionDto>>> List(CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        return Ok(await vpn.ListActiveAsync(User.GetOrgId(), ct));
    }
}
