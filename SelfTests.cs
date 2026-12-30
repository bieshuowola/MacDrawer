using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace MacDrawer;

// Isolated end-to-end verification suite invoked via `MacDrawer.exe --self-test`.
// Zero modal dialogs; exits non-zero immediately on any failed assertion.
internal static partial class SelfTests
{
    static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ASSERT FAILED: " + message);
    }

    internal static int Run(Application app, string[] args)
    {
        string outDir = Path.Combine(AppContext.BaseDirectory, "self-test-artifacts");
        int dirIdx = Array.IndexOf(args, "--out");
        if (dirIdx >= 0 && dirIdx + 1 < args.Length) outDir = args[dirIdx + 1];
        Directory.CreateDirectory(outDir);
        Environment.SetEnvironmentVariable("MacDrawer_TEST_RESULTS", outDir);

        var log = new List<string>();
        void Pass(string name) => log.Add("PASS: " + name);

        try
        {
            if (args.Contains("--drag-live"))
            {
                TestLiveFolderDrag(app, outDir);
                Pass(nameof(TestLiveFolderDrag));
                File.WriteAllLines(Path.Combine(outDir, "selftest-report.txt"), log);
                return 0;
            }
            TestAnimationDiagnosticsAndVisualDetector();
            TestVisualMonitorArming();
            Pass("Animation diagnostics ring, visual arming/modes, five controlled pixel anomalies, incident retention, long idle, and cycle overhead");

            TestGenieFlashFreeInterruptions(app, outDir);
            Pass("Genie visibility exclusion during hotkey/mouse interruptions, handoff, close tail and 0/10/30 ms reopen");

            TestMouseAnimationInterruptions(app, outDir);
            Pass("Mouse interrupts live Genie motion (taskbar hook and IPC, tray, outside click, pinning, and rapid reversal)");

            TestZeroTaskbarResidualWindows(app);
            Pass("Zero taskbar residual windows (no WS_EX_APPWINDOW / visible taskbar buttons on idle, open, or close)");

            TestShortcutStateMachineAndConflicts();
            TestFullscreenClassification();
            Pass("Shortcut matching, conflicts, Alt+Space recovery, menu masking, and fullscreen classification");

            TestReadOnlyMigrationIsolation(outDir);
            Pass("LegacyMigrator (v1/v2/v3/corrupt + source directory hash immutability)");

            TestIpcRoundTripAndDedup();
            Pass("SingleInstanceIpc (NamedPipe round-trip + ACK + requestId dedup)");

            TestGenieMathAndVisualProof(outDir);
            TestGenieCurve();
            Pass("Genie geometry, Bezier reversal, multi-anchor funnel continuity and visual filmstrip proof");

            bool desktopPixels = TestDrawerAndSettingsLiveRender(app, outDir);
            Pass("Live DrawerWindow + SettingsWindow render, Alt+Space recording, pin toggle, Genie GPU/CPU motion/reversal, and HostGlass");
            log.Add(desktopPixels
                ? "PASS: Composited desktop pixels (white and purple backgrounds, thin ink and highlight)"
                : "SKIP: Composited desktop pixels (Windows isolates the test process from the input desktop)");

            TestEntryAndWindowInteractions(app, outDir);
            Pass("Entry & Window Interactions (taskbar toggle, focus race, tray menu dismissal & settings action, pinned drawer z-order & shortcuts)");

            TestIconSizeCustomizationAndPersistence(app, outDir);
            Pass("Icon size customization (4 DIP step 32..96, grid/list layout, persistence & visual proof)");

            TestDefaultDrawerLayoutMatrix();
            TestDrawerLayoutSettings(app, outDir);
            Pass("Default 6x10 grid across resolution/DPI, monitor changes, and persisted Settings overrides and resets");

            TestPinnedShowDesktopAndGenieHandoff(app, outDir);
            Pass("Pinned drawer Show-Desktop / minimize resilience & Genie zero-flash GPU shader + luminosity calibration");

            TestHighContrastTopEdgeHandoff(app, outDir);
            Pass("High-contrast bright background top-edge Genie handoff continuity (padded box-blur + shadowless-gap guard)");

            TestBlankFramePreventionAndCursorSuppression(app);
            Pass("Handoff atomic reveal order, synchronous surface render, taskbar hotzone pre-refresh, and shared cursor restore guard");

            TestAppFoldersFullLifecycleAndPersistence(app, outDir);
            Pass(nameof(TestAppFoldersFullLifecycleAndPersistence));

            TestFolderMotionLayoutAndVisualProof(app, outDir);
            Pass(nameof(TestFolderMotionLayoutAndVisualProof));

            TestFolderPresentationInterruptions(app, outDir);
            Pass(nameof(TestFolderPresentationInterruptions));

            TestNativeDrawerInteractionsRegression(app, outDir);
            Pass(nameof(TestNativeDrawerInteractionsRegression));

            TestDwmSurfaceReadinessAndDisplaySwitchHandoff(app, outDir);
            Pass(nameof(TestDwmSurfaceReadinessAndDisplaySwitchHandoff));

            TestReorderSpringAndSmoothness(app);
            Pass(nameof(TestReorderSpringAndSmoothness));

            TestSilentAutostartAndStartupNormalization(app);
            Pass(nameof(TestSilentAutostartAndStartupNormalization));

            TestDragGhostOrphanCleanup(app, outDir);
            Pass(nameof(TestDragGhostOrphanCleanup));

            File.WriteAllLines(Path.Combine(outDir, "selftest-report.txt"), log);
            Console.WriteLine(string.Join(Environment.NewLine, log));
            return 0;
        }
        catch (Exception ex)
        {
            log.Add("FAIL: " + ex);
            File.WriteAllLines(Path.Combine(outDir, "selftest-report.txt"), log);
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    static void TestAnimationDiagnosticsAndVisualDetector()
    {
        string folder = DiagnosticsLog.Folder;
        string isolatedFolder = Path.Combine(Environment.GetEnvironmentVariable("MacDrawer_TEST_RESULTS") ?? "", "diagnostics");
        Assert(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MacDrawer_TEST_RESULTS")) &&
            Path.GetFullPath(folder) == Path.GetFullPath(isolatedFolder) &&
            !string.Equals(Path.GetFullPath(folder), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MacDrawer", "diagnostics"), StringComparison.OrdinalIgnoreCase), "diagnostics tests use an isolated output directory");
        TestLongIdleOpenHold();
        string blackBox = Path.Combine(folder, "animation-blackbox.jsonl");
        string incidentFolder = Path.Combine(folder, "incidents");
        string captureFolder = Path.Combine(folder, "visual-captures");
        string[] CaptureFolders() => Directory.Exists(captureFolder)
            ? Directory.GetDirectories(captureFolder).OrderBy(path => path, StringComparer.Ordinal).ToArray()
            : [];
        string[] IncidentFiles() => Directory.Exists(incidentFolder)
            ? Directory.GetFiles(incidentFolder, "*.json").OrderByDescending(path => path, StringComparer.Ordinal).ToArray()
            : [];
        string IncidentFor(AnimationCycle cycle) => IncidentFiles().Single(path => path.EndsWith($"-{cycle.Record.SessionId:N}.json", StringComparison.Ordinal));
        (string Name, long Size, DateTime Modified)[] DiagnosticFiles() =>
            Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("animation-*").OrderBy(f => f.Name)
                    .Select(f => (f.Name, f.Length, f.LastWriteTimeUtc)).ToArray()
                : [];

        var incidentsBefore = IncidentFiles();
        var slow = new AnimationCycle(new());
        slow.Flag("handoff_slow");
        slow.Finish();
        AnimationDiagnostics.WaitForPendingFlush();
        Assert(IncidentFiles().SequenceEqual(incidentsBefore), "handoff_slow alone never creates an incident");
        Assert(File.ReadLines(blackBox).Any(line => line.Contains(slow.Record.SessionId.ToString(), StringComparison.Ordinal)),
            "Tier 1 anomaly appended to blackbox");

        var before = DiagnosticFiles();
        var capturesBefore = CaptureFolders();
        var sessions = new Guid[35];
        for (int i = 0; i < sessions.Length; i++)
        {
            var cycle = new AnimationCycle(new() { Direction = i % 2 == 0 ? "open" : "close" });
            sessions[i] = cycle.Record.SessionId;
            cycle.Phase("snapshot");
            cycle.Frame(16);
            cycle.Submit(0.3);
            cycle.EndVisual(new([], [], -1, -1), []);
            cycle.Finish();
        }
        Assert(AnimationDiagnostics.Snapshot().Select(c => c.SessionId).SequenceEqual(sessions.Skip(5)), "retains latest 30 cycles");
        AnimationDiagnostics.WaitForPendingFlush();
        Assert(DiagnosticFiles().SequenceEqual(before) && CaptureFolders().SequenceEqual(capturesBefore),
            "healthy cycles never write animation files even with a clean visual report");
        Assert(IncidentFiles().SequenceEqual(incidentsBefore), "healthy cycles never create an incident");

        var anomaly = new AnimationCycle(new()
        {
            Trigger = "self-test", SessionUnlockedSinceLastOpen = true, VisualArmReason = "auto:session_unlock"
        });
        anomaly.Flag("handoff_timeout");
        anomaly.Finish();
        AnimationDiagnostics.WaitForPendingFlush();
        string criticalPath = IncidentFor(anomaly);
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(criticalPath)))
        {
            var root = doc.RootElement;
            Assert(root.GetProperty("schemaVersion").GetInt32() == 1 &&
                root.GetProperty("severity").GetString() == "critical_tier1" &&
                root.GetProperty("triggerReasons")[0].GetString() == "handoff_timeout" &&
                root.GetProperty("record").GetProperty("SessionId").GetGuid() == anomaly.Record.SessionId &&
                root.GetProperty("visualCaptureFolder").ValueKind == JsonValueKind.Null, "critical incident includes the triggering cycle");
            var context = root.GetProperty("recentContext").EnumerateArray().ToArray();
            Assert(context.Select(cycle => cycle.GetProperty("SessionId").GetGuid()).SequenceEqual(sessions.TakeLast(6)) &&
                context.All(cycle => !cycle.TryGetProperty("Timeline", out _) &&
                    cycle.GetProperty("VisualAnomalyCodes").GetArrayLength() == 0), "incident includes six preceding cycle summaries");
        }
        var snapshot = AnimationDiagnostics.ExportSnapshotToDisk("self-test");
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(snapshot)))
        {
            Assert(doc.RootElement.GetProperty("cycles").GetArrayLength() == 30, "snapshot contains the entire ring");
            Assert(doc.RootElement.TryGetProperty("capabilityBoundary", out _), "snapshot includes capability boundary");
            Assert(doc.RootElement.GetProperty("recentIncidentFiles")[0].GetProperty("name").GetString() == Path.GetFileName(criticalPath),
                "manual export lists the latest incident");
            foreach (string property in new[] { "visualMode", "manualBurstRemaining", "autoArmedRemaining", "lastAutoArmReason" })
                Assert(doc.RootElement.TryGetProperty(property, out _), "snapshot includes " + property);
        }

        var afterCritical = IncidentFiles();
        var repeated = new AnimationCycle(new());
        repeated.Flag("handoff_timeout");
        repeated.Finish();
        AnimationDiagnostics.WaitForPendingFlush();
        Assert(IncidentFiles().SequenceEqual(afterCritical), "the 60-second cooldown suppresses a second critical incident");

        static VisualFrameSample Sample(string phase, string? defect = null)
        {
            const int width = 96, height = 64;
            byte[] pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int luminance = y < 8 ? 90 : y == (defect == "visual_contour_shift" ? 9 : 8) ? 155 : 110;
                if (defect == "visual_top_edge_darken" && y < 11) luminance -= 12;
                if (defect == "visual_shadow_pop" && y < 8) luminance += 12;
                if (y >= 16)
                {
                    int block = defect == "visual_blur_anomaly" ? 8 : 2;
                    luminance = ((x / block + y / block) & 1) == 0 ? 100 : 150;
                    if (defect == "visual_blank_frame") luminance = 125;
                    if (defect == "visual_flash_luma") luminance += 24;
                }
                int offset = (y * width + x) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = (byte)luminance;
                pixels[offset + 3] = 255;
            }
            return new(width, height, pixels, phase);
        }

        static AnimationCycle PublishVisual(VisualReport report, IReadOnlyList<VisualFrameSample> frames, bool tier1Timeout = false)
        {
            var cycle = new AnimationCycle(new()
            {
                Trigger = "self-test", SessionUnlockedSinceLastOpen = true, VisualArmReason = "auto:session_unlock"
            });
            if (tier1Timeout) cycle.Flag("handoff_timeout");
            cycle.BeginVisual();
            cycle.Finish();
            cycle.EndVisual(report, frames);
            return cycle;
        }

        string?[] defects = [null, "visual_top_edge_darken", "visual_flash_luma", "visual_blank_frame",
            "visual_blur_anomaly", "visual_contour_shift", "visual_shadow_pop"];
        foreach (string? defect in defects)
        {
            VisualFrameSample[] frames = [Sample("pre"), Sample("handoff", defect), Sample("stable")];
            var report = VisualAnomalyDetector.Analyze(frames, 8);
            string? expectedCode = defect == "visual_shadow_pop" ? "visual_contour_shift" : defect;
            Assert(report.Frames.Count == 3, "metrics computed for every controlled frame");
            Assert(expectedCode == null ? report.Anomalies.Count == 0 :
                report.Anomalies.SequenceEqual([new VisualAnomaly(expectedCode, 1)]), "pixel classification for " + (defect ?? "clean"));
            if (defect == "visual_flash_luma")
            {
                var visual = PublishVisual(report, frames, tier1Timeout: true);
                AnimationDiagnostics.WaitForPendingFlush();
                using var incident = JsonDocument.Parse(File.ReadAllBytes(IncidentFor(visual)));
                var visualContext = incident.RootElement;
                string relativeCapture = visualContext.GetProperty("visualCaptureFolder").GetString()!;
                string capture = Path.Combine(folder, relativeCapture);
                Assert(visualContext.GetProperty("severity").GetString() == "visual" &&
                    visualContext.GetProperty("triggerReasons").EnumerateArray().Select(code => code.GetString())
                        .SequenceEqual([defect, "handoff_timeout"]) &&
                    relativeCapture.StartsWith("visual-captures/", StringComparison.Ordinal) &&
                    File.Exists(Path.Combine(capture, "anomaly.png")), "visual incidents bypass cooldown and link the saved capture");
                using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(capture, "report.json")));
                var root = doc.RootElement;
                var keys = root.EnumerateObject().Select(property => property.Name).ToArray();
                Assert(keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == keys.Length, "visual report keys are case-insensitively unique");
                Assert(root.GetProperty("sessionId").GetGuid() == visual.Record.SessionId &&
                    root.GetProperty("direction").GetString() == "open" &&
                    root.GetProperty("trigger").GetString() == "self-test" &&
                    root.GetProperty("visualArmReason").GetString() == "auto:session_unlock" &&
                    root.GetProperty("tier1Anomalies")[0].GetString() == "handoff_timeout" &&
                    root.GetProperty("timeline").GetArrayLength() == visual.Record.Timeline.Count &&
                    root.TryGetProperty("capturedUtc", out _) && root.TryGetProperty("capturedLocal", out _) &&
                    root.GetProperty("environment").GetProperty("SessionUnlockedSinceLastOpen").GetBoolean() &&
                    root.GetProperty("Anomalies")[0].GetProperty("Code").GetString() == defect,
                    "pixel report keeps its visual evidence and explicitly links its Tier 1 context");
            }
        }

        string expired = Path.Combine(incidentFolder, $"incident-9999-expired-{Guid.NewGuid():N}.json");
        File.WriteAllText(expired, "{}");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-15));
        VisualFrameSample[] rotationFrames = [Sample("pre"), Sample("handoff", "visual_blank_frame"), Sample("stable")];
        var rotationReport = VisualAnomalyDetector.Analyze(rotationFrames, 8);
        var rotation = new List<AnimationCycle>();
        for (int i = 0; i < 22; i++) rotation.Add(PublishVisual(rotationReport, rotationFrames));
        AnimationDiagnostics.WaitForPendingFlush();
        Assert(!File.Exists(expired), "incident writes prune files older than 14 days");
        var retained = IncidentFiles();
        Assert(retained.Length == 20 && rotation.TakeLast(20).All(cycle =>
            retained.Any(path => path.EndsWith($"-{cycle.Record.SessionId:N}.json", StringComparison.Ordinal))) &&
            !File.Exists(criticalPath), "incident rotation retains the 20 newest files");
        Assert(CaptureFolders().Length == 15, "visual captures retain 15 directories");

        string archive = Path.Combine(folder, $"animation-self-test-{Guid.NewGuid():N}.zip");
        DiagnosticsLog.Export(archive);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(archive))
        {
            Assert(zip.GetEntry("animation-blackbox.jsonl") != null, "zip contains anomaly file");
            if (File.Exists(blackBox + ".old")) Assert(zip.GetEntry("animation-blackbox.jsonl.old") != null, "zip contains rotated log");
            Assert(zip.GetEntry("animation-ringbuffer.json") != null, "zip contains live ring");
            Assert(zip.Entries.Count(e => e.FullName.StartsWith("incidents/", StringComparison.Ordinal)) == 20 &&
                retained.All(path => zip.GetEntry($"incidents/{Path.GetFileName(path)}") != null), "zip includes all retained incidents");
            using var ring = zip.GetEntry("animation-ringbuffer.json")!.Open();
            using var doc = JsonDocument.Parse(ring);
            Assert(doc.RootElement.GetProperty("recentIncidentFiles").EnumerateArray()
                .Select(file => file.GetProperty("name").GetString()).SequenceEqual(retained.Take(10).Select(Path.GetFileName)),
                "snapshot lists the ten newest incidents");
            Assert(zip.Entries.Any(e => e.FullName.StartsWith("visual-captures/", StringComparison.Ordinal) &&
                e.Name == "report.json"), "zip contains visual report");
        }

        void MeasureCycle()
        {
            var cycle = new AnimationCycle(new());
            cycle.Phase("snapshot");
            cycle.Phase("overlay-shown");
            for (int frame = 0; frame < 50; frame++)
            {
                cycle.Frame(16);
                cycle.Submit(0.4);
            }
            cycle.Phase("handoff-swap");
            cycle.Finish();
        }

        MeasureCycle();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100; i++) MeasureCycle();
        double average = Stopwatch.GetElapsedTime(start).TotalMilliseconds / 100;
        Assert(average < 1.0, $"diagnostic CPU-path time < 1ms/cycle (measured {average:F3}ms)");
        Assert(GC.GetAllocatedBytesForCurrentThread() - allocated < 100 * 8192, "bounded per-cycle allocations");
        Assert(AnimationDiagnostics.Snapshot().Length == 30, "bounded retained memory after 100 cycles");
    }

    static void TestLongIdleOpenHold()
    {
        const long lastEnd = 1;
        long boundary = lastEnd + 300 * Stopwatch.Frequency;
        bool warm = AnimationDiagnostics.IsLongIdleAt(lastEnd, boundary - Stopwatch.Frequency / 1000);
        bool longIdle = AnimationDiagnostics.IsLongIdleAt(lastEnd, boundary);
        Assert(!AnimationDiagnostics.IsLongIdleAt(0, boundary) && !AnimationDiagnostics.IsCurrentlyLongIdle &&
            !warm && longIdle && AnimationDiagnostics.IsLongIdleAt(lastEnd, boundary + 1) &&
            !new AnimationCycleRecord { IdleSecondsSinceLastCycle = 299.999 }.IsLongIdle &&
            new AnimationCycleRecord { IdleSecondsSinceLastCycle = 300 }.IsLongIdle, "idle threshold is inclusive at 300 seconds");
        Assert(!Controller.NeedsExtendedOpenHold(true, false, false, warm) &&
            Controller.NeedsExtendedOpenHold(true, false, false, longIdle) &&
            Controller.NeedsExtendedOpenHold(false, false, false, false) &&
            Controller.NeedsExtendedOpenHold(true, true, false, false) &&
            Controller.NeedsExtendedOpenHold(true, false, true, false), "long idle adds an extended hold without changing warm and recovery paths");
    }

    static void TestVisualMonitorArming()
    {
        static AnimationCycle Begin(AnimationCycleRecord? record = null) => AnimationDiagnostics.BeginCycle(record ?? new());
        if (AnimationDiagnostics.VisualModeForced)
        {
            Assert(Begin().Record.VisualArmReason == "environment:forced", "environment forces an eligible capture");
            return;
        }

        static void ExpectArmed(string reason, AnimationCycle? first = null)
        {
            Assert(!Begin(new() { Direction = "close" }).CaptureVisual, "close leaves the pixel quota intact");
            Assert(!Begin(new() { Trigger = "instant" }).CaptureVisual, "instant transition leaves the pixel quota intact");
            foreach (var cycle in new[] { first ?? Begin(), Begin() })
                Assert(cycle.CaptureVisual && cycle.Record.VisualArmReason == reason, $"captures two openings for {reason}");
            Assert(!Begin().CaptureVisual, $"stops pixel capture after two openings for {reason}");
        }

        ExpectArmed("auto:precursor_handoff_timeout"); // Recorded by the preceding black-box test.
        (AnimationCycleRecord Record, string Reason)[] risks =
        [
            (new() { IsFirstOpenSinceStart = true }, "cold_start"),
            (new() { IdleSecondsSinceLastCycle = 300 }, "long_idle"),
            (new() { DisplayChangedSinceLastOpen = true }, "display_changed"),
            (new() { FullscreenExitSuspected = true }, "fullscreen_exit"),
            (new() { SessionUnlockedSinceLastOpen = true }, "session_unlock"),
            (new() { PowerResumedSinceLastOpen = true }, "power_resume")
        ];
        foreach (var (record, reason) in risks) ExpectArmed("auto:" + reason, Begin(record));

        var recovering = Begin();
        recovering.Renderer(true, 0, true, false, canCaptureHandoff: true);
        ExpectArmed("auto:gpu_device_recovery", recovering);
        var removed = Begin(new() { Direction = "close" });
        removed.Renderer(false, unchecked((int)0x887A0005), false, false);
        ExpectArmed("auto:gpu_device_recovery");

        var dropped = Begin();
        for (int i = 0; i < 3; i++) dropped.Frame(40);
        dropped.Finish();
        ExpectArmed("auto:precursor_frame_drop");

        foreach (bool extended in new[] { false, true })
        foreach (bool over in new[] { false, true })
        {
            var cycle = Begin(new() { ExtendedOpenHold = extended });
            const double landed = 10;
            double duration = (extended ? 300 : 120) + (over ? 1 : 0);
            cycle.Record.Timeline.Add(new(landed, "open-landed", false, false, false, false, false, false, true));
            cycle.Record.Timeline.Add(new(landed + duration, extended ? "overlay-hidden" : "handoff-swap",
                false, false, false, false, false, false, true));
            cycle.Finish();
            Assert(cycle.Record.Anomalies.Contains("handoff_slow") == over, "applies the correct strict handoff threshold");
            if (over) ExpectArmed("auto:precursor_handoff_slow");
            else Assert(!Begin().CaptureVisual, "does not arm at the handoff threshold");
        }

        Begin().Finish("reversed");
        Begin().Finish("cancelled");
        Assert(!Begin().CaptureVisual, "two interruptions do not arm monitoring");
        Begin().Finish("superseded");
        ExpectArmed("auto:precursor_interruptions");

        AnimationDiagnostics.VisualMode = VisualMonitorMode.ManualBurst;
        Begin(new() { DisplayChangedSinceLastOpen = true, Direction = "close" });
        for (int i = 0; i < 12; i++)
            Assert(Begin().Record.VisualArmReason == "manual:burst", "manual burst covers all twelve eligible openings");
        Assert(AnimationDiagnostics.VisualMode == VisualMonitorMode.Off, "manual burst disables itself");
        ExpectArmed("auto:display_changed");

        AnimationDiagnostics.VisualMode = VisualMonitorMode.ManualContinuous;
        Assert(Begin(new() { PowerResumedSinceLastOpen = true }).Record.VisualArmReason == "manual:continuous",
            "manual continuous takes precedence over a high-risk trigger");
        for (int i = 0; i < 20; i++)
            Assert(Begin().Record.VisualArmReason == "manual:continuous", "manual continuous does not expire");
        AnimationDiagnostics.VisualMode = VisualMonitorMode.Off;
        ExpectArmed("auto:power_resume");
    }

    static void TestFullscreenClassification()
    {
        const long framed = 0x00C40000, maximized = 0x01000000;
        (string Name, bool Eligible, bool Covers, bool Client, bool D3D, long Style, bool Fullscreen)[] cases =
        [
            ("exclusive D3D", true, true, false, true, framed, true),
            ("borderless", true, true, true, false, 0, true),
            ("borderless outer bounds", true, true, false, false, 0, true),
            ("WM_NCCALCSIZE with standard styles", true, true, true, false, framed | maximized, true),
            ("maximized standard app with auto-hidden taskbar", true, true, false, false, framed | maximized, false),
            ("ordinary window with stale D3D state", true, false, false, true, framed, false),
            ("ordinary windowed game", true, false, false, false, 0, false),
            ("desktop foreground", false, true, true, true, 0, false),
            ("taskbar foreground", false, true, true, true, 0, false),
            ("own, invisible, minimized or cloaked foreground", false, true, true, true, 0, false)
        ];
        foreach (var (name, eligible, covers, client, d3d, style, fullscreen) in cases)
            Assert(ShellIdentity.EvaluateFullscreenClassification(eligible, covers, client, d3d, style) == fullscreen, name);

        var monitor = new Native.Rect { Left = -1920, Top = 0, Right = 0, Bottom = 1080 };
        var window = new Native.Rect { Left = -1918, Top = 2, Right = -2, Bottom = 1078 };
        Assert(ShellIdentity.CoversMonitor(window, monitor), "two-pixel tolerance on a negative-coordinate display");
        window.Bottom--;
        Assert(!ShellIdentity.CoversMonitor(window, monitor), "three pixels short fails fullscreen coverage");
    }

    static void TestShortcutStateMachineAndConflicts()
    {
        // Valid single & 2..4 key combos
        var single = ShortcutBinding.Create(new[] { 0x77 }); // F8
        var combo2 = ShortcutBinding.Create(new[] { 0xA2, 0x4D }); // LCtrl + M -> normalized Ctrl + M
        var combo4 = ShortcutBinding.Create(new[] { 0x11, 0x12, 0x10, 0x44 }); // Ctrl + Alt + Shift + D
        var tooMany = ShortcutBinding.Create(new[] { 0x11, 0x12, 0x10, 0x5B, 0x44 }); // 5 keys -> invalid
        var modOnly = ShortcutBinding.Create(new[] { 0x11, 0x10 }); // modifiers only -> invalid

        Assert(single != null && single.IsSingle, "F8 single key should be valid");
        Assert(combo2 != null && combo2.Count == 2, "Ctrl+M should be valid");
        Assert(combo4 != null && combo4.Count == 4, "4-key combo should be valid");
        Assert(tooMany == null, "5-key combo must be rejected");
        Assert(modOnly == null, "Modifier-only binding must be rejected");

        // Conflict checks: identical AND subset
        var ctrlF8 = ShortcutBinding.Create(new[] { 0x11, 0x77 })!;
        Assert(single!.ConflictsWith(ShortcutBinding.Create(new[] { 0x77 })), "Identical binding must conflict");
        Assert(single.ConflictsWith(ctrlF8), "Subset single F8 must conflict with Ctrl+F8");
        Assert(ctrlF8.ConflictsWith(single), "Superset Ctrl+F8 must conflict with F8");
        Assert(!combo2!.ConflictsWith(combo4), "Disjoint combos must not conflict");

        const int alt = 0xA4, space = 0x20, ctrl = 0xA2, shift = 0xA0, tab = 0x09;
        var altSpace = ShortcutBinding.Create([alt, space])!;
        Assert(altSpace.ConflictsWith(ShortcutBinding.Create([0xA5, space])), "Left and right Alt normalize to the same binding");
        Assert(altSpace.ConflictsWith(ShortcutBinding.Create([ctrl, alt, space])), "Alt+Space conflicts with its superset");
        Assert(!altSpace.ConflictsWith(ShortcutBinding.Create([ctrl, space])), "Sharing Space alone is not a conflict");

        var state = new ShortcutStateMachine();
        var asyncDown = new HashSet<int>();
        ShortcutBinding? toggle = altSpace;
        ShortcutBinding? pin = combo4;
        long now = 0;
        bool fullscreen = false, editing = false, recording = false;
        bool Allowed(ShortcutBinding binding) => !fullscreen && !(editing && binding.IsSingle);
        ShortcutDecision Down(int key)
        {
            var decision = state.FeedKeyDown(key, recording ? null : toggle, recording ? null : pin,
                ++now, asyncDown.Contains, Allowed);
            if (!decision.Consume) asyncDown.Add(key);
            return decision;
        }
        bool Up(int key)
        {
            bool consumed = state.FeedKeyUp(key, Allowed);
            if (!consumed) asyncDown.Remove(key);
            return consumed;
        }
        var toggleAndMask = new ShortcutDecision(ShortcutAction.ToggleDrawer, Consume: true, MaskMenu: true);
        var consumeOnly = new ShortcutDecision(ShortcutAction.None, Consume: true);

        Assert(Down(alt) == default, "Alt alone must pass through");
        Assert(Down(space) == toggleAndMask, "Alt+Space must consume Space and request the release menu mask");
        for (int i = 0; i < 30; i++)
        {
            now += 250;
            Assert(Down(space) == consumeOnly, "Auto-repeat must be consumed without re-triggering or re-masking");
        }
        Assert(!Up(alt) && Down(alt) == default, "Re-pressing Alt with Space still held must pass through");
        Assert(Down(space) == consumeOnly, "Modifier re-press must not turn a repeat into a new shortcut");
        Assert(Up(space) && Down(space) == toggleAndMask, "A fresh Space press while Alt is held must fire again");
        Assert(Up(space) && !Up(alt), "Only the owned Space release must be consumed");

        Down(tab);
        asyncDown.Remove(tab); // Missed release of a forwarded key.
        Down(alt);
        Assert(Down(space) == toggleAndMask, "A missed Tab release must not block the next Alt+Space");
        asyncDown.Remove(alt); // Missed release of a forwarded modifier.
        now += ShortcutStateMachine.ConsumedKeyIdleMs; // No repeat and no observed release of swallowed Space.
        Assert(Down(alt) == default && Down(space) == toggleAndMask, "Missing both releases must recover after input goes quiet");
        state.Reset(); // A desktop switch resets swallowed state without waiting for the idle timeout.
        asyncDown.Clear();
        Assert(Down(alt) == default && Down(space) == toggleAndMask, "Desktop return must allow the first Alt+Space");
        Assert(Up(space) && !Up(alt), "Desktop return must preserve release pairing");

        fullscreen = true;
        Assert(Down(alt) == default && Down(space) == default && Down(space) == default,
            "Fullscreen suppression must forward both keys and all repeats without masking");
        Assert(!state.HasConsumedKeys, "fullscreen chord leaves no consumed key ownership");
        fullscreen = false;
        Assert(Down(space) == default && !Up(space), "Leaving fullscreen during a held press must not trigger it");
        Assert(Down(space) == toggleAndMask, "A fresh press after leaving fullscreen must work");
        fullscreen = true;
        Assert(Down(space) == default && !Up(space) && !Up(alt), "Entering fullscreen during an owned press must pass input through");
        fullscreen = false;
        Assert(Down(alt) == default && Down(space) == toggleAndMask && Up(space) && !Up(alt),
            "first complete Alt+Space pair after leaving fullscreen is available without a timeout");

        recording = true;
        Assert(Down(alt) == default && Down(space) == default, "Recording must receive the entire chord");
        recording = false;
        Assert(Down(space) == default && !Up(space) && !Up(alt), "Resuming while a recorder key is held must not trigger it");
        toggle = single;
        editing = true;
        Assert(Down(0x77) == default && !Up(0x77), "A single-key shortcut must pass through during text editing");
        editing = false;
        Assert(Down(0x77) == new ShortcutDecision(ShortcutAction.ToggleDrawer, Consume: true) && Up(0x77),
            "An allowed single-key shortcut must consume its press and release");

        toggle = ShortcutBinding.Create([ctrl, 0x4D, 0x4E]);
        Down(ctrl);
        Assert(Down(0x4D) == default && Down(0x4E) == new ShortcutDecision(ShortcutAction.ToggleDrawer, Consume: true),
            "A three-key chord with two non-modifiers must consume only its completing key");
        Assert(Up(0x4E) && !Up(0x4D), "Earlier non-modifier releases must pass through");
        Down(alt);
        Down(shift);
        Assert(Down(0x44) == new ShortcutDecision(ShortcutAction.TogglePin, Consume: true, MaskMenu: true),
            "The four-key pin shortcut must dispatch the pin action");
    }

    static void TestReadOnlyMigrationIsolation(string outDir)
    {
        string tempRoot = Path.Combine(outDir, "migration-test-" + Guid.NewGuid().ToString("N")[..8]);
        string fakeDesktop = Path.Combine(tempRoot, "desktop");
        Directory.CreateDirectory(fakeDesktop);

        // Helper to snapshot directory hashes
        static Dictionary<string, string> SnapshotDir(string dir)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                map[Path.GetRelativePath(dir, f)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)));
            return map;
        }

        // Case 1: v3 config with real desktop entry + confirmed manual entry + legacy entry
        string srcV3 = Path.Combine(tempRoot, "macdock-v3");
        string dstV3 = Path.Combine(tempRoot, "macdrawer-v3");
        Directory.CreateDirectory(srcV3);
        Directory.CreateDirectory(dstV3);
        string realDesktopFile = Path.Combine(Desktop.UserFolder, "nonexistent-test-placeholder.txt");
        string manualFile = Path.Combine(tempRoot, "manual-tool.exe");
        string v3Json = JsonSerializer.Serialize(new
        {
            Version = 3,
            Mode = "按类型",
            Appearance = "dark",
            DrawerRows = 4,
            DrawerColumns = 7,
            DoubleClickToOpen = false,
            Entries = new object[]
            {
                new { Id = "id1", Path = realDesktopFile, Name = "桌面项", Source = "desktop", AutoName = true },
                new { Id = "id2", Path = manualFile, Name = "手动工具", Source = "manual", Origin = "user-added", AutoName = false },
                new { Id = "id3", Path = @"C:\Windows\notepad.exe", Name = "旧自动项", Source = "legacy", AutoName = true }
            }
        });
        File.WriteAllText(Path.Combine(srcV3, "config.json"), v3Json);
        var beforeV3 = SnapshotDir(srcV3);

        var importedV3 = LegacyMigrator.TryImportReadOnly(dstV3, srcV3);
        var afterV3 = SnapshotDir(srcV3);
        Assert(beforeV3.SequenceEqual(afterV3), "MacDock v3 source directory must remain byte-for-byte untouched");
        Assert(importedV3 != null, "v3 migration must succeed");
        Assert(importedV3!.Mode == "按类型" && importedV3.Appearance == "dark" && importedV3.DrawerRows == 4 && importedV3.DrawerColumns == 7, "v3 preferences must migrate");
        Assert(importedV3.Entries.Any(e => e.Id == "id2" && e.Source == "manual"), "v3 confirmed manual entry must migrate");
        Assert(!importedV3.Entries.Any(e => e.Id == "id3"), "v3 legacy auto-imported entry must NOT leak");

        // Case 2: v1 config where 'manual' was historically ambiguous
        string srcV1 = Path.Combine(tempRoot, "macdock-v1");
        string dstV1 = Path.Combine(tempRoot, "macdrawer-v1");
        Directory.CreateDirectory(srcV1);
        Directory.CreateDirectory(dstV1);
        File.WriteAllText(Path.Combine(srcV1, "config.json"), JsonSerializer.Serialize(new
        {
            Version = 1,
            Entries = new object[]
            {
                new { Id = "oldmanual", Path = @"C:\StartMenu\Auto.lnk", Name = "旧自动导入", Source = "manual" }
            }
        }));
        var beforeV1 = SnapshotDir(srcV1);
        var importedV1 = LegacyMigrator.TryImportReadOnly(dstV1, srcV1);
        var afterV1 = SnapshotDir(srcV1);
        Assert(beforeV1.SequenceEqual(afterV1), "MacDock v1 source directory must remain untouched");
        Assert(importedV1 != null && importedV1.Entries.Count == 0, "v1 ambiguous manual entries must not leak");

        // Case 3: Corrupt config
        string srcBad = Path.Combine(tempRoot, "macdock-bad");
        string dstBad = Path.Combine(tempRoot, "macdrawer-bad");
        Directory.CreateDirectory(srcBad);
        Directory.CreateDirectory(dstBad);
        File.WriteAllText(Path.Combine(srcBad, "config.json"), "{ invalid json !!!");
        var beforeBad = SnapshotDir(srcBad);
        var importedBad = LegacyMigrator.TryImportReadOnly(dstBad, srcBad);
        var afterBad = SnapshotDir(srcBad);
        Assert(beforeBad.SequenceEqual(afterBad), "Corrupt MacDock source directory must remain untouched");
        Assert(importedBad == null, "Corrupt config must safely return null");

        try { Directory.Delete(tempRoot, true); } catch { }
    }

    static void TestIpcRoundTripAndDedup()
    {
        var received = new List<string>();
        using var gotSignal = new ManualResetEventSlim();
        string pipeName = "MacDrawer.SelfTest." + Guid.NewGuid().ToString("N");
        using var server = new SingleInstanceIpc(cmd =>
        {
            lock (received) received.Add(cmd);
            gotSignal.Set();
        }, pipeName);
        server.Start();
        Thread.Sleep(60);

        bool forwarded = SingleInstanceIpc.TryForwardToExisting(SingleInstanceIpc.CmdToggle, 1500, pipeName);
        Assert(forwarded, "IPC forward must succeed and receive ACK");
        Assert(gotSignal.Wait(1000), "IPC server must receive command");
        lock (received) Assert(received.Count == 1 && received[0] == SingleInstanceIpc.CmdToggle, "Expected single TOGGLE command");
        Assert(SingleInstanceIpc.TryForwardToExisting(SingleInstanceIpc.CmdExportDiag, 1500, pipeName),
            "diagnostic export waits for command completion");
        lock (received) Assert(received.SequenceEqual([SingleInstanceIpc.CmdToggle, SingleInstanceIpc.CmdExportDiag]),
            "expected single EXPORT_DIAG command");
    }

    static void TestGenieMathAndVisualProof(string outDir)
    {
        var win = new GenieRf(600, 480, 1400, 1080); // 800x600 drawer
        var icon = new GenieRf(1100, 1392, 1144, 1440); // off-center taskbar icon (right of drawer center)

        // 1. Start (p=0) matches exact window bounds; End (p=1) converges into icon bounds
        var s0 = GenieShape.At(win, icon, 0.0f);
        var r0Top = s0.RowOf(win.T + 1)!.Value;
        var r0Bot = s0.RowOf(win.B - 1)!.Value;
        Assert(MathF.Abs(r0Top.Left - win.L) < 0.5f && MathF.Abs(r0Top.Right - win.R) < 0.5f, "p=0 top must match window width");
        Assert(MathF.Abs(r0Bot.Left - win.L) < 0.5f && MathF.Abs(r0Bot.Right - win.R) < 0.5f, "p=0 bottom must match window width");

        var s1 = GenieShape.At(win, icon, 1.0f);
        var r1Mid = s1.RowOf((icon.T + icon.B) * 0.5f)!.Value;
        Assert(MathF.Abs(r1Mid.Left - icon.L) < 0.5f && MathF.Abs(r1Mid.Right - icon.R) < 0.5f, "p=1 must converge into taskbar icon");

        // 2. Mid-flight funnel curvature: bottom narrows significantly more than top (true Genie pinch, not uniform scale!)
        var sMid = GenieShape.At(win, icon, 0.45f);
        var spMid = sMid.Span()!.Value;
        var topRow = sMid.RowOf(spMid.Top + 4)!.Value;
        var midRow = sMid.RowOf((spMid.Top + spMid.Bottom) * 0.5f)!.Value;
        var botRow = sMid.RowOf(spMid.Bottom - 4)!.Value;
        float wTop = topRow.Right - topRow.Left;
        float wMid = midRow.Right - midRow.Left;
        float wBot = botRow.Right - botRow.Left;
        Assert(wTop > wMid + 20f && wMid > wBot + 10f,
            $"Genie funnel must pinch nonlinearly from top to bottom (wTop={wTop:F1}, wMid={wMid:F1}, wBot={wBot:F1})");

        // 3. Top-dock mirror symmetry
        var topIcon = new GenieRf(1100, 0, 1144, 48);
        var sFlip = GenieShape.At(win, topIcon, 0.45f);
        Assert(sFlip.Flipped, "Icon above window must use flipped mirror space");
        var spFlip = sFlip.Span()!.Value;
        var fTop = sFlip.RowOf(spFlip.Top + 4)!.Value;
        var fBot = sFlip.RowOf(spFlip.Bottom - 4)!.Value;
        Assert((fBot.Right - fBot.Left) > (fTop.Right - fTop.Left) + 20f, "Flipped funnel must pinch toward top icon");

        // 4. Bezier monotonicity and InverseBezier accuracy for mid-flight reversal
        float prevB = -1f;
        for (int i = 0; i <= 20; i++)
        {
            float x = i / 20f;
            float y = GenieShape.Bezier(GenieShape.RestoreEase, x);
            Assert(y >= prevB - 1e-5f, "RestoreEase must be monotonic");
            float inv = GenieShape.InverseBezier(GenieShape.RestoreEase, y);
            Assert(MathF.Abs(inv - x) < 1e-3f, $"InverseBezier round-trip mismatch at x={x}: got {inv}");
            prevB = y;
        }

        // 5. Opacity holds 1.0 until 0.76 then smoothly fades to 0
        Assert(GenieShape.OpacityF(0.0f) == 1.0f && GenieShape.OpacityF(0.75f) == 1.0f, "Opacity must stay 1.0 through p=0.75");
        Assert(GenieShape.OpacityF(0.88f) is > 0.2f and < 0.8f && GenieShape.OpacityF(1.0f) == 0.0f, "Opacity must fade over final 24%");

        // 6. Visual proof filmstrip of Lucent Genie funnel deformation
        int sw = 320, sh = 220;
        var px = new uint[sw * sh];
        for (int y = 0; y < sh; y++)
        {
            for (int x = 0; x < sw; x++)
            {
                bool isHeader = y < 32;
                bool isTile = !isHeader && ((x - 20) % 68) is >= 0 and < 48 && ((y - 44) % 58) is >= 0 and < 42;
                px[y * sw + x] = isHeader ? 0xFF2B3448u : isTile ? 0xFF4F8FF7u : 0xFF1E2432u;
            }
        }
        var snap = new GenieSnapshot(sw, sh, 20f, px);
        var demoWin = new GenieRf(20, 20, 20 + sw, 20 + sh);
        var demoIcon = new GenieRf(260, 290, 296, 326);
        float[] steps = { 0.0f, 0.25f, 0.45f, 0.65f, 0.82f };
        int cellW = 360, cellH = 340;
        using var strip = new Drawing.Bitmap(cellW * steps.Length, cellH, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(strip))
        {
            g.Clear(Drawing.Color.FromArgb(255, 16, 18, 24));
            for (int s = 0; s < steps.Length; s++)
            {
                var buf = GenieCpuFunnel.RenderToBuffer(demoWin, demoIcon, snap, steps[s], out int fw, out int fh);
                using var frameBmp = new Drawing.Bitmap(fw, fh, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var bd = frameBmp.LockBits(new Drawing.Rectangle(0, 0, fw, fh), Drawing.Imaging.ImageLockMode.WriteOnly, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    unsafe
                    {
                        fixed (uint* src = buf)
                            Buffer.MemoryCopy(src, (void*)bd.Scan0, (long)fw * fh * 4, (long)fw * fh * 4);
                    }
                }
                finally { frameBmp.UnlockBits(bd); }
                g.DrawImageUnscaled(frameBmp, s * cellW + 10, 10);
                // Draw anchor icon target marker
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(180, 255, 200, 60), 1.5f);
                g.DrawRectangle(pen, s * cellW + 10 + (demoIcon.L - 20), 10 + (demoIcon.T - 20), demoIcon.Width, demoIcon.Height);
            }
        }
        strip.Save(Path.Combine(outDir, "genie-funnel-strip.png"), Drawing.Imaging.ImageFormat.Png);
    }

    static bool TestDrawerAndSettingsLiveRender(Application app, string outDir)
    {
        string isolatedProfile = Path.Combine(outDir, "isolated-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 8, DrawerRows = 4
        }));

        using var controller = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);

        // Verify toggle & pin shortcuts via controller + conflict guard
        var f8 = ShortcutBinding.Create(new[] { 0x77 })!;
        var ctrlShiftP = ShortcutBinding.Create(new[] { 0x11, 0x10, 0x50 })!;
        Assert(controller.SetToggleShortcut(f8, out _), "Setting toggle shortcut should succeed");
        Assert(!controller.SetPinShortcut(f8, out var err) && !string.IsNullOrEmpty(err), "Conflicting pin shortcut must be rejected");
        Assert(controller.SetPinShortcut(ctrlShiftP, out _), "Non-conflicting pin shortcut should succeed");

        // Open drawer in dark mode and capture visual proof
        Theme.Apply("dark");
        controller.Store.Data.Appearance = "dark";
        controller.Store.Data.ReducedMotion = true;
        controller.OpenDrawer();
        Pump(app, 220);

        var drawer = controller.Drawer!;
        Assert(drawer.IsVisible, "Drawer must be visible after OpenDrawer");
        Assert(drawer.PanelWidth > 300 && drawer.PanelHeight > 200, "Drawer must have valid layout dimensions");

        // Render visual proof of drawer (dark theme)
        RenderElementToPng(drawer.Surface!, Path.Combine(outDir, "drawer-dark.png"));

        // Verify pin state blocks non-forced close, while forced close still works
        controller.TogglePin();
        Assert(controller.DrawerPinned, "DrawerPinned should be true after TogglePin");
        controller.CloseDrawer(force: false);
        Assert(drawer.IsVisible, "Pinned drawer must not auto-close on non-forced close");

        // Switch to light theme and capture visual proof
        Theme.Apply("light");
        drawer.UpdatePinVisual();
        drawer.Render();
        Pump(app, 120);
        RenderElementToPng(drawer.Surface!, Path.Combine(outDir, "drawer-light.png"));

        // Forced close (simulating toggle shortcut) must close even when pinned
        controller.CloseDrawer(force: true);
        Pump(app, 80);
        Assert(!drawer.IsVisible, "Forced close must close even when pinned");

        // Restore unpinned mode before running topmost GlassFixture compositing test
        controller.TogglePin();
        Assert(!controller.DrawerPinned, "DrawerPinned should be false after unpinning");

        bool desktopPixels = TestGlassTransitions(app, controller, drawer, outDir);

        // Render settings window visual proof
        Theme.Apply("dark");
        var settings = Dialogs.Settings(controller);
        settings.Show();
        Pump(app, 180);
        RenderElementToPng(settings.Content as UIElement ?? settings, Path.Combine(outDir, "settings-dark.png"));
        TestAltSpaceRecording(settings, controller);
        settings.Close();

        try { Directory.Delete(isolatedProfile, true); } catch { }
        return desktopPixels;
    }

    static void TestAltSpaceRecording(Window settings, Controller controller)
    {
        static IEnumerable<DependencyObject> Visuals(DependencyObject root)
        {
            yield return root;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Visuals(VisualTreeHelper.GetChild(root, i)))
                    yield return child;
        }

        var record = Visuals(settings).OfType<Button>().Single(b => Equals(b.Content, controller.ToggleShortcutDisplay));
        var switches = Visuals(settings).OfType<CheckBox>().ToArray();
        CheckBox FindSwitch(string label) => switches.Single(check =>
            System.Windows.Automation.AutomationProperties.GetName(check).StartsWith(label, StringComparison.Ordinal));
        var burst = FindSwitch("视觉像素诊断");
        var continuous = FindSwitch("持续视觉监测");
        if (!AnimationDiagnostics.VisualModeForced)
        {
            void ClickSwitch(CheckBox check)
            {
                check.IsChecked = check.IsChecked != true;
                check.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            }
            ClickSwitch(burst);
            Assert(burst.IsChecked == true && continuous.IsChecked == false &&
                AnimationDiagnostics.VisualMode == VisualMonitorMode.ManualBurst, "settings enable burst mode");
            ClickSwitch(continuous);
            Assert(burst.IsChecked == false && continuous.IsChecked == true &&
                AnimationDiagnostics.VisualMode == VisualMonitorMode.ManualContinuous, "settings switches are mutually exclusive");
            AnimationDiagnostics.VisualMode = VisualMonitorMode.Off;
            Assert(burst.IsChecked == false && continuous.IsChecked == false, "settings follow a mode change outside the dialog");
        }
        else Assert(burst.IsEnabled == false && continuous.IsChecked == true && continuous.IsEnabled == false,
            "settings show and honor the environment override");

        var source = (HwndSource)PresentationSource.FromVisual(settings)!;
        void KeyEdge(Key key, RoutedEvent routedEvent)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = routedEvent };
            settings.RaiseEvent(args);
            Assert(args.Handled, $"Recorder must handle {routedEvent.Name} for {key}");
        }

        record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        KeyEdge(Key.LeftAlt, Keyboard.PreviewKeyDownEvent);
        KeyEdge(Key.Space, Keyboard.PreviewKeyDownEvent);
        KeyEdge(Key.Space, Keyboard.PreviewKeyUpEvent);
        Assert(controller.Store.Data.ToggleShortcutKeys?.SequenceEqual(new[] { 0x12, 0x20 }) == true,
            "Recorder must save Alt+Space on release");
        KeyEdge(Key.LeftAlt, Keyboard.PreviewKeyUpEvent);

        record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        KeyEdge(Key.RightAlt, Keyboard.PreviewKeyDownEvent);
        KeyEdge(Key.Escape, Keyboard.PreviewKeyDownEvent);
        KeyEdge(Key.Escape, Keyboard.PreviewKeyUpEvent);
        KeyEdge(Key.RightAlt, Keyboard.PreviewKeyUpEvent);
        Assert(controller.Store.Data.ToggleShortcutKeys?.SequenceEqual(new[] { 0x12, 0x20 }) == true,
            "Cancelling with Alt held must preserve the saved binding");
    }

    static void TestIconSizeCustomizationAndPersistence(Application app, string outDir)
    {
        // 1. At 1080p the default grid scales to 75% of the reference dimensions.
        var baseLayout = new Layout(1920, 1040, 0, 0, 48, 0, 1920, 1080);
        var qhdDefault = new Layout(2560, 1392, 0, 0, 48, 0, 2560, 1440);
        Assert(!baseLayout.UsesCustomIconSize && baseLayout.DrawerIcon == 45, "Default icon size must be 45 DIP on 1080p");
        Assert(Math.Abs(baseLayout.DrawerTile - .75 * qhdDefault.DrawerTile) < 1e-6, "Default tile width must scale at 1080p");
        Assert(Math.Abs(baseLayout.DrawerTileHeight - .75 * qhdDefault.DrawerTileHeight) < 1e-6, "Default tile height must scale at 1080p");
        Assert(Math.Abs(baseLayout.RowHeight - .75 * qhdDefault.RowHeight) < 1e-6, "Default row height must scale at 1080p");
        Assert(Math.Abs(baseLayout.ListIcon - 36) < 1e-6, "Default list icon size must stay 36 DIP");

        // 1b. 2560x1440 dedicated default layout: 6 visible rows, 10 columns, 60 DIP icon size
        Assert(!qhdDefault.UsesCustomIconSize && qhdDefault.DrawerIcon == 60 && qhdDefault.DefaultIconSizeDip == 60,
            $"2560x1440 default icon size must be 60 DIP (got {qhdDefault.DrawerIcon})");
        Assert(qhdDefault.EffectiveRows == 6 && qhdDefault.VisibleRows == 6,
            $"2560x1440 default visible rows must be 6 (got effective={qhdDefault.EffectiveRows}, visible={qhdDefault.VisibleRows})");
        Assert(qhdDefault.EffectiveColumns == 10 && qhdDefault.Columns == 10,
            $"2560x1440 default columns must be 10 (got effective={qhdDefault.EffectiveColumns}, actual={qhdDefault.Columns})");

        // 1c. 2560x1440 user overrides must remain intact and never be overwritten by default preset
        var qhdCustom = new Layout(2560, 1392, 4, 8, 48, 72, 2560, 1440);
        Assert(qhdCustom.UsesCustomIconSize && Math.Abs(qhdCustom.DrawerIcon - 72.0) < 1e-6 && qhdCustom.EffectiveRows == 4 && qhdCustom.EffectiveColumns == 8,
            "2560x1440 custom layout overrides must be preserved");

        // 1d. UHD at 150% has the same logical dimensions as the reference screen.
        var uhdDefault = new Layout(3840 / 1.5, 2088 / 1.5, ScreenWidthDip: 3840 / 1.5, ScreenHeightDip: 2160 / 1.5);
        Assert(uhdDefault.Columns == 10 && uhdDefault.VisibleRows == 6 && uhdDefault.DrawerIcon == 60,
            "UHD at 150% must match the reference default");

        // 2. 4 DIP step normalization and clamping
        Assert(Layout.NormalizeIconSizeDip(0) == 0, "0 must stay 0 (default)");
        Assert(Layout.NormalizeIconSizeDip(10) == Layout.MinIconSizeDip, "Below min must clamp to 32");
        Assert(Layout.NormalizeIconSizeDip(120) == Layout.MaxIconSizeDip, "Above max must clamp to 96");
        Assert(Layout.NormalizeIconSizeDip(49) == 48 && Layout.NormalizeIconSizeDip(50) == 52, "Odd values must snap to 4 DIP steps");

        string isolatedProfile = Path.Combine(outDir, "isolated-iconsize-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 6, DrawerRows = 3, ReducedMotion = true
        }));

        try
        {
            using (var c = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false))
            {
                Theme.Apply("light");
                c.OpenDrawer();
                Pump(app, 140);
                var d = c.Drawer!;
                Assert(d.IsVisible, "Drawer should open for icon size visual proof");
                RenderElementToPng(d.Surface!, Path.Combine(outDir, "drawer-icon-default.png"));

                // Min (32 DIP)
                Assert(c.SetIconSizeDip(32, persist: true), "SetIconSizeDip(32) must succeed");
                Pump(app, 100);
                Assert(Math.Abs(c.Layout.DrawerIcon - 32) < 0.01 && c.Layout.DrawerTileHeight > c.Layout.DrawerIcon + 2 * c.Layout.DrawerLabelLine,
                    "Min icon size tile must have room for icon + 2-line label");
                RenderElementToPng(d.Surface!, Path.Combine(outDir, "drawer-icon-32.png"));

                // Continuous stepping (40 -> 56 -> 72 -> 96)
                foreach (int sz in new[] { 40, 56, 72, 96 })
                {
                    Assert(c.SetIconSizeDip(sz, persist: false), $"Continuous SetIconSizeDip({sz}) must succeed");
                    Pump(app, 45);
                    Assert(Math.Abs(c.Layout.DrawerIcon - sz) < 0.01, $"Layout.DrawerIcon must update immediately to {sz}");
                    Assert(d.PanelWidth > 220 && d.PanelHeight > 160, $"Drawer bounds must remain valid at {sz} DIP");
                }
                c.SaveIconSizeDip();
                d.EnsureIconsReady(loadMissingSynchronously: true);
                Pump(app, 120);
                RenderElementToPng(d.Surface!, Path.Combine(outDir, "drawer-icon-96.png"));

                // ListView compatibility at max icon size
                c.Store.Data.ListView = true;
                d.Render();
                d.EnsureIconsReady(loadMissingSynchronously: true);
                Pump(app, 120);
                Assert(c.Layout.ListIcon >= 48 && c.Layout.ListRowHeight > c.Layout.ListIcon + 10, "ListView row height must scale cleanly with large icon");
                RenderElementToPng(d.Surface!, Path.Combine(outDir, "drawer-list-96.png"));

                // Reset back to default (0), then persist 72 DIP for restart verification
                c.Store.Data.ListView = false;
                Assert(c.SetIconSizeDip(0, persist: true), "Restore default icon size must succeed");
                Assert(!c.Layout.UsesCustomIconSize && c.Store.Data.DrawerIconSizeDip == 0, "Default state must be restored");
                Assert(c.SetIconSizeDip(72, persist: true), "Persist 72 DIP for restart test");
                c.CloseDrawer(force: true);
                Pump(app, 60);
            }

            // Simulate app restart and verify persisted 72 DIP is restored
            using (var c2 = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false))
            {
                Assert(c2.Store.Data.DrawerIconSizeDip == 72, $"Restarted Store must restore DrawerIconSizeDip=72 (got {c2.Store.Data.DrawerIconSizeDip})");
                Assert(Math.Abs(c2.Layout.DrawerIcon - 72) < 0.01, "Restarted Layout must apply persisted 72 DIP");
            }
        }
        finally { try { Directory.Delete(isolatedProfile, true); } catch { } }
    }

    static void TestDefaultDrawerLayoutMatrix()
    {
        var screens = new (int Width, int Height, double Scale, int WorkWidth, int WorkHeight, int Icon)[]
        {
            (2560, 1440, 1, 2560, 1392, 60),
            (1920, 1080, 1, 1920, 1032, 45),
            (1920, 1080, 1.25, 1920, 1020, 36),
            (1920, 1080, 1.5, 1920, 1008, 32),
            (3840, 2160, 1.5, 3840, 2088, 60),
            (3840, 2160, 1, 3840, 2112, 90),
            (1366, 768, 1, 1366, 720, 32),
            (1024, 600, 1, 1024, 552, 32),
            (7680, 4320, 1, 7680, 4272, 96),
            (1080, 1920, 1, 1032, 1920, 32),
            (2880, 1800, 1, 2880, 1752, 68)
        };
        const double tolerance = 1e-6;
        foreach (var (width, height, scale, workWidth, workHeight, icon) in screens)
        {
            string screen = $"{width}x{height} at {scale:P0}";
            var l = new Layout(workWidth / scale, workHeight / scale, DesktopIconDip: 72,
                ScreenWidthDip: width / scale, ScreenHeightDip: height / scale);
            Assert(!l.UsesCustomIconSize && l.DefaultIconSizeDip == icon && l.DrawerIcon == icon,
                $"{screen}: expected exactly {icon} DIP, got {l.DrawerIcon}");
            Assert(l.EffectiveRows == 6 && l.EffectiveColumns == 10 && l.VisibleRows == 6 && l.Columns == 10,
                $"{screen}: expected 6 visible rows and 10 rendered columns");

            var (tileWidth, gap, gridWidth, chrome) = DrawerWindow.GridMetrics(l, scale);
            double panelWidth = Math.Round(l.DrawerWidth * scale) / scale;
            double gridHeight = 5 * l.RowHeight + l.DrawerTileHeight;
            Assert(gap > 0 && tileWidth >= l.DrawerIcon + 6 && l.RowHeight >= l.DrawerTileHeight,
                $"{screen}: tiles, borders and gaps must fit without overlap");
            Assert(Math.Abs(gridWidth - (10 * tileWidth + 9 * gap)) < tolerance &&
                gridWidth + 2 * chrome + l.ScrollReserve <= panelWidth + tolerance &&
                panelWidth + 2 * SoftContour.Pad <= l.WorkWidth + tolerance,
                $"{screen}: rendered grid and drawer must fit the work area width");
            Assert(gridHeight <= l.GridHeight + tolerance && 6 * l.RowHeight <= l.GridHeight + tolerance &&
                l.DrawerHeight + l.DrawerBottomGap + SoftContour.Pad <= l.WorkHeight + tolerance,
                $"{screen}: the complete grid, header and footer must fit the work area height");
            Assert(l.DrawerLabelFontSize >= 11.5 && l.DrawerLabelLine >= l.DrawerLabelFontSize + 3 &&
                l.DrawerTileHeight >= l.DrawerIcon + l.DrawerLabelGap + 2 * l.DrawerLabelLine + 2,
                $"{screen}: each tile must fit the icon and two readable label lines inside its border");
        }
    }

    static void TestDrawerLayoutSettings(Application app, string outDir)
    {
        static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var element in Descendants(child))
                    yield return element;
        }

        string profile = Path.Combine(outDir, "isolated-layout-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        string configPath = Path.Combine(profile, "config.json");
        // Older profiles omit all three layout fields.
        File.WriteAllText(configPath, """
            {"Version":1,"AutoCheckUpdates":false,"Appearance":"light","FirstRunPinHintShown":true,
             "Entries":[{"Id":"fixture","Path":"fixture.txt","Name":"Layout fixture","Source":"manual"}]}
            """);

        Controller OpenController() => new(app, configRoot: profile, enableTrayAndHooks: false,
            testDisplayProvider: monitor => monitor == "test-small"
                ? (new Native.Rect { Left = 2560, Right = 4480, Bottom = 1020 }, 1.25, 1920, 1080, 60)
                : (new Native.Rect { Right = 2560, Bottom = 1392 }, 1, 2560, 1440, 60));

        try
        {
            using (var c = OpenController())
            {
                Assert(c.Layout.DrawerIcon == 60 && c.Layout.VisibleRows == 6 && c.Layout.Columns == 10,
                    "A pre-existing config without overrides must start at 60 DIP and 6x10 on the reference screen");
                var settings = Dialogs.Settings(c);
                var controls = Descendants(settings).ToArray();
                Button FindButton(string name) => controls.OfType<Button>().Single(b => Equals(b.Content, name));
                ComboBox FindChoice(string name) => controls.OfType<ComboBox>().Single(b =>
                    System.Windows.Automation.AutomationProperties.GetName(b) == name);
                void Click(string name)
                {
                    var button = FindButton(name);
                    Assert(button.IsEnabled, $"{name} must be enabled");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                var slider = controls.OfType<Slider>().Single();
                var rows = FindChoice("抽屉可见行数");
                var cols = FindChoice("抽屉列数");
                bool ShowsAutomaticIcon(int icon) => slider.Value == icon &&
                    controls.OfType<TextBlock>().Any(label => label.Text == $"默认 ({icon} DIP)");
                bool ShowsAutomaticGrid() => Equals(rows.SelectedItem, "自动（6）") && Equals(cols.SelectedItem, "自动（10）");

                try
                {
                    Assert(ShowsAutomaticIcon(60) && ShowsAutomaticGrid(), "Settings must show the reference defaults initially");
                    Assert(controls.OfType<TextBlock>().Any(label => label.Text == "MacDrawer " + ReleaseUpdates.CurrentVersion),
                        "Settings must show the assembly's informational version");
                    Assert(c.SetMonitorPreference("test-small") && c.Layout.DrawerIcon == 36 && ShowsAutomaticIcon(36) &&
                        c.Layout.VisibleRows == 6 && c.Layout.Columns == 10 && ShowsAutomaticGrid(),
                        "Open Settings and drawer defaults must follow the selected screen");
                    Assert(c.SetMonitorPreference("") && c.Layout.DrawerIcon == 60 && ShowsAutomaticIcon(60),
                        "Switching back must restore 60 DIP while automatic mode is active");

                    slider.Value = 68;
                    Click("+");
                    rows.SelectedItem = "4";
                    cols.SelectedItem = "8";
                    Click("保存布局");
                    Assert(c.SetMonitorPreference("test-small") && slider.Value == 72 && c.Layout.DrawerIcon == 72 &&
                        c.Layout.VisibleRows == 4 && c.Layout.Columns == 8,
                        "Manual icon size and grid must take precedence after a monitor switch");
                }
                finally { settings.Close(); }
            }

            using (var c = OpenController())
            {
                Assert(c.Store.Data.Monitor == "test-small" && c.Store.Data.DrawerIconSizeDip == 72 &&
                    c.Store.Data.DrawerRows == 4 && c.Store.Data.DrawerColumns == 8 &&
                    c.Layout.DrawerIcon == 72 && c.Layout.VisibleRows == 4 && c.Layout.Columns == 8,
                    "Reload must apply all saved overrides on the selected monitor");
                Assert(c.SetMonitorPreference(""), "Select the reference screen for the restore buttons");
                var settings = Dialogs.Settings(c);
                var controls = Descendants(settings).ToArray();
                void Click(string name)
                {
                    var button = controls.OfType<Button>().Single(b => Equals(b.Content, name));
                    Assert(button.IsEnabled, $"{name} must be enabled");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                try
                {
                    Click("恢复默认");
                    Assert(c.Store.Data.DrawerIconSizeDip == 0 && c.Layout.DrawerIcon == 60 &&
                        controls.OfType<Slider>().Single().Value == 60 &&
                        controls.OfType<TextBlock>().Any(label => label.Text == "默认 (60 DIP)") &&
                        c.Store.Data.DrawerRows == 4 && c.Store.Data.DrawerColumns == 8,
                        "Restore default icon must clear only the icon override and immediately display 60 DIP");
                    Click("重置");
                    Assert(c.Store.Data.DrawerRows == 0 && c.Store.Data.DrawerColumns == 0 &&
                        c.Layout.DrawerIcon == 60 && c.Layout.VisibleRows == 6 && c.Layout.Columns == 10 &&
                        controls.OfType<ComboBox>().Any(b => Equals(b.SelectedItem, "自动（6）")) &&
                        controls.OfType<ComboBox>().Any(b => Equals(b.SelectedItem, "自动（10）")),
                        "Grid reset must save automatic values immediately and show the reference 6x10");
                }
                finally { settings.Close(); }
            }

            using (var c = OpenController())
            {
                Assert(c.Store.Data.DrawerIconSizeDip == 0 && c.Store.Data.DrawerRows == 0 && c.Store.Data.DrawerColumns == 0 &&
                    c.Layout.DrawerIcon == 60 && c.Layout.VisibleRows == 6 && c.Layout.Columns == 10,
                    "Reload after the reset buttons must keep automatic mode");
                Assert(c.Store.Data.Appearance == "light" && !c.Store.Data.AutoCheckUpdates &&
                    c.Store.Data.Entries.Any(e => e.Id == "fixture" && e.Name == "Layout fixture"),
                    "Saving overrides and resets must preserve unrelated config fields and entries");
            }
        }
        finally { try { Directory.Delete(profile, true); } catch { } }
    }

    static void TestPinnedShowDesktopAndGenieHandoff(Application app, string outDir)
    {
        string isolatedProfile = Path.Combine(outDir, "isolated-pin-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 6, DrawerRows = 3, ReducedMotion = true
        }));

        try
        {
            using var c = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);
            c.OpenDrawer();
            Pump(app, 120);
            var d = c.Drawer!;
            c.TogglePin();
            Assert(c.DrawerPinned && d.IsVisible, "Drawer must be pinned and visible");

            // 1. Pinned drawer must block WM_SYSCOMMAND SC_MINIMIZE
            Native.SendMessage(d.Handle, 0x0112 /* WM_SYSCOMMAND */, new nint(0xF020 /* SC_MINIMIZE */), 0);
            Pump(app, 80);
            Assert(d.IsVisible && d.WindowState != WindowState.Minimized && !Native.IsIconic(d.Handle),
                "Pinned drawer must resist SC_MINIMIZE");

            // 2. Pinned drawer must recover if forced iconic / covered by Show Desktop without stealing focus
            c.EnsurePinnedDrawerSurvivesShowDesktop(scheduleFollowUp: false);
            Pump(app, 60);
            Assert(d.IsVisible && d.WindowState == WindowState.Normal, "Pinned drawer must stay open after Show-Desktop guard");

            // 3. Verify GenieGpuFunnel with SoftContour outer shadow shader compiles & renders cleanly
            var px = new uint[240 * 160];
            Array.Fill(px, 0xFFCCD6E4u);
            var snap = new GenieSnapshot(240, 160, 24f, px, (float)c.Scale);
            var win = new GenieRf(200, 200, 440, 360);
            var icon = new GenieRf(300, 500, 344, 544);
            using var gpu = GenieGpuFunnel.TryCreate(win, icon, snap);
            if (gpu != null)
            {
                Assert(gpu.SurfaceWidth > 240 && gpu.SurfaceHeight > 344, "GPU Genie overlay must include SoftContour shadow pad");
                gpu.RenderFrame(0.0f, 1.0f);
                gpu.RenderFrame(0.45f, 1.0f);
            }

            c.CloseDrawer(force: true);
            Pump(app, 60);
        }
        finally { try { Directory.Delete(isolatedProfile, true); } catch { } }
    }

    static void TestHighContrastTopEdgeHandoff(Application app, string outDir)
    {
        // 1. Offline pixel assertions: padded blur must sample bright pixels above the top edge,
        //    and 4x4 box downsampling must not alias thin high-contrast text stripes.
        const int w = 200, h = 120, pad = 48;
        int padW = w + pad * 2, padH = h + pad * 2;
        var padded = new uint[padW * padH];
        for (int y = 0; y < padH; y++)
        {
            uint fill = y < pad ? 0xFFFFFFFFu : 0xFF202020u;
            int row = y * padW;
            for (int x = 0; x < padW; x++) padded[row + x] = fill;
        }
        var cropped = GenieSnapshot.BlurPaddedRegion(padded, padW, padH, pad, pad, w, h);
        var unpadded = new uint[w * h];
        Array.Fill(unpadded, 0xFF202020u);
        GenieSnapshot.ApplyFastFrostedBlur(unpadded, w, h);
        uint paddedTopLum = cropped[w / 2] & 0xFFu;
        uint unpaddedTopLum = unpadded[w / 2] & 0xFFu;
        Assert(paddedTopLum > unpaddedTopLum + 45 && paddedTopLum > 80,
            $"Padded frosted blur must bleed bright content across top edge (padded={paddedTopLum}, unpadded={unpaddedTopLum})");

        var stripe = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
                stripe[row + x] = (x % 4 == 2) ? 0xFF000000u : 0xFFFFFFFFu;
        }
        GenieSnapshot.ApplyFastFrostedBlur(stripe, w, h);
        uint stripeMidLum = stripe[(h / 2) * w + (w / 2)] & 0xFFu;
        Assert(stripeMidLum >= 175 && stripeMidLum <= 205,
            $"4x4 box downsampling must preserve high-contrast text average luma (~191), got {stripeMidLum}");

        if (!OnInputDesktop() || !Anim.Allowed || !Native.HostMaterial || !Native.TransparencyAllowed) return;

        // 2. Interactive desktop assertion: place a split bright-white + dark-text window behind the
        //    drawer top edge and verify zero shadow-pop / zero visual anomalies on normal and reversed opens.
        string isolatedProfile = Path.Combine(outDir, "isolated-topedge-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 6, DrawerRows = 3, ReducedMotion = false
        }));

        Window? backdropHost = null;
        var prevVisualMode = AnimationDiagnostics.VisualMode;
        try
        {
            using var c = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);
            c.OpenDrawer();
            PumpUntil(app, () => !c.Motion.IsAnimating && c.Drawer is { IsVisible: true }, "initial top-edge bounds probe");
            var bounds = c.Drawer!.BodyBounds;
            double dpi = c.Scale;
            c.CloseDrawer(force: true);
            Pump(app, 80);

            int bw = bounds.Right - bounds.Left;
            int bh = bounds.Bottom - bounds.Top;
            var grid = new System.Windows.Controls.Grid { Background = new SolidColorBrush(Color.FromRgb(26, 32, 44)) };
            grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var leftPanel = new System.Windows.Controls.StackPanel { Background = Brushes.White };
            for (int line = 0; line < 18; line++)
                leftPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = "HIGH CONTRAST BROWSER HEADER TEXT 1234567890",
                    Foreground = Brushes.Black,
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(8, 2, 8, 2)
                });
            System.Windows.Controls.Grid.SetColumn(leftPanel, 0);
            grid.Children.Add(leftPanel);

            backdropHost = new Window
            {
                Title = "MacDrawer high-contrast top-edge test backdrop",
                Left = (bounds.Left - 48) / dpi,
                Top = (bounds.Top - 96) / dpi,
                Width = (bw + 96) / dpi,
                Height = (bh + 144) / dpi,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Topmost = false,
                ShowActivated = false,
                ShowInTaskbar = false,
                Content = grid
            };
            backdropHost.Show();
            Pump(app, 120);

            AnimationDiagnostics.VisualMode = VisualMonitorMode.ManualContinuous;

            void AssertLastOpenClean(string label)
            {
                Pump(app, 180);
                var cycles = AnimationDiagnostics.Snapshot();
                var openCycle = cycles.LastOrDefault(cy => cy.Direction == "open" && cy.Outcome == "completed");
                Assert(openCycle != null, $"{label}: expected a completed open cycle");
                var report = openCycle!.VisualReport;
                Assert(report != null && report.Frames.Count >= 4, $"{label}: expected visual report frames");
                Assert(report!.Anomalies.Count == 0,
                    $"{label}: unexpected visual anomalies: {string.Join(",", report.Anomalies.Select(a => a.Code))}");
                var activeFrames = report.Frames.Where(f => f.Phase is "pre" or "handoff" or "post").ToList();
                Assert(activeFrames.Count >= 3, $"{label}: expected pre/handoff/post frames");
                double minOuter = activeFrames.Min(f => f.OuterShadowLum);
                double maxOuter = activeFrames.Max(f => f.OuterShadowLum);
                Assert(maxOuter - minOuter < 3.5,
                    $"{label}: outer shadow popped across handoff (min={minOuter:F2}, max={maxOuter:F2})");
                var handoffFrame = activeFrames.FirstOrDefault(f => f.Phase == "handoff");
                if (handoffFrame != null)
                {
                    Assert(handoffFrame.TopEdgeMadToStable < 4.5 && Math.Abs(handoffFrame.VerticalEdgeShiftPx) < 0.8,
                        $"{label}: handoff top-edge drift (mad={handoffFrame.TopEdgeMadToStable:F2}, shift={handoffFrame.VerticalEdgeShiftPx:F3})");
                }
            }

            // Normal open on high-contrast white/text split backdrop
            c.OpenDrawer();
            PumpUntil(app, () => !c.Motion.IsAnimating && c.Drawer is { IsVisible: true }, "high-contrast normal open");
            AssertLastOpenClean("normal-open");

            // Close and mid-close interrupt back to open
            c.CloseDrawer(force: false);
            Pump(app, 140);
            c.OpenDrawer();
            PumpUntil(app, () => !c.Motion.IsAnimating && c.Drawer is { IsVisible: true }, "high-contrast interrupted reopen");
            AssertLastOpenClean("reversed-open");

            c.CloseDrawer(force: true);
            Pump(app, 60);
        }
        finally
        {
            AnimationDiagnostics.VisualMode = prevVisualMode;
            try { backdropHost?.Close(); } catch { }
            try { Directory.Delete(isolatedProfile, true); } catch { }
        }
    }

    static void TestZeroTaskbarResidualWindows(Application app)
    {
        string tempProfile = Path.Combine(Path.GetTempPath(), "macdrawer-taskbar-check-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempProfile);
        try
        {
            File.WriteAllText(Path.Combine(tempProfile, "config.json"), JsonSerializer.Serialize(new Config
            {
                AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 8, DrawerRows = 4, ReducedMotion = true
            }));

            using var controller = new Controller(app, configRoot: tempProfile, enableTrayAndHooks: false);
            AssertNoProcessTaskbarWindows("startup");

            controller.OpenDrawer();
            Pump(app, 100);
            AssertNoProcessTaskbarWindows("drawer-open");

            controller.CloseDrawer(force: true);
            Pump(app, 100);
            AssertNoProcessTaskbarWindows("drawer-closed");
        }
        finally
        {
            try { Directory.Delete(tempProfile, true); } catch { }
        }
    }

    static void AssertNoProcessTaskbarWindows(string stage)
    {
        int pid = Environment.ProcessId;
        var offenders = new List<string>();
        foreach (nint hwnd in Native.VisibleTopLevelWindows())
        {
            Native.GetWindowThreadProcessId(hwnd, out uint winPid);
            if (winPid != pid) continue;
            long ex = Native.GetWindowLongPtr(hwnd, -20).ToInt64();
            bool isAppWindow = (ex & 0x00040000L) != 0;
            bool excludedByStyle = (ex & (0x00000080L | 0x08000000L)) != 0; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            nint owner = Native.GetWindow(hwnd, 4 /* GW_OWNER */);
            if (isAppWindow || (!excludedByStyle && owner == 0))
                offenders.Add($"HWND=0x{hwnd:X} Ex=0x{ex:X8} Cls={Native.Class(hwnd)}");
        }
        Assert(offenders.Count == 0, $"[{stage}] Process must not register any taskbar window: {string.Join("; ", offenders)}");
    }

    static void TestEntryAndWindowInteractions(Application app, string outDir)
    {
        string isolatedProfile = Path.Combine(outDir, "isolated-interact-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 8, DrawerRows = 4, ReducedMotion = true
        }));

        using var controller = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);
        AssertNoProcessTaskbarWindows("interactions-init");

        void TriggerTaskbarToggle()
        {
            controller.HandleTaskbarToggle(fromTaskbar: true);
            Pump(app, 30);
        }

        System.Windows.Controls.ContextMenu OpenTrayMenu(nint overflow = 0)
        {
            controller.ShowTrayMenu(overflow);
            PumpUntil(app, () => controller.ActiveTrayMenu?.IsOpen == true, "the tray menu popup to open");
            return controller.ActiveTrayMenu!;
        }

        // Create a normal peer window simulating another desktop application
        var otherWin = new Window
        {
            Title = "MacDrawer Peer Cover Test",
            Width = 520,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = false,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = Brushes.SlateGray
        };
        otherWin.Show();
        Pump(app, 80);
        nint otherHwnd = new System.Windows.Interop.WindowInteropHelper(otherWin).Handle;
        Assert(otherHwnd != 0, "Peer window handle must be valid");

        try
        {
            var menu = OpenTrayMenu(otherHwnd);
            var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToArray();
            Assert(items.Select(item => item.Header?.ToString()).SequenceEqual(
                new[] { "设置", "刷新", "导出动画现场", "视觉像素诊断（12次）", "持续视觉监测", "退出" }),
                "Tray menu must preserve the original actions and include both visual modes");
            var popup = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(menu)!;
            Assert(Native.GetWindowRect(popup.Handle, out var menuRect)
                && menuRect.Right > menuRect.Left && menuRect.Bottom > menuRect.Top,
                "Tray menu must have a real popup HWND with visible bounds");
            if (OnInputDesktop())
            {
                nint fgNow = Native.GetForegroundWindow();
                Assert(fgNow == popup.Handle || fgNow == otherHwnd,
                    $"Tray menu popup or peer must hold foreground (got 0x{fgNow:X})");
            }
            Native.ShowWindow(otherHwnd, 0);
            controller.CheckTrayMenuForeground(otherHwnd);
            Pump(app, 20);
            Assert(menu.IsOpen, "The tray menu must survive its originating flyout hiding during activation");
            Assert(!controller.FilterPointer(new Native.Point(menuRect.Left + 1, menuRect.Top + 1), 0x0201, 0),
                "A click inside the tray menu must pass through to the menu");
            Pump(app, 20);
            Assert(menu.IsOpen, "A click inside the tray menu must not trigger outside-click dismissal");
            Assert(!controller.FilterPointer(new Native.Point(menuRect.Right + 10, menuRect.Bottom + 10), 0x0201, 0),
                "The first outside click must pass through to its destination");
            PumpUntil(app, () => !menu.IsOpen && controller.ActiveTrayMenu == null, "a single outside click to dismiss the tray menu");
            Native.ShowWindow(otherHwnd, 5);

            if (!AnimationDiagnostics.VisualModeForced)
            {
                menu = OpenTrayMenu();
                var continuousItem = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "持续视觉监测"));
                Assert(!continuousItem.IsChecked, "tray shows that continuous monitoring is off");
                continuousItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert(!menu.IsOpen && AnimationDiagnostics.VisualMode == VisualMonitorMode.ManualContinuous,
                    "tray switches on continuous monitoring and dismisses the menu");
                menu = OpenTrayMenu();
                continuousItem = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "持续视觉监测"));
                Assert(continuousItem.IsChecked, "reopened tray reflects the current mode");
                continuousItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert(AnimationDiagnostics.VisualMode == VisualMonitorMode.Off, "tray switches off continuous monitoring");
            }

            // 2. Settings window: non-topmost, ShowInTaskbar=true, WS_EX_APPWINDOW & no WS_EX_TOOLWINDOW, no duplicates, coverable & restorable
            menu = OpenTrayMenu();
            var settingsItem = menu.Items.OfType<System.Windows.Controls.MenuItem>().First();
            settingsItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Assert(!menu.IsOpen, "Selecting Settings must close the tray menu");
            Pump(app, 140);
            var sw = controller.SettingsWindow;
            Assert(sw != null && sw.IsVisible, "Settings window must open");
            nint swHwnd = new System.Windows.Interop.WindowInteropHelper(sw!).Handle;
            long swEx = Native.GetWindowLongPtr(swHwnd, -20).ToInt64();
            Assert(!sw!.Topmost && (swEx & 0x8) == 0, "Settings window must not be topmost");
            Assert(sw.ShowInTaskbar && (swEx & 0x80) == 0 && (swEx & 0x00040000) != 0,
                "Settings window must show in taskbar as a normal app window");
            if (sw is GlassWindow swGlass && swGlass.HostGlassBackdropHandle != 0)
            {
                long bgEx = Native.GetWindowLongPtr(swGlass.HostGlassBackdropHandle, -20).ToInt64();
                Assert((bgEx & 0x8) == 0, "Settings HostGlass backdrop must not be topmost");
            }

            // Cover settings with peer window
            Native.SetWindowPos(otherHwnd, 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0200);
            menu = OpenTrayMenu();
            Pump(app, 200);
            controller.CheckTrayMenuForeground(otherHwnd);
            Assert(!menu.IsOpen && controller.ActiveTrayMenu == null, "Switching foreground to the peer must dismiss the tray menu");
            otherWin.Activate();
            Pump(app, 80);
            Assert(Native.IsWindowAbove(otherHwnd, swHwnd), "Peer app must be able to cover non-topmost Settings window");

            // Calling Settings() again must reuse the same instance and bring it back to front
            controller.Settings();
            Pump(app, 100);
            Assert(ReferenceEquals(controller.SettingsWindow, sw), "Settings() must not create duplicate windows");
            Assert(Native.IsWindowAbove(swHwnd, otherHwnd), "Settings() must restore existing Settings window above peer app");

            sw.Close();
            Pump(app, 60);
            Assert(controller.SettingsWindow == null, "SettingsWindow reference must clear after close");

            // 3. Normal drawer taskbar toggle + rapid consecutive toggles + taskbar click focus race
            menu = OpenTrayMenu();
            TriggerTaskbarToggle(); // Open
            Pump(app, 120);
            Assert(controller.Drawer?.IsVisible == true, "Normal taskbar toggle must open drawer");
            var drawer = controller.Drawer!;
            Assert(!menu.IsOpen, "Taskbar activation must also dismiss the tray menu");
            Assert(drawer.Topmost && (Native.GetWindowLongPtr(drawer.Handle, -20).ToInt64() & 0x8) != 0,
                "Unpinned drawer must be topmost");

            // A taskbar click can move focus before the IPC toggle arrives.
            controller.SimulateTaskbarInputForTest();
            otherWin.Activate();
            controller.RequestDrawerFocusCheck();
            Pump(app, 60);
            Assert(drawer.IsVisible, "Deferred focus check must hold drawer open briefly after taskbar input");
            TriggerTaskbarToggle();
            Pump(app, 120);
            Assert(!drawer.IsVisible, "Taskbar toggle must cleanly close drawer without reopening");

            // Wait past the deferred focus check window to confirm no delayed reopen or state corruption
            Pump(app, 320);
            Assert(!drawer.IsVisible, "Drawer must remain closed after taskbar toggle");

            // Rapid consecutive taskbar toggles: open -> close -> open
            TriggerTaskbarToggle();
            Assert(drawer.IsVisible, "Rapid toggle 1 must open drawer");
            TriggerTaskbarToggle();
            Assert(!drawer.IsVisible, "Rapid toggle 2 must close drawer");
            TriggerTaskbarToggle();
            Assert(drawer.IsVisible, "Rapid toggle 3 must open drawer");

            // Start a drawer-owned press, then exercise each tray dismissal button while it is held.
            var outside = new Native.Point(-30000, -30000);
            Assert(controller.FilterPointer(outside, 0x0204, 0), "The drawer must own the initial outside right press");
            foreach (var (down, up, data) in new (uint, uint, uint)[]
            {
                (0x0201, 0x0202, 0), (0x0207, 0x0208, 0), (0x020B, 0x020C, 2u << 16), (0x0204, 0x0205, 0)
            })
            {
                var heldMenu = OpenTrayMenu();
                var hit = Task.Run(() => controller.FilterPointer(outside, down, data));
                PumpUntil(app, () => hit.IsCompleted, "the hook thread to finish handling the outside press");
                Assert(!hit.GetAwaiter().GetResult() && !heldMenu.IsOpen && controller.ActiveTrayMenu == null,
                    $"Outside button {down:X} must dismiss the tray menu and pass through despite the drawer-owned press");
                Assert(!controller.FilterPointer(outside, up, data), "The matching release must also pass through");
            }
            Assert(!drawer.IsVisible, "The original drawer dismissal must still complete");
            TriggerTaskbarToggle();
            Assert(drawer.IsVisible, "Taskbar toggle must still open the drawer after tray dismissal");

            // 4. Pinned drawer: non-topmost, coverable without auto-hide, taskbar brings to front without re-animating, shortcuts still work
            controller.TogglePin();
            Pump(app, 80);
            Assert(controller.DrawerPinned, "DrawerPinned must be true");
            Assert(!drawer.Topmost && (Native.GetWindowLongPtr(drawer.Handle, -20).ToInt64() & 0x8) == 0,
                "Pinned drawer must not be topmost");
            if (drawer.HostGlassBackdropHandle != 0)
            {
                long bgEx = Native.GetWindowLongPtr(drawer.HostGlassBackdropHandle, -20).ToInt64();
                Assert((bgEx & 0x8) == 0, "Pinned drawer HostGlass backdrop must not be topmost");
            }

            // Cover pinned drawer with peer app
            Native.SetWindowPos(otherHwnd, 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0200);
            otherWin.Activate();
            controller.RequestDrawerFocusCheck();
            Pump(app, 120);
            Assert(drawer.IsVisible, "Pinned drawer must stay open when covered by another app");
            Assert(Native.IsWindowAbove(otherHwnd, drawer.Handle), "Peer app must cover pinned drawer");
            if (drawer.HostGlassBackdropHandle != 0)
                Assert(Native.IsWindowAbove(otherHwnd, drawer.HostGlassBackdropHandle), "Peer app must also cover pinned drawer backdrop");

            // Taskbar click while pinned drawer is covered -> bring to front without closing or replaying open animation
            controller.Store.Data.ReducedMotion = false;
            TriggerTaskbarToggle();
            Pump(app, 80);
            Assert(drawer.IsVisible, "Taskbar click on covered pinned drawer must keep it open");
            Assert(!controller.DrawerAnimating, "Taskbar click on covered pinned drawer must not replay open animation");
            Assert(Native.IsWindowAbove(drawer.Handle, otherHwnd), "Taskbar click on covered pinned drawer must bring it to front");

            // Taskbar click while pinned drawer is already in front -> no close, no replay
            TriggerTaskbarToggle();
            Pump(app, 80);
            Assert(drawer.IsVisible && !controller.DrawerAnimating, "Taskbar click on foreground pinned drawer must not close or replay");

            // Toggle shortcut still hides pinned drawer while preserving pin state
            controller.Store.Data.ReducedMotion = true;
            controller.ToggleDrawer();
            Pump(app, 100);
            Assert(!drawer.IsVisible && controller.DrawerPinned, "Toggle shortcut must hide pinned drawer while keeping pinned state");

            // Taskbar click while pinned drawer is hidden -> reopens and keeps pinned state (non-topmost)
            controller.HandleTaskbarToggle();
            Pump(app, 100);
            Assert(drawer.IsVisible && controller.DrawerPinned && !drawer.Topmost,
                "Taskbar click on hidden pinned drawer must reopen it in pinned non-topmost mode");

            // Unpin -> restores topmost and normal toggle behavior
            controller.TogglePin();
            Pump(app, 80);
            Assert(!controller.DrawerPinned && drawer.Topmost && (Native.GetWindowLongPtr(drawer.Handle, -20).ToInt64() & 0x8) != 0,
                "Unpinning must restore topmost normal drawer mode");

            controller.HandleTaskbarToggle();
            Pump(app, 80);
            Assert(!drawer.IsVisible, "Unpinned drawer must close on taskbar click");
        }
        finally
        {
            try { otherWin.Close(); } catch { }
            try { Directory.Delete(isolatedProfile, true); } catch { }
        }
    }

    static void TestGenieFlashFreeInterruptions(Application app, string outDir)
    {
        string profile = Path.Combine(outDir, "isolated-genie-flash-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, ReducedMotion = false
        }));
        using var controller = new Controller(app, configRoot: profile, enableTrayAndHooks: false);
        var drawer = controller.EnsureDrawer();
        var motion = controller.Motion;
        Assert(Anim.Allowed, "Genie interruption tests require Windows client-area animations");
        var area = controller.WorkArea;
        controller.AnchorLocator.TestAnchorOverride = new GenieRf(area.Right - 170, area.Bottom, area.Right - 130, area.Bottom + 40);

        string? violation = null;
        int animatedSamples = 0;
        Action<string>? interrupt = null;
        static bool Exposed(nint hwnd) => hwnd != 0 && Native.IsWindowVisible(hwnd) && Native.GetCloakState(hwnd) == 0;

        nint CheckWindows(string stage)
        {
            nint overlay = 0;
            int overlays = 0;
            Native.EnumWindows((window, _) =>
            {
                if (Exposed(window) && Native.Class(window) == GenieOverlayWindow.ClassName)
                {
                    Native.GetWindowThreadProcessId(window, out uint process);
                    if (process == Environment.ProcessId) { overlay = window; overlays++; }
                }
                return true;
            }, 0);
            if (motion.IsAnimating || overlays != 0)
            {
                if (overlays != 0) animatedSamples++;
                var exposed = (Drawer: Exposed(drawer.Handle), Backdrop: Exposed(drawer.HostGlassBackdropHandle),
                    Retiring: Exposed(drawer.RetiringHostGlassBackdropHandle));
                if (overlays > 1 || exposed.Drawer || exposed.Backdrop || exposed.Retiring)
                    violation ??= $"{stage}: overlay count={overlays}, exposed={exposed}, p={motion.CurrentGenieProgress:F3}";
            }
            return overlay;
        }

        void ObserveFrame(object? sender, EventArgs args) => CheckWindows("WPF frame");
        void Hotkey() => controller.OnShortcutPressed(ShortcutAction.ToggleDrawer, version: 0);
        void MouseToggle() => controller.HandleTrayClick(Forms.MouseButtons.Left);
        void Settle(bool open, string stage)
        {
            PumpUntil(app, () => !motion.IsAnimating && drawer.IsVisible == open, stage);
            Assert(violation == null, "Window exposure during Genie motion: " + violation);
            Assert(CheckWindows(stage) == 0 && Exposed(drawer.Handle) == open &&
                Native.GetCloakState(drawer.Handle) == 0 && !controller.DrawerClosing &&
                motion.CurrentGenieProgress == (open ? 0f : 1f), stage + " must settle with the expected visibility and progress");
            foreach (nint backdrop in new[] { drawer.HostGlassBackdropHandle, drawer.RetiringHostGlassBackdropHandle })
                if (backdrop != 0)
                    Assert(open ? Exposed(backdrop) && Native.IsWindowAbove(drawer.Handle, backdrop) :
                        !Native.IsWindowVisible(backdrop) && Native.GetCloakState(backdrop) == 0,
                        stage + " must settle with the backdrop ordered below the drawer or hidden");
        }

        CompositionTarget.Rendering += ObserveFrame;
        motion.TestCheckpoint = stage =>
        {
            CheckWindows(stage);
            interrupt?.Invoke(stage);
        };
        try
        {
            void InterruptAt(string checkpoint, Action input, bool endsOpen, bool expectOverlay)
            {
                bool sent = false;
                interrupt = phase =>
                {
                    if (phase != checkpoint || sent) return;
                    sent = true;
                    if ((CheckWindows(phase) != 0) != expectOverlay)
                        violation ??= phase + " did not reach its expected overlay state";
                    input();
                };
                Hotkey();
                PumpUntil(app, () => sent, checkpoint + " interruption");
                // Normal-priority input is dispatched before the queued snapshot launch or final swap.
                Pump(app, 5);
                Settle(endsOpen, checkpoint + " interruption endpoint");
                interrupt = null;
            }

            InterruptAt("snapshot-started", Hotkey, endsOpen: false, expectOverlay: false);
            InterruptAt("snapshot-captured", MouseToggle, endsOpen: false, expectOverlay: false);
            InterruptAt("drawer-positioned", Hotkey, endsOpen: false, expectOverlay: true);
            InterruptAt("backdrop-committed", MouseToggle, endsOpen: false, expectOverlay: true);
            InterruptAt("open-before-swap", Hotkey, endsOpen: false, expectOverlay: true);

            Hotkey();
            Settle(open: true, "close tail setup");
            // At p=1 the overlay HWND is still active, even though the Genie image has faded out.
            InterruptAt("close-tail", Hotkey, endsOpen: true, expectOverlay: true);

            foreach (int milliseconds in new[] { 0, 10, 30 })
            {
                bool reopened = false;
                interrupt = stage =>
                {
                    if (stage != "close-completed" || reopened) return;
                    if (milliseconds == 0) Reopen();
                    else
                    {
                        var timer = new DispatcherTimer(DispatcherPriority.Normal, app.Dispatcher)
                        {
                            Interval = TimeSpan.FromMilliseconds(milliseconds)
                        };
                        timer.Tick += (_, _) => { timer.Stop(); Reopen(); };
                        timer.Start();
                    }
                    void Reopen() { reopened = true; Hotkey(); }
                };
                Hotkey();
                PumpUntil(app, () => reopened, $"{milliseconds} ms reopen input");
                Pump(app, 5);
                Settle(open: true, $"{milliseconds} ms reopen");
                interrupt = null;
            }

            Hotkey();
            PumpUntil(app, () => motion.IsClosing && motion.CurrentGenieProgress is > 0.2f and < 0.8f, "hotkey burst setup");
            var directions = new List<bool>();
            for (int i = 0; i < 25; i++)
            {
                Hotkey();
                app.Dispatcher.BeginInvoke(() =>
                {
                    CheckWindows("hotkey burst");
                    directions.Add(controller.DrawerClosing);
                });
            }
            PumpUntil(app, () => directions.Count == 25, "25 consecutive hotkeys");
            Assert(directions.SequenceEqual(Enumerable.Range(0, 25).Select(i => i % 2 != 0)),
                "Every queued hotkey must change direction once");
            Settle(open: true, "hotkey burst endpoint");
            Hotkey();
            PumpUntil(app, () => motion.IsAnimating || !drawer.IsVisible, "final close input");
            Settle(open: false, "final close");
            Pump(app, 100);
            Settle(open: false, "stale callback check");
            Assert(animatedSamples >= 12, "The visibility monitor must observe live Genie frames");
        }
        finally
        {
            motion.TestCheckpoint = null;
            CompositionTarget.Rendering -= ObserveFrame;
        }
    }

    static void TestMouseAnimationInterruptions(Application app, string outDir)
    {
        string profile = Path.Combine(outDir, "isolated-mouse-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, ReducedMotion = false
        }));

        using var controller = new Controller(app, configRoot: profile, enableTrayAndHooks: false);
        var drawer = controller.EnsureDrawer();
        var motion = controller.Motion;
        var workArea = controller.WorkArea;
        var button = new Native.Point((workArea.Left + workArea.Right) / 2, workArea.Bottom + 20);
        controller.AnchorLocator.TestAnchorOverride = new GenieRf(button.X - 20, button.Y - 20, button.X + 20, button.Y + 20);
        var outside = new Native.Point(-30000, -30000);

        nint VisibleOverlay()
        {
            nint overlay = 0;
            int count = 0;
            Native.EnumWindows((window, _) =>
            {
                Native.GetWindowThreadProcessId(window, out uint process);
                if (process != Environment.ProcessId || !Native.IsWindowVisible(window) ||
                    Native.Class(window) != GenieOverlayWindow.ClassName || (Native.GetCloakState(window) & 1) != 0)
                    return true;
                overlay = window;
                count++;
                return true;
            }, 0);
            Assert(count <= 1, "Only one Genie overlay may be visible during rapid reversal");
            return overlay;
        }

        void Settle(bool open, string stage)
        {
            PumpUntil(app, () => !motion.IsAnimating, stage + " completion");
            Assert(drawer.IsVisible == open && !controller.DrawerClosing &&
                motion.CurrentGenieProgress == (open ? 0f : 1f), stage + " must settle at the requested endpoint");
            Assert(VisibleOverlay() == 0, stage + " must leave no visible Genie overlay");
            Assert((Native.GetCloakState(drawer.Handle) & 1) == 0, stage + " must clear the drawer cloak");
            nint backdrop = drawer.HostGlassBackdropHandle;
            if (backdrop != 0)
                Assert(open ? Native.IsWindowAbove(drawer.Handle, backdrop) : !Native.IsWindowVisible(backdrop),
                    stage + " must keep the backdrop below the open drawer or hide it when closed");
            AssertNoProcessTaskbarWindows(stage);
        }

        void StartMotion(bool opening)
        {
            if (opening) controller.OpenDrawer();
            else controller.CloseDrawer(force: true);
            PumpUntil(app, () => motion.IsAnimating && motion.IsOpening == opening &&
                motion.CurrentGenieProgress is > 0.25f and < 0.75f,
                opening ? "an intermediate opening frame" : "an intermediate closing frame");
        }

        bool Click(Native.Point point, bool shellInput, bool onTaskbar = false)
        {
            bool down = controller.FilterPointer(point, 0x0201, 0, shellInput, onTaskbar);
            bool up = controller.FilterPointer(point, 0x0202, 0, shellInput, onTaskbar);
            Assert(down == up, "The hook must own both events of a click or pass through both");
            return down;
        }

        void TaskbarClick() => Assert(Click(button, shellInput: true, onTaskbar: true),
            "A verified pinned button click during motion must be routed exactly once by the hook");
        var otherShellPoint = new Native.Point(button.X + 45, button.Y);
        void IpcClick()
        {
            Assert(!Click(otherShellPoint, shellInput: true, onTaskbar: true),
                "When the hook has no matching button, Explorer must receive the complete click");
            controller.RequestDrawerFocusCheck();
            controller.HandleIpcCommand(SingleInstanceIpc.CmdTaskbarToggle);
        }
        void TrayClick()
        {
            Assert(!Click(otherShellPoint, shellInput: true, onTaskbar: true),
                "The notification area on the taskbar must reach Explorer without dismissing the drawer");
            Assert(!Click(button, shellInput: true), "Tray overflow must pass through without taskbar or outside-click handling");
            controller.HandleTrayClick(Forms.MouseButtons.Left);
        }

        void Reverse(bool opening, string stage, Action click)
        {
            StartMotion(opening);
            nint overlay = VisibleOverlay();
            float before = motion.CurrentGenieProgress;
            Assert(overlay != 0, stage + " requires a visible intermediate frame");
            click();
            PumpUntil(app, () => controller.DrawerClosing == opening, stage + " input dispatch");
            Assert(motion.IsAnimating && VisibleOverlay() == overlay &&
                Math.Abs(motion.CurrentGenieProgress - before) < 0.20f,
                stage + " must reverse the existing overlay from its current progress");
            PumpUntil(app, () => motion.IsAnimating && motion.IsClosing == opening &&
                (opening ? motion.CurrentGenieProgress > before + 0.02f : motion.CurrentGenieProgress < before - 0.02f),
                stage + " intermediate frame in the new direction");
            Settle(open: !opening, stage);
        }

        foreach (var (stage, click) in new (string, Action)[] { ("taskbar hook", TaskbarClick), ("taskbar IPC", IpcClick), ("tray", TrayClick) })
        {
            Reverse(opening: true, stage + " open-to-close", click);
            controller.OpenDrawer();
            Settle(open: true, stage + " setup");
            Reverse(opening: false, stage + " close-to-open", click);
            controller.CloseDrawer(force: true);
            Settle(open: false, stage + " reset");
        }

        Reverse(opening: true, "outside click", () => Assert(!drawer.IsVisible && Click(outside, shellInput: false),
            "Outside press must dismiss an unpinned drawer before its real window is visible"));

        controller.TogglePin();
        StartMotion(opening: true);
        Assert(!Click(outside, shellInput: false), "Outside click must pass through while the drawer is pinned");
        controller.RequestDrawerFocusCheck();
        Settle(open: true, "pinned outside click");
        controller.TogglePin();

        void RapidClickBurst(int clicks)
        {
            StartMotion(opening: false);
            nint burstOverlay = VisibleOverlay();
            Assert(burstOverlay != 0, "Rapid reversal requires a visible closing frame");
            var observedTargets = new List<bool>();
            for (int i = 0; i < clicks; i++)
            {
                if (i % 2 == 0) TaskbarClick();
                else TrayClick();
                app.Dispatcher.BeginInvoke(() => observedTargets.Add(controller.DrawerClosing));
            }
            PumpUntil(app, () => observedTargets.Count == clicks, "all rapid mouse clicks");
            Assert(observedTargets.SequenceEqual(Enumerable.Range(0, clicks).Select(i => i % 2 != 0)),
                "Rapid mouse clicks must each toggle once and in order");
            Assert(motion.IsAnimating && VisibleOverlay() == burstOverlay, "Rapid clicks must keep the same visible Genie overlay");
            Settle(open: clicks % 2 != 0, "rapid mouse clicks");
        }

        RapidClickBurst(23);
        RapidClickBurst(24);
        Pump(app, 330);
        Assert(!drawer.IsVisible && controller.SettingsWindow == null && VisibleOverlay() == 0,
            "No delayed focus action, settings window, or overlay may remain after the final click");
    }

    static bool TestGlassTransitions(Application app, Controller controller, DrawerWindow drawer, string outDir)
    {
        Assert(Anim.Allowed && Native.HostMaterial && Native.TransparencyAllowed,
            "Desktop glass tests require an interactive Windows desktop with transparency and animations enabled");
        var bounds = drawer.BodyBounds;
        double dpi = controller.Scale;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        int patternStart = width / 5, patternEnd = width * 2 / 5;
        using var process = Process.GetCurrentProcess();
        var fixture = new Window
        {
            Title = "MacDrawer self-test background",
            Left = (bounds.Left - 32) / dpi, Top = (bounds.Top - 32) / dpi,
            Width = (width + 64) / dpi, Height = (height + 64) / dpi,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Topmost = true, ShowActivated = false, ShowInTaskbar = false,
            Content = new GlassFixture(width, height, patternStart, patternEnd, dpi)
        };

        var samples = new List<string> { "theme,phase,opacity,ink,highlight,whiteR,whiteG,whiteB,purpleR,purpleG,purpleB" };
        var presentation = new List<string> { "theme,phase,panelOpacity,hostOpacity,directDesktopWeight,edgeErrorPx" };
        var metrics = new List<string>();
        var failures = new List<string>();
        bool desktopPixels = OnInputDesktop();
        var screen = System.Windows.Forms.Screen.FromPoint(new Drawing.Point(bounds.Left, bounds.Top));
        metrics.Add($"screen={screen.Bounds.Width}x{screen.Bounds.Height}@{Native.GetDisplayRefreshRate(screen.DeviceName)}Hz dpi={dpi:F2} renderTier={RenderCapability.Tier >> 16}");
        metrics.Add($"compositedPixelCapture={(desktopPixels ? "enabled" : "unavailable on isolated Windows desktop")}");
        controller.Store.Data.ReducedMotion = false;
        try
        {
            if (desktopPixels)
            {
                fixture.Show();
                Pump(app, 120);
            }

            GlassPixels? Capture(string theme, string phase, double opacity)
            {
                if (!desktopPixels) return null;
                using var bitmap = new Drawing.Bitmap(width, height);
                using (var graphics = Drawing.Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bitmap.Size);
                var pixels = MeasureGlassPixels(bitmap, patternStart, patternEnd);
                samples.Add(FormattableString.Invariant(
                    $"{theme},{phase},{opacity:F3},{pixels.Ink:F1},{pixels.Highlight:F1},{pixels.White.R},{pixels.White.G},{pixels.White.B},{pixels.Purple.R},{pixels.Purple.G},{pixels.Purple.B}"));
                bitmap.Save(Path.Combine(outDir, $"glass-{theme}-{phase}.png"), Drawing.Imaging.ImageFormat.Png);
                return pixels;
            }

            var raw = Capture("fixture", "uncovered", 0);
            if (raw is { } uncovered)
                Assert(uncovered.Ink > 145 && uncovered.Highlight > 120 && uncovered.White.R > 245 && uncovered.Purple.B > uncovered.Purple.G + 45,
                    $"Screen capture must see the white/purple window and its high-contrast ink and highlight ({raw})");

            foreach (string theme in new[] { "dark", "light" })
            {
                Theme.Apply(theme);
                Pump(app, 70);
                process.Refresh();
                long privateBefore = process.PrivateMemorySize64, workingBefore = process.WorkingSet64;
                int movingFrames = 0;
                double firstFrameMs = 0;
                float lastObservedP = -1f;
                Action<float>? reverseOnFrame = null;
                long request = Stopwatch.GetTimestamp();

                void Observe(object? sender, EventArgs args)
                {
                    if (!controller.Motion.IsAnimating) return;
                    float p = controller.Motion.CurrentGenieProgress;
                    if (MathF.Abs(p - lastObservedP) < 0.0005f) return;
                    lastObservedP = p;
                    if (firstFrameMs == 0) firstFrameMs = Stopwatch.GetElapsedTime(request).TotalMilliseconds;
                    movingFrames++;
                    reverseOnFrame?.Invoke(p);
                }

                controller.OpenDrawer();
                double openCallMs = Stopwatch.GetElapsedTime(request).TotalMilliseconds;
                CompositionTarget.Rendering += Observe;
                try
                {
                    PumpUntil(app, () => !controller.Motion.IsAnimating, "Genie opening completion");
                    Assert(drawer.IsVisible && movingFrames >= 4, $"Live Genie opening must render intermediate frames (got {movingFrames})");
                    metrics.Add(FormattableString.Invariant(
                        $"{theme} genie-open gpu={controller.Motion.LastRunUsedGpu} frames={controller.Motion.LastRunFrameCount} avgMs={controller.Motion.LastRunAvgFrameMs:F2} maxMs={controller.Motion.LastRunMaxFrameMs:F2} submitAvgMs={controller.Motion.LastRunAvgSubmitMs:F3} callMs={openCallMs:F2} firstMs={firstFrameMs:F2}"));
                    Pump(app, 60);
                    process.Refresh();
                    metrics.Add(FormattableString.Invariant(
                        $"{theme} open privateMiB={process.PrivateMemorySize64 / 1048576d:F2} deltaPrivateMiB={(process.PrivateMemorySize64 - privateBefore) / 1048576d:F2} workingMiB={process.WorkingSet64 / 1048576d:F2} deltaWorkingMiB={(process.WorkingSet64 - workingBefore) / 1048576d:F2}"));

                    var tint = ((System.Windows.Controls.Border)drawer.Surface!).Background;
                    if (theme == "light")
                    {
                        Assert(tint is LinearGradientBrush, "Light glass needs a translucent gradient");
                        var stops = ((LinearGradientBrush)tint).GradientStops;
                        metrics.Add("light tint ARGB=" + string.Join(",", stops.Select(stop => stop.Color.ToString())));
                        var mid = stops[1].Color;
                        double alpha = mid.A / 255d;
                        if (stops.Any(stop => stop.Color.A >= 128) || alpha * (mid.B - mid.R) < 6)
                            failures.Add("light drawer tint needs to retain background hue and give white a subtle cool cast");
                    }
                    var rest = Capture(theme, "rest", 1);
                    if (rest is { } restPixels && raw is { } original)
                    {
                        if (restPixels.Ink / original.Ink > .15 || restPixels.Highlight / original.Highlight > .15)
                            failures.Add($"{theme} rest leaks source edges");
                        if (restPixels.Purple.B - restPixels.Purple.G < 10)
                            failures.Add($"{theme} rest lost the purple background hue");
                    }

                    // Mid-close reversal -> back to open without discontinuity
                    float beforeReverseP = -1f, afterReverseP = -1f;
                    reverseOnFrame = p =>
                    {
                        if (!controller.Motion.IsClosing || p < 0.30f) return;
                        reverseOnFrame = null;
                        beforeReverseP = p;
                        controller.OpenDrawer();
                        afterReverseP = controller.Motion.CurrentGenieProgress;
                    };
                    controller.CloseDrawer(force: true);
                    PumpUntil(app, () => !controller.Motion.IsAnimating, "Genie close->open reversal completion");
                    Assert(beforeReverseP >= 0.30f && MathF.Abs(beforeReverseP - afterReverseP) < 0.02f,
                        $"Mid-close reversal must continue seamlessly from current progress ({beforeReverseP:F3} -> {afterReverseP:F3})");
                    Assert(drawer.IsVisible && controller.Motion.CurrentGenieProgress <= 0.001f, "Mid-close reversal must settle open");

                    // Full Genie close
                    long closeRequest = Stopwatch.GetTimestamp();
                    controller.CloseDrawer(force: true);
                    double closeCallMs = Stopwatch.GetElapsedTime(closeRequest).TotalMilliseconds;
                    PumpUntil(app, () => !controller.Motion.IsAnimating, "Genie closing completion");
                    Assert(!drawer.IsVisible && controller.Motion.CurrentGenieProgress >= 0.999f, "Genie close must hide drawer cleanly");
                    metrics.Add(FormattableString.Invariant(
                        $"{theme} genie-close gpu={controller.Motion.LastRunUsedGpu} frames={controller.Motion.LastRunFrameCount} avgMs={controller.Motion.LastRunAvgFrameMs:F2} maxMs={controller.Motion.LastRunMaxFrameMs:F2} submitAvgMs={controller.Motion.LastRunAvgSubmitMs:F3} callMs={closeCallMs:F2}"));

                    // Mid-open reversal -> back to closed without discontinuity
                    float beforeOpenRevP = -1f, afterOpenRevP = -1f;
                    reverseOnFrame = p =>
                    {
                        if (!controller.Motion.IsOpening || p > 0.65f) return;
                        reverseOnFrame = null;
                        beforeOpenRevP = p;
                        controller.CloseDrawer(force: true);
                        afterOpenRevP = controller.Motion.CurrentGenieProgress;
                    };
                    controller.OpenDrawer();
                    PumpUntil(app, () => !controller.Motion.IsAnimating, "Genie open->close reversal completion");
                    Assert(beforeOpenRevP >= 0f && MathF.Abs(beforeOpenRevP - afterOpenRevP) < 0.02f,
                        $"Mid-open reversal must continue seamlessly ({beforeOpenRevP:F3} -> {afterOpenRevP:F3})");
                    Assert(!drawer.IsVisible, "Mid-open reversal must settle hidden");

                    Pump(app, 60);
                    if (Native.IsWindowVisible(drawer.HostGlassBackdropHandle))
                        failures.Add($"{theme} hidden drawer still shows the HostGlass HWND");
                    var hidden = Capture(theme, "hidden", 0);
                    if (raw is { } orig2 && hidden is { } afterClose &&
                        (Math.Abs(afterClose.Ink - orig2.Ink) > 3 || Math.Abs(afterClose.Highlight - orig2.Highlight) > 3))
                        failures.Add($"{theme} the hidden drawer still changes the backdrop");
                    process.Refresh();
                    metrics.Add(FormattableString.Invariant(
                        $"{theme} settledHidden privateMiB={process.PrivateMemorySize64 / 1048576d:F2} workingMiB={process.WorkingSet64 / 1048576d:F2}"));
                }
                finally { CompositionTarget.Rendering -= Observe; }
            }
        }
        finally
        {
            fixture.Close();
            File.WriteAllLines(Path.Combine(outDir, "motion-metrics.txt"), metrics);
            File.WriteAllLines(Path.Combine(outDir, "glass-presentation.csv"), presentation);
            if (desktopPixels) File.WriteAllLines(Path.Combine(outDir, "glass-frames.csv"), samples);
        }
        Assert(failures.Count == 0, string.Join(Environment.NewLine, failures));
        return desktopPixels;
    }

    readonly record struct GlassPixels(double Ink, double Highlight, Drawing.Color White, Drawing.Color Purple);

    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", SetLastError = true)] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder value, uint bytes, out uint needed);

    static bool OnInputDesktop()
    {
        var input = OpenInputDesktop(0, false, 1);
        if (input == 0)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 5) return false;
            throw new System.ComponentModel.Win32Exception(error);
        }
        try { return Name(input) == Name(GetThreadDesktop(Native.GetCurrentThreadId())); }
        finally { CloseDesktop(input); }

        static string Name(nint desktop)
        {
            var name = new StringBuilder(256);
            if (!GetUserObjectInformation(desktop, 2, name, (uint)(name.Capacity * 2), out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return name.ToString();
        }
    }

    static GlassPixels MeasureGlassPixels(Drawing.Bitmap bitmap, int patternStart, int patternEnd)
    {
        double ink = 0, highlight = 0;
        int samples = 0;
        int top = bitmap.Height / 4, bottom = bitmap.Height * 3 / 4;
        for (int x = patternStart; x + 12 <= patternEnd; x += 12)
        {
            for (int y = top; y < bottom; y += 3)
            {
                var reference = bitmap.GetPixel(x + 9, y);
                var thinEdge = bitmap.GetPixel(x + 1, y);
                var marker = bitmap.GetPixel(x + 5, y);
                ink += reference.G - thinEdge.G;
                highlight += reference.B - marker.B;
                samples++;
            }
        }
        Drawing.Color Average(int from, int to)
        {
            int r = 0, g = 0, b = 0, n = 0;
            for (int x = from; x < to; x += 3)
                for (int y = top; y < bottom; y += 3)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    r += pixel.R; g += pixel.G; b += pixel.B; n++;
                }
            return Drawing.Color.FromArgb(r / n, g / n, b / n);
        }
        return new(Math.Abs(ink / samples), Math.Abs(highlight / samples),
            Average(bitmap.Width / 10, bitmap.Width / 6), Average(bitmap.Width * 4 / 5, bitmap.Width * 9 / 10));
    }

    sealed class GlassFixture(int width, int height, int patternStart, int patternEnd, double dpi) : FrameworkElement
    {
        protected override void OnRender(DrawingContext context)
        {
            context.PushTransform(new ScaleTransform(1 / dpi, 1 / dpi));
            context.PushTransform(new TranslateTransform(32, 32));
            context.DrawRectangle(Brushes.White, null, new Rect(-32, -32, width + 64, height + 64));
            context.DrawRectangle(Brushes.BlueViolet, null, new Rect(width / 2, -32, width / 2 + 32, height + 64));
            for (int x = patternStart; x + 12 <= patternEnd; x += 12)
            {
                context.DrawRectangle(Brushes.Black, null, new Rect(x, 20, 3, height - 40));
                context.DrawRectangle(Brushes.Gold, null, new Rect(x + 4, 20, 3, height - 40));
            }
            var text = new FormattedText("Underlying text and highlighted input", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 19, Brushes.Black, dpi);
            context.DrawRectangle(Brushes.Yellow, new Pen(Brushes.Black, 2), new Rect(24, height / 8, text.Width + 20, 33));
            context.DrawText(text, new Point(34, height / 8 + 4));
            context.Pop();
            context.Pop();
        }
    }

    static void PumpUntil(Application app, Func<bool> predicate, string stage)
    {
        var timeout = Stopwatch.StartNew();
        while (!predicate() && timeout.ElapsedMilliseconds < 1500) Pump(app, 5);
        Assert(predicate(), "Timed out waiting for " + stage);
    }

    static void Pump(Application app, int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal, app.Dispatcher) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    static void TestBlankFramePreventionAndCursorSuppression(Application app)
    {
        // 1. Taskbar hotzone pre-warm & throttle (prevents centered-taskbar drift from missing SuppressAppStartingOnly)
        var hotzones = new[]
        {
            new Native.Rect { Left = 0, Top = 1280, Right = 2560, Bottom = 1440 }
        };
        Assert(!TaskbarAnchorLocator.ShouldTriggerHotzoneRefresh(new Native.Point(500, 600), hotzones, 2000, 0),
            "pointer outside taskbar hotzone must not trigger UIA refresh");
        Assert(TaskbarAnchorLocator.ShouldTriggerHotzoneRefresh(new Native.Point(1280, 1320), hotzones, 2000, 0),
            "pointer entering taskbar hotzone after throttle interval must trigger background UIA refresh");
        Assert(!TaskbarAnchorLocator.ShouldTriggerHotzoneRefresh(new Native.Point(1280, 1320), hotzones, 2500, 2000),
            "pointer move inside throttle window must not spam UIA refresh");
        Assert(!TaskbarAnchorLocator.ShouldTriggerHotzoneRefresh(new Native.Point(1280, 1320), Array.Empty<Native.Rect>(), 5000, 0),
            "empty hotzone cache must safely return false");

        // 2. Atomic RevealAfterGenie order: Drawer must uncloak BEFORE overlay cloak callback runs
        var tempRoot = Path.Combine(Path.GetTempPath(), "MacDrawer-RevealOrder-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new Controller(app, configRoot: tempRoot, enableTrayAndHooks: false);
            var drawer = ctrl.EnsureDrawer();
            var rect = ctrl.DrawerRect();
            nint hwnd = drawer.ShowBeneathOverlay(0, rect.Left, rect.Top);
            Assert(hwnd != 0 && drawer.IsVisible, "drawer must be visible beneath overlay before handoff");
            drawer.EnsureSurfaceRenderedForHandoff();

            // Force cloak to simulate Genie open-handoff state, then verify RevealAfterGenie uncloaks drawer before invoking cloakOverlay
            Native.SetCloaked(hwnd, true);
            bool? drawerCloakedWhenOverlayCloaks = null;
            drawer.RevealAfterGenie(() =>
            {
                drawerCloakedWhenOverlayCloaks = (Native.GetCloakState(hwnd) & 1) != 0;
            });
            Assert(drawerCloakedWhenOverlayCloaks == false,
                "Drawer must be uncloaked immediately before Overlay is cloaked to prevent blank-backdrop flash");
            Assert((Native.GetCloakState(hwnd) & 1) == 0, "Drawer must remain uncloaked after RevealAfterGenie");
            drawer.HideAfterGenie();
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }

        // 3. Shared cursor restore timer guard: calling RestoreSystemCursors(force: true) cleanly resets without throwing
        Native.RestoreSystemCursors(force: true);
    }

    static void TestAppFoldersFullLifecycleAndPersistence(Application app, string artifactsDir)
    {
        var (root, entries) = CreateFolderTestProfile(artifactsDir, 6);
        string config = Path.Combine(root, "config.json");
        var legacy = File.ReadAllBytes(config);
        var store = new Store(root);
        Assert(store.Data.Version == 1 && store.Data.Folders == null &&
            store.Data.Entries.All(e => e.FolderId == null) &&
            JsonSerializer.Serialize(store.Data.Entries) == JsonSerializer.Serialize(entries) &&
            File.ReadAllBytes(config).SequenceEqual(legacy), "Legacy config reads without losing entries or rewriting JSON");
        store.Save();
        using (var json = JsonDocument.Parse(File.ReadAllBytes(config)))
            Assert(!json.RootElement.TryGetProperty("Folders", out _) &&
                json.RootElement.GetProperty("Entries").EnumerateArray().All(e => !e.TryGetProperty("FolderId", out _)),
                "Legacy save omits unused folder properties");

        var a = entries[0].Id;
        var b = entries[1].Id;
        var c = entries[2].Id;
        string[] Roots() => store.Data.Entries.Where(e => e.IsTopLevelInDrawer).Select(e => e.Id).ToArray();
        string[] Members(string id) => store.GetFolderItems(id).Select(e => e.Id).ToArray();

        var folder = store.CreateFolder(c, b);
        Assert(folder != null && Roots().Take(2).SequenceEqual(new[] { a, folder.Id }) &&
            Members(folder.Id).SequenceEqual(new[] { b, c }), "Merge replaces the target slot and orders target first");
        var id = folder!.Id;
        Assert(store.AddToFolder(id, new[] { a }, 1) && Members(id).SequenceEqual(new[] { b, a, c }), "Insert into folder");
        Assert(store.ReorderFolderItem(id, c, 0) && Members(id).SequenceEqual(new[] { c, b, a }), "Reorder folder children");
        Assert(store.RenameFolder(id, "  Launchpad tools  ") && store.GetFolderEntry(id)?.Name == "Launchpad tools", "Rename folder and cover");
        store.Save();
        store = new Store(root);
        Assert(store.GetFolder(id)?.Name == "Launchpad tools" && store.GetFolderEntry(id)?.Name == "Launchpad tools" &&
            Members(id).SequenceEqual(new[] { c, b, a }), "Reload preserves folder, cover, membership and order");

        Assert(store.MoveOutOfFolder(id, a, 0) && Roots().Take(2).SequenceEqual(new[] { a, id }), "Move to explicit root index");
        Assert(store.MoveOutOfFolder(id, c) && store.Data.Folders == null &&
            Roots().Take(3).SequenceEqual(new[] { a, b, c }), "Singleton replaces cover in place after move out");
        id = store.CreateFolder(c, b)!.Id;
        Assert(store.ReorderFolderItem(id, c, 0) && store.DissolveFolder(id) &&
            Roots().Take(3).SequenceEqual(new[] { a, c, b }), "Dissolve restores children in saved order at cover");

        id = store.CreateFolder(c, b)!.Id;
        store.Data.Entries.RemoveAll(e => e.Id == b || e.Id == c);
        Assert(store.ReconcileFolders() && store.GetFolderEntry(id) == null && store.Data.Folders == null, "Empty folder and cover removed");

        var desktop = Directory.CreateDirectory(Path.Combine(root, "desktop")).FullName;
        var mirrored = Path.Combine(desktop, "mirrored.txt");
        File.WriteAllText(mirrored, "mirrored item");
        var snapshot = new[] { new DesktopItem(mirrored, "Mirrored", "desktop", null) };
        var readable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { desktop };
        Assert(store.Sync(snapshot, readable), "Initial desktop mirror");
        var desktopId = store.Data.Entries.Single(e => e.Path == mirrored).Id;
        id = store.CreateFolder(desktopId, a)!.Id;
        Assert(!store.Sync(snapshot, readable) && Members(id).SequenceEqual(new[] { a, desktopId }) &&
            store.Data.Entries.Count(e => e.Path == mirrored) == 1, "Sync preserves grouped desktop item without duplicates");
        File.Delete(mirrored);
        Assert(store.Sync(Array.Empty<DesktopItem>(), readable) && store.Data.Entries.All(e => e.Id != desktopId) &&
            store.Data.Folders == null && Roots()[0] == a, "External deletion syncs away mirror and restores singleton");

        id = store.CreateFolder(entries[3].Id, a)!.Id;
        store.Save();
        using var controller = CreateFolderTestController(app, root, store.Data.Entries);
        var drawer = ShowFolderTestDrawer(app, controller);
        var search = FolderTestSearch(drawer);
        Assert(FolderTestVisibleIds(drawer).Contains(id) && !FolderTestVisibleIds(drawer).Contains(a), "Root view displays folder cover");
        search.Text = entries[0].Name;
        Assert(FolderTestVisibleIds(drawer).SequenceEqual(new[] { a }), "Search returns child directly, not cover");
        ToggleFolderTestView(drawer);
        Assert(controller.Store.Data.ListView && FolderTestVisibleIds(drawer).SequenceEqual(new[] { a }), "List view preserves child search");
        ToggleFolderTestView(drawer);
        search.Clear();
        Assert(!controller.Store.Data.ListView && FolderTestVisibleIds(drawer).Contains(id) &&
            !FolderTestVisibleIds(drawer).Contains(a), "Grid view restores folder when search clears");
    }

    static void TestFolderMotionLayoutAndVisualProof(Application app, string? artifactsDir)
    {
        foreach (double target in new[] { 0.0, 1.0 })
        {
            var motion = new FolderPresentationMotion(1 - target, target, 0, 0);
            double interrupted = motion.DurationSeconds * 0.45;
            double position = motion.PositionAt(interrupted);
            double velocity = motion.VelocityAt(interrupted);
            var reversed = new FolderPresentationMotion(position, 1 - target, velocity, interrupted);
            Assert(position is > 0 and < 1 && Math.Abs(velocity) > 0.1 &&
                Math.Abs(reversed.PositionAt(interrupted) - position) < 1e-9 &&
                Math.Sign(reversed.VelocityAt(interrupted)) == -Math.Sign(velocity) &&
                Math.Abs(reversed.VelocityAt(interrupted)) <= Math.Abs(velocity),
                "Folder reversal preserves position and redirects bounded speed immediately");
            const double step = 0.000001;
            double before = (position - motion.PositionAt(interrupted - step)) / step;
            double after = (reversed.PositionAt(interrupted + step) - position) / step;
            Assert(before * after < 0 && Math.Abs(after) <= Math.Abs(before) + 0.01,
                "Rendered trajectory immediately reverses with bounded speed");
            foreach (var segment in new[] { motion, reversed })
            {
                for (int i = 0; i <= 100; i++)
                    Assert(segment.PositionAt(segment.StartTimeSeconds + segment.DurationSeconds * i / 100) is >= 0 and <= 1,
                        "Folder motion stays within [0,1]");
                double end = segment.StartTimeSeconds + segment.DurationSeconds;
                Assert(segment.IsCompleted(end) && Math.Abs(segment.PositionAt(end) - segment.Target) < 1e-9 &&
                    segment.VelocityAt(end) == 0, "Folder motion settles at its endpoint");
            }
        }

        foreach (var (width, height, scale) in new[] { (1920, 1080, 1.0), (2560, 1440, 1.25), (3840, 2160, 1.5) })
        foreach (int icon in new[] { 0, 40, 60, 80, 96 })
        {
            var layout = new Layout(width / scale, (height - 48 * scale) / scale, 0, 0, 48, icon, width / scale, height / scale);
            var m = FolderLayoutMetrics.Compute(layout, layout.DrawerWidth, layout.DrawerHeight);
            string label = $"{width}x{height} @ {scale}, {icon} DIP";
            Assert(m.Columns is >= 2 and <= 7 && m.Rows is >= 2 and <= 4 && m.ItemsPerPage == m.Columns * m.Rows &&
                Math.Abs(m.IconSize - (icon == 0 ? layout.DefaultIconSizeDip : icon)) < 0.01 &&
                m.TileWidth >= m.IconSize && m.TileHeight >= m.IconSize, "Folder grid metrics: " + label);
            Assert(m.CardWidth > 0 && m.CardHeight > 0 && m.CardWidth <= layout.DrawerWidth &&
                m.CardHeight + m.TitleHeight + m.TitleGap <= layout.DrawerHeight, "Folder card and title fit Surface: " + label);
        }

        var (root, entries) = CreateFolderTestProfile(artifactsDir, 11);
        using var controller = CreateFolderTestController(app, root, entries, appearance: "dark");
        var store = controller.Store;
        var folder = store.CreateFolder(entries[1].Id, entries[0].Id)!;
        Assert(store.AddToFolder(folder.Id, entries.Skip(2).Take(7).Select(e => e.Id).ToArray()) &&
            store.GetFolderItems(folder.Id).Count == 9, "Cover fixture fills all nine icon positions");
        string? proofDir = string.IsNullOrWhiteSpace(artifactsDir) ? null : Path.Combine(artifactsDir, "folder-visual-proof");
        if (proofDir != null) Directory.CreateDirectory(proofDir);
        string previousTheme = Theme.Dark ? "dark" : "light";
        try
        {
            var drawer = ShowFolderTestDrawer(app, controller);
            var surface = drawer.Surface!;
            foreach (var theme in new[] { "dark", "light" })
            {
                Theme.Apply(theme);
                drawer.UpdatePinVisual();
                drawer.Render();
                drawer.EnsureIconsReady(loadMissingSynchronously: true);
                Pump(app, 50);
                Assert(drawer.TryGetFolderPlateRect(folder.Id, out _), "Folder cover is laid out for " + theme);
                Capture("cover", theme);

                var before = FolderTestTopLevelWindows();
                drawer.OpenFolder(folder.Id, immediate: true);
                Assert(FolderTestTopLevelWindows().IsSubsetOf(before), "Folder open does not allocate a top-level HWND");
                Pump(app, 50);
                var overlay = drawer.FolderView;
                Assert(drawer.IsFolderOpen && overlay.IsOpen && overlay.OpenFolderId == folder.Id && overlay.AnimationProgress == 1 &&
                    new Rect(new Point(), surface.RenderSize).Contains(overlay.CurrentCardRect), "Open folder is fully laid out inside Surface");
                Assert(PresentationSource.FromVisual(overlay) == PresentationSource.FromVisual(drawer) &&
                    FolderTestTopLevelWindows().IsSubsetOf(before), "Opening a folder creates no new top-level HWND");
                Capture("open", theme);

                overlay.BeginTitleEdit();
                Pump(app, 40);
                Assert(overlay.TitleEditorCornerRadius.TopLeft >= 12 && overlay.TitleEditorCornerRadius.BottomRight >= 12,
                    "Title rename box uses soft rounded corners for " + theme);
                Capture("rename", theme);
                overlay.CancelTitleEdit();
                Pump(app, 20);

                drawer.CloseFolderImmediate();
                var cover = drawer.SortTiles().Single(t => t.Tag is Entry e && e.Id == folder.Id);
                Assert(!drawer.IsFolderOpen && overlay.OpenFolderId == null && overlay.AnimationProgress == 0 &&
                    overlay.Visibility == Visibility.Collapsed && !overlay.IsHitTestVisible && cover.Opacity == 1,
                    "Immediate close resets folder presentation and restores the cover");
                var target = store.Data.Entries.Single(e => e.Id == entries[9].Id);
                var tile = drawer.SortTiles().Single(t => t.Tag is Entry e && e.Id == target.Id);
                int childrenBefore = FolderTestVisuals(tile).Count();
                drawer.SetMergePreviewTarget(target);
                Assert(FolderTestVisuals(tile).Count() > childrenBefore, "Merge hover attaches the preview to the target tile");
                Capture("merge-preview", theme);
                drawer.SetMergePreviewTarget(null);
                Assert(FolderTestVisuals(tile).Count() == childrenBefore, "Clearing merge hover removes the preview");
            }

            void Capture(string state, string theme)
            {
                if (proofDir == null) return;
                var path = Path.Combine(proofDir, $"folder-{state}-{theme}.png");
                RenderElementToPng(surface, path);
                Assert(File.Exists(path) && new FileInfo(path).Length > 4096, "Folder PNG exceeds 4 KiB: " + path);
                using var stream = File.OpenRead(path);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int stride = bitmap.PixelWidth * 4;
                var bytes = new byte[stride * bitmap.PixelHeight];
                bitmap.CopyPixels(bytes, stride, 0);
                uint first = BitConverter.ToUInt32(bytes);
                Assert(Enumerable.Range(1, bytes.Length / 4 - 1).Any(i => BitConverter.ToUInt32(bytes, i * 4) != first),
                    "Folder PNG contains distinct pixels: " + path);
            }
        }
        finally { Theme.Apply(previousTheme); }
    }

    static void TestFolderPresentationInterruptions(Application app, string? artifactsDir)
    {
        // Exercise extremely short reversals in both directions, including velocities beyond the Hermite bound.
        foreach (double target in new[] { 0.0, 1.0 })
        {
            double start = target == 0 ? 0.00001 : 0.99999;
            var motion = new FolderPresentationMotion(start, target, target == 0 ? 500 : -500, 0);
            Assert(motion.DurationSeconds >= 0.06 && motion.PositionAt(0) == start &&
                motion.PositionAt(0.008) != target &&
                Math.Sign(motion.PositionAt(0.008) - start) == Math.Sign(target - start) &&
                motion.PositionAt(motion.DurationSeconds) == target,
                "Near-endpoint interruption remains visible across multiple frames and settles exactly");
        }

        var (root, entries) = CreateFolderTestProfile(artifactsDir, 19);
        using var controller = CreateFolderTestController(app, root, entries);
        var store = controller.Store;
        var a = store.CreateFolder(entries[0].Id, entries[1].Id)!;
        var b = store.CreateFolder(entries[2].Id, entries[3].Id)!;
        Assert(store.AddToFolder(a.Id, entries.Skip(4).Select(entry => entry.Id).ToArray()), "Larger folder fixture");
        store.Data.ReducedMotion = false;
        var drawer = controller.EnsureDrawer();
        var surface = drawer.Surface!;
        var size = new Size(drawer.PanelWidth, drawer.PanelHeight);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        var overlay = drawer.FolderView;
        var stage = overlay.Children.OfType<Canvas>().Single();
        var card = (Border)stage.Children[0];
        var dimmer = (Border)overlay.Children[0];
        var backdrop = ((Panel)((Decorator)surface).Child).Children[0];
        var covers = drawer.SortTiles().Where(tile => tile.Tag is Entry { IsAppFolder: true })
            .ToDictionary(tile => ((Entry)tile.Tag).Id);
        Assert(drawer.TryGetFolderPlateRect(a.Id, out var sourceA) && sourceA.Width > 0 &&
            drawer.TryGetFolderPlateRect(b.Id, out _), "Both unshown folder covers are laid out");
        string? HitCover(string id)
        {
            var tile = covers[id];
            return drawer.HitFolderCover(tile.TranslatePoint(new Point(tile.ActualWidth / 2, tile.ActualHeight / 2), drawer.Scroller));
        }
        Assert(HitCover(a.Id) == a.Id && HitCover(b.Id) == b.Id, "Both folder covers resolve through WPF hit testing");

        int milliseconds = 0;
        void Frame(int delta)
        {
            milliseconds += delta;
            overlay.AdvancePresentation(TimeSpan.FromMilliseconds(milliseconds));
            surface.UpdateLayout();
        }
        void Settle()
        {
            for (int i = 0; i < 40; i++) Frame(8);
        }
        void Press(string? cover, bool opens, string id)
        {
            double before = overlay.AnimationProgress;
            Rect rect = overlay.PresentedCardRect;
            double alpha = card.Opacity;
            double coverAlpha = covers[id].Opacity;
            if (opens) drawer.OpenFolder(id);
            else Assert(overlay.HandlePresentationPress(onDimmer: cover == null, cover), "Presentation owns the interruption");
            Assert(overlay.IsOpen == opens && overlay.OpenFolderId == id &&
                overlay.AnimationProgress == before && overlay.PresentedCardRect == rect &&
                card.Opacity == alpha && Math.Abs(covers[id].Opacity - coverAlpha) < 1e-9,
                "Input changes the destination synchronously and preserves the displayed frame");
            Frame(8);
            Assert(overlay.AnimationProgress == before && overlay.PresentedCardRect == rect,
                "The initial frame after retarget is applied before elapsed frames");
            Frame(8);
            double after = overlay.AnimationProgress;
            Assert(opens ? after > before && after < 1 : after < before && after > 0,
                "The next frame moves immediately in the requested direction without skipping the motion");
            Rect moved = overlay.PresentedCardRect;
            Assert(moved != rect && Math.Abs(moved.X - rect.X) < 160 && Math.Abs(moved.Width - rect.Width) < 160,
                "The next frame moves the card without teleporting");
        }

        try
        {
            drawer.OpenFolder(a.Id);
            Frame(8);
            Assert(overlay.AnimationProgress == 0 && overlay.PresentedCardRect == sourceA &&
                card.Opacity == 0 && covers[a.Id].Opacity == 1 && backdrop.Effect == null,
                "First open starts at the visible source cover with no overlay residue");
            Frame(64);
            Press(null, false, a.Id);
            Assert(!stage.IsHitTestVisible && overlay.IsHitTestVisible, "Closing keeps the dimmer actionable and releases card input");
            Press(a.Id, true, a.Id);
            for (int i = 0; i < 16; i++)
            {
                Press(i % 2 == 0 ? a.Id : null, false, a.Id);
                Press(i % 2 == 0 ? null : a.Id, true, a.Id);
            }
            Press(b.Id, true, b.Id);
            Press(a.Id, true, a.Id);
            Press(b.Id, true, b.Id);
            Rect beforeRefresh = overlay.PresentedCardRect;
            drawer.Render();
            Assert(overlay.PresentedCardRect == beforeRefresh, "Refresh keeps the displayed geometry during a retarget");
            Settle();
            Assert(overlay.AnimationProgress == 1 && overlay.PresentedCardRect == overlay.CurrentCardRect &&
                drawer.PresentedFolderId == b.Id && covers[a.Id].Opacity == 1 && covers[b.Id].Opacity == 0 &&
                card.Opacity == 1 && dimmer.Opacity == 1 && backdrop.Effect is System.Windows.Media.Effects.BlurEffect { Radius: 18 },
                "Rapid switches settle to one fully open presentation with the previous cover restored");
            Assert(HitCover(b.Id) == b.Id, "The dimmer can resolve the presented cover at zero opacity");
            Rect smallCard = overlay.PresentedCardRect;
            drawer.OpenFolder(a.Id);
            Assert(overlay.PresentedCardRect == smallCard &&
                overlay.CurrentCardRect.Height > smallCard.Height, "Switch to a larger folder keeps the displayed bounds");
            Frame(8);
            Assert(overlay.PresentedCardRect == smallCard, "The larger card starts from the existing card bounds");
            Frame(8);
            Assert(overlay.PresentedCardRect.Height > smallCard.Height && overlay.PresentedCardRect.Height < overlay.CurrentCardRect.Height,
                "Switching fully open folders interpolates geometry even at constant progress");
            Settle();
            Assert(overlay.PresentedCardRect == overlay.CurrentCardRect && covers[b.Id].Opacity == 1 && covers[a.Id].Opacity == 0,
                "The larger card fully settles");
            drawer.OpenFolder(b.Id);
            Settle();
            Press(null, false, b.Id);
            Settle();
            Assert(drawer.TryGetFolderPlateRect(b.Id, out var sourceB) && overlay.PresentedCardRect == sourceB &&
                overlay.AnimationProgress == 0 && overlay.OpenFolderId == null && drawer.PresentedFolderId == null &&
                overlay.Visibility == Visibility.Collapsed && !overlay.IsHitTestVisible &&
                card.Opacity == 0 && dimmer.Opacity == 0 && backdrop.Effect == null &&
                backdrop.RenderTransform is ScaleTransform { ScaleX: 1, ScaleY: 1 } &&
                covers.Values.All(tile => tile.Opacity == 1) && drawer.Handle == 0,
                "Animated close reaches the latest source and clears card, covers, blur, scale and input state without a window");
        }
        finally
        {
            drawer.CloseFolderImmediate();
        }
    }

    static void TestLiveFolderDrag(Application app, string outDir)
    {
        var (root, entries) = CreateFolderTestProfile(outDir, 10);
        using var ctrl = CreateFolderTestController(app, root, entries);
        var store = ctrl.Store;
        var a = store.CreateFolder(entries[0].Id, entries[1].Id)!;
        var b = store.CreateFolder(entries[2].Id, entries[3].Id)!;
        store.Data.ReducedMotion = false;
        store.Save();
        var drawer = ShowFolderTestDrawer(app, ctrl);
        drawer.Activate();
        Pump(app, 300);
        FrameworkElement Tile(string id) => drawer.SortTiles().Single(t => ((Entry)t.Tag).Id == id);
        Point Center(FrameworkElement t) => t.PointToScreen(new Point(t.ActualWidth / 2, t.ActualHeight * .43));
        void Move(Point p) { Native.MovePointer((int)p.X, (int)p.Y); Pump(app, 90); }
        void Button(bool down) { Native.TestButton(down); Pump(app, 80); }
        void Click(string id) { Move(Center(Tile(id))); Button(true); Button(false); Pump(app, 360); }
        void Clean()
        {
            Assert(!ctrl.InternalDragging && PointerSort.Active == null && Mouse.Captured == null &&
                !app.Windows.OfType<Window>().Any(w => w.IsVisible && w.Title.EndsWith("drag preview")), "No capture or preview left");
            Assert(drawer.SortTiles().Select(Center).Distinct().Count() == drawer.SortTiles().Count, "Distinct grid positions");
        }
        Native.GetCursorPos(out var saved);
        try
        {
            var id = entries[4].Id;
            Move(Center(Tile(id))); Button(true); Move(Center(Tile(a.Id))); Pump(app, 650);
            Assert(ctrl.InternalDragging && !a.ItemIds.Contains(id) && !new Store(root).GetFolder(a.Id)!.ItemIds.Contains(id), "Hover is preview only");
            Button(false); Pump(app, 200);
            Assert(new Store(root).GetFolder(a.Id)!.ItemIds.Count(x => x == id) == 1, "Release commits once");
            Clean();
            Click(a.Id);
            Assert(drawer.FolderView.OpenFolderId == a.Id, "Click opens first folder");
            Click(b.Id);
            Assert(!drawer.IsFolderOpen, "Outside click over second cover only closes");
            Click(a.Id);
            var child = FolderTestVisuals(drawer.FolderView).OfType<Border>().Single(t => t.Tag is Entry e && e.Id == id);
            Move(Center(child)); Button(true); Move(Center(Tile(b.Id))); Pump(app, 600);
            Assert(ctrl.InternalDragging && a.ItemIds.Contains(id) && !b.ItemIds.Contains(id), "Handoff retains membership");
            Button(false); Pump(app, 300);
            Assert(!a.ItemIds.Contains(id) && new Store(root).GetFolder(b.Id)!.ItemIds.Contains(id), "Release transfers between folders");
            Clean();
            Click(b.Id);
            child = FolderTestVisuals(drawer.FolderView).OfType<Border>().Single(t => t.Tag is Entry e && e.Id == id);
            Move(Center(child)); Button(true); Move(Center(Tile(a.Id))); Pump(app, 400);
            Assert(ctrl.InternalDragging, "Cancel fixture started");
            ctrl.CloseDrawer(force: true); Pump(app, 400); Button(false);
            Assert(!drawer.IsVisible && b.ItemIds.Contains(id), "Close cancels handoff");
            Clean();
            ctrl.OpenDrawer(); Pump(app, 500);
            Click(b.Id);
            Assert(drawer.FolderView.OpenFolderId == b.Id, "Reopened drawer responds");
            child = FolderTestVisuals(drawer.FolderView).OfType<Border>().Single(t => t.Tag is Entry e && e.Id == id);
            Move(Center(child)); Button(true);
            var first = Tile(a.Id);
            Move(first.PointToScreen(new Point(3, first.ActualHeight / 2))); Pump(app, 400);
            Assert(ctrl.InternalDragging && b.ItemIds.Contains(id), "Drag out is reversible before release");
            Button(false); Pump(app, 250);
            Assert(FolderTestVisibleIds(drawer)[0] == id && !b.ItemIds.Contains(id), "Drag out commits at first slot");
            Clean();
            for (int n = 0; n < 5; n++)
            {
                var before = FolderTestVisibleIds(drawer);
                Move(Center(Tile(before[^1]))); Button(true);
                first = Tile(before[0]);
                Move(first.PointToScreen(new Point(4, first.ActualHeight / 2)));
                Button(false); Pump(app, 130);
                var after = FolderTestVisibleIds(drawer);
                Assert(after.SequenceEqual(before.TakeLast(1).Concat(before.SkipLast(1))) &&
                    new Store(root).Data.Entries.Select(e => e.Id).Distinct().Count() == entries.Length + 2, "Repeated grid reorder preserves all IDs");
                Clean();
            }
        }
        finally
        {
            if ((Native.GetAsyncKeyState(1) & 0x8000) != 0) Native.TestButton(false);
            Native.SetCursorPos(saved.X, saved.Y);
        }
    }

    static void TestNativeDrawerInteractionsRegression(Application app, string artifactsDir)
    {
        var (root, entries) = CreateFolderTestProfile(artifactsDir, 5);
        using var controller = CreateFolderTestController(app, root, entries);
        var drawer = ShowFolderTestDrawer(app, controller);
        var expected = entries.Select(e => e.Id).ToArray();
        Assert(!controller.Store.SortScope(expected.Append(expected[0]).ToArray(), expected[3], 0) &&
            !controller.Store.SortScope(expected.Append("missing").ToArray(), expected[3], 0) &&
            controller.Store.Data.Entries.Select(e => e.Id).SequenceEqual(expected), "Invalid scopes never partially reorder entries");
        var data = controller.Store.Data.Entries;
        var configPath = Path.Combine(root, "config.json");
        var original = File.ReadAllBytes(configPath);
        data.Add(data[0]);
        try
        {
            controller.Store.Save();
            Assert(false, "Duplicate IDs must be rejected");
        }
        catch (InvalidDataException) { Assert(File.ReadAllBytes(configPath).SequenceEqual(original), "Last good file remains intact"); }
        finally { data.RemoveAt(data.Count - 1); }
        controller.CommitSort(FolderTestVisibleIds(drawer), expected[3], 0);
        var sorted = new[] { expected[3], expected[0], expected[1], expected[2], expected[4] };
        Assert(FolderTestVisibleIds(drawer).SequenceEqual(sorted) &&
            new Store(root).Data.Entries.Select(e => e.Id).SequenceEqual(sorted), "Custom grid reorder persists on disk");

        var folder = controller.MergeEntriesToNewFolder(expected[1], expected[2])!;
        var search = FolderTestSearch(drawer);
        drawer.FocusSearch();
        PumpUntil(app, () => search.IsKeyboardFocusWithin, "folder regression search focus");
        search.Text = entries[1].Name;
        Assert(FolderTestVisibleIds(drawer).SequenceEqual(new[] { expected[1] }), "Search filters to the matching folder child");
        Assert(!Press(Key.ImeProcessed) && drawer.IsVisible && !controller.DrawerClosing && search.Text == entries[1].Name,
            "IME-processed key leaves search and drawer alone");
        Assert(Press(Key.Escape) && search.Text.Length == 0 && drawer.IsVisible, "Escape first clears search");

        drawer.FocusGrid();
        var selected = controller.Store.Data.Entries.Single(e => e.Id == expected[0]);
        drawer.SelectOnly(selected);
        drawer.OpenFolder(folder.Id, immediate: true);
        Assert(drawer.IsFolderOpen && !Press(Key.ImeProcessed) && drawer.IsFolderOpen, "IME-processed key leaves the folder open");
        Assert(Press(Key.Escape) && !drawer.IsFolderOpen && drawer.IsVisible && drawer.IsSelected(selected), "Escape closes only the folder");
        Assert(Press(Key.Escape) && drawer.Selection.Count == 0 && drawer.IsVisible, "Next Escape clears only the selection");

        var roots = FolderTestVisibleIds(drawer);
        ToggleFolderTestView(drawer);
        Assert(controller.Store.Data.ListView && new Store(root).Data.ListView && FolderTestVisibleIds(drawer).SequenceEqual(roots),
            "List toggle preserves order and persists");
        ToggleFolderTestView(drawer);
        Assert(!controller.Store.Data.ListView && !new Store(root).Data.ListView && FolderTestVisibleIds(drawer).SequenceEqual(roots),
            "Grid toggle preserves order and persists");

        Assert(!controller.DrawerPinned, "Drawer starts unpinned");
        controller.TogglePin();
        controller.CloseDrawer(force: false);
        Assert(controller.DrawerPinned && drawer.IsVisible, "Pinned drawer ignores automatic close");
        controller.CloseDrawer(force: true);
        PumpUntil(app, () => !drawer.IsVisible, "forced pinned close");
        controller.OpenDrawer();
        PumpUntil(app, () => drawer.IsVisible, "pinned reopen");
        Assert(controller.DrawerPinned, "Pin state survives reopen");
        controller.TogglePin();
        controller.CloseDrawer(force: false);
        PumpUntil(app, () => !drawer.IsVisible, "unpinned automatic close");
        Assert(!controller.DrawerPinned, "Unpinned drawer accepts automatic close");

        bool Press(Key key)
        {
            var source = PresentationSource.FromVisual(drawer)!;
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            var focused = Keyboard.FocusedElement as UIElement;
            var target = focused != null && PresentationSource.FromVisual(focused) == source ? focused : drawer;
            target.RaiseEvent(args);
            return args.Handled;
        }
    }

    static (string Root, Entry[] Entries) CreateFolderTestProfile(string? artifactsDir, int count)
    {
        var parent = string.IsNullOrWhiteSpace(artifactsDir) ? Path.GetTempPath() : artifactsDir;
        var root = Directory.CreateDirectory(Path.Combine(parent, "folder-profile-" + Guid.NewGuid().ToString("N"))).FullName;
        string[] extensions = [".txt", ".rtf", ".png", ".mp3", ".zip", ".pdf", ".bmp", ".wav", ".xml", ".ini", ".csv"];
        var entries = Enumerable.Range(0, count).Select(i =>
        {
            string name = $"Folder fixture {i:D2}";
            var path = Path.Combine(root, name + extensions[i % extensions.Length]);
            File.WriteAllText(path, name);
            return new Entry { Id = $"fixture-{i}", Name = name, Path = path, Source = "manual", AutoName = false };
        }).ToArray();
        File.WriteAllText(Path.Combine(root, "config.json"), JsonSerializer.Serialize(new Config
        {
            Entries = entries.ToList(), ReducedMotion = true, AutoCheckUpdates = false, FirstRunPinHintShown = true
        }));
        return (root, entries);
    }

    static Controller CreateFolderTestController(Application app, string root, IEnumerable<Entry> entries, string appearance = "system")
    {
        var fixtureIds = entries.Select(e => e.Id).ToHashSet();
        var controller = new Controller(app, configRoot: root, enableTrayAndHooks: false);
        controller.Store.Data.Entries.RemoveAll(e => !fixtureIds.Contains(e.Id));
        controller.Store.Data.Appearance = appearance;
        return controller;
    }

    static DrawerWindow ShowFolderTestDrawer(Application app, Controller controller)
    {
        controller.OpenDrawer();
        var drawer = controller.Drawer!;
        PumpUntil(app, () => drawer.IsVisible && !controller.DrawerAnimating, "folder regression drawer open");
        drawer.Surface!.UpdateLayout();
        return drawer;
    }

    static IEnumerable<DependencyObject> FolderTestVisuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in FolderTestVisuals(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static TextBox FolderTestSearch(DrawerWindow drawer)
        => FolderTestVisuals(drawer.Surface!).OfType<TextBox>().Single(box => box.IsVisible);

    static string[] FolderTestVisibleIds(DrawerWindow drawer)
        => drawer.SortTiles().Select(tile => ((Entry)tile.Tag).Id).ToArray();

    static void ToggleFolderTestView(DrawerWindow drawer)
    {
        var button = FolderTestVisuals(drawer.Surface!).OfType<Button>().Single(b =>
            System.Windows.Automation.AutomationProperties.GetName(b) == "切换列表和网格");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static HashSet<nint> FolderTestTopLevelWindows()
    {
        var handles = new HashSet<nint>();
        Assert(Native.EnumWindows((window, _) =>
        {
            Native.GetWindowThreadProcessId(window, out uint pid);
            if (pid == Environment.ProcessId) handles.Add(window);
            return true;
        }, 0), "Enumerate test process top-level windows");
        return handles;
    }

    static void RenderElementToPng(UIElement element, string path)
    {
        if (element is FrameworkElement fe)
        {
            fe.UpdateLayout();
            int w = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth));
            int h = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(fe);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            enc.Save(fs);
            Assert(new FileInfo(path).Length > 1000, "Visual proof PNG must be non-empty: " + path);
        }
    }

    static void TestDwmSurfaceReadinessAndDisplaySwitchHandoff(Application app, string outDir)
    {
        // 1. Extended open hold covers fullscreen exit in addition to warm/cold/display/session/long-idle paths.
        Assert(Controller.NeedsExtendedOpenHold(true, false, false, false, fullscreenExit: true),
            "fullscreen exit must enable extended open hold");
        Assert(!Controller.NeedsExtendedOpenHold(true, false, false, false, fullscreenExit: false),
            "warm non-fullscreen open keeps normal hold budget");

        // 2. VisualAnomalyDetector classifies same-luma bare HostGlass blur (zero WPF content) as visual_blank_frame.
        static VisualFrameSample MakeSameLumaBareBlurFrame(string phase, bool bareBlur)
        {
            const int width = 96, height = 64;
            byte[] pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int lum = y < 8 ? 190 : y == 8 ? 205 : 204;
                if (y >= 16)
                {
                    // Same mean luminance (~204), sharp drawer content vs smooth bare HostGlass blur.
                    lum = bareBlur ? 204 : (((x / 2 + y / 2) & 1) == 0 ? 184 : 224);
                }
                int off = (y * width + x) * 4;
                pixels[off] = pixels[off + 1] = pixels[off + 2] = (byte)lum;
                pixels[off + 3] = 255;
            }
            return new(width, height, pixels, phase);
        }
        var bareReport = VisualAnomalyDetector.Analyze(
            [MakeSameLumaBareBlurFrame("pre", false), MakeSameLumaBareBlurFrame("handoff", true), MakeSameLumaBareBlurFrame("stable", false)], 8);
        Assert(bareReport.Anomalies.SequenceEqual([new VisualAnomaly("visual_blank_frame", 1)]),
            "same-luma bare HostGlass blur must be flagged as visual_blank_frame");

        // 3. PendingBackdropRenew auto-arms visual diagnostics and wpf_surface_not_ready is a critical Tier 1 incident.
        if (!AnimationDiagnostics.VisualModeForced)
        {
            var prevMode = AnimationDiagnostics.VisualMode;
            AnimationDiagnostics.VisualMode = VisualMonitorMode.Off;
            try
            {
                var armed = AnimationDiagnostics.BeginCycle(new() { PendingBackdropRenew = true });
                Assert(armed.CaptureVisual && armed.Record.VisualArmReason == "auto:backdrop_renew",
                    "PendingBackdropRenew must auto-arm visual monitoring");
                armed.Finish("cancelled");
                // Consume the 2nd auto-armed shot cleanly so later tests see a quiet state.
                AnimationDiagnostics.BeginCycle(new()).Finish("cancelled");
            }
            finally { AnimationDiagnostics.VisualMode = prevMode; }
        }

        string isolatedProfile = Path.Combine(outDir, "isolated-dwm-surface-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(isolatedProfile);
        File.WriteAllText(Path.Combine(isolatedProfile, "config.json"), JsonSerializer.Serialize(new Config
        {
            AutoCheckUpdates = false, FirstRunPinHintShown = true, DrawerColumns = 6, DrawerRows = 3, ReducedMotion = false
        }));

        Window? backdropHost = null;
        var prevVisualMode = AnimationDiagnostics.VisualMode;
        try
        {
            using var ctrl = new Controller(app, configRoot: isolatedProfile, enableTrayAndHooks: false);
            var drawer = ctrl.EnsureDrawer();
            var rect = ctrl.DrawerRect();

            // 4. Verify IsDwmSurfacePresented distinguishes unpresented (post-Hide) vs presented DrawerWindow in Light & Dark themes.
            if (OnInputDesktop() && Native.HostMaterial && Native.TransparencyAllowed)
            {
                foreach (string mode in new[] { "light", "dark" })
                {
                    Theme.Apply(mode);
                    drawer.ShowBeneathOverlay(0, rect.Left, rect.Top);
                    Pump(app, 80);
                    Assert(drawer.IsDwmSurfacePresented(), $"{mode}: presented DrawerWindow must report IsDwmSurfacePresented=true");

                    drawer.HideAfterGenie();
                    Pump(app, 50);
                    drawer.ShowBeneathOverlay(0, rect.Left, rect.Top);
                    // Immediately after Hide -> Show (before WPF MediaContext renders), DWM redirection surface is empty.
                    bool immediatelyPresented = drawer.IsDwmSurfacePresented();
                    Assert(!immediatelyPresented, $"{mode}: freshly shown DrawerWindow after Hide must not falsely report DWM surface ready before wpfgfx presents");
                    Pump(app, 90);
                    Assert(drawer.IsDwmSurfacePresented(), $"{mode}: DrawerWindow must become DWM-presented after wpfgfx commits");
                    drawer.HideAfterGenie();
                    Pump(app, 40);
                }
                Theme.Apply("light");
            }

            if (!OnInputDesktop() || !Anim.Allowed || !Native.HostMaterial || !Native.TransparencyAllowed) return;

            // 5. High-contrast split dark/bright backdrop + display/remote/DND renewal cycle:
            //    verify pre-staging during Genie flight, WpfSurfaceReadyAtSwap=true, and zero visual anomalies.
            var bounds = ctrl.DrawerBodyRect(rect);
            double dpi = ctrl.Scale;
            int bw = bounds.Right - bounds.Left, bh = bounds.Bottom - bounds.Top;
            var split = new Grid { Background = new SolidColorBrush(Color.FromRgb(18, 22, 32)) };
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var brightSide = new Border { Background = Brushes.White };
            Grid.SetColumn(brightSide, 1);
            split.Children.Add(brightSide);
            backdropHost = new Window
            {
                Title = "MacDrawer DWM readiness verification backdrop",
                Left = (bounds.Left - 48) / dpi, Top = (bounds.Top - 72) / dpi,
                Width = (bw + 96) / dpi, Height = (bh + 120) / dpi,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                Topmost = false, ShowActivated = false, ShowInTaskbar = false, Content = split
            };
            backdropHost.Show();
            Pump(app, 100);

            AnimationDiagnostics.VisualMode = VisualMonitorMode.ManualContinuous;
            void OpenAndAssertClean(string label)
            {
                ctrl.OpenDrawer(fromTaskbar: true, trigger: "taskbar");
                PumpUntil(app, () => !ctrl.Motion.IsAnimating && ctrl.Drawer is { IsVisible: true }, label + " open");
                Pump(app, 180);
                var openCycle = AnimationDiagnostics.Snapshot().LastOrDefault(c => c.Direction == "open" && c.Outcome == "completed");
                Assert(openCycle != null, $"{label}: missing completed open cycle");
                Assert(openCycle!.WpfSurfaceReadyAtSwap, $"{label}: WpfSurfaceReadyAtSwap must be true");
                Assert(!openCycle.Anomalies.Contains("wpf_surface_not_ready"), $"{label}: must not flag wpf_surface_not_ready");
                Assert(openCycle.VisualReport != null && openCycle.VisualReport.Frames.Count >= 4, $"{label}: expected visual probe frames");
                Assert(openCycle.VisualReport!.Anomalies.Count == 0,
                    $"{label}: unexpected visual anomalies: {string.Join(",", openCycle.VisualReport.Anomalies.Select(a => a.Code))}");
                var handoff = openCycle.VisualReport.Frames.FirstOrDefault(f => f.Phase == "handoff");
                var stable = openCycle.VisualReport.Frames[openCycle.VisualReport.StableFrameIndex];
                if (handoff != null && stable.InteriorSharpness >= 1.0)
                    Assert(handoff.InteriorSharpness >= stable.InteriorSharpness * 0.55,
                        $"{label}: handoff sharpness collapsed ({handoff.InteriorSharpness:F2} vs stable {stable.InteriorSharpness:F2})");
            }

            // Cold open
            OpenAndAssertClean("cold-open");
            ctrl.CloseDrawer(force: true);
            PumpUntil(app, () => !ctrl.Motion.IsAnimating && ctrl.Drawer is { IsVisible: false }, "close after cold-open");
            Pump(app, 60);

            // Simulate remote/virtual display + NightDND display refresh + backdrop renew while hidden
            ctrl.HandleSessionSwitch(Microsoft.Win32.SessionSwitchReason.RemoteConnect);
            ctrl.RequestDisplayRefresh("wm-display");
            Pump(app, 420);
            OpenAndAssertClean("remote-display-renew-open");
            ctrl.CloseDrawer(force: true);
            PumpUntil(app, () => !ctrl.Motion.IsAnimating && ctrl.Drawer is { IsVisible: false }, "close after remote-display");
            Pump(app, 60);

            // Simulate rapid close-to-open reversal + remote disconnect display renewal
            ctrl.HandleSessionSwitch(Microsoft.Win32.SessionSwitchReason.RemoteDisconnect);
            Pump(app, 120);
            OpenAndAssertClean("remote-disconnect-open");
            ctrl.CloseDrawer(force: false);
            Pump(app, 130);
            OpenAndAssertClean("interrupted-reopen-after-renew");

            ctrl.CloseDrawer(force: true);
            PumpUntil(app, () => !ctrl.Motion.IsAnimating && ctrl.Drawer is { IsVisible: false }, "final close");
        }
        finally
        {
            AnimationDiagnostics.VisualMode = prevVisualMode;
            try { backdropHost?.Close(); } catch { }
            try { Directory.Delete(isolatedProfile, true); } catch { }
        }
    }

    static void TestSilentAutostartAndStartupNormalization(Application app)
    {
        Assert(Program.ResolveStartupBehavior(Array.Empty<string>()) == Program.StartupBehavior.OpenDrawer,
            "bare launch should open drawer");
        Assert(Program.ResolveStartupBehavior(new[] { "--background" }) == Program.StartupBehavior.BackgroundSilent,
            "--background must stay silent");
        Assert(Program.ResolveStartupBehavior(new[] { "--settings" }) == Program.StartupBehavior.OpenSettings,
            "--settings should open settings");
        Assert(Program.ResolveStartupBehavior(new[] { "--background", "--settings" }) == Program.StartupBehavior.OpenSettings,
            "--settings should take precedence over --background");

        const string exe = @"C:\Users\Test\AppData\Local\Programs\MacDrawer\versions\1.1.4\MacDrawer.exe";
        string expected = $"\"{exe}\" --background";
        Assert(Controller.BuildStartupCommandLine(exe) == expected, "startup command line mismatch");
        Assert(Controller.TryNormalizeStartupEntryValue($"\"{exe}\"", exe, out var fixedMissingFlag) && fixedMissingFlag == expected,
            "missing --background must be normalized");
        Assert(Controller.TryNormalizeStartupEntryValue(@"C:\old\versions\1.1.3\MacDrawer.exe", exe, out var fixedOldPath) && fixedOldPath == expected,
            "legacy startup path must be normalized");
        Assert(!Controller.TryNormalizeStartupEntryValue(expected, exe, out _),
            "already normalized startup entry must be idempotent");
        Assert(!Controller.TryNormalizeStartupEntryValue(null, exe, out _),
            "missing startup entry must not be created");

        string isolatedProfile = Path.Combine(Path.GetTempPath(), "MacDrawer-silent-autostart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedProfile);
        try
        {
            int cyclesBefore = AnimationDiagnostics.Snapshot().Count();
            using var ctrl = new Controller(app, isolatedProfile, enableTrayAndHooks: false);
            var drawer = ctrl.EnsureDrawer();
            drawer.WarmStartup();
            Pump(app, 60);

            Assert(!drawer.IsVisible, "WarmStartup must not show drawer window");
            Assert(!ctrl.IsTargetOpenForTest, "WarmStartup must not set targetOpen");
            Assert(!ctrl.Motion.IsAnimating, "WarmStartup must not start any Genie animation");
            Assert(ctrl.IsFirstOpenSinceStartForTest, "Silent startup warmup must preserve first-open flag for cold-start handoff guard");
            Assert(AnimationDiagnostics.Snapshot().Count() == cyclesBefore,
                "Silent startup warmup must not emit any open/close animation cycles");
        }
        finally
        {
            try { Directory.Delete(isolatedProfile, true); } catch { }
        }
    }

    static void TestDragGhostOrphanCleanup(Application app, string outDir)
    {
        string isolatedProfile = Path.Combine(Path.GetTempPath(), "MacDrawer-drag-ghost-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedProfile);
        try
        {
            using var ctrl = new Controller(app, isolatedProfile, enableTrayAndHooks: false);
            var drawer = ctrl.EnsureDrawer();
            ctrl.OpenDrawer();
            Pump(app, 220);
            Assert(drawer.IsVisible, "Drawer should be visible before drag ghost test");

            var tiles = drawer.SortTiles();
            Assert(tiles.Count > 0, "Drawer should have at least one tile for drag ghost test");
            var srcTile = tiles[0];

            var ctor = typeof(PointerSort).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)[0];
            var startMethod = typeof(PointerSort).GetMethod("Start", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var updateMethod = typeof(PointerSort).GetMethod("Update", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var ownerField = typeof(PointerSort).GetField("owner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var sortAllowedField = typeof(PointerSort).GetField("sortAllowed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var reducedField = typeof(PointerSort).GetField("reducedMotion", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            PointerSort CreateAndStartGhost()
            {
                var session = (PointerSort)ctor.Invoke(new object?[]
                {
                    srcTile, drawer, (Func<IReadOnlyList<FrameworkElement>>)(() => drawer.SortTiles()), null,
                    (Action<IReadOnlyList<string>, string, int>)((_, _, _) => { }),
                    (Action<bool>)(active => ctrl.InternalDragging = active),
                    (Action)(() => { }),
                    new Point(10, 10),
                    new Native.Point(10, 10)
                });
                ownerField.SetValue(session, ctrl);
                sortAllowedField.SetValue(session, (Func<bool>)(() => true));
                reducedField.SetValue(session, true);
                PointerSort.Active = session;
                startMethod.Invoke(session, null);
                Pump(app, 60);
                return session;
            }

            // Case 1: Force-closing drawer while dragging must destroy ghost window immediately.
            PointerSort.SkipLeftButtonPollingForTest = true;
            try
            {
                var s1 = CreateAndStartGhost();
                nint h1 = s1.GhostHandle;
                Assert(PointerSort.Active == s1 && h1 != 0 && Native.IsWindowVisible(h1),
                    "Case 1: Drag ghost window must be visible when drag starts");

                ctrl.CloseDrawer(force: true, trigger: "selftest-drag-close");
                Pump(app, 180);
                Assert(PointerSort.Active == null, "Case 1: PointerSort.Active must be cleared when drawer closes");
                Assert(!Native.IsWindowVisible(h1), "Case 1: Ghost window must not remain visible after drawer closes");
                Assert(!ctrl.InternalDragging, "Case 1: InternalDragging must be reset after drawer closes");
            }
            finally { PointerSort.SkipLeftButtonPollingForTest = false; }

            // Case 2: With production polling enabled (left button released), timer Update() must auto-cancel ghost.
            ctrl.OpenDrawer();
            Pump(app, 220);
            Assert(drawer.IsVisible, "Case 2: Drawer should reopen cleanly");
            tiles = drawer.SortTiles();
            srcTile = tiles[0];

            PointerSort.SkipLeftButtonPollingForTest = true;
            PointerSort s2;
            nint h2;
            try
            {
                s2 = CreateAndStartGhost();
                h2 = s2.GhostHandle;
                Assert(PointerSort.Active == s2 && h2 != 0 && Native.IsWindowVisible(h2),
                    "Case 2: Drag ghost window must be visible before watchdog check");
            }
            finally { PointerSort.SkipLeftButtonPollingForTest = false; }

            updateMethod.Invoke(s2, new object?[] { true });
            Pump(app, 60);
            Assert(PointerSort.Active == null, "Case 2: Watchdog must cancel drag when mouse button is not held");
            Assert(!Native.IsWindowVisible(h2), "Case 2: Ghost window must be closed when mouse button is not held");

            // Visual proof screenshot after cleanup
            string proofPath = Path.Combine(outDir, "drag-ghost-cleanup-proof.png");
            RenderElementToPng(drawer.Surface!, proofPath);
            Assert(File.Exists(proofPath) && new FileInfo(proofPath).Length > 0, "Visual proof PNG must be generated");
        }
        finally
        {
            PointerSort.SkipLeftButtonPollingForTest = false;
            PointerSort.CancelActive();
            try { Directory.Delete(isolatedProfile, true); } catch { }
        }
    }
}
