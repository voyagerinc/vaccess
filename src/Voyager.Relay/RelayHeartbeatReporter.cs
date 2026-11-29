using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using Voyager.Shared.Models;

namespace Voyager.Relay;

public sealed class RelayHeartbeatReporter(
    RelaySessionStore store,
    IHttpClientFactory httpClientFactory,
    IOptions<RelayOptions> options,
    ILogger<RelayHeartbeatReporter> logger) : BackgroundService
{
    private readonly RelayOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var client = httpClientFactory.CreateClient("ControlApi");
                var payload = new RelayRegisterRequest(
                    _options.RelayName,
                    _options.PublicUdpEndpoint,
                    _options.PublicWebSocketEndpoint,
                    _options.RelaySharedSecret,
                    store.ActiveSessionCount,
                    store.TotalBytesRelayed);

                using var resp = await client.PostAsJsonAsync("/api/system/relay/heartbeat", payload, stoppingToken);
                if (!resp.IsSuccessStatusCode)
                {
                    logger.LogDebug("Relay heartbeat returned {StatusCode}.", resp.StatusCode);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug("Relay heartbeat to ControlApi pending/unreachable: {Message}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
    }
}
