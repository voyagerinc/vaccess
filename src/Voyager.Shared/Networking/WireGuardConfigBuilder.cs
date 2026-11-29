using System.Net;
using System.Text;
using Voyager.Shared.Crypto;
using Voyager.Shared.Models;

namespace Voyager.Shared.Networking;

/// <summary>
/// Builds validated WireGuard INI tunnel configuration files for Windows WireGuardNT.
/// Validates keys, IPs, and endpoints to prevent configuration injection.
/// </summary>
public static class WireGuardConfigBuilder
{
    public static string BuildInterfaceConfig(
        string privateKeyBase64,
        string localOverlayIp,
        int listenPort,
        IEnumerable<PeerConfigDto> peers,
        Func<PeerConfigDto, string?>? endpointResolver = null)
    {
        if (!WireGuardKeyPair.IsValidWireGuardKey(privateKeyBase64))
            throw new ArgumentException("Invalid WireGuard private key.", nameof(privateKeyBase64));

        if (!IPAddress.TryParse(localOverlayIp, out var ip))
            throw new ArgumentException("Invalid local overlay IP.", nameof(localOverlayIp));

        var sb = new StringBuilder();
        sb.AppendLine("[Interface]");
        sb.AppendLine($"PrivateKey = {privateKeyBase64.Trim()}");
        sb.AppendLine($"Address = {ip}/32");
        if (listenPort > 0 && listenPort <= 65535)
        {
            sb.AppendLine($"ListenPort = {listenPort}");
        }
        sb.AppendLine("MTU = 1280");

        foreach (var peer in peers)
        {
            if (!WireGuardKeyPair.IsValidWireGuardKey(peer.WireGuardPublicKey)) continue;
            if (!IPAddress.TryParse(peer.PrivateOverlayIp, out var peerIp)) continue;

            sb.AppendLine();
            sb.AppendLine($"# Device: {SanitizeComment(peer.Hostname)} ({peer.DeviceId})");
            sb.AppendLine("[Peer]");
            sb.AppendLine($"PublicKey = {peer.WireGuardPublicKey.Trim()}");
            sb.AppendLine($"AllowedIPs = {peerIp}/32");

            var endpoint = endpointResolver?.Invoke(peer) ?? peer.PublicEndpoint;
            if (!string.IsNullOrWhiteSpace(endpoint) && IsSafeEndpoint(endpoint))
            {
                sb.AppendLine($"Endpoint = {endpoint.Trim()}");
            }

            var keepalive = Math.Clamp(peer.PersistentKeepaliveSeconds, 15, 120);
            sb.AppendLine($"PersistentKeepalive = {keepalive}");
        }

        return sb.ToString();
    }

    public static bool IsSafeEndpoint(string endpoint)
    {
        var trimmed = endpoint.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Contains('[')) return false;
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon <= 0 || lastColon == trimmed.Length - 1) return false;
        var host = trimmed[..lastColon].Trim('[', ']');
        var portStr = trimmed[(lastColon + 1)..];
        return int.TryParse(portStr, out int port) && port is >= 1 and <= 65535 &&
               Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    private static string SanitizeComment(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
