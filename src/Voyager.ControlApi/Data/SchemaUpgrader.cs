using Microsoft.EntityFrameworkCore;

namespace Voyager.ControlApi.Data;

/// <summary>
/// Idempotently applies additive tables and columns to existing SQLite or PostgreSQL databases
/// created prior to new feature releases (since EnsureCreatedAsync only creates empty databases).
/// </summary>
public static class SchemaUpgrader
{
    public static async Task EnsureUpgradesAsync(VoyagerDbContext db, CancellationToken ct = default)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS "IssuedLicenses" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "LicenseKey" text NOT NULL,
                    "KeyHash" text NOT NULL,
                    "CustomerName" text NOT NULL,
                    "CustomerEmail" text NOT NULL,
                    "Plan" integer NOT NULL,
                    "DeviceLimit" integer NOT NULL,
                    "DurationDays" integer NOT NULL,
                    "OfflineGraceHours" integer NOT NULL,
                    "AllowSelfHosted" boolean NOT NULL,
                    "TargetOrganizationId" uuid NULL,
                    "RedeemedOrganizationId" uuid NULL,
                    "Revoked" boolean NOT NULL,
                    "IssuedByEmail" text NOT NULL,
                    "IssuedAt" timestamp with time zone NOT NULL,
                    "RedeemedAt" timestamp with time zone NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_IssuedLicenses_KeyHash" ON "IssuedLicenses" ("KeyHash");

                CREATE TABLE IF NOT EXISTS "TunnelSessions" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "OrganizationId" uuid NOT NULL,
                    "SourceDeviceId" uuid NOT NULL,
                    "TargetDeviceId" uuid NOT NULL,
                    "RelayEndpoint" text NOT NULL,
                    "RelayWebSocketEndpoint" text NOT NULL,
                    "RelayToken" text NOT NULL,
                    "TargetRdpPort" integer NOT NULL,
                    "DeliveredToHost" boolean NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "ExpiresAt" timestamp with time zone NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_TunnelSessions_TargetDeviceId_DeliveredToHost" ON "TunnelSessions" ("TargetDeviceId", "DeliveredToHost");

                CREATE TABLE IF NOT EXISTS "AgentReleases" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "Version" text NOT NULL,
                    "MinimumSupportedVersion" text NOT NULL,
                    "ReleaseNotes" text NOT NULL,
                    "PackageUrl" text NULL,
                    "DesktopDownloadUrl" text NULL,
                    "AutoUpdateEnabled" boolean NOT NULL,
                    "UpdatedAtUtc" timestamp with time zone NOT NULL,
                    "UpdatedByEmail" text NOT NULL
                );

                CREATE TABLE IF NOT EXISTS "RemoteAppActivations" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "OrganizationId" uuid NOT NULL,
                    "MachineIdHash" text NOT NULL,
                    "Hostname" text NOT NULL,
                    "SecretHash" text NOT NULL,
                    "ActivatedByEmail" text NOT NULL,
                    "AppVersion" text NOT NULL,
                    "LastIp" text NOT NULL,
                    "ActivatedAt" timestamp with time zone NOT NULL,
                    "LastValidatedAt" timestamp with time zone NULL,
                    "Revoked" boolean NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_RemoteAppActivations_OrganizationId_MachineIdHash" ON "RemoteAppActivations" ("OrganizationId", "MachineIdHash");

                CREATE TABLE IF NOT EXISTS "PlatformSecrets" (
                    "Name" text NOT NULL PRIMARY KEY,
                    "Value" text NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL
                );

                CREATE TABLE IF NOT EXISTS "RemoteAppLicenses" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "OrganizationId" uuid NOT NULL,
                    "ServerLimit" integer NOT NULL,
                    "StartsAt" timestamp with time zone NOT NULL,
                    "ExpiresAt" timestamp with time zone NOT NULL,
                    "OfflineGraceHours" integer NOT NULL,
                    "Suspended" boolean NOT NULL,
                    "LicenseKeyHash" text NOT NULL,
                    "MaskedKey" text NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_RemoteAppLicenses_OrganizationId" ON "RemoteAppLicenses" ("OrganizationId");

                ALTER TABLE "IssuedLicenses" ADD COLUMN IF NOT EXISTS "Product" integer NOT NULL DEFAULT 0;

                ALTER TABLE "Devices" ADD COLUMN IF NOT EXISTS "UpdateRequested" boolean NOT NULL DEFAULT false;
                ALTER TABLE "Devices" ADD COLUMN IF NOT EXISTS "TargetVersion" text NULL;
                """, ct);
        }
        else if (db.Database.IsSqlite())
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS "AgentReleases" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "Version" TEXT NOT NULL,
                    "MinimumSupportedVersion" TEXT NOT NULL,
                    "ReleaseNotes" TEXT NOT NULL,
                    "PackageUrl" TEXT NULL,
                    "DesktopDownloadUrl" TEXT NULL,
                    "AutoUpdateEnabled" INTEGER NOT NULL,
                    "UpdatedAtUtc" INTEGER NOT NULL,
                    "UpdatedByEmail" TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS "RemoteAppActivations" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "OrganizationId" TEXT NOT NULL,
                    "MachineIdHash" TEXT NOT NULL,
                    "Hostname" TEXT NOT NULL,
                    "SecretHash" TEXT NOT NULL,
                    "ActivatedByEmail" TEXT NOT NULL,
                    "AppVersion" TEXT NOT NULL,
                    "LastIp" TEXT NOT NULL,
                    "ActivatedAt" INTEGER NOT NULL,
                    "LastValidatedAt" INTEGER NULL,
                    "Revoked" INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_RemoteAppActivations_OrganizationId_MachineIdHash" ON "RemoteAppActivations" ("OrganizationId", "MachineIdHash");

                CREATE TABLE IF NOT EXISTS "PlatformSecrets" (
                    "Name" TEXT NOT NULL PRIMARY KEY,
                    "Value" TEXT NOT NULL,
                    "CreatedAt" INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS "RemoteAppLicenses" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "OrganizationId" TEXT NOT NULL,
                    "ServerLimit" INTEGER NOT NULL,
                    "StartsAt" INTEGER NOT NULL,
                    "ExpiresAt" INTEGER NOT NULL,
                    "OfflineGraceHours" INTEGER NOT NULL,
                    "Suspended" INTEGER NOT NULL,
                    "LicenseKeyHash" TEXT NOT NULL,
                    "MaskedKey" TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_RemoteAppLicenses_OrganizationId" ON "RemoteAppLicenses" ("OrganizationId");
                """, ct);

            await EnsureSqliteColumnAsync(db, "IssuedLicenses", "Product", "INTEGER NOT NULL DEFAULT 0", ct);

            await EnsureSqliteColumnAsync(db, "Devices", "UpdateRequested", "INTEGER NOT NULL DEFAULT 0", ct);
            await EnsureSqliteColumnAsync(db, "Devices", "TargetVersion", "TEXT NULL", ct);
        }
    }

    private static async Task EnsureSqliteColumnAsync(
        VoyagerDbContext db,
        string table,
        string column,
        string sqlType,
        CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
        var exists = false;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (string.Equals(reader["name"]?.ToString(), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {sqlType};", ct);
        }
    }
}
