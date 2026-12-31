using System.IO;
using System.Security.Cryptography;
using Nexus.Core.Security;
using Nexus.Host.Storage;

namespace Nexus.Desktop.Tests;

internal static class Phase18SecurityTests
{
    public static void Run(Action<string> pass, Action<bool, string> assert, string tempRoot)
    {
        var dir = Path.Combine(tempRoot, "p18_sec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "nexus.db");
        var store = new TrustedDeviceStore(dbPath);

        // 1. UpdateLastSeen on unknown device must NOT corrupt cache with null
        store.UpdateLastSeen("unknown-device", DateTimeOffset.UtcNow);
        assert(store.GetDevice("unknown-device") is null, "Unknown device must remain null after UpdateLastSeen");

        // 2. Commit pairing -> cached read -> immediate revocation -> cached read reflects revocation
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiBytes = ecdsa.ExportSubjectPublicKeyInfo();
        var spki = Convert.ToBase64String(spkiBytes);
        var deviceId = DeviceIdentity.DeriveDeviceId(spkiBytes);
        var now = DateTimeOffset.UtcNow;
        var rec = new TrustedDeviceRecord(deviceId, "Phone", "android", spki, now, now, null);

        store.CommitPairingTransactionally("pair-p18-1", now.AddMinutes(2), rec);
        var fetched = store.GetDevice(deviceId);
        assert(fetched is not null && fetched.RevokedAtUtc is null, "Newly committed device must be active in cache");

        // UpdateLastSeen updates cached record accurately
        var seenLater = now.AddSeconds(30);
        store.UpdateLastSeen(deviceId, seenLater);
        assert(store.GetDevice(deviceId)!.LastSeenAtUtc == seenLater, "UpdateLastSeen must update cached timestamp");

        // Concurrent reads during revocation must never crash and final state must be revoked immediately
        var revoked = false;
        Parallel.Invoke(
            () => { revoked = store.RevokeDevice(deviceId, seenLater.AddSeconds(5)); },
            () => { for (var i = 0; i < 100; i++) _ = store.GetDevice(deviceId); },
            () => { for (var i = 0; i < 10; i++) _ = store.ListDevices(); });

        assert(revoked, "RevokeDevice must return true on first revocation");
        assert(store.GetDevice(deviceId)?.RevokedAtUtc is not null, "Revoked device must immediately show RevokedAtUtc in cache");
        assert(!store.RevokeDevice(deviceId, seenLater.AddSeconds(10)), "Second RevokeDevice must return false");

        pass("Phase 18: TrustedDeviceStore cache consistency, unknown-device UpdateLastSeen, and immediate concurrent revocation verified");
    }
}
