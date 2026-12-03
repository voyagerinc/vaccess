using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Voyager.Shared.Models;

namespace Voyager.Desktop.Services;

/// <summary>
/// Updates this client app from the license server: downloads the released Voyager.Desktop.exe, checks its SHA-256
/// against the release manifest, then a small script swaps the EXE after the app exits (old one kept as .bak) and
/// starts the new version.
/// </summary>
public static class ClientSelfUpdater
{
    public enum Result { Scheduled, NeedsManualDownload }

    public static async Task<(Result Result, string Message)> PrepareAsync(AgentReleaseDto manifest, IProgress<string>? progress = null)
    {
        var target = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(target).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (Result.NeedsManualDownload, "This copy can't update itself (not running from Voyager.Desktop.exe).");
        if (string.IsNullOrWhiteSpace(manifest.DesktopSha256))
            return (Result.NeedsManualDownload, "The license server did not provide a checksum for the client app.");
        if (!CanWriteTo(Path.GetDirectoryName(target)!))
            return (Result.NeedsManualDownload, "The app's folder is not writable for this user.");

        var dir = Path.Combine(Path.GetTempPath(), "VoyagerUpdate");
        Directory.CreateDirectory(dir);
        var newExe = Path.Combine(dir, $"Voyager.Desktop-{Sanitize(manifest.Version)}.exe");

        progress?.Report($"Downloading v{manifest.Version}...");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        using (var resp = await http.GetAsync(manifest.DesktopDownloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(newExe);
            await resp.Content.CopyToAsync(fs);
        }

        progress?.Report("Checking the download...");
        string hash;
        byte[] head = new byte[2];
        await using (var fs = File.OpenRead(newExe))
        {
            _ = await fs.ReadAsync(head);
            fs.Position = 0;
            hash = Convert.ToHexString(await SHA256.HashDataAsync(fs)).ToLowerInvariant();
        }
        if (!string.Equals(hash, manifest.DesktopSha256.Trim(), StringComparison.OrdinalIgnoreCase) || head[0] != 'M' || head[1] != 'Z')
        {
            File.Delete(newExe);
            throw new InvalidOperationException("The downloaded update failed its checksum check and was deleted. Try again later.");
        }

        var script = Path.Combine(dir, $"apply-{Environment.ProcessId}.cmd");
        var backup = target + ".bak";
        await File.WriteAllTextAsync(script,
            "@echo off\r\n" +
            $"set PID={Environment.ProcessId}\r\n" +
            ":wait\r\n" +
            "tasklist /FI \"PID eq %PID%\" 2>NUL | find \"%PID%\" >NUL && (timeout /t 1 /nobreak >NUL & goto wait)\r\n" +
            $"copy /y \"{target}\" \"{backup}\" >NUL\r\n" +
            $"copy /y \"{newExe}\" \"{target}\" >NUL || copy /y \"{backup}\" \"{target}\" >NUL\r\n" +
            $"start \"\" \"{target}\"\r\n" +
            $"del \"{newExe}\" >NUL 2>&1\r\n" +
            "del \"%~f0\"\r\n");

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        return (Result.Scheduled, $"Updating to v{manifest.Version}. The app restarts in a few seconds.");
    }

    private static bool CanWriteTo(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".voyager-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Sanitize(string raw) => new(raw.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-').ToArray());
}
