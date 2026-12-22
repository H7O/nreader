using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Windows.UI.ViewManagement;

namespace NReader;

/// <summary>
/// Follows the Windows light/dark setting and accent colour. The colours are stored as
/// application resources, and the XAML refers to them by name, so a change here repaints everything.
/// </summary>
internal static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static string? _forced;
    private static string _applied = "";

    public static bool IsDark { get; private set; } = true;

    /// <summary>The taskbar has its own light/dark setting, separate from apps.</summary>
    public static bool TaskbarIsLight { get; private set; }

    public static event Action? Changed;

    /// <param name="forced">"light" or "dark" to ignore the Windows setting, otherwise null.</param>
    public static void Initialize(string? forced)
    {
        _forced = forced;
        Apply();
        SystemEvents.UserPreferenceChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(Apply);
    }

    private static void Apply()
    {
        bool dark = _forced != null ? _forced == "dark" : ReadFlag("AppsUseLightTheme") == 0;
        bool taskbarLight = _forced != null ? _forced == "light" : ReadFlag("SystemUsesLightTheme") == 1;
        Color accent = ReadAccent(dark);

        // Windows sends several "preferences changed" messages for one change. Only act on a real one.
        string signature = $"{dark}|{taskbarLight}|{accent}";
        if (signature == _applied) return;
        _applied = signature;

        IsDark = dark;
        TaskbarIsLight = taskbarLight;

        if (dark)
        {
            Set("Bg", 0xFF202020);
            Set("Card", 0xFF2B2B2B);
            Set("CardHover", 0xFF333333);
            Set("Stroke", 0xFF3A3A3A);
            Set("Text", 0xFFF3F3F3);
            Set("TextDim", 0xFFA8A8A8);
            Set("Field", 0xFF2B2B2B);
            Set("Hover", 0x18FFFFFF);
            Set("Pressed", 0x0EFFFFFF);
            Set("Menu", 0xFF2C2C2C);
            Set("ScrollThumb", 0x66FFFFFF);
            Set("Banner", 0xFF433519);
            Set("BannerText", 0xFFFFE9B0);
            Set("OnAccent", 0xFF000000);
        }
        else
        {
            Set("Bg", 0xFFF3F3F3);
            Set("Card", 0xFFFDFDFD);
            Set("CardHover", 0xFFF7F7F7);
            Set("Stroke", 0xFFE2E2E2);
            Set("Text", 0xFF1B1B1B);
            Set("TextDim", 0xFF5E5E5E);
            Set("Field", 0xFFFFFFFF);
            Set("Hover", 0x12000000);
            Set("Pressed", 0x0A000000);
            Set("Menu", 0xFFF9F9F9);
            Set("ScrollThumb", 0x66000000);
            Set("Banner", 0xFFFFF4CE);
            Set("BannerText", 0xFF4A3A00);
            Set("OnAccent", 0xFFFFFFFF);
        }
        Set("Accent", accent);

        Changed?.Invoke();
    }

    private static int ReadFlag(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(name) is int value ? value : 1;
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>Windows uses a lighter shade of the accent on dark backgrounds and a darker one on light.</summary>
    private static Color ReadAccent(bool dark)
    {
        try
        {
            var c = new UISettings().GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1);
            return Color.FromRgb(c.R, c.G, c.B);
        }
        catch
        {
            return dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
        }
    }

    private static void Set(string key, uint argb) =>
        Set(key, Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

    private static void Set(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }
}
