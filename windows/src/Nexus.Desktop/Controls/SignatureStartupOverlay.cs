using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using static Nexus.Desktop.Controls.SignatureStartupTimeline;

namespace Nexus.Desktop.Controls;

/// <summary>
/// Native WPF hardware-accelerated startup presentation overlay for the
/// Nexus Signature Startup Animation (Swap + Fusion + Elastic Vault).
/// </summary>
public sealed class SignatureStartupOverlay : Grid
{
    private readonly SignatureStartupCanvas _canvas;
    private readonly Button _skipButton;
    private readonly Stopwatch _stopwatch = new();

    private StartupFrameClock? _clock;
    private double _durationMs = DefaultDurationMs;
    private double _playbackRate = 1.0;
    private bool _reducedMotion;
    private bool _isPrepared;
    private bool _isRunning;
    private bool _hasCompleted;
    private bool _firstRenderReported;
    private bool _finalLogoReported;

    public event EventHandler? FirstFrameRendered;
    public event EventHandler? Finished;

    public bool IsPrepared => _isPrepared;
    public bool IsClockStarted => _clock?.IsStarted == true;

    public SignatureStartupOverlay()
    {
        // Opaque dark startup surface prevents any Home flash before the first vector frame renders.
        Background = BrushCache.Get(0xFF141617);
        ClipToBounds = true;
        Focusable = true;
        KeyDown += (_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Escape or System.Windows.Input.Key.Space)
            {
                BeginSkip();
                e.Handled = true;
            }
        };

        _canvas = new SignatureStartupCanvas();
        _canvas.FrameRendered += OnCanvasFrameRendered;
        Children.Add(_canvas);

        _skipButton = new Button
        {
            Content = "Skip",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 24, 24),
            Padding = new Thickness(16, 7, 16, 7),
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = BrushCache.Get(0xFFA5AEAE),
            Background = BrushCache.Get(0xDB232729),
            BorderBrush = BrushCache.Get(0xD83A4344),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Template = CreatePillButtonTemplate()
        };
        _skipButton.Click += (_, _) => BeginSkip();
        Children.Add(_skipButton);

        Unloaded += (_, _) => StopRendering();
    }

    /// <summary>
    /// Prepares the opaque startup overlay BEFORE MainWindow.Show() without starting the clock.
    /// Ensures the Home screen can never flash before the animation begins.
    /// </summary>
    public void Prepare(bool reducedMotion, double durationMs = DefaultDurationMs, double playbackRate = 1.0)
    {
        if (_hasCompleted) return;
        _reducedMotion = reducedMotion;
        _durationMs = Math.Max(1000.0, durationMs);
        _playbackRate = Math.Max(0.25, playbackRate);
        _firstRenderReported = false;
        _finalLogoReported = false;
        _isPrepared = true;

        _clock = new StartupFrameClock(
            reducedMotion: _reducedMotion,
            durationMs: _durationMs,
            playbackRate: _playbackRate,
            requireSplashExit: false);
        _clock.MarkPrepared();

        _skipButton.Visibility = _reducedMotion ? Visibility.Collapsed : Visibility.Visible;
        Visibility = Visibility.Visible;
        Opacity = 1.0;
        IsHitTestVisible = true;
        _canvas.UpdateFrame(_reducedMotion ? 1.0 : 0.0, 1.0);
        Focus();
    }

    public void Start(bool reducedMotion, double durationMs = DefaultDurationMs, double playbackRate = 1.0)
    {
        if (_hasCompleted) return;
        if (!_isPrepared)
        {
            Prepare(reducedMotion, durationMs, playbackRate);
        }

        if (!_stopwatch.IsRunning)
        {
            _stopwatch.Restart();
        }
        if (!_isRunning)
        {
            _isRunning = true;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    public void BeginSkip()
    {
        if (_hasCompleted) return;
        if (_clock is null || !_isRunning)
        {
            Complete();
            return;
        }
        _clock.BeginSkip(Opacity);
        _skipButton.Visibility = Visibility.Collapsed;
    }

    private void OnCanvasFrameRendered(double progress, double width, double height)
    {
        if (_clock is null || width <= 0.0 || height <= 0.0) return;
        if (!_firstRenderReported)
        {
            _firstRenderReported = true;
            _clock.MarkValidFirstRender();
            FirstFrameRendered?.Invoke(this, EventArgs.Empty);
        }
        if (progress >= 1.0 && !_finalLogoReported)
        {
            _finalLogoReported = true;
            _clock.MarkFinalLogoRendered();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_isRunning || _hasCompleted || _clock is null) return;
        if (ActualWidth <= 0.0 || ActualHeight <= 0.0 || Visibility != Visibility.Visible) return;

        var snap = _clock.AdvanceFrame(_stopwatch.Elapsed.TotalMilliseconds);
        _canvas.UpdateFrame(snap.Progress, 1.0);
        Opacity = snap.OverlayAlpha;

        if (snap.StageChanged && snap.Stage == StartupStage.FadeOut)
        {
            _skipButton.Visibility = Visibility.Collapsed;
        }
        if (snap.IsCompleted)
        {
            Complete();
        }
    }

    private void Complete()
    {
        if (_hasCompleted) return;
        _hasCompleted = true;
        StopRendering();
        _skipButton.Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        Focusable = false;
        Visibility = Visibility.Collapsed;
        Finished?.Invoke(this, EventArgs.Empty);
    }

    private void StopRendering()
    {
        if (_isRunning)
        {
            _isRunning = false;
            CompositionTarget.Rendering -= OnRendering;
        }
        _stopwatch.Stop();
    }

    private static ControlTemplate CreatePillButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(999));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        template.VisualTree = border;
        return template;
    }

    private sealed class SignatureStartupCanvas : FrameworkElement
    {
        private static readonly Color BgColor = Color.FromRgb(0x14, 0x16, 0x17);
        private static readonly Color WhiteColor = Color.FromRgb(0xF0, 0xF1, 0xE9);
        private static readonly Color GreenColor = Color.FromRgb(0xD5, 0xDA, 0x95);
        private static readonly Color DotHighlightColor = Color.FromRgb(0xF3, 0xF6, 0xCE);
        private static readonly Color DotEdgeColor = Color.FromRgb(0xB3, 0xBC, 0x70);

        private static readonly StreamGeometry FinalLogoGeometry = BuildFinalLogoGeometry();
        private static readonly RadialGradientBrush DotOrbBrush = BuildDotOrbBrush();
        private static readonly RadialGradientBrush ShadowUnitBrush = BuildShadowUnitBrush();
        private static readonly RadialGradientBrush AmbientSoftBrush = BuildAmbientUnitBrush(Color.FromRgb(0xA5, 0xAE, 0x99));
        private static readonly RadialGradientBrush AmbientGreenBrush = BuildAmbientUnitBrush(GreenColor);
        private static readonly LinearGradientBrush GreenTileBrush = BrushCache.Linear(Color.FromRgb(0xE7, 0xEB, 0xBB), Color.FromRgb(0xC5, 0xCC, 0x83));
        private static readonly LinearGradientBrush WhiteTileBrush = BrushCache.Linear(Color.FromRgb(0xF6, 0xF7, 0xEF), Color.FromRgb(0xC6, 0xCE, 0xCA));
        private static readonly LinearGradientBrush PcShellBrush = BrushCache.Linear(
            (0.0, Color.FromRgb(0x85, 0x8D, 0x84)),
            (0.20, Color.FromRgb(0x42, 0x49, 0x49)),
            (0.68, Color.FromRgb(0x23, 0x28, 0x28)),
            (1.0, Color.FromRgb(0x6D, 0x76, 0x6C)));
        private static readonly LinearGradientBrush PcScreenBrush = BrushCache.Linear(Color.FromRgb(0x30, 0x36, 0x37), Color.FromRgb(0x15, 0x18, 0x19));
        private static readonly LinearGradientBrush PcBaseBrush = BrushCache.Vertical(
            (0.0, Color.FromRgb(0x81, 0x8A, 0x81)),
            (0.26, Color.FromRgb(0x7A, 0x82, 0x7A)),
            (0.82, Color.FromRgb(0x59, 0x63, 0x5E)),
            (1.0, Color.FromRgb(0x4F, 0x58, 0x54)));
        private static readonly LinearGradientBrush PhoneShellBrush = BrushCache.Linear(
            (0.0, Color.FromRgb(0x85, 0x8D, 0x82)),
            (0.30, Color.FromRgb(0x3B, 0x42, 0x41)),
            (0.70, Color.FromRgb(0x25, 0x2A, 0x2B)),
            (1.0, Color.FromRgb(0x77, 0x80, 0x77)));
        private static readonly LinearGradientBrush PhoneScreenBrush = BrushCache.Linear(Color.FromRgb(0x30, 0x36, 0x37), Color.FromRgb(0x14, 0x18, 0x19));

        private static StreamGeometry BuildFinalLogoGeometry()
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(LogoPoints[0], isFilled: true, isClosed: true);
                for (var i = 1; i < LogoPoints.Length; i++)
                    ctx.LineTo(LogoPoints[i], isStroked: false, isSmoothJoin: false);
            }
            geom.Freeze();
            return geom;
        }

        private static RadialGradientBrush BuildDotOrbBrush()
        {
            var b = new RadialGradientBrush(new GradientStopCollection
            {
                new(DotHighlightColor, 0.0),
                new(GreenColor, 0.55),
                new(DotEdgeColor, 1.0)
            })
            {
                Center = new Point(0.36, 0.35),
                GradientOrigin = new Point(0.32, 0.30),
                RadiusX = 0.72,
                RadiusY = 0.72
            };
            b.Freeze();
            return b;
        }

        private static RadialGradientBrush BuildShadowUnitBrush()
        {
            var b = new RadialGradientBrush(Color.FromArgb(140, 0, 0, 0), Color.FromArgb(0, 0, 0, 0));
            b.Freeze();
            return b;
        }

        private static RadialGradientBrush BuildAmbientUnitBrush(Color rgb)
        {
            var b = new RadialGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(255, rgb.R, rgb.G, rgb.B), 0.0),
                new(Color.FromArgb(61, rgb.R, rgb.G, rgb.B), 0.42),
                new(Color.FromArgb(0, rgb.R, rgb.G, rgb.B), 1.0)
            });
            b.Freeze();
            return b;
        }

        private double _progress;
        private double _alpha = 1.0;

        public event Action<double, double, double>? FrameRendered;

        public void UpdateFrame(double progress, double alpha)
        {
            _progress = progress;
            _alpha = alpha;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            if (w <= 0 || h <= 0 || _alpha <= 0) return;

            dc.DrawRectangle(BrushCache.Get(BgColor, _alpha), null, new Rect(0, 0, w, h));

            var scale = ComputeDesktopScale(w, h);
            var ox = (w - ViewportWidth * scale) * 0.5;
            var oy = (h - ViewportHeight * scale) * 0.5;

            dc.PushTransform(new TranslateTransform(ox, oy));
            dc.PushTransform(new ScaleTransform(scale, scale));
            try
            {
                if (_progress >= 1.0)
                {
                    DrawFinalMark(dc, _alpha);
                }
                else
                {
                    var preludeAlpha = PreludeAlpha(_progress) * _alpha;
                    if (preludeAlpha > 0.001)
                    {
                        var preludeScale = PreludeScale(_progress);
                        dc.PushTransform(new ScaleTransform(preludeScale, preludeScale, ViewportWidth * 0.5, ViewportHeight * 0.5));
                        DrawFinalMark(dc, preludeAlpha);
                        dc.Pop();
                    }

                    if (_progress >= CoreStart)
                    {
                        var coreT = CoreProgress(_progress);
                        if (coreT < 0.49)
                        {
                            dc.PushTransform(new TranslateTransform(DevicePairOffsetX, 0.0));
                            DrawSwapWorkspace(dc, coreT, _alpha);
                            dc.Pop();
                        }
                        else
                        {
                            DrawFusionScene(dc, coreT, _alpha);
                        }
                    }
                }
            }
            finally
            {
                dc.Pop();
                dc.Pop();
            }
            FrameRendered?.Invoke(_progress, w, h);
        }

        private static void DrawFinalMark(DrawingContext dc, double alpha)
        {
            dc.DrawGeometry(BrushCache.Get(WhiteColor, alpha), null, FinalLogoGeometry);
            DrawPolishedDot(dc, DotTarget, DotRadius, 1.0, 1.0, 0.0, alpha);
        }

        private static void DrawGlyph(DrawingContext dc, Color fill, double alpha, Func<Point, Point>? transform)
        {
            if (alpha <= 0) return;
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                var first = transform != null ? transform(LogoPoints[0]) : LogoPoints[0];
                ctx.BeginFigure(first, isFilled: true, isClosed: true);
                for (var i = 1; i < LogoPoints.Length; i++)
                {
                    var pt = transform != null ? transform(LogoPoints[i]) : LogoPoints[i];
                    ctx.LineTo(pt, isStroked: false, isSmoothJoin: false);
                }
            }
            geom.Freeze();
            dc.DrawGeometry(BrushCache.Get(fill, alpha), null, geom);
        }

        private static void DrawPolishedDot(DrawingContext dc, Point center, double radius, double sx, double sy, double angleRad, double alpha)
        {
            if (radius <= 0 || alpha <= 0) return;
            dc.PushTransform(new TranslateTransform(center.X, center.Y));
            dc.PushTransform(new RotateTransform(angleRad * (180.0 / Math.PI)));
            dc.PushTransform(new ScaleTransform(sx, sy));

            if (alpha < 0.999) dc.PushOpacity(alpha);
            dc.DrawEllipse(DotOrbBrush, null, new Point(0, 0), radius, radius);
            if (alpha < 0.999) dc.Pop();
            dc.DrawEllipse(
                BrushCache.Get(Color.FromRgb(0xFF, 0xFF, 0xFF), 0.28 * alpha),
                null,
                new Point(-radius * 0.20, -radius * 0.44),
                radius * 0.28,
                radius * 0.15);

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        private static void DrawRound(
            DrawingContext dc,
            double x,
            double y,
            double w,
            double h,
            double rad,
            Brush? fill = null,
            Pen? stroke = null,
            double alpha = 1.0)
        {
            if (w <= 0 || h <= 0 || alpha <= 0) return;
            var r = Math.Min(rad, Math.Min(w, h) * 0.5);
            if (alpha < 0.999) dc.PushOpacity(alpha);
            dc.DrawRoundedRectangle(fill, stroke, new Rect(x, y, w, h), r, r);
            if (alpha < 0.999) dc.Pop();
        }

        private static void DrawLineSeg(DrawingContext dc, double x1, double y1, double x2, double y2, Color color, double width, double alpha)
        {
            if (alpha <= 0) return;
            dc.DrawLine(BrushCache.Pen(color, width, alpha), new Point(x1, y1), new Point(x2, y2));
        }

        private static void DrawShadowOval(DrawingContext dc, double x, double y, double rx, double ry, double alpha)
        {
            if (alpha <= 0 || rx <= 0 || ry <= 0) return;
            dc.PushOpacity(alpha);
            dc.DrawEllipse(ShadowUnitBrush, null, new Point(x, y), rx, ry);
            dc.Pop();
        }

        private static void DrawAmbient(DrawingContext dc, double x, double y, double radius, Color rgb, double alpha)
        {
            if (alpha <= 0 || radius <= 0) return;
            dc.PushOpacity(alpha);
            dc.DrawEllipse(rgb == GreenColor ? AmbientGreenBrush : AmbientSoftBrush, null, new Point(x, y), radius, radius);
            dc.Pop();
        }

        private static void DrawTaperedTrail(DrawingContext dc, double u, Color color, double strength, double span, Func<double, Point> route)
        {
            if (strength <= 0 || u <= 0 || u >= 1) return;
            const int n = 14;
            for (var i = 1; i <= n; i++)
            {
                var f = (double)i / n;
                var a = route(Clamp(u - span * (1.0 - (double)(i - 1) / n)));
                var b = route(Clamp(u - span * (1.0 - f)));
                DrawLineSeg(dc, a.X, a.Y, b.X, b.Y, color, 0.35 + 1.65 * f, f * f * strength);
            }
        }

        private static void DrawTile(DrawingContext dc, double x, double y, double w, double h, bool isGreen, double alpha)
        {
            if (alpha <= 0) return;
            DrawRound(dc, x, y, w, h, Math.Min(8.0, h * 0.2), isGreen ? GreenTileBrush : WhiteTileBrush, null, alpha);

            var ix = x + w * 0.17;
            var iy = y + h * 0.19;
            var sz = Math.Min(w * 0.34, h * 0.32);
            var ink = isGreen ? Color.FromRgb(0x41, 0x4C, 0x32) : Color.FromRgb(0x39, 0x43, 0x44);

            if (isGreen)
            {
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    ctx.BeginFigure(new Point(ix, iy), true, true);
                    ctx.LineTo(new Point(ix + sz * 0.62, iy), false, false);
                    ctx.LineTo(new Point(ix + sz, iy + sz * 0.35), false, false);
                    ctx.LineTo(new Point(ix + sz, iy + sz * 1.15), false, false);
                    ctx.LineTo(new Point(ix, iy + sz * 1.15), false, false);
                }
                geom.Freeze();
                dc.DrawGeometry(BrushCache.Get(ink, alpha), null, geom);
                DrawLineSeg(dc, ix + sz * 0.17, iy + sz * 0.70, ix + sz * 0.82, iy + sz * 0.70, GreenColor, 1.0, alpha);
            }
            else
            {
                var pw = sz * 1.25;
                var ph = sz * 1.05;
                DrawRound(dc, ix, iy + sz * 0.08, pw, ph, 1.8, null, BrushCache.Pen(ink, 1.1, alpha), alpha);
                dc.DrawEllipse(BrushCache.Get(ink, alpha), null, new Point(ix + pw * 0.72, iy + sz * 0.40), sz * 0.16, sz * 0.16);
                var mtn = new StreamGeometry();
                using (var ctx = mtn.Open())
                {
                    ctx.BeginFigure(new Point(ix + pw * 0.12, iy + sz * 0.96), true, true);
                    ctx.LineTo(new Point(ix + pw * 0.44, iy + sz * 0.56), false, false);
                    ctx.LineTo(new Point(ix + pw * 0.68, iy + sz * 0.82), false, false);
                    ctx.LineTo(new Point(ix + pw * 0.86, iy + sz * 0.66), false, false);
                    ctx.LineTo(new Point(ix + pw * 0.92, iy + sz * 0.96), false, false);
                }
                mtn.Freeze();
                dc.DrawGeometry(BrushCache.Get(ink, alpha * 0.9), null, mtn);
            }

            DrawLineSeg(dc, x + w * 0.17, y + h * 0.72, x + w * 0.82, y + h * 0.72, ink, Math.Max(1.0, h * 0.05), alpha * 0.85);
            DrawLineSeg(dc, x + w * 0.17, y + h * 0.84, x + w * 0.61, y + h * 0.84, ink, Math.Max(1.0, h * 0.035), alpha * 0.45);
        }

        private static void DrawEmptyTile(DrawingContext dc, double x, double y, double w, double h, double alpha)
        {
            if (alpha <= 0) return;
            DrawRound(dc, x, y, w, h, 7.0, BrushCache.Get(Color.FromRgb(0x30, 0x36, 0x37), alpha), BrushCache.Pen(Color.FromRgb(0x49, 0x53, 0x51), 0.65, alpha), 1.0);
            DrawLineSeg(dc, x + w * 0.27, y + h * 0.5, x + w * 0.73, y + h * 0.5, Color.FromRgb(0x6B, 0x76, 0x72), 1.0, alpha * 0.75);
        }

        private static void DrawPc(DrawingContext dc, double x, double y, double w, double h, double alpha, double sent, double received, double flash)
        {
            if (alpha <= 0) return;
            DrawShadowOval(dc, x + w * 0.5, y + h + 15.0, w * 0.62, 17.0, 0.9 * alpha);
            DrawRound(dc, x, y, w, h, 11.0, PcShellBrush, BrushCache.Pen(Color.FromRgb(0x8C, 0x95, 0x8B), 0.55, alpha), alpha);
            DrawRound(dc, x + 2.4, y + 2.5, w - 4.8, h - 5.0, 9.0, BrushCache.Get(Color.FromRgb(0x0F, 0x12, 0x12), alpha));

            var sx = x + 8.0;
            var sy = y + 9.0;
            var sw = w - 16.0;
            var sh = h - 19.0;
            DrawRound(dc, sx, sy, sw, sh, 6.0, PcScreenBrush, null, alpha);

            dc.PushClip(new RectangleGeometry(new Rect(sx, sy, sw, sh), 6.0, 6.0));
            DrawRound(dc, sx + 7.0, sy + 7.0, sw - 14.0, 10.0, 4.0, BrushCache.Get(Color.FromRgb(0x30, 0x36, 0x37), alpha));
            DrawRound(dc, sx + 11.0, sy + 10.0, sw - 60.0, 3.3, 1.6, BrushCache.Get(Color.FromRgb(0x4C, 0x57, 0x54), alpha));
            var cy = sy + 12.0;
            var controlX = sx + sw - 36.0;
            DrawLineSeg(dc, controlX - 3.0, cy + 1.0, controlX + 2.0, cy + 1.0, Color.FromRgb(0x84, 0x90, 0x8B), 0.8, alpha);
            DrawRound(dc, controlX + 9.0, cy - 2.0, 4.7, 4.5, 0.65, null, BrushCache.Pen(Color.FromRgb(0x84, 0x90, 0x8B), 0.75, alpha));
            DrawLineSeg(dc, controlX + 20.0, cy - 2.0, controlX + 24.0, cy + 2.0, Color.FromRgb(0x84, 0x90, 0x8B), 0.75, alpha);
            DrawLineSeg(dc, controlX + 24.0, cy - 2.0, controlX + 20.0, cy + 2.0, Color.FromRgb(0x84, 0x90, 0x8B), 0.75, alpha);

            DrawRound(dc, sx + 8.0, sy + 23.0, 41.0, sh - 31.0, 5.0, BrushCache.Get(Color.FromRgb(0x22, 0x26, 0x27), alpha));
            for (var i = 0; i < 4; i++)
            {
                var itemCol = i == 1 ? Color.FromRgb(0x9B, 0xA6, 0x84) : Color.FromRgb(0x50, 0x5A, 0x59);
                DrawRound(dc, sx + 14.0, sy + 33.0 + i * 14.0, 25.0 - (i % 2) * 5.0, 3.5, 1.8, BrushCache.Get(itemCol, alpha));
            }
            DrawRound(dc, sx + 57.0, sy + 24.0, sw - 65.0, sh - 32.0, 6.0, BrushCache.Get(Color.FromRgb(0x26, 0x2B, 0x2C), alpha));
            var tx = sx + 65.0;
            var ty = sy + 34.0;
            const double tw = 47.0;
            const double th = 56.0;
            DrawEmptyTile(dc, tx, ty, tw, th, sent * alpha);
            DrawTile(dc, tx, ty, tw, th, false, (1.0 - sent) * alpha);
            DrawEmptyTile(dc, tx + 57.0, ty, tw, th, (1.0 - received) * alpha);
            if (received > 0)
            {
                var slotScale = 1.0 + 0.10 * flash;
                dc.PushTransform(new ScaleTransform(slotScale, slotScale, tx + 57.0 + tw * 0.5, ty + th * 0.5));
                DrawTile(dc, tx + 57.0, ty, tw, th, true, received * alpha);
                dc.Pop();
            }
            if (flash > 0)
            {
                DrawRound(dc, tx + 54.0, ty - 3.0, tw + 6.0, th + 6.0, 8.0, null, BrushCache.Pen(GreenColor, 1.15, 0.65 * flash * alpha));
            }
            dc.Pop();

            DrawRound(dc, x + w * 0.5 - 2.0, y + 4.5, 4.0, 2.5, 1.3, BrushCache.Get(Color.FromRgb(0x77, 0x81, 0x7B), alpha));

            var baseGeom = new StreamGeometry();
            using (var ctx = baseGeom.Open())
            {
                ctx.BeginFigure(new Point(x + 2.0, y + h - 1.0), true, true);
                ctx.LineTo(new Point(x + w - 2.0, y + h - 1.0), false, false);
                ctx.LineTo(new Point(x + w + 15.0, y + h + 6.0), false, false);
                ctx.QuadraticBezierTo(new Point(x + w + 17.0, y + h + 9.0), new Point(x + w + 9.0, y + h + 10.0), false, false);
                ctx.LineTo(new Point(x - 9.0, y + h + 10.0), false, false);
                ctx.QuadraticBezierTo(new Point(x - 17.0, y + h + 9.0), new Point(x - 15.0, y + h + 6.0), false, false);
            }
            baseGeom.Freeze();
            if (alpha < 0.999) dc.PushOpacity(alpha);
            dc.DrawGeometry(PcBaseBrush, null, baseGeom);
            if (alpha < 0.999) dc.Pop();
            DrawLineSeg(dc, x - 8.0, y + h + 8.7, x + w + 8.0, y + h + 8.7, Color.FromRgb(0x99, 0xA1, 0x98), 0.55, 0.45 * alpha);
        }

        private static void DrawPhone(DrawingContext dc, double x, double y, double w, double h, double alpha, double sent, double received, double flash)
        {
            if (alpha <= 0) return;
            DrawShadowOval(dc, x + w * 0.5, y + h + 10.0, w * 0.72, 11.0, 0.8 * alpha);
            DrawRound(dc, x, y, w, h, 13.0, PhoneShellBrush, BrushCache.Pen(Color.FromRgb(0x9A, 0x9F, 0x96), 0.55, alpha), alpha);
            DrawRound(dc, x + 2.2, y + 2.2, w - 4.4, h - 4.4, 11.0, BrushCache.Get(Color.FromRgb(0x0C, 0x10, 0x10), alpha));
            DrawRound(dc, x + 4.8, y + 4.7, w - 9.6, h - 9.4, 9.0, PhoneScreenBrush, null, alpha);

            // Neutral Android-style top-center camera cutout (no status bar clutter or OS marks)
            dc.DrawEllipse(BrushCache.Get(Color.FromRgb(0x0A, 0x0D, 0x0D), alpha), BrushCache.Pen(Color.FromRgb(0x40, 0x48, 0x47), 0.5, alpha), new Point(x + w * 0.5, y + 10.5), 2.35, 2.35);
            DrawRound(dc, x + 12.0, y + 31.0, w - 24.0, h - 51.0, 6.0, BrushCache.Get(Color.FromRgb(0x24, 0x29, 0x2A), alpha));

            DrawEmptyTile(dc, x + 16.0, y + 37.0, w - 32.0, 45.0, sent * alpha);
            DrawTile(dc, x + 16.0, y + 37.0, w - 32.0, 45.0, true, (1.0 - sent) * alpha);
            DrawEmptyTile(dc, x + 16.0, y + 88.0, w - 32.0, 43.0, (1.0 - received) * alpha);
            if (received > 0)
            {
                var slotScale = 1.0 + 0.10 * flash;
                dc.PushTransform(new ScaleTransform(slotScale, slotScale, x + 16.0 + (w - 32.0) * 0.5, y + 88.0 + 21.5));
                DrawTile(dc, x + 16.0, y + 88.0, w - 32.0, 43.0, false, received * alpha);
                dc.Pop();
            }
            if (flash > 0)
            {
                DrawRound(dc, x + 13.0, y + 85.0, w - 26.0, 49.0, 9.0, null, BrushCache.Pen(GreenColor, 1.15, 0.60 * flash * alpha));
            }
            DrawRound(dc, x - 1.0, y + 39.0, 2.0, 23.0, 1.0, BrushCache.Get(Color.FromRgb(0x68, 0x6E, 0x67), alpha));
            DrawRound(dc, x + w - 1.0, y + 60.0, 2.0, 25.0, 1.0, BrushCache.Get(Color.FromRgb(0x65, 0x6D, 0x66), alpha));
        }

        private static void DrawSwapWorkspace(DrawingContext dc, double t, double alpha)
        {
            var arrival = SpringOut(t, 0.0, 0.17);
            var clampedArrival = Clamp(arrival);
            var dx = Mix(-235.0, 43.0, arrival);
            var dy = 94.0 + 16.0 * (1.0 - arrival);
            var px = Mix(510.0, 335.0, arrival);
            var py = 77.0 - 12.0 * (1.0 - arrival);

            DrawAmbient(dc, 240, 165, 230, Color.FromRgb(0xA5, 0xAE, 0x99), 0.07 * clampedArrival * alpha);

            var swapU = Soft(t, 0.17, 0.43);
            var swapActive = t >= 0.17 && t <= 0.43;
            var departed = t >= 0.17 ? 1.0 : 0.0;
            var arrived = t >= 0.43 ? 1.0 : 0.0;
            var arrivePulse = Math.Sin(Math.PI * Soft(t, 0.42, 0.49));

            var exchangeGlow = Math.Sin(Math.PI * swapU);
            if (exchangeGlow > 0)
            {
                DrawAmbient(dc, 280, 158, 96, GreenColor, 0.085 * exchangeGlow * alpha);
            }

            var linkAlpha = Soft(t, 0.08, 0.16) * (1.0 - Soft(t, 0.44, 0.49)) * alpha;
            if (linkAlpha > 0)
            {
                var left = dx + 235.0;
                var right = px - 6.0;
                if (right > left)
                {
                    DrawLineSeg(dc, left, 162.0, right, 162.0, GreenColor, 0.8, 0.30 * linkAlpha);
                }
            }

            DrawPc(dc, dx, dy, 226, 142, alpha, departed, arrived, arrivePulse);
            DrawPhone(dc, px, py, 83, 170, alpha, departed, arrived, arrivePulse);

            if (swapActive)
            {
                var lift = Math.Sin(Math.PI * swapU);
                var pop = 1.0 + 0.14 * lift;

                var greenPos = Bez(new Point(351, 114), new Point(307, 54), new Point(226, 82), new Point(173, 137), swapU);
                var gw = Mix(51, 47, swapU);
                var gh = Mix(45, 56, swapU);
                DrawTaperedTrail(dc, swapU, GreenColor, 0.36 * lift * alpha, 0.18, q =>
                {
                    var z = Bez(new Point(351, 114), new Point(307, 54), new Point(226, 82), new Point(173, 137), q);
                    return new Point(z.X + Mix(51, 47, q) * 0.5, z.Y + Mix(45, 56, q) * 0.5);
                });
                DrawShadowOval(dc, greenPos.X + gw * 0.5, greenPos.Y + gh + 9.0 + 12.0 * lift, gw * 0.55, 8.0, lift * 0.44 * alpha);
                dc.PushTransform(new ScaleTransform(pop, pop, greenPos.X + gw * 0.5, greenPos.Y + gh * 0.5));
                DrawTile(dc, greenPos.X, greenPos.Y, gw, gh, true, alpha);
                dc.Pop();

                var whitePos = Bez(new Point(116, 137), new Point(200, 218), new Point(270, 218), new Point(351, 165), swapU);
                var ww = Mix(47, 51, swapU);
                var wh = Mix(56, 43, swapU);
                DrawTaperedTrail(dc, swapU, WhiteColor, 0.30 * lift * alpha, 0.18, q =>
                {
                    var z = Bez(new Point(116, 137), new Point(200, 218), new Point(270, 218), new Point(351, 165), q);
                    return new Point(z.X + Mix(47, 51, q) * 0.5, z.Y + Mix(56, 43, q) * 0.5);
                });
                DrawShadowOval(dc, whitePos.X + ww * 0.5, whitePos.Y + wh + 8.0 + 11.0 * lift, ww * 0.55, 7.0, lift * 0.44 * alpha);
                dc.PushTransform(new ScaleTransform(pop, pop, whitePos.X + ww * 0.5, whitePos.Y + wh * 0.5));
                DrawTile(dc, whitePos.X, whitePos.Y, ww, wh, false, alpha);
                dc.Pop();
            }
        }

        private static void DrawTransformToMark(DrawingContext dc, double f, double alpha)
        {
            if (alpha <= 0) return;
            var brush = BrushCache.Get(WhiteColor, alpha);
            for (var k = 0; k < Parts.Length; k++)
            {
                var part = Parts[k];
                var src = AlignedSources[k];
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    var p0 = new Point(Mix(src[0].X, part[0].X, f), Mix(src[0].Y, part[0].Y, f));
                    ctx.BeginFigure(p0, true, true);
                    for (var i = 1; i < part.Length; i++)
                    {
                        ctx.LineTo(new Point(Mix(src[i].X, part[i].X, f), Mix(src[i].Y, part[i].Y, f)), false, false);
                    }
                }
                geom.Freeze();
                dc.DrawGeometry(brush, null, geom);
            }
        }

        private static void DrawFusionScene(DrawingContext dc, double t, double alpha)
        {
            var handoff = Soft(t, 0.49, 0.535);
            var shellFill = Soft(t, 0.485, 0.55);
            var fuse = Soft(t, 0.53, 0.675);
            var markReady = Soft(t, 0.655, 0.685);

            DrawAmbient(dc, 240, 165, 230, Color.FromRgb(0xA5, 0xAE, 0x99), 0.07 * (1.0 - markReady) * alpha);
            if (shellFill < 1.0)
            {
                var shellAlpha = (1.0 - shellFill) * alpha;
                dc.PushTransform(new TranslateTransform(DevicePairOffsetX, 0.0));
                DrawPc(dc, 43, 94, 226, 142, shellAlpha, 1.0, 1.0 - handoff, 0.0);
                DrawPhone(dc, 335, 77, 83, 170, shellAlpha, 1.0, 1.0, 0.0);
                dc.Pop();
            }
            if (shellFill > 0 && markReady < 1.0)
            {
                DrawTransformToMark(dc, fuse, shellFill * alpha);
            }
            if (markReady > 0)
            {
                DrawGlyph(dc, WhiteColor, markReady * alpha, p => VaultFlex(t, p));
            }
            if (t >= 0.49)
            {
                var trajectory = VaultPath(t);
                var p = trajectory.P;
                var v = trajectory.V;
                var cardMorph = Soft(t, 0.515, 0.653);
                var pos = p;
                if (t > 0.65 && t < 0.89)
                {
                    var f = VaultFlex(t, p);
                    var a = 1.0 - Soft(t, 0.828, 0.89);
                    pos = new Point(Mix(p.X, f.X, a), Mix(p.Y, f.Y, a));
                }
                if (t < 0.653)
                {
                    var w = Mix(47.0, 2.0 * DotRadius, cardMorph);
                    var h = Mix(56.0, 2.0 * DotRadius, cardMorph);
                    DrawRound(dc, pos.X - w * 0.5, pos.Y - h * 0.5, w, h, Mix(7.0, DotRadius, cardMorph), BrushCache.Get(GreenColor, handoff * alpha));
                    if (cardMorph < 1.0)
                    {
                        DrawTile(dc, pos.X - w * 0.5, pos.Y - h * 0.5, w, h, true, handoff * (1.0 - cardMorph) * alpha);
                    }
                }
                else
                {
                    var (deform, turn) = DotDeform(t, v);
                    var landedPos = new Point(pos.X, pos.Y + DotLandingOffsetY(t));
                    if (t > 0.82 && t < 0.93)
                    {
                        var a = Math.Sin(Math.PI * Soft(t, 0.82, 0.93));
                        var past1 = VaultPath(Math.Max(0.82, t - 0.028)).P;
                        var past2 = VaultPath(Math.Max(0.82, t - 0.014)).P;
                        DrawLineSeg(dc, past1.X, past1.Y, past2.X, past2.Y, GreenColor, 2.0, 0.14 * a * alpha);
                        DrawLineSeg(dc, past2.X, past2.Y, landedPos.X, landedPos.Y, GreenColor, 3.4, 0.24 * a * alpha);
                        DrawAmbient(dc, landedPos.X, landedPos.Y, 40, GreenColor, 0.12 * a * alpha);
                    }
                    var ripple = Soft(t, 0.92, 0.995);
                    if (ripple > 0 && ripple < 1.0)
                    {
                        dc.DrawEllipse(null, BrushCache.Pen(GreenColor, 1.8 * (1.0 - ripple * 0.5), 0.48 * (1.0 - ripple) * alpha), DotTarget, DotRadius + 22.0 * ripple, DotRadius + 22.0 * ripple);
                    }
                    var land = Math.Sin(Math.PI * Soft(t, 0.915, 0.992));
                    DrawAmbient(dc, landedPos.X, landedPos.Y, 48, GreenColor, 0.15 * land * alpha);
                    DrawPolishedDot(dc, landedPos, DotRadius, 1.0 / deform, deform, turn, alpha);
                }
            }
        }
    }

    private static class BrushCache
    {
        private static readonly System.Collections.Generic.Dictionary<uint, SolidColorBrush> SolidCache = new();
        private static readonly System.Collections.Generic.Dictionary<(uint Argb, int WidthKey), Pen> PenCache = new();

        public static SolidColorBrush Get(uint argb)
        {
            if (SolidCache.TryGetValue(argb, out var cached)) return cached;
            var c = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            var b = new SolidColorBrush(c);
            b.Freeze();
            SolidCache[argb] = b;
            return b;
        }

        public static SolidColorBrush Get(Color color, double alpha = 1.0)
        {
            var a = (byte)Math.Round(Clamp(alpha) * color.A);
            var argb = ((uint)a << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            return Get(argb);
        }

        public static Pen Pen(Color color, double width, double alpha = 1.0)
        {
            var a = (byte)Math.Round(Clamp(alpha) * color.A);
            var argb = ((uint)a << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            var widthKey = (int)Math.Round(width * 20.0);
            var key = (argb, widthKey);
            if (PenCache.TryGetValue(key, out var cached)) return cached;
            var p = new Pen(Get(argb), width)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            p.Freeze();
            PenCache[key] = p;
            return p;
        }

        public static LinearGradientBrush Linear(Color c0, Color c1)
        {
            var b = new LinearGradientBrush(c0, c1, new Point(0, 0), new Point(1, 1));
            b.Freeze();
            return b;
        }

        public static LinearGradientBrush Linear(params (double Offset, Color Color)[] stops)
        {
            var col = new GradientStopCollection(stops.Length);
            foreach (var (offset, color) in stops) col.Add(new GradientStop(color, offset));
            var b = new LinearGradientBrush(col, new Point(0, 0), new Point(1, 1));
            b.Freeze();
            return b;
        }

        public static LinearGradientBrush Vertical(params (double Offset, Color Color)[] stops)
        {
            var col = new GradientStopCollection(stops.Length);
            foreach (var (offset, color) in stops) col.Add(new GradientStop(color, offset));
            var b = new LinearGradientBrush(col, new Point(0, 0), new Point(0, 1));
            b.Freeze();
            return b;
        }
    }
}
