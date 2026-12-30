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
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Caesar.App.UI;

/// <summary>
/// Fullscreen virtual-desktop click-through transparent ink overlay.
/// Uses Win32 WS_EX_TRANSPARENT + WS_EX_LAYERED + WDA_EXCLUDEFROMCAPTURE so clicks pass right through
/// and Gemini's screen capture never sees the overlay's own drawings.
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly List<OverlayAnnotation> _annotations = new();
    private readonly DispatcherTimer _timer;

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => PruneAndRender();
        _timer.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Api.MakeClickThroughOverlay(hwnd);
        SyncToVirtualScreen();
    }

    public void SyncToVirtualScreen()
    {
        // WPF SystemParameters use DIPs matching virtual desktop bounds automatically across DPI.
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
            SyncToVirtualScreen();
            _annotations.Add(annotation);
            if (_annotations.Count > 24)
                _annotations.RemoveAt(0);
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

    private void PruneAndRender()
    {
        var now = DateTime.UtcNow;
        int removed = _annotations.RemoveAll(a => a.ExpiresAtUtc <= now);
        if (removed > 0)
            Render();
    }

    private void Render()
    {
        InkCanvas.Children.Clear();
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (w <= 0 || h <= 0) return;

        foreach (var ann in _annotations)
        {
            var strokeBrush = BrushFromHex(ann.AccentHex, MediaColor.FromRgb(217, 119, 6));
            double px = Math.Clamp(ann.X / 1000.0, 0, 1) * w;
            double py = Math.Clamp(ann.Y / 1000.0, 0, 1) * h;

            switch (ann.Shape)
            {
                case AnnotationShape.ClickPulse:
                case AnnotationShape.Circle:
                {
                    double diameter = Math.Max(28, (ann.WidthOrEndX / 1000.0) * Math.Min(w, h) * 1.6);
                    var ring = new Ellipse
                    {
                        Width = diameter,
                        Height = diameter,
                        Stroke = strokeBrush,
                        StrokeThickness = ann.Shape == AnnotationShape.ClickPulse ? 2.5 : 3.0,
                        Fill = new SolidColorBrush(MediaColor.FromArgb(24, 217, 119, 6))
                    };
                    Canvas.SetLeft(ring, px - diameter / 2);
                    Canvas.SetTop(ring, py - diameter / 2);
                    InkCanvas.Children.Add(ring);

                    var dot = new Ellipse
                    {
                        Width = 8,
                        Height = 8,
                        Fill = strokeBrush
                    };
                    Canvas.SetLeft(dot, px - 4);
                    Canvas.SetTop(dot, py - 4);
                    InkCanvas.Children.Add(dot);

                    AddLabelPill(ann.Label, px + diameter / 2 + 8, py - 12, strokeBrush);
                    break;
                }

                case AnnotationShape.Box:
                {
                    double bw = Math.Max(36, (ann.WidthOrEndX / 1000.0) * w);
                    double bh = Math.Max(28, (ann.HeightOrEndY / 1000.0) * h);
                    var rect = new WpfRectangle
                    {
                        Width = bw,
                        Height = bh,
                        RadiusX = 6,
                        RadiusY = 6,
                        Stroke = strokeBrush,
                        StrokeThickness = 2.5,
                        Fill = new SolidColorBrush(MediaColor.FromArgb(20, 217, 119, 6))
                    };
                    Canvas.SetLeft(rect, px - bw / 2);
                    Canvas.SetTop(rect, py - bh / 2);
                    InkCanvas.Children.Add(rect);

                    AddLabelPill(ann.Label, px - bw / 2, py - bh / 2 - 28, strokeBrush);
                    break;
                }

                case AnnotationShape.Arrow:
                {
                    double ex = Math.Clamp(ann.WidthOrEndX / 1000.0, 0, 1) * w;
                    double ey = Math.Clamp(ann.HeightOrEndY / 1000.0, 0, 1) * h;

                    var line = new Line
                    {
                        X1 = px,
                        Y1 = py,
                        X2 = ex,
                        Y2 = ey,
                        Stroke = strokeBrush,
                        StrokeThickness = 2.5
                    };
                    InkCanvas.Children.Add(line);

                    var endDot = new Ellipse
                    {
                        Width = 10,
                        Height = 10,
                        Fill = strokeBrush
                    };
                    Canvas.SetLeft(endDot, ex - 5);
                    Canvas.SetTop(endDot, ey - 5);
                    InkCanvas.Children.Add(endDot);

                    AddLabelPill(ann.Label, (px + ex) / 2 + 8, (py + ey) / 2 - 12, strokeBrush);
                    break;
                }

                case AnnotationShape.Label:
                    AddLabelPill(ann.Label, px, py, strokeBrush);
                    break;
            }
        }
    }

    private void AddLabelPill(string text, double left, double top, MediaBrush borderBrush)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var badge = new Border
        {
            Background = new SolidColorBrush(MediaColor.FromArgb(235, 17, 17, 19)),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Child = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(244, 244, 245)),
                FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 12,
                FontWeight = FontWeights.Medium
            }
        };

        Canvas.SetLeft(badge, Math.Max(8, left));
        Canvas.SetTop(badge, Math.Max(8, top));
        InkCanvas.Children.Add(badge);
    }

    private static SolidColorBrush BrushFromHex(string hex, MediaColor fallback)
    {
        try
        {
            var obj = MediaColorConverter.ConvertFromString(hex);
            if (obj is MediaColor c) return new SolidColorBrush(c);
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
