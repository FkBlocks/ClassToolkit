using ClassToolkit.Core.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace ClassToolkit.PPTService.Services;

/// <summary>
/// PPT 放映状态快照。
/// Paused=true 表示 PowerPoint 处于暂停界面（放映右键菜单、“所有幻灯片”对话框、
/// 原生“查看所有幻灯片”缩略图选择界面等），此时控制卡片应隐藏，避免遮挡原生界面。
/// </summary>
internal readonly record struct PowerPointState(bool Active, int Current, int Total, bool Paused = false);

/// <summary>
/// PPT COM 监控器：后台 MTA 线程轮询正在运行的 PowerPoint（晚绑定，兼容 Office 2010 ~ 最新版），
/// 仅在存在放映窗口时报告 Active 并给出当前页/总页数；翻页、结束放映命令在监控线程执行，避免阻塞 UI。
/// </summary>
internal sealed class PowerPointMonitor : IDisposable
{
    private const int PollIntervalMs = 250;
    private const int RetryDelayMs = 60;
    private const int InactiveDebounceMs = 320;

    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint MK_RBUTTON = 0x0002;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const byte VK_A = 0x41;

    private enum PptCommandKind
    {
        Previous,
        Next,
        EndShow,
        GoToSlide,
        SeeAllSlides
    }

    private readonly record struct PptCommand(PptCommandKind Kind, int SlideIndex = 0);

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ConcurrentQueue<PptCommand> _commands = new();
    private volatile bool _stop;

    private Guid _powerPointClsid;
    private bool _loggedUnavailable;
    private bool _loggedConnected;
    private bool _loggedUnreachable;
    private long _unreachableSinceMs;
    private long _inactiveSinceMs;
    private string? _lastError;

    /// <summary>放映状态变化（仅在变化时触发，回调在监控线程上）。</summary>
    public event Action<PowerPointState>? StateChanged;

    public PowerPointMonitor()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "ClassToolkit.PPTService.PowerPointMonitor"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void RequestPrevious() => Enqueue(new PptCommand(PptCommandKind.Previous));

    public void RequestNext() => Enqueue(new PptCommand(PptCommandKind.Next));

    public void RequestEndShow() => Enqueue(new PptCommand(PptCommandKind.EndShow));

    /// <summary>跳转到指定页（幻灯片序号从 1 开始）。</summary>
    public void RequestGoToSlide(int slideIndex) => Enqueue(new PptCommand(PptCommandKind.GoToSlide, slideIndex));

    /// <summary>调出 PowerPoint 原生的“查看所有幻灯片”（缩略图选择界面）。</summary>
    public void RequestSeeAllSlides() => Enqueue(new PptCommand(PptCommandKind.SeeAllSlides));

    private void Enqueue(PptCommand command)
    {
        _commands.Enqueue(command);
        try { _wake.Set(); } catch { }
    }

    public void Dispose()
    {
        _stop = true;
        try { _wake.Set(); } catch { }
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
        {
            try { _thread.Join(800); } catch { }
        }
        try { _wake.Dispose(); } catch { }
    }

    private void Run()
    {
        object? ppt = null;
        var last = new PowerPointState(false, 0, 0);
        bool retrySoon = false;

        while (!_stop)
        {
            try
            {
                _wake.WaitOne(retrySoon ? RetryDelayMs : PollIntervalMs);
                retrySoon = false;

                while (true)
                {
                    if (!_commands.TryPeek(out PptCommand command))
                    {
                        break;
                    }

                    if (ppt == null && command.Kind != PptCommandKind.SeeAllSlides)
                    {
                        // 尚未连接 PowerPoint：丢弃过期命令
                        _commands.TryDequeue(out _);
                        continue;
                    }

                    try
                    {
                        ExecuteCommand(ppt, command);
                        _commands.TryDequeue(out _);
                    }
                    catch (Exception ex) when (IsTransientComError(ex))
                    {
                        // PowerPoint 正在播放动画/繁忙时调用可能被拒绝：保留命令，稍后重试
                        ReportError(ex);
                        retrySoon = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        ReportError(ex);
                        _commands.TryDequeue(out _);
                        ReleaseCom(ref ppt);
                    }
                }

                if (retrySoon)
                {
                    continue;
                }

                if (ppt == null)
                {
                    ppt = TryGetActivePowerPoint();
                }

                PowerPointState state;
                if (ppt == null)
                {
                    state = new PowerPointState(false, 0, 0);
                }
                else
                {
                    try
                    {
                        state = PollState(ppt);
                    }
                    catch (Exception ex) when (IsTransientComError(ex))
                    {
                        ReportError(ex);
                        retrySoon = true;
                        continue;
                    }
                    catch (Exception ex)
                    {
                        ReportError(ex);
                        ReleaseCom(ref ppt);
                        state = new PowerPointState(false, 0, 0);
                    }
                }

                if (state != last)
                {
                    // 放映结束的判定加一点防抖：右键菜单等原生弹出界面会让 SlideShowWindows 短暂为 0，
                    // 连续一小段时间确实不存在放映窗口才认为放映结束，避免悬浮层闪烁和误报日志。
                    if (!state.Active && last.Active)
                    {
                        long nowMs = Environment.TickCount64;
                        if (_inactiveSinceMs == 0)
                        {
                            _inactiveSinceMs = nowMs;
                        }
                        if (nowMs - _inactiveSinceMs < InactiveDebounceMs)
                        {
                            continue;
                        }
                        _inactiveSinceMs = 0;
                    }
                    else
                    {
                        _inactiveSinceMs = 0;
                    }

                    if (state.Active != last.Active)
                    {
                        LogService.Info(state.Active ? "检测到 PPT 放映开始" : "PPT 放映已结束");
                    }

                    last = state;
                    try { StateChanged?.Invoke(state); } catch { }
                }
                else
                {
                    _inactiveSinceMs = 0;
                }
            }
            catch (Exception ex)
            {
                ReportError(ex);
                ReleaseCom(ref ppt);
                try { Thread.Sleep(200); } catch { }
            }
        }

        ReleaseCom(ref ppt);
    }

    /// <summary>尝试连接正在运行的 PowerPoint 实例（枚举 ROT，匹配 PowerPoint 类标识）。</summary>
    private object? TryGetActivePowerPoint()
    {
        if (_powerPointClsid == Guid.Empty)
        {
            _powerPointClsid = ResolvePowerPointClsid();
            if (_powerPointClsid == Guid.Empty)
            {
                if (!_loggedUnavailable)
                {
                    _loggedUnavailable = true;
                    LogService.Info("未检测到 PowerPoint（PowerPoint.Application 未注册）");
                }
                return null;
            }
        }

        IRunningObjectTable? rot = null;
        IBindCtx? bindCtx = null;
        IEnumMoniker? enumerator = null;
        try
        {
            if (GetRunningObjectTable(0, out rot) != 0 || rot == null) return null;
            if (CreateBindCtx(0, out bindCtx) != 0 || bindCtx == null) return null;

            rot.EnumRunning(out enumerator);
            if (enumerator == null) return null;

            string guidText = _powerPointClsid.ToString("D");
            var monikers = new IMoniker[1];
            while (enumerator.Next(1, monikers, IntPtr.Zero) == 0)
            {
                IMoniker? moniker = monikers[0];
                monikers[0] = null!;
                if (moniker == null) continue;

                try
                {
                    string? displayName = null;
                    try { moniker.GetDisplayName(bindCtx, null, out displayName); } catch { }

                    if (displayName == null ||
                        displayName.IndexOf(guidText, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    object? active = null;
                    try { rot.GetObject(moniker, out active); } catch { active = null; }
                    if (active != null)
                    {
                        _loggedUnreachable = false;
                        _unreachableSinceMs = 0;
                        if (!_loggedConnected)
                        {
                            _loggedConnected = true;
                            LogService.Info("已连接 PowerPoint COM");
                        }
                        return active;
                    }
                }
                finally
                {
                    ReleaseCom(moniker);
                }
            }

            if (Process.GetProcessesByName("POWERPNT").Length > 0)
            {
                long nowMs = Environment.TickCount64;
                if (_unreachableSinceMs == 0)
                {
                    _unreachableSinceMs = nowMs;
                }
                else if (!_loggedUnreachable && nowMs - _unreachableSinceMs >= 5000)
                {
                    _loggedUnreachable = true;
                    LogService.Warn("检测到 PowerPoint 正在运行，但无法连接其 COM（请确认本程序与 PowerPoint 的权限级别一致）");
                }
            }
            else
            {
                _unreachableSinceMs = 0;
            }
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
        finally
        {
            ReleaseCom(enumerator);
            ReleaseCom(bindCtx);
            ReleaseCom(rot);
        }

        return null;
    }

    private static Guid ResolvePowerPointClsid()
    {
        try
        {
            Type? type = Type.GetTypeFromProgID("PowerPoint.Application");
            return type?.GUID ?? Guid.Empty;
        }
        catch
        {
            return Guid.Empty;
        }
    }

    /// <summary>读取当前放映状态；无放映窗口时 Active=false。</summary>
    private static PowerPointState PollState(object ppt)
    {
        dynamic app = ppt;
        object? showWindows = null, showWindow = null, view = null, presentation = null, slides = null;

        try
        {
            showWindows = app.SlideShowWindows;
            int count = (int)((dynamic)showWindows).Count;
            if (count <= 0)
            {
                return new PowerPointState(false, 0, 0);
            }

            showWindow = ((dynamic)showWindows).Item(1);
            view = ((dynamic)showWindow).View;

            try
            {
                presentation = ((dynamic)showWindow).Presentation;
            }
            catch
            {
                presentation = app.ActivePresentation;
            }

            slides = ((dynamic)presentation).Slides;
            int total = (int)((dynamic)slides).Count;

            // 翻页动画播放期间 CurrentShowPosition 会暂时变成 0/旧页，而 Slide.SlideIndex 会立即指向目标页，
            // 因此优先用 SlideIndex 作为当前页，避免页码等到动画结束才更新。
            int current;
            try
            {
                current = (int)((dynamic)view).Slide.SlideIndex;
            }
            catch
            {
                current = (int)((dynamic)view).CurrentShowPosition;
            }

            if (total <= 0)
            {
                return new PowerPointState(false, 0, 0);
            }

            if (current < 1) current = 1;
            if (current > total) current = total;

            // View.State：1=ppSlideShowRunning，2=ppSlideShowPaused（右键菜单、对话框、原生“查看所有幻灯片”界面等）
            bool paused = false;
            try
            {
                paused = (int)((dynamic)view).State == 2;
            }
            catch
            {
                paused = false;
            }

            return new PowerPointState(true, current, total, paused);
        }
        finally
        {
            ReleaseCom(slides);
            ReleaseCom(presentation);
            ReleaseCom(view);
            ReleaseCom(showWindow);
            ReleaseCom(showWindows);
        }
    }

    /// <summary>
    /// 在当前放映窗口上执行翻页/结束放映命令。
    /// 正常情况下调用 Next()/Previous()（会按 PowerPoint 原生逻辑先播放页内动画、自动跳过隐藏页）；
    /// 但翻页切换动画播放期间 PowerPoint 会忽略 Next()/Previous()，此时改用 GotoSlide() 立即切换到目标页，
    /// 保证连续快速点击时也能逐页及时生效。
    /// </summary>
    private static void ExecuteCommand(object? ppt, PptCommand command)
    {
        if (command.Kind == PptCommandKind.SeeAllSlides)
        {
            OpenNativeSeeAllSlides();
            return;
        }

        if (ppt == null) return;

        dynamic app = ppt;
        object? showWindows = null, showWindow = null, view = null, presentation = null, slides = null;

        try
        {
            showWindows = app.SlideShowWindows;
            int count = (int)((dynamic)showWindows).Count;
            if (count <= 0) return;

            showWindow = ((dynamic)showWindows).Item(1);
            view = ((dynamic)showWindow).View;

            if (command.Kind == PptCommandKind.EndShow)
            {
                ((dynamic)view).Exit();
                return;
            }

            if (command.Kind == PptCommandKind.GoToSlide)
            {
                try
                {
                    presentation = ((dynamic)showWindow).Presentation;
                }
                catch
                {
                    presentation = app.ActivePresentation;
                }

                slides = ((dynamic)presentation).Slides;
                int slideCount = (int)((dynamic)slides).Count;
                if (slideCount <= 0) return;
                int targetIndex = Math.Clamp(command.SlideIndex, 1, slideCount);
                ((dynamic)view).GotoSlide(targetIndex, -1);
                return;
            }

            int current;
            try
            {
                current = (int)((dynamic)view).Slide.SlideIndex;
            }
            catch
            {
                current = (int)((dynamic)view).CurrentShowPosition;
            }

            // CurrentShowPosition 在幻灯片切换动画期间为 0，此时 Next()/Previous() 会被 PowerPoint 忽略
            int showPosition;
            try
            {
                showPosition = (int)((dynamic)view).CurrentShowPosition;
            }
            catch
            {
                showPosition = current;
            }

            if (showPosition != 0)
            {
                if (command.Kind == PptCommandKind.Previous)
                {
                    ((dynamic)view).Previous();
                }
                else
                {
                    ((dynamic)view).Next();
                }
                return;
            }

            try
            {
                presentation = ((dynamic)showWindow).Presentation;
            }
            catch
            {
                presentation = app.ActivePresentation;
            }

            slides = ((dynamic)presentation).Slides;
            int total = (int)((dynamic)slides).Count;
            if (total <= 0) return;

            int target;
            if (command.Kind == PptCommandKind.Previous)
            {
                target = FindVisibleSlide(slides, current - 1, -1, 1);
                if (target < 1) return;
            }
            else
            {
                target = FindVisibleSlide(slides, current + 1, 1, total);
                if (target < 1)
                {
                    ((dynamic)view).Exit();
                    return;
                }
            }

            ((dynamic)view).GotoSlide(target, -1);
        }
        finally
        {
            ReleaseCom(slides);
            ReleaseCom(presentation);
            ReleaseCom(view);
            ReleaseCom(showWindow);
            ReleaseCom(showWindows);
        }
    }

    /// <summary>
    /// 调出 PowerPoint 原生的“查看所有幻灯片”（触摸屏五指一抓进入的多个幻灯片缩略图选择界面）：
    /// 向放映窗口发送右键打开放映上下文菜单，再按菜单快捷键 A（查看所有幻灯片 / See All Slides）。
    /// 原生界面打开后 View.State 变为 ppSlideShowPaused(2)，由状态机自动隐藏控制卡片。
    /// </summary>
    private static void OpenNativeSeeAllSlides()
    {
        IntPtr hwnd = FindWindow("screenClass", null);
        if (hwnd == IntPtr.Zero) return;

        // 确保放映窗口在前台，否则菜单和按键可能落到其它窗口
        IntPtr foreground = GetForegroundWindow();
        if (foreground != hwnd)
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(80);
            if (GetForegroundWindow() != hwnd) return;
        }

        if (!GetClientRect(hwnd, out RECT rect)) return;
        int x = (rect.Right - rect.Left) / 2;
        int y = (rect.Bottom - rect.Top) / 2;
        IntPtr lParam = new IntPtr((y << 16) | (x & 0xFFFF));

        PostMessage(hwnd, WM_RBUTTONDOWN, new IntPtr(MK_RBUTTON), lParam);
        Thread.Sleep(40);
        PostMessage(hwnd, WM_RBUTTONUP, IntPtr.Zero, lParam);

        // 等待放映上下文菜单出现在前台
        IntPtr menu = IntPtr.Zero;
        for (int i = 0; i < 30; i++)
        {
            Thread.Sleep(35);
            IntPtr current = GetForegroundWindow();
            if (current != IntPtr.Zero && current != hwnd)
            {
                menu = current;
                break;
            }
        }

        if (menu == IntPtr.Zero) return;

        // 按菜单快捷键 A：查看所有幻灯片 / See All Slides
        keybd_event(VK_A, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        keybd_event(VK_A, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>从 start 按 step 方向查找第一个未隐藏的幻灯片（与 PowerPoint 自然翻页的跳过隐藏页行为一致）。</summary>
    private static int FindVisibleSlide(object slides, int start, int step, int limit)
    {
        for (int index = start; step > 0 ? index <= limit : index >= limit; index += step)
        {
            object? slide = null;
            try
            {
                slide = ((dynamic)slides).Item(index);
                bool hidden;
                try
                {
                    hidden = Convert.ToInt32(((dynamic)slide).SlideShowTransition.Hidden) != 0;
                }
                catch
                {
                    hidden = false;
                }

                if (!hidden) return index;
            }
            catch
            {
                return 0;
            }
            finally
            {
                ReleaseCom(slide);
            }
        }
        return 0;
    }

    /// <summary>PowerPoint 繁忙/动画期间的临时性 COM 拒绝错误，调用方可稍后重试。</summary>
    private static bool IsTransientComError(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is COMException comEx)
            {
                uint hr = (uint)comEx.HResult;
                if (hr == 0x80010001 || // RPC_E_CALL_REJECTED
                    hr == 0x8001010A || // RPC_E_SERVERCALL_RETRYLATER
                    hr == 0x8001010B)   // RPC_E_SERVERCALL_REJECTED
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void ReportError(Exception ex)
    {
        // PowerPoint 关闭/退出时的连接断开属于正常情况，不记录警告
        if (IsDisconnectedComError(ex)) return;
        if (ex is InvalidCastException && Process.GetProcessesByName("POWERPNT").Length == 0) return;

        string message = ex.Message;
        if (_lastError == message) return;
        _lastError = message;
        LogService.Warn("PPT COM 调用异常: " + message);
    }

    private static bool IsDisconnectedComError(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is COMException comEx)
            {
                uint hr = (uint)comEx.HResult;
                if (hr == 0x80010108 || // RPC_E_DISCONNECTED
                    hr == 0x800706BA || // RPC_S_SERVER_UNAVAILABLE
                    hr == 0x800706BE || // RPC_S_CALL_FAILED
                    hr == 0x800706BF || // RPC_S_CALL_FAILED_DNE
                    hr == 0x80010012 || // RPC_E_SERVER_DIED_DNE
                    hr == 0x800401FD)   // CO_E_OBJNOTCONNECTED
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void ReleaseCom(ref object? obj)
    {
        ReleaseCom(obj);
        obj = null;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj == null) return;
        try
        {
            Marshal.ReleaseComObject(obj);
        }
        catch
        {
            // 忽略
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("ole32.dll")]
    private static extern int GetRunningObjectTable(uint reserved, out IRunningObjectTable pprot);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(uint reserved, out IBindCtx ppbc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
}
