using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services;

/// <summary>
/// Manages Windows 11 native Fluent Light/Dark themes and DWM Mica / Acrylic backdrops
/// with graceful fallback on Windows 10.
/// </summary>
public static class ThemeService
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private sealed class BackdropRegistration(bool preferAcrylic, bool smallCorner)
    {
        public bool PreferAcrylic { get; } = preferAcrylic;
        public bool SmallCorner { get; } = smallCorner;
    }

    private static readonly ConditionalWeakTable<Window, BackdropRegistration> RegisteredWindows = new();

    public static bool IsDarkActive { get; private set; } = true;
    public static string ActiveBackdropMode { get; private set; } = "Mica";

    public static event Action? ThemeChanged;

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch { }
        return false;
    }

    public static bool IsWindows11OrLater()
    {
        var v = Environment.OSVersion.Version;
        return v.Major >= 10 && v.Build >= 22000;
    }

    public static void ApplyAppTheme(AppSettings settings)
    {
        bool dark = settings.ThemeMode switch
        {
            "Light" => false,
            "Dark" => true,
            _ => !IsSystemLightTheme() // System default
        };

        IsDarkActive = dark;
        ActiveBackdropMode = string.IsNullOrWhiteSpace(settings.BackdropStyle) ? "Mica" : settings.BackdropStyle;

        var app = System.Windows.Application.Current;
        if (app is null) return;

        string targetSource = dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";
        var dicts = app.Resources.MergedDictionaries;
        ResourceDictionary? existingTheme = null;
        int existingIndex = -1;

        for (int i = 0; i < dicts.Count; i++)
        {
            string? src = dicts[i].Source?.OriginalString;
            if (src is not null && (src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                                    src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                existingTheme = dicts[i];
                existingIndex = i;
                break;
            }
        }

        var newDict = new ResourceDictionary { Source = new Uri(targetSource, UriKind.Relative) };
        if (existingIndex >= 0)
        {
            dicts[existingIndex] = newDict;
        }
        else
        {
            dicts.Add(newDict);
        }

        // Refresh backdrop & dark title attribute ONLY on windows that opted into native backdrop
        foreach (Window win in app.Windows)
        {
            if (win.IsLoaded && RegisteredWindows.TryGetValue(win, out var reg))
            {
                TryApplyWindowBackdrop(win, reg.PreferAcrylic, reg.SmallCorner);
            }
        }

        ThemeChanged?.Invoke();
    }

    /// <summary>
    /// Applies Windows 11 native DWM Mica / MicaAlt / Acrylic backdrop and hardware rounded corners
    /// to a standard (non-AllowsTransparency) WPF window.
    /// </summary>
    public static void ApplyNativeBackdrop(Window window, bool preferAcrylic = false, bool smallCorner = false)
    {
        RegisteredWindows.AddOrUpdate(window, new BackdropRegistration(preferAcrylic, smallCorner));
        if (window.IsLoaded)
        {
            TryApplyWindowBackdrop(window, preferAcrylic, smallCorner);
        }
        else
        {
            window.SourceInitialized += (_, _) => TryApplyWindowBackdrop(window, preferAcrylic, smallCorner);
        }
    }

    private static void TryApplyWindowBackdrop(Window window, bool isTransient, bool smallCorner = false)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkFlag = IsDarkActive ? 1 : 0;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

            if (!IsWindows11OrLater()) return;

            int corner = smallCorner ? Win32.DWMWCP_ROUNDSMALL : Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // Only apply DWM system backdrop to non-AllowsTransparency windows (DWM backdrop conflicts with layered AllowsTransparency)
            if (!window.AllowsTransparency)
            {
                var margins = new Win32.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
                Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                int backdrop = isTransient
                    ? Win32.DWMSBT_TRANSIENTWINDOW
                    : ActiveBackdropMode switch
                    {
                        "Acrylic" => Win32.DWMSBT_TRANSIENTWINDOW,
                        "MicaAlt" => Win32.DWMSBT_TABBEDWINDOW,
                        _ => Win32.DWMSBT_MAINWINDOW
                    };

                int hr = Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                if (hr == 0)
                {
                    window.Background = System.Windows.Media.Brushes.Transparent;
                    if (PresentationSource.FromVisual(window) is HwndSource source && source.CompositionTarget is not null)
                    {
                        source.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }
                }
            }
        }
        catch
        {
            // Fallback silently to themed opaque surface on older Windows builds
        }
    }

    // ---- DPAPI Helpers for securely persisting AI API Key ----

    public static string ProtectSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;
        byte[] input = Encoding.UTF8.GetBytes(plainText);
        IntPtr inPtr = Marshal.AllocHGlobal(input.Length);
        try
        {
            Marshal.Copy(input, 0, inPtr, input.Length);
            var blobIn = new Win32.DATA_BLOB { cbData = input.Length, pbData = inPtr };
            if (!Win32.CryptProtectData(ref blobIn, "SnapCraftAI", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var blobOut))
                return string.Empty;

            try
            {
                byte[] encrypted = new byte[blobOut.cbData];
                Marshal.Copy(blobOut.pbData, encrypted, 0, blobOut.cbData);
                return Convert.ToBase64String(encrypted);
            }
            finally
            {
                if (blobOut.pbData != IntPtr.Zero) Win32.LocalFree(blobOut.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static string UnprotectSecret(string encryptedBase64)
    {
        if (string.IsNullOrWhiteSpace(encryptedBase64)) return string.Empty;
        try
        {
            byte[] encrypted = Convert.FromBase64String(encryptedBase64);
            IntPtr inPtr = Marshal.AllocHGlobal(encrypted.Length);
            try
            {
                Marshal.Copy(encrypted, 0, inPtr, encrypted.Length);
                var blobIn = new Win32.DATA_BLOB { cbData = encrypted.Length, pbData = inPtr };
                if (!Win32.CryptUnprotectData(ref blobIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var blobOut))
                    return string.Empty;

                try
                {
                    byte[] plain = new byte[blobOut.cbData];
                    Marshal.Copy(blobOut.pbData, plain, 0, blobOut.cbData);
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    if (blobOut.pbData != IntPtr.Zero) Win32.LocalFree(blobOut.pbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inPtr);
            }
        }
        catch
        {
            return string.Empty;
        }
    }
}
