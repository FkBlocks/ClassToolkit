using System.Windows;
using System.Windows.Media;

namespace ClassToolkit.Controls;

/// <summary>
/// 菜单项的简约线性图标。统一在 24×24 视口内绘制，由 Path.Stretch 缩放到目标尺寸。
/// </summary>
public static class ArcIcons
{
    public const string Tool = "tool";
    public const string Gear = "gear";
    public const string Hide = "hide";
    public const string Person = "person";
    public const string Clock = "clock";
    public const string Volume = "volume";

    private static readonly Geometry GearGeometry = Parse(
        "M19.14,12.94c0.04,-0.3 0.06,-0.61 0.06,-0.94c0,-0.32 -0.02,-0.64 -0.07,-0.94l2.03,-1.58c0.18,-0.14 0.23,-0.41 0.12,-0.61l-1.92,-3.32c-0.12,-0.22 -0.37,-0.29 -0.59,-0.22l-2.39,0.96c-0.5,-0.38 -1.03,-0.7 -1.62,-0.94L14.4,2.81c-0.04,-0.24 -0.24,-0.41 -0.48,-0.41h-3.84c-0.24,0 -0.43,0.17 -0.47,0.41L9.25,5.35C8.66,5.59 8.12,5.92 7.63,6.29L5.24,5.33c-0.22,-0.08 -0.47,0 -0.59,0.22L2.74,8.87C2.62,9.08 2.66,9.34 2.86,9.48l2.03,1.58C4.84,11.36 4.8,11.69 4.8,12s0.02,0.64 0.07,0.94l-2.03,1.58c-0.18,0.14 -0.23,0.41 -0.12,0.61l1.92,3.32c0.12,0.22 0.37,0.29 0.59,0.22l2.39,-0.96c0.5,0.38 1.03,0.7 1.62,0.94l0.36,2.54c0.05,0.24 0.24,0.41 0.48,0.41h3.84c0.24,0 0.44,-0.17 0.47,-0.41l0.36,-2.54c0.59,-0.24 1.13,-0.56 1.62,-0.94l2.39,0.96c0.22,0.08 0.47,0 0.59,-0.22l1.92,-3.32c0.12,-0.22 0.07,-0.47 -0.12,-0.61L19.14,12.94zM12,15.6c-1.98,0 -3.6,-1.62 -3.6,-3.6s1.62,-3.6 3.6,-3.6s3.6,1.62 3.6,3.6S13.98,15.6 12,15.6z");

    private static readonly Geometry HideGeometry = Parse(
        "M12,7c2.76,0 5,2.24 5,5 0,0.65 -0.13,1.26 -0.36,1.83l2.92,2.92c1.51,-1.26 2.7,-2.89 3.43,-4.75 -1.73,-4.39 -6,-7.5 -10.99,-7.5 -1.4,0 -2.74,0.25 -3.98,0.7l2.16,2.16C10.74,7.13 11.35,7 12,7zM2,4.27l2.28,2.28 0.46,0.46C3.08,8.3 1.78,10.02 1,12c1.73,4.39 6,7.5 11,7.5 1.55,0 3.03,-0.3 4.38,-0.84l0.42,0.42L19.73,22 21,20.73 3.27,3 2,4.27zM7.53,9.8l1.55,1.55c-0.05,0.21 -0.08,0.43 -0.08,0.65 0,1.66 1.34,3 3,3 0.22,0 0.44,-0.03 0.65,-0.08l1.55,1.55c-0.67,0.33 -1.41,0.53 -2.2,0.53 -2.76,0 -5,-2.24 -5,-5 0,-0.79 0.2,-1.53 0.53,-2.2z");

    private static readonly Geometry PersonGeometry = Parse(
        "M12,12c2.21,0 4,-1.79 4,-4s-1.79,-4 -4,-4 -4,1.79 -4,4 1.79,4 4,4zM12,14c-2.67,0 -8,1.34 -8,4v2h16v-2c0,-2.66 -5.33,-4 -8,-4z");

    private static readonly Geometry ClockGeometry = Parse(
        "M11.99,2C6.47,2 2,6.48 2,12s4.47,10 9.99,10C17.52,22 22,17.52 22,12S17.52,2 11.99,2zM12,20c-4.42,0 -8,-3.58 -8,-8s3.58,-8 8,-8 8,3.58 8,8 -3.58,8 -8,8zM12.5,7H11v6l5.25,3.15 0.75,-1.23 -4.5,-2.67z");

    private static readonly Geometry VolumeGeometry = Parse(
        "M3,9v6h4l5,5V4L7,9H3zM16.5,12c0,-1.77 -1.02,-3.29 -2.5,-4.03v8.05c1.48,-0.73 2.5,-2.25 2.5,-4.02zM14,3.23v2.06c2.89,0.86 5,3.54 5,6.71s-2.11,5.85 -5,6.71v2.06c4.01,-0.91 7,-4.49 7,-8.77s-2.99,-7.86 -7,-8.77z");

    private static readonly Geometry ToolGeometry = CreateToolGeometry();

    public static Geometry Get(string key) => key switch
    {
        Gear => GearGeometry,
        Hide => HideGeometry,
        Person => PersonGeometry,
        Clock => ClockGeometry,
        Volume => VolumeGeometry,
        _ => ToolGeometry,
    };

    /// <summary>按工具名匹配图标：点名/计时/音量各有专属图标，其余回落为「工具」图标。</summary>
    public static string KeyForTool(string toolName)
    {
        if (toolName.Contains("点名") || toolName.Contains("随机")) return Person;
        if (toolName.Contains("计时") || toolName.Contains("秒")) return Clock;
        if (toolName.Contains("音量") || toolName.Contains("声音")) return Volume;
        if (toolName.Contains("设置")) return Gear;
        if (toolName.Contains("隐藏")) return Hide;
        return Tool;
    }

    private static Geometry Parse(string pathData)
    {
        Geometry geometry = StreamGeometry.Parse(pathData);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// 「工具」图标：四个圆角小方块排成 2×2，右上角方块绕自身中心旋转 45°。
    /// </summary>
    private static Geometry CreateToolGeometry()
    {
        const double side = 9;
        const double gap = 2;
        const double origin = 2;

        var group = new GeometryGroup { FillRule = FillRule.Nonzero };

        // 左上、左下、右下
        group.Children.Add(new RectangleGeometry(new Rect(origin, origin, side, side), 1.2, 1.2));
        group.Children.Add(new RectangleGeometry(new Rect(origin, origin + side + gap, side, side), 1.2, 1.2));
        group.Children.Add(new RectangleGeometry(new Rect(origin + side + gap, origin + side + gap, side, side), 1.2, 1.2));

        // 右上：绕自身中心旋转 45°
        double topRightX = origin + side + gap;
        var topRight = new RectangleGeometry(new Rect(topRightX, origin, side, side), 1.2, 1.2)
        {
            Transform = new RotateTransform(45, topRightX + side / 2, origin + side / 2),
        };
        group.Children.Add(topRight);

        group.Freeze();
        return group;
    }
}
