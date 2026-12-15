using System.IO;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Telemetry;
using Nexus.Host.Transport;
using Nexus.Runtime;
using Nexus.Runtime.Media;
using Nexus.Runtime.Webcam;

internal static class MediaControlsEngineTests
{
    public static async Task RunAllAsync(
        string tempRoot,
        IUiDispatcher dispatcher,
        Action<string> pass,
        Action<bool, string> assert)
    {
        var baseNow = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

        // 1. Default opt-in = false, multi-device isolation, reconnect/old-session reset, revoke purge
        {
            var sentFrames = new List<(string DeviceId, string SessionId, string Json)>();
            var now = baseNow;
            using var engine = new MediaControlsEngine(
                (dev, sess, json) => { sentFrames.Add((dev, sess, json)); return true; },
                () => now,
                enableBackgroundTimeoutTimer: false);

            assert(!engine.IsMediaControlsEnabledForDevice("dev-1"), "Media controls must default to opt-in false");
            assert(!engine.IsMediaControlsEnabledForDevice("dev-2"), "Second device must also default to false");

            engine.OnPeerConnected("dev-1", [Capabilities.MediaControlsV1], "sess-a1");
            engine.OnPeerConnected("dev-2", [Capabilities.MediaControlsV1], "sess-b1");

            // Cannot send command while disabled
            var (blockedCmd, blockedMsg) = engine.SendCommand("dev-1", "ms-1", MediaCommands.Play);
            assert(!blockedCmd && !string.IsNullOrWhiteSpace(blockedMsg), "SendCommand must fail while opt-in is false");

            engine.SetMediaControlsEnabledForDevice("dev-1", true);
            assert(engine.IsMediaControlsEnabledForDevice("dev-1") && !engine.IsMediaControlsEnabledForDevice("dev-2"),
                "Enabling dev-1 must not enable dev-2");

            var ts = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            DeliverStatus(engine, "dev-1", "sess-a1", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);
            DeliverState(engine, "dev-1", "sess-a1", 2, ts, "ms-1", [
                new MediaSessionItem("ms-1", "com.spotify.music", "Spotify", MediaPlaybackStates.Playing,
                    "Track One", "Artist One", "Album One", 12_000, 180_000, 1.0, ts, null,
                    [MediaCommands.Play, MediaCommands.Pause, MediaCommands.TogglePlayPause, MediaCommands.Next, MediaCommands.Previous, MediaCommands.SeekTo, MediaCommands.SeekForward, MediaCommands.SeekBackward])
            ]);

            assert(engine.GetSnapshot("dev-1")?.LatestState?.Sessions?.Count == 1, "dev-1 should hold its session");
            assert(engine.GetSnapshot("dev-2")?.LatestState is null, "dev-2 state must stay isolated from dev-1");

            // Stale session frame rejected; new session resets sequence
            DeliverState(engine, "dev-1", "sess-wrong", 99, ts, "ms-9", [
                new MediaSessionItem("ms-9", "com.rogue", "Rogue", MediaPlaybackStates.Playing, "Wrong", null, null, null, null, null, null, null, [MediaCommands.Play])
            ]);
            assert(engine.GetSnapshot("dev-1")?.LatestState?.Sessions?[0].SessionKey == "ms-1",
                "Cross-session state frame must be ignored");

            engine.OnPeerDisconnected("dev-1");
            assert(engine.GetSnapshot("dev-1")?.IsConnected == false && engine.GetSnapshot("dev-1")?.LatestState is null,
                "Disconnect must clear active RAM media state");

            engine.OnPeerConnected("dev-1", [Capabilities.MediaControlsV1], "sess-a2");
            DeliverStatus(engine, "dev-1", "sess-a2", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);
            DeliverState(engine, "dev-1", "sess-a2", 2, ts, "ms-10", [
                new MediaSessionItem("ms-10", "com.spotify.music", "Spotify", MediaPlaybackStates.Paused, "Reconnected Track", null, null, 0, 120_000, 0.0, ts, null, [MediaCommands.Play, MediaCommands.TogglePlayPause])
            ]);
            assert(engine.GetSnapshot("dev-1")?.LatestState?.Sessions?[0].SessionKey == "ms-10",
                "New authenticated session must reset sequence cleanly");

            engine.RevokePeer("dev-1");
            assert(engine.GetSnapshot("dev-1") is null && !engine.IsMediaControlsEnabledForDevice("dev-1"),
                "RevokePeer must purge state and opt-in preference");
        }
        pass("Feature 11 opt-in defaults, multi-device isolation, reconnect reset, and revoke cleanup");

        // 2. Android sharing_paused vs Windows local pause vs Player paused + HideMediaMetadata RAM purge & unhide refresh
        {
            var sentFrames = new List<(string DeviceId, string SessionId, string Json)>();
            var now = baseNow;
            using var engine = new MediaControlsEngine(
                (dev, sess, json) => { sentFrames.Add((dev, sess, json)); return true; },
                () => now,
                enableBackgroundTimeoutTimer: false);

            engine.OnPeerConnected("dev-1", [Capabilities.MediaControlsV1], "sess-p1");
            engine.SetMediaControlsEnabledForDevice("dev-1", true);

            var png24 = CreateSolidPngBytes(24, 24);
            var hash24 = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(png24);
            var ts = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

            DeliverStatus(engine, "dev-1", "sess-p1", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);
            DeliverState(engine, "dev-1", "sess-p1", 2, ts, "ms-1", [
                new MediaSessionItem("ms-1", "com.demo", "Demo Music", MediaPlaybackStates.Paused,
                    "Private Song", "Secret Artist", "Secret Album", 10_000, 90_000, 0.0, ts, hash24,
                    [MediaCommands.Play, MediaCommands.TogglePlayPause, MediaCommands.Next])
            ]);
            DeliverArtwork(engine, "dev-1", "sess-p1", 3, ts, "ms-1", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);

            var snapBeforeHide = engine.GetSnapshot("dev-1")!;
            assert(snapBeforeHide.LatestState?.Sessions?[0].Title == "Private Song", "Title populated before privacy hide");
            assert(snapBeforeHide.ArtworkBySessionKey.ContainsKey("ms-1"), "Artwork cached before privacy hide");

            // Player paused does not block Play
            var (playOk, _) = engine.SendCommand("dev-1", "ms-1", MediaCommands.Play);
            assert(playOk, "Player playback state=paused must still accept Play command");

            // Windows local pause clears ability to send commands while leaving RemoteStatus untouched
            engine.SetWindowsLocalDisplayPaused(true);
            var (pausedWinCmd, pausedWinErr) = engine.SendCommand("dev-1", "ms-1", MediaCommands.Next);
            assert(!pausedWinCmd && pausedWinErr!.Contains("paused", StringComparison.OrdinalIgnoreCase),
                "Windows local display pause must block outbound commands");
            assert(engine.GetSnapshot("dev-1")?.RemoteStatus?.SharingStatus == MediaSharingStatuses.Enabled,
                "Windows local display pause must stay separate from Android RemoteStatus");
            engine.SetWindowsLocalDisplayPaused(false);

            // Android sharing_paused clears active RAM media cache and keeps IsWindowsLocalDisplayPaused false
            DeliverStatus(engine, "dev-1", "sess-p1", 4, ts, MediaSharingStatuses.SharingPaused, true, true, true, true);
            assert(engine.GetSnapshot("dev-1")?.RemoteStatus?.SharingStatus == MediaSharingStatuses.SharingPaused &&
                   engine.GetSnapshot("dev-1")?.WindowsLocalDisplayPaused == false &&
                   engine.GetSnapshot("dev-1")?.LatestState is null &&
                   engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.Count == 0,
                "Android sharing_paused must stay distinct from Windows local display pause and clear RAM caches");
            DeliverStatus(engine, "dev-1", "sess-p1", 5, ts, MediaSharingStatuses.Enabled, true, true, true, false);
            DeliverState(engine, "dev-1", "sess-p1", 6, ts, "ms-1", [
                new MediaSessionItem("ms-1", "com.demo", "Demo Music", MediaPlaybackStates.Paused,
                    "Private Song", "Secret Artist", "Secret Album", 10_000, 90_000, 0.0, ts, hash24,
                    [MediaCommands.Play, MediaCommands.TogglePlayPause, MediaCommands.Next])
            ]);
            DeliverArtwork(engine, "dev-1", "sess-p1", 7, ts, "ms-1", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);

            // Privacy hide immediately wipes RAM metadata and cached artwork while keeping session structure
            engine.SetHideMediaMetadata(true);
            var hiddenSnap = engine.GetSnapshot("dev-1")!;
            assert(hiddenSnap.HideMediaMetadata, "HideMediaMetadata must be set");
            assert(hiddenSnap.ArtworkBySessionKey.Count == 0, "HideMediaMetadata must wipe cached RAM artwork immediately");
            var hiddenSession = hiddenSnap.LatestState?.Sessions?[0];
            assert(hiddenSession is { Title: null, Artist: null, Album: null, ArtworkHash: null },
                "HideMediaMetadata must strip title, artist, album, and artworkHash from RAM immediately");

            // Artwork arriving while hidden must also be discarded
            DeliverArtwork(engine, "dev-1", "sess-p1", 8, ts, "ms-1", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.Count == 0,
                "Artwork must not be retained in RAM while HideMediaMetadata is true");

            // Unhide requests a ManualRefresh from phone
            sentFrames.Clear();
            engine.SetHideMediaMetadata(false);
            assert(sentFrames.Any(f => f.Json.Contains(MessageTypes.MediaRequest, StringComparison.Ordinal)),
                "Unhiding media metadata must send media.request manual_refresh");
        }
        pass("Feature 11 Android/Windows/Player pause separation and HideMediaMetadata RAM purge");

        // 3. Artwork ordering (before vs after state), destroyed session rejection, hash/header/bomb rejection & WPF decoding
        {
            var now = baseNow;
            using var engine = new MediaControlsEngine((_, _, _) => true, () => now, enableBackgroundTimeoutTimer: false);
            engine.OnPeerConnected("dev-1", [Capabilities.MediaControlsV1], "sess-art");
            engine.SetMediaControlsEnabledForDevice("dev-1", true);

            var png24 = CreateSolidPngBytes(24, 24);
            var hash24 = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(png24);
            var png32 = CreateSolidPngBytes(32, 32);
            var hash32 = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(png32);
            var ts = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

            DeliverStatus(engine, "dev-1", "sess-art", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);

            // Artwork arriving BEFORE matching media.state stages silently
            DeliverArtwork(engine, "dev-1", "sess-art", 2, ts, "ms-early", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.Count == 0,
                "Artwork for unknown session must not become active before matching state arrives");

            // Matching state promotes staged artwork immediately
            DeliverState(engine, "dev-1", "sess-art", 3, ts, "ms-early", [
                new MediaSessionItem("ms-early", "com.demo", "Demo", MediaPlaybackStates.Playing, "Early Art", null, null, null, null, null, null, hash24, [MediaCommands.Pause])
            ]);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.TryGetValue("ms-early", out var cached) == true &&
                   cached!.ArtworkHash == hash24,
                "Matching media.state must promote staged artwork immediately");

            // Destroyed session refuses late artwork
            DeliverState(engine, "dev-1", "sess-art", 4, ts, "ms-next", [
                new MediaSessionItem("ms-next", "com.demo", "Demo", MediaPlaybackStates.Playing, "Next Track", null, null, null, null, null, null, hash32, [MediaCommands.Pause])
            ]);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.ContainsKey("ms-early") == false,
                "Destroyed session artwork must be cleared immediately");
            DeliverArtwork(engine, "dev-1", "sess-art", 5, ts, "ms-early", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.ContainsKey("ms-early") == false,
                "Artwork for destroyed session tombstone must be rejected");

            // Superseded artwork hash is ignored when state expects hash32
            DeliverArtwork(engine, "dev-1", "sess-art", 6, ts, "ms-next", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.ContainsKey("ms-next") == false,
                "Stale artwork hash not matching current session artworkHash must not attach");

            // Spoofed/mismatched dimensions and corrupt bytes rejected
            var fakeHash = new string('a', 64);
            DeliverArtwork(engine, "dev-1", "sess-art", 7, ts, "ms-next", fakeHash, MediaArtworkMimeTypes.Png, 24, 24, png24);
            assert(engine.GetSnapshot("dev-1")?.ArtworkBySessionKey.ContainsKey("ms-next") == false,
                "Spoofed artwork hash must be rejected");

            // Legitimate hash32 attaches and decodes safely via MainViewModel.TryDecodeVerifiedArtwork
            DeliverArtwork(engine, "dev-1", "sess-art", 8, ts, "ms-next", hash32, MediaArtworkMimeTypes.Png, 32, 32, png32);
            var validCached = engine.GetSnapshot("dev-1")!.ArtworkBySessionKey["ms-next"];
            var decodedImg = MainViewModel.TryDecodeVerifiedArtwork(validCached);
            assert(decodedImg is not null && decodedImg.PixelWidth == 32 && decodedImg.PixelHeight == 32 && decodedImg.IsFrozen,
                "Valid verified artwork must decode cleanly and freeze for cross-thread WPF binding");

            // Spoofed CachedMediaArtwork directly into WPF helper must fail closed
            var spoofedCached = new CachedMediaArtwork("ms-next", hash32, MediaArtworkMimeTypes.Png, 999, 999, png32);
            assert(MainViewModel.TryDecodeVerifiedArtwork(spoofedCached) is null,
                "TryDecodeVerifiedArtwork must reject spoofed dimensions before WPF bitmap allocation");

            var bombBytes = CreatePngWithSpoofedIhdrOnly(300, 300);
            var bombHash = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(bombBytes);
            assert(MainViewModel.TryDecodeVerifiedArtwork(new CachedMediaArtwork("ms-next", bombHash, MediaArtworkMimeTypes.Png, 300, 300, bombBytes)) is null,
                "TryDecodeVerifiedArtwork must reject >256px decompression-bomb headers");
        }
        pass("Feature 11 artwork ordering, destroyed-session guard, hash/header checks, and WPF safe decode");

        // 4. Pending command cap (8), 5s timeout, duplicate/late/cross-session ack rejection, local session switching & burst limit
        {
            var sentEnvs = new List<ProtocolEnvelope>();
            var now = baseNow;
            using var engine = new MediaControlsEngine(
                (_, _, json) =>
                {
                    var env = JsonSerializer.Deserialize<ProtocolEnvelope>(json, ProtocolJson.Options);
                    if (env is not null) sentEnvs.Add(env);
                    return true;
                },
                () => now,
                enableBackgroundTimeoutTimer: false);

            engine.OnPeerConnected("dev-1", [Capabilities.MediaControlsV1], "sess-cmd");
            engine.SetMediaControlsEnabledForDevice("dev-1", true);

            var ts = now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            DeliverStatus(engine, "dev-1", "sess-cmd", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);
            DeliverState(engine, "dev-1", "sess-cmd", 2, ts, "ms-1", [
                new MediaSessionItem("ms-1", "com.a", "AppA", MediaPlaybackStates.Playing, "One", null, null, 20_000, 200_000, 1.0, ts, null,
                    [MediaCommands.Play, MediaCommands.Pause, MediaCommands.TogglePlayPause, MediaCommands.Next, MediaCommands.Previous, MediaCommands.SeekForward]),
                new MediaSessionItem("ms-2", "com.b", "AppB", MediaPlaybackStates.Paused, "Two", null, null, 5_000, 100_000, 0.0, ts, null,
                    [MediaCommands.Play, MediaCommands.TogglePlayPause])
            ]);

            // Local session selection switches locally WITHOUT emitting any wire frame
            sentEnvs.Clear();
            assert(engine.SelectLocalSession("dev-1", "ms-2"), "Local session switch to ms-2 must succeed");
            assert(sentEnvs.Count == 0 && engine.GetSnapshot("dev-1")?.SelectedSessionKey == "ms-2",
                "Local session switching must NOT send remote commands");

            // Removing ms-2 automatically falls back to remaining ms-1
            DeliverState(engine, "dev-1", "sess-cmd", 3, ts, "ms-1", [
                new MediaSessionItem("ms-1", "com.a", "AppA", MediaPlaybackStates.Playing, "One", null, null, 20_000, 200_000, 1.0, ts, null,
                    [MediaCommands.Play, MediaCommands.Pause, MediaCommands.TogglePlayPause, MediaCommands.Next, MediaCommands.Previous, MediaCommands.SeekForward])
            ]);
            assert(engine.GetSnapshot("dev-1")?.SelectedSessionKey == "ms-1",
                "Removing locally selected session must fall back to active remote session");

            // Send 8 pending commands -> 9th rejected by pending cap
            for (var i = 0; i < 8; i++)
            {
                var (ok, _) = engine.SendCommand("dev-1", "ms-1", MediaCommands.Next);
                assert(ok, $"Pending command {i + 1}/8 must enqueue cleanly");
            }
            assert(engine.GetSnapshot("dev-1")?.PendingCommandCount == 8, "Pending count must reach 8");
            var (overCap, overErr) = engine.SendCommand("dev-1", "ms-1", MediaCommands.Next);
            assert(!overCap && overErr!.Contains("pending", StringComparison.OrdinalIgnoreCase),
                "9th concurrent command must be blocked by pending cap");

            var firstCmdId = sentEnvs[0].Id;
            var secondCmdId = sentEnvs[1].Id;

            // Ack from wrong session rejected without settling firstCmdId
            DeliverCommandAck(engine, "dev-1", "sess-wrong", 99, ts, firstCmdId, "ms-1", MediaCommands.Next, MediaCommandAckStatuses.Executed, null);
            assert(engine.GetSnapshot("dev-1")?.PendingCommandCount == 8, "Cross-session ack must not settle pending command");

            // Valid ack settles firstCmdId; duplicate ack rejected harmlessly
            DeliverCommandAck(engine, "dev-1", "sess-cmd", 4, ts, firstCmdId, "ms-1", MediaCommands.Next, MediaCommandAckStatuses.Executed, null);
            assert(engine.GetSnapshot("dev-1")?.PendingCommandCount == 7, "Matching ack must retire pending command");
            DeliverCommandAck(engine, "dev-1", "sess-cmd", 5, ts, firstCmdId, "ms-1", MediaCommands.Next, MediaCommandAckStatuses.Failed, "dup");
            assert(engine.GetSnapshot("dev-1")?.LastCommandFeedback?.Status == MediaCommandAckStatuses.Executed,
                "Duplicate ack must be ignored without overwriting executed feedback");

            // Advance virtual clock beyond 5s -> remaining 7 pending commands time out cleanly
            now = now.AddSeconds(6);
            engine.SweepExpiredPendingCommands();
            assert(engine.GetSnapshot("dev-1")?.PendingCommandCount == 0 &&
                   engine.GetSnapshot("dev-1")?.LastCommandFeedback?.IsError == true,
                "5s timeout sweep must expire stale pending commands and report feedback");

            // Late ack after timeout must NOT revive or replace error feedback with executed
            DeliverCommandAck(engine, "dev-1", "sess-cmd", 6, now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), secondCmdId, "ms-1", MediaCommands.Next, MediaCommandAckStatuses.Executed, null);
            assert(engine.GetSnapshot("dev-1")?.LastCommandFeedback?.IsError == true,
                "Late ack arriving after 5s timeout must be discarded");

            // Burst limit: > 30 inbound frames in 10s window drops overflow frames without corrupting state
            long seq = 7;
            for (var i = 0; i < 35; i++)
            {
                DeliverStatus(engine, "dev-1", "sess-cmd", seq++, now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), MediaSharingStatuses.Enabled, true, true, true, false);
            }
            var (postBurstOk, _) = engine.SendCommand("dev-1", "ms-1", MediaCommands.SeekForward, deltaMs: 15_000);
            assert(postBurstOk, "Inbound burst cap must drop excess frames cleanly while preserving engine responsiveness");
        }
        pass("Feature 11 pending cap, 5s timeout, ack races, local session switching, and inbound burst throttling");

        // 5. Presentation-only timer gating + interpolation + DesktopSettingsStore persistence + WPF UI & F9/F10 regressions
        {
            assert(MainViewModel.ShouldRunMediaProgressTimer(true, true, true, 120_000, false),
                "Progress timer allowed only on visible Home while playing known duration with motion enabled");
            assert(!MainViewModel.ShouldRunMediaProgressTimer(false, true, true, 120_000, false), "Timer off off-Home");
            assert(!MainViewModel.ShouldRunMediaProgressTimer(true, false, true, 120_000, false), "Timer off hidden window");
            assert(!MainViewModel.ShouldRunMediaProgressTimer(true, true, false, 120_000, false), "Timer off while paused");
            assert(!MainViewModel.ShouldRunMediaProgressTimer(true, true, true, null, false), "Timer off without duration");
            assert(!MainViewModel.ShouldRunMediaProgressTimer(true, true, true, 120_000, true), "Timer off under ReducedMotion");

            var anchorTime = baseNow;
            var playingItem = new MediaSessionItem(
                "ms-1", "com.demo", "Demo", MediaPlaybackStates.Playing, "Run", null, null,
                10_000, 60_000, 1.5, anchorTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), null, [MediaCommands.Pause]);
            var interpPos = MainViewModel.ComputeInterpolatedMediaPositionMs(playingItem, anchorTime.AddSeconds(4));
            assert(interpPos == 16_000, $"Expected 16,000ms interpolated at 1.5x over 4s, got {interpPos}");

            var uiDir = Path.Combine(tempRoot, "vm-media-ui");
            Directory.CreateDirectory(uiDir);
            var settingsStore = new DesktopSettingsStore(uiDir);
            var png24 = CreateSolidPngBytes(24, 24);
            var hash24 = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(png24);

            var fakeCtrl = new FakeMediaUiController("dev-media-1", "SM-A166P");
            await using (var vm1 = new MainViewModel(fakeCtrl, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null, settingsStore: settingsStore))
            {
                assert(vm1.MediaControlsCapability.IsImplemented && !vm1.MediaControlsCapability.CanOperate,
                    "MediaControlsCapability must be implemented and report CanOperate=false before opt-in");
                assert(!vm1.MediaControlForSelectedDevice && vm1.CanOfferQuickEnableMedia,
                    "MediaControlForSelectedDevice defaults false and offers one-click opt-in while online");

                vm1.MediaControlForSelectedDevice = true;
                assert(vm1.MediaControlsCapability.IsImplemented && vm1.MediaControlsCapability.CanOperate &&
                       !vm1.CanOfferQuickEnableMedia && fakeCtrl.MediaEngine.IsMediaControlsEnabledForDevice("dev-media-1"),
                    "Opting in must make MediaControlsCapability operable and propagate to controller engine");

                var ts = baseNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                fakeCtrl.MediaEngine.OnPeerConnected("dev-media-1", [Capabilities.MediaControlsV1, Capabilities.DeviceInfoV1, Capabilities.NotificationsV1], "vm-sess-1");
                DeliverStatus(fakeCtrl.MediaEngine, "dev-media-1", "vm-sess-1", 1, ts, MediaSharingStatuses.Enabled, true, true, true, false);
                DeliverState(fakeCtrl.MediaEngine, "dev-media-1", "vm-sess-1", 2, ts, "ms-1", [
                    new MediaSessionItem("ms-1", "com.spotify.music", "Spotify", MediaPlaybackStates.Playing,
                        "Midnight City", "M83", "Hurry Up", 30_000, 240_000, 1.0, ts, hash24,
                        [MediaCommands.Play, MediaCommands.Pause, MediaCommands.TogglePlayPause, MediaCommands.Next, MediaCommands.Previous, MediaCommands.SeekTo, MediaCommands.SeekForward, MediaCommands.SeekBackward]),
                    new MediaSessionItem("ms-2", "com.youtube", "YouTube", MediaPlaybackStates.Paused,
                        "Clip", "Channel", null, 5_000, 60_000, 0.0, ts, null, [MediaCommands.Play])
                ]);
                DeliverArtwork(fakeCtrl.MediaEngine, "dev-media-1", "vm-sess-1", 3, ts, "ms-1", hash24, MediaArtworkMimeTypes.Png, 24, 24, png24);

                // Feature 9 and Feature 10 coexistence in the same UI session
                fakeCtrl.TelemetryEngine.OnPeerConnected("dev-media-1", [Capabilities.DeviceInfoV1], "vm-sess-1");
                fakeCtrl.TelemetryEngine.HandleIncomingControlMessage(
                    "dev-media-1",
                    "vm-sess-1",
                    MessageTypes.DeviceInfoSnapshot,
                    JsonSerializer.SerializeToElement(new DeviceInfoPayload(
                        1, ts, "SM-A166P", "samsung", "SM-A166P", "15", 35, true, 84,
                        DeviceChargingStates.Discharging, DevicePowerSources.None, DeviceBatteryHealthStates.Good, 30.2, false, DeviceNetworkTransports.Wifi), ProtocolJson.Options),
                    512);
                fakeCtrl.NotifEngine.OnPeerConnected("dev-media-1", [Capabilities.NotificationsV1], "vm-sess-1");
                fakeCtrl.NotifEngine.SetNotificationMirrorEnabledForDevice("dev-media-1", true);

                assert(vm1.MediaHasActiveSession && vm1.MediaTitleText == "Midnight City", $"Unexpected MediaTitleText: {vm1.MediaTitleText}");
                assert(vm1.MediaSubtitleText.Contains("M83", StringComparison.Ordinal), $"Unexpected MediaSubtitleText: {vm1.MediaSubtitleText}");
                assert(vm1.MediaShowSessionPicker && vm1.ActiveMediaSessions.Count == 2, "Session picker must appear for 2 sessions");
                assert(vm1.HasMediaArtwork && vm1.MediaArtworkImage is not null, "Decoded artwork ImageSource must be bound");
                assert(vm1.CanMediaSeekForward && vm1.CanMediaSeekBackward && vm1.CanMediaPlayPause, "Expected playback controls enabled");
                assert(vm1.HeroBatteryPercent == 84 && vm1.HeroBatteryLabel == "Battery: 84%", "Feature 10 battery regression broken");

                // HideMediaMetadata clears displayed artwork & text immediately
                vm1.HideMediaMetadata = true;
                assert(!vm1.HasMediaArtwork && vm1.MediaArtworkImage is null && vm1.MediaTitleText.Contains("hidden", StringComparison.OrdinalIgnoreCase),
                    "HideMediaMetadata must hide track metadata & clear UI artwork immediately");
                vm1.HideMediaMetadata = false;

                // Local Windows pause keeps control card clearly separated
                vm1.IsMediaDisplayPausedLocally = true;
                assert(vm1.MediaTitleText == "Media display paused on PC" && !vm1.MediaHasActiveSession,
                    "IsMediaDisplayPausedLocally must hide active session with dedicated local-pause label");
                vm1.IsMediaDisplayPausedLocally = false;
            }

            // Reload settings store & verify persistence + revoke cleanup
            var (savedSettings, _) = settingsStore.Load();
            assert(savedSettings.MediaControlDeviceIds?.Contains("dev-media-1") == true,
                "MediaControlDeviceIds must persist in DesktopSettingsStore");

            var fakeCtrl2 = new FakeMediaUiController("dev-media-1", "SM-A166P");
            await using (var vm2 = new MainViewModel(fakeCtrl2, dispatcher, confirmRevoke: _ => true, qrRenderer: _ => null, settingsStore: settingsStore))
            {
                assert(vm2.MediaControlForSelectedDevice, "Opt-in must restore on app restart");
                vm2.RevokeDeviceCommand.Execute(vm2.SelectedDevice);
            }
            var (afterRevokeSettings, _) = settingsStore.Load();
            assert(afterRevokeSettings.MediaControlDeviceIds?.Contains("dev-media-1") != true,
                "Revoking device must remove it from persisted MediaControlDeviceIds");
        }
        pass("Feature 11 timer gating, MainViewModel bindings, HideMediaMetadata, settings persistence, and F9/F10 regressions");

        // 6. Live TLS + WSS end-to-end coexistence (media.controls.v1 + notifications.v1 + device.info.v1)
        {
            var dirLive = Path.Combine(tempRoot, "rt-media-wss");
            using var cert = CertificateManager.LoadOrCreateCertificate(dirLive);
            var pin = CertificateManager.ComputeSha256Fingerprint(cert);
            using var id = HostIdentityManager.LoadOrCreate(dirLive);
            var store = new TrustedDeviceStore(Path.Combine(dirLive, "nexus.db"));

            using var cliKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var cliSpki = cliKey.ExportSubjectPublicKeyInfo();
            var cliId = DeviceIdentity.DeriveDeviceId(cliSpki);
            store.CommitPairingTransactionally("p-media-live", DateTimeOffset.UtcNow.AddMinutes(2), new TrustedDeviceRecord(
                cliId, "SM-A166P", "android", Convert.ToBase64String(cliSpki), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

            var pm = new PairingManager(id, "DesktopHost", pin, store, (_, _) => Task.FromResult(false));
            var wsHandler = new SecureWebSocketHandler(id.DeviceId, "DesktopHost", pin, store, pm);
            var mediaEngine = new MediaControlsEngine(
                (dev, sess, json) => wsHandler.WithCurrentMediaSession(dev, sess, () => wsHandler.SendMediaEnvelopeToDevice(dev, json, sess)),
                enableBackgroundTimeoutTimer: false);
            var telemetryEngine = new DeviceTelemetryEngine(
                (dev, sess, json) => wsHandler.WithCurrentTelemetrySession(dev, sess, () => wsHandler.SendTelemetryEnvelopeToDevice(dev, json, sess)));
            var notifEngine = new NotificationSyncEngine(
                (dev, sess, json) => wsHandler.WithCurrentNotificationSession(dev, sess, () => wsHandler.SendRawEnvelopeToDevice(dev, json, sess)),
                startBackgroundTimer: false);

            mediaEngine.SetMediaControlsEnabledForDevice(cliId, true);
            notifEngine.SetNotificationMirrorEnabledForDevice(cliId, true);

            wsHandler.SessionsChanged += () =>
            {
                var sessions = wsHandler.GetAuthenticatedSessions();
                var activeIds = sessions.Select(s => s.DeviceId).ToHashSet(StringComparer.Ordinal);
                foreach (var s in sessions)
                {
                    mediaEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    telemetryEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                    notifEngine.OnPeerConnected(s.DeviceId, s.Capabilities ?? [], s.SessionId);
                }
                foreach (var devId in mediaEngine.GetSnapshots().Keys)
                {
                    if (!activeIds.Contains(devId)) mediaEngine.OnPeerDisconnected(devId);
                }
            };
            wsHandler.MediaMessageReceived += (d, s, t, eid, rto, p, b) =>
                mediaEngine.HandleIncomingControlMessage(d, s, t, eid, rto, p, b);
            wsHandler.DeviceTelemetryMessageReceived += (d, s, t, p, b) =>
                telemetryEngine.HandleIncomingControlMessage(d, s, t, p, b);
            wsHandler.NotificationMessageReceived += (d, s, t, eid, rto, p, b) =>
                notifEngine.HandleIncomingControlMessage(d, s, t, eid, rto, p, b);
            wsHandler.DeviceRevoked += d =>
            {
                mediaEngine.RevokePeer(d);
                telemetryEngine.RevokePeer(d);
                notifEngine.RevokePeer(d);
            };

            const int port = 5863;
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"https://127.0.0.1:{port}");
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
            {
                h.ServerCertificate = cert;
                h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            }));
            var app = builder.Build();
            app.UseWebSockets();
            app.Map("/ws", ctx => wsHandler.HandleAsync(ctx, app.Lifetime.ApplicationStopping));
            await app.StartAsync();

            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.Proxy = null;
                ws.Options.RemoteCertificateValidationCallback = (_, c, _, e) => PinnedCertificateValidator.Validate(c, e, pin);
                await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/ws"), CancellationToken.None);

                async Task<ProtocolEnvelope> RecvAsync()
                {
                    var buf = new byte[16384];
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    return JsonSerializer.Deserialize<ProtocolEnvelope>(Encoding.UTF8.GetString(buf, 0, r.Count), ProtocolJson.Options)!;
                }

                async Task SendAsync(string type, object payloadObj, string? idOverride = null, string? replyTo = null)
                {
                    var env = new ProtocolEnvelope(
                        1,
                        type,
                        idOverride ?? Guid.NewGuid().ToString("N"),
                        DateTimeOffset.UtcNow,
                        JsonSerializer.SerializeToElement(payloadObj, ProtocolJson.Options),
                        ReplyTo: replyTo);
                    var json = JsonSerializer.Serialize(env, ProtocolJson.Options);
                    await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
                }

                await SendAsync(MessageTypes.Hello, new HelloPayload(
                    1, 1, cliId, "SM-A166P", "android", "15",
                    ["heartbeat.v1", Capabilities.NotificationsV1, Capabilities.DeviceInfoV1, Capabilities.MediaControlsV1]));

                var welcomeEnv = await RecvAsync();
                var welcome = welcomeEnv.Payload!.Value.Deserialize<WelcomePayload>(ProtocolJson.Options)!;
                assert(welcome.Capabilities.Contains(Capabilities.MediaControlsV1) &&
                       welcome.Capabilities.Contains(Capabilities.DeviceInfoV1) &&
                       welcome.Capabilities.Contains(Capabilities.NotificationsV1),
                    "Server Welcome must advertise media.controls.v1 alongside device.info.v1 and notifications.v1");

                var ch = (await RecvAsync()).Payload!.Value.Deserialize<AuthChallengePayload>(ProtocolJson.Options)!;
                var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                var sig = DeviceIdentity.SignDerBase64(cliKey, DeviceIdentity.BuildAuthResponseTranscript(
                    ch.SessionId!, ch.NonceBase64, ch.ServerDeviceId, cliId, pin, ch.ExpiresAtUtc.ToString("O"), ts));
                await SendAsync(MessageTypes.AuthResponse, new { deviceId = cliId, signatureBase64 = sig, timestampUtc = ts });
                var authOk = await RecvAsync();
                assert(authOk.Type == MessageTypes.AuthOk, "Client must reach AuthOk");

                // Feature 9 triggers initial snapshot request once notification.status connects
                await SendAsync(MessageTypes.NotificationStatus, new NotificationStatusPayload(
                    NotificationMirrorStatuses.Connected, true, true, true, false, false, 1, ts));
                var notifSyncReq = await RecvAsync();
                assert(notifSyncReq.Type == MessageTypes.NotificationSync, "Feature 9 must still request snapshot");

                // Phone pushes media.status + media.state + media.artwork over live WSS
                var png24 = CreateSolidPngBytes(24, 24);
                var hash24 = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(png24);
                await SendAsync(MessageTypes.MediaStatus, new MediaStatusPayload(
                    1, ts, MediaSharingStatuses.Enabled, true, true, true, false, false, MediaSharingStatusReasons.SessionStart));
                await SendAsync(MessageTypes.MediaState, new MediaStatePayload(
                    2, ts, "ms-1", false, [
                        new MediaSessionItem("ms-1", "com.spotify.music", "Spotify", MediaPlaybackStates.Playing,
                            "Live Wire Track", "Live Artist", null, 5_000, 180_000, 1.0, ts, hash24,
                            [MediaCommands.Play, MediaCommands.Pause, MediaCommands.TogglePlayPause, MediaCommands.SeekTo, MediaCommands.SeekForward])
                    ]));
                await SendAsync(MessageTypes.MediaArtwork, new MediaArtworkPayload(
                    3, ts, "ms-1", hash24, MediaArtworkMimeTypes.Png, 24, 24, Convert.ToBase64String(png24)));

                // Interleave Feature 10 battery update
                await SendAsync(MessageTypes.DeviceInfoSnapshot, new DeviceInfoPayload(
                    1, ts, "SM-A166P", "samsung", "SM-A166P", "15", 35, true, 77,
                    DeviceChargingStates.Discharging, DevicePowerSources.None, DeviceBatteryHealthStates.Good, 29.5, false, DeviceNetworkTransports.Wifi));

                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline &&
                       (mediaEngine.GetSnapshot(cliId)?.ArtworkBySessionKey.ContainsKey("ms-1") != true ||
                        telemetryEngine.GetSnapshot(cliId)?.LatestTelemetry?.BatteryPercent != 77))
                {
                    await Task.Delay(25);
                }
                assert(mediaEngine.GetSnapshot(cliId)?.ArtworkBySessionKey.ContainsKey("ms-1") == true,
                    "Live WSS media.state + media.artwork must populate engine cache");
                assert(telemetryEngine.GetSnapshot(cliId)?.LatestTelemetry?.BatteryPercent == 77,
                    "Feature 10 live telemetry must coexist cleanly with media.controls.v1");

                // Windows sends seek_forward(15000) -> Phone receives envelope -> Phone replies command_ack -> engine retires pending
                var (cmdSent, cmdErr) = mediaEngine.SendCommand(cliId, "ms-1", MediaCommands.SeekForward, deltaMs: 15_000);
                assert(cmdSent, $"Live media command send failed: {cmdErr}");
                var receivedCmd = await RecvAsync();
                assert(receivedCmd.Type == MessageTypes.MediaCommand, "Phone WebSocket must receive media.command");
                var parsedCmd = receivedCmd.Payload!.Value.Deserialize<MediaCommandPayload>(ProtocolJson.Options)!;
                assert(parsedCmd.Command == MediaCommands.SeekForward && parsedCmd.DeltaMs == 15_000,
                    "Phone must receive exact seek_forward deltaMs");

                await SendAsync(MessageTypes.MediaCommandAck, new MediaCommandAckPayload(
                    4, ts, "ms-1", MediaCommands.SeekForward, MediaCommandAckStatuses.Executed, null), replyTo: receivedCmd.Id);

                deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline && mediaEngine.GetSnapshot(cliId)?.PendingCommandCount > 0)
                {
                    await Task.Delay(25);
                }
                assert(mediaEngine.GetSnapshot(cliId)?.PendingCommandCount == 0 &&
                       mediaEngine.GetSnapshot(cliId)?.LastCommandFeedback?.Status == MediaCommandAckStatuses.Executed,
                    "Phone command_ack must retire live pending command");

                // Revocation clears all three engines cleanly
                assert(wsHandler.RevokeDeviceAndDisconnect(cliId), "RevokeDeviceAndDisconnect must succeed");
                assert(mediaEngine.GetSnapshot(cliId) is null && telemetryEngine.GetSnapshot(cliId) is null && notifEngine.CurrentSnapshot.Items.Count == 0,
                    "Revocation must wipe media, telemetry, and notification engines");
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        pass("Feature 11 live TLS/WSS round-trip, command/ack flow, Feature 9/10 coexistence, and revocation purge");
    }

    private static void DeliverStatus(
        MediaControlsEngine engine, string devId, string sessionId, long seq, string ts,
        string status, bool perm, bool bound, bool enabled, bool paused, bool redacted = false)
    {
        var payload = new MediaStatusPayload(seq, ts, status, perm, bound, enabled, paused, redacted);
        engine.HandleIncomingControlMessage(devId, sessionId, MessageTypes.MediaStatus, Guid.NewGuid().ToString("N"), null,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options), 512);
    }

    private static void DeliverState(
        MediaControlsEngine engine, string devId, string sessionId, long seq, string ts,
        string? activeKey, IReadOnlyList<MediaSessionItem> sessions)
    {
        var payload = new MediaStatePayload(seq, ts, activeKey, false, sessions);
        engine.HandleIncomingControlMessage(devId, sessionId, MessageTypes.MediaState, Guid.NewGuid().ToString("N"), null,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options), 2048);
    }

    private static void DeliverArtwork(
        MediaControlsEngine engine, string devId, string sessionId, long seq, string ts,
        string sessionKey, string hash, string mimeType, int width, int height, byte[] bytes)
    {
        var payload = new MediaArtworkPayload(seq, ts, sessionKey, hash, mimeType, width, height, Convert.ToBase64String(bytes));
        engine.HandleIncomingControlMessage(devId, sessionId, MessageTypes.MediaArtwork, Guid.NewGuid().ToString("N"), null,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options), 4096);
    }

    private static void DeliverCommandAck(
        MediaControlsEngine engine, string devId, string sessionId, long seq, string ts,
        string replyTo, string sessionKey, string cmd, string ackStatus, string? detail)
    {
        var payload = new MediaCommandAckPayload(seq, ts, sessionKey, cmd, ackStatus, detail);
        engine.HandleIncomingControlMessage(devId, sessionId, MessageTypes.MediaCommandAck, Guid.NewGuid().ToString("N"), replyTo,
            JsonSerializer.SerializeToElement(payload, ProtocolJson.Options), 512);
    }

    private static byte[] CreateSolidPngBytes(int width, int height)
    {
        var raw = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (1 + width * 3);
            raw[rowStart] = 0; // filter None
            for (var x = 0; x < width; x++)
            {
                var px = rowStart + 1 + x * 3;
                raw[px] = 48;
                raw[px + 1] = 176;
                raw[px + 2] = 112;
            }
        }

        // Uncompressed stored deflate inside zlib stream
        using var zlib = new MemoryStream();
        zlib.WriteByte(0x78);
        zlib.WriteByte(0x01);
        var len = (ushort)raw.Length;
        var nlen = (ushort)~len;
        zlib.WriteByte(0x01); // BFINAL=1, BTYPE=00 (stored)
        zlib.WriteByte((byte)(len & 0xFF));
        zlib.WriteByte((byte)((len >> 8) & 0xFF));
        zlib.WriteByte((byte)(nlen & 0xFF));
        zlib.WriteByte((byte)((nlen >> 8) & 0xFF));
        zlib.Write(raw, 0, raw.Length);
        var adler = ComputeAdler32(raw);
        WriteUInt32BigEndian(zlib, adler);

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        ihdr[0] = (byte)((width >> 24) & 0xFF); ihdr[1] = (byte)((width >> 16) & 0xFF); ihdr[2] = (byte)((width >> 8) & 0xFF); ihdr[3] = (byte)(width & 0xFF);
        ihdr[4] = (byte)((height >> 24) & 0xFF); ihdr[5] = (byte)((height >> 16) & 0xFF); ihdr[6] = (byte)((height >> 8) & 0xFF); ihdr[7] = (byte)(height & 0xFF);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IDAT", zlib.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] CreatePngWithSpoofedIhdrOnly(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        ihdr[0] = (byte)((width >> 24) & 0xFF); ihdr[1] = (byte)((width >> 16) & 0xFF); ihdr[2] = (byte)((width >> 8) & 0xFF); ihdr[3] = (byte)(width & 0xFF);
        ihdr[4] = (byte)((height >> 24) & 0xFF); ihdr[5] = (byte)((height >> 16) & 0xFF); ihdr[6] = (byte)((height >> 8) & 0xFF); ihdr[7] = (byte)(height & 0xFF);
        ihdr[8] = 8; ihdr[9] = 2;
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        WriteUInt32BigEndian(dst, (uint)data.Length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write(typeBytes, 0, 4);
        if (data.Length > 0) dst.Write(data, 0, data.Length);
        var crc = ComputeCrc32(typeBytes, data);
        WriteUInt32BigEndian(dst, crc);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes) crc = UpdateCrcByte(crc, b);
        foreach (var b in data) crc = UpdateCrcByte(crc, b);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrcByte(uint crc, byte b)
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }

    private static void WriteUInt32BigEndian(Stream dst, uint value)
    {
        dst.WriteByte((byte)((value >> 24) & 0xFF));
        dst.WriteByte((byte)((value >> 16) & 0xFF));
        dst.WriteByte((byte)((value >> 8) & 0xFF));
        dst.WriteByte((byte)(value & 0xFF));
    }

    private static uint ComputeAdler32(byte[] data)
    {
        const uint mod = 65521;
        uint s1 = 1, s2 = 0;
        foreach (var b in data)
        {
            s1 = (s1 + b) % mod;
            s2 = (s2 + s1) % mod;
        }
        return (s2 << 16) | s1;
    }

    private sealed class FakeMediaUiController : INexusHostController
    {
        private readonly string _deviceId;
        private readonly string _deviceName;
        private bool _revoked;

        public FakeMediaUiController(string deviceId, string deviceName)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
            MediaEngine = new MediaControlsEngine((_, _, _) => true, enableBackgroundTimeoutTimer: false);
            MediaEngine.MediaStateChanged += () => MediaStateChanged?.Invoke();
            TelemetryEngine = new DeviceTelemetryEngine((_, _, _) => true);
            TelemetryEngine.DeviceTelemetryChanged += () => DeviceTelemetryChanged?.Invoke();
            NotifEngine = new NotificationSyncEngine((_, _, _) => true, startBackgroundTimer: false);
            NotifEngine.NotificationsUpdated += s => NotificationsUpdated?.Invoke(s);
            CurrentStatus = new HostStatusSnapshot(HostLifecycleState.Running, "host-1", "PC", "pin", Path.GetTempPath(), 5443, ["https://127.0.0.1:5443"], false, [], null);
        }

        public MediaControlsEngine MediaEngine { get; }
        public DeviceTelemetryEngine TelemetryEngine { get; }
        public NotificationSyncEngine NotifEngine { get; }
        public HostStatusSnapshot CurrentStatus { get; }
#pragma warning disable CS0067
        public event Action<HostStatusSnapshot>? StatusChanged;
        public event Action? DevicesChanged;
        public event Action<PendingApprovalRequest>? PairingApprovalRequested;
        public event Action<PairingLifecycleEvent>? PairingStateChanged;
        public event Action<string, string, string>? ChatMessageReceived;
        public event Action<string, long>? PongReceived;
        public event Action<string>? LogEmitted;
        public event Action<Nexus.Host.Transfers.FileTransferSnapshot>? FileTransferUpdated;
        public event Action? TransferQueueChanged;
        public event Action<Nexus.Host.Clipboard.ClipboardSyncSnapshot>? ClipboardUpdated;
        public event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
        public event Action<NotificationFeedSnapshot>? NotificationsUpdated;
        public event Action<NotificationAlertEvent>? NotificationAlertRequested;
        public event Action? DeviceTelemetryChanged;
        public event Action? MediaStateChanged;
        public event Action? DeviceControlsChanged;
        public event Action<WebcamStatusSnapshot>? WebcamStatusChanged;
        public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
        public event Action? WebcamPreviewCleared;
        public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
        public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
        public event Action<string>? WebcamPhoneSessionStarted;
#pragma warning restore CS0067

        public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
        public QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
        public bool CancelPairing() => false;
        public bool ApprovePairing(string pairingId) => false;
        public bool RejectPairing(string pairingId) => false;
        public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices() =>
            [new TrustedDeviceRecord(_deviceId, _deviceName, "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, _revoked ? DateTimeOffset.UtcNow : null)];
        public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
            _revoked ? [] : [new AuthenticatedSessionInfo("vm-sess-1", _deviceId, _deviceName, "android", DateTimeOffset.UtcNow, [Capabilities.MediaControlsV1, Capabilities.DeviceInfoV1, Capabilities.NotificationsV1])];
        public Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult(new DisconnectDeviceOutcome(false, false, "n/a"));
        public bool RevokeDevice(string deviceId)
        {
            _revoked = true;
            MediaEngine.RevokePeer(deviceId);
            TelemetryEngine.RevokePeer(deviceId);
            NotifEngine.RevokePeer(deviceId);
            DevicesChanged?.Invoke();
            return true;
        }
        public SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
        public bool SendPing(string deviceId) => false;

        public IReadOnlyDictionary<string, DeviceTelemetryState> GetDeviceTelemetrySnapshots() => TelemetryEngine.GetSnapshots();
        public DeviceTelemetryState? GetDeviceTelemetrySnapshot(string? deviceId) => TelemetryEngine.GetSnapshot(deviceId);
        public bool IsDeviceTelemetryEnabledForDevice(string deviceId) => TelemetryEngine.IsDeviceTelemetryEnabledForDevice(deviceId);
        public void SetDeviceTelemetryEnabledForDevice(string deviceId, bool enabled) => TelemetryEngine.SetDeviceTelemetryEnabledForDevice(deviceId, enabled);
        public (bool Sent, string? Message) RequestDeviceTelemetryRefresh(string deviceId) => TelemetryEngine.RequestRefresh(deviceId);

        public NotificationFeedSnapshot GetNotificationFeed() => NotifEngine.CurrentSnapshot;
        public void SetNotificationMirrorForDevice(string deviceId, bool enabled) => NotifEngine.SetNotificationMirrorEnabledForDevice(deviceId, enabled);
        public bool IsNotificationMirrorEnabledForDevice(string deviceId) => NotifEngine.IsNotificationMirrorEnabledForDevice(deviceId);

        public IReadOnlyDictionary<string, DeviceMediaState> GetMediaStates() => MediaEngine.GetSnapshots();
        public DeviceMediaState? GetMediaState(string? deviceId) => MediaEngine.GetSnapshot(deviceId);
        public bool IsMediaControlsEnabledForDevice(string deviceId) => MediaEngine.IsMediaControlsEnabledForDevice(deviceId);
        public void SetMediaControlsEnabledForDevice(string deviceId, bool enabled) => MediaEngine.SetMediaControlsEnabledForDevice(deviceId, enabled);
        public bool IsMediaDisplayPausedLocally => MediaEngine.IsWindowsLocalDisplayPaused;
        public void SetMediaDisplayPausedLocally(bool paused) => MediaEngine.SetWindowsLocalDisplayPaused(paused);
        public bool HideMediaMetadata => MediaEngine.HideMediaMetadata;
        public void SetHideMediaMetadata(bool hide) => MediaEngine.SetHideMediaMetadata(hide);
        public bool SelectMediaSession(string deviceId, string? sessionKey) => MediaEngine.SelectLocalSession(deviceId, sessionKey);
        public (bool Sent, string? ErrorMessage) SendMediaCommand(string deviceId, string sessionKey, string command, long? positionMs = null, long? deltaMs = null) =>
            MediaEngine.SendCommand(deviceId, sessionKey, command, positionMs, deltaMs);
        public (bool Sent, string? Message) RequestMediaRefresh(string deviceId) => MediaEngine.RequestRefresh(deviceId);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
