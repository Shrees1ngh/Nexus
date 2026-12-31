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
    private bool _isInViewport;

    public PhoneGalleryItemView(PhoneGalleryMediaSnapshot snapshot)
    {
        var media = snapshot.Media;
        ItemId = media.ItemId;
        DisplayName = media.DisplayName;
        MediaType = media.MediaType;
        IsVideo = media.MediaType == "video";
    }

    public string ItemId { get; }
    public string DisplayName { get; }
    public string MediaType { get; }
    public bool IsVideo { get; }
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
        var version = ++_thumbnailVersion;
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

    private void StartThumbnailDecode(byte[] bytes, IUiDispatcher dispatcher)
    {
        var version = ++_thumbnailVersion;
        _ = DecodeThumbnailAsync(bytes, version, dispatcher);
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

    private static BitmapImage? DecodeThumbnail(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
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
