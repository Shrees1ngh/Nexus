using System.Text.Json;
using Nexus.Core.Protocol;

internal static class PhoneStorageProtocolTests
{
    public static void RunAll(Action<string, Action> runTest, Action<bool, string> assert)
    {
        runTest("phone.storage.v1 reads the shared Android/Windows directory fixture", () =>
        {
            var raw = File.ReadAllText(Path.Combine(FindFixturesDir(), "phone-storage-list-response-v1.json"));
            var envelope = JsonSerializer.Deserialize<ProtocolEnvelope>(raw, ProtocolJson.Options);
            assert(envelope?.Type == MessageTypes.PhoneStorageListResponse, "Expected phone.storage.list.response");

            var response = envelope!.Payload!.Value.Deserialize<PhoneStorageListResponsePayload>(ProtocolJson.Options);
            assert(response is not null, "Directory response payload should deserialize");
            assert(response!.Path == "DCIM" && response.ParentPath == string.Empty, "Expected DCIM path and parent");
            assert(response.RequestId == "list-1" && response.TotalChunks == 1, "Expected matching request and chunk metadata");
            assert(response.Entries.Count == 2, "Expected directory and file entries");
            assert(response.Entries[1].Name == "photo.jpg" && response.Entries[1].MimeType == "image/jpeg",
                "Expected file name, extension, and MIME type");
        });

        runTest("storage protocol names, camelCase fields, and bounds match Android", () =>
        {
            assert(MessageTypes.PhoneStorageAccessRequest == "phone.storage.access.request", "Access request name must match Android");
            assert(MessageTypes.PhoneStorageAccessStatus == "phone.storage.access.status", "Access status name must match Android");
            assert(MessageTypes.PhoneStorageListRequest == "phone.storage.list.request", "List request name must match Android");
            assert(MessageTypes.PhoneStorageListCancel == "phone.storage.list.cancel", "List cancel name must match Android");
            assert(MessageTypes.PhoneStorageListResponse == "phone.storage.list.response", "List response name must match Android");
            assert(MessageTypes.PhoneStorageDownloadRequest == "phone.storage.download.request", "Download request name must match Android");
            assert(MessageTypes.PhoneStorageDownloadResponse == "phone.storage.download.response", "Download response name must match Android");

            var requestJson = JsonSerializer.Serialize(
                new PhoneStorageListRequestPayload("DCIM", "req-1"),
                ProtocolJson.Options);
            assert(requestJson == """{"path":"DCIM","requestId":"req-1"}""", "List request must use Android camelCase JSON");

            var cancelJson = JsonSerializer.Serialize(
                new PhoneStorageListCancelPayload("req-1"),
                ProtocolJson.Options);
            assert(cancelJson == """{"requestId":"req-1"}""", "List cancellation must use Android camelCase JSON");

            var responseJson = JsonSerializer.Serialize(
                new PhoneStorageDownloadResponsePayload("DCIM/photo.jpg", true, "Queued 1 item.", "batch-1", 1),
                ProtocolJson.Options);
            assert(responseJson ==
                """{"path":"DCIM/photo.jpg","accepted":true,"message":"Queued 1 item.","batchId":"batch-1","queuedCount":1}""",
                "Download response must use Android camelCase JSON");

            assert(PhoneStorageProtocolBounds.MaxEnvelopeBytes == 16 * 1024, "Envelope bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxPathLength == 512, "Path bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxEntriesPerChunk == 30, "Chunk entry bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxListResponsePayloadBytes == 12 * 1024, "Response size bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxDirectoryChunks == 1024, "Directory chunk bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxDownloadPathsPerRequest == 128, "Download selection bound must match Android");
            assert(PhoneStorageProtocolBounds.MaxRecursiveItems == 256, "Recursive download bound must match Android");

            assert(MessageTypes.PcStorageListRequest == "pc.storage.list.request", "PC list request name must match Android");
            assert(MessageTypes.PcStorageListResponse == "pc.storage.list.response", "PC list response name must match Android");
            assert(MessageTypes.PcStorageDownloadRequest == "pc.storage.download.request", "PC download request name must match Android");
            assert(MessageTypes.PcStorageDownloadResponse == "pc.storage.download.response", "PC download response name must match Android");
            assert(Capabilities.PcStorageV1 == "pc.storage.v1", "PC storage capability name must match Android");
            assert(MessageTypes.PhoneGalleryListRequest == "phone.gallery.list.request", "Gallery list request name must match Android");
            assert(MessageTypes.PhoneGalleryThumbnailResponse == "phone.gallery.thumbnail.response", "Gallery thumbnail response name must match Android");
            assert(MessageTypes.PhoneGalleryTransferRequest == "phone.gallery.transfer.request", "Gallery transfer request name must match Android");
            assert(Capabilities.PhoneGalleryV1 == "phone.gallery.v1", "Gallery capability name must match Android");
            assert(PhoneGalleryProtocolBounds.MaxPageSize == 20, "Gallery page bound must match Android");
            assert(PhoneGalleryProtocolBounds.MaxAlbums == 40, "Gallery album bound must match Android");
            assert(PhoneGalleryProtocolBounds.MaxThumbnailBytes == 8 * 1024, "Gallery thumbnail bound must match Android");
            assert(PhoneGalleryProtocolBounds.MaxTransferItems == 20, "Gallery transfer bound must match Android");

            var pcRequestJson = JsonSerializer.Serialize(
                new PhoneStorageListRequestPayload(@"C:\", "pc-req-1"),
                ProtocolJson.Options);
            assert(pcRequestJson == """{"path":"C:\\","requestId":"pc-req-1"}""",
                "PC list request must reuse the Android camelCase storage payload.");
            var pcDownloadJson = JsonSerializer.Serialize(
                new PhoneStorageDownloadRequestPayload(@"C:\Users\report.pdf", [@"C:\Users\report.pdf"], "pc-batch-1"),
                ProtocolJson.Options);
            assert(pcDownloadJson ==
                """{"path":"C:\\Users\\report.pdf","paths":["C:\\Users\\report.pdf"],"batchId":"pc-batch-1"}""",
                "PC download request must reuse the Android camelCase storage payload.");
        });
    }

    private static string FindFixturesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "protocol", "fixtures");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate protocol/fixtures directory.");
    }
}
