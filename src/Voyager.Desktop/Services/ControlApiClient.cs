using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Voyager.Shared.Models;

namespace Voyager.Desktop.Services;

public sealed class ControlApiClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public string BaseUrl { get; private set; } = "http://localhost:5100";
    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }
    public UserDto? CurrentUser { get; private set; }
    public List<OrganizationMembershipDto> Organizations { get; private set; } = [];
    public Guid? ActiveOrganizationId { get; private set; }

    public bool IsSignedIn => !string.IsNullOrWhiteSpace(AccessToken);

    public void ConfigureBaseUrl(string url)
    {
        BaseUrl = url.Trim().TrimEnd('/');
    }

    public async Task<(bool Ok, bool RequiresMfa, string? Error)> LoginAsync(string email, string password, string? totpCode)
    {
        try
        {
            var resp = await _http.PostAsJsonAsync(
                $"{BaseUrl}/api/auth/login",
                new LoginRequest(email, password, totpCode, ActiveOrganizationId));

            if (!resp.IsSuccessStatusCode)
            {
                return (false, false, await ReadErrorAsync(resp));
            }

            var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonOpts);
            if (auth is null) return (false, false, "Empty response from server.");
            if (auth.RequiresMfa) return (false, true, null);

            ApplyAuth(auth);
            return (true, false, null);
        }
        catch (Exception ex)
        {
            return (false, false, $"Cannot reach Control Plane: {ex.Message}");
        }
    }

    public async Task<bool> SwitchOrganizationAsync(Guid orgId)
    {
        if (string.IsNullOrWhiteSpace(RefreshToken)) return false;
        var resp = await _http.PostAsJsonAsync(
            $"{BaseUrl}/api/auth/refresh",
            new RefreshTokenRequest(RefreshToken, orgId));
        if (!resp.IsSuccessStatusCode) return false;

        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonOpts);
        if (auth is null) return false;
        ApplyAuth(auth, orgId);
        return true;
    }

    public async Task LogoutAsync()
    {
        try
        {
            if (IsSignedIn)
            {
                using var req = CreateRequest(HttpMethod.Post, "/api/auth/logout");
                req.Content = JsonContent.Create(new RefreshTokenRequest(RefreshToken ?? ""));
                await _http.SendAsync(req);
            }
        }
        catch { }

        AccessToken = null;
        RefreshToken = null;
        CurrentUser = null;
        Organizations = [];
        ActiveOrganizationId = null;
    }

    public async Task<List<DeviceDto>> GetDevicesAsync(string? search = null, DeviceStatus? status = null)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(search)) query.Add($"search={Uri.EscapeDataString(search)}");
        if (status.HasValue) query.Add($"status={status.Value}");
        var qs = query.Count > 0 ? "?" + string.Join("&", query) : "";

        using var req = CreateRequest(HttpMethod.Get, $"/api/devices{qs}");
        using var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<List<DeviceDto>>(JsonOpts) ?? [];
    }

    public async Task<LicenseDto?> GetCurrentLicenseAsync()
    {
        using var req = CreateRequest(HttpMethod.Get, "/api/licenses/current");
        using var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<LicenseDto>(JsonOpts);
    }

    public async Task<ConnectDeviceResponse> RequestConnectAsync(Guid sourceDeviceId, Guid targetDeviceId)
    {
        using var req = CreateRequest(HttpMethod.Post, "/api/coordination/connect");
        req.Content = JsonContent.Create(new ConnectDeviceRequest(sourceDeviceId, targetDeviceId, true));
        using var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await ReadErrorAsync(resp);
            return new ConnectDeviceResponse(Guid.Empty, false, err, null, null, null, null, null, ConnectionType.None);
        }

        return await resp.Content.ReadFromJsonAsync<ConnectDeviceResponse>(JsonOpts)
               ?? new ConnectDeviceResponse(Guid.Empty, false, "Malformed response.", null, null, null, null, null, ConnectionType.None);
    }

    // ------------------------------------------------------------ VPN to an office PC
    public async Task<(VpnSessionResponse? Session, string? Error)> CreateVpnSessionAsync(Guid gatewayDeviceId, string clientPublicKey)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/api/vpn/sessions");
            req.Content = JsonContent.Create(new VpnSessionRequest(gatewayDeviceId, clientPublicKey, Environment.MachineName));
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
            return (await resp.Content.ReadFromJsonAsync<VpnSessionResponse>(JsonOpts), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Keeps the VPN session alive. Ended = the session is over or access was removed (HTTP 410).</summary>
    public async Task<(VpnSessionResponse? Session, bool Ended)> RenewVpnSessionAsync(Guid sessionId)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, $"/api/vpn/sessions/{sessionId}/renew");
            using var resp = await _http.SendAsync(req);
            if ((int)resp.StatusCode == 410) return (null, true);
            if (!resp.IsSuccessStatusCode) return (null, false);
            return (await resp.Content.ReadFromJsonAsync<VpnSessionResponse>(JsonOpts), false);
        }
        catch
        {
            return (null, false); // offline for a moment: try again on the next tick
        }
    }

    public async Task EndVpnSessionAsync(Guid sessionId)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Delete, $"/api/vpn/sessions/{sessionId}");
            using var resp = await _http.SendAsync(req);
        }
        catch { }
    }

    public async Task<string> ExportDiagnosticsJsonAsync()
    {
        using var req = CreateRequest(HttpMethod.Get, "/api/audit/diagnostics-export");
        using var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    public async Task<AgentReleaseDto?> GetAgentManifestAsync()
    {
        try
        {
            using var resp = await _http.GetAsync($"{BaseUrl}/api/system/agent-manifest");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<AgentReleaseDto>(JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Ok, string Message)> CreateEnrollmentTokenAndEnrollUrlAsync()
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/api/devices/enrollment-tokens");
            req.Content = JsonContent.Create(new CreateEnrollmentTokenRequest($"Desktop-{Environment.MachineName}", true, 1, 1));
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (false, await ReadErrorAsync(resp));
            var dto = await resp.Content.ReadFromJsonAsync<EnrollmentTokenDto>(JsonOpts);
            return dto is not null ? (true, dto.Token) : (false, "Empty token response.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private void ApplyAuth(AuthResponse auth, Guid? preferredOrgId = null)
    {
        AccessToken = auth.AccessToken;
        RefreshToken = auth.RefreshToken;
        CurrentUser = auth.User;
        Organizations = auth.Organizations;
        ActiveOrganizationId = preferredOrgId ?? auth.Organizations.FirstOrDefault()?.OrganizationId;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, $"{BaseUrl}{path}");
        if (!string.IsNullOrWhiteSpace(AccessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        }
        return req;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var err))
                return err.GetString() ?? resp.ReasonPhrase ?? "Request failed";
        }
        catch { }
        return string.IsNullOrWhiteSpace(text) ? (resp.ReasonPhrase ?? $"HTTP {(int)resp.StatusCode}") : text;
    }
}
