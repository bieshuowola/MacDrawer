using System.Windows;
using System.Windows.Media;

namespace MacDrawer;

// Single-loop, VSync-locked analytical critically-damped spring driver for drag-reorder icon shifts.
// Replaces per-tile WPF DoubleAnimation allocations with zero-GC, velocity-continuous motion at native refresh rates (60–240Hz+).
internal static class ReorderSpring
{
    // Critical angular frequency (rad/s). ~28 gives a crisp, zero-overshoot launchpad-style settle (~140ms to 90%, ~205ms to 98%).
    const double Omega = 28.0;
    const double PositionEpsilon = 0.08;
    const double VelocityEpsilon = 1.5;
    internal static long GhostMoveMinIntervalTicks { get; private set; } = System.Diagnostics.Stopwatch.Frequency / 165;

    internal static void SetRefreshRate(int hz)
    {
        int clamped = Math.Clamp(hz, 60, 500);
        GhostMoveMinIntervalTicks = Math.Max(1, System.Diagnostics.Stopwatch.Frequency / clamped);
    }

    sealed class Channel
    {
        public readonly TranslateTransform Transform;
        public readonly bool IsX;
        public double Position;
        public double Velocity;
        public double Target;

        public Channel(TranslateTransform transform, bool isX, double initial, double target)
        {
            Transform = transform;
            IsX = isX;
            Position = initial;
            Target = target;
        }
    }

    static readonly List<Channel> active = new();
    static readonly Dictionary<(TranslateTransform, bool), Channel> lookup = new();
    static bool hooked;
    static TimeSpan? lastFrameTime;

    internal static void SetTarget(TranslateTransform transform, bool isX, double target, bool reducedMotion)
    {
        var key = (transform, isX);
        if (reducedMotion || !Anim.Allowed)
        {
            if (lookup.Remove(key, out var existing)) active.Remove(existing);
            SetValue(transform, isX, target);
            StopLoopIfIdle();
            return;
        }

        if (lookup.TryGetValue(key, out var ch))
        {
            if (Math.Abs(ch.Target - target) < 0.01) return;
            // Velocity-continuous retarget: keep current Position & Velocity, update Target only!
            ch.Target = target;
            EnsureLoop();
            return;
        }

        double current = isX ? transform.X : transform.Y;
        if (Math.Abs(target - current) < PositionEpsilon)
        {
            SetValue(transform, isX, target);
            return;
        }

        var created = new Channel(transform, isX, current, target);
        lookup[key] = created;
        active.Add(created);
        EnsureLoop();
    }

    internal static double GetTarget(TranslateTransform transform, bool isX)
    {
        if (lookup.TryGetValue((transform, isX), out var ch)) return ch.Target;
        return isX ? transform.X : transform.Y;
    }

    internal static bool HasDisplacement(TranslateTransform transform)
    {
        if (Math.Abs(transform.X) > 0.5 || Math.Abs(transform.Y) > 0.5) return true;
        if (lookup.TryGetValue((transform, true), out var cx) && Math.Abs(cx.Target) > 0.5) return true;
        if (lookup.TryGetValue((transform, false), out var cy) && Math.Abs(cy.Target) > 0.5) return true;
        return false;
    }

    internal static void Cancel(TranslateTransform transform)
    {
        if (lookup.Remove((transform, true), out var cx)) active.Remove(cx);
        if (lookup.Remove((transform, false), out var cy)) active.Remove(cy);
        StopLoopIfIdle();
    }

    internal static void ClearAll()
    {
        active.Clear();
        lookup.Clear();
        StopLoopIfIdle();
    }

    static void SetValue(TranslateTransform t, bool isX, double value)
    {
        if (isX) t.X = value;
        else t.Y = value;
    }

    static void EnsureLoop()
    {
        if (hooked) return;
        hooked = true;
        lastFrameTime = null;
        CompositionTarget.Rendering += OnRendering;
    }

    static void StopLoopIfIdle()
    {
        if (!hooked || active.Count > 0) return;
        hooked = false;
        lastFrameTime = null;
        CompositionTarget.Rendering -= OnRendering;
    }

    static void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs re) return;
        var frameTime = re.RenderingTime;
        if (frameTime == lastFrameTime) return;
        double dt = lastFrameTime is { } prev ? (frameTime - prev).TotalSeconds : (1.0 / 165.0);
        lastFrameTime = frameTime;
        if (dt <= 0) return;
        if (dt > 0.05) dt = 0.05;

        // Exact analytical solution for a critically-damped harmonic oscillator:
        // x(t) = target + (c1 + c2 * t) * e^(-ωt)
        // v(t) = (c2 - ω * (c1 + c2 * t)) * e^(-ωt)
        double exp = Math.Exp(-Omega * dt);
        for (int i = active.Count - 1; i >= 0; i--)
        {
            var ch = active[i];
            double delta = ch.Position - ch.Target;
            double c1 = delta;
            double c2 = ch.Velocity + Omega * delta;
            double nextDelta = (c1 + c2 * dt) * exp;
            double nextVel = (c2 - Omega * (c1 + c2 * dt)) * exp;

            if (Math.Abs(nextDelta) <= PositionEpsilon && Math.Abs(nextVel) <= VelocityEpsilon)
            {
                ch.Position = ch.Target;
                ch.Velocity = 0;
                SetValue(ch.Transform, ch.IsX, ch.Target);
                lookup.Remove((ch.Transform, ch.IsX));
                active.RemoveAt(i);
            }
            else
            {
                ch.Position = ch.Target + nextDelta;
                ch.Velocity = nextVel;
                SetValue(ch.Transform, ch.IsX, ch.Position);
            }
        }

        StopLoopIfIdle();
    }
}
