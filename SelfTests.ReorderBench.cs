using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace MacDrawer;

internal static partial class SelfTests
{
    internal static int RunReorderBenchmark(Application app, string[] args)
    {
        string outDir = Path.Combine(AppContext.BaseDirectory, "reorder-bench");
        int dirIdx = Array.IndexOf(args, "--out");
        if (dirIdx >= 0 && dirIdx + 1 < args.Length) outDir = args[dirIdx + 1];
        Directory.CreateDirectory(outDir);

        string tag = "baseline";
        int tagIdx = Array.IndexOf(args, "--tag");
        if (tagIdx >= 0 && tagIdx + 1 < args.Length) tag = args[tagIdx + 1];

        var lines = new List<string>();
        void Log(string msg)
        {
            lines.Add(msg);
            Console.WriteLine(msg);
        }

        string screenInfo = string.Join(", ", Forms.Screen.AllScreens.Select(s =>
            $"{s.DeviceName}:{s.Bounds.Width}x{s.Bounds.Height}@{Native.GetDisplayRefreshRate(s.DeviceName)}Hz"));
        Log($"=== MacDrawer Reorder Bench [{tag}] ===");
        Log($"Screens: {screenInfo}");
        Log($"OnInputDesktop={OnInputDesktop()}, ClientAreaAnimation={Anim.Allowed}, RenderTier={RenderCapability.Tier >> 16}");

        var (root, entries) = CreateFolderTestProfile(outDir, 60);
        // Save a copy with 6x6 drawer grid and ReducedMotion = false
        var cfgPath = Path.Combine(root, "config.json");
        var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(cfgPath)) ?? new Config();
        cfg.DrawerColumns = 10;
        cfg.DrawerRows = 6;
        cfg.ReducedMotion = false;
        cfg.AutoCheckUpdates = false;
        cfg.FirstRunPinHintShown = true;
        cfg.Mode = "自定义";
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(cfg));

        using var controller = CreateFolderTestController(app, root, entries, appearance: "dark");
        var store = controller.Store;
        // Put 12 entries into a folder for folder reorder bench, keep 48+1=49 items in main drawer (5 rows of 10).
        var folder = store.CreateFolder(entries[48].Id, entries[49].Id)!;
        store.AddToFolder(folder.Id, entries.Skip(50).Select(e => e.Id).ToArray());

        Native.GetCursorPos(out var savedCursor);
        try
        {
            var drawer = ShowFolderTestDrawer(app, controller);
            drawer.Render();
            drawer.EnsureIconsReady(loadMissingSynchronously: true);
            Pump(app, 180);

            var surface = drawer.Surface!;
            var mainTiles = drawer.SortTiles();
            Log($"Main drawer tiles: {mainTiles.Count}, folder items: {store.GetFolderItems(folder.Id).Count}");

            Point TileCenterScreen(FrameworkElement tile)
            {
                var p = tile.TransformToAncestor(surface).Transform(new Point(tile.ActualWidth * 0.5, tile.ActualHeight * 0.5));
                return surface.PointToScreen(p);
            }

            List<Point> mainCenters = mainTiles.Select(TileCenterScreen).ToList();

            // Helper to measure frame intervals and shifted tile X/Y smoothness during a drag path.
            BenchResult MeasureMainScenario(string name, int sourceIndex, int[] targetSequence, int stepIntervalMs, int settleMs)
            {
                var frameIntervals = new List<double>();
                var updateTimesMs = new List<double>();
                var maxShiftJumps = new List<double>();
                var tickDeltas = new List<string>();
                TimeSpan? lastRenderTime = null;
                long lastSwTicks = 0;
                var sw = Stopwatch.StartNew();

                // Track a neighbor tile likely to shift.
                var probeTile = mainTiles[Math.Min(sourceIndex + 1, mainTiles.Count - 1)];
                double prevX = double.NaN, prevY = double.NaN;
                double maxDeltaPos = 0;
                int directionReversals = 0, movingFrames = 0, destChanges = 0, lastDest = -99;
                double prevDx = 0;
                var samples = new List<string>();

                void OnRendering(object? s, EventArgs e)
                {
                    var rt = ((RenderingEventArgs)e).RenderingTime;
                    if (lastRenderTime == rt) return;
                    long now = sw.ElapsedTicks;
                    if (lastSwTicks > 0)
                    {
                        double ms = (now - lastSwTicks) * 1000.0 / Stopwatch.Frequency;
                        frameIntervals.Add(ms);
                    }
                    lastRenderTime = rt;
                    lastSwTicks = now;

                    // Sample probe tile current effective shift
                    double curX = 0, curY = 0;
                    if (probeTile.RenderTransform is TransformGroup tg)
                    {
                        foreach (var c in tg.Children)
                            if (c is TranslateTransform tt) { curX += tt.X; curY += tt.Y; }
                    }
                    else if (probeTile.RenderTransform is TranslateTransform tt)
                    {
                        curX = tt.X; curY = tt.Y;
                    }
                    if (!double.IsNaN(prevX))
                    {
                        double d = Math.Sqrt((curX - prevX) * (curX - prevX) + (curY - prevY) * (curY - prevY));
                        if (d > 0.05) movingFrames++;
                        if (d > maxDeltaPos) maxDeltaPos = d;
                        double dx = curX - prevX;
                        if (Math.Abs(dx) > 0.25)
                        {
                            if (prevDx * dx < 0) directionReversals++;
                            prevDx = dx;
                        }
                        if (samples.Count < 16 && d > 0.5)
                            samples.Add($"({frameIntervals[^1]:F1}ms:{curX:F1},{curY:F1})");
                    }
                    prevX = curX; prevY = curY;
                }

                // Start seamless drag via PointerSort directly (exact same code path as real mouse drag!)
                var srcTile = mainTiles[sourceIndex];
                var startPt = mainCenters[sourceIndex];
                Native.SetCursorPos((int)startPt.X, (int)startPt.Y);

                // Prime WPF rendering pipeline briefly
                Pump(app, 60);

                var startSw = Stopwatch.StartNew();
                Native.SetCursorPos((int)startPt.X, (int)startPt.Y);
                // Measure exact PointerSort Update sub-phases by temporarily invoking SetWindowPos / HitDrop / HitMerge / Retarget directly too.
                if (Native.GetCursorPos(out var probePt))
                {
                    var surfP = drawer.Surface!.PointFromScreen(new Point(probePt.X, probePt.Y));
                    var empty = Array.Empty<string>();
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 20; i++) drawer.HitDropTarget(surfP, empty);
                    double hitDropMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 20.0;
                    t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 20; i++) drawer.HitMergeTarget(surfP, empty);
                    double hitMergeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 20.0;
                    Log($"   [SubPhase] HitDropTarget avg={hitDropMs:F3}ms, HitMergeTarget avg={hitMergeMs:F3}ms (total={hitDropMs + hitMergeMs:F3}ms/move for {mainTiles.Count} tiles)");
                }
                // Bypass CaptureMouse/LostMouseCapture only in the synthetic bench (no real LMB held)
                // by invoking PointerSort's private constructor + Start() directly so we measure the EXACT real render/update/SetWindowPos pipeline.
                var ctor = typeof(PointerSort).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)[0];
                var active = (PointerSort)ctor.Invoke(new object?[]
                {
                    srcTile, drawer, (Func<IReadOnlyList<FrameworkElement>>)(() => drawer.SortTiles()), null,
                    (Action<IReadOnlyList<string>, string, int>)((_, _, _) => { }),
                    (Action<bool>)(_ => { }),
                    (Action)(() => { }),
                    surface.PointFromScreen(startPt),
                    new Native.Point((int)startPt.X, (int)startPt.Y)
                });
                typeof(PointerSort).GetField("owner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(active, controller);
                typeof(PointerSort).GetField("sortAllowed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(active, (Func<bool>)(() => true));
                typeof(PointerSort).GetField("reducedMotion", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(active, false);
                PointerSort.Active = active;
                typeof(PointerSort).GetMethod("Start", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(active, null);
                Pump(app, 20);
                if (PointerSort.Active != active)
                {
                    Log($"   [WARN] PointerSort ended during prime pump! active={PointerSort.Active}");
                    return Summarize(name, frameIntervals, updateTimesMs, maxDeltaPos, directionReversals);
                }

                CompositionTarget.Rendering += OnRendering;
                try
                {
                    foreach (int targetIdx in targetSequence)
                    {
                        var fromPos = Native.GetCursorPos(out var curP) ? new Point(curP.X, curP.Y) : startPt;
                        var toPos = mainCenters[Math.Clamp(targetIdx, 0, mainCenters.Count - 1)];
                        // Move in sub-steps (~4-8ms apart) like real 125-165Hz mouse polling
                        int subSteps = Math.Max(1, stepIntervalMs / 6);
                        for (int k = 1; k <= subSteps; k++)
                        {
                            double t = k / (double)subSteps;
                            int nx = (int)Math.Round(fromPos.X + (toPos.X - fromPos.X) * t);
                            int ny = (int)Math.Round(fromPos.Y + (toPos.Y - fromPos.Y) * t);
                            Native.SetCursorPos(nx, ny);

                            var uSw = Stopwatch.StartNew();
                            var updateMethod = typeof(PointerSort).GetMethod("Update",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            updateMethod?.Invoke(active, new object[] { false });
                            uSw.Stop();
                            updateTimesMs.Add(uSw.Elapsed.TotalMilliseconds);
                            if (active.Destination != lastDest) { lastDest = active.Destination; destChanges++; }

                            Pump(app, 6);
                        }
                    }
                    // Keep pumping during settle tail so we capture the full displacement animation frames.
                    Pump(app, settleMs);
                }
                finally
                {
                    CompositionTarget.Rendering -= OnRendering;
                    active.End(false);
                    Pump(app, 50);
                }

                var res = Summarize(name, frameIntervals, updateTimesMs, maxDeltaPos, directionReversals);
                Log($"   -> movingFrames={movingFrames} destChanges={destChanges} lastDest={lastDest} activeEnded={(active != PointerSort.Active)} sample=[{string.Join(" ", samples.Take(10))}]");
                return res;
            }

            // Main drawer benchmarks
            var r1 = MeasureMainScenario("Main-SameRow (0->9->0)", 0, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0 }, 30, 160);
            Log(r1.Format());

            var r2 = MeasureMainScenario("Main-CrossRow (0->19->35->10)", 0, new[] { 5, 10, 14, 19, 25, 30, 35, 22, 15, 10 }, 42, 160);
            Log(r2.Format());

            var r3 = MeasureMainScenario("Main-FastSweep (0->7->1->8->0->15->2)", 0, new[] { 7, 1, 8, 0, 15, 2, 12, 3, 18, 1 }, 18, 180);
            Log(r3.Format());

            // Also test raw Update() throughput in tight bursts (like 1000Hz gaming mouse!)
            {
                var srcTile = mainTiles[0];
                var startPt = mainCenters[0];
                Native.SetCursorPos((int)startPt.X, (int)startPt.Y);
                PointerSort.StartSeamless(srcTile, drawer, () => drawer.SortTiles(), null, (_, _, _) => { }, _ => { }, null, false, controller, () => true);
                var active = PointerSort.Active;
                if (active == null)
                {
                    Log($"Main-UpdateBurst skipped: PointerSort.Active is null (CaptureMouse failed)");
                }
                else
                {
                    var updateMethod = typeof(PointerSort).GetMethod("Update",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var burstTimes = new List<double>();
                    for (int i = 0; i < 60; i++)
                    {
                        var pt = mainCenters[i % 20];
                        Native.SetCursorPos((int)pt.X, (int)pt.Y);
                        long t0 = Stopwatch.GetTimestamp();
                        updateMethod.Invoke(active, new object[] { false });
                        burstTimes.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                    }
                    active.End(false);
                    burstTimes.Sort();
                    Log($"Main-UpdateBurst(60 calls, {mainTiles.Count} tiles): Avg={burstTimes.Average():F3}ms P95={Percentile(burstTimes, 0.95):F3}ms Max={burstTimes[^1]:F3}ms");
                }
            }

            // Folder internal reorder benchmark
            drawer.OpenFolder(folder.Id, immediate: true);
            Pump(app, 120);
            var overlay = drawer.FolderView;
            var pageTilesField = typeof(FolderOverlay).GetField("pageTiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var pageTiles = ((List<Border>)pageTilesField.GetValue(overlay)!).ToList();
            List<Point> folderCenters = pageTiles.Select(TileCenterScreen).ToList();
            Log($"Folder pageTiles: {pageTiles.Count}");

            BenchResult MeasureFolderScenario(string name, int sourceIndex, int[] targetSequence, int stepIntervalMs, int settleMs)
            {
                var frameIntervals = new List<double>();
                var updateTimesMs = new List<double>();
                TimeSpan? lastRenderTime = null;
                long lastSwTicks = 0;
                var sw = Stopwatch.StartNew();

                var probeTile = pageTiles[Math.Min(sourceIndex + 1, pageTiles.Count - 1)];
                double prevX = double.NaN, prevY = double.NaN, maxDeltaPos = 0, prevDx = 0;
                int directionReversals = 0, movingFrames = 0;
                var samples = new List<string>();

                void OnRendering(object? s, EventArgs e)
                {
                    var rt = ((RenderingEventArgs)e).RenderingTime;
                    if (lastRenderTime == rt) return;
                    long now = sw.ElapsedTicks;
                    if (lastSwTicks > 0)
                        frameIntervals.Add((now - lastSwTicks) * 1000.0 / Stopwatch.Frequency);
                    lastRenderTime = rt;
                    lastSwTicks = now;

                    double curX = 0, curY = 0;
                    if (probeTile.RenderTransform is TranslateTransform tt) { curX = tt.X; curY = tt.Y; }
                    if (!double.IsNaN(prevX))
                    {
                        double d = Math.Sqrt((curX - prevX) * (curX - prevX) + (curY - prevY) * (curY - prevY));
                        if (d > 0.05) movingFrames++;
                        if (d > maxDeltaPos) maxDeltaPos = d;
                        double dx = curX - prevX;
                        if (Math.Abs(dx) > 0.25)
                        {
                            if (prevDx * dx < 0) directionReversals++;
                            prevDx = dx;
                        }
                        if (samples.Count < 16 && d > 0.5)
                            samples.Add($"({frameIntervals[^1]:F1}ms:{curX:F1},{curY:F1})");
                    }
                    prevX = curX; prevY = curY;
                }

                var fEntry = typeof(FolderOverlay).GetField("draggingEntry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var fTile = typeof(FolderOverlay).GetField("draggingSourceTile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var fPressed = typeof(FolderOverlay).GetField("dragPressed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var mStart = typeof(FolderOverlay).GetMethod("StartInternalDrag", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var mUpdate = typeof(FolderOverlay).GetMethod("UpdateInternalDrag", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var mCancel = typeof(FolderOverlay).GetMethod("CancelInternalDrag", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                var srcTile = pageTiles[sourceIndex];
                var startPt = folderCenters[sourceIndex];
                Native.SetCursorPos((int)startPt.X, (int)startPt.Y);
                fEntry.SetValue(overlay, (Entry)srcTile.Tag);
                fTile.SetValue(overlay, srcTile);
                fPressed.SetValue(overlay, true);
                mStart.Invoke(overlay, null);
                Pump(app, 40);

                // Micro-benchmark SetWindowPos on ghost vs Anim.Retarget in FolderOverlay
                var fGhost = typeof(FolderOverlay).GetField("dragGhost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var mMoveGhost = typeof(FolderOverlay).GetMethod("MoveDragGhost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var fNodes = typeof(FolderOverlay).GetField("dragNodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var ghostObj = fGhost.GetValue(overlay);
                double swpAvg = 0, swpAsyncAvg = 0, swpNoTopAvg = 0;
                if (ghostObj is GlassWindow gw)
                {
                    var testPt = new Native.Point((int)startPt.X, (int)startPt.Y);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 30; i++)
                    {
                        var tp = new Native.Point(testPt.X + i, testPt.Y);
                        mMoveGhost.Invoke(overlay, new object[] { gw, tp, false });
                    }
                    swpAvg = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 30.0;

                    t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 30; i++)
                        Native.SetWindowPos(gw.Handle, 0, testPt.X + i, testPt.Y, 0, 0, 0x0215u); // SWP_NOZORDER|NOACTIVATE|NOSIZE|NOOWNERZORDER
                    swpNoTopAvg = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 30.0;

                    t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < 30; i++)
                        Native.SetWindowPos(gw.Handle, 0, testPt.X + i, testPt.Y, 0, 0, 0x4215u); // + SWP_ASYNCWINDOWPOS
                    swpAsyncAvg = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 30.0;
                }
                Log($"   [SubPhase] SetWindowPos: TOPMOST(0x211)={swpAvg:F3}ms, NOZORDER(0x215)={swpNoTopAvg:F3}ms, ASYNC(0x4215)={swpAsyncAvg:F3}ms");
                // Measure Retarget cost across 12 tiles
                var nodesObj = (System.Collections.IList)fNodes.GetValue(overlay)!;
                if (nodesObj.Count > 0)
                {
                    var shiftProp = nodesObj[0]!.GetType().GetField("Item3")!;
                    var shifts = new List<TranslateTransform>();
                    foreach (var n in nodesObj) shifts.Add((TranslateTransform)shiftProp.GetValue(n)!);
                    long t0 = Stopwatch.GetTimestamp();
                    for (int k = 0; k < 20; k++)
                    {
                        double target = (k % 2 == 0) ? 10 : 0;
                        foreach (var sh in shifts)
                        {
                            ReorderSpring.SetTarget(sh, isX: true, target, false);
                            ReorderSpring.SetTarget(sh, isX: false, target, false);
                        }
                    }
                    double retargetMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 20.0;
                    Log($"   [SubPhase] ReorderSpring.SetTarget({shifts.Count} tiles x X/Y = {shifts.Count * 2} channels)={retargetMs:F3}ms/call");
                }

                CompositionTarget.Rendering += OnRendering;
                try
                {
                    foreach (int targetIdx in targetSequence)
                    {
                        var fromPos = Native.GetCursorPos(out var curP) ? new Point(curP.X, curP.Y) : startPt;
                        var toPos = folderCenters[Math.Clamp(targetIdx, 0, folderCenters.Count - 1)];
                        int subSteps = Math.Max(1, stepIntervalMs / 6);
                        for (int k = 1; k <= subSteps; k++)
                        {
                            double t = k / (double)subSteps;
                            int nx = (int)Math.Round(fromPos.X + (toPos.X - fromPos.X) * t);
                            int ny = (int)Math.Round(fromPos.Y + (toPos.Y - fromPos.Y) * t);
                            Native.SetCursorPos(nx, ny);

                            long t0 = Stopwatch.GetTimestamp();
                            mUpdate.Invoke(overlay, null);
                            updateTimesMs.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);

                            Pump(app, 6);
                        }
                    }
                    Pump(app, settleMs);
                }
                finally
                {
                    CompositionTarget.Rendering -= OnRendering;
                    mCancel.Invoke(overlay, new object[] { false });
                    Pump(app, 50);
                }

                var res = Summarize(name, frameIntervals, updateTimesMs, maxDeltaPos, directionReversals);
                Log($"   -> movingFrames={movingFrames} sample=[{string.Join(" ", samples.Take(10))}]");
                return res;
            }

            if (pageTiles.Count >= 6)
            {
                var rf1 = MeasureFolderScenario("Folder-SameRow (0->3->0)", 0, new[] { 1, 2, 3, 2, 1, 0 }, 30, 160);
                Log(rf1.Format());

                var maxIdx = pageTiles.Count - 1;
                var rf2 = MeasureFolderScenario("Folder-CrossRow+Sweep", 0, new[] { Math.Min(4, maxIdx), maxIdx, 1, Math.Min(6, maxIdx), 0, Math.Min(8, maxIdx), 2 }, 24, 180);
                Log(rf2.Format());
            }

            drawer.CloseFolderImmediate();
            File.WriteAllLines(Path.Combine(outDir, $"bench-{tag}.txt"), lines);
            return 0;
        }
        finally
        {
            Native.SetCursorPos(savedCursor.X, savedCursor.Y);
        }
    }

    sealed record BenchResult(string Name, int Frames, double Fps, double AvgMs, double P50Ms, double P95Ms, double MaxMs,
        int DropsOver9Ms, int DropsOver16Ms, double UpdateAvgMs, double UpdateP95Ms, double UpdateMaxMs,
        double MaxStepPx, int Reversals)
    {
        public string Format() =>
            $"{Name}: frames={Frames} fps={Fps:F1} avg={AvgMs:F2}ms p50={P50Ms:F2}ms p95={P95Ms:F2}ms max={MaxMs:F2}ms " +
            $"drop>9ms={DropsOver9Ms} drop>16.7ms={DropsOver16Ms} | updAvg={UpdateAvgMs:F3}ms updP95={UpdateP95Ms:F3}ms updMax={UpdateMaxMs:F3}ms | maxStep={MaxStepPx:F1}px rev={Reversals}";
    }

    static BenchResult Summarize(string name, List<double> intervals, List<double> updates, double maxStep, int reversals)
    {
        var sorted = intervals.OrderBy(x => x).ToList();
        double avg = sorted.Count > 0 ? sorted.Average() : 0;
        double fps = avg > 0 ? 1000.0 / avg : 0;
        var updSorted = updates.OrderBy(x => x).ToList();
        return new BenchResult(
            name, sorted.Count, fps, avg,
            Percentile(sorted, 0.50), Percentile(sorted, 0.95), sorted.Count > 0 ? sorted[^1] : 0,
            sorted.Count(x => x > 9.0), sorted.Count(x => x > 16.7),
            updSorted.Count > 0 ? updSorted.Average() : 0,
            Percentile(updSorted, 0.95),
            updSorted.Count > 0 ? updSorted[^1] : 0,
            maxStep, reversals);
    }

    static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    static void TestReorderSpringAndSmoothness(Application app)
    {
        ReorderSpring.ClearAll();
        var t = new TranslateTransform();

        // 1. Reduced motion snaps immediately with zero active loop
        ReorderSpring.SetTarget(t, isX: true, 120, reducedMotion: true);
        Assert(Math.Abs(t.X - 120) < 1e-6, "ReorderSpring reducedMotion must snap immediately");
        ReorderSpring.SetTarget(t, isX: true, 0, reducedMotion: true);
        Assert(Math.Abs(t.X) < 1e-6, "ReorderSpring reducedMotion reset must snap to 0");

        // 2. Normal motion: smooth velocity-continuous transition with zero overshoot
        if (Anim.Allowed)
        {
            var host = new Window
            {
                Width = 100, Height = 100, WindowStyle = WindowStyle.None,
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
                Content = new Border { Width = 10, Height = 10, RenderTransform = t }
            };
            host.Show();
            try
            {
                double maxX = 0;
                double maxStep = 0;
                double prevX = 0;
                var samples = new List<double>();
                void OnTick(object? s, EventArgs e)
                {
                    double x = t.X;
                    if (x > maxX) maxX = x;
                    double step = Math.Abs(x - prevX);
                    if (step > maxStep) maxStep = step;
                    prevX = x;
                    samples.Add(x);
                }

                CompositionTarget.Rendering += OnTick;
                ReorderSpring.SetTarget(t, isX: true, 120, reducedMotion: false);
                Pump(app, 60);
                // Mid-flight reversal: target jumps back to 0 while moving positively.
                double midX = t.X;
                Assert(midX > 5 && midX < 119, $"ReorderSpring must be mid-flight before retarget (midX={midX:F2})");
                ReorderSpring.SetTarget(t, isX: true, 0, reducedMotion: false);
                double immediatelyAfter = t.X;
                Assert(Math.Abs(immediatelyAfter - midX) < 0.01, "ReorderSpring mid-flight retarget must preserve current position continuously");
                Pump(app, 320);
                CompositionTarget.Rendering -= OnTick;

                Assert(maxX <= 120.5, $"ReorderSpring critically-damped motion must not overshoot (maxX={maxX:F2})");
                Assert(Math.Abs(t.X) < 0.2, $"ReorderSpring must settle back at target 0 (t.X={t.X:F2})");
                Assert(samples.Count >= 10, $"ReorderSpring must animate over multiple frames (frames={samples.Count})");
            }
            finally
            {
                ReorderSpring.Cancel(t);
                ReorderSpring.ClearAll();
                host.Close();
            }
        }

        // 3. Refresh-rate throttling sanity
        ReorderSpring.SetRefreshRate(165);
        Assert(ReorderSpring.GhostMoveMinIntervalTicks > 0, "Refresh-rate ghost move interval must be positive");
    }
}
