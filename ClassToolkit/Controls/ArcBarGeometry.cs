using System;
using System.Windows;
using System.Windows.Media;

namespace ClassToolkit.Controls;

/// <summary>
/// 「弯曲条带」几何：由内外两条同心圆弧与两端的圆角围成。
/// 圆角半径取条带厚度的一半时端头是半圆（即弯曲胶囊）；
/// 取较小值时端头是四角圆润的径向切面（圆角矩形）。
/// 坐标系原点即圆心，角度以 +X 轴为 0°、顺时针为正（屏幕坐标系 Y 轴向下）。
/// </summary>
public static class ArcBarGeometry
{
    /// <summary>
    /// 创建弯曲条带几何。
    /// </summary>
    /// <param name="innerRadius">内弧半径</param>
    /// <param name="outerRadius">外弧半径（必须大于内弧）</param>
    /// <param name="startAngleDeg">起始角（度）；几何从该端的端面开始</param>
    /// <param name="endAngleDeg">结束角（度，必须大于起始角）</param>
    /// <param name="cornerRadius">两端圆角半径；取 (outer-inner)/2 即胶囊端头</param>
    public static StreamGeometry Create(
        double innerRadius,
        double outerRadius,
        double startAngleDeg,
        double endAngleDeg,
        double cornerRadius)
    {
        if (outerRadius <= innerRadius)
            throw new ArgumentOutOfRangeException(nameof(outerRadius), "外弧半径必须大于内弧半径");
        if (endAngleDeg <= startAngleDeg)
            throw new ArgumentOutOfRangeException(nameof(endAngleDeg), "结束角必须大于起始角");

        double thickness = outerRadius - innerRadius;
        double c = Math.Clamp(cornerRadius, 0.01, thickness / 2);

        double a0 = startAngleDeg * Math.PI / 180.0;
        double a1 = endAngleDeg * Math.PI / 180.0;

        // 圆角同时与圆弧、端面直线相切时，切点相对端面方向的偏角
        double outerDelta = Math.Asin(c / (outerRadius - c));
        double innerDelta = Math.Asin(c / (innerRadius + c));

        // 端面直线（径向切面）的起止半径
        double cutOuter = (outerRadius - c) * Math.Cos(outerDelta);
        double cutInner = (innerRadius + c) * Math.Cos(innerDelta);

        Point Polar(double r, double a) => new(r * Math.Cos(a), r * Math.Sin(a));

        var geometry = new StreamGeometry();
        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(Polar(outerRadius, a0 + outerDelta), true, true);

            // 外弧（角度增大 = 顺时针）
            ctx.ArcTo(Polar(outerRadius, a1 - outerDelta), new Size(outerRadius, outerRadius), 0,
                false, SweepDirection.Clockwise, true, false);
            // 结束端外圆角
            ctx.ArcTo(Polar(cutOuter, a1), new Size(c, c), 0, false, SweepDirection.Clockwise, true, false);
            // 结束端端面直线
            ctx.LineTo(Polar(cutInner, a1), true, false);
            // 结束端内圆角
            ctx.ArcTo(Polar(innerRadius, a1 - innerDelta), new Size(c, c), 0, false, SweepDirection.Clockwise, true, false);
            // 内弧（角度减小 = 逆时针）
            ctx.ArcTo(Polar(innerRadius, a0 + innerDelta), new Size(innerRadius, innerRadius), 0,
                false, SweepDirection.Counterclockwise, true, false);
            // 起始端内圆角
            ctx.ArcTo(Polar(cutInner, a0), new Size(c, c), 0, false, SweepDirection.Clockwise, true, false);
            // 起始端端面直线
            ctx.LineTo(Polar(cutOuter, a0), true, false);
            // 起始端外圆角
            ctx.ArcTo(Polar(outerRadius, a0 + outerDelta), new Size(c, c), 0, false, SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        return geometry;
    }
}
