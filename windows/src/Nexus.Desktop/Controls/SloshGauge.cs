using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Nexus.Desktop.Controls;

/// <summary>
/// Interactive liquid tank gauge with spring-damped sloshing wave physics,
/// rolling surface ripples, scale ticks, and contrast-adaptive readout.
/// </summary>
public sealed class SloshGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(
            nameof(Value),
            typeof(double),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(
                0.0,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                OnValueChanged));

    public static readonly DependencyProperty LiquidColorProperty =
        DependencyProperty.Register(
            nameof(LiquidColor),
            typeof(Color),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(Color.FromRgb(0xD5, 0xDA, 0x95), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GlassColorProperty =
        DependencyProperty.Register(
            nameof(GlassColor),
            typeof(Color),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(Color.FromRgb(0x1D, 0x20, 0x22), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BorderColorProperty =
        DependencyProperty.Register(
            nameof(BorderColor),
            typeof(Color),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(Color.FromRgb(0x3A, 0x43, 0x44), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(double),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TicksProperty =
        DependencyProperty.Register(
            nameof(Ticks),
            typeof(int),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata(5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ViscosityProperty =
        DependencyProperty.Register(nameof(Viscosity), typeof(double), typeof(SloshGauge), new PropertyMetadata(0.35));

    public static readonly DependencyProperty TiltProperty =
        DependencyProperty.Register(nameof(Tilt), typeof(double), typeof(SloshGauge), new PropertyMetadata(0.30));

    public static readonly DependencyProperty SplashProperty =
        DependencyProperty.Register(nameof(Splash), typeof(double), typeof(SloshGauge), new PropertyMetadata(0.20));

    public static readonly DependencyProperty UnitProperty =
        DependencyProperty.Register(
            nameof(Unit),
            typeof(string),
            typeof(SloshGauge),
            new FrameworkPropertyMetadata("%", FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Color LiquidColor
    {
        get => (Color)GetValue(LiquidColorProperty);
        set => SetValue(LiquidColorProperty, value);
    }

    public Color GlassColor
    {
        get => (Color)GetValue(GlassColorProperty);
        set => SetValue(GlassColorProperty, value);
    }

    public Color BorderColor
    {
        get => (Color)GetValue(BorderColorProperty);
        set => SetValue(BorderColorProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public int Ticks
    {
        get => (int)GetValue(TicksProperty);
        set => SetValue(TicksProperty, value);
    }

    public double Viscosity
    {
        get => (double)GetValue(ViscosityProperty);
        set => SetValue(ViscosityProperty, value);
    }

    public double Tilt
    {
        get => (double)GetValue(TiltProperty);
        set => SetValue(TiltProperty, value);
    }

    public double Splash
    {
        get => (double)GetValue(SplashProperty);
        set => SetValue(SplashProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    public event EventHandler? DragStarted;
    public event EventHandler? DragCompleted;

    private const double SubStep = 1.0 / 120.0;
    private const double DtMax = 0.05;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastSeconds;
    private double _simSeconds;
    private double _x = 60.0;
    private double _v;
    private double _slope;
    private double _rate;
    private double _curl;
    private double _curlRate;
    private double _targetL = 60.0;
    private double _pull = 0.84;
    private bool _isDragging;
    private bool _renderingHooked;

    public SloshGauge()
    {
        Focusable = true;
        Cursor = System.Windows.Input.Cursors.SizeNS;
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => UpdateHook();
        Loaded += (_, _) =>
        {
            _x = Math.Clamp(Value, 0.0, 100.0);
            _targetL = _x;
            UpdateHook();
        };
        Unloaded += (_, _) => Unhook();
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SloshGauge gauge)
        {
            var next = Math.Clamp((double)e.NewValue, 0.0, 100.0);
            gauge._targetL = next;
            if (!gauge._isDragging)
            {
                gauge._pull = 0.84;
            }
            if (gauge.Viscosity <= 0.0)
            {
                gauge._x = next;
                gauge._v = 0.0;
            }
            gauge.UpdateHook();
            gauge.InvalidateVisual();
        }
    }

    private void UpdateHook()
    {
        var hasMotion = _isDragging ||
            Math.Abs(_targetL - _x) >= 0.05 ||
            Math.Abs(_v) >= 2.0 ||
            Math.Abs(_curlRate) >= 0.05 ||
            Math.Abs(_curl) >= 0.004 ||
            Math.Abs(_rate) >= 0.05 ||
            Math.Abs(_slope) >= 0.005;
        var needAnim = IsLoaded && IsVisible && hasMotion;
        if (needAnim && !_renderingHooked)
        {
            _lastSeconds = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }
        else if (!needAnim && _renderingHooked)
        {
            Unhook();
        }
    }

    private void Unhook()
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
        var dt = Math.Clamp(now - _lastSeconds, 0.001, DtMax);
        _lastSeconds = now;

        var vis = Math.Clamp(Viscosity, 0.0, 1.0);
        if (vis <= 0.0)
        {
            _x = _targetL;
            _v = _slope = _rate = _curl = _curlRate = 0.0;
        }
        else
        {
            _simSeconds += dt;
            var freq = (_isDragging ? 44.0 : 23.0) - 13.0 * vis;
            var k = freq * freq;
            var c = 2.0 * (_isDragging ? 0.84 : 0.68) * freq;
            var rest = Math.Clamp(Splash, 0.0, 1.0) * 0.55;

            var steps = Math.Max(1, (int)Math.Ceiling(dt / SubStep));
            var h = dt / steps;
            for (var i = 0; i < steps; i++)
            {
                _v += (k * (_targetL - _x) - c * _v) * h;
                var force = Math.Tanh(_v / 190.0) * Tilt;
                var tiltTarget = force * 3.2 * _pull;
                var curlTarget = force * (2.0 * _pull * _pull - 1.0) * (0.9 + Splash);
                _curlRate += (390.0 * (curlTarget - _curl) - (10.0 + 8.0 * vis) * _curlRate) * h;
                _curl += _curlRate * h;
                _rate += (192.0 * (tiltTarget - _slope) - (6.0 + 8.0 * vis) * _rate) * h;
                _slope += _rate * h;
                _x += _v * h;

                if (_x > 100.0)
                {
                    _x = 100.0;
                    _v = -_v * rest;
                }
                else if (_x < 0.0)
                {
                    _x = 0.0;
                    _v = -_v * rest;
                }
            }

            if (Math.Abs(_targetL - _x) < 0.05 &&
                Math.Abs(_v) < 2.0 &&
                Math.Abs(_curlRate) < 0.05 &&
                Math.Abs(_curl) < 0.004 &&
                Math.Abs(_rate) < 0.05 &&
                Math.Abs(_slope) < 0.005)
            {
                _rate = _slope = _curl = _curlRate = 0.0;
                _x = _targetL;
                _v = 0.0;
            }
        }

        InvalidateVisual();
        UpdateHook();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled) return;
        base.OnMouseLeftButtonDown(e);
        Focus();
        _isDragging = true;
        CaptureMouse();
        DragStarted?.Invoke(this, EventArgs.Empty);
        UpdateFromPointer(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging) return;
        UpdateFromPointer(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        DragCompleted?.Invoke(this, EventArgs.Empty);
        UpdateHook();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isDragging)
        {
            _isDragging = false;
            DragCompleted?.Invoke(this, EventArgs.Empty);
            UpdateHook();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!IsEnabled) return;
        base.OnMouseWheel(e);
        var step = e.Delta > 0 ? 4.0 : -4.0;
        SetCurrentValue(ValueProperty, Math.Round(Math.Clamp(Value + step, 0.0, 100.0)));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!IsEnabled) return;
        base.OnKeyDown(e);
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10.0 : 2.0;
        double? next = e.Key switch
        {
            Key.Up or Key.Right => Value + step,
            Key.Down or Key.Left => Value - step,
            Key.PageUp => Value + 10.0,
            Key.PageDown => Value - 10.0,
            Key.Home => 0.0,
            Key.End => 100.0,
            _ => null
        };
        if (next.HasValue)
        {
            SetCurrentValue(ValueProperty, Math.Round(Math.Clamp(next.Value, 0.0, 100.0)));
            e.Handled = true;
        }
    }

    private void UpdateFromPointer(Point pos)
    {
        var h = ActualHeight;
        var w = ActualWidth;
        if (h <= 1 || w <= 1) return;
        _pull = Math.Cos(Math.PI * Math.Clamp(pos.X / w, 0.0, 1.0));
        var next = Math.Round(Math.Clamp((1.0 - pos.Y / h) * 100.0, 0.0, 100.0));
        if (Math.Abs(next - Value) >= 0.5)
        {
            SetCurrentValue(ValueProperty, next);
        }
        UpdateHook();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        var r = Math.Min(CornerRadius, Math.Min(w, h) * 0.5);
        var tankRect = new Rect(0, 0, w, h);
        var clipGeo = new RectangleGeometry(tankRect, r, r);
        clipGeo.Freeze();

        dc.PushOpacity(IsEnabled ? 1.0 : 0.45);
        dc.PushClip(clipGeo);

        // Glass tank background (explicitly rounded)
        var glassBrush = new SolidColorBrush(GlassColor);
        glassBrush.Freeze();
        dc.DrawRoundedRectangle(glassBrush, null, tankRect, r, r);

        // Liquid wave computation
        var surfaceY = h * (1.0 - Math.Clamp(_x, 0.0, 100.0) / 100.0);
        var edge = Math.Clamp(Math.Min(surfaceY, h - surfaceY) / (0.22 * w), 0.0, 1.0);
        var moving = Viscosity > 0.0 && Tilt > 0.0;
        var lean = moving ? edge * Math.Clamp(_slope * 0.15, -0.22, 0.22) : 0.0;
        var kick = moving ? edge * Math.Clamp(_curl * 0.24, -0.10, 0.10) : 0.0;
        var swell = moving && IsEnabled ? edge * Math.Min(0.055, Tilt * 0.12) : 0.0;

        if (_x > 0.01)
        {
            // Back ripple layer (translucent depth), mathematically intersected with rounded tank
            var backGeo = Geometry.Combine(
                clipGeo,
                BuildWaveGeometry(w, h, surfaceY, lean, kick, swell, _simSeconds, isBack: true),
                GeometryCombineMode.Intersect,
                null);
            backGeo.Freeze();
            var backBrush = new SolidColorBrush(Color.FromArgb(108, LiquidColor.R, LiquidColor.G, LiquidColor.B));
            backBrush.Freeze();
            dc.DrawGeometry(backBrush, null, backGeo);

            // Front liquid body, mathematically intersected with rounded tank
            var frontGeo = Geometry.Combine(
                clipGeo,
                BuildWaveGeometry(w, h, surfaceY, lean, kick, swell, _simSeconds, isBack: false),
                GeometryCombineMode.Intersect,
                null);
            frontGeo.Freeze();
            var frontBrush = new SolidColorBrush(LiquidColor);
            frontBrush.Freeze();
            dc.DrawGeometry(frontBrush, null, frontGeo);
        }

        // Contrast-adaptive ink colors
        var onGlass = GetContrastColor(GlassColor);
        var onLiquid = GetContrastColor(LiquidColor);

        // Scale ticks on the right
        if (Ticks > 0)
        {
            var totalSub = Ticks * 5;
            for (var i = 1; i < totalSub; i++)
            {
                var major = i % 5 == 0;
                var ty = (i * h) / totalSub;
                var x1 = w - Math.Min(w * 0.21, major ? 20.0 : 12.0);
                var x2 = w - Math.Min(9.0, w * 0.09);
                var overLiquid = ty >= surfaceY;
                var tickColor = overLiquid ? onLiquid : onGlass;
                var tickAlpha = (byte)(major ? 148 : 64);
                var penBrush = new SolidColorBrush(Color.FromArgb(tickAlpha, tickColor.R, tickColor.G, tickColor.B));
                penBrush.Freeze();
                var pen = new Pen(penBrush, major ? 1.5 : 1.0)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                pen.Freeze();
                dc.DrawLine(pen, new Point(x1, ty), new Point(x2, ty));
            }
        }

        // Tabular readout at bottom-left
        var inset = Math.Min(14.0, w * 0.12);
        var readoutColor = (h - surfaceY) > Math.Min(28.0, w * 0.25) ? onLiquid : onGlass;
        var readoutBrush = new SolidColorBrush(readoutColor);
        readoutBrush.Freeze();
        var fontSize = Math.Clamp(Math.Round(w * 0.21), 13.0, 26.0);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var numText = ((int)Math.Round(_targetL)).ToString(CultureInfo.InvariantCulture);
        var ftNum = new FormattedText(
            numText,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            fontSize,
            readoutBrush,
            dpi);

        var ftUnit = new FormattedText(
            Unit ?? "%",
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
            fontSize * 0.58,
            new SolidColorBrush(Color.FromArgb(200, readoutColor.R, readoutColor.G, readoutColor.B)),
            dpi);

        var numY = h - inset - ftNum.Height;
        dc.DrawText(ftNum, new Point(inset, numY));
        dc.DrawText(ftUnit, new Point(inset + ftNum.Width + 2.0, numY + ftNum.Baseline - ftUnit.Baseline));

        dc.Pop(); // clip

        // Crisp subtle border around tank
        var borderBrush = new SolidColorBrush(BorderColor);
        borderBrush.Freeze();
        var borderPen = new Pen(borderBrush, 1.0);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(null, borderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0), r, r);

        dc.Pop(); // opacity
    }

    private static StreamGeometry BuildWaveGeometry(
        double w,
        double h,
        double surfaceY,
        double lean,
        double kick,
        double swell,
        double seconds,
        bool isBack)
    {
        var geo = new StreamGeometry();
        const int segments = 28;
        using (var ctx = geo.Open())
        {
            for (var i = 0; i <= segments; i++)
            {
                var u = (double)i / segments;
                var x = u * w;
                var theta = u * Math.PI;
                var primary = Math.Cos(theta);
                var second = Math.Cos(2.0 * theta);
                var third = Math.Cos(3.0 * theta);
                var roll = Math.Sin(seconds * 1.7 + 1.1) * primary + 0.57 * Math.Sin(seconds * 2.43) * second;
                var drift = 0.27 * Math.Cos(seconds * 3.11 + 0.4) * third;

                var crest = lean * primary + kick * second + swell * (roll + drift);
                var offsetNorm = isBack
                    ? (0.52 * lean * primary - kick * third - swell * (roll - drift))
                    : (crest + 0.16 * lean * third);

                var y = Math.Clamp(surfaceY - offsetNorm * w, 0.0, h);
                if (i == 0)
                {
                    ctx.BeginFigure(new Point(x, y), isFilled: true, isClosed: true);
                }
                else
                {
                    ctx.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: true);
                }
            }
            ctx.LineTo(new Point(w, h), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(0, h), isStroked: false, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static Color GetContrastColor(Color bg)
    {
        var lum = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000.0;
        return lum >= 150.0
            ? Color.FromRgb(0x14, 0x16, 0x17)
            : Color.FromRgb(0xF0, 0xF1, 0xE9);
    }
}
