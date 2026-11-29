using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/downloads")]
public sealed class DownloadsController(IWebHostEnvironment env) : ControllerBase
{
    [HttpGet("windows-agent.zip")]
    [AllowAnonymous]
    public IActionResult DownloadWindowsBundle()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerRemoteAccess-win-x64.zip");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Windows bundle is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api) or run 'dotnet publish' locally."
            });
        }

        return PhysicalFile(path, "application/zip", "VoyagerRemoteAccess-win-x64.zip");
    }

    [HttpGet("windows-desktop.zip")]
    [AllowAnonymous]
    public IActionResult DownloadDesktopClient()
    {
        var path = Path.Combine(env.ContentRootPath, "downloads", "VoyagerDesktop-win-x64.zip");
        if (!System.IO.File.Exists(path))
        {
            return NotFound(new
            {
                error = "Desktop client zip is not packaged in this local dev instance. Deploy via Docker (deploy/Dockerfile.api) or run 'dotnet publish' locally."
            });
        }

        return PhysicalFile(path, "application/zip", "VoyagerDesktop-win-x64.zip");
    }

    /// <summary>
    /// Returns a self-installing PowerShell script that downloads the Windows bundle from this
    /// Cloud Server if Voyager.Agent is not yet installed, configures the Windows Service, and enrolls.
    /// </summary>
    [HttpGet("install.ps1")]
    [AllowAnonymous]
    public ContentResult GetBootstrapInstallScript([FromQuery] string? token = null)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Trim();

        var script = $$"""
# Voyager Remote Access — One-Command Windows Server/Desktop Installer
# Run in elevated Administrator PowerShell:
#   irm "{{baseUrl}}/api/downloads/install.ps1?token={{cleanToken}}" | iex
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

Write-Host '=== Voyager Remote Access Windows Installer ===' -ForegroundColor Cyan
Write-Host "Cloud Control Plane : $ApiUrl"

$agentExe = Join-Path "$env:ProgramFiles\VoyagerRemoteAccess\agent" 'Voyager.Agent.exe'
if (-not (Test-Path $agentExe)) {
    $stageDir = Join-Path $env:TEMP ("voyager-setup-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $zipPath = Join-Path $stageDir 'VoyagerRemoteAccess-win-x64.zip'

    Write-Host 'Downloading Voyager Windows Agent & Desktop package...' -ForegroundColor Yellow
    Invoke-WebRequest -Uri "$ApiUrl/api/downloads/windows-agent.zip" -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $stageDir -Force

    $installerScript = Join-Path $stageDir 'installer\Install-VoyagerAgent.ps1'
    & $installerScript -SourcePublishDir (Join-Path $stageDir 'publish') -ControlApiUrl $ApiUrl -EnrollmentToken $EnrollToken
    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
}
else {
    Write-Host 'Existing Voyager Agent detected; enrolling with new token...' -ForegroundColor Yellow
    & $agentExe --enroll $EnrollToken --api $ApiUrl
    Restart-Service -Name 'VoyagerRemoteAgent' -ErrorAction SilentlyContinue
}

Write-Host 'Voyager Agent is installed, enrolled, and running.' -ForegroundColor Green
""";

        return Content(script, "text/plain; charset=utf-8");
    }
}
