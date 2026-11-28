using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Nexus.Desktop.Services;

/// <summary>
/// Renders QR codes strictly in memory into frozen WPF BitmapImages without writing temporary files.
/// </summary>
public static class QrBitmapRenderer
{
    public static BitmapImage RenderInMemory(string payloadJson, int pixelsPerModule = 10)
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

        using var ms = new MemoryStream(pngBytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
