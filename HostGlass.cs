using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace MacDrawer;

// Documented host backdrop: samples real outside windows behind the drawer surface
// using a clean, input-free Windows.UI.Composition surface with antialiased rounded clip.
internal sealed class HostGlass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct QueueOptions { public uint Size; public int Thread, Apartment; }
    [DllImport("CoreMessaging.dll")]
    static extern int CreateDispatcherQueueController(QueueOptions options, out nint controller);
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopInterop
    {
        void CreateDesktopWindowTarget(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out nint target);
        void EnsureOnThread(uint thread);
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")]
    static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]
    static extern nint GetWindow(nint window, uint command);

    static nint queue;
    readonly nint front, window;
    nint handoffBelow;
    readonly double inset;
    readonly Compositor compositor = null!;
    readonly DesktopWindowTarget target = null!;
    readonly ContainerVisual root = null!;
    readonly SpriteVisual backdrop = null!;
    readonly CompositionRoundedRectangleGeometry geometry = null!;
    readonly CompositionGeometricClip clip = null!;
    bool disposed;
    bool showing;
    bool backdropTopmost;
    Native.Rect bounds;
    int widthPixels, heightPixels, radiusPixels;
    double dpiScale = 1;
    (double Scale, double OffsetY, double Opacity) pose = (1, 0, 1);
    Matrix3x2 clipTransform = Matrix3x2.Identity;

    internal nint BackdropHandle => window;
    internal (float Opacity, Matrix3x2 Clip, Vector2 Size) Presentation =>
        (root.Opacity, clip.TransformMatrix, geometry.Size);

    internal HostGlass(nint front, double inset = 0, nint handoffBelow = 0)
    {
        this.front = front;
        this.handoffBelow = handoffBelow;
        this.inset = inset;
        bool frontTopmost = (Native.GetWindowLongPtr(front, -20).ToInt64() & 0x8) != 0;
        backdropTopmost = frontTopmost;
        uint exStyle = 0x082000A0u | (frontTopmost ? 0x00000008u : 0u);
        window = CreateWindowEx(exStyle, "STATIC", "MacDrawer compositor backdrop", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
        if (window == 0) throw new System.ComponentModel.Win32Exception();
        try
        {
            Native.HostBackdrop(window);
            int policy = 1, square = 1;
            Native.DwmSetWindowAttribute(window, 2, ref policy, 4);
            int disableTransitions = 1;
            Native.DwmSetWindowAttribute(window, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disableTransitions, 4);
            Native.DwmSetWindowAttribute(window, 33, ref square, 4);
            var frame = new Native.Margins();
            Native.DwmExtendFrameIntoClientArea(window, ref frame);
            if (queue == 0)
                Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new QueueOptions { Size = (uint)Marshal.SizeOf<QueueOptions>(), Thread = 2, Apartment = 2 }, out queue));
            compositor = new Compositor();
            var interop = compositor.As<IDesktopInterop>();
            interop.CreateDesktopWindowTarget(window, false, out var pointer);
            try { target = MarshalInspectable<DesktopWindowTarget>.FromAbi(pointer); }
            finally { Marshal.Release(pointer); }
            root = compositor.CreateContainerVisual();
            backdrop = compositor.CreateSpriteVisual();
            backdrop.Brush = compositor.CreateHostBackdropBrush();
            geometry = compositor.CreateRoundedRectangleGeometry();
            clip = compositor.CreateGeometricClip(geometry);
            root.Clip = clip;
            root.Children.InsertAtTop(backdrop);
            target.Root = root;
        }
        catch { Dispose(); throw; }
    }

    internal void RefreshBackdrop()
    {
        if (disposed || !showing) return;
        var previous = backdrop.Brush;
        backdrop.Brush = compositor.CreateHostBackdropBrush();
        previous?.Dispose();
    }

    internal void UpdateScale(double scale)
    {
        if (scale <= 0 || Math.Abs(dpiScale - scale) <= 0.0001) return;
        dpiScale = scale;
    }

    internal void Resize(double width, double height, double scale, double radius)
    {
        UpdateScale(scale);
        var size = new Vector2((float)(width * scale), (float)(height * scale));
        int w = (int)Math.Round(size.X), h = (int)Math.Round(size.Y), r = (int)Math.Round(radius * scale);
        if (w > 0 && h > 0 && (w != widthPixels || h != heightPixels || r != radiusPixels))
        {
            widthPixels = w;
            heightPixels = h;
            radiusPixels = r;
            // Keep room below the at-rest panel for the downward part of the motion.
            root.Size = backdrop.Size = size + new Vector2(0, (float)(inset * scale));
            geometry.Offset = Vector2.Zero;
            geometry.Size = size;
            geometry.CornerRadius = new Vector2(r, r);
        }
        UpdateClipTransform();
    }

    internal void Sync(bool visible) => SyncCore(visible, immediate: false, overlay: 0, reveal: false, keepCloaked: false);

    internal void SyncImmediate(bool visible, nint overlay = 0, bool reveal = false, bool keepCloaked = false) =>
        SyncCore(visible, immediate: true, overlay, reveal, keepCloaked);

    internal void CloakForGenie()
    {
        if (!disposed && (Native.GetCloakState(window) & 1) == 0 && !Native.SetCloaked(window, true))
            Sync(false);
    }

    internal void UncloakNow()
    {
        if (!disposed) Native.SetCloaked(window, false);
    }

    internal void LowerFromTopmost()
    {
        if (disposed || !backdropTopmost) return;
        if (Native.SetWindowPos(window, -2 /* HWND_NOTOPMOST */, 0, 0, 0, 0, 0x0213))
            backdropTopmost = (Native.GetWindowLongPtr(window, -20).ToInt64() & 0x8) != 0;
        if (backdropTopmost) Sync(false);
    }

    void SyncCore(bool visible, bool immediate, nint overlay, bool reveal, bool keepCloaked)
    {
        if (disposed) return;
        if (!visible)
        {
            if (showing) Native.ShowWindow(window, 0);
            showing = false;
            if (reveal) Native.SetCloaked(window, false);
            return;
        }
        if (keepCloaked && (Native.GetCloakState(window) & 1) == 0 && !Native.SetCloaked(window, true))
        {
            Sync(false);
            return;
        }
        if (!Native.GetWindowRect(front, out var r)) return;
        int padding = (int)Math.Round(inset * dpiScale);
        r.Left += padding; r.Top += padding; r.Right -= padding;
        nint above = handoffBelow != 0 ? handoffBelow : front;
        bool overlayVisible = overlay != 0 && Native.IsWindowVisible(overlay);
        if (overlayVisible && Native.IsWindowAbove(above, overlay))
            above = overlay;
        bool frontTopmost = (Native.GetWindowLongPtr(above, -20).ToInt64() & 0x8) != 0;
        bool topmostChanged = frontTopmost != backdropTopmost;
        bool needWindowZ = !showing || topmostChanged || GetWindow(above, 2) != window;
        bool sameWindowBounds = showing && r.Equals(bounds);
        if (!immediate && sameWindowBounds && !needWindowZ) return;

        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        uint winFlags = (immediate || needWindowZ ? 0u : 0x0004u) |
            (showing && w == bounds.Right - bounds.Left && h == bounds.Bottom - bounds.Top ? 0x0001u : 0u) |
            0x0610u; // SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING

        bool cloakedForMove = false;
        if ((topmostChanged || (showing && overlayVisible && !Native.IsWindowAbove(overlay, window))) &&
            Native.GetCloakState(window) == 0)
        {
            cloakedForMove = Native.SetCloaked(window, true);
            if (!cloakedForMove) Sync(false);
        }

        bool placed = Native.SetWindowPos(window, above, r.Left, r.Top, w, h, winFlags);
        if (topmostChanged)
            backdropTopmost = (Native.GetWindowLongPtr(window, -20).ToInt64() & 0x8) != 0;
        if (placed && backdropTopmost && !frontTopmost)
        {
            LowerFromTopmost();
            placed = Native.SetWindowPos(window, above, r.Left, r.Top, w, h, winFlags);
        }
        bool SafeOrder() => Native.IsWindowAbove(above, window) &&
            (!immediate || (Native.IsWindowAbove(front, window) &&
                            (!overlayVisible || Native.IsWindowAbove(overlay, window))));

        if ((immediate || needWindowZ) && (!placed || !SafeOrder()))
        {
            Sync(false);
            placed = Native.SetWindowPos(window, above, r.Left, r.Top, w, h, winFlags & ~0x0004u) && SafeOrder();
        }
        if (!placed)
        {
            Sync(false);
            if (cloakedForMove && !keepCloaked) Native.SetCloaked(window, false);
            return;
        }
        bounds = r;
        if (!showing)
            showing = Native.SetWindowPos(window, 0, 0, 0, 0, 0, 0x0657); // Show without changing the verified Z-order.
        if (!keepCloaked && (cloakedForMove || reveal)) Native.SetCloaked(window, false);
    }

    internal void SetPose(double scale, double offsetY, double opacity)
    {
        if (pose == (scale, offsetY, opacity)) return;
        if (pose.Opacity != opacity) root.Opacity = (float)opacity;
        pose = (scale, offsetY, opacity);
        UpdateClipTransform();
    }

    void UpdateClipTransform()
    {
        float scale = (float)pose.Scale;
        // WPF pivots at the bottom of the padded root, below the glass rectangle.
        // Move the clip, leaving the backdrop brush anchored to the desktop.
        var next = new Matrix3x2(scale, 0, 0, scale, (1 - scale) * widthPixels / 2,
            (1 - scale) * (heightPixels + (float)(inset * dpiScale)) + (float)(pose.OffsetY * dpiScale));
        if (clipTransform == next) return;
        clip.TransformMatrix = next;
        clipTransform = next;
    }

    internal async Task CommitAsync() => await compositor.RequestCommitAsync();

    internal void ClearHandoff() => handoffBelow = 0;

    internal static void ShutdownQueue()
    {
        if (queue == 0) return;
        try
        {
            var controller = MarshalInspectable<Windows.System.DispatcherQueueController>.FromAbi(queue);
            var action = controller.ShutdownQueueAsync();
            var deadline = Environment.TickCount64 + 3000;
            while (action.Status == Windows.Foundation.AsyncStatus.Started && Environment.TickCount64 < deadline)
            {
                for (int i = 0; i < 32 && Native.PeekMessage(out var message, 0, 0, 0, 1); i++)
                {
                    if (message.message != 0x12)
                    {
                        Native.TranslateMessage(ref message);
                        Native.DispatchMessage(ref message);
                    }
                }
                Thread.Sleep(1);
            }
            if (action.Status != Windows.Foundation.AsyncStatus.Started) action.Close();
        }
        catch (Exception e) { Program.Log(e); }
        finally { Marshal.Release(queue); queue = 0; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Native.ShowWindow(window, 0);
        if (target != null) target.Root = null;
        backdrop?.Brush?.Dispose();
        backdrop?.Dispose();
        clip?.Dispose();
        geometry?.Dispose();
        root?.Dispose();
        target?.Dispose();
        compositor?.Dispose();
        DestroyWindow(window);
    }
}
