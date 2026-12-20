using ClassToolkit.Core.Services;
using ClassToolkit.Core.Controls;
using ClassToolkit.Services;
using System.Windows;
using System.Windows.Threading;

namespace ClassToolkit;

public partial class App : Application
{
    private Mutex? _appMutex;
    private TrayIconService? _tray;
    private VolumeServiceManager? _volumeService;
    private PptServiceManager? _pptService;

    /// <summary>
    /// 托盘是否已就绪。未就绪时关闭悬浮球就直接退出，
    /// 避免出现「窗口没了、托盘也没有、只能去任务管理器结束」的情况。
    /// </summary>
    internal bool TrayReady => _tray != null;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 先应用主题，保证多开提示对话框等窗口也有正确配色
        ThemeBootstrap.Initialize();

        _appMutex = new Mutex(true, @"Local\ClassToolkit.SingleInstance", out bool createdNew);
        
        if (!createdNew)
        {
            _appMutex.Dispose();
            _appMutex = null;
            Dialog.Show("已有一个工具箱正在运行", title:"正在运行");
            Shutdown();
            return;
        }

        base.OnStartup(e);
        DataFileInitializer.Ensure();

        // 等 StartupUri 创建的悬浮球就绪后再挂托盘：
        // LogService 在悬浮球构造函数里才 Init，提前记日志会落到默认日志名上
        Dispatcher.InvokeAsync(InitializeTray, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 启用托盘常驻：通知区常驻图标 + 右键菜单（退出）。
    /// 只有托盘创建成功才切换为「显式退出」模式——隐藏悬浮球只是藏到托盘，
    /// 退出程序只能走托盘菜单。
    /// </summary>
    private void InitializeTray()
    {
        try
        {
            _tray = new TrayIconService();
            _tray.ExitRequested += OnTrayExitRequested;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            LogService.Info("托盘常驻已启用");
        }
        catch (Exception ex)
        {
            _tray?.Dispose();
            _tray = null;
            LogService.Error($"托盘初始化失败，保持默认退出策略: {ex}");
        }

        // 后台常驻音量服务（受主程序管理，主程序退出时一并退出）
        StartVolumeService();

        // 后台常驻 PPT 放映控制服务（受主程序管理，主程序退出时一并退出）
        StartPptService();
    }

    /// <summary>在后台启动 PPT 服务：仅在 PPT 放映时显示控制卡片。</summary>
    private void StartPptService()
    {
        if (_pptService != null) return;

        try
        {
            _pptService = new PptServiceManager();
            _pptService.Start();
        }
        catch (Exception ex)
        {
            _pptService?.Dispose();
            _pptService = null;
            LogService.Warn("PPT 服务初始化失败: " + ex.Message);
        }
    }

    /// <summary>停止 PPT 服务，确保它随主程序一起退出。</summary>
    private void StopPptService()
    {
        var service = _pptService;
        _pptService = null;
        if (service == null) return;

        try { service.Dispose(); } catch { }
    }

    /// <summary>在后台启动音量服务：隐藏态等待媒体播放自动弹出，不主动显示音量条。</summary>
    private void StartVolumeService()
    {
        if (_volumeService != null) return;

        try
        {
            _volumeService = new VolumeServiceManager();
            _volumeService.Start();
        }
        catch (Exception ex)
        {
            _volumeService?.Dispose();
            _volumeService = null;
            LogService.Warn("音量服务初始化失败: " + ex.Message);
        }
    }

    /// <summary>手动召唤音量条（工具菜单点击「音量调节」时调用）。</summary>
    internal void SummonVolumeService()
    {
        StartVolumeService();

        try
        {
            LogService.Info("手动召唤音量条");
            _volumeService?.Summon();
        }
        catch (Exception ex)
        {
            LogService.Warn("召唤音量服务失败: " + ex.Message);
        }
    }

    /// <summary>停止音量服务，确保它随主程序一起退出。</summary>
    private void StopVolumeService()
    {
        var service = _volumeService;
        _volumeService = null;
        if (service == null) return;

        try { service.Dispose(); } catch { }
    }

    private void OnTrayExitRequested()
    {
        LogService.Info("托盘菜单请求退出");
        RequestExit();
    }

    /// <summary>统一退出入口：先解除悬浮球对关闭的拦截，再关闭所有窗口并结束进程。</summary>
    internal void RequestExit()
    {
        PrepareForExit();
        Shutdown();
    }

    /// <summary>让所有悬浮球窗口允许真正关闭（退出流程、系统关机/注销前调用）。</summary>
    internal void PrepareForExit()
    {
        StopVolumeService();
        StopPptService();

        foreach (Window window in Windows)
            if (window is MainWindow ball)
                ball.PrepareForExit();
    }

    /// <summary>系统关机/注销时不要拦截窗口关闭，否则会拖慢系统关机。</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        PrepareForExit();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopVolumeService();
        StopPptService();

        if (_tray != null)
        {
            _tray.ExitRequested -= OnTrayExitRequested;
            _tray.Dispose();
            _tray = null;
        }

        if (_appMutex != null)
        {
            _appMutex.ReleaseMutex();
            _appMutex.Dispose();
            _appMutex = null;
        }

        base.OnExit(e);
    }
}
