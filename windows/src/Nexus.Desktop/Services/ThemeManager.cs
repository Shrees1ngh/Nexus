using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Nexus.Desktop.Services;

public enum ResolvedTheme
{
    Light,
    Dark,
    HighContrast
}

/// <summary>
/// Manages runtime Graphite &amp; Citron theme switching (Light, Dark, System, and Windows High Contrast)
/// without restarting the application or interrupting background host/transfer services.
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2; // Mica

    private readonly System.Windows.Application? _app;
    private ResourceDictionary? _activePaletteDictionary;
    private AppThemePreference _preference = AppThemePreference.System;
    private bool _subscribed;
    private bool _disposed;

    public ThemeManager(System.Windows.Application? app = null)
    {
        _app = app;
    }

    public AppThemePreference CurrentPreference => _preference;
    public ResolvedTheme CurrentResolvedTheme { get; private set; } = ResolvedTheme.Light;

    public event Action<ResolvedTheme>? ThemeApplied;

    public void Initialize(AppThemePreference preference)
    {
        _preference = preference;
        if (_app is not null && !_subscribed)
        {
            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
            _subscribed = true;
        }
        Apply(preference);
    }

    public void Apply(AppThemePreference preference)
    {
        _preference = preference;
        var resolved = ResolveEffectiveTheme(preference, SystemParameters.HighContrast, ReadSystemUsesLightTheme());
        CurrentResolvedTheme = resolved;

        if (_app is not null)
        {
            SwapPaletteDictionary(resolved);
            ApplyDwmToAllWindows(resolved);
        }

        ThemeApplied?.Invoke(resolved);
    }

    public static ResolvedTheme ResolveEffectiveTheme(
        AppThemePreference preference,
        bool isHighContrast,
        bool systemUsesLightTheme)
    {
        if (isHighContrast) return ResolvedTheme.HighContrast;
        return preference switch
        {
            AppThemePreference.Light => ResolvedTheme.Light,
            AppThemePreference.Dark => ResolvedTheme.Dark,
            _ => systemUsesLightTheme ? ResolvedTheme.Light : ResolvedTheme.Dark
        };
    }

    public static string GetPaletteUri(ResolvedTheme theme) => theme switch
    {
        ResolvedTheme.Dark => "/Nexus.Desktop;component/Themes/DarkTheme.xaml",
        ResolvedTheme.HighContrast => "/Nexus.Desktop;component/Themes/HighContrastTheme.xaml",
        _ => "/Nexus.Desktop;component/Themes/LightTheme.xaml"
    };

    public static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            if (key?.GetValue(AppsUseLightThemeValue) is int val)
            {
                return val != 0;
            }
        }
        catch
        {
            // Fallback to Light if registry cannot be queried
        }
        return true;
    }

    public void ApplyWindowChromeAttributes(Window window)
    {
        if (window is null) return;
        ApplyDwmAttributes(window, CurrentResolvedTheme);
    }

    private void SwapPaletteDictionary(ResolvedTheme resolved)
    {
        if (_app is null) return;

        var uri = new Uri(GetPaletteUri(resolved), UriKind.Relative);
        var nextDict = System.Windows.Application.LoadComponent(uri) as ResourceDictionary
            ?? new ResourceDictionary { Source = uri };
        var merged = _app.Resources.MergedDictionaries;

        if (_activePaletteDictionary is not null && merged.Contains(_activePaletteDictionary))
        {
            var idx = merged.IndexOf(_activePaletteDictionary);
            merged[idx] = nextDict;
        }
        else
        {
            // Replace the initial palette dictionary if already present in App.xaml
            var existing = merged.FirstOrDefault(d =>
                d.Source is not null &&
                (d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 d.Source.OriginalString.EndsWith("HighContrastTheme.xaml", StringComparison.OrdinalIgnoreCase)));

            if (existing is not null)
            {
                var idx = merged.IndexOf(existing);
                merged[idx] = nextDict;
            }
            else
            {
                merged.Insert(0, nextDict);
            }
        }

        _activePaletteDictionary = nextDict;
    }

    private void ApplyDwmToAllWindows(ResolvedTheme resolved)
    {
        if (_app is null) return;
        foreach (Window w in _app.Windows)
        {
            ApplyDwmAttributes(w, resolved);
        }
    }

    private static void ApplyDwmAttributes(Window window, ResolvedTheme resolved)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = resolved == ResolvedTheme.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            // Apply Mica on Windows 11 22H2+ (build 22621+) when not in High Contrast
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && resolved != ResolvedTheme.HighContrast)
            {
                int backdrop = DwmsbtMainWindow;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
            }
        }
        catch
        {
            // Solid-color background fallback remains active if DWM attributes are unsupported
        }
    }

    private void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed || _app is null) return;
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color)
        {
            _app.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    Apply(_preference);
                }
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subscribed)
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
            _subscribed = false;
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
