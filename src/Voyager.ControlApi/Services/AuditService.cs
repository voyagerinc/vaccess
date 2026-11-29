using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class AuditService(VoyagerDbContext db)
{
    public async Task LogAuditAsync(
        Guid organizationId,
        string actorEmail,
        string action,
        string targetType,
        string targetId,
        string outcome,
        string sourceIp,
        string details,
        CancellationToken ct = default)
    {
        db.AuditEvents.Add(new AuditEventEntity
        {
            OrganizationId = organizationId,
            ActorEmail = actorEmail,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Outcome = outcome,
            SourceIp = sourceIp,
            Details = details,
            Timestamp = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
    }

    public async Task LogConnectionAsync(
        Guid organizationId,
        Guid userId,
        string userEmail,
        Guid sourceDeviceId,
        string sourceDeviceName,
        Guid targetDeviceId,
        string targetDeviceName,
        ConnectionType connectionType,
        string result,
        string? failureReason = null,
        CancellationToken ct = default)
    {
        db.ConnectionEvents.Add(new ConnectionEventEntity
        {
            OrganizationId = organizationId,
            UserId = userId,
            UserEmail = userEmail,
            SourceDeviceId = sourceDeviceId,
            SourceDeviceName = sourceDeviceName,
            TargetDeviceId = targetDeviceId,
            TargetDeviceName = targetDeviceName,
            ConnectionType = connectionType,
            Result = result,
            FailureReason = failureReason,
            Timestamp = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
    }
}
