using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ClassToolkit.PPTService;

/// <summary>
/// PPT 放映控制卡片覆盖层（全屏透明置顶、不抢焦点）：
///   左下角 / 右下角：翻页卡片（&lt; 上一页、当前页/总页数、&gt; 下一页），两张卡片位置左右对称、可拖动；
///   底部中间：结束放映按钮卡片，可自由拖动。
/// 当前页为 1 时上一页置灰禁用；最后一页时下一页按钮显示为结束放映图标（点击结束放映）。
/// 点击页码：通知外部调出 PowerPoint 原生的“查看所有幻灯片”缩略图选择界面。
/// </summary>
public partial class SlideshowOverlayWindow : Window
{
    private const double PageCardWidth = 172;
    private const double PageCardHeight = 56;
    private const double EndCardSize = 52;
    private const double MarginX = 24;
    private const double MarginBottom = 28;

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    private static readonly Brush HoverBrush = CreateFrozenBrush(0x22, 0xFF, 0xFF, 0xFF);

    private enum DragTarget
    {
        None,
        PagingLeft,
        PagingRight,
        EndCard
    }

    private int _current = 1;
    private int _total = 1;

    private DragTarget _dragTarget = DragTarget.None;
    private Point _dragStart;
    private double _dragStartLeftX;
    private double _dragStartTop;
    private double _dragStartEndX;
    private double _dragStartEndY;

    private double _leftCardX;
    private double _rightCardX;
    private double _pageCardY;
    private double _endCardX;
    private double _endCardY;

    /// <summary>点击上一页。</summary>
    public event Action? PreviousRequested;

    /// <summary>点击下一页（非最后一页时）。</summary>
    public event Action? NextRequested;

    /// <summary>点击结束放映（中间按钮或最后一页的下一页按钮）。</summary>
    public event Action? EndShowRequested;

    /// <summary>点击页码：请求调出 PowerPoint 原生“查看所有幻灯片”界面。</summary>
    public event Action? PageListRequested;

    public SlideshowOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;

        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        Left = 0;
        Top = 0;

        InitializeLayout();
        UpdatePage(1, 1);
    }

    /// <summary>显示覆盖层并刷新页码状态。</summary>
    public void ShowOverlay(int current, int total)
    {
        UpdatePage(current, total);
        if (!IsVisible)
        {
            Show();
        }
        EnsureTopmost();
    }

    /// <summary>隐藏覆盖层（PPT 放映结束、PowerPoint 退出或处于原生弹窗/彩排界面时）。</summary>
    public void HideOverlay()
    {
        _dragTarget = DragTarget.None;
        if (LeftCard.IsMouseCaptured) LeftCard.ReleaseMouseCapture();
        if (RightCard.IsMouseCaptured) RightCard.ReleaseMouseCapture();
        if (EndCard.IsMouseCaptured) EndCard.ReleaseMouseCapture();

        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>刷新两张翻页卡片上的页码与按钮状态。</summary>
    private void UpdatePage(int current, int total)
    {
        _total = Math.Max(1, total);
        _current = Math.Clamp(current, 1, _total);

        string text = $"{_current} / {_total}";
        LeftPageText.Text = text;
        RightPageText.Text = text;

        bool first = _current <= 1;
        bool last = _current >= _total;

        LeftPrevButton.Opacity = first ? 0.3 : 1.0;
        RightPrevButton.Opacity = first ? 0.3 : 1.0;
        LeftPrevButton.Cursor = first ? Cursors.Arrow : Cursors.Hand;
        RightPrevButton.Cursor = first ? Cursors.Arrow : Cursors.Hand;

        Geometry icon = last ? (Geometry)FindResource("EndShowIcon") : (Geometry)FindResource("NextIcon");
        double iconWidth = last ? 20 : 11;
        double iconHeight = last ? 20 : 19;
        double strokeThickness = last ? 1.7 : 2.6;

        LeftNextIcon.Data = icon;
        RightNextIcon.Data = icon;
        LeftNextIcon.Width = iconWidth;
        RightNextIcon.Width = iconWidth;
        LeftNextIcon.Height = iconHeight;
        RightNextIcon.Height = iconHeight;
        LeftNextIcon.StrokeThickness = strokeThickness;
        RightNextIcon.StrokeThickness = strokeThickness;
    }

    private void InitializeLayout()
    {
        _leftCardX = MarginX;
        _rightCardX = Math.Max(MarginX, Width - MarginX - PageCardWidth);
        _pageCardY = Math.Max(0, Height - MarginBottom - PageCardHeight);

        _endCardX = Math.Max(0, (Width - EndCardSize) / 2);
        _endCardY = Math.Max(0, Height - MarginBottom - EndCardSize);

        ApplyPositions();
    }

    private void ApplyPositions()
    {
        Canvas.SetLeft(LeftCard, _leftCardX);
        Canvas.SetTop(LeftCard, _pageCardY);
        Canvas.SetLeft(RightCard, _rightCardX);
        Canvas.SetTop(RightCard, _pageCardY);
        Canvas.SetLeft(EndCard, _endCardX);
        Canvas.SetTop(EndCard, _endCardY);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    private void EnsureTopmost()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    // ---------------- 按钮 ----------------

    private void OnButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Border button) return;
        if ((button == LeftPrevButton || button == RightPrevButton) && _current <= 1) return;
        button.Background = HoverBrush;
    }

    private void OnButtonMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border button)
        {
            button.Background = Brushes.Transparent;
        }
    }

    private void OnPrevMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_current <= 1) return;
        PreviousRequested?.Invoke();
    }

    private void OnNextMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_current >= _total)
        {
            EndShowRequested?.Invoke();
        }
        else
        {
            NextRequested?.Invoke();
        }
    }

    private void OnPageNumberMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        PageListRequested?.Invoke();
    }

    private void OnEndShowMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        EndShowRequested?.Invoke();
    }

    // ---------------- 翻页卡片拖动（左右对称） ----------------

    private void OnLeftCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        BeginPageDrag(sender, e, DragTarget.PagingLeft);
    }

    private void OnRightCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        BeginPageDrag(sender, e, DragTarget.PagingRight);
    }

    private void BeginPageDrag(object sender, MouseButtonEventArgs e, DragTarget target)
    {
        if (sender is not UIElement element) return;

        _dragTarget = target;
        _dragStart = e.GetPosition(this);
        _dragStartLeftX = _leftCardX;
        _dragStartTop = _pageCardY;
        element.CaptureMouse();
        e.Handled = true;
    }

    private void OnPageCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTarget != DragTarget.PagingLeft && _dragTarget != DragTarget.PagingRight) return;
        if (sender is not UIElement element || !element.IsMouseCaptured) return;

        Point point = e.GetPosition(this);
        double dx = point.X - _dragStart.X;
        double dy = point.Y - _dragStart.Y;

        // 拖左卡片：左卡片跟随光标，右卡片镜像移动；
        // 拖右卡片：右卡片跟随光标，左卡片反向镜像移动，始终保持左右对称。
        double deltaX = _dragTarget == DragTarget.PagingLeft ? dx : -dx;
        double maxLeftX = Math.Max(0, (Width - 2 * PageCardWidth) / 2);
        double newLeftX = Math.Clamp(_dragStartLeftX + deltaX, 0, maxLeftX);
        double newTop = Math.Clamp(_dragStartTop + dy, 0, Math.Max(0, Height - PageCardHeight));

        _leftCardX = newLeftX;
        _rightCardX = Width - PageCardWidth - newLeftX;
        _pageCardY = newTop;

        ApplyPositions();
        e.Handled = true;
    }

    private void OnPageCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTarget != DragTarget.PagingLeft && _dragTarget != DragTarget.PagingRight) return;
        EndDrag(sender as UIElement);
        e.Handled = true;
    }

    private void OnPageCardLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragTarget != DragTarget.PagingLeft && _dragTarget != DragTarget.PagingRight) return;
        EndDrag(sender as UIElement);
    }

    // ---------------- 结束放映卡片拖动（自由位置） ----------------

    private void OnEndCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element) return;

        _dragTarget = DragTarget.EndCard;
        _dragStart = e.GetPosition(this);
        _dragStartEndX = _endCardX;
        _dragStartEndY = _endCardY;
        element.CaptureMouse();
        e.Handled = true;
    }

    private void OnEndCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTarget != DragTarget.EndCard) return;
        if (sender is not UIElement element || !element.IsMouseCaptured) return;

        Point point = e.GetPosition(this);
        _endCardX = Math.Clamp(_dragStartEndX + (point.X - _dragStart.X), 0, Math.Max(0, Width - EndCardSize));
        _endCardY = Math.Clamp(_dragStartEndY + (point.Y - _dragStart.Y), 0, Math.Max(0, Height - EndCardSize));

        ApplyPositions();
        e.Handled = true;
    }

    private void OnEndCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTarget != DragTarget.EndCard) return;
        EndDrag(sender as UIElement);
        e.Handled = true;
    }

    private void OnEndCardLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragTarget != DragTarget.EndCard) return;
        EndDrag(sender as UIElement);
    }

    private void EndDrag(UIElement? element)
    {
        _dragTarget = DragTarget.None;
        if (element != null && element.IsMouseCaptured)
        {
            element.ReleaseMouseCapture();
        }
    }

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
