using System.Runtime.InteropServices;

namespace MacDrawer;

internal static class ShellIdentity
{
    internal const string AppUserModelId = "MacDrawer.Desktop";
    internal const string SettingsAppUserModelId = "MacDrawer.Settings";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll")]
    static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore ppv);

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint ptr;
        public nint ptr2;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        int GetCount(out uint cProps);
        int GetAt(uint iProp, out PropertyKey pkey);
        int GetValue(ref PropertyKey key, out PropVariant pv);
        int SetValue(ref PropertyKey key, ref PropVariant pv);
        int Commit();
    }

    static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    static readonly Guid AppUserModelFmtId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    [DllImport("winmm.dll")]
    internal static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    internal static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("user32.dll")]
    static extern nint MonitorFromPoint(Native.Point pt, uint flags);

    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    internal static readonly uint TaskbarCreatedMessage = Native.RegisterWindowMessage("TaskbarCreated");

    internal static uint GetDpiForMonitorPoint(Native.Point pt)
    {
        try
        {
            nint mon = MonitorFromPoint(pt, 2);
            if (mon != 0 && GetDpiForMonitor(mon, 0, out uint dx, out _) == 0 && dx > 0) return dx;
        }
        catch { }
        return 96;
    }

    internal static bool IsTextInputFocused(nint foreground)
    {
        if (foreground == 0) return false;
        try { return Native.ForegroundTextEditing(); }
        catch { return false; }
    }

    internal static void ApplyProcessAppId()
    {
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch { }
    }

    internal static void ApplyWindowAppId(nint hwnd, string appId, bool preventPinning = true)
    {
        if (hwnd == 0) return;
        IPropertyStore? store = null;
        try
        {
            var iid = IID_IPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store == null) return;

            var idKey = new PropertyKey { fmtid = AppUserModelFmtId, pid = 5 }; // PKEY_AppUserModel_ID
            var idVal = new PropVariant { vt = 31 /* VT_LPWSTR */, ptr = Marshal.StringToCoTaskMemUni(appId) };
            try { store.SetValue(ref idKey, ref idVal); }
            finally { PropVariantClear(ref idVal); }

            if (preventPinning)
            {
                var pinKey = new PropertyKey { fmtid = AppUserModelFmtId, pid = 9 }; // PKEY_AppUserModel_PreventPinning
                var pinVal = new PropVariant { vt = 11 /* VT_BOOL */, ptr = new nint(-1) };
                try { store.SetValue(ref pinKey, ref pinVal); }
                finally { PropVariantClear(ref pinVal); }
            }

            store.Commit();
        }
        catch { }
        finally
        {
            if (store != null) try { Marshal.ReleaseComObject(store); } catch { }
        }
    }

    internal static bool IsTaskbarOrShellChrome(nint hwnd)
    {
        if (hwnd == 0) return false;
        var root = Native.GetAncestor(hwnd, 2);
        if (root == 0) root = hwnd;
        Span<char> name = stackalloc char[256];
        return IsShellChromeClass(name[..Native.ReadWindowClass(root, name)]);
    }

    static bool IsShellChromeClass(ReadOnlySpan<char> cls) =>
        cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Windows.UI.Core.CoreWindow"
            or "XamlExplorerHostIslandWindow" or "MSTaskSwWClass";

    internal static bool IsFullscreenOnForegroundMonitor(nint foreground, int ownProcessId)
    {
        if (foreground == 0) return false;
        Native.GetWindowThreadProcessId(foreground, out var pid);
        if (pid == ownProcessId || !Native.IsWindowVisible(foreground) || Native.IsIconic(foreground) ||
            Native.GetCloakState(foreground) != 0) return false;

        Span<char> name = stackalloc char[256];
        ReadOnlySpan<char> cls = name[..Native.ReadWindowClass(foreground, name)];
        if (cls is "Progman" or "WorkerW" || IsTaskbarOrShellChrome(foreground)) return false;
        if (!Native.GetWindowRect(foreground, out var rect) ||
            !Native.TryGetMonitorBounds(foreground, out var bounds) || !CoversMonitor(rect, bounds)) return false;

        bool clientCovers = false;
        if (Native.GetClientRect(foreground, out var client))
        {
            var topLeft = new Native.Point(client.Left, client.Top);
            var bottomRight = new Native.Point(client.Right, client.Bottom);
            clientCovers = Native.ClientToScreen(foreground, ref topLeft) &&
                Native.ClientToScreen(foreground, ref bottomRight) && CoversMonitor(
                    new Native.Rect { Left = topLeft.X, Top = topLeft.Y, Right = bottomRight.X, Bottom = bottomRight.Y },
                    bounds);
        }
        long style = Native.GetWindowLongPtr(foreground, -16).ToInt64();
        bool fullscreen = EvaluateFullscreenClassification(true, true, clientCovers, false, style) ||
            (Native.SHQueryUserNotificationState(out int state) >= 0 && state == 3);
        return fullscreen && Native.GetForegroundWindow() == foreground;
    }

    internal static bool CoversMonitor(Native.Rect rect, Native.Rect bounds) =>
        rect.Right > rect.Left && rect.Bottom > rect.Top &&
        rect.Left <= bounds.Left + 2 && rect.Top <= bounds.Top + 2 &&
        rect.Right >= bounds.Right - 2 && rect.Bottom >= bounds.Bottom - 2;

    internal static bool EvaluateFullscreenClassification(bool eligibleForeground, bool windowCoversMonitor,
        bool clientCoversMonitor, bool d3dFullscreen, long style)
    {
        const long WS_CAPTION = 0x00C00000;
        const long WS_THICKFRAME = 0x00040000;
        const long WS_MAXIMIZE = 0x01000000;
        const long framedWindow = WS_CAPTION | WS_THICKFRAME;
        if (!eligibleForeground || !windowCoversMonitor) return false;
        if (clientCoversMonitor || d3dFullscreen) return true;
        if ((style & (WS_MAXIMIZE | framedWindow)) == (WS_MAXIMIZE | framedWindow)) return false;
        return (style & framedWindow) != framedWindow;
    }

    internal static async Task<(bool Supported, bool Pinned, string Message)> TryRequestPinToTaskbarAsync()
    {
        try
        {
            var mgr = Windows.UI.Shell.TaskbarManager.GetDefault();
            if (mgr == null || !mgr.IsSupported)
                return (false, false, "当前 Windows 版本不支持应用内直接固定，请在开始菜单中右键 MacDrawer 选择「固定到任务栏」。");
            if (!mgr.IsPinningAllowed)
                return (false, false, "系统策略限制了任务栏固定，请在开始菜单中右键 MacDrawer 手动固定。");
            if (await mgr.IsCurrentAppPinnedAsync())
                return (true, true, "MacDrawer 已固定到任务栏。");
            bool ok = await mgr.RequestPinCurrentAppAsync();
            return ok
                ? (true, true, "已将 MacDrawer 固定到任务栏。")
                : (true, false, "未完成固定。你也可以在开始菜单中搜索 MacDrawer，右键选择「固定到任务栏」。");
        }
        catch
        {
            return (false, false, "请在开始菜单或搜索中找到「MacDrawer」，右键选择「固定到任务栏」。");
        }
    }
}
