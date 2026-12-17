using System.Runtime.InteropServices;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace ClassToolkit.Services;

/// <summary>
/// 托盘常驻服务：程序运行期间常驻 Windows 通知区。
/// 右键弹出系统默认的 Win32 菜单（不套应用主题）；菜单项按状态生成——
/// 悬浮球被隐藏时多一项「显示悬浮球」，任何情况下都有「退出」。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    // Win32 菜单相关常量
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_TOPALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    // 菜单项命令 ID
    private const int CmdShowBall = 1;
    private const int CmdExit = 2;

    /// <summary>Win32 POINT 结构体，物理像素。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 仅用于承载 Win32 弹出菜单的隐藏窗口（系统预定义 STATIC 类，无需注册）：
    /// TrackPopupMenuEx 需要一个属于本进程的宿主窗口，并需先把它设为前台窗口，
    /// 否则点击菜单外部时菜单不会自动关闭。
    /// </summary>
    private sealed class MenuHostWindow : WinForms.NativeWindow
    {
        public MenuHostWindow()
        {
            var createParams = new WinForms.CreateParams
            {
                ClassName = "STATIC",
                Style = 0,  // 无 WS_VISIBLE：隐藏、不进任务栏、不抢焦点
            };
            CreateHandle(createParams);
        }
    }

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly MenuHostWindow _menuHost = new();
    private bool _disposed;

    /// <summary>用户在托盘菜单中点击「退出」后触发；此时应用尚未关闭，由宿主执行退出流程。</summary>
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _notifyIcon = new WinForms.NotifyIcon
        {
            // 默认应用图标（系统自带），不额外使用自定义图标资源
            Icon = System.Drawing.SystemIcons.Application,
            Text = "ClassToolkit 工具箱",
            Visible = true,
        };
        _notifyIcon.MouseUp += OnTrayMouseUp;
        _notifyIcon.DoubleClick += (_, _) => ShowBall();
    }

    /// <summary>把悬浮球重新显示出来并激活（从托盘召回）。</summary>
    public void ShowBall()
    {
        Window? ball = FindBall();
        if (ball == null) return;

        if (!ball.IsVisible) ball.Show();
        ball.Activate();
    }

    /// <summary>右键托盘图标：弹出系统默认 Win32 菜单。</summary>
    private void OnTrayMouseUp(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Right) ShowNativeMenu();
    }

    private void ShowNativeMenu()
    {
        if (!GetCursorPos(out POINT cursor)) return;

        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            if (FindBall() is not { IsVisible: true })
            {
                AppendMenu(menu, MF_STRING, (UIntPtr)CmdShowBall, "显示悬浮球");
                AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            }
            AppendMenu(menu, MF_STRING, (UIntPtr)CmdExit, "退出");

            // 菜单弹出期间由系统绘制（跟随系统外观）；TPM_RETURNCMD 让本函数直接拿到选中的命令 ID
            SetForegroundWindow(_menuHost.Handle);
            int command = TrackPopupMenuEx(
                menu,
                TPM_LEFTALIGN | TPM_TOPALIGN | TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD,
                cursor.X, cursor.Y, _menuHost.Handle, IntPtr.Zero);
            PostMessage(_menuHost.Handle, 0, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case CmdShowBall:
                    ShowBall();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>找到悬浮球主窗口（隐藏状态下同样有效）。</summary>
    private static Window? FindBall()
    {
        if (System.Windows.Application.Current is not { } app) return null;

        foreach (Window window in app.Windows)
            if (window is MainWindow)
                return window;

        return app.MainWindow;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.MouseUp -= OnTrayMouseUp;
        _notifyIcon.Dispose();
        _menuHost.DestroyHandle();

        ExitRequested = null;
    }
}
