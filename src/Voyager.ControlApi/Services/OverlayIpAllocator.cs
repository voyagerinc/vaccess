using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;

namespace Voyager.ControlApi.Services;

public sealed class OverlayIpAllocator(VoyagerDbContext db)
{
    public async Task<int> AllocateOrgThirdOctetAsync(CancellationToken ct = default)
    {
        var used = await db.Organizations.Select(o => o.SubnetThirdOctet).ToListAsync(ct);
        for (int candidate = 10; candidate <= 250; candidate++)
        {
            if (!used.Contains(candidate)) return candidate;
        }
        return Random.Shared.Next(10, 250);
    }

    public async Task<string> AllocateDeviceIpAsync(OrganizationEntity org, CancellationToken ct = default)
    {
        var usedIps = await db.Devices
            .Where(d => d.OrganizationId == org.Id)
            .Select(d => d.PrivateOverlayIp)
            .ToListAsync(ct);

        var usedSet = usedIps.ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 0; attempt < 240; attempt++)
        {
            int hostOctet = org.NextHostOctet;
            if (hostOctet < 10 || hostOctet > 250) hostOctet = 10;
            org.NextHostOctet = hostOctet >= 250 ? 10 : hostOctet + 1;

            var candidate = $"100.64.{org.SubnetThirdOctet}.{hostOctet}";
            if (!usedSet.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No available private overlay IP addresses remaining in organization subnet.");
    }
}
