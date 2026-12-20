using ClassToolkit.Core.Services;
using ClassToolkit.PPTService.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace ClassToolkit.PPTService;

/// <summary>
/// PPT 放映控制服务入口。
/// 受到工具箱主程序管控：
///   - 由主程序以 --owner-pid 启动；未带参数单独启动时，若主程序不在运行则直接退出；
///   - 主程序退出（含被强制结束）时本进程随之退出；
///   - 后台轮询 PowerPoint COM，仅在检测到 PPT 放映时显示控制卡片；
///   - 点击页码时调出 PowerPoint 原生的“查看所有幻灯片”缩略图选择界面。
/// 命令行参数：
///   --owner-pid N    绑定工具箱主程序进程
///   --exit           通知已运行实例退出
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\ClassToolkit.PPTService.SingleInstance";
    private const string ExitEventName = @"Local\ClassToolkit.PPTService.ExitRequest";

    private Mutex? _mutex;
    private EventWaitHandle? _exitEvent;
    private EventWaitHandle? _stopEvent;
    private Thread? _signalThread;
    private PowerPointMonitor? _monitor;
    private SlideshowOverlayWindow? _window;
    private bool _started;

    protected override void OnStartup(StartupEventArgs e)
    {
        string[] args = e.Args ?? Array.Empty<string>();
        bool exitRequested = HasFlag(args, "--exit");
        int ownerPid = ParseOwnerPid(args);

        // 单实例：已有实例时按参数通知退出后退出
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
            if (exitRequested) SignalExitEvent();
            Shutdown();
            return;
        }

        if (exitRequested)
        {
            ReleaseMutexAndDispose();
            Shutdown();
            return;
        }

        // 受到主程序管控：没有 owner-pid 时，仅当工具箱主程序正在运行时才允许启动
        if (ownerPid <= 0)
        {
            ownerPid = FindMainProcessId();
        }

        if (ownerPid <= 0)
        {
            ReleaseMutexAndDispose();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        _started = true;

        LogService.Init("PPTService");
        LogService.Info($"PPT 放映服务启动（主程序 PID={ownerPid}）");

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        _stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset);

        _window = new SlideshowOverlayWindow();
        _window.PreviousRequested += OnPreviousRequested;
        _window.NextRequested += OnNextRequested;
        _window.EndShowRequested += OnEndShowRequested;
        _window.PageListRequested += OnPageListRequested;

        _monitor = new PowerPointMonitor();
        _monitor.StateChanged += OnPowerPointStateChanged;

        _signalThread = new Thread(SignalLoop) { IsBackground = true, Name = "ClassToolkit.PPTService.SignalListener" };
        _signalThread.Start();

        // 主程序退出（含被强制结束）时本进程随之退出
        StartOwnerWatch(ownerPid);
    }

    private void OnPreviousRequested() => _monitor?.RequestPrevious();

    private void OnNextRequested() => _monitor?.RequestNext();

    private void OnEndShowRequested() => _monitor?.RequestEndShow();

    /// <summary>点击页码：调出 PowerPoint 原生的“查看所有幻灯片”（缩略图选择界面）。</summary>
    private void OnPageListRequested() => _monitor?.RequestSeeAllSlides();

    /// <summary>监控线程回调：切回 UI 线程显示/隐藏并刷新卡片。</summary>
    private void OnPowerPointStateChanged(PowerPointState state)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_window == null) return;

                // 放映中且未处于 PowerPoint 原生弹窗/选择界面时显示控制卡片；
                // 处于右键菜单、“所有幻灯片”对话框、原生“查看所有幻灯片”界面时自动隐藏，避免遮挡原生界面。
                if (state.Active && !state.Paused)
                {
                    _window.ShowOverlay(state.Current, state.Total);
                }
                else
                {
                    _window.HideOverlay();
                }
            }));
        }
        catch
        {
            // 关闭阶段忽略
        }
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
    }

    private static int ParseOwnerPid(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--owner-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int pid) && pid > 0)
            {
                return pid;
            }
        }
        return 0;
    }

    /// <summary>查找正在运行的工具箱主程序（ClassToolkit.exe）。</summary>
    private static int FindMainProcessId()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("ClassToolkit"))
            {
                using (process)
                {
                    if (process.Id != Environment.ProcessId)
                    {
                        return process.Id;
                    }
                }
            }
        }
        catch
        {
            // 忽略
        }
        return 0;
    }

    private static void SignalExitEvent()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out EventWaitHandle? exitEvent) && exitEvent != null)
            {
                exitEvent.Set();
                exitEvent.Dispose();
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>监听主程序进程，主程序退出后本进程自动退出。</summary>
    private void StartOwnerWatch(int ownerPid)
    {
        var watch = new Thread(() =>
        {
            bool exited = false;
            try
            {
                using var owner = Process.GetProcessById(ownerPid);
                owner.WaitForExit();
                exited = true;
            }
            catch (ArgumentException)
            {
                // 主进程已经不存在
                exited = true;
            }
            catch (Exception ex)
            {
                try { LogService.Warn("监听主程序进程失败: " + ex.Message); } catch { }
            }

            if (!exited) return;

            try
            {
                LogService.Info("主程序已退出，PPT 服务随之退出");
                Dispatcher.BeginInvoke(new Action(() => Shutdown()));
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "ClassToolkit.PPTService.OwnerWatch"
        };
        watch.Start();
    }

    private void SignalLoop()
    {
        try
        {
            var handles = new WaitHandle[] { _exitEvent!, _stopEvent! };
            while (true)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 0)
                {
                    Dispatcher.BeginInvoke(new Action(() => Shutdown()));
                }
                break;
            }
        }
        catch
        {
            // 忽略监听线程异常
        }
    }

    private void ReleaseMutexAndDispose()
    {
        if (_mutex == null) return;
        try { _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
        _mutex = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _stopEvent?.Set(); } catch { }

        if (_window != null)
        {
            _window.PreviousRequested -= OnPreviousRequested;
            _window.NextRequested -= OnNextRequested;
            _window.EndShowRequested -= OnEndShowRequested;
            _window.PageListRequested -= OnPageListRequested;
            try { _window.Close(); } catch { }
            _window = null;
        }

        if (_monitor != null)
        {
            _monitor.StateChanged -= OnPowerPointStateChanged;
            try { _monitor.Dispose(); } catch { }
            _monitor = null;
        }

        try { _exitEvent?.Dispose(); } catch { }
        try { _stopEvent?.Dispose(); } catch { }

        ReleaseMutexAndDispose();

        if (_started)
        {
            LogService.Info("PPT 放映服务退出");
        }

        base.OnExit(e);
    }
}
