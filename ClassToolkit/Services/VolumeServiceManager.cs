using ClassToolkit.Core.Services;
using System.Diagnostics;
using System.IO;

namespace ClassToolkit.Services;

/// <summary>
/// 音量调节工具（ClassToolkit.VolumeControl）的进程管理器。
/// 主程序加载后把它作为后台服务拉起（--background + --owner-pid）；
/// 工具菜单点击时通知其弹出音量条；主程序退出时通知并确保其退出
/// （工具侧另有父进程监听，主程序被强制结束时也会随之退出）。
/// </summary>
internal sealed class VolumeServiceManager : IDisposable
{
    private const string ToolRelativePath = @"Tools\ClassToolkit.VolumeControl\ClassToolkit.VolumeControl.exe";
    private const string ProcessName = "ClassToolkit.VolumeControl";
    private const string ShowEventName = @"Local\ClassToolkit.VolumeControl.ShowRequest";
    private const string ExitEventName = @"Local\ClassToolkit.VolumeControl.ExitRequest";

    private Process? _process;
    private bool _disposed;

    /// <summary>音量工具可执行文件的绝对路径。</summary>
    public static string ToolPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ToolRelativePath);

    /// <summary>判断给定路径是否为音量工具。</summary>
    public static bool IsVolumeToolPath(string fullPath)
    {
        try
        {
            return string.Equals(Path.GetFullPath(fullPath), Path.GetFullPath(ToolPath), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在后台启动音量服务（不弹出音量条，由媒体播放触发）。</summary>
    public void Start()
    {
        if (_disposed) return;
        if (IsRunning(_process)) return;

        // 清理上次异常退出或手动启动遗留的旧实例，保证只有当前主程序管理的实例存在
        KillLeftoverInstances();
        StartProcess(background: true);
    }

    /// <summary>手动召唤音量条：服务在运行则通知显示，否则启动并显示。</summary>
    public void Summon()
    {
        if (_disposed) return;

        if (IsRunning(_process))
        {
            if (SignalEvent(ShowEventName)) return;

            // 事件尚未就绪（极早期）时，再启动一个实例通过单实例逻辑转发显示请求
            StartHelperShowRequest();
            return;
        }

        // 进程未运行：清理残留后以“显示”方式重新启动
        KillLeftoverInstances();
        StartProcess(background: false);
    }

    /// <summary>通知音量服务退出并等待其结束，超时则强制结束。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            SignalEvent(ExitEventName);

            if (_process != null)
            {
                try
                {
                    if (!_process.HasExited) _process.WaitForExit(800);
                }
                catch { }
            }

            // 兜底：确保没有同名进程残留
            foreach (var p in Process.GetProcessesByName(ProcessName))
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.WaitForExit(500);
                        if (!p.HasExited) p.Kill();
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        finally
        {
            _process?.Dispose();
            _process = null;
        }
    }

    private void StartProcess(bool background)
    {
        try
        {
            if (!File.Exists(ToolPath))
            {
                LogService.Warn($"未找到音量服务程序: {ToolPath}");
                return;
            }

            string args = background
                ? $"--background --owner-pid {Environment.ProcessId}"
                : $"--owner-pid {Environment.ProcessId}";

            var info = new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = args,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(ToolPath) ?? AppDomain.CurrentDomain.BaseDirectory
            };

            _process?.Dispose();
            _process = Process.Start(info);
            if (_process == null)
            {
                LogService.Warn("音量服务启动失败");
            }
            else
            {
                LogService.Info(background ? "音量服务已在后台启动" : "音量服务已启动并显示");
            }
        }
        catch (Exception ex)
        {
            LogService.Warn("音量服务启动失败: " + ex.Message);
        }
    }

    private void StartHelperShowRequest()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = "--show",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(ToolPath) ?? AppDomain.CurrentDomain.BaseDirectory
            })?.Dispose();
        }
        catch { }
    }

    private static bool IsRunning(Process? process)
    {
        if (process == null) return false;
        try { return !process.HasExited; } catch { return false; }
    }

    private static bool SignalEvent(string eventName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out EventWaitHandle? ev) && ev != null)
            {
                ev.Set();
                ev.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void KillLeftoverInstances()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName(ProcessName))
            {
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    if (!p.HasExited) p.Kill();
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }
}
