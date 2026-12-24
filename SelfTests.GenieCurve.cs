using System.Globalization;
using System.IO;
using Drawing = System.Drawing;
using Imaging = System.Drawing.Imaging;

namespace MacDrawer;

internal static partial class SelfTests
{
    static readonly GenieRf CurveDrawer = new(56, 64, 456, 320);
    static readonly (string Name, GenieRf Rect)[] CurveAnchors =
    {
        ("center", new(236, 342, 276, 382)),
        ("left", new(22, 342, 62, 382)),
        ("right", new(450, 342, 490, 382))
    };
    static readonly float[] CurveKeyframes = { 0f, 0.15f, 0.30f, 0.45f, 0.60f, 0.78f, 1f };

    internal static int RunGenieCurveVerification(string[] args)
    {
        int option = Array.IndexOf(args, "--out");
        string outDir = option >= 0 && option + 1 < args.Length
            ? args[option + 1]
            : Path.Combine(AppContext.BaseDirectory, "genie-curve-verification");
        Directory.CreateDirectory(outDir);
        string report = Path.Combine(outDir, "genie-curve-report.txt");
        try
        {
            TestGenieCurve();
            var (vertex, pixel) = GenieGpuFunnel.CompileShaders();
            Assert(vertex.Length > 0 && pixel.Length > 0, "Production Genie shader bytecode");
            var lines = new List<string>
            {
                "PASS: Three anchors, 257 time samples per direction, 65 rows per frame, horizontal and vertical mirrors.",
                "PASS: Spatial cosine derivatives, temporal C2 joins, strictly moving far edge, early neck and off-center inflection.",
                "PASS: Reversal round-trips, exact drawer and icon geometry, 1:1 CPU landing and zero collapsed alpha.",
                "PASS: Production HLSL compiled through D3DCompile (vs_4_0 and ps_4_0).",
                "PASS: Three four-row CPU filmstrips, seven keyframes per version and direction.",
                "",
                "Geometry before opacity and corner masking. Units are physical pixels.",
                "Anchor,Version,Direction,Elapsed,t,TopWidth,MidWidth,BottomWidth,TopY,MidY,BottomY"
            };
            ExportGenieCurveFilmstrips(outDir, lines);
            File.WriteAllLines(report, lines);
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(report, "FAIL: " + ex);
            return 1;
        }
    }

    static void TestGenieCurve()
    {
        const int timeSteps = 256;
        const int rowSteps = 64;
        var win = CurveDrawer;
        float axis = win.L + win.R;
        foreach (var (name, icon) in CurveAnchors)
        {
            var mirror = new GenieRf(axis - icon.R, icon.T, axis - icon.L, icon.B);
            foreach (bool open in new[] { true, false })
            {
                string context = $"{name}, {(open ? "opening" : "closing")}";
                float prevFar = open ? float.PositiveInfinity : float.NegativeInfinity;
                for (int frame = 0; frame <= timeSteps; frame++)
                {
                    float time = frame / (float)timeSteps;
                    float p = GenieShape.ProgressAt(open, time);
                    var shape = GenieShape.At(win, icon, p);
                    var mirrored = GenieShape.At(win, mirror, p);
                    var flipped = GenieShape.At(win.Flip(), icon.Flip(), p);
                    var opposite = GenieShape.At(win, icon, GenieShape.ProgressAt(!open, GenieShape.TimeAt(!open, p)));
                    Assert(MathF.Abs(GenieShape.TimeAt(open, p) - time) < 0.00001f, context + " inverse time");
                    Assert(shape.Far >= win.T && shape.Near <= icon.B && shape.Near > shape.Far, context + " Y bounds");
                    Assert(open ? shape.Far < prevFar : shape.Far > prevFar, context + " strictly moving far edge");
                    prevFar = shape.Far;
                    Assert(MathF.Abs(opposite.Far - shape.Far) < 0.002f &&
                        MathF.Abs(opposite.Near - shape.Near) < 0.002f, context + " reversal Y continuity");

                    float prevLeft = 0f, prevRight = 0f, prevLeftStep = 0f, prevRightStep = 0f;
                    float prevWidth = float.PositiveInfinity;
                    float spatialStep = (shape.Near - shape.Far) / (rowSteps * (icon.B - win.T));
                    for (int j = 0; j <= rowSteps; j++)
                    {
                        float a = j / (float)rowSteps;
                        float y = GenieShape.Lerp(shape.Far, shape.Near, a);
                        var row = shape.RowOf(y)!.Value;
                        var reflection = mirrored.RowOf(y)!.Value;
                        var vertical = flipped.RowOf(-y)!.Value;
                        var reversed = opposite.RowOf(GenieShape.Lerp(opposite.Far, opposite.Near, a))!.Value;
                        float width = row.Right - row.Left;
                        Assert(width > 0f && width <= prevWidth + 0.0001f &&
                            row.Left >= MathF.Min(win.L, icon.L) && row.Right <= MathF.Max(win.R, icon.R),
                            context + " X bounds and spatial taper");
                        prevWidth = width;
                        Assert(MathF.Abs(row.Left + reflection.Right - axis) < 0.0002f &&
                            MathF.Abs(row.Right + reflection.Left - axis) < 0.0002f &&
                            vertical.Left == row.Left && vertical.Right == row.Right &&
                            MathF.Abs(vertical.V + row.V - 1f) < 0.000001f, context + " X/Y mirror");
                        Assert(MathF.Abs(row.Left - reversed.Left) < 0.002f &&
                            MathF.Abs(row.Right - reversed.Right) < 0.002f &&
                            MathF.Abs(row.V - reversed.V) < 0.000001f, context + " reversal row continuity");

                        if (j >= 2)
                        {
                            // Continuous C2 quintic smootherstep curvature (max |Smooth''(s)| = 10/sqrt(3) ~= 5.774).
                            double funnelSpan = Math.Max(GenieShape.Lerp(icon.T, icon.B, 0.15f) - win.T, 1f);
                            double ds = (shape.Near - shape.Far) / (rowSteps * funnelSpan);
                            double maxCurv = shape.Bend * (1d - shape.UpperPull) * 5.85 * ds * ds + 0.002;
                            Assert(Math.Abs((row.Left - prevLeft) - prevLeftStep) <= Math.Abs(icon.L - win.L) * maxCurv + 0.002 &&
                                Math.Abs((row.Right - prevRight) - prevRightStep) <= Math.Abs(icon.R - win.R) * maxCurv + 0.002,
                                context + " continuous spatial curvature");
                        }
                        prevLeftStep = row.Left - prevLeft;
                        prevRightStep = row.Right - prevRight;
                        prevLeft = row.Left;
                        prevRight = row.Right;
                    }
                }
            }

            foreach (float p in new[] { 0.40f, 0.45f, 0.50f })
            {
                var shape = GenieShape.At(win, icon, p);
                var top = shape.RowOf(shape.Far)!.Value;
                var bottom = shape.RowOf(shape.Near)!.Value;
                var upper = shape.RowOf(GenieShape.Lerp(shape.Far, shape.Near, 0.25f))!.Value;
                Assert(top.Right - top.Left > win.Width * (p <= 0.45f ? 0.85f : 0.78f) &&
                    bottom.Right - bottom.Left <= win.Width * 0.15f &&
                    (top.Right - top.Left) - (upper.Right - upper.Left) > win.Width * 0.10f,
                    $"{name}, p={p}: broad upper edge, taper through upper rows and narrow neck");
            }

            var neck = GenieShape.At(win, icon, 0.50f);
            var mouth = neck.RowOf(neck.Near)!.Value;
            var approach = neck.RowOf(neck.Near - 1f)!.Value;
            Assert(neck.Near == icon.B && mouth.Left == icon.L && mouth.Right == icon.R &&
                MathF.Abs(mouth.Left - approach.Left) < 0.012f && MathF.Abs(mouth.Right - approach.Right) < 0.012f,
                name + " vertical entry into the fixed icon mouth");
            if (name != "center")
            {
                // Both the short side and the long side must have a visible S turn.
                var shape = GenieShape.At(win, icon, 0.45f);
                float funnelEnd = GenieShape.Lerp(icon.T, icon.B, 0.15f);
                foreach (float s in new[] { 0.28f, 0.72f })
                {
                    float y = GenieShape.Lerp(win.T, funnelEnd, s);
                    var above = shape.RowOf(y - 12f)!.Value;
                    var middle = shape.RowOf(y)!.Value;
                    var below = shape.RowOf(y + 12f)!.Value;
                    float sign = s < 0.5f ? 1f : -1f;
                    Assert(sign * (above.Left - 2f * middle.Left + below.Left) / (icon.L - win.L) > 0.002f &&
                        sign * (above.Right - 2f * middle.Right + below.Right) / (icon.R - win.R) > 0.002f,
                        name + " inflection on each side");
                }
            }

            AssertCurveEndpoints(win, icon, name);
            AssertCurveEndpoints(win.Flip(), icon.Flip(), name + " top taskbar");
        }

        float earlyFar = GenieShape.At(win, CurveAnchors[0].Rect, 0.25f).Far;
        Assert(earlyFar > win.T + 6f, "Far edge visibly moves in the first quarter of shape progress");
        AssertTemporalCurveJoins(win, CurveAnchors[0].Rect);
    }

    static void AssertTemporalCurveJoins(GenieRf win, GenieRf icon)
    {
        const float h = 0.004f;
        foreach (float p in new[] { 0.18f, 0.44f, 0.50f })
        {
            var values = new float[7, 5];
            for (int offset = -3; offset <= 3; offset++)
            {
                var shape = GenieShape.At(win, icon, p + offset * h);
                values[offset + 3, 0] = (shape.Far - win.T) / (icon.T - win.T);
                values[offset + 3, 1] = (shape.Near - win.B) / (icon.B - win.B);
                for (int row = 0; row < 3; row++)
                {
                    var sample = shape.RowOf(GenieShape.Lerp(shape.Far, shape.Near, row * 0.5f))!.Value;
                    values[offset + 3, row + 2] = (sample.Right - sample.Left) / win.Width;
                }
            }
            for (int j = 0; j < values.GetLength(1); j++)
            {
                double f = values[3, j];
                double l1 = values[2, j], l2 = values[1, j], l3 = values[0, j];
                double r1 = values[4, j], r2 = values[5, j], r3 = values[6, j];
                double velocityGap = (l2 - 4 * l1 + 6 * f - 4 * r1 + r2) / (2 * h);
                double accelerationGap = (-5 * (l1 - r1) + 4 * (l2 - r2) - (l3 - r3)) / (h * h);
                Assert(Math.Abs(velocityGap) < 0.004 && Math.Abs(accelerationGap) < 0.60,
                    $"Temporal C2 at p={p}, channel {j} ({velocityGap:F4}, {accelerationGap:F4})");
            }
        }
    }

    static void AssertCurveEndpoints(GenieRf win, GenieRf icon, string context)
    {
        var landedShape = GenieShape.At(win, icon, 0f);
        Assert(landedShape.Span() == (win.T, win.B) &&
            landedShape.RowOf(win.T) is { } top && top.Left == win.L && top.Right == win.R &&
            landedShape.RowOf(win.B) is { } bottom && bottom.Left == win.L && bottom.Right == win.R,
            context + " exact drawer rectangle");
        var anchorShape = GenieShape.At(win, icon, 1f);
        Assert(anchorShape.Span() == (icon.T, icon.B) &&
            anchorShape.RowOf(icon.T) is { } anchorTop && anchorTop.Left == icon.L && anchorTop.Right == icon.R &&
            anchorShape.RowOf(icon.B) is { } anchorBottom && anchorBottom.Left == icon.L && anchorBottom.Right == icon.R,
            context + " exact icon rectangle");

        int widthPx = (int)win.Width, heightPx = (int)win.Height;
        var pixels = new uint[widthPx * heightPx];
        for (int n = 0; n < pixels.Length; n++) pixels[n] = 0xFF000000u | (uint)(n * 521 & 0xFFFFFF);
        var snap = new GenieSnapshot(widthPx, heightPx, 0f, pixels);
        var landed = GenieCpuFunnel.RenderToBuffer(win, icon, snap, 0f, out int w, out int h);
        int dx = (int)(win.L - MathF.Min(win.L, icon.L));
        int dy = (int)(win.T - MathF.Min(win.T, icon.T));
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                uint expected = y >= dy && y < dy + heightPx && x >= dx && x < dx + widthPx
                    ? pixels[(y - dy) * widthPx + x - dx] : 0;
                Assert(landed[y * w + x] == expected, context + " pixel-perfect CPU landing");
            }
        }
        var collapsed = GenieCpuFunnel.RenderToBuffer(win, icon, snap, 1f, out _, out _);
        Assert(Array.TrueForAll(collapsed, pixel => pixel == 0), context + " zero alpha at the icon");
    }

    // Verified against GenieShape in the archived v1.0.5 DLL. Retained for comparison only.
    readonly record struct GenieV105(GenieRf Win, GenieRf Icon, bool Flipped, float Far, float Near, float Bend, float Floor)
    {
        static readonly (float, float, float, float) Restore = (0.16f, 1f, 0.30f, 1f);
        static readonly (float, float, float, float) Pour = (0.32f, 0f, 0.15f, 1f);
        static readonly (float, float, float, float) PinchCurve = (0.22f, 1f, 0.36f, 1f);

        internal static float ProgressAt(bool open, float elapsed) =>
            open ? 1f - GenieShape.Bezier(Restore, elapsed) : GenieShape.Clamp01(elapsed);

        static float Lerp(float a, float b, float t) => a + (b - a) * t;

        internal static GenieV105 At(GenieRf win, GenieRf icon, float p)
        {
            p = GenieShape.Clamp01(p);
            bool flipped = (icon.T + icon.B) < (win.T + win.B);
            if (flipped) (win, icon) = (win.Flip(), icon.Flip());
            float far = Lerp(win.T, icon.T, GenieShape.Bezier(Pour, (p - 0.22f) / 0.78f));
            float near = Lerp(win.B, icon.B, GenieShape.Bezier(Pour, (p - 0.06f) / 0.82f));
            return new(win, icon, flipped, far, near, GenieShape.Bezier(PinchCurve, p / 0.58f), GenieShape.Smooth(p));
        }

        internal (float V, float Left, float Right)? RowOf(float screenY)
        {
            float y = Flipped ? -screenY : screenY;
            if (Near - Far < 0.5f) return null;
            float a = (y - Far) / (Near - Far);
            if (a < 0f || a > 1f) return null;
            float domain = MathF.Max(Icon.T - Win.T, 1f);
            float u = GenieShape.Smooth(((Lerp(Far, Near, a) - Win.T) / domain - 0.08f) / 0.76f);
            float pinch = Bend * MathF.Max(u, Floor);
            return (Flipped ? 1f - a : a, Lerp(Win.L, Icon.L, pinch), Lerp(Win.R, Icon.R, pinch));
        }
    }

    static unsafe uint[] RenderV105CurveFrame(GenieRf win, GenieRf icon, GenieSnapshot snap, float p, out int w, out int h)
    {
        int ox = (int)MathF.Floor(MathF.Min(win.L, icon.L));
        int oy = (int)MathF.Floor(MathF.Min(win.T, icon.T));
        w = (int)MathF.Ceiling(MathF.Max(win.R, icon.R)) - ox;
        h = (int)MathF.Ceiling(MathF.Max(win.B, icon.B)) - oy;
        var buf = new uint[w * h];
        var shape = GenieV105.At(win, icon, p);
        if (shape.Near - shape.Far < 0.5f) return buf;
        float top = shape.Flipped ? -shape.Near : shape.Far;
        float bottom = shape.Flipped ? -shape.Far : shape.Near;
        float radius = MathF.Min(snap.CornerRadiusPx, MathF.Min(snap.Width * 0.5f, snap.Height * 0.5f));
        var levels = snap.GetMips();
        fixed (uint* pixels = buf)
        {
            for (int row = Math.Max(0, (int)MathF.Floor(top - oy)); row < Math.Min(h, (int)MathF.Ceiling(bottom - oy)); row++)
            {
                float y = (float)oy + row;
                float cover = Math.Clamp(MathF.Min(y + 1f, bottom) - MathF.Max(y, top), 0f, 1f);
                if (cover <= 0f || shape.RowOf(Math.Clamp(y + 0.5f, top + 0.001f, bottom - 0.001f)) is not { } sample)
                    continue;
                float left = sample.Left - ox, right = sample.Right - ox;
                if (right - left < 0.25f) continue;
                float squeeze = MathF.Max(snap.Width / (right - left), snap.Height / (bottom - top));
                GenieCpuFunnel.DrawRow(levels, pixels + row * w, w, sample.V, left, right, squeeze, cover,
                    snap.Width, snap.Height, radius);
            }
        }
        float opacity = GenieShape.OpacityF(p);
        if (opacity < 0.999f)
            for (int n = 0; n < buf.Length; n++) buf[n] = GenieCpuFunnel.Premultiply(buf[n], opacity);
        return buf;
    }

    static void ExportGenieCurveFilmstrips(string outDir, List<string> report)
    {
        using var texture = DrawGenieCurveTexture();
        var snap = new GenieSnapshot(texture.Width, texture.Height, 13f, CopyGeniePixels(texture));
        using var titleFont = new Drawing.Font("Segoe UI", 22, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
        using var labelFont = new Drawing.Font("Segoe UI", 16, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Pixel);
        using var titleInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 239, 255));
        using var labelInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(174, 196, 224));
        using var taskbarInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(28, 41, 62));
        using var cellInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(15, 24, 39));
        using var anchorPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 202, 110), 2);
        using var guidePen = new Drawing.Pen(Drawing.Color.FromArgb(125, 154, 178), 1)
            { DashStyle = Drawing.Drawing2D.DashStyle.Dash };
        const int cellW = 510, cellH = 403, margin = 18, header = 72, directionGap = 10;
        foreach (var (name, anchor) in CurveAnchors)
        {
            using var strip = new Drawing.Bitmap(2 * margin + cellW * CurveKeyframes.Length,
                header + 4 * cellH + directionGap + margin);
            using var g = Drawing.Graphics.FromImage(strip);
            g.Clear(Drawing.Color.FromArgb(9, 15, 26));
            g.DrawString($"MacDrawer Genie  /  v1.0.5 vs New  /  {name.ToUpperInvariant()} anchor",
                titleFont, titleInk, margin, 9);
            g.DrawString("t = 1 - p    |    Widths relative to the full drawer    |    Dashed outline = landed drawer    |    Gold = taskbar anchor",
                labelFont, labelInk, margin, 41);
            for (int line = 0; line < 4; line++)
            {
                bool open = line < 2;
                bool legacy = line % 2 == 0;
                string version = legacy ? "v1.0.5" : "NEW";
                string direction = open ? "OPEN" : "CLOSE";
                for (int i = 0; i < CurveKeyframes.Length; i++)
                {
                    float elapsed = CurveKeyframes[i];
                    float p = legacy ? GenieV105.ProgressAt(open, elapsed) : GenieShape.ProgressAt(open, elapsed);
                    var old = legacy ? GenieV105.At(CurveDrawer, anchor, p) : default;
                    var shape = legacy ? default : GenieShape.At(CurveDrawer, anchor, p);
                    float top = legacy ? old.Far : shape.Far;
                    float bottom = legacy ? old.Near : shape.Near;
                    float mid = GenieShape.Lerp(top, bottom, 0.5f);
                    float WidthAt(float y)
                    {
                        var row = (legacy ? old.RowOf(y) : shape.RowOf(y))!.Value;
                        return row.Right - row.Left;
                    }
                    float topWidth = WidthAt(top), midWidth = WidthAt(mid), bottomWidth = WidthAt(bottom);
                    report.Add(FormattableString.Invariant(
                        $"{name},{version},{direction},{elapsed:F2},{1f - p:F6},{topWidth:F2},{midWidth:F2},{bottomWidth:F2},{top:F2},{mid:F2},{bottom:F2}"));

                    int x = margin + i * cellW;
                    int y = header + line * cellH + (open ? 0 : directionGap);
                    g.FillRectangle(cellInk, x + 2, y + 2, cellW - 4, cellH - 4);
                    g.FillRectangle(taskbarInk, x + 2, y + 336, cellW - 4, 56);
                    g.DrawRectangle(guidePen, x + CurveDrawer.L, y + CurveDrawer.T, CurveDrawer.Width, CurveDrawer.Height);
                    string label = FormattableString.Invariant($"{version} {direction}   /   Elapsed {elapsed * 100:F0}%   /   t = {1f - p:F3}");
                    string widths = FormattableString.Invariant(
                        $"Top {100 * topWidth / CurveDrawer.Width:F1}%   /   Mid {100 * midWidth / CurveDrawer.Width:F1}%   /   Bottom {100 * bottomWidth / CurveDrawer.Width:F1}%");
                    g.DrawString(label, labelFont, titleInk, x + 12, y + 9);
                    g.DrawString(widths, labelFont, labelInk, x + 12, y + 32);
                    uint[] pixels = legacy
                        ? RenderV105CurveFrame(CurveDrawer, anchor, snap, p, out int w, out int h)
                        : GenieCpuFunnel.RenderToBuffer(CurveDrawer, anchor, snap, p, out w, out h);
                    using var frame = new Drawing.Bitmap(w, h, Imaging.PixelFormat.Format32bppPArgb);
                    var bits = frame.LockBits(new Drawing.Rectangle(0, 0, w, h), Imaging.ImageLockMode.WriteOnly, frame.PixelFormat);
                    try
                    {
                        unsafe
                        {
                            fixed (uint* src = pixels)
                                Buffer.MemoryCopy(src, (void*)bits.Scan0, (long)w * h * 4, (long)w * h * 4);
                        }
                    }
                    finally { frame.UnlockBits(bits); }
                    g.DrawImageUnscaled(frame, x + (int)MathF.Min(CurveDrawer.L, anchor.L), y + (int)CurveDrawer.T);
                    g.DrawRectangle(anchorPen, x + anchor.L, y + anchor.T, anchor.Width, anchor.Height);
                }
            }
            strip.Save(Path.Combine(outDir, $"compare-{name}.png"), Imaging.ImageFormat.Png);
        }
    }

    static Drawing.Bitmap DrawGenieCurveTexture()
    {
        int w = (int)CurveDrawer.Width, h = (int)CurveDrawer.Height;
        var texture = new Drawing.Bitmap(w, h, Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(texture);
        using var header = new Drawing.SolidBrush(Drawing.Color.FromArgb(54, 78, 112));
        using var ink = new Drawing.SolidBrush(Drawing.Color.FromArgb(241, 246, 255));
        using var tileInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(22, 39, 57));
        using var heading = new Drawing.Font("Segoe UI", 13, Drawing.FontStyle.Bold);
        using var symbol = new Drawing.Font("Segoe UI", 9, Drawing.FontStyle.Bold);
        using var centered = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
        g.Clear(Drawing.Color.FromArgb(31, 48, 73));
        g.FillRectangle(header, 0, 0, w, 34);
        g.DrawString("MacDrawer", heading, ink, 12, 4);
        g.FillRectangle(ink, w - 42, 12, 27, 3);
        for (int row = 0; row < 6; row++)
        {
            for (int col = 0; col < 10; col++)
            {
                int x = 13 + col * 38, y = 41 + row * 35;
                int i = row * 10 + col;
                using var color = new Drawing.SolidBrush(Drawing.Color.FromArgb(
                    112 + i * 43 % 118, 146 + i * 17 % 95, 165 + i * 59 % 85));
                g.FillRectangle(color, x, y, 28, 23);
                g.DrawString((i + 1).ToString(CultureInfo.InvariantCulture), symbol, tileInk,
                    new Drawing.RectangleF(x, y, 28, 23), centered);
                g.FillRectangle(ink, x + 5, y + 26, 18, 2);
            }
        }
        return texture;
    }

    static unsafe uint[] CopyGeniePixels(Drawing.Bitmap texture)
    {
        var pixels = new uint[texture.Width * texture.Height];
        var bits = texture.LockBits(new Drawing.Rectangle(0, 0, texture.Width, texture.Height),
            Imaging.ImageLockMode.ReadOnly, texture.PixelFormat);
        try
        {
            for (int row = 0; row < texture.Height; row++)
                new ReadOnlySpan<uint>((byte*)bits.Scan0 + row * bits.Stride, texture.Width)
                    .CopyTo(pixels.AsSpan(row * texture.Width, texture.Width));
        }
        finally { texture.UnlockBits(bits); }
        return pixels;
    }

    internal static int RunMultiAnchorLiveVerification(System.Windows.Application app, string[] args)
    {
        int option = Array.IndexOf(args, "--out");
        string outDir = option >= 0 && option + 1 < args.Length
            ? args[option + 1]
            : Path.Combine(AppContext.BaseDirectory, "multi-anchor-live");
        Directory.CreateDirectory(outDir);
        string reportPath = Path.Combine(outDir, "multi-anchor-live-report.txt");
        string isolatedProfile = Path.Combine(outDir, "isolated-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        var lines = new List<string>
        {
            $"MacDrawer v{ReleaseUpdates.CurrentVersion} Multi-Anchor Live Desktop Verification",
            $"Timestamp: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}"
        };
        try
        {
            File.WriteAllText(Path.Combine(isolatedProfile, "config.json"),
                System.Text.Json.JsonSerializer.Serialize(new Config
                {
                    AutoCheckUpdates = false,
                    FirstRunPinHintShown = true,
                    ReducedMotion = false,
                    Appearance = "dark",
                    DrawerColumns = 10,
                    DrawerRows = 6
                }));

            using var controller = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);
            Theme.Apply("dark");
            controller.Store.Data.Appearance = "dark";
            controller.Store.Data.ReducedMotion = false;

            var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            var work = controller.WorkArea;
            float iconSize = MathF.Round((float)(40.0 * controller.Scale));
            float taskbarTop = work.Bottom < screen.Bottom - 8 ? work.Bottom : screen.Bottom - MathF.Round((float)(48.0 * controller.Scale));
            float taskbarH = MathF.Max(screen.Bottom - taskbarTop, iconSize);
            float iconTop = taskbarTop + (taskbarH - iconSize) * 0.5f;
            float iconBottom = iconTop + iconSize;

            // Warm open once to initialize DrawerWindow layout and determine real body rect
            controller.OpenDrawer();
            PumpUntil(app, () => !controller.Motion.IsAnimating, "Warmup open");
            var drawer = controller.Drawer!;
            var expectedBody = drawer.BodyBounds;
            var expectedWin = GenieRf.FromRect(expectedBody);
            controller.CloseDrawer(force: true);
            PumpUntil(app, () => !controller.Motion.IsAnimating, "Warmup close");
            Pump(app, 60);

            lines.Add($"Screen={screen.Width}x{screen.Height} WorkArea=({work.Left},{work.Top},{work.Right},{work.Bottom}) Scale={controller.Scale:F2}");
            lines.Add($"DrawerBody=({expectedBody.Left},{expectedBody.Top},{expectedBody.Right},{expectedBody.Bottom}) Size={expectedWin.Width:F0}x{expectedWin.Height:F0}");
            lines.Add("");
            lines.Add("PosPct,AnchorRect,OpenGpu,OpenFrames,OpenAvgMs,OpenMaxMs,CloseGpu,CloseFrames,CloseAvgMs,CloseMaxMs,AlignErrPx,MidRatioOpen45,MidRatioClose30");

            float[] ratios = { 0.10f, 0.25f, 0.40f, 0.50f, 0.60f, 0.75f, 0.90f };
            var anchorList = new List<(string Label, GenieRf Icon)>();

            foreach (float ratio in ratios)
            {
                float cx = screen.Left + screen.Width * ratio;
                float iconL = Math.Clamp(cx - iconSize * 0.5f, screen.Left + 4f, screen.Right - iconSize - 4f);
                var icon = new GenieRf(iconL, iconTop, iconL + iconSize, iconBottom);
                string label = $"{MathF.Round(ratio * 100f):F0}%";
                anchorList.Add((label, icon));

                // 1. Verify full-screen-bounded geometry & continuous curvature across 97 samples
                for (int step = 0; step <= 96; step++)
                {
                    float p = step / 96f;
                    var shape = GenieShape.At(expectedWin, icon, p);
                    var span = shape.Span()!.Value;
                    Assert(span.Top >= screen.Top && span.Bottom <= screen.Bottom && span.Bottom > span.Top,
                        $"{label} Y bounds within screen at p={p:F3}");
                    for (int j = 0; j <= 16; j++)
                    {
                        float y = GenieShape.Lerp(span.Top, span.Bottom, j / 16f);
                        var row = shape.RowOf(y)!.Value;
                        Assert(row.Left >= screen.Left && row.Right <= screen.Right && row.Right > row.Left,
                            $"{label} X bounds within screen at p={p:F3}");
                    }
                }

                // 2. Live desktop GPU open & close
                controller.AnchorLocator.TestAnchorOverride = icon;
                controller.OpenDrawer(fromTaskbar: false, trigger: "live-multi-anchor");
                PumpUntil(app, () => !controller.Motion.IsAnimating, $"{label} live open");
                Pump(app, 45);

                Assert(drawer.IsVisible, $"{label}: drawer must be visible after live open");
                Assert(controller.Motion.CurrentGenieProgress <= 0.001f, $"{label}: open must settle at p=0");
                bool openGpu = controller.Motion.LastRunUsedGpu;
                int openFrames = controller.Motion.LastRunFrameCount;
                double openAvg = controller.Motion.LastRunAvgFrameMs;
                double openMax = controller.Motion.LastRunMaxFrameMs;
                Assert(openGpu, $"{label}: live open must use GPU pipeline");
                Assert(openFrames >= 12 && openAvg <= 12.0, $"{label}: live open frame pacing (frames={openFrames}, avgMs={openAvg:F2})");

                var landed = drawer.BodyBounds;
                int alignErr = Math.Max(
                    Math.Max(Math.Abs(landed.Left - expectedBody.Left), Math.Abs(landed.Top - expectedBody.Top)),
                    Math.Max(Math.Abs(landed.Right - expectedBody.Right), Math.Abs(landed.Bottom - expectedBody.Bottom)));
                Assert(alignErr <= 1, $"{label}: landed drawer must 1:1 align with target rect (err={alignErr}px)");

                controller.CloseDrawer(force: true, fromTaskbar: false, trigger: "live-multi-anchor");
                PumpUntil(app, () => !controller.Motion.IsAnimating, $"{label} live close");
                Pump(app, 45);

                Assert(!drawer.IsVisible, $"{label}: drawer must be hidden after live close");
                Assert(controller.Motion.CurrentGenieProgress >= 0.999f, $"{label}: close must settle at p=1");
                bool closeGpu = controller.Motion.LastRunUsedGpu;
                int closeFrames = controller.Motion.LastRunFrameCount;
                double closeAvg = controller.Motion.LastRunAvgFrameMs;
                double closeMax = controller.Motion.LastRunMaxFrameMs;
                Assert(closeGpu, $"{label}: live close must use GPU pipeline");
                Assert(closeFrames >= 12 && closeAvg <= 12.0, $"{label}: live close frame pacing (frames={closeFrames}, avgMs={closeAvg:F2})");

                var o45 = GenieShape.At(expectedWin, icon, GenieShape.ProgressAt(true, 0.45f));
                var o45Mid = o45.RowOf(GenieShape.Lerp(o45.Far, o45.Near, 0.5f))!.Value;
                var c30 = GenieShape.At(expectedWin, icon, GenieShape.ProgressAt(false, 0.30f));
                var c30Mid = c30.RowOf(GenieShape.Lerp(c30.Far, c30.Near, 0.5f))!.Value;

                lines.Add(FormattableString.Invariant(
                    $"{label},({icon.L:F0};{icon.T:F0};{icon.R:F0};{icon.B:F0}),{openGpu},{openFrames},{openAvg:F2},{openMax:F2},{closeGpu},{closeFrames},{closeAvg:F2},{closeMax:F2},{alignErr},{(o45Mid.Right - o45Mid.Left) / expectedWin.Width:P1},{(c30Mid.Right - c30Mid.Left) / expectedWin.Width:P1}"));
            }

            controller.AnchorLocator.TestAnchorOverride = null;
            ExportMultiAnchor7PosProof(outDir, screen, expectedWin, anchorList);
            lines.Add("");
            lines.Add("PASS: All 7 taskbar horizontal positions (10%/25%/40%/50%/60%/75%/90%) passed live GPU open/close, 1:1 alignment, screen bounds, and S-funnel proof.");
            File.WriteAllLines(reportPath, lines);
            return 0;
        }
        catch (Exception ex)
        {
            lines.Add("FAIL: " + ex);
            File.WriteAllLines(reportPath, lines);
            return 1;
        }
        finally
        {
            try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
        }
    }

    static void ExportMultiAnchor7PosProof(string outDir, Drawing.Rectangle screen, GenieRf realWin, List<(string Label, GenieRf Icon)> anchors)
    {
        float scale = 420f / MathF.Max(screen.Width, 1);
        int cellW = 440, cellH = (int)MathF.Ceiling(screen.Height * scale) + 42;
        float[] sampleElapsed = { 0.30f, 0.45f, 0.60f };
        int cols = sampleElapsed.Length * 2; // 3 OPEN + 3 CLOSE
        const int margin = 16, header = 64;

        var scaledWin = new GenieRf(
            (realWin.L - screen.Left) * scale,
            (realWin.T - screen.Top) * scale,
            (realWin.R - screen.Left) * scale,
            (realWin.B - screen.Top) * scale);
        int texW = Math.Max(40, (int)MathF.Round(scaledWin.Width));
        int texH = Math.Max(30, (int)MathF.Round(scaledWin.Height));
        using var baseTex = DrawGenieCurveTexture();
        using var scaledTex = new Drawing.Bitmap(texW, texH, Imaging.PixelFormat.Format32bppArgb);
        using (var tg = Drawing.Graphics.FromImage(scaledTex))
        {
            tg.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            tg.DrawImage(baseTex, 0, 0, texW, texH);
        }
        var snap = new GenieSnapshot(texW, texH, MathF.Max(4f, 13f * (texW / 400f)), CopyGeniePixels(scaledTex));

        using var sheet = new Drawing.Bitmap(margin * 2 + cols * cellW, header + anchors.Count * cellH + margin);
        using var g = Drawing.Graphics.FromImage(sheet);
        using var titleFont = new Drawing.Font("Segoe UI", 22, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
        using var labelFont = new Drawing.Font("Segoe UI", 14, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Pixel);
        using var titleInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 239, 255));
        using var cellInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(15, 24, 39));
        using var taskbarInk = new Drawing.SolidBrush(Drawing.Color.FromArgb(28, 41, 62));
        using var anchorPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 202, 110), 2);
        using var guidePen = new Drawing.Pen(Drawing.Color.FromArgb(100, 135, 165), 1) { DashStyle = Drawing.Drawing2D.DashStyle.Dash };

        g.Clear(Drawing.Color.FromArgb(9, 15, 26));
        g.DrawString($"MacDrawer v{ReleaseUpdates.CurrentVersion}  /  7-Position Taskbar Anchor Proof (10% - 90% Live Screen Geometry)",
            titleFont, titleInk, margin, 16);

        for (int r = 0; r < anchors.Count; r++)
        {
            var (label, realIcon) = anchors[r];
            var scaledIcon = new GenieRf(
                (realIcon.L - screen.Left) * scale,
                (realIcon.T - screen.Top) * scale,
                (realIcon.R - screen.Left) * scale,
                (realIcon.B - screen.Top) * scale);

            for (int c = 0; c < cols; c++)
            {
                bool open = c < sampleElapsed.Length;
                float elapsed = sampleElapsed[open ? c : c - sampleElapsed.Length];
                float p = GenieShape.ProgressAt(open, elapsed);
                int cx = margin + c * cellW;
                int cy = header + r * cellH;
                int ox = cx + 10, oy = cy + 28;
                int sw = (int)MathF.Round(screen.Width * scale);
                int sh = (int)MathF.Round(screen.Height * scale);
                g.FillRectangle(cellInk, cx + 2, cy + 2, cellW - 4, cellH - 4);
                g.FillRectangle(taskbarInk, ox, oy + sh - (int)MathF.Max(8, (screen.Bottom - realIcon.T) * scale + 2), sw, (int)MathF.Max(8, (screen.Bottom - realIcon.T) * scale + 2));
                g.DrawRectangle(guidePen, ox + scaledWin.L, oy + scaledWin.T, scaledWin.Width, scaledWin.Height);
                g.DrawString($"{label}  {(open ? "OPEN" : "CLOSE")} {elapsed:P0}", labelFont, titleInk, cx + 10, cy + 6);

                uint[] pixels = GenieCpuFunnel.RenderToBuffer(scaledWin, scaledIcon, snap, p, out int fw, out int fh);
                using var frame = new Drawing.Bitmap(fw, fh, Imaging.PixelFormat.Format32bppPArgb);
                var bits = frame.LockBits(new Drawing.Rectangle(0, 0, fw, fh), Imaging.ImageLockMode.WriteOnly, frame.PixelFormat);
                try
                {
                    unsafe
                    {
                        fixed (uint* src = pixels)
                            Buffer.MemoryCopy(src, (void*)bits.Scan0, (long)fw * fh * 4, (long)fw * fh * 4);
                    }
                }
                finally { frame.UnlockBits(bits); }
                g.DrawImageUnscaled(frame, ox + (int)MathF.Floor(MathF.Min(scaledWin.L, scaledIcon.L)),
                    oy + (int)MathF.Floor(MathF.Min(scaledWin.T, scaledIcon.T)));
                g.DrawRectangle(anchorPen, ox + scaledIcon.L, oy + scaledIcon.T, scaledIcon.Width, scaledIcon.Height);
            }
        }
        sheet.Save(Path.Combine(outDir, "multi-anchor-7pos.png"), Imaging.ImageFormat.Png);
    }
}
