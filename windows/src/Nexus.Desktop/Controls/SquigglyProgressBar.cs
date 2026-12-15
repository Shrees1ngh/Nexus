using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Nexus.Desktop.Controls;

/// <summary>
/// Android-style animated squiggly media progress bar for WPF.
/// Flows smoothly at VSync when playing and flattens to a straight line when paused.
/// </summary>
public sealed class SquigglyProgressBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(SquigglyProgressBar),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(
            nameof(IsPlaying),
            typeof(bool),
            typeof(SquigglyProgressBar),
            new PropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty WaveBrushProperty =
        DependencyProperty.Register(
            nameof(WaveBrush),
            typeof(Brush),
            typeof(SquigglyProgressBar),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xD5, 0xDA, 0x95)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty =
        DependencyProperty.Register(
            nameof(TrackBrush),
            typeof(Brush),
            typeof(SquigglyProgressBar),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x3A, 0x43, 0x44)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThumbBrushProperty =
        DependencyProperty.Register(
            nameof(ThumbBrush),
            typeof(Brush),
            typeof(SquigglyProgressBar),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xF0, 0xF1, 0xE9)), FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public Brush WaveBrush
    {
        get => (Brush)GetValue(WaveBrushProperty);
        set => SetValue(WaveBrushProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush ThumbBrush
    {
        get => (Brush)GetValue(ThumbBrushProperty);
        set => SetValue(ThumbBrushProperty, value);
    }

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastSeconds;
    private double _phase;
    private double _amplitude; // 0..1 normalized
    private bool _renderingHooked;

    public SquigglyProgressBar()
    {
        Height = 16;
        SnapsToDevicePixels = false;
        IsVisibleChanged += (_, _) => UpdateRenderingHook();
        Loaded += (_, _) => UpdateRenderingHook();
        Unloaded += (_, _) => UnhookRendering();
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SquigglyProgressBar bar)
        {
            bar.UpdateRenderingHook();
            bar.InvalidateVisual();
        }
    }

    private void UpdateRenderingHook()
    {
        var shouldAnimate = IsLoaded && IsVisible && (IsPlaying || _amplitude > 0.005);
        if (shouldAnimate && !_renderingHooked)
        {
            _lastSeconds = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }
        else if (!shouldAnimate && _renderingHooked)
        {
            UnhookRendering();
        }
    }

    private void UnhookRendering()
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastSeconds, 0.0, 0.05);
        _lastSeconds = now;

        var targetAmp = IsPlaying ? 1.0 : 0.0;
        var speed = 7.0;
        _amplitude += (targetAmp - _amplitude) * Math.Min(1.0, dt * speed);
        if (Math.Abs(targetAmp - _amplitude) < 0.005)
        {
            _amplitude = targetAmp;
        }

        if (IsPlaying || _amplitude > 0.005)
        {
            // Calm, smooth phase scroll (~0.6 wavelengths/sec)
            _phase += dt * 3.8;
            if (_phase > Math.PI * 200.0) _phase -= Math.PI * 200.0;
        }

        InvalidateVisual();

        if (!IsPlaying && _amplitude <= 0.005)
        {
            UpdateRenderingHook();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 2) return;

        var cy = h * 0.5;
        var pct = Math.Clamp(Value, 0.0, 100.0) / 100.0;
        var thumbX = Math.Clamp(pct * w, 0.0, w);

        // 1. Flat remaining track (from thumb to right edge)
        if (thumbX < w - 1)
        {
            var trackPen = new Pen(TrackBrush, 2.5)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            trackPen.Freeze();
            dc.DrawLine(trackPen, new Point(thumbX, cy), new Point(w, cy));
        }

        // 2. Animated squiggly played portion (0 .. thumbX)
        if (thumbX > 1.5)
        {
            var maxAmp = Math.Min(3.2, (h - 4.0) * 0.5) * _amplitude;
            var wavePen = new Pen(WaveBrush, 2.7)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            wavePen.Freeze();

            if (maxAmp < 0.15)
            {
                dc.DrawLine(wavePen, new Point(0, cy), new Point(thumbX, cy));
            }
            else
            {
                const double wavelength = 24.0;
                const double step = 2.0;
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    var y0 = cy + Math.Sin(-_phase) * maxAmp;
                    ctx.BeginFigure(new Point(0, y0), isFilled: false, isClosed: false);

                    for (var x = step; x <= thumbX; x += step)
                    {
                        var y = cy + Math.Sin((x / wavelength) * Math.PI * 2.0 - _phase) * maxAmp;
                        ctx.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: true);
                    }

                    var yEnd = cy + Math.Sin((thumbX / wavelength) * Math.PI * 2.0 - _phase) * maxAmp;
                    ctx.LineTo(new Point(thumbX, yEnd), isStroked: true, isSmoothJoin: true);
                }
                geo.Freeze();
                dc.DrawGeometry(null, wavePen, geo);
            }
        }

        // 3. Vertical pill thumb at current playback position (like Android 13+ media bar)
        if (pct > 0.0 && IsEnabled)
        {
            const double thumbW = 3.2;
            var thumbH = Math.Min(13.0, Math.Max(8.0, h - 2.0));
            var tx = Math.Clamp(thumbX - thumbW * 0.5, 0.0, w - thumbW);
            var ty = cy - thumbH * 0.5;
            dc.DrawRoundedRectangle(ThumbBrush, null, new Rect(tx, ty, thumbW, thumbH), 1.6, 1.6);
        }
    }
}
