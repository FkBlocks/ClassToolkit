using ClassToolkit.Core.Services;
using System.Diagnostics;
using System.IO;

namespace ClassToolkit.Services;

/// <summary>
/// PPT 放映控制服务（ClassToolkit.PPTService）的进程管理器。
/// 主程序加载后把它作为后台服务拉起（--owner-pid）；主程序退出时通知并确保其退出
/// （服务侧另有父进程监听，主程序被强制结束时也会随之退出）。
/// </summary>
internal sealed class PptServiceManager : IDisposable
{
    private const string ToolRelativePath = @"Tools\ClassToolkit.PPTService\ClassToolkit.PPTService.exe";
    private const string ProcessName = "ClassToolkit.PPTService";
    private const string ExitEventName = @"Local\ClassToolkit.PPTService.ExitRequest";

    private Process? _process;
    private bool _disposed;

    /// <summary>PPT 服务可执行文件的绝对路径。</summary>
    public static string ToolPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ToolRelativePath);

    /// <summary>在后台启动 PPT 服务（不显示任何界面，仅在 PPT 放映时由服务显示控制卡片）。</summary>
    public void Start()
    {
        if (_disposed) return;
        if (IsRunning(_process)) return;

        // 清理上次异常退出遗留的旧实例，保证只有当前主程序管理的实例存在
        KillLeftoverInstances();
        StartProcess();
    }

    /// <summary>通知 PPT 服务退出并等待其结束，超时则强制结束。</summary>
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

    private void StartProcess()
    {
        try
        {
            if (!File.Exists(ToolPath))
            {
                LogService.Warn($"未找到 PPT 服务程序: {ToolPath}");
                return;
            }

            var info = new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = $"--owner-pid {Environment.ProcessId}",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(ToolPath) ?? AppDomain.CurrentDomain.BaseDirectory
            };

            _process?.Dispose();
            _process = Process.Start(info);
            if (_process == null)
            {
                LogService.Warn("PPT 服务启动失败");
            }
            else
            {
                LogService.Info("PPT 服务已在后台启动");
            }
        }
        catch (Exception ex)
        {
            LogService.Warn("PPT 服务启动失败: " + ex.Message);
        }
    }

    private static bool IsRunning(Process? process)
    {
        if (process == null) return false;
        try { return !process.HasExited; } catch { return false; }
    }

    private static void SignalEvent(string eventName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out EventWaitHandle? ev) && ev != null)
            {
                ev.Set();
                ev.Dispose();
            }
        }
        catch { }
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
