using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDrawer;

// Local sorting and multi-select ghost drag within the drawer.
// File OLE drag is engaged automatically on Ctrl/Shift or when dragging outside the drawer bounds.
internal sealed class PointerSort
{
    internal static PointerSort? Active;
    internal static bool SkipLeftButtonPollingForTest;
    internal static void CancelActive() => Active?.End(false);
    internal int Destination => destination;
    internal bool HasGap => nodes.Any(n => n.View != source && ReorderSpring.HasDisplacement(n.Shift));

    readonly FrameworkElement source;
    readonly GlassWindow window;
    readonly Func<IReadOnlyList<FrameworkElement>> elements;
    readonly ScrollViewer? scroll;
    readonly Action<IReadOnlyList<string>, string, int> commit;
    readonly Action<bool> state;
    readonly Action click;
    Action? external;
    Controller? owner;
    Func<bool>? sortAllowed;
    Action? prepare;
    bool preparing;
    IInputElement? focusBefore;
    bool reducedMotion;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    readonly List<(FrameworkElement View, Rect Bounds, Transform Original, TranslateTransform Shift, double Opacity)> nodes = new();
    readonly List<Entry> draggedEntries = new();
    readonly HashSet<string> draggedIds = new(StringComparer.Ordinal);
    internal bool IsMultiDrag => draggedEntries.Count > 1;
    internal bool IsDraggingDrawer => started && !ended && owner != null;
    internal nint GhostHandle => ghost is { IsVisible: true } g ? g.Handle : 0;

    Point down, offset;
    Native.Point downScreen;
    double initialScroll;
    int destination = -1;
    bool started, moved, ended, hotkey;
    GlassWindow? ghost;
    bool ghostMovePending;
    Native.Point pendingGhostPointer;
    Native.Point lastAppliedGhostPos = new(int.MinValue, int.MinValue);
    long lastGhostMoveTick;
    bool ghostFlushQueued;
    HwndSourceHook? hook;
    string? mergeHoverCandidateId;
    long mergeHoverStartedAt;
    Entry? activeMergeTarget;
    Action? finished;
    string[] scope = Array.Empty<string>();
    bool starting, releasePending;
    const int MergeHoverDwellMs = 220;

    PointerSort(FrameworkElement root, GlassWindow window, Func<IReadOnlyList<FrameworkElement>> elements, ScrollViewer? scroll,
        Action<IReadOnlyList<string>, string, int> commit, Action<bool> state, Action click, Point down, Native.Point downScreen)
    {
        source = root;
        this.window = window;
        this.elements = elements;
        this.scroll = scroll;
        this.commit = commit;
        this.state = state;
        this.click = click;
        this.down = down;
        this.downScreen = downScreen;
        timer.Tick += (_, _) => Update(autoScroll: true);
    }

    bool ExceededScreenDragThreshold(Native.Point cur)
    {
        double threshold = Math.Max(5, SystemParameters.MinimumHorizontalDragDistance);
        double scale = PresentationSource.FromVisual(window) != null ? Math.Max(1, VisualTreeHelper.GetDpi(window).DpiScaleX) : 1;
        double dx = cur.X - downScreen.X, dy = cur.Y - downScreen.Y;
        return dx * dx + dy * dy >= (threshold * scale) * (threshold * scale);
    }

    bool ExceededDragThreshold(Point surfacePos)
    {
        double threshold = Math.Max(5, SystemParameters.MinimumHorizontalDragDistance);
        if ((surfacePos - down).Length >= threshold) return true;
        return Native.GetCursorPos(out var cur) && ExceededScreenDragThreshold(cur);
    }

    internal static void Attach(FrameworkElement root, GlassWindow? window, Func<bool> allowed, Func<IReadOnlyList<FrameworkElement>> elements,
        Func<ScrollViewer?>? scroll, Action<IReadOnlyList<string>, string, int> commit, Action<bool> state, Action click,
        Action? select = null, Action? external = null, Func<bool>? reduced = null, Action? prepare = null, Controller? owner = null, Func<bool>? sortAllowed = null)
    {
        root.PreviewMouseLeftButtonDown += (_, a) =>
        {
            if (!allowed() || Native.IsControlDown() || Native.IsShiftDown() || (Keyboard.Modifiers & ModifierKeys.Alt) != 0) return;
            var host = Window.GetWindow(root) as GlassWindow ?? window;
            if (host == null) return;
            Active?.End(false);
            select?.Invoke();
            Native.GetCursorPos(out var pointer);
            var session = new PointerSort(root, host, elements, scroll?.Invoke(), commit, state, click, a.GetPosition(host.Surface), pointer)
            {
                external = external,
                reducedMotion = reduced?.Invoke() == true,
                prepare = prepare,
                owner = owner,
                sortAllowed = sortAllowed
            };
            Active = session;
            if (!root.CaptureMouse() && !session.CaptureOnFlatSurface()) session.End(false);
            a.Handled = true;
        };
        root.PreviewMouseMove += (_, a) =>
        {
            if (Active is not { } s || s.source != root) return;
            a.Handled = true;
            if (a.LeftButton != MouseButtonState.Pressed) { s.End(false); return; }
            if (!s.started && s.ExceededDragThreshold(a.GetPosition(s.window.Surface))) { s.moved = true; s.Start(); }
            if (s.started) { s.moved = true; s.Update(); }
        };
        root.PreviewMouseLeftButtonUp += (_, a) =>
        {
            if (Active is not { } s || s.source != root) return;
            a.Handled = true;
            if (s.ExceededDragThreshold(a.GetPosition(s.window.Surface))) s.moved = true;
            s.End(s.started || new Rect(root.RenderSize).Contains(a.GetPosition(root)));
        };
        root.PreviewMouseRightButtonDown += (_, _) => { if (Active is { } s && s.source == root) s.End(false); };
        root.LostMouseCapture += (_, _) => { if (Active is { } s && s.source == root && !s.preparing) s.End(false); };
        root.Unloaded += (_, _) =>
        {
            if (Active is not { } s || s.source != root || s.preparing) return;
            if (s.window.IsVisible && s.window.Surface is { } surface && root.IsDescendantOf(surface)) return;
            s.End(false);
        };
    }

    bool CaptureOnFlatSurface()
    {
        if (prepare == null) return false;
        preparing = true;
        try
        {
            prepare();
            window.UpdateLayout();
            if (window.Surface is not { } surface || !source.IsDescendantOf(surface)) return false;
            down = surface.PointFromScreen(new Point(downScreen.X, downScreen.Y));
            return source.CaptureMouse();
        }
        finally { preparing = false; }
    }

    void Start()
    {
        if (starting || started || ended) return;
        starting = true;
        try { StartCore(); }
        catch { End(false); throw; }
        finally { starting = false; }
    }

    void StartCore()
    {
        if (ended || !window.IsVisible || window.Surface == null || (!SkipLeftButtonPollingForTest && (Native.GetAsyncKeyState(1) & 0x8000) == 0))
        {
            End(false);
            return;
        }
        focusBefore = Keyboard.FocusedElement;
        if (prepare != null && !CaptureOnFlatSurface()) { End(false); return; }
        started = true; moved = true; state(true); window.UpdateLayout(); initialScroll = scroll?.VerticalOffset ?? 0;
        if (ended) return;
        var views = elements().ToArray();
        if (!views.Contains(source) || views.Any(v => v.Tag is not Entry || !v.IsDescendantOf(window.Surface!)))
        {
            End(false);
            return;
        }
        scope = views.Select(v => ((Entry)v.Tag).Id).ToArray();
        if (scope.Distinct().Count() != scope.Length) { End(false); return; }
        foreach (var view in views)
        {
            var p = view.TransformToAncestor(window.Surface!).Transform(new Point());
            var shift = new TranslateTransform();
            var original = view.RenderTransform;
            nodes.Add((view, new Rect(p, view.RenderSize), original, shift, view.Opacity));
            var group = new TransformGroup();
            group.Children.Add(original);
            group.Children.Add(shift);
            view.RenderTransform = group;
        }

        FrameworkElement preview;
        double width = source.ActualWidth, height = source.ActualHeight;
        draggedEntries.Clear(); draggedIds.Clear();
        if (owner != null && source.Tag is Entry primary)
        {
            if (owner.Drawer != null && owner.Drawer.IsSelected(primary) && owner.Drawer.Selection.Count > 1)
            {
                draggedEntries.Add(primary);
                foreach (var item in owner.Drawer.Selection) if (item.Id != primary.Id) draggedEntries.Add(item);
            }
            else draggedEntries.Add(primary);
            foreach (var item in draggedEntries) draggedIds.Add(item.Id);

            double iconSize = owner.Layout.DrawerIcon;
            if (draggedEntries.Count == 1)
            {
                width = height = iconSize;
                preview = primary.IsAppFolder
                    ? FolderCoverVisual.Create(owner, primary.Id, width)
                    : Icons.View(owner.Icon(primary.Path, width), width);
                offset = new Point(width / 2, height / 2);
            }
            else
            {
                width = iconSize + 36; height = iconSize + 32;
                var canvas = new Grid { Width = width, Height = height };
                var cards = draggedEntries.Take(3).ToList();
                var offsets = new (double X, double Y, double Angle, double Alpha)[] { (0, 0, 0, 1.0), (6, 5, -5, 0.92), (12, 9, 6, 0.84) };
                for (int i = cards.Count - 1; i >= 0; i--)
                {
                    var (dx, dy, angle, alpha) = offsets[i];
                    var icon = Icons.View(owner.Icon(cards[i].Path, iconSize), iconSize);
                    icon.Opacity = alpha;
                    icon.HorizontalAlignment = HorizontalAlignment.Left;
                    icon.VerticalAlignment = VerticalAlignment.Top;
                    icon.Margin = new Thickness(8 + dx, 12 + dy, 0, 0);
                    icon.RenderTransformOrigin = new Point(.5, .5);
                    if (Math.Abs(angle) > 0.1) icon.RenderTransform = new RotateTransform(angle);
                    else icon.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = .38, Color = Colors.Black };
                    canvas.Children.Add(icon);
                }
                var badge = new Border
                {
                    MinWidth = 22, Height = 22, Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(11),
                    Background = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
                    BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 4, 0),
                    Child = new TextBlock { Text = draggedEntries.Count.ToString(), Foreground = Brushes.White, FontSize = 11.5, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                canvas.Children.Add(badge);
                preview = canvas;
                offset = new Point(8 + iconSize / 2, 12 + iconSize / 2);
            }
        }
        else
        {
            var dpi = VisualTreeHelper.GetDpi(source);
            var image = new System.Windows.Media.Imaging.RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX)), Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY)), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            image.Render(source); image.Freeze();
            preview = new Image { Source = image, Stretch = Stretch.Fill };
            var rect = nodes.Single(n => n.View == source).Bounds;
            offset = new Point(down.X - rect.X, down.Y - rect.Y);
        }

        var previewWindow = new GlassWindow(material: false) { Width = width, Height = height, IsHitTestVisible = false, Opacity = .94, Content = preview, Title = "MacDrawer drag preview" };
        try
        {
            new WindowInteropHelper(previewWindow).EnsureHandle();
            if (ended) return;
            var handle = previewWindow.Handle;
            Native.SetWindowLongPtr(handle, -20, (nint)(Native.GetWindowLongPtr(handle, -20).ToInt64() | 0x20));
            Native.GetCursorPos(out var initialPointer);
            MoveGhost(previewWindow, initialPointer, VisualTreeHelper.GetDpi(window));
            previewWindow.Show();
            if (ended) return;
            Native.GetCursorPos(out var currentPointer);
            MoveGhost(previewWindow, currentPointer, VisualTreeHelper.GetDpi(previewWindow));
            ghost = previewWindow;
        }
        catch (Exception error)
        {
            Program.Log(error);
            End(false);
            return;
        }
        finally { if (ghost != previewWindow) previewWindow.Close(); }

        RaiseGhost(ghost.Handle);
        if (IsMultiDrag) foreach (var n in nodes) { if (n.View.Tag is Entry item && draggedIds.Contains(item.Id)) n.View.Opacity = 0.32; }
        else source.Opacity = 0;
        hotkey = Native.RegisterHotKey(window.Handle, 0x4D17, 0, 27);
        hook = (nint h, int m, nint w, nint l, ref bool handled) => { if (m == 0x312 && (int)w == 0x4D17) { handled = true; End(false); } return 0; };
        HwndSource.FromHwnd(window.Handle).AddHook(hook);
        timer.Start();
        Update();
    }

    static bool NeedsGhostRaise(nint ghostHwnd, GlassWindow? primary, Controller? ctrl)
    {
        bool CheckSurface(GlassWindow? s) => s != null && (
            Native.IsWindowAbove(s.Handle, ghostHwnd) ||
            Native.IsWindowAbove(s.HostGlassBackdropHandle, ghostHwnd));
        return CheckSurface(primary) || CheckSurface(ctrl?.Drawer);
    }

    void QueueGhostMove(Native.Point pointer)
    {
        pendingGhostPointer = pointer;
        ghostMovePending = true;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - lastGhostMoveTick >= ReorderSpring.GhostMoveMinIntervalTicks)
        {
            FlushGhostMove();
            return;
        }
        if (ghostFlushQueued) return;
        ghostFlushQueued = true;
        window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            ghostFlushQueued = false;
            FlushGhostMove();
        }));
    }

    void FlushGhostMove()
    {
        if (!ghostMovePending || ended || ghost is not { IsVisible: true } preview) return;
        if (!window.IsVisible) { End(false); return; }
        if (!SkipLeftButtonPollingForTest && Native.GetAsyncKeyState(1) >= 0) return;
        ghostMovePending = false;
        lastGhostMoveTick = System.Diagnostics.Stopwatch.GetTimestamp();
        MoveGhost(preview, pendingGhostPointer, VisualTreeHelper.GetDpi(preview), asyncPos: true);
    }

    void MoveGhost(GlassWindow preview, Native.Point pointer, DpiScale scale, bool asyncPos = false)
    {
        var position = new Native.Point(pointer.X - (int)Math.Round(offset.X * scale.DpiScaleX), pointer.Y - (int)Math.Round(offset.Y * scale.DpiScaleY));
        bool samePos = position.X == lastAppliedGhostPos.X && position.Y == lastAppliedGhostPos.Y;
        bool raise = NeedsGhostRaise(preview.Handle, window, owner);
        if (samePos && !raise) return;
        lastAppliedGhostPos = position;
        uint asyncFlag = asyncPos ? 0x4000u : 0u; // SWP_ASYNCWINDOWPOS avoids blocking the 165Hz UI thread waiting on DWM VBlank
        if (raise) Native.SetWindowPos(preview.Handle, -1, position.X, position.Y, 0, 0, (samePos ? 0x0213u : 0x0211u) | asyncFlag);
        else Native.SetWindowPos(preview.Handle, 0, position.X, position.Y, 0, 0, 0x0215u | asyncFlag);
    }

    static void RaiseGhost(nint hwnd) => Native.SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x213);

    internal static void SurfaceRepositioned(GlassWindow surface)
    {
        if (Active?.ghost is not { IsVisible: true } preview || surface is not DrawerWindow) return;
        if (NeedsGhostRaise(preview.Handle, surface, Active.owner))
            RaiseGhost(preview.Handle);
    }

    void ResetGap()
    {
        if (destination < 0) return;
        destination = -1;
        foreach (var node in nodes)
        {
            if (node.View == source) continue;
            RetargetShift(node.Shift, isX: true, 0);
            RetargetShift(node.Shift, isX: false, 0);
        }
    }

    void RetargetShift(TranslateTransform shift, bool isX, double value)
    {
        ReorderSpring.SetTarget(shift, isX, value, reducedMotion);
    }

    // Fast cached-bounds hit tests avoid twice-per-mousemove TransformToAncestor visual-tree walks over all tiles.
    Entry? HitDropTargetCached(Point surfacePoint, double scrollDy)
    {
        foreach (var n in nodes)
        {
            if (n.View.Tag is not Entry entry || draggedIds.Contains(entry.Id)) continue;
            if (n.Bounds.Width <= 0 || n.Bounds.Height <= 0) continue;
            double cx = n.Bounds.Left + n.Bounds.Width * 0.5;
            double cy = n.Bounds.Top - scrollDy + n.Bounds.Height * 0.5;
            if (Math.Abs(surfacePoint.X - cx) <= n.Bounds.Width * 0.325 &&
                Math.Abs(surfacePoint.Y - cy) <= n.Bounds.Height * 0.325 &&
                (entry.IsAppFolder || Controller.ResolveDirectoryTarget(entry) != null))
                return entry;
        }
        return null;
    }

    Entry? HitMergeTargetCached(Point surfacePoint, double scrollDy)
    {
        if (owner != null && owner.Store.Data.ListView) return null;
        foreach (var n in nodes)
        {
            if (n.View.Tag is not Entry entry || entry.IsAppFolder || draggedIds.Contains(entry.Id) || Controller.ResolveDirectoryTarget(entry) != null) continue;
            if (n.Bounds.Width <= 0 || n.Bounds.Height <= 0) continue;
            double cx = n.Bounds.Left + n.Bounds.Width * 0.5;
            double cy = n.Bounds.Top - scrollDy + n.Bounds.Height * 0.42;
            if (Math.Abs(surfacePoint.X - cx) <= n.Bounds.Width * 0.26 &&
                Math.Abs(surfacePoint.Y - cy) <= n.Bounds.Height * 0.26)
                return entry;
        }
        return null;
    }

    void Update(bool autoScroll = false)
    {
        if (ended || !started || ghost == null) return;
        if (!window.IsVisible || window.Surface == null || !source.IsDescendantOf(window.Surface) ||
            (!SkipLeftButtonPollingForTest && !source.IsMouseCaptured))
        {
            End(false);
            return;
        }
        // The physical button can already be up while WPF's MouseUp is queued.
        // Allow one input cycle, then cancel a genuinely missing release event.
        if (!SkipLeftButtonPollingForTest && Native.GetAsyncKeyState(1) >= 0)
        {
            if (releasePending && autoScroll) End(false);
            releasePending = true;
            return;
        }
        releasePending = false;
        if (!hotkey && (Native.GetAsyncKeyState(27) & 0x8000) != 0) { End(false); return; }
        Native.GetCursorPos(out var raw);
        var p = window.Surface!.PointFromScreen(new Point(raw.X, raw.Y));
        var scale = VisualTreeHelper.GetDpi(window);
        QueueGhostMove(raw);

        if (owner != null && external != null && (Native.IsControlDown() || Native.IsShiftDown())) { End(false); external(); return; }
        if (external != null && Native.GetWindowRect(window.Handle, out var bounds))
        {
            int margin = (int)(28 * scale.DpiScaleX);
            if (raw.X < bounds.Left - margin || raw.X > bounds.Right + margin || raw.Y < bounds.Top - margin || raw.Y > bounds.Bottom + margin)
            {
                (window as DrawerWindow)?.SetDropTarget(null);
                End(false);
                external();
                return;
            }
        }

        double currentDy = (scroll?.VerticalOffset ?? 0) - initialScroll;
        if (owner != null && window is DrawerWindow drawer)
        {
            var primary = source.Tag as Entry;
            var dropTarget = HitDropTargetCached(p, currentDy);
            if (dropTarget != null && !(primary?.IsAppFolder == true && dropTarget.IsAppFolder))
            {
                ClearMergeHover(drawer);
                drawer.SetDropTarget(dropTarget);
                ResetGap();
                return;
            }
            drawer.SetDropTarget(null);

            if (!IsMultiDrag && primary != null && !primary.IsAppFolder && sortAllowed?.Invoke() != false)
            {
                var candidate = HitMergeTargetCached(p, currentDy);
                if (candidate != null)
                {
                    long now = Environment.TickCount64;
                    if (!string.Equals(mergeHoverCandidateId, candidate.Id, StringComparison.Ordinal))
                    {
                        mergeHoverCandidateId = candidate.Id;
                        mergeHoverStartedAt = now;
                        activeMergeTarget = null;
                        drawer.SetMergePreviewTarget(null);
                    }
                    else if (now - mergeHoverStartedAt >= MergeHoverDwellMs)
                    {
                        activeMergeTarget = candidate;
                        drawer.SetMergePreviewTarget(candidate);
                        ResetGap();
                        return;
                    }
                }
                else ClearMergeHover(drawer);
            }
            else ClearMergeHover(drawer);

            if (IsMultiDrag) { ResetGap(); return; }
        }

        if (autoScroll && scroll != null)
        {
            var sp = scroll.PointToScreen(new Point());
            double y = (raw.Y - sp.Y) / scale.DpiScaleY;
            if (y < 28 && y >= -10) scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 16);
            else if (y > scroll.ActualHeight - 28 && y < scroll.ActualHeight + 10) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 16);
        }
        if (sortAllowed?.Invoke() == false) { destination = -1; return; }
        double dy = (scroll?.VerticalOffset ?? 0) - initialScroll;
        var row = nodes.OrderBy(n => Math.Abs(n.Bounds.Top + n.Bounds.Height / 2 - dy - p.Y)).First().Bounds;
        int gap = nodes.FindIndex(n => Math.Abs(n.Bounds.Top - row.Top) < row.Height * .4 && p.X < n.Bounds.Left + n.Bounds.Width / 2);
        if (p.Y < nodes[0].Bounds.Top - dy) gap = 0;
        else if (p.Y > nodes[^1].Bounds.Bottom - dy) gap = nodes.Count;
        else if (gap < 0) gap = nodes.FindLastIndex(n => Math.Abs(n.Bounds.Top - row.Top) < row.Height * .4) + 1;
        int from = nodes.FindIndex(n => n.View == source);
        int index = Math.Clamp(gap - (gap > from ? 1 : 0), 0, nodes.Count - 1);
        if (index == destination) return;
        destination = index;
        var order = Enumerable.Range(0, nodes.Count).Where(i => i != from).ToList();
        order.Insert(index, from);
        for (int slot = 0; slot < order.Count; slot++)
        {
            int i = order[slot];
            if (i == from) continue;
            var n = nodes[i];
            RetargetShift(n.Shift, isX: true, nodes[slot].Bounds.X - n.Bounds.X);
            RetargetShift(n.Shift, isX: false, nodes[slot].Bounds.Y - n.Bounds.Y);
        }
    }

    void ClearMergeHover(DrawerWindow? drawer)
    {
        mergeHoverCandidateId = null;
        mergeHoverStartedAt = 0;
        activeMergeTarget = null;
        drawer?.SetMergePreviewTarget(null);
    }

    internal static void StartSeamless(FrameworkElement root, GlassWindow window, Func<IReadOnlyList<FrameworkElement>> elements,
        ScrollViewer? scroll, Action<IReadOnlyList<string>, string, int> commit, Action<bool> state, Action? external,
        bool reducedMotion, Controller owner, Func<bool>? sortAllowed, Action? finished = null)
    {
        Active?.End(false);
        if (window.Surface == null) { finished?.Invoke(); return; }
        Native.GetCursorPos(out var pointer);
        var surfacePos = window.Surface.PointFromScreen(new Point(pointer.X, pointer.Y));
        var session = new PointerSort(root, window, elements, scroll, commit, state, () => { }, surfacePos, pointer)
        {
            external = external,
            reducedMotion = reducedMotion,
            finished = finished,
            owner = owner,
            sortAllowed = sortAllowed
        };
        Active = session;
        if (!root.CaptureMouse()) { session.End(false); return; }
        session.moved = true;
        session.Start();
    }

    internal void End(bool accept)
    {
        if (ended) return;
        ended = true;
        if (Active == this) Active = null;
        timer.Stop();
        ghostMovePending = ghostFlushQueued = false;
        var preview = ghost;
        ghost = null;
        Native.GetCursorPos(out var release);
        try
        {
            try
            {
                if (hotkey) Native.UnregisterHotKey(window.Handle, 0x4D17);
                if (hook != null) HwndSource.FromHwnd(window.Handle)?.RemoveHook(hook);
                foreach (var n in nodes)
                {
                    ReorderSpring.Cancel(n.Shift);
                    n.View.RenderTransform = n.Original;
                    n.View.Opacity = n.Opacity;
                }
                if (window is DrawerWindow dw)
                {
                    dw.SetDropTarget(null);
                    ClearMergeHover(dw);
                }
            }
            finally
            {
                try { preview?.Close(); } catch (Exception error) { Program.Log(error); }
                try { if (source.IsMouseCaptured) source.ReleaseMouseCapture(); }
                finally { if (started) state(false); }
            }

            if (!accept || !window.IsVisible || window.Surface == null || !source.IsDescendantOf(window.Surface)) return;
            if (!started)
            {
                if (!moved && !ExceededScreenDragThreshold(release)) click();
                return;
            }
            if (!window.Contains(release) || !elements().Select(v => (v.Tag as Entry)?.Id).SequenceEqual(scope)) return;
            var point = window.Surface.PointFromScreen(new Point(release.X, release.Y));
            double dy = (scroll?.VerticalOffset ?? 0) - initialScroll;
            var primary = (Entry)source.Tag;
            var dropTarget = owner == null ? null : HitDropTargetCached(point, dy);
            if (primary.IsAppFolder && dropTarget?.IsAppFolder == true) dropTarget = null;
            if (dropTarget != null && owner != null)
            {
                owner.BeginInternalDropProtection();
                try { owner.DropEntriesToTarget(dropTarget, draggedEntries.ToArray(), Native.IsControlDown()); }
                finally { owner.EndInternalDropProtection(true); }
            }
            else if (owner != null && activeMergeTarget != null && HitMergeTargetCached(point, dy) == activeMergeTarget)
                owner.MergeEntriesToNewFolder(primary.Id, activeMergeTarget.Id);
            else if (!IsMultiDrag && (destination >= 0 || finished != null))
                commit(scope, primary.Id, destination);
        }
        finally { finished?.Invoke(); }
        if (started && focusBefore is DependencyObject target && Window.GetWindow(target) is GlassWindow active && Native.GetForegroundWindow() == active.Handle)
        {
            Keyboard.Focus(focusBefore);
            Mouse.Synchronize();
        }
    }
}
