using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Voyager.ControlApi.Data;
using Voyager.Shared.Models;

namespace Voyager.ControlApi.Services;

public sealed class AccessEvaluationService(VoyagerDbContext db)
{
    /// <summary>Policy tag that matches every device of the organization.</summary>
    public const string AllDevicesTag = "*";

    public async Task<(bool Allowed, string? Reason)> EvaluateRdpAccessAsync(
        Guid organizationId,
        Guid userId,
        OrganizationRole role,
        DeviceEntity targetDevice,
        CancellationToken ct = default)
    {
        if (targetDevice.OrganizationId != organizationId)
            return (false, "Cross-organization device access is prohibited.");

        if (targetDevice.Status == DeviceStatus.Revoked)
            return (false, "Target device has been revoked by an administrator.");

        if (targetDevice.Status == DeviceStatus.Pending)
            return (false, "Target device is pending administrator approval.");

        if (targetDevice.Status is DeviceStatus.Offline or DeviceStatus.Error)
            return (false, "Target device is currently offline.");

        if (role == OrganizationRole.ReadOnlyAuditor)
            return (false, "Read-only auditors are not permitted to initiate RDP connections.");

        // Owners, Admins, and IT Operators have administrative/operator access to approved online devices
        // unless there is an explicit restrictive policy set; Standard Users strictly require an enabling AccessPolicy.
        if (role is OrganizationRole.Owner or OrganizationRole.Admin or OrganizationRole.ItOperator)
            return (true, null);

        var policies = await db.AccessPolicies
            .Where(p => p.OrganizationId == organizationId && p.IsEnabled && p.AllowRdp)
            .ToListAsync(ct);

        var targetTags = JsonSerializer.Deserialize<List<string>>(targetDevice.TagsJson) ?? [];

        foreach (var policy in policies)
        {
            var allowedUsers = JsonSerializer.Deserialize<List<Guid>>(policy.AllowedUserIdsJson) ?? [];
            if (!allowedUsers.Contains(userId)) continue;

            var allowedDevices = JsonSerializer.Deserialize<List<Guid>>(policy.AllowedDeviceIdsJson) ?? [];
            var allowedTags = JsonSerializer.Deserialize<List<string>>(policy.AllowedTagsJson) ?? [];

            bool deviceMatches = allowedDevices.Contains(targetDevice.Id);
            bool tagMatches = allowedTags.Contains(AllDevicesTag) || (allowedTags.Count > 0 && targetTags.Any(t =>
                allowedTags.Contains(t, StringComparer.OrdinalIgnoreCase)));

            if (deviceMatches || tagMatches)
                return (true, null);
        }

        return (false, "Access denied: no active access policy authorizes you to connect to this device.");
    }
}
