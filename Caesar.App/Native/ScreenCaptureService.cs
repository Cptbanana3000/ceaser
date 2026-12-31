using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Caesar.App.Models;

namespace Caesar.App.Native;

public sealed record PlannerObservationFrames(
    byte[] FullDesktopJpeg,
    byte[]? CroppedGridJpeg,
    byte[] RegionLuma,
    Win32Api.RECT VirtualBounds,
    DateTime CapturedAtUtc);

public sealed record CapturedFrame(
    byte[] JpegBytes,
    int Width,
    int Height,
    Win32Api.RECT VirtualBounds,
    double DiffRatio,
    bool IsKeyframe,
    DateTime CapturedAtUtc);

/// <summary>
/// Fast DPI-aware Windows screen capture with change-gating pixel diffing
/// (inspired by Caesar's change-gated pipeline) and optional normalized coordinate grid overlay
/// for high-precision grounding.
/// </summary>
public sealed class ScreenCaptureService
{
    private const int ThumbWidth = 160;
    private const int ThumbHeight = 90;

    private byte[]? _previousLuma;
    private DateTime _lastKeyframeUtc = DateTime.MinValue;
    private CapturedFrame? _latestGridFrame;
    private readonly object _lock = new();

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public CapturedFrame CaptureDesktop(
        int maxWidth = 1280,
        int jpegQuality = 72,
        double diffThreshold = 0.008,
        int forcedKeyframeIntervalSeconds = 6,
        bool forceKeyframe = false,
        bool drawCoordinateGrid = false,
        bool drawEdgeRuler = false)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        using var fullBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(fullBmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
        }

        // Compute fast change-gating luma diff against previous frame.
        var currentLuma = ComputeThumbnailLuma(fullBmp);
        double diffRatio;
        bool isKeyframe;

        lock (_lock)
        {
            if (_previousLuma is null)
            {
                diffRatio = 1.0;
                isKeyframe = true;
            }
            else
            {
                diffRatio = ComputeLumaDiffRatio(_previousLuma, currentLuma);
                var elapsed = (DateTime.UtcNow - _lastKeyframeUtc).TotalSeconds;
                isKeyframe = forceKeyframe || diffRatio >= diffThreshold || elapsed >= forcedKeyframeIntervalSeconds;
            }

            if (isKeyframe)
            {
                _previousLuma = currentLuma;
                _lastKeyframeUtc = DateTime.UtcNow;
            }
        }

        // Scale down cleanly preserving aspect ratio.
        int targetW = bounds.Width;
        int targetH = bounds.Height;
        if (maxWidth > 0 && targetW > maxWidth)
        {
            double scale = (double)maxWidth / targetW;
            targetW = maxWidth;
            targetH = Math.Max(1, (int)Math.Round(targetH * scale));
        }

        using var scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.SmoothingMode = SmoothingMode.HighSpeed;
            g.DrawImage(fullBmp, 0, 0, targetW, targetH);

            if (drawCoordinateGrid)
            {
                DrawNormalizedGrid(g, targetW, targetH);
            }
            else if (drawEdgeRuler)
            {
                DrawSubtleEdgeRuler(g, targetW, targetH);
            }
        }

        var jpeg = EncodeJpeg(scaled, jpegQuality);
        var frame = new CapturedFrame(jpeg, targetW, targetH, bounds, diffRatio, isKeyframe, DateTime.UtcNow);
        if (drawCoordinateGrid)
        {
            lock (_lock) { _latestGridFrame = frame; }
        }
        return frame;
    }

    public CapturedFrame CaptureOrReuseGridFrame(int maxWidth = 1152, int jpegQuality = 78, int maxReuseAgeMs = 220)
    {
        lock (_lock)
        {
            if (_latestGridFrame is not null
                && (DateTime.UtcNow - _latestGridFrame.CapturedAtUtc).TotalMilliseconds <= maxReuseAgeMs)
            {
                return _latestGridFrame;
            }
        }
        return CaptureDesktop(maxWidth: maxWidth, jpegQuality: jpegQuality, forceKeyframe: true, drawCoordinateGrid: true);
    }

    /// <summary>
    /// Fast local 64x64 luma capture of either a specific normalized ROI (e.g. chessboard or active canvas)
    /// or the full screen. Enables 0ms-API 200ms change watching and before/after post-action verification!
    /// </summary>
    public byte[] CaptureRegionLuma(NormalizedRect? roi = null)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        var srcRect = ResolvePixelRect(bounds, roi);
        using var bmp = new Bitmap(srcRect.Width, srcRect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(srcRect.Left, srcRect.Top, 0, 0, new Size(srcRect.Width, srcRect.Height), CopyPixelOperation.SourceCopy);
        }
        return ComputeSizedLuma(bmp, 64, 64);
    }

    /// <summary>
    /// Captures a high-clarity full-screen grid frame PLUS (when a grid, inspectRoi, or watchRoi is active)
    /// a razor-sharp native-resolution magnified crop of that region.
    /// - When a grid is calibrated: overlays crisp cell borders & labels (e.g. a1..h8).
    /// - When inspecting a dense UI panel (FL Studio Channel Rack/Mixer/Piano Roll, Blender Properties/Nodes):
    ///   overlays a fine global-coordinate (0..1000) sub-ruler so System 2 can read exact click coordinates to ~1px!
    /// </summary>
    public PlannerObservationFrames CapturePlannerObservation(
        LearnedGridCalibration? activeGrid = null,
        NormalizedRect? watchRoi = null,
        NormalizedRect? inspectRoi = null,
        int fullMaxWidth = 1280,
        int roiMaxDim = 960,
        int jpegQuality = 80)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        using var fullBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(fullBmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
        }

        bool usingInspectMagnifier = inspectRoi is { IsValid: true };
        var effectiveRoi = usingInspectMagnifier
            ? inspectRoi!.Clamp()
            : (activeGrid?.Bounds is { IsValid: true } gb
                ? gb
                : (watchRoi is { IsValid: true } wr ? wr.Clamp() : null));

        byte[] regionLuma;
        byte[]? croppedJpeg = null;

        if (effectiveRoi is not null)
        {
            var pxRect = ResolvePixelRect(bounds, effectiveRoi);
            var localCrop = new Rectangle(
                Math.Clamp(pxRect.Left - bounds.Left, 0, Math.Max(0, fullBmp.Width - 1)),
                Math.Clamp(pxRect.Top - bounds.Top, 0, Math.Max(0, fullBmp.Height - 1)),
                Math.Clamp(pxRect.Width, 1, fullBmp.Width),
                Math.Clamp(pxRect.Height, 1, fullBmp.Height));
            if (localCrop.Right > fullBmp.Width) localCrop.Width = fullBmp.Width - localCrop.Left;
            if (localCrop.Bottom > fullBmp.Height) localCrop.Height = fullBmp.Height - localCrop.Top;

            using var roiRaw = fullBmp.Clone(localCrop, PixelFormat.Format24bppRgb);
            regionLuma = ComputeSizedLuma(roiRaw, 64, 64);

            // Render native-res (up to roiMaxDim, with gentle 1.4x magnify for tiny UI panels) cropped view!
            double maxScale = usingInspectMagnifier ? 1.45 : 1.0;
            double scale = Math.Min(maxScale, (double)roiMaxDim / Math.Max(1, Math.Max(roiRaw.Width, roiRaw.Height)));
            int outW = Math.Max(64, (int)Math.Round(roiRaw.Width * scale));
            int outH = Math.Max(64, (int)Math.Round(roiRaw.Height * scale));

            using var roiOut = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
            using (var rg = Graphics.FromImage(roiOut))
            {
                rg.CompositingQuality = CompositingQuality.HighQuality;
                rg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                rg.DrawImage(roiRaw, 0, 0, outW, outH);

                if (usingInspectMagnifier)
                {
                    DrawGlobalCoordinateRulerOnCrop(rg, outW, outH, effectiveRoi);
                }
                else if (activeGrid is not null && activeGrid.Bounds.IsValid)
                {
                    DrawCalibratedGridOverlay(rg, outW, outH, activeGrid);
                }
                else
                {
                    DrawGlobalCoordinateRulerOnCrop(rg, outW, outH, effectiveRoi);
                }
            }
            croppedJpeg = EncodeJpeg(roiOut, Math.Max(jpegQuality, 85));
        }
        else
        {
            regionLuma = ComputeSizedLuma(fullBmp, 64, 64);
        }

        // Render full desktop with crisp 0..1000 coordinate grid (plus calibrated grid / magnifier outline if present).
        int targetW = bounds.Width;
        int targetH = bounds.Height;
        // When a cropped high-res image is already attached, 960px full context saves latency while showing full layout clearly.
        int chosenFullMaxW = croppedJpeg is not null ? Math.Min(fullMaxWidth, 960) : fullMaxWidth;
        if (chosenFullMaxW > 0 && targetW > chosenFullMaxW)
        {
            double s = (double)chosenFullMaxW / targetW;
            targetW = chosenFullMaxW;
            targetH = Math.Max(1, (int)Math.Round(targetH * s));
        }

        using var scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
        using (var sg = Graphics.FromImage(scaled))
        {
            sg.CompositingQuality = CompositingQuality.HighSpeed;
            sg.InterpolationMode = InterpolationMode.HighQualityBilinear;
            sg.DrawImage(fullBmp, 0, 0, targetW, targetH);
            DrawNormalizedGrid(sg, targetW, targetH);

            if (usingInspectMagnifier && effectiveRoi is not null)
            {
                float rx = (float)(effectiveRoi.Left / 1000.0 * targetW);
                float ry = (float)(effectiveRoi.Top / 1000.0 * targetH);
                float rw = (float)(effectiveRoi.Width / 1000.0 * targetW);
                float rh = (float)(effectiveRoi.Height / 1000.0 * targetH);
                using var boxPen = new Pen(Color.FromArgb(230, 16, 185, 129), 2.5f);
                sg.DrawRectangle(boxPen, rx, ry, rw, rh);
            }
            else if (activeGrid is not null && activeGrid.Bounds.IsValid)
            {
                var b = activeGrid.Bounds;
                float rx = (float)(b.Left / 1000.0 * targetW);
                float ry = (float)(b.Top / 1000.0 * targetH);
                float rw = (float)(b.Width / 1000.0 * targetW);
                float rh = (float)(b.Height / 1000.0 * targetH);
                using var boxPen = new Pen(Color.FromArgb(220, 34, 197, 94), 2.5f);
                sg.DrawRectangle(boxPen, rx, ry, rw, rh);
            }
        }

        var fullJpeg = EncodeJpeg(scaled, jpegQuality);
        return new PlannerObservationFrames(fullJpeg, croppedJpeg, regionLuma, bounds, DateTime.UtcNow);
    }

    private static Rectangle ResolvePixelRect(Win32Api.RECT bounds, NormalizedRect? roi)
    {
        if (roi is null || !roi.IsValid)
            return new Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height);

        var c = roi.Clamp();
        int left = bounds.Left + (int)Math.Round((c.Left / 1000.0) * bounds.Width);
        int top = bounds.Top + (int)Math.Round((c.Top / 1000.0) * bounds.Height);
        int right = bounds.Left + (int)Math.Round((c.Right / 1000.0) * bounds.Width);
        int bottom = bounds.Top + (int)Math.Round((c.Bottom / 1000.0) * bounds.Height);
        int w = Math.Max(8, right - left);
        int h = Math.Max(8, bottom - top);
        return new Rectangle(left, top, w, h);
    }

    public static byte[] ComputeSizedLuma(Bitmap source, int width, int height)
    {
        using var thumb = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(source, 0, 0, width, height);
        }

        var rect = new Rectangle(0, 0, width, height);
        var data = thumb.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var luma = new byte[width * height];
        try
        {
            unsafe
            {
                byte* basePtr = (byte*)data.Scan0;
                int stride = data.Stride;
                int idx = 0;
                for (int y = 0; y < height; y++)
                {
                    byte* row = basePtr + (y * stride);
                    for (int x = 0; x < width; x++)
                    {
                        int b = row[x * 3];
                        int gr = row[x * 3 + 1];
                        int r = row[x * 3 + 2];
                        luma[idx++] = (byte)((r * 77 + gr * 150 + b * 29) >> 8);
                    }
                }
            }
        }
        finally
        {
            thumb.UnlockBits(data);
        }
        return luma;
    }

    private static void DrawCalibratedGridOverlay(Graphics g, int width, int height, LearnedGridCalibration grid)
    {
        using var linePen = new Pen(Color.FromArgb(145, 34, 197, 94), 1.5f);
        using var borderPen = new Pen(Color.FromArgb(220, 34, 197, 94), 2.5f);
        using var bgBrush = new SolidBrush(Color.FromArgb(165, 17, 17, 19));
        using var textBrush = new SolidBrush(Color.FromArgb(245, 250, 250, 250));
        float cellW = (float)width / grid.Cols;
        float cellH = (float)height / grid.Rows;
        float fontSize = Math.Clamp(Math.Min(cellW, cellH) * 0.16f, 7f, 11f);
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold);

        g.DrawRectangle(borderPen, 1, 1, width - 2, height - 2);
        for (int c = 1; c < grid.Cols; c++)
            g.DrawLine(linePen, c * cellW, 0, c * cellW, height);
        for (int r = 1; r < grid.Rows; r++)
            g.DrawLine(linePen, 0, r * cellH, width, r * cellH);

        // Label every cell subtly in top-left corner so System 2 reads exact cell coordinates without obstructing pieces!
        if (grid.Cols <= 12 && grid.Rows <= 12)
        {
            for (int r = 0; r < grid.Rows; r++)
            {
                for (int c = 0; c < grid.Cols; c++)
                {
                    var lbl = grid.FormatCellLabel(c, r);
                    float x = c * cellW + 2;
                    float y = r * cellH + 2;
                    var sz = g.MeasureString(lbl, font);
                    g.FillRectangle(bgBrush, x, y, sz.Width - 2, sz.Height - 2);
                    g.DrawString(lbl, font, textBrush, x, y);
                }
            }
        }
    }

    public static byte[] ComputeThumbnailLuma(Bitmap source)
    {
        using var thumb = new Bitmap(ThumbWidth, ThumbHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(source, 0, 0, ThumbWidth, ThumbHeight);
        }

        var rect = new Rectangle(0, 0, ThumbWidth, ThumbHeight);
        var data = thumb.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var luma = new byte[ThumbWidth * ThumbHeight];
        try
        {
            unsafe
            {
                byte* basePtr = (byte*)data.Scan0;
                int stride = data.Stride;
                int idx = 0;
                for (int y = 0; y < ThumbHeight; y++)
                {
                    byte* row = basePtr + (y * stride);
                    for (int x = 0; x < ThumbWidth; x++)
                    {
                        int b = row[x * 3];
                        int gr = row[x * 3 + 1];
                        int r = row[x * 3 + 2];
                        luma[idx++] = (byte)((r * 77 + gr * 150 + b * 29) >> 8);
                    }
                }
            }
        }
        finally
        {
            thumb.UnlockBits(data);
        }

        return luma;
    }

    public static double ComputeLumaDiffRatio(byte[] a, byte[] b, int pixelDeltaThreshold = 14)
    {
        if (a.Length != b.Length || a.Length == 0) return 1.0;
        int changed = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (Math.Abs(a[i] - b[i]) >= pixelDeltaThreshold)
                changed++;
        }
        return (double)changed / a.Length;
    }

    public void ResetChangeGate()
    {
        lock (_lock)
        {
            _previousLuma = null;
            _lastKeyframeUtc = DateTime.MinValue;
        }
    }

    private static void DrawSubtleEdgeRuler(Graphics g, int width, int height)
    {
        // Ultra-clean 0..1000 border ticks along top and left edges ONLY so Gemini Live can read
        // exact screen coordinates straight off the live stream with 0ms extra LLM latency!
        using var tickPen = new Pen(Color.FromArgb(180, 217, 119, 6), 1.5f);
        using var bgBrush = new SolidBrush(Color.FromArgb(170, 17, 17, 19));
        using var textBrush = new SolidBrush(Color.FromArgb(245, 250, 250, 250));
        using var font = new Font("Segoe UI", 7.5f, FontStyle.Bold);

        for (int step = 100; step < 1000; step += 100)
        {
            float px = width * (step / 1000f);
            float py = height * (step / 1000f);
            g.DrawLine(tickPen, px, 0, px, 10);
            g.DrawLine(tickPen, 0, py, 10, py);

            var lbl = step.ToString();
            g.FillRectangle(bgBrush, px - 12, 10, 25, 13);
            g.DrawString(lbl, font, textBrush, px - 11, 10);

            g.FillRectangle(bgBrush, 10, py - 6, 25, 13);
            g.DrawString(lbl, font, textBrush, 11, py - 6);
        }
    }

    /// <summary>
    /// Overlays a crisp fine grid stamped with EXACT global 0..1000 desktop coordinates onto a magnified ROI crop.
    /// Lets the vision planner read exact global (x, y) coordinates of tiny FL Studio knobs/steps or Blender icons directly!
    /// </summary>
    public static void DrawGlobalCoordinateRulerOnCrop(Graphics g, int width, int height, NormalizedRect roi)
    {
        var c = roi.Clamp();
        double spanX = Math.Max(1.0, c.Width);
        double spanY = Math.Max(1.0, c.Height);

        int stepX = ChooseRulerStep(spanX);
        int stepY = ChooseRulerStep(spanY);

        using var borderPen = new Pen(Color.FromArgb(215, 16, 185, 129), 2f);
        using var linePen = new Pen(Color.FromArgb(80, 16, 185, 129), 1f);
        using var bgBrush = new SolidBrush(Color.FromArgb(185, 9, 9, 11));
        using var textBrush = new SolidBrush(Color.FromArgb(245, 250, 250, 250));
        using var font = new Font("Segoe UI", 8f, FontStyle.Bold);

        g.DrawRectangle(borderPen, 1, 1, width - 2, height - 2);

        int firstX = (int)(Math.Ceiling(c.Left / stepX) * stepX);
        for (int gx = firstX; gx < c.Right; gx += stepX)
        {
            float px = (float)((gx - c.Left) / spanX * width);
            if (px < 18 || px > width - 18) continue;
            g.DrawLine(linePen, px, 0, px, height);
            var lbl = gx.ToString();
            var sz = g.MeasureString(lbl, font);
            g.FillRectangle(bgBrush, px - sz.Width / 2f, 2, sz.Width, sz.Height - 1);
            g.DrawString(lbl, font, textBrush, px - sz.Width / 2f, 2);
        }

        int firstY = (int)(Math.Ceiling(c.Top / stepY) * stepY);
        for (int gy = firstY; gy < c.Bottom; gy += stepY)
        {
            float py = (float)((gy - c.Top) / spanY * height);
            if (py < 18 || py > height - 14) continue;
            g.DrawLine(linePen, 0, py, width, py);
            var lbl = gy.ToString();
            var sz = g.MeasureString(lbl, font);
            g.FillRectangle(bgBrush, 2, py - sz.Height / 2f, sz.Width, sz.Height - 1);
            g.DrawString(lbl, font, textBrush, 2, py - sz.Height / 2f);
        }
    }

    public static int ChooseRulerStep(double span) => span switch
    {
        <= 120 => 10,
        <= 260 => 25,
        <= 550 => 50,
        _ => 100
    };

    private static void DrawNormalizedGrid(Graphics g, int width, int height)
    {
        using var pen = new Pen(Color.FromArgb(90, 217, 119, 6), 1f);
        using var bgBrush = new SolidBrush(Color.FromArgb(160, 17, 17, 19));
        using var textBrush = new SolidBrush(Color.FromArgb(245, 250, 250, 250));
        using var font = new Font("Segoe UI", 8f, FontStyle.Bold);

        for (int step = 100; step < 1000; step += 100)
        {
            float px = width * (step / 1000f);
            float py = height * (step / 1000f);
            g.DrawLine(pen, px, 0, px, height);
            g.DrawLine(pen, 0, py, width, py);

            var labelX = step.ToString();
            g.FillRectangle(bgBrush, px + 2, 2, 26, 14);
            g.DrawString(labelX, font, textBrush, px + 3, 2);

            g.FillRectangle(bgBrush, 2, py + 2, 26, 14);
            g.DrawString(labelX, font, textBrush, 3, py + 2);
        }
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        using var ms = new MemoryStream();
        if (JpegCodec is not null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 30, 98));
            bitmap.Save(ms, JpegCodec, encParams);
        }
        else
        {
            bitmap.Save(ms, ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }
}
