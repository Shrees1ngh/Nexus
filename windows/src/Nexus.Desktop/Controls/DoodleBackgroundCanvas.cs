using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Nexus.Desktop.Controls;

/// <summary>
/// High-performance, cached-geometry Nexus doodle wallpaper with icon-only
/// cursor-reactive Citron illumination. Stops animation work when hidden,
/// minimized, inactive, or when reduced-motion is active.
/// </summary>
public sealed class DoodleBackgroundCanvas : FrameworkElement
{
    private const double TileSize = 768.0;
    private const double HighlightRadius = 160.0;
    private const double HighlightRadiusSq = HighlightRadius * HighlightRadius;

    public static readonly DependencyProperty PatternEnabledProperty =
        DependencyProperty.Register(nameof(PatternEnabled), typeof(bool), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnBehaviorChanged));

    public static readonly DependencyProperty InteractiveIlluminationProperty =
        DependencyProperty.Register(nameof(InteractiveIllumination), typeof(bool), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnBehaviorChanged));

    public static readonly DependencyProperty ReducedMotionProperty =
        DependencyProperty.Register(nameof(ReducedMotion), typeof(bool), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnBehaviorChanged));

    public static readonly DependencyProperty StrokeColorProperty =
        DependencyProperty.Register(nameof(StrokeColor), typeof(Color), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(Color.FromRgb(0xF0, 0xF1, 0xE9), FrameworkPropertyMetadataOptions.AffectsRender, OnPaletteChanged));

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(Color.FromRgb(0xD5, 0xDA, 0x95), FrameworkPropertyMetadataOptions.AffectsRender, OnPaletteChanged));

    public static readonly DependencyProperty BaseOpacityProperty =
        DependencyProperty.Register(nameof(BaseOpacity), typeof(double), typeof(DoodleBackgroundCanvas),
            new FrameworkPropertyMetadata(0.10, FrameworkPropertyMetadataOptions.AffectsRender, OnPaletteChanged));

    public bool PatternEnabled
    {
        get => (bool)GetValue(PatternEnabledProperty);
        set => SetValue(PatternEnabledProperty, value);
    }

    public bool InteractiveIllumination
    {
        get => (bool)GetValue(InteractiveIlluminationProperty);
        set => SetValue(InteractiveIlluminationProperty, value);
    }

    public bool ReducedMotion
    {
        get => (bool)GetValue(ReducedMotionProperty);
        set => SetValue(ReducedMotionProperty, value);
    }

    public Color StrokeColor
    {
        get => (Color)GetValue(StrokeColorProperty);
        set => SetValue(StrokeColorProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public double BaseOpacity
    {
        get => (double)GetValue(BaseOpacityProperty);
        set => SetValue(BaseOpacityProperty, value);
    }

    private sealed record MotifInstance(
        int MotifIndex,
        double X,
        double Y,
        double Size,
        double RotationDeg,
        double StrokeThickness);

    private static readonly Geometry[] MotifGeometries = BuildMotifLibrary();
    private static readonly MotifInstance[] TileMotifs = BuildDeterministicTile(MotifGeometries.Length);

    private Pen? _basePen;
    private DrawingGroup? _baseTileDrawing;
    private readonly Pen[] _highlightPens = new Pen[8];
    private readonly Stopwatch _renderClock = Stopwatch.StartNew();
    private Point _targetCursor = new(-9999, -9999);
    private Point _currentCursor = new(-9999, -9999);
    private double _targetIntensity;
    private double _currentIntensity;
    private double _lastRenderTime;
    private bool _isRenderingHooked;
    private Window? _hostWindow;
    private bool _isWindowActive = true;

    public DoodleBackgroundCanvas()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnVisibilityOrStateChanged;
    }

    private static void OnBehaviorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DoodleBackgroundCanvas canvas)
        {
            canvas.EvaluateAnimationLoop();
            canvas.InvalidateVisual();
        }
    }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DoodleBackgroundCanvas canvas)
        {
            canvas.RebuildPens();
            canvas.InvalidateVisual();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RebuildPens();
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _isWindowActive = _hostWindow.IsActive && _hostWindow.WindowState != WindowState.Minimized;
            _hostWindow.PreviewMouseMove += OnWindowMouseMove;
            _hostWindow.MouseLeave += OnWindowMouseLeave;
            _hostWindow.Activated += OnWindowActivated;
            _hostWindow.Deactivated += OnWindowDeactivated;
            _hostWindow.StateChanged += OnVisibilityOrStateChanged;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnhookRendering();
        if (_hostWindow is not null)
        {
            _hostWindow.PreviewMouseMove -= OnWindowMouseMove;
            _hostWindow.MouseLeave -= OnWindowMouseLeave;
            _hostWindow.Activated -= OnWindowActivated;
            _hostWindow.Deactivated -= OnWindowDeactivated;
            _hostWindow.StateChanged -= OnVisibilityOrStateChanged;
            _hostWindow = null;
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _isWindowActive = _hostWindow?.WindowState != WindowState.Minimized;
        EvaluateAnimationLoop();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _isWindowActive = false;
        _targetIntensity = 0;
        EvaluateAnimationLoop();
    }

    private void OnVisibilityOrStateChanged(object? sender, EventArgs e)
    {
        _isWindowActive = _hostWindow is null || (_hostWindow.IsActive && _hostWindow.WindowState != WindowState.Minimized);
        if (!IsVisible || !_isWindowActive)
        {
            _targetIntensity = 0;
            _currentIntensity = 0;
            UnhookRendering();
        }
    }

    private void OnVisibilityOrStateChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        OnVisibilityOrStateChanged(sender, EventArgs.Empty);
    }

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (!PatternEnabled || !InteractiveIllumination || ReducedMotion || !SystemParameters.ClientAreaAnimation || !IsVisible || !_isWindowActive)
        {
            return;
        }

        _targetCursor = e.GetPosition(this);
        if (_currentIntensity < 0.01)
        {
            _currentCursor = _targetCursor;
        }
        _targetIntensity = 1.0;
        HookRendering();
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        _targetIntensity = 0.0;
        if (_currentIntensity > 0.01)
        {
            HookRendering();
        }
    }

    private void EvaluateAnimationLoop()
    {
        if (!PatternEnabled || !InteractiveIllumination || ReducedMotion || !SystemParameters.ClientAreaAnimation || !IsVisible || !_isWindowActive)
        {
            _targetIntensity = 0;
            _currentIntensity = 0;
            UnhookRendering();
        }
    }

    private void HookRendering()
    {
        if (_isRenderingHooked) return;
        CompositionTarget.Rendering += OnCompositionRendering;
        _isRenderingHooked = true;
    }

    private void UnhookRendering()
    {
        if (!_isRenderingHooked) return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _isRenderingHooked = false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!PatternEnabled || !InteractiveIllumination || ReducedMotion || !IsVisible || !_isWindowActive)
        {
            _currentIntensity = 0;
            UnhookRendering();
            InvalidateVisual();
            return;
        }

        var now = _renderClock.Elapsed.TotalSeconds;
        if (now - _lastRenderTime < 1.0 / 30.0)
        {
            return;
        }
        _lastRenderTime = now;

        var dx = _targetCursor.X - _currentCursor.X;
        var dy = _targetCursor.Y - _currentCursor.Y;
        _currentCursor = new Point(_currentCursor.X + dx * 0.25, _currentCursor.Y + dy * 0.25);

        var di = _targetIntensity - _currentIntensity;
        _currentIntensity += di * 0.16;

        if (_targetIntensity <= 0.001 && _currentIntensity < 0.008)
        {
            _currentIntensity = 0;
            UnhookRendering();
        }
        else if (_targetIntensity >= 0.999 && Math.Abs(dx) < 0.2 && Math.Abs(dy) < 0.2 && Math.Abs(di) < 0.008)
        {
            _currentCursor = _targetCursor;
            _currentIntensity = 1.0;
            UnhookRendering();
        }

        InvalidateVisual();
    }

    private void RebuildPens()
    {
        var baseAlpha = (byte)Math.Clamp((int)Math.Round(BaseOpacity * 255.0), 8, 90);
        var baseCol = Color.FromArgb(baseAlpha, StrokeColor.R, StrokeColor.G, StrokeColor.B);
        var baseBrush = new SolidColorBrush(baseCol);
        baseBrush.Freeze();
        _basePen = new Pen(baseBrush, 1.35)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        _basePen.Freeze();

        for (var i = 0; i < _highlightPens.Length; i++)
        {
            var t = (i + 1) / (double)_highlightPens.Length;
            var r = (byte)Math.Round(StrokeColor.R + (AccentColor.R - StrokeColor.R) * t);
            var g = (byte)Math.Round(StrokeColor.G + (AccentColor.G - StrokeColor.G) * t);
            var b = (byte)Math.Round(StrokeColor.B + (AccentColor.B - StrokeColor.B) * t);
            var alpha = (byte)Math.Clamp((int)Math.Round((BaseOpacity + t * 0.34) * 255.0), 12, 160);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
            brush.Freeze();
            var pen = new Pen(brush, 1.35 + t * 0.35)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            _highlightPens[i] = pen;
        }

        var tileDrawing = new DrawingGroup();
        using (var context = tileDrawing.Open())
        {
            foreach (var motif in TileMotifs)
            {
                DrawMotif(context, motif, _basePen);
            }
        }
        tileDrawing.Freeze();
        _baseTileDrawing = tileDrawing;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!PatternEnabled || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        if (_basePen is null)
        {
            RebuildPens();
        }

        var canIlluminate = InteractiveIllumination && !ReducedMotion && SystemParameters.ClientAreaAnimation && _currentIntensity > 0.01;
        var cols = (int)Math.Ceiling(ActualWidth / TileSize);
        var rows = (int)Math.Ceiling(ActualHeight / TileSize);

        for (var row = 0; row < rows; row++)
        {
            var offsetY = row * TileSize;
            for (var col = 0; col < cols; col++)
            {
                var offsetX = col * TileSize;
                dc.PushTransform(new TranslateTransform(offsetX, offsetY));
                dc.DrawDrawing(_baseTileDrawing!);
                if (canIlluminate)
                {
                    foreach (var motif in TileMotifs)
                    {
                        var cx = offsetX + motif.X;
                        var cy = offsetY + motif.Y;
                        if (cx < -32 || cy < -32 || cx > ActualWidth + 32 || cy > ActualHeight + 32)
                        {
                            continue;
                        }

                        var dx = cx - _currentCursor.X;
                        var dy = cy - _currentCursor.Y;
                        var distSq = dx * dx + dy * dy;
                        if (distSq >= HighlightRadiusSq)
                        {
                            continue;
                        }

                        var dist = Math.Sqrt(distSq);
                        var t = 1.0 - dist / HighlightRadius;
                        var smooth = t * t * (3.0 - 2.0 * t) * _currentIntensity;
                        if (smooth <= 0.03)
                        {
                            continue;
                        }

                        var bucket = (int)Math.Clamp(Math.Floor(smooth * _highlightPens.Length), 0, _highlightPens.Length - 1);
                        DrawMotif(dc, motif, _highlightPens[bucket]);
                    }
                }
                dc.Pop();
            }
        }
    }

    private static void DrawMotif(DrawingContext dc, MotifInstance motif, Pen pen)
    {
        var scale = motif.Size / 24.0;
        var half = motif.Size * 0.5;
        dc.PushTransform(new TranslateTransform(motif.X, motif.Y));
        dc.PushTransform(new RotateTransform(motif.RotationDeg));
        dc.PushTransform(new TranslateTransform(-half, -half));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.DrawGeometry(null, pen, MotifGeometries[motif.MotifIndex]);
        dc.Pop();
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static MotifInstance[] BuildDeterministicTile(int motifCount)
    {
        var rng = new Random(20260714);
        var list = new List<MotifInstance>(920);
        const double minClearance = 5.5;

        bool OverlapsAny(double x, double y, double size, double clearance)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var existing = list[i];
                var requiredDist = (existing.Size + size) * 0.5 + clearance;

                var dx = Math.Abs(existing.X - x);
                if (dx > TileSize * 0.5) dx = TileSize - dx;
                var dy = Math.Abs(existing.Y - y);
                if (dy > TileSize * 0.5) dy = TileSize - dy;

                if (dx * dx + dy * dy < requiredDist * requiredDist)
                {
                    return true;
                }
            }
            return false;
        }

        // Pass 1: Jittered cell pass (24x24 = 576 cells) to eliminate large empty gaps without forming rows
        const int cells = 24;
        var cellSize = TileSize / cells;
        for (var cy = 0; cy < cells; cy++)
        {
            for (var cx = 0; cx < cells; cx++)
            {
                for (var attempt = 0; attempt < 12; attempt++)
                {
                    var motifIndex = rng.Next(motifCount);
                    var isFiller = motifIndex >= 52 && motifIndex < 64;
                    var size = isFiller ? 11.5 + rng.NextDouble() * 5.0 : 14.5 + rng.NextDouble() * 10.0;
                    var x = (cx + 0.15 + rng.NextDouble() * 0.70) * cellSize;
                    var y = (cy + 0.15 + rng.NextDouble() * 0.70) * cellSize;

                    if (!OverlapsAny(x, y, size, minClearance))
                    {
                        var rotation = isFiller ? rng.NextDouble() * 360.0 : (rng.NextDouble() * 76.0) - 38.0;
                        list.Add(new MotifInstance(motifIndex, x, y, size, rotation, 1.3));
                        break;
                    }
                }
            }
        }

        // Pass 2: Dense gap-filling pass with smaller motifs and decorative fillers
        var gapAttempts = 0;
        while (list.Count < 900 && gapAttempts < 14000)
        {
            gapAttempts++;
            var useFiller = rng.NextDouble() < 0.60;
            var motifIndex = useFiller ? 52 + rng.Next(12) : rng.Next(motifCount);
            var size = useFiller ? 10.5 + rng.NextDouble() * 5.0 : 12.5 + rng.NextDouble() * 6.5;
            var x = rng.NextDouble() * TileSize;
            var y = rng.NextDouble() * TileSize;

            if (!OverlapsAny(x, y, size, 4.5))
            {
                var rotation = useFiller ? rng.NextDouble() * 360.0 : (rng.NextDouble() * 76.0) - 38.0;
                list.Add(new MotifInstance(motifIndex, x, y, size, rotation, 1.25));
            }
        }

        return [.. list];
    }

    private static Geometry[] BuildMotifLibrary()
    {
        // 64 original outline vector motifs across Devices, Connectivity, Files, Communication, Tools, and Fillers
        string[] paths =
        [
            // --- Devices (12) ---
            "M7,2 H17 A2,2 0 0,1 19,4 V20 A2,2 0 0,1 17,22 H7 A2,2 0 0,1 5,20 V4 A2,2 0 0,1 7,2 Z M11,18 H13", // 0 Phone
            "M4,6 H20 A1,1 0 0,1 21,7 V16 H3 V7 A1,1 0 0,1 4,6 Z M2,18 H22", // 1 Laptop
            "M6,3 H18 V21 H6 Z M9,7 H15 M9,11 H15 M12,17 H12.01", // 2 Desktop tower
            "M3,4 H21 V16 H3 Z M8,20 H16 M12,16 V20", // 3 Monitor
            "M5,3 H19 A2,2 0 0,1 21,5 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V5 A2,2 0 0,1 5,3 Z M11,18 H13", // 4 Tablet
            "M8,6 H16 V18 H8 Z M10,2 H14 V6 H10 Z M10,18 H14 V22 H10 Z", // 5 Smartwatch
            "M2,7 H22 V17 H2 Z M5,10 H7 M9,10 H11 M13,10 H15 M17,10 H19 M7,14 H17", // 6 Keyboard
            "M8,5 A4,4 0 0,1 16,5 V15 A4,4 0 0,1 8,15 Z M12,5 V9", // 7 Mouse
            "M4,14 V12 A8,8 0 0,1 20,12 V14 M4,14 H7 V20 H4 Z M17,14 H20 V20 H17 Z", // 8 Headphones
            "M12,14 A5,5 0 1,0 12,4 A5,5 0 1,0 12,14 Z M12,10 A1,1 0 1,0 12,8 A1,1 0 1,0 12,10 Z M8,19 H16 M12,14 V19", // 9 Webcam
            "M9,4 A3,3 0 0,1 15,4 V11 A3,3 0 0,1 9,11 Z M6,11 A6,6 0 0,0 18,11 M12,17 V21 M9,21 H15", // 10 Microphone
            "M6,3 H18 V21 H6 Z M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z M12,6 H12.01", // 11 Speaker

            // --- Connectivity (12) ---
            "M5,13 A10,10 0 0,1 19,13 M8.5,16.5 A5,5 0 0,1 15.5,16.5 M12,20 H12.01", // 12 Wi-Fi
            "M7,7 L17,17 L12,22 V2 L17,7 L7,17", // 13 Bluetooth
            "M12,3 V18 M9,6 L12,3 L15,6 M8,14 H16 V18 A4,4 0 0,1 8,18 Z", // 14 USB
            "M5,17 C5,12 10,12 12,12 C14,12 19,12 19,7 M3,19 L7,15 M17,9 L21,5", // 15 Cable
            "M12,12 m-2,0 a2,2 0 1,0 4,0 a2,2 0 1,0 -4,0 M7,12 A5,5 0 0,1 17,12 M4,12 A8,8 0 0,1 20,12", // 16 Hotspot
            "M4,4 H9 V9 H4 Z M15,4 H20 V9 H15 Z M4,15 H9 V20 H4 Z M14,14 H17 V17 H14 Z M18,18 H21 V21 H18 Z", // 17 QR
            "M6,6 A2,2 0 1,0 6,2 A2,2 0 1,0 6,6 Z M18,8 A2,2 0 1,0 18,4 A2,2 0 1,0 18,8 Z M12,20 A2,2 0 1,0 12,16 A2,2 0 1,0 12,20 Z M8,5 L16,6 M7,7 L11,16 M17,8 L13,16", // 18 Nodes
            "M10,14 L14,10 M7,17 A4,4 0 0,1 7,11 L9,9 M17,7 A4,4 0 0,1 17,13 L15,15", // 19 Chain link
            "M3,12 C6,7 9,7 12,12 C15,17 18,17 21,12", // 20 Signal wave
            "M4,9 H18 L14,5 M20,15 H6 L10,19", // 21 Pairing arrows
            "M3,14 H21 V20 H3 Z M7,17 H9 M13,17 H17 M8,10 A4,4 0 0,1 16,10", // 22 Network router
            "M3,18 L7,14 M10,11 L14,7 M17,4 L21,8", // 23 Dotted path

            // --- Files & Sharing (12) ---
            "M6,3 H14 L18,7 V21 H6 Z M14,3 V7 H18 M9,12 H15 M9,16 H13", // 24 Document
            "M5,3 H14 L19,8 V21 H5 Z M9,14 H15 M9,17 H12", // 25 PDF file
            "M7,5 H19 V19 H7 Z M4,8 V21 H16", // 26 File stack
            "M3,6 H9 L11,8 H21 V19 H3 Z", // 27 Folder
            "M5,4 H19 V20 H5 Z M11,4 V20 M9,8 H13 M9,12 H13", // 28 Archive
            "M4,5 H20 V19 H4 Z M8,10 A1.5,1.5 0 1,0 8,7 A1.5,1.5 0 1,0 8,10 Z M20,15 L15,11 L6,19", // 29 Image
            "M6,4 H20 V16 H6 Z M4,7 V19 H17", // 30 Photo stack
            "M3,6 H16 V18 H3 Z M16,10 L21,7 V17 L16,14 Z", // 31 Video
            "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z", // 32 Gallery grid
            "M12,16 V4 M7,9 L12,4 L17,9 M5,20 H19", // 33 Upload
            "M12,4 V16 M7,11 L12,16 L17,11 M5,20 H19", // 34 Download
            "M8,4 H16 V7 H8 Z M5,6 H19 V20 H5 Z M9,12 H15 M9,16 H13", // 35 Clipboard

            // --- Communication (6) ---
            "M4,5 H20 V16 H9 L4,20 Z", // 36 Chat bubble
            "M3,6 H21 V18 H3 Z M3,6 L12,13 L21,6", // 37 Message envelope
            "M5,4 H9 L11,9 L8,11 C9.5,14 10,14.5 13,16 L15,13 L20,15 V19 C13,20 4,11 5,4 Z", // 38 Phone call
            "M18,9 A6,6 0 0,0 6,9 C6,15 3,17 3,17 H21 C21,17 18,15 18,9 Z M10,20 A2,2 0 0,0 14,20", // 39 Notification bell
            "M12,11 A4,4 0 1,0 12,3 A4,4 0 1,0 12,11 Z M5,21 C5,16 19,16 19,21", // 40 Contact
            "M6,15 A3,3 0 1,0 6,9 A3,3 0 1,0 6,15 Z M18,15 A3,3 0 1,0 18,9 A3,3 0 1,0 18,15 Z M6,15 H18", // 41 Voicemail

            // --- Tools (10) ---
            "M4,7 H8 L10,4 H14 L16,7 H20 V19 H4 Z M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z", // 42 Camera
            "M3,5 H21 V16 H3 Z M8,20 H16 M9,11 L12,8 L15,11", // 43 Screen mirror
            "M3,17 A4,4 0 0,1 7,21 M3,13 A8,8 0 0,1 11,21 M3,9 V5 H21 V19 H14", // 44 Cast
            "M3,4 H21 V15 H3 Z M12,15 V20 M8,20 H16 M9,8 L14,10 L9,12 Z", // 45 Presentation
            "M7,4 H17 V20 H7 Z M12,8 V12 M10,10 H14", // 46 Remote control
            "M7,5 L18,12 L7,19 Z", // 47 Media play
            "M3,8 H19 V16 H3 Z M21,10 V14 M7,11 H13", // 48 Battery
            "M13,3 L5,13 H12 L11,21 L19,11 H12 Z", // 49 Charging bolt
            "M10,16 A6,6 0 1,0 10,4 A6,6 0 1,0 10,16 Z M15,15 L20,20", // 50 Search
            "M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z M12,3 V6 M12,18 V21 M3,12 H6 M18,12 H21 M6,6 L8,8 M16,16 L18,18", // 51 Automation gear

            // --- Decorative Fillers (12) ---
            "M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z", // 52 Small circle
            "M7,12 A1,1 0 1,0 7,10 A1,1 0 1,0 7,12 Z M12,12 A1,1 0 1,0 12,10 A1,1 0 1,0 12,12 Z M17,12 A1,1 0 1,0 17,10 A1,1 0 1,0 17,12 Z", // 53 Dot cluster
            "M12,6 V18 M6,12 H18", // 54 Cross
            "M12,4 L14,10 L20,12 L14,14 L12,20 L10,14 L4,12 L10,10 Z", // 55 Four-point star
            "M12,4 V20 M5,8 L19,16 M19,8 L5,16", // 56 Six-point star
            "M5,12 H19 M14,7 L19,12 L14,17", // 57 Small arrow
            "M5,16 C5,9 12,7 19,9", // 58 Curved link
            "M4,12 Q8,7 12,12 T20,12", // 59 Wave mark
            "M12,5 L18,12 L12,19 L6,12 Z", // 60 Diamond
            "M12,4 L12,8 M12,16 L12,20 M4,12 L8,12 M16,12 L20,12", // 61 Spark
            "M7,7 C10,5 14,5 17,7", // 62 Bracket arc
            "M12,17 A5,5 0 1,0 12,7 A5,5 0 1,0 12,17 Z M12,14 A2,2 0 1,0 12,10 A2,2 0 1,0 12,14 Z", // 63 Double ring

            // --- Security, Sync & Abstract Tech (12) ---
            "M12,21 C12,21 19,17 19,11 V5 L12,3 L5,5 V11 C5,17 12,21 12,21 Z", // 64 Shield
            "M6,11 H18 V20 H6 Z M8,11 V8 A4,4 0 0,1 16,8 V11", // 65 Padlock
            "M7,15 A4,4 0 1,0 7,7 A4,4 0 1,0 7,15 Z M11,11 H21 M18,11 V15", // 66 Key
            "M17,4 L20,7 L17,10 M4,11 V9 A3,3 0 0,1 7,6 H20 M7,20 L4,17 L7,14 M20,13 V15 A3,3 0 0,1 17,18 H4", // 67 Sync arrows
            "M4,8 H16 V16 H4 Z M18,10 V14 M7,12 H11 L10,10 M13,12 L11,14", // 68 Charging battery
            "M5,16 L12,4 L19,16 Z M12,10 V13", // 69 Signal beacon
            "M4,12 H20 M8,7 V17 M16,7 V17", // 70 Sliders
            "M15,5 L7,13 A3,3 0 0,0 11,17 L18,10 A2,2 0 0,0 15,7 L9,13", // 71 Paperclip
            "M7,4 H17 L12,12 L17,20 H7 L12,12 Z", // 72 Hourglass
            "M12,21 A9,9 0 1,0 12,3 A9,9 0 1,0 12,21 Z M10,14 L15,9 L14,14 Z", // 73 Compass
            "M4,10 H12 L19,17 L14,22 L7,15 V10 Z M8,13 H8.01", // 74 Tag
            "M5,6 H19 V14 H5 Z M9,18 H15 M12,14 V18" // 75 Display stand
        ];

        var geometries = new Geometry[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var g = Geometry.Parse(paths[i]);
            g.Freeze();
            geometries[i] = g;
        }
        return geometries;
    }
}
