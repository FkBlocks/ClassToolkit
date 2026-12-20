using ClassToolkit.Core.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ClassToolkit.Controls;

/// <summary>工具入口：显示名 + 相对可执行文件的路径。</summary>
public readonly record struct ToolEntry(string Name, string Path);

/// <summary>
/// 圆弧菜单：围绕悬浮球展开的同心圆弧菜单。
/// 一级菜单（工具 / 设置 / 隐藏）与二级菜单（tools.json 中的工具）内外弧平行、端头统一为圆角矩形。
/// 展开时：一级菜单从悬浮球内向外弹出并淡入；二级菜单从被点击的「工具」图标处向外发散并淡入；
/// 同时一级菜单逆时针转动让位（先快后慢），让「悬浮球圆心 → 工具图标 → 二级菜单中点」三点一线。
/// 关闭时：整体反向收回并淡出，让位动画同步回位（先快后慢）。
/// </summary>
public sealed class ArcMenu : IDisposable
{
    // ── 布局常量（DIP）──
    private const double GapFromBall = 10;          // 悬浮球到一级菜单内弧的距离
    private const double BarThickness = 58;         // 菜单条带厚度（内外弧间距）
    private const double GapBetweenBars = 8;        // 一级与二级菜单之间的间隙
    private const double EndCornerRadius = 12;      // 菜单弧带端头圆角（一级、二级统一轮廓）
    private const double ItemArcPadding = 12;       // 每个菜单项沿弧方向额外占用的间距
    private const double FitMargin = 30;            // 选择展开方向时的额外安全距离
    private const double CanvasPadding = 6;         // 画面边界之外的留白（描边/抗锯齿）
    private const double MinSpanDeg = 30;           // 最小张角
    private const double MaxSpanDeg = 165;          // 最大张角（超过则压缩项间距）
    private const double LabelFontSize = 12;
    private const double IconSize = 16;             // 菜单项图标边长
    private const double ItemPadX = 4;              // 菜单项左右内边距
    private const double ItemPadY = 3;              // 菜单项上下内边距

    // ── 动画常量 ──
    private const double PrimaryEmitScale = 0.18;   // 一级菜单从球内弹出 / 收回的起始缩放
    private const double SecondaryEmitScale = 0.08; // 二级菜单从图标处发散 / 收回的起始缩放
    private const int PrimaryEmitMs = 220;
    private const int RotateMs = 240;
    private const int CloseEmitMs = 200;
    private const int SecondaryEmitMs = 220;

    private const string ToolsTitle = "工具";
    private const string SettingsTitle = "设置";
    private const string HideTitle = "隐藏";
    private const string DefaultSettingsPath = @"Tools\ClassToolkit.Settings\ClassToolkit.Settings.exe";

    private enum ItemKind
    {
        ToolsGroup,
        Tool,
        Settings,
        Hide,
    }

    private sealed record MenuItem(string Text, string IconKey, ItemKind Kind, string Path);

    /// <summary>一次布局计算的结果（静态画面与运行时动画共用）。</summary>
    private sealed class LayoutResult
    {
        public Canvas Root = null!, PrimaryHost = null!, SecondaryHost = null!;
        public Path PrimaryBar = null!;
        public Border[] PrimaryItems = Array.Empty<Border>();
        public Border[] SecondaryItems = Array.Empty<Border>();
        public Size[] PrimarySizes = Array.Empty<Size>();
        public Size[] SecondarySizes = Array.Empty<Size>();
        public double[] PrimaryLengths = Array.Empty<double>();
        public double[] SecondaryLengths = Array.Empty<double>();
        public double Inner1, Outer1, Mid1, Inner2, Outer2, Mid2, Span1, Span2;
        public double BaseCenterAngleDeg, FinalCenterAngleDeg;
        public double MinX, MinY, Width, Height;
        public bool HasSecondary;
        public Point PivotCanvas;   // 被点击图标中心（画布坐标）
    }

    private readonly Popup _popup;
    private readonly Action<string, string> _onLaunch;
    private readonly Action _onHide;

    private Window? _ball;
    private IReadOnlyList<ToolEntry> _tools = Array.Empty<ToolEntry>();
    private LayoutResult? _layout;
    private Point _surfaceOrigin;
    private ScaleTransform? _primaryScale;
    private ScaleTransform? _secondaryScale;
    private double _currentCenterAngleDeg;
    private bool _expanded;
    private bool _closing;
    private int _secondaryAnimToken;
    private DispatcherTimer? _rotateTimer;
    private Action? _pendingAction;
    private bool _disposed;

    /// <param name="onLaunch">启动工具/设置：参数为（显示名，相对路径），在关闭动画结束后调用</param>
    /// <param name="onHide">隐藏悬浮球到托盘，在关闭动画结束后调用</param>
    public ArcMenu(Action<string, string> onLaunch, Action onHide)
    {
        _onLaunch = onLaunch;
        _onHide = onHide;

        _popup = new Popup
        {
            AllowsTransparency = true,
            Placement = PlacementMode.Absolute,
            StaysOpen = true,   // 关闭时机由菜单自己控制，便于播放收回动画
        };

        ThemeBootstrap.ThemeApplied += OnThemeApplied;
    }

    public bool IsOpen => _popup.IsOpen && !_closing;

    public bool IsClosing => _closing;

    /// <summary>在悬浮球旁展开菜单：一级菜单从球内向外弹出并淡入。</summary>
    public void Show(Window ball, IReadOnlyList<ToolEntry> tools)
    {
        if (_disposed) return;
        if (_popup.IsOpen && !_closing) return;

        StopRotateTimer();
        ClearAnimations();

        _ball = ball;
        _tools = tools;
        _expanded = false;
        _closing = false;
        _pendingAction = null;

        BuildRuntimeLayout();
        if (_layout == null) return;

        _popup.Child = _layout.Root;
        _popup.Width = _layout.Width;
        _popup.Height = _layout.Height;
        _popup.HorizontalOffset = _surfaceOrigin.X;
        _popup.VerticalOffset = _surfaceOrigin.Y;

        ApplyPrimaryAngle(_layout.BaseCenterAngleDeg);
        _layout.SecondaryHost.Visibility = Visibility.Collapsed;
        _popup.IsOpen = true;

        ball.Deactivated += OnBallDeactivated;
        ball.LocationChanged += OnBallLocationChanged;

        PlayPrimaryEmit();
    }

    /// <summary>动画收回菜单并淡出；关闭结束后执行 after（可选）。</summary>
    public void Close() => BeginClose(null);

    /// <summary>立即关闭（不播放动画）：用于隐藏悬浮球、退出等场景。</summary>
    public void CloseImmediate()
    {
        StopRotateTimer();
        if (_ball != null)
        {
            _ball.Deactivated -= OnBallDeactivated;
            _ball.LocationChanged -= OnBallLocationChanged;
        }

        _closing = false;
        _expanded = false;
        _pendingAction = null;

        if (_popup.IsOpen) _popup.IsOpen = false;
        ClearAnimations();
        ResetVisualState();
    }

    // ============================================================
    //  动画：展开 / 让位 / 收起
    // ============================================================

    /// <summary>一级菜单从球内（以球心为缩放中心）向外弹出并淡入。</summary>
    private void PlayPrimaryEmit()
    {
        if (_primaryScale == null || _layout == null) return;

        var duration = TimeSpan.FromMilliseconds(PrimaryEmitMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        _primaryScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(PrimaryEmitScale, 1, duration) { EasingFunction = ease });
        _primaryScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(PrimaryEmitScale, 1, duration) { EasingFunction = ease });
        _layout.PrimaryHost.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    /// <summary>二级菜单从被点击的图标中心向外发散并淡入。</summary>
    private void PlaySecondaryEmitIn()
    {
        if (_secondaryScale == null || _layout == null) return;

        int token = ++_secondaryAnimToken;
        _layout.SecondaryHost.Visibility = Visibility.Visible;

        var duration = TimeSpan.FromMilliseconds(SecondaryEmitMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        _secondaryScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(SecondaryEmitScale, 1, duration) { EasingFunction = ease });
        _secondaryScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(SecondaryEmitScale, 1, duration) { EasingFunction = ease });
        _layout.SecondaryHost.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease });

        GC.KeepAlive(token);
    }

    /// <summary>二级菜单反向收回（缩回被点击的图标中心）并淡出。</summary>
    private void PlaySecondaryEmitOut()
    {
        if (_secondaryScale == null || _layout == null) return;

        int token = ++_secondaryAnimToken;
        var duration = TimeSpan.FromMilliseconds(CloseEmitMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (token != _secondaryAnimToken) return;
            _layout?.SecondaryHost.Visibility = Visibility.Collapsed;
        };

        _secondaryScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, SecondaryEmitScale, duration) { EasingFunction = ease });
        _secondaryScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, SecondaryEmitScale, duration) { EasingFunction = ease });
        _layout.SecondaryHost.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>展开二级菜单：二级从图标处发散，同时一级逆时针转动让位（两个动画并行）。</summary>
    private void ExpandSecondary()
    {
        if (_layout is not { HasSecondary: true } || _expanded) return;

        _expanded = true;
        AnimatePrimaryAngle(_layout.FinalCenterAngleDeg, RotateMs);
        PlaySecondaryEmitIn();
    }

    /// <summary>收起二级菜单：二级收回图标处，同时一级回位。</summary>
    private void CollapseSecondary()
    {
        if (_layout == null || !_expanded) return;

        _expanded = false;
        AnimatePrimaryAngle(_layout.BaseCenterAngleDeg, RotateMs);
        PlaySecondaryEmitOut();
    }

    /// <summary>一级菜单让位/回位：逐帧沿弧重排（图标文字保持水平正立），先快后慢。</summary>
    private void AnimatePrimaryAngle(double targetDeg, int durationMs)
    {
        StopRotateTimer();

        double from = _currentCenterAngleDeg;
        double to = targetDeg;
        if (Math.Abs(to - from) < 0.01)
        {
            ApplyPrimaryAngle(to);
            return;
        }

        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / durationMs);
            double eased = 1 - Math.Pow(1 - t, 3);   // 先快后慢
            ApplyPrimaryAngle(from + (to - from) * eased);
            if (t >= 1)
            {
                timer.Stop();
                if (ReferenceEquals(_rotateTimer, timer)) _rotateTimer = null;
            }
        };
        _rotateTimer = timer;
        timer.Start();
    }

    private void StopRotateTimer()
    {
        _rotateTimer?.Stop();
        _rotateTimer = null;
    }

    private void ApplyPrimaryAngle(double centerAngleDeg)
    {
        if (_layout == null) return;
        _currentCenterAngleDeg = centerAngleDeg;
        ApplyPrimaryAngle(_layout, centerAngleDeg);
    }

    private static void ApplyPrimaryAngle(LayoutResult layout, double centerAngleDeg)
    {
        layout.PrimaryBar.Data = ArcBarGeometry.Create(
            layout.Inner1, layout.Outer1,
            centerAngleDeg - layout.Span1 / 2, centerAngleDeg + layout.Span1 / 2,
            EndCornerRadius);

        Point[] centers = LayoutAlongArc(layout.PrimaryLengths, layout.Mid1, layout.Span1, centerAngleDeg, default);
        for (int i = 0; i < layout.PrimaryItems.Length; i++)
        {
            Canvas.SetLeft(layout.PrimaryItems[i], centers[i].X - layout.MinX - layout.PrimarySizes[i].Width / 2);
            Canvas.SetTop(layout.PrimaryItems[i], centers[i].Y - layout.MinY - layout.PrimarySizes[i].Height / 2);
        }
    }

    /// <summary>开始收起菜单（整体收回 + 淡出；若二级展开则二级同时收回、一级同步回位）。</summary>
    private void BeginClose(Action? after)
    {
        if (_disposed || !_popup.IsOpen)
        {
            after?.Invoke();
            return;
        }
        if (_closing) return;

        _closing = true;
        _pendingAction = after;

        if (_ball != null)
        {
            _ball.Deactivated -= OnBallDeactivated;
            _ball.LocationChanged -= OnBallLocationChanged;
        }

        bool wasExpanded = _expanded;
        _expanded = false;

        if (wasExpanded)
        {
            AnimatePrimaryAngle(_layout?.BaseCenterAngleDeg ?? _currentCenterAngleDeg, CloseEmitMs);
            PlaySecondaryEmitOut();
        }

        if (_primaryScale == null || _layout == null)
        {
            FinishClose();
            return;
        }

        var duration = TimeSpan.FromMilliseconds(CloseEmitMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => FinishClose();

        _primaryScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, PrimaryEmitScale, duration) { EasingFunction = ease });
        _primaryScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, PrimaryEmitScale, duration) { EasingFunction = ease });
        _layout.PrimaryHost.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void FinishClose()
    {
        if (!_closing) return;

        StopRotateTimer();
        _popup.IsOpen = false;
        _closing = false;
        ClearAnimations();
        ResetVisualState();

        Action? action = _pendingAction;
        _pendingAction = null;
        action?.Invoke();
    }

    private void ClearAnimations()
    {
        _primaryScale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _primaryScale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _secondaryScale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _secondaryScale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (_layout != null)
        {
            _layout.PrimaryHost.BeginAnimation(UIElement.OpacityProperty, null);
            _layout.SecondaryHost.BeginAnimation(UIElement.OpacityProperty, null);
        }
    }

    private void ResetVisualState()
    {
        _secondaryAnimToken++;
        if (_layout == null) return;

        _layout.PrimaryHost.Opacity = 1;
        _layout.SecondaryHost.Opacity = 1;
        _layout.SecondaryHost.Visibility = Visibility.Collapsed;
        if (_primaryScale != null) { _primaryScale.ScaleX = 1; _primaryScale.ScaleY = 1; }
        if (_secondaryScale != null) { _secondaryScale.ScaleX = 1; _secondaryScale.ScaleY = 1; }
        ApplyPrimaryAngle(_layout.BaseCenterAngleDeg);
    }

    private void OnBallDeactivated(object? sender, EventArgs e)
    {
        if (_popup.IsOpen && !_closing) Close();
    }

    /// <summary>悬浮球被拖动时，菜单跟随移动（Popup 位置 = 球心 + 布局相对球心的偏移）。</summary>
    private void OnBallLocationChanged(object? sender, EventArgs e)
    {
        if (_layout == null || _ball == null) return;

        var center = new Point(_ball.Left + _ball.ActualWidth / 2, _ball.Top + _ball.ActualHeight / 2);
        _popup.HorizontalOffset = center.X + _layout.MinX;
        _popup.VerticalOffset = center.Y + _layout.MinY;
    }

    private void OnThemeApplied()
    {
        if (!_popup.IsOpen || _closing) return;
        bool expanded = _expanded;
        double angle = _currentCenterAngleDeg;

        ClearAnimations();
        BuildRuntimeLayout();
        if (_layout == null) return;

        _popup.Child = _layout.Root;
        _popup.Width = _layout.Width;
        _popup.Height = _layout.Height;
        _popup.HorizontalOffset = _surfaceOrigin.X;
        _popup.VerticalOffset = _surfaceOrigin.Y;

        ApplyPrimaryAngle(angle);
        _layout.SecondaryHost.Visibility = expanded && _layout.HasSecondary ? Visibility.Visible : Visibility.Collapsed;
        _expanded = expanded;
    }

    /// <summary>按当前悬浮球位置与窗口集合重新构建运行时布局。</summary>
    private void BuildRuntimeLayout()
    {
        if (_ball == null) { _layout = null; return; }

        var ballCenter = new Point(_ball.Left + _ball.ActualWidth / 2, _ball.Top + _ball.ActualHeight / 2);
        double ballRadius = Math.Min(_ball.ActualWidth, _ball.ActualHeight) / 2;
        var screen = GetPrimaryScreenSizeDip(_ball);

        _layout = BuildLayout(ballCenter, screen, ballRadius, _tools);
        _surfaceOrigin = new Point(ballCenter.X + _layout.MinX, ballCenter.Y + _layout.MinY);

        _primaryScale = new ScaleTransform(1, 1, -_layout.MinX, -_layout.MinY);
        _layout.PrimaryHost.RenderTransform = _primaryScale;
        _layout.PrimaryHost.RenderTransformOrigin = new Point(0, 0);

        _secondaryScale = new ScaleTransform(1, 1, _layout.PivotCanvas.X, _layout.PivotCanvas.Y);
        _layout.SecondaryHost.RenderTransform = _secondaryScale;
        _layout.SecondaryHost.RenderTransformOrigin = new Point(0, 0);
    }

    // ============================================================
    //  布局计算
    // ============================================================

    /// <summary>
    /// 生成菜单画面（静态快照，用于预览/测试）：坐标以 ballCenter 为圆心，画布裁剪到实际内容外接矩形。
    /// </summary>
    /// <param name="screenOrigin">画布左上角在屏幕上的位置（DIP），供 Popup 定位</param>
    public Canvas BuildSurface(
        Point ballCenter,
        Size screenSize,
        double ballRadius,
        IReadOnlyList<ToolEntry> tools,
        bool expanded,
        out Point screenOrigin,
        bool animateUnfold = true)
    {
        LayoutResult layout = BuildLayout(ballCenter, screenSize, ballRadius, tools);
        screenOrigin = new Point(ballCenter.X + layout.MinX, ballCenter.Y + layout.MinY);

        if (expanded && layout.HasSecondary)
        {
            ApplyPrimaryAngle(layout, layout.FinalCenterAngleDeg);
            layout.SecondaryHost.Visibility = Visibility.Visible;
        }
        else
        {
            ApplyPrimaryAngle(layout, layout.BaseCenterAngleDeg);
            layout.SecondaryHost.Visibility = Visibility.Collapsed;
        }

        return layout.Root;
    }

    private LayoutResult BuildLayout(Point ballCenter, Size screenSize, double ballRadius, IReadOnlyList<ToolEntry> tools)
    {
        // 一级菜单以悬浮球为圆心；二级菜单与之同心（内外弧严格平行），半径比一级外弧大一个固定间隙
        double inner1 = ballRadius + GapFromBall;
        double outer1 = inner1 + BarThickness;
        double mid1 = inner1 + BarThickness / 2;
        double inner2 = outer1 + GapBetweenBars;
        double outer2 = inner2 + BarThickness;
        double mid2 = inner2 + BarThickness / 2;

        // 设置从工具列表中单独摘出来放到一级菜单
        ToolEntry? settings = null;
        var toolEntries = new List<ToolEntry>();
        foreach (ToolEntry tool in tools)
        {
            if (tool.Name == SettingsTitle) settings = tool;
            else toolEntries.Add(tool);
        }
        string settingsPath = string.IsNullOrEmpty(settings?.Path) ? DefaultSettingsPath : settings.Value.Path;

        MenuItem[] primaryModels =
        {
            new(ToolsTitle, ArcIcons.Tool, ItemKind.ToolsGroup, string.Empty),
            new(SettingsTitle, ArcIcons.Gear, ItemKind.Settings, settingsPath),
            new(HideTitle, ArcIcons.Hide, ItemKind.Hide, string.Empty),
        };
        MenuItem[] secondaryModels = toolEntries
            .Select(t => new MenuItem(t.Name, ArcIcons.KeyForTool(t.Name), ItemKind.Tool, t.Path))
            .ToArray();

        bool hasSecondary = secondaryModels.Length > 0;

        Border[] primaryItems = primaryModels.Select(m => CreateItem(m)).ToArray();
        Border[] secondaryItems = hasSecondary ? secondaryModels.Select(m => CreateItem(m)).ToArray() : Array.Empty<Border>();

        Size[] primarySizes = primaryItems.Select(MeasureItem).ToArray();
        Size[] secondarySizes = hasSecondary ? secondaryItems.Select(MeasureItem).ToArray() : Array.Empty<Size>();

        double[] primaryLengths = primarySizes.Select(s => s.Width + ItemArcPadding).ToArray();
        double[] secondaryLengths = secondarySizes.Select(s => s.Width + ItemArcPadding).ToArray();

        double span1 = ComputeSpanDeg(primaryLengths, mid1, outer1, BarThickness, EndCornerRadius);
        double span2 = hasSecondary
            ? ComputeSpanDeg(secondaryLengths, mid2, outer2, BarThickness, EndCornerRadius)
            : 0;

        // 展开方向按两级菜单的整体范围选择（二级更靠外）
        double maxSpan = Math.Max(span1, span2);
        double maxOuter = hasSecondary ? outer2 : outer1;
        double baseCenterAngleDeg = ChooseCenterAngle(ballCenter, screenSize, maxSpan, maxOuter);

        // 被点击的「工具」图标中心在菜单项内：上内边距 + 半个图标
        double iconOffsetY = ItemPadY + IconSize / 2 - primarySizes[0].Height / 2;

        Point[] basePrimaryCenters = LayoutAlongArc(primaryLengths, mid1, span1, baseCenterAngleDeg, default);
        double pivotBaseAngleDeg = Math.Atan2(basePrimaryCenters[0].Y + iconOffsetY, basePrimaryCenters[0].X) * 180 / Math.PI;

        // 让位转动角度：使「工具」图标落到一级菜单原来的中心射线上（默认就是朝左 180°）
        double rotateDeg = 0;
        if (hasSecondary)
        {
            rotateDeg = pivotBaseAngleDeg - baseCenterAngleDeg;
            while (rotateDeg > 180) rotateDeg -= 360;
            while (rotateDeg < -180) rotateDeg += 360;
        }

        double finalCenterAngleDeg = baseCenterAngleDeg - rotateDeg;
        Point[] primaryCenters = hasSecondary
            ? LayoutAlongArc(primaryLengths, mid1, span1, finalCenterAngleDeg, default)
            : basePrimaryCenters;

        var pivot = new Point(primaryCenters[0].X, primaryCenters[0].Y + iconOffsetY);
        double secondaryAngleDeg = Math.Atan2(pivot.Y, pivot.X) * 180 / Math.PI;
        Point[] secondaryCenters = hasSecondary
            ? LayoutAlongArc(secondaryLengths, mid2, span2, secondaryAngleDeg, default)
            : Array.Empty<Point>();

        // 外接矩形：包含转动前后的两个位置 + 二级菜单，保证动画过程不被画布裁掉
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, outer1, baseCenterAngleDeg - span1 / 2, baseCenterAngleDeg + span1 / 2);
        IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, inner1, baseCenterAngleDeg - span1 / 2, baseCenterAngleDeg + span1 / 2);
        for (int i = 0; i < primaryItems.Length; i++)
            IncludeItem(ref minX, ref minY, ref maxX, ref maxY, basePrimaryCenters[i], primarySizes[i]);

        if (hasSecondary)
        {
            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, outer1, finalCenterAngleDeg - span1 / 2, finalCenterAngleDeg + span1 / 2);
            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, inner1, finalCenterAngleDeg - span1 / 2, finalCenterAngleDeg + span1 / 2);
            for (int i = 0; i < primaryItems.Length; i++)
                IncludeItem(ref minX, ref minY, ref maxX, ref maxY, primaryCenters[i], primarySizes[i]);

            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, outer2, secondaryAngleDeg - span2 / 2, secondaryAngleDeg + span2 / 2);
            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, inner2, secondaryAngleDeg - span2 / 2, secondaryAngleDeg + span2 / 2);
            for (int i = 0; i < secondaryItems.Length; i++)
                IncludeItem(ref minX, ref minY, ref maxX, ref maxY, secondaryCenters[i], secondarySizes[i]);
        }

        minX -= CanvasPadding; minY -= CanvasPadding;
        maxX += CanvasPadding; maxY += CanvasPadding;

        double width = maxX - minX;
        double height = maxY - minY;

        var root = new Canvas { Width = width, Height = height };
        var primaryHost = new Canvas { Width = width, Height = height };
        var secondaryHost = new Canvas { Width = width, Height = height };

        Brush fill = ThemeService.GetBrush(ThemeService.Keys.MenuBackground);
        Brush stroke = ThemeService.GetBrush(ThemeService.Keys.MenuHover);

        // 二级在下、一级在上（互不重叠，顺序仅保证命中测试稳定）
        if (hasSecondary)
        {
            secondaryHost.Children.Add(CreateBar(inner2, outer2,
                secondaryAngleDeg - span2 / 2, secondaryAngleDeg + span2 / 2,
                EndCornerRadius, -minX, -minY, fill, stroke));
            PlaceItems(secondaryHost, secondaryItems, secondarySizes, secondaryCenters, minX, minY);
            secondaryHost.Visibility = Visibility.Collapsed;
        }
        root.Children.Add(secondaryHost);

        var primaryBar = CreateBar(inner1, outer1,
            baseCenterAngleDeg - span1 / 2, baseCenterAngleDeg + span1 / 2,
            EndCornerRadius, -minX, -minY, fill, stroke);
        primaryHost.Children.Add(primaryBar);
        PlaceItems(primaryHost, primaryItems, primarySizes, basePrimaryCenters, minX, minY);
        root.Children.Add(primaryHost);

        return new LayoutResult
        {
            Root = root,
            PrimaryHost = primaryHost,
            SecondaryHost = secondaryHost,
            PrimaryBar = primaryBar,
            PrimaryItems = primaryItems,
            SecondaryItems = secondaryItems,
            PrimarySizes = primarySizes,
            SecondarySizes = secondarySizes,
            PrimaryLengths = primaryLengths,
            SecondaryLengths = secondaryLengths,
            Inner1 = inner1,
            Outer1 = outer1,
            Mid1 = mid1,
            Inner2 = inner2,
            Outer2 = outer2,
            Mid2 = mid2,
            Span1 = span1,
            Span2 = span2,
            BaseCenterAngleDeg = baseCenterAngleDeg,
            FinalCenterAngleDeg = finalCenterAngleDeg,
            MinX = minX,
            MinY = minY,
            Width = width,
            Height = height,
            HasSecondary = hasSecondary,
            PivotCanvas = new Point(pivot.X - minX, pivot.Y - minY),
        };
    }

    /// <summary>按弧长（各项宽度之和）与中弧半径计算菜单张角；两端圆角需要的最小张角做兜底。</summary>
    private static double ComputeSpanDeg(double[] lengths, double midRadius, double outerRadius, double thickness, double cornerRadius)
    {
        double c = Math.Clamp(cornerRadius, 0.01, thickness / 2);
        double cornerDeg = Math.Asin(c / (outerRadius - c)) * 180 / Math.PI;
        double minDeg = Math.Max(MinSpanDeg, 2 * cornerDeg + 8);
        double spanDeg = lengths.Sum() / midRadius * 180 / Math.PI;
        return Math.Clamp(spanDeg, minDeg, MaxSpanDeg);
    }

    /// <summary>
    /// 屏幕 DIP 尺寸：主屏物理分辨率 ÷ DPI 缩放（与 WPF 窗口 Left/Top 的 DIP 坐标一致）。
    /// </summary>
    private static Size GetPrimaryScreenSizeDip(Visual? visual)
    {
        try
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen != null)
            {
                var bounds = screen.Bounds;
                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    double scaleX = 1;
                    double scaleY = 1;
                    if (visual != null)
                    {
                        DpiScale dpi = VisualTreeHelper.GetDpi(visual);
                        scaleX = dpi.DpiScaleX;
                        scaleY = dpi.DpiScaleY;
                    }
                    if (scaleX <= 0) scaleX = 1;
                    if (scaleY <= 0) scaleY = 1;
                    return new Size(bounds.Width / scaleX, bounds.Height / scaleY);
                }
            }
        }
        catch
        {
            // 获取失败时回退到 WPF 系统参数
        }

        return new Size(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    /// <summary>
    /// 选择展开方向：以屏幕竖向中分线为界，悬浮球在左半边时菜单向右展开（0°），
    /// 在右半边时向左展开（180°）。若因贴近屏幕上下边缘导致该方向放不下，
    /// 则在同一侧内依次尝试向上/向下倾斜的角度，始终保持朝屏幕中心一侧展开。
    /// </summary>
    private static double ChooseCenterAngle(Point ballCenter, Size screen, double spanDeg, double outerRadius)
    {
        double centerX = screen.Width / 2;
        bool onLeftHalf = ballCenter.X < centerX;
        double preferred = onLeftHalf ? 0 : 180;
        bool lowerHalf = ballCenter.Y > screen.Height / 2;

        // 优先正右/正左，其次按“朝屏幕上下空间更大的一侧倾斜”的顺序尝试同侧角度
        double[] upAngles = onLeftHalf
            ? new double[] { -30, -45, -60, -75, -90 }
            : new double[] { 210, 225, 240, 255, 270 };
        double[] downAngles = onLeftHalf
            ? new double[] { 30, 45, 60, 75, 90 }
            : new double[] { 150, 135, 120, 105, 90 };

        double[] candidates = lowerHalf
            ? new double[] { preferred }.Concat(upAngles).Concat(downAngles).ToArray()
            : new double[] { preferred }.Concat(downAngles).Concat(upAngles).ToArray();

        foreach (double candidate in candidates)
            if (Fits(candidate)) return candidate;

        return preferred;

        bool Fits(double centerAngleDeg)
        {
            double half = spanDeg / 2;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;

            for (int i = 0; i <= 48; i++)
            {
                double a = (centerAngleDeg - half + 2 * half * i / 48.0) * Math.PI / 180;
                double x = outerRadius * Math.Cos(a);
                double y = outerRadius * Math.Sin(a);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            return ballCenter.X + minX - FitMargin >= 0
                   && ballCenter.Y + minY - FitMargin >= 0
                   && ballCenter.X + maxX + FitMargin <= screen.Width
                   && ballCenter.Y + maxY + FitMargin <= screen.Height;
        }
    }

    /// <summary>
    /// 沿中弧排布菜单项：每项弧长 = 自身宽度 + 间距，张角富余/不足时均分拉伸或压缩间距。
    /// 返回每项的中心（相对悬浮球圆心）；列表顺序在视觉上从上到下，图标文字保持水平正立。
    /// </summary>
    private static Point[] LayoutAlongArc(
        double[] lengths,
        double midRadius,
        double spanDeg,
        double centerAngleDeg,
        Point origin)
    {
        int count = lengths.Length;
        if (count == 0) return Array.Empty<Point>();

        double availableArc = spanDeg * Math.PI / 180 * midRadius;
        double total = lengths.Sum();
        double gap = (availableArc - total) / count;

        double startAngleDeg = centerAngleDeg - spanDeg / 2;
        double endAngleDeg = centerAngleDeg + spanDeg / 2;

        // 起始端在下方则反过来从另一端算起，保证列表第一项在视觉上方
        bool reverse = Math.Sin(startAngleDeg * Math.PI / 180) > Math.Sin(endAngleDeg * Math.PI / 180);
        double baseAngleRad = (reverse ? endAngleDeg : startAngleDeg) * Math.PI / 180;
        double direction = reverse ? -1 : 1;

        var result = new Point[count];
        double cursor = gap > 0 ? gap / 2 : 0;

        for (int i = 0; i < count; i++)
        {
            double arcCenter = cursor + lengths[i] / 2;
            double angleRad = baseAngleRad + direction * arcCenter / midRadius;
            result[i] = new Point(origin.X + midRadius * Math.Cos(angleRad), origin.Y + midRadius * Math.Sin(angleRad));
            cursor += lengths[i] + gap;
        }

        return result;
    }

    private static void PlaceItems(
        Canvas canvas,
        Border[] items,
        Size[] sizes,
        Point[] centers,
        double offsetX,
        double offsetY)
    {
        for (int i = 0; i < items.Length; i++)
        {
            Canvas.SetLeft(items[i], centers[i].X - offsetX - sizes[i].Width / 2);
            Canvas.SetTop(items[i], centers[i].Y - offsetY - sizes[i].Height / 2);
            canvas.Children.Add(items[i]);
        }
    }

    private static void IncludeArc(ref double minX, ref double minY, ref double maxX, ref double maxY,
        Point center, double radius, double startDeg, double endDeg)
    {
        const int samples = 48;
        for (int i = 0; i <= samples; i++)
        {
            double a = (startDeg + (endDeg - startDeg) * i / samples) * Math.PI / 180;
            double x = center.X + radius * Math.Cos(a);
            double y = center.Y + radius * Math.Sin(a);
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }
    }

    private static void IncludeItem(ref double minX, ref double minY, ref double maxX, ref double maxY,
        Point center, Size size)
    {
        double halfWidth = size.Width / 2;
        double halfHeight = size.Height / 2;

        minX = Math.Min(minX, center.X - halfWidth);
        maxX = Math.Max(maxX, center.X + halfWidth);
        minY = Math.Min(minY, center.Y - halfHeight);
        maxY = Math.Max(maxY, center.Y + halfHeight);
    }

    /// <summary>创建一条弧带 Path（几何原点为圆心，通过平移放到画布对应位置）。</summary>
    private static Path CreateBar(
        double innerRadius,
        double outerRadius,
        double startAngleDeg,
        double endAngleDeg,
        double cornerRadius,
        double offsetX,
        double offsetY,
        Brush fill,
        Brush stroke)
    {
        return new Path
        {
            Data = ArcBarGeometry.Create(innerRadius, outerRadius, startAngleDeg, endAngleDeg, cornerRadius),
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = 1,
            IsHitTestVisible = false,
            RenderTransform = new TranslateTransform(offsetX, offsetY),
        };
    }

    /// <summary>创建「图标 + 文字」菜单项：纵向排列，悬停高亮，点击触发动作。</summary>
    private Border CreateItem(MenuItem model)
    {
        Brush foreground = ThemeService.GetBrush(ThemeService.Keys.MenuForeground);
        Brush hover = ThemeService.GetBrush(ThemeService.Keys.MenuHover);

        var icon = new Path
        {
            Data = ArcIcons.Get(model.IconKey),
            Fill = foreground,
            Width = IconSize,
            Height = IconSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };

        var label = new TextBlock
        {
            Text = model.Text,
            FontSize = LabelFontSize,
            FontFamily = new FontFamily("Microsoft YaHei"),
            Foreground = foreground,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        content.Children.Add(icon);
        content.Children.Add(label);

        var item = new Border
        {
            Child = content,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(ItemPadX, ItemPadY, ItemPadX, ItemPadY),
            Cursor = Cursors.Hand,
        };

        item.MouseEnter += (_, _) => item.Background = hover;
        item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
        item.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Activate(model);
        };

        return item;
    }

    private static Size MeasureItem(UIElement item)
    {
        item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return item.DesiredSize;
    }

    private void Activate(MenuItem model)
    {
        switch (model.Kind)
        {
            case ItemKind.ToolsGroup:
                if (_expanded) CollapseSecondary();
                else ExpandSecondary();
                break;

            case ItemKind.Tool:
            case ItemKind.Settings:
                BeginClose(() => _onLaunch(model.Text, model.Path));
                break;

            case ItemKind.Hide:
                BeginClose(_onHide);
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ThemeBootstrap.ThemeApplied -= OnThemeApplied;
        CloseImmediate();
        _popup.Child = null;
    }
}
