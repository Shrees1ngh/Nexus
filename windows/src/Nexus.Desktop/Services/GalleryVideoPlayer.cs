using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Nexus.Desktop.Services;

public sealed class GalleryVideoPlayer(Stream stream, string mime, Action<byte[], int, int> display, Action failed) : IDisposable
{
    private readonly object _sync = new();
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _input;
    private VideoFrame? _gpu, _cpu;
    private byte[]? _pixels;
    private bool _disposed, _busy;
    private int _width, _height;

    public void Start() => _ = Task.Run(() =>
    {
        try
        {
            lock (_sync)
            {
                if (_disposed) return;
                _input = stream.AsRandomAccessStream();
                _source = MediaSource.CreateFromStream(_input, mime);
                _player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsLoopingEnabled = true };
                _player.MediaFailed += OnFailure;
                _player.VideoFrameAvailable += OnFrame;
                _player.Source = _source;
                _player.Play();
            }
        }
        catch (Exception) { failed(); }
    });

    public void Toggle()
    {
        lock (_sync)
        {
            if (_disposed || _player is null) return;
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _player.Pause();
            else _player.Play();
        }
    }

    private void OnFailure(MediaPlayer sender, MediaPlayerFailedEventArgs args) => failed();

    private async void OnFrame(MediaPlayer player, object args)
    {
        lock (_sync)
        {
            if (_disposed || _busy) return;
            _busy = true;
        }
        try
        {
            if (_gpu is null)
            {
                var w = player.PlaybackSession.NaturalVideoWidth;
                var h = player.PlaybackSession.NaturalVideoHeight;
                if (w == 0 || h == 0) return;
                var scale = Math.Min(1, 1280d / Math.Max(w, h));
                _width = Math.Max(2, (int)(w * scale) & ~1);
                _height = Math.Max(2, (int)(h * scale) & ~1);
                _pixels = new byte[_width * _height * 4];
                _gpu = VideoFrame.CreateAsDirect3D11SurfaceBacked(DirectXPixelFormat.B8G8R8A8UIntNormalized, _width, _height);
                _cpu = new VideoFrame(BitmapPixelFormat.Bgra8, _width, _height);
            }
            player.CopyFrameToVideoSurface(_gpu.Direct3DSurface);
            await _gpu.CopyToAsync(_cpu);
            _cpu!.SoftwareBitmap.CopyToBuffer(_pixels!.AsBuffer());
            display(_pixels!, _width, _height);
        }
        catch (Exception) { failed(); }
        finally
        {
            lock (_sync)
            {
                _busy = false;
                if (_disposed) Release();
            }
        }
    }

    public void Dispose()
    {
        stream.Dispose();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_busy) Release();
        }
    }

    private void Release()
    {
        if (_player is not null)
        {
            _player.VideoFrameAvailable -= OnFrame;
            _player.MediaFailed -= OnFailure;
            _player.Dispose();
        }
        _source?.Dispose();
        _input?.Dispose();
        _gpu?.Dispose();
        _cpu?.Dispose();
    }
}
