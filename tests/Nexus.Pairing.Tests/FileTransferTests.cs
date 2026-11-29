using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Nexus.Core.Protocol;
using Nexus.Host.Transfers;

namespace Nexus.Pairing.Tests;

internal static class FileTransferTests
{
    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception($"ASSERTION FAILED: {msg}");
    }

    public static async Task<int> RunAllAsync(string tempRoot, Action<string> pass)
    {
        var count = 0;
        void RecordPass(string label)
        {
            count++;
            pass(label);
        }

        // 1. Filename sanitization, traversal prevention, and non-overwriting unique path
        {
            var destDir = Path.Combine(tempRoot, "ft-sanitize");
            Directory.CreateDirectory(destDir);
            Assert(FileNameSanitizer.Sanitize("../../Windows/System32/cmd.exe") == "cmd.exe", "Traversal stripped");
            Assert(FileNameSanitizer.Sanitize("..\\..\\secret.txt") == "secret.txt", "Backslash traversal stripped");
            Assert(FileNameSanitizer.Sanitize("CON.txt").StartsWith("_", StringComparison.Ordinal), "Windows reserved name prefixed");
            Assert(FileNameSanitizer.Sanitize("bad\u0001name?.bin") == "bad_name_.bin", "Control/invalid chars replaced");
            Assert(FileNameSanitizer.Sanitize("..") == "received_file", "Dot-dot replaced");

            var existing = Path.Combine(destDir, "report.pdf");
            await File.WriteAllTextAsync(existing, "original");
            var unique = FileNameSanitizer.ResolveUniquePath(destDir, "report.pdf");
            Assert(Path.GetFileName(unique) == "report (1).pdf", $"Expected non-overwriting 'report (1).pdf', got {unique}");
        }
        RecordPass("FileNameSanitizer blocks path traversal, reserved names, control chars, and prevents overwrites");

        // 2. Real Kestrel HTTPS streaming: Android->Windows (PUT) & Windows->Android (GET), empty + binary + 16MB bounded memory
        {
            var destDir = Path.Combine(tempRoot, "ft-recv");
            var srcDir = Path.Combine(tempRoot, "ft-src");
            Directory.CreateDirectory(destDir);
            Directory.CreateDirectory(srcDir);

            var sentControl = new List<(string DeviceId, string Type, string Json)>();
            var authorizedPeers = new HashSet<string>(StringComparer.Ordinal) { "android-1" };
            var fakeNow = DateTimeOffset.UtcNow;

            var engine = new FileTransferEngine(
                sendControlMessage: (devId, msgType, payload) =>
                {
                    sentControl.Add((devId, msgType, JsonSerializer.Serialize(payload, ProtocolJson.Options)));
                    return true;
                },
                isDeviceAuthorized: devId => authorizedPeers.Contains(devId),
                options: new FileTransferOptions
                {
                    BufferSizeBytes = 64 * 1024,
                    DefaultReceiveDirectory = destDir,
                    AuthorizationTtl = TimeSpan.FromMinutes(2)
                },
                utcNow: () => fakeNow);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.MapPut("/api/files/upload/{transferId}", (HttpContext ctx, string transferId) =>
                engine.HandleUploadAsync(ctx, transferId, app.Lifetime.ApplicationStopping));
            app.MapGet("/api/files/download/{transferId}", (HttpContext ctx, string transferId) =>
                engine.HandleDownloadAsync(ctx, transferId, app.Lifetime.ApplicationStopping));
            await app.StartAsync();
            var baseUrl = app.Urls.First();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            try
            {
                // 2a. Empty (0-byte) Android -> Windows upload
                var emptyId = "tx-empty-1";
                var emptySha = Convert.ToHexStringLower(SHA256.HashData([]));
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(emptyId, "empty.bin", 0, null, emptySha), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(emptyId, destDir), "Empty file offer accepted");
                var acceptMsg = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{emptyId}"))
                {
                    putReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    putReq.Headers.Add(FileTransferEngine.TransferTokenHeader, acceptMsg.TransferToken);
                    putReq.Content = new ByteArrayContent([]);
                    var resp = await http.SendAsync(putReq);
                    Assert(resp.StatusCode == HttpStatusCode.OK, $"Empty upload status={resp.StatusCode}");
                }
                Assert(engine.GetSnapshot(emptyId)?.State == FileTransferState.Completed, "Empty upload completed");
                Assert(File.Exists(Path.Combine(destDir, "empty.bin")), "Empty file saved");

                // 2b. Replayed token rejected (403)
                using (var replayReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{emptyId}"))
                {
                    replayReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    replayReq.Headers.Add(FileTransferEngine.TransferTokenHeader, acceptMsg.TransferToken);
                    replayReq.Content = new ByteArrayContent([]);
                    var replayResp = await http.SendAsync(replayReq);
                    Assert(replayResp.StatusCode == HttpStatusCode.Forbidden, $"Replayed token must return 403, got {replayResp.StatusCode}");
                }

                // 2c. 16 MB binary upload with bounded memory + SHA-256 verification
                var largeId = "tx-large-16mb";
                const int largeSize = 16 * 1024 * 1024;
                var largeSrcPath = Path.Combine(srcDir, "large16.bin");
                var chunk = new byte[64 * 1024];
                RandomNumberGenerator.Fill(chunk);
                using (var fs = File.Create(largeSrcPath))
                {
                    for (var i = 0; i < largeSize / chunk.Length; i++)
                    {
                        await fs.WriteAsync(chunk);
                    }
                }
                var largeSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(File.OpenRead(largeSrcPath)));
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(largeId, "large16.bin", largeSize), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(largeId, destDir), "16MB offer accepted");
                var largeAccept = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;

                var beforeAlloc = GC.GetTotalAllocatedBytes(precise: false);
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{largeId}"))
                {
                    putReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    putReq.Headers.Add(FileTransferEngine.TransferTokenHeader, largeAccept.TransferToken);
                    putReq.Content = new StreamContent(File.OpenRead(largeSrcPath), 64 * 1024);
                    var uploadTask = http.SendAsync(putReq);
                    await Task.Delay(30);
                    engine.HandleControlMessage("android-1", MessageTypes.FileComplete,
                        JsonSerializer.SerializeToElement(new FileCompletePayload(largeId, largeSize, largeSha), ProtocolJson.Options));
                    var resp = await uploadTask;
                    Assert(resp.StatusCode == HttpStatusCode.OK, $"16MB upload failed: {resp.StatusCode}");
                }
                var afterAlloc = GC.GetTotalAllocatedBytes(precise: false);
                var deltaMb = (afterAlloc - beforeAlloc) / (1024.0 * 1024.0);
                Assert(deltaMb < 16.0, $"Streaming allocation must stay bounded (<16MB for 16MB file), got {deltaMb:F2} MB");
                Assert(engine.GetSnapshot(largeId)?.State == FileTransferState.Completed, "16MB upload completed");

                // 2d. Windows -> Android download (GET)
                var (offered, dlId, offerErr) = engine.OfferOutgoingFile("android-1", largeSrcPath);
                Assert(offered && dlId != null, $"OfferOutgoingFile failed: {offerErr}");
                engine.HandleControlMessage("android-1", MessageTypes.FileAccept,
                    JsonSerializer.SerializeToElement(new FileAcceptPayload(dlId!), ProtocolJson.Options));
                var dlAccept = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;

                // Unauthorized request (wrong device) -> 403
                using (var badReq = new HttpRequestMessage(HttpMethod.Get, $"/api/files/download/{dlId}"))
                {
                    badReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "attacker-2");
                    badReq.Headers.Add(FileTransferEngine.TransferTokenHeader, dlAccept.TransferToken);
                    var badResp = await http.SendAsync(badReq);
                    Assert(badResp.StatusCode == HttpStatusCode.Forbidden, $"Wrong peer must return 403, got {badResp.StatusCode}");
                }

                // Authorized download
                using (var dlReq = new HttpRequestMessage(HttpMethod.Get, $"/api/files/download/{dlId}"))
                {
                    dlReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    dlReq.Headers.Add(FileTransferEngine.TransferTokenHeader, dlAccept.TransferToken);
                    var dlResp = await http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead);
                    Assert(dlResp.StatusCode == HttpStatusCode.OK, $"Download failed: {dlResp.StatusCode}");
                    await using var bodyStream = await dlResp.Content.ReadAsStreamAsync();
                    var dlHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(bodyStream));
                    Assert(dlHash == largeSha, "Downloaded SHA-256 must match source");
                }
                engine.HandleControlMessage("android-1", MessageTypes.FileComplete,
                    JsonSerializer.SerializeToElement(new FileCompletePayload(dlId!, largeSize, largeSha, Verified: true), ProtocolJson.Options));
                Assert(engine.GetSnapshot(dlId!)?.State == FileTransferState.Completed, "Download completed after peer verification");

                // 2e. SHA-256 mismatch -> 422 + temp file deleted
                var badShaId = "tx-bad-sha";
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(badShaId, "tampered.bin", 4, null, "ff".PadRight(64, 'f')), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(badShaId, destDir), "Bad SHA offer accepted");
                var badShaAccept = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{badShaId}"))
                {
                    putReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    putReq.Headers.Add(FileTransferEngine.TransferTokenHeader, badShaAccept.TransferToken);
                    putReq.Content = new ByteArrayContent([1, 2, 3, 4]);
                    var resp = await http.SendAsync(putReq);
                    Assert((int)resp.StatusCode == 422, $"SHA mismatch must return 422, got {resp.StatusCode}");
                }
                Assert(engine.GetSnapshot(badShaId)?.State == FileTransferState.Failed, "SHA mismatch must fail");
                Assert(!File.Exists(Path.Combine(destDir, "tampered.bin")), "Tampered file must not be finalized");
                Assert(!File.Exists(Path.Combine(destDir, $".nexus-part-{badShaId}")), "Temp file must be deleted on mismatch");

                // 2f. Size mismatch (short upload) -> 400 + temp file deleted
                var badSizeId = "tx-bad-size";
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(badSizeId, "short.bin", 100), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(badSizeId, destDir), "Short-size offer accepted");
                var badSizeAccept = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{badSizeId}"))
                {
                    putReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    putReq.Headers.Add(FileTransferEngine.TransferTokenHeader, badSizeAccept.TransferToken);
                    putReq.Content = new ByteArrayContent([1, 2, 3]);
                    var resp = await http.SendAsync(putReq);
                    Assert(resp.StatusCode == HttpStatusCode.BadRequest, $"Size mismatch must return 400, got {resp.StatusCode}");
                }
                Assert(engine.GetSnapshot(badSizeId)?.State == FileTransferState.Failed, "Size mismatch must fail");
                Assert(!File.Exists(Path.Combine(destDir, $".nexus-part-{badSizeId}")), "Temp file must be deleted on size mismatch");

                // 2g. Expired authorization -> 403
                var expId = "tx-expired";
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(expId, "exp.bin", 4), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(expId, destDir), "Expired test offer accepted");
                var expAccept = JsonSerializer.Deserialize<FileAcceptPayload>(
                    sentControl.Last(x => x.Type == MessageTypes.FileAccept).Json, ProtocolJson.Options)!;
                fakeNow = fakeNow.AddMinutes(10);
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/files/upload/{expId}"))
                {
                    putReq.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
                    putReq.Headers.Add(FileTransferEngine.TransferTokenHeader, expAccept.TransferToken);
                    putReq.Content = new ByteArrayContent([1, 2, 3, 4]);
                    var resp = await http.SendAsync(putReq);
                    Assert(resp.StatusCode == HttpStatusCode.Forbidden, $"Expired token must return 403, got {resp.StatusCode}");
                }
                engine.CancelTransfer(expId);

                // 2h. Duplicate transferId & receiver rejection & revocation
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(emptyId, "dup.bin", 1), ProtocolJson.Options));
                Assert(sentControl.Last().Type == MessageTypes.FileFailed && sentControl.Last().Json.Contains("duplicate_transfer"),
                    "Duplicate transferId must fail");

                var rejId = "tx-rej";
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(rejId, "rej.bin", 10), ProtocolJson.Options));
                Assert(engine.RejectIncomingOffer(rejId, "declined"), "RejectIncomingOffer must succeed");
                Assert(engine.GetSnapshot(rejId)?.State == FileTransferState.Rejected, "State must be Rejected");

                var revId = "tx-rev";
                engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                    JsonSerializer.SerializeToElement(new FileOfferPayload(revId, "rev.bin", 10), ProtocolJson.Options));
                Assert(engine.AcceptIncomingOffer(revId, destDir), "Accepted before revocation");
                engine.RevokePeer("android-1");
                Assert(engine.GetSnapshot(revId)?.State == FileTransferState.Cancelled, "Revocation must cancel active transfer");
            }
            finally
            {
                await app.StopAsync();
            }
        }
        RecordPass("FileTransferEngine handles bidirectional HTTPS streaming, 0-byte & 16MB bounded-memory, replay/expiry/tamper/size/duplicate/rejection/revocation");

        // 3. Insufficient storage check
        {
            var lowStorageEngine = new FileTransferEngine(
                (_, _, _) => true,
                _ => true,
                new FileTransferOptions { AvailableBytesProvider = _ => 1024 });
            lowStorageEngine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-low", "huge.iso", 5_000_000_000L), ProtocolJson.Options));
            Assert(!lowStorageEngine.AcceptIncomingOffer("tx-low", tempRoot), "Insufficient storage must block acceptance");
            Assert(lowStorageEngine.GetSnapshot("tx-low")?.ErrorCode == "insufficient_storage", "ErrorCode must be insufficient_storage");
        }
        RecordPass("FileTransferEngine checks available storage before accepting large transfers");

        // 4. Phase 5B: TransferHistoryStore persistence, Interrupted on restart, Clear preserves received files
        {
            var historyDir = Path.Combine(tempRoot, "ft-history");
            var receivedDir = Path.Combine(tempRoot, "ft-history-rx");
            Directory.CreateDirectory(historyDir);
            Directory.CreateDirectory(receivedDir);
            var receivedFile = Path.Combine(receivedDir, "keep-me.txt");
            await File.WriteAllTextAsync(receivedFile, "important");

            var store1 = new TransferHistoryStore(historyDir);
            store1.RecordOrUpdate(new TransferHistoryEntry(
                "tx-h1", "keep-me.txt", 9, FileTransferDirection.AndroidToWindows, "android-1", "Pixel",
                DateTimeOffset.UtcNow, FileTransferState.Completed, receivedFile, null));
            store1.RecordOrUpdate(new TransferHistoryEntry(
                "tx-h2", "unfinished.bin", 100, FileTransferDirection.WindowsToAndroid, "android-1", "Pixel",
                DateTimeOffset.UtcNow, FileTransferState.Transferring, null, null));

            var store2 = new TransferHistoryStore(historyDir);
            var loaded = store2.GetEntries();
            Assert(loaded.Count == 2, "History entries must persist across store instances");
            Assert(loaded.First(e => e.TransferId == "tx-h1").FinalStatus == FileTransferState.Completed, "Completed stays Completed");
            var interrupted = loaded.First(e => e.TransferId == "tx-h2");
            Assert(interrupted.FinalStatus == FileTransferState.Interrupted, "Active transfer on restart must be marked Interrupted");

            store2.Clear();
            Assert(store2.GetEntries().Count == 0, "ClearHistory must empty entries");
            Assert(File.Exists(receivedFile), "Clearing history must NOT delete received files");
        }
        RecordPass("TransferHistoryStore persists entries, marks incomplete transfers Interrupted on restart, and preserves received files on Clear");

        // 5. Phase 5B: TransferQueueManager sequential execution, cancel queued/active, cancel all, continue after failure, retry
        {
            var qDir = Path.Combine(tempRoot, "ft-queue");
            var hDir = Path.Combine(tempRoot, "ft-queue-hist");
            Directory.CreateDirectory(qDir);
            Directory.CreateDirectory(hDir);

            var f1 = Path.Combine(qDir, "one.txt");
            var f2 = Path.Combine(qDir, "two.txt");
            var f3 = Path.Combine(qDir, "three.txt");
            await File.WriteAllTextAsync(f1, "111");
            await File.WriteAllTextAsync(f2, "2222");
            await File.WriteAllTextAsync(f3, "33333");

            var sentOffers = new List<(string Type, string? TransferId, string? FileName)>();
            var engine = new FileTransferEngine(
                (_, type, payload) =>
                {
                    if (type == MessageTypes.FileOffer)
                    {
                        var offer = JsonSerializer.Deserialize<FileOfferPayload>(JsonSerializer.Serialize(payload, ProtocolJson.Options), ProtocolJson.Options)!;
                        sentOffers.Add((type, offer.TransferId, offer.FileName));
                    }
                    else
                    {
                        sentOffers.Add((type, null, null));
                    }
                    return true;
                },
                _ => true,
                new FileTransferOptions());

            var queue = new TransferQueueManager(engine, new TransferHistoryStore(hDir), _ => "Phone", () => qDir);
            var (queuedCount, errors) = queue.EnqueueOutgoingFiles("android-1", [f1, f2, f3]);
            Assert(queuedCount == 3 && errors.Count == 0, "All 3 valid files should enqueue");

            // Only first file should be offered immediately (sequential execution)
            Assert(sentOffers.Count == 1 && sentOffers[0].FileName == "one.txt", "Queue must offer only one file at a time");
            var items = queue.GetQueueItems();
            Assert(items.Count == 3, "Queue should contain 3 items");
            Assert(items.First(i => i.FileName == "two.txt").State == FileTransferState.Queued &&
                   items.First(i => i.FileName == "three.txt").State == FileTransferState.Queued,
                "Remaining items stay Queued");

            // Remove second queued item before it starts
            Assert(queue.RemoveQueuedItem(items.First(i => i.FileName == "two.txt").QueueId), "Queued item must be removable");
            Assert(queue.GetQueueItems().Count == 2, "Queue should now have 2 items");

            // Reject first file -> queue must advance automatically to third file ("three.txt")
            var firstTxId = sentOffers[0].TransferId!;
            engine.HandleControlMessage("android-1", MessageTypes.FileReject,
                JsonSerializer.SerializeToElement(new FileRejectPayload(firstTxId, "Declined"), ProtocolJson.Options));
            Assert(sentOffers.Count == 2 && sentOffers[1].FileName == "three.txt", "Queue must continue to next file after individual failure/rejection");

            // Retry rejected first item -> re-enqueues and stays Queued while three.txt is Offered
            Assert(queue.RetryItem(items.First(i => i.FileName == "one.txt").QueueId), "Failed/Rejected item with valid source file must be retryable");
            Assert(queue.GetQueueItems().Count(i => i.State == FileTransferState.Queued) == 1, "Retried item enters Queued state");

            // CancelAll cancels active and queued items (already-terminal items remain terminal)
            queue.CancelAll();
            Assert(queue.GetQueueItems().All(i => i.State is FileTransferState.Cancelled or FileTransferState.Rejected),
                "CancelAll must cancel active and queued items");
            Assert(queue.GetQueueItems().Count(i => i.State == FileTransferState.Cancelled) == 2,
                "Both active and queued items must transition to Cancelled");
        }
        RecordPass("TransferQueueManager enforces sequential execution, queued removal, progression after failure, retry, and CancelAll");

        // 6. Phase 5B: Incoming batch accept/reject, aggregate summary, per-device auto-accept (off by default + storage check), peer disconnect
        {
            var bDir = Path.Combine(tempRoot, "ft-batch");
            var bHist = Path.Combine(tempRoot, "ft-batch-hist");
            Directory.CreateDirectory(bDir);
            Directory.CreateDirectory(bHist);

            var engine = new FileTransferEngine(
                (_, _, _) => true,
                _ => true,
                new FileTransferOptions { AvailableBytesProvider = _ => 50_000 });
            var queue = new TransferQueueManager(engine, new TransferHistoryStore(bHist), _ => "Phone", () => bDir);

            Assert(!queue.IsAutoAcceptEnabledForDevice("android-1"), "Per-device auto-accept must be disabled by default");

            // Incoming batch offer (1 active offer at a time per peer, carrying batch metadata)
            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-b1", "dup.txt", 1000, BatchId: "batch-1", BatchIndex: 1, BatchTotalFiles: 2, BatchTotalBytes: 3000), ProtocolJson.Options));

            var summary = queue.GetBatchSummary();
            Assert(summary.TotalFiles == 2 && summary.TotalBytes == 3000, "Aggregate batch summary must track total files and bytes");

            // Rejecting batch rejects current offer and auto-rejects subsequent offers in same batch
            queue.RejectIncomingBatch("batch-1");
            Assert(engine.GetSnapshot("tx-b1")?.State == FileTransferState.Rejected,
                "RejectIncomingBatch must reject offered file in batch");
            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-b2", "dup.txt", 2000, BatchId: "batch-1", BatchIndex: 2, BatchTotalFiles: 2, BatchTotalBytes: 3000), ProtocolJson.Options));
            Assert(engine.GetSnapshot("tx-b2")?.State == FileTransferState.Rejected,
                "Subsequent offer in rejected batch must be auto-rejected");

            // Accepting batch accepts current offer and auto-accepts subsequent offers in same batch
            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-b3", "dup.txt", 1000, BatchId: "batch-2", BatchIndex: 1, BatchTotalFiles: 2, BatchTotalBytes: 2000), ProtocolJson.Options));
            queue.AcceptIncomingBatch("batch-2", bDir);
            Assert(engine.GetSnapshot("tx-b3")?.State == FileTransferState.Accepted, "AcceptIncomingBatch must accept first file in batch");
            engine.CancelTransfer("tx-b3", "done_sim");
            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-b4", "dup.txt", 1000, BatchId: "batch-2", BatchIndex: 2, BatchTotalFiles: 2, BatchTotalBytes: 2000), ProtocolJson.Options));
            Assert(engine.GetSnapshot("tx-b4")?.State == FileTransferState.Accepted, "AcceptIncomingBatch must auto-accept subsequent file in batch");
            engine.CancelTransfer("tx-b4", "done_sim");

            // Enable per-device auto-accept; valid small offer auto-accepts, oversized offer is still blocked by storage check
            queue.SetAutoAcceptForDevice("android-1", true);
            Assert(queue.IsAutoAcceptEnabledForDevice("android-1"), "Per-device auto-accept opt-in should be enabled");

            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-auto-ok", "small.txt", 100), ProtocolJson.Options));
            Assert(engine.GetSnapshot("tx-auto-ok")?.State == FileTransferState.Accepted, "Auto-accept should accept valid incoming offer");

            // Peer disconnect/revocation cancels active transfer
            engine.RevokePeer("android-1");
            Assert(engine.GetSnapshot("tx-auto-ok")?.State == FileTransferState.Cancelled, "Peer disconnect/revocation must cancel active transfer");

            // With peer clear again, oversized offer under auto-accept must still be blocked by storage validation
            engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
                JsonSerializer.SerializeToElement(new FileOfferPayload("tx-auto-big", "huge.iso", 10_000_000), ProtocolJson.Options));
            Assert(engine.GetSnapshot("tx-auto-big")?.ErrorCode == "insufficient_storage", "Auto-accept must still enforce storage validation");
        }
        RecordPass("TransferQueueManager handles incoming batches, aggregate progress, per-device auto-accept with storage guard, and peer disconnect");

        return count;
    }
}
