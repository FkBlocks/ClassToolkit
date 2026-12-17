using ClassToolkit.Core.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Diagnostics;
using System.Windows.Shapes;

namespace ClassToolkit.Controls;

/// <summary>工具入口：显示名 + 相对可执行文件的路径。</summary>
public readonly record struct ToolEntry(string Name, string Path);

/// <summary>
/// 圆弧菜单：围绕悬浮球展开的弯曲胶囊菜单。
/// 一级菜单（工具 / 设置 / 隐藏）贴着悬浮球；「工具」在二级菜单展开 tools.json 中的工具。
/// 一、二级菜单同心（内外弧平行），端头统一为圆角矩形轮廓；
/// 弧长随菜单项数量自适应。
/// </summary>
public sealed class ArcMenu : IDisposable
{
    // ── 布局常量（DIP）──
    private const double GapFromBall = 10;         // 悬浮球到一级菜单内弧的距离
    private const double BarThickness = 58;        // 菜单条带厚度（内外弧间距）
    private const double GapBetweenBars = 8;       // 一级与二级菜单之间的间隙
    private const double EndCornerRadius = 12;     // 菜单弧带端头圆角（一级、二级统一轮廓）
    private const double ItemArcPadding = 12;      // 每个菜单项沿弧方向额外占用的间距
    private const double FitMargin = 30;           // 选择展开方向时的额外安全距离
    private const double CanvasPadding = 6;        // 画面边界之外的留白（描边/抗锯齿）
    private const double MinSpanDeg = 30;          // 最小张角
    private const double MaxSpanDeg = 165;         // 最大张角（超过则压缩项间距）
    private const double LabelFontSize = 12;
    private const double IconSize = 16;            // 菜单项图标边长
    private const double ItemPadX = 4;             // 菜单项左右内边距
    private const double ItemPadY = 3;             // 菜单项上下内边距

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

    private readonly Popup _popup;
    private readonly Action<string, string> _onLaunch;
    private readonly Action _onHide;

    private Window? _ball;
    private IReadOnlyList<ToolEntry> _tools = Array.Empty<ToolEntry>();
    private bool _expanded;
    private bool _disposed;
    /// <summary>是否正在由代码主动关闭菜单，用于区分「主动关闭」与「点击外部自动关闭」。</summary>
    private bool _closingProgrammatically;
    /// <summary>最近一次被外部点击自动关闭的时刻（Environment.TickCount64），用于识别同一次点击。</summary>
    private long _autoClosedAt = long.MinValue;

    /// <param name="onLaunch">启动工具/设置：参数为（显示名，相对路径）</param>
    /// <param name="onHide">隐藏悬浮球到托盘</param>
    public ArcMenu(Action<string, string> onLaunch, Action onHide)
    {
        _onLaunch = onLaunch;
        _onHide = onHide;

        _popup = new Popup
        {
            AllowsTransparency = true,
            Placement = PlacementMode.Absolute,
            StaysOpen = false,
        };
        _popup.Closed += (_, _) =>
        {
            if (!_closingProgrammatically)
                _autoClosedAt = Environment.TickCount64;
            _ball = null;
            _expanded = false;
        };

        ThemeBootstrap.ThemeApplied += OnThemeApplied;
    }

    public bool IsOpen => _popup.IsOpen;

    /// <summary>在悬浮球旁展开菜单（每次展开都按最新工具列表和当前主题重建）。</summary>
    public void Show(Window ball, IReadOnlyList<ToolEntry> tools)
    {
        _ball = ball;
        _tools = tools;
        _expanded = false;
        _autoClosedAt = long.MinValue;

        Rebuild();
        _popup.IsOpen = true;
    }

    /// <summary>关闭菜单（外部点击关闭时 Popup 也会自行触发 Closed）。</summary>
    public void Close()
    {
        _closingProgrammatically = true;
        try
        {
            if (_popup.IsOpen) _popup.IsOpen = false;
        }
        finally
        {
            _closingProgrammatically = false;
        }

        _ball = null;
        _expanded = false;
    }

    /// <summary>
    /// 菜单是否刚刚被外部点击自动关闭，并消耗该标记。
    /// StaysOpen=false 的 Popup 会在本次鼠标按下时抢先关掉菜单，
    /// 悬浮球需要据此判断这次点击只是「关闭菜单」，而不是「切换打开菜单」。
    /// </summary>
    /// <param name="windowMs">仅认最近这么多毫秒内的自动关闭（同一次点击的按下与抬起间隔远小于此值）</param>
    public bool ConsumeAutoClosed(long windowMs)
    {
        bool fresh = _autoClosedAt != long.MinValue && Environment.TickCount64 - _autoClosedAt <= windowMs;
        _autoClosedAt = long.MinValue;
        return fresh;
    }

    private void OnThemeApplied()
    {
        if (_popup.IsOpen) Rebuild();
    }

    /// <summary>按当前悬浮球位置、工具列表与展开状态重建菜单内容并贴到悬浮球旁。</summary>
    private void Rebuild()
    {
        Window? ball = _ball;
        if (ball == null) return;

        var center = new Point(ball.Left + ball.ActualWidth / 2, ball.Top + ball.ActualHeight / 2);
        double ballRadius = Math.Min(ball.ActualWidth, ball.ActualHeight) / 2;
        var screen = new Size(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);

        Canvas surface = BuildSurface(center, screen, ballRadius, _tools, _expanded, out Point origin);

        // 画布只覆盖真正绘制到的区域（而不是以悬浮球为中心的方形），
        // 这样靠近屏幕边缘时 Popup 不会因为超出屏幕被系统强制挪位，导致菜单与球错位。
        _popup.Child = surface;
        _popup.Width = surface.Width;
        _popup.Height = surface.Height;
        _popup.HorizontalOffset = origin.X;
        _popup.VerticalOffset = origin.Y;
    }

    /// <summary>
    /// 生成菜单画面。坐标以 ballCenter 为圆心，画布裁剪到弧带 + 菜单项的实际外接矩形。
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
        // 一级菜单以悬浮球为圆心
        double inner1 = ballRadius + GapFromBall;
        double outer1 = inner1 + BarThickness;
        double mid1 = inner1 + BarThickness / 2;

        // 二级菜单与一级菜单同心（内外弧严格平行），半径比一级外弧大一个固定间隙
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

        bool showSecondary = expanded && secondaryModels.Length > 0;

        Border[] primaryItems = primaryModels
            .Select(m => CreateItem(m, active: m.Kind == ItemKind.ToolsGroup && expanded))
            .ToArray();
        Border[] secondaryItems = showSecondary
            ? secondaryModels.Select(m => CreateItem(m, active: false)).ToArray()
            : Array.Empty<Border>();

        Size[] primarySizes = primaryItems.Select(MeasureItem).ToArray();
        Size[] secondarySizes = showSecondary ? secondaryItems.Select(MeasureItem).ToArray() : Array.Empty<Size>();

        double[] primaryLengths = primarySizes.Select(s => s.Width + ItemArcPadding).ToArray();
        double[] secondaryLengths = secondarySizes.Select(s => s.Width + ItemArcPadding).ToArray();

        double span1 = ComputeSpanDeg(primaryLengths, mid1, outer1, BarThickness, EndCornerRadius);
        double span2 = showSecondary
            ? ComputeSpanDeg(secondaryLengths, mid2, outer2, BarThickness, EndCornerRadius)
            : 0;

        // 一级菜单的基准方向（未展开二级时）
        double maxSpan = Math.Max(span1, span2);
        double maxOuter = showSecondary ? outer2 : outer1;
        double baseCenterAngleDeg = ChooseCenterAngle(ballCenter, screenSize, maxSpan, maxOuter);

        // 被点击的「工具」图标中心（图标在菜单项内：上边距 + 半个图标）
        double iconOffsetY = ItemPadY + IconSize / 2 - primarySizes[0].Height / 2;

        Point[] basePrimaryCenters = LayoutAlongArc(primaryLengths, mid1, span1, baseCenterAngleDeg, default);
        double pivotBaseAngleDeg = Math.Atan2(basePrimaryCenters[0].Y + iconOffsetY, basePrimaryCenters[0].X) * 180 / Math.PI;

        // 二级菜单展开时，一级菜单逆时针转动让位：
        // 转过的角度正好让「工具」图标落到一级菜单原来的中心射线上（默认即朝左 180°）
        double rotateDeg = 0;
        if (showSecondary)
        {
            rotateDeg = pivotBaseAngleDeg - baseCenterAngleDeg;
            while (rotateDeg > 180) rotateDeg -= 360;
            while (rotateDeg < -180) rotateDeg += 360;
        }

        double centerAngleDeg = baseCenterAngleDeg - rotateDeg;
        Point[] primaryCenters = showSecondary
            ? LayoutAlongArc(primaryLengths, mid1, span1, centerAngleDeg, default)
            : basePrimaryCenters;

        var pivot = new Point(primaryCenters[0].X, primaryCenters[0].Y + iconOffsetY);

        // 二级菜单与一级同心（严格平行），弧段中心对准「工具」图标所在的射线：
        // 这样「悬浮球圆心 → 工具图标 → 二级菜单中点」在同一直线上
        double secondaryAngleDeg = Math.Atan2(pivot.Y, pivot.X) * 180 / Math.PI;
        Point[] secondaryCenters = showSecondary
            ? LayoutAlongArc(secondaryLengths, mid2, span2, secondaryAngleDeg, default)
            : Array.Empty<Point>();

        // 计算实际外接矩形（弧带取内/外弧采样点，菜单项取正立矩形四角）；
        // 展开时把转动前的基准位置也纳入，避免动画过程中内容被画布裁掉
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, outer1, baseCenterAngleDeg - span1 / 2, baseCenterAngleDeg + span1 / 2);
        IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, inner1, baseCenterAngleDeg - span1 / 2, baseCenterAngleDeg + span1 / 2);
        for (int i = 0; i < primaryItems.Length; i++)
            IncludeItem(ref minX, ref minY, ref maxX, ref maxY, basePrimaryCenters[i], primarySizes[i]);

        if (showSecondary)
        {
            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, outer1, centerAngleDeg - span1 / 2, centerAngleDeg + span1 / 2);
            IncludeArc(ref minX, ref minY, ref maxX, ref maxY, default, inner1, centerAngleDeg - span1 / 2, centerAngleDeg + span1 / 2);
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
        var origin = new Point(ballCenter.X + minX, ballCenter.Y + minY);
        screenOrigin = origin;

        var canvas = new Canvas { Width = width, Height = height };

        Brush fill = ThemeService.GetBrush(ThemeService.Keys.MenuBackground);
        Brush stroke = ThemeService.GetBrush(ThemeService.Keys.MenuHover);

        // 先画弧带，再放菜单项，保证项在条带之上
        Canvas? secondaryHost = null;
        if (showSecondary)
        {
            secondaryHost = new Canvas { Width = width, Height = height };
            secondaryHost.Children.Add(CreateBar(inner2, outer2,
                secondaryAngleDeg - span2 / 2, secondaryAngleDeg + span2 / 2,
                EndCornerRadius, -minX, -minY, fill, stroke));
            PlaceItems(secondaryHost, secondaryItems, secondarySizes, secondaryCenters, minX, minY);
            canvas.Children.Add(secondaryHost);
        }

        Path primaryBar = CreateBar(inner1, outer1,
            centerAngleDeg - span1 / 2, centerAngleDeg + span1 / 2,
            EndCornerRadius, -minX, -minY, fill, stroke);
        canvas.Children.Add(primaryBar);
        PlaceItems(canvas, primaryItems, primarySizes, primaryCenters, minX, minY);

        if (secondaryHost != null && animateUnfold)
        {
            // 二级菜单从「工具」图标中心由小到大「长出来」，同时一级菜单逆时针转动让位
            StartUnfoldAnimation(secondaryHost, new Point(pivot.X - minX, pivot.Y - minY));
            StartRotateAnimation(primaryBar, primaryItems, primarySizes, primaryLengths,
                inner1, outer1, mid1, span1, baseCenterAngleDeg, centerAngleDeg, minX, minY);
        }

        return canvas;
    }

    /// <summary>二级菜单的展开动画：以 origin（被点击的图标中心）为缩放中心，从缩小 + 透明放大到原状。</summary>
    private static void StartUnfoldAnimation(UIElement host, Point origin)
    {
        var scale = new ScaleTransform(1, 1, origin.X, origin.Y);
        host.RenderTransform = scale;
        host.RenderTransformOrigin = new Point(0, 0);

        var duration = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.15, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.15, 1, duration) { EasingFunction = ease });
        host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    /// <summary>
    /// 一级菜单转动动画：逐帧按新方向重排弧带与菜单项（图标文字始终水平正立），
    /// 用于二级菜单展开时一级逆时针转动让位。
    /// </summary>
    private static void StartRotateAnimation(
        Path primaryBar,
        Border[] items,
        Size[] sizes,
        double[] lengths,
        double innerRadius,
        double outerRadius,
        double midRadius,
        double spanDeg,
        double fromCenterDeg,
        double toCenterDeg,
        double offsetX,
        double offsetY)
    {
        const double durationMs = 220;
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };

        void Apply(double center)
        {
            primaryBar.Data = ArcBarGeometry.Create(innerRadius, outerRadius,
                center - spanDeg / 2, center + spanDeg / 2, EndCornerRadius);

            Point[] centers = LayoutAlongArc(lengths, midRadius, spanDeg, center, default);
            for (int i = 0; i < items.Length; i++)
            {
                Canvas.SetLeft(items[i], centers[i].X - offsetX - sizes[i].Width / 2);
                Canvas.SetTop(items[i], centers[i].Y - offsetY - sizes[i].Height / 2);
            }
        }

        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / durationMs);
            double eased = 1 - Math.Pow(1 - t, 3);
            Apply(fromCenterDeg + (toCenterDeg - fromCenterDeg) * eased);
            if (t >= 1) timer.Stop();
        };
        timer.Start();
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
    /// 选择展开方向：优先朝左（180°），其次朝右（0°）以及斜向，取第一个完整落在屏幕内的方向。
    /// </summary>
    private static double ChooseCenterAngle(Point ballCenter, Size screen, double spanDeg, double outerRadius)
    {
        double[] candidates = { 180, 0, 150, 210, 120, 240, 90, 270 };

        foreach (double candidate in candidates)
            if (Fits(candidate)) return candidate;

        return 180;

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
    /// 沿中弧计算各菜单项的中心位置（相对悬浮球圆心）：每项弧长 = 自身宽度 + 间距，
    /// 张角富余/不足时均分拉伸或压缩间距；列表顺序在视觉上从上到下，图标文字保持水平正立。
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

            // 只按弧线计算位置；图标与文字保持水平正立，不做随弧倾斜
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
            Border item = items[i];
            Canvas.SetLeft(item, centers[i].X - offsetX - sizes[i].Width / 2);
            Canvas.SetTop(item, centers[i].Y - offsetY - sizes[i].Height / 2);
            canvas.Children.Add(item);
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
    private Border CreateItem(MenuItem model, bool active)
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
            Background = active ? hover : Brushes.Transparent,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(ItemPadX, ItemPadY, ItemPadX, ItemPadY),
            Cursor = Cursors.Hand,
        };

        item.MouseEnter += (_, _) => item.Background = hover;
        item.MouseLeave += (_, _) => item.Background = active ? hover : Brushes.Transparent;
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
                if (_tools.Count == 0) return;
                _expanded = !_expanded;
                Rebuild();
                break;

            case ItemKind.Tool:
            case ItemKind.Settings:
                Close();
                _onLaunch(model.Text, model.Path);
                break;

            case ItemKind.Hide:
                Close();
                _onHide();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ThemeBootstrap.ThemeApplied -= OnThemeApplied;
        Close();
        _popup.Child = null;
    }
}
