// Ported from Lucent (https://github.com/Ayoub-Yone/Lucent)
// Source: src-tauri/src/win32/genie.rs & src-tauri/src/win32/genie_funnel.rs
// MIT License — Copyright (c) 2026 Ayoub-Yone
//
// GPU-accelerated D3D11 + DirectComposition Genie funnel renderer with automatic
// fallback to Lucent's exact multi-threaded mipmapped CPU funnel renderer.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDrawer;

internal sealed class GenieSnapshot
{
    internal int Width { get; }
    internal int Height { get; }
    internal float CornerRadiusPx { get; }
    internal float DpiScale { get; }
    internal uint[] Pixels { get; } // Top-down BGRA (opaque inside rounded panel; Shader/CPU applies rounded SDF alpha)
    internal VisualFrameSample? DiagnosticBackground { get; private init; }

    // Lazy CPU mipmap chain (Lucent Snap::new) only built if CPU fallback or offline capture is used.
    List<(int W, int H, uint[] Px)>? mips;

    internal GenieSnapshot(int width, int height, float cornerRadiusPx, uint[] pixels, float dpiScale = 1.0f)
    {
        Width = width;
        Height = height;
        CornerRadiusPx = cornerRadiusPx;
        DpiScale = MathF.Max(0.5f, dpiScale);
        Pixels = pixels;
    }

    internal IReadOnlyList<(int W, int H, uint[] Px)> GetMips()
    {
        if (mips != null) return mips;
        var list = new List<(int W, int H, uint[] Px)> { (Width, Height, Pixels) };
        while (true)
        {
            var last = list[^1];
            if (last.W < 16 || last.H < 16) break;
            list.Add(Half(last.W, last.H, last.Px));
        }
        mips = list;
        return list;
    }

    // Exact port of Lucent's genie_funnel::half (2x2 box average, two channels per u32 lane).
    static (int W, int H, uint[] Px) Half(int srcW, int srcH, uint[] src)
    {
        int w = srcW / 2;
        int h = srcH / 2;
        var px = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int rowA = (2 * y) * srcW;
            int rowB = (2 * y + 1) * srcW;
            int dstRow = y * w;
            for (int x = 0; x < w; x++)
            {
                uint p0 = src[rowA + 2 * x];
                uint p1 = src[rowA + 2 * x + 1];
                uint p2 = src[rowB + 2 * x];
                uint p3 = src[rowB + 2 * x + 1];
                uint lo = (p0 & 0x00FF00FFu) + (p1 & 0x00FF00FFu) + (p2 & 0x00FF00FFu) + (p3 & 0x00FF00FFu);
                uint hi = ((p0 >> 8) & 0x00FF00FFu) + ((p1 >> 8) & 0x00FF00FFu) + ((p2 >> 8) & 0x00FF00FFu) + ((p3 >> 8) & 0x00FF00FFu);
                px[dstRow + x] = ((lo >> 2) & 0x00FF00FFu) | (((hi >> 2) & 0x00FF00FFu) << 8);
            }
        }
        return (w, h, px);
    }

    /// <summary>
    /// Captures the live visible drawer directly from the desktop compositor (preserving real HostGlass blur).
    /// </summary>
    internal static GenieSnapshot? CaptureLiveScreen(Native.Rect bodyRect, float cornerRadiusPx, double dpiScale = 1.0)
    {
        int w = bodyRect.Right - bodyRect.Left;
        int h = bodyRect.Bottom - bodyRect.Top;
        if (w <= 0 || h <= 0) return null;
        var bg = CaptureScreenPixels(bodyRect.Left, bodyRect.Top, w, h, captureLayered: true);
        if (bg == null) return null;
        return new GenieSnapshot(w, h, cornerRadiusPx, bg, (float)dpiScale);
    }

    /// <summary>
    /// Captures a high-fidelity opening snapshot before the drawer window is visible:
    /// captures desktop pixels behind the target rect, applies fast separable frosted blur
    /// calibrated to Windows HostBackdropBrush luminosity, and composites the WPF drawer UI on top.
    /// </summary>
    internal static GenieSnapshot? CaptureForOpen(FrameworkElement visual, Native.Rect bodyRect, double dpiScale,
        float cornerRadiusPx, bool darkTheme, bool preserveDiagnosticBackground = false)
    {
        int w = bodyRect.Right - bodyRect.Left;
        int h = bodyRect.Bottom - bodyRect.Top;
        if (w <= 0 || h <= 0) return null;

        // 1. Capture screen behind target drawer position with extra blur margin so top/side
        //    edges sample real outside windows (matching Windows 11 HostBackdropBrush) instead
        //    of clamping to interior pixels.
        int blurPad = Math.Clamp((int)Math.Ceiling(48.0 * dpiScale), 32, 96);
        uint[]? pixels = CaptureBlurredBodyPixels(bodyRect.Left, bodyRect.Top, w, h, blurPad, dpiScale,
            preserveDiagnosticBackground, out var diagnosticBackground);
        if (pixels == null)
        {
            pixels = new uint[w * h];
            uint fill = darkTheme ? 0xFF1C222Eu : 0xFFE6ECF4u;
            Array.Fill(pixels, fill);
        }

        ApplyInnerSoftContourShadow(pixels, w, h, cornerRadiusPx, dpiScale);

        // 2. Render WPF drawer content (translucent glass tint + border + icons + toolbar) into premultiplied BGRA.
        try
        {
            double dipW = w / Math.Max(0.5, dpiScale);
            double dipH = h / Math.Max(0.5, dpiScale);
            if (visual.ActualWidth < 1 || visual.ActualHeight < 1 ||
                Math.Abs(visual.ActualWidth - dipW) > 0.5 || Math.Abs(visual.ActualHeight - dipH) > 0.5 ||
                !visual.IsMeasureValid || !visual.IsArrangeValid)
            {
                visual.Measure(new Size(dipW, dipH));
                visual.Arrange(new Rect(0, 0, dipW, dipH));
                visual.UpdateLayout();
            }

            double dpi = 96.0 * dpiScale;
            var rtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
            rtb.Render(visual);
            var fg = new uint[w * h];
            rtb.CopyPixels(fg, w * 4, 0);

            // 3. Premultiplied Alpha-Over composite foreground onto blurred desktop background.
            int count = w * h;
            for (int i = 0; i < count; i++)
            {
                uint f = fg[i];
                uint a = f >> 24;
                if (a == 0) continue;
                if (a == 255)
                {
                    pixels[i] = f;
                    continue;
                }
                uint invA = 255 - a;
                uint b = pixels[i];
                uint fb = f & 0xFFu, fgC = (f >> 8) & 0xFFu, fr = (f >> 16) & 0xFFu;
                uint bb = b & 0xFFu, bgC = (b >> 8) & 0xFFu, br = (b >> 16) & 0xFFu;
                uint ob = Math.Min(255u, fb + ((bb * invA + 127u) / 255u));
                uint og = Math.Min(255u, fgC + ((bgC * invA + 127u) / 255u));
                uint orC = Math.Min(255u, fr + ((br * invA + 127u) / 255u));
                pixels[i] = 0xFF000000u | (orC << 16) | (og << 8) | ob;
            }
        }
        catch (Exception ex)
        {
            Program.Log(ex);
        }

        return new GenieSnapshot(w, h, cornerRadiusPx, pixels, (float)dpiScale) { DiagnosticBackground = diagnosticBackground };
    }

    static unsafe uint[]? CaptureScreenPixels(int x, int y, int w, int h, bool captureLayered = false)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;
        nint memDc = 0, bmp = 0, old = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return null;
            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            bmp = CreateDIBSection(memDc, ref bmi, 0, out nint bits, 0, 0);
            if (bmp == 0 || bits == 0) return null;
            old = SelectObject(memDc, bmp);
            if (old == 0 || old == -1) return null;
            uint rasterOp = captureLayered ? 0x40CC0020u /* SRCCOPY | CAPTUREBLT */ : 0x00CC0020u /* SRCCOPY */;
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, x, y, rasterOp))
                return null;
            if (!GdiFlush()) return null;
            var result = new uint[w * h];
            fixed (uint* dst = result)
            {
                uint* src = (uint*)bits;
                int count = w * h;
                for (int i = 0; i < count; i++)
                    dst[i] = src[i] | 0xFF000000u;
            }
            return result;
        }
        finally
        {
            if (old != 0 && old != -1) SelectObject(memDc, old);
            if (memDc != 0) DeleteDC(memDc);
            if (bmp != 0) DeleteObject(bmp);
            ReleaseDC(0, screenDc);
        }
    }

    static uint[]? CaptureBlurredBodyPixels(int bodyLeft, int bodyTop, int w, int h, int blurPad, double dpiScale,
        bool preserveDiagnosticBackground, out VisualFrameSample? diagnosticBackground)
    {
        diagnosticBackground = null;
        int capL = bodyLeft - blurPad;
        int capT = bodyTop - blurPad;
        int capW = w + blurPad * 2;
        int capH = h + blurPad * 2;

        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        int srcL = Math.Max(capL, vs.Left);
        int srcT = Math.Max(capT, vs.Top);
        int srcR = Math.Min(capL + capW, vs.Right);
        int srcB = Math.Min(capT + capH, vs.Bottom);
        int srcW = srcR - srcL;
        int srcH = srcB - srcT;
        if (srcW <= 0 || srcH <= 0) return null;

        uint[]? raw = CaptureScreenPixels(srcL, srcT, srcW, srcH);
        if (raw == null) return null;

        uint[] padded;
        if (srcL == capL && srcT == capT && srcW == capW && srcH == capH)
        {
            padded = raw;
        }
        else
        {
            padded = new uint[capW * capH];
            int dstOffX = srcL - capL;
            int dstOffY = srcT - capT;
            for (int y = 0; y < capH; y++)
            {
                int sy = Math.Clamp(y - dstOffY, 0, srcH - 1);
                int sRow = sy * srcW;
                int dRow = y * capW;
                for (int x = 0; x < capW; x++)
                {
                    int sx = Math.Clamp(x - dstOffX, 0, srcW - 1);
                    padded[dRow + x] = raw[sRow + sx];
                }
            }
        }

        if (preserveDiagnosticBackground)
        {
            var bodyRaw = new uint[w * h];
            for (int y = 0; y < h; y++)
                Array.Copy(padded, (y + blurPad) * capW + blurPad, bodyRaw, y * w, w);
            diagnosticBackground = VisualAnimationProbe.CopyBackground(bodyRaw, w, h,
                (int)Math.Round(SoftContour.Pad * dpiScale), dpiScale);
        }

        return BlurPaddedRegion(padded, capW, capH, blurPad, blurPad, w, h);
    }

    internal static uint[] BlurPaddedRegion(uint[] padded, int padW, int padH, int cropX, int cropY, int cropW, int cropH)
    {
        ApplyFastFrostedBlur(padded, padW, padH);
        var result = new uint[cropW * cropH];
        for (int y = 0; y < cropH; y++)
            Array.Copy(padded, (y + cropY) * padW + cropX, result, y * cropW, cropW);
        return result;
    }

    // Fast 1/4-resolution 4x4 box-downsampled 3-pass separable blur (~1.5ms for 900x500)
    // to approximate Windows Acrylic host backdrop without high-contrast text aliasing.
    internal static void ApplyFastFrostedBlur(uint[] px, int w, int h)
    {
        int sw = Math.Max(1, w / 4);
        int sh = Math.Max(1, h / 4);
        var small = new uint[sw * sh];
        for (int y = 0; y < sh; y++)
        {
            int y0 = y * 4;
            int y1 = Math.Min(h, y0 + 4);
            int dstRow = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int x0 = x * 4;
                int x1 = Math.Min(w, x0 + 4);
                int rSum = 0, gSum = 0, bSum = 0, cnt = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    int sRow = sy * w;
                    for (int sx = x0; sx < x1; sx++)
                    {
                        uint c = px[sRow + sx];
                        bSum += (int)(c & 0xFFu);
                        gSum += (int)((c >> 8) & 0xFFu);
                        rSum += (int)((c >> 16) & 0xFFu);
                        cnt++;
                    }
                }
                small[dstRow + x] = 0xFF000000u | ((uint)(rSum / cnt) << 16) | ((uint)(gSum / cnt) << 8) | (uint)(bSum / cnt);
            }
        }

        var tmp = new uint[sw * sh];
        const int radius = 6;
        for (int pass = 0; pass < 3; pass++)
        {
            // Horizontal pass
            for (int y = 0; y < sh; y++)
            {
                int row = y * sw;
                int rSum = 0, gSum = 0, bSum = 0, cnt = 0;
                for (int x = -radius; x <= radius; x++)
                {
                    uint c = small[row + Math.Clamp(x, 0, sw - 1)];
                    bSum += (int)(c & 0xFF); gSum += (int)((c >> 8) & 0xFF); rSum += (int)((c >> 16) & 0xFF); cnt++;
                }
                for (int x = 0; x < sw; x++)
                {
                    tmp[row + x] = 0xFF000000u | ((uint)(rSum / cnt) << 16) | ((uint)(gSum / cnt) << 8) | (uint)(bSum / cnt);
                    uint add = small[row + Math.Clamp(x + radius + 1, 0, sw - 1)];
                    uint rem = small[row + Math.Clamp(x - radius, 0, sw - 1)];
                    bSum += (int)(add & 0xFF) - (int)(rem & 0xFF);
                    gSum += (int)((add >> 8) & 0xFF) - (int)((rem >> 8) & 0xFF);
                    rSum += (int)((add >> 16) & 0xFF) - (int)((rem >> 16) & 0xFF);
                }
            }
            // Vertical pass
            for (int x = 0; x < sw; x++)
            {
                int rSum = 0, gSum = 0, bSum = 0, cnt = 0;
                for (int y = -radius; y <= radius; y++)
                {
                    uint c = tmp[Math.Clamp(y, 0, sh - 1) * sw + x];
                    bSum += (int)(c & 0xFF); gSum += (int)((c >> 8) & 0xFF); rSum += (int)((c >> 16) & 0xFF); cnt++;
                }
                for (int y = 0; y < sh; y++)
                {
                    small[y * sw + x] = 0xFF000000u | ((uint)(rSum / cnt) << 16) | ((uint)(gSum / cnt) << 8) | (uint)(bSum / cnt);
                    uint add = tmp[Math.Clamp(y + radius + 1, 0, sh - 1) * sw + x];
                    uint rem = tmp[Math.Clamp(y - radius, 0, sh - 1) * sw + x];
                    bSum += (int)(add & 0xFF) - (int)(rem & 0xFF);
                    gSum += (int)((add >> 8) & 0xFF) - (int)((rem >> 8) & 0xFF);
                    rSum += (int)((add >> 16) & 0xFF) - (int)((rem >> 16) & 0xFF);
                }
            }
        }

        // Keep 1.0x blurred desktop luminosity to match Windows 11 HostBackdropBrush directly.

        // Bilinear upsample back to full resolution
        for (int y = 0; y < h; y++)
        {
            float fy = (y + 0.5f) * sh / h - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int y1 = Math.Min(sh - 1, y0 + 1);
            uint ty = (uint)Math.Clamp((int)((fy - y0) * 256f), 0, 256);
            int dstRow = y * w;
            int sRow0 = y0 * sw, sRow1 = y1 * sw;
            for (int x = 0; x < w; x++)
            {
                float fx = (x + 0.5f) * sw / w - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int x1 = Math.Min(sw - 1, x0 + 1);
                uint tx = (uint)Math.Clamp((int)((fx - x0) * 256f), 0, 256);
                uint top = GenieCpuFunnel.Mix(small[sRow0 + x0], small[sRow0 + x1], tx);
                uint bot = GenieCpuFunnel.Mix(small[sRow1 + x0], small[sRow1 + x1], tx);
                px[dstRow + x] = GenieCpuFunnel.Mix(top, bot, ty) | 0xFF000000u;
            }
        }
    }

    static void ApplyInnerSoftContourShadow(uint[] pixels, int w, int h, float cornerRadiusPx, double dpiScale)
    {
        int marginPx = Math.Min(Math.Min(w, h) / 2, (int)Math.Ceiling(20.0 * dpiScale) + 2);
        if (marginPx == 0) return;

        float halfW = w * 0.5f, halfH = h * 0.5f;
        float r = MathF.Min(cornerRadiusPx, MathF.Min(halfW, halfH));
        float scale = (float)dpiScale;
        // Straight edges share the same profile at each half-pixel distance.
        Span<double> straightEdge = marginPx <= 256 ? stackalloc double[marginPx] : new double[marginPx];
        for (int i = 0; i < marginPx; i++)
            straightEdge[i] = 1.0 - ShadowAlpha(-(i + 0.5f) / scale);

        for (int y = 0; y < h; y++)
        {
            float dy = MathF.Abs(y + 0.5f - halfH) - halfH;
            int row = y * w;
            bool skipMiddle = y >= marginPx && y < h - marginPx;
            for (int x = 0; x < w; x++)
            {
                if (skipMiddle && x == marginPx) x = w - marginPx;

                float dx = MathF.Abs(x + 0.5f - halfW) - halfW;
                double remaining;
                if (dx > -r && dy > -r)
                {
                    float qx = dx + r, qy = dy + r;
                    float distPx = MathF.Sqrt(qx * qx + qy * qy) - r;
                    if (distPx > 0) continue;
                    remaining = 1.0 - ShadowAlpha(distPx / scale);
                }
                else
                {
                    remaining = straightEdge[Math.Clamp((int)-MathF.Max(dx, dy), 0, marginPx - 1)];
                }

                if (remaining == 1.0) continue;
                uint pixel = pixels[row + x];
                uint blue = (uint)((pixel & 0xFFu) * remaining + 0.5);
                uint green = (uint)(((pixel >> 8) & 0xFFu) * remaining + 0.5);
                uint red = (uint)(((pixel >> 16) & 0xFFu) * remaining + 0.5);
                pixels[row + x] = (pixel & 0xFF000000u) | (red << 16) | (green << 8) | blue;
            }
        }

        static double ShadowAlpha(float distDip) => distDip > -20.0f
            ? Math.Clamp((NormalCdf((distDip + 6.0) / (14.0 / 3.0)) -
                          NormalCdf((distDip - 6.0) / (14.0 / 3.0))) * 0.24, 0.0, 1.0)
            : 0.0;

        // Same normal CDF approximation as SoftContour.
        static double NormalCdf(double x)
        {
            double sign = x < 0 ? -1 : 1;
            x = Math.Abs(x) / Math.Sqrt(2);
            double t = 1 / (1 + .3275911 * x);
            double erf = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - .284496736) * t + .254829592) * t * Math.Exp(-x * x);
            return .5 * (1 + sign * erf);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dst, int x, int y, int cx, int cy, nint src, int x1, int y1, uint rop);
}

internal interface IGenieFunnelSurface : IDisposable
{
    bool IsGpuAccelerated { get; }
    nint OverlayHwnd { get; }
    int OriginX { get; }
    int OriginY { get; }
    int SurfaceWidth { get; }
    int SurfaceHeight { get; }
    void Show(bool flush = true, bool cloaked = false);
    void Hide();
    void RenderFrame(float progress, float opacityMultiplier = 1.0f, float shadowMultiplier = 1.0f);
}

internal static class GenieOverlayWindow
{
    delegate nint WndProcDelegate(nint hwnd, uint msg, nint wp, nint lp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WndClassW
    {
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WndClassW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint DefWindowProcW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] static extern nint LoadCursorW(nint inst, nint name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(nint hwnd, int cmd);

    internal const string ClassName = "MacDrawerGenieOverlay";
    static readonly WndProcDelegate ProcPin = OverlayWndProc;
    static bool registered;

    static nint OverlayWndProc(nint hwnd, uint msg, nint wp, nint lp)
    {
        if (msg == 0x0084 /* WM_NCHITTEST */) return new nint(-1 /* HTTRANSPARENT */);
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    internal static nint Create(int x, int y, int w, int h, uint exStyle)
    {
        nint inst = GetModuleHandleW(null);
        if (!registered)
        {
            var wc = new WndClassW
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ProcPin),
                hInstance = inst,
                hCursor = LoadCursorW(0, 32512),
                lpszClassName = ClassName
            };
            RegisterClassW(ref wc);
            registered = true;
        }
        nint hwnd = CreateWindowExW(exStyle, ClassName, "", 0x80000000u /* WS_POPUP */, x, y, w, h, 0, 0, inst, 0);
        if (hwnd != 0)
        {
            int disableTransitions = 1;
            Native.DwmSetWindowAttribute(hwnd, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disableTransitions, 4);
        }
        return hwnd;
    }
}

/// <summary>
/// GPU-accelerated D3D11 + DXGI Flip-Model SwapChain + DirectComposition Genie funnel surface.
/// Evaluates the GenieShape row mapping in HLSL with hardware mipmap filtering.
/// </summary>
internal sealed unsafe class GenieGpuFunnel : IGenieFunnelSurface
{
    const string HlslSource = @"
cbuffer GenieParams : register(b0) {
    float4 winRect;     // w.L, w.T, w.R, w.B (in solved space)
    float4 iconRect;    // i.L, i.T, i.R, i.B (in solved space)
    float4 shapeData;   // near, far, bend, upperPull
    float4 overlayInfo; // originX, originY, opacity, flipped
    float4 snapInfo;    // srcW, srcH, cornerRadiusPx, dpiScale
    float4 shadowInfo;  // shadowStrength, padPx, 0, 0
};

Texture2D srcTex : register(t0);
SamplerState srcSamp : register(s0);

struct VSOut {
    float4 pos : SV_POSITION;
};

VSOut VS(uint id : SV_VertexID) {
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

// Matches SoftContour.cs Gaussian CDF shadow profile exactly so handoff has zero shadow pop.
float normalCdf(float x) {
    float signX = x < 0.0 ? -1.0 : 1.0;
    float ax = abs(x) * 0.70710678;
    float t = 1.0 / (1.0 + 0.3275911 * ax);
    float erf = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * exp(-ax * ax);
    return 0.5 * (1.0 + signX * erf);
}

float softContourAlpha(float distDip) {
    if (distDip >= 20.0) return 0.0;
    const float sigma = 4.6666667; // 14.0 / 3.0
    float v = normalCdf((distDip + 6.0) / sigma) - normalCdf((distDip - 6.0) / sigma);
    return saturate(v) * 0.24;
}

float4 PS(VSOut input) : SV_TARGET {
    float nearEdge = shapeData.x;
    float farEdge = shapeData.y;
    float bend = shapeData.z;
    float upperPull = shapeData.w;
    if (nearEdge - farEdge < 0.5) return float4(0, 0, 0, 0);

    float flipped = overlayInfo.w;
    float spanT = flipped > 0.5 ? -nearEdge : farEdge;
    float spanB = flipped > 0.5 ? -farEdge : nearEdge;

    float screenX = overlayInfo.x + input.pos.x;
    float screenY = overlayInfo.y + input.pos.y;
    float dpiScale = max(snapInfo.w, 0.5);
    float shadowStrength = shadowInfo.x;
    float shadowPadPx = shadowInfo.y;

    // Quick reject outside panel + shadow margin
    if (screenY < spanT - shadowPadPx || screenY > spanB + shadowPadPx)
        return float4(0, 0, 0, 0);

    float ySample = clamp(screenY, spanT + 0.001, spanB - 0.001);
    float ySolved = flipped > 0.5 ? -ySample : ySample;
    float a = saturate((ySolved - farEdge) / (nearEdge - farEdge));

    // Match GenieShape.Pinch. Funnel converges with quintic smootherstep into a vertical neck inside the icon.
    float funnelEnd = winRect.y + max(lerp(iconRect.y, iconRect.w, 0.15) - winRect.y, 1.0);
    float s = saturate((ySolved - winRect.y) / (funnelEnd - winRect.y));
    float rs = s <= 0.5 ? s : 1.0 - s;
    float p5 = rs * rs * rs * (rs * (6.0 * rs - 15.0) + 10.0);
    float profile = s <= 0.5 ? p5 : 1.0 - p5;
    float pinch = saturate(bend * (upperPull + (1.0 - upperPull) * profile));

    float2 edges = pinch == 1.0 ? iconRect.xz : winRect.xz + (iconRect.xz - winRect.xz) * pinch;
    float rowL = edges.x;
    float rowR = edges.y;
    float rowW = rowR - rowL;
    if (rowW < 0.25) return float4(0, 0, 0, 0);

    if (screenX < rowL - shadowPadPx || screenX > rowR + shadowPadPx)
        return float4(0, 0, 0, 0);

    float yPixelTop = screenY - 0.5;
    float coverY = saturate(min(yPixelTop + 1.0, spanB) - max(yPixelTop, spanT));
    float xPixelLeft = screenX - 0.5;
    float coverX = saturate(min(xPixelLeft + 1.0, rowR) - max(xPixelLeft, rowL));

    // Panel rounded-rect SDF in deformed screen pixel space (for both corner AA and outer shadow)
    float spanH = max(spanB - spanT, 1.0);
    float2 halfBox = float2(rowW, spanH) * 0.5;
    float radScale = min(rowW / max(snapInfo.x, 1.0), spanH / max(snapInfo.y, 1.0));
    float radScreen = min(snapInfo.z * radScale, min(halfBox.x, halfBox.y));
    float2 pScreen = float2(screenX - (rowL + halfBox.x), screenY - (spanT + halfBox.y));
    float2 qScreen = abs(pScreen) - (halfBox - radScreen);
    float distScreen = length(max(qScreen, 0.0)) + min(max(qScreen.x, qScreen.y), 0.0) - radScreen;

    // Outer contour shadow (pure black premultiplied)
    float shadowA = 0.0;
    if (shadowStrength > 0.001 && distScreen > -0.5) {
        float distDip = max(distScreen, 0.0) / dpiScale;
        shadowA = softContourAlpha(distDip) * shadowStrength * overlayInfo.z;
    }

    float bodyA = 0.0;
    float3 bodyRgb = float3(0, 0, 0);
    if (coverX > 0.0 && coverY > 0.0) {
        float uTex = saturate((screenX - rowL) / rowW);
        float vTex = flipped > 0.5 ? (1.0 - a) : a;
        float4 col = srcTex.Sample(srcSamp, float2(uTex, vTex));

        float2 halfSrc = snapInfo.xy * 0.5;
        float radSrc = min(snapInfo.z, min(halfSrc.x, halfSrc.y));
        float2 pSrc = float2(uTex, vTex) * snapInfo.xy - halfSrc;
        float2 qSrc = abs(pSrc) - (halfSrc - radSrc);
        float distSrc = length(max(qSrc, 0.0)) + min(max(qSrc.x, qSrc.y), 0.0) - radSrc;
        float cornerAlpha = saturate(0.5 - distSrc);

        bodyA = saturate(cornerAlpha * coverX * coverY * overlayInfo.z);
        bodyRgb = col.rgb * bodyA;
    }

    // Premultiplied Alpha-Over: panel body over black outer shadow
    float outA = saturate(bodyA + shadowA * (1.0 - bodyA));
    return float4(bodyRgb, outA);
}
";

    [StructLayout(LayoutKind.Sequential)]
    struct GenieConstantBuffer
    {
        public float WinL, WinT, WinR, WinB;
        public float IconL, IconT, IconR, IconB;
        public float Near, Far, Bend, UpperPull;
        public float OriginX, OriginY, Opacity, Flipped;
        public float SrcW, SrcH, CornerRadiusPx, DpiScale;
        public float ShadowStrength, ShadowPadPx, Pad2, Pad3;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SwapChainDesc1
    {
        public uint Width, Height, Format;
        public int Stereo;
        public uint SampleCount, SampleQuality;
        public uint BufferUsage, BufferCount;
        public uint Scaling, SwapEffect, AlphaMode, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ShaderResourceViewDesc
    {
        public uint Format;
        public uint ViewDimension;
        public uint MostDetailedMip;
        public uint MipLevels;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BufferDesc
    {
        public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SamplerDesc
    {
        public uint Filter, AddressU, AddressV, AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy, ComparisonFunc;
        public float Border0, Border1, Border2, Border3;
        public float MinLOD, MaxLOD;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Viewport
    {
        public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
    }

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        uint* featureLevels, uint featureLevelCount, uint sdkVersion,
        out nint device, out uint featureLevel, out nint context);

    [DllImport("dcomp.dll")]
    static extern int DCompositionCreateDevice(nint dxgiDevice, ref Guid iid, out nint dcompDevice);

    [DllImport("d3dcompiler_47.dll")]
    static extern int D3DCompile(byte* srcData, nuint srcSize, nint sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errorMsgs);

    static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");

    static readonly object ShaderLock = new();
    static byte[]? cachedVsBytecode;
    static byte[]? cachedPsBytecode;
    static bool shaderCompileFailed;
    // Composition swap-chain creation retains a shared Section and Mutant on some drivers.
    // Lease a single chain and resize its buffers when the overlay extent changes.
    static nint sharedDevice, sharedContext, sharedSwapChain;
    static int sharedWidth, sharedHeight, gpuInUse;
    static volatile bool shuttingDown;

    internal static int LastDeviceRemovedHr { get; private set; }
    internal static bool LastDeviceRecreated { get; private set; }
    internal static bool LastSwapChainResized { get; private set; }

    // Each render thread owns its attempt telemetry, including failed GPU initialization.
    [ThreadStatic] static int attemptRemovedHr;
    [ThreadStatic] static bool attemptRecreated, attemptResized;
    internal static (int RemovedHr, bool Recreated, bool Resized) AttemptDiagnostics =>
        (attemptRemovedHr, attemptRecreated, attemptResized);

    readonly nint hwnd;
    readonly GenieRf win;
    readonly GenieRf icon;
    readonly float srcW, srcH, cornerRadiusPx, dpiScale, shadowPadPx;
    nint device, context, swapChain, rtv, dcompDevice, dcompTarget, dcompVisual;
    nint vs, ps, cb, srcTex, srcSrv, sampler;
    bool disposed, visible, deviceLost;

    public bool IsGpuAccelerated => true;
    public nint OverlayHwnd => hwnd;
    public int OriginX { get; }
    public int OriginY { get; }
    public int SurfaceWidth { get; }
    public int SurfaceHeight { get; }

    GenieGpuFunnel(nint hwnd, int ox, int oy, int w, int h, GenieRf win, GenieRf icon, GenieSnapshot snap, float shadowPadPx)
    {
        this.hwnd = hwnd;
        OriginX = ox;
        OriginY = oy;
        SurfaceWidth = w;
        SurfaceHeight = h;
        this.win = win;
        this.icon = icon;
        srcW = snap.Width;
        srcH = snap.Height;
        cornerRadiusPx = snap.CornerRadiusPx;
        dpiScale = snap.DpiScale;
        this.shadowPadPx = shadowPadPx;
    }

    internal static GenieGpuFunnel? TryCreate(GenieRf win, GenieRf icon, GenieSnapshot snap)
    {
        attemptRemovedHr = 0;
        attemptRecreated = attemptResized = false;
        if (!EnsureShaders(out var vsBytes, out var psBytes)) return null;

        int shadowPad = (int)MathF.Ceiling((float)(SoftContour.Pad * snap.DpiScale));
        int ox = (int)MathF.Floor(MathF.Min(win.L, icon.L)) - shadowPad;
        int oy = (int)MathF.Floor(MathF.Min(win.T, icon.T)) - shadowPad;
        int rx = (int)MathF.Ceiling(MathF.Max(win.R, icon.R)) + shadowPad;
        int by = (int)MathF.Ceiling(MathF.Max(win.B, icon.B)) + shadowPad;
        int w = rx - ox;
        int h = by - oy;
        if (w <= 0 || h <= 0 || shuttingDown || Interlocked.CompareExchange(ref gpuInUse, 1, 0) != 0)
            return null;

        // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_NOREDIRECTIONBITMAP
        const uint exStyle = 0x00000008u | 0x00000080u | 0x08000000u | 0x00000020u | 0x00200000u;
        nint hwnd = 0;
        GenieGpuFunnel? surface = null;
        try
        {
            if (shuttingDown) return null;
            hwnd = GenieOverlayWindow.Create(ox, oy, w, h, exStyle);
            if (hwnd == 0) return null;
            surface = new GenieGpuFunnel(hwnd, ox, oy, w, h, win, icon, snap, shadowPad);
            surface.InitializeD3D(w, h, vsBytes!, psBytes!, snap);
            return surface;
        }
        catch (Exception ex)
        {
            Program.Log(ex);
            surface?.Dispose();
            return null;
        }
        finally
        {
            if (surface == null)
            {
                if (hwnd != 0) GenieOverlayWindow.DestroyWindow(hwnd);
                if (shuttingDown) ReleaseSharedDevice();
                Volatile.Write(ref gpuInUse, 0);
            }
        }
    }

    void InitializeD3D(int w, int h, byte[] vsBytes, byte[] psBytes, GenieSnapshot snap)
    {
        LastDeviceRecreated = false;
        LastSwapChainResized = false;
        int removedHr = sharedDevice == 0 ? 0 :
            ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(sharedDevice, 39))(sharedDevice); // GetDeviceRemovedReason
        if (removedHr != 0)
        {
            LastDeviceRemovedHr = attemptRemovedHr = removedHr;
            ReleaseSharedDevice();
            LastDeviceRecreated = attemptRecreated = true;
        }
        bool reusedShared = sharedDevice != 0;
        try
        {
            InitializeComposition(w, h);
        }
        catch (Exception ex) when (IsDeviceLoss(ex.HResult))
        {
            LastDeviceRemovedHr = attemptRemovedHr = ex.HResult;
            DiscardDeviceAndComposition();
            if (!reusedShared) throw;

            LastDeviceRecreated = attemptRecreated = true;
            try { InitializeComposition(w, h); }
            catch (Exception retryError) when (IsDeviceLoss(retryError.HResult))
            {
                DiscardDeviceAndComposition();
                throw;
            }
        }

        InitializeFrameResources(w, h, vsBytes, psBytes, snap);
    }

    void InitializeComposition(int w, int h)
    {
        if (sharedDevice == 0)
        {
            uint* levels = stackalloc uint[] { 0xb000 /* 11_0 */, 0xa100 /* 10_1 */, 0xa000 /* 10_0 */ };
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1 /* HARDWARE */, 0, 0x20 /* BGRA_SUPPORT */,
                levels, 3, 7, out sharedDevice, out _, out sharedContext));
        }
        device = sharedDevice;
        context = sharedContext;

        nint dxgiDevice = QueryInterface(device, IID_IDXGIDevice);
        int hr;
        try
        {
            InitializeSwapChain(dxgiDevice, w, h);

            var dcompIid = IID_IDCompositionDevice;
            hr = DCompositionCreateDevice(dxgiDevice, ref dcompIid, out dcompDevice);
            Marshal.ThrowExceptionForHR(hr);

            // IDCompositionDevice::CreateTargetForHwnd (vtable 6)
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, int, out nint, int>)Vtbl(dcompDevice, 6))(dcompDevice, hwnd, 1, out dcompTarget);
            Marshal.ThrowExceptionForHR(hr);
            // IDCompositionDevice::CreateVisual (vtable 7)
            hr = ((delegate* unmanaged[Stdcall]<nint, out nint, int>)Vtbl(dcompDevice, 7))(dcompDevice, out dcompVisual);
            Marshal.ThrowExceptionForHR(hr);
            // IDCompositionVisual::SetContent (vtable 15)
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(dcompVisual, 15))(dcompVisual, swapChain);
            Marshal.ThrowExceptionForHR(hr);
            // IDCompositionTarget::SetRoot (vtable 3)
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(dcompTarget, 3))(dcompTarget, dcompVisual);
            Marshal.ThrowExceptionForHR(hr);
            // IDCompositionDevice::Commit (vtable 3)
            hr = ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(dcompDevice, 3))(dcompDevice);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally { Release(ref dxgiDevice); }
    }

    void DiscardDeviceAndComposition()
    {
        Release(ref dcompVisual);
        Release(ref dcompTarget);
        Release(ref dcompDevice);
        ReleaseSharedDevice();
        device = context = swapChain = 0;
        deviceLost = false;
    }

    void InitializeSwapChain(nint dxgiDevice, int w, int h)
    {
        if (sharedSwapChain != 0)
        {
            if (sharedWidth != w || sharedHeight != h)
            {
                // Keep the existing swap chain and its shared handles.
                int resizeResult = ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)Vtbl(sharedSwapChain, 13))(
                    sharedSwapChain, 0, (uint)w, (uint)h, 0, 0); // IDXGISwapChain::ResizeBuffers
                CheckSwapChainResult(resizeResult);
                LastSwapChainResized = attemptResized = true;
                sharedWidth = w;
                sharedHeight = h;
            }
            swapChain = sharedSwapChain;
            return;
        }

        nint adapter = 0, factory = 0;
        try
        {
            // IDXGIDevice::GetAdapter (vtable 7)
            int hr = ((delegate* unmanaged[Stdcall]<nint, out nint, int>)Vtbl(dxgiDevice, 7))(dxgiDevice, out adapter);
            Marshal.ThrowExceptionForHR(hr);
            // IDXGIObject::GetParent (vtable 6)
            var fid = IID_IDXGIFactory2;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, out nint, int>)Vtbl(adapter, 6))(adapter, &fid, out factory);
            Marshal.ThrowExceptionForHR(hr);

            var scDesc = new SwapChainDesc1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                Stereo = 0,
                SampleCount = 1,
                SampleQuality = 0,
                BufferUsage = 0x20, // DXGI_USAGE_RENDER_TARGET_OUTPUT
                BufferCount = 2,
                Scaling = 0, // DXGI_SCALING_STRETCH
                SwapEffect = 3, // DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL
                AlphaMode = 1, // DXGI_ALPHA_MODE_PREMULTIPLIED
                Flags = 0
            };
            // IDXGIFactory2::CreateSwapChainForComposition (vtable 24)
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, SwapChainDesc1*, nint, out nint, int>)Vtbl(factory, 24))(
                factory, device, &scDesc, 0, out nint created);
            if (hr < 0)
            {
                Release(ref created);
                CheckSwapChainResult(hr);
            }
            swapChain = sharedSwapChain = created;
            sharedWidth = w;
            sharedHeight = h;
        }
        finally
        {
            Release(ref factory);
            Release(ref adapter);
        }
    }

    void InitializeFrameResources(int w, int h, byte[] vsBytes, byte[] psBytes, GenieSnapshot snap)
    {
        int hr;
        // Backbuffer RTV
        nint backBuf = 0;
        try
        {
            var texIid = IID_ID3D11Texture2D;
            // IDXGISwapChain::GetBuffer (vtable 9)
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, out nint, int>)Vtbl(swapChain, 9))(swapChain, 0, &texIid, out backBuf);
            Marshal.ThrowExceptionForHR(hr);
            // ID3D11Device::CreateRenderTargetView (vtable 9)
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, out nint, int>)Vtbl(device, 9))(device, backBuf, 0, out rtv);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Release(ref backBuf);
        }

        // Shaders
        fixed (byte* pVs = vsBytes)
        {
            // ID3D11Device::CreateVertexShader (vtable 12)
            hr = ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, nint, out nint, int>)Vtbl(device, 12))(device, pVs, (nuint)vsBytes.Length, 0, out vs);
            Marshal.ThrowExceptionForHR(hr);
        }
        fixed (byte* pPs = psBytes)
        {
            // ID3D11Device::CreatePixelShader (vtable 15)
            hr = ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, nint, out nint, int>)Vtbl(device, 15))(device, pPs, (nuint)psBytes.Length, 0, out ps);
            Marshal.ThrowExceptionForHR(hr);
        }

        // Constant buffer
        var cbDesc = new BufferDesc
        {
            ByteWidth = (uint)Marshal.SizeOf<GenieConstantBuffer>(),
            Usage = 0, // DEFAULT
            BindFlags = 0x4 // CONSTANT_BUFFER
        };
        // ID3D11Device::CreateBuffer (vtable 3)
        hr = ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, out nint, int>)Vtbl(device, 3))(device, &cbDesc, 0, out cb);
        Marshal.ThrowExceptionForHR(hr);

        // Source texture with full hardware mipmap chain
        var texDesc = new Texture2DDesc
        {
            Width = (uint)snap.Width,
            Height = (uint)snap.Height,
            MipLevels = 0, // full mip chain
            ArraySize = 1,
            Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
            SampleCount = 1,
            SampleQuality = 0,
            Usage = 0, // DEFAULT
            BindFlags = 0x8 | 0x20, // SHADER_RESOURCE | RENDER_TARGET (required for GenerateMips)
            CPUAccessFlags = 0,
            MiscFlags = 0x1 // D3D11_RESOURCE_MISC_GENERATE_MIPS
        };
        // ID3D11Device::CreateTexture2D (vtable 5)
        hr = ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, out nint, int>)Vtbl(device, 5))(device, &texDesc, 0, out srcTex);
        Marshal.ThrowExceptionForHR(hr);

        fixed (uint* pPx = snap.Pixels)
        {
            // ID3D11DeviceContext::UpdateSubresource (vtable 48)
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)Vtbl(context, 48))(
                context, srcTex, 0, 0, pPx, (uint)(snap.Width * 4), 0);
        }

        var srvDesc = new ShaderResourceViewDesc
        {
            Format = 87,
            ViewDimension = 4, // TEXTURE2D
            MostDetailedMip = 0,
            MipLevels = unchecked((uint)-1)
        };
        // ID3D11Device::CreateShaderResourceView (vtable 7)
        hr = ((delegate* unmanaged[Stdcall]<nint, nint, ShaderResourceViewDesc*, out nint, int>)Vtbl(device, 7))(device, srcTex, &srvDesc, out srcSrv);
        Marshal.ThrowExceptionForHR(hr);

        // ID3D11DeviceContext::GenerateMips (vtable 54)
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Vtbl(context, 54))(context, srcSrv);

        // Anisotropic / trilinear sampler (zero neck shimmer even at 20x squeeze)
        var sampDesc = new SamplerDesc
        {
            Filter = 0x55, // D3D11_FILTER_ANISOTROPIC
            AddressU = 3,  // CLAMP
            AddressV = 3,
            AddressW = 3,
            MipLODBias = 0f,
            MaxAnisotropy = 8,
            ComparisonFunc = 1, // NEVER
            MinLOD = 0f,
            MaxLOD = float.MaxValue
        };
        // ID3D11Device::CreateSamplerState (vtable 23)
        hr = ((delegate* unmanaged[Stdcall]<nint, SamplerDesc*, out nint, int>)Vtbl(device, 23))(device, &sampDesc, out sampler);
        Marshal.ThrowExceptionForHR(hr);
    }

    public void Show(bool flush = true, bool cloaked = false)
    {
        if (disposed || visible) return;
        visible = true;
        if (!Native.SetCloaked(hwnd, cloaked) && cloaked)
            throw new InvalidOperationException("Could not stage the Genie overlay under cloak.");
        GenieOverlayWindow.ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE */);
        if (flush) DwmVSync.DwmFlush();
    }

    public void Hide()
    {
        if (disposed || !visible) return;
        visible = false;
        Native.SetCloaked(hwnd, true);
        GenieOverlayWindow.ShowWindow(hwnd, 0 /* SW_HIDE */);
    }

    public void RenderFrame(float progress, float opacityMultiplier = 1.0f, float shadowMultiplier = 1.0f)
    {
        if (disposed) return;

        var shape = GenieShape.At(win, icon, progress);
        float alpha = GenieShape.OpacityF(progress) * Math.Clamp(opacityMultiplier, 0f, 1f);
        float shadowStrength = Math.Clamp(1.0f - progress * 1.45f, 0f, 1f) * Math.Clamp(shadowMultiplier, 0f, 1f);

        var data = new GenieConstantBuffer
        {
            WinL = shape.W.L, WinT = shape.W.T, WinR = shape.W.R, WinB = shape.W.B,
            IconL = shape.I.L, IconT = shape.I.T, IconR = shape.I.R, IconB = shape.I.B,
            Near = shape.Near, Far = shape.Far, Bend = shape.Bend, UpperPull = shape.UpperPull,
            OriginX = OriginX, OriginY = OriginY, Opacity = alpha, Flipped = shape.Flipped ? 1f : 0f,
            SrcW = srcW, SrcH = srcH, CornerRadiusPx = cornerRadiusPx, DpiScale = dpiScale,
            ShadowStrength = shadowStrength, ShadowPadPx = shadowPadPx, Pad2 = 0f, Pad3 = 0f
        };

        // Update constant buffer (vtable 48)
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)Vtbl(context, 48))(
            context, cb, 0, 0, &data, 0, 0);

        // Clear RTV to transparent (vtable 50)
        float* clear = stackalloc float[] { 0f, 0f, 0f, 0f };
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)Vtbl(context, 50))(context, rtv, clear);

        // OMSetRenderTargets (vtable 33)
        nint rtvLocal = rtv;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Vtbl(context, 33))(context, 1, &rtvLocal, 0);

        // RSSetViewports (vtable 44)
        var vp = new Viewport { TopLeftX = 0, TopLeftY = 0, Width = SurfaceWidth, Height = SurfaceHeight, MinDepth = 0, MaxDepth = 1 };
        ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)Vtbl(context, 44))(context, 1, &vp);

        // IASetPrimitiveTopology TRIANGLELIST = 4 (vtable 24)
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Vtbl(context, 24))(context, 4);

        // VSSetShader (vtable 11), PSSetShader (vtable 9)
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Vtbl(context, 11))(context, vs, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Vtbl(context, 9))(context, ps, 0, 0);

        // PSSetConstantBuffers (vtable 16), PSSetShaderResources (vtable 8), PSSetSamplers (vtable 10)
        nint cbLocal = cb, srvLocal = srcSrv, sampLocal = sampler;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Vtbl(context, 16))(context, 0, 1, &cbLocal);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Vtbl(context, 8))(context, 0, 1, &srvLocal);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Vtbl(context, 10))(context, 0, 1, &sampLocal);

        // Draw 3 fullscreen triangle vertices (vtable 13)
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)Vtbl(context, 13))(context, 3, 0);

        // IDXGISwapChain::Present (vtable 8), syncInterval = 0 (we pace with DWM VSync)
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtbl(swapChain, 8))(swapChain, 0, 0);
        CheckSwapChainResult(hr);
    }

    void CheckSwapChainResult(int hr)
    {
        if (IsDeviceLoss(hr))
        {
            deviceLost = true;
            LastDeviceRemovedHr = attemptRemovedHr = hr;
        }
        Marshal.ThrowExceptionForHR(hr);
    }

    static bool IsDeviceLoss(int hr) =>
        hr is unchecked((int)0x887A0005) or unchecked((int)0x887A0006) or unchecked((int)0x887A0007);

    internal static (byte[] Vertex, byte[] Pixel) CompileShaders()
    {
        byte[] src = Encoding.ASCII.GetBytes(HlslSource);
        return (CompileShader(src, "VS", "vs_4_0"), CompileShader(src, "PS", "ps_4_0"));
    }

    static bool EnsureShaders(out byte[]? vsBytes, out byte[]? psBytes)
    {
        lock (ShaderLock)
        {
            if (cachedVsBytecode != null && cachedPsBytecode != null)
            {
                vsBytes = cachedVsBytecode;
                psBytes = cachedPsBytecode;
                return true;
            }
            if (shaderCompileFailed)
            {
                vsBytes = psBytes = null;
                return false;
            }
            try
            {
                (cachedVsBytecode, cachedPsBytecode) = CompileShaders();
                vsBytes = cachedVsBytecode;
                psBytes = cachedPsBytecode;
                return vsBytes != null && psBytes != null;
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                shaderCompileFailed = true;
                vsBytes = psBytes = null;
                return false;
            }
        }
    }

    static byte[] CompileShader(byte[] src, string entry, string target)
    {
        nint code = 0, err = 0;
        try
        {
            fixed (byte* pSrc = src)
            {
                int hr = D3DCompile(pSrc, (nuint)src.Length, 0, 0, 0, entry, target, 0x8000 /* O3 */, 0, out code, out err);
                if (hr < 0 || code == 0)
                {
                    string msg = err != 0 ? Marshal.PtrToStringAnsi(BlobPtr(err)) ?? "" : "";
                    throw new InvalidOperationException($"D3DCompile({entry}/{target}) failed hr=0x{hr:X8}: {msg}");
                }
            }
            nint ptr = BlobPtr(code);
            nuint len = BlobSize(code);
            var bytes = new byte[(int)len];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            Release(ref err);
            Release(ref code);
        }
    }

    static nint BlobPtr(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nint>)Vtbl(blob, 3))(blob);
    static nuint BlobSize(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nuint>)Vtbl(blob, 4))(blob);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void* Vtbl(nint obj, int index) => (*(void***)obj)[index];

    static nint QueryInterface(nint obj, Guid iid)
    {
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, out nint, int>)Vtbl(obj, 0))(obj, &iid, out nint ppv);
        Marshal.ThrowExceptionForHR(hr);
        return ppv;
    }

    static void Release(ref nint obj)
    {
        if (obj != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);
            obj = 0;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        try { Hide(); } catch { }
        disposed = true;
        // Detach the swap chain from the committed tree before releasing the local COM references.
        if (dcompTarget != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(dcompTarget, 3))(dcompTarget, 0); // SetRoot
        if (dcompVisual != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(dcompVisual, 15))(dcompVisual, 0); // SetContent
        if (!deviceLost && (dcompTarget != 0 || dcompVisual != 0) &&
            ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(dcompDevice, 3))(dcompDevice) >= 0) // Commit
            ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(dcompDevice, 4))(dcompDevice); // WaitForCommitCompletion
        if (context != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(context, 110))(context); // ID3D11DeviceContext::ClearState
            ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(context, 111))(context); // ID3D11DeviceContext::Flush
        }
        Release(ref sampler);
        Release(ref srcSrv);
        Release(ref srcTex);
        Release(ref cb);
        Release(ref ps);
        Release(ref vs);
        Release(ref rtv);
        Release(ref dcompVisual);
        Release(ref dcompTarget);
        Release(ref dcompDevice);
        if (context != 0)
            ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(context, 111))(context); // Submit deferred releases before reuse.
        if (hwnd != 0) GenieOverlayWindow.DestroyWindow(hwnd);
        if (shuttingDown || deviceLost || sharedSwapChain == 0) ReleaseSharedDevice();
        Volatile.Write(ref gpuInUse, 0);
    }

    static void ReleaseSharedDevice()
    {
        Release(ref sharedSwapChain);
        Release(ref sharedContext);
        Release(ref sharedDevice);
    }

    internal static void Shutdown()
    {
        shuttingDown = true;
        if (Interlocked.CompareExchange(ref gpuInUse, 1, 0) != 0) return;
        ReleaseSharedDevice();
        Volatile.Write(ref gpuInUse, 0);
    }
}

/// <summary>
/// Exact C# port of Lucent's <c>genie_funnel::Funnel</c> (multi-threaded mipmapped CPU funnel +
/// UpdateLayeredWindowIndirect). Used as automatic fallback if D3D11/DirectComposition is unavailable
/// and for deterministic offline frame verification rendering.
/// </summary>
internal sealed unsafe class GenieCpuFunnel : IGenieFunnelSurface
{
    readonly nint hwnd;
    readonly nint dc, bmp, oldObj;
    readonly uint* bits;
    readonly GenieRf win;
    readonly GenieRf icon;
    readonly GenieSnapshot snap;
    int prevTop, prevBottom;
    bool disposed, visible;

    public bool IsGpuAccelerated => false;
    public nint OverlayHwnd => hwnd;
    public int OriginX { get; }
    public int OriginY { get; }
    public int SurfaceWidth { get; }
    public int SurfaceHeight { get; }

    GenieCpuFunnel(nint hwnd, nint dc, nint bmp, nint oldObj, uint* bits, int ox, int oy, int w, int h, GenieRf win, GenieRf icon, GenieSnapshot snap)
    {
        this.hwnd = hwnd;
        this.dc = dc;
        this.bmp = bmp;
        this.oldObj = oldObj;
        this.bits = bits;
        OriginX = ox;
        OriginY = oy;
        SurfaceWidth = w;
        SurfaceHeight = h;
        this.win = win;
        this.icon = icon;
        this.snap = snap;
        prevTop = 0;
        prevBottom = h;
    }

    internal static GenieCpuFunnel? TryCreate(GenieRf win, GenieRf icon, GenieSnapshot snap)
    {
        int ox = (int)MathF.Floor(MathF.Min(win.L, icon.L));
        int oy = (int)MathF.Floor(MathF.Min(win.T, icon.T));
        int rx = (int)MathF.Ceiling(MathF.Max(win.R, icon.R));
        int by = (int)MathF.Ceiling(MathF.Max(win.B, icon.B));
        int w = rx - ox;
        int h = by - oy;
        if (w <= 0 || h <= 0) return null;

        nint dc = CreateCompatibleDC(0);
        if (dc == 0) return null;
        var bmi = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };
        nint bmp = CreateDIBSection(dc, ref bmi, 0, out nint ptr, 0, 0);
        if (bmp == 0 || ptr == 0)
        {
            if (bmp != 0) DeleteObject(bmp);
            DeleteDC(dc);
            return null;
        }
        nint old = SelectObject(dc, bmp);
        if (old == 0 || old == -1)
        {
            DeleteDC(dc);
            DeleteObject(bmp);
            return null;
        }

        // WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT
        const uint exStyle = 0x00080000u | 0x00000008u | 0x00000080u | 0x08000000u | 0x00000020u;
        nint hwnd = GenieOverlayWindow.Create(ox, oy, w, h, exStyle);
        if (hwnd == 0)
        {
            SelectObject(dc, old);
            DeleteDC(dc);
            DeleteObject(bmp);
            return null;
        }

        return new GenieCpuFunnel(hwnd, dc, bmp, old, (uint*)ptr, ox, oy, w, h, win, icon, snap);
    }

    public void Show(bool flush = true, bool cloaked = false)
    {
        if (disposed || visible) return;
        visible = true;
        if (!Native.SetCloaked(hwnd, cloaked) && cloaked)
            throw new InvalidOperationException("Could not stage the Genie overlay under cloak.");
        GenieOverlayWindow.ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE */);
        if (flush) DwmVSync.DwmFlush();
    }

    public void Hide()
    {
        if (disposed || !visible) return;
        visible = false;
        Native.SetCloaked(hwnd, true);
        GenieOverlayWindow.ShowWindow(hwnd, 0 /* SW_HIDE */);
    }

    public void RenderFrame(float progress, float opacityMultiplier = 1.0f, float shadowMultiplier = 1.0f)
    {
        if (disposed) return;
        var (top, bottom) = RasterizeFrame(bits, SurfaceWidth, SurfaceHeight, OriginX, OriginY, win, icon, snap, progress, prevTop, prevBottom);
        int dirtyTop = Math.Max(0, Math.Min(prevTop, top));
        int dirtyBottom = Math.Min(SurfaceHeight, Math.Max(prevBottom, bottom));
        prevTop = top;
        prevBottom = Math.Max(top, bottom);

        byte alpha = (byte)Math.Clamp((int)MathF.Round(GenieShape.OpacityF(progress) * Math.Clamp(opacityMultiplier, 0f, 1f) * 255f), 0, 255);
        Present(alpha, dirtyBottom > dirtyTop ? new Native.Rect { Left = 0, Top = dirtyTop, Right = SurfaceWidth, Bottom = dirtyBottom } : null);
    }

    /// <summary>
    /// Renders a single Genie frame into a standalone BGRA buffer (used for visual proof & unit tests).
    /// </summary>
    internal static uint[] RenderToBuffer(GenieRf win, GenieRf icon, GenieSnapshot snap, float progress, out int width, out int height)
    {
        int ox = (int)MathF.Floor(MathF.Min(win.L, icon.L));
        int oy = (int)MathF.Floor(MathF.Min(win.T, icon.T));
        width = (int)MathF.Ceiling(MathF.Max(win.R, icon.R)) - ox;
        height = (int)MathF.Ceiling(MathF.Max(win.B, icon.B)) - oy;
        var buf = new uint[width * height];
        fixed (uint* p = buf)
        {
            RasterizeFrame(p, width, height, ox, oy, win, icon, snap, progress, 0, height);
            float op = GenieShape.OpacityF(progress);
            if (op < 0.999f)
            {
                for (int i = 0; i < buf.Length; i++)
                    buf[i] = Premultiply(buf[i], op);
            }
        }
        return buf;
    }

    static (int Top, int Bottom) RasterizeFrame(uint* buf, int w, int h, int originX, int originY,
        GenieRf win, GenieRf icon, GenieSnapshot snap, float progress, int prevT, int prevB)
    {
        var shape = GenieShape.At(win, icon, progress);
        var levels = snap.GetMips();
        var spanOpt = shape.Span();
        int drawT = 0, drawB = 0;
        if (spanOpt is { } sp)
        {
            drawT = Math.Max(0, (int)MathF.Floor(sp.Top - originY));
            drawB = Math.Min(h, (int)MathF.Ceiling(sp.Bottom - originY));
        }

        int lo = Math.Min(Math.Max(prevT, 0), drawT);
        int hi = Math.Max(Math.Min(prevB, h), drawB);
        if (hi <= lo) return (h, 0);

        float ox = originX, oy = originY;
        float halfW = snap.Width * 0.5f, halfH = snap.Height * 0.5f;
        float rad = MathF.Min(snap.CornerRadiusPx, MathF.Min(halfW, halfH));
        int top = h, bottom = 0;
        object boundsLock = new();

        Parallel.For(lo, hi,
            () => (T: h, B: 0),
            (row, _, local) =>
            {
                uint* line = buf + row * w;
                if (row >= prevT && row < prevB)
                    new Span<uint>(line, w).Clear();

                if (spanOpt is not { } s || row < drawT || row >= drawB)
                    return local;

                float y = oy + row;
                float coverY = Math.Clamp(MathF.Min(y + 1.0f, s.Bottom) - MathF.Max(y, s.Top), 0f, 1f);
                if (coverY <= 0f) return local;

                var rInfo = shape.RowOf(Math.Clamp(y + 0.5f, s.Top + 1e-3f, s.Bottom - 1e-3f));
                if (rInfo is not { } ri) return local;

                float l = ri.Left - ox;
                float r = ri.Right - ox;
                if (r - l < 0.25f) return local;

                float squeeze = MathF.Max(snap.Width / (r - l), snap.Height / (s.Bottom - s.Top));
                DrawRow(levels, line, w, ri.V, l, r, squeeze, coverY, snap.Width, snap.Height, rad);
                return (Math.Min(local.T, row), Math.Max(local.B, row + 1));
            },
            local =>
            {
                lock (boundsLock)
                {
                    if (local.T < top) top = local.T;
                    if (local.B > bottom) bottom = local.B;
                }
            });

        return (top, bottom);
    }

    // Exact port of Lucent's genie_funnel::draw_row with rounded-corner SDF coverage.
    internal static void DrawRow(IReadOnlyList<(int W, int H, uint[] Px)> levels, uint* line, int lineLen,
        float v, float l, float r, float squeeze, float coverY, int srcW, int srcH, float rad)
    {
        int lv = Math.Min((int)MathF.Log2(MathF.Max(1.0f, squeeze)), levels.Count - 1);
        var (lw, lh, lpx) = levels[lv];
        float sy = Math.Clamp(v * lh - 0.5f, 0f, lh - 1);
        int y0 = (int)sy;
        uint fy = (uint)((sy - y0) * 256.0f);
        int row0Off = y0 * lw;
        int row1Off = Math.Min(y0 + 1, lh - 1) * lw;

        float rowW = r - l;
        float step = lw / rowW;
        int x0 = Math.Max(0, (int)MathF.Floor(l));
        int x1 = Math.Min(lineLen, (int)MathF.Ceiling(r));
        long sx = (long)(((x0 + 0.5f - l) * step - 0.5f) * 65536.0f);
        long inc = (long)(step * 65536.0f);
        long max = (long)(lw - 1) << 16;
        int last = lw - 1;

        float py = v * srcH - srcH * 0.5f;
        float qy = MathF.Abs(py) - (srcH * 0.5f - rad);
        bool inCornerY = qy > -1.0f;
        float halfW = srcW * 0.5f;

        for (int x = x0; x < x1; x++)
        {
            long c = Math.Clamp(sx, 0L, max);
            sx += inc;
            int i = (int)(c >> 16);
            int j = Math.Min(i + 1, last);
            uint fx = (uint)((c >> 8) & 0xFF);
            uint topPx = Mix(lpx[row0Off + i], lpx[row0Off + j], fx);
            uint px = (fy == 0 ? topPx : Mix(topPx, Mix(lpx[row1Off + i], lpx[row1Off + j], fx), fy)) | 0xFF000000u;

            float cover = (x == x0 || x == x1 - 1)
                ? Math.Clamp(MathF.Min(x + 1.0f, r) - MathF.Max(x, l), 0f, 1f) * coverY
                : coverY;

            if (inCornerY && rad > 0.5f)
            {
                float uTex = Math.Clamp((x + 0.5f - l) / rowW, 0f, 1f);
                float pxSrc = uTex * srcW - halfW;
                float qx = MathF.Abs(pxSrc) - (halfW - rad);
                if (qx > -1.0f)
                {
                    float dx = MathF.Max(qx, 0f), dy = MathF.Max(qy, 0f);
                    float dist = MathF.Sqrt(dx * dx + dy * dy) + MathF.Min(MathF.Max(qx, qy), 0f) - rad;
                    cover *= Math.Clamp(0.5f - dist, 0f, 1f);
                }
            }

            line[x] = cover >= 0.999f ? px : Premultiply(px, cover);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Mix(uint a, uint b, uint f)
    {
        uint g = 256u - f;
        uint lo = ((a & 0x00FF00FFu) * g + (b & 0x00FF00FFu) * f) >> 8;
        uint hi = ((a >> 8) & 0x00FF00FFu) * g + ((b >> 8) & 0x00FF00FFu) * f;
        return (lo & 0x00FF00FFu) | (hi & 0xFF00FF00u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Premultiply(uint px, float cover)
    {
        uint f = (uint)Math.Clamp((int)MathF.Round(cover * 256.0f), 0, 256);
        uint lo = ((px & 0x00FF00FFu) * f) >> 8;
        uint hi = (((px >> 8) & 0x00FF00FFu) * f) & 0xFF00FF00u;
        return (lo & 0x00FF00FFu) | hi;
    }

    void Present(byte alpha, Native.Rect? dirty)
    {
        var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
        var pos = new Native.Point(OriginX, OriginY);
        var size = new SizeI { Cx = SurfaceWidth, Cy = SurfaceHeight };
        var src = new Native.Point(0, 0);
        Native.Rect dirtyVal = dirty.GetValueOrDefault();
        var info = new UpdateLayeredWindowInfo
        {
            cbSize = (uint)Marshal.SizeOf<UpdateLayeredWindowInfo>(),
            hdcDst = 0,
            pptDst = &pos,
            psize = &size,
            hdcSrc = dc,
            pptSrc = &src,
            crKey = 0,
            pblend = &blend,
            dwFlags = 2 /* ULW_ALPHA */,
            prcDirty = dirty.HasValue ? &dirtyVal : null
        };
        if (!UpdateLayeredWindowIndirect(hwnd, ref info))
            throw new System.ComponentModel.Win32Exception();
    }

    public void Dispose()
    {
        if (disposed) return;
        try { Hide(); } catch { }
        disposed = true;
        if (hwnd != 0) GenieOverlayWindow.DestroyWindow(hwnd);
        if (oldObj != 0 && oldObj != -1) SelectObject(dc, oldObj);
        if (dc != 0) DeleteDC(dc);
        if (bmp != 0) DeleteObject(bmp);
    }

    [StructLayout(LayoutKind.Sequential)] struct SizeI { public int Cx, Cy; }
    [StructLayout(LayoutKind.Sequential)] struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct UpdateLayeredWindowInfo
    {
        public uint cbSize; public nint hdcDst; public Native.Point* pptDst; public SizeI* psize;
        public nint hdcSrc; public Native.Point* pptSrc; public uint crKey; public BlendFunction* pblend;
        public uint dwFlags; public Native.Rect* prcDirty;
    }

    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindowIndirect(nint hwnd, ref UpdateLayeredWindowInfo info);
}
