using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Core.Protocol;
using Nexus.Runtime.PcStorage;
using Nexus.Host.Transfers;
using Microsoft.AspNetCore.Http;

internal static class PcStorageEngineTests
{
    private sealed class PausedStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    public static async Task RunAllAsync(
        string tempRoot,
        Action<string> pass,
        Action<bool, string> assert)
    {
        var storageRoot = Path.Combine(tempRoot, $"pc_storage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageRoot);
        var filePath = Path.Combine(storageRoot, "sample.txt");
        await File.WriteAllTextAsync(filePath, "Nexus local transfer");

        var responseSignal = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedPaths = new List<string>();
        var queuedBatchId = string.Empty;
        var queuedMaxItems = 0;
        var grant = new StorageGrant(StorageAccess.Off);
        using var engine = new PcStorageEngine(
            sendControlMessage: (_, _, _, payload) =>
            {
                responseSignal.TrySetResult(payload);
                return true;
            },
            enqueueFiles: (_, paths, batchId, maxItems, _) =>
            {
                queuedPaths.AddRange(paths);
                queuedBatchId = batchId;
                queuedMaxItems = maxItems;
                return (QueuedCount: paths.Count, Errors: Array.Empty<string>());
            },
            authorize: (id, _) => id == "android-test" ? grant : new StorageGrant(StorageAccess.Off));

        async Task<PhoneStorageListResponsePayload> Browse(string path, string id = "android-test")
        {
            responseSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.HandleIncomingControlMessage(id, "session-test", MessageTypes.PcStorageListRequest,
                JsonSerializer.SerializeToElement(new PhoneStorageListRequestPayload(path, "check"), ProtocolJson.Options));
            return (PhoneStorageListResponsePayload)await responseSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        assert((await Browse("")).ErrorCode == "storage_disabled", "Default storage denial");
        var enabled = new StorageAccess(true, false, []);
        grant = new(enabled);
        assert((await Browse("")).Entries.Count == 0, "No implicit grants");
        grant = new(enabled.Add(storageRoot));
        var alias = grant.Access.Folders.Single().Alias;
        assert(!(await Browse(alias, "other")).Success, "Device isolation");
        assert(!(await Browse(storageRoot)).Success, "Physical paths rejected");
        assert(!(await Browse(alias + "suffix")).Success, "Prefix collision rejected");
        assert((await Browse(alias)).Entries.Single().Path == Path.Combine(alias, "sample.txt"), "Virtual listing");
        Directory.CreateDirectory(Path.Combine(storageRoot, "sub"));
        assert((await Browse(Path.Combine(alias, "sub"))).Success, "Authorized subdirectory");
        responseSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.HandleIncomingControlMessage(
            "android-test",
            "session-test",
            MessageTypes.PcStorageListRequest,
            JsonSerializer.SerializeToElement(new PhoneStorageListRequestPayload("", "list-1"), ProtocolJson.Options));
        var rootResponse = (PhoneStorageListResponsePayload)await responseSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        assert(rootResponse.Success && rootResponse.RequestId == "list-1" &&
               rootResponse.Entries.Count == 1 && rootResponse.Entries[0].Path == alias &&
               !rootResponse.Entries[0].Name.Contains('\\') && !rootResponse.Entries[0].Name.Contains('/'),
            "PC storage root listing must return a display-safe drive label and only the configured accessible root.");

        responseSignal = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.HandleIncomingControlMessage(
            "android-test",
            "session-test",
            MessageTypes.PcStorageDownloadRequest,
            JsonSerializer.SerializeToElement(
                new PhoneStorageDownloadRequestPayload(Path.Combine(alias, "sample.txt"), [Path.Combine(alias, "sample.txt")], "requested-batch-123"),
                ProtocolJson.Options));
        var downloadResponse = (PhoneStorageDownloadResponsePayload)await responseSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        assert(downloadResponse.Accepted && downloadResponse.BatchId == "requested-batch-123" &&
               queuedBatchId == "requested-batch-123" &&
               queuedMaxItems == PhoneStorageProtocolBounds.MaxRecursiveItems &&
               queuedPaths.SequenceEqual([Path.GetFullPath(filePath)]),
            "PC downloads must preserve batch correlation, enforce the recursive item bound, and queue the validated path.");

        var outsidePath = Path.Combine(storageRoot, "..", "outside.txt");
        File.WriteAllText(outsidePath, "outside");
        responseSignal = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedCountBeforeInvalidRequest = queuedPaths.Count;
        engine.HandleIncomingControlMessage(
            "android-test",
            "session-test",
            MessageTypes.PcStorageDownloadRequest,
            JsonSerializer.SerializeToElement(
                new PhoneStorageDownloadRequestPayload(outsidePath, [outsidePath], "requested-batch-456"),
                ProtocolJson.Options));
        var rejectedResponse = (PhoneStorageDownloadResponsePayload)await responseSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        assert(!rejectedResponse.Accepted && queuedPaths.Count == queuedCountBeforeInvalidRequest,
            "PC downloads must reject paths outside the allowed drive roots.");

        foreach (var suffix in new[] { @"\..\outside.txt", @"\sample.txt:stream", @"\\server\share", @"\.", @"\sub\..\sub" })
        {
            var denied = await Browse(alias + suffix);
            assert(!denied.Success && denied.Entries.Count == 0 && denied.Path == "", "Denied path leaks no metadata");
        }
        FileAcceptPayload? accepted = null;
        var transfers = new FileTransferEngine((_, _, payload) =>
        {
            if (payload is FileAcceptPayload accept) accepted = accept;
            return true;
        }, _ => true);
        var queue = new TransferQueueManager(transfers, new TransferHistoryStore(tempRoot));
        var active = new StorageGrant(grant.Access);
        assert(queue.EnqueueOutgoingFiles("android-test", [filePath], grant: active).QueuedCount == 1,
            "Authorized request reaches transfer engine");
        assert(transfers.GetSnapshots().Single().State == FileTransferState.Offered, "Offered transfer is active");
        var transfer = transfers.GetSnapshots().Single();
        transfers.HandleControlMessage("android-test", MessageTypes.FileAccept,
            JsonSerializer.SerializeToElement(new FileAcceptPayload(transfer.TransferId), ProtocolJson.Options));
        var http = new DefaultHttpContext();
        http.Request.Headers[FileTransferEngine.DeviceIdHeader] = "android-test";
        http.Request.Headers[FileTransferEngine.TransferTokenHeader] = accepted!.TransferToken;
        var stream = new PausedStream();
        http.Response.Body = stream;
        var download = transfers.HandleDownloadAsync(http, transfer.TransferId, default);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.RevokeStorage(active);
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        assert(stream.Length == 0, "Revocation interrupts in-progress HTTP response");
        var replay = new DefaultHttpContext();
        replay.Request.Headers[FileTransferEngine.DeviceIdHeader] = "android-test";
        replay.Request.Headers[FileTransferEngine.TransferTokenHeader] = accepted.TransferToken;
        await transfers.HandleDownloadAsync(replay, transfer.TransferId, default);
        assert(replay.Response.StatusCode == 403, "Revoked token cannot be reused");
        assert(transfers.GetSnapshots().Single().State == FileTransferState.Cancelled && active.Token.IsCancellationRequested,
            "Revocation cancels pending offer and stream token");
        assert(queue.EnqueueOutgoingFiles("android-test", [filePath], grant: active).QueuedCount == 0,
            "Revoked grant cannot queue more files");
        assert(queue.EnqueueOutgoingFiles("android-test", [filePath]).QueuedCount == 1, "Manual sharing remains available");
        queue.CancelAll();
        var external = Directory.CreateDirectory(Path.Combine(tempRoot, "unshared"));
        await File.WriteAllTextAsync(Path.Combine(external.FullName, "private.txt"), "synthetic");
        var link = Path.Combine(storageRoot, "link");
        try
        {
            Directory.CreateSymbolicLink(link, external.FullName);
            assert(!(await Browse(Path.Combine(alias, "link"))).Success &&
                !(await Browse(alias)).Entries.Any(e => e.Name == "link"), "Link must be inaccessible and hidden");
            pass("PC storage rejects symbolic links");
        }
        catch (Exception error) when (error is UnauthorizedAccessException ||
            error is IOException && (error.HResult & 0xffff) == 1314)
        {
            // Developer Mode is optional. Junctions exercise the same reparse-point boundary.
            var start = new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                    "New-Item -ItemType Junction -Path $env:NEXUS_TEST_LINK -Target $env:NEXUS_TEST_TARGET -ErrorAction Stop | Out-Null" }
            };
            start.Environment["NEXUS_TEST_LINK"] = link;
            start.Environment["NEXUS_TEST_TARGET"] = external.FullName;
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            assert(process.ExitCode == 0 && Directory.Exists(link), "Synthetic junction created");
            assert(!(await Browse(Path.Combine(alias, "link"))).Success &&
                !(await Browse(alias)).Entries.Any(e => e.Name == "link"), "Junction must be inaccessible and hidden");
            pass("PC storage rejects junctions (symlink privilege unavailable)");
        }
        var renamed = storageRoot + "-renamed";
        Directory.Move(storageRoot, renamed);
        Directory.CreateDirectory(storageRoot);
        assert(!(await Browse(alias)).Success, "Replaced root must not inherit authorization");
        grant.Revoke();
        assert(!(await Browse(alias)).Success, "Revocation prevents access");
        pass("PC storage browse and download requests validate roots and preserve transfer batch IDs");
    }
}
