using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

/// <summary>
/// Monitors device heartbeats and marks devices Offline when heartbeat timeout (90s) elapses.
/// </summary>
public sealed class DeviceHealthMonitorService(
    IServiceScopeFactory scopeFactory,
    ILogger<DeviceHealthMonitorService> logger) : BackgroundService
{
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<VoyagerDbContext>();

                var cutoff = DateTimeOffset.UtcNow - HeartbeatTimeout;
                var staleDevices = await db.Devices
                    .Where(d => d.Status == DeviceStatus.Online && (d.LastSeen == null || d.LastSeen < cutoff))
                    .ToListAsync(stoppingToken);

                if (staleDevices.Count > 0)
                {
                    foreach (var d in staleDevices)
                    {
                        d.Status = DeviceStatus.Offline;
                        d.ConnectionType = ConnectionType.None;
                    }
                    await db.SaveChangesAsync(stoppingToken);
                    logger.LogInformation("Marked {Count} stale device(s) as Offline.", staleDevices.Count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error in DeviceHealthMonitorService loop.");
            }
        }
    }
}
