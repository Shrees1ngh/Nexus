using System;
using System.Collections.Generic;
using System.Windows;
using Point = System.Windows.Point;

namespace Nexus.Desktop.Controls;

/// <summary>
/// Pure C# geometry, spring physics, and timeline math for the
/// Nexus Signature Startup Animation (480x320 logical viewport).
/// </summary>
public static class SignatureStartupTimeline
{
    public const double ViewportWidth = 480.0;
    public const double ViewportHeight = 320.0;
    public const double DevicePairWidth = 390.0;
    public const double DevicePairOffsetX = 17.0;
    public const double DefaultDurationMs = 4000.0;
    public const double HoldAfterFinishMs = 340.0;
    public const double FadeOutMs = 260.0;
    public const double SkipFadeMs = 160.0;
    public const double ReducedMotionHoldMs = 420.0;
    public const double ReducedMotionFadeMs = 180.0;
    public const double MaxFrameDeltaMs = 50.0;
    public const double StallThresholdMs = 50.0;
    public const double PreludeEnd = 0.14;
    public const double PreludeHoldEnd = 0.08;
    public const double CoreStart = 0.10;
    public const double CompactPlaybackRate = 1.25;
    public const int MorphVertexCount = 112;

    public enum StartupStage
    {
        WaitingForRender,
        Prelude,
        DeviceReveal,
        Exchange,
        Settle,
        Fusion,
        Vault,
        FinalHold,
        FadeOut,
        Completed
    }

    public readonly record struct FrameSnapshot(
        double Progress,
        double OverlayAlpha,
        StartupStage Stage,
        bool JustStarted,
        bool StageChanged,
        bool IsStall,
        double RawDeltaMs,
        bool IsCompleted);

    /// <summary>
    /// Pure, testable frame-clock and lifecycle controller for the startup animation.
    /// Separates overlay preparation from clock start, requires a valid first render
    /// (and optional splash exit gate), bounds abnormal frame gaps, and ensures the
    /// final logo is rendered before the hold/fade transition begins.
    /// </summary>
    public sealed class StartupFrameClock
    {
        private readonly double _durationMs;
        private readonly double _playbackRate;
        private readonly bool _reducedMotion;
        private readonly bool _requireSplashExit;

        private bool _isPrepared;
        private bool _hasValidFirstRender;
        private bool _splashExited;
        private bool _started;
        private bool _finalLogoRendered;
        private bool _isSkipping;
        private bool _completed;
        private double _lastTimestampMs;
        private double _elapsedMs;
        private double _skipElapsedMs;
        private double _skipStartAlpha = 1.0;
        private StartupStage _stage = StartupStage.WaitingForRender;

        public int StallCount { get; private set; }
        public double MaxStallMs { get; private set; }
        public double ElapsedMs => _elapsedMs;
        public bool IsPrepared => _isPrepared;
        public bool HasValidFirstRender => _hasValidFirstRender;
        public bool SplashExited => _splashExited;
        public bool IsStarted => _started;
        public bool FinalLogoRendered => _finalLogoRendered;
        public bool IsCompleted => _completed;
        public StartupStage Stage => _stage;
        public bool CanStartClock => _isPrepared && _hasValidFirstRender && (!_requireSplashExit || _splashExited) && !_completed;

        public StartupFrameClock(
            bool reducedMotion = false,
            double durationMs = DefaultDurationMs,
            double playbackRate = 1.0,
            bool requireSplashExit = false)
        {
            _reducedMotion = reducedMotion;
            _durationMs = Math.Max(1000.0, durationMs);
            _playbackRate = Math.Max(0.25, playbackRate);
            _requireSplashExit = requireSplashExit;
            _splashExited = !requireSplashExit;
        }

        public void MarkPrepared() => _isPrepared = true;
        public void MarkSplashExited() => _splashExited = true;
        public void MarkValidFirstRender() => _hasValidFirstRender = true;
        public void MarkFinalLogoRendered() => _finalLogoRendered = true;

        public void BeginSkip(double currentAlpha)
        {
            if (_completed || _isSkipping) return;
            _isSkipping = true;
            _skipElapsedMs = 0.0;
            _skipStartAlpha = Clamp(currentAlpha);
        }

        public FrameSnapshot AdvanceFrame(double timestampMs)
        {
            if (_completed)
            {
                return new FrameSnapshot(_reducedMotion ? 1.0 : 1.0, 0.0, StartupStage.Completed, false, false, false, 0.0, true);
            }

            if (_isSkipping && _started)
            {
                var rawSkipDt = Math.Max(0.0, timestampMs - _lastTimestampMs);
                _lastTimestampMs = timestampMs;
                var clampedSkipDt = Math.Min(rawSkipDt, MaxFrameDeltaMs);
                _skipElapsedMs += clampedSkipDt;
                var fade = Clamp(_skipElapsedMs / SkipFadeMs);
                var alpha = _skipStartAlpha * (1.0 - fade);
                if (fade >= 1.0)
                {
                    _completed = true;
                    var changed = _stage != StartupStage.Completed;
                    _stage = StartupStage.Completed;
                    return new FrameSnapshot(_reducedMotion ? 1.0 : Clamp(_elapsedMs / _durationMs), 0.0, StartupStage.Completed, false, changed, rawSkipDt > StallThresholdMs, rawSkipDt, true);
                }
                return new FrameSnapshot(_reducedMotion ? 1.0 : Clamp(_elapsedMs / _durationMs), alpha, StartupStage.FadeOut, false, false, rawSkipDt > StallThresholdMs, rawSkipDt, false);
            }

            if (!CanStartClock)
            {
                return new FrameSnapshot(_reducedMotion ? 1.0 : 0.0, 1.0, StartupStage.WaitingForRender, false, false, false, 0.0, false);
            }

            var justStarted = false;
            var rawDeltaMs = 0.0;
            var isStall = false;
            if (!_started)
            {
                _started = true;
                _lastTimestampMs = timestampMs;
                _elapsedMs = 0.0;
                justStarted = true;
            }
            else
            {
                rawDeltaMs = Math.Max(0.0, timestampMs - _lastTimestampMs);
                _lastTimestampMs = timestampMs;
                if (rawDeltaMs > StallThresholdMs)
                {
                    isStall = true;
                    StallCount++;
                    if (rawDeltaMs > MaxStallMs) MaxStallMs = rawDeltaMs;
                }
                var clampedDeltaMs = Math.Min(rawDeltaMs, MaxFrameDeltaMs);
                _elapsedMs += clampedDeltaMs * (_reducedMotion ? 1.0 : _playbackRate);
            }

            if (_reducedMotion)
            {
                var nextStage = _elapsedMs < ReducedMotionHoldMs
                    ? StartupStage.FinalHold
                    : (_elapsedMs < ReducedMotionHoldMs + ReducedMotionFadeMs ? StartupStage.FadeOut : StartupStage.Completed);
                var fade = _elapsedMs < ReducedMotionHoldMs
                    ? 0.0
                    : Clamp((_elapsedMs - ReducedMotionHoldMs) / ReducedMotionFadeMs);
                var changed = nextStage != _stage;
                _stage = nextStage;
                if (nextStage == StartupStage.Completed) _completed = true;
                return new FrameSnapshot(1.0, 1.0 - fade, nextStage, justStarted, changed, isStall, rawDeltaMs, _completed);
            }

            var progress = Clamp(_elapsedMs / _durationMs);
            // Do not allow hold/fade countdown until the final logo frame has actually rendered.
            if (progress >= 1.0 && !_finalLogoRendered)
            {
                _elapsedMs = _durationMs;
                var changedWait = _stage != StartupStage.FinalHold;
                _stage = StartupStage.FinalHold;
                return new FrameSnapshot(1.0, 1.0, StartupStage.FinalHold, justStarted, changedWait, isStall, rawDeltaMs, false);
            }

            var overlayAlpha = 1.0;
            StartupStage stage;
            if (progress < 1.0)
            {
                stage = ClassifyStage(progress);
            }
            else if (_elapsedMs < _durationMs + HoldAfterFinishMs)
            {
                stage = StartupStage.FinalHold;
            }
            else if (_elapsedMs < _durationMs + HoldAfterFinishMs + FadeOutMs)
            {
                stage = StartupStage.FadeOut;
                overlayAlpha = 1.0 - Clamp((_elapsedMs - (_durationMs + HoldAfterFinishMs)) / FadeOutMs);
            }
            else
            {
                stage = StartupStage.Completed;
                overlayAlpha = 0.0;
                _completed = true;
            }

            var stageChanged = stage != _stage;
            _stage = stage;
            return new FrameSnapshot(progress, overlayAlpha, stage, justStarted, stageChanged, isStall, rawDeltaMs, _completed);
        }

        public static StartupStage ClassifyStage(double progress)
        {
            if (progress < CoreStart) return StartupStage.Prelude;
            var coreT = CoreProgress(progress);
            if (coreT < 0.17) return StartupStage.DeviceReveal;
            if (coreT < 0.43) return StartupStage.Exchange;
            if (coreT < 0.49) return StartupStage.Settle;
            if (coreT < 0.68) return StartupStage.Fusion;
            if (progress < 1.0) return StartupStage.Vault;
            return StartupStage.FinalHold;
        }
    }

    public static readonly Point DotTarget = new(349.127, 94.392);
    public const double DotRadius = 22.016;

    public readonly record struct Keyframe(double T, Point P, Vector V);
    public readonly record struct TrajectorySample(Point P, Vector V);

    /// <summary>Embedded logo silhouette traced from original supplied mark (262 vertices).</summary>
    public static readonly Point[] LogoPoints =
    {
        new(199.33, 76.75), new(201.93, 76.67), new(204.54, 76.69), new(207.1, 76.99),
        new(209.71, 77.05), new(212.26, 77.38), new(214.8, 77.74), new(217.34, 78.13),
        new(219.83, 78.72), new(222.35, 79.21), new(224.82, 79.92), new(227.24, 80.81),
        new(229.66, 81.69), new(232.04, 82.69), new(234.42, 83.71), new(236.68, 84.96),
        new(238.98, 86.17), new(241.15, 87.57), new(243.29, 89.03), new(245.35, 90.6),
        new(247.4, 92.17), new(249.33, 93.92), new(251.19, 95.77), new(253.02, 97.63),
        new(254.71, 99.6), new(256.39, 101.57), new(257.95, 103.64), new(259.42, 105.77),
        new(260.85, 107.92), new(262.27, 110.08), new(263.59, 112.31), new(264.89, 114.55),
        new(266.16, 116.81), new(267.35, 119.12), new(268.53, 121.44), new(269.67, 123.78),
        new(270.72, 126.15), new(271.84, 128.49), new(272.88, 130.86), new(273.88, 133.24),
        new(274.88, 135.63), new(275.89, 138.01), new(276.93, 140.38), new(277.93, 142.76),
        new(278.93, 145.14), new(279.93, 147.53), new(280.92, 149.91), new(281.92, 152.3),
        new(282.94, 154.67), new(283.83, 157.1), new(284.86, 159.47), new(285.97, 161.82),
        new(287.0, 164.18), new(288.09, 166.52), new(289.18, 168.85), new(290.46, 171.1),
        new(291.66, 173.41), new(293.07, 175.58), new(294.51, 177.72), new(296.02, 179.82),
        new(297.67, 181.82), new(299.52, 183.66), new(301.53, 185.29), new(303.78, 186.56),
        new(306.09, 187.67), new(308.58, 188.27), new(311.12, 188.56), new(313.66, 188.23),
        new(316.12, 187.54), new(318.47, 186.48), new(320.59, 185.01), new(322.45, 183.18),
        new(324.08, 181.17), new(325.45, 178.97), new(326.6, 176.64), new(327.6, 174.26),
        new(328.39, 171.81), new(329.11, 169.34), new(329.78, 166.86), new(330.18, 164.33),
        new(330.55, 161.78), new(330.9, 159.24), new(331.23, 156.69), new(331.32, 154.09),
        new(331.59, 151.53), new(331.62, 148.92), new(331.62, 146.3), new(331.62, 143.68),
        new(331.62, 141.06), new(331.59, 138.45), new(331.3, 135.89), new(331.5, 133.48),
        new(333.66, 132.9), new(336.19, 133.18), new(338.73, 133.55), new(341.25, 134.04),
        new(343.74, 134.65), new(346.2, 135.43), new(348.58, 136.43), new(350.95, 137.47),
        new(353.27, 138.63), new(355.43, 140.05), new(357.5, 141.61), new(359.49, 143.27),
        new(361.34, 145.11), new(362.98, 147.12), new(364.41, 149.27), new(365.64, 151.56),
        new(366.79, 153.89), new(367.61, 156.32), new(368.31, 158.79), new(368.74, 161.33),
        new(369.06, 163.87), new(369.39, 166.42), new(369.42, 169.04), new(369.36, 171.65),
        new(369.06, 174.2), new(368.69, 176.74), new(368.27, 179.28), new(367.62, 181.75),
        new(366.96, 184.23), new(366.38, 186.73), new(365.53, 189.16), new(364.67, 191.6),
        new(363.67, 193.98), new(362.63, 196.34), new(361.41, 198.63), new(360.19, 200.92),
        new(358.91, 203.17), new(357.47, 205.32), new(355.9, 207.39), new(354.31, 209.43),
        new(352.59, 211.37), new(350.75, 213.23), new(348.9, 215.08), new(347.01, 216.89),
        new(344.97, 218.47), new(342.82, 219.92), new(340.66, 221.35), new(338.42, 222.65),
        new(336.11, 223.84), new(333.77, 224.97), new(331.39, 225.99), new(328.96, 226.85),
        new(326.52, 227.68), new(324.02, 228.27), new(321.54, 228.88), new(319.0, 229.3),
        new(316.46, 229.65), new(313.89, 229.88), new(311.3, 230.01), new(308.68, 230.02),
        new(306.07, 230.0), new(303.49, 229.81), new(300.9, 229.63), new(298.37, 229.22),
        new(295.88, 228.6), new(293.39, 227.99), new(290.92, 227.29), new(288.5, 226.39),
        new(286.12, 225.41), new(283.78, 224.27), new(281.45, 223.11), new(279.23, 221.78),
        new(277.1, 220.32), new(275.01, 218.8), new(273.04, 217.1), new(271.1, 215.38),
        new(269.24, 213.54), new(267.41, 211.67), new(265.74, 209.69), new(264.09, 207.69),
        new(262.47, 205.67), new(260.98, 203.56), new(259.43, 201.48), new(258.1, 199.26),
        new(256.69, 197.09), new(255.37, 194.86), new(254.19, 192.55), new(252.9, 190.3),
        new(251.73, 187.98), new(250.58, 185.64), new(249.43, 183.31), new(248.41, 180.93),
        new(247.35, 178.57), new(246.31, 176.2), new(245.36, 173.8), new(244.37, 171.41),
        new(243.37, 169.03), new(242.38, 166.64), new(241.49, 164.22), new(240.55, 161.82),
        new(239.61, 159.41), new(238.71, 157.0), new(237.73, 154.61), new(236.74, 152.22),
        new(235.75, 149.83), new(234.79, 147.44), new(233.84, 145.04), new(232.68, 142.71),
        new(231.54, 140.37), new(230.39, 138.04), new(229.2, 135.72), new(227.91, 133.48),
        new(226.55, 131.27), new(225.11, 129.13), new(223.49, 127.1), new(221.83, 125.12),
        new(219.98, 123.27), new(218.01, 121.59), new(215.95, 120.02), new(213.7, 118.73),
        new(211.34, 117.68), new(208.9, 116.86), new(206.4, 116.3), new(203.83, 116.09),
        new(201.25, 115.95), new(198.71, 116.26), new(196.17, 116.64), new(193.67, 117.23),
        new(191.23, 118.03), new(188.82, 118.94), new(186.56, 120.21), new(184.33, 121.52),
        new(182.2, 122.99), new(180.19, 124.62), new(178.33, 126.45), new(176.49, 128.32),
        new(174.84, 130.31), new(173.27, 132.37), new(171.83, 134.53), new(170.53, 136.76),
        new(169.25, 139.01), new(168.08, 141.34), new(166.91, 143.66), new(165.91, 146.04),
        new(164.95, 148.44), new(164.03, 150.85), new(163.17, 153.28), new(162.41, 155.73),
        new(161.62, 158.19), new(160.77, 160.62), new(160.07, 163.09), new(159.49, 165.6),
        new(158.82, 168.07), new(158.17, 170.55), new(157.69, 173.08), new(157.05, 175.56),
        new(156.62, 178.09), new(156.02, 180.58), new(155.59, 183.11), new(155.19, 185.65),
        new(154.73, 188.17), new(154.21, 190.68), new(153.85, 193.22), new(153.61, 195.79),
        new(153.37, 198.37), new(153.06, 200.92), new(152.7, 203.46), new(152.35, 206.0),
        new(152.09, 208.56), new(151.96, 211.16), new(151.65, 213.72), new(151.59, 216.32),
        new(151.29, 218.88), new(151.26, 221.49), new(151.23, 224.1), new(150.93, 226.66),
        new(150.9, 229.27), new(150.9, 231.89), new(150.87, 234.49), new(150.34, 236.76),
        new(148.04, 236.86), new(145.48, 236.65), new(142.94, 236.28), new(140.42, 235.76),
        new(137.95, 235.09), new(135.49, 234.36), new(133.11, 233.35), new(130.73, 232.33),
        new(128.43, 231.13), new(126.18, 229.85), new(124.13, 228.27), new(122.13, 226.63),
        new(120.15, 224.95), new(118.45, 223.01), new(116.83, 220.98), new(115.3, 218.9),
        new(113.99, 216.66), new(112.82, 214.34), new(111.81, 211.96), new(110.93, 209.54),
        new(110.24, 207.07), new(109.73, 204.55), new(109.24, 202.04), new(109.15, 199.44),
        new(109.12, 196.83), new(109.02, 194.32), new(109.13, 191.73), new(109.18, 189.12),
        new(109.5, 186.57), new(109.86, 184.03), new(110.22, 181.49), new(110.58, 178.94),
        new(110.94, 176.4), new(111.36, 173.86), new(111.96, 171.38), new(112.43, 168.85),
        new(113.04, 166.37), new(113.6, 163.86), new(114.21, 161.36), new(114.91, 158.89),
        new(115.62, 156.42), new(116.33, 153.96), new(117.11, 151.5), new(117.94, 149.06),
        new(118.81, 146.63), new(119.66, 144.19), new(120.65, 141.81), new(121.54, 139.39),
        new(122.67, 137.05), new(123.69, 134.67), new(124.7, 132.29), new(125.86, 129.97),
        new(127.04, 127.64), new(128.21, 125.32), new(129.48, 123.06), new(130.7, 120.77),
        new(132.1, 118.59), new(133.41, 116.36), new(134.83, 114.2), new(136.28, 112.05),
        new(137.84, 109.98), new(139.34, 107.88), new(140.98, 105.88), new(142.67, 103.91),
        new(144.46, 102.01), new(146.31, 100.15), new(148.16, 98.3), new(150.02, 96.47),
        new(152.01, 94.81), new(154.02, 93.17), new(156.05, 91.56), new(158.17, 90.09),
        new(160.32, 88.65), new(162.51, 87.26), new(164.78, 86.01), new(167.07, 84.8),
        new(169.45, 83.77), new(171.78, 82.63), new(174.19, 81.7), new(176.64, 80.9),
        new(179.07, 80.05), new(181.54, 79.35), new(184.05, 78.81), new(186.56, 78.28),
        new(189.07, 77.78), new(191.61, 77.4), new(194.18, 77.16), new(196.77, 77.01)
    };

    public static readonly Point[][] Parts =
    {
        Resample(Cut(LogoPoints, 240.0, left: true), MorphVertexCount),
        Resample(Cut(LogoPoints, 240.0, left: false), MorphVertexCount)
    };

    private static readonly Point[][] Sources =
    {
        Resample(RoundedPoly(43.0 + DevicePairOffsetX, 94.0, 226.0, 142.0, 11.0), MorphVertexCount),
        Resample(RoundedPoly(335.0 + DevicePairOffsetX, 77.0, 83.0, 170.0, 13.0), MorphVertexCount)
    };

    public static readonly Point[][] AlignedSources =
    {
        Align(Sources[0], Parts[0]),
        Align(Sources[1], Parts[1])
    };

    private static readonly Keyframe[] VaultKeys =
    {
        new(0.49, new Point(196.5, 165.0), new Vector(0.0, 0.0)),
        new(0.565, new Point(140.0, 218.0), new Vector(-780.0, 0.0)),
        new(0.653, new Point(96.0, 190.0), new Vector(0.0, -1050.0)),
        new(0.747, new Point(199.0, 54.0), new Vector(1320.0, 0.0)),
        new(0.825, new Point(308.0, 167.0), new Vector(610.0, 0.0)),
        new(0.908, new Point(362.0, 68.0), new Vector(-35.0, 0.0)),
        new(0.975, DotTarget, new Vector(0.0, 0.0)),
        new(1.0, DotTarget, new Vector(0.0, 0.0))
    };

    public static double Clamp(double x) => Math.Max(0.0, Math.Min(1.0, x));
    public static double Mix(double a, double b, double t) => a + (b - a) * t;

    public static double Smoother(double x)
    {
        var q = Clamp(x);
        return q * q * q * (q * (q * 6.0 - 15.0) + 10.0);
    }

    public static double Soft(double t, double a, double b) => Smoother((t - a) / (b - a));

    /// <summary>Opacity of the opening logo prelude (holds, then softens into device reveal).</summary>
    public static double PreludeAlpha(double progress)
    {
        if (progress <= PreludeHoldEnd) return 1.0;
        if (progress >= PreludeEnd) return 0.0;
        return 1.0 - Soft(progress, PreludeHoldEnd, PreludeEnd);
    }

    /// <summary>Subtle settle scale for the opening logo prelude as it hands off to the devices.</summary>
    public static double PreludeScale(double progress)
    {
        if (progress <= PreludeHoldEnd) return 1.0;
        if (progress >= PreludeEnd) return 0.94;
        return Mix(1.0, 0.94, Soft(progress, PreludeHoldEnd, PreludeEnd));
    }

    /// <summary>Maps master progress [CoreStart..1] onto the core device-swap and fusion timeline [0..1].</summary>
    public static double CoreProgress(double progress) => Clamp((progress - CoreStart) / (1.0 - CoreStart));

    /// <summary>Uniform responsive scale for Windows desktop client areas (38-45% width, capped at 520 DIP).</summary>
    public static double ComputeDesktopScale(double width, double height)
    {
        if (width <= 0.0 || height <= 0.0) return 1.0;
        var targetPairWidth = Math.Min(width * 0.42, 520.0);
        var scaleW = targetPairWidth / DevicePairWidth;
        var scaleH = (height * 0.56) / ViewportHeight;
        return Math.Max(0.1, Math.Min(scaleW, scaleH));
    }

    public static double Gauss(double x, double c, double w)
    {
        var d = (x - c) / w;
        return Math.Exp(-d * d);
    }

    public static double Spring(double x, double d = 4.5, double f = 13.0)
    {
        var q = Clamp(x);
        return Math.Sin(q * f) * Math.Exp(-d * q) * (1.0 - q);
    }

    public static double SpringOut(double t, double a, double b, double d = 5.5, double f = 9.5)
    {
        var u = Clamp((t - a) / (b - a));
        return 1.0 - Math.Exp(-d * u) * Math.Cos(u * f) * (1.0 - u);
    }

    public static Point Bez(Point a, Point b, Point c, Point d, double t)
    {
        var u = 1.0 - t;
        var u2 = u * u;
        var t2 = t * t;
        var b0 = u2 * u;
        var b1 = 3.0 * u2 * t;
        var b2 = 3.0 * u * t2;
        var b3 = t2 * t;
        return new Point(
            b0 * a.X + b1 * b.X + b2 * c.X + b3 * d.X,
            b0 * a.Y + b1 * b.Y + b2 * c.Y + b3 * d.Y
        );
    }

    public static Point NotifyPath(double u)
    {
        return u < 0.56
            ? Bez(new Point(344, 94), new Point(306, 94), new Point(273, 187), new Point(273, 202), u / 0.56)
            : Bez(new Point(273, 202), new Point(273, 213.8), new Point(215, 203), new Point(169, 202), (u - 0.56) / 0.44);
    }

    public static Point VaultFlex(double t, Point p)
    {
        var archLift = -6.5 * Math.Sin(Math.PI * Soft(t, 0.68, 0.77)) * Gauss(p.X, 199.0, 55.0);
        var dip = 23.0 * Math.Sin(Math.PI * Soft(t, 0.758, 0.858));
        var kick = 24.5 * Spring((t - 0.822) / 0.178, d: 4.0, f: 12.0);
        var tilt = 0.036 * Math.Sin(Math.PI * Soft(t, 0.65, 0.78)) -
            0.058 * Math.Sin(Math.PI * Soft(t, 0.80, 0.93)) +
            0.022 * Math.Sin(Math.PI * Soft(t, 0.905, 0.99));
        var x = p.X - 240.0;
        var y = p.Y - 160.0;
        var c = Math.Cos(tilt);
        var s = Math.Sin(tilt);
        return new Point(
            240.0 + x * c - y * s,
            160.0 + x * s + y * c + archLift + (dip - kick) * Gauss(p.X, 311.0, 56.0)
        );
    }

    public static TrajectorySample VaultPath(double t)
    {
        if (t <= VaultKeys[0].T)
            return new TrajectorySample(VaultKeys[0].P, new Vector(0.0, 0.0));

        for (var i = 0; i < VaultKeys.Length - 1; i++)
        {
            var a = VaultKeys[i];
            var b = VaultKeys[i + 1];
            if (t > b.T) continue;
            var dt = b.T - a.T;
            var u = Clamp((t - a.T) / dt);
            var u2 = u * u;
            var u3 = u2 * u;
            var h00 = 2.0 * u3 - 3.0 * u2 + 1.0;
            var h10 = u3 - 2.0 * u2 + u;
            var h01 = -2.0 * u3 + 3.0 * u2;
            var h11 = u3 - u2;
            var d00 = 6.0 * u2 - 6.0 * u;
            var d10 = 3.0 * u2 - 4.0 * u + 1.0;
            var d01 = -6.0 * u2 + 6.0 * u;
            var d11 = 3.0 * u2 - 2.0 * u;
            var px = h00 * a.P.X + h10 * dt * a.V.X + h01 * b.P.X + h11 * dt * b.V.X;
            var py = h00 * a.P.Y + h10 * dt * a.V.Y + h01 * b.P.Y + h11 * dt * b.V.Y;
            var vx = (d00 * a.P.X + d10 * dt * a.V.X + d01 * b.P.X + d11 * dt * b.V.X) / dt;
            var vy = (d00 * a.P.Y + d10 * dt * a.V.Y + d01 * b.P.Y + d11 * dt * b.V.Y) / dt;
            return new TrajectorySample(new Point(px, py), new Vector(vx, vy));
        }

        return new TrajectorySample(DotTarget, new Vector(0.0, 0.0));
    }

    public static double DotLandingOffsetY(double t)
    {
        if (t < 0.925 || t >= 1.0) return 0.0;
        return -5.5 * Spring((t - 0.925) / 0.075, d: 4.2, f: 10.5);
    }

    public static (double Deform, double TurnRad) DotDeform(double t, Vector v)
    {
        var compress = 0.30 * Math.Sin(Math.PI * Soft(t, 0.782, 0.844));
        var extend = 0.34 * Math.Sin(Math.PI * Soft(t, 0.825, 0.912));
        var landSquash = 0.16 * Math.Sin(Math.PI * Soft(t, 0.945, 0.992));
        var deform = 1.0 + extend - compress - landSquash;
        var normal = Math.Atan2(v.Y, v.X) - Math.PI * 0.5;
        var turn = extend > 0.005 ? normal * Soft(extend, 0.0, 0.15) : 0.0;
        return (deform, turn);
    }

    public static Point[] Cut(Point[] poly, double x, bool left)
    {
        var result = new List<Point>(poly.Length);
        for (var i = 0; i < poly.Length; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Length];
            var ia = left ? a.X <= x : a.X >= x;
            var ib = left ? b.X <= x : b.X >= x;
            if (ia) result.Add(a);
            if (ia != ib)
            {
                var t = (x - a.X) / (b.X - a.X);
                result.Add(new Point(x, Mix(a.Y, b.Y, t)));
            }
        }
        return result.ToArray();
    }

    public static Point[] Resample(Point[] poly, int n)
    {
        var len = new double[poly.Length + 1];
        for (var i = 0; i < poly.Length; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Length];
            len[i + 1] = len[i] + Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        }
        var total = len[^1];
        var result = new Point[n];
        var j = 0;
        for (var i = 0; i < n; i++)
        {
            var d = total * i / n;
            while (j < poly.Length - 1 && len[j + 1] < d) j++;
            var seg = len[j + 1] - len[j];
            var f = seg == 0.0 ? 0.0 : (d - len[j]) / seg;
            var a = poly[j];
            var b = poly[(j + 1) % poly.Length];
            result[i] = new Point(Mix(a.X, b.X, f), Mix(a.Y, b.Y, f));
        }
        return result;
    }

    public static Point[] RoundedPoly(double x, double y, double w, double h, double rad)
    {
        var p = new List<Point>(52);
        for (var i = 0; i < 4; i++)
        {
            var cx = x + (i == 0 || i == 1 ? w - rad : rad);
            var cy = y + (i == 1 || i == 2 ? h - rad : rad);
            for (var j = 0; j <= 12; j++)
            {
                var a = -Math.PI * 0.5 + i * Math.PI * 0.5 + j / 12.0 * Math.PI * 0.5;
                p.Add(new Point(cx + rad * Math.Cos(a), cy + rad * Math.Sin(a)));
            }
        }
        return p.ToArray();
    }

    private static Point Center(Point[] p)
    {
        double sx = 0, sy = 0;
        var inv = 1.0 / p.Length;
        for (var i = 0; i < p.Length; i++)
        {
            sx += p[i].X * inv;
            sy += p[i].Y * inv;
        }
        return new Point(sx, sy);
    }

    private static Point[] Align(Point[] s, Point[] d)
    {
        var a = Center(s);
        var b = Center(d);
        var best = double.PositiveInfinity;
        var res = s;
        var n = s.Length;
        for (var rev = 0; rev <= 1; rev++)
        {
            for (var shift = 0; shift < n; shift++)
            {
                double cost = 0;
                for (var i = 0; i < n; i++)
                {
                    var j = rev == 1 ? (shift - i + n) % n : (shift + i) % n;
                    var dx = (s[j].X - a.X) - (d[i].X - b.X);
                    var dy = (s[j].Y - a.Y) - (d[i].Y - b.Y);
                    cost += dx * dx + dy * dy;
                }
                if (cost < best)
                {
                    best = cost;
                    res = new Point[n];
                    for (var i = 0; i < n; i++)
                    {
                        var j = rev == 1 ? (shift - i + n) % n : (shift + i) % n;
                        res[i] = s[j];
                    }
                }
            }
        }
        return res;
    }
}
