using ClassToolkit.Core.Services;
using System.Windows;

namespace ClassToolkit.Settings;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 在窗口创建前按配置应用 WPF UI 主题，避免启动时闪一下浅色
        try
        {
            var config = new ConfigService().Load();
            string theme = config["Theme"]?.GetValue<string>() ?? "跟随系统";
            string? accent = config["AccentColor"]?.GetValue<string>();
            UiTheme.Apply(theme, accent);
        }
        catch
        {
            UiTheme.Apply("跟随系统", null);
        }
    }
}
