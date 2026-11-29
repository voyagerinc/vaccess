using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/downloads")]
public sealed class DownloadsController(IWebHostEnvironment env) : ControllerBase
{
    /// <summary>
    /// Downloads the Target Server / Office PC installer bundle (.zip) containing
    /// Install-VoyagerServer.cmd, Voyager.Agent.exe, and pre-filled enrollment config when token is provided.
    /// </summary>
    [HttpGet("server-setup.zip")]
    [HttpGet("windows-agent.zip")]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadServerSetup([FromQuery] string? token = null, CancellationToken ct = default)
    {
        var baseZipPath = Path.Combine(env.ContentRootPath, "downloads", "VoyagerRemoteAccess-win-x64.zip");
        if (!System.IO.File.Exists(baseZipPath))
        {
            return NotFound(new
            {
                error = "Windows server package is not built in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Replace("\r", "").Replace("\n", "").Trim();

        var ms = new MemoryStream();
        await using (var fs = System.IO.File.OpenRead(baseZipPath))
        {
            await fs.CopyToAsync(ms, ct);
        }

        ms.Position = 0;
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            archive.GetEntry("voyager-install.env")?.Delete();
            var entry = archive.CreateEntry("voyager-install.env", CompressionLevel.Fastest);
            await using var writer = new StreamWriter(entry.Open(), Encoding.ASCII);
            await writer.WriteAsync($"API_URL={baseUrl}\r\nENROLL_TOKEN={cleanToken}\r\n");
        }

        ms.Position = 0;
        return File(ms, "application/zip", "VoyagerServerSetup.zip");
    }

    /// <summary>
    /// Direct download of the standalone Windows Laptop / Remote Client executable.
    /// </summary>
    [HttpGet("Voyager.Desktop.exe")]
    [AllowAnonymous]
    public IActionResult DownloadDesktopExe()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "Voyager.Desktop.exe");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Voyager.Desktop.exe is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        return PhysicalFile(path, "application/octet-stream", "Voyager.Desktop.exe");
    }

    /// <summary>
    /// Zip download of the Remote Laptop / Client software.
    /// </summary>
    [HttpGet("remote-client.zip")]
    [HttpGet("windows-desktop.zip")]
    [AllowAnonymous]
    public IActionResult DownloadDesktopClient()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerDesktop-win-x64.zip");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Desktop client zip is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api)."
            });
        }

        return PhysicalFile(path, "application/zip", "VoyagerRemoteClient.zip");
    }

    /// <summary>
    /// PowerShell bootstrap script for automated / unattended enrollment.
    /// </summary>
    [HttpGet("install.ps1")]
    [AllowAnonymous]
    public ContentResult GetBootstrapInstallScript([FromQuery] string? token = null)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Trim();

        var script = $$"""
$ErrorActionPreference = 'Stop'
$ApiUrl = '{{baseUrl}}'
$EnrollToken = '{{cleanToken}}'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Please run this command in an elevated Administrator PowerShell prompt."
}

if ([string]::IsNullOrWhiteSpace($EnrollToken)) {
    $EnrollToken = Read-Host 'Enter your Voyager Enrollment Token'
}

$agentExe = Join-Path "$env:ProgramFiles\VoyagerRemoteAccess\agent" 'Voyager.Agent.exe'
if (-not (Test-Path $agentExe)) {
    $stageDir = Join-Path $env:TEMP ("voyager-setup-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $zipPath = Join-Path $stageDir 'VoyagerServerSetup.zip'

    Invoke-WebRequest -Uri "$ApiUrl/api/downloads/server-setup.zip?token=$([uri]::EscapeDataString($EnrollToken))" -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $stageDir -Force

    $installerScript = Join-Path $stageDir 'installer\Install-VoyagerAgent.ps1'
    & $installerScript -SourcePublishDir (Join-Path $stageDir 'publish') -ControlApiUrl $ApiUrl -EnrollmentToken $EnrollToken
    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
}
else {
    & $agentExe --enroll $EnrollToken --api $ApiUrl
    Restart-Service -Name 'VoyagerRemoteAgent' -ErrorAction SilentlyContinue
}
""";

        return Content(script, "text/plain; charset=utf-8");
    }
}
