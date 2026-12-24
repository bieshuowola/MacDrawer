// Ported from Lucent (https://github.com/Ayoub-Yone/Lucent)
// Source: src-tauri/src/win32/genie.rs & src-tauri/src/win32/genie_funnel.rs
// MIT License — Copyright (c) 2026 Ayoub-Yone

using System.Runtime.InteropServices;

namespace MacDrawer;

/// <summary>
/// Screen rectangle in physical pixels, as floats for the Genie animation maths.
/// Mirrors Lucent's <c>genie::Rf</c>.
/// </summary>
internal readonly record struct GenieRf(float L, float T, float R, float B)
{
    internal float Width => R - L;
    internal float Height => B - T;

    internal static GenieRf FromRect(Native.Rect r) => new(r.Left, r.Top, r.Right, r.Bottom);

    internal GenieRf Flip() => new(L, -B, R, -T);

    internal bool IsSane => Width >= 4f && Height >= 4f && Width < 20_000f && Height < 20_000f;
}

/// <summary>
/// Row mapping in solved space, with the anchor toward increasing Y.
/// Progress <c>p</c>: 0.0 = full drawer window at rest, 1.0 = fully poured into the taskbar icon.
/// </summary>
internal readonly struct GenieShape
{
    // Keep a small landing velocity so the upper edge keeps moving late in the opening.
    internal static readonly (float X1, float Y1, float X2, float Y2) RestoreEase = (0.25f, 0.48f, 0.70f, 0.92f);

    internal const double CloseDurationMs = 420.0;
    internal const double OpenDurationMs = 460.0;

    internal readonly bool Flipped;
    internal readonly GenieRf W;
    internal readonly GenieRf I;
    internal readonly float Near;
    internal readonly float Far;
    internal readonly float Bend;
    internal readonly float UpperPull;

    GenieShape(bool flipped, GenieRf w, GenieRf i, float near, float far, float bend, float upperPull)
    {
        Flipped = flipped;
        W = w;
        I = i;
        Near = near;
        Far = far;
        Bend = bend;
        UpperPull = upperPull;
    }

    internal static float Clamp01(float x) => x < 0f ? 0f : (x > 1f ? 1f : x);

    /// <summary>
    /// Smootherstep (C2 continuous): zero velocity and acceleration at both ends.
    /// Mirrors Lucent's <c>genie::smooth</c>.
    /// </summary>
    internal static float Smooth(float x)
    {
        x = Clamp01(x);
        return x * x * x * (x * (6.0f * x - 15.0f) + 10.0f);
    }

    internal static float Lerp(float a, float b, float t) => t == 1f ? b : a + (b - a) * t;

    // The reflected evaluation avoids cancellation as the quintic settles at 1.
    static float Settle(float x) => x <= 0.5f ? Smooth(x) : 1f - Smooth(1f - x);

    /// <summary>
    /// CSS <c>cubic-bezier(x1, y1, x2, y2)</c> evaluated at <c>x</c> (0..1), solved by 24-step bisection.
    /// Mirrors Lucent's <c>genie::bezier</c>.
    /// </summary>
    internal static float Bezier((float X1, float Y1, float X2, float Y2) c, float x)
    {
        if (x <= 0.0f || x >= 1.0f) return Clamp01(x);

        static float At(float t, float a, float b)
        {
            float u = 1.0f - t;
            return 3.0f * u * u * t * a + 3.0f * u * t * t * b + t * t * t;
        }

        float lo = 0.0f, hi = 1.0f;
        for (int k = 0; k < 24; k++)
        {
            float mid = 0.5f * (lo + hi);
            if (At(mid, c.X1, c.X2) < x) lo = mid;
            else hi = mid;
        }
        return At(0.5f * (lo + hi), c.Y1, c.Y2);
    }

    /// <summary>
    /// Inverse of <see cref="Bezier"/>: given y in [0, 1], finds x in [0, 1] such that Bezier(c, x) ~= y.
    /// Used for seamless mid-flight reversal continuity.
    /// </summary>
    internal static float InverseBezier((float X1, float Y1, float X2, float Y2) c, float y)
    {
        if (y <= 0.0f || y >= 1.0f) return Clamp01(y);
        float lo = 0.0f, hi = 1.0f;
        for (int k = 0; k < 24; k++)
        {
            float mid = 0.5f * (lo + hi);
            if (Bezier(c, mid) < y) lo = mid;
            else hi = mid;
        }
        return 0.5f * (lo + hi);
    }

    internal static float ProgressAt(bool open, float time) => open ? 1f - Bezier(RestoreEase, time) : Clamp01(time);

    internal static float TimeAt(bool open, float p) => open ? InverseBezier(RestoreEase, 1f - p) : Clamp01(p);

    /// <summary>
    /// Computes the Genie funnel geometry at progress <c>p</c> (0 = full window, 1 = inside icon).
    /// </summary>
    internal static GenieShape At(GenieRf win, GenieRf icon, float p)
    {
        p = Clamp01(p);
        bool flipped = (icon.T + icon.B) < (win.T + win.B);
        var (w, i) = flipped ? (win.Flip(), icon.Flip()) : (win, icon);
        // Form the neck early with a fast ease-out bend (C2 continuous into 1.0 at p=0.50).
        // A small undelayed term keeps the far edge moving while the rest follows smoothly.
        float near = Lerp(w.B, i.B, Settle(p / 0.44f));
        float farTime = 0.18f * p * (0.45f + 0.55f * p) + 0.82f * Settle((p - 0.18f) / 0.82f);
        float far = Lerp(w.T, i.T, p == 1f ? 1f : farTime);
        float bt = Clamp01(p / 0.50f);
        float bu = 1f - bt;
        float bend = 1f - bu * bu * bu;
        float upperPull = p * p * p * (0.38f + 0.62f * p);
        return new GenieShape(flipped, w, i, near, far, bend, upperPull);
    }

    // Match GenieGpuFunnel's HLSL. Funnel converges into a vertical neck inside the icon mouth.
    float Pinch(float solvedY)
    {
        float funnelEnd = W.T + MathF.Max(Lerp(I.T, I.B, 0.15f) - W.T, 1f);
        float s = Clamp01((solvedY - W.T) / (funnelEnd - W.T));
        float profile = Settle(s);
        return Clamp01(Bend * (UpperPull + (1f - UpperPull) * profile));
    }

    /// <summary>
    /// Screen Y span covered by the funnel at this frame: (top, bottom), or null when thinner than 0.5 px.
    /// Mirrors Lucent's <c>genie_funnel::span</c>.
    /// </summary>
    internal (float Top, float Bottom)? Span()
    {
        if (Near - Far < 0.5f) return null;
        return Flipped ? (-Near, -Far) : (Far, Near);
    }

    /// <summary>
    /// Destination row at screen Y: (source V fraction from top, left X, right X).
    /// </summary>
    internal (float V, float Left, float Right)? RowOf(float screenY)
    {
        float y = Flipped ? -screenY : screenY;
        if (Near - Far < 0.5f) return null;
        float a = (y - Far) / (Near - Far);
        if (a < 0.0f || a > 1.0f) return null;
        float pinch = Pinch(y);
        float l = Lerp(W.L, I.L, pinch);
        float r = Lerp(W.R, I.R, pinch);
        return (Flipped ? 1.0f - a : a, l, r);
    }

    /// <summary>
    /// Fade into the icon over the last 24% so the hand-off to the taskbar icon is seamless.
    /// Mirrors Lucent's <c>genie::opacity</c>.
    /// </summary>
    internal static float OpacityF(float p) => 1.0f - Smooth((Clamp01(p) - 0.76f) / 0.24f);

    internal static byte OpacityByte(float p) => (byte)Math.Clamp((int)MathF.Round(255.0f * OpacityF(p)), 0, 255);
}

internal static class DwmVSync
{
    [StructLayout(LayoutKind.Sequential)]
    struct UnsignedRatio { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    struct DwmTimingInfo
    {
        public uint cbSize;
        public UnsignedRatio rateRefresh;
        public ulong qpcRefreshPeriod;
        public UnsignedRatio rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    internal static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    static extern int DwmGetCompositionTimingInfo(nint hwnd, ref DwmTimingInfo info);

    [DllImport("kernel32.dll")]
    static extern bool QueryPerformanceCounter(out long count);

    [DllImport("kernel32.dll")]
    static extern bool QueryPerformanceFrequency(out long freq);

    /// <summary>
    /// Port of Lucent's <c>genie::next_vblank</c>: predicts the QPC timestamp of the first VBlank
    /// at least <paramref name="leadSeconds"/> from now so animation samples at actual scanout time.
    /// </summary>
    internal static bool TryGetNextVBlankTicks(double leadSeconds, out long vblankTicks, out long freq)
    {
        vblankTicks = 0;
        freq = 0;
        try
        {
            var info = new DwmTimingInfo { cbSize = (uint)Marshal.SizeOf<DwmTimingInfo>() };
            if (DwmGetCompositionTimingInfo(0, ref info) != 0) return false;
            if (!QueryPerformanceCounter(out long now) || !QueryPerformanceFrequency(out freq) || freq <= 0) return false;
            long period = (long)info.qpcRefreshPeriod;
            if (period <= 0) return false;
            long ready = now + (long)(leadSeconds * freq);
            long vblank = (long)info.qpcVBlank;
            if (vblank <= 0) return false;
            // Guard against stale qpcVBlank far behind now
            if (ready - vblank > period * 1000)
                vblank = now;
            while (vblank <= ready)
                vblank += period;
            vblankTicks = vblank;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
