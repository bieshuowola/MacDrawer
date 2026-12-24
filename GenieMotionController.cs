// Ported from Lucent (https://github.com/Ayoub-Yone/Lucent)
// Source: src-tauri/src/win32/genie.rs (spawn + run_frames + next_vblank + hold_and_fade)
// MIT License — Copyright (c) 2026 Ayoub-Yone

using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace MacDrawer;

/// <summary>
/// Interruptible, dedicated high-priority DWM VSync (<c>DwmFlush</c>) Genie animation controller.
/// Mirrors Lucent's <c>genie::spawn</c> + <c>genie::run_frames</c> so 165Hz/170Hz/240Hz monitors
/// run at full native refresh rate independent of WPF's MediaContext idle throttling.
/// Supports instant mid-flight reversal without recreating the overlay surface.
/// </summary>
internal sealed class GenieMotionController : IDisposable
{
    const double OpenHoldMinMs = 34.0;
    const double WarmOpenHoldMaxMs = 240.0;
    const double ColdOpenHoldMaxMs = 650.0;
    const double PreStageDelayMs = 60.0;
    const int PostCommitVBlanks = 2;
    static readonly string? diagnosticFile = Environment.GetEnvironmentVariable("MACDRAWER_GENIE_DIAG_FILE");
    static readonly object? diagnosticGate = string.IsNullOrEmpty(diagnosticFile) ? null : new();

    internal readonly record struct Handoff(long Session, long Revision, nint Overlay, AnimationCycle Cycle);
    readonly Func<bool, string, bool, AnimationCycle> beginCycle;
    AnimationCycle? pendingCycle;
    readonly Dispatcher dispatcher;
    readonly Action<Handoff>? onOpenPreStage;
    readonly Action<Handoff, Action> onOpenLanded;
    readonly Action<Handoff, bool, Action, Action?> onOpenOverlayHidden;
    readonly Action<Handoff> onCloseCompleted;
    readonly Action<bool> suppressRealWindows;
    readonly Action<Handoff, bool> onCompleted;
    readonly Action clearPendingOpenHandoff;

    readonly object stateGate = new();
    Thread? renderThread;
    long sessionId;
    long directionRevision;

    volatile bool active;
    bool targetOpen;
    volatile bool cancelRequested;
    bool reversePending;
    AnimationCycle? preparingOpen;
    bool finishing;
    bool extendedOpenHold;
    bool handoffBackdropReady;
    nint activeOverlay;
    volatile float currentP = 1.0f; // 0 = open window, 1 = tucked in taskbar icon
    volatile int currentMode; // 0 = Idle, 1 = Opening, 2 = OpenHandoff, 3 = Closing

    internal bool IsAnimating => active;
    internal bool IsOpening => currentMode is 1 or 2;
    internal bool IsClosing => currentMode == 3;
    internal float CurrentGenieProgress => currentP;
    internal double LogicalOpenProgress => 1.0 - currentP;
    internal bool LastRunUsedGpu { get; private set; }
    internal int LastRunFrameCount { get; private set; }
    internal double LastRunAvgFrameMs { get; private set; }
    internal double LastRunMaxFrameMs { get; private set; }
    internal double LastRunAvgSubmitMs { get; private set; }
    internal Action<string>? TestCheckpoint { get; set; }

    internal GenieMotionController(Dispatcher dispatcher, Action<Handoff, Action> onOpenLanded,
        Action<Handoff, bool, Action, Action?> onOpenOverlayHidden, Action<Handoff> onCloseCompleted, Action<bool> suppressRealWindows,
        Action<Handoff, bool> onCompleted,
        Action clearPendingOpenHandoff, Func<bool, string, bool, AnimationCycle> beginCycle,
        Action<Handoff>? onOpenPreStage = null)
    {
        this.dispatcher = dispatcher;
        this.onOpenPreStage = onOpenPreStage;
        this.onOpenLanded = onOpenLanded;
        this.onOpenOverlayHidden = onOpenOverlayHidden;
        this.onCloseCompleted = onCloseCompleted;
        this.suppressRealWindows = suppressRealWindows;
        this.onCompleted = onCompleted;
        this.clearPendingOpenHandoff = clearPendingOpenHandoff;
        this.beginCycle = beginCycle;
    }

    internal void StartOpen(GenieRf winRect, GenieRf iconRect, Func<bool, GenieSnapshot?> snapshotFactory, bool instant,
        bool extendedHold, string trigger)
    {
        if (!instant && RetargetActiveRun(open: true, extendedHold)) return;
        if (instant)
        {
            Cancel();
            FinishImmediately(open: true, beginCycle(true, "instant", extendedHold));
            return;
        }

        Cancel();
        var cycle = beginCycle(true, trigger, extendedHold);
        var run = BeginRun(open: true, cycle, extendedHold);
        preparingOpen = cycle;
        suppressRealWindows(true);
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsTransitionCurrent(run, open: true)) return;
            var snap = CaptureSnapshot(() => snapshotFactory(cycle.CaptureVisual), cycle);
            // Let keyboard and mouse input queued during the synchronous WPF capture run first.
            dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!IsTransitionCurrent(run, open: true)) return;
                preparingOpen = null;
                if (snap == null) CompleteImmediately(run, open: true);
                else LaunchRenderThread(run, open: true, winRect, iconRect, snap);
            });
        });
    }

    internal void StartClose(GenieRf winRect, GenieRf iconRect, Func<GenieSnapshot?> snapshotFactory, bool instant,
        nint drawerHwnd, nint backdropHwnd, string trigger)
    {
        bool interruptedSnapshot = preparingOpen != null;
        if (!instant && !interruptedSnapshot && RetargetActiveRun(open: false)) return;
        var cycle = beginCycle(false, instant ? "instant" : trigger, false);
        // Read the composited open drawer while it still owns the screen.
        var snap = instant || interruptedSnapshot ? null : CaptureSnapshot(snapshotFactory, cycle);
        Cancel();
        if (snap == null)
        {
            FinishImmediately(open: false, cycle);
            return;
        }

        LaunchRenderThread(BeginRun(open: false, cycle, preparingCloseFrame: true),
            open: false, winRect, iconRect, snap, drawerHwnd, backdropHwnd);
    }

    static GenieSnapshot? CaptureSnapshot(Func<GenieSnapshot?> snapshotFactory, AnimationCycle cycle)
    {
        try
        {
            var snap = snapshotFactory();
            cycle.Phase("snapshot");
            if (snap == null) cycle.Flag("render_failure");
            return snap;
        }
        catch (Exception ex)
        {
            cycle.Flag("render_failure");
            Program.Log(ex);
            return null;
        }
    }

    bool RetargetActiveRun(bool open, bool extendedHold = false)
    {
        lock (stateGate)
        {
            if (!active) return false;
            if (targetOpen == open)
            {
                extendedOpenHold |= extendedHold;
                if (pendingCycle is { } pending) pending.Record.ExtendedOpenHold = extendedOpenHold;
                return true;
            }
            finishing = false;
            targetOpen = open;
            extendedOpenHold = extendedHold;
            pendingCycle?.Finish("superseded");
            pendingCycle = beginCycle(open, "reversal", extendedHold);
            reversePending = true;
            directionRevision++;
        }
        clearPendingOpenHandoff();
        return true;
    }

    internal void SettleNow(bool open, bool waitForRenderer)
    {
        if (!active) return;
        Cancel(waitForRenderer);
        FinishImmediately(open, beginCycle(open, "settle", false));
    }

    void FinishImmediately(bool open, AnimationCycle cycle)
        => CompleteImmediately(BeginRun(open, cycle), open);

    void CompleteImmediately(Handoff handoff, bool open)
    {
        CommitOnUiThread(handoff, open, timedOut: false);
    }

    internal void Cancel(bool waitForRenderer = true)
    {
        lock (stateGate)
        {
            Interlocked.Increment(ref sessionId);
            directionRevision++;
            cancelRequested = true;
            pendingCycle?.Finish("cancelled");
            pendingCycle = null;
            active = false;
            currentMode = 0;
        }
        CloakActiveOverlay();
        preparingOpen?.Finish("cancelled");
        preparingOpen = null;
        clearPendingOpenHandoff();
        if (waitForRenderer) JoinRenderThread(300);
    }

    void CloakActiveOverlay()
    {
        nint overlay;
        lock (stateGate)
        {
            overlay = activeOverlay;
            if (overlay == 0 || !Native.IsWindowVisible(overlay) || Native.SetCloaked(overlay, true)) return;
        }
        Native.ShowWindow(overlay, 0);
    }

    bool IsCurrentSession(long session) => Volatile.Read(ref sessionId) == session && !cancelRequested;

    // Called with stateGate held.
    bool IsCurrent(Handoff handoff) =>
        IsCurrentSession(handoff.Session) && directionRevision == handoff.Revision;

    internal bool IsOpenHandoffCurrent(Handoff handoff)
    {
        lock (stateGate) return active && IsCurrent(handoff) && targetOpen && !finishing;
    }

    internal bool IsTransitionCurrent(Handoff handoff, bool open)
    {
        lock (stateGate) return active && IsCurrent(handoff) && targetOpen == open;
    }

    void JoinRenderThread(int timeoutMs)
    {
        Thread? t;
        lock (stateGate) t = renderThread;
        if (t != null && t.IsAlive && t.ManagedThreadId != Environment.CurrentManagedThreadId)
        {
            try { t.Join(timeoutMs); } catch { }
        }
    }

    Handoff BeginRun(bool open, AnimationCycle cycle, bool extendedHold = false, bool preparingCloseFrame = false)
    {
        lock (stateGate)
        {
            cancelRequested = false;
            reversePending = false;
            finishing = false;
            targetOpen = open;
            extendedOpenHold = extendedHold;
            active = !preparingCloseFrame;
            currentP = open ? 1.0f : 0.0f;
            currentMode = open ? 1 : 3;
            return new(Interlocked.Increment(ref sessionId), ++directionRevision, 0, cycle);
        }
    }

    void LaunchRenderThread(Handoff run, bool open, GenieRf winRect, GenieRf iconRect, GenieSnapshot snap,
        nint drawerHwnd = 0, nint backdropHwnd = 0)
    {
        var overlayReady = open ? null : new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeSwap = open ? null : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunAnimationLoop(run, open, winRect, iconRect, snap, overlayReady, closeSwap, drawerHwnd, backdropHwnd))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "MacDrawer-Genie"
        };
        lock (stateGate) renderThread = thread;
        thread.Start();

        if (overlayReady == null) return;
        bool revealed = false;
        try
        {
            bool ready = overlayReady.Task.Wait(80);
            if (!ready) run.Cycle.Flag("handoff_timeout");
            // The settled drawer owns the display until the first, cloaked overlay frame is ready.
            if (!IsCurrentSession(run.Session)) return;
            suppressRealWindows(false);
            lock (stateGate)
            {
                if (!IsCurrent(run)) return;
                active = true;
                revealed = ready && Native.SetCloaked(overlayReady.Task.Result, false);
            }
        }
        finally { closeSwap!.TrySetResult(revealed); }
    }

    void RunAnimationLoop(Handoff run, bool initialOpen, GenieRf winRect, GenieRf iconRect, GenieSnapshot snap,
        TaskCompletionSource<nint>? overlayReady, TaskCompletionSource<bool>? closeSwap, nint drawerHwnd, nint backdropHwnd)
    {
        long mySession = run.Session;
        IGenieFunnelSurface? surface = null;
        VisualAnimationProbe? probe = null;
        ManualResetEventSlim? swapSignal = null;
        bool firstPostCaptured = false;
        int preCaptures = 0;
        bool completionQueued = false;
        Task<bool>? commit = null;
        try
        {
            surface = GenieGpuFunnel.TryCreate(winRect, iconRect, snap)
                ?? (IGenieFunnelSurface?)GenieCpuFunnel.TryCreate(winRect, iconRect, snap);
            RecordRenderer(run.Cycle, surface, canCaptureHandoff: surface != null);
            if (surface is { IsGpuAccelerated: false }) run.Cycle.Flag("cpu_fallback");

            if (surface == null)
            {
                overlayReady?.TrySetResult(0);
                run.Cycle.Flag("render_failure");
                completionQueued = FinishAfterRenderFailure(run);
                return;
            }

            run = run with { Overlay = surface.OverlayHwnd };
            run.Cycle.Record.OverlayHwnd = run.Overlay;
            double lastRenderCostSec = surface.IsGpuAccelerated ? 0.0004 : 0.0020;
            int frames = 0;
            double frameMsSum = 0, maxFrameMs = 0, submitMsSum = 0;
            int submitted = 0;

            int mode = initialOpen ? 1 : 3; // 1=Opening, 2=OpenHandoff, 3=Closing
            float p = initialOpen ? 1.0f : 0.0f;

            double segStartT = 0.0;
            double segDurationMs = initialOpen ? GenieShape.OpenDurationMs : GenieShape.CloseDurationMs;

            // Present first frame and DwmFlush before starting timer (matches Lucent genie.rs)
            SubmitFrame(surface, run.Cycle, p);
            lock (stateGate)
            {
                if (!IsCurrentSession(mySession)) return;
                LastRunUsedGpu = surface.IsGpuAccelerated;
                surface.Show(flush: false, cloaked: !initialOpen);
                activeOverlay = run.Overlay;
            }
            if (!initialOpen)
            {
                DwmVSync.DwmFlush();
                overlayReady!.TrySetResult(run.Overlay);
                bool revealed = closeSwap!.Task.GetAwaiter().GetResult();
                lock (stateGate)
                {
                    if (!IsCurrentSession(mySession) || !active) return;
                    if (!revealed && !Native.SetCloaked(run.Overlay, false))
                        throw new InvalidOperationException("Could not reveal the closing Genie overlay.");
                }
            }
            if (!IsCurrentSession(mySession)) return;
            DwmVSync.DwmFlush();
            run.Cycle.Phase("overlay-shown", run.Overlay, initialOpen ? null : drawerHwnd, initialOpen ? null : backdropHwnd);
            if (DiagnosticsEnabled && !initialOpen && IsCurrentSession(mySession))
                TraceHandoff(run, "close-overlay-shown", drawerHwnd, backdropHwnd);

            long segStartTicks = Stopwatch.GetTimestamp();
            long handoffStartTicks = 0;
            int postCommitVBlanksRemaining = PostCommitVBlanks;
            long lastFrameTicks = segStartTicks;
            bool preStageDispatched = false;

            while (IsCurrentSession(mySession))
            {
                if (commit is { IsCompleted: true })
                {
                    if (commit.GetAwaiter().GetResult())
                    {
                        completionQueued = true;
                        break;
                    }
                    commit = null;
                }
                (bool Open, AnimationCycle? Reversal, long Revision) direction;
                lock (stateGate)
                {
                    if (!IsCurrentSession(mySession)) return;
                    direction = (targetOpen, reversePending ? pendingCycle : null, directionRevision);
                    reversePending = false;
                    pendingCycle = null;
                }
                run = run with { Revision = direction.Revision };
                if (direction.Reversal is { } reversal)
                {
                    run.Cycle.Finish("reversed");
                    probe?.Dispose();
                    if (probe != null) run.Cycle.EndVisual(null, Array.Empty<VisualFrameSample>());
                    probe = null;
                    preCaptures = 0;
                    run = run with { Cycle = reversal };
                    reversal.Renderer(surface.IsGpuAccelerated, 0, false, false);
                    if (!surface.IsGpuAccelerated) reversal.Flag("cpu_fallback");
                    reversal.Phase("reverse", run.Overlay);
                    lastFrameTicks = Stopwatch.GetTimestamp();
                    if (direction.Open && mode is 2 or 3)
                    {
                        segStartT = GenieShape.TimeAt(open: true, p);
                        segDurationMs = GenieShape.OpenDurationMs * Math.Clamp(1.0 - segStartT, 0.14, 1.0);
                        segStartTicks = Stopwatch.GetTimestamp();
                        preStageDispatched = false;
                        mode = 1;
                    }
                    else if (!direction.Open)
                    {
                        if (mode == 2)
                        {
                            p = 0.0f;
                            SubmitFrame(surface, run.Cycle, 0.0f);
                        }
                        if (mode != 3)
                        {
                            segStartT = GenieShape.TimeAt(open: false, p);
                            segDurationMs = GenieShape.CloseDurationMs * Math.Clamp(1.0 - segStartT, 0.14, 1.0);
                            segStartTicks = Stopwatch.GetTimestamp();
                            mode = 3;
                        }
                    }
                }

                if (commit != null && direction.Reversal == null)
                {
                    if (swapSignal != null && !firstPostCaptured && swapSignal.IsSet)
                    {
                        firstPostCaptured = true;
                        DwmVSync.DwmFlush();
                        if (IsCurrentSession(mySession)) probe?.CapturePost();
                    }
                    PaceRenderer();
                    continue;
                }
                commit = null;
                swapSignal?.Dispose();
                swapSignal = null;
                firstPostCaptured = false;

                long now = Stopwatch.GetTimestamp();
                double dtMs = Stopwatch.GetElapsedTime(lastFrameTicks, now).TotalMilliseconds;
                if (dtMs > 0.1)
                {
                    run.Cycle.Frame(dtMs);
                    frames++;
                    frameMsSum += dtMs;
                    if (dtMs > maxFrameMs) maxFrameMs = dtMs;
                }
                lastFrameTicks = now;

                // Predict next VBlank presentation time (Lucent genie::next_vblank)
                long refTicks = mode == 2 ? handoffStartTicks : segStartTicks;
                double sampleMs;
                if (DwmVSync.TryGetNextVBlankTicks(lastRenderCostSec + 0.0004, out long vblank, out long freq))
                    sampleMs = Math.Max(0.0, (vblank - refTicks) * 1000.0 / freq);
                else
                    sampleMs = Stopwatch.GetElapsedTime(refTicks, now).TotalMilliseconds;

                long submitStart = Stopwatch.GetTimestamp();
                bool done = false;
                bool handoffTimedOut = false;

                if (mode == 1) // Opening (p: 1 -> 0)
                {
                    double frac = Math.Clamp(sampleMs / Math.Max(16.0, segDurationMs), 0.0, 1.0);
                    double k = segStartT + (1.0 - segStartT) * frac;
                    p = GenieShape.ProgressAt(open: true, (float)k);
                    SubmitFrame(surface, run.Cycle, p);

                    bool shouldPreStage = extendedOpenHold ? sampleMs >= PreStageDelayMs : p <= 0.18f;
                    if (!preStageDispatched && frac < 1.0 && shouldPreStage && onOpenPreStage != null)
                    {
                        preStageDispatched = true;
                        Handoff preStage = run;
                        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                        {
                            if (IsOpenHandoffCurrent(preStage)) onOpenPreStage(preStage);
                        });
                    }

                    if (frac >= 1.0)
                    {
                        p = 0.0f;
                        lock (stateGate)
                        {
                            if (!IsCurrent(run)) continue;
                            handoffBackdropReady = false;
                        }
                        postCommitVBlanksRemaining = PostCommitVBlanks;
                        SubmitFrame(surface, run.Cycle, 0.0f);
                        if (run.Cycle.CaptureVisual)
                            probe = VisualAnimationProbe.TryCreate(winRect, (int)Math.Round(SoftContour.Pad * snap.DpiScale),
                                snap.DpiScale, run.Cycle.Record.Trigger == "reversal" ? null : snap.DiagnosticBackground);
                        Handoff opening = run;
                        dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                        {
                            if (IsOpenHandoffCurrent(opening))
                                onOpenLanded(opening, () =>
                                {
                                    lock (stateGate)
                                    {
                                        if (!IsCurrent(opening) || !targetOpen || finishing) return;
                                        handoffBackdropReady = true;
                                    }
                                });
                        });
                        handoffStartTicks = Stopwatch.GetTimestamp();
                        mode = 2;
                    }
                }
                else if (mode == 2) // OpenHandoff
                {
                    bool capturedPre = probe != null && preCaptures < 2;
                    if (capturedPre)
                    {
                        probe!.CapturePre();
                        preCaptures++;
                    }
                    double elapsedMs = Stopwatch.GetElapsedTime(handoffStartTicks, now).TotalMilliseconds;
                    lock (stateGate)
                    {
                        if (!IsCurrent(run)) continue;
                        bool committed = handoffBackdropReady && elapsedMs >= OpenHoldMinMs &&
                            --postCommitVBlanksRemaining <= 0;
                        double holdMaxMs = extendedOpenHold ? ColdOpenHoldMaxMs : WarmOpenHoldMaxMs;
                        run.Cycle.Record.ExtendedOpenHold = extendedOpenHold;
                        if (committed || elapsedMs >= holdMaxMs)
                        {
                            handoffTimedOut = !committed;
                            done = true;
                        }
                    }
                    if (done)
                    {
                        if (!capturedPre) probe?.CapturePre();
                        // Keep the overlay's outer shadow intact until CommitOnUiThread atomically
                        // cloaks the overlay and uncloaks the real drawer + backdrop in one UI turn.
                        if (handoffTimedOut) run.Cycle.Flag("handoff_timeout");
                    }
                }
                else // Closing (p: 0 -> 1)
                {
                    double frac = Math.Clamp(sampleMs / Math.Max(16.0, segDurationMs), 0.0, 1.0);
                    p = GenieShape.ProgressAt(open: false, (float)(segStartT + (1.0 - segStartT) * frac));
                    SubmitFrame(surface, run.Cycle, p);
                    if (frac >= 1.0)
                    {
                        p = 1.0f;
                        done = true;
                    }
                }

                lock (stateGate)
                {
                    if (!IsCurrent(run)) continue;
                    currentP = p;
                    currentMode = mode;
                    if (done) finishing = true;
                }

                double costSec = Stopwatch.GetElapsedTime(submitStart).TotalSeconds;
                lastRenderCostSec = Math.Max(costSec, lastRenderCostSec * 0.85);

                submitMsSum += costSec * 1000.0;
                submitted++;

                if (done)
                {
                    LastRunFrameCount = frames;
                    LastRunAvgFrameMs = frames > 0 ? frameMsSum / frames : 0;
                    LastRunMaxFrameMs = maxFrameMs;
                    LastRunAvgSubmitMs = submitted > 0 ? submitMsSum / submitted : 0;
                    if (probe != null)
                    {
                        run.Cycle.BeginVisual();
                        if (mode != 3) swapSignal = new ManualResetEventSlim(false);
                    }
                    commit = FinishOnUiThread(run, mode != 3, handoffTimedOut, swapSignal);
                }

                PaceRenderer();
            }

            if (probe != null && completionQueued && !firstPostCaptured && IsCurrentSession(mySession))
            {
                DwmVSync.DwmFlush();
                if (IsCurrentSession(mySession)) probe.CapturePost();
            }
            RetireOverlay(surface);
            surface.Dispose();
            surface = null;
            if (probe != null && completionQueued)
            {
                VisualReport? report = null;
                try
                {
                    for (int i = 1; i < VisualAnimationProbe.PostFrameLimit && IsCurrentSession(mySession); i++)
                    {
                        if (DwmVSync.DwmFlush() != 0 || !IsCurrentSession(mySession)) break;
                        probe.CapturePost();
                    }
                    Thread.CurrentThread.Priority = ThreadPriority.Normal;
                    if (IsCurrentSession(mySession)) report = probe.Analyze();
                }
                catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.visual"); }
                finally
                {
                    run.Cycle.EndVisual(report, probe.Frames);
                    probe.Dispose();
                    probe = null;
                }
            }
        }
        catch (Exception ex)
        {
            Program.Log(ex);
            overlayReady?.TrySetResult(0);
            RecordRenderer(run.Cycle, surface);
            run.Cycle.Flag("render_failure");
            completionQueued = FinishAfterRenderFailure(run);
        }
        finally
        {
            swapSignal?.Dispose();
            if (probe != null)
            {
                run.Cycle.EndVisual(null, Array.Empty<VisualFrameSample>());
                probe.Dispose();
            }
            if (surface != null)
            {
                try { RetireOverlay(surface); surface.Dispose(); } catch { }
            }
            if (!completionQueued) run.Cycle.Finish("cancelled");
        }
    }

    static void PaceRenderer()
    {
        while (Native.PeekMessage(out var msg, 0, 0, 0, 1 /* PM_REMOVE */))
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }
        if (DwmVSync.DwmFlush() != 0) Thread.Sleep(6);
    }

    void RetireOverlay(IGenieFunnelSurface surface)
    {
        lock (stateGate)
        {
            if (activeOverlay != surface.OverlayHwnd) return;
            surface.Hide();
            activeOverlay = 0;
        }
    }

    static void SubmitFrame(IGenieFunnelSurface surface, AnimationCycle cycle, float progress)
    {
        long start = Stopwatch.GetTimestamp();
        surface.RenderFrame(progress, 1.0f);
        cycle.Submit(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    static void RecordRenderer(AnimationCycle cycle, IGenieFunnelSurface? surface, bool canCaptureHandoff = false)
    {
        var (hr, recreated, resized) = GenieGpuFunnel.AttemptDiagnostics;
        cycle.Renderer(surface?.IsGpuAccelerated == true, hr, recreated, resized, canCaptureHandoff);
    }

    bool FinishAfterRenderFailure(Handoff run)
    {
        lock (stateGate)
        {
            if (!IsCurrentSession(run.Session)) return false;
            finishing = true;
        }
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            bool open;
            lock (stateGate)
            {
                if (!active || !IsCurrentSession(run.Session))
                {
                    run.Cycle.Finish("cancelled");
                    return;
                }
                open = targetOpen;
                if (pendingCycle is { } reversal)
                {
                    run.Cycle.Finish("reversed");
                    reversal.Flag("render_failure");
                    run = run with { Cycle = reversal };
                    pendingCycle = null;
                }
                run = run with { Revision = directionRevision, Overlay = 0 };
            }
            CommitOnUiThread(run, open, timedOut: false);
        });
        return true;
    }

    Task<bool> FinishOnUiThread(Handoff handoff, bool opened, bool timedOut, ManualResetEventSlim? swapSignal = null)
    {
        if (TestCheckpoint != null)
            dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (IsTransitionCurrent(handoff, opened))
                    TestCheckpoint?.Invoke(opened ? "open-before-swap" : "close-tail");
            });
        Action? notifySwapped = swapSignal == null ? null : () => { try { swapSignal.Set(); } catch (ObjectDisposedException) { } };
        return dispatcher.InvokeAsync(() => CommitOnUiThread(handoff, opened, timedOut, notifySwapped), DispatcherPriority.Loaded).Task;
    }

    bool CommitOnUiThread(Handoff handoff, bool opened, bool timedOut, Action? notifySwapped = null)
    {
        if (!IsTransitionCurrent(handoff, opened)) return false;
        string outcome = "completed";
        try
        {
            // Only the UI thread publishes the endpoint. Input can reverse the same
            // surface until this callback starts. For open handoff, reveal Drawer + HostGlass
            // immediately before cloaking Overlay in the same atomic UI turn so DWM never
            // composites an intermediate blank-backdrop frame.
            if (opened)
            {
                bool overlayCloaked = false;
                void CloakOnce()
                {
                    if (overlayCloaked) return;
                    overlayCloaked = true;
                    CloakActiveOverlay();
                }
                try
                {
                    if (handoff.Overlay == 0)
                    {
                        CloakOnce();
                        onOpenLanded(handoff, static () => { });
                        onOpenOverlayHidden(handoff, timedOut, static () => { }, notifySwapped);
                    }
                    else
                    {
                        onOpenOverlayHidden(handoff, timedOut, CloakOnce, notifySwapped);
                    }
                }
                finally { CloakOnce(); notifySwapped?.Invoke(); }
            }
            else
            {
                CloakActiveOverlay();
                onCloseCompleted(handoff);
            }
        }
        catch (Exception ex)
        {
            outcome = "render-failure";
            handoff.Cycle.Flag("render_failure");
            Program.Log(ex);
        }
        finally
        {
            lock (stateGate)
            {
                active = false;
                currentMode = 0;
                currentP = opened ? 0.0f : 1.0f;
            }
            try { onCompleted(handoff, opened); }
            finally { handoff.Cycle.Finish(outcome); }
        }
        TestCheckpoint?.Invoke(opened ? "open-completed" : "close-completed");
        return true;
    }

    internal static bool DiagnosticsEnabled => diagnosticGate != null;

    internal static void TraceHandoff(Handoff handoff, string name, nint drawer, nint backdrop)
    {
        if (diagnosticGate is not { } gate) return;
        static string WindowState(nint hwnd) =>
            $"0x{hwnd:X},Visible={Native.IsWindowVisible(hwnd)},Cloaked={Native.GetCloakState(hwnd)}";
        try
        {
            lock (gate)
                File.AppendAllText(diagnosticFile!,
                    $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} sessionId={handoff.Session} directionRevision={handoff.Revision} {name} " +
                    $"Drawer={WindowState(drawer)} HostGlass={WindowState(backdrop)} Overlay={WindowState(handoff.Overlay)} " +
                    $"DrawerAboveHostGlass={Native.IsWindowAbove(drawer, backdrop)} " +
                    $"OverlayAboveHostGlass={Native.IsWindowAbove(handoff.Overlay, backdrop)}{Environment.NewLine}");
        }
        catch (Exception ex) { Program.Log(ex); }
    }

    public void Dispose() => Cancel();
}
