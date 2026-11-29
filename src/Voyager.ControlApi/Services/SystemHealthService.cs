using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class SystemHealthService(VoyagerDbContext db)
{
    public async Task<SystemHealthDto> BuildHealthAsync(CancellationToken ct = default)
    {
        bool dbHealthy = await db.Database.CanConnectAsync(ct);
        string dbProvider = db.Database.ProviderName ?? "Unknown";

        int totalOrgs = await db.Organizations.CountAsync(ct);
        int totalDevices = await db.Devices.CountAsync(ct);
        int onlineDevices = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Online, ct);
        int pendingDevices = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Pending, ct);

        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-2);
        var relays = await db.RelayNodes
            .OrderBy(r => r.Name)
            .Select(r => new RelayStatusDto(
                r.Name,
                r.Endpoint,
                r.WebSocketEndpoint,
                r.LastHeartbeatUtc >= cutoff,
                r.ActiveSessions,
                r.BytesRelayed,
                r.LastHeartbeatUtc))
            .ToListAsync(ct);

        var versionDist = await db.Devices
            .GroupBy(d => d.AgentVersion)
            .Select(g => new { Version = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Version, x => x.Count, ct);

        return new SystemHealthDto(
            dbHealthy ? "Healthy" : "Degraded",
            "1.0.0",
            dbProvider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) ? "PostgreSQL" : "SQLite",
            dbHealthy,
            totalOrgs,
            totalDevices,
            onlineDevices,
            pendingDevices,
            relays,
            versionDist,
            DateTimeOffset.UtcNow
        );
    }
}
