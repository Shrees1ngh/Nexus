using System.Runtime.Versioning;
using Nexus.Core.Protocol;
using Nexus.Runtime.Audio;

namespace Nexus.Runtime.Remote;

/// <summary>
/// Plays an audible locating chime on the Windows default audio endpoint using
/// WASAPI until stopped manually or after the bounded 30-second timeout.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PcRingService : IDisposable
{
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private CancellationTokenSource? _ringCts;
    private Task? _ringTask;
    private bool _disposed;

    public event Action<bool>? RingStateChanged;

    public bool IsRinging
    {
        get
        {
            lock (_gate) return _ringCts is not null && !_ringCts.IsCancellationRequested;
        }
    }

    public PcRingService(Action<string>? log = null)
    {
        _log = log;
    }

    public (bool Started, string Detail) StartRinging(TimeSpan? maxDuration = null)
    {
        var duration = maxDuration ?? TimeSpan.FromSeconds(30);
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return (false, "Ring service disposed.");
            StopLocked(notify: false);
            cts = new CancellationTokenSource(duration);
            _ringCts = cts;
            _ringTask = Task.Run(() => RunChimeLoop(cts), CancellationToken.None);
        }

        NotifyChanged(true);
        _log?.Invoke("[PcRemote] Ring PC started.");
        return (true, "Ringing PC speakers.");
    }

    public void StopRinging()
    {
        bool wasRinging;
        lock (_gate)
        {
            wasRinging = StopLocked(notify: false);
        }
        if (wasRinging)
        {
            NotifyChanged(false);
            _log?.Invoke("[PcRemote] Ring PC stopped.");
        }
    }

    private void RunChimeLoop(CancellationTokenSource cts)
    {
        WasapiAudioBridge.PcmPlayer? player = null;
        try
        {
            player = new WasapiAudioBridge.PcmPlayer(_log);
            var frameCount = AudioBridgeProtocolConstants.SampleRate * AudioBridgeProtocolConstants.FrameDurationMs / 1000;
            var frameBytes = AudioBridgeProtocolConstants.PcmBytesPerFrame;
            var buf = new byte[frameBytes];
            var phase1 = 0.0;
            var phase2 = 0.0;
            const double twoPi = Math.PI * 2.0;
            var step = 0;

            while (!cts.IsCancellationRequested)
            {
                // Pattern per 1.0s cycle (50 frames @ 20ms):
                // frames 0..8: 880 Hz chime, 9..18: 1174.66 Hz chime, 19..49: pause
                var slot = step % 50;
                double freq = slot switch
                {
                    < 9 => 880.0,
                    < 19 => 1174.66,
                    _ => 0.0
                };

                if (freq == 0.0)
                {
                    Array.Clear(buf);
                }
                else
                {
                    var env = slot is 0 or 9 ? 0.55 : (slot is 8 or 18 ? 0.45 : 0.85);
                    for (var i = 0; i < frameCount; i++)
                    {
                        var sampleVal =
                            (Math.Sin(phase1) * 0.72 + Math.Sin(phase2) * 0.28) *
                            (short.MaxValue * 0.34 * env);
                        var sample = (short)Math.Clamp(sampleVal, short.MinValue, short.MaxValue);
                        var idx = i * 4;
                        buf[idx] = (byte)(sample & 0xFF);
                        buf[idx + 1] = (byte)((sample >> 8) & 0xFF);
                        buf[idx + 2] = buf[idx];
                        buf[idx + 3] = buf[idx + 1];

                        phase1 = (phase1 + twoPi * freq / AudioBridgeProtocolConstants.SampleRate) % twoPi;
                        phase2 = (phase2 + twoPi * (freq * 1.5) / AudioBridgeProtocolConstants.SampleRate) % twoPi;
                    }
                }

                player.Enqueue(buf);
                step++;
                Thread.Sleep(AudioBridgeProtocolConstants.FrameDurationMs);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[PcRemote] Ring chime stopped: {ex.Message}");
        }
        finally
        {
            try { player?.Dispose(); } catch { }
            var notifyStop = false;
            lock (_gate)
            {
                if (ReferenceEquals(_ringCts, cts))
                {
                    _ringCts = null;
                    _ringTask = null;
                    notifyStop = true;
                }
            }
            try { cts.Dispose(); } catch { }
            if (notifyStop) NotifyChanged(false);
        }
    }

    private bool StopLocked(bool notify)
    {
        var had = _ringCts is not null;
        try { _ringCts?.Cancel(); } catch { }
        _ringCts = null;
        _ringTask = null;
        if (had && notify) NotifyChanged(false);
        return had;
    }

    private void NotifyChanged(bool ringing)
    {
        try { RingStateChanged?.Invoke(ringing); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked(notify: false);
        }
    }
}
