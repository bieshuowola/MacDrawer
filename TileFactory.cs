using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;

namespace MacDrawer;

// Dedicated drawer tile factory (decoupled from the retired DockWindow).
internal sealed class TileFactory
{
    readonly Controller owner;
    string? pendingDoubleClickId;
    long pendingDoubleClickAt;
    static readonly CubicEase hoverEase = CreateHoverEase();
    static CubicEase CreateHoverEase() { var e = new CubicEase { EasingMode = EasingMode.EaseOut }; e.Freeze(); return e; }

    internal TileFactory(Controller owner) => this.owner = owner;

    internal void ClearDoubleClickState()
    {
        pendingDoubleClickId = null;
        pendingDoubleClickAt = 0;
    }

    static void AnimateIcon(FrameworkElement iconHost, double target)
    {
        if (iconHost.RenderTransform is not ScaleTransform scale) return;
        if (!Anim.Allowed) { scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); scale.BeginAnimation(ScaleTransform.ScaleYProperty, null); scale.ScaleX = scale.ScaleY = target; return; }
        var duration = TimeSpan.FromMilliseconds(120);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, duration) { EasingFunction = hoverEase });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(target, duration) { EasingFunction = hoverEase });
    }

    static bool MovedPastThreshold(Point start, Native.Point startScreen, Point current, double scale)
    {
        double threshold = Math.Max(5, SystemParameters.MinimumHorizontalDragDistance);
        if ((current - start).Length >= threshold) return true;
        if (!Native.GetCursorPos(out var now)) return false;
        double dx = now.X - startScreen.X, dy = now.Y - startScreen.Y;
        return dx * dx + dy * dy >= (threshold * scale) * (threshold * scale);
    }

    static bool InCenterDropZone(FrameworkElement root, DragEventArgs a)
    {
        var p = a.GetPosition(root);
        double w = root.ActualWidth, h = root.ActualHeight;
        if (w <= 0 || h <= 0) return true;
        double mx = w * 0.175, my = h * 0.175;
        return p.X >= mx && p.X <= w - mx && p.Y >= my && p.Y <= h - my;
    }

    static bool AcceptsFileDropTarget(Entry e) =>
        e.IsAppFolder || Controller.ResolveDirectoryTarget(e) != null || ShellDrop.IsExecutableTarget(e.Path) ||
        e.Path.Equals("::{645FF040-5081-101B-9F08-00AA002F954E}", StringComparison.OrdinalIgnoreCase);

    bool ReorderIntent(DragEventArgs a, Entry e) =>
        a.Data.GetDataPresent("MacDrawer.Entry") &&
        owner.Store.Data.Mode == "自定义" &&
        !Native.IsControlDown() && !Native.IsShiftDown() &&
        !string.Equals(a.Data.GetData("MacDrawer.Entry") as string, e.Id, StringComparison.Ordinal) &&
        !e.IsAppFolder &&
        Controller.ResolveDirectoryTarget(e) == null;

    static DragDropEffects ReorderEffect(DragEventArgs a) =>
        (a.AllowedEffects & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.Copy;

    void ActivateTile(Entry e)
    {
        if (e.IsAppFolder)
        {
            ClearDoubleClickState();
            owner.Launch(e);
            return;
        }
        if (owner.Store.Data.DoubleClickToOpen)
        {
            long now = Environment.TickCount64;
            int maxInterval = Math.Clamp(System.Windows.Forms.SystemInformation.DoubleClickTime, 250, 1200);
            if (pendingDoubleClickId == e.Id && now - pendingDoubleClickAt <= maxInterval)
            {
                ClearDoubleClickState();
                owner.Launch(e);
            }
            else
            {
                pendingDoubleClickId = e.Id;
                pendingDoubleClickAt = now;
            }
            return;
        }
        ClearDoubleClickState();
        owner.Launch(e);
    }

    internal FrameworkElement Create(Entry e)
    {
        var l = owner.Layout;
        bool listView = owner.Store.Data.ListView;
        var box = l.DrawerTile;
        var height = l.DrawerTileHeight;
        var iconSize = listView ? l.ListIcon : l.DrawerIcon;
        var root = new Border
        {
            Width = box,
            Height = height,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            AllowDrop = true,
            Cursor = owner.Store.Data.DoubleClickToOpen ? Cursors.Arrow : Cursors.Hand,
            Tag = e,
            Margin = new Thickness(0, 0, l.GapX, l.RowHeight - l.DrawerTileHeight),
            BorderThickness = new Thickness(1),
            FocusVisualStyle = null
        };
        System.Windows.Automation.AutomationProperties.SetName(root, e.Name);
        System.Windows.Automation.AutomationProperties.SetHelpText(root, e.Name);

        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var iconScale = new ScaleTransform(1, 1);
        var iconHost = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            RenderTransformOrigin = new Point(.5, .55),
            RenderTransform = iconScale,
            Tag = e.IsAppFolder ? (object)FolderCoverVisual.Signature(owner, e.Id, iconSize) : (e.Path, iconSize)
        };
        if (e.IsAppFolder)
        {
            iconHost.Children.Add(FolderCoverVisual.Create(owner, e.Id, iconSize));
            Theme.AddTileShadow(iconHost, root, () => owner.Store.Data.ReducedMotion);
        }
        else
        {
            iconHost.Children.Add(Icons.View(owner.Icon(e.Path, iconSize), iconSize, lightGlyphShadow: true));
            Theme.AddTileShadow(iconHost, root, () => owner.Store.Data.ReducedMotion);
        }
        panel.Children.Add(iconHost);

        var label = new TextBlock
        {
            Text = e.Name,
            Foreground = Theme.Ink,
            FontSize = l.DrawerLabelFontSize,
            FontFamily = Theme.Ui,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            Height = 2 * l.DrawerLabelLine,
            LineHeight = l.DrawerLabelLine,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, l.DrawerLabelGap, 2, 0),
            MaxWidth = box - 4
        };
        panel.Children.Add(label);
        root.Child = panel;

        root.MouseMove += (_, _) => owner.Drawer?.TrackTileTip(root);
        root.MouseLeave += (_, _) => { owner.Drawer?.DismissTileTip(); owner.Drawer?.PaintTile(root); AnimateIcon(iconHost, 1); };
        root.MouseEnter += (_, _) => { owner.Drawer?.PaintTile(root); owner.Drawer?.TrackTileTip(root); AnimateIcon(iconHost, 1.05); };

        Point start = default; Native.Point startScreen = default; bool dragged = false, pressedHere = false, selectionHandled = false;
        PointerSort.Attach(
            root, owner.Drawer,
            () => !owner.MenuOpen && !owner.Busy && !owner.InternalDragging,
            () => owner.Drawer!.SortTiles(),
            () => owner.Drawer?.Scroller,
            (ids, id, index) => owner.CommitSort(ids, id, index),
            active => { if (active) ClearDoubleClickState(); owner.InternalDragging = active; },
            () =>
            {
                if (Native.IsControlDown() || Native.IsShiftDown())
                {
                    var ctrl = Native.IsControlDown(); var shift = Native.IsShiftDown();
                    ClearDoubleClickState();
                    owner.Drawer?.FocusGrid();
                    owner.Drawer?.ClickSelect(e, ctrl, shift);
                    return;
                }
                ActivateTile(e);
            },
            () =>
            {
                owner.Drawer!.FocusGrid();
                if (owner.Drawer.IsSelected(e) != true) owner.Drawer.ClickSelect(e, false, false);
            },
            external: e.IsAppFolder ? null : () =>
            {
                ClearDoubleClickState();
                owner.InternalDragging = true;
                try
                {
                    var data = ShellOps.DragData(e.Id, owner.DragPaths(e), false, "drawer", e.IsAlias);
                    System.Windows.DragDrop.DoDragDrop(root, data, DragDropEffects.Copy | DragDropEffects.Link | (e.IsAlias ? DragDropEffects.None : DragDropEffects.Move));
                }
                finally { owner.InternalDragging = false; owner.FinishDrag(); }
            },
            reduced: () => owner.Store.Data.ReducedMotion,
            prepare: () => owner.SettleDrawerMotion(),
            owner: owner,
            sortAllowed: () => owner.Store.Data.Mode == "自定义");

        root.PreviewMouseLeftButtonDown += (_, a) =>
        {
            if (owner.MenuOpen || owner.Busy) return;
            start = a.GetPosition(root); Native.GetCursorPos(out startScreen);
            dragged = false; pressedHere = root.CaptureMouse(); selectionHandled = false;
            bool ctrl = Native.IsControlDown();
            bool shift = Native.IsShiftDown();
            if (ctrl || shift)
            {
                selectionHandled = true;
                ClearDoubleClickState();
                owner.Drawer?.FocusGrid();
                owner.Drawer?.ClickSelect(e, ctrl, shift);
                a.Handled = true;
                return;
            }
            owner.Drawer?.FocusGrid();
            if (owner.Drawer?.IsSelected(e) != true) owner.Drawer?.ClickSelect(e, false, false);
        };
        root.PreviewMouseMove += (_, a) =>
        {
            if (a.LeftButton != MouseButtonState.Pressed || dragged || !pressedHere) return;
            if (!MovedPastThreshold(start, startScreen, a.GetPosition(root), owner.Scale)) return;
            dragged = true; pressedHere = false; ClearDoubleClickState(); root.ReleaseMouseCapture(); owner.InternalDragging = true;
            try
            {
                var reference = e.IsAlias || (owner.Drawer?.Selection.Any(x => x.IsAlias) == true);
                var data = ShellOps.DragData(e.Id, owner.DragPaths(e), !reference && Native.IsShiftDown(), "drawer", reference);
                System.Windows.DragDrop.DoDragDrop(root, data, DragDropEffects.Copy | DragDropEffects.Link | (reference ? DragDropEffects.None : DragDropEffects.Move));
            }
            finally { owner.InternalDragging = false; owner.FinishDrag(); }
        };
        root.LostMouseCapture += (_, _) => { pressedHere = false; selectionHandled = false; };
        root.Unloaded += (_, _) => { pressedHere = false; selectionHandled = false; };
        root.MouseLeftButtonUp += (_, a) =>
        {
            bool moved = dragged || MovedPastThreshold(start, startScreen, a.GetPosition(root), owner.Scale);
            bool shouldOpen = pressedHere && !moved && !selectionHandled && !owner.InternalDragging && !owner.MenuOpen && !owner.Busy &&
                PointerSort.Active == null && new Rect(root.RenderSize).Contains(a.GetPosition(root)) &&
                !Native.IsControlDown() && !Native.IsShiftDown();
            if (moved && pressedHere) ClearDoubleClickState();
            pressedHere = false; selectionHandled = false;
            if (root.IsMouseCaptured) root.ReleaseMouseCapture();
            if (shouldOpen) ActivateTile(e);
            a.Handled = true;
        };

        root.PreviewMouseRightButtonDown += (_, _) =>
        {
            pressedHere = false; selectionHandled = false;
            if (root.IsMouseCaptured) root.ReleaseMouseCapture();
            ClearDoubleClickState();
            Native.SuppressAppStartingCursor();
            owner.Drawer?.FocusGrid();
            if (owner.Drawer?.IsSelected(e) != true) owner.Drawer?.ClickSelect(e, false, false);
        };

        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            owner.NotifyWpfMenuOpened(menu);
            var entries = owner.Drawer?.Selection ?? new[] { e };
            if (entries.Count == 0) entries = new[] { e };
            EntryMenu.Fill(menu, owner, entries);
        };
        menu.Closed += (_, _) => owner.NotifyWpfMenuClosed(menu);
        root.ContextMenu = menu;
        root.ContextMenuOpening += (_, a) => { a.Handled = true; owner.Drawer?.OpenItemMenu(root, false); };

        ShellDrop? bridge = null; string[]? files = null; bool entered = false;
        void Reset() { bridge?.Dispose(); bridge = null; files = null; entered = false; }
        bool RejectTileDrop(DragEventArgs a)
        {
            if (!a.Data.GetDataPresent("MacDrawer.Entry") || Controller.ResolveDirectoryTarget(e) != null) return false;
            Reset(); a.Effects = DragDropEffects.None; a.Handled = true; return true;
        }

        root.DragEnter += (_, a) =>
        {
            if (ReorderIntent(a, e)) { a.Effects = ReorderEffect(a); a.Handled = true; return; }
            if (e.IsAppFolder && a.Data.GetDataPresent(DataFormats.FileDrop) && !a.Data.GetDataPresent("MacDrawer.Entry"))
            {
                owner.SetExternalFileDrag(true);
                a.Effects = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
                if (a.Effects != DragDropEffects.None) owner.Drawer?.SetDropTarget(e);
                a.Handled = true;
                return;
            }
            if (RejectTileDrop(a)) return;
            if (a.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (!AcceptsFileDropTarget(e) || !InCenterDropZone(root, a)) { Reset(); return; }
                Reset(); files = (string[])a.Data.GetData(DataFormats.FileDrop);
                bridge = new ShellDrop(e.IsVirtual ? e.ShellVerb ?? "" : e.Path, files);
                Native.GetCursorPos(out var p);
                a.Effects = (DragDropEffects)bridge.Enter((uint)a.KeyStates, p, (uint)a.AllowedEffects);
                if (a.Effects != DragDropEffects.None) owner.Drawer?.SetDropTarget(e);
                entered = true; a.Handled = true;
            }
        };
        root.DragOver += (_, a) =>
        {
            if (ReorderIntent(a, e)) { a.Effects = ReorderEffect(a); a.Handled = true; return; }
            if (e.IsAppFolder && a.Data.GetDataPresent(DataFormats.FileDrop) && !a.Data.GetDataPresent("MacDrawer.Entry"))
            {
                owner.SetExternalFileDrag(true);
                a.Effects = Controller.ImportEffect(a.KeyStates, a.AllowedEffects);
                if (a.Effects != DragDropEffects.None) owner.Drawer?.SetDropTarget(e);
                a.Handled = true;
                return;
            }
            if (RejectTileDrop(a)) return;
            if (files != null && bridge != null)
            {
                Native.GetCursorPos(out var p);
                a.Effects = (DragDropEffects)bridge.Over((uint)a.KeyStates, p, (uint)a.AllowedEffects);
                a.Handled = true;
            }
        };
        root.DragLeave += (_, _) => { owner.Drawer?.SetDropTarget(null); Reset(); };
        root.Drop += (_, a) =>
        {
            if (ReorderIntent(a, e))
            {
                var scope = owner.Drawer!.SortTiles().Select(x => ((Entry)x.Tag).Id).ToArray();
                owner.CommitSort(scope, (string)a.Data.GetData("MacDrawer.Entry"), Array.IndexOf(scope, e.Id));
                a.Effects = ReorderEffect(a); a.Handled = true; return;
            }
            if (e.IsAppFolder && a.Data.GetDataPresent(DataFormats.FileDrop) && !a.Data.GetDataPresent("MacDrawer.Entry"))
            {
                try
                {
                    a.Effects = owner.CommitExternalFileDropToFolder(e.Id, a.Data, Controller.ImportEffect(a.KeyStates, a.AllowedEffects));
                }
                finally
                {
                    owner.Drawer?.SetDropTarget(null);
                    owner.SetExternalFileDrag(false);
                    Reset();
                }
                a.Handled = true;
                return;
            }
            if (RejectTileDrop(a)) return;
            if (a.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (!AcceptsFileDropTarget(e) || !InCenterDropZone(root, a)) { Reset(); return; }
                bool keepDrawer = !ShellDrop.IsExecutableTarget(e.Path);
                if (keepDrawer) owner.BeginInternalDropProtection();
                owner.Busy = true;
                try
                {
                    Native.GetCursorPos(out var p);
                    if (!entered) { files = (string[])a.Data.GetData(DataFormats.FileDrop); bridge = new ShellDrop(e.IsVirtual ? e.ShellVerb ?? "" : e.Path, files); bridge.Enter((uint)a.KeyStates, p, (uint)a.AllowedEffects); }
                    var effect = bridge?.Drop((uint)a.KeyStates, p, (uint)a.AllowedEffects) ?? 0;
                    a.Effects = (DragDropEffects)effect;
                    if (effect == 0) owner.Notify("此目标未接受文件。", false);
                    else if (!ShellDrop.IsExecutableTarget(e.Path)) owner.SyncDesktopNow();
                }
                catch (Exception ex) { owner.Notify("拖放未完成：" + ex.Message); a.Effects = DragDropEffects.None; }
                finally { owner.Drawer?.SetDropTarget(null); owner.SetExternalFileDrag(false); Reset(); if (keepDrawer) owner.EndInternalDropProtection(true); owner.Busy = false; }
                a.Handled = true;
            }
        };
        root.Unloaded += (_, _) => Reset();
        return root;
    }
}
