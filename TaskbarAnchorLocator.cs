using System.Runtime.InteropServices;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

namespace MacDrawer;

/// <summary>
/// Resolves the physical-pixel screen rectangle of MacDrawer's pinned Windows taskbar icon
/// for accurate Genie Effect anchor targeting across DPI scaling, taskbar alignment, and multi-monitor setups.
/// Uses UI Automation with lightweight caching and cursor/fallback resolution (zero background polling).
/// </summary>
internal sealed class TaskbarAnchorLocator
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint FindWindowEx(nint parent, nint childAfter, string? cls, string? title);

    readonly object gate = new();
    GenieRf? cachedAnchor;
    GenieRf? cachedButton;
    long cachedTick;
    long lastHotzoneRefreshTick;
    volatile Native.Rect[] cachedTaskbarHotzones = Array.Empty<Native.Rect>();
    int refreshInFlight;

    /// <summary>
    /// Triggers a non-blocking background UIA lookup to warm or refresh the taskbar icon anchor cache.
    /// Safe to call on startup, TaskbarCreated, display change, or power resume.
    /// </summary>
    internal void RefreshAsync()
    {
        if (Interlocked.Exchange(ref refreshInFlight, 1) != 0) return;
        Volatile.Write(ref lastHotzoneRefreshTick, Environment.TickCount64);
        _ = Task.Run(() =>
        {
            try
            {
                RefreshHotzoneCache();
                var found = ProbeTaskbarIconViaUia();
                lock (gate)
                {
                    cachedButton = found;
                    if (found.HasValue)
                    {
                        cachedAnchor = found;
                        cachedTick = Environment.TickCount64;
                    }
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref refreshInFlight, 0);
            }
        });
    }

    internal void RefreshIfStale(long staleMs = 1000)
    {
        long age;
        bool hasAnchor;
        lock (gate)
        {
            hasAnchor = cachedAnchor is { IsSane: true };
            age = Environment.TickCount64 - cachedTick;
        }
        if (!hasAnchor || age >= staleMs)
            RefreshAsync();
    }

    internal void NotifyPointerMove(Native.Point pt)
    {
        var hotzones = cachedTaskbarHotzones;
        long now = Environment.TickCount64;
        if (!ShouldTriggerHotzoneRefresh(pt, hotzones, now, Volatile.Read(ref lastHotzoneRefreshTick)))
            return;
        RefreshAsync();
    }

    internal static bool ShouldTriggerHotzoneRefresh(Native.Point pt, Native.Rect[] hotzones, long nowTick, long lastTick, long throttleMs = 800)
    {
        if (hotzones.Length == 0 || nowTick - lastTick < throttleMs) return false;
        for (int i = 0; i < hotzones.Length; i++)
        {
            var r = hotzones[i];
            if (pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom)
                return true;
        }
        return false;
    }

    void RefreshHotzoneCache()
    {
        const int prewarmMarginPx = 96;
        var list = new List<Native.Rect>(2);
        foreach (var tray in EnumerateTaskbars())
        {
            if (Native.GetWindowRect(tray, out var r) && r.Right > r.Left && r.Bottom > r.Top)
            {
                list.Add(new Native.Rect
                {
                    Left = r.Left - prewarmMarginPx,
                    Top = r.Top - prewarmMarginPx,
                    Right = r.Right + prewarmMarginPx,
                    Bottom = r.Bottom + prewarmMarginPx
                });
            }
        }
        if (list.Count > 0) cachedTaskbarHotzones = list.ToArray();
    }

    internal void Invalidate()
    {
        lock (gate)
        {
            cachedAnchor = null;
            cachedButton = null;
            cachedTick = 0;
        }
        RefreshAsync();
    }

    internal bool HasCachedAnchor
    {
        get { lock (gate) return cachedAnchor is { IsSane: true }; }
    }

    internal string CachedAnchorSummary
    {
        get
        {
            GenieRf? uia;
            lock (gate) uia = cachedAnchor;
            return uia is { } u ? $"({u.L:F0},{u.T:F0},{u.R:F0},{u.B:F0})" : "null";
        }
    }

    internal bool IsPointNearCachedAnchor(Native.Point pt, float tolerancePx = 14f)
    {
        GenieRf? uia;
        lock (gate) uia = cachedAnchor;
        return uia is { } u && u.IsSane &&
            pt.X >= u.L - tolerancePx && pt.X <= u.R + tolerancePx &&
            pt.Y >= u.T - tolerancePx && pt.Y <= u.B + tolerancePx;
    }

    internal bool IsPointOnCachedButton(Native.Point point)
    {
        GenieRf? button;
        lock (gate) button = TestAnchorOverride ?? cachedButton;
        return button is { IsSane: true } bounds &&
            point.X >= bounds.L && point.X < bounds.R && point.Y >= bounds.T && point.Y < bounds.B;
    }

    /// <summary>
    /// Resolves the best available physical-pixel anchor rect for the drawer's Genie animation.
    /// Priority:
    /// 1. Live cursor inside taskbar (when triggered by clicking the pinned taskbar icon) aligned with UIA or icon size.
    /// 2. Cached UIA taskbar button rect (refreshed asynchronously if older than 5s).
    /// 3. Synchronous quick UIA probe if cache is empty.
    /// 4. Target monitor taskbar / bottom-center fallback aligned with the drawer.
    /// </summary>
    internal GenieRf? TestAnchorOverride { get; set; }

    internal GenieRf ResolveAnchor(Native.Rect drawerBody, Native.Rect workArea, double scale, bool triggeredFromTaskbar)
    {
        if (TestAnchorOverride is { IsSane: true } testAnchor) return testAnchor;
        GenieRf? uia;
        long age;
        lock (gate)
        {
            uia = cachedAnchor;
            age = Environment.TickCount64 - cachedTick;
        }

        // If triggered directly from a taskbar click and cursor is on a taskbar, check if UIA matches cursor.
        if (triggeredFromTaskbar && Native.GetCursorPos(out var pt) && TryGetTaskbarRectAt(pt, out var trayRect))
        {
            if (uia is { } u && pt.X >= u.L - 8 && pt.X <= u.R + 8 && pt.Y >= u.T - 8 && pt.Y <= u.B + 8)
            {
                if (age > 5000) RefreshAsync();
                return u;
            }
            // User may have dragged/reordered the pinned icon; seed cache from cursor immediately and refresh UIA in background.
            var hint = BuildCursorTaskbarIconRect(pt, trayRect, scale);
            lock (gate)
            {
                cachedAnchor = hint;
                cachedButton = null;
                cachedTick = Environment.TickCount64;
            }
            RefreshAsync();
            return hint;
        }

        if (uia is { } cached && cached.IsSane)
        {
            if (age > 8000) RefreshAsync();
            return cached;
        }

        // Cold path: try one bounded UIA probe on a background task (max 35ms) so we never stall UI.
        var probeTask = Task.Run(ProbeTaskbarIconViaUia);
        if (probeTask.Wait(35) && probeTask.Result is { } probed && probed.IsSane)
        {
            lock (gate)
            {
                cachedAnchor = probed;
                cachedButton = probed;
                cachedTick = Environment.TickCount64;
            }
            return probed;
        }
        RefreshAsync();

        // Fallback: center of the taskbar edge directly below (or adjacent to) the drawer on the target monitor.
        return BuildFallbackAnchor(drawerBody, workArea, scale);
    }

    static GenieRf BuildCursorTaskbarIconRect(Native.Point pt, Native.Rect tray, double scale)
    {
        float size = (float)Math.Clamp(Math.Round(40.0 * Math.Max(1.0, scale)), 32, 96);
        int trayW = tray.Right - tray.Left;
        int trayH = tray.Bottom - tray.Top;
        if (trayW >= trayH)
        {
            // Horizontal taskbar (bottom or top)
            float cy = (tray.Top + tray.Bottom) * 0.5f;
            float half = MathF.Min(size * 0.5f, trayH * 0.45f);
            float cx = Math.Clamp(pt.X, tray.Left + half, tray.Right - half);
            return new GenieRf(cx - half, cy - half, cx + half, cy + half);
        }
        else
        {
            // Vertical taskbar (left or right)
            float cx = (tray.Left + tray.Right) * 0.5f;
            float half = MathF.Min(size * 0.5f, trayW * 0.45f);
            float cy = Math.Clamp(pt.Y, tray.Top + half, tray.Bottom - half);
            return new GenieRf(cx - half, cy - half, cx + half, cy + half);
        }
    }

    static GenieRf BuildFallbackAnchor(Native.Rect drawerBody, Native.Rect workArea, double scale)
    {
        float half = (float)Math.Round(20.0 * Math.Max(1.0, scale));
        float cx = (drawerBody.Left + drawerBody.Right) * 0.5f;

        // Check actual primary/target taskbar rect
        foreach (var tray in EnumerateTaskbars())
        {
            if (Native.GetWindowRect(tray, out var r) && r.Right > r.Left && r.Bottom > r.Top)
            {
                if (cx >= r.Left && cx <= r.Right)
                {
                    float cy = (r.Top + r.Bottom) * 0.5f;
                    return new GenieRf(cx - half, cy - half, cx + half, cy + half);
                }
            }
        }

        float bottomY = workArea.Bottom + half;
        return new GenieRf(cx - half, bottomY - half, cx + half, bottomY + half);
    }

    static bool TryGetTaskbarRectAt(Native.Point pt, out Native.Rect rect)
    {
        foreach (var hwnd in EnumerateTaskbars())
        {
            if (Native.GetWindowRect(hwnd, out var r) && r.Contains(pt))
            {
                rect = r;
                return true;
            }
        }
        rect = default;
        return false;
    }

    static IEnumerable<nint> EnumerateTaskbars()
    {
        nint primary = FindWindowEx(0, 0, "Shell_TrayWnd", null);
        if (primary != 0) yield return primary;
        nint secondary = 0;
        while ((secondary = FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null)) != 0)
            yield return secondary;
    }

    internal static GenieRf? ProbeTaskbarIconViaUia()
    {
        var buttonCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        GenieRf? nameFallback = null;

        foreach (var trayHwnd in EnumerateTaskbars())
        {
            if (!Native.GetWindowRect(trayHwnd, out var trayRect)) continue;
            if (trayRect.Right <= trayRect.Left || trayRect.Bottom <= trayRect.Top) continue;

            AutomationElement? root;
            try { root = AutomationElement.FromHandle(trayHwnd); }
            catch { continue; }
            if (root == null) continue;

            AutomationElementCollection? buttons;
            try { buttons = root.FindAll(TreeScope.Descendants, buttonCond); }
            catch { continue; }
            if (buttons == null) continue;

            for (int i = 0; i < buttons.Count; i++)
            {
                try
                {
                    var b = buttons[i];
                    string autoId = b.Current.AutomationId ?? "";
                    string name = b.Current.Name ?? "";

                    bool exactAppId = autoId.Contains(ShellIdentity.AppUserModelId, StringComparison.OrdinalIgnoreCase);
                    bool exactName = string.Equals(name, "MacDrawer", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("MacDrawer -", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("MacDrawer（", StringComparison.OrdinalIgnoreCase);

                    if (!exactAppId && !exactName) continue;

                    var br = b.Current.BoundingRectangle;
                    if (br.IsEmpty || double.IsNaN(br.Left) || br.Width < 8 || br.Height < 8) continue;

                    // Sanity check: must overlap the taskbar rect
                    if (br.Right < trayRect.Left - 4 || br.Left > trayRect.Right + 4
                        || br.Bottom < trayRect.Top - 4 || br.Top > trayRect.Bottom + 4)
                        continue;

                    // Clamp very wide buttons to the square icon core on the left or center
                    float l = (float)br.Left;
                    float t = (float)br.Top;
                    float r = (float)br.Right;
                    float bt = (float)br.Bottom;
                    var rf = new GenieRf(l, t, r, bt);
                    if (exactAppId) return rf;
                    nameFallback ??= rf;
                }
                catch { }
            }
        }
        return nameFallback;
    }
}
