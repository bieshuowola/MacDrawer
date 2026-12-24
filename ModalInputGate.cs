namespace MacDrawer;

// Hook-thread decision only: immutable physical rectangles, no Dispatcher/WPF access.
// Handles outside-click dismissal, double-click pass-through prevention, IME/associated-window whitelisting,
// and taskbar pass-through (taskbar clicks are never swallowed or prematurely dismissed here so clicking
// the pinned MacDrawer taskbar icon cleanly toggles without a close-then-reopen race).
internal sealed class ModalInputGate
{
    internal sealed record Regions(
        Native.Rect Drawer,
        bool Suspended = false,
        nint DrawerWindow = 0,
        bool TextInput = false,
        bool Opening = false,
        nint SettingsWindow = 0,
        nint[]? AssociatedWindows = null,
        bool ShellCapturePending = false,
        long Revision = 0);

    Regions? current;
    internal Regions? Current
    {
        get => Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }
    readonly Action<long> dismiss;
    readonly Action<long> deactivate;
    volatile uint held;
    volatile uint twiceButton;
    long twiceUntil;
    long lastTaskbarInputTick;
    Native.Point twicePoint;
    readonly int doubleTime, width, height;

    internal long LastTaskbarInputTick => Volatile.Read(ref lastTaskbarInputTick);
    internal void RecordTaskbarInput(long tick) => Volatile.Write(ref lastTaskbarInputTick, tick);
    internal void FinishDismissal() { twiceButton = 0; }

    static uint ButtonBit(uint message, uint data) => message switch
    {
        0x0201 or 0x0202 => 1u,
        0x0204 or 0x0205 => 2u,
        0x0207 or 0x0208 => 4u,
        0x020B or 0x020C => (data >> 16) == 2 ? 16u : 8u,
        _ => 0
    };

    internal void PassThroughButtonDown(uint message, uint data)
    {
        uint bit = ButtonBit(message, data);
        held &= ~bit;
        if (twiceButton == bit) twiceButton = 0;
    }

    internal ModalInputGate(Action<long> dismiss, Action<long> deactivate, int doubleTime = 500, int width = 4, int height = 4)
    {
        this.dismiss = dismiss;
        this.deactivate = deactivate;
        this.doubleTime = doubleTime;
        this.width = width;
        this.height = height;
    }

    internal bool Filter(Native.Point point, uint message, uint data, bool shellInput)
    {
        long now = Environment.TickCount64;
        uint bit = ButtonBit(message, data);
        if (bit == 0) return false;

        bool down = message is 0x201 or 0x204 or 0x207 or 0x20B;
        if (!down)
        {
            bool owned = (held & bit) != 0;
            held &= ~bit;
            if (!owned && shellInput) RecordTaskbarInput(now);
            return owned;
        }

        // Explorer and the notification area own their complete click, including
        // presses following a swallowed outside click during a direction change.
        if (shellInput)
        {
            PassThroughButtonDown(message, data);
            RecordTaskbarInput(now);
            return false;
        }

        if (held != 0) { held |= bit; return true; }
        if (bit == twiceButton && now <= twiceUntil && Math.Abs(point.X - twicePoint.X) <= width && Math.Abs(point.Y - twicePoint.Y) <= height)
        {
            twiceButton = 0;
            held |= bit;
            return true;
        }
        twiceButton = 0;

        var area = Current;
        if (area == null || area.Suspended) return false;

        var hit = Native.WindowFromPoint(point);
        if (IsAssociatedWindow(hit, area)) return false;
        if (area.TextInput && hit != 0 && Native.IsImeClass(Native.Class(hit))) return false;

        bool inDrawer = area.Drawer.Contains(point);
        if (inDrawer && hit != 0 && hit == area.DrawerWindow) return false;

        if (area.DrawerWindow != 0 && !area.Opening)
        {
            var foreground = Native.GetForegroundWindow();
            if (foreground != 0 && foreground != area.DrawerWindow && !IsAssociatedWindow(foreground, area))
            {
                if (area.TextInput && Native.IsImeClass(Native.Class(foreground))) return false;
                if (ShellIdentity.IsTaskbarOrShellChrome(foreground)) return false;
                Native.GetWindowThreadProcessId(foreground, out var process);
                if (process != Environment.ProcessId)
                {
                    if (ReferenceEquals(Interlocked.CompareExchange(ref current, null, area), area))
                        deactivate(area.Revision);
                    return false;
                }
            }
        }

        // During the opening animation, absorb clicks landing inside the drawer bounds without dismissing.
        if (area.Opening && inDrawer) { held |= bit; return true; }

        held |= bit;
        twiceButton = bit;
        twicePoint = point;
        twiceUntil = now + doubleTime;
        if (ReferenceEquals(Interlocked.CompareExchange(ref current, null, area), area))
            dismiss(area.Revision);
        return true;
    }

    internal static bool IsAssociatedWindow(nint hwnd, Regions area)
    {
        if (hwnd == 0) return false;
        if (InWindow(hwnd, area.SettingsWindow)) return true;
        if (area.AssociatedWindows is { Length: > 0 } associated)
        {
            foreach (var w in associated)
                if (InWindow(hwnd, w)) return true;
        }
        var root = Native.GetAncestor(hwnd, 2);
        if (root == 0) root = hwnd;
        var rootOwner = Native.GetAncestor(hwnd, 3);
        if (root != area.DrawerWindow && rootOwner != 0 && rootOwner == area.DrawerWindow)
            return true;
        return area.ShellCapturePending && Native.IsShellDialogClass(root);
    }

    internal static bool InWindow(nint hwnd, nint window) =>
        hwnd != 0 && window != 0 && (hwnd == window || Native.GetAncestor(hwnd, 2) == window || Native.GetAncestor(hwnd, 3) == window);
}
