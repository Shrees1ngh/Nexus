using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace Nexus.Desktop.Services;

public sealed record ExplorerShare(Guid Id, string[] Paths)
{
    public const int MaxFiles = 32;
    private const int MaxMessageBytes = 256 * 1024;

    public static ExplorerShare? Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "--share") return null;
        var request = new ExplorerShare(Guid.NewGuid(), args[1..]);
        return request.Validated();
    }

    public ExplorerShare Validated()
    {
        if (Id == Guid.Empty || Paths is not { Length: > 0 and <= MaxFiles })
            throw new InvalidDataException($"Select between 1 and {MaxFiles} files.");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 32767)
                throw new InvalidDataException("A selected path is invalid.");
            var local = path.StartsWith(@"\\?\") ? path[4..] : path;
            if (local.Length < 3 || !char.IsAsciiLetter(local[0]) || local[1] != ':' ||
                local[2] != '\\' || local.AsSpan(2).Contains(':') || local.Any(char.IsControl))
                throw new InvalidDataException("Select regular files on a local or mounted drive.");
            var full = Path.GetFullPath(path);
            var file = new FileInfo(full);
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new InvalidDataException("A selected file is missing or unavailable.");
            using var readable = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _ = readable.Length;
            files.Add(full);
        }
        return this with { Paths = files.ToArray() };
    }

    public async Task ForwardAsync(string pipeName, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        if (bytes.Length > MaxMessageBytes) throw new InvalidDataException("File selection is too large.");
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(ct);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await client.WriteAsync(header, ct);
        await client.WriteAsync(bytes, ct);
        var ack = new byte[1];
        await client.ReadExactlyAsync(ack, ct);
        if (ack[0] != 1) throw new IOException("Nexus could not display this selection.");
    }

    public static async Task ListenAsync(string pipeName, Action<ExplorerShare> receive, CancellationToken stop)
    {
        var seen = new Queue<Guid>();
        while (!stop.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var header = new byte[4];
                await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                var size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size is <= 0 or > MaxMessageBytes) continue;
                var payload = new byte[size];
                await pipe.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                var request = JsonSerializer.Deserialize<ExplorerShare>(payload)?.Validated();
                if (request == null) continue;
                if (!seen.Contains(request.Id))
                {
                    receive(request);
                    seen.Enqueue(request.Id);
                    if (seen.Count > 128) seen.Dequeue();
                }
                await pipe.WriteAsync(new byte[] { 1 }, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or JsonException or InvalidDataException or OperationCanceledException or NotSupportedException)
            {
                // Closing this client rejects its request. The next connection gets a fresh deadline.
            }
        }
    }
}
