using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Voyager.ControlApi.Services;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Controllers;

/// <summary>
/// Portal side of support tickets. Voyager (platform admins) sees and answers every company's tickets and may
/// attach a suggested fix; a company administrator sees, opens and answers only their own company's tickets.
/// </summary>
[ApiController]
[Authorize]
[Route("api/support")]
public sealed class SupportController(
    SupportTicketService tickets,
    PlatformAdminService platformAdmins,
    AuditService auditService) : ControllerBase
{
    [HttpGet("tickets")]
    public async Task<ActionResult<List<SupportTicketDto>>> List(CancellationToken ct)
    {
        if (await platformAdmins.IsPlatformAdminAsync(User, ct)) return Ok(await tickets.ListAsync(null, ct));
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        return Ok(await tickets.ListAsync(User.GetOrgId(), ct));
    }

    [HttpPost("tickets")]
    public async Task<ActionResult<SupportTicketDto>> Create([FromBody] SupportTicketCreateRequest request, CancellationToken ct)
    {
        if (!User.GetOrgRole().IsAdminOrOwner()) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Subject) || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { error = "Subject and message are required." });

        var ticket = await tickets.CreateAsync(
            User.GetOrgId(), null, "Portal", User.GetEmail(), User.GetEmail(), request.Subject, request.Message, null, ct);
        await auditService.LogAuditAsync(
            User.GetOrgId(), User.GetEmail(), "SupportTicketOpened", "SupportTicket", ticket.Id.ToString(),
            "Success", HttpContext.GetClientIp(), $"Opened support ticket '{ticket.Subject}'.", ct);
        return Ok((await tickets.ListAsync(User.GetOrgId(), ct)).First(t => t.Id == ticket.Id));
    }

    [HttpGet("tickets/{ticketId:guid}/diagnostics")]
    public async Task<IActionResult> Diagnostics(Guid ticketId, CancellationToken ct)
    {
        var (ticket, _, error) = await AuthorizeAsync(ticketId, ct);
        if (error is not null) return error;
        return File(System.Text.Encoding.UTF8.GetBytes(ticket!.Diagnostics), "text/plain; charset=utf-8",
            $"diagnostics-{ticket.Hostname}-{ticket.CreatedAt:yyyyMMdd-HHmm}.txt");
    }

    [HttpPost("tickets/{ticketId:guid}/reply")]
    public async Task<IActionResult> Reply(Guid ticketId, [FromBody] SupportReplyRequest request, CancellationToken ct)
    {
        var (ticket, isVendor, error) = await AuthorizeAsync(ticketId, ct);
        if (error is not null) return error;
        if (string.IsNullOrWhiteSpace(request.Message) && !request.Close)
            return BadRequest(new { error = "Write a message." });
        if (!string.IsNullOrWhiteSpace(request.Action))
        {
            if (!isVendor) return BadRequest(new { error = "Only Voyager support can attach a suggested fix." });
            if (!SupportActions.All.Contains(request.Action))
                return BadRequest(new { error = $"Unknown fix '{request.Action}'." });
        }

        var author = isVendor ? $"Voyager Support ({User.GetEmail()})" : User.GetEmail();
        var body = string.IsNullOrWhiteSpace(request.Message) ? "Ticket closed." : request.Message;
        await tickets.AddMessageAsync(ticket!, author, isVendor, body, request.Action, null, request.Close, ct);
        await auditService.LogAuditAsync(
            ticket!.OrganizationId, User.GetEmail(), "SupportTicketReplied", "SupportTicket", ticket.Id.ToString(),
            "Success", HttpContext.GetClientIp(),
            $"Replied to '{ticket.Subject}'{(request.Action is null ? "" : $" with fix '{request.Action}'")}{(request.Close ? " and closed it" : "")}.", ct);
        return NoContent();
    }

    [HttpPost("tickets/{ticketId:guid}/status")]
    public async Task<IActionResult> SetStatus(Guid ticketId, [FromBody] SupportStatusRequest request, CancellationToken ct)
    {
        var (ticket, isVendor, error) = await AuthorizeAsync(ticketId, ct);
        if (error is not null) return error;
        if (request.Status is not (SupportTicketStatus.Open or SupportTicketStatus.Closed))
            return BadRequest(new { error = "Status must be Open or Closed." });

        var verb = request.Status == SupportTicketStatus.Closed ? "Ticket closed." : "Ticket reopened.";
        await tickets.AddMessageAsync(ticket!, isVendor ? $"Voyager Support ({User.GetEmail()})" : User.GetEmail(), isVendor, verb,
            null, null, request.Status == SupportTicketStatus.Closed, ct);
        return NoContent();
    }

    private async Task<(Data.SupportTicketEntity? Ticket, bool IsVendor, IActionResult? Error)> AuthorizeAsync(Guid ticketId, CancellationToken ct)
    {
        var ticket = await tickets.FindAsync(ticketId, ct);
        if (ticket is null) return (null, false, NotFound());
        var isVendor = await platformAdmins.IsPlatformAdminAsync(User, ct);
        if (isVendor) return (ticket, true, null);
        if (!User.GetOrgRole().IsAdminOrOwner() || ticket.OrganizationId != User.GetOrgId()) return (null, false, NotFound());
        return (ticket, false, null);
    }
}
