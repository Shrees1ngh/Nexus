using System.IO;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Runtime;

namespace Nexus.Desktop.Tests;

internal static class Phase16HardeningTests
{
    public static async Task RunAllAsync(Action<string> pass, Action<bool, string> assert, string tempRoot)
    {
        // 1. W-P1-5 + Pairing session expiration with throwing callback + W-P2-1 bounded IP eviction
        {
            var dir = Path.Combine(tempRoot, "p16_pairing_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "nexus.db");
            var store = new TrustedDeviceStore(dbPath);
            var now = DateTimeOffset.UtcNow;
            var hostIdentity = HostIdentityManager.LoadOrCreate(dir);
            var closedCalled = false;
            var manager = new PairingManager(
                hostIdentity: hostIdentity,
                hostName: "TestHost",
                tlsCertSha256: new string('A', 64),
                store: store,
                approvalCallback: (_, _) => Task.FromResult(false),
                utcNow: () => now,
                onSessionClosed: _ =>
                {
                    closedCalled = true;
                    throw new InvalidOperationException("Simulated callback throw");
                });

            var qr = manager.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
            assert(qr is not null, "Pairing session creation must succeed");

            // Advance past expiration and send a request with matching pairingId
            now = now.AddMinutes(5);
            using var devKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var spkiBytes = devKey.ExportSubjectPublicKeyInfo();
            var spki = Convert.ToBase64String(spkiBytes);
            var devId = DeviceIdentity.DeriveDeviceId(spkiBytes);
            var req = new PairRequestPayload(
                PairingId: qr!.PairingId,
                DeviceId: devId,
                DeviceName: "Test Phone",
                DeviceKind: "android",
                PublicKeySpkiBase64: spki,
                HmacProofBase64: Convert.ToBase64String(new byte[32]));

            var outcome = await manager.HandlePairRequestAsync("conn-1", IPAddress.Loopback, req, CancellationToken.None);
            assert(!outcome.Accepted && outcome.ErrorCode == ProtocolErrorCodes.PairingExpired,
                $"Expected PairingExpired, got {outcome.ErrorCode}");
            assert(closedCalled, "onSessionClosed must be invoked on expired pairing session even when it throws");

            // W-P2-1: Saturating IP failure table must not globally wipe recent active cooldowns
            manager.CreatePairingSession(["wss://127.0.0.1:5443/ws"]);
            var hotIp = IPAddress.Parse("10.0.0.1");
            for (var i = 0; i < 6; i++)
            {
                await manager.HandlePairRequestAsync($"hot-{i}", hotIp, req, CancellationToken.None);
            }
            for (var i = 0; i < 1100; i++)
            {
                var ip = IPAddress.Parse($"10.1.{i / 250}.{i % 250}");
                await manager.HandlePairRequestAsync($"flood-{i}", ip, req, CancellationToken.None);
            }
            var hotOutcome = await manager.HandlePairRequestAsync("hot-check", hotIp, req, CancellationToken.None);
            assert(!hotOutcome.Accepted && hotOutcome.ErrorCode == ProtocolErrorCodes.RateLimited,
                $"Hot IP must remain rate-limited after bounded table eviction (got {hotOutcome.ErrorCode})");
        }
        pass("Phase 16 W-P1-5/W-P2-1: Pairing expiry throwing callback safety and bounded IP rate-limit eviction");

        // 2. W-P1-1: NexusHostRuntime.StartAsync repeated & concurrent idempotency
        {
            var dir = Path.Combine(tempRoot, "p16_rt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            using var cert = CertificateManager.LoadOrCreateCertificate(dir);
            await using var rt = new NexusHostRuntime(
                dir,
                getActiveLanIps: () => [IPAddress.Parse("192.168.1.50")],
                customHostStarter: async _ =>
                {
                    var b = WebApplication.CreateBuilder();
                    b.WebHost.UseUrls("https://127.0.0.1:0");
                    b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
                    var a = b.Build();
                    await a.StartAsync();
                    return a;
                });

            assert(await rt.StartAsync(5943), "Initial StartAsync must succeed");
            var repeated = await Task.WhenAll(rt.StartAsync(5943), rt.StartAsync(5943), rt.StartAsync(5943));
            assert(repeated.All(r => r), "Repeated concurrent StartAsync calls must all succeed");
            assert(rt.CurrentStatus.LifecycleState == HostLifecycleState.Running,
                "Runtime must remain Running after repeated StartAsync calls");
            await rt.StopAsync();
        }
        pass("Phase 16 W-P1-1: NexusHostRuntime.StartAsync repeated & concurrent idempotency preserves running state");
    }
}
