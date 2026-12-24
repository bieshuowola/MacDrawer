using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacDrawer;

internal sealed record VisualFrameSample(int Width, int Height, byte[] Bgra, string Phase, double TimeMs = 0);
internal sealed record VisualFrameMetrics(double TimeMs, string Phase, double OuterShadowLum, double TopEdgeLum,
    double CornerLum, double InteriorLum, double InteriorSharpness, double TopEdgeMadToStable,
    double InteriorMadToStable, double VerticalEdgeShiftPx);
internal sealed record VisualAnomaly(string Code, int FrameIndex);
internal sealed record VisualReport(IReadOnlyList<VisualFrameMetrics> Frames, IReadOnlyList<VisualAnomaly> Anomalies,
    int PreFrameIndex, int StableFrameIndex);

internal static class VisualAnomalyDetector
{
    readonly record struct Region(int Left, int Top, int Right, int Bottom);
    readonly record struct Stats(double Lum, double Sharpness, double Mad, double Contrast);

    internal static VisualReport Analyze(IReadOnlyList<VisualFrameSample> frames, int padPx)
    {
        var metrics = new List<VisualFrameMetrics>(frames.Count);
        var anomalies = new List<VisualAnomaly>();
        int pre = -1, stable = -1, background = -1;
        for (int i = 0; i < frames.Count; i++)
        {
            switch (frames[i].Phase)
            {
                case "pre": pre = i; break;
                case "post":
                case "stable": stable = i; break;
                case "background": background = i; break;
            }
        }

        if (frames.Count == 0) return new(metrics, anomalies, pre, stable);
        var first = frames[0];
        int w = first.Width, h = first.Height;
        if (w < 16 || h < 16 || frames.Any(f => f.Width != w || f.Height != h || f.Bgra.LongLength < (long)w * h * 4))
            return new(metrics, anomalies, -1, -1);

        int pad = Math.Clamp(padPx, 1, Math.Min(w, h) / 4);
        int corner = Math.Clamp(pad * 2, 3, w / 4);
        int band = Math.Clamp(pad / 3, 2, 8);
        var outer = new Region(corner, 0, w - corner, pad);
        var edge = new Region(corner, pad, w - corner, pad + band);
        var left = new Region(0, pad, corner, pad + corner);
        var right = new Region(w - corner, pad, w, pad + corner);
        var interior = new Region(corner, Math.Min(h - 2, pad + Math.Max(8, pad)), w - corner, h);
        var reference = frames[stable >= 0 ? stable : frames.Count - 1];
        double stableEdge = EdgeCentroid(reference, edge);
        var steady = Measure(reference, reference, interior);
        double referenceTop = Measure(reference, reference, edge).Lum;
        double referenceOuter = Measure(reference, reference, outer).Lum;

        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            var inside = Measure(f, reference, interior);
            var top = Measure(f, reference, edge);
            var a = Measure(f, reference, left);
            var b = Measure(f, reference, right);
            metrics.Add(new(f.TimeMs, f.Phase, Measure(f, reference, outer).Lum, top.Lum,
                (a.Lum + b.Lum) / 2, inside.Lum, inside.Sharpness, top.Mad, inside.Mad,
                EdgeCentroid(f, edge) - stableEdge));
            if (i == stable || i <= pre || f.Phase is not ("handoff" or "post") || pre < 0 || stable <= pre) continue;

            var overlay = metrics[pre];
            bool contrastCollapse = steady.Contrast >= 3 && inside.Contrast < steady.Contrast * 0.30 &&
                inside.Sharpness < steady.Sharpness * 0.35;
            bool bareBackdropCollapse = steady.Sharpness >= 1.0 && inside.Sharpness < 0.45 &&
                inside.Sharpness < steady.Sharpness * 0.20 && inside.Mad >= 8;
            bool matchesBackground = background >= 0 &&
                Measure(f, frames[background], interior).Mad <= 2.5 && inside.Mad >= 5;
            double stableDelta = inside.Lum - steady.Lum, preDelta = inside.Lum - overlay.InteriorLum;
            bool flash = Math.Abs(stableDelta) >= 8 && Math.Abs(preDelta) >= 8 && stableDelta * preDelta > 0;
            bool interiorSteady = Math.Abs(stableDelta) < 3 && Math.Abs(preDelta) < 3 && inside.Mad < 4.5;
            double shadow = metrics[i].OuterShadowLum;
            bool darkened = (referenceOuter - shadow >= 3.5 && overlay.OuterShadowLum - shadow >= 3.5) ||
                (referenceTop - top.Lum >= 3.5 && overlay.TopEdgeLum - top.Lum >= 3.5);
            bool shadowPop = (shadow - referenceOuter >= 3.5 && shadow - overlay.OuterShadowLum >= 3.5) ||
                (top.Lum - referenceTop >= 3.5 && top.Lum - overlay.TopEdgeLum >= 3.5);
            string? code = null;
            if (contrastCollapse || bareBackdropCollapse || matchesBackground) code = "visual_blank_frame";
            else if (flash) code = "visual_flash_luma";
            else if (interiorSteady && darkened) code = "visual_top_edge_darken";
            else if (interiorSteady && (shadowPop || Math.Max(top.Mad, (a.Mad + b.Mad) / 2) >= 4.5 ||
                Math.Abs(metrics[i].VerticalEdgeShiftPx) >= 1)) code = "visual_contour_shift";
            else if (steady.Sharpness >= 1 && inside.Sharpness < steady.Sharpness * 0.62)
                code = "visual_blur_anomaly";
            if (code != null) anomalies.Add(new(code, i));
        }
        return new(metrics, anomalies, pre, stable);
    }

    static int Luma(byte[] bgra, int offset) =>
        (29 * bgra[offset] + 150 * bgra[offset + 1] + 77 * bgra[offset + 2]) >> 8;

    static Stats Measure(VisualFrameSample frame, VisualFrameSample reference, Region roi)
    {
        double sum = 0, square = 0, gradient = 0, mad = 0;
        int samples = 0, gradients = 0, stride = frame.Width * 4;
        for (int y = roi.Top; y < roi.Bottom; y++)
        for (int x = roi.Left; x < roi.Right; x++)
        {
            int offset = y * stride + x * 4;
            int lum = Luma(frame.Bgra, offset);
            sum += lum;
            square += lum * lum;
            mad += Math.Abs(lum - Luma(reference.Bgra, offset));
            if (x + 1 < roi.Right) { gradient += Math.Abs(lum - Luma(frame.Bgra, offset + 4)); gradients++; }
            if (y + 1 < roi.Bottom) { gradient += Math.Abs(lum - Luma(frame.Bgra, offset + stride)); gradients++; }
            samples++;
        }

        double mean = sum / samples;
        return new(mean, gradient / Math.Max(1, gradients), mad / samples,
            Math.Sqrt(Math.Max(0, square / samples - mean * mean)));
    }

    static double EdgeCentroid(VisualFrameSample frame, Region edge)
    {
        double weighted = 0, total = 0;
        for (int y = edge.Top - 1; y < edge.Bottom + 2; y++)
        for (int x = edge.Left; x < edge.Right; x++)
        {
            int offset = (y * frame.Width + x) * 4;
            int weight = Math.Abs(Luma(frame.Bgra, offset) - Luma(frame.Bgra, offset + frame.Width * 4));
            weighted += y * weight;
            total += weight;
        }
        return total > 0 ? weighted / total : edge.Top;
    }
}

internal sealed class VisualAnimationProbe : IDisposable
{
    const int MaxFrames = 12;
    internal const int PostFrameLimit = 8;
    readonly int x, y, width, height, pad;
    readonly long start = Stopwatch.GetTimestamp();
    readonly List<VisualFrameSample> frames = new(MaxFrames);
    nint screen, memory, bitmap, previous, bits;
    int preCount;

    VisualAnimationProbe(GenieRf rect, int pad, double scale)
    {
        this.pad = pad;
        x = (int)rect.L;
        y = (int)rect.T - pad;
        (width, height) = SampleSize((int)(rect.R - rect.L), (int)(rect.B - rect.T), pad, scale);
    }

    static (int Width, int Height) SampleSize(int width, int height, int pad, double scale) =>
        (Math.Min(4096, width), Math.Min(height + pad, Math.Min(320, pad + (int)(160 * scale))));

    // Reuse the screen pixels the opening snapshot already reads before applying frost and drawer content.
    internal static VisualFrameSample? CopyBackground(uint[] pixels, int width, int height, int pad, double scale)
    {
        var (sampleWidth, sampleHeight) = SampleSize(width, height, pad, scale);
        if (sampleWidth < 16 || sampleHeight < 16 || pad >= sampleHeight) return null;
        var bgra = new byte[sampleWidth * sampleHeight * 4];
        for (int y = pad; y < sampleHeight; y++)
            Buffer.BlockCopy(pixels, (y - pad) * width * 4, bgra, y * sampleWidth * 4, sampleWidth * 4);
        return new(sampleWidth, sampleHeight, bgra, "background");
    }

    internal static VisualAnimationProbe? TryCreate(GenieRf rect, int pad, double scale, VisualFrameSample? background)
    {
        var probe = new VisualAnimationProbe(rect, pad, scale);
        if (background != null && background.Width == probe.width && background.Height == probe.height)
            probe.frames.Add(background);
        try
        {
            if (probe.Initialize()) return probe;
        }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.visual.create"); }
        probe.Dispose();
        return null;
    }

    bool Initialize()
    {
        if (width < 16 || height < 16) return false;
        screen = GetDC(0);
        if (screen == 0) return false;
        memory = CreateCompatibleDC(screen);
        if (memory == 0) return false;
        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        bitmap = CreateDIBSection(memory, ref header, 0, out bits, 0, 0);
        if (bitmap == 0 || bits == 0) return false;
        previous = SelectObject(memory, bitmap);
        return previous != 0 && previous != -1;
    }

    internal void CapturePre()
    {
        if (frames.Count < MaxFrames - PostFrameLimit && Capture("pre")) preCount++;
    }

    internal void CapturePost()
    {
        int referenceCount = preCount + (frames.Count > 0 && frames[0].Phase == "background" ? 1 : 0);
        if (frames.Count >= MaxFrames || frames.Count - referenceCount >= PostFrameLimit) return;
        Capture(frames.Count == referenceCount ? "handoff" : "post");
    }

    bool Capture(string phase)
    {
        if (!BitBlt(memory, 0, 0, width, height, screen, x, y, 0x40CC0020) || !GdiFlush()) return false;
        byte[] pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        Marshal.Copy(bits, pixels, 0, pixels.Length);
        frames.Add(new(width, height, pixels, phase, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        return true;
    }

    internal VisualReport Analyze() => VisualAnomalyDetector.Analyze(frames, pad);
    internal IReadOnlyList<VisualFrameSample> Frames => frames;

    public void Dispose()
    {
        if (previous != 0 && previous != -1) SelectObject(memory, previous);
        if (bitmap != 0) DeleteObject(bitmap);
        if (memory != 0) DeleteDC(memory);
        if (screen != 0) ReleaseDC(0, screen);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
        public int Compression, ImageSize, XPelsPerMeter, YPelsPerMeter, ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
}
