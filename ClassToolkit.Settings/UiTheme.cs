using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ClassToolkit.Settings;

/// <summary>设置窗口使用的 WPF UI（Fluent / WinUI 3 风格）主题应用。</summary>
internal static class UiTheme
{
    /// <summary>把配置里的主题名称（跟随系统 / 浅色 / 深色）解析为 WPF UI 主题。</summary>
    public static ApplicationTheme Resolve(string theme)
    {
        if (theme == "深色") return ApplicationTheme.Dark;
        if (theme == "浅色") return ApplicationTheme.Light;

        SystemTheme system = ApplicationThemeManager.GetSystemTheme();
        return system switch
        {
            SystemTheme.Dark or SystemTheme.CapturedMotion or SystemTheme.Glow => ApplicationTheme.Dark,
            SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.HCWhite => ApplicationTheme.HighContrast,
            _ => ApplicationTheme.Light,
        };
    }

    /// <summary>应用主题与强调色；accentHex 为空时使用系统强调色。</summary>
    public static void Apply(string theme, string? accentHex)
    {
        ApplicationTheme appTheme = Resolve(theme);

        Color? accent = null;
        if (!string.IsNullOrWhiteSpace(accentHex) &&
            ColorConverter.ConvertFromString(accentHex) is Color c)
        {
            accent = c;
        }

        ApplicationThemeManager.Apply(appTheme, WindowBackdropType.None, updateAccent: accent == null);
        if (accent != null)
        {
            ApplicationAccentColorManager.Apply(accent.Value, appTheme, false);
        }
    }
}
