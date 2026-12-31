namespace Caesar.App.Models;

public enum AnnotationShape
{
    Circle,
    Box,
    Arrow,
    Line,
    Arc,
    Polyline,
    StepBadge,
    Platter,
    ClickPulse,
    Label
}

public readonly record struct NormalizedPoint(double X, double Y);

public sealed record OverlayAnnotation
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public AnnotationShape Shape { get; init; } = AnnotationShape.Circle;

    /// <summary>Normalized 0..1000 horizontal coordinate (start X for Arrow/Line, center X for Circle/Box/Arc/StepBadge, anchor X for Platter/Label).</summary>
    public double X { get; init; }

    /// <summary>Normalized 0..1000 vertical coordinate (start Y for Arrow/Line, center Y for Circle/Box/Arc/StepBadge, anchor Y for Platter/Label).</summary>
    public double Y { get; init; }

    /// <summary>Normalized 0..1000 width/diameter (for Box/Circle/Arc) or target end X (for Arrow/Line/Platter connector).</summary>
    public double WidthOrEndX { get; init; } = 36;

    /// <summary>Normalized 0..1000 height (for Box/Arc) or target end Y (for Arrow/Line/Platter connector).</summary>
    public double HeightOrEndY { get; init; } = 36;

    /// <summary>Optional multi-point path (0..1000 coordinates) for Polyline / Marker ink strokes.</summary>
    public IReadOnlyList<NormalizedPoint>? Points { get; init; }

    /// <summary>Optional short header title (used by Platter info cards).</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Primary callout label or platter body text.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Optional step index (1..99) for StepBadge or numbered pointer arrows.</summary>
    public int? StepNumber { get; init; }

    /// <summary>Start angle in degrees for Arc (0 = 3 o'clock, -90 = 12 o'clock).</summary>
    public double StartAngleDeg { get; init; } = -90;

    /// <summary>Sweep angle in degrees for Arc.</summary>
    public double SweepAngleDeg { get; init; } = 260;

    /// <summary>Stroke thickness in DIPs.</summary>
    public double StrokeWidth { get; init; } = 3.0;

    /// <summary>If true on Arrow, renders a straight leader line instead of a subtle quadratic curve.</summary>
    public bool StraightArrow { get; init; }

    /// <summary>If true on Polyline, renders as a wide translucent highlighter stroke.</summary>
    public bool IsMarker { get; init; }

    /// <summary>If true, annotation persists until explicitly cleared or replaced.</summary>
    public bool KeepPersistent { get; init; }

    public string AccentHex { get; init; } = "#10B981";
    public DateTime ExpiresAtUtc { get; init; } = DateTime.UtcNow.AddSeconds(7);
}

/// <summary>
/// Pure Skydive-style geometry helpers for computing clean pointer-arrow tails,
/// subtle curved quadratic leader lines, and crisp arrowhead triangles.
/// </summary>
public static class OverlayGeometry
{
    /// <summary>
    /// Given a target coordinate in normalized [0..1000] space, computes a clean tail coordinate
    /// ~125..165 units away biased toward the interior of the screen so callout pills and arrows
    /// never clip off monitor edges or cover the target control.
    /// </summary>
    public static (double TailX, double TailY) ComputePointerTail(double targetX, double targetY)
    {
        double tx = Math.Clamp(targetX, 0, 1000);
        double ty = Math.Clamp(targetY, 0, 1000);

        // Bias tail inward toward the open center of the display.
        double dx = tx > 540 ? -135 : 135;
        double dy = ty > 480 ? -105 : 105;

        // If target is near horizontal center, favor slightly left-above or right-below cleanly.
        if (Math.Abs(tx - 500) < 90)
            dx = tx >= 500 ? -125 : 125;

        double tailX = Math.Clamp(tx + dx, 75, 925);
        double tailY = Math.Clamp(ty + dy, 75, 910);

        // Guarantee a minimum arrow length so arrowhead never collides with the tail pill.
        double dist = double.Hypot(tx - tailX, ty - tailY);
        if (dist < 75)
        {
            tailX = tx > 500 ? Math.Max(60, tx - 120) : Math.Min(940, tx + 120);
            tailY = ty > 500 ? Math.Max(60, ty - 95) : Math.Min(920, ty + 95);
        }

        return (tailX, tailY);
    }

    /// <summary>
    /// Computes a gentle quadratic Bezier control point for a natural hand-drawn Skydive arrow.
    /// </summary>
    public static (double CtrlX, double CtrlY) ComputeQuadraticControlPoint(
        double x1, double y1, double x2, double y2, bool straight = false)
    {
        double mx = (x1 + x2) * 0.5;
        double my = (y1 + y2) * 0.5;
        if (straight)
            return (mx, my);

        double dx = x2 - x1;
        double dy = y2 - y1;
        double len = double.Hypot(dx, dy);
        if (len < 24)
            return (mx, my);

        // Perpendicular unit vector with gentle ~12% bow (capped at 44 DIPs so long arrows stay crisp).
        double bow = Math.Min(44.0, len * 0.13);
        double nx = -dy / len;
        double ny = dx / len;
        // Prefer bowing slightly upward for readability.
        if (ny > 0)
        {
            nx = -nx;
            ny = -ny;
        }
        return (mx + nx * bow, my + ny * bow);
    }

    /// <summary>
    /// Computes the two base corners of a crisp 26-degree filled arrowhead pointing into (tipX, tipY)
    /// along the tangent from (fromX, fromY).
    /// </summary>
    public static ((double X, double Y) LeftWing, (double X, double Y) RightWing) ComputeArrowheadCorners(
        double fromX, double fromY, double tipX, double tipY, double headLength = 15.0)
    {
        double angle = Math.Atan2(tipY - fromY, tipX - fromX);
        const double spread = 0.44; // ~25 degrees each side
        double lx = tipX - headLength * Math.Cos(angle - spread);
        double ly = tipY - headLength * Math.Sin(angle - spread);
        double rx = tipX - headLength * Math.Cos(angle + spread);
        double ry = tipY - headLength * Math.Sin(angle + spread);
        return ((lx, ly), (rx, ry));
    }
}
