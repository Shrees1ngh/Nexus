using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Core.Protocol;
using Nexus.Runtime.PcStorage;

internal static class PcStorageEngineTests
{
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
        using var engine = new PcStorageEngine(
            sendControlMessage: (_, _, _, payload) =>
            {
                responseSignal.TrySetResult(payload);
                return true;
            },
            enqueueFiles: (_, paths, batchId, maxItems) =>
            {
                queuedPaths.AddRange(paths);
                queuedBatchId = batchId;
                queuedMaxItems = maxItems;
                return (QueuedCount: paths.Count, Errors: Array.Empty<string>());
            },
            getRoots: () => [storageRoot]);

        engine.HandleIncomingControlMessage(
            "android-test",
            "session-test",
            MessageTypes.PcStorageListRequest,
            JsonSerializer.SerializeToElement(new PhoneStorageListRequestPayload("", "list-1"), ProtocolJson.Options));
        var rootResponse = (PhoneStorageListResponsePayload)await responseSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        assert(rootResponse.Success && rootResponse.RequestId == "list-1" &&
               rootResponse.Entries.Count == 1 && rootResponse.Entries[0].Path == Path.GetFullPath(storageRoot) &&
               !rootResponse.Entries[0].Name.Contains('\\') && !rootResponse.Entries[0].Name.Contains('/'),
            "PC storage root listing must return a display-safe drive label and only the configured accessible root.");

        responseSignal = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.HandleIncomingControlMessage(
            "android-test",
            "session-test",
            MessageTypes.PcStorageDownloadRequest,
            JsonSerializer.SerializeToElement(
                new PhoneStorageDownloadRequestPayload(filePath, [filePath], "requested-batch-123"),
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

        pass("PC storage browse and download requests validate roots and preserve transfer batch IDs");
    }
}
