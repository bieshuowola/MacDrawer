using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace MacDrawer;

internal static class Program
{
    internal static readonly RuntimeErrors Errors = new();
    internal const string MutexName = "Local\\MacDrawer.Desktop.v1";

    internal enum StartupBehavior
    {
        OpenDrawer,
        OpenSettings,
        BackgroundSilent
    }

    internal static StartupBehavior ResolveStartupBehavior(string[] args)
    {
        if (args.Contains("--settings")) return StartupBehavior.OpenSettings;
        if (args.Contains("--background")) return StartupBehavior.BackgroundSilent;
        return StartupBehavior.OpenDrawer;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--verify-genie-curve"))
            return SelfTests.RunGenieCurveVerification(args);

        ShellIdentity.ApplyProcessAppId();

        if (args.Contains("--export-anim-diag"))
            return SingleInstanceIpc.TryForwardToExisting(SingleInstanceIpc.CmdExportDiag) ? 0 : 1;

        bool isSelfTest = args.Contains("--self-test");
        bool isMultiAnchorLive = args.Contains("--verify-multi-anchor-live");
        bool isBenchReorder = args.Contains("--bench-reorder");
        var startupBehavior = ResolveStartupBehavior(args);
        bool openSettings = startupBehavior == StartupBehavior.OpenSettings;
        bool backgroundOnly = startupBehavior == StartupBehavior.BackgroundSilent;
        bool softwareRecovery = args.Contains("--software-recovery");

        // Fast handoff for explicit launches and desktop shortcuts before UI initialization.
        Mutex? mutex = null;
        bool ownsMutex = false;
        if (!isSelfTest && !isMultiAnchorLive && !isBenchReorder)
        {
            mutex = new Mutex(initiallyOwned: false, MutexName);
            try { ownsMutex = mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { ownsMutex = true; }

            if (!ownsMutex)
            {
                // Immediately satisfy WaitForInputIdle / STARTF_FORCEONFEEDBACK so Windows clears IDC_APPSTARTING.
                Native.ClearAppStartingFeedback();
                string cmd = openSettings ? SingleInstanceIpc.CmdSettings
                    : backgroundOnly ? SingleInstanceIpc.CmdPing
                    : SingleInstanceIpc.CmdTaskbarToggle;
                if (SingleInstanceIpc.TryForwardToExisting(cmd))
                {
                    mutex.Dispose();
                    return 0;
                }
                try { ownsMutex = mutex.WaitOne(300, false); }
                catch (AbandonedMutexException) { ownsMutex = true; }
                if (!ownsMutex)
                {
                    mutex.Dispose();
                    return 0;
                }
            }
        }

        try
        {
            Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
            if (softwareRecovery) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            // Unlock WPF animation framerate to match 170Hz+ monitors (applies to both normal and --self-test runs).
            int maxRefreshHz = 60;
            foreach (var scr in Forms.Screen.AllScreens)
                maxRefreshHz = Math.Max(maxRefreshHz, Native.GetDisplayRefreshRate(scr.DeviceName));
            if (maxRefreshHz > 60)
                System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                    typeof(System.Windows.Media.Animation.Timeline),
                    new FrameworkPropertyMetadata { DefaultValue = maxRefreshHz });
            ReorderSpring.SetRefreshRate(maxRefreshHz);

            if (isSelfTest || isMultiAnchorLive || isBenchReorder)
            {
                var testApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                testApp.Resources = new ResourceDictionary { Source = new Uri("Theme.xaml", UriKind.Relative) };
                Theme.Apply("system");
                return isBenchReorder
                    ? SelfTests.RunReorderBenchmark(testApp, args)
                    : isMultiAnchorLive
                        ? SelfTests.RunMultiAnchorLiveVerification(testApp, args)
                        : SelfTests.Run(testApp, args);
            }

            AnimationDiagnostics.Initialize();
            var pendingCommands = new Queue<string>();
            var pendingLock = new object();
            bool uiReady = false;
            Controller? controller = null;

            void DrainIpcQueue()
            {
                while (true)
                {
                    string? next = null;
                    Controller? target = null;
                    lock (pendingLock)
                    {
                        if (!uiReady || controller == null || pendingCommands.Count == 0) break;
                        next = pendingCommands.Dequeue();
                        target = controller;
                    }
                    target.HandleIpcCommand(next);
                }
            }

            var ipc = new SingleInstanceIpc(cmd =>
            {
                if (cmd == SingleInstanceIpc.CmdExportDiag)
                {
                    AnimationDiagnostics.ExportSnapshotToDisk("manual-ipc");
                    return;
                }
                bool shouldDrain;
                lock (pendingLock)
                {
                    pendingCommands.Enqueue(cmd);
                    shouldDrain = uiReady && controller != null;
                }
                if (shouldDrain) DrainIpcQueue();
            });
            ipc.Start();

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources = new ResourceDictionary { Source = new Uri("Theme.xaml", UriKind.Relative) };
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((sender, _) =>
            {
                var menu = (ContextMenu)sender;
                menu.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (menu.IsOpen && !menu.IsKeyboardFocusWithin) menu.Focus();
                });
            }));

            AppDomain.CurrentDomain.ProcessExit += (_, _) => Native.RestoreSystemCursors(force: true);
            app.DispatcherUnhandledException += (_, e) =>
            {
                e.Handled = true;
                Native.RestoreSystemCursors(force: true);
                Errors.Handle(e.Exception, app, controller == null ? null : msg => controller.Notify(msg, false));
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Native.RestoreSystemCursors(force: true);
                Log(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error"));
            };

            app.Startup += (_, _) =>
            {
                try
                {
                    Controller.NormalizeStartupRunKey();
                    var c = new Controller(app);
                    lock (pendingLock) { controller = c; uiReady = true; }

                    if (startupBehavior == StartupBehavior.OpenSettings) c.Settings();
                    else if (startupBehavior == StartupBehavior.OpenDrawer) c.OpenDrawer();

                    DrainIpcQueue();
                }
                catch (Exception ex)
                {
                    Log(ex);
                    MessageBox.Show(ex.Message, "MacDrawer", MessageBoxButton.OK, MessageBoxImage.Error);
                    app.Shutdown(1);
                }
            };

            app.Exit += (_, _) =>
            {
                try { Native.RestoreSystemCursors(force: true); } catch { }
                try { ipc.Dispose(); } catch { }
                try { controller?.Dispose(); } catch { }
                try { HostGlass.ShutdownQueue(); } catch { }
            };

            int code = app.Run();
            ipc.Dispose();
            if (Errors.RestartRequested)
            {
                if (ownsMutex && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    ownsMutex = false;
                }
                try
                {
                    var exe = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exe))
                        Process.Start(new ProcessStartInfo(exe, "--software-recovery --background") { UseShellExecute = false });
                }
                catch (Exception ex) { Log(ex); }
            }
            return code;
        }
        finally
        {
            GenieGpuFunnel.Shutdown();
            if (ownsMutex && mutex != null) { try { mutex.ReleaseMutex(); } catch { } }
            mutex?.Dispose();
        }
    }

    internal static void Log(Exception ex) => DiagnosticsLog.Error(ex, "runtime");
}

internal sealed class Controller : IDisposable
{
    readonly Application app;
    public Store Store { get; }
    public Layout Layout { get; private set; }
    public double Scale { get; private set; } = 1;
    public Native.Rect WorkArea { get; private set; }
    internal event Action? DisplayLayoutChanged;
    readonly Func<string, (Native.Rect WorkArea, double Scale, int Width, int Height, int RefreshHz)>? testDisplayProvider;
    int screenWidthPx;
    int screenHeightPx;
    public DrawerWindow? Drawer { get; private set; }
    internal TileFactory Tiles { get; }

    public bool MenuOpen { get; set; }
    public bool Busy { get; set; }
    public bool InternalDragging { get; set; }
    public bool DrawerPinned { get; set; }
    internal bool DrawerClosing { get; private set; }
    internal bool DrawerAnimating => drawerMotion.IsAnimating;
    internal bool IsTargetOpenForTest => targetOpen;
    internal bool IsFirstOpenSinceStartForTest => isFirstOpenSinceStart;
    internal GenieMotionController Motion => drawerMotion;
    internal TaskbarAnchorLocator AnchorLocator => anchorLocator;
    internal bool ExternalFileDragActive { get; private set; }
    internal string? OverrideDesktopFolder { get; set; }

    readonly GenieMotionController drawerMotion;
    readonly TaskbarAnchorLocator anchorLocator = new();
    readonly ModalInputGate modalGate;
    PointerHook? hook;
    readonly HwndSource messageHost;
    readonly Forms.NotifyIcon tray;
    sealed record TrayMenuSession(ContextMenu Menu, nint Handle, nint Overflow, uint OpenedTick);
    volatile TrayMenuSession? trayMenu;
    ShellChanges? shellChanges;
    readonly List<FileSystemWatcher> watchers = new();
    readonly List<nint> winEventHooks = new();
    Native.EventProc? winEventProc;

    readonly DispatcherTimer syncDebounce = new() { Interval = TimeSpan.FromMilliseconds(220) };
    readonly DispatcherTimer safetySync = new() { Interval = TimeSpan.FromSeconds(12) };
    readonly DispatcherTimer iconReconcileTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    readonly DispatcherTimer displayDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    readonly DispatcherTimer backdropRefresh = new() { Interval = TimeSpan.FromMilliseconds(140) };
    readonly DispatcherTimer shellCaptureTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    readonly DispatcherTimer deferredFocusCheck = new();

    readonly Dictionary<(string Path, int Pixels), IconEntry> iconCache = new();
    readonly Dictionary<string, int> iconRetries = new(StringComparer.OrdinalIgnoreCase);
    readonly Thread iconThread;
    Dispatcher? iconDispatcher;
    readonly ManualResetEventSlim iconReady = new();

    readonly HashSet<nint> ownedContextWindows = new();
    readonly HashSet<nint> trackedContextWindows = new();
    internal IReadOnlyCollection<nint> TrackedContextWindows => trackedContextWindows;
    Window? settingsWindow;
    Window? updateWindow;

    ShortcutBinding? toggleShortcut;
    ShortcutBinding? pinShortcut;
    bool shortcutRecording;

    int drawerInteractionDepth;
    long drawerInteractionRevision;
    long stateRevision; // Monotonically increments on every open/close/toggle decision to drop stale focus checks
    long deferredFocusSnapshotRev;
    long deferredFocusSnapshotInteract;
    long lastTaskbarAutoFocusCloseTick;
    long lastTaskbarAutoFocusInputTick;
    long internalDropUntil;
    long wpfMenuEpoch;
    bool targetOpen;
    bool desktopDirty;
    bool backdropNeedsRenew;
    bool settingsDisplayCheckQueued;
    bool displayChangedSinceLastOpen, powerResumedSinceLastOpen, sessionUnlockedSinceLastOpen;
    bool isFirstOpenSinceStart = true;
    int fullscreenObserved;
    bool fullscreenExitPending;
    int animationRefreshHz = 60;
    bool disposed;
    int shellCaptureTicks;
    HashSet<string> cutPaths = new(StringComparer.OrdinalIgnoreCase);

    // Animation boost state
    bool boostActive;
    GCLatencyMode prevGcLatency;
    ProcessPriorityClass prevProcPriority;
    bool hasVirtualDisplayCached;

    // Update state
    internal sealed record UpdateStatus(string? Version, string? Notes, bool IsRevision, DateTime? Checked, ReleaseUpdates.Manifest? Manifest);
    internal UpdateStatus Updates { get; private set; } = new(null, null, false, null, null);
    internal string? UpdateProgress { get; private set; }
    internal string? UpdateProblem { get; private set; }
    internal bool CanInstallUpdate => Updates.Manifest != null && IsInstalledDeployment();
    internal event Action? UpdateStatusChanged;

    internal bool DrawerInteractionActive => drawerInteractionDepth > 0;
    internal bool InternalDropProtected => Environment.TickCount64 < internalDropUntil;
    internal bool AutoHideBlocked => DrawerPinned || InternalDragging || ExternalFileDragActive || MenuOpen || Busy || DrawerInteractionActive || InternalDropProtected || ownedContextWindows.Count > 0 || trackedContextWindows.Count > 0;

    internal bool HasToggleShortcut => toggleShortcut != null;
    internal bool HasPinShortcut => pinShortcut != null;
    internal string ToggleShortcutDisplay => toggleShortcut?.Display ?? "未设置";
    internal string PinShortcutDisplay => pinShortcut?.Display ?? "未设置";

    internal Controller(Application app, string? configRoot = null, bool enableTrayAndHooks = true,
        string? testTaskbarAppId = null,
        Func<string, (Native.Rect WorkArea, double Scale, int Width, int Height, int RefreshHz)>? testDisplayProvider = null)
    {
        this.app = app;
        this.testDisplayProvider = testDisplayProvider;
        Store = new Store(configRoot);
        Theme.Apply(Store.Data.Appearance);
        toggleShortcut = ShortcutBinding.Create(Store.Data.ToggleShortcutKeys);
        pinShortcut = ShortcutBinding.Create(Store.Data.PinShortcutKeys);
        Tiles = new TileFactory(this);

        // Start dedicated low-priority STA icon extraction thread
        iconThread = new Thread(() =>
        {
            iconDispatcher = Dispatcher.CurrentDispatcher;
            iconReady.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "MacDrawer icons" };
        iconThread.SetApartmentState(ApartmentState.STA);
        iconThread.Start();
        iconReady.Wait(2000);

        // Hidden message host HWND for TaskbarCreated, Display/DPI/DWM, and SHChangeNotify.
        // WS_EX_TOOLWINDOW guarantees Explorer never registers it as a taskbar window.
        var hostParams = new HwndSourceParameters("MacDrawerMessageHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0x00000080 // WS_EX_TOOLWINDOW
        };
        messageHost = new HwndSource(hostParams);
        messageHost.AddHook(WndProc);

        var desktopTask = Task.Run(() =>
        {
            var items = Desktop.Enumerate(Store.IsFirstRun, out var positions);
            return (items, positions);
        });

        (WorkArea, Scale, screenWidthPx, screenHeightPx, animationRefreshHz) = ReadDisplay();
        hasVirtualDisplayCached = Native.HasVirtualDisplayAdapter();
        Layout = BuildLayout();

        var (initialItems, initialPositions) = desktopTask.GetAwaiter().GetResult();
        if (Store.IsFirstRun)
            Store.Initialize(initialItems, initialPositions, Layout.Columns, Layout.VisibleRows);
        else if (Store.Sync(initialItems, Desktop.ReadableFolders))
            SafeSave();

        drawerMotion = new GenieMotionController(app.Dispatcher, OnGenieOpenLanded, OnGenieOpenOverlayHidden,
            OnGenieCloseCompleted, SuppressGenieWindows, CompleteDrawerMotion, ClearPendingOpenHandoff, BeginDiagnosticCycle,
            OnGenieOpenPreStage);
        modalGate = new ModalInputGate(
            dismiss: capturedRev => app.Dispatcher.BeginInvoke(() =>
            {
                if (capturedRev == stateRevision && targetOpen) CloseDrawer(force: false, trigger: "outside-click");
            }),
            deactivate: capturedRev => app.Dispatcher.BeginInvoke(() =>
            {
                if (capturedRev == stateRevision) RequestDrawerFocusCheck();
            }));

        tray = new Forms.NotifyIcon
        {
            Icon = AppBrand.Tray(),
            Text = "MacDrawer 桌面抽屉",
            Visible = enableTrayAndHooks
        };
        if (enableTrayAndHooks)
        {
            tray.MouseClick += (_, e) => HandleTrayClick(e.Button);
        }

        syncDebounce.Tick += (_, _) => { syncDebounce.Stop(); SyncDesktopNow(); };
        safetySync.Tick += (_, _) => { if (!DrawerAnimating && !InternalDragging && !MenuOpen) SyncDesktopNow(); };
        iconReconcileTimer.Tick += (_, _) => ReconcileIcons();
        displayDebounce.Tick += (_, _) => { displayDebounce.Stop(); RefreshDisplay(); };
        backdropRefresh.Tick += (_, _) =>
        {
            backdropRefresh.Stop();
            if (Drawer is { IsVisible: true } d)
            {
                if (DrawerAnimating) return;
                d.RefreshBackdrop(renewSource: backdropNeedsRenew);
                backdropNeedsRenew = false;
            }
        };
        shellCaptureTimer.Tick += (_, _) => TryCaptureShellDialogs();
        deferredFocusCheck.Tick += (_, _) =>
        {
            deferredFocusCheck.Stop();
            EvaluateDrawerFocusCheck(deferredFocusSnapshotRev, deferredFocusSnapshotInteract);
        };

        if (enableTrayAndHooks)
        {
            StartWatchers();
            RegisterShellChanges();
            hook = new PointerHook(FilterPointer, toggleShortcut, pinShortcut, CanConsumeShortcut, OnShortcutPressed, anchorLocator.NotifyPointerMove);
            InstallWinEventHooks();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            safetySync.Start();
            iconReconcileTimer.Start();

            // Pre-warm DrawerWindow and taskbar anchor cache in idle so first open is instant with zero cold jank.
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (disposed) return;
                EnsureDrawer().WarmStartup();
                anchorLocator.RefreshAsync();
            });

            if (Store.Data.AutoCheckUpdates)
                _ = Task.Delay(TimeSpan.FromSeconds(18)).ContinueWith(_ => app.Dispatcher.BeginInvoke(() => _ = CheckUpdates(false)));
        }
    }

    Layout BuildLayout()
    {
        double w = (WorkArea.Right - WorkArea.Left) / Scale;
        double h = (WorkArea.Bottom - WorkArea.Top) / Scale;
        double iconDip = DesktopView.IconSizeAvailable ? DesktopView.IconSizeDip : 48;
        return new Layout(w, h, Store.Data.DrawerRows, Store.Data.DrawerColumns, iconDip, Store.Data.DrawerIconSizeDip,
            screenWidthPx / Scale, screenHeightPx / Scale);
    }

    (Native.Rect WorkArea, double Scale, int Width, int Height, int RefreshHz) ReadDisplay()
    {
        if (testDisplayProvider != null) return testDisplayProvider(Store.Data.Monitor);
        var screens = Forms.Screen.AllScreens;
        Forms.Screen chosen = screens.FirstOrDefault(s => string.Equals(s.DeviceName, Store.Data.Monitor, StringComparison.OrdinalIgnoreCase))
            ?? Forms.Screen.PrimaryScreen
            ?? screens[0];
        var wa = Native.MonitorArea(chosen, work: true);
        var bounds = Native.MonitorArea(chosen, work: false);
        var workArea = new Native.Rect { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
        uint dpi = ShellIdentity.GetDpiForMonitorPoint(new Native.Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2));
        return (workArea, dpi > 0 ? dpi / 96.0 : 1.0, bounds.Width, bounds.Height,
            Native.GetDisplayRefreshRate(chosen.DeviceName));
    }

    internal Native.Rect DrawerRect()
    {
        int w = (int)Math.Round((Layout.DrawerWidth + 2 * SoftContour.Pad) * Scale);
        int h = (int)Math.Round((Layout.DrawerHeight + 2 * SoftContour.Pad) * Scale);
        int inset = (int)Math.Round(SoftContour.Pad * Scale);
        int gap = (int)Math.Round(Layout.DrawerBottomGap * Scale);
        int x = WorkArea.Left + ((WorkArea.Right - WorkArea.Left) - w) / 2;
        int y = WorkArea.Bottom - gap - h + inset;
        return new Native.Rect { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    internal void Position()
    {
        if (Drawer == null) return;
        Drawer.ApplyLayout();
        var rect = DrawerRect();
        Drawer.Place(rect.Left, rect.Top);
        Drawer.InvalidateWindowRectCache();
        UpdateModalRegions();
    }

    internal DrawerWindow EnsureDrawer()
    {
        if (Drawer != null) return Drawer;
        Drawer = new DrawerWindow(this);
        Drawer.Prepare();
        var rect = DrawerRect();
        Drawer.Left = rect.Left / Scale;
        Drawer.Top = rect.Top / Scale;
        return Drawer;
    }

    // ---------------------------------------------------------------- IPC & Toggle State Machine
    internal void HandleIpcCommand(string command)
    {
        Native.TraceCursor($"HandleIpcCommand cmd={command}");
        if (hook != null && command is (SingleInstanceIpc.CmdToggle or SingleInstanceIpc.CmdTaskbarToggle or SingleInstanceIpc.CmdOpen or SingleInstanceIpc.CmdSettings))
            Native.SuppressAppStartingOnly(1600, "ipc-" + command);
        long taskbarInputTick = modalGate.LastTaskbarInputTick;
        app.Dispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            switch (command)
            {
                case SingleInstanceIpc.CmdToggle:
                    HandleTaskbarToggle(fromTaskbar: true, trigger: "ipc", shellInputTick: taskbarInputTick);
                    break;
                case SingleInstanceIpc.CmdTaskbarToggle:
                    HandleTaskbarToggle(fromTaskbar: true, shellInputTick: taskbarInputTick);
                    break;
                case SingleInstanceIpc.CmdOpen:
                    OpenDrawer(trigger: "ipc");
                    break;
                case SingleInstanceIpc.CmdSettings:
                    Settings();
                    break;
            }
        });
    }

    internal void HandleTaskbarToggle(bool fromTaskbar = false, string trigger = "taskbar", long shellInputTick = 0)
    {
        if (disposed) return;
        if (fromTaskbar && trayMenu is { } session) CloseTrayMenu(session);
        if (DrawerPinned && !DrawerAnimating)
        {
            if (targetOpen && Drawer is { IsVisible: true } d && !DrawerClosing)
            {
                if (fromTaskbar || IsDrawerCoveredByOtherWindow())
                    d.BringToFront();
                return;
            }
            OpenDrawer(fromTaskbar: fromTaskbar, trigger: trigger);
            return;
        }

        // A delayed shell launch can follow the auto-hide caused by that same press.
        // A later press must still reverse the closing animation.
        if (!targetOpen && shellInputTick != 0 && shellInputTick == lastTaskbarAutoFocusInputTick &&
            lastTaskbarAutoFocusCloseTick > 0 && Environment.TickCount64 - lastTaskbarAutoFocusCloseTick <= 360)
        {
            lastTaskbarAutoFocusCloseTick = 0;
            return;
        }
        lastTaskbarAutoFocusCloseTick = 0;
        ToggleDrawer(fromTaskbar: fromTaskbar, trigger: trigger);
    }

    internal bool IsDrawerCoveredByOtherWindow()
    {
        if (Drawer == null || !Drawer.IsVisible) return false;
        nint drawerHwnd = Drawer.Handle;
        if (drawerHwnd == 0) return false;
        nint backdropHwnd = Drawer.HostGlassBackdropHandle;

        for (nint h = Native.GetWindow(drawerHwnd, 3 /* GW_HWNDPREV */); h != 0; h = Native.GetWindow(h, 3))
        {
            if (h == drawerHwnd || h == backdropHwnd) continue;
            if (!Native.IsWindowVisible(h)) continue;
            if (Native.DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) continue;
            long ex = Native.GetWindowLongPtr(h, -20).ToInt64();
            if ((ex & 0x8) != 0) continue; // Ignore topmost overlays (taskbar, system flyouts)
            if (ShellIdentity.IsTaskbarOrShellChrome(h)) continue;
            if (!Native.GetWindowRect(h, out var rect) || rect.Right - rect.Left < 8 || rect.Bottom - rect.Top < 8) continue;
            string cls = Native.Class(h);
            if (cls is "Progman" or "WorkerW") continue;
            return true;
        }
        return false;
    }

    internal void ToggleDrawer(bool fromTaskbar = false, string? trigger = null)
    {
        if (targetOpen) CloseDrawer(force: true, fromTaskbar: fromTaskbar, trigger: trigger);
        else OpenDrawer(fromTaskbar: fromTaskbar, trigger: trigger);
    }

    AnimationCycle BeginDiagnosticCycle(bool open, string trigger, bool extendedHold)
    {
        long lastCycleEndTicks = AnimationDiagnostics.LastCycleEndTicks;
        bool opening = open && trigger != "settle";
        if (opening) TrackForegroundFullscreen();
        var record = new AnimationCycleRecord
        {
            Direction = open ? "open" : "close",
            Trigger = trigger,
            IsFirstOpenSinceStart = opening && isFirstOpenSinceStart,
            IdleSecondsSinceLastCycle = lastCycleEndTicks == 0 ? 0 : Stopwatch.GetElapsedTime(lastCycleEndTicks).TotalSeconds,
            PendingBackdropRenew = backdropNeedsRenew,
            DisplayChangedSinceLastOpen = opening && displayChangedSinceLastOpen,
            PowerResumedSinceLastOpen = opening && powerResumedSinceLastOpen,
            SessionUnlockedSinceLastOpen = opening && sessionUnlockedSinceLastOpen,
            FullscreenExitSuspected = opening && fullscreenExitPending,
            ExtendedOpenHold = extendedHold,
            IsRemoteSession = Native.IsRemoteSession,
            HasVirtualDisplay = hasVirtualDisplayCached,
            MonitorRefreshHz = animationRefreshHz,
            DrawerHwnd = Drawer?.Handle ?? 0,
            BackdropHwnd = Drawer?.HostGlassBackdropHandle ?? 0
        };
        if (opening)
        {
            isFirstOpenSinceStart = false;
            displayChangedSinceLastOpen = powerResumedSinceLastOpen = sessionUnlockedSinceLastOpen = false;
            fullscreenExitPending = false;
        }
        return AnimationDiagnostics.BeginCycle(record);
    }

    internal Native.Rect DrawerBodyRect(Native.Rect windowRect)
    {
        int pad = (int)Math.Round(SoftContour.Pad * Scale);
        return new Native.Rect
        {
            Left = windowRect.Left + pad,
            Top = windowRect.Top + pad,
            Right = windowRect.Right - pad,
            Bottom = windowRect.Bottom - pad
        };
    }

    internal void OpenDrawer(bool fromTaskbar = false, string? trigger = null)
    {
        if (disposed) return;
        ++stateRevision;
        deferredFocusCheck.Stop();
        lastTaskbarAutoFocusCloseTick = 0;
        bool alreadyOpen = targetOpen;
        targetOpen = true;
        DrawerClosing = false;

        var d = EnsureDrawer();
        d.ApplyTopmost(!DrawerPinned);
        d.PrepareForOpen(loadMissingSynchronously: true);
        var rect = DrawerRect();
        var bodyRect = DrawerBodyRect(rect);

        bool instant = Store.Data.ReducedMotion || !Anim.Allowed;
        if (alreadyOpen && d.IsVisible && !drawerMotion.IsAnimating && Native.GetCloakState(d.Handle) == 0)
        {
            d.Place(rect.Left, rect.Top);
            d.BringToFront();
            d.FocusGrid();
            UpdateModalRegions(opening: false);
            return;
        }

        var iconRect = anchorLocator.ResolveAnchor(bodyRect, WorkArea, Scale, fromTaskbar);
        if (!instant) BeginAnimationBoost();
        UpdateModalRegions(opening: !instant);
        drawerMotion.StartOpen(
            GenieRf.FromRect(bodyRect),
            iconRect,
            visual =>
            {
                drawerMotion.TestCheckpoint?.Invoke("snapshot-started");
                var snapshot = CaptureDrawerOpenSnapshot(d, bodyRect, visual);
                drawerMotion.TestCheckpoint?.Invoke("snapshot-captured");
                return snapshot;
            },
            instant,
            extendedHold: NeedsExtendedOpenHold(drawerHasRendered, backdropNeedsRenew || displayDebounce.IsEnabled ||
                displayChangedSinceLastOpen, sessionUnlockedSinceLastOpen || powerResumedSinceLastOpen,
                AnimationDiagnostics.IsCurrentlyLongIdle, fullscreenExitPending),
            trigger: trigger ?? (fromTaskbar ? "taskbar" : "api"));
    }

    internal void CloseDrawer(bool force, bool fromTaskbar = false, string? trigger = null)
    {
        if (disposed || Drawer == null) { targetOpen = false; return; }
        if (!force && AutoHideBlocked) return;
        if (!targetOpen && !Drawer.IsVisible && !drawerMotion.IsAnimating) return;

        ++stateRevision;
        deferredFocusCheck.Stop();
        if (force) lastTaskbarAutoFocusCloseTick = 0;
        targetOpen = false;
        DrawerClosing = true;
        modalGate.Current = null;

        PointerSort.CancelActive();
        Drawer.CloseFolderImmediate();
        Drawer.FinishScrollForClose();
        bool instant = Store.Data.ReducedMotion || !Anim.Allowed || (!Drawer.IsVisible && !drawerMotion.IsAnimating);
        var bodyRect = Drawer.IsVisible ? Drawer.BodyBounds : DrawerBodyRect(DrawerRect());
        var iconRect = anchorLocator.ResolveAnchor(bodyRect, WorkArea, Scale, fromTaskbar);

        if (!instant) BeginAnimationBoost();
        drawerMotion.StartClose(
            GenieRf.FromRect(bodyRect),
            iconRect,
            () => CaptureDrawerCloseSnapshot(Drawer, bodyRect),
            instant,
            Drawer.Handle,
            Drawer.HostGlassBackdropHandle,
            trigger ?? (fromTaskbar ? "taskbar" : force ? "api" : "auto-hide"));
    }

    internal void SettleDrawerMotion(bool waitForRenderer = true)
    {
        if (!drawerMotion.IsAnimating) return;
        drawerMotion.SettleNow(targetOpen, waitForRenderer);
    }

    GenieSnapshot? CaptureDrawerOpenSnapshot(DrawerWindow d, Native.Rect bodyRect, bool diagnosticBackground = false)
    {
        if (d.Surface == null) return null;
        float radiusPx = (float)(d.MaterialRadius * Scale);
        return GenieSnapshot.CaptureForOpen(d.Surface, bodyRect, Scale, radiusPx, Theme.Dark, diagnosticBackground);
    }

    GenieSnapshot? CaptureDrawerCloseSnapshot(DrawerWindow d, Native.Rect bodyRect)
    {
        float radiusPx = (float)(d.MaterialRadius * Scale);
        var live = GenieSnapshot.CaptureLiveScreen(bodyRect, radiusPx, Scale);
        if (live != null) return live;
        return CaptureDrawerOpenSnapshot(d, bodyRect);
    }

    internal static bool NeedsExtendedOpenHold(bool hasRendered, bool backdropOrDisplayChanged, bool sessionChanged,
        bool longIdle, bool fullscreenExit = false) =>
        !hasRendered || backdropOrDisplayChanged || sessionChanged || longIdle || fullscreenExit;

    sealed class OpenHandoffStage
    {
        internal GenieMotionController.Handoff Handoff;
        internal nint DrawerHwnd;
        internal bool Positioned;
        internal bool PositionedNotified;
        internal bool BackdropDone;
        internal bool BackdropNotified;
        internal bool SurfaceReady;
        internal bool Landed;
        internal bool Reported;
        internal Action? ReportBackdrop;
    }

    EventHandler? pendingOpenRenderHandler;
    Action? cancelPendingOpenRender;
    OpenHandoffStage? openHandoffStage;
    bool drawerHasRendered;
    WeakReference<CompositionTarget>? lastDrawerRenderTarget;

    void ClearPendingOpenHandoff()
    {
        if (pendingOpenRenderHandler is { } handler)
        {
            CompositionTarget.Rendering -= handler;
            pendingOpenRenderHandler = null;
        }
        var cancel = cancelPendingOpenRender;
        cancelPendingOpenRender = null;
        cancel?.Invoke();
        openHandoffStage = null;
    }

    Task<bool> WaitForNextWpfRenderTickAsync(GenieMotionController.Handoff handoff, DrawerWindow drawer,
        TimeSpan? previousRenderTime, int timeoutMs = 45)
    {
        if (!IsCurrentOpenHandoff(handoff, drawer)) return Task.FromResult(false);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = new DispatcherTimer(DispatcherPriority.Loaded, app.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(timeoutMs)
        };

        void Finish(bool ok)
        {
            if (pendingOpenRenderHandler != null)
            {
                CompositionTarget.Rendering -= pendingOpenRenderHandler;
                pendingOpenRenderHandler = null;
            }
            timeout.Stop();
            cancelPendingOpenRender = null;
            completion.TrySetResult(ok);
        }

        void OnRendered(object? sender, EventArgs args)
        {
            if (pendingOpenRenderHandler != OnRendered) return;
            if (!IsCurrentOpenHandoff(handoff, drawer)) Finish(false);
            else if (args is RenderingEventArgs rendering && rendering.RenderingTime != previousRenderTime)
                Finish(true);
        }

        void OnTimeout(object? sender, EventArgs args)
        {
            if (pendingOpenRenderHandler == OnRendered) Finish(IsCurrentOpenHandoff(handoff, drawer));
        }

        drawer.EnsureSurfaceRenderedForHandoff();
        cancelPendingOpenRender = () =>
        {
            timeout.Stop();
            timeout.Tick -= OnTimeout;
            completion.TrySetResult(false);
        };
        pendingOpenRenderHandler = OnRendered;
        CompositionTarget.Rendering += OnRendered;
        timeout.Tick += OnTimeout;
        timeout.Start();
        return completion.Task;
    }

    Task<bool> WaitForDrawerDwmSurfaceAsync(OpenHandoffStage stage, DrawerWindow drawer)
    {
        if (!IsCurrentOpenHandoff(stage.Handoff, drawer)) return Task.FromResult(false);
        long waitStart = Stopwatch.GetTimestamp();
        if (drawer.IsDwmSurfacePresented())
        {
            stage.Handoff.Cycle.Record.WpfSurfaceWaitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            stage.Handoff.Cycle.Record.WpfSurfaceReadyAtSwap = true;
            return Task.FromResult(true);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll = new DispatcherTimer(DispatcherPriority.Loaded, app.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(12)
        };
        int attempts = 0;

        void Finish(bool ready)
        {
            poll.Stop();
            cancelPendingOpenRender = null;
            stage.Handoff.Cycle.Record.WpfSurfaceWaitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            if (ready) stage.Handoff.Cycle.Record.WpfSurfaceReadyAtSwap = true;
            completion.TrySetResult(ready);
        }

        void OnTick(object? sender, EventArgs args)
        {
            if (!IsCurrentOpenHandoff(stage.Handoff, drawer)) { Finish(false); return; }
            if (drawer.IsDwmSurfacePresented()) { Finish(true); return; }
            if (++attempts % 3 == 0) drawer.InvalidateVisual();
        }

        cancelPendingOpenRender = () =>
        {
            poll.Stop();
            poll.Tick -= OnTick;
            stage.Handoff.Cycle.Record.WpfSurfaceWaitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            completion.TrySetResult(false);
        };
        poll.Tick += OnTick;
        poll.Start();
        return completion.Task;
    }

    nint PositionDrawerForOpenHandoff(GenieMotionController.Handoff handoff, DrawerWindow drawer)
    {
        var rect = DrawerRect();
        drawer.ResetMotionVisual();
        nint drawerHwnd = drawer.ShowBeneathOverlay(handoff.Overlay, rect.Left, rect.Top);
        if (PresentationSource.FromVisual(drawer)?.CompositionTarget is { } target &&
            (lastDrawerRenderTarget == null || !lastDrawerRenderTarget.TryGetTarget(out var previous) ||
                !ReferenceEquals(previous, target)))
        {
            handoff.Cycle.Record.WpfRenderTargetRebuilt = true;
            lastDrawerRenderTarget = new(target);
        }
        drawer.InvalidateWindowRectCache();
        return drawerHwnd;
    }

    bool NotifyDrawerPositioned(OpenHandoffStage stage, DrawerWindow drawer)
    {
        if (stage.PositionedNotified) return IsCurrentOpenHandoff(stage.Handoff, drawer);
        stage.PositionedNotified = true;
        stage.Handoff.Cycle.Phase("drawer-positioned", stage.Handoff.Overlay, stage.DrawerHwnd, drawer.HostGlassBackdropHandle);
        if (!IsCurrentOpenHandoff(stage.Handoff, drawer)) return false;
        TraceGenieHandoff(stage.Handoff, "open-drawer-positioned", drawer);
        drawerMotion.TestCheckpoint?.Invoke("drawer-positioned");
        return IsCurrentOpenHandoff(stage.Handoff, drawer);
    }

    bool NotifyBackdropCommitted(OpenHandoffStage stage, DrawerWindow drawer)
    {
        if (stage.BackdropNotified) return IsCurrentOpenHandoff(stage.Handoff, drawer);
        stage.BackdropNotified = true;
        stage.Handoff.Cycle.Phase("backdrop-committed", stage.Handoff.Overlay, stage.DrawerHwnd, drawer.HostGlassBackdropHandle);
        drawerMotion.TestCheckpoint?.Invoke("backdrop-committed");
        return IsCurrentOpenHandoff(stage.Handoff, drawer);
    }

    void TryCompleteOpenStage(OpenHandoffStage stage, DrawerWindow drawer)
    {
        if (!ReferenceEquals(openHandoffStage, stage) || !stage.Landed || !stage.BackdropDone || !stage.SurfaceReady || stage.Reported) return;
        if (!IsCurrentOpenHandoff(stage.Handoff, drawer)) return;
        if (!NotifyDrawerPositioned(stage, drawer)) return;
        if (!NotifyBackdropCommitted(stage, drawer)) return;
        if (!drawer.IsDwmSurfacePresented())
        {
            stage.SurfaceReady = false;
            _ = FinishSurfaceGateAsync(stage, drawer);
            return;
        }
        stage.Handoff.Cycle.Record.WpfSurfaceReadyAtSwap = true;
        stage.Reported = true;
        stage.ReportBackdrop?.Invoke();
        TraceGenieHandoff(stage.Handoff, "open-backdrop-committed", drawer);
    }

    async Task FinishSurfaceGateAsync(OpenHandoffStage stage, DrawerWindow drawer)
    {
        if (!await WaitForDrawerDwmSurfaceAsync(stage, drawer)) return;
        if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(stage.Handoff, drawer)) return;
        stage.SurfaceReady = true;
        TryCompleteOpenStage(stage, drawer);
    }

    void OnGenieOpenPreStage(GenieMotionController.Handoff handoff)
    {
        if (disposed || Drawer is not { } drawer || handoff.Overlay == 0 || !IsCurrentOpenHandoff(handoff, drawer)) return;
        if (openHandoffStage is { } existing && existing.Handoff.Session == handoff.Session && existing.Handoff.Revision == handoff.Revision)
            return;
        ClearPendingOpenHandoff();
        var stage = new OpenHandoffStage { Handoff = handoff };
        openHandoffStage = stage;
        handoff.Cycle.Record.PreStagedDuringGenie = true;
        _ = RunOpenHandoffStagingAsync(stage, drawer);
    }

    void OnGenieOpenLanded(GenieMotionController.Handoff handoff, Action reportBackdrop)
    {
        if (disposed || Drawer is not { } drawer || !drawerMotion.IsTransitionCurrent(handoff, open: true) ||
            (handoff.Overlay != 0 && !IsCurrentOpenHandoff(handoff, drawer))) return;
        try
        {
            handoff.Cycle.Phase("open-landed", handoff.Overlay, drawer.Handle, drawer.HostGlassBackdropHandle);
            if (handoff.Overlay == 0)
            {
                ClearPendingOpenHandoff();
                nint immediateHwnd = PositionDrawerForOpenHandoff(handoff, drawer);
                handoff.Cycle.Phase("drawer-positioned", 0, immediateHwnd, drawer.HostGlassBackdropHandle);
                return;
            }

            if (openHandoffStage is { } existing && existing.Handoff.Session == handoff.Session && existing.Handoff.Revision == handoff.Revision)
            {
                existing.Handoff = handoff;
                existing.Landed = true;
                existing.ReportBackdrop = reportBackdrop;
                if (existing.Positioned && !NotifyDrawerPositioned(existing, drawer)) return;
                if (existing.BackdropDone && !NotifyBackdropCommitted(existing, drawer)) return;
                TryCompleteOpenStage(existing, drawer);
                return;
            }

            ClearPendingOpenHandoff();
            var stage = new OpenHandoffStage { Handoff = handoff, Landed = true, ReportBackdrop = reportBackdrop };
            openHandoffStage = stage;
            _ = RunOpenHandoffStagingAsync(stage, drawer);
        }
        catch (Exception e)
        {
            ClearPendingOpenHandoff();
            handoff.Cycle.Flag("render_failure");
            Program.Log(e);
        }
    }

    async Task RunOpenHandoffStagingAsync(OpenHandoffStage stage, DrawerWindow drawer)
    {
        var handoff = stage.Handoff;
        try
        {
            stage.DrawerHwnd = PositionDrawerForOpenHandoff(handoff, drawer);
            stage.Positioned = true;
            if (stage.Landed && !NotifyDrawerPositioned(stage, drawer)) return;
            if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(handoff, drawer)) return;

            bool waitForExtraRender = !drawerHasRendered || handoff.Cycle.Record.ExtendedOpenHold ||
                handoff.Cycle.Record.IsLongIdle || handoff.Cycle.Record.FullscreenExitSuspected;

            // Wait for a genuine WPF UI render commit tick (EnsureSurfaceRenderedForHandoff no longer uses RDW_UPDATENOW).
            if (!await WaitForNextWpfRenderTickAsync(handoff, drawer, previousRenderTime: null, timeoutMs: 45)) return;
            if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(handoff, drawer)) return;

            drawerHasRendered = true;
            bool renewRequested = backdropNeedsRenew;
            if (renewRequested) handoff.Cycle.Phase("backdrop-renew");
            bool renewed = await drawer.PrepareBackdropForOpenAsync(renewRequested,
                () => ReferenceEquals(openHandoffStage, stage) && IsCurrentOpenHandoff(handoff, drawer));
            if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(handoff, drawer)) return;
            if (renewed) backdropNeedsRenew = false;
            if (renewRequested && Native.HostMaterial && Native.TransparencyAllowed && !renewed)
                handoff.Cycle.Flag("backdrop_commit_failed");

            stage.BackdropDone = true;
            if (stage.Landed && !NotifyBackdropCommitted(stage, drawer)) return;

            if (renewRequested || waitForExtraRender)
            {
                if (!await WaitForNextWpfRenderTickAsync(handoff, drawer, previousRenderTime: null, timeoutMs: 45)) return;
                if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(handoff, drawer)) return;
            }
            else
            {
                drawer.EnsureSurfaceRenderedForHandoff();
            }

            // Hard readiness gate: do not release the Genie overlay until wpfgfx has actually presented
            // non-empty DrawerWindow pixels into DWM's redirection surface.
            if (!await WaitForDrawerDwmSurfaceAsync(stage, drawer)) return;
            if (!ReferenceEquals(openHandoffStage, stage) || !IsCurrentOpenHandoff(handoff, drawer)) return;

            stage.SurfaceReady = true;
            TryCompleteOpenStage(stage, drawer);
        }
        catch (Exception e)
        {
            if (ReferenceEquals(openHandoffStage, stage)) ClearPendingOpenHandoff();
            if (IsCurrentOpenHandoff(handoff, drawer)) handoff.Cycle.Flag("backdrop_commit_failed");
            Program.Log(e);
        }
    }

    bool IsCurrentOpenHandoff(GenieMotionController.Handoff handoff, DrawerWindow drawer) =>
        !disposed && targetOpen && ReferenceEquals(Drawer, drawer) && drawerMotion.IsOpenHandoffCurrent(handoff);

    void OnGenieOpenOverlayHidden(GenieMotionController.Handoff handoff, bool timedOut, Action cloakOverlay, Action? notifySwapped)
    {
        if (disposed || Drawer is not { } drawer || !drawerMotion.IsTransitionCurrent(handoff, open: true))
        {
            cloakOverlay();
            notifySwapped?.Invoke();
            return;
        }
        bool stageVerifiedReady = openHandoffStage is { SurfaceReady: true } s &&
            s.Handoff.Session == handoff.Session && s.Handoff.Revision == handoff.Revision;
        ClearPendingOpenHandoff();
        if (!drawer.IsVisible)
        {
            var rect = DrawerRect();
            drawer.ShowBeneathOverlay(0, rect.Left, rect.Top);
            drawer.EnsureSurfaceRenderedForHandoff();
            drawer.InvalidateWindowRectCache();
        }
        if (handoff.Overlay != 0 && (timedOut || !stageVerifiedReady))
        {
            bool presented = drawer.IsDwmSurfacePresented();
            handoff.Cycle.Record.WpfSurfaceReadyAtSwap = presented;
            if (!presented) handoff.Cycle.Flag("wpf_surface_not_ready");
        }
        drawer.RevealAfterGenie(cloakOverlay);
        notifySwapped?.Invoke();
        handoff.Cycle.Phase("handoff-swap", handoff.Overlay, drawer.Handle, drawer.HostGlassBackdropHandle);
        drawer.BringToFront();
        drawer.FocusGrid();
        handoff.Cycle.Phase("overlay-hidden", handoff.Overlay, drawer.Handle, drawer.HostGlassBackdropHandle);
        TraceGenieHandoff(handoff, timedOut ? "open-handoff-timeout" : "open-overlay-hidden", drawer);
    }

    void SuppressGenieWindows(bool opening)
    {
        if (disposed || Drawer is not { } drawer) return;
        drawer.SuppressForGenie();
        if (opening) return;
        drawer.DismissTileTip();
        if (drawer.IsMouseCaptureWithin) Mouse.Capture(null);
    }

    void OnGenieCloseCompleted(GenieMotionController.Handoff handoff)
    {
        if (disposed || Drawer is not { } drawer || !drawerMotion.IsTransitionCurrent(handoff, open: false)) return;
        drawer.CloseFolderImmediate();
        drawer.HideAfterGenie();
        handoff.Cycle.Phase("overlay-hidden", handoff.Overlay, drawer.Handle, drawer.HostGlassBackdropHandle);
        TraceGenieHandoff(handoff, "close-drawer-hidden", drawer);
    }

    static void TraceGenieHandoff(GenieMotionController.Handoff handoff, string name, DrawerWindow drawer)
    {
        if (GenieMotionController.DiagnosticsEnabled)
            GenieMotionController.TraceHandoff(handoff, name, drawer.Handle, drawer.HostGlassBackdropHandle);
    }

    void CompleteDrawerMotion(GenieMotionController.Handoff handoff, bool opened)
    {
        EndAnimationBoost();
        if (Drawer == null) return;
        if (opened)
        {
            DrawerClosing = false;
            if (backdropNeedsRenew)
            {
                if (handoff.Overlay != 0) handoff.Cycle.Flag("post_handoff_backdrop_renew");
                handoff.Cycle.Phase("backdrop-renew");
                backdropNeedsRenew = false;
                Drawer.RefreshBackdrop(renewSource: true);
            }
            UpdateModalRegions(opening: false);
            ResumeDeferredDesktopSync();
        }
        else
        {
            Drawer.CloseFolderImmediate();
            Drawer.ResetSelection();
            DrawerClosing = false;
            modalGate.FinishDismissal();
            ResumeDeferredDesktopSync();
        }
    }

    internal void TogglePin()
    {
        DrawerPinned = !DrawerPinned;
        Drawer?.ApplyTopmost(!DrawerPinned);
        Drawer?.UpdatePinVisual();
        Drawer?.ApplySelectionVisuals();
        UpdateModalRegions();
    }

    // ---------------------------------------------------------------- Shortcuts
    internal void SetShortcutRecording(bool recording)
    {
        shortcutRecording = recording;
        hook?.SetShortcutsSuspended(recording);
    }

    internal bool SetToggleShortcut(ShortcutBinding? binding, out string? error)
    {
        error = null;
        if (binding != null && binding.ConflictsWith(pinShortcut))
        {
            error = "与固定抽屉快捷键冲突";
            return false;
        }
        var previous = Store.Data.ToggleShortcutKeys;
        Store.Data.ToggleShortcutKeys = binding?.ToArray();
        try
        {
            Store.SaveSettings();
            toggleShortcut = binding;
            hook?.SetBindings(toggleShortcut, pinShortcut);
            return true;
        }
        catch (Exception ex)
        {
            Store.Data.ToggleShortcutKeys = previous;
            DiagnosticsLog.Error(ex, "shortcut.toggle");
            error = "保存失败";
            return false;
        }
    }

    internal bool SetPinShortcut(ShortcutBinding? binding, out string? error)
    {
        error = null;
        if (binding != null && binding.ConflictsWith(toggleShortcut))
        {
            error = "与弹出抽屉快捷键冲突";
            return false;
        }
        var previous = Store.Data.PinShortcutKeys;
        Store.Data.PinShortcutKeys = binding?.ToArray();
        try
        {
            Store.SaveSettings();
            pinShortcut = binding;
            hook?.SetBindings(toggleShortcut, pinShortcut);
            return true;
        }
        catch (Exception ex)
        {
            Store.Data.PinShortcutKeys = previous;
            DiagnosticsLog.Error(ex, "shortcut.pin");
            error = "保存失败";
            return false;
        }
    }

    bool CanConsumeShortcut(ShortcutBinding binding)
    {
        nint foreground = Native.GetForegroundWindow();
        if (foreground != 0 && ShellIdentity.IsFullscreenOnForegroundMonitor(foreground, Environment.ProcessId))
        {
            Interlocked.Exchange(ref fullscreenObserved, 1);
            return false;
        }
        if (!binding.IsSingle) return true;

        // The UI publishes drawer focus as an immutable snapshot for the hook thread.
        if (modalGate.Current is { TextInput: true } regions &&
            (regions.DrawerWindow == foreground || (foreground != 0 && Native.IsImeClass(Native.Class(foreground)))))
            return false;
        return foreground == 0 || !Native.ForegroundTextEditing(foreground);
    }

    internal void OnShortcutPressed(ShortcutAction action, long version)
    {
        app.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || shortcutRecording) return;
            if (hook != null && version != hook.CurrentBindingVersion) return;
            if (action == ShortcutAction.ToggleDrawer)
                ToggleDrawer(trigger: "hotkey");
            else if (action == ShortcutAction.TogglePin)
            {
                TogglePin();
                if (DrawerPinned && !targetOpen) OpenDrawer(trigger: "hotkey");
            }
        });
    }

    // ---------------------------------------------------------------- Focus & Associated Windows
    Native.Point lastTaskbarAnchorDownPt;
    bool lastTaskbarAnchorDown;
    bool ownsTaskbarLeftPress;

    internal bool FilterPointer(Native.Point pt, uint msg, uint data)
    {
        bool shellInput = Native.TaskbarInputAt(pt, out bool onTaskbar);
        return FilterPointer(pt, msg, data, shellInput, onTaskbar);
    }

    internal bool FilterPointer(Native.Point pt, uint msg, uint data, bool shellInput, bool onTaskbar)
    {
        if (msg == 0x0201) ownsTaskbarLeftPress = false;
        if (msg == 0x0202 && ownsTaskbarLeftPress)
        {
            ownsTaskbarLeftPress = false;
            lastTaskbarAnchorDown = false;
            if (onTaskbar && anchorLocator.IsPointOnCachedButton(pt) &&
                Math.Abs(pt.X - lastTaskbarAnchorDownPt.X) <= 10 && Math.Abs(pt.Y - lastTaskbarAnchorDownPt.Y) <= 10)
            {
                app.Dispatcher.BeginInvoke(() => HandleTaskbarToggle(fromTaskbar: true));
            }
            return true;
        }

        if (msg is 0x0201 /* WM_LBUTTONDOWN */ or 0x0202 /* WM_LBUTTONUP */)
        {
            if (shellInput)
            {
                bool nearAnchor = anchorLocator.IsPointNearCachedAnchor(pt, 14f);
                Native.TraceCursor($"FilterPointer msg=0x{msg:X} pt=({pt.X},{pt.Y}) onTaskbar=True nearAnchor={nearAnchor} cached={anchorLocator.CachedAnchorSummary}");
                if (msg == 0x0201)
                {
                    lastTaskbarAnchorDown = nearAnchor;
                    lastTaskbarAnchorDownPt = pt;

                    // Explorer can still be processing the previous launch. Route a
                    // verified button click during motion here and consume both events
                    // so neither another launch nor a taskbar activation repeats it.
                    if (onTaskbar && DrawerAnimating && anchorLocator.IsPointOnCachedButton(pt) &&
                        !Native.KeyHeld(0x10) && !Native.KeyHeld(0x11) && !Native.KeyHeld(0x12))
                    {
                        ownsTaskbarLeftPress = true;
                        modalGate.PassThroughButtonDown(msg, data);
                        return true;
                    }
                    if (nearAnchor)
                        Native.SuppressAppStartingOnly(1600, "hook-ldown");
                    else
                        anchorLocator.RefreshIfStale(1000);
                }
                else
                {
                    if (nearAnchor)
                        Native.SuppressAppStartingOnly(1600, "hook-lup");
                    // If user dragged the pinned icon to reorder it on the taskbar, refresh UIA anchor cache immediately.
                    if (lastTaskbarAnchorDown && (Math.Abs(pt.X - lastTaskbarAnchorDownPt.X) > 10 || Math.Abs(pt.Y - lastTaskbarAnchorDownPt.Y) > 10))
                        anchorLocator.Invalidate();
                    lastTaskbarAnchorDown = false;
                }
            }
            else if (msg == 0x0202)
            {
                lastTaskbarAnchorDown = false;
            }
        }

        var session = trayMenu;
        if (session == null || msg is not (0x0201 or 0x0204 or 0x0207 or 0x020B))
            return modalGate.Filter(pt, msg, data, shellInput);

        modalGate.PassThroughButtonDown(msg, data);
        if (shellInput) modalGate.RecordTaskbarInput(Environment.TickCount64);
        if (!Native.GetWindowRect(session.Handle, out var bounds) || !bounds.Contains(pt))
        {
            var dispatcher = app.Dispatcher;
            if (dispatcher.CheckAccess())
                CloseTrayMenu(session);
            else
            {
                // Release the popup's capture before Windows routes this click. If the UI
                // is busy, leave the close queued and let the hook return promptly.
                var dismissal = dispatcher.InvokeAsync(() => CloseTrayMenu(session), DispatcherPriority.Send);
                dismissal.Wait(TimeSpan.FromMilliseconds(75));
            }
        }

        return false;
    }

    internal void UpdateModalRegions(bool? opening = null)
    {
        bool openingNow = opening ?? (drawerMotion.IsAnimating && drawerMotion.IsOpening);
        if (Drawer == null || DrawerClosing || !targetOpen || (!Drawer.IsVisible && !openingNow))
        {
            modalGate.Current = null;
            return;
        }
        var assoc = ownedContextWindows.Concat(trackedContextWindows).Where(h => h != 0).ToArray();
        modalGate.Current = new ModalInputGate.Regions(
            Drawer: openingNow ? DrawerBodyRect(DrawerRect()) : Drawer.BodyBounds,
            Suspended: AutoHideBlocked,
            DrawerWindow: Drawer.Handle,
            TextInput: Drawer.TextInputActive,
            Opening: openingNow,
            SettingsWindow: 0,
            AssociatedWindows: assoc,
            ShellCapturePending: shellCaptureTimer.IsEnabled,
            Revision: stateRevision);
    }

    internal void RequestDrawerFocusCheck()
    {
        if (Drawer == null || !Drawer.IsVisible || DrawerClosing || DrawerAnimating || AutoHideBlocked) return;
        long snapshotRev = stateRevision;
        long snapshotInteract = drawerInteractionRevision;

        long sinceTaskbar = Environment.TickCount64 - modalGate.LastTaskbarInputTick;
        if (modalGate.LastTaskbarInputTick > 0 && sinceTaskbar >= 0 && sinceTaskbar < 280)
        {
            deferredFocusSnapshotRev = snapshotRev;
            deferredFocusSnapshotInteract = snapshotInteract;
            deferredFocusCheck.Interval = TimeSpan.FromMilliseconds(Math.Max(40, 290 - sinceTaskbar));
            deferredFocusCheck.Stop();
            deferredFocusCheck.Start();
            return;
        }

        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => EvaluateDrawerFocusCheck(snapshotRev, snapshotInteract));
    }

    void EvaluateDrawerFocusCheck(long snapshotRev, long snapshotInteract)
    {
        if (disposed || snapshotRev != stateRevision || snapshotInteract != drawerInteractionRevision) return;
        if (Drawer == null || !Drawer.IsVisible || DrawerClosing || DrawerAnimating || AutoHideBlocked) return;
        var fg = Native.GetForegroundWindow();
        if (fg == 0 || fg == Drawer.Handle) return;
        if (ShellIdentity.IsTaskbarOrShellChrome(fg)) return;
        if (IsDrawerAssociatedWindow(fg)) return;
        if (Drawer.TextInputActive && Native.IsImeClass(Native.Class(fg))) return;

        long now = Environment.TickCount64;
        long inputTick = modalGate.LastTaskbarInputTick;
        long sinceTaskbar = now - inputTick;
        if (inputTick > 0 && sinceTaskbar >= 0 && sinceTaskbar <= 700)
        {
            lastTaskbarAutoFocusCloseTick = now;
            lastTaskbarAutoFocusInputTick = inputTick;
        }

        CloseDrawer(force: false);
    }

    bool IsDrawerAssociatedWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (Drawer != null && ModalInputGate.InWindow(hwnd, Drawer.Handle)) return true;
        foreach (var h in ownedContextWindows) if (ModalInputGate.InWindow(hwnd, h)) return true;
        foreach (var h in trackedContextWindows) if (ModalInputGate.InWindow(hwnd, h)) return true;
        if (PointerSort.Active?.GhostHandle is nint gh && gh != 0 && ModalInputGate.InWindow(hwnd, gh)) return true;
        var root = Native.GetAncestor(hwnd, 2);
        if (root == 0) root = hwnd;
        if (shellCaptureTimer.IsEnabled && Native.IsShellDialogClass(root)) return true;
        return false;
    }

    internal IDisposable HoldDrawerInteraction()
    {
        drawerInteractionDepth++;
        drawerInteractionRevision++;
        UpdateModalRegions();
        return new ActionDisposable(() =>
        {
            drawerInteractionDepth = Math.Max(0, drawerInteractionDepth - 1);
            drawerInteractionRevision++;
            UpdateModalRegions();
        });
    }

    internal void BeginInternalDropProtection() { internalDropUntil = Environment.TickCount64 + 1200; UpdateModalRegions(); }
    internal void EndInternalDropProtection(bool keepBrief) { internalDropUntil = keepBrief ? Environment.TickCount64 + 600 : 0; UpdateModalRegions(); }
    internal void SetExternalFileDrag(bool active) { ExternalFileDragActive = active; UpdateModalRegions(); }

    internal void NotifyWpfMenuOpened(ContextMenu menu)
    {
        wpfMenuEpoch++;
        MenuOpen = true;
        UpdateModalRegions();
    }

    internal void NotifyWpfMenuClosed(ContextMenu menu)
    {
        long epoch = wpfMenuEpoch;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (epoch == wpfMenuEpoch)
            {
                MenuOpen = false;
                UpdateModalRegions();
                Native.RestoreSystemCursors();
            }
        });
    }

    internal void TrackOwnedWindow(Window w)
    {
        void Register()
        {
            var h = new WindowInteropHelper(w).Handle;
            if (h != 0) { ownedContextWindows.Add(h); UpdateModalRegions(); }
        }
        w.SourceInitialized += (_, _) => Register();
        w.Closed += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            ownedContextWindows.Remove(h);
            UpdateModalRegions();
        };
    }

    void BeginShellWindowCapture()
    {
        shellCaptureTicks = 0;
        shellCaptureTimer.Start();
        UpdateModalRegions();
    }

    void TryCaptureShellDialogs()
    {
        shellCaptureTicks++;
        var fg = Native.GetForegroundWindow();
        if (fg != 0 && Native.IsShellDialogClass(fg))
        {
            if (trackedContextWindows.Add(fg))
            {
                // Elevate shell dialog above topmost drawer so Properties / OpenWith aren't hidden behind it.
                Native.SetWindowPos(fg, -1, 0, 0, 0, 0, 0x0013);
                UpdateModalRegions();
            }
        }
        int removed = trackedContextWindows.RemoveWhere(h => !Native.IsWindow(h) || !Native.IsWindowVisible(h));
        if (removed > 0) UpdateModalRegions();
        if (shellCaptureTicks > 18 && trackedContextWindows.Count == 0)
        {
            shellCaptureTimer.Stop();
            UpdateModalRegions();
        }
    }

    // ---------------------------------------------------------------- Desktop Sync & Icons
    void StartWatchers()
    {
        StopWatchers();
        foreach (var folder in Desktop.Folders())
        {
            try
            {
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Attributes
                };
                FileSystemEventHandler onChange = (_, e) => app.Dispatcher.BeginInvoke(() =>
                {
                    if (!string.IsNullOrEmpty(e.FullPath)) InvalidateIconPath(e.FullPath);
                    ScheduleSync();
                });
                RenamedEventHandler onRename = (_, e) => app.Dispatcher.BeginInvoke(() =>
                {
                    if (!string.IsNullOrEmpty(e.OldFullPath) && !string.IsNullOrEmpty(e.FullPath))
                    {
                        InvalidateIconPath(e.OldFullPath);
                        InvalidateIconPath(e.FullPath);
                        if (Store.Repoint(e.OldFullPath, e.FullPath, maintainDesktopBoundary: true))
                            Changed();
                    }
                    ScheduleSync();
                });
                w.Created += onChange; w.Deleted += onChange; w.Changed += onChange; w.Renamed += onRename;
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception ex) { DiagnosticsLog.Error(ex, "watcher.start"); }
        }
    }

    void StopWatchers()
    {
        foreach (var w in watchers) { try { w.Dispose(); } catch { } }
        watchers.Clear();
    }

    void RegisterShellChanges()
    {
        try
        {
            shellChanges?.Dispose();
            shellChanges = new ShellChanges(messageHost.Handle, (events, paths) =>
            {
                foreach (var p in paths) InvalidateIconPath(p);
                ScheduleSync();
            });
        }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "shellchanges.register"); }
    }

    internal void ScheduleSync()
    {
        if (disposed) return;
        if (DrawerAnimating || InternalDragging || Drawer?.Scroller.IsScrolling == true)
        {
            desktopDirty = true;
            return;
        }
        syncDebounce.Stop();
        syncDebounce.Start();
    }

    internal void ResumeDeferredDesktopSync()
    {
        if (!desktopDirty || DrawerAnimating || InternalDragging) return;
        desktopDirty = false;
        ScheduleSync();
    }

    internal void RefreshDesktop() { iconCache.Clear(); SyncDesktopNow(); }

    internal void SyncDesktopNow()
    {
        if (disposed) return;
        desktopDirty = false;
        var items = Desktop.Enumerate();
        if (Store.Sync(items, Desktop.ReadableFolders)) Changed();
    }

    int IconPixels(double dip)
    {
        int raw = (int)Math.Ceiling(dip * Math.Max(1, Scale) * 2.0);
        if (raw <= 64) return 64;
        if (raw <= 128) return 128;
        return 256;
    }

    internal IconEntry Icon(string path, double dip)
    {
        int px = IconPixels(dip);
        var key = (path, px);
        if (iconCache.TryGetValue(key, out var slot)) return slot;
        if (iconCache.Count > 2048) iconCache.Clear();
        slot = new IconEntry { Loading = true };
        IconEntry? bestSeed = null;
        int bestPx = 0;
        foreach (var kv in iconCache)
        {
            if (string.Equals(kv.Key.Path, path, StringComparison.OrdinalIgnoreCase) && !kv.Value.Missing && kv.Key.Pixels > bestPx)
            {
                bestSeed = kv.Value;
                bestPx = kv.Key.Pixels;
            }
        }
        if (bestSeed != null) slot.SeedFrom(bestSeed);
        iconCache[key] = slot;
        QueueIconLoad(path, px, slot);
        return slot;
    }

    internal void EnsureIconLoadedNow(string path, double dip)
    {
        int px = IconPixels(dip);
        var slot = Icon(path, dip);
        if (!slot.Missing) return;
        try
        {
            var stamp = IconResources.Stamp(path);
            var measured = Icons.Measure(Native.Icon(path, px));
            if (!measured.Missing) slot.Update(measured, stamp);
        }
        catch { }
    }

    void QueueIconLoad(string path, int px, IconEntry slot)
    {
        int rev = ++slot.Revision;
        slot.Loading = true;
        iconDispatcher?.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (disposed) return;
            try
            {
                var stamp = IconResources.Stamp(path);
                var measured = Icons.Measure(Native.Icon(path, px));
                slot.StagePending(measured, stamp, rev);
                app.Dispatcher.BeginInvoke(() =>
                {
                    if (slot.ApplyPending())
                    {
                        iconRetries.Remove(path);
                    }
                    else
                    {
                        slot.Loading = false;
                        int count = iconRetries.GetValueOrDefault(path) + 1;
                        if (count <= 3)
                        {
                            iconRetries[path] = count;
                            _ = Task.Delay(count * 500).ContinueWith(_ => app.Dispatcher.BeginInvoke(() =>
                            {
                                if (!disposed && slot.Missing) QueueIconLoad(path, px, slot);
                            }));
                        }
                    }
                });
            }
            catch { app.Dispatcher.BeginInvoke(() => slot.Loading = false); }
        });
    }

    void InvalidateIconPath(string path)
    {
        foreach (var k in iconCache.Keys.Where(k => string.Equals(k.Path, path, StringComparison.OrdinalIgnoreCase)).ToArray())
            iconCache.Remove(k);
    }

    void ReconcileIcons()
    {
        if (disposed || Drawer == null || !Drawer.IsVisible) return;
        foreach (var kv in iconCache)
            if (kv.Value.Missing && !kv.Value.Loading) QueueIconLoad(kv.Key.Path, kv.Key.Pixels, kv.Value);
    }

    // ---------------------------------------------------------------- System Events & Recovery
    nint WndProc(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if ((uint)msg == ShellIdentity.TaskbarCreatedMessage)
        {
            RegisterShellChanges();
            StartWatchers();
            anchorLocator.Invalidate();
            RequestDisplayRefresh("explorer-restart");
            ScheduleSync();
            return 0;
        }
        if (msg is 0x02E0 or 0x007E || (msg == 0x001A && wp is (0x002F or 0x0014)))
        {
            RequestDisplayRefresh("wm-display");
            return 0;
        }
        if (msg == 0x001A)
        {
            if (!settingsDisplayCheckQueued && !displayDebounce.IsEnabled)
            {
                settingsDisplayCheckQueued = true;
                app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    settingsDisplayCheckQueued = false;
                    if (!displayDebounce.IsEnabled) RefreshDisplay(force: false);
                });
            }
            return 0;
        }
        if (msg == 0x031E)
        {
            displayChangedSinceLastOpen = true;
            hasVirtualDisplayCached = Native.HasVirtualDisplayAdapter();
            ScheduleBackdropRefresh(renew: true);
            return 0;
        }
        return 0;
    }

    void InstallWinEventHooks()
    {
        winEventProc = OnWinEvent;
        const uint desktopSwitch = 0x0020; // EVENT_SYSTEM_DESKTOPSWITCH
        foreach (uint ev in new uint[] { 0x0003, 0x0016, 0x0017, desktopSwitch })
        {
            // Tray dismissal also needs foreground transitions to windows in this process.
            var h = Native.SetWinEventHook(ev, ev, 0, winEventProc, 0, 0, ev is 0x0003 or desktopSwitch ? 0u : 0x0002u);
            if (h != 0) winEventHooks.Add(h);
        }
        TrackForegroundFullscreen();
    }

    internal void EnsurePinnedDrawerSurvivesShowDesktop(bool scheduleFollowUp = true)
    {
        if (disposed || !DrawerPinned || !targetOpen || DrawerClosing) return;
        var d = Drawer;
        if (d == null || !d.IsVisible || d.Handle == 0) return;

        bool minimized = d.WindowState == WindowState.Minimized || Native.IsIconic(d.Handle);
        nint desktopHost = Native.FindDesktopHostWindow();
        bool coveredByDesktop = desktopHost != 0 && Native.IsWindowAbove(desktopHost, d.Handle);
        if (minimized || coveredByDesktop)
        {
            d.EnsureAboveDesktopWithoutActivating();
            ScheduleBackdropRefresh(renew: false);
        }
        if (scheduleFollowUp)
        {
            _ = Task.Delay(90).ContinueWith(_ => app.Dispatcher.BeginInvoke(() =>
                EnsurePinnedDrawerSurvivesShowDesktop(scheduleFollowUp: false)));
        }
    }

    void OnWinEvent(nint hookHandle, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (disposed) return;
        var session = trayMenu;
        if (ev == 0x0003)
        {
            TrackForegroundFullscreen();
            if (session != null && unchecked((int)(time - session.OpenedTick)) >= 0)
                app.Dispatcher.BeginInvoke(DispatcherPriority.Send,
                    () => CheckTrayMenuForeground(session, Native.GetForegroundWindow()));

            Native.GetWindowThreadProcessId(hwnd, out uint process);
            if (process == Environment.ProcessId) return;
            app.Dispatcher.BeginInvoke(() =>
            {
                if (Drawer is { IsVisible: true })
                {
                    if (DrawerPinned)
                        EnsurePinnedDrawerSurvivesShowDesktop();
                    ScheduleBackdropRefresh(renew: false);
                    RequestDrawerFocusCheck();
                }
            });
        }
        else if (ev == 0x0020) hook?.OnDesktopSwitch();
        else if (ev is 0x0016 or 0x0017)
        {
            if (!DrawerPinned || !targetOpen) return;
            app.Dispatcher.BeginInvoke(() => EnsurePinnedDrawerSurvivesShowDesktop());
        }
    }

    void TrackForegroundFullscreen()
    {
        bool fullscreen = ShellIdentity.IsFullscreenOnForegroundMonitor(Native.GetForegroundWindow(), Environment.ProcessId);
        if (Interlocked.Exchange(ref fullscreenObserved, fullscreen ? 1 : 0) == 0 || fullscreen) return;
        fullscreenExitPending = true;
        hook?.RefreshKeyboardHookIfStale(1000);
    }

    void ScheduleBackdropRefresh(bool renew)
    {
        backdropNeedsRenew |= renew;
        backdropRefresh.Stop();
        backdropRefresh.Start();
    }

    internal void RequestDisplayRefresh(string reason)
    {
        if (reason is "display-changed" or "wm-display" or "drawer-dpi") displayChangedSinceLastOpen = true;
        Program.Errors.DisplayTransition();
        displayDebounce.Stop();
        displayDebounce.Start();
    }

    void RefreshDisplay(bool force = true)
    {
        if (disposed) return;
        double oldScale = Scale;
        var display = ReadDisplay();
        var area = display.WorkArea;
        bool changed = area.Left != WorkArea.Left || area.Top != WorkArea.Top ||
            area.Right != WorkArea.Right || area.Bottom != WorkArea.Bottom ||
            display.Scale != Scale || display.Width != screenWidthPx || display.Height != screenHeightPx ||
            display.RefreshHz != animationRefreshHz;
        if (!force && !changed) return;
        if (!force) Program.Errors.DisplayTransition();
        SettleDrawerMotion();
        (WorkArea, Scale, screenWidthPx, screenHeightPx, animationRefreshHz) = display;
        hasVirtualDisplayCached = Native.HasVirtualDisplayAdapter();
        displayChangedSinceLastOpen |= changed;
        Layout = BuildLayout();
        if (Math.Abs(oldScale - Scale) > 0.01) iconCache.Clear();
        Drawer?.InvalidateDisplayLayout();
        Drawer?.ApplyLayout();
        Drawer?.Render();
        Position();
        anchorLocator.Invalidate();
        ScheduleBackdropRefresh(renew: true);
        DisplayLayoutChanged?.Invoke();
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e) => app.Dispatcher.BeginInvoke(() => RequestDisplayRefresh("display-changed"));
    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => app.Dispatcher.BeginInvoke(() =>
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Theme.Apply(Store.Data.Appearance);
            Drawer?.UpdatePinVisual();
            Drawer?.Render();
        }
    });
    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            SettleBeforeDesktopPause();
            return;
        }
        if (e.Mode != PowerModes.Resume) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            powerResumedSinceLastOpen = true;
            hook?.ReconcileHooks();
            anchorLocator.Invalidate();
            RefreshDisplay();
            SyncDesktopNow();
            ReconcileIcons();
        });
    }

    internal void HandleSessionSwitch(SessionSwitchReason reason)
    {
        if (reason == SessionSwitchReason.SessionLock) SettleBeforeDesktopPause();
        else if (reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect
            or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.ConsoleDisconnect)
        {
            app.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                if (disposed) return;
                sessionUnlockedSinceLastOpen = true;
                hook?.OnDesktopSwitch();
                anchorLocator.Invalidate();
                RefreshDisplay();
                ScheduleBackdropRefresh(renew: true);
            });
        }
    }

    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => HandleSessionSwitch(e.Reason);

    void SettleBeforeDesktopPause()
    {
        var dispatcher = app.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        dispatcher.Invoke(() =>
        {
            if (!disposed) SettleDrawerMotion(waitForRenderer: false);
        }, DispatcherPriority.Send);
    }

    // ---------------------------------------------------------------- File Operations & Menus
    internal void CommitSort(IReadOnlyList<string> scope, string sourceId, int index)
    {
        if (!Store.SortScope(scope, sourceId, index)) { Drawer?.Render(); return; }
        SafeSave();
        Drawer?.ApplyCustomOrder(sourceId);
    }

    internal string[] DragPaths(Entry primary)
    {
        if (Drawer != null && Drawer.IsSelected(primary) && Drawer.Selection.Count > 1)
            return Drawer.Selection.Where(e => !e.IsVirtual && !e.IsAppFolder).Select(e => e.Path).ToArray();
        return primary.IsVirtual || primary.IsAppFolder ? Array.Empty<string>() : new[] { primary.Path };
    }

    internal void FinishDrag() { SyncDesktopNow(); UpdateModalRegions(); }

    internal static string? ResolveDirectoryTarget(Entry e)
    {
        if (e.IsVirtual || e.IsAppFolder) return null;
        var t = e.Target;
        return Directory.Exists(t) ? t : null;
    }

    internal static DragDropEffects ImportEffect(DragDropKeyStates keys, DragDropEffects allowed)
    {
        bool ctrl = (keys & DragDropKeyStates.ControlKey) != 0;
        bool shift = (keys & DragDropKeyStates.ShiftKey) != 0;
        if (ctrl && (allowed & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        if (shift && (allowed & DragDropEffects.Move) != 0) return DragDropEffects.Move;
        if ((allowed & DragDropEffects.Move) != 0) return DragDropEffects.Move;
        if ((allowed & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        return DragDropEffects.None;
    }

    internal DragDropEffects CommitExternalFileDrop(IDataObject data, DragDropEffects effect)
        => CommitExternalFileDrop(data, effect, folderId: null);

    internal DragDropEffects CommitExternalFileDropToFolder(string folderId, IDataObject data, DragDropEffects effect)
        => Store.GetFolder(folderId) == null ? DragDropEffects.None : CommitExternalFileDrop(data, effect, folderId);

    static HashSet<string> ImportedDesktopPaths(string destination, IReadOnlyList<string> sources, HashSet<string> before)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var added = Directory.EnumerateFileSystemEntries(destination).Where(path => !before.Contains(path)).ToArray();
        var expected = sources.Select(path => Path.Combine(destination, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))).ToArray();
        var imported = added.Intersect(expected, comparer).ToHashSet(comparer);
        foreach (var path in expected.Where(before.Contains).Distinct(comparer))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var extension = Path.GetExtension(path);
            // Explorer can create a numbered or localized copy name when the original name is occupied.
            var candidates = added.Where(candidate => !imported.Contains(candidate) &&
                comparer.Equals(Path.GetExtension(candidate), extension) &&
                (Path.GetFileNameWithoutExtension(candidate).StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase) ||
                 Path.GetFileNameWithoutExtension(candidate).StartsWith(stem + " - ", StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            if (candidates.Length == 1) imported.Add(candidates[0]);
        }
        return imported;
    }

    DragDropEffects CommitExternalFileDrop(IDataObject data, DragDropEffects effect, string? folderId)
    {
        if (effect is not (DragDropEffects.Copy or DragDropEffects.Move) ||
            data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
            return DragDropEffects.None;
        var dest = OverrideDesktopFolder ?? Desktop.UserFolder;
        bool copy = effect == DragDropEffects.Copy;
        var wasBusy = Busy;
        BeginInternalDropProtection();
        Busy = true;
        try
        {
            var before = folderId == null ? null : Directory.EnumerateFileSystemEntries(dest).ToHashSet(StringComparer.OrdinalIgnoreCase);
            nint ownerHwnd = Drawer?.Handle ?? 0;
            bool completed = copy ? ShellOps.Copy(files, dest, ownerHwnd) : ShellOps.Move(files, dest, ownerHwnd);
            if (folderId == null)
            {
                SyncDesktopNow();
            }
            else
            {
                var importedPaths = ImportedDesktopPaths(dest, files, before!);
                desktopDirty = false;
                var changed = Store.Sync(Desktop.Enumerate(), Desktop.ReadableFolders);
                if (OverrideDesktopFolder != null)
                    foreach (var path in importedPaths)
                        changed |= Store.Add(path, source: "desktop");
                var ids = Store.Data.Entries.Where(e => e.Source == "desktop" && importedPaths.Contains(e.Path))
                    .Select(e => e.Id).ToArray();
                changed |= Store.AddToFolder(folderId, ids);
                if (changed) Changed();
            }
            return completed ? effect : DragDropEffects.None;
        }
        catch (Exception ex) { Notify("拖放失败：" + ex.Message); return DragDropEffects.None; }
        finally { EndInternalDropProtection(true); Busy = wasBusy; }
    }

    internal bool SaveDroppedBitmapToDesktop(IDataObject data)
    {
        try
        {
            if (data.GetData(DataFormats.Bitmap) is not System.Windows.Media.Imaging.BitmapSource bmp) return false;
            var dest = OverrideDesktopFolder ?? Desktop.UserFolder;
            var path = Path.Combine(dest, $"图片-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
            SyncDesktopNow();
            return true;
        }
        catch (Exception ex) { Notify("保存图片失败：" + ex.Message); return false; }
    }

    internal void DropEntriesToTarget(Entry target, IReadOnlyList<Entry> sources, bool copy)
    {
        if (target.IsAppFolder)
        {
            AddEntriesToFolder(target.Id, sources.Select(e => e.Id).ToArray());
            return;
        }
        var dir = ResolveDirectoryTarget(target);
        if (dir == null) return;
        var paths = sources.Where(e => !e.IsVirtual && (File.Exists(e.Path) || Directory.Exists(e.Path))).Select(e => e.Path).ToArray();
        if (paths.Length == 0) return;
        Busy = true;
        try
        {
            nint ownerHwnd = Drawer?.Handle ?? 0;
            if (copy) ShellOps.Copy(paths, dir, ownerHwnd);
            else ShellOps.Move(paths, dir, ownerHwnd);
            SyncDesktopNow();
        }
        catch (Exception ex) { Notify("移动文件失败：" + ex.Message); }
        finally { Busy = false; }
    }

    internal void OpenFolder(string folderId)
    {
        if (Store.GetFolder(folderId) != null) Drawer?.OpenFolder(folderId);
    }

    internal DrawerFolder? MergeEntriesToNewFolder(string draggedId, string targetId)
    {
        var folder = Store.CreateFolder(draggedId, targetId);
        if (folder != null) Changed();
        return folder;
    }

    internal void AddEntriesToFolder(string folderId, IReadOnlyList<string> entryIds, int? insertIndex = null)
    {
        if (Store.AddToFolder(folderId, entryIds, insertIndex)) Changed();
    }

    internal void MoveEntryOutOfFolder(string folderId, string entryId, int? rootInsertIndex = null)
    {
        if (Store.MoveOutOfFolder(folderId, entryId, rootInsertIndex)) Changed();
    }

    internal void MoveEntriesOutOfFolder(IReadOnlyList<Entry> entries)
    {
        var changed = false;
        foreach (var entry in entries.Reverse())
            if (entry.FolderId is { Length: > 0 } folderId)
                changed |= Store.MoveOutOfFolder(folderId, entry.Id);
        if (changed) Changed();
    }

    internal void ReorderFolderItem(string folderId, string entryId, int targetIndex)
    {
        if (Store.ReorderFolderItem(folderId, entryId, targetIndex)) Changed();
    }

    internal void RenameFolder(string folderId, string newName)
    {
        if (Store.RenameFolder(folderId, newName)) Changed();
    }

    internal void RenameFolderDialog(string folderId)
    {
        if (Store.GetFolder(folderId) is not { } folder) return;
        var name = Dialogs.RenameFolder(this, folder);
        if (name != null) RenameFolder(folderId, name);
    }

    internal void DissolveFolder(string folderId)
    {
        if (Store.DissolveFolder(folderId)) Changed();
    }

    internal void DeleteFolder(string folderId)
    {
        if (Store.GetFolder(folderId) == null) return;
        var items = Store.GetFolderItems(folderId);
        var mirrors = items.Where(e => e.Source == "desktop" && !e.IsVirtual &&
            (Desktop.IsDesktopPath(e.Path) || string.Equals(Path.GetDirectoryName(e.Path), OverrideDesktopFolder, StringComparison.OrdinalIgnoreCase)))
            .Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (mirrors.Length > 0) BeginShellWindowCapture();
        Safe(() =>
        {
            if (mirrors.Length > 0 && !ShellOps.Delete(mirrors, permanent: false, owner: Drawer?.Handle ?? 0))
            {
                SyncDesktopNow();
                return;
            }
            RemoveEntries(items);
        });
    }

    internal void Launch(Entry e)
    {
        if (e.IsAppFolder) { OpenFolder(e.Id); return; }
        try
        {
            Shell.Launch(e);
            if (!DrawerPinned) CloseDrawer(force: false);
        }
        catch (Exception ex) { Notify("无法打开：" + ex.Message); }
    }

    internal void OpenEntries(IReadOnlyList<Entry> entries)
    {
        if (entries.Count == 1 && entries[0].IsAppFolder) { OpenFolder(entries[0].Id); return; }
        var apps = entries.Where(e => !e.IsAppFolder).ToArray();
        if (apps.Length == 0) return;
        foreach (var e in apps)
            try { Shell.Launch(e); } catch (Exception ex) { Notify("无法打开：" + ex.Message); }
        if (!DrawerPinned) CloseDrawer(force: false);
    }

    internal void OpenWithEntry(Entry e)
    {
        BeginShellWindowCapture();
        Safe(() => ShellOps.OpenWith(e.Path));
    }

    internal void RevealEntry(Entry e)
    {
        Safe(() =>
        {
            if (e.IsVirtual) Shell.Launch(e);
            else Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{e.Path}\"") { UseShellExecute = true });
        });
        if (!DrawerPinned) CloseDrawer(force: false);
    }

    internal void ShowNativeMenu(IReadOnlyList<Entry> entries, Native.Point? pos = null)
    {
        entries = entries.Where(e => !e.IsAppFolder).ToArray();
        if (Drawer == null || entries.Count == 0) return;
        MenuOpen = true;
        Drawer.MenuTracking = true;
        UpdateModalRegions();
        try
        {
            BeginShellWindowCapture();
            var paths = entries.Select(e => e.Path).ToArray();
            var pt = pos ?? (Native.GetCursorPos(out var c) ? c : default);
            ShellMenu.Show(Drawer.Handle, paths, pt.X, pt.Y, single: entries.Count == 1, rename: entries.Count == 1 ? () => RenameEntry(entries[0]) : null);
        }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "shellmenu.show"); }
        finally
        {
            Drawer.MenuTracking = false;
            MenuOpen = false;
            UpdateModalRegions();
            Native.RestoreSystemCursors();
            SyncDesktopNow();
        }
    }

    internal void ShowDesktopBackground()
    {
        if (Drawer == null) return;
        MenuOpen = true;
        Drawer.MenuTracking = true;
        UpdateModalRegions();
        try
        {
            BeginShellWindowCapture();
            Native.GetCursorPos(out var pt);
            ShellMenu.ShowBackground(Drawer.Handle, pt.X, pt.Y, PasteToDesktop, CanPaste, RefreshDesktop);
        }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "shellmenu.bg"); }
        finally
        {
            Drawer.MenuTracking = false;
            MenuOpen = false;
            UpdateModalRegions();
            SyncDesktopNow();
        }
    }

    internal bool IsCut(Entry e) => !e.IsVirtual && cutPaths.Contains(e.Path);
    internal bool CanPaste => ShellOps.ReadFileClipboard().Paths.Length > 0;

    internal void CopyEntries(IReadOnlyList<Entry> entries, bool cut)
    {
        var paths = entries.Where(e => !e.IsVirtual && (File.Exists(e.Path) || Directory.Exists(e.Path))).Select(e => e.Path).ToArray();
        if (paths.Length == 0) return;
        Safe(() =>
        {
            ShellOps.SetFileClipboard(paths, cut);
            cutPaths = cut ? new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Drawer?.ApplySelectionVisuals();
        });
    }

    internal void PasteToDesktop()
    {
        Safe(() =>
        {
            var (paths, move) = ShellOps.ReadFileClipboard();
            if (paths.Length == 0) return;
            var dest = OverrideDesktopFolder ?? Desktop.UserFolder;
            nint ownerHwnd = Drawer?.Handle ?? 0;
            if (move) ShellOps.Move(paths, dest, ownerHwnd);
            else ShellOps.Copy(paths, dest, ownerHwnd);
            cutPaths.Clear();
            SyncDesktopNow();
        });
    }

    internal void CompressEntries(IReadOnlyList<Entry> entries)
    {
        var paths = entries.Select(e => e.Path).ToArray();
        Safe(() =>
        {
            if (ShellOps.Compress(paths, out _, out var err)) SyncDesktopNow();
            else if (!string.IsNullOrEmpty(err)) Notify(err);
        });
    }

    internal void ExtractEntry(Entry entry)
    {
        Safe(() =>
        {
            if (ShellOps.Extract(entry.Path, out _, out var err)) SyncDesktopNow();
            else if (!string.IsNullOrEmpty(err)) Notify(err);
        });
    }

    internal void RenameEntry(Entry entry)
    {
        if (entry.IsAppFolder) { RenameFolderDialog(entry.Id); return; }
        if (entry.IsAlias) { Dialogs.RenameLabel(this, entry); return; }
        var next = Dialogs.RenameFile(this, entry);
        if (next == null) return;
        Safe(() =>
        {
            if (ShellOps.Rename(entry.Path, next, Drawer?.Handle ?? 0))
            {
                var dir = Path.GetDirectoryName(entry.Path) ?? "";
                var newPath = Path.Combine(dir, next);
                InvalidateIconPath(entry.Path);
                Store.Repoint(entry.Path, newPath);
                Changed();
            }
        });
    }

    internal void DeleteEntries(IReadOnlyList<Entry> entries, bool permanent)
    {
        if (entries.Count == 1 && entries[0].IsAppFolder) { DeleteFolder(entries[0].Id); return; }
        var paths = entries.Where(e => !e.IsVirtual && !e.IsAppFolder && Desktop.IsDesktopPath(e.Path)).Select(e => e.Path).ToArray();
        if (paths.Length == 0) return;
        BeginShellWindowCapture();
        Safe(() =>
        {
            ShellOps.Delete(paths, permanent, Drawer?.Handle ?? 0);
            SyncDesktopNow();
        });
    }

    internal void ShowProperties(IReadOnlyList<Entry> entries)
    {
        var paths = entries.Where(e => !e.IsVirtual && !e.IsAppFolder).Select(e => e.Path).ToArray();
        if (paths.Length == 0) return;
        BeginShellWindowCapture();
        Safe(() => ShellOps.Properties(Drawer?.Handle ?? 0, paths));
    }

    internal void RemoveEntries(IReadOnlyList<Entry> entries)
    {
        foreach (var e in entries) Store.Data.Entries.Remove(e);
        Store.ReconcileFolders();
        Changed();
    }

    internal void PickFiles()
    {
        using var hold = HoldDrawerInteraction();
        var dlg = new OpenFileDialog { Title = "添加到 MacDrawer 抽屉", Multiselect = true, Filter = "所有文件|*.*" };
        if (dlg.ShowDialog(Drawer) == true)
        {
            foreach (var f in dlg.FileNames) Store.Add(f);
            Changed();
        }
    }

    internal void PickFolder()
    {
        using var hold = HoldDrawerInteraction();
        using var dlg = new Forms.FolderBrowserDialog { Description = "选择要添加到抽屉的文件夹" };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            Store.Add(dlg.SelectedPath);
            Changed();
        }
    }

    internal void Changed() { SafeSave(); Drawer?.Render(); Drawer?.RefreshOpenFolder(); }
    internal void Save() => SafeSave();

    void SafeSave()
    {
        try { Store.Save(); }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "store.save"); Notify("配置保存失败：" + ex.Message); }
    }

    internal bool SaveSetting<T>(Func<T> get, Action<T> set, T value)
    {
        var prev = get();
        set(value);
        try { Store.SaveSettings(); return true; }
        catch (Exception ex) { set(prev); DiagnosticsLog.Error(ex, "settings.save"); Notify("设置保存失败。"); return false; }
    }

    internal bool SetAppearance(string value)
    {
        if (!SaveSetting(() => Store.Data.Appearance, v => Store.Data.Appearance = v, value)) return false;
        Theme.Apply(value);
        Drawer?.UpdatePinVisual();
        Drawer?.Render();
        return true;
    }

    internal bool SetMonitorPreference(string monitor)
    {
        if (!SaveSetting(() => Store.Data.Monitor, v => Store.Data.Monitor = v, monitor)) return false;
        RefreshDisplay();
        return true;
    }

    internal bool SetLayoutPreference((int Rows, int Columns) layout)
    {
        int prevR = Store.Data.DrawerRows, prevC = Store.Data.DrawerColumns;
        Store.Data.DrawerRows = layout.Rows;
        Store.Data.DrawerColumns = layout.Columns;
        try
        {
            Store.SaveSettings();
            Layout = BuildLayout();
            Drawer?.InvalidateDisplayLayout();
            Drawer?.ApplyLayout();
            Drawer?.Render();
            Position();
            return true;
        }
        catch (Exception ex)
        {
            Store.Data.DrawerRows = prevR;
            Store.Data.DrawerColumns = prevC;
            DiagnosticsLog.Error(ex, "settings.layout");
            return false;
        }
    }

    internal bool SetIconSizeDip(int iconSizeDip, bool persist = true)
    {
        int normalized = Layout.NormalizeIconSizeDip(iconSizeDip);
        int prev = Store.Data.DrawerIconSizeDip;
        Store.Data.DrawerIconSizeDip = normalized;
        try
        {
            if (persist) Store.SaveSettings();
            Layout = BuildLayout();
            Drawer?.InvalidateDisplayLayout();
            Drawer?.ApplyLayout();
            Drawer?.Render();
            Position();
            return true;
        }
        catch (Exception ex)
        {
            Store.Data.DrawerIconSizeDip = prev;
            DiagnosticsLog.Error(ex, "settings.iconsize");
            return false;
        }
    }

    internal void SaveIconSizeDip()
    {
        try { Store.SaveSettings(); }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "settings.iconsize.save"); }
    }

    internal bool SetAutoUpdates(bool value) => SaveSetting(() => Store.Data.AutoCheckUpdates, v => Store.Data.AutoCheckUpdates = v, value);

    // ---------------------------------------------------------------- Tray, Settings, Startup, Updates
    ContextMenu BuildTrayMenu()
    {
        var menu = new ContextMenu();
        void Add(string label, Action act)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                if (trayMenu is { } session && session.Menu == menu) CloseTrayMenu(session);
                act();
            };
            menu.Items.Add(item);
        }
        Add("设置", Settings);
        Add("刷新", RefreshDesktop);
        Add("导出动画现场", () => ExportAnimationSnapshot("manual-tray"));
        void AddVisualMode(string label, VisualMonitorMode mode)
        {
            Add(label, () => AnimationDiagnostics.VisualMode =
                AnimationDiagnostics.VisualMode == mode ? VisualMonitorMode.Off : mode);
            var item = (MenuItem)menu.Items[menu.Items.Count - 1];
            bool forced = AnimationDiagnostics.VisualModeForced;
            item.IsChecked = forced ? mode == VisualMonitorMode.ManualContinuous : AnimationDiagnostics.VisualMode == mode;
            item.IsEnabled = !forced;
            if (forced) item.ToolTip = "由 MACDRAWER_VISUAL_DIAG=1 强制开启";
        }
        AddVisualMode("视觉像素诊断（12次）", VisualMonitorMode.ManualBurst);
        AddVisualMode("持续视觉监测", VisualMonitorMode.ManualContinuous);
        menu.Items.Add(new Separator());
        Add("退出", () => app.Shutdown());
        return menu;
    }

    internal void HandleTrayClick(Forms.MouseButtons button)
    {
        if (button == Forms.MouseButtons.Left)
        {
            app.Dispatcher.BeginInvoke(() =>
            {
                if (disposed) return;
                if (trayMenu is { } session) CloseTrayMenu(session);
                ToggleDrawer(trigger: "tray");
            });
        }
        else if (button == Forms.MouseButtons.Right)
            ShowTrayMenu(FindTrayOverflowWindow());
    }

    internal void ShowTrayMenu(nint overflow = 0)
    {
        if (disposed) return;
        if (trayMenu is { } previous) CloseTrayMenu(previous);

        nint foreground = Native.GetForegroundWindow();
        var menu = BuildTrayMenu();
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is not HwndSource source)
            {
                menu.IsOpen = false;
                return;
            }

            var session = new TrayMenuSession(menu, source.Handle, overflow, unchecked((uint)Environment.TickCount));
            trayMenu = session;
            Native.GetWindowThreadProcessId(foreground, out uint fgPid);
            if (fgPid != Environment.ProcessId)
                Native.SetForegroundWindow(session.Handle);

            app.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (trayMenu != session) return;
                nint active = Native.GetForegroundWindow();
                Native.GetWindowThreadProcessId(active, out uint activePid);
                if (activePid != Environment.ProcessId && (active == foreground || active == session.Overflow))
                    Native.SetForegroundWindow(session.Handle);
            });
        };
        menu.Closed += (_, _) =>
        {
            if (trayMenu is { } session && session.Menu == menu) ReleaseTrayMenu(session);
        };
        menu.IsOpen = true;
    }

    void CloseTrayMenu(TrayMenuSession session)
    {
        if (trayMenu != session) return;
        ReleaseTrayMenu(session);
        if (Mouse.Captured is Visual visual && PresentationSource.FromVisual(visual) is HwndSource source
            && source.Handle == session.Handle)
            Mouse.Capture(null);
        session.Menu.IsOpen = false;
    }

    void ReleaseTrayMenu(TrayMenuSession session)
    {
        if (trayMenu != session) return;
        trayMenu = null;
        Native.PostMessage(messageHost.Handle, 0 /* WM_NULL */, 0, 0);
    }

    void CheckTrayMenuForeground(TrayMenuSession session, nint foreground)
    {
        if (unchecked((uint)Environment.TickCount - session.OpenedTick) < 180) return;
        // Explorer can briefly report the originating flyout while activation hides it.
        if (foreground != 0 && foreground != session.Handle && foreground != messageHost.Handle
            && foreground != session.Overflow)
            CloseTrayMenu(session);
    }

    static nint FindTrayOverflowWindow()
    {
        nint overflow = TrayOverflowWindow(Native.GetForegroundWindow());
        if (overflow == 0 && Native.GetCursorPos(out var cursor))
            overflow = TrayOverflowWindow(Native.WindowFromPoint(cursor));
        return overflow;
    }

    static nint TrayOverflowWindow(nint window)
    {
        nint root = Native.GetAncestor(window, 2 /* GA_ROOT */);
        return Native.Class(root) is "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland" ? root : 0;
    }

    internal ContextMenu? ActiveTrayMenu => trayMenu?.Menu;
    internal void CheckTrayMenuForeground(nint foreground)
    {
        if (trayMenu is { } session) CheckTrayMenuForeground(session, foreground);
    }

    internal Window? SettingsWindow => settingsWindow;
    internal void SimulateTaskbarInputForTest() => modalGate.RecordTaskbarInput(Environment.TickCount64);

    internal void Settings()
    {
        if (disposed) return;
        if (!DrawerPinned && targetOpen) CloseDrawer(force: true);

        if (settingsWindow != null)
        {
            if (settingsWindow.WindowState == WindowState.Minimized)
                settingsWindow.WindowState = WindowState.Normal;
            if (!settingsWindow.IsVisible) settingsWindow.Show();
            if (settingsWindow is GlassWindow gw) gw.BringToFront();
            else
            {
                settingsWindow.Activate();
                Native.SetForegroundWindow(new WindowInteropHelper(settingsWindow).Handle);
            }
            return;
        }
        settingsWindow = Dialogs.Settings(this);
        settingsWindow.Closed += (_, _) => { settingsWindow = null; UpdateModalRegions(); };
        settingsWindow.Show();
        if (settingsWindow is GlassWindow created) created.BringToFront();
        else
        {
            settingsWindow.Activate();
            Native.SetForegroundWindow(new WindowInteropHelper(settingsWindow).Handle);
        }
        UpdateModalRegions();
    }

    internal void ExportAnimationSnapshot(string reason) => Safe(() =>
    {
        string path = AnimationDiagnostics.ExportSnapshotToDisk(reason);
        Notify("动画现场已保存：" + path, false);
    });

    internal void Notify(string message, bool isError = true)
    {
        if (Drawer is { IsVisible: true }) Drawer.ShowFileStatus(message);
        else if (tray.Visible) tray.ShowBalloonTip(2500, "MacDrawer", message, isError ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    internal void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { DiagnosticsLog.Error(ex, "action"); Notify(ex.Message); }
    }

    // --- Startup (Task Scheduler + Run key fallback, isolated under "MacDrawer") ---
    const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string StartupName = "MacDrawer";

    public static bool StartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            if (key?.GetValue(StartupName) is string v && !string.IsNullOrWhiteSpace(v)) return true;
        }
        catch { }
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{StartupName}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            p?.WaitForExit(1500);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    public static void SetStartup(bool enabled)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位程序路径。");
        if (!enabled)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                key?.DeleteValue(StartupName, throwOnMissingValue: false);
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{StartupName}\" /F")
                { UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                p?.WaitForExit(1500);
            }
            catch { }
            return;
        }
        using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
            key?.SetValue(StartupName, BuildStartupCommandLine(exe));
    }

    internal static string BuildStartupCommandLine(string exePath) => $"\"{exePath}\" --background";

    internal static bool TryNormalizeStartupEntryValue(string? currentValue, string exePath, out string normalizedValue)
    {
        normalizedValue = BuildStartupCommandLine(exePath);
        if (string.IsNullOrWhiteSpace(currentValue)) return false;
        return !string.Equals(currentValue.Trim(), normalizedValue, StringComparison.OrdinalIgnoreCase);
    }

    internal static void NormalizeStartupRunKey()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(StartupName) is not string existing) return;
            if (TryNormalizeStartupEntryValue(existing, exe, out string normalized))
                key.SetValue(StartupName, normalized);
        }
        catch { }
    }

    static bool IsInstalledDeployment()
    {
        var dir = AppContext.BaseDirectory;
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MacDrawer", "versions");
        return dir.StartsWith(expected, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task CheckUpdates(bool interactive, Window? anchor = null)
    {
        var updater = ReleaseUpdates.Configured;
        if (updater == null)
        {
            if (interactive)
            {
                UpdateProblem = "当前为本地开发/测试构建，未配置在线更新渠道。";
                UpdateStatusChanged?.Invoke();
            }
            return;
        }
        UpdateProgress = "正在检查更新…";
        UpdateProblem = null;
        UpdateStatusChanged?.Invoke();
        try
        {
            var manifest = await updater.Check(Version.Parse(ReleaseUpdates.CurrentVersion), CancellationToken.None);
            Updates = new UpdateStatus(manifest?.Version, manifest?.Notes, manifest?.IsRevision == true, DateTime.UtcNow, manifest);
            UpdateProgress = null;
            UpdateStatusChanged?.Invoke();
            if (interactive || manifest != null)
            {
                updateWindow?.Close();
                updateWindow = Dialogs.Update(this, anchor);
                updateWindow.Show();
            }
        }
        catch (Exception ex)
        {
            UpdateProgress = null;
            UpdateProblem = ex.Message;
            UpdateStatusChanged?.Invoke();
        }
    }

    internal async Task InstallUpdate()
    {
        var updater = ReleaseUpdates.Configured;
        var manifest = Updates.Manifest;
        if (updater == null || manifest == null) return;
        if (!CanInstallUpdate)
        {
            Process.Start(new ProcessStartInfo(updater.ReleasePage(manifest).AbsoluteUri) { UseShellExecute = true });
            return;
        }
        UpdateProgress = "正在下载并校验安装包…";
        UpdateProblem = null;
        UpdateStatusChanged?.Invoke();
        try
        {
            string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDrawer", "updates");
            string setup = await updater.Download(manifest, cache, CancellationToken.None);
            UpdateProgress = null;
            UpdateStatusChanged?.Invoke();
            Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
            app.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateProgress = null;
            UpdateProblem = "更新下载失败：" + ex.Message;
            UpdateStatusChanged?.Invoke();
        }
    }

    void BeginAnimationBoost()
    {
        if (boostActive) return;
        boostActive = true;
        ShellIdentity.timeBeginPeriod(1);
        prevGcLatency = GCSettings.LatencyMode;
        try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
        try { using var p = Process.GetCurrentProcess(); prevProcPriority = p.PriorityClass; p.PriorityClass = ProcessPriorityClass.High; } catch { }
    }

    void EndAnimationBoost()
    {
        if (!boostActive) return;
        boostActive = false;
        ShellIdentity.timeEndPeriod(1);
        try { GCSettings.LatencyMode = prevGcLatency; } catch { }
        try { using var p = Process.GetCurrentProcess(); p.PriorityClass = prevProcPriority; } catch { }
    }

    sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0) onDispose(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearPendingOpenHandoff();
        if (trayMenu is { } session) CloseTrayMenu(session);
        try { EndAnimationBoost(); } catch { }
        try { drawerMotion.Dispose(); } catch { }
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
        foreach (var h in winEventHooks) { try { Native.UnhookWinEvent(h); } catch { } }
        winEventHooks.Clear();
        try { StopWatchers(); } catch { }
        try { shellChanges?.Dispose(); } catch { }
        try { hook?.Dispose(); } catch { }
        syncDebounce.Stop(); safetySync.Stop(); iconReconcileTimer.Stop(); displayDebounce.Stop(); backdropRefresh.Stop(); shellCaptureTimer.Stop(); deferredFocusCheck.Stop();
        try { settingsWindow?.Close(); } catch { }
        try { updateWindow?.Close(); } catch { }
        try { Drawer?.Close(); } catch { }
        try { tray.Visible = false; tray.Dispose(); } catch { }
        try { messageHost.Dispose(); } catch { }
        try { iconDispatcher?.BeginInvokeShutdown(DispatcherPriority.Background); iconThread.Join(200); } catch { }
    }
}
