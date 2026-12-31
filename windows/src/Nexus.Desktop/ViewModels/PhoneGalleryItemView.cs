using System.IO;
using System.Windows.Media.Imaging;
using Nexus.Runtime.PhoneStorage;

namespace Nexus.Desktop.ViewModels;

public sealed class PhoneGalleryItemView : BaseViewModel
{
    private bool _isSelected;
    private BitmapImage? _thumbnail;
    private byte[]? _thumbnailBytes;
    private int _thumbnailVersion;
    private int _decodingVersion = -1;
    private bool _isInViewport;

    public PhoneGalleryItemView(PhoneGalleryMediaSnapshot snapshot)
    {
        var media = snapshot.Media;
        ItemId = media.ItemId;
        DisplayName = media.DisplayName;
        MediaType = media.MediaType;
        IsVideo = media.MediaType == "video";
        VideoMime = media.MimeType ?? "video/mp4";
    }

    public string ItemId { get; }
    public string DisplayName { get; }
    public string MediaType { get; }
    public bool IsVideo { get; }
    public string VideoMime { get; }
    public bool InViewport => _isInViewport;
    public bool HasThumbnailBytes => _thumbnailBytes is { Length: > 0 };
    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        private set => SetProperty(ref _thumbnail, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value)) SelectionChanged?.Invoke();
        }
    }

    public event Action? SelectionChanged;

    public void UpdateThumbnail(byte[]? bytes, IUiDispatcher dispatcher)
    {
        if (ReferenceEquals(_thumbnailBytes, bytes) ||
            (_thumbnailBytes is not null && bytes is not null && _thumbnailBytes.AsSpan().SequenceEqual(bytes)))
        {
            if (bytes is not null && _isInViewport && Thumbnail is null)
            {
                StartThumbnailDecode(bytes, dispatcher);
            }
            return;
        }

        _thumbnailBytes = bytes;
        _thumbnailVersion++;
        Thumbnail = null;
        if (bytes is not null && _isInViewport)
        {
            StartThumbnailDecode(bytes, dispatcher);
        }
    }

    public void MarkThumbnailVisible(IUiDispatcher dispatcher)
    {
        _isInViewport = true;
        if (_thumbnailBytes is not null && Thumbnail is null)
        {
            StartThumbnailDecode(_thumbnailBytes, dispatcher);
        }
    }

    public void ReleaseThumbnail()
    {
        _isInViewport = false;
        _thumbnailVersion++;
        _thumbnailBytes = null;
        Thumbnail = null;
    }

    private static bool ValidJpegDimensions(ReadOnlySpan<byte> data, int limit)
    {
        if (data.Length < 4 || data[0] != 255 || data[1] != 216) return false;
        for (var offset = 2; offset + 9 < data.Length;)
        {
            if (data[offset++] != 255) return false;
            while (offset < data.Length && data[offset] == 255) offset++;
            if (offset + 8 >= data.Length) return false;
            var marker = data[offset++];
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (length < 2 || offset + length > data.Length) return false;
            if (marker is 0xc0 or 0xc2)
            {
                var height = data[offset + 3] * 256 + data[offset + 4];
                var width = data[offset + 5] * 256 + data[offset + 6];
                return length >= 8 && width > 0 && height > 0 && Math.Max(width, height) <= limit;
            }
            // Huffman and arithmetic coding tables can precede the frame header.
            if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xcc) || marker == 0xda) return false;
            offset += length;
        }
        return false;
    }

    private void StartThumbnailDecode(byte[] bytes, IUiDispatcher dispatcher)
    {
        if (_decodingVersion == _thumbnailVersion) return;
        _decodingVersion = _thumbnailVersion;
        _ = DecodeThumbnailAsync(bytes, _thumbnailVersion, dispatcher);
    }

    private async Task DecodeThumbnailAsync(
        byte[] bytes,
        int version,
        IUiDispatcher dispatcher)
    {
        var image = await Task.Run(() => DecodeThumbnail(bytes)).ConfigureAwait(false);
        if (image is null) return;
        dispatcher.Invoke(() =>
        {
            if (version == _thumbnailVersion && ReferenceEquals(_thumbnailBytes, bytes))
            {
                Thumbnail = image;
            }
        });
    }

    internal static BitmapImage? DecodeThumbnail(byte[]? bytes, int maxEdge = 512)
    {
        if (bytes is null || !ValidJpegDimensions(bytes, maxEdge)) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (IOException)
        {
            return null;
        }
        catch (System.IO.FileFormatException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
