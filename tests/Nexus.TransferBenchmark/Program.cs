using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Nexus.Core.Protocol;
using Nexus.Host.Transfers;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Benchmark requires Windows.");
    return 1;
}

var include5Gb = args.Contains("--5gb", StringComparer.OrdinalIgnoreCase);
var root = Path.Combine(Path.GetTempPath(), $"nexus_bench_{Guid.NewGuid():N}");
Directory.CreateDirectory(root);

try
{
    // Ephemeral TLS cert (same ECDSA P-256 + TLS 1.2/1.3 path as production)
    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var certReq = new CertificateRequest("CN=nexus-bench", ecdsa, HashAlgorithmName.SHA256);
    using var cert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
    var pfxBytes = cert.Export(X509ContentType.Pfx);
    using var serverCert = X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);

    Console.WriteLine("=== Nexus Loopback Transfer Benchmark (HTTPS TLS) ===");
    Console.WriteLine($"Environment: .NET {Environment.Version}, CPU cores={Environment.ProcessorCount}");
    Console.WriteLine();

    // 1. Buffer size sweep on 100 MiB (Upload PUT over TLS)
    int[] bufferSizes = [64 * 1024, 128 * 1024, 256 * 1024, 512 * 1024];
    const long size100MiB = 100L * 1024 * 1024;
    var src100 = Path.Combine(root, "src-100m.bin");
    var sha100 = CreatePatternFile(src100, size100MiB);

    Console.WriteLine("--- Buffer Size Sweep (100 MiB HTTPS PUT Upload) ---");
    Console.WriteLine("BufferKiB | ElapsedMs | ThroughputMiBs | CpuMs  | PeakWorkingSetMiB | Gen0/1/2");
    foreach (var bufSize in bufferSizes)
    {
        var r = await RunUploadBenchmarkAsync(root, serverCert, src100, size100MiB, sha100, bufSize);
        Console.WriteLine($"{bufSize / 1024,9} | {r.ElapsedMs,9:F1} | {r.ThroughputMiBs,14:F1} | {r.CpuMs,6:F0} | {r.PeakWorkingSetMiB,17:F1} | {r.Gen0}/{r.Gen1}/{r.Gen2}");
    }

    Console.WriteLine();
    Console.WriteLine("--- File Size Scaling (Default Buffer, HTTPS PUT Upload & GET Download) ---");
    Console.WriteLine("SizeLabel | Direction | ElapsedMs | ThroughputMiBs | CpuMs  | PeakWorkingSetMiB | Gen0/1/2");

    var defaultBuf = new FileTransferOptions().BufferSizeBytes;
    var sizes = new List<(string Label, long Bytes)>
    {
        ("1 MiB", 1L * 1024 * 1024),
        ("100 MiB", 100L * 1024 * 1024),
        ("1 GiB", 1024L * 1024 * 1024)
    };
    if (include5Gb)
    {
        sizes.Add(("5 GiB", 5L * 1024 * 1024 * 1024));
    }

    foreach (var (label, bytes) in sizes)
    {
        var filePath = bytes == size100MiB ? src100 : Path.Combine(root, $"src-{label.Replace(" ", "")}.bin");
        var sha = bytes == size100MiB ? sha100 : CreatePatternFile(filePath, bytes);

        var up = await RunUploadBenchmarkAsync(root, serverCert, filePath, bytes, sha, defaultBuf);
        Console.WriteLine($"{label,9} | {"Upload",9} | {up.ElapsedMs,9:F1} | {up.ThroughputMiBs,14:F1} | {up.CpuMs,6:F0} | {up.PeakWorkingSetMiB,17:F1} | {up.Gen0}/{up.Gen1}/{up.Gen2}");

        var down = await RunDownloadBenchmarkAsync(root, serverCert, filePath, bytes, sha, defaultBuf);
        Console.WriteLine($"{label,9} | {"Download",9} | {down.ElapsedMs,9:F1} | {down.ThroughputMiBs,14:F1} | {down.CpuMs,6:F0} | {down.PeakWorkingSetMiB,17:F1} | {down.Gen0}/{down.Gen1}/{down.Gen2}");

        if (filePath != src100 && File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    // 3. Hashing & Checkpoint overhead
    Console.WriteLine();
    Console.WriteLine("--- Hashing & Checkpoint Store Overhead ---");
    var cpDir = Path.Combine(root, "cp-bench");
    var cpStore = new TransferCheckpointStore(cpDir);
    var swCp = Stopwatch.StartNew();
    for (var i = 0; i < 250; i++)
    {
        cpStore.Upsert(new TransferCheckpoint("tx-bench", "android-1", "Pixel", FileTransferDirection.AndroidToWindows, "big.bin", 1_000_000_000L, i * 4L * 1024 * 1024, FileTransferState.Transferring));
    }
    swCp.Stop();
    Console.WriteLine($"250 checkpoint Upserts: {swCp.Elapsed.TotalMilliseconds:F1} ms ({swCp.Elapsed.TotalMilliseconds / 250.0:F2} ms/write)");

    var swHash = Stopwatch.StartNew();
    _ = HashFile(src100, defaultBuf);
    swHash.Stop();
    Console.WriteLine($"100 MiB SHA-256 stream ({defaultBuf / 1024} KiB buf): {swHash.Elapsed.TotalMilliseconds:F1} ms ({(100.0 / swHash.Elapsed.TotalSeconds):F1} MiB/s)");
}
finally
{
    try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
}
return 0;

static string CreatePatternFile(string path, long sizeBytes)
{
    var buf = new byte[1024 * 1024];
    for (var i = 0; i < buf.Length; i++) buf[i] = (byte)(i * 31 + 7);
    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.SequentialScan);
    long remaining = sizeBytes;
    while (remaining > 0)
    {
        var chunk = (int)Math.Min(buf.Length, remaining);
        hasher.AppendData(buf, 0, chunk);
        fs.Write(buf, 0, chunk);
        remaining -= chunk;
    }
    fs.Flush();
    return Convert.ToHexStringLower(hasher.GetHashAndReset());
}

static string HashFile(string path, int bufSize)
{
    var buf = new byte[bufSize];
    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufSize, FileOptions.SequentialScan);
    while (true)
    {
        var n = fs.Read(buf, 0, buf.Length);
        if (n <= 0) break;
        hasher.AppendData(buf, 0, n);
    }
    return Convert.ToHexStringLower(hasher.GetHashAndReset());
}

static async Task<BenchResult> RunUploadBenchmarkAsync(
    string root,
    X509Certificate2 serverCert,
    string srcPath,
    long sizeBytes,
    string expectedSha,
    int bufferSize)
{
    var destDir = Path.Combine(root, $"up-{Guid.NewGuid():N}");
    var cpDir = Path.Combine(root, $"cp-{Guid.NewGuid():N}");
    Directory.CreateDirectory(destDir);
    var cpStore = new TransferCheckpointStore(cpDir);
    FileAcceptPayload? acceptPayload = null;

    var engine = new FileTransferEngine(
        (_, type, payload) =>
        {
            if (type == MessageTypes.FileAccept)
            {
                acceptPayload = JsonSerializer.Deserialize<FileAcceptPayload>(
                    JsonSerializer.Serialize(payload, ProtocolJson.Options), ProtocolJson.Options);
            }
            return true;
        },
        dev => dev == "android-1",
        new FileTransferOptions { BufferSizeBytes = bufferSize, DefaultReceiveDirectory = destDir },
        checkpointStore: cpStore);

    var builder = WebApplication.CreateBuilder();
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.UseHttps(serverCert));
    });
    var app = builder.Build();
    app.MapPut("/api/files/upload/{transferId}", (HttpContext ctx, string transferId) =>
        engine.HandleUploadAsync(ctx, transferId, app.Lifetime.ApplicationStopping));
    await app.StartAsync();

    try
    {
        var txId = $"up-{Guid.NewGuid():N}";
        engine.HandleControlMessage("android-1", MessageTypes.FileOffer,
            JsonSerializer.SerializeToElement(new FileOfferPayload(txId, "bench.bin", sizeBytes), ProtocolJson.Options));
        if (!engine.AcceptIncomingOffer(txId, destDir) || acceptPayload?.TransferToken is null)
            throw new InvalidOperationException("Accept failed");
        engine.HandleControlMessage("android-1", MessageTypes.FileComplete,
            JsonSerializer.SerializeToElement(new FileCompletePayload(txId, sizeBytes, expectedSha), ProtocolJson.Options));

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var g0 = GC.CollectionCount(0);
        var g1 = GC.CollectionCount(1);
        var g2 = GC.CollectionCount(2);
        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();

        await using var fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var req = new HttpRequestMessage(HttpMethod.Put, $"{app.Urls.First()}/api/files/upload/{txId}");
        req.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
        req.Headers.Add(FileTransferEngine.TransferTokenHeader, acceptPayload.TransferToken);
        req.Content = new StreamContent(fs, bufferSize);
        req.Content.Headers.ContentLength = sizeBytes;
        var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        sw.Stop();
        var cpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
        var peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        var mibs = (sizeBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
        return new BenchResult(sw.Elapsed.TotalMilliseconds, mibs, cpuMs, peakMb,
            GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2);
    }
    finally
    {
        await app.StopAsync();
        await app.DisposeAsync();
        try { Directory.Delete(destDir, true); } catch { }
        try { Directory.Delete(cpDir, true); } catch { }
    }
}

static async Task<BenchResult> RunDownloadBenchmarkAsync(
    string root,
    X509Certificate2 serverCert,
    string srcPath,
    long sizeBytes,
    string expectedSha,
    int bufferSize)
{
    FileAcceptPayload? acceptPayload = null;
    var engine = new FileTransferEngine(
        (_, type, payload) =>
        {
            if (type == MessageTypes.FileAccept)
            {
                acceptPayload = JsonSerializer.Deserialize<FileAcceptPayload>(
                    JsonSerializer.Serialize(payload, ProtocolJson.Options), ProtocolJson.Options);
            }
            return true;
        },
        dev => dev == "android-1",
        new FileTransferOptions { BufferSizeBytes = bufferSize });

    var builder = WebApplication.CreateBuilder();
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.UseHttps(serverCert));
    });
    var app = builder.Build();
    app.MapGet("/api/files/download/{transferId}", (HttpContext ctx, string transferId) =>
        engine.HandleDownloadAsync(ctx, transferId, app.Lifetime.ApplicationStopping));
    await app.StartAsync();

    var outFile = Path.Combine(root, $"dl-{Guid.NewGuid():N}.bin");
    try
    {
        var (accepted, txId, err) = engine.OfferOutgoingFile("android-1", srcPath);
        if (!accepted || txId is null) throw new InvalidOperationException(err);
        engine.HandleControlMessage("android-1", MessageTypes.FileAccept,
            JsonSerializer.SerializeToElement(new FileAcceptPayload(txId), ProtocolJson.Options));
        if (acceptPayload?.TransferToken is null) throw new InvalidOperationException("No token");

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var g0 = GC.CollectionCount(0);
        var g1 = GC.CollectionCount(1);
        var g2 = GC.CollectionCount(2);
        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();

        var req = new HttpRequestMessage(HttpMethod.Get, $"{app.Urls.First()}/api/files/download/{txId}");
        req.Headers.Add(FileTransferEngine.DeviceIdHeader, "android-1");
        req.Headers.Add(FileTransferEngine.TransferTokenHeader, acceptPayload.TransferToken);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        await using (var net = await resp.Content.ReadAsStreamAsync())
        await using (var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[bufferSize];
            while (true)
            {
                var n = await net.ReadAsync(buf);
                if (n <= 0) break;
                hasher.AppendData(buf, 0, n);
                await fs.WriteAsync(buf.AsMemory(0, n));
            }
            var gotSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (!string.Equals(gotSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SHA mismatch");
        }

        sw.Stop();
        var cpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
        var peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        var mibs = (sizeBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
        return new BenchResult(sw.Elapsed.TotalMilliseconds, mibs, cpuMs, peakMb,
            GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2);
    }
    finally
    {
        await app.StopAsync();
        await app.DisposeAsync();
        try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
    }
}

readonly record struct BenchResult(double ElapsedMs, double ThroughputMiBs, double CpuMs, double PeakWorkingSetMiB, int Gen0, int Gen1, int Gen2);
