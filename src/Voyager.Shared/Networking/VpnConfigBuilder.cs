using System.Net;
using System.Text;
using Voyager.Shared.Crypto;

namespace Voyager.Shared.Networking;

/// <summary>A laptop the office gateway should accept, reached through a local relay shim.</summary>
public sealed record VpnGatewayPeer(string PublicKey, string ClientAddress, IPEndPoint ShimEndpoint, string Comment);

/// <summary>
/// WireGuard configs for the laptop-to-office VPN. Every value that comes from the network is validated, so a
/// tampered session can't inject extra config lines or route the laptop's whole internet through the tunnel.
/// </summary>
public static class VpnConfigBuilder
{
    public const int GatewayListenPort = 51820;
    public const int ClientListenPort = 51822;
    public const string GatewayTunnelName = "voyager-gw";
    public const string ClientTunnelName = "voyager-vpn";

    /// <summary>
    /// Office side. The interface owns the device's overlay address and .1 of the laptop range, so Windows routes
    /// the whole range into the tunnel and peers can come and go with <c>wg syncconf</c> (no route changes).
    /// </summary>
    public static string BuildGatewayConfig(string privateKey, string gatewayOverlayIp, string clientSubnet, IEnumerable<VpnGatewayPeer> peers)
    {
        RequireKey(privateKey, nameof(privateKey));
        var overlay = RequireIPv4(gatewayOverlayIp, nameof(gatewayOverlayIp));
        var (net, prefix) = ParseCidr(clientSubnet) ?? throw new ArgumentException("Invalid VPN client subnet.", nameof(clientSubnet));
        if (prefix is < 16 or > 30) throw new ArgumentException("VPN client subnet must be /16 to /30.", nameof(clientSubnet));
        var gatewayInSubnet = AddToAddress(net, 1);

        var sb = new StringBuilder();
        sb.AppendLine("[Interface]");
        sb.AppendLine($"PrivateKey = {privateKey.Trim()}");
        sb.AppendLine($"Address = {overlay}/32, {gatewayInSubnet}/{prefix}");
        sb.AppendLine($"ListenPort = {GatewayListenPort}");
        sb.AppendLine("MTU = 1280");
        foreach (var p in peers)
        {
            if (!WireGuardKeyPair.IsValidWireGuardKey(p.PublicKey)) continue;
            if (!IPAddress.TryParse(p.ClientAddress, out var addr) || !InSubnet(addr, net, prefix)) continue;
            sb.AppendLine();
            sb.AppendLine($"# {Sanitize(p.Comment)}");
            sb.AppendLine("[Peer]");
            sb.AppendLine($"PublicKey = {p.PublicKey.Trim()}");
            sb.AppendLine($"AllowedIPs = {addr}/32");
            sb.AppendLine($"Endpoint = {p.ShimEndpoint}");
        }
        return sb.ToString();
    }

    /// <summary>Laptop side: one peer (the office device), reached through the local relay shim.</summary>
    public static string BuildClientConfig(string privateKey, string clientAddress, string gatewayPublicKey,
        IEnumerable<string> allowedIps, IPEndPoint shimEndpoint)
    {
        RequireKey(privateKey, nameof(privateKey));
        RequireKey(gatewayPublicKey, nameof(gatewayPublicKey));
        var addr = RequireIPv4(clientAddress, nameof(clientAddress));
        var routes = ValidateClientRoutes(allowedIps);

        var sb = new StringBuilder();
        sb.AppendLine("[Interface]");
        sb.AppendLine($"PrivateKey = {privateKey.Trim()}");
        sb.AppendLine($"Address = {addr}/32");
        sb.AppendLine($"ListenPort = {ClientListenPort}");
        sb.AppendLine("MTU = 1280");
        sb.AppendLine();
        sb.AppendLine("[Peer]");
        sb.AppendLine($"PublicKey = {gatewayPublicKey.Trim()}");
        sb.AppendLine($"AllowedIPs = {string.Join(", ", routes)}");
        sb.AppendLine($"Endpoint = {shimEndpoint}");
        sb.AppendLine("PersistentKeepalive = 25");
        return sb.ToString();
    }

    /// <summary>
    /// Routes a laptop may send into the tunnel: Voyager overlay (100.64.0.0/10) or private office ranges only,
    /// never a default route or public internet ranges.
    /// </summary>
    public static List<string> ValidateClientRoutes(IEnumerable<string> allowedIps)
    {
        var result = new List<string>();
        foreach (var raw in allowedIps)
        {
            var cidr = raw?.Trim() ?? "";
            if (!cidr.Contains('/')) cidr += "/32";
            var parsed = ParseCidr(cidr) ?? throw new ArgumentException($"Invalid VPN route '{raw}'.");
            var (net, prefix) = parsed;
            if (prefix < 8) throw new ArgumentException($"VPN route '{raw}' is too broad.");
            var allowed = InSubnet(net, IPAddress.Parse("100.64.0.0"), 10) && prefix >= 10
                          || InSubnet(net, IPAddress.Parse("10.0.0.0"), 8) && prefix >= 8
                          || InSubnet(net, IPAddress.Parse("172.16.0.0"), 12) && prefix >= 12
                          || InSubnet(net, IPAddress.Parse("192.168.0.0"), 16) && prefix >= 16;
            if (!allowed) throw new ArgumentException($"VPN route '{raw}' is not a private office range.");
            result.Add($"{net}/{prefix}");
        }
        if (result.Count == 0) throw new ArgumentException("The VPN session has no routes.");
        return result;
    }

    /// <summary>The config without Address/DNS/MTU lines, as <c>wg syncconf</c> expects.</summary>
    public static string StripForSync(string config)
    {
        var skip = new[] { "Address", "DNS", "MTU", "Table", "PreUp", "PostUp", "PreDown", "PostDown" };
        var lines = config.Split('\n')
            .Where(l =>
            {
                var t = l.TrimStart();
                var eq = t.IndexOf('=');
                return eq < 0 || !skip.Contains(t[..eq].Trim(), StringComparer.OrdinalIgnoreCase);
            });
        return string.Join("\n", lines);
    }

    public static (IPAddress Network, int Prefix)? ParseCidr(string? cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr)) return null;
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32)
            return null;
        return (MaskAddress(ip, prefix), prefix);
    }

    public static bool InSubnet(IPAddress address, IPAddress network, int prefix)
        => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
           && MaskAddress(address, prefix).Equals(MaskAddress(network, prefix));

    private static IPAddress MaskAddress(IPAddress ip, int prefix)
    {
        var value = ToUInt(ip);
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return FromUInt(value & mask);
    }

    private static IPAddress AddToAddress(IPAddress ip, uint n) => FromUInt(ToUInt(ip) + n);

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    private static void RequireKey(string key, string name)
    {
        if (!WireGuardKeyPair.IsValidWireGuardKey(key)) throw new ArgumentException("Invalid WireGuard key.", name);
    }

    private static IPAddress RequireIPv4(string value, string name)
    {
        if (!IPAddress.TryParse(value?.Trim(), out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException($"Invalid IPv4 address '{value}'.", name);
        return ip;
    }

    private static string Sanitize(string? s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
}
