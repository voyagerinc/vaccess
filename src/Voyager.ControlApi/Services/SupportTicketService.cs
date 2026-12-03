using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Support tickets raised by customers (from the RDP Server Manager on their server, or from the portal)
/// and answered by Voyager. A Voyager reply may carry one suggested fix from <see cref="SupportActions"/>,
/// which the customer's administrator runs on the server with one click.
/// </summary>
public sealed class SupportTicketService(VoyagerDbContext db)
{
    public const int MaxDiagnosticsChars = 512 * 1024;
    public const int MaxMessageChars = 8000;
    public const int MaxSubjectChars = 200;

    public static string Clip(string? value, int max)
    {
        var v = (value ?? string.Empty).Trim();
        return v.Length <= max ? v : v[..max];
    }

    public async Task<SupportTicketEntity> CreateAsync(
        Guid organizationId,
        Guid? activationId,
        string hostname,
        string createdByEmail,
        string author,
        string subject,
        string message,
        string? diagnostics,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var ticket = new SupportTicketEntity
        {
            OrganizationId = organizationId,
            ActivationId = activationId,
            Hostname = Clip(hostname, 128),
            Subject = Clip(subject, MaxSubjectChars),
            Status = SupportTicketStatus.Open,
            CreatedByEmail = Clip(createdByEmail, 256),
            Diagnostics = Clip(diagnostics, MaxDiagnosticsChars),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SupportTickets.Add(ticket);
        db.SupportMessages.Add(new SupportMessageEntity
        {
            TicketId = ticket.Id,
            Author = Clip(author, 256),
            FromVendor = false,
            Body = Clip(message, MaxMessageChars),
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        return ticket;
    }

    public async Task AddMessageAsync(
        SupportTicketEntity ticket,
        string author,
        bool fromVendor,
        string body,
        string? action,
        string? diagnostics,
        bool close,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        db.SupportMessages.Add(new SupportMessageEntity
        {
            TicketId = ticket.Id,
            Author = Clip(author, 256),
            FromVendor = fromVendor,
            Body = Clip(body, MaxMessageChars),
            Action = string.IsNullOrWhiteSpace(action) ? null : action,
            CreatedAt = now
        });
        if (!string.IsNullOrWhiteSpace(diagnostics))
            ticket.Diagnostics = Clip(diagnostics, MaxDiagnosticsChars);
        ticket.Status = close
            ? SupportTicketStatus.Closed
            : fromVendor ? SupportTicketStatus.Answered : SupportTicketStatus.Open;
        ticket.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public Task<SupportTicketEntity?> FindAsync(Guid ticketId, CancellationToken ct = default)
        => db.SupportTickets.FirstOrDefaultAsync(t => t.Id == ticketId, ct);

    /// <summary>Tickets with their messages, newest activity first; all organizations when <paramref name="organizationId"/> is null.</summary>
    public async Task<List<SupportTicketDto>> ListAsync(Guid? organizationId, CancellationToken ct = default)
    {
        var query = db.SupportTickets.AsQueryable();
        if (organizationId is Guid orgId) query = query.Where(t => t.OrganizationId == orgId);
        var tickets = (await query.ToListAsync(ct)).OrderByDescending(t => t.UpdatedAt).Take(500).ToList();
        if (tickets.Count == 0) return [];

        var ids = tickets.Select(t => t.Id).ToList();
        var orgIds = tickets.Select(t => t.OrganizationId).Distinct().ToList();
        var messages = (await db.SupportMessages.Where(m => ids.Contains(m.TicketId)).ToListAsync(ct))
            .GroupBy(m => m.TicketId)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAt).ToList());
        var orgNames = await db.Organizations.Where(o => orgIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name, ct);

        return tickets.Select(t => new SupportTicketDto(
            t.Id,
            t.OrganizationId,
            orgNames.GetValueOrDefault(t.OrganizationId, "-"),
            t.Hostname,
            t.Subject,
            t.Status,
            t.CreatedByEmail,
            t.CreatedAt,
            t.UpdatedAt,
            t.Diagnostics.Length > 0,
            (messages.GetValueOrDefault(t.Id) ?? [])
                .Select(m => new SupportMessageDto(m.Id, m.Author, m.FromVendor, m.Body, m.Action, m.CreatedAt))
                .ToList()))
            .ToList();
    }
}
