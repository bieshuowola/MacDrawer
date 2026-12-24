using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Media;

namespace MacDrawer;

internal enum VisualMonitorMode { Off, ManualBurst, ManualContinuous }

internal sealed record AnimationPhase(double TimeMs, string Phase, bool OverlayVisible, bool OverlayCloaked,
    bool DrawerVisible, bool DrawerCloaked, bool BackdropVisible, bool BackdropCloaked, bool ZOrderOk);

internal sealed class AnimationCycleRecord
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public string Direction { get; init; } = "open";
    public string Trigger { get; init; } = "api";
    public DateTimeOffset StartUtc { get; } = DateTimeOffset.UtcNow;
    public double DurationMs { get; internal set; }
    public bool IsFirstOpenSinceStart { get; init; }
    public double IdleSecondsSinceLastCycle { get; init; }
    public bool IsLongIdle => IdleSecondsSinceLastCycle >= AnimationDiagnostics.LongIdleSeconds;
    public bool PendingBackdropRenew { get; init; }
    public bool DisplayChangedSinceLastOpen { get; init; }
    public bool PowerResumedSinceLastOpen { get; init; }
    public bool SessionUnlockedSinceLastOpen { get; init; }
    public bool FullscreenExitSuspected { get; init; }
    public bool ExtendedOpenHold { get; internal set; }
    public string? VisualArmReason { get; internal set; }
    public bool UsedGpu { get; internal set; }
    public int D3DDeviceRemovedHr { get; internal set; }
    public bool DeviceRecreated { get; internal set; }
    public bool SwapChainResized { get; internal set; }
    public bool WpfRenderTargetRebuilt { get; internal set; }
    public bool PreStagedDuringGenie { get; internal set; }
    public bool WpfSurfaceReadyAtSwap { get; internal set; } = true;
    public double WpfSurfaceWaitMs { get; internal set; }
    public bool IsRemoteSession { get; init; }
    public bool HasVirtualDisplay { get; init; }
    public long OverlayHwnd { get; internal set; }
    public long DrawerHwnd { get; internal set; }
    public long BackdropHwnd { get; internal set; }
    public int FrameCount { get; internal set; }
    public double AvgFrameMs { get; internal set; }
    public double MaxFrameMs { get; internal set; }
    public double P95FrameMs { get; internal set; }
    public int DroppedFrames { get; internal set; }
    public int MonitorRefreshHz { get; init; } = 60;
    public double AvgSubmitMs { get; internal set; }
    public List<AnimationPhase> Timeline { get; } = new(12);
    public List<string> Anomalies { get; } = new();
    public VisualReport? VisualReport { get; internal set; }
    public string Outcome { get; internal set; } = "completed";
}

internal sealed class AnimationCycle
{
    readonly long start = Stopwatch.GetTimestamp();
    readonly double[] intervals = new double[256];
    double totalFrameMs, totalSubmitMs;
    int submitCount;
    bool finished, visualPending;
    IReadOnlyList<VisualFrameSample>? visualFrames;
    internal bool CaptureVisual => Record.VisualArmReason != null;
    internal AnimationCycleRecord Record { get; }

    internal AnimationCycle(AnimationCycleRecord record)
    {
        Record = record;
        Phase("start");
    }

    internal void Flag(string anomaly)
    {
        lock (this)
            if (!finished && !Record.Anomalies.Contains(anomaly)) Record.Anomalies.Add(anomaly);
    }

    internal void Phase(string phase, nint? overlay = null, nint? drawer = null, nint? backdrop = null)
    {
        lock (this)
        {
            if (finished) return;
            if (overlay is { } overlayHwnd && overlayHwnd != 0) Record.OverlayHwnd = overlayHwnd;
            if (drawer.HasValue) Record.DrawerHwnd = drawer.Value;
            if (backdrop.HasValue) Record.BackdropHwnd = backdrop.Value;
            if (Record.Timeline.Count >= 23 && phase != "completed") return;

            nint o = (nint)Record.OverlayHwnd, d = (nint)Record.DrawerHwnd, b = (nint)Record.BackdropHwnd;
            bool ov = o != 0 && Native.IsWindowVisible(o), dv = d != 0 && Native.IsWindowVisible(d);
            bool bv = b != 0 && Native.IsWindowVisible(b);
            bool oc = o != 0 && Native.GetCloakState(o) != 0;
            bool dc = d != 0 && Native.GetCloakState(d) != 0;
            bool bc = b != 0 && Native.GetCloakState(b) != 0;
            bool z = (!ov || oc || !dv || Native.IsWindowAbove(o, d)) &&
                (!dv || !bv || Native.IsWindowAbove(d, b)) &&
                (!ov || oc || !bv || Native.IsWindowAbove(o, b));
            Record.Timeline.Add(new(Stopwatch.GetElapsedTime(start).TotalMilliseconds, phase, ov, oc, dv, dc, bv, bc, z));
            if (phase is "drawer-positioned" or "backdrop-committed" or "overlay-hidden" or "handoff-swap")
            {
                if (!z) Flag("zorder_mismatch");
                bool drawerStillCloaked = Record.Direction == "open" &&
                    (phase is "handoff-swap" or "overlay-hidden") && (!ov || oc) && dv && dc;
                if (drawerStillCloaked) Flag("cloak_overlap");
            }
            if (ov && !oc && ((dv && !dc) || (bv && !bc)))
                Flag("cloak_overlap");
        }
    }

    internal void Renderer(bool usedGpu, int removedHr, bool recreated, bool resized, bool canCaptureHandoff = false)
    {
        lock (this)
        {
            if (finished) return;
            bool recovery = (removedHr != 0 && Record.D3DDeviceRemovedHr == 0) || (recreated && !Record.DeviceRecreated);
            Record.UsedGpu = usedGpu;
            Record.D3DDeviceRemovedHr = removedHr;
            Record.DeviceRecreated = recreated;
            Record.SwapChainResized = resized;
            if (removedHr != 0) Flag("gpu_device_lost");
            if (recovery) AnimationDiagnostics.ObserveDeviceRecovery(Record, canCaptureHandoff);
        }
    }

    internal void Frame(double milliseconds)
    {
        intervals[Record.FrameCount++ % intervals.Length] = milliseconds;
        totalFrameMs += milliseconds;
        Record.MaxFrameMs = Math.Max(milliseconds, Record.MaxFrameMs);
        if (milliseconds > 1500.0 / Record.MonitorRefreshHz) Record.DroppedFrames++;
    }

    internal void Submit(double milliseconds)
    {
        totalSubmitMs += milliseconds;
        submitCount++;
    }

    internal void BeginVisual()
    {
        lock (this) visualPending = true;
    }

    internal void EndVisual(VisualReport? report, IReadOnlyList<VisualFrameSample> frames)
    {
        lock (this)
        {
            Record.VisualReport = report;
            if (report != null) visualFrames = frames;
            visualPending = false;
            if (finished) Publish();
        }
    }

    void Publish()
    {
        AnimationDiagnostics.Store(Record, visualFrames);
        visualFrames = null;
    }

    internal void Finish(string outcome = "completed")
    {
        lock (this)
        {
            if (finished) return;
            Phase("completed");
            Record.Outcome = outcome;
            Record.DurationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            int count = Math.Min(Record.FrameCount, intervals.Length);
            if (count > 0)
            {
                Array.Sort(intervals, 0, count);
                Record.P95FrameMs = intervals[(int)Math.Ceiling(count * 0.95) - 1];
                Record.AvgFrameMs = totalFrameMs / Record.FrameCount;
            }
            if (submitCount > 0) Record.AvgSubmitMs = totalSubmitMs / submitCount;
            if (Record.DroppedFrames >= 3 && Record.DroppedFrames >= Record.FrameCount * 0.1)
                Flag("frame_drop_spike");
            double? landed = null, swap = null, hidden = null;
            foreach (var phase in Record.Timeline)
            {
                if (phase.Phase == "open-landed") landed = phase.TimeMs;
                else if (phase.Phase == "handoff-swap") swap = phase.TimeMs;
                else if (phase.Phase == "overlay-hidden") hidden = phase.TimeMs;
            }
            double threshold = Record.ExtendedOpenHold ? 300 : 120;
            if (swap - landed > threshold || hidden - landed > threshold) Flag("handoff_slow");
            finished = true;
            AnimationDiagnostics.ObserveCycleEnd(Record);
            if (!visualPending) Publish();
        }
    }
}

internal static class AnimationDiagnostics
{
    internal const int RingCapacity = 30;
    internal const int LongIdleSeconds = 300;
    const int MaxLogBytes = 256 * 1024;
    const int IncidentLimit = 20;
    const int VisualCaptureLimit = 15;
    static readonly object RingGate = new();
    static readonly object FileGate = new();
    static readonly object FlushGate = new();
    static readonly object VisualGate = new();
    static readonly AnimationCycleRecord?[] Ring = new AnimationCycleRecord[RingCapacity];
    static readonly bool EnvironmentVisual = Environment.GetEnvironmentVariable("MACDRAWER_VISUAL_DIAG") == "1";
    static readonly bool SaveAllVisual = Environment.GetEnvironmentVariable("MACDRAWER_VISUAL_DIAG_SAVE_ALL") == "1";
    static int next, count, manualBurstRemaining, autoArmedRemaining;
    static VisualMonitorMode visualMode;
    static string? lastAutoArmReason;
    static long olderInterruption = -3001, lastInterruption = -3001;
    static long nextFlushTick, nextCriticalIncidentTick, lastCycleEndTicks;
    static Task pendingFlush = Task.CompletedTask;
    static Task pendingEvidenceFlush = Task.CompletedTask;
    static int wpfRenderTier;

    internal static void Initialize()
    {
        wpfRenderTier = RenderCapability.Tier >> 16;
        _ = Task.Run(() =>
        {
            try
            {
                lock (FileGate)
                {
                    PruneBlackBox(Path.Combine(DiagnosticsLog.Folder, "animation-blackbox.jsonl"));
                    PruneIncidents();
                }
            }
            catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.retention"); }
        });
    }
    internal static long LastCycleEndTicks => Volatile.Read(ref lastCycleEndTicks);
    internal static bool IsCurrentlyLongIdle => IsLongIdleAt(LastCycleEndTicks, Stopwatch.GetTimestamp());

    internal static bool IsLongIdleAt(long lastEndTicks, long nowTicks) => lastEndTicks != 0 &&
        Stopwatch.GetElapsedTime(lastEndTicks, nowTicks).TotalSeconds >= LongIdleSeconds;
    internal static event Action? VisualModeChanged;

    internal static bool VisualModeForced => EnvironmentVisual;
    internal static VisualMonitorMode VisualMode
    {
        get { lock (VisualGate) return visualMode; }
        set
        {
            lock (VisualGate)
            {
                if (visualMode == value) return;
                visualMode = value;
                manualBurstRemaining = value == VisualMonitorMode.ManualBurst ? 12 : 0;
            }
            VisualModeChanged?.Invoke();
        }
    }

    // Called with VisualGate held.
    static void ArmVisual(string reason)
    {
        autoArmedRemaining = 2;
        lastAutoArmReason = reason;
    }

    static bool SupportsVisualCapture(AnimationCycleRecord record) =>
        record.Direction == "open" && record.Trigger is not ("instant" or "settle");

    internal static void ObserveDeviceRecovery(AnimationCycleRecord record, bool canCaptureHandoff)
    {
        lock (VisualGate)
        {
            ArmVisual("auto:gpu_device_recovery");
            if (canCaptureHandoff && SupportsVisualCapture(record) && record.VisualArmReason == null &&
                !EnvironmentVisual && visualMode == VisualMonitorMode.Off)
            {
                record.VisualArmReason = lastAutoArmReason;
                autoArmedRemaining--;
            }
        }
    }

    internal static AnimationCycle BeginCycle(AnimationCycleRecord record)
    {
        string? reason = record.IsFirstOpenSinceStart ? "auto:cold_start" :
            record.IsLongIdle ? "auto:long_idle" :
            record.DisplayChangedSinceLastOpen ? "auto:display_changed" :
            record.PendingBackdropRenew ? "auto:backdrop_renew" :
            record.FullscreenExitSuspected ? "auto:fullscreen_exit" :
            record.SessionUnlockedSinceLastOpen ? "auto:session_unlock" :
            record.PowerResumedSinceLastOpen ? "auto:power_resume" : null;
        bool burstEnded = false;
        lock (VisualGate)
        {
            if (reason != null) ArmVisual(reason);
            if (SupportsVisualCapture(record))
            {
                if (EnvironmentVisual) record.VisualArmReason = "environment:forced";
                else if (visualMode == VisualMonitorMode.ManualContinuous) record.VisualArmReason = "manual:continuous";
                else if (visualMode == VisualMonitorMode.ManualBurst)
                {
                    record.VisualArmReason = "manual:burst";
                    if (--manualBurstRemaining == 0)
                    {
                        visualMode = VisualMonitorMode.Off;
                        burstEnded = true;
                    }
                }
                else if (autoArmedRemaining > 0)
                {
                    record.VisualArmReason = lastAutoArmReason;
                    autoArmedRemaining--;
                }
            }
        }
        if (burstEnded) VisualModeChanged?.Invoke();
        return new(record);
    }

    internal static void ObserveCycleEnd(AnimationCycleRecord record)
    {
        Volatile.Write(ref lastCycleEndTicks, Stopwatch.GetTimestamp());
        string? reason = record.Anomalies.Contains("handoff_timeout") ? "auto:precursor_handoff_timeout" :
            record.Anomalies.Contains("handoff_slow") ? "auto:precursor_handoff_slow" :
            record.Anomalies.Contains("frame_drop_spike") ? "auto:precursor_frame_drop" : null;
        lock (VisualGate)
        {
            if (record.Outcome is "reversed" or "cancelled" or "superseded")
            {
                long now = Environment.TickCount64;
                if (now - olderInterruption <= 3000) reason ??= "auto:precursor_interruptions";
                olderInterruption = lastInterruption;
                lastInterruption = now;
            }
            if (reason != null) ArmVisual(reason);
        }
    }

    static bool IsCriticalIncident(string code) => code is "handoff_timeout" or "zorder_mismatch" or "cloak_overlap" or
        "gpu_device_lost" or "render_failure" or "backdrop_commit_failed" or "wpf_surface_not_ready";

    internal static void Store(AnimationCycleRecord record, IReadOnlyList<VisualFrameSample>? frames)
    {
        bool visualIncident = record.VisualReport?.Anomalies.Count > 0;
        bool criticalIncident = record.Anomalies.Exists(IsCriticalIncident);
        AnimationCycleRecord[]? context = null;
        lock (RingGate)
        {
            if (visualIncident || criticalIncident)
            {
                context = new AnimationCycleRecord[Math.Min(6, count)];
                for (int i = 0; i < context.Length; i++)
                    context[i] = Ring[(next - context.Length + i + RingCapacity) % RingCapacity]!;
            }
            Ring[next] = record;
            next = (next + 1) % RingCapacity;
            count = Math.Min(count + 1, RingCapacity);
        }
        if (!visualIncident && record.Anomalies.Count == 0 && !(SaveAllVisual && frames != null && record.VisualReport != null)) return;
        bool saveVisual = frames != null && record.VisualReport != null && (visualIncident || SaveAllVisual);
        QueueAnomalyWrites(record, frames, context, visualIncident, criticalIncident, saveVisual);
    }

    static void QueueAnomalyWrites(AnimationCycleRecord record, IReadOnlyList<VisualFrameSample>? frames,
        AnimationCycleRecord[]? context, bool visualIncident, bool criticalIncident, bool saveVisual)
    {
        lock (FlushGate)
        {
            long now = Environment.TickCount64;
            if ((visualIncident || record.Anomalies.Count > 0) && now >= nextFlushTick && pendingFlush.IsCompleted)
            {
                nextFlushTick = now + 5000;
                pendingFlush = Task.Run(() => FlushAnomaly(record));
            }

            bool saveIncident = visualIncident || (criticalIncident && now >= nextCriticalIncidentTick);
            if (saveIncident && !visualIncident) nextCriticalIncidentTick = now + 60_000;
            if (!saveIncident && !saveVisual) return;
            VisualMonitorMode mode;
            string? armReason;
            lock (VisualGate) (mode, armReason) = (visualMode, lastAutoArmReason);
            var capturedUtc = DateTimeOffset.UtcNow;
            pendingEvidenceFlush = pendingEvidenceFlush.ContinueWith(_ =>
            {
                lock (FileGate)
                {
                    string? visualCaptureFolder = null;
                    if (saveVisual)
                    {
                        try { visualCaptureFolder = SaveVisual(record, record.VisualReport!, frames!, capturedUtc); }
                        catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.visual.save"); }
                    }
                    if (saveIncident)
                    {
                        try { SaveIncident(record, context!, visualIncident, visualCaptureFolder, capturedUtc, mode, armReason); }
                        catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.incident.save"); }
                    }
                }
            }, TaskScheduler.Default);
        }
    }

    internal static void WaitForPendingFlush(int timeoutMs = Timeout.Infinite)
    {
        Task pending;
        lock (FlushGate) pending = Task.WhenAll(pendingFlush, pendingEvidenceFlush);
        pending.Wait(timeoutMs);
    }

    static IEnumerable<string> VisualAnomalyCodes(AnimationCycleRecord record) =>
        record.VisualReport?.Anomalies.Select(anomaly => anomaly.Code) ?? [];

    // Called with FileGate held.
    static void SaveIncident(AnimationCycleRecord record, AnimationCycleRecord[] context, bool visual,
        string? visualCaptureFolder, DateTimeOffset capturedUtc, VisualMonitorMode mode, string? armReason)
    {
        var data = new
        {
            schemaVersion = 1,
            capturedUtc,
            capturedLocal = capturedUtc.ToLocalTime(),
            severity = visual ? "visual" : "critical_tier1",
            triggerReasons = VisualAnomalyCodes(record).Concat(record.Anomalies.Where(IsCriticalIncident)).Distinct(),
            environment = new
            {
                version = ReleaseUpdates.CurrentVersion,
                os = Environment.OSVersion.VersionString,
                renderTier = wpfRenderTier,
                record.MonitorRefreshHz,
                hostMaterial = Native.HostMaterial,
                record.IsRemoteSession,
                record.HasVirtualDisplay,
                visualMode = EnvironmentVisual ? "Forced" : mode.ToString(),
                lastAutoArmReason = armReason
            },
            record,
            recentContext = context.Select(cycle => new
            {
                cycle.SessionId, cycle.StartUtc, cycle.Direction, cycle.Trigger, cycle.Outcome, cycle.DurationMs,
                cycle.IdleSecondsSinceLastCycle, cycle.VisualArmReason, cycle.Anomalies,
                VisualAnomalyCodes = VisualAnomalyCodes(cycle), cycle.MaxFrameMs, cycle.DroppedFrames
            }),
            visualCaptureFolder
        };
        string folder = Directory.CreateDirectory(Path.Combine(DiagnosticsLog.Folder, "incidents")).FullName;
        string path = Path.Combine(folder, $"incident-{capturedUtc:yyyyMMdd-HHmmss-fffffff}-{record.SessionId:N}.json");
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(data));
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        PruneIncidents();
    }

    static void FlushAnomaly(AnimationCycleRecord record)
    {
        try
        {
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(record);
            if (line.Length + 1 > MaxLogBytes) return;
            lock (FileGate)
            {
                Directory.CreateDirectory(DiagnosticsLog.Folder);
                string path = Path.Combine(DiagnosticsLog.Folder, "animation-blackbox.jsonl");
                PruneBlackBox(path);
                if (File.Exists(path) && new FileInfo(path).Length + line.Length + 1 > MaxLogBytes)
                    File.Move(path, path + ".old", overwrite: true);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(line);
                stream.WriteByte(10);
            }
        }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.blackbox"); }
    }

    internal static AnimationCycleRecord[] Snapshot()
    {
        lock (RingGate)
        {
            var result = new AnimationCycleRecord[count];
            for (int i = 0; i < count; i++)
                result[i] = Ring[(next - count + i + RingCapacity) % RingCapacity]!;
            return result;
        }
    }

    static object SnapshotData(string? reason, FileInfo[] incidents)
    {
        VisualMonitorMode mode;
        int burst, armed;
        string? armReason;
        lock (VisualGate) (mode, burst, armed, armReason) = (visualMode, manualBurstRemaining, autoArmedRemaining, lastAutoArmReason);
        return new
        {
            reason,
            capturedUtc = DateTimeOffset.UtcNow,
            environment = new
            {
                version = ReleaseUpdates.CurrentVersion,
                os = Environment.OSVersion.VersionString,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                wpfRenderTier,
                hostMaterial = Native.HostMaterial,
                visualModeEnabled = EnvironmentVisual || mode != VisualMonitorMode.Off || armed > 0,
                visualModeForced = EnvironmentVisual,
                ringCapacity = RingCapacity
            },
            visualMode = mode.ToString(),
            manualBurstRemaining = burst,
            autoArmedRemaining = armed,
            lastAutoArmReason = armReason,
            capabilityBoundary = "Tier 1 always records timing, renderer and window state. Auto arming reserves two eligible " +
                "opening handoffs per trigger and pauses quota consumption during manual or forced monitoring. " +
                "A precursor detected after handoff can arm only later openings. Manual burst reserves 12 eligible openings. " +
                "Manual continuous monitors each eligible opening until disabled. Tier 2 samples a bounded top region around " +
                "the opening handoff. Main animation frames, close and instant cycles, interruptions before handoff, pixels " +
                "outside the sample region, and earlier unarmed events can escape capture.",
            cycles = Snapshot(),
            recentIncidentFiles = incidents.Take(10).Select(file => new { name = file.Name, lastWriteUtc = file.LastWriteTimeUtc })
        };
    }

    static void PruneBlackBox(string path)
    {
        foreach (string file in new[] { path, path + ".old" })
            if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= TimeSpan.FromDays(14))
                File.Delete(file);
    }

    // Called with FileGate held. Return the retained files newest first.
    static FileInfo[] PruneIncidents()
    {
        var folder = new DirectoryInfo(Path.Combine(DiagnosticsLog.Folder, "incidents"));
        if (!folder.Exists) return [];
        DateTime cutoff = DateTime.UtcNow.AddDays(-14);
        var files = folder.EnumerateFiles("*.json").OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray();
        var retained = new List<FileInfo>(IncidentLimit);
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc < cutoff || retained.Count == IncidentLimit) file.Delete();
            else retained.Add(file);
        }
        return retained.ToArray();
    }

    internal static string ExportSnapshotToDisk(string? reason = "manual")
    {
        WaitForPendingFlush();
        lock (FileGate)
        {
            Directory.CreateDirectory(DiagnosticsLog.Folder);
            DateTime stamp = DateTime.UtcNow;
            string path;
            do
            {
                path = Path.Combine(DiagnosticsLog.Folder, $"animation-snapshot-{stamp:yyyyMMdd-HHmmss}.json");
                stamp = stamp.AddSeconds(1);
            } while (File.Exists(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(SnapshotData(reason, PruneIncidents())));
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            foreach (var file in new DirectoryInfo(DiagnosticsLog.Folder).EnumerateFiles("animation-snapshot-*.json")
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(10))
                file.Delete();
            PruneBlackBox(Path.Combine(DiagnosticsLog.Folder, "animation-blackbox.jsonl"));
            return path;
        }
    }

    internal static void AddToArchive(ZipArchive zip)
    {
        WaitForPendingFlush();
        lock (FileGate)
        {
            var incidents = PruneIncidents();
            using (var ring = zip.CreateEntry("animation-ringbuffer.json").Open())
                JsonSerializer.Serialize(ring, SnapshotData("diagnostics-zip", incidents));
            foreach (var incident in incidents)
                zip.CreateEntryFromFile(incident.FullName, $"incidents/{incident.Name}");
            string path = Path.Combine(DiagnosticsLog.Folder, "animation-blackbox.jsonl");
            PruneBlackBox(path);
            foreach (string file in new[] { path, path + ".old" })
                if (File.Exists(file)) zip.CreateEntryFromFile(file, Path.GetFileName(file));
            string visual = Path.Combine(DiagnosticsLog.Folder, "visual-captures");
            if (!Directory.Exists(visual)) return;
            foreach (var folder in new DirectoryInfo(visual).EnumerateDirectories().OrderByDescending(d => d.Name).Take(VisualCaptureLimit))
                foreach (var report in folder.EnumerateFiles("report.json"))
                    zip.CreateEntryFromFile(report.FullName, $"visual-captures/{folder.Name}/{report.Name}");
        }
    }

    // Called with FileGate held. Return the relative path only after the capture is saved.
    static string SaveVisual(AnimationCycleRecord record, VisualReport report, IReadOnlyList<VisualFrameSample> frames,
        DateTimeOffset capturedUtc)
    {
        var root = Directory.CreateDirectory(Path.Combine(DiagnosticsLog.Folder, "visual-captures"));
        foreach (var old in root.EnumerateDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(VisualCaptureLimit - 1))
            old.Delete(recursive: true);
        var folder = root.CreateSubdirectory($"{capturedUtc:yyyyMMdd-HHmmss-fffffff}-{record.SessionId:N}");
        File.WriteAllBytes(Path.Combine(folder.FullName, "report.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            capturedUtc,
            capturedLocal = capturedUtc.ToLocalTime(),
            sessionId = record.SessionId,
            direction = record.Direction,
            trigger = record.Trigger,
            visualArmReason = record.VisualArmReason,
            tier1Anomalies = record.Anomalies,
            timeline = record.Timeline,
            environment = new
            {
                record.IsFirstOpenSinceStart, record.IdleSecondsSinceLastCycle, record.IsLongIdle,
                record.PendingBackdropRenew, record.DisplayChangedSinceLastOpen, record.PowerResumedSinceLastOpen,
                record.SessionUnlockedSinceLastOpen, record.FullscreenExitSuspected, record.ExtendedOpenHold,
                record.UsedGpu, record.DeviceRecreated, record.D3DDeviceRemovedHr, record.SwapChainResized,
                record.WpfRenderTargetRebuilt, record.PreStagedDuringGenie, record.WpfSurfaceReadyAtSwap,
                record.WpfSurfaceWaitMs, record.IsRemoteSession, record.HasVirtualDisplay, record.MonitorRefreshHz
            },
            report.Frames,
            report.Anomalies,
            report.PreFrameIndex,
            report.StableFrameIndex
        }));
        int culprit = report.Anomalies.FirstOrDefault()?.FrameIndex ?? -1;
        int handoffIndex = -1;
        for (int i = 0; i < report.Frames.Count; i++)
            if (report.Frames[i].Phase == "handoff") { handoffIndex = i; break; }
        foreach (var (name, index) in new[] { ("pre", report.PreFrameIndex), (culprit >= 0 ? "anomaly" : "handoff", culprit >= 0 ? culprit : handoffIndex), ("stable", report.StableFrameIndex) })
        {
            if (index < 0) continue;
            var frame = frames[index];
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(frame.Width, frame.Height, 96, 96,
                PixelFormats.Bgr32, null, frame.Bgra, frame.Width * 4);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var png = File.Create(Path.Combine(folder.FullName, name + ".png"));
            encoder.Save(png);
        }
        return $"visual-captures/{folder.Name}";
    }
}
