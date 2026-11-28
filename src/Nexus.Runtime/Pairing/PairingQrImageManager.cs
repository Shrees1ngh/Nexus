using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using QRCoder;

namespace Nexus.Host.Pairing;

/// <summary>
/// Generates a square, high-contrast PNG pairing QR code outside the repository,
/// opens it in the default Windows image viewer, and deletes it on pairing,
/// cancellation, expiry, or host shutdown.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PairingQrImageManager : IDisposable
{
    private readonly string _qrDir;
    private readonly object _lock = new();
    private string? _activePairingId;
    private string? _activeFilePath;
    private CancellationTokenSource? _expiryCts;

    public PairingQrImageManager(string dataDir)
    {
        _qrDir = Path.Combine(dataDir, "temp-qr");
        Directory.CreateDirectory(_qrDir);
    }

    public string GeneratePngFile(string pairingId, string payloadJson, TimeSpan ttl, int pixelsPerModule = 12)
    {
        byte[] pngBytes;
        using (var qrGen = new QRCodeGenerator())
        using (var qrData = qrGen.CreateQrCode(payloadJson, QRCodeGenerator.ECCLevel.M))
        {
            var pngQr = new PngByteQRCode(qrData);
            pngBytes = pngQr.GetGraphic(
                pixelsPerModule: pixelsPerModule,
                darkColorRgba: [0, 0, 0, 255],
                lightColorRgba: [255, 255, 255, 255],
                drawQuietZones: true);
        }

        Directory.CreateDirectory(_qrDir);
        var filePath = Path.Combine(_qrDir, $"nexus-pair-{pairingId}.png");

        lock (_lock)
        {
            CleanupInternal();

            File.WriteAllBytes(filePath, pngBytes);
            ApplyUserOnlyPermissions(filePath);

            _activePairingId = pairingId;
            _activeFilePath = filePath;
            _expiryCts = new CancellationTokenSource();
            var token = _expiryCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ttl, token);
                    Cleanup(pairingId);
                }
                catch (OperationCanceledException)
                {
                    // Expected when cleaned up early on pairing/cancel/shutdown.
                }
            }, token);
        }

        return filePath;
    }

    public static string RenderTerminalFallback(string payloadJson)
    {
        using var qrGen = new QRCodeGenerator();
        using var qrData = qrGen.CreateQrCode(payloadJson, QRCodeGenerator.ECCLevel.M);
        return new AsciiQRCode(qrData).GetGraphic(1, "██", "  ", drawQuietZones: true);
    }

    public static bool TryOpenInDefaultViewer(string pngFilePath, out string? errorMessage)
    {
        try
        {
            Process.Start(new ProcessStartInfo(pngFilePath)
            {
                UseShellExecute = true
            });
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public void Cleanup(string? pairingId = null)
    {
        lock (_lock)
        {
            if (pairingId is not null && !string.Equals(_activePairingId, pairingId, StringComparison.Ordinal))
            {
                return;
            }
            CleanupInternal();
        }
    }

    private void CleanupInternal()
    {
        _expiryCts?.Cancel();
        _expiryCts?.Dispose();
        _expiryCts = null;

        if (!string.IsNullOrEmpty(_activeFilePath) && File.Exists(_activeFilePath))
        {
            try
            {
                File.Delete(_activeFilePath);
            }
            catch
            {
                // Best-effort cleanup if viewer still holds a read lock.
            }
        }

        _activePairingId = null;
        _activeFilePath = null;
    }

    private static void ApplyUserOnlyPermissions(string filePath)
    {
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is null)
        {
            return;
        }

        var fileInfo = new FileInfo(filePath);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        fileInfo.SetAccessControl(security);
    }

    public void Dispose() => Cleanup();
}
