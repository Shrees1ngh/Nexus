using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Color = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Controls;

public enum BatteryLiquidTone
{
    Unavailable,
    Offline,
    Green,
    Amber,
    Red
}

/// <summary>
/// Compact, low-overhead WPF liquid battery indicator designed to drop directly into
/// existing telemetry pills (~22x13) without changing surrounding layout geometry.
/// </summary>
public partial class CompactLiquidBatteryIndicator : UserControl
{
    private const double DefaultChamberHeight = 7.8;
    private const double WavePeriodWidth = 18.0;
    private const double WaveBaselineY = 1.1;

    private static readonly Color GreenLiquidColor = Color.FromRgb(0x67, 0xD1, 0x96);
    private static readonly Color AmberLiquidColor = Color.FromRgb(0xE8, 0xB8, 0x5A);
    private static readonly Color RedLiquidColor = Color.FromRgb(0xE8, 0x7D, 0x75);
    private static readonly Color OfflineLiquidColor = Color.FromRgb(0x77, 0x81, 0x81);
    private static readonly Color TransparentLiquidColor = Color.FromArgb(0x00, 0x77, 0x81, 0x81);

    private static readonly Geometry FrozenWaveGeometry = CreateSeamlessWaveGeometry();

    private DoubleAnimation? _waveAnimation;
    private bool _isWaveRunning;
    private bool _hasInitializedLevel;

    public static readonly DependencyProperty BatteryPercentProperty =
        DependencyProperty.Register(nameof(BatteryPercent), typeof(int?), typeof(CompactLiquidBatteryIndicator),
            new PropertyMetadata(null, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty HasBatteryLevelProperty =
        DependencyProperty.Register(nameof(HasBatteryLevel), typeof(bool), typeof(CompactLiquidBatteryIndicator),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty IsChargingProperty =
        DependencyProperty.Register(nameof(IsCharging), typeof(bool), typeof(CompactLiquidBatteryIndicator),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty IsStaleOfflineProperty =
        DependencyProperty.Register(nameof(IsStaleOffline), typeof(bool), typeof(CompactLiquidBatteryIndicator),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty ReducedMotionProperty =
        DependencyProperty.Register(nameof(ReducedMotion), typeof(bool), typeof(CompactLiquidBatteryIndicator),
            new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public int? BatteryPercent
    {
        get => (int?)GetValue(BatteryPercentProperty);
        set => SetValue(BatteryPercentProperty, value);
    }

    public bool HasBatteryLevel
    {
        get => (bool)GetValue(HasBatteryLevelProperty);
        set => SetValue(HasBatteryLevelProperty, value);
    }

    public bool IsCharging
    {
        get => (bool)GetValue(IsChargingProperty);
        set => SetValue(IsChargingProperty, value);
    }

    public bool IsStaleOffline
    {
        get => (bool)GetValue(IsStaleOfflineProperty);
        set => SetValue(IsStaleOfflineProperty, value);
    }

    public bool ReducedMotion
    {
        get => (bool)GetValue(ReducedMotionProperty);
        set => SetValue(ReducedMotionProperty, value);
    }

    public CompactLiquidBatteryIndicator()
    {
        InitializeComponent();
        WavePath.Data = FrozenWaveGeometry;
        Loaded += (_, _) => ApplyVisualState(animateLevel: false);
        Unloaded += (_, _) => StopWaveAnimation();
        IsVisibleChanged += (_, _) => EvaluateWaveState();
        ChamberHost.SizeChanged += (_, _) =>
        {
            if (IsLoaded) ApplyVisualState(animateLevel: false);
        };
    }

    public static BatteryLiquidTone ResolveTone(int? percent, bool hasBatteryLevel, bool isStaleOffline)
    {
        if (!hasBatteryLevel || percent is null) return BatteryLiquidTone.Unavailable;
        if (isStaleOffline) return BatteryLiquidTone.Offline;
        var clamped = Math.Clamp(percent.Value, 0, 100);
        return clamped switch
        {
            >= 70 => BatteryLiquidTone.Green,
            >= 30 => BatteryLiquidTone.Amber,
            _ => BatteryLiquidTone.Red
        };
    }

    public static Color ResolveLiquidColor(int? percent, bool hasBatteryLevel, bool isStaleOffline) =>
        ResolveTone(percent, hasBatteryLevel, isStaleOffline) switch
        {
            BatteryLiquidTone.Green => GreenLiquidColor,
            BatteryLiquidTone.Amber => AmberLiquidColor,
            BatteryLiquidTone.Red => RedLiquidColor,
            BatteryLiquidTone.Offline => OfflineLiquidColor,
            _ => TransparentLiquidColor
        };

    public static double ComputeFillRatio(int? percent, bool hasBatteryLevel)
    {
        if (!hasBatteryLevel || percent is null) return 0.0;
        var clamped = Math.Clamp(percent.Value, 0, 100);
        if (clamped == 0) return 0.0;
        // Keep low levels (e.g., 1..5%) visibly distinct from an empty shell.
        return Math.Max(0.14, clamped / 100.0);
    }

    private static void OnVisualStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CompactLiquidBatteryIndicator control)
        {
            control.ApplyVisualState(animateLevel: control._hasInitializedLevel);
        }
    }

    private void ApplyVisualState(bool animateLevel)
    {
        var pct = BatteryPercent;
        var hasLevel = HasBatteryLevel && pct is not null;
        var offline = IsStaleOffline;
        var charging = hasLevel && !offline && IsCharging;

        WavePath.Opacity = hasLevel ? (offline ? 0.55 : 0.94) : 0.0;
        WavePath.Visibility = hasLevel ? Visibility.Visible : Visibility.Collapsed;

        // Show charging lightning overlay strictly while connected and actively charging.
        ChargingBoltIcon.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;

        var targetColor = ResolveLiquidColor(pct, hasLevel, offline);
        var targetY = ComputeTargetTranslateY(pct, hasLevel);
        var duration = animateLevel && !ReducedMotion && SystemParameters.ClientAreaAnimation
            ? TimeSpan.FromMilliseconds(450)
            : TimeSpan.Zero;

        if (duration > TimeSpan.Zero)
        {
            var levelAnim = new DoubleAnimation(targetY, duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            WaveVerticalTransform.BeginAnimation(TranslateTransform.YProperty, levelAnim, HandoffBehavior.SnapshotAndReplace);

            var colorAnim = new ColorAnimation(targetColor, duration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            };
            LiquidFillBrush.BeginAnimation(SolidColorBrush.ColorProperty, colorAnim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            WaveVerticalTransform.BeginAnimation(TranslateTransform.YProperty, null);
            WaveVerticalTransform.Y = targetY;
            LiquidFillBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            LiquidFillBrush.Color = targetColor;
        }

        _hasInitializedLevel = true;
        EvaluateWaveState();
    }

    private double ComputeTargetTranslateY(int? percent, bool hasLevel)
    {
        var height = ChamberHost.ActualHeight > 1.0 ? ChamberHost.ActualHeight : DefaultChamberHeight;
        var ratio = ComputeFillRatio(percent, hasLevel);
        if (ratio <= 0.0) return height + 2.0;
        if (percent >= 100) return -2.2; // Tuck wave troughs cleanly above top edge at 100%.
        return height * (1.0 - ratio) - WaveBaselineY;
    }

    private void EvaluateWaveState()
    {
        var pct = BatteryPercent;
        var shouldAnimate = IsLoaded &&
                            IsVisible &&
                            HasBatteryLevel &&
                            !IsStaleOffline &&
                            !ReducedMotion &&
                            SystemParameters.ClientAreaAnimation &&
                            pct is > 0 and < 100;

        if (shouldAnimate)
        {
            StartWaveAnimation();
        }
        else
        {
            StopWaveAnimation();
        }
    }

    private void StartWaveAnimation()
    {
        if (_isWaveRunning) return;
        _waveAnimation ??= new DoubleAnimation(0.0, -WavePeriodWidth, TimeSpan.FromSeconds(2.6))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(_waveAnimation, 20);
        WaveHorizontalTransform.BeginAnimation(TranslateTransform.XProperty, _waveAnimation);
        _isWaveRunning = true;
    }

    private void StopWaveAnimation()
    {
        if (!_isWaveRunning) return;
        WaveHorizontalTransform.BeginAnimation(TranslateTransform.XProperty, null);
        WaveHorizontalTransform.X = 0.0;
        _isWaveRunning = false;
    }

    private static Geometry CreateSeamlessWaveGeometry()
    {
        // Two identical sine periods across 36px (each 18px) so translating 0 -> -18px loops seamlessly.
        const double totalWidth = WavePeriodWidth * 2.0;
        const double amplitude = 0.7;
        const double bottomY = 16.0;

        var fig = new PathFigure { StartPoint = new System.Windows.Point(0, WaveBaselineY), IsClosed = true, IsFilled = true };
        const int steps = 24;
        for (var i = 1; i <= steps; i++)
        {
            var x = (totalWidth * i) / steps;
            var angle = 2.0 * Math.PI * (x / WavePeriodWidth);
            var y = WaveBaselineY + Math.Sin(angle) * amplitude;
            fig.Segments.Add(new LineSegment(new System.Windows.Point(x, y), isStroked: false));
        }
        fig.Segments.Add(new LineSegment(new System.Windows.Point(totalWidth, bottomY), isStroked: false));
        fig.Segments.Add(new LineSegment(new System.Windows.Point(0, bottomY), isStroked: false));

        var geometry = new PathGeometry([fig]);
        geometry.Freeze();
        return geometry;
    }
}
