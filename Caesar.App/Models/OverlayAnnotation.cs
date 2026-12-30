namespace Caesar.App.Models;

public enum AnnotationShape
{
    Circle,
    Box,
    Arrow,
    ClickPulse,
    Label
}

public sealed record OverlayAnnotation
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public AnnotationShape Shape { get; init; } = AnnotationShape.Circle;

    /// <summary>Normalized 0..1000 horizontal coordinate (or start X for arrows).</summary>
    public double X { get; init; }

    /// <summary>Normalized 0..1000 vertical coordinate (or start Y for arrows).</summary>
    public double Y { get; init; }

    /// <summary>Normalized 0..1000 width (for Box/Circle radius) or target X (for Arrow).</summary>
    public double WidthOrEndX { get; init; } = 36;

    /// <summary>Normalized 0..1000 height (for Box) or target Y (for Arrow).</summary>
    public double HeightOrEndY { get; init; } = 36;

    public string Label { get; init; } = string.Empty;
    public string AccentHex { get; init; } = "#D97706";
    public DateTime ExpiresAtUtc { get; init; } = DateTime.UtcNow.AddSeconds(5);
}
