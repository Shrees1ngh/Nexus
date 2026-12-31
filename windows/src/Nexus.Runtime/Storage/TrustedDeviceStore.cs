using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Nexus.Core.Security;

using System.Security.Cryptography;
using Nexus.Runtime.PcStorage;

namespace Nexus.Host.Storage;

public sealed record TrustedDeviceRecord(
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string PublicKeySpkiBase64,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    DateTimeOffset? RevokedAtUtc);

/// <summary>
/// SQLite-backed store for trusted paired devices and transactional pairing commits.
/// Enables WAL mode and secure_delete.
/// </summary>
public sealed class TrustedDeviceStore
{
    private readonly string _connectionString;
    private readonly ConcurrentDictionary<string, TrustedDeviceRecord> _deviceCache = new(StringComparer.Ordinal);
    private volatile bool _cacheLoaded;

    public TrustedDeviceStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA secure_delete = ON;

            CREATE TABLE IF NOT EXISTS TrustedDevices (
                DeviceId TEXT PRIMARY KEY,
                DeviceName TEXT NOT NULL,
                DeviceKind TEXT NOT NULL,
                PublicKeySpkiBase64 TEXT NOT NULL,
                PairedAtUtc TEXT NOT NULL,
                LastSeenAtUtc TEXT NOT NULL,
                RevokedAtUtc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS StorageGrants (DeviceId TEXT PRIMARY KEY, Policy BLOB NOT NULL);
            CREATE TRIGGER IF NOT EXISTS ResetStorageGrant AFTER UPDATE OF RevokedAtUtc, PairedAtUtc ON TrustedDevices
            BEGIN DELETE FROM StorageGrants WHERE DeviceId = NEW.DeviceId; END;

            CREATE TABLE IF NOT EXISTS PairingCommits (
                PairingId TEXT PRIMARY KEY,
                DeviceId TEXT NOT NULL,
                PublicKeySpkiBase64 TEXT NOT NULL,
                CommittedAtUtc TEXT NOT NULL,
                ExpiresAtUtc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void CommitPairingTransactionally(
        string pairingId,
        DateTimeOffset pairingExpiresAtUtc,
        TrustedDeviceRecord device)
    {
        if (!DeviceIdentity.VerifyDeviceIdMatchesPublicKey(device.DeviceId, device.PublicKeySpkiBase64, out _))
        {
            throw new InvalidOperationException("Cannot commit device whose deviceId does not match its public key.");
        }

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var upsertCmd = conn.CreateCommand())
        {
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = """
                INSERT INTO TrustedDevices (DeviceId, DeviceName, DeviceKind, PublicKeySpkiBase64, PairedAtUtc, LastSeenAtUtc, RevokedAtUtc)
                VALUES ($id, $name, $kind, $pk, $paired, $seen, NULL)
                ON CONFLICT(DeviceId) DO UPDATE SET
                    DeviceName = excluded.DeviceName,
                    DeviceKind = excluded.DeviceKind,
                    PublicKeySpkiBase64 = excluded.PublicKeySpkiBase64,
                    PairedAtUtc = excluded.PairedAtUtc,
                    LastSeenAtUtc = excluded.LastSeenAtUtc,
                    RevokedAtUtc = NULL;
                """;
            upsertCmd.Parameters.AddWithValue("$id", device.DeviceId);
            upsertCmd.Parameters.AddWithValue("$name", device.DeviceName);
            upsertCmd.Parameters.AddWithValue("$kind", device.DeviceKind);
            upsertCmd.Parameters.AddWithValue("$pk", device.PublicKeySpkiBase64);
            upsertCmd.Parameters.AddWithValue("$paired", device.PairedAtUtc.ToString("O"));
            upsertCmd.Parameters.AddWithValue("$seen", device.LastSeenAtUtc.ToString("O"));
            upsertCmd.ExecuteNonQuery();
        }

        using (var commitCmd = conn.CreateCommand())
        {
            commitCmd.Transaction = tx;
            commitCmd.CommandText = """
                INSERT INTO PairingCommits (PairingId, DeviceId, PublicKeySpkiBase64, CommittedAtUtc, ExpiresAtUtc)
                VALUES ($pid, $did, $pk, $committed, $expires)
                ON CONFLICT(PairingId) DO NOTHING;
                """;
            commitCmd.Parameters.AddWithValue("$pid", pairingId);
            commitCmd.Parameters.AddWithValue("$did", device.DeviceId);
            commitCmd.Parameters.AddWithValue("$pk", device.PublicKeySpkiBase64);
            commitCmd.Parameters.AddWithValue("$committed", device.PairedAtUtc.ToString("O"));
            commitCmd.Parameters.AddWithValue("$expires", pairingExpiresAtUtc.ToString("O"));
            commitCmd.ExecuteNonQuery();
        }

        // Bounded cleanup of expired pairing-commit records
        using (var cleanupCmd = conn.CreateCommand())
        {
            cleanupCmd.Transaction = tx;
            cleanupCmd.CommandText = """
                DELETE FROM PairingCommits
                WHERE ExpiresAtUtc < $now AND PairingId != $pid;
                """;
            cleanupCmd.Parameters.AddWithValue("$now", device.PairedAtUtc.ToString("O"));
            cleanupCmd.Parameters.AddWithValue("$pid", pairingId);
            cleanupCmd.ExecuteNonQuery();
        }

        tx.Commit();
        _deviceCache[device.DeviceId] = device with { RevokedAtUtc = null };
    }

    public bool IsCommittedPairingForDevice(
        string pairingId,
        string deviceId,
        string publicKeySpkiBase64,
        DateTimeOffset utcNow)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT pc.DeviceId, pc.PublicKeySpkiBase64, pc.ExpiresAtUtc, td.RevokedAtUtc
            FROM PairingCommits pc
            INNER JOIN TrustedDevices td ON td.DeviceId = pc.DeviceId
            WHERE pc.PairingId = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", pairingId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return false;
        }

        var committedDeviceId = reader.GetString(0);
        var committedPk = reader.GetString(1);
        var expiresAt = DateTimeOffset.Parse(reader.GetString(2));
        var isRevoked = !reader.IsDBNull(3);

        return !isRevoked
            && utcNow <= expiresAt
            && string.Equals(committedDeviceId, deviceId, StringComparison.Ordinal)
            && string.Equals(committedPk, publicKeySpkiBase64, StringComparison.Ordinal);
    }

    public TrustedDeviceRecord? GetDevice(string deviceId)
    {
        EnsureCacheLoaded();
        return _deviceCache.TryGetValue(deviceId, out var cached) ? cached : null;
    }

    private void EnsureCacheLoaded()
    {
        if (_cacheLoaded) return;
        lock (_deviceCache)
        {
            if (_cacheLoaded) return;
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT DeviceId, DeviceName, DeviceKind, PublicKeySpkiBase64, PairedAtUtc, LastSeenAtUtc, RevokedAtUtc
                FROM TrustedDevices;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var rec = ReadRecord(reader);
                _deviceCache[rec.DeviceId] = rec;
            }
            _cacheLoaded = true;
        }
    }

    public IReadOnlyList<TrustedDeviceRecord> ListDevices()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, DeviceKind, PublicKeySpkiBase64, PairedAtUtc, LastSeenAtUtc, RevokedAtUtc
            FROM TrustedDevices
            ORDER BY PairedAtUtc DESC;
            """;

        var list = new List<TrustedDeviceRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadRecord(reader));
        }
        return list;
    }

    public void UpdateLastSeen(string deviceId, DateTimeOffset utcNow)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE TrustedDevices SET LastSeenAtUtc = $seen WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$seen", utcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.ExecuteNonQuery();
        if (_deviceCache.TryGetValue(deviceId, out var prev))
        {
            _deviceCache.TryUpdate(deviceId, prev with { LastSeenAtUtc = utcNow }, prev);
        }
    }

    public bool RevokeDevice(string deviceId, DateTimeOffset utcNow)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE TrustedDevices
            SET RevokedAtUtc = $revoked
            WHERE DeviceId = $id AND RevokedAtUtc IS NULL;
            """;
        cmd.Parameters.AddWithValue("$revoked", utcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", deviceId);
        var updated = cmd.ExecuteNonQuery() > 0;
        if (updated)
        {
            _deviceCache.AddOrUpdate(
                deviceId,
                _ => new TrustedDeviceRecord(deviceId, string.Empty, string.Empty, string.Empty, utcNow, utcNow, utcNow),
                (_, prev) => prev with { RevokedAtUtc = utcNow });
        }
        return updated;
    }

    public StorageAccess ReadStorageAccess(string id)
    {
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Policy FROM StorageGrants JOIN TrustedDevices USING(DeviceId) WHERE DeviceId=$id AND RevokedAtUtc IS NULL";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteScalar() is byte[] blob)
            {
                var bytes = ProtectedData.Unprotect(blob, System.Text.Encoding.UTF8.GetBytes(id), DataProtectionScope.CurrentUser);
                var access = System.Text.Json.JsonSerializer.Deserialize<StorageAccess>(bytes);
                if (access?.Folders is { Length: <= 64 } && access.Folders.All(f =>
                    f is { Path.Length: > 3, Identity.Length: 40 } && f.Id != Guid.Empty)) return access;
            }
        }
        catch (Exception) { return StorageAccess.Off; }
        return StorageAccess.Off;
    }

    public void SaveStorageAccess(string id, StorageAccess access)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO StorageGrants SELECT DeviceId, $policy FROM TrustedDevices WHERE DeviceId=$id AND RevokedAtUtc IS NULL";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$policy", ProtectedData.Protect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(access),
            System.Text.Encoding.UTF8.GetBytes(id), DataProtectionScope.CurrentUser));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static TrustedDeviceRecord ReadRecord(SqliteDataReader reader) =>
        new(
            DeviceId: reader.GetString(0),
            DeviceName: reader.GetString(1),
            DeviceKind: reader.GetString(2),
            PublicKeySpkiBase64: reader.GetString(3),
            PairedAtUtc: DateTimeOffset.Parse(reader.GetString(4)),
            LastSeenAtUtc: DateTimeOffset.Parse(reader.GetString(5)),
            RevokedAtUtc: reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)));
}
