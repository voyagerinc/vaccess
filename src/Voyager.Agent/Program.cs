using Voyager.Agent;
using Voyager.Shared.Models;

// Support CLI enrollment mode before starting background service:
// Voyager.Agent.exe --enroll <TOKEN> --api http://localhost:5100
if (args.Contains("--enroll", StringComparer.OrdinalIgnoreCase))
{
    var builderCli = Host.CreateApplicationBuilder(args);
    builderCli.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
    builderCli.Services.AddSingleton<AgentStateStore>();
    builderCli.Services.AddSingleton<WireGuardTunnelManager>();
    builderCli.Services.AddSingleton<VpnManager>();
    builderCli.Services.AddSingleton<AgentUpdater>();
    builderCli.Services.AddSingleton<AgentWorkerService>();
    using var cliHost = builderCli.Build();

    var tokenIdx = Array.FindIndex(args, a => a.Equals("--enroll", StringComparison.OrdinalIgnoreCase));
    var apiIdx = Array.FindIndex(args, a => a.Equals("--api", StringComparison.OrdinalIgnoreCase));
    var token = tokenIdx >= 0 && tokenIdx + 1 < args.Length ? args[tokenIdx + 1] : "";
    var apiUrl = apiIdx >= 0 && apiIdx + 1 < args.Length ? args[apiIdx + 1] : "https://vaccess.voyager.co.in";

    var worker = cliHost.Services.GetRequiredService<AgentWorkerService>();
    var (ok, msg) = await worker.EnrollAsync(new AgentEnrollCommand(apiUrl, token, Environment.MachineName, ["windows-agent"]), CancellationToken.None);
    Console.WriteLine(msg);
    Environment.ExitCode = ok ? 0 : 1;
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "VoyagerRemoteAgent";
});

builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
builder.Services.AddSingleton<AgentStateStore>();
builder.Services.AddSingleton<WireGuardTunnelManager>();
builder.Services.AddSingleton<VpnManager>();
builder.Services.AddSingleton<AgentUpdater>();
builder.Services.AddSingleton<AgentWorkerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentWorkerService>());
builder.Services.AddHostedService<AgentIpcServer>();

var host = builder.Build();
host.Run();
