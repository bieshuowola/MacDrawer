using System.Runtime.InteropServices;

namespace MacDrawer;

// Dedicated STA hook thread. Tracks physical key down/up edges continuously (even during recording
// suspension) so held keys never misfire on resume, and attaches a monotonic binding version to
// every emitted shortcut event.
internal sealed class PointerHook : IDisposable
{
    readonly Native.MouseProc mouseProc;
    readonly Native.MouseProc keyProc;
    readonly Func<Native.Point, uint, uint, bool> filter;
    readonly Action<Native.Point>? onPointerMove;
    readonly Func<ShortcutBinding, bool> canConsumeShortcut;
    readonly Action<ShortcutAction, long> shortcutPressed;
    readonly ShortcutStateMachine keyState = new();
    static readonly Func<int, bool> IsKeyDown = vk => Native.GetAsyncKeyState(vk) < 0;

    Thread? thread;
    uint threadId;
    nint mouseHook;
    nint keyHook;
    sealed record ShortcutSettings(ShortcutBinding? Toggle, ShortcutBinding? Pin, bool Suspended, long Version);
    volatile ShortcutSettings shortcuts;
    long lastKeyboardEvent;
    volatile bool disposed;

    const uint MsgUpdateHooks = 0x8001;
    const uint MsgDesktopSwitch = 0x8002;
    const uint MsgReconcileHooks = 0x8003;
    const uint MsgRefreshKeyboardIfStale = 0x8004;
    const uint KeyboardWatchdogMs = 5000;

    internal long CurrentBindingVersion => shortcuts.Version;

    internal void SetShortcutsSuspended(bool suspended)
    {
        var current = shortcuts;
        if (current.Suspended != suspended)
            shortcuts = current with { Suspended = suspended, Version = current.Version + 1 };
    }

    internal void SetBindings(ShortcutBinding? toggle, ShortcutBinding? pin)
    {
        var current = shortcuts;
        shortcuts = current with { Toggle = toggle, Pin = pin, Version = current.Version + 1 };
        PostControl(MsgUpdateHooks);
    }

    internal void ReconcileHooks() => PostControl(MsgReconcileHooks);
    internal void OnDesktopSwitch() => PostControl(MsgDesktopSwitch);
    internal void RefreshKeyboardHookIfStale(int milliseconds)
    {
        if (Environment.TickCount64 - Volatile.Read(ref lastKeyboardEvent) >= milliseconds)
            PostControl(MsgRefreshKeyboardIfStale, milliseconds);
    }

    void PostControl(uint msg, nint argument = 0)
    {
        uint owner = threadId;
        if (owner != 0 && !disposed) Native.PostThreadMessage(owner, msg, argument, 0);
    }

    public PointerHook(
        Func<Native.Point, uint, uint, bool> filter,
        ShortcutBinding? toggleBinding,
        ShortcutBinding? pinBinding,
        Func<ShortcutBinding, bool> canConsumeShortcut,
        Action<ShortcutAction, long> shortcutPressed,
        Action<Native.Point>? onPointerMove = null)
    {
        this.filter = filter;
        this.onPointerMove = onPointerMove;
        shortcuts = new(toggleBinding, pinBinding, false, 0);
        this.canConsumeShortcut = canConsumeShortcut;
        this.shortcutPressed = shortcutPressed;
        mouseProc = MouseCallback;
        keyProc = KeyboardCallback;

        var ready = new ManualResetEventSlim();
        thread = new Thread(() =>
        {
            threadId = Native.GetCurrentThreadId();
            Native.PeekMessage(out _, 0, 0, 0, 0);
            SyncHooks();
            nuint watchdog = Native.SetTimer(0, 0, KeyboardWatchdogMs, 0);
            ready.Set();
            while (!disposed && Native.GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.hwnd == 0 && message.message == MsgUpdateHooks) SyncHooks();
                else if (message.hwnd == 0 && message.message == MsgDesktopSwitch)
                {
                    keyState.Reset();
                    SyncKeyboardHook(refresh: true);
                }
                else if (message.hwnd == 0 && message.message == MsgReconcileHooks) { RemoveMouseHook(); RemoveKeyHook(); SyncHooks(); }
                else if (message.hwnd == 0 && message.message == MsgRefreshKeyboardIfStale)
                {
                    if (Environment.TickCount64 - lastKeyboardEvent >= (long)message.wParam)
                    {
                        keyState.Reset();
                        SyncKeyboardHook(refresh: true);
                    }
                }
                else if (message.hwnd == 0 && message.message == 0x0113 && (nuint)message.wParam == watchdog)
                    SyncKeyboardHook(refresh: Environment.TickCount64 - lastKeyboardEvent >= KeyboardWatchdogMs);
                else
                {
                    Native.TranslateMessage(ref message);
                    Native.DispatchMessage(ref message);
                }
            }
            if (watchdog != 0) Native.KillTimer(0, watchdog);
            RemoveMouseHook();
            RemoveKeyHook();
        })
        { IsBackground = true, Name = "MacDrawer input hook" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(2000);
    }

    void SyncHooks()
    {
        if (disposed) { RemoveMouseHook(); RemoveKeyHook(); return; }

        if (mouseHook == 0)
            Volatile.Write(ref mouseHook, Native.SetWindowsHookEx(14, mouseProc, Native.GetModuleHandle(null), 0));

        SyncKeyboardHook();
    }

    void SyncKeyboardHook(bool refresh = false)
    {
        var current = shortcuts;
        if (current.Toggle == null && current.Pin == null && !keyState.HasConsumedKeys)
        {
            RemoveKeyHook();
            return;
        }
        if (keyHook != 0 && !refresh) return;

        // Windows can silently remove a timed-out low-level hook. Replace it
        // after quiet periods, keeping the existing hook if installation fails.
        nint replacement = Native.SetWindowsHookEx(13, keyProc, Native.GetModuleHandle(null), 0);
        if (replacement == 0) return;
        nint previous = Interlocked.Exchange(ref keyHook, replacement);
        if (previous != 0) Native.UnhookWindowsHookEx(previous);
        Volatile.Write(ref lastKeyboardEvent, Environment.TickCount64);
    }

    void RemoveMouseHook()
    {
        nint h = Interlocked.Exchange(ref mouseHook, 0);
        if (h != 0) Native.UnhookWindowsHookEx(h);
    }

    void RemoveKeyHook()
    {
        nint h = Interlocked.Exchange(ref keyHook, 0);
        if (h != 0) Native.UnhookWindowsHookEx(h);
        keyState.Reset();
    }

    nint KeyboardCallback(int code, nint message, nint data)
    {
        bool consume = false;
        if (code == 0 && !disposed)
        {
            try
            {
                int vk = Marshal.ReadInt32(data);
                if (vk == Native.MenuMaskKey && Marshal.ReadIntPtr(data, 16) == Native.MenuMaskTag)
                    return Native.CallNextHookEx(0, code, message, data);
                long now = Environment.TickCount64;
                Volatile.Write(ref lastKeyboardEvent, now);
                bool isDown = message is 0x0100 or 0x0104;
                bool isUp = message is 0x0101 or 0x0105;

                if (isUp)
                {
                    consume = keyState.FeedKeyUp(vk, canConsumeShortcut);
                }
                else if (isDown)
                {
                    var current = shortcuts;
                    var decision = keyState.FeedKeyDown(vk,
                        current.Suspended ? null : current.Toggle, current.Suspended ? null : current.Pin,
                        now, IsKeyDown, canConsumeShortcut);
                    consume = decision.Consume;
                    // Leave the real modifier down/up paired. The neutral key
                    // prevents Windows treating its release as an Alt/Win tap.
                    if (decision.MaskMenu) Native.MaskModifierMenu();
                    if (decision.Action != ShortcutAction.None) shortcutPressed(decision.Action, current.Version);
                }
            }
            catch { }
        }
        if (consume) return 1;
        return Native.CallNextHookEx(0, code, message, data);
    }

    nint MouseCallback(int code, nint wp, nint lp)
    {
        if (code >= 0 && !disposed)
        {
            if (wp == 0x0200 /* WM_MOUSEMOVE */)
            {
                var move = onPointerMove;
                if (move != null)
                {
                    try { move(new Native.Point(Marshal.ReadInt32(lp), Marshal.ReadInt32(lp, 4))); }
                    catch { }
                }
            }
            else if (wp is 0x0201 or 0x0202 or 0x0204 or 0x0205 or 0x0207 or 0x0208 or 0x020B or 0x020C)
            {
                try
                {
                    var data = Marshal.PtrToStructure<Native.Mouse>(lp);
                    if (filter(data.Pt, (uint)wp, data.Data)) return 1;
                }
                catch { }
            }
        }
        return Native.CallNextHookEx(mouseHook, code, wp, lp);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (threadId != 0) Native.PostThreadMessage(threadId, 0x0012, 0, 0);
        if (thread != null && thread.ManagedThreadId != Environment.CurrentManagedThreadId) thread.Join(250);
        thread = null;
    }
}
