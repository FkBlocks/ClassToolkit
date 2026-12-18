using ClassToolkit.Core.Services;
using ClassToolkit.VolumeControl.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace ClassToolkit.VolumeControl;

/// <summary>
/// 音量调节应用入口。
/// 单实例：从工具列表再次启动时通知已运行的实例弹出音量条。
/// 常驻后台，监测媒体音频并在需要时自动弹出左右音量条。
/// 命令行参数：
///   --background      后台启动，不主动弹出音量条（由媒体播放触发）
///   --owner-pid N     绑定主程序进程，主程序退出时本进程自动退出
///   --exit            通知已运行实例退出
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\ClassToolkit.VolumeControl.SingleInstance";
    private const string ShowEventName = @"Local\ClassToolkit.VolumeControl.ShowRequest";
    private const string ExitEventName = @"Local\ClassToolkit.VolumeControl.ExitRequest";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _exitEvent;
    private EventWaitHandle? _stopEvent;
    private Thread? _signalThread;
    private VolumeOverlay? _overlay;

    protected override void OnStartup(StartupEventArgs e)
    {
        string[] args = e.Args ?? Array.Empty<string>();
        bool exitRequested = HasFlag(args, "--exit");
        bool background = HasFlag(args, "--background");
        int ownerPid = ParseOwnerPid(args);

        ThemeBootstrap.Initialize();

        // 单实例：已有实例在运行时，仅按参数通知它显示/退出后退出
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
            SignalExistingInstance(exitRequested, background);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        LogService.Init("VolumeControl");
        LogService.Info("音量调节后台服务启动");

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        _stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset);

        try
        {
            _overlay = new VolumeOverlay();
        }
        catch (Exception ex)
        {
            LogService.Error("初始化音量条失败: " + ex);
            Shutdown();
            return;
        }

        // 主程序退出（含被强制结束）时本进程随之退出
        if (ownerPid > 0)
        {
            StartOwnerWatch(ownerPid);
        }

        _signalThread = new Thread(SignalLoop) { IsBackground = true, Name = "ClassToolkit.VolumeControl.SignalListener" };
        _signalThread.Start();

        // 从工具菜单直接启动等同于手动召唤一次音量条；托管后台启动则不弹出
        if (!background)
        {
            Dispatcher.BeginInvoke(new Action(() => _overlay?.ShowManually()), DispatcherPriority.Loaded);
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

    /// <summary>通知已运行实例显示音量条，或请求其退出。</summary>
    private static void SignalExistingInstance(bool exitRequested, bool background)
    {
        try
        {
            if (exitRequested)
            {
                if (EventWaitHandle.TryOpenExisting(ExitEventName, out EventWaitHandle? exitEvent) && exitEvent != null)
                {
                    exitEvent.Set();
                    exitEvent.Dispose();
                }
                return;
            }

            // --background 只用于托管启动，不主动弹出音量条
            if (background) return;

            if (EventWaitHandle.TryOpenExisting(ShowEventName, out EventWaitHandle? showEvent) && showEvent != null)
            {
                showEvent.Set();
                showEvent.Dispose();
            }
        }
        catch
        {
            // 忽略：信号丢失时新实例退出即可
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
                LogService.Info("主程序已退出，音量服务随之退出");
                Dispatcher.BeginInvoke(new Action(() => Shutdown()));
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "ClassToolkit.VolumeControl.OwnerWatch"
        };
        watch.Start();
    }

    private void SignalLoop()
    {
        try
        {
            var handles = new WaitHandle[] { _showEvent!, _exitEvent!, _stopEvent! };
            while (true)
            {
                int index = WaitHandle.WaitAny(handles);
                if (index == 2 || index == 1)
                {
                    if (index == 1)
                    {
                        Dispatcher.BeginInvoke(new Action(() => Shutdown()));
                    }
                    break;
                }

                Dispatcher.BeginInvoke(new Action(() => _overlay?.ShowManually()));
            }
        }
        catch
        {
            // 忽略监听线程异常
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _stopEvent?.Set(); } catch { }
        try { _overlay?.Dispose(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        try { _exitEvent?.Dispose(); } catch { }
        try { _stopEvent?.Dispose(); } catch { }

        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
            _mutex = null;
        }

        if (_overlay != null)
        {
            LogService.Info("音量调节后台服务退出");
        }
        base.OnExit(e);
    }
}
