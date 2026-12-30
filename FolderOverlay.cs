using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MacDrawer;

/// <summary>
/// Embedded Launchpad-style folder presentation overlay inside DrawerWindow.Surface.
/// Zero top-level HWNDs: never interferes with HostGlass or GenieMotionController.
/// </summary>
internal sealed class FolderOverlay : Grid
{
    readonly Controller owner;
    readonly DrawerWindow drawer;
    readonly FrameworkElement backdropTarget;
    readonly ScaleTransform backdropScale = new(1, 1);
    readonly BlurEffect backdropBlur = new() { Radius = 0, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };

    readonly Border dimmer;
    readonly Canvas stageCanvas;
    readonly Border titleHost;
    readonly TextBlock titleLabel;
    readonly Border titleEditorChrome;
    readonly TextBox titleEditor;
    readonly Border cardBorder;
    readonly Border cardSheen;
    readonly Grid cardInner;
    readonly Grid pageHost;
    readonly WrapPanel pageGrid;
    readonly Button prevPageBtn;
    readonly Button nextPageBtn;
    readonly StackPanel pageDots;

    readonly TranslateTransform cardTranslate = new();
    readonly ScaleTransform cardScale = new(1, 1);
    readonly TransformGroup cardTransform = new();
    readonly TranslateTransform titleTranslate = new();

    readonly List<Entry> currentItems = new();
    readonly List<Border> pageTiles = new();
    readonly DispatcherTimer edgePageTimer = new() { Interval = TimeSpan.FromMilliseconds(360) };
    readonly DispatcherTimer outOfBoundsTimer = new() { Interval = TimeSpan.FromMilliseconds(110) };
    readonly DispatcherTimer dragWatchTimer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    bool releasePending;

    string? folderId;
    string? contentFolderId;
    int currentPage;
    int pageCount = 1;
    FolderLayoutMetrics? metrics;
    Rect sourcePlateRect;
    Rect targetCardRect;
    Rect layoutCardRect;
    bool editingTitle;
    bool externalFileDragOver;
    bool animationHooked;
    double progress;
    double velocity;
    bool openingTarget;
    FolderPresentationMotion? motion;
    TimeSpan? motionFirstFrame;
    TimeSpan? lastAnimationFrame;
    Rect presentedCardRect;
    Rect motionStartRect;
    Rect motionEndRect;
    double contentVisibility = 1.0;
    double switchCoverOpacity;

    // Folder internal drag state
    Entry? draggingEntry;
    Border? draggingSourceTile;
    Point dragDownPoint;
    Native.Point dragDownScreen;
    bool dragPressed;
    bool dragStarted;
    int dragPendingIndex = -1;
    int edgePageDirection;
    bool pendingOutOfBounds;
    GlassWindow? dragGhost;
    Point dragGhostOffset;
    readonly List<(Border Tile, Rect Bounds, TranslateTransform Shift)> dragNodes = new();
    string? pendingDoubleClickId;
    long pendingDoubleClickAt;

    internal bool IsOpenOrAnimating => folderId != null && (Visibility == Visibility.Visible || progress > 0.001);
    internal bool IsOpen => folderId != null && openingTarget && Visibility == Visibility.Visible;
    internal bool IsEditingTitle => editingTitle && titleEditor.IsKeyboardFocusWithin;
    internal string? OpenFolderId => folderId;
    internal int CurrentPage => currentPage;
    internal int PageCount => pageCount;
    internal double AnimationProgress => progress;
    internal FolderLayoutMetrics? CurrentMetrics => metrics;
    internal Rect CurrentCardRect => targetCardRect;
    internal Rect PresentedCardRect => presentedCardRect;
    internal bool IsDraggingItem => dragStarted;
    internal CornerRadius TitleEditorCornerRadius => titleEditorChrome.CornerRadius;

    internal FolderOverlay(Controller owner, DrawerWindow drawer, FrameworkElement backdropTarget)
    {
        this.owner = owner;
        this.drawer = drawer;
        this.backdropTarget = backdropTarget;
        backdropTarget.RenderTransformOrigin = new Point(0.5, 0.5);
        backdropTarget.RenderTransform = backdropScale;

        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        ClipToBounds = true;

        dimmer = new Border
        {
            Background = Brushes.Transparent,
            Opacity = 0,
            IsHitTestVisible = true
        };
        PreviewMouseLeftButtonDown += (_, a) =>
        {
            if (a.OriginalSource == dimmer)
                a.Handled = HandlePresentationPress(true, null);
        };
        dimmer.MouseRightButtonDown += (_, a) => { a.Handled = true; };

        stageCanvas = new Canvas { ClipToBounds = false };

        titleLabel = new TextBlock
        {
            FontFamily = Theme.Ui,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Cursor = Cursors.IBeam,
            Padding = new Thickness(14, 4, 14, 4)
        };
        titleLabel.MouseLeftButtonDown += (_, a) =>
        {
            if (IsOpen && !dragStarted) BeginTitleEdit();
            a.Handled = true;
        };

        titleEditor = new TextBox
        {
            Style = Theme.Style("SearchEditor"),
            Visibility = Visibility.Collapsed,
            FontFamily = Theme.Ui,
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 4, 16, 4),
            MaxLength = 64,
            MinWidth = 180,
            MaxWidth = 420
        };
        titleEditor.PreviewKeyDown += (_, a) =>
        {
            if (a.Key == Key.ImeProcessed) return;
            if (a.Key == Key.Enter)
            {
                CommitTitleEdit();
                a.Handled = true;
            }
            else if (a.Key == Key.Escape)
            {
                CancelTitleEdit();
                a.Handled = true;
            }
        };
        titleEditor.LostKeyboardFocus += (_, _) =>
        {
            if (editingTitle) CommitTitleEdit();
        };

        titleEditorChrome = new Border
        {
            Child = titleEditor,
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1.25),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false
        };

        var titleStack = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(titleLabel);
        titleStack.Children.Add(titleEditorChrome);

        titleHost = new Border
        {
            Child = titleStack,
            Background = Brushes.Transparent,
            RenderTransform = titleTranslate,
            Opacity = 0
        };

        pageGrid = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };

        pageHost = new Grid { ClipToBounds = true };
        pageHost.Children.Add(pageGrid);

        prevPageBtn = CreatePageArrowButton("M14.5,5 L8.5,12 L14.5,19", "上一页", -1);
        nextPageBtn = CreatePageArrowButton("M9.5,5 L15.5,12 L9.5,19", "下一页", 1);
        prevPageBtn.HorizontalAlignment = HorizontalAlignment.Left;
        prevPageBtn.VerticalAlignment = VerticalAlignment.Center;
        prevPageBtn.Margin = new Thickness(6, 0, 0, 0);
        nextPageBtn.HorizontalAlignment = HorizontalAlignment.Right;
        nextPageBtn.VerticalAlignment = VerticalAlignment.Center;
        nextPageBtn.Margin = new Thickness(0, 0, 6, 0);

        pageDots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        cardInner = new Grid();
        cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cardInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(pageHost, 0);
        Grid.SetRow(pageDots, 1);
        cardInner.Children.Add(pageHost);
        cardInner.Children.Add(pageDots);

        cardSheen = new Border
        {
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Top,
            Height = 96,
            Visibility = Visibility.Visible
        };

        var cardLayers = new Grid();
        cardLayers.Children.Add(cardSheen);
        cardLayers.Children.Add(cardInner);
        cardLayers.Children.Add(prevPageBtn);
        cardLayers.Children.Add(nextPageBtn);

        cardTransform.Children.Add(cardScale);
        cardTransform.Children.Add(cardTranslate);

        cardBorder = new Border
        {
            Child = cardLayers,
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = cardTransform,
            AllowDrop = true,
            SnapsToDevicePixels = false
        };
        cardBorder.MouseLeftButtonDown += (_, a) =>
        {
            if (editingTitle) CommitTitleEdit();
            a.Handled = true;
        };
        cardBorder.MouseWheel += (_, a) =>
        {
            if (pageCount > 1 && !dragStarted)
            {
                if (a.Delta < 0) SetPage(currentPage + 1);
                else if (a.Delta > 0) SetPage(currentPage - 1);
                a.Handled = true;
            }
        };
        cardBorder.DragEnter += OnCardExternalDragOver;
        cardBorder.DragOver += OnCardExternalDragOver;
        cardBorder.DragLeave += (_, _) => SetExternalDragOverVisual(false);
        cardBorder.Drop += OnCardExternalDrop;

        stageCanvas.Children.Add(cardBorder);
        stageCanvas.Children.Add(titleHost);

        Children.Add(dimmer);
        Children.Add(stageCanvas);

        edgePageTimer.Tick += (_, _) =>
        {
            if (!dragStarted || edgePageDirection == 0) { edgePageTimer.Stop(); return; }
            int next = Math.Clamp(currentPage + edgePageDirection, 0, Math.Max(0, pageCount - 1));
            if (next != currentPage)
            {
                currentPage = next;
                RebuildPageTiles(keepDraggedHidden: true);
                CaptureDragNodeBounds();
            }
        };

        outOfBoundsTimer.Tick += (_, _) =>
        {
            outOfBoundsTimer.Stop();
            if (dragStarted && pendingOutOfBounds && draggingEntry != null)
                HandoffDragOutsideFolder();
        };

        dragWatchTimer.Tick += (_, _) =>
        {
            if (!dragStarted) { dragWatchTimer.Stop(); return; }
            bool released = !PointerSort.SkipLeftButtonPollingForTest && Native.GetAsyncKeyState(1) >= 0;
            if (!drawer.IsVisible || !IsVisible || draggingSourceTile == null ||
                (!PointerSort.SkipLeftButtonPollingForTest && !draggingSourceTile.IsMouseCaptured) ||
                (released && releasePending))
                CancelInternalDrag(commit: false);
            releasePending = released;
        };

        Theme.Changed += ApplyThemeVisuals;
        ApplyThemeVisuals();
    }

    Button CreatePageArrowButton(string pathData, string tip, int delta)
    {
        var btn = new Button
        {
            Style = Theme.Style("IconButton"),
            Width = 30,
            Height = 30,
            Opacity = 0.72,
            Visibility = Visibility.Collapsed,
            Content = Theme.Glyph(pathData, 14, Theme.Ink, 1.8)
        };
        Theme.Tip(btn, tip);
        btn.MouseEnter += (_, _) => btn.Opacity = 1.0;
        btn.MouseLeave += (_, _) => btn.Opacity = 0.72;
        btn.Click += (_, _) => SetPage(currentPage + delta);
        return btn;
    }

    internal void ApplyThemeVisuals()
    {
        bool dark = Theme.Dark;
        dimmer.Background = new SolidColorBrush(dark ? Color.FromArgb(116, 6, 9, 16) : Color.FromArgb(74, 20, 30, 48));
        cardBorder.Background = FolderCoverVisual.CreateOverlayCardFill(dark);
        cardBorder.BorderBrush = externalFileDragOver
            ? FolderCoverVisual.CreateCoverBorder(dark, highlighted: true)
            : FolderCoverVisual.CreateOverlayCardBorder(dark);
        cardBorder.BorderThickness = new Thickness(externalFileDragOver ? 2 : 1);
        cardSheen.Background = FolderCoverVisual.CreateOverlayCardSheen(dark);
        cardBorder.Effect = new DropShadowEffect
        {
            BlurRadius = dark ? 44 : 36,
            ShadowDepth = 10,
            Direction = 270,
            Opacity = dark ? 0.42 : 0.18,
            Color = dark ? Colors.Black : Color.FromRgb(18, 30, 52)
        };
        titleLabel.Foreground = new SolidColorBrush(Color.FromRgb(250, 252, 255));
        titleLabel.Effect = new DropShadowEffect
        {
            BlurRadius = 9,
            ShadowDepth = 1,
            Opacity = dark ? 0.34 : 0.24,
            Color = Colors.Black
        };
        titleEditor.Foreground = Theme.Ink;
        titleEditor.CaretBrush = Theme.Ink;
        titleEditorChrome.Background = FolderCoverVisual.CreateTitleEditorFill(dark);
        titleEditorChrome.BorderBrush = FolderCoverVisual.CreateTitleEditorBorder(dark);
        titleEditorChrome.Effect = new DropShadowEffect
        {
            BlurRadius = dark ? 18 : 16,
            ShadowDepth = 3,
            Direction = 270,
            Opacity = dark ? 0.34 : 0.16,
            Color = dark ? Colors.Black : Color.FromRgb(20, 34, 58)
        };
        RebuildPageDots();
    }

    internal bool HandlePresentationPress(bool onDimmer, string? cover)
    {
        if (folderId == null || (!onDimmer && cover == null)) return false;
        if (dragPressed) return true;
        if (editingTitle) CommitTitleEdit();
        else if (openingTarget) Close();
        return true;
    }

    internal void Open(string targetFolderId, Rect? sourceRectInSurface = null, bool immediate = false)
    {
        if (owner.Store.GetFolder(targetFolderId) == null) return;
        bool snap = immediate || owner.Store.Data.ReducedMotion;
        bool sameFolder = folderId == targetFolderId;
        if (sameFolder && openingTarget && !snap) return;
        bool wasVisible = folderId != null;
        if (editingTitle && !sameFolder) CommitTitleEdit();
        CancelInternalDrag(commit: false);
        if (!sameFolder)
        {
            SetExternalDragOverVisual(false);
            pendingDoubleClickId = null;
            switchCoverOpacity = wasVisible && !snap
                ? Math.Max(0, drawer.GetFolderCoverOpacity(targetFolderId) - BaseCoverOpacity(progress)) : 0;
        }
        folderId = targetFolderId;
        if (!sameFolder || snap) ComputeGeometry(sourceRectInSurface);
        if (!wasVisible) presentedCardRect = sourcePlateRect;
        if (snap || !wasVisible || PresentedContentAlpha(progress) == 0)
        {
            contentVisibility = 1;
            PresentFolderContent();
        }

        openingTarget = true;
        Visibility = Visibility.Visible;
        IsHitTestVisible = true;

        if (snap)
        {
            StopAnimationLoop();
            drawer.RestoreFolderCovers(0.06);
            switchCoverOpacity = 0;
            contentVisibility = 1;
            progress = 1.0;
            velocity = 0.0;
            presentedCardRect = targetCardRect;
            ApplyPresentationState(1.0, 1.0);
            return;
        }

        drawer.SetPresentedFolderId(folderId, CoverOpacity(progress), fadePrevious: wasVisible);
        StartMotion(target: 1.0);
    }

    internal void Close(bool immediate = false)
    {
        if (folderId == null) return;
        bool snap = immediate || owner.Store.Data.ReducedMotion || Visibility != Visibility.Visible;
        if (!openingTarget && !snap) return;
        if (editingTitle) CommitTitleEdit();
        CancelInternalDrag(commit: false);
        pendingDoubleClickId = null;
        openingTarget = false;

        if (drawer.TryGetFolderPlateRect(folderId, out var freshRect))
            sourcePlateRect = freshRect;

        if (snap || (progress == 0 && presentedCardRect == sourcePlateRect))
        {
            FinishClosed();
            return;
        }

        StartMotion(target: 0.0);
    }

    internal void CloseImmediate() => Close(immediate: true);

    internal void Refresh()
    {
        if (folderId == null) return;
        if (owner.Store.GetFolder(folderId) == null)
        {
            Close();
            return;
        }
        UpdateGeometryAndContent();
    }

    internal void OnSurfaceResized()
    {
        if (folderId == null || Visibility != Visibility.Visible) return;
        UpdateGeometryAndContent();
    }

    void UpdateGeometryAndContent()
    {
        ComputeGeometry(null);
        if (contentFolderId == folderId && !dragPressed) RefreshContent();
        Rect endpoint = openingTarget ? targetCardRect : sourcePlateRect;
        if (motion != null)
        {
            if (endpoint != motionEndRect) StartMotion(openingTarget ? 1.0 : 0.0);
            else ApplyPresentationState(progress, 0.0);
        }
        else
        {
            presentedCardRect = endpoint;
            ApplyPresentationState(progress, 0.0);
        }
    }

    internal bool HandleKeyDown(KeyEventArgs a)
    {
        if (!IsOpenOrAnimating) return false;
        if (editingTitle)
        {
            if (a.Key == Key.ImeProcessed) return true;
            if (a.Key == Key.Escape) { CancelTitleEdit(); a.Handled = true; return true; }
            if (a.Key == Key.Enter) { CommitTitleEdit(); a.Handled = true; return true; }
            return true;
        }
        if (a.Key == Key.Escape)
        {
            if (dragStarted) CancelInternalDrag(commit: false);
            else Close();
            a.Handled = true;
            return true;
        }
        if (a.Key == Key.Left && IsOpen && contentFolderId == folderId && pageCount > 1)
        {
            SetPage(currentPage - 1);
            a.Handled = true;
            return true;
        }
        if (a.Key == Key.Right && IsOpen && contentFolderId == folderId && pageCount > 1)
        {
            SetPage(currentPage + 1);
            a.Handled = true;
            return true;
        }
        if (a.Key == Key.F2 && IsOpen && contentFolderId == folderId)
        {
            BeginTitleEdit();
            a.Handled = true;
            return true;
        }
        return false;
    }

    internal bool HandleMouseWheel(int delta)
    {
        if (!IsOpen) return false;
        if (contentFolderId == folderId && pageCount > 1 && !dragStarted)
        {
            if (delta < 0) SetPage(currentPage + 1);
            else if (delta > 0) SetPage(currentPage - 1);
        }
        return true;
    }

    void ComputeGeometry(Rect? explicitSourceRect)
    {
        double surfaceW = drawer.Surface?.ActualWidth > 0 ? drawer.Surface.ActualWidth : Math.Max(320, drawer.PanelWidth);
        double surfaceH = drawer.Surface?.ActualHeight > 0 ? drawer.Surface.ActualHeight : Math.Max(280, drawer.PanelHeight);
        metrics = FolderLayoutMetrics.Compute(owner.Layout, surfaceW, surfaceH);

        int itemCount = folderId != null ? owner.Store.GetFolderItems(folderId).Count : 0;
        int neededRows = Math.Clamp((int)Math.Ceiling(Math.Max(1, itemCount) / (double)metrics.Columns), 2, metrics.Rows);
        bool multiPage = itemCount > metrics.ItemsPerPage;
        double dotsH = multiPage ? metrics.PageDotsHeight : 0;
        double compactCardH = Math.Min(metrics.CardHeight,
            Math.Round(metrics.PaddingTop + neededRows * metrics.TileHeight + Math.Max(0, neededRows - 1) * metrics.GapY + dotsH + metrics.PaddingBottom));

        double totalBlockH = metrics.TitleHeight + metrics.TitleGap + compactCardH;
        double topY = Math.Max(14, Math.Round((surfaceH - totalBlockH) * 0.46));
        double cardX = Math.Round((surfaceW - metrics.CardWidth) * 0.5);
        double cardY = Math.Round(topY + metrics.TitleHeight + metrics.TitleGap);
        targetCardRect = new Rect(cardX, cardY, metrics.CardWidth, compactCardH);

        if (explicitSourceRect is { Width: > 1, Height: > 1 } rect)
            sourcePlateRect = rect;
        else if (folderId != null && drawer.TryGetFolderPlateRect(folderId, out var found))
            sourcePlateRect = found;
        else
            sourcePlateRect = new Rect(surfaceW * 0.5 - metrics.IconSize * 0.5, surfaceH * 0.5 - metrics.IconSize * 0.5, metrics.IconSize, metrics.IconSize);

        if (contentFolderId == folderId) ApplyCardLayout();
    }

    void ApplyCardLayout()
    {
        if (metrics is not { } layout) return;
        layoutCardRect = targetCardRect;
        dimmer.CornerRadius = new CornerRadius(drawer.MaterialRadius);
        cardBorder.Width = layoutCardRect.Width;
        cardBorder.Height = layoutCardRect.Height;
        cardBorder.CornerRadius = new CornerRadius(layout.CardCornerRadius);
        double sheenRadius = Math.Max(0, layout.CardCornerRadius - 1);
        cardSheen.Height = Math.Clamp(Math.Round(targetCardRect.Height * 0.36), 64, 150);
        cardSheen.CornerRadius = new CornerRadius(sheenRadius, sheenRadius, 0, 0);
        Canvas.SetLeft(cardBorder, layoutCardRect.X);
        Canvas.SetTop(cardBorder, layoutCardRect.Y);

        cardInner.Margin = new Thickness(layout.PaddingX, layout.PaddingTop, layout.PaddingX, layout.PaddingBottom);
        pageDots.Height = layout.PageDotsHeight;

        double surfaceW = 2 * layoutCardRect.X + layoutCardRect.Width;
        titleHost.Width = Math.Min(surfaceW - 40, Math.Max(layout.CardWidth, 320));
        titleHost.Height = layout.TitleHeight;
        Canvas.SetLeft(titleHost, Math.Round((surfaceW - titleHost.Width) * 0.5));
        Canvas.SetTop(titleHost, layoutCardRect.Y - layout.TitleHeight - layout.TitleGap);
    }

    void RefreshContent()
    {
        if (folderId == null || owner.Store.GetFolder(folderId) is not { } folder || metrics == null) return;
        if (!editingTitle)
        {
            titleLabel.Text = folder.Name;
            titleEditor.Text = folder.Name;
        }
        currentItems.Clear();
        currentItems.AddRange(owner.Store.GetFolderItems(folderId));
        int perPage = metrics.ItemsPerPage;
        pageCount = Math.Max(1, (int)Math.Ceiling(currentItems.Count / (double)perPage));
        currentPage = Math.Clamp(currentPage, 0, pageCount - 1);
        RebuildPageTiles(keepDraggedHidden: dragStarted);
        RebuildPageDots();
        UpdatePageArrows();
    }

    void PresentFolderContent()
    {
        if (contentFolderId == folderId) return;
        contentFolderId = folderId;
        currentPage = 0;
        ApplyCardLayout();
        RefreshContent();
    }

    void SetPage(int page)
    {
        int clamped = Math.Clamp(page, 0, Math.Max(0, pageCount - 1));
        if (clamped == currentPage) return;
        currentPage = clamped;
        RebuildPageTiles(keepDraggedHidden: dragStarted);
        RebuildPageDots();
        UpdatePageArrows();
    }

    void UpdatePageArrows()
    {
        bool multi = pageCount > 1;
        prevPageBtn.Visibility = multi && currentPage > 0 ? Visibility.Visible : Visibility.Collapsed;
        nextPageBtn.Visibility = multi && currentPage < pageCount - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    void RebuildPageDots()
    {
        pageDots.Children.Clear();
        if (pageCount <= 1)
        {
            pageDots.Visibility = Visibility.Collapsed;
            return;
        }
        pageDots.Visibility = Visibility.Visible;
        bool dark = Theme.Dark;
        for (int i = 0; i < pageCount; i++)
        {
            int target = i;
            bool active = i == currentPage;
            var dot = new Ellipse
            {
                Width = active ? 8 : 6.5,
                Height = active ? 8 : 6.5,
                Margin = new Thickness(4, 0, 4, 0),
                Cursor = Cursors.Hand,
                Fill = new SolidColorBrush(active
                    ? (dark ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(220, 28, 38, 56))
                    : (dark ? Color.FromArgb(85, 255, 255, 255) : Color.FromArgb(80, 28, 38, 56)))
            };
            dot.MouseLeftButtonDown += (_, a) => { SetPage(target); a.Handled = true; };
            pageDots.Children.Add(dot);
        }
    }

    void RebuildPageTiles(bool keepDraggedHidden)
    {
        foreach (var old in pageTiles) DetachTileIcon(old);
        pageTiles.Clear();
        pageGrid.Children.Clear();
        if (metrics == null) return;

        int perPage = metrics.ItemsPerPage;
        int start = currentPage * perPage;
        int end = Math.Min(currentItems.Count, start + perPage);
        double gridW = metrics.Columns * metrics.TileWidth + Math.Max(0, metrics.Columns - 1) * metrics.GapX;
        pageGrid.Width = gridW + 1;
        pageGrid.HorizontalAlignment = HorizontalAlignment.Center;

        for (int i = start; i < end; i++)
        {
            int col = (i - start) % metrics.Columns;
            var entry = currentItems[i];
            var tile = CreateFolderItemTile(entry, col == metrics.Columns - 1 ? 0 : metrics.GapX, metrics.GapY);
            if (keepDraggedHidden && draggingEntry != null && entry.Id == draggingEntry.Id)
                tile.Opacity = 0;
            pageTiles.Add(tile);
            pageGrid.Children.Add(tile);
        }
    }

    Border CreateFolderItemTile(Entry entry, double rightMargin, double bottomMargin)
    {
        var l = owner.Layout;
        var m = metrics!;
        var root = new Border
        {
            Width = m.TileWidth,
            Height = m.TileHeight,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = owner.Store.Data.DoubleClickToOpen ? Cursors.Arrow : Cursors.Hand,
            Tag = entry,
            Margin = new Thickness(0, 0, rightMargin, bottomMargin),
            FocusVisualStyle = null
        };
        System.Windows.Automation.AutomationProperties.SetName(root, entry.Name);

        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var iconScale = new ScaleTransform(1, 1);
        var iconHost = new Grid
        {
            Width = m.IconSize,
            Height = m.IconSize,
            RenderTransformOrigin = new Point(0.5, 0.55),
            RenderTransform = iconScale
        };
        iconHost.Children.Add(Icons.View(owner.Icon(entry.Path, m.IconSize), m.IconSize, lightGlyphShadow: true));
        Theme.AddTileShadow(iconHost, root, () => owner.Store.Data.ReducedMotion);
        panel.Children.Add(iconHost);

        var label = new TextBlock
        {
            Text = entry.Name,
            Foreground = Theme.Ink,
            FontSize = l.DrawerLabelFontSize,
            FontFamily = Theme.Ui,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            Height = 2 * l.DrawerLabelLine,
            LineHeight = l.DrawerLabelLine,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, l.DrawerLabelGap, 0, 0),
            MaxWidth = Math.Max(32, m.TileWidth - 2)
        };
        panel.Children.Add(label);
        root.Child = panel;

        root.MouseEnter += (_, _) =>
        {
            root.Background = Theme.FillSoft;
            Anim.Retarget(iconScale, ScaleTransform.ScaleXProperty, 1.06, owner.Store.Data.ReducedMotion);
            Anim.Retarget(iconScale, ScaleTransform.ScaleYProperty, 1.06, owner.Store.Data.ReducedMotion);
        };
        root.MouseLeave += (_, _) =>
        {
            root.Background = Brushes.Transparent;
            Anim.Retarget(iconScale, ScaleTransform.ScaleXProperty, 1.0, owner.Store.Data.ReducedMotion);
            Anim.Retarget(iconScale, ScaleTransform.ScaleYProperty, 1.0, owner.Store.Data.ReducedMotion);
        };

        // Context menu with full drawer capabilities + "移出文件夹"
        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            owner.NotifyWpfMenuOpened(menu);
            EntryMenu.Fill(menu, owner, new[] { entry });
        };
        menu.Closed += (_, _) => owner.NotifyWpfMenuClosed(menu);
        root.ContextMenu = menu;
        root.PreviewMouseRightButtonDown += (_, _) =>
        {
            if (editingTitle) CommitTitleEdit();
            Native.SuppressAppStartingCursor();
        };

        // Click & drag inside folder (reorder / cross-page / drag out of folder)
        root.PreviewMouseLeftButtonDown += (_, a) =>
        {
            if (owner.MenuOpen || owner.Busy) return;
            if (editingTitle) CommitTitleEdit();
            draggingEntry = entry;
            draggingSourceTile = root;
            dragDownPoint = a.GetPosition(drawer.Surface);
            Native.GetCursorPos(out dragDownScreen);
            dragPressed = root.CaptureMouse();
            dragStarted = false;
            dragPendingIndex = -1;
            a.Handled = true;
        };
        root.PreviewMouseMove += (_, a) =>
        {
            if (!dragPressed || draggingSourceTile != root || draggingEntry == null) return;
            if (a.LeftButton != MouseButtonState.Pressed) { CancelInternalDrag(commit: false); return; }
            var surfacePos = a.GetPosition(drawer.Surface);
            if (!dragStarted && ExceededDragThreshold(surfacePos))
                StartInternalDrag();
            if (dragStarted)
                UpdateInternalDrag();
            a.Handled = true;
        };
        root.PreviewMouseLeftButtonUp += (_, a) =>
        {
            if (!dragPressed || draggingSourceTile != root || draggingEntry == null) return;
            bool wasStarted = dragStarted;
            var clicked = draggingEntry;
            bool insideTile = new Rect(root.RenderSize).Contains(a.GetPosition(root));
            if (wasStarted)
                CancelInternalDrag(commit: true);
            else
            {
                CancelInternalDrag(commit: false);
                if (insideTile) ActivateFolderEntry(clicked);
            }
            a.Handled = true;
        };
        root.LostMouseCapture += (_, _) =>
        {
            if (dragPressed && draggingSourceTile == root)
                CancelInternalDrag(commit: false);
        };
        root.Unloaded += (_, _) =>
        {
            if (dragPressed && draggingSourceTile == root)
                CancelInternalDrag(commit: false);
        };

        return root;
    }

    void ActivateFolderEntry(Entry entry)
    {
        if (owner.Store.Data.DoubleClickToOpen)
        {
            long now = Environment.TickCount64;
            int maxInterval = Math.Clamp(System.Windows.Forms.SystemInformation.DoubleClickTime, 250, 1200);
            if (pendingDoubleClickId == entry.Id && now - pendingDoubleClickAt <= maxInterval)
            {
                pendingDoubleClickId = null;
                pendingDoubleClickAt = 0;
                owner.Launch(entry);
            }
            else
            {
                pendingDoubleClickId = entry.Id;
                pendingDoubleClickAt = now;
            }
            return;
        }
        pendingDoubleClickId = null;
        owner.Launch(entry);
    }

    bool ExceededDragThreshold(Point surfacePos)
    {
        double threshold = Math.Max(5, SystemParameters.MinimumHorizontalDragDistance);
        if ((surfacePos - dragDownPoint).Length >= threshold) return true;
        if (!Native.GetCursorPos(out var now)) return false;
        double scale = Math.Max(1, VisualTreeHelper.GetDpi(drawer).DpiScaleX);
        double dx = now.X - dragDownScreen.X, dy = now.Y - dragDownScreen.Y;
        return dx * dx + dy * dy >= (threshold * scale) * (threshold * scale);
    }

    void StartInternalDrag()
    {
        try { StartInternalDragCore(); }
        catch { CancelInternalDrag(commit: false); throw; }
    }

    void StartInternalDragCore()
    {
        if (draggingEntry == null || draggingSourceTile == null) return;
        if (!drawer.IsVisible || !IsVisible || (!PointerSort.SkipLeftButtonPollingForTest && (Native.GetAsyncKeyState(1) & 0x8000) == 0))
        {
            CancelInternalDrag(commit: false);
            return;
        }
        dragStarted = true;
        owner.InternalDragging = true;
        CaptureDragNodeBounds();
        if (!dragStarted || draggingEntry == null || draggingSourceTile == null) return;

        double iconSize = owner.Layout.DrawerIcon;
        var preview = Icons.View(owner.Icon(draggingEntry.Path, iconSize), iconSize);
        dragGhostOffset = new Point(iconSize / 2, iconSize / 2);
        var ghostWin = new GlassWindow(material: false)
        {
            Width = iconSize,
            Height = iconSize,
            IsHitTestVisible = false,
            Opacity = 0.94,
            Content = preview,
            Title = "MacDrawer folder drag preview"
        };
        try
        {
            new System.Windows.Interop.WindowInteropHelper(ghostWin).EnsureHandle();
            if (!dragStarted || !dragPressed) return;
            var h = ghostWin.Handle;
            Native.SetWindowLongPtr(h, -20, (nint)(Native.GetWindowLongPtr(h, -20).ToInt64() | 0x20));
            Native.GetCursorPos(out var pt);
            MoveDragGhost(ghostWin, pt);
            ghostWin.Show();
            if (!dragStarted || !dragPressed) return;
            Native.SetWindowPos(h, -1, 0, 0, 0, 0, 0x213);
            dragGhost = ghostWin;
        }
        catch (Exception ex)
        {
            Program.Log(ex);
            CancelInternalDrag(commit: false);
            return;
        }
        finally
        {
            if (dragGhost != ghostWin)
            {
                try { ghostWin.Close(); } catch { }
            }
        }
        if (!dragStarted || dragGhost == null) return;
        draggingSourceTile.Opacity = 0;
        lastAppliedDragGhostPos = new(int.MinValue, int.MinValue);
        lastDragGhostMoveTick = 0;
        releasePending = false;
        dragWatchTimer.Start();
        UpdateInternalDrag();
    }

    void CaptureDragNodeBounds()
    {
        foreach (var n in dragNodes) { ReorderSpring.Cancel(n.Shift); n.Tile.RenderTransform = Transform.Identity; }
        dragNodes.Clear();
        if (drawer.Surface == null) return;
        foreach (var tile in pageTiles)
        {
            if (!tile.IsDescendantOf(drawer.Surface)) { CancelInternalDrag(commit: false); return; }
            var topLeft = tile.TransformToAncestor(drawer.Surface).Transform(new Point(0, 0));
            var shift = new TranslateTransform();
            tile.RenderTransform = shift;
            dragNodes.Add((tile, new Rect(topLeft, tile.RenderSize), shift));
        }
    }

    bool dragGhostMovePending;
    bool dragGhostFlushQueued;
    long lastDragGhostMoveTick;
    Native.Point pendingDragGhostPointer;
    Native.Point lastAppliedDragGhostPos = new(int.MinValue, int.MinValue);

    void QueueDragGhostMove(Native.Point raw)
    {
        pendingDragGhostPointer = raw;
        dragGhostMovePending = true;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - lastDragGhostMoveTick >= ReorderSpring.GhostMoveMinIntervalTicks)
        {
            FlushDragGhostMove();
            return;
        }
        if (dragGhostFlushQueued) return;
        dragGhostFlushQueued = true;
        drawer.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            dragGhostFlushQueued = false;
            FlushDragGhostMove();
        }));
    }

    void FlushDragGhostMove()
    {
        if (!dragGhostMovePending || !dragStarted || dragGhost == null) return;
        dragGhostMovePending = false;
        lastDragGhostMoveTick = System.Diagnostics.Stopwatch.GetTimestamp();
        MoveDragGhost(dragGhost, pendingDragGhostPointer, asyncPos: true);
    }

    void MoveDragGhost(GlassWindow ghost, Native.Point raw, bool asyncPos = false)
    {
        var scale = VisualTreeHelper.GetDpi(ghost);
        int x = raw.X - (int)Math.Round(dragGhostOffset.X * scale.DpiScaleX);
        int y = raw.Y - (int)Math.Round(dragGhostOffset.Y * scale.DpiScaleY);
        if (x == lastAppliedDragGhostPos.X && y == lastAppliedDragGhostPos.Y) return;
        lastAppliedDragGhostPos = new Native.Point(x, y);
        uint flags = asyncPos ? 0x4215u : 0x0211u; // Async no-zorder during drag frames to avoid blocking 165Hz VBlank
        Native.SetWindowPos(ghost.Handle, asyncPos ? 0 : -1, x, y, 0, 0, flags);
    }

    void UpdateInternalDrag()
    {
        if (!dragStarted || draggingEntry == null || dragGhost == null || drawer.Surface == null || metrics == null) return;
        Native.GetCursorPos(out var raw);
        QueueDragGhostMove(raw);
        var p = drawer.Surface.PointFromScreen(new Point(raw.X, raw.Y));

        // Check if dragged outside the folder card bounds -> smooth close & handoff to main grid PointerSort!
        var exitBounds = Rect.Inflate(targetCardRect, 14, 14);
        if (!exitBounds.Contains(p))
        {
            edgePageDirection = 0;
            edgePageTimer.Stop();
            var immediateExit = Rect.Inflate(targetCardRect, 34, 34);
            if (!immediateExit.Contains(p))
            {
                outOfBoundsTimer.Stop();
                HandoffDragOutsideFolder();
                return;
            }
            if (!pendingOutOfBounds)
            {
                pendingOutOfBounds = true;
                outOfBoundsTimer.Start();
            }
            return;
        }
        pendingOutOfBounds = false;
        outOfBoundsTimer.Stop();

        // Cross-page edge auto-flip when multi-page
        if (pageCount > 1)
        {
            double edgeZone = 42;
            if (p.X < targetCardRect.Left + edgeZone && currentPage > 0)
            {
                if (edgePageDirection != -1) { edgePageDirection = -1; edgePageTimer.Start(); }
            }
            else if (p.X > targetCardRect.Right - edgeZone && currentPage < pageCount - 1)
            {
                if (edgePageDirection != 1) { edgePageDirection = 1; edgePageTimer.Start(); }
            }
            else
            {
                edgePageDirection = 0;
                edgePageTimer.Stop();
            }
        }

        if (dragNodes.Count == 0) return;
        int fromLocal = dragNodes.FindIndex(n => n.Tile.Tag is Entry e && e.Id == draggingEntry.Id);
        var rowBounds = dragNodes.OrderBy(n => Math.Abs(n.Bounds.Top + n.Bounds.Height * 0.5 - p.Y)).First().Bounds;
        int gap = dragNodes.FindIndex(n => Math.Abs(n.Bounds.Top - rowBounds.Top) < rowBounds.Height * 0.45 && p.X < n.Bounds.Left + n.Bounds.Width * 0.5);
        if (p.Y < dragNodes[0].Bounds.Top) gap = 0;
        else if (p.Y > dragNodes[^1].Bounds.Bottom) gap = dragNodes.Count;
        else if (gap < 0) gap = dragNodes.FindLastIndex(n => Math.Abs(n.Bounds.Top - rowBounds.Top) < rowBounds.Height * 0.45) + 1;

        int localTarget = fromLocal >= 0
            ? Math.Clamp(gap - (gap > fromLocal ? 1 : 0), 0, dragNodes.Count - 1)
            : Math.Clamp(gap, 0, dragNodes.Count);
        int globalTarget = Math.Clamp(currentPage * metrics.ItemsPerPage + localTarget, 0, Math.Max(0, currentItems.Count - 1));
        if (globalTarget == dragPendingIndex) return;
        dragPendingIndex = globalTarget;

        if (fromLocal >= 0)
        {
            var order = Enumerable.Range(0, dragNodes.Count).Where(i => i != fromLocal).ToList();
            order.Insert(Math.Clamp(localTarget, 0, order.Count), fromLocal);
            for (int slot = 0; slot < order.Count; slot++)
            {
                int idx = order[slot];
                if (idx == fromLocal) continue;
                var n = dragNodes[idx];
                double tx = dragNodes[slot].Bounds.X - n.Bounds.X;
                double ty = dragNodes[slot].Bounds.Y - n.Bounds.Y;
                ReorderSpring.SetTarget(n.Shift, isX: true, tx, owner.Store.Data.ReducedMotion);
                ReorderSpring.SetTarget(n.Shift, isX: false, ty, owner.Store.Data.ReducedMotion);
            }
        }
    }

    void HandoffDragOutsideFolder()
    {
        if (!dragStarted || draggingEntry == null || folderId == null) return;
        var movedEntry = draggingEntry;
        CancelInternalDrag(commit: false);
        Close();
        drawer.BeginSeamlessDragForEntry(movedEntry);
    }

    void CancelInternalDrag(bool commit)
    {
        edgePageTimer.Stop();
        outOfBoundsTimer.Stop();
        dragWatchTimer.Stop();
        dragGhostMovePending = false;
        dragGhostFlushQueued = false;
        pendingOutOfBounds = false;
        edgePageDirection = 0;

        bool wasStarted = dragStarted;
        var entry = draggingEntry;
        var fid = folderId;
        int targetIdx = dragPendingIndex;

        dragPressed = false;
        dragStarted = false;
        dragPendingIndex = -1;

        var source = draggingSourceTile;
        draggingSourceTile = null;
        draggingEntry = null;
        var oldGhost = dragGhost;
        dragGhost = null;
        if (wasStarted) owner.InternalDragging = false;
        try { oldGhost?.Close(); } catch (Exception error) { Program.Log(error); }
        if (source != null)
        {
            source.Opacity = 1;
            if (source.IsMouseCaptured) source.ReleaseMouseCapture();
        }
        foreach (var n in dragNodes) { ReorderSpring.Cancel(n.Shift); n.Tile.RenderTransform = Transform.Identity; }
        dragNodes.Clear();

        if (commit && wasStarted && entry != null && fid != null && targetIdx >= 0)
            owner.ReorderFolderItem(fid, entry.Id, targetIdx);
    }

    internal void BeginTitleEdit()
    {
        if (folderId == null || owner.Store.GetFolder(folderId) is not { } folder) return;
        editingTitle = true;
        titleEditor.Text = folder.Name;
        titleLabel.Visibility = Visibility.Collapsed;
        titleEditorChrome.Visibility = Visibility.Visible;
        titleEditor.Visibility = Visibility.Visible;
        titleEditor.Focus();
        titleEditor.SelectAll();
        owner.UpdateModalRegions();
    }

    void CommitTitleEdit()
    {
        if (!editingTitle) return;
        editingTitle = false;
        var next = titleEditor.Text.Trim();
        titleEditor.Visibility = Visibility.Collapsed;
        titleEditorChrome.Visibility = Visibility.Collapsed;
        titleLabel.Visibility = Visibility.Visible;
        if (folderId != null && !string.IsNullOrWhiteSpace(next))
            owner.RenameFolder(folderId, next);
        else if (folderId != null && owner.Store.GetFolder(folderId) is { } folder)
            titleLabel.Text = folder.Name;
        owner.UpdateModalRegions();
    }

    internal void CancelTitleEdit()
    {
        if (!editingTitle) return;
        editingTitle = false;
        titleEditor.Visibility = Visibility.Collapsed;
        titleEditorChrome.Visibility = Visibility.Collapsed;
        titleLabel.Visibility = Visibility.Visible;
        if (folderId != null && owner.Store.GetFolder(folderId) is { } folder)
            titleLabel.Text = folder.Name;
        owner.UpdateModalRegions();
    }

    void SetExternalDragOverVisual(bool active)
    {
        if (externalFileDragOver == active) return;
        externalFileDragOver = active;
        ApplyThemeVisuals();
    }

    void OnCardExternalDragOver(object sender, DragEventArgs a)
    {
        if (!IsOpen || folderId == null) return;
        if (!a.Data.GetDataPresent(DataFormats.FileDrop) || a.Data.GetDataPresent("MacDrawer.Entry")) return;
        owner.SetExternalFileDrag(true);
        var effect = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
        a.Effects = effect;
        SetExternalDragOverVisual(effect != DragDropEffects.None);
        a.Handled = true;
    }

    void OnCardExternalDrop(object sender, DragEventArgs a)
    {
        SetExternalDragOverVisual(false);
        if (!IsOpen || folderId == null) return;
        if (!a.Data.GetDataPresent(DataFormats.FileDrop) || a.Data.GetDataPresent("MacDrawer.Entry")) return;
        var effect = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
        a.Effects = owner.CommitExternalFileDropToFolder(folderId, a.Data, effect);
        owner.SetExternalFileDrag(false);
        a.Handled = true;
    }

    void StartMotion(double target)
    {
        motionStartRect = presentedCardRect;
        motionEndRect = target == 1.0 ? targetCardRect : sourcePlateRect;
        motion = new FolderPresentationMotion(progress, target, velocity, 0);
        motionFirstFrame = null;
        ApplyPresentationState(progress, 0);
        if (!animationHooked)
        {
            animationHooked = true;
            CompositionTarget.Rendering += OnAnimationTick;
        }
    }

    void StopAnimationLoop()
    {
        if (!animationHooked) return;
        animationHooked = false;
        CompositionTarget.Rendering -= OnAnimationTick;
        motion = null;
        motionFirstFrame = null;
        lastAnimationFrame = null;
    }

    void OnAnimationTick(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs frame) AdvancePresentation(frame.RenderingTime);
    }

    internal void AdvancePresentation(TimeSpan frameTime)
    {
        if (motion == null || frameTime == lastAnimationFrame) return;
        motionFirstFrame ??= frameTime;
        double elapsed = (frameTime - motionFirstFrame.Value).TotalSeconds;
        double frameSeconds = lastAnimationFrame is { } last ? (frameTime - last).TotalSeconds : 0;
        lastAnimationFrame = frameTime;
        progress = motion.PositionAt(elapsed);
        velocity = motion.VelocityAt(elapsed);
        presentedCardRect = FolderPresentationMotion.LerpRect(motionStartRect, motionEndRect, motion.FractionAt(elapsed));
        ApplyPresentationState(progress, frameSeconds);

        if (motion.IsCompleted(elapsed))
        {
            if (motion.Target == 0) FinishClosed();
            else if (contentVisibility == 1 && switchCoverOpacity == 0) StopAnimationLoop();
        }
    }

    static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    static double BaseCoverOpacity(double p) => 1.0 - SmoothStep(p * 6.0);
    double CoverOpacity(double p) => Math.Min(1, BaseCoverOpacity(p) + switchCoverOpacity);
    double PresentedContentAlpha(double p) => SmoothStep((p - 0.25) / 0.75) * contentVisibility;

    void ApplyPresentationState(double p, double frameSeconds)
    {
        dimmer.Opacity = p;

        // Backdrop depth recession (LaunchNext: 1.0 -> 0.97) + soft blur (0 -> 14)
        double scale = 1.0 - 0.03 * p;
        backdropScale.ScaleX = scale;
        backdropScale.ScaleY = scale;
        if (p > 0)
        {
            backdropBlur.Radius = 18.0 * p;
            if (!ReferenceEquals(backdropTarget.Effect, backdropBlur))
                backdropTarget.Effect = backdropBlur;
        }
        else if (backdropTarget.Effect != null)
        {
            backdropTarget.Effect = null;
        }

        if (contentFolderId != folderId)
        {
            contentVisibility = Math.Max(0, contentVisibility - frameSeconds / 0.045);
            if (PresentedContentAlpha(p) == 0) PresentFolderContent();
        }
        else
        {
            contentVisibility = Math.Min(1, contentVisibility + frameSeconds / 0.065);
        }
        cardScale.ScaleX = presentedCardRect.Width / layoutCardRect.Width;
        cardScale.ScaleY = presentedCardRect.Height / layoutCardRect.Height;
        cardTranslate.X = presentedCardRect.X - layoutCardRect.X + (presentedCardRect.Width - layoutCardRect.Width) * 0.5;
        cardTranslate.Y = presentedCardRect.Y - layoutCardRect.Y + (presentedCardRect.Height - layoutCardRect.Height) * 0.5;
        cardBorder.Opacity = SmoothStep(p * 3.2);
        double contentAlpha = PresentedContentAlpha(p);
        cardInner.Opacity = contentAlpha;
        titleHost.Opacity = contentAlpha;
        prevPageBtn.Opacity = nextPageBtn.Opacity = contentAlpha;
        stageCanvas.IsHitTestVisible = openingTarget;
        bool interactive = contentFolderId == folderId && contentAlpha > 0;
        cardInner.IsHitTestVisible = titleHost.IsHitTestVisible =
            prevPageBtn.IsHitTestVisible = nextPageBtn.IsHitTestVisible = interactive;
        titleTranslate.Y = presentedCardRect.Y - layoutCardRect.Y + (1.0 - p) * 14.0;

        drawer.RestoreFolderCovers(frameSeconds);
        switchCoverOpacity = Math.Max(0, switchCoverOpacity - frameSeconds / 0.06);
        drawer.SetPresentedFolderId(folderId, CoverOpacity(p));
    }

    void FinishClosed()
    {
        StopAnimationLoop();
        progress = 0;
        velocity = 0;
        openingTarget = false;
        SetExternalDragOverVisual(false);
        presentedCardRect = sourcePlateRect;
        switchCoverOpacity = 0;
        ApplyPresentationState(0, 0);
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        folderId = null;
        contentFolderId = null;
        contentVisibility = 1;
        drawer.SetPresentedFolderId(null);
        drawer.RestoreFolderCovers(0.06);
    }

    static void DetachTileIcon(Border tile)
    {
        if (tile.Child is not StackPanel panel) return;
        foreach (var g in panel.Children.OfType<Grid>())
            foreach (var host in g.Children.OfType<IconViewHost>())
                host.Detach();
    }
}
