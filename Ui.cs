using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace MacDrawer;

internal static class FocusChrome
{
    public static readonly DependencyProperty KeyboardFocusVisibleProperty =
        DependencyProperty.RegisterAttached("KeyboardFocusVisible", typeof(bool), typeof(FocusChrome),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetKeyboardFocusVisible(DependencyObject element) =>
        (bool)element.GetValue(KeyboardFocusVisibleProperty);

    public static void SetKeyboardFocusVisible(DependencyObject element, bool value) =>
        element.SetValue(KeyboardFocusVisibleProperty, value);

    internal static void Track(Window window)
    {
        window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) =>
            SetKeyboardFocusVisible(window, false)), handledEventsToo: true);
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down or Key.Space or Key.Enter &&
                (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
                SetKeyboardFocusVisible(window, true);
        };
        window.Deactivated += (_, _) => SetKeyboardFocusVisible(window, false);
    }
}

internal static class Anim
{
    static readonly CubicEase shiftEase = CreateShiftEase();
    static CubicEase CreateShiftEase() { var ease = new CubicEase { EasingMode = EasingMode.EaseOut }; ease.Freeze(); return ease; }

    internal static void Retarget(Animatable visual, DependencyProperty property, double target, bool reduced)
    {
        double current = (double)visual.GetValue(property);
        visual.SetValue(property, target);
        if (reduced || !Allowed || Math.Abs(target - current) < .01) { visual.BeginAnimation(property, null); return; }
        visual.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(110))
        { EasingFunction = shiftEase, FillBehavior = FillBehavior.Stop });
    }

    public static bool Allowed => SystemParameters.ClientAreaAnimation;
    public static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
}

internal static class Theme
{
    sealed class Swatch : DependencyObject
    {
        internal static readonly DependencyProperty ValueProperty = DependencyProperty.Register("Value", typeof(Color), typeof(Swatch));
        public Color Value { get => (Color)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    }

    static readonly Dictionary<SolidColorBrush, Swatch> swatches = new();
    public static FontFamily Ui { get; } = new("Segoe UI Variable Text, Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
    public static SolidColorBrush Ink { get; } = Make(Color.FromRgb(245, 247, 251));
    public static SolidColorBrush Muted { get; } = Make(Color.FromRgb(174, 184, 201));
    public static SolidColorBrush Faint { get; } = Make(Color.FromRgb(139, 149, 168));
    public static SolidColorBrush Hairline { get; } = Make(Color.FromArgb(38, 255, 255, 255));
    public static SolidColorBrush FillSoft { get; } = Make(Color.FromArgb(20, 255, 255, 255));
    public static SolidColorBrush FillHover { get; } = Make(Color.FromArgb(36, 255, 255, 255));
    public static SolidColorBrush FillActive { get; } = Make(Color.FromArgb(46, 255, 255, 255));
    public static SolidColorBrush SelectionEdge { get; } = Make(Color.FromArgb(64, 255, 255, 255));
    public static SolidColorBrush FocusEdge { get; } = Make(Color.FromArgb(90, 255, 255, 255));
    static readonly RadialGradientBrush tileShadow = MakeTileShadow();

    static RadialGradientBrush MakeTileShadow()
    {
        var brush = new RadialGradientBrush();
        var shadow = Color.FromRgb(15, 20, 30);
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(146, shadow.R, shadow.G, shadow.B), .28));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(105, shadow.R, shadow.G, shadow.B), .57));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(40, shadow.R, shadow.G, shadow.B), .8));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, shadow.R, shadow.G, shadow.B), 1));
        brush.Freeze();
        return brush;
    }

    internal static void AddTileShadow(Grid icon, Border tile, Func<bool> reducedMotion)
    {
        var shadow = new TileShadow(tile, reducedMotion)
        {
            Background = tileShadow,
            Margin = new Thickness(-11),
            IsHitTestVisible = false,
            Opacity = 0
        };
        Panel.SetZIndex(shadow, -1);
        icon.Children.Add(shadow);
    }

    internal static void PaintTileShadow(Grid icon, bool selected)
    {
        foreach (var child in icon.Children)
            if (child is TileShadow shadow) { shadow.Select(selected); return; }
    }

    sealed class TileShadow : Border
    {
        static readonly QuadraticEase ease = CreateEase();
        readonly Border tile;
        readonly Func<bool> reducedMotion;
        bool selected, pressed;
        double target;

        static QuadraticEase CreateEase()
        {
            var result = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            result.Freeze();
            return result;
        }

        internal TileShadow(Border tile, Func<bool> reducedMotion)
        {
            this.tile = tile;
            this.reducedMotion = reducedMotion;
            tile.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => SetPressed(true)), true);
            tile.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => SetPressed(false)), true);
            tile.LostMouseCapture += (_, _) => SetPressed(false);
            IsVisibleChanged += (_, _) => { if (!IsVisible) pressed = false; Update(); };
        }

        internal void Select(bool value) { selected = value; Update(); }
        void SetPressed(bool value) { pressed = value; Update(); }

        void Update()
        {
            bool visible = IsVisible;
            bool hovered = tile.IsMouseOver;
            double next = !visible ? 0 : pressed && hovered ? .76 : selected ? 1 : hovered ? .48 : 0;
            bool animate = visible && !reducedMotion() && Anim.Allowed;
            if (next == target && animate) return;
            double current = Opacity;
            target = next;
            Opacity = next;
            if (!animate || Math.Abs(current - next) < .001)
            {
                BeginAnimation(OpacityProperty, null);
                return;
            }
            int ms = pressed && hovered ? 60 : next > current ? 95 : 125;
            BeginAnimation(OpacityProperty, new DoubleAnimation(current, next, TimeSpan.FromMilliseconds(ms))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop }, HandoffBehavior.SnapshotAndReplace);
        }
    }

    public static bool Dark { get; private set; } = true;
    internal static event Action? Changed;

    static SolidColorBrush Make(Color c)
    {
        var source = new Swatch { Value = c };
        var brush = new SolidColorBrush();
        System.Windows.Data.BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new System.Windows.Data.Binding("Value") { Source = source });
        swatches[brush] = source;
        return brush;
    }

    static void Set(SolidColorBrush brush, Color color) => swatches[brush].Value = color;

    internal static bool SystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }

    internal static void Apply(string mode)
    {
        Dark = mode == "dark" || mode != "light" && SystemDark();
        Color R(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
        Color A(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);
        Set(Ink, Dark ? R(245, 247, 251) : R(28, 35, 47));
        Set(Muted, Dark ? R(188, 197, 211) : R(74, 84, 99));
        Set(Faint, Dark ? R(151, 163, 182) : R(96, 108, 125));
        Set(Hairline, Dark ? A(30, 255, 255, 255) : A(24, 27, 40, 58));
        Set(FillSoft, Dark ? A(20, 255, 255, 255) : A(12, 30, 47, 70));
        Set(FillHover, Dark ? A(36, 255, 255, 255) : A(22, 30, 47, 70));
        Set(FillActive, Dark ? A(46, 255, 255, 255) : A(32, 30, 47, 70));
        Set(SelectionEdge, Dark ? A(64, 255, 255, 255) : A(65, 66, 117, 190));
        Set(FocusEdge, Dark ? A(100, 240, 244, 250) : A(100, 55, 67, 82));
        if (SystemParameters.HighContrast)
        {
            Set(Ink, SystemColors.WindowTextColor);
            Set(Muted, SystemColors.WindowTextColor);
            Set(Faint, SystemColors.WindowTextColor);
        }
        var resources = System.Windows.Application.Current.Resources;
        foreach (var pair in new[] { ("Ink", Ink), ("Muted", Muted), ("Faint", Faint), ("Hairline", Hairline), ("FillSoft", FillSoft), ("FillHover", FillHover), ("FillActive", FillActive) })
            resources[pair.Item1] = pair.Item2;
        resources["SelectionEdge"] = SelectionEdge;
        resources["FocusEdge"] = FocusEdge;
        resources["DialogBack"] = new SolidColorBrush(Dark ? A(248, 29, 36, 49) : A(248, 244, 247, 252));
        resources["ScrollThumb"] = new SolidColorBrush(Dark ? A(115, 235, 241, 250) : A(105, 38, 49, 67));
        LinearGradientBrush GlassGradient(Color top, Color middle, Color bottom) => new()
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(top, 0),
                new(middle, .42),
                new(bottom, 1)
            }
        };
        bool host = Native.HostMaterial;
        var glassSurface = Dark
            ? GlassGradient(A((byte)(host ? 195 : 32), 25, 32, 45), A((byte)(host ? 200 : 16), 25, 32, 45), A((byte)(host ? 205 : 38), 17, 25, 38))
            : GlassGradient(A((byte)(host ? 155 : 50), 255, 255, 255), A((byte)(host ? 145 : 16), 248, 251, 255), A((byte)(host ? 145 : 32), 227, 234, 243));
        resources["GlassSurface"] = glassSurface;
        resources["DrawerGlassSurface"] = host && !Dark
            ? GlassGradient(A(105, 237, 244, 253), A(98, 229, 238, 251), A(105, 216, 229, 246))
            : glassSurface;
        Changed?.Invoke();
    }

    public static Style Style(string key) => (Style)System.Windows.Application.Current.FindResource(key);

    public static TextBlock Text(string text, double size = 13, bool muted = false, FontWeight? weight = null) => new()
    {
        Text = text,
        FontSize = size,
        FontFamily = Ui,
        Foreground = muted ? Muted : Ink,
        FontWeight = weight ?? FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static Border Surface(UIElement child, double radius)
    {
        var surface = new Border { Child = child, CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(0), SnapsToDevicePixels = true };
        surface.SetResourceReference(Border.BackgroundProperty, "GlassSurface");
        return surface;
    }

    public static Border Frame(double radius = Native.CornerRadius) => new()
    {
        CornerRadius = new CornerRadius(radius),
        BorderThickness = new Thickness(1),
        BorderBrush = new LinearGradientBrush(Color.FromArgb(26, 255, 255, 255), Color.FromArgb(6, 255, 255, 255), 90),
        Background = Brushes.Transparent,
        IsHitTestVisible = false
    };

    public static void Tip(FrameworkElement element, string text)
    {
        element.ToolTip = new ToolTip { Content = text };
        ToolTipService.SetInitialShowDelay(element, 480);
        ToolTipService.SetBetweenShowDelay(element, 120);
        ToolTipService.SetShowDuration(element, 8000);
    }

    public static Path Glyph(string data, double size, Brush brush, double thickness = 1.7)
    {
        var path = new Path
        {
            Data = Geometry.Parse(data),
            Stroke = brush,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false
        };
        RenderOptions.SetEdgeMode(path, EdgeMode.Unspecified);
        return path;
    }

    public const string GSearch = "M3.6,10.6 A7,7 0 1 0 17.6,10.6 A7,7 0 1 0 3.6,10.6 Z M15.6,15.6 L20.6,20.6";
    public const string GClose = "M6.6,6.6 L17.4,17.4 M17.4,6.6 L6.6,17.4";
    public const string GPlus = "M12,5.4 L12,18.6 M5.4,12 L18.6,12";
    public const string GFolderPlus = "M3,7.2 A1.7,1.7 0 0 1 4.7,5.5 H9.3 L11.3,7.7 H19.3 A1.7,1.7 0 0 1 21,9.4 V17.2 A1.7,1.7 0 0 1 19.3,18.9 H4.7 A1.7,1.7 0 0 1 3,17.2 Z M12,11.2 L12,15.8 M9.7,13.5 L14.3,13.5";
    public const string GList = "M5,7.5 L5.1,7.5 M5,12 L5.1,12 M5,16.5 L5.1,16.5 M8.6,7.5 L19,7.5 M8.6,12 L19,12 M8.6,16.5 L15.2,16.5";

    public static FrameworkElement GridGlyph(double box, Brush brush, double gap = 2.2)
    {
        var cell = (box - gap * 2) / 3;
        var canvas = new Canvas { Width = box, Height = box, ClipToBounds = false, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
            {
                var square = new System.Windows.Shapes.Rectangle { Width = cell, Height = cell, RadiusX = cell * .3, RadiusY = cell * .3, Fill = brush };
                Canvas.SetLeft(square, col * (cell + gap));
                Canvas.SetTop(square, row * (cell + gap));
                canvas.Children.Add(square);
            }
        return canvas;
    }
}

internal class GlassWindow : Window
{
    readonly bool materialEnabled;
    HostGlass? hostGlass;
    HostGlass? retiringGlass;
    nint materialHandoffBelow;
    nint genieOverlay;
    bool suppressBackdropSync;
    bool genieSuppressed;
    bool backdropRenewing, backdropRenewAgain, glassClosed;
    Task<bool>? backdropRenewal;
    (double Scale, double OffsetY, double Opacity) backdropPose = (1, 0, 1);
    internal bool MenuTracking;
    double cachedDpiScale = 1;
    bool hostFailed;

    public nint Handle => new WindowInteropHelper(this).Handle;
    public bool MaterialAvailable { get; private set; }
    public double MaterialRadius => Native.HostMaterial ? (ShowActivated ? 26 : 16) : Native.CornerRadius;
    internal virtual double MaterialInset => 0;
    protected virtual double MaterialHeight => ActualHeight - 2 * MaterialInset;
    internal nint HostGlassBackdropHandle => hostGlass?.BackdropHandle ?? 0;
    internal nint RetiringHostGlassBackdropHandle => retiringGlass?.BackdropHandle ?? 0;
    internal bool IsGenieSuppressed => genieSuppressed;
    internal (float Opacity, System.Numerics.Matrix3x2 Clip, System.Numerics.Vector2 Size)? BackdropPresentation => hostGlass?.Presentation;
    public FrameworkElement? Surface { get; protected set; }

    void TrackFocusChrome(object sender, RoutedEventArgs e)
    {
        Loaded -= TrackFocusChrome;
        // Let dialog handlers consume shortcut-recording keys before tracking keyboard navigation.
        FocusChrome.Track(this);
    }

    public GlassWindow(bool interactive = false, bool material = true, bool showInTaskbar = false, bool topmost = true)
    {
        Loaded += TrackFocusChrome;
        materialEnabled = material;
        Icon = AppBrand.Image;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                retiringGlass?.Sync(false);
            }
            SyncVisibleBackdrop();
        };
        Theme.Changed += RefreshMaterial;
        Closed += (_, _) =>
        {
            glassClosed = true;
            Theme.Changed -= RefreshMaterial;
            hostGlass?.Dispose();
            retiringGlass?.Dispose();
            retiringGlass = null;
        };
        SizeChanged += (_, _) => RefreshMaterial();

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = !material || Native.HostMaterial;
        if (this is DrawerWindow && Native.HostMaterial) AllowsTransparency = false;
        Background = Brushes.Transparent;
        ShowInTaskbar = showInTaskbar;
        ShowActivated = interactive;
        Topmost = topmost;
        if (!interactive) Focusable = false;
        FontFamily = Theme.Ui;
        UseLayoutRounding = true;
        SnapsToDevicePixels = false;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        if (material)
        {
            void RefreshAfterLayout() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (IsVisible) RefreshMaterial();
            });
            Loaded += (_, _) => RefreshAfterLayout();
            Activated += (_, _) => RefreshAfterLayout();
            DpiChanged += (_, _) => { UpdateCachedDpi(); RefreshAfterLayout(); };
        }

        SourceInitialized += (_, _) =>
        {
            if (this is DrawerWindow)
            {
                int disableTransitions = 1;
                Native.DwmSetWindowAttribute(Handle, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disableTransitions, 4);
            }
            UpdateCachedDpi();
            HwndSource.FromHwnd(Handle).AddHook((nint h, int m, nint w, nint l, ref bool handled) =>
            {
                if (m is 0x02E0 or 0x007E)
                {
                    UpdateCachedDpi();
                    if (IsVisible)
                        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => { if (IsVisible) RefreshMaterial(); });
                    return 0;
                }
                if (m == 0x0020 && (MenuTracking || ShellMenu.ActivePopup != 0)) { Native.SetArrowCursor(); handled = true; return 1; }
                if (m == 0x47 && !MenuTracking)
                {
                    SyncVisibleBackdrop();
                    PointerSort.SurfaceRepositioned(this);
                }
                return 0;
            });
            var ex = Native.GetWindowLongPtr(Handle, -20).ToInt64();
            if (ShowInTaskbar) ex = (ex & ~0x80L) | 0x00040000L;
            else ex |= 0x80L;
            if (!interactive) ex |= 0x08000000L;
            Native.SetWindowLongPtr(Handle, -20, (nint)ex);
            if (!interactive)
                HwndSource.FromHwnd(Handle).AddHook((nint hwnd, int message, nint wp, nint lp, ref bool handled) =>
                {
                    if (message == 0x21) { handled = true; return 3; }
                    return 0;
                });
            if (material)
            {
                HwndSource.FromHwnd(Handle).CompositionTarget.BackgroundColor = Colors.Transparent;
                RefreshMaterial();
            }
            if (this is DrawerWindow && Native.HostMaterial)
            {
                HwndSource.FromHwnd(Handle).CompositionTarget.BackgroundColor = Colors.Transparent;
                int policy = 1;
                Native.DwmSetWindowAttribute(Handle, 2, ref policy, 4);
                var margins = new Native.Margins { Left = -1, Top = -1, Right = -1, Bottom = -1 };
                Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
            }
        };
    }

    protected void SetBackdropPose(double scale, double offsetY, double opacity)
    {
        backdropPose = (scale, offsetY, opacity);
        if (hostGlass == null) return;
        try
        {
            hostGlass.SetPose(scale, offsetY, opacity);
            retiringGlass?.SetPose(scale, offsetY, opacity);
        }
        catch (Exception e)
        {
            Program.Log(e);
            hostFailed = true;
            retiringGlass?.Sync(false);
            RefreshMaterial();
        }
    }

    internal void InvalidateDpiCache() { cachedDpiScale = 0; UpdateCachedDpi(); }

    internal void RefreshBackdrop(bool renewSource = false)
    {
        if (glassClosed || !IsVisible || !materialEnabled) return;
        if (backdropRenewing) { backdropRenewAgain |= renewSource; return; }
        if (!renewSource) { try { hostGlass?.RefreshBackdrop(); } catch (Exception e) { Program.Log(e); } return; }
        backdropRenewal = RenewBackdropAsync();
    }

    async Task<bool> RenewBackdropAsync(Func<bool>? isCurrent = null)
    {
        HostGlass? previous = null;
        HostGlass? replacement = null;
        backdropRenewing = true;
        try
        {
            previous = hostGlass;
            retiringGlass = previous;
            materialHandoffBelow = previous?.BackdropHandle ?? 0;
            hostGlass = null;
            hostFailed = false;
            RefreshMaterial();
            materialHandoffBelow = 0;
            replacement = hostGlass;
            if (replacement != null)
            {
                await replacement.CommitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                if (!glassClosed && ReferenceEquals(hostGlass, replacement) && (isCurrent?.Invoke() ?? true))
                {
                    previous?.Sync(false);
                    retiringGlass = null;
                    replacement.ClearHandoff();
                    SyncVisibleBackdrop();
                    return true;
                }
            }
        }
        catch (Exception e)
        {
            Program.Log(e);
            if (!glassClosed && (isCurrent?.Invoke() ?? true)) { hostFailed = true; RefreshMaterial(); }
        }
        finally
        {
            materialHandoffBelow = 0;
            if (!glassClosed && ReferenceEquals(hostGlass, replacement)) replacement?.ClearHandoff();
            previous?.Dispose();
            if (ReferenceEquals(retiringGlass, previous)) retiringGlass = null;
            backdropRenewing = false;
            bool repeat = backdropRenewAgain;
            backdropRenewAgain = false;
            if (repeat && !glassClosed && IsVisible) RefreshBackdrop(renewSource: true);
        }
        return false;
    }

    void UpdateCachedDpi()
    {
        if (Handle == 0) return;
        uint dpi = Native.GetDpiForWindow(Handle);
        if (dpi > 0)
        {
            cachedDpiScale = dpi / 96.0;
            hostGlass?.UpdateScale(cachedDpiScale);
        }
    }

    public virtual void RefreshMaterial()
    {
        if (!materialEnabled || Handle == 0) return;
        UpdateCachedDpi();
        if (Native.HostMaterial)
        {
            if (!hostFailed && Native.TransparencyAllowed)
            {
                try
                {
                    hostGlass ??= new HostGlass(Handle, MaterialInset, materialHandoffBelow);
                    hostGlass.Resize(Math.Max(0, ActualWidth - 2 * MaterialInset), Math.Max(0, MaterialHeight), cachedDpiScale, MaterialRadius);
                    hostGlass.SetPose(backdropPose.Scale, backdropPose.OffsetY, backdropPose.Opacity);
                    if (!MenuTracking) SyncVisibleBackdrop();
                    MaterialAvailable = true;
                    Background = Brushes.Transparent;
                    Surface?.SetResourceReference(Border.BackgroundProperty, this is DrawerWindow ? "DrawerGlassSurface" : "GlassSurface");
                    return;
                }
                catch (Exception e) { hostFailed = true; Program.Log(e); }
            }
            hostGlass?.Dispose();
            hostGlass = null;
            MaterialAvailable = false;
            Background = Brushes.Transparent;
            if (Surface is Border solid)
                solid.Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : new SolidColorBrush(Theme.Dark ? Color.FromRgb(28, 34, 46) : Color.FromRgb(240, 244, 250));
            return;
        }
        MaterialAvailable = Native.Acrylic(Handle, !ShowActivated);
        Background = MaterialAvailable ? Brushes.Transparent : SystemParameters.HighContrast ? SystemColors.WindowBrush : new SolidColorBrush(Theme.Dark ? Color.FromRgb(28, 34, 46) : Color.FromRgb(240, 244, 250));
    }

    internal void SetContentSurface(Border surface) { Surface = surface; Content = surface; }
    public virtual bool Contains(Native.Point p) => IsVisible && Native.GetWindowRect(Handle, out var r) && r.Contains(p);

    internal async Task<bool> PrepareBackdropForOpenAsync(bool renewSource, Func<bool> isCurrent)
    {
        if (backdropRenewing && backdropRenewal is { } renewal) return await renewal;
        if (renewSource && materialEnabled && Native.HostMaterial)
            return await (backdropRenewal = RenewBackdropAsync(isCurrent));
        if (hostGlass != null) await hostGlass.CommitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        return false;
    }

    void SyncVisibleBackdrop()
    {
        if (suppressBackdropSync) return;
        if (genieSuppressed)
        {
            bool stage = IsVisible && genieOverlay != 0;
            retiringGlass?.SyncImmediate(stage, genieOverlay, keepCloaked: true);
            hostGlass?.SyncImmediate(stage, genieOverlay, keepCloaked: true);
        }
        else
        {
            retiringGlass?.Sync(IsVisible);
            hostGlass?.Sync(IsVisible);
        }
    }

    internal void EnsureSurfaceRenderedForHandoff()
    {
        if (glassClosed || !IsVisible) return;
        Surface?.InvalidateVisual();
        InvalidateVisual();
        UpdateLayout();
        nint h = Handle;
        if (h != 0)
            Native.RedrawWindow(h, 0, 0, 0x0081 /* RDW_INVALIDATE | RDW_ALLCHILDREN */);
    }

    internal bool IsDwmSurfacePresented()
    {
        if (glassClosed || !IsVisible || !materialEnabled || !Native.HostMaterial || !Native.TransparencyAllowed) return true;
        nint h = Handle;
        if (h == 0) return true;
        int insetPx = (int)Math.Round(MaterialInset * cachedDpiScale);
        int bodyW = (int)Math.Round(Math.Max(0, ActualWidth - 2 * MaterialInset) * cachedDpiScale);
        int bodyH = (int)Math.Round(Math.Max(0, MaterialHeight) * cachedDpiScale);
        return Native.IsWindowDwmSurfacePresented(h, insetPx, bodyW, bodyH);
    }

    internal void RevealAfterGenie(Action? cloakOverlay = null)
    {
        genieOverlay = 0;
        if (!backdropRenewing) hostGlass?.ClearHandoff();
        // Align Z-order and bounds while still cloaked, then flip DWM cloak states back-to-back
        // (Drawer -> HostGlass -> Overlay) with zero intervening SetWindowPos gap.
        retiringGlass?.SyncImmediate(IsVisible, keepCloaked: true);
        hostGlass?.SyncImmediate(IsVisible, keepCloaked: true);
        Native.SetCloaked(Handle, false);
        retiringGlass?.UncloakNow();
        hostGlass?.UncloakNow();
        cloakOverlay?.Invoke();
        genieSuppressed = false;
    }

    internal void SuppressForGenie()
    {
        genieSuppressed = true;
        genieOverlay = 0;
        hostGlass?.CloakForGenie();
        retiringGlass?.CloakForGenie();
        nint h = Handle;
        if (h != 0 && (Native.GetCloakState(h) & 1) == 0 && !Native.SetCloaked(h, true) && IsVisible) Hide();
    }

    internal void HideAfterGenie()
    {
        if (IsVisible) Hide();
        hostGlass?.SyncImmediate(false, reveal: true);
        retiringGlass?.SyncImmediate(false, reveal: true);
        Native.SetCloaked(Handle, false);
        genieOverlay = 0;
        genieSuppressed = false;
    }

    internal nint ShowBeneathOverlay(nint overlayHwnd, int x, int y)
    {
        genieSuppressed = true;
        suppressBackdropSync = true;
        try
        {
            nint h = new WindowInteropHelper(this).EnsureHandle();
            if ((Native.GetCloakState(h) & 1) == 0 && !Native.SetCloaked(h, true) && overlayHwnd != 0)
                throw new InvalidOperationException("Could not cloak the drawer for the Genie handoff.");
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

            if (!backdropRenewing) hostGlass?.Sync(false);
            if (!IsVisible)
            {
                bool prevActivated = ShowActivated;
                ShowActivated = false;
                try { Show(); }
                finally { ShowActivated = prevActivated; }
            }

            const uint placement = 0x0251; // SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER
            bool placed = Native.SetWindowPos(h, Topmost && overlayHwnd != 0 ? overlayHwnd : 0, x, y, 0, 0, placement);
            if (Topmost && overlayHwnd != 0 && (!placed || !Native.IsWindowAbove(overlayHwnd, h)))
                placed = Native.SetWindowPos(h, overlayHwnd, x, y, 0, 0, placement | 0x0400u) &&
                    Native.IsWindowAbove(overlayHwnd, h);
            if (!placed) throw new InvalidOperationException("Could not place the drawer beneath the Genie overlay.");

            genieOverlay = overlayHwnd;
            if (materialEnabled && Native.HostMaterial && hostGlass == null) RefreshMaterial();
            if (!backdropRenewing) hostGlass?.ClearHandoff();
            retiringGlass?.SyncImmediate(true, overlayHwnd, keepCloaked: true);
            hostGlass?.SyncImmediate(true, overlayHwnd, keepCloaked: true);
            return h;
        }
        finally { suppressBackdropSync = false; }
    }

    internal void EnsureAboveDesktopWithoutActivating()
    {
        if (Handle == 0 || !IsVisible) return;
        if (WindowState == WindowState.Minimized || Native.IsIconic(Handle))
        {
            Native.ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        }
        if (Topmost)
            Native.DeferWindowPosAsync(Handle, Native.TopmostInsertAfter(Handle), 0, 0, 0, 0, 0x0001 | 0x0002);
        else
            Native.DeferWindowPosAsync(Handle, 0 /* HWND_TOP */, 0, 0, 0, 0, 0x0001 | 0x0002);
        SyncVisibleBackdrop();
    }

    internal void SyncBackdropOrder()
    {
        if (Handle != 0 && IsVisible) SyncVisibleBackdrop();
    }

    internal void ApplyTopmost(bool topmost)
    {
        bool wasSuppressed = suppressBackdropSync;
        suppressBackdropSync = true;
        try
        {
            if (!topmost)
            {
                retiringGlass?.Sync(false);
                hostGlass?.LowerFromTopmost();
            }
            if (Topmost != topmost) Topmost = topmost;
            if (Handle != 0)
            {
                bool actualTopmost = (Native.GetWindowLongPtr(Handle, -20).ToInt64() & 0x8) != 0;
                if (actualTopmost != topmost)
                    Native.DeferWindowPosAsync(Handle, topmost ? Native.TopmostInsertAfter(Handle) : new nint(-2), 0, 0, 0, 0, 0x0001 | 0x0002);
            }
        }
        finally { suppressBackdropSync = wasSuppressed; }
        if (IsVisible) SyncVisibleBackdrop();
    }

    internal void BringToFront()
    {
        if (Handle == 0) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (Topmost)
            Native.DeferWindowPosAsync(Handle, Native.TopmostInsertAfter(Handle), 0, 0, 0, 0, 0x0001 | 0x0002);
        else
            Native.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0200);
        Native.SetForegroundWindow(Handle);
        Activate();
        if (IsVisible) SyncVisibleBackdrop();
    }

    public void Place(int x, int y)
    {
        if (Topmost)
            Native.DeferWindowPosAsync(Handle, Native.TopmostInsertAfter(Handle), x, y, 0, 0, 0x0001);
        else
            Native.DeferWindowPosAsync(Handle, 0, x, y, 0, 0, 0x0001 | 0x0004);
    }
}

internal sealed class SmoothScrollViewer : ScrollViewer
{
    internal void StopWheel() => CancelWheel();
    void ApplyOffset(double value)
    {
        if (Content is DrawerScrollViewport view) view.SetVerticalOffset(value);
        else ScrollToVerticalOffset(value);
    }

    internal void SetImmediateOffset(double value)
    {
        CancelWheel();
        silentOffset = Math.Clamp(value, 0, ScrollableHeight);
        ApplyOffset(value);
        target = appliedOffset = VerticalOffset;
    }

    double target, wheelStart, appliedOffset;
    double? silentOffset;
    long wheelStartTime;
    TimeSpan? lastWheelFrame;
    bool wheeling, dragging;
    internal bool IsScrolling => wheeling || dragging;
    int fadeToken;
    double barOpacityTarget;
    double barInset;
    readonly TranslateTransform barPosition = new();
    System.Windows.Controls.Primitives.ScrollBar? bar;
    readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(1) };

    internal void PlaceOverlayBar(double inset) { barInset = inset; AlignOverlayBar(); }

    void AlignOverlayBar()
    {
        if (bar == null || bar.ActualWidth <= 0 || !IsAncestorOf(bar)) return;
        double center = bar.TranslatePoint(new Point(bar.ActualWidth / 2, 0), this).X - barPosition.X;
        barPosition.X = ActualWidth - barInset - center;
    }

    public SmoothScrollViewer()
    {
        Loaded += (_, _) =>
        {
            ApplyTemplate();
            var next = Template?.FindName("PART_VerticalScrollBar", this) as System.Windows.Controls.Primitives.ScrollBar;
            if (next == null || ReferenceEquals(next, bar)) return;
            bar = next; bar.Opacity = 0; bar.IsHitTestVisible = false;
            bar.RenderTransform = barPosition;
            bar.SizeChanged += (_, _) => AlignOverlayBar();
            AlignOverlayBar();
            System.Windows.Automation.AutomationProperties.SetName(bar, "内容滚动条");
            bar.MouseEnter += (_, _) => Reveal();
            bar.MouseLeave += (_, _) => Arm();
            bar.AddHandler(System.Windows.Controls.Primitives.Thumb.DragStartedEvent, new System.Windows.Controls.Primitives.DragStartedEventHandler((_, _) => { dragging = true; CancelWheel(); Reveal(); }));
            bar.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent, new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, _) => { dragging = false; target = VerticalOffset; Arm(); }));
        };
        hide.Tick += (_, _) =>
        {
            hide.Stop();
            if (bar == null || bar.IsMouseOver || dragging) return;
            barOpacityTarget = 0;
            var token = ++fadeToken;
            var animation = new DoubleAnimation(0, TimeSpan.FromMilliseconds(Anim.Allowed ? 220 : 0));
            animation.Completed += (_, _) => { if (token == fadeToken && bar != null) bar.IsHitTestVisible = false; };
            bar.BeginAnimation(OpacityProperty, animation);
        };
        SizeChanged += (_, _) => AlignOverlayBar();
        PreviewMouseMove += (_, e) =>
        {
            var point = e.GetPosition(this);
            if (ScrollableHeight > 0 && new Rect(RenderSize).Contains(point) && Math.Abs(point.X - (ActualWidth - barInset)) <= 9) Reveal();
        };
        ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) <= .01) return;
            bool restored = silentOffset is { } offset && Math.Abs(VerticalOffset - offset) < .1;
            silentOffset = null;
            if (!restored && Math.Abs(e.ExtentHeightChange) <= .01 && Math.Abs(e.ViewportHeightChange) <= .01) Reveal();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideOverlay(); };
        Unloaded += (_, _) => HideOverlay();
    }

    void HideOverlay()
    {
        hide.Stop(); dragging = false; CancelWheel(); fadeToken++; barOpacityTarget = 0;
        if (bar != null) { bar.BeginAnimation(OpacityProperty, null); bar.Opacity = 0; bar.IsHitTestVisible = false; }
    }

    void Arm() { hide.Stop(); if (!dragging && bar?.IsMouseOver != true) hide.Start(); }

    void Reveal()
    {
        if (bar == null || ScrollableHeight <= 0 || !IsVisible) return;
        double opacity = bar.IsMouseOver || dragging ? .92 : .66;
        if (opacity != barOpacityTarget)
        {
            barOpacityTarget = opacity;
            fadeToken++;
            bar.IsHitTestVisible = true;
            bar.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(Anim.Allowed ? 110 : 0)));
        }
        Arm();
    }

    void CancelWheel()
    {
        if (wheeling) CompositionTarget.Rendering -= RenderWheel;
        wheeling = false;
        target = appliedOffset = VerticalOffset;
        lastWheelFrame = null;
    }

    void RenderWheel(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame || lastWheelFrame == frame.RenderingTime) return;
        lastWheelFrame = frame.RenderingTime;
        double fraction = Math.Min(1, Stopwatch.GetElapsedTime(wheelStartTime).TotalMilliseconds / 170);
        appliedOffset = wheelStart + (target - wheelStart) * Anim.EaseOut(fraction);
        ApplyOffset(appliedOffset);
        if (fraction < 1) return;
        CompositionTarget.Rendering -= RenderWheel;
        wheeling = false;
        lastWheelFrame = null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!ApplyWheel(e.Delta)) { base.OnMouseWheel(e); return; }
        e.Handled = true;
    }

    internal bool ApplyWheel(int delta)
    {
        if (ScrollableHeight <= 0) return false;
        silentOffset = null;
        wheelStart = wheeling ? appliedOffset : VerticalOffset;
        if (!wheeling || Math.Abs(target - wheelStart) > 300) target = wheelStart;
        target = Math.Clamp(target - delta * .85, 0, ScrollableHeight);
        if (!Anim.Allowed) { double next = target; CancelWheel(); ApplyOffset(next); }
        else if (Math.Abs(target - wheelStart) > .001)
        {
            wheelStartTime = Stopwatch.GetTimestamp();
            if (!wheeling)
            {
                appliedOffset = VerticalOffset;
                wheeling = true;
                CompositionTarget.Rendering += RenderWheel;
            }
        }
        else CancelWheel();
        Reveal();
        return true;
    }
}
