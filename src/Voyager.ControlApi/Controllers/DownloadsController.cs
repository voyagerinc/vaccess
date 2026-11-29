using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Voyager.ControlApi.Controllers;

[ApiController]
[Route("api/downloads")]
public sealed class DownloadsController : ControllerBase
{
    /// <summary>
    /// Returns a customized PowerShell bootstrap script pre-configured with the Cloud Control Plane URL
    /// and optional Enrollment Token so customers can install Voyager Agent on any Windows server/desktop.
    /// </summary>
    [HttpGet("install.ps1")]
    [AllowAnonymous]
    public ContentResult GetBootstrapInstallScript([FromQuery] string? token = null)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var cleanToken = (token ?? string.Empty).Replace("\"", "").Replace("'", "").Trim();

        var script = $$"""
# Voyager Remote Access — Cloud Server Bootstrap Installer
# Usage: iex "& { $(irm '{{baseUrl}}/api/downloads/install.ps1?token={{cleanToken}}') }"
$ErrorActionPreference = 'Stop'
$ApiUrl = '{{baseUrl}}'
$EnrollToken = '{{cleanToken}}'
$WorkDir = Join-Path $env:ProgramData 'VoyagerRemoteAccess\bootstrap'
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

Write-Host '=== Voyager Remote Access Windows Setup ===' -ForegroundColor Cyan
Write-Host "Cloud Control Plane : $ApiUrl"

$agentExe = Join-Path "$env:ProgramFiles\VoyagerRemoteAccess\agent" 'Voyager.Agent.exe'
if (-not (Test-Path $agentExe)) {
    Write-Warning "Voyager.Agent.exe not found at $agentExe. Download the Voyager Windows package and extract/run Install-VoyagerAgent.ps1:"
    Write-Host "  .\installer\Install-VoyagerAgent.ps1 -ControlApiUrl `"$ApiUrl`" -EnrollmentToken `"$EnrollToken`"" -ForegroundColor Yellow
    return
}

if ([string]::IsNullOrWhiteSpace($EnrollToken)) {
    $EnrollToken = Read-Host 'Enter your Voyager Enrollment Token'
}

& $agentExe --enroll $EnrollToken --api $ApiUrl
Restart-Service -Name 'VoyagerRemoteAgent' -ErrorAction SilentlyContinue
Write-Host 'Device enrolled and VoyagerRemoteAgent service restarted.' -ForegroundColor Green
""";

        return Content(script, "text/plain; charset=utf-8");
    }
}
