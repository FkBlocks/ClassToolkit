using ClassToolkit.Core.Services;
using ClassToolkit.Core.Controls;
using ClassToolkit.Controls;
using ClassToolkit.Services;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;


namespace ClassToolkit;

/// <summary>
/// 悬浮球主窗口 —— 一个始终置顶的圆形浮动按钮，可拖拽移动、点击弹出菜单。
/// </summary>
public partial class MainWindow
{
    
    /// <summary>设置窗口位置和层级（用于置顶）</summary>
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>
    /// 获取鼠标光标的屏幕坐标（物理像素）。
    /// GetCursorPos 直接从系统获取，彻底绕过 WPF 坐标栈。
    /// </summary>
    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>Win32 POINT 结构体，int 类型（物理像素）</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    // ReSharper disable InconsistentNaming
    /// <summary>HWND_TOPMOST: 置顶窗口（在所有非置顶窗口上方），传入 SetWindowPos 的 hWndInsertAfter 参数</summary>
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    /// <summary>SWP_NO_MOVE: 保持当前位置，忽略 X/Y 参数</summary>
    private const uint SWP_NO_MOVE = 0x0002;
    /// <summary>SWP_NO_SIZE: 保持当前大小，忽略 cx/cy 参数</summary>
    private const uint SWP_NO_SIZE = 0x0001;
    /// <summary>SWP_SHOW_WINDOW: 显示窗口</summary>
    private const uint SWP_SHOW_WINDOW = 0x0040;
    /// <summary>SWP_NOACTIVATE: 只调整 Z 序，不激活窗口、不抢焦点</summary>
    private const uint SWP_NOACTIVATE = 0x0010;


    /// <summary>是否正在拖拽中（鼠标按下且移动超过阈值后置为 true）</summary>
    private bool _isDragging;
    /// <summary>
    /// 本次按下是否落在悬浮球上。菜单打开时会用 StaysOpen=false 捕获鼠标，
    /// 点击悬浮球关闭菜单时只有抬起事件会落到球窗口上（没有按下事件），
    /// 用该标记避免把「关闭菜单」误判成一次新的点击而把菜单又打开。
    /// </summary>
    private bool _ballPressed;
    /// <summary>鼠标按下时，光标在悬浮球窗口内的相对位置，用于判断是否移动超过了拖拽阈值</summary>
    private Point _startPoint;
    /// <summary>拖拽开始时，鼠标光标的屏幕绝对坐标（WPF 设备无关像素，通过 GetCursorPos + DPI 转换得到）</summary>
    private Point _dragStartMouseScreenPos;
    /// <summary>拖拽开始时，悬浮球窗口的屏幕位置 (Left, Top)</summary>
    private Point _dragStartWindowPos;
    /// <summary>鼠标需要移动的最小像素数，超过此值才判定为拖拽（防止误触）</summary>
    private readonly double _dragThreshold = 5;
    /// <summary>围绕悬浮球展开的圆弧菜单（工具 / 设置 / 隐藏，工具带二级菜单）</summary>
    private readonly ArcMenu _menu;
    /// <summary>是否允许真正关闭窗口。托盘常驻时关闭动作只隐藏到托盘，退出时置为 true</summary>
    private bool _allowClose;


    public MainWindow()
    {
        LogService.Init("ClassToolkit");  // 设置日志名称
        InitializeComponent();      // 加载 XAML 布局
        _menu = new ArcMenu(OnToolClick, HideToTray);  // 圆弧菜单
        LostMouseCapture += (_, _) => _ballPressed = false;  // 捕获意外丢失时复位按下标记
        this.Loaded += (_, _) => MakeSuperTopmost();  // 窗口加载完成后立即置顶
        LogService.Info("启动成功");
    }

    /// <summary>窗口关闭时释放菜单资源，避免静态事件持有本窗口实例。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _menu.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// 悬浮球没有关闭按钮，Alt+F4 等关闭动作在托盘可用时改为「隐藏到托盘」，程序继续后台常驻；
    /// 托盘未就绪或正在走退出流程时放行，避免出现无法退出的隐藏进程。
    /// </summary>
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || Application.Current is not App { TrayReady: true })
            return;

        e.Cancel = true;
        HideToTray();
    }

    /// <summary>
    /// 隐藏悬浮球到托盘，程序继续后台常驻（悬浮球菜单的「隐藏」与 Alt+F4 共用）。
    /// 托盘不可用时不隐藏，否则窗口没了又没有托盘，只能去任务管理器结束进程。
    /// </summary>
    private void HideToTray()
    {
        CloseMenu();

        if (Application.Current is not App { TrayReady: true })
        {
            LogService.Warn("托盘不可用，忽略隐藏悬浮球请求");
            return;
        }

        Hide();
        LogService.Info("悬浮球已隐藏到托盘（右键托盘图标可退出）");
    }

    /// <summary>允许窗口真正关闭。退出流程、系统关机/注销前由 App 调用。</summary>
    public void PrepareForExit()
    {
        _allowClose = true;
        timer.Stop();
    }

    /// <summary>
    /// 从 data/tools.json 加载工具列表。
    /// </summary>
    private List<ToolEntry> LoadTools()
    {
        string jsonPath = ClassToolkit.Core.Utilities.DataPathHelper.GetDataPath("tools.json");

        if (!System.IO.File.Exists(jsonPath))
            return new List<ToolEntry>();

        try
        {
            string json = System.IO.File.ReadAllText(jsonPath);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return dict?.Select(kv => new ToolEntry(kv.Key, kv.Value)).ToList()
                   ?? new List<ToolEntry>();
        }
        catch
        {
            return new List<ToolEntry>();
        }
    }

    /// <summary>定时刷新置顶的计时器，每 60s 触发一次</summary>
    private DispatcherTimer timer = new DispatcherTimer();

    /// <summary>
    /// 将悬浮球设为系统级"超级置顶"。
    ///
    /// HWND_TOPMOST 级别的窗口会始终渲染在所有非置顶窗口上方，
    /// 包括其他应用的窗口。定时刷新是为了防止其他程序抢夺置顶层导致悬浮球被遮挡。
    /// </summary>
    private void MakeSuperTopmost()
    {
        // 获取 WPF 窗口底层的 Win32 句柄 (HWND)
        var hwnd = new WindowInteropHelper(this).Handle;

        // 立即置顶一次
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NO_MOVE | SWP_NO_SIZE | SWP_SHOW_WINDOW);

        // 每 500ms 重新置顶，防止被其他置顶窗口覆盖。
        // 必须带 SWP_NOACTIVATE：否则每次刷新都会把悬浮球激活，
        // 打断"提示对话框"等窗口的焦点，导致要点很多下。
        timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        timer.Tick += (_, _) => SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NO_MOVE | SWP_NO_SIZE | SWP_NOACTIVATE);
        timer.Start();
    }

    /// <summary>
    /// 将方形窗口裁剪成圆形。
    /// WPF 的 Clip 属性可以接受任意 Geometry 来定义窗口的可视区域，
    /// 这里用一个圆形 EllipseGeometry 来裁剪，实现"圆形悬浮球"效果。
    /// </summary>
    private void UpdateClipToCircle()
    {
        double radius = Math.Min(ActualWidth, ActualHeight) / 2;
        if (radius <= 0) return;

        Point center = new Point(ActualWidth / 2, ActualHeight / 2);
        EllipseGeometry circle = new EllipseGeometry(center, radius, radius);
        Clip = circle;
    }

    /// <summary>
    /// 窗口首次加载时：读取配置 -> 裁剪圆形 -> 定位到屏幕右下角 -> 边界保护。
    /// WindowStartupLocation="Manual" 表示由代码手动指定位置。
    /// </summary>
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 加载所需配置
        ConfigService configService = new ConfigService();
        var config = configService.Load(new Dictionary<string, object?> { ["BallSize"] = 60 });

        UpdateClipToCircle();

        double screenWidth = SystemParameters.PrimaryScreenWidth;
        double screenHeight = SystemParameters.PrimaryScreenHeight;

        // 默认定位：右边距 10px，下边距 200px
        this.Left = screenWidth - this.ActualWidth - 10;
        this.Top = screenHeight - this.ActualHeight - 200;

        // 防止越出边界（小屏幕或分辨率变更时）
        if (this.Left < 0) this.Left = 0;
        if (this.Top < 0) this.Top = 0;
    }

    // ============================================================
    //  拖拽交互（三个事件的协作）
    //
    //  整体流程：
    //  1. MouseLeftButtonDown  -> ClickBall()        记录起点，开始鼠标捕获
    //  2. MouseMove            -> OnDragFloatBall()  超过阈值后，实时移动窗口（边界钳制）
    //  3. MouseLeftButtonUp    -> LeftClickUp()      释放捕获，判断是"点击"还是"拖拽结束"
    //
    //  关键设计：手动拖拽替代 DragMove()
    //  - WPF 内置的 DragMove() 无法限制窗口不超出屏幕
    //  - 手动计算：拖拽起点 (窗口位置 + 鼠标屏幕位置) -> MouseMove 时计算偏移量 -> 钳制 -> 写回 Left/Top
    //  - 坐标获取：用 Win32 GetCursorPos 而不是 PointToScreen
    //    因为透明窗口 (AllowsTransparency=True) 的底层是分层窗口，PointToScreen 会漂移
    //  - 鼠标捕获：CaptureMouse() 确保鼠标移出窗口边界时仍能收到 MouseMove 事件
    // ============================================================

    /// <summary>
    /// 鼠标按下事件 —— 记录拖拽的起点信息，开始鼠标捕获。
    ///
    /// 为什么需要三个坐标：
    /// - _startPoint: 鼠标在窗口内的相对位置 -> 判断是否超过拖拽阈值（区分"点击"和"拖拽"）
    /// - _dragStartMouseScreenPos: 鼠标的屏幕绝对坐标 -> 后续 MouseMove 时计算鼠标移动的总偏移量
    /// - _dragStartWindowPos: 窗口当前的屏幕坐标 -> 偏移量 + 窗口起点 = 新窗口位置
    /// </summary>
    private void ClickBall(object sender, MouseButtonEventArgs e)
    {
        _ballPressed = true;

        // 鼠标在悬浮球内的相对位置
        _startPoint = e.GetPosition(this);

        // 用 Win32 GetCursorPos 获取鼠标屏幕坐标（不受透明窗口坐标漂移影响）
        _dragStartMouseScreenPos = GetCursorScreenPos();

        // 窗口当前屏幕坐标
        _dragStartWindowPos = new Point(this.Left, this.Top);

        // 重置拖拽状态
        _isDragging = false;

        // 捕获鼠标：即使鼠标移出窗口区域，MouseMove 和 MouseUp 事件仍会发送到这个窗口
        CaptureMouse();
    }

    /// <summary>
    /// 鼠标移动事件 —— 判断是否进入拖拽状态，并在拖拽中实时更新窗口位置。
    ///
    /// 两个阶段：
    /// 1. 未超过阈值：检查鼠标移动距离是否超过 _dragThreshold（5px），区分拖拽和误触
    /// 2. 已进入拖拽：根据鼠标屏幕坐标的偏移量计算窗口新位置，并钳制在屏幕边界内
    ///
    /// 坐标计算公式：
    ///   新位置 = 拖拽时窗口位置 + (当前鼠标屏幕位置 - 拖拽时鼠标屏幕位置)
    ///   即窗口跟随鼠标位移相同的偏移量
    /// </summary>
    private void OnDragFloatBall(object sender, MouseEventArgs e)
    {
        // 如果鼠标左键没有按下（松开了），忽略
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        // --- 阶段 1: 检查是否达到拖拽阈值 ---
        if (!_isDragging)
        {
            Point currentPoint = e.GetPosition(this);
            Vector delta = currentPoint - _startPoint;
            if (Math.Abs(delta.X) > _dragThreshold || Math.Abs(delta.Y) > _dragThreshold)
            {
                _isDragging = true;  // 超过阈值，进入拖拽模式
            }
            else
            {
                return;  // 还没到阈值，不处理
            }
        }

        // --- 阶段 2: 拖拽中，实时计算新位置 ---

        // 获取鼠标当前的屏幕坐标（Win32 API，不受透明窗口干扰）
        Point currentScreenPos = GetCursorScreenPos();

        // 计算窗口新位置：窗口起点 + 鼠标偏移量
        double newLeft = _dragStartWindowPos.X + (currentScreenPos.X - _dragStartMouseScreenPos.X);
        double newTop = _dragStartWindowPos.Y + (currentScreenPos.Y - _dragStartMouseScreenPos.Y);

        // 屏幕边界（WPF 设备无关像素）
        double screenWidth = SystemParameters.PrimaryScreenWidth;
        double screenHeight = SystemParameters.PrimaryScreenHeight;

        // 四条边界钳制：窗口永远不会超出屏幕
        // 左边界：窗口不能小于 0
        if (newLeft < 0) newLeft = 0;
        // 上边界：窗口不能小于 0
        if (newTop < 0) newTop = 0;
        // 右边界：窗口右边不能超出屏幕右边缘
        if (newLeft + this.ActualWidth > screenWidth)
            newLeft = screenWidth - this.ActualWidth;
        // 下边界：窗口下边不能超出屏幕下边缘
        if (newTop + this.ActualHeight > screenHeight)
            newTop = screenHeight - this.ActualHeight;

        // 应用新位置
        this.Left = newLeft;
        this.Top = newTop;
    }

    /// <summary>
    /// 鼠标松开事件 —— 释放捕获，判断是"点击"还是"拖拽结束"。
    ///
    /// - 如果是点击（_isDragging == false）：弹出/收起功能菜单
    /// - 如果是拖拽结束（_isDragging == true）：什么都不做（窗口已在拖拽过程中跟随到位）
    /// - 没有在球上按下（例如点球关闭菜单时漏过来的抬起事件）：忽略，避免菜单关了又立刻打开
    /// </summary>
    private void LeftClickUp(object sender, MouseButtonEventArgs e)
    {
        bool pressedOnBall = _ballPressed;
        _ballPressed = false;

        // 释放鼠标捕获，恢复正常事件路由
        ReleaseMouseCapture();

        if (pressedOnBall && !_isDragging)
        {
            // 没拖拽 = 一次完整的点击 -> 切换菜单
            ShowMenu();
        }
        // 拖拽结束不需要额外处理，窗口位置已在 MouseMove 中实时更新

        _isDragging = false;
    }

    /// <summary>
    /// 获取鼠标光标的屏幕坐标，返回 WPF 设备无关像素 (DIP)。
    ///
    /// 调用链：
    ///   Win32 GetCursorPos (物理像素) -> TransformFromDevice (DIP 转换) -> 返回 Point
    /// </summary>
    /// <returns>鼠标在屏幕上的位置（WPF 设备无关像素坐标）</returns>
    private Point GetCursorScreenPos()
    {
        // 从 Win32 获取物理像素坐标
        GetCursorPos(out POINT pt);

        // 将物理像素转换为 WPF 的设备无关像素 (DIP)
        // 例如在 150% 缩放屏幕上，物理像素 150 -> DIP 100
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            Matrix transform = source.CompositionTarget.TransformFromDevice;
            return transform.Transform(new Point(pt.X, pt.Y));
        }

        // 降级处理：如果 PresentationSource 不可用（极少见），直接返回物理像素
        return new Point(pt.X, pt.Y);
    }

    /// <summary>
    /// 显示/切换圆弧菜单：以悬浮球为圆心展开，菜单长度随工具数量自适应。
    /// </summary>
    private void ShowMenu()
    {
        // 正在播放收回动画时忽略点击
        if (_menu.IsClosing) return;

        // 已打开则关闭（点击切换行为，带动画收回）
        if (_menu.IsOpen)
        {
            _menu.Close();
            return;
        }

        _menu.Show(this, LoadTools());
    }

    /// <summary>立即关闭菜单（不做动画）：隐藏悬浮球、退出等场景使用</summary>
    private void CloseMenu()
    {
        _menu.CloseImmediate();
    }

    /// <summary>
    /// 工具菜单项点击处理 —— 关闭菜单后启动 tools.json 中指定的程序。
    /// 使用 Process.Start 打开，由 Windows 决定关联程序。
    /// </summary>
    private void OnToolClick(string toolName, string toolPath)
    {
        CloseMenu();

        string fullPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, toolPath);

        if (!System.IO.File.Exists(fullPath))
        {
            LogService.Warn($"启动程序未找到: {fullPath}");
            Dialog.Show($"未找到工具: {toolName}, 请检查路径是否正确");
            return;
        }

        // 音量服务由主程序托管：运行中则通知其弹出音量条，未运行则启动并显示
        if (VolumeServiceManager.IsVolumeToolPath(fullPath) && Application.Current is App app)
        {
            app.SummonVolumeService();
            return;
        }

        try
        {
            Process.Start(fullPath);
        }
        catch (Exception ex)
        {
            LogService.Error($"程序启动失败: 位于'{fullPath}'启动时发生 {ex.Message} 错误");
            Dialog.Show($"启动失败: {ex.Message}");
        }
    }

}