using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DiskinfoGarden.Core.Settings;
using Microsoft.Win32;

namespace DiskinfoGarden.App.Services;

public static class ThemeService
{
    private const string LightColorsUriString = "pack://application:,,,/DiskinfoGarden.App;component/Themes/LightColors.xaml";
    private const string DarkColorsUriString = "pack://application:,,,/DiskinfoGarden.App;component/Themes/DarkColors.xaml";

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    private static AppThemeMode _currentMode = AppThemeMode.System;
    private static bool _isSystemHooked;

    public static event EventHandler<bool>? EffectiveThemeChanged;

    public static AppThemeMode CurrentMode => _currentMode;

    public static bool IsDarkActive { get; private set; }

    public static bool DetectSystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLight)
            {
                return appsUseLight == 0;
            }
        }
        catch
        {
            // Fallback to light if registry cannot be queried.
        }

        return false;
    }

    public static bool ResolveIsDark(AppThemeMode mode, Func<bool>? systemDarkDetector = null) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => (systemDarkDetector ?? DetectSystemPrefersDark)()
    };

    public static void ApplyTheme(AppThemeMode mode)
    {
        _currentMode = mode;
        EnsureSystemPreferenceHook();

        bool isDark = ResolveIsDark(mode);
        ApplyEffectiveTheme(isDark);
    }

    public static void ApplyWindowChrome(Window? window)
    {
        if (window is null)
        {
            return;
        }

        ApplyTitleBarDarkMode(window, IsDarkActive);
    }

    private static void ApplyEffectiveTheme(bool isDark)
    {
        bool changed = IsDarkActive != isDark;
        IsDarkActive = isDark;

        if (Application.Current is { } app &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished &&
            app.Dispatcher.CheckAccess())
        {
            var merged = app.Resources.MergedDictionaries;
            var targetUri = new Uri(isDark ? DarkColorsUriString : LightColorsUriString, UriKind.Absolute);
            var expectedSuffix = isDark ? "DarkColors.xaml" : "LightColors.xaml";
            int existingIdx = -1;
            bool alreadyMatches = false;

            for (int i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null &&
                    (src.EndsWith("LightColors.xaml", StringComparison.OrdinalIgnoreCase) ||
                     src.EndsWith("DarkColors.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    existingIdx = i;
                    alreadyMatches = src.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase);
                    break;
                }
            }

            if (!alreadyMatches)
            {
                var newDict = new ResourceDictionary { Source = targetUri };
                if (existingIdx >= 0)
                {
                    merged[existingIdx] = newDict;
                }
                else
                {
                    merged.Insert(0, newDict);
                }
            }

            foreach (Window win in app.Windows)
            {
                ApplyTitleBarDarkMode(win, isDark);
            }
        }

        if (changed)
        {
            EffectiveThemeChanged?.Invoke(null, isDark);
        }
    }

    private static void EnsureSystemPreferenceHook()
    {
        if (_isSystemHooked)
        {
            return;
        }

        _isSystemHooked = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentMode != AppThemeMode.System || e.Category != UserPreferenceCategory.General)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (_currentMode == AppThemeMode.System)
            {
                ApplyEffectiveTheme(DetectSystemPrefersDark());
            }
        });
    }

    private static void ApplyTitleBarDarkMode(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int value = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
            }
        }
        catch
        {
            // Ignore on older Windows versions.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
