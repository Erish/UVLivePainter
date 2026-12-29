using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace UVLivePainter;

/// <summary>
/// Fluent theme tokens resolved from WinUI theme resources instead of
/// hardcoded colors. Callers re-resolve on ActualThemeChanged so the
/// system light/dark setting is followed live. Adapted from
/// AITool 3DModeling's Theme.cs.
/// </summary>
internal static class FluentTheme
{
    public static Brush ResourceBrush(string key, Color fallback,
        bool isDark = true)
    {
        try
        {
            var resources = Application.Current.Resources;
            if (resources.ContainsKey(key) && resources[key] is Brush brush)
                return brush;
            // Theme resources live in the theme dictionaries; a plain
            // lookup on Application.Resources misses them.
            foreach (var themeKey in new[]
                     { isDark ? "Dark" : "Light", "Default" })
            {
                if (resources.ThemeDictionaries.TryGetValue(themeKey,
                        out var dictObject) &&
                    dictObject is ResourceDictionary dict &&
                    dict.ContainsKey(key) && dict[key] is Brush themed)
                    return themed;
            }
            foreach (var merged in resources.MergedDictionaries)
            {
                foreach (var themeKey in new[]
                         { isDark ? "Dark" : "Light", "Default" })
                {
                    if (merged.ThemeDictionaries.TryGetValue(themeKey,
                            out var dictObject) &&
                        dictObject is ResourceDictionary dict &&
                        dict.ContainsKey(key) && dict[key] is Brush themed)
                        return themed;
                }
                if (merged.ContainsKey(key) && merged[key] is Brush brush2)
                    return brush2;
            }
        }
        catch
        {
            // Fall through to the fallback color.
        }
        return new SolidColorBrush(fallback);
    }

    public static Brush PanelBackground(bool isDark) => ResourceBrush(
        "LayerFillColorDefaultBrush",
        isDark ? Color.FromArgb(255, 51, 51, 51)
               : Color.FromArgb(255, 243, 243, 243), isDark);

    public static Brush CardBackground(bool isDark) => ResourceBrush(
        "CardBackgroundFillColorDefaultBrush",
        isDark ? Color.FromArgb(255, 62, 62, 62)
               : Color.FromArgb(255, 255, 255, 255), isDark);

    public static Brush CardStroke(bool isDark) => ResourceBrush(
        "CardStrokeColorDefaultBrush",
        isDark ? Color.FromArgb(40, 255, 255, 255)
               : Color.FromArgb(35, 0, 0, 0), isDark);

    public static Brush PrimaryText(bool isDark) => ResourceBrush(
        "TextFillColorPrimaryBrush",
        isDark ? Colors.White : Color.FromArgb(255, 27, 27, 27), isDark);

    public static Brush SecondaryText(bool isDark) => ResourceBrush(
        "TextFillColorSecondaryBrush",
        isDark ? Color.FromArgb(255, 197, 197, 197)
               : Color.FromArgb(255, 93, 93, 93), isDark);

    /// <summary>App accent (brush cursor / active tool highlight).</summary>
    public static Brush Accent { get; } =
        new SolidColorBrush(Color.FromArgb(255, 240, 140, 40));

    public static FontFamily NumericFont { get; } =
        new("Cascadia Mono, Consolas, Yu Gothic UI");
}
