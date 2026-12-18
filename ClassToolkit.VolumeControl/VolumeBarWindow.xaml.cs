using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ClassToolkit.VolumeControl;

/// <summary>
/// 单侧音量调节条窗口：竖着的无边框胶囊，仅图标（从上到下：拖动条、音量图标、隐藏图标）。
/// 三种形态：
///   完整显示：贴边、完全不透明；
///   小隐藏：吸附侧边，只露出一点并半透明，点击露出的边可唤醒；
///   大隐藏：完全滑出屏幕且透明（正常状态，完全看不到）。
/// 垂直位置为屏幕侧边正中。
/// </summary>
public partial class VolumeBarWindow : Window
{
    public const double BarWidth = 52;
    public const double BarHeight = 236;

    /// <summary>小隐藏时露在屏幕内的宽度（DIP）。</summary>
    private const double SmallHiddenVisibleWidth = 16;
    private const double SmallHiddenOpacity = 0.45;
    private const double TrackHeight = 106;
    private const double ThumbSize = 20;
    private const double AnimationMs = 180;

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    /// <summary>音量条形态：大隐藏 / 小隐藏 / 完整显示。</summary>
    private enum BarState
    {
        BigHidden,
        SmallHidden,
        Full
    }

    private readonly bool _isLeft;
    private BarState _state = BarState.BigHidden;
    private bool _isDragging;
    private double _volume = 1;
    private int _animationToken;

    /// <summary>拖动条改变音量（0~1）。</summary>
    public event Action<double>? VolumeChanged;

    /// <summary>发生了任何用户交互（用于重置自动隐藏计时）。</summary>
    public event Action? Interacted;

    /// <summary>点击隐藏图标。</summary>
    public event Action? HideRequested;

    /// <summary>在小隐藏（吸附侧边）状态下点击露出的部分，请求唤醒为完整显示。</summary>
    public event Action? RestoreRequested;

    /// <summary>点击音量图标，请求切换静音。</summary>
    public event Action? MuteToggleRequested;

    /// <summary>开始/结束拖动（拖动过程中保持显示）。</summary>
    public event Action<bool>? DragStateChanged;

    public VolumeBarWindow(bool isLeft)
    {
        _isLeft = isLeft;
        InitializeComponent();
        SetInitialPlacement();
        Loaded += OnLoaded;
    }

    private double FullLeft => _isLeft ? 0 : SystemParameters.PrimaryScreenWidth - BarWidth;

    private double SmallHiddenLeft => _isLeft
        ? -(BarWidth - SmallHiddenVisibleWidth)
        : SystemParameters.PrimaryScreenWidth - SmallHiddenVisibleWidth;

    private double BigHiddenLeft => _isLeft ? -BarWidth : SystemParameters.PrimaryScreenWidth;

    private void SetInitialPlacement()
    {
        // 正常状态（大隐藏）：完全在屏幕外且透明
        Top = ComputeTop();
        Left = BigHiddenLeft;
        Opacity = 0;
        _state = BarState.BigHidden;
    }

    /// <summary>垂直位置：屏幕侧边正中。</summary>
    private static double ComputeTop()
    {
        return Math.Max(0, (SystemParameters.PrimaryScreenHeight - BarHeight) / 2);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    /// <summary>完整显示（贴边、不透明）。</summary>
    public void ShowFull()
    {
        _state = BarState.Full;
        Top = ComputeTop();
        AnimateWindow(FullLeft, 1.0);
    }

    /// <summary>小隐藏：滑出屏幕，只露一条半透明的边，可点击唤醒。</summary>
    public void ShowSmallHidden()
    {
        _state = BarState.SmallHidden;
        Top = ComputeTop();
        AnimateWindow(SmallHiddenLeft, SmallHiddenOpacity);
    }

    /// <summary>大隐藏：完全滑出屏幕并透明，完全看不到。</summary>
    public void ShowBigHidden()
    {
        _state = BarState.BigHidden;
        AnimateWindow(BigHiddenLeft, 0.0);
    }

    private void AnimateWindow(double targetLeft, double targetOpacity)
    {
        int token = ++_animationToken;
        var duration = TimeSpan.FromMilliseconds(AnimationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var leftAnimation = new DoubleAnimation(Left, targetLeft, duration) { EasingFunction = ease };
        leftAnimation.Completed += (_, _) =>
        {
            if (token != _animationToken) return;
            BeginAnimation(LeftProperty, null);
            Left = targetLeft;
        };
        BeginAnimation(LeftProperty, leftAnimation);

        var opacityAnimation = new DoubleAnimation(Opacity, targetOpacity, duration) { EasingFunction = ease };
        opacityAnimation.Completed += (_, _) =>
        {
            if (token != _animationToken) return;
            BeginAnimation(OpacityProperty, null);
            Opacity = targetOpacity;
        };
        BeginAnimation(OpacityProperty, opacityAnimation);
    }

    /// <summary>更新显示的当前音量（0~1）。</summary>
    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0, 1);

        double radius = ThumbSize / 2;
        double usable = TrackHeight - 2 * radius;
        double centerY = radius + (1 - _volume) * usable;

        SliderThumb.Margin = new Thickness(0, centerY - radius, 0, 0);
        SliderFill.Height = Math.Max(0, TrackHeight - centerY);
    }

    /// <summary>更新静音图标显示。</summary>
    public void SetMuted(bool muted)
    {
        SpeakerIcon.Data = (Geometry)FindResource(muted ? "MutedIcon" : "SpeakerIcon");
    }

    private void OnCapsuleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_state == BarState.BigHidden) return;

        if (_state == BarState.SmallHidden)
        {
            e.Handled = true;
            RestoreRequested?.Invoke();
            return;
        }

        Interacted?.Invoke();
    }

    private void OnSliderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_state != BarState.Full) return;

        e.Handled = true;
        _isDragging = true;
        SliderArea.CaptureMouse();
        Interacted?.Invoke();
        DragStateChanged?.Invoke(true);
        SetVolumeFromY(e.GetPosition(TrackHost).Y);
    }

    private void OnSliderMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;

        Interacted?.Invoke();
        SetVolumeFromY(e.GetPosition(TrackHost).Y);
    }

    private void OnSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;

        e.Handled = true;
        EndDrag();
    }

    private void OnSliderLostMouseCapture(object sender, MouseEventArgs e)
    {
        EndDrag();
    }

    private void EndDrag()
    {
        if (!_isDragging) return;

        _isDragging = false;
        if (SliderArea.IsMouseCaptured) SliderArea.ReleaseMouseCapture();
        Interacted?.Invoke();
        DragStateChanged?.Invoke(false);
    }

    private void SetVolumeFromY(double y)
    {
        double radius = ThumbSize / 2;
        double usable = TrackHeight - 2 * radius;
        double value = usable <= 0 ? 0 : 1 - (y - radius) / usable;
        value = Math.Clamp(value, 0, 1);

        SetVolume(value);
        VolumeChanged?.Invoke(value);
    }

    private void OnSpeakerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_state != BarState.Full) return;

        e.Handled = true;
        Interacted?.Invoke();
        MuteToggleRequested?.Invoke();
    }

    private void OnHideMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_state != BarState.Full) return;

        e.Handled = true;
        Interacted?.Invoke();
        HideRequested?.Invoke();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
