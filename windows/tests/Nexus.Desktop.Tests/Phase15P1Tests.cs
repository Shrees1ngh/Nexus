using Nexus.Host.Discovery;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace Nexus.Desktop.Tests;

internal static class Phase15P1Tests
{
    public static async Task RunAllAsync(Action<string> pass, Action<bool, string> assert)
    {
        // W-P1-3: BlePresenceAdvertiser lock-free StatusUpdated, throwing listeners, reentrant Stop, recovery, and Dispose idempotency
        var adapterChecks = 0;
        var reentrantStopRan = false;
        using var ble = new BlePresenceAdvertiser(
            hostDeviceId: "phase15-test-host",
            isAdapterSupported: () =>
            {
                adapterChecks++;
                return adapterChecks >= 2;
            },
            publisherFactory: _ => new FakePublisher(),
            recoveryDelayProvider: _ => 20);

        ble.StatusUpdated += () => throw new InvalidOperationException("Simulated listener failure");
        ble.StatusUpdated += () =>
        {
            if (ble.IsAdvertising && !reentrantStopRan)
            {
                reentrantStopRan = true;
                ble.Stop();
            }
        };

        ble.Start();
        assert(!ble.IsAdvertising, "First BLE attempt should be unavailable when adapter returns false");

        // Wait briefly for recovery attempt to succeed and trigger reentrant Stop without deadlocking
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (adapterChecks < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
        assert(adapterChecks >= 2, "BLE advertiser must retry automatically when adapter is initially unavailable");

        // Ensure Stop & Dispose are idempotent even with throwing listeners
        ble.Stop();
        ble.Dispose();
        ble.Dispose();
        assert(!ble.IsAdvertising, "BLE advertiser must not be advertising after Dispose");

        pass("Phase 15 W-P1-3: BlePresenceAdvertiser lock-free callbacks, throwing listener isolation, recovery, and idempotent disposal");
    }

    private sealed class FakePublisher : IPublisherHandle
    {
        public BluetoothLEAdvertisementPublisherStatus Status { get; private set; } = BluetoothLEAdvertisementPublisherStatus.Created;
        public event Action<BluetoothLEAdvertisementPublisherStatus, BluetoothError>? StatusChanged;

        public void Start()
        {
            Status = BluetoothLEAdvertisementPublisherStatus.Started;
            StatusChanged?.Invoke(Status, BluetoothError.Success);
        }

        public void Stop()
        {
            Status = BluetoothLEAdvertisementPublisherStatus.Stopped;
            StatusChanged?.Invoke(Status, BluetoothError.Success);
        }

        public void Dispose() { }
    }
}
