using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.ServiceProcess;
using Voyager.Shared.Models;

namespace Voyager.Agent;

/// <summary>
/// Downloads, SHA-256 verifies, stages, and applies Voyager Windows Agent & Desktop updates
/// with automatic backup and rollback if the upgraded Windows Service fails to start.
/// </summary>
public sealed class AgentUpdater(
    AgentStateStore stateStore,
    HttpClient httpClient,
    ILogger<AgentUpdater> logger)
{
    private int _updating;

    public async Task TryApplyUpdateAsync(AgentUpdateInstruction update, string currentVersion, CancellationToken ct)
    {
        if (!Voyager.Shared.VoyagerVersion.IsNewer(update.Version, currentVersion))
            return; // never reinstall the same version or downgrade

        if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
            return;

        try
        {
            var updatesRoot = Path.Combine(stateStore.StateDirectory, "updates");
            Directory.CreateDirectory(updatesRoot);

            var zipPath = Path.Combine(updatesRoot, $"voyager-update-{SanitizeFileSegment(update.Version)}.zip");
            var stageDir = Path.Combine(updatesRoot, $"stage-{SanitizeFileSegment(update.Version)}");

            logger.LogInformation("Downloading Voyager Agent update v{Version} from {Url}...", update.Version, update.PackageUrl);
            using (var resp = await httpClient.GetAsync(update.PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zipPath);
                await resp.Content.CopyToAsync(fs, ct);
            }

            if (!string.IsNullOrWhiteSpace(update.Sha256))
            {
                await using var verifyStream = File.OpenRead(zipPath);
                var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct)).ToLowerInvariant();
                if (!string.Equals(actualHash, update.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogError("Update v{Version} aborted: SHA-256 mismatch (expected {Expected}, got {Actual}).",
                        update.Version, update.Sha256, actualHash);
                    File.Delete(zipPath);
                    return;
                }
            }

            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);

            var stagedAgentExe = Path.Combine(stageDir, "publish", "agent", "Voyager.Agent.exe");
            if (!File.Exists(stagedAgentExe))
            {
                logger.LogWarning("Staged package does not contain publish/agent/Voyager.Agent.exe; skipping apply.");
                return;
            }

            if (!OperatingSystem.IsWindows() || !IsWindowsServiceInstalled("VoyagerRemoteAgent"))
            {
                logger.LogInformation("Update v{Version} verified and staged at {StageDir}. Install VoyagerRemoteAgent service to apply automatically.",
                    update.Version, stageDir);
                return;
            }

            var installDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            var scriptPath = Path.Combine(updatesRoot, "apply-update.ps1");
            var script = $$"""
$ErrorActionPreference = 'Stop'
$ServiceName = 'VoyagerRemoteAgent'
$StageDir = '{{stageDir}}'
$InstallDir = '{{installDir}}'
$BackupDir = "$InstallDir.bak"

function Get-VoyagerProcesses([string]$Dir) {
    $prefix = (Join-Path $Dir '').ToLowerInvariant()
    @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant().StartsWith($prefix) })
}

Start-Sleep -Seconds 2
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
# Make sure no agent process is left holding its files.
Get-VoyagerProcesses "$InstallDirgent" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

if (Test-Path $BackupDir) { Remove-Item $BackupDir -Recurse -Force }
if (Test-Path $InstallDir) { Copy-Item $InstallDir $BackupDir -Recurse -Force }

try {
    New-Item -ItemType Directory -Force -Path "$InstallDir\agent" | Out-Null
    Copy-Item "$StageDir\publish\agent\*" "$InstallDir\agent\" -Recurse -Force
    # Don't close a user's open client app in the background: if it is running, leave its files for now.
    # The client app offers its own update.
    if ((Test-Path "$StageDir\publish\desktop") -and (Get-VoyagerProcesses "$InstallDir\desktop").Count -eq 0) {
        New-Item -ItemType Directory -Force -Path "$InstallDir\desktop" | Out-Null
        Copy-Item "$StageDir\publish\desktop\*" "$InstallDir\desktop\" -Recurse -Force
    }
    Start-Service -Name $ServiceName
    Start-Sleep -Seconds 5
    $svc = Get-Service -Name $ServiceName
    if ($svc.Status -ne 'Running') { throw "Service status is $($svc.Status)" }
}
catch {
    if (Test-Path $BackupDir) {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Get-VoyagerProcesses "$InstallDirgent" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        # Copy the backup over the install folder (a locked client file must not stop the agent from being restored).
        Copy-Item "$BackupDirgent\*" "$InstallDirgent\" -Recurse -Force -ErrorAction SilentlyContinue
        if ((Get-VoyagerProcesses "$InstallDir\desktop").Count -eq 0 -and (Test-Path "$BackupDir\desktop")) {
            Copy-Item "$BackupDir\desktop\*" "$InstallDir\desktop\" -Recurse -Force -ErrorAction SilentlyContinue
        }
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    }
}
""";
            await File.WriteAllTextAsync(scriptPath, script, ct);

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            logger.LogInformation("Launched detached self-update helper for v{Version} with rollback protection.", update.Version);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Agent self-update to v{Version} failed.", update.Version);
        }
        finally
        {
            Interlocked.Exchange(ref _updating, 0);
        }
    }

    private static bool IsWindowsServiceInstalled(string name)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var sc = new ServiceController(name);
            _ = sc.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeFileSegment(string raw)
        => new(raw.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_').ToArray());
}
