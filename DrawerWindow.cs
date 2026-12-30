using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace MacDrawer;

internal sealed class DrawerWindow : GlassWindow
{
    readonly Controller owner;
    readonly StackPanel groups = new();
    readonly TextBox search;
    readonly TextBlock count = Theme.Text("", 12, true);
    readonly TextBlock placeholder;
    readonly Dictionary<string, RadioButton> modes = new();
    readonly Dictionary<string, System.Windows.Shapes.Path> modeGlyphs = new();
    readonly Button pinBtn, addFileBtn;
    readonly StackPanel actionsPanel;
    readonly SmoothScrollViewer scroll;
    readonly Grid main = new();
    readonly Grid surfaceRoot = new();
    readonly FolderOverlay folderOverlay;
    readonly Grid stage = new() { ClipToBounds = false };
    readonly Grid motionRoot = new();
    readonly SoftContour contour = new();
    readonly DockPanel toolbar, footer;
    readonly Border gap1, gap2, gap3;
    readonly Border segment, searchChrome;
    readonly Grid searchHost;

    readonly DispatcherTimer scrollIdle = new(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(260) };
    sealed record ScrollAnchor(string[] Order, int Index, double Inset, double Offset);
    ScrollAnchor? unfilteredAnchor, pendingAnchor;
    string renderedQuery = "";
    bool anchorQueued, windowClosed;
    bool? lastPinVisualLocked, lastPinVisualDark;
    Layout? appliedLayout;
    double appliedScale;
    bool windowRectCached;
    Native.Rect cachedWindowRect;

    readonly HashSet<string> selected = new(StringComparer.Ordinal);
    readonly Dictionary<string, Border> tiles = new(StringComparer.Ordinal);
    readonly List<Entry> visibleOrder = new();
    bool renderedListView, renderedCustomIconSize;
    double renderedUnit, renderedScale, renderedIconSize;
    Entry? anchor;
    bool updating;
    string? cursorId;

    internal Button PinButton => pinBtn;
    internal Button AddFileButton => addFileBtn;
    internal SmoothScrollViewer Scroller => scroll;
    internal override double MaterialInset => SoftContour.Pad;
    internal double PanelWidth => Math.Max(0, Width - 2 * MaterialInset);
    internal double PanelHeight => Math.Round(owner.Layout.DrawerHeight * owner.Scale) / owner.Scale;
    protected override double MaterialHeight => PanelHeight;
    internal bool TextInputActive => search.IsKeyboardFocusWithin || folderOverlay.IsEditingTitle;
    internal FolderOverlay FolderView => folderOverlay;
    internal int SelectedCount => selected.Count;
    internal IReadOnlyList<Entry> Selection => visibleOrder.Where(e => selected.Contains(e.Id)).ToList();
    internal bool IsSelected(Entry e) => selected.Contains(e.Id);
    internal int RenderedItemCount => visibleOrder.Count;
    internal double ScrollOffset => scroll.VerticalOffset;

    internal void InvalidateWindowRectCache() => windowRectCached = false;

    internal Native.Rect BodyBounds
    {
        get
        {
            if (!windowRectCached && Handle != 0 && Native.GetWindowRect(Handle, out var wr))
            {
                cachedWindowRect = wr;
                windowRectCached = true;
            }
            var r = cachedWindowRect;
            int p = (int)Math.Round(MaterialInset * owner.Scale);
            r.Left += p; r.Top += p; r.Right -= p; r.Bottom -= p;
            return r;
        }
    }

    public override bool Contains(Native.Point p) => IsVisible && BodyBounds.Contains(p);

    internal void ResetMotionVisual()
    {
        motionRoot.Opacity = 1.0;
        SetBackdropPose(1.0, 0.0, 1.0);
    }

    internal void UpdatePinVisual()
    {
        bool locked = owner.DrawerPinned;
        bool dark = Theme.Dark;
        if (lastPinVisualLocked == locked && lastPinVisualDark == dark) return;
        lastPinVisualLocked = locked;
        lastPinVisualDark = dark;
        var pinInk = locked
            ? new SolidColorBrush(dark ? Colors.White : Color.FromRgb(17, 24, 39))
            : Theme.Ink;
        pinBtn.Content = Theme.Glyph("M8,3 H16 L15,10 L19,14 H5 L9,10 Z M12,14 V22", 17, pinInk);
        if (locked)
        {
            pinBtn.Background = new SolidColorBrush(dark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0));
            pinBtn.BorderBrush = Brushes.Transparent;
            pinBtn.BorderThickness = new Thickness(0);
            pinBtn.Opacity = 1;
            pinBtn.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1.5, Opacity = 0.35, Color = Colors.Black };
            Theme.Tip(pinBtn, "取消固定抽屉");
        }
        else
        {
            pinBtn.Background = Brushes.Transparent;
            pinBtn.BorderBrush = Brushes.Transparent;
            pinBtn.BorderThickness = new Thickness(0);
            pinBtn.Opacity = .72;
            pinBtn.Effect = null;
            Theme.Tip(pinBtn, "固定抽屉（防止点击外部自动收起）");
        }
    }

    public DrawerWindow(Controller c) : base(interactive: true)
    {
        owner = c;
        Title = "MacDrawer 桌面抽屉";
        PreviewMouseDown += (_, _) => DismissTileTip();
        DragEnter += (_, _) => owner.SettleDrawerMotion();

        var l = c.Layout;
        for (var i = 0; i < 7; i++) main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions[4].Height = new GridLength(1, GridUnitType.Star);
        main.Margin = new Thickness(l.Chrome, l.DrawerPadTop, l.Chrome, l.DrawerPadBottom);

        toolbar = new DockPanel { Height = l.ToolbarHeight };
        var switcher = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (name, data, tip) in new[] { ("自定义", Theme.GList, "自定义顺序 · 可拖拽排序"), ("按类型", "M3.8,4.4 H9.6 V10.2 H3.8 Z M14.4,4.4 H20.2 V10.2 H14.4 Z M3.8,13.8 H9.6 V19.6 H3.8 Z M14.4,13.8 H20.2 V19.6 H14.4 Z", "按类型分组"), ("首字母", "M6.4,19 L12,5 L17.6,19 M8.8,14.2 L15.2,14.2", "按首字母分组") })
        {
            var glyph = Theme.Glyph(data, 16, Theme.Muted, 1.6);
            var radio = new RadioButton { Style = Theme.Style("Segment"), GroupName = "MacDrawerMode", Content = glyph, Tag = name };
            Theme.Tip(radio, tip);
            System.Windows.Automation.AutomationProperties.SetName(radio, tip);
            radio.Checked += (_, _) => { if (updating) return; c.Store.Data.Mode = name; c.Save(); Render(); c.Position(); UpdateModeVisuals(); };
            radio.MouseEnter += (_, _) => glyph.Stroke = Theme.Ink;
            radio.MouseLeave += (_, _) => { if (radio.IsChecked != true) glyph.Stroke = Theme.Muted; };
            modes[name] = radio; modeGlyphs[name] = glyph; switcher.Children.Add(radio);
        }
        segment = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(1),
            Child = switcher,
            HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(1)
        };
        segment.SetResourceReference(Border.BackgroundProperty, "FillSoft");
        segment.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        DockPanel.SetDock(segment, Dock.Left);
        toolbar.Children.Add(segment);
        Grid.SetRow(toolbar, 0);
        main.Children.Add(toolbar);

        gap1 = new Border { Height = 0 };
        Grid.SetRow(gap1, 1);
        main.Children.Add(gap1);

        search = new TextBox { Style = Theme.Style("SearchEditor"), Padding = new Thickness(0, 0, 30, 0), Height = l.SearchHeight, FontSize = 13, BorderThickness = new Thickness(0) };
        search.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "搜索应用和文件");
        var magnifier = Theme.Glyph(Theme.GSearch, 14, Theme.Faint, 1.6);
        var magnifierHost = new Border { Width = 38, Child = magnifier, IsHitTestVisible = false };
        placeholder = Theme.Text("搜索", 13, true);
        placeholder.Margin = new Thickness(2, 0, 0, 0); placeholder.IsHitTestVisible = false; placeholder.Opacity = .72;
        var fieldGrid = new Grid();
        fieldGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        fieldGrid.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(magnifierHost, 0); fieldGrid.Children.Add(magnifierHost);
        Grid.SetColumn(search, 1); fieldGrid.Children.Add(search);
        Grid.SetColumn(placeholder, 1); fieldGrid.Children.Add(placeholder);
        searchHost = new Grid { Height = l.SearchHeight, Width = 250, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 0, 0, 0) };
        searchChrome = new Border { CornerRadius = new CornerRadius(9), Background = Theme.FillSoft, BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1) };
        searchHost.Children.Add(searchChrome);
        void SearchState()
        {
            searchChrome.Background = search.IsKeyboardFocusWithin || searchHost.IsMouseOver ? Theme.FillHover : Theme.FillSoft;
            searchChrome.BorderBrush = search.IsKeyboardFocusWithin ? Theme.FocusEdge : Brushes.Transparent;
        }
        search.IsKeyboardFocusWithinChanged += (_, _) => { SearchState(); if (IsVisible && !owner.DrawerClosing) owner.UpdateModalRegions(); };
        searchHost.MouseEnter += (_, _) => SearchState();
        searchHost.MouseLeave += (_, _) => SearchState();
        search.GotKeyboardFocus += (_, _) => { if (!owner.DrawerClosing) owner.SettleDrawerMotion(); };
        search.PreviewMouseLeftButtonDown += (_, _) => owner.SettleDrawerMotion();
        searchHost.Children.Add(fieldGrid);
        Theme.Tip(search, "搜索名称或路径");
        search.TextChanged += (_, _) =>
        {
            placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (search.Text.Length > 0 && folderOverlay?.IsOpenOrAnimating == true) folderOverlay.Close();
            Render();
        };
        var clear = new Button { Style = Theme.Style("IconButton"), Width = 26, Height = 26, Content = Theme.Glyph(Theme.GClose, 10, Theme.Muted), HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
        clear.Click += (_, _) => search.Clear();
        search.TextChanged += (_, _) => clear.Visibility = search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Theme.Tip(clear, "清除搜索");
        searchHost.Children.Add(clear);

        var viewBtn = new Button { Style = Theme.Style("IconButton"), Content = Theme.Glyph(Theme.GList, 15, Theme.Ink), Margin = new Thickness(8, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(viewBtn, "切换列表和网格");
        Theme.Tip(viewBtn, "列表 / 网格");
        viewBtn.Click += (_, _) => { c.Store.Data.ListView = !c.Store.Data.ListView; c.Save(); Render(); };
        DockPanel.SetDock(viewBtn, Dock.Left);
        toolbar.Children.Add(viewBtn);
        toolbar.Children.Add(searchHost);

        gap2 = new Border { Height = 16 * l.Unit };
        Grid.SetRow(gap2, 3);
        main.Children.Add(gap2);

        scroll = new SmoothScrollViewer
        {
            Style = Theme.Style("Overlay"),
            Content = new DrawerScrollViewport(groups),
            CanContentScroll = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = true,
            FocusVisualStyle = null,
            Padding = new Thickness(0)
        };
        Grid.SetRow(scroll, 4);
        main.Children.Add(scroll);

        SourceInitialized += (_, _) => HwndSource.FromHwnd(Handle).AddHook((nint h, int message, nint wp, nint lp, ref bool handled) =>
        {
            if (message == 0x0112 /* WM_SYSCOMMAND */ && (wp.ToInt64() & 0xFFF0) == 0xF020 /* SC_MINIMIZE */ && owner.DrawerPinned)
            {
                handled = true;
                return 0;
            }
            if (message is 0x47 or 0x03 or 0x05) windowRectCached = false;
            if (message == 0x84 && !AllowsTransparency)
            {
                if (IsGenieSuppressed) { handled = true; return -1; }
                var screenPoint = new Native.Point(unchecked((short)lp.ToInt64()), unchecked((short)(lp.ToInt64() >> 16)));
                if (!Contains(screenPoint)) { handled = true; return -1; }
            }
            if (message == 0x20A && !owner.InternalDragging && !owner.MenuOpen && Mouse.Captured == null && IsActive && Surface != null)
            {
                if (folderOverlay?.IsOpen == true)
                {
                    if (folderOverlay.HandleMouseWheel(unchecked((short)(wp.ToInt64() >> 16)))) handled = true;
                    return 0;
                }
                Native.GetCursorPos(out var p);
                if (Native.GetWindowRect(Handle, out var r))
                {
                    var bounds = scroll.TransformToAncestor(Surface).TransformBounds(new Rect(scroll.RenderSize));
                    var local = new Point((p.X - r.Left) / owner.Scale - MaterialInset, (p.Y - r.Top) / owner.Scale - MaterialInset);
                    if (bounds.Contains(local) && scroll.ApplyWheel(unchecked((short)(wp.ToInt64() >> 16)))) handled = true;
                }
            }
            if (message == 0x007B && lp == -1 && TryKeyboardMenu()) handled = true;
            return 0;
        });
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && owner.DrawerPinned && IsVisible)
                Dispatcher.BeginInvoke(DispatcherPriority.Send, EnsureAboveDesktopWithoutActivating);
        };

        gap3 = new Border { Height = 10 * l.Unit };
        Grid.SetRow(gap3, 5);
        main.Children.Add(gap3);

        footer = new DockPanel { Height = l.FooterHeight, LastChildFill = true };
        actionsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        addFileBtn = new Button { Style = Theme.Style("IconButton"), Width = 30, Height = 30, Content = Theme.Glyph(Theme.GPlus, 17, Theme.Ink, 1.6), Margin = new Thickness(3, 0, 0, 0), Opacity = .72, FocusVisualStyle = null };
        addFileBtn.MouseEnter += (_, _) => addFileBtn.Opacity = 1;
        addFileBtn.MouseLeave += (_, _) => addFileBtn.Opacity = .72;
        addFileBtn.Click += (_, _) => c.PickFiles();
        Theme.Tip(addFileBtn, "添加文件或程序入口");
        System.Windows.Automation.AutomationProperties.SetName(addFileBtn, "添加入口");

        pinBtn = new Button { Style = Theme.Style("IconButton"), Width = 30, Height = 30, FocusVisualStyle = null, Content = Theme.Glyph("M8,3 H16 L15,10 L19,14 H5 L9,10 Z M12,14 V22", 17, Theme.Ink) };
        pinBtn.MouseEnter += (_, _) => { if (!c.DrawerPinned) pinBtn.Opacity = 1; };
        pinBtn.MouseLeave += (_, _) => { if (!c.DrawerPinned) pinBtn.Opacity = .72; };
        System.Windows.Automation.AutomationProperties.SetName(pinBtn, "固定抽屉");
        pinBtn.Click += (_, _) => c.TogglePin();
        UpdatePinVisual();

        actionsPanel.Children.Add(pinBtn);
        actionsPanel.Children.Add(addFileBtn);
        DockPanel.SetDock(actionsPanel, Dock.Right);
        footer.Children.Add(actionsPanel);
        footer.Children.Add(count);
        Grid.SetRow(footer, 6);
        main.Children.Add(footer);

        folderOverlay = new FolderOverlay(c, this, main);
        surfaceRoot.Children.Add(main);
        surfaceRoot.Children.Add(folderOverlay);
        Surface = new CoverageBorder { Child = surfaceRoot, CornerRadius = new CornerRadius(MaterialRadius), BorderThickness = new Thickness(0) };
        Surface.SetResourceReference(Border.BackgroundProperty, "DrawerGlassSurface");
        Surface.SnapsToDevicePixels = false;
        Surface.SizeChanged += (_, _) => folderOverlay.OnSurfaceResized();
        Theme.Changed += OnDrawerThemeChanged;

        var marqueeBox = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromArgb(38, 0, 120, 212)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0, 120, 212)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            IsHitTestVisible = false
        };
        var marqueeCanvas = new Canvas { IsHitTestVisible = false };
        marqueeCanvas.Children.Add(marqueeBox);

        stage.Children.Add(Surface);
        stage.Children.Add(marqueeCanvas);
        stage.Margin = new Thickness(MaterialInset);
        motionRoot.Children.Add(contour);
        motionRoot.Children.Add(stage);
        Content = motionRoot;
        AllowDrop = true;

        tileTipDelay.Tick += (_, _) => ShowTileTip();
        PreviewDragEnter += (_, _) => DismissTileTip();
        Deactivated += (_, _) => { DismissTileTip(); c.RequestDrawerFocusCheck(); };

        ShellDrop? desktopDrop = null;
        void EndDesktopDrop() { desktopDrop?.Dispose(); desktopDrop = null; if ((Native.GetAsyncKeyState(1) & 0x8000) == 0) c.SetExternalFileDrag(false); UpdateFooter(); }
        void DesktopDrag(DragEventArgs a, bool enter)
        {
            if (a.Handled || a.Data.GetDataPresent("MacDrawer.Entry") && ((uint)a.KeyStates & 12) == 0) return;
            if (!a.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (a.Data.GetDataPresent(DataFormats.Bitmap))
                {
                    c.SetExternalFileDrag(true);
                    a.Effects = DragDropEffects.Copy;
                    ShowFileStatus("松手保存图片到桌面");
                    a.Handled = true;
                }
                return;
            }
            if (!a.Data.GetDataPresent("MacDrawer.Entry"))
            {
                c.SetExternalFileDrag(true);
                a.Effects = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
                if (a.Effects == DragDropEffects.None) { UpdateFooter(); a.Handled = true; return; }
                bool copy = a.Effects == DragDropEffects.Copy;
                a.Effects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
                ShowFileStatus(copy ? "松手复制到桌面" : "松手移动到桌面");
                a.Handled = true;
                return;
            }
            var dest = c.OverrideDesktopFolder ?? Desktop.UserFolder;
            if (desktopDrop == null) { desktopDrop = new ShellDrop(dest, (string[])a.Data.GetData(DataFormats.FileDrop)); enter = true; }
            Native.GetCursorPos(out var p);
            a.Effects = (DragDropEffects)(enter ? desktopDrop.Enter((uint)a.KeyStates, p, (uint)a.AllowedEffects) : desktopDrop.Over((uint)a.KeyStates, p, (uint)a.AllowedEffects));
            a.Handled = true;
        }
        DragEnter += (_, a) => DesktopDrag(a, true);
        DragOver += (_, a) => DesktopDrag(a, false);
        DragLeave += (_, _) => EndDesktopDrop();
        Unloaded += (_, _) => EndDesktopDrop();
        Drop += (_, a) =>
        {
            if (a.Handled) return;
            if (a.Data.GetDataPresent("MacDrawer.Entry") && ((uint)a.KeyStates & 12) == 0) return;
            if (a.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (!a.Data.GetDataPresent("MacDrawer.Entry"))
                {
                    var effect = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
                    var target = FindTile(a.OriginalSource as DependencyObject)?.Tag as Entry;
                    a.Effects = target is { IsAppFolder: true }
                        ? c.CommitExternalFileDropToFolder(target.Id, a.Data, effect)
                        : c.CommitExternalFileDrop(a.Data, effect);
                    a.Handled = true;
                    EndDesktopDrop();
                    return;
                }
                var wasBusy = c.Busy;
                c.BeginInternalDropProtection();
                try
                {
                    var targetDir = c.OverrideDesktopFolder ?? Desktop.UserFolder;
                    if (desktopDrop == null) { desktopDrop = new ShellDrop(targetDir, (string[])a.Data.GetData(DataFormats.FileDrop)); Native.GetCursorPos(out var ep); desktopDrop.Enter((uint)a.KeyStates, ep, (uint)a.AllowedEffects); }
                    Native.GetCursorPos(out var p);
                    c.Busy = true;
                    a.Effects = (DragDropEffects)desktopDrop.Drop((uint)a.KeyStates, p, (uint)a.AllowedEffects);
                    a.Handled = true;
                    c.SyncDesktopNow();
                }
                finally { EndDesktopDrop(); c.SetExternalFileDrag(false); c.EndInternalDropProtection(true); c.Busy = wasBusy; }
                return;
            }
            if (a.Data.GetDataPresent(DataFormats.Bitmap))
            {
                bool ok = c.SaveDroppedBitmapToDesktop(a.Data);
                a.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
                a.Handled = true;
                EndDesktopDrop();
            }
        };

        PreviewKeyDown += OnKey;
        PreviewKeyUp += OnGridKeyUp;
        PreviewMouseLeftButtonDown += (_, a) =>
        {
            if (folderOverlay.IsOpenOrAnimating &&
                FindTile(a.OriginalSource as DependencyObject)?.Tag is Entry { IsAppFolder: true } folder &&
                folderOverlay.HandlePresentationPress(onDimmer: false, folder.Id))
            {
                a.Handled = true;
                return;
            }
            for (var hit = a.OriginalSource as DependencyObject; hit != null;
                hit = hit is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit))
            {
                if (hit == scroll || hit == searchHost || hit is ButtonBase) return;
                if (hit != Surface) continue;
                owner.Tiles.ClearDoubleClickState();
                ClearSelection();
                break;
            }
        };
        PreviewMouseRightButtonDown += (_, _) => Native.SuppressAppStartingCursor();
        PreviewMouseRightButtonUp += (_, _) => Native.RestoreSystemCursors();
        scroll.IsKeyboardFocusedChanged += (_, _) => { if (!scroll.IsKeyboardFocused) pendingFileKey = Key.None; ApplySelectionVisuals(); };

        bool marqueeActive = false; Point marqueeStart = default; IDisposable? marqueeInteraction = null;
        static bool IsScrollBarHit(DependencyObject? d) { while (d != null) { if (d is System.Windows.Controls.Primitives.ScrollBar) return true; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d); } return false; }
        void EndMarquee()
        {
            if (!marqueeActive) return;
            marqueeActive = false;
            marqueeInteraction?.Dispose(); marqueeInteraction = null;
            marqueeBox.Visibility = Visibility.Collapsed;
            if (scroll.IsMouseCaptured) scroll.ReleaseMouseCapture();
            if (selected.Count > 0) FocusGrid();
        }
        scroll.PreviewMouseLeftButtonDown += (_, a) =>
        {
            var posInScroll = a.GetPosition(scroll);
            bool insideGrid = posInScroll.X >= 0 && posInScroll.Y >= 0 && posInScroll.X <= scroll.ViewportWidth && posInScroll.Y <= scroll.ViewportHeight;
            if (insideGrid && FindTile(a.OriginalSource as DependencyObject) == null && !IsScrollBarHit(a.OriginalSource as DependencyObject))
            {
                owner.Tiles.ClearDoubleClickState();
                ClearSelection(); Keyboard.ClearFocus();
                marqueeStart = a.GetPosition(stage);
                marqueeActive = scroll.CaptureMouse();
                if (marqueeActive) marqueeInteraction = c.HoldDrawerInteraction();
            }
        };
        scroll.PreviewMouseMove += (_, a) =>
        {
            if (!marqueeActive || a.LeftButton != MouseButtonState.Pressed) return;
            var cur = a.GetPosition(stage);
            double x = Math.Min(marqueeStart.X, cur.X), y = Math.Min(marqueeStart.Y, cur.Y);
            double w = Math.Abs(cur.X - marqueeStart.X), h = Math.Abs(cur.Y - marqueeStart.Y);
            if (w < 5 && h < 5) return;
            marqueeBox.Width = w; marqueeBox.Height = h;
            Canvas.SetLeft(marqueeBox, x); Canvas.SetTop(marqueeBox, y);
            marqueeBox.Visibility = Visibility.Visible;
            var rect = new Rect(x, y, w, h);
            selected.Clear();
            foreach (var entry in visibleOrder)
            {
                if (!tiles.TryGetValue(entry.Id, out var tile) || tile.ActualWidth <= 0) continue;
                var tl = tile.TransformToAncestor(stage).Transform(new Point(0, 0));
                if (new Rect(tl, new Size(tile.ActualWidth, tile.ActualHeight)).IntersectsWith(rect))
                {
                    selected.Add(entry.Id);
                    anchor ??= entry;
                    cursorId = entry.Id;
                }
            }
            ApplySelectionVisuals();
        };
        scroll.PreviewMouseLeftButtonUp += (_, _) => EndMarquee();
        scroll.LostMouseCapture += (_, _) => EndMarquee();
        IsVisibleChanged += (_, _) => { if (!IsVisible) { PointerSort.CancelActive(); CloseFolderImmediate(); DismissTileTip(); EndMarquee(); } };
        Closing += (_, _) => { PointerSort.CancelActive(); CloseFolderImmediate(); };

        var background = new ContextMenu();
        background.Opened += (_, _) =>
        {
            owner.NotifyWpfMenuOpened(background); background.Items.Clear();
            void Add(string label, string? hint, Action action, bool enabled = true)
            {
                var item = new MenuItem { Header = MenuHeader(label, hint), IsEnabled = enabled };
                item.Click += (_, _) => action();
                background.Items.Add(item);
            }
            Add("粘贴到桌面", "Ctrl+V", c.PasteToDesktop, c.CanPaste);
            Add("全选", "Ctrl+A", SelectAll, visibleOrder.Count > 0);
            background.Items.Add(new Separator());
            Add("刷新", "F5", () => c.RefreshDesktop());
            Add("添加文件夹…", null, c.PickFolder);
            Add("添加文件或程序…", null, c.PickFiles);
            background.Items.Add(new Separator());
            Add("设置…", null, c.Settings);
        };
        background.Closed += (_, _) => owner.NotifyWpfMenuClosed(background);
        ContextMenu = background;
        ContextMenuOpening += (_, a) =>
        {
            if (a.Handled) return;
            a.Handled = true;
            if (PointerSort.Active != null || owner.InternalDragging) return;
            if (a.CursorLeft < 0 && a.CursorTop < 0 && TryKeyboardMenu()) return;
            c.MenuOpen = true;
            Dispatcher.BeginInvoke(() => { if (IsVisible && !c.DrawerClosing) c.ShowDesktopBackground(); else c.MenuOpen = false; });
        };

        DpiChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, this)) return;
            InvalidateDpiCache();
            owner.RequestDisplayRefresh("drawer-dpi");
        };
        Native.DropPreviewHelper.AttachWindow(this, () => EndDesktopDrop());
        scroll.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) <= .01) return;
            DismissTileTip();
            scrollIdle.Stop();
            if (IsVisible) scrollIdle.Start();
        };
        scrollIdle.Tick += (_, _) => { scrollIdle.Stop(); c.ResumeDeferredDesktopSync(); };
        Closed += (_, _) => { windowClosed = true; scrollIdle.Stop(); Theme.Changed -= OnDrawerThemeChanged; };
        ApplyLayout();
    }

    internal void WarmStartup()
    {
        if (windowClosed) return;
        new WindowInteropHelper(this).EnsureHandle();
        PrepareForOpen(loadMissingSynchronously: false);
    }

    internal void EnsureIconsReady(bool loadMissingSynchronously)
    {
        double iconDip = owner.Store.Data.ListView ? owner.Layout.ListIcon : owner.Layout.DrawerIcon;
        foreach (var entry in visibleOrder)
        {
            if (!tiles.TryGetValue(entry.Id, out var tile)) continue;
            var view = FindIconHost(tile);
            if (view == null) continue;
            if (loadMissingSynchronously)
                owner.EnsureIconLoadedNow(entry.Path, iconDip);
            view.EnsureRendered(owner.Icon(entry.Path, iconDip));
        }
        EnsureSurfaceLayout();
    }

    static IconViewHost? FindIconHost(Border tile) =>
        tile.Child is StackPanel panel && panel.Children.Count > 0 && panel.Children[0] is Grid iconHost && iconHost.Children.Count > 0
            ? iconHost.Children[0] as IconViewHost : null;

    void EnsureSurfaceLayout()
    {
        if (Surface == null) return;
        var size = new Size(PanelWidth, PanelHeight);
        if (!Surface.IsMeasureValid || !Surface.IsArrangeValid)
        {
            Surface.Measure(size);
            Surface.Arrange(new Rect(size));
            Surface.UpdateLayout();
        }
    }

    static Grid MenuHeader(string label, string? hint)
    {
        var grid = new Grid { Width = 190, Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Theme.Text(label, 12.5));
        if (hint != null) { var right = Theme.Text(hint, 11, true); right.Opacity = .62; right.Margin = new Thickness(16, 0, 0, 0); Grid.SetColumn(right, 1); grid.Children.Add(right); }
        return grid;
    }

    internal static (double TileW, double GapX, double GridW, double Chrome) GridMetrics(Layout l, double scale)
    {
        double chrome = Math.Round(l.Chrome * scale) / scale;
        double panelW = Math.Round(l.DrawerWidth * scale) / scale;
        double innerW = Math.Max(0, panelW - 2 * chrome);
        int cols = Math.Max(1, l.Columns);
        double tileW = Math.Floor(l.DrawerTile * scale) / scale;
        double rawGap = cols > 1 ? Math.Floor(((innerW - l.ScrollReserve - cols * tileW) / (cols - 1)) * scale) / scale : 0;
        double gapX = Math.Max(0, rawGap);
        double gridW = cols * tileW + Math.Max(0, cols - 1) * gapX;
        return (tileW, gapX, gridW, chrome);
    }

    internal void InvalidateDisplayLayout() { appliedLayout = null; InvalidateDpiCache(); }

    public void ApplyLayout()
    {
        var l = owner.Layout;
        if (l == appliedLayout && owner.Scale == appliedScale) return;
        pendingAnchor ??= CaptureScrollAnchor();
        InvalidateDpiCache();
        appliedLayout = l; appliedScale = owner.Scale;
        Width = Math.Round(l.DrawerWidth * owner.Scale) / owner.Scale + 2 * MaterialInset;
        Height = PanelHeight + 2 * MaterialInset;
        if (Surface is CoverageBorder coverage) { coverage.CornerRadius = new CornerRadius(MaterialRadius); coverage.SampleScale(1); }
        if (Surface != null) { Surface.Width = PanelWidth; Surface.Height = PanelHeight; }
        contour.Shape(PanelWidth, PanelHeight, MaterialRadius, 1.0);
        var (tileW, gapX, gridW, chrome) = GridMetrics(l, owner.Scale);
        scroll.Height = l.GridHeight;
        main.Margin = new Thickness(chrome, l.DrawerPadTop, chrome, l.DrawerPadBottom);
        search.Height = l.SearchHeight;
        search.FontSize = placeholder.FontSize = Math.Clamp(13 * l.Unit, 13, 15);
        count.FontSize = Math.Clamp(12 * l.Unit, 12, 14);
        toolbar.Height = l.ToolbarHeight; searchHost.Height = l.SearchHeight; footer.Height = l.FooterHeight;
        gap1.Height = 0; gap2.Height = 16 * l.Unit; gap3.Height = 10 * l.Unit;
        double maxSearchW = Math.Max(0, PanelWidth - chrome * 2 - 210);
        searchHost.Width = Math.Min(Math.Max(180, tileW + gapX + l.DrawerIcon), maxSearchW);
        groups.Width = owner.Store.Data.ListView ? double.NaN : gridW;
        groups.HorizontalAlignment = owner.Store.Data.ListView ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        PlaceScrollChrome(gridW, tileW, chrome);
        folderOverlay?.Refresh();
        QueueAnchorRestore();
    }

    void PlaceScrollChrome(double gridWidth, double tileWidth, double chrome)
    {
        double innerRight = PanelWidth - chrome;
        bool listView = owner.Store.Data.ListView;
        double iconRight = listView ? innerRight - 12 : (PanelWidth + gridWidth - tileWidth + owner.Layout.DrawerIcon) / 2;
        double axis = Math.Round((PanelWidth + iconRight) * .5 * owner.Scale) / owner.Scale;
        scroll.PlaceOverlayBar(innerRight - axis);
        actionsPanel.Margin = new Thickness(0, 0, innerRight - (listView ? axis + addFileBtn.Width / 2 : iconRight), 0);
    }

    public void Prepare() { ApplyLayout(); Render(); }
    internal void PrepareForOpen(bool loadMissingSynchronously = true)
    {
        scroll.StopWheel();
        scrollIdle.Stop();
        ApplyLayout();
        RestoreScrollAnchor();
        EnsureIconsReady(loadMissingSynchronously);
    }

    internal void FinishScrollForClose()
    {
        scroll.StopWheel();
        scrollIdle.Stop();
        RestoreScrollAnchor();
    }

    ScrollAnchor? CaptureScrollAnchor(string? movedId = null)
    {
        if (visibleOrder.Count == 0) return null;
        double offset = scroll.VerticalOffset;
        if (offset < .01) return new ScrollAnchor(Array.Empty<string>(), 0, 0, 0);
        if (!groups.IsArrangeValid) return new ScrollAnchor(Array.Empty<string>(), 0, 0, offset);
        var order = visibleOrder.Where(e => e.Id != movedId).Select(e => e.Id).ToArray();
        double closest = double.PositiveInfinity;
        int index = 0; double inset = 0;
        for (int i = 0; i < order.Length; i++)
        {
            if (!TryTileY(order[i], out double y) || y + tiles[order[i]].ActualHeight <= 0) continue;
            if (y >= closest - .01) continue;
            closest = y; index = i; inset = y;
        }
        return new ScrollAnchor(order, index, inset, offset);
    }

    bool TryTileY(string id, out double y)
    {
        y = 0;
        if (!tiles.TryGetValue(id, out var tile) || tile.ActualHeight <= 0 || !scroll.IsAncestorOf(tile)) return false;
        y = tile.TransformToAncestor(scroll).Transform(new Point()).Y;
        return true;
    }

    void QueueAnchorRestore()
    {
        if (anchorQueued || pendingAnchor == null) return;
        anchorQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            anchorQueued = false;
            if (scroll.IsScrolling) { pendingAnchor = null; return; }
            RestoreScrollAnchor();
        }));
    }

    void RestoreScrollAnchor()
    {
        if (pendingAnchor is not { } a || windowClosed) return;
        pendingAnchor = null;
        EnsureSurfaceLayout();
        double offset = a.Offset;
        for (int distance = 0; distance < a.Order.Length; distance++)
        {
            int next = a.Index + distance, prior = a.Index - distance;
            if ((next < a.Order.Length && TryTileY(a.Order[next], out double y)) ||
                (prior >= 0 && TryTileY(a.Order[prior], out y)))
            {
                offset = scroll.VerticalOffset + y - a.Inset;
                break;
            }
        }
        scroll.SetImmediateOffset(Math.Clamp(offset, 0, scroll.ScrollableHeight));
        EnsureSurfaceLayout();
    }

    void UpdateModeVisuals()
    {
        updating = true;
        foreach (var (name, radio) in modes)
        {
            var active = name == owner.Store.Data.Mode;
            radio.IsChecked = active;
            if (modeGlyphs.TryGetValue(name, out var glyph)) glyph.Stroke = active ? Theme.Ink : Theme.Muted;
        }
        updating = false;
    }

    internal void FocusGrid() => scroll.Focus();
    public void FocusSearch() { owner.SettleDrawerMotion(); search.Focus(); }

    readonly DispatcherTimer tileTipDelay = new() { Interval = TimeSpan.FromMilliseconds(900) };
    readonly ToolTip tileTip = new() { Placement = PlacementMode.Mouse, StaysOpen = true, IsHitTestVisible = false, MaxWidth = 400 };
    Border? tipTile;
    Native.Point tipPointer;

    internal void DismissTileTip()
    {
        tileTipDelay.Stop();
        tileTip.IsOpen = false;
        tileTip.PlacementTarget = null;
        tipTile = null;
    }

    internal void TrackTileTip(Border tile)
    {
        if (!IsVisible || owner.DrawerAnimating || owner.InternalDragging || owner.ExternalFileDragActive || owner.MenuOpen || owner.Busy ||
            Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed ||
            !Native.GetCursorPos(out var cursor))
        {
            DismissTileTip();
            return;
        }
        if (tipTile == tile && Math.Abs(cursor.X - tipPointer.X) <= 2 && Math.Abs(cursor.Y - tipPointer.Y) <= 2) return;
        if (tipTile == tile && tileTip.IsOpen) return;
        DismissTileTip();
        tipTile = tile;
        tipPointer = cursor;
        tileTipDelay.Start();
    }

    void ShowTileTip()
    {
        tileTipDelay.Stop();
        if (tipTile is not { IsMouseOver: true, IsVisible: true, Tag: Entry entry } tile ||
            owner.InternalDragging || owner.ExternalFileDragActive || owner.Busy || owner.MenuOpen || owner.DrawerAnimating ||
            !Native.GetCursorPos(out var cursor) || Native.WindowFromPoint(cursor) != Handle ||
            Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
        {
            DismissTileTip();
            return;
        }
        var filename = entry.IsVirtual ? entry.Name : Path.GetFileName(entry.Path);
        var text = Theme.Text(string.IsNullOrEmpty(filename) ? entry.Name : filename, 12.5);
        text.MaxWidth = 360; text.TextWrapping = TextWrapping.Wrap;
        tileTip.Content = text;
        tileTip.PlacementTarget = tile;
        tileTip.IsOpen = true;
    }

    bool TryKeyboardMenu()
    {
        if (!scroll.IsKeyboardFocused) return false;
        if (!owner.MenuOpen && (cursorId ?? Selection.FirstOrDefault()?.Id) is string id && tiles.TryGetValue(id, out var tile)) OpenItemMenu(tile, true);
        return true;
    }

    internal void OpenItemMenu(Border tile, bool keyboard)
    {
        if (tile.Tag is not Entry entry || PointerSort.Active != null || owner.InternalDragging) return;
        owner.Tiles.ClearDoubleClickState();
        var selection = Selection;
        if (selection.Count == 0) selection = new[] { entry };
        bool useNativeMenu = selection.All(e => !e.IsAlias && !e.IsAppFolder && string.IsNullOrEmpty(e.FolderId)) &&
            (selection.Count == 1 || selection.All(e => !e.IsVirtual) && selection.Select(e => Path.GetDirectoryName(e.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1);
        owner.MenuOpen = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || !tile.IsLoaded || PointerSort.Active != null || owner.InternalDragging) { owner.MenuOpen = false; return; }
            if (useNativeMenu)
            {
                Native.Point? position = null;
                if (keyboard)
                {
                    owner.SettleDrawerMotion();
                    var p = tile.PointToScreen(new Point(tile.ActualWidth * .5, tile.ActualHeight));
                    position = new Native.Point((int)p.X, (int)p.Y);
                }
                owner.ShowNativeMenu(selection, position);
                if (IsActive && owner.TrackedContextWindows.Count == 0 && !owner.DrawerClosing) FocusGrid();
            }
            else if (tile.ContextMenu is ContextMenu menu)
            {
                menu.PlacementTarget = tile;
                menu.Placement = keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint;
                menu.IsOpen = true;
            }
            else owner.MenuOpen = false;
        });
    }

    internal void ClickSelect(Entry e, bool ctrl, bool shift)
    {
        cursorId = e.Id;
        if (shift && anchor != null)
        {
            var a = visibleOrder.FindIndex(x => x.Id == anchor.Id);
            var b = visibleOrder.FindIndex(x => x.Id == e.Id);
            if (a >= 0 && b >= 0)
            {
                if (!ctrl) selected.Clear();
                for (var i = Math.Min(a, b); i <= Math.Max(a, b); i++) selected.Add(visibleOrder[i].Id);
                ApplySelectionVisuals(); return;
            }
        }
        if (ctrl) { if (!selected.Remove(e.Id)) selected.Add(e.Id); }
        else { selected.Clear(); selected.Add(e.Id); }
        anchor = e;
        ApplySelectionVisuals();
    }

    internal void SelectOnly(Entry e) { selected.Clear(); selected.Add(e.Id); anchor = e; cursorId = e.Id; ApplySelectionVisuals(); }
    internal void SelectPaths(IReadOnlyList<string> paths, bool ensureVisible = true)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        selected.Clear(); anchor = null; cursorId = null;
        foreach (var e in visibleOrder)
            if (!e.IsVirtual && set.Contains(e.Path)) { selected.Add(e.Id); anchor ??= e; cursorId = e.Id; }
        ApplySelectionVisuals();
        if (ensureVisible && cursorId != null) EnsureVisible(cursorId);
    }

    internal void SelectAll() { selected.Clear(); foreach (var e in visibleOrder) selected.Add(e.Id); cursorId ??= visibleOrder.FirstOrDefault()?.Id; ApplySelectionVisuals(); }
    internal void ClearSelection()
    {
        bool hadVisual = selected.Count > 0;
        selected.Clear(); anchor = null; cursorId = null;
        if (hadVisual) ApplySelectionVisuals();
        else UpdateFooter();
    }

    internal Entry? DropTargetEntry { get; private set; }
    Border? dropTargetTile;
    Border? mergePreviewTile;
    Border? mergePreviewPlate;
    Entry? mergePreviewEntry;
    string? presentedFolderId;

    internal Entry? MergePreviewEntry => mergePreviewEntry;

    void OnDrawerThemeChanged()
    {
        if (windowClosed) return;
        foreach (var tile in tiles.Values)
        {
            if (tile.Tag is Entry e && e.IsAppFolder)
                RefreshFolderCoverTile(tile, e, owner.Store.Data.ListView ? owner.Layout.ListIcon : owner.Layout.DrawerIcon, tile == dropTargetTile);
        }
    }

    void RefreshFolderCoverTile(Border tile, Entry e, double iconSize, bool highlighted = false)
    {
        if (tile.Child is not StackPanel panel) return;
        var iconHost = panel.Children.OfType<Grid>().FirstOrDefault();
        if (iconHost == null) return;
        iconHost.Width = iconSize;
        iconHost.Height = iconSize;
        var plate = iconHost.Children.OfType<Border>().FirstOrDefault(b => b.Child is Canvas);
        if (plate != null)
            FolderCoverVisual.Update(plate, owner, e.Id, iconSize, highlighted);
        else
            iconHost.Children.Insert(0, FolderCoverVisual.Create(owner, e.Id, iconSize));
        iconHost.Tag = FolderCoverVisual.Signature(owner, e.Id, iconSize);
    }

    static void ScaleTileIcon(Border tile, double scale, bool reduced)
    {
        if (tile.Child is StackPanel panel && panel.Children.Count > 0 && panel.Children[0] is Grid icon && icon.RenderTransform is ScaleTransform st)
        {
            Anim.Retarget(st, ScaleTransform.ScaleXProperty, scale, reduced);
            Anim.Retarget(st, ScaleTransform.ScaleYProperty, scale, reduced);
        }
    }

    internal void SetMergePreviewTarget(Entry? target)
    {
        if (mergePreviewEntry?.Id == target?.Id && (target == null || mergePreviewTile != null)) return;
        if (mergePreviewTile != null && mergePreviewPlate != null)
        {
            if (mergePreviewPlate.Parent is Grid oldHost)
            {
                oldHost.Children.Remove(mergePreviewPlate);
                foreach (var view in oldHost.Children.OfType<IconViewHost>())
                    view.RenderTransform = Transform.Identity;
            }
            ScaleTileIcon(mergePreviewTile, 1.0, owner.Store.Data.ReducedMotion);
        }
        mergePreviewTile = null;
        mergePreviewPlate = null;
        mergePreviewEntry = target;

        if (target != null && !target.IsAppFolder && tiles.TryGetValue(target.Id, out var next) &&
            next.Child is StackPanel panel && panel.Children.Count > 0 && panel.Children[0] is Grid iconHost)
        {
            mergePreviewTile = next;
            double baseSide = Math.Max(24, Math.Min(iconHost.Width, iconHost.Height));
            double side = Math.Round(baseSide * 1.18);
            double pad = (side - baseSide) * 0.5;
            var scale = new ScaleTransform(owner.Store.Data.ReducedMotion ? 1.0 : 0.15, owner.Store.Data.ReducedMotion ? 1.0 : 0.15);
            var plate = new Border
            {
                Width = side,
                Height = side,
                Margin = new Thickness(-pad),
                CornerRadius = new CornerRadius(Math.Round(side * 0.25)),
                Background = FolderCoverVisual.CreateCoverFill(Theme.Dark, highlighted: true),
                BorderBrush = FolderCoverVisual.CreateCoverBorder(Theme.Dark, highlighted: true),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            iconHost.Children.Insert(0, plate);
            mergePreviewPlate = plate;
            foreach (var view in iconHost.Children.OfType<IconViewHost>())
            {
                view.RenderTransformOrigin = new Point(0.5, 0.5);
                var iconShrink = new ScaleTransform(owner.Store.Data.ReducedMotion ? 0.78 : 1.0, owner.Store.Data.ReducedMotion ? 0.78 : 1.0);
                view.RenderTransform = iconShrink;
                if (!owner.Store.Data.ReducedMotion)
                {
                    Anim.Retarget(iconShrink, ScaleTransform.ScaleXProperty, 0.78, false);
                    Anim.Retarget(iconShrink, ScaleTransform.ScaleYProperty, 0.78, false);
                }
            }
            if (!owner.Store.Data.ReducedMotion)
            {
                var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
                var animX = new System.Windows.Media.Animation.DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
                var animY = new System.Windows.Media.Animation.DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, animX);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, animY);
            }
        }
    }

    internal Entry? HitMergeTarget(Point surfacePoint, IReadOnlyCollection<string> draggedIds)
    {
        if (Surface == null || owner.Store.Data.ListView) return null;
        foreach (var entry in visibleOrder)
        {
            if (entry.IsAppFolder || draggedIds.Contains(entry.Id) || Controller.ResolveDirectoryTarget(entry) != null) continue;
            if (!tiles.TryGetValue(entry.Id, out var tile) || tile.ActualWidth <= 0 || tile.ActualHeight <= 0) continue;
            var topLeft = tile.TransformToAncestor(Surface).Transform(new Point(0, 0));
            var bounds = new Rect(topLeft, new Size(tile.ActualWidth, tile.ActualHeight));
            double cx = bounds.Left + bounds.Width * 0.5, cy = bounds.Top + bounds.Height * 0.42;
            if (Math.Abs(surfacePoint.X - cx) <= bounds.Width * 0.26 && Math.Abs(surfacePoint.Y - cy) <= bounds.Height * 0.26)
                return entry;
        }
        return null;
    }

    internal bool TryGetFolderPlateRect(string folderId, out Rect rect)
    {
        rect = default;
        if (Surface == null || !tiles.TryGetValue(folderId, out var tile) || tile.ActualWidth <= 0 || tile.ActualHeight <= 0)
            return false;
        FrameworkElement target = tile;
        if (tile.Child is StackPanel panel && panel.Children.Count > 0 && panel.Children[0] is Grid iconHost && iconHost.ActualWidth > 0)
            target = iconHost;
        // The backdrop scale is itself driven by folder progress. Endpoints use its resting coordinates.
        rect = target.TransformToAncestor(main).TransformBounds(new Rect(target.RenderSize));
        rect.Offset(VisualTreeHelper.GetOffset(main));
        return true;
    }

    internal string? HitFolderCover(Point pointInScroll) =>
        FindTile(VisualTreeHelper.HitTest(scroll, pointInScroll)?.VisualHit)?.Tag is Entry { IsAppFolder: true } entry
            ? entry.Id : null;

    internal string? PresentedFolderId => presentedFolderId;
    double presentedFolderOpacity = 1.0;
    readonly Dictionary<string, double> restoringFolderCovers = new();

    internal double GetFolderCoverOpacity(string id) =>
        tiles.TryGetValue(id, out var tile) ? tile.Opacity : 1.0;

    internal void SetPresentedFolderId(string? id, double opacity = 1.0, bool fadePrevious = false)
    {
        if (presentedFolderId != id && presentedFolderId is { } previous)
        {
            if (fadePrevious && presentedFolderOpacity < 1)
                restoringFolderCovers[previous] = presentedFolderOpacity;
            else if (tiles.TryGetValue(previous, out var oldTile)) oldTile.Opacity = 1;
        }
        presentedFolderId = id;
        presentedFolderOpacity = opacity;
        if (id != null)
        {
            restoringFolderCovers.Remove(id);
            if (tiles.TryGetValue(id, out var newTile)) newTile.Opacity = opacity;
        }
    }

    internal void RestoreFolderCovers(double frameSeconds)
    {
        if (frameSeconds <= 0 || restoringFolderCovers.Count == 0) return;
        foreach (string id in restoringFolderCovers.Keys.ToArray())
        {
            double opacity = Math.Min(1, restoringFolderCovers[id] + frameSeconds / 0.06);
            if (tiles.TryGetValue(id, out var tile)) tile.Opacity = opacity;
            if (opacity == 1) restoringFolderCovers.Remove(id);
            else restoringFolderCovers[id] = opacity;
        }
    }

    internal void BeginSeamlessDragForEntry(Entry entry)
    {
        if (entry.FolderId is not { } origin || !IsVisible) return;
        // Project the child into the grid only for the drag. Esc/capture loss
        // must leave membership and the persisted order completely untouched.
        RenderCore(entry);
        UpdateLayout();
        if (!tiles.TryGetValue(entry.Id, out var tile)) { Render(); return; }
        PointerSort.StartSeamless(
            tile,
            this,
            () => SortTiles(),
            scroll,
            (ids, id, index) => owner.MoveEntryOutOfFolder(origin, id, index < 0 ? null : index),
            active => owner.InternalDragging = active,
            external: entry.IsAppFolder ? null : () =>
            {
                owner.InternalDragging = true;
                try
                {
                    var data = ShellOps.DragData(entry.Id, owner.DragPaths(entry), false, "drawer", entry.IsAlias);
                    System.Windows.DragDrop.DoDragDrop(tile, data, DragDropEffects.Copy | DragDropEffects.Link | (entry.IsAlias ? DragDropEffects.None : DragDropEffects.Move));
                }
                finally { owner.InternalDragging = false; owner.FinishDrag(); }
            },
            reducedMotion: owner.Store.Data.ReducedMotion,
            owner: owner,
            sortAllowed: () => owner.Store.Data.Mode == "自定义", finished: Render);
    }

    internal void SetDropTarget(Entry? target)
    {
        if (DropTargetEntry?.Id == target?.Id && (target == null || dropTargetTile != null)) return;
        var previous = dropTargetTile;
        dropTargetTile = null;
        DropTargetEntry = target;
        if (previous != null)
        {
            previous.BorderThickness = new Thickness(1);
            ScaleTileIcon(previous, 1.0, owner.Store.Data.ReducedMotion);
            if (previous.Tag is Entry prevEntry && prevEntry.IsAppFolder)
                RefreshFolderCoverTile(previous, prevEntry, owner.Store.Data.ListView ? owner.Layout.ListIcon : owner.Layout.DrawerIcon, highlighted: false);
            PaintTile(previous);
        }
        if (target != null && tiles.TryGetValue(target.Id, out var next))
        {
            dropTargetTile = next;
            if (target.IsAppFolder)
            {
                RefreshFolderCoverTile(next, target, owner.Store.Data.ListView ? owner.Layout.ListIcon : owner.Layout.DrawerIcon, highlighted: true);
                ScaleTileIcon(next, 1.14, owner.Store.Data.ReducedMotion);
            }
            else
            {
                next.Background = Theme.FillActive;
                next.BorderBrush = new SolidColorBrush(Theme.Dark ? Color.FromRgb(59, 158, 255) : Color.FromRgb(0, 120, 212));
                next.BorderThickness = new Thickness(2);
                ScaleTileIcon(next, 1.14, owner.Store.Data.ReducedMotion);
            }
        }
    }

    internal Entry? HitDropTarget(Point surfacePoint, IReadOnlyCollection<string> draggedIds)
    {
        if (Surface == null) return null;
        foreach (var entry in visibleOrder)
        {
            if (draggedIds.Contains(entry.Id)) continue;
            if (!tiles.TryGetValue(entry.Id, out var tile) || tile.ActualWidth <= 0 || tile.ActualHeight <= 0) continue;
            var topLeft = tile.TransformToAncestor(Surface).Transform(new Point(0, 0));
            var bounds = new Rect(topLeft, new Size(tile.ActualWidth, tile.ActualHeight));
            double cx = bounds.Left + bounds.Width * 0.5, cy = bounds.Top + bounds.Height * 0.5;
            if (Math.Abs(surfacePoint.X - cx) <= bounds.Width * 0.325 && Math.Abs(surfacePoint.Y - cy) <= bounds.Height * 0.325 &&
                (entry.IsAppFolder || Controller.ResolveDirectoryTarget(entry) != null))
                return entry;
        }
        return null;
    }

    internal void PaintTile(Border tile)
    {
        if (tile == dropTargetTile) return;
        if (tile.Tag is not Entry entry) return;
        bool singleClick = !owner.Store.Data.DoubleClickToOpen;
        bool selectedTile = selected.Contains(entry.Id), hovered = tile.IsMouseOver;
        tile.Cursor = singleClick ? Cursors.Hand : Cursors.Arrow;
        tile.Background = Brushes.Transparent;
        tile.BorderBrush = Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetItemStatus(tile, selectedTile ? "已选择" : "");
        if (tile.Child is StackPanel panel)
        {
            if (panel.Children[0] is Grid icon)
            {
                icon.Opacity = owner.IsCut(entry) ? .45 : 1;
                Theme.PaintTileShadow(icon, selectedTile);
            }
            foreach (var label in panel.Children.OfType<TextBlock>())
                label.TextDecorations = singleClick && hovered ? TextDecorations.Underline : null;
        }
    }

    internal void ApplySelectionVisuals()
    {
        foreach (var tile in tiles.Values) PaintTile(tile);
        UpdateFooter();
    }

    void UpdateFooter()
    {
        var total = owner.Store.Data.Entries.Count(e => e.InDrawer && !e.IsAppFolder);
        var q = search.Text.Trim();
        count.Text = selected.Count > 0
            ? $"已选择 {selected.Count} 项 · Ctrl+C 复制 · Delete 删除"
            : q.Length > 0 ? $"{visibleOrder.Count} / {total} 个项目"
            : owner.DrawerPinned ? $"{total} 个项目 · 抽屉已固定"
            : $"{total} 个项目";
        count.Opacity = .85;
    }

    internal void ShowFileStatus(string message) => count.Text = message;

    Key pendingFileKey;
    bool pendingPermanentDelete;
    IReadOnlyList<Entry> pendingFileEntries = Array.Empty<Entry>();

    IReadOnlyList<Entry> FileCommandTargets()
    {
        var entries = Selection;
        if (entries.Count > 0) return entries;
        var tile = tiles.Values.FirstOrDefault(t => t.IsMouseOver && t.IsVisible);
        return tile?.Tag is Entry entry ? new[] { entry } : Array.Empty<Entry>();
    }

    void OnGridKeyUp(object sender, KeyEventArgs e)
    {
        if (pendingFileKey == Key.None || e.Key != pendingFileKey) return;
        var command = pendingFileKey;
        pendingFileKey = Key.None;
        if (!scroll.IsKeyboardFocused || owner.MenuOpen || owner.Busy) return;
        e.Handled = true;
        var entries = pendingFileEntries;
        pendingFileEntries = Array.Empty<Entry>();
        if (command == Key.Delete)
        {
            if (entries.Count == 1 && entries[0].IsAppFolder) owner.DeleteFolder(entries[0].Id);
            else owner.DeleteEntries(entries.Where(x => !x.IsAppFolder).ToArray(), pendingPermanentDelete);
        }
        else if (entries.Count == 1)
        {
            if (entries[0].IsAppFolder) owner.RenameFolderDialog(entries[0].Id);
            else owner.RenameEntry(entries[0]);
        }
    }

    void Navigate(Key key, bool ctrl, bool shift)
    {
        if (visibleOrder.Count == 0) return;
        int index = visibleOrder.FindIndex(e => e.Id == cursorId);
        int next = key switch { Key.Home => 0, Key.End => visibleOrder.Count - 1, Key.Left => index - 1, Key.Right => index + 1, _ => index };
        if (index >= 0 && key is Key.Up or Key.Down)
        {
            var tile = tiles[visibleOrder[index].Id];
            Point Center(Border view) => view.TranslatePoint(new Point(view.ActualWidth / 2, view.ActualHeight / 2), groups);
            var origin = Center(tile);
            int sign = key == Key.Up ? -1 : 1;
            var rows = visibleOrder.Select((e, i) => (Index: i, Point: Center(tiles[e.Id]))).Where(x => sign * (x.Point.Y - origin.Y) > tile.ActualHeight * .45).ToArray();
            if (rows.Length > 0)
            {
                var row = rows.Min(x => sign * (x.Point.Y - origin.Y));
                next = rows.Where(x => sign * (x.Point.Y - origin.Y) <= row + tile.ActualHeight * .4).MinBy(x => Math.Abs(x.Point.X - origin.X)).Index;
            }
        }
        var entry = visibleOrder[Math.Clamp(next, 0, visibleOrder.Count - 1)];
        if (shift) { anchor ??= index >= 0 ? visibleOrder[index] : entry; ClickSelect(entry, ctrl, true); }
        else if (ctrl) { cursorId = entry.Id; ApplySelectionVisuals(); }
        else SelectOnly(entry);
        EnsureVisible(entry.Id);
    }

    void OnKey(object sender, KeyEventArgs a)
    {
        if (a.Key == Key.ImeProcessed) return;
        var key = a.Key == Key.System ? a.SystemKey : a.Key;
        if (a.Key == Key.Escape && PointerSort.Active is { } sort) { sort.End(false); a.Handled = true; return; }
        if (owner.MenuOpen || owner.Busy || owner.DrawerInteractionActive) return;
        if (folderOverlay.HandleKeyDown(a)) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (a.Key == Key.Escape)
        {
            pendingFileKey = Key.None;
            if (search.Text.Length > 0)
            {
                search.Clear();
                if (TextInputActive) FocusGrid();
            }
            else if (TextInputActive) FocusGrid();
            else if (selected.Count > 0 || cursorId != null) ClearSelection();
            else owner.CloseDrawer(force: true);
            a.Handled = true; return;
        }
        if (a.Key == Key.F && ctrl) { FocusSearch(); a.Handled = true; return; }
        if (TextInputActive)
        {
            if (a.Key == Key.Down && search.Text.Length == 0) { FocusGrid(); if (visibleOrder.Count > 0) Navigate(Key.Home, false, false); a.Handled = true; }
            return;
        }
        if (a.Key == Key.A && ctrl) { FocusGrid(); SelectAll(); a.Handled = true; return; }
        bool fileCommand = key is Key.Delete or Key.F2 || ctrl && key is Key.C or Key.X or Key.V;
        if (!scroll.IsKeyboardFocused && fileCommand && IsActive && FileCommandTargets().Count > 0) FocusGrid();
        if (!scroll.IsKeyboardFocused) return;
        switch (key)
        {
            case Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End: Navigate(key, ctrl, shift); a.Handled = true; break;
            case Key.Space when !a.IsRepeat && cursorId != null && tiles.TryGetValue(cursorId, out var focus): ClickSelect((Entry)focus.Tag, true, false); a.Handled = true; break;
            case Key.A when ctrl: SelectAll(); a.Handled = true; break;
            case Key.C when ctrl: owner.CopyEntries(FileCommandTargets(), false); a.Handled = true; break;
            case Key.X when ctrl: owner.CopyEntries(FileCommandTargets(), true); a.Handled = true; break;
            case Key.V when ctrl: owner.PasteToDesktop(); a.Handled = true; break;
            case Key.Delete or Key.F2:
                if (pendingFileKey == Key.None) { pendingFileKey = key; pendingPermanentDelete = shift; pendingFileEntries = FileCommandTargets(); }
                a.Handled = true; break;
            case Key.F10 when shift && !a.IsRepeat:
            case Key.Apps when !a.IsRepeat:
                a.Handled = TryKeyboardMenu(); break;
            case Key.F5: owner.RefreshDesktop(); a.Handled = true; break;
            case Key.Enter when Keyboard.Modifiers.HasFlag(ModifierKeys.Alt): owner.ShowProperties(Selection); a.Handled = true; break;
            case Key.Enter when !a.IsRepeat: if (Selection.Count > 0) owner.OpenEntries(Selection); a.Handled = true; break;
        }
    }

    internal IReadOnlyList<FrameworkElement> SortTiles() => visibleOrder.Where(e => tiles.ContainsKey(e.Id)).Select(e => (FrameworkElement)tiles[e.Id]).ToArray();

    internal void ApplyCustomOrder(string? movedId = null)
    {
        if (movedId != null) pendingAnchor = CaptureScrollAnchor(movedId);
        Render();
    }

    internal bool IsFolderOpen => folderOverlay.IsOpenOrAnimating;
    internal void OpenFolder(string folderId, bool immediate = false)
    {
        if (owner.Store.GetFolder(folderId) == null) return;
        DismissTileTip();
        owner.Tiles.ClearDoubleClickState();
        TryGetFolderPlateRect(folderId, out var rect);
        folderOverlay.Open(folderId, rect.Width > 0 ? rect : null, immediate);
    }
    internal void CloseFolder(bool immediate = false) => folderOverlay.Close(immediate);
    internal void CloseFolderImmediate() => folderOverlay.CloseImmediate();
    internal void RefreshOpenFolder() => folderOverlay.Refresh();

    public void Render() => RenderCore(null);

    void RenderCore(Entry? preview)
    {
        var current = pendingAnchor ?? CaptureScrollAnchor();
        UpdateModeVisuals();
        if (Surface is Border card) card.CornerRadius = new CornerRadius(MaterialRadius);
        SetDropTarget(null);
        var l = owner.Layout;
        var q = search.Text.Trim();
        if (!string.Equals(q, renderedQuery, StringComparison.Ordinal))
        {
            if (renderedQuery.Length == 0) unfilteredAnchor = current;
            pendingAnchor = q.Length == 0 ? unfilteredAnchor : new ScrollAnchor(Array.Empty<string>(), 0, 0, 0);
            renderedQuery = q;
        }
        else pendingAnchor = current;

        bool listView = owner.Store.Data.ListView;
        var entries = owner.Store.Data.Entries.Where(e => q.Length == 0 ? e.IsTopLevelInDrawer :
            e.InDrawer && !e.IsAppFolder && (e.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                e.Path.Contains(q, StringComparison.CurrentCultureIgnoreCase))).ToList();
        if (preview != null && q.Length == 0 && !entries.Contains(preview))
            entries.Add(preview); // Keep existing drop targets under the pointer during handoff.
        var organized = Alphabet.Groups(entries, owner.Store.Data.Mode)
            .Select(g => (Key: "group:" + g.Key, Title: g.Key, Items: g.ToArray()))
            .ToList();

        var (tileW, gapX, gridW, chrome) = GridMetrics(l, owner.Scale);
        double tileIconDip = listView ? l.ListIcon : l.DrawerIcon;
        if (renderedListView != listView || renderedCustomIconSize != l.UsesCustomIconSize ||
            Math.Abs(renderedUnit - l.Unit) > 0.001 || Math.Abs(renderedScale - owner.Scale) > 0.001 || Math.Abs(renderedIconSize - tileIconDip) > 0.1)
        {
            groups.Children.Clear();
            tiles.Clear();
            renderedListView = listView;
            renderedCustomIconSize = l.UsesCustomIconSize;
            renderedUnit = l.Unit;
            renderedScale = owner.Scale;
            renderedIconSize = tileIconDip;
        }
        groups.Width = listView ? double.NaN : gridW;
        groups.HorizontalAlignment = listView ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;

        var oldByPath = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        var oldById = new Dictionary<string, Border>(StringComparer.Ordinal);
        foreach (var kv in tiles)
        {
            oldById[kv.Key] = kv.Value;
            if (kv.Value.Tag is Entry oldEntry && !string.IsNullOrEmpty(oldEntry.Path))
                oldByPath.TryAdd(oldEntry.Path, kv.Value);
        }

        var oldTitles = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var oldWraps = new Dictionary<string, WrapPanel>(StringComparer.Ordinal);
        foreach (UIElement child in groups.Children)
        {
            if (child is TextBlock tb && tb.Tag is string tk) oldTitles.TryAdd(tk, tb);
            else if (child is WrapPanel wp && wp.Tag is string wk) oldWraps.TryAdd(wk, wp);
        }

        Border? FindReusableTile(Entry e)
        {
            if (oldById.TryGetValue(e.Id, out var byId)) return byId;
            return !string.IsNullOrEmpty(e.Path) && oldByPath.TryGetValue(e.Path, out var byPath) ? byPath : null;
        }

        var reusedTiles = new HashSet<Border>();
        var plannedTiles = new Dictionary<Entry, Border>();
        foreach (var group in organized)
            foreach (var e in group.Items)
            {
                var reused = FindReusableTile(e);
                if (reused != null && reusedTiles.Add(reused)) plannedTiles[e] = reused;
            }

        foreach (var oldTile in oldById.Values)
            if (!reusedTiles.Contains(oldTile))
            {
                FindIconHost(oldTile)?.Detach();
                if (oldTile.Parent is Panel parent) parent.Children.Remove(oldTile);
            }

        tiles.Clear();
        visibleOrder.Clear();
        var desiredGroupChildren = new List<UIElement>();

        foreach (var group in organized)
        {
            if (group.Title != "")
            {
                if (!oldTitles.TryGetValue(group.Key, out var title))
                {
                    title = Theme.Text(group.Title, 12, true, FontWeights.SemiBold);
                    title.Tag = group.Key;
                }
                else { if (title.Text != group.Title) title.Text = group.Title; title.Foreground = Theme.Ink; }
                title.Margin = new Thickness(l.GapX / 2, 14 * l.Unit, 0, 5 * l.Unit);
                title.Opacity = .9;
                desiredGroupChildren.Add(title);
            }

            if (!oldWraps.TryGetValue(group.Key, out var wrap))
                wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemWidth = double.NaN, Tag = group.Key };
            wrap.Margin = new Thickness(0, 0, -gapX, 0);

            for (int i = 0; i < group.Items.Length; i++)
            {
                var e = group.Items[i];
                visibleOrder.Add(e);
                if (plannedTiles.TryGetValue(e, out var tile))
                {
                    tile.Tag = e;
                    System.Windows.Automation.AutomationProperties.SetName(tile, e.Name);
                    System.Windows.Automation.AutomationProperties.SetHelpText(tile, e.Name);
                    if (tile.Child is StackPanel panel)
                    {
                        var iconHost = panel.Children.OfType<Grid>().FirstOrDefault();
                        if (e.IsAppFolder)
                        {
                            string sig = FolderCoverVisual.Signature(owner, e.Id, tileIconDip);
                            if (iconHost != null && !string.Equals(iconHost.Tag as string, sig, StringComparison.Ordinal))
                                RefreshFolderCoverTile(tile, e, tileIconDip, tile == dropTargetTile);
                        }
                        else if (iconHost != null && (iconHost.Tag is not ValueTuple<string, double> bound ||
                            !string.Equals(bound.Item1, e.Path, StringComparison.OrdinalIgnoreCase) ||
                            Math.Abs(bound.Item2 - tileIconDip) > 0.1))
                        {
                            (iconHost.Children[0] as IconViewHost)?.Detach();
                            iconHost.Children.RemoveAt(0);
                            iconHost.Width = tileIconDip;
                            iconHost.Height = tileIconDip;
                            iconHost.Children.Insert(0, Icons.View(owner.Icon(e.Path, tileIconDip), tileIconDip, lightGlyphShadow: true));
                            iconHost.Tag = (e.Path, tileIconDip);
                        }
                        else if (iconHost != null && iconHost.Children.Count > 0 && iconHost.Children[0] is IconViewHost existingView)
                            existingView.EnsureRendered(owner.Icon(e.Path, tileIconDip));
                        var displayText = listView && e.IsAppFolder
                            ? $"{e.Name}  ·  {owner.Store.GetFolderItems(e.Id).Count} 项"
                            : e.Name;
                        foreach (var label in panel.Children.OfType<TextBlock>())
                            if (label.Text != displayText) label.Text = displayText;
                    }
                    if (listView) ConfigureListViewTile(tile, l);
                    else { tile.Width = tileW; tile.Height = l.DrawerTileHeight; tile.Margin = new Thickness(0, 0, gapX, l.RowHeight - l.DrawerTileHeight); }
                    if (tile.Parent == wrap)
                    {
                        int cur = wrap.Children.IndexOf(tile);
                        if (cur != i) { wrap.Children.RemoveAt(cur); wrap.Children.Insert(i, tile); }
                    }
                    else
                    {
                        if (tile.Parent is Panel oldParent) oldParent.Children.Remove(tile);
                        wrap.Children.Insert(i, tile);
                    }
                }
                else
                {
                    tile = (Border)owner.Tiles.Create(e);
                    if (listView) ConfigureListViewTile(tile, l);
                    else { tile.Width = tileW; tile.Height = l.DrawerTileHeight; tile.Margin = new Thickness(0, 0, gapX, l.RowHeight - l.DrawerTileHeight); }
                    wrap.Children.Insert(i, tile);
                }
                if (presentedFolderId == e.Id) tile.Opacity = presentedFolderOpacity;
                else if (restoringFolderCovers.TryGetValue(e.Id, out var coverOpacity)) tile.Opacity = coverOpacity;
                else if (tile.Opacity == 0) tile.Opacity = 1;
                tiles[e.Id] = tile;
            }
            while (wrap.Children.Count > group.Items.Length) wrap.Children.RemoveAt(wrap.Children.Count - 1);
            desiredGroupChildren.Add(wrap);
        }

        selected.RemoveWhere(id => !tiles.ContainsKey(id));
        if (cursorId != null && !tiles.ContainsKey(cursorId)) cursorId = null;

        if (entries.Count == 0)
        {
            var empty = new StackPanel { Margin = new Thickness(0, 46 * l.Unit, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(new Border
            {
                Width = 46 * l.Unit, Height = 46 * l.Unit, CornerRadius = new CornerRadius(13 * l.Unit),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                Child = Theme.Glyph(Theme.GSearch, 20 * l.Unit, Theme.Faint, 1.6),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var label = Theme.Text(q.Length == 0 ? "桌面上还没有可收纳的项目" : "没有匹配的项目", 13, true);
            label.TextAlignment = TextAlignment.Center; label.Margin = new Thickness(0, 14, 0, 0); label.HorizontalAlignment = HorizontalAlignment.Center;
            var hint = Theme.Text("把文件、文件夹或快捷方式拖到这里", 11.5, true);
            hint.TextAlignment = TextAlignment.Center; hint.Margin = new Thickness(0, 5, 0, 0); hint.HorizontalAlignment = HorizontalAlignment.Center; hint.Opacity = .75;
            empty.Children.Add(label); empty.Children.Add(hint);
            desiredGroupChildren.Add(empty);
        }

        var desiredSet = new HashSet<UIElement>(desiredGroupChildren);
        for (int i = groups.Children.Count - 1; i >= 0; i--)
            if (!desiredSet.Contains(groups.Children[i])) groups.Children.RemoveAt(i);
        for (int i = 0; i < desiredGroupChildren.Count; i++)
        {
            var target = desiredGroupChildren[i];
            if (i < groups.Children.Count && ReferenceEquals(groups.Children[i], target)) continue;
            int existingIdx = groups.Children.IndexOf(target);
            if (existingIdx >= 0) groups.Children.RemoveAt(existingIdx);
            groups.Children.Insert(i, target);
        }

        ApplySelectionVisuals();
        PlaceScrollChrome(gridW, tileW, chrome);
        folderOverlay?.Refresh();
        QueueAnchorRestore();
    }

    void ConfigureListViewTile(Border tile, Layout l)
    {
        tile.Width = Math.Max(200, PanelWidth - l.Chrome * 2 - 12);
        tile.Height = l.ListRowHeight;
        tile.Margin = new Thickness(0, 0, 0, 3);
        if (tile.Child is StackPanel row)
        {
            row.Orientation = Orientation.Horizontal;
            row.HorizontalAlignment = HorizontalAlignment.Left;
            row.Margin = new Thickness(12, 0, 0, 0);
            if (row.Children[0] is FrameworkElement icon) { icon.Width = l.ListIcon; icon.Height = l.ListIcon; }
            string? folderText = tile.Tag is Entry fe && fe.IsAppFolder
                ? $"{fe.Name}  ·  {owner.Store.GetFolderItems(fe.Id).Count} 项"
                : null;
            foreach (var label in row.Children.OfType<TextBlock>())
            {
                if (folderText != null && label.Text != folderText) label.Text = folderText;
                label.FontSize = l.DrawerLabelFontSize;
                label.Margin = new Thickness(16, 0, 0, 0);
                label.MaxWidth = Math.Max(80, tile.Width - l.ListIcon - 56);
                label.TextAlignment = TextAlignment.Left;
                label.VerticalAlignment = VerticalAlignment.Center;
            }
        }
    }

    static Border? FindTile(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Border border && border.Tag is Entry) return border;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    internal void EnsureVisible(string id)
    {
        if (!tiles.TryGetValue(id, out var tile)) return;
        RestoreScrollAnchor();
        scroll.StopWheel();
        tile.BringIntoView();
        scroll.UpdateLayout();
    }

    public void ResetSelection() => ClearSelection();
}
