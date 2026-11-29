using Microsoft.Extensions.Options;
using Voyager.Relay;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RelayOptions>(builder.Configuration.GetSection("Relay"));
var relayOptions = builder.Configuration.GetSection("Relay").Get<RelayOptions>() ?? new RelayOptions();

builder.Services.AddSingleton<RelaySessionStore>();
builder.Services.AddHttpClient("ControlApi", client =>
{
    client.BaseAddress = new Uri(relayOptions.ControlApiUrl);
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHostedService<UdpRelayService>();
builder.Services.AddHostedService<RelayHeartbeatReporter>();

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

app.MapGet("/health", (RelaySessionStore store) => Results.Ok(new
{
    status = "Healthy",
    activeSessions = store.ActiveSessionCount,
    bytesRelayed = store.TotalBytesRelayed,
    timestampUtc = DateTimeOffset.UtcNow
}));

app.Map("/relay", async (
    HttpContext ctx,
    RelaySessionStore store,
    IOptions<RelayOptions> opts,
    ILoggerFactory loggerFactory) =>
{
    await WebSocketRelayHandler.HandleAsync(ctx, store, opts, loggerFactory.CreateLogger("WebSocketRelay"));
});

app.Run();

public partial class RelayProgram;
