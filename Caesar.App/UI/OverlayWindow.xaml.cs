using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Caesar.App.Models;
using Caesar.App.Native;

using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfPoint = System.Windows.Point;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Caesar.App.UI;

/// <summary>
/// Fullscreen virtual-desktop click-through transparent Skydive ink &amp; live captions HUD.
/// Renders crisp vector leader arrows, lines, circles, boxes, arcs, polylines, step badges,
/// anchored info platters, and real-time on-screen AI captions without ever intercepting clicks.
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly List<OverlayAnnotation> _annotations = new();
    private readonly DispatcherTimer _timer;
    private readonly StringBuilder _captionBuffer = new();

    private IntPtr _hwnd = IntPtr.Zero;
    private DateTime _captionExpiresAtUtc = DateTime.MinValue;
    private bool _showCaptionsHud = true;
    private bool _enableScreenDrawings = true;
    private string _defaultAccentHex = "#10B981";
    private string _captionPosition = "Bottom";
    private bool _hideFromCapture = true;

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Api.MakeClickThroughOverlay(_hwnd);
        ApplyCaptureAffinity();
        SyncToVirtualScreen();
    }

    public void ApplySettings(AppSettings settings)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            _showCaptionsHud = settings.ShowCaptionsHud;
            _enableScreenDrawings = settings.EnableScreenDrawings;
            _defaultAccentHex = string.IsNullOrWhiteSpace(settings.OverlayAccentHex) ? "#10B981" : settings.OverlayAccentHex;
            _captionPosition = string.IsNullOrWhiteSpace(settings.CaptionPosition) ? "Bottom" : settings.CaptionPosition;
            _hideFromCapture = settings.HideFromScreenCapture;

            ApplyCaptureAffinity();
            ApplyCaptionPlatterLayout();

            if (!_showCaptionsHud)
                CaptionPlatter.Visibility = Visibility.Collapsed;
            if (!_enableScreenDrawings)
            {
                _annotations.Clear();
                InkCanvas.Children.Clear();
            }
        });
    }

    private void ApplyCaptureAffinity()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32Api.SetWindowDisplayAffinity(
            _hwnd,
            _hideFromCapture ? Win32Api.WDA_EXCLUDEFROMCAPTURE : Win32Api.WDA_NONE);
    }

    private void ApplyCaptionPlatterLayout()
    {
        bool top = _captionPosition.Equals("Top", StringComparison.OrdinalIgnoreCase);
        CaptionPlatter.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        CaptionPlatter.Margin = top ? new Thickness(24, 72, 24, 24) : new Thickness(24, 24, 24, 44);
        CaptionAccentDot.Fill = BrushFromHex(_defaultAccentHex, MediaColor.FromRgb(16, 185, 129));
    }

    public void SyncToVirtualScreen()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    public void AddAnnotation(OverlayAnnotation annotation)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_enableScreenDrawings) return;
            SyncToVirtualScreen();
            _annotations.Add(annotation);
            while (_annotations.Count > 28)
            {
                int idx = _annotations.FindIndex(a => !a.KeepPersistent);
                _annotations.RemoveAt(idx >= 0 ? idx : 0);
            }
            Render();
        });
    }

    public void ClearAnnotations()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            _annotations.Clear();
            InkCanvas.Children.Clear();
        });
    }

    public void ShowStreamingModelCaption(string chunk, bool isNewTurn, string? roleLabel = null)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_showCaptionsHud || string.IsNullOrWhiteSpace(chunk)) return;

            if (isNewTurn)
                _captionBuffer.Clear();

            AppendCaptionSmart(_captionBuffer, chunk);
            var text = _captionBuffer.ToString().Trim();
            if (text.Length > 420)
                text = "..." + text[^417..].TrimStart();

            CaptionRoleText.Text = string.IsNullOrWhiteSpace(roleLabel) ? "CAESAR" : roleLabel.ToUpperInvariant();
            CaptionAccentDot.Fill = BrushFromHex(_defaultAccentHex, MediaColor.FromRgb(16, 185, 129));
            CaptionBodyText.Text = text;
            CaptionPlatter.Visibility = Visibility.Visible;
            _captionExpiresAtUtc = DateTime.UtcNow.AddSeconds(11);
        });
    }

    public void ShowDirectCaption(string text, string roleLabel = "CAESAR", string? meta = null, double durationSeconds = 9.0)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_showCaptionsHud || string.IsNullOrWhiteSpace(text)) return;

            _captionBuffer.Clear();
            _captionBuffer.Append(text.Trim());
            CaptionRoleText.Text = roleLabel.ToUpperInvariant();
            if (meta is not null)
                CaptionMetaText.Text = meta;
            CaptionAccentDot.Fill = BrushFromHex(_defaultAccentHex, MediaColor.FromRgb(16, 185, 129));
            CaptionBodyText.Text = text.Trim();
            CaptionPlatter.Visibility = Visibility.Visible;
            _captionExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Clamp(durationSeconds, 2, 30));
        });
    }

    public void ShowUserEcho(string userSpeech)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_showCaptionsHud || string.IsNullOrWhiteSpace(userSpeech)) return;

            var trimmed = userSpeech.Trim();
            if (trimmed.Length > 90) trimmed = trimmed[..87] + "...";
            CaptionMetaText.Text = $"You: {trimmed}";
            if (CaptionPlatter.Visibility != Visibility.Visible)
            {
                CaptionRoleText.Text = "LISTENING";
                CaptionBodyText.Text = trimmed;
                CaptionPlatter.Visibility = Visibility.Visible;
            }
            _captionExpiresAtUtc = DateTime.UtcNow.AddSeconds(9);
        });
    }

    public void ClearCaption()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            _captionBuffer.Clear();
            CaptionBodyText.Text = string.Empty;
            CaptionMetaText.Text = string.Empty;
            CaptionPlatter.Visibility = Visibility.Collapsed;
            _captionExpiresAtUtc = DateTime.MinValue;
        });
    }

    public void ClearAll()
    {
        ClearAnnotations();
        ClearCaption();
    }

    private static void AppendCaptionSmart(StringBuilder sb, string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        if (sb.Length == 0)
        {
            sb.Append(chunk.TrimStart());
            return;
        }
        char last = sb[^1];
        char first = chunk[0];
        bool needsSpace = !char.IsWhiteSpace(last)
                          && !char.IsWhiteSpace(first)
                          && first is not ('.' or ',' or '!' or '?' or ':' or ';' or '\'' or ')' or ']');
        if (needsSpace && last is '.' or '!' or '?' or ',' or ':' or ';')
            sb.Append(' ');
        sb.Append(chunk);
    }

    private void OnTick()
    {
        var now = DateTime.UtcNow;
        int removed = _annotations.RemoveAll(a => !a.KeepPersistent && a.ExpiresAtUtc <= now);
        if (removed > 0)
            Render();

        if (CaptionPlatter.Visibility == Visibility.Visible && _captionExpiresAtUtc <= now)
        {
            CaptionPlatter.Visibility = Visibility.Collapsed;
            _captionBuffer.Clear();
        }
    }

    private void Render()
    {
        InkCanvas.Children.Clear();
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (w <= 0 || h <= 0) return;

        var haloBrush = new SolidColorBrush(MediaColor.FromArgb(145, 9, 9, 11));
        var fallbackColor = ColorFromHex(_defaultAccentHex, MediaColor.FromRgb(16, 185, 129));

        foreach (var ann in _annotations)
        {
            var accentColor = ColorFromHex(ann.AccentHex, fallbackColor);
            var strokeBrush = new SolidColorBrush(accentColor);
            var subtleFill = new SolidColorBrush(MediaColor.FromArgb(22, accentColor.R, accentColor.G, accentColor.B));
            double strokeW = Math.Clamp(ann.StrokeWidth, 1.5, 18.0);

            double px = NormX(ann.X, w);
            double py = NormY(ann.Y, h);

            switch (ann.Shape)
            {
                case AnnotationShape.ClickPulse:
                case AnnotationShape.Circle:
                {
                    double diameter = Math.Max(30, (ann.WidthOrEndX / 1000.0) * Math.Min(w, h) * 1.45);
                    double thickness = ann.Shape == AnnotationShape.ClickPulse ? 2.5 : strokeW;

                    // Crisp dark halo for visibility on white and dark apps alike (zero blur!)
                    AddEllipse(px, py, diameter, haloBrush, thickness + 2.5, null);
                    AddEllipse(px, py, diameter, strokeBrush, thickness, subtleFill);
                    AddEllipse(px, py, 7, haloBrush, 0, strokeBrush);

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        double lx = px + diameter / 2 + 10;
                        double ly = py - 14;
                        if (lx + 200 > w) lx = Math.Max(12, px - diameter / 2 - 170);
                        AddCalloutPill(ann.Label, ann.StepNumber, lx, ly, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.Box:
                {
                    double bw = Math.Max(38, (ann.WidthOrEndX / 1000.0) * w);
                    double bh = Math.Max(28, (ann.HeightOrEndY / 1000.0) * h);
                    double left = Math.Clamp(px - bw / 2, 4, Math.Max(4, w - bw - 4));
                    double top = Math.Clamp(py - bh / 2, 4, Math.Max(4, h - bh - 4));

                    AddRoundedBox(left, top, bw, bh, haloBrush, strokeW + 2.5, null);
                    AddRoundedBox(left, top, bw, bh, strokeBrush, strokeW, subtleFill);

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        double ly = top >= 38 ? top - 34 : top + bh + 8;
                        AddCalloutPill(ann.Label, ann.StepNumber, left, ly, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.Arrow:
                {
                    double ex = NormX(ann.WidthOrEndX, w);
                    double ey = NormY(ann.HeightOrEndY, h);
                    var (cx, cy) = OverlayGeometry.ComputeQuadraticControlPoint(px, py, ex, ey, ann.StraightArrow);

                    // Target landing ring at tip so exact button/control is unmistakable
                    AddEllipse(ex, ey, 22, haloBrush, 3.5, null);
                    AddEllipse(ex, ey, 22, strokeBrush, 2.0, subtleFill);

                    // Curved or straight leader stroke with dark contrast halo underneath
                    var geo = BuildQuadCurveGeometry(px, py, cx, cy, ex, ey);
                    InkCanvas.Children.Add(new Path
                    {
                        Data = geo,
                        Stroke = haloBrush,
                        StrokeThickness = strokeW + 2.8,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                    InkCanvas.Children.Add(new Path
                    {
                        Data = geo,
                        Stroke = strokeBrush,
                        StrokeThickness = strokeW,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });

                    // Crisp filled directional arrowhead
                    double headLen = 13.0 + strokeW * 1.4;
                    var (lw, rw) = OverlayGeometry.ComputeArrowheadCorners(cx, cy, ex, ey, headLen);
                    var headFig = new PathFigure { StartPoint = new WpfPoint(ex, ey), IsClosed = true, IsFilled = true };
                    headFig.Segments.Add(new LineSegment(new WpfPoint(lw.X, lw.Y), true));
                    headFig.Segments.Add(new LineSegment(new WpfPoint(rw.X, rw.Y), true));
                    var headGeo = new PathGeometry(new[] { headFig });

                    InkCanvas.Children.Add(new Path
                    {
                        Data = headGeo,
                        Fill = strokeBrush,
                        Stroke = haloBrush,
                        StrokeThickness = 1.5,
                        StrokeLineJoin = PenLineJoin.Round
                    });

                    // Callout pill anchored cleanly at the tail (away from target)
                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        double ly = py <= ey ? py - 34 : py + 10;
                        AddCalloutPill(ann.Label, ann.StepNumber, px - 48, ly, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.Line:
                {
                    double ex = NormX(ann.WidthOrEndX, w);
                    double ey = NormY(ann.HeightOrEndY, h);

                    InkCanvas.Children.Add(new Line
                    {
                        X1 = px, Y1 = py, X2 = ex, Y2 = ey,
                        Stroke = haloBrush,
                        StrokeThickness = strokeW + 2.5,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                    InkCanvas.Children.Add(new Line
                    {
                        X1 = px, Y1 = py, X2 = ex, Y2 = ey,
                        Stroke = strokeBrush,
                        StrokeThickness = strokeW,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                    AddEllipse(ex, ey, 10, haloBrush, 1.5, strokeBrush);

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        double ly = py <= ey ? py - 32 : py + 8;
                        AddCalloutPill(ann.Label, ann.StepNumber, px - 40, ly, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.Arc:
                {
                    double rx = Math.Max(22, (ann.WidthOrEndX / 1000.0) * Math.Min(w, h) * 0.75);
                    double ry = Math.Max(22, (ann.HeightOrEndY / 1000.0) * Math.Min(w, h) * 0.75);
                    double startRad = ann.StartAngleDeg * Math.PI / 180.0;
                    double sweep = Math.Clamp(ann.SweepAngleDeg, 15, 350);
                    double endRad = (ann.StartAngleDeg + sweep) * Math.PI / 180.0;

                    var startPt = new WpfPoint(px + rx * Math.Cos(startRad), py + ry * Math.Sin(startRad));
                    var endPt = new WpfPoint(px + rx * Math.Cos(endRad), py + ry * Math.Sin(endRad));

                    var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
                    fig.Segments.Add(new ArcSegment(
                        endPt,
                        new System.Windows.Size(rx, ry),
                        0,
                        sweep > 180,
                        SweepDirection.Clockwise,
                        true));
                    var arcGeo = new PathGeometry(new[] { fig });

                    InkCanvas.Children.Add(new Path
                    {
                        Data = arcGeo, Stroke = haloBrush, StrokeThickness = strokeW + 2.5,
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                    });
                    InkCanvas.Children.Add(new Path
                    {
                        Data = arcGeo, Stroke = strokeBrush, StrokeThickness = strokeW,
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                    });

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                        AddCalloutPill(ann.Label, ann.StepNumber, px + rx + 10, py - 14, strokeBrush, w, h);
                    break;
                }

                case AnnotationShape.Polyline:
                {
                    if (ann.Points is null || ann.Points.Count < 2) break;

                    var fig = new PathFigure
                    {
                        StartPoint = new WpfPoint(NormX(ann.Points[0].X, w), NormY(ann.Points[0].Y, h)),
                        IsClosed = false
                    };
                    var seg = new PolyLineSegment();
                    for (int i = 1; i < ann.Points.Count; i++)
                        seg.Points.Add(new WpfPoint(NormX(ann.Points[i].X, w), NormY(ann.Points[i].Y, h)));
                    fig.Segments.Add(seg);
                    var polyGeo = new PathGeometry(new[] { fig });

                    if (ann.IsMarker)
                    {
                        InkCanvas.Children.Add(new Path
                        {
                            Data = polyGeo,
                            Stroke = new SolidColorBrush(MediaColor.FromArgb(95, accentColor.R, accentColor.G, accentColor.B)),
                            StrokeThickness = Math.Max(14, strokeW * 4),
                            StrokeStartLineCap = PenLineCap.Round,
                            StrokeEndLineCap = PenLineCap.Round,
                            StrokeLineJoin = PenLineJoin.Round
                        });
                    }
                    else
                    {
                        InkCanvas.Children.Add(new Path
                        {
                            Data = polyGeo, Stroke = haloBrush, StrokeThickness = strokeW + 2.5,
                            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                            StrokeLineJoin = PenLineJoin.Round
                        });
                        InkCanvas.Children.Add(new Path
                        {
                            Data = polyGeo, Stroke = strokeBrush, StrokeThickness = strokeW,
                            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                            StrokeLineJoin = PenLineJoin.Round
                        });
                    }

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        var p0 = ann.Points[0];
                        AddCalloutPill(ann.Label, ann.StepNumber, NormX(p0.X, w), NormY(p0.Y, h) - 34, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.StepBadge:
                {
                    int num = ann.StepNumber ?? 1;
                    const double badgeD = 28;
                    var badge = new Border
                    {
                        Width = badgeD,
                        Height = badgeD,
                        CornerRadius = new CornerRadius(badgeD / 2),
                        Background = strokeBrush,
                        BorderBrush = new SolidColorBrush(MediaColor.FromRgb(9, 9, 11)),
                        BorderThickness = new Thickness(2),
                        Child = new TextBlock
                        {
                            Text = num.ToString(),
                            Foreground = new SolidColorBrush(MediaColor.FromRgb(9, 9, 11)),
                            FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
                            FontSize = 12,
                            FontWeight = FontWeights.Bold,
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    Canvas.SetLeft(badge, Math.Clamp(px - badgeD / 2, 4, Math.Max(4, w - badgeD - 4)));
                    Canvas.SetTop(badge, Math.Clamp(py - badgeD / 2, 4, Math.Max(4, h - badgeD - 4)));
                    InkCanvas.Children.Add(badge);

                    if (!string.IsNullOrWhiteSpace(ann.Label))
                    {
                        double lx = px + badgeD / 2 + 8;
                        if (lx + 180 > w) lx = Math.Max(12, px - badgeD / 2 - 170);
                        AddCalloutPill(ann.Label, null, lx, py - 14, strokeBrush, w, h);
                    }
                    break;
                }

                case AnnotationShape.Platter:
                {
                    // Optional leader line to target element at (WidthOrEndX, HeightOrEndY)
                    bool hasTarget = ann.WidthOrEndX > 0 || ann.HeightOrEndY > 0;
                    double tx = NormX(ann.WidthOrEndX, w);
                    double ty = NormY(ann.HeightOrEndY, h);

                    double cardLeft = Math.Clamp(px, 16, Math.Max(16, w - 310));
                    double cardTop = Math.Clamp(py, 16, Math.Max(16, h - 130));

                    if (hasTarget && double.Hypot(tx - cardLeft, ty - cardTop) > 20)
                    {
                        double anchorX = cardLeft + 130;
                        double anchorY = cardTop + 28;
                        var (cx, cy) = OverlayGeometry.ComputeQuadraticControlPoint(anchorX, anchorY, tx, ty, false);
                        var geo = BuildQuadCurveGeometry(anchorX, anchorY, cx, cy, tx, ty);
                        InkCanvas.Children.Add(new Path { Data = geo, Stroke = haloBrush, StrokeThickness = 4.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                        InkCanvas.Children.Add(new Path { Data = geo, Stroke = strokeBrush, StrokeThickness = 2.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                        AddEllipse(tx, ty, 12, haloBrush, 1.5, strokeBrush);
                    }

                    AddPlatterCard(ann.Title, ann.Label, cardLeft, cardTop, strokeBrush);
                    break;
                }

                case AnnotationShape.Label:
                    AddCalloutPill(ann.Label, ann.StepNumber, px, py, strokeBrush, w, h);
                    break;
            }
        }
    }

    private void AddEllipse(double cx, double cy, double diameter, MediaBrush? stroke, double strokeThickness, MediaBrush? fill)
    {
        var el = new Ellipse
        {
            Width = diameter,
            Height = diameter,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            Fill = fill ?? System.Windows.Media.Brushes.Transparent
        };
        Canvas.SetLeft(el, cx - diameter / 2);
        Canvas.SetTop(el, cy - diameter / 2);
        InkCanvas.Children.Add(el);
    }

    private void AddRoundedBox(double left, double top, double bw, double bh, MediaBrush stroke, double strokeThickness, MediaBrush? fill)
    {
        var rect = new WpfRectangle
        {
            Width = bw,
            Height = bh,
            RadiusX = 8,
            RadiusY = 8,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            Fill = fill ?? System.Windows.Media.Brushes.Transparent
        };
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        InkCanvas.Children.Add(rect);
    }

    private static PathGeometry BuildQuadCurveGeometry(double x1, double y1, double cx, double cy, double x2, double y2)
    {
        var fig = new PathFigure { StartPoint = new WpfPoint(x1, y1), IsClosed = false };
        fig.Segments.Add(new QuadraticBezierSegment(new WpfPoint(cx, cy), new WpfPoint(x2, y2), true));
        return new PathGeometry(new[] { fig });
    }

    private void AddCalloutPill(string text, int? stepNum, double left, double top, MediaBrush accentBrush, double canvasW, double canvasH)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        if (stepNum.HasValue)
        {
            row.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = accentBrush,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = stepNum.Value.ToString(),
                    Foreground = new SolidColorBrush(MediaColor.FromRgb(9, 9, 11)),
                    FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                }
            });
        }
        else
        {
            row.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = accentBrush,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250)),
            FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var badge = new Border
        {
            Background = new SolidColorBrush(MediaColor.FromArgb(242, 9, 9, 11)),
            BorderBrush = new SolidColorBrush(MediaColor.FromRgb(39, 39, 42)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5, 10, 5),
            Child = row
        };

        Canvas.SetLeft(badge, Math.Clamp(left, 12, Math.Max(12, canvasW - 220)));
        Canvas.SetTop(badge, Math.Clamp(top, 12, Math.Max(12, canvasH - 44)));
        InkCanvas.Children.Add(badge);
    }

    private void AddPlatterCard(string title, string body, double left, double top, MediaBrush accentBrush)
    {
        var stack = new StackPanel();
        var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        header.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = accentBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "CAESAR" : title,
            Foreground = new SolidColorBrush(MediaColor.FromRgb(161, 161, 170)),
            FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold
        });
        stack.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(body))
        {
            stack.Children.Add(new TextBlock
            {
                Text = body,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250)),
                FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 13,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 264
            });
        }

        var card = new Border
        {
            Background = new SolidColorBrush(MediaColor.FromArgb(242, 9, 9, 11)),
            BorderBrush = new SolidColorBrush(MediaColor.FromRgb(39, 39, 42)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Child = stack
        };

        Canvas.SetLeft(card, left);
        Canvas.SetTop(card, top);
        InkCanvas.Children.Add(card);
    }

    private static double NormX(double norm, double width) => Math.Clamp(norm / 1000.0, 0, 1) * width;
    private static double NormY(double norm, double height) => Math.Clamp(norm / 1000.0, 0, 1) * height;

    private static MediaColor ColorFromHex(string? hex, MediaColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            var obj = MediaColorConverter.ConvertFromString(hex);
            if (obj is MediaColor c) return c;
        }
        catch { }
        return fallback;
    }

    private static SolidColorBrush BrushFromHex(string? hex, MediaColor fallback) =>
        new(ColorFromHex(hex, fallback));

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
