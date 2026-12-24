using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace MacDrawer;

internal static class Dialogs
{
    static GlassWindow WindowShell(string title, double width, double height, bool showInTaskbar = false, bool topmost = true)
    {
        var w = new GlassWindow(interactive: true, showInTaskbar: showInTaskbar, topmost: topmost)
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(27, 33, 45)),
            Topmost = topmost,
            ShowInTaskbar = showInTaskbar,
            FontFamily = Theme.Ui,
            UseLayoutRounding = true
        };
        TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(w, TextRenderingMode.ClearType);
        w.KeyDown += (_, a) => { if (a.Key == Key.Escape && !a.Handled) { a.Handled = true; w.Close(); } };
        return w;
    }

    static Border Card(UIElement child) => new()
    {
        Child = child,
        CornerRadius = new CornerRadius(11),
        Padding = new Thickness(14, 5, 14, 7),
        Background = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        Margin = new Thickness(0, 0, 0, 5)
    };

    static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontFamily = Theme.Ui,
        Foreground = Theme.Faint,
        Margin = new Thickness(2, 8, 0, 4)
    };

    public static Window Settings(Controller c)
    {
        var area = c.WorkArea;
        var w = WindowShell("MacDrawer 设置", Math.Min(476, Math.Max(290, (area.Right - area.Left) / c.Scale - 24)), Math.Min(880, Math.Max(320, (area.Bottom - area.Top) / c.Scale - 36)), showInTaskbar: true, topmost: false);
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.SourceInitialized += (_, _) => ShellIdentity.ApplyWindowAppId(w.Handle, ShellIdentity.SettingsAppUserModelId, preventPinning: true);
        var body = new StackPanel { Margin = new Thickness(20, 0, 20, 12) };
        var data = c.Store.Data;
        bool correcting = false;

        void Group(string title, params UIElement[] rows)
        {
            body.Children.Add(Section(title));
            var panel = new StackPanel();
            foreach (var row in rows) panel.Children.Add(row);
            body.Children.Add(Card(panel));
        }

        Button ButtonFor(string label, Action click)
        {
            var button = new Button { Style = Theme.Style("Pill"), Content = label, Height = 30, MinHeight = 30, Padding = new Thickness(11, 0, 11, 0), VerticalContentAlignment = VerticalAlignment.Center, UseLayoutRounding = true, SnapsToDevicePixels = true };
            button.Click += (_, _) => click();
            return button;
        }

        UIElement Row(string label, FrameworkElement control)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3), MinHeight = 32, UseLayoutRounding = true };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = Theme.Text(label, 13);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.TextWrapping = TextWrapping.Wrap;
            text.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(text, 0); row.Children.Add(text);
            control.HorizontalAlignment = HorizontalAlignment.Right;
            control.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(control, label);
            Grid.SetColumn(control, 1); row.Children.Add(control);
            return row;
        }

        CheckBox Toggle(bool value, Func<bool, bool> save)
        {
            var toggle = new CheckBox { Style = Theme.Style("Switch"), IsChecked = value };
            toggle.Click += (_, _) => { bool next = toggle.IsChecked == true; if (!save(next)) toggle.IsChecked = !next; };
            return toggle;
        }

        ComboBox Choice(IEnumerable<string> values, int selected) =>
            new() { Style = Theme.Style("Combo"), Width = 142, ItemsSource = values, SelectedIndex = selected };

        // --- Taskbar entry & pin helper ---
        var pinHintText = Theme.Text("单击任务栏图标可弹出或收起抽屉，支持自由拖动位置；桌面快捷方式用于打开设置。", 11.5, true);
        pinHintText.TextWrapping = TextWrapping.Wrap;
        pinHintText.LineHeight = 17.5;
        pinHintText.Margin = new Thickness(0, 4, 0, 3);
        var pinTaskbarBtn = ButtonFor("固定到任务栏", () => { });
        pinTaskbarBtn.Click += async (_, _) =>
        {
            pinTaskbarBtn.IsEnabled = false;
            try
            {
                var (_, _, msg) = await ShellIdentity.TryRequestPinToTaskbarAsync();
                pinHintText.Text = msg;
            }
            finally { pinTaskbarBtn.IsEnabled = true; }
        };
        var taskbarBlock = new StackPanel();
        taskbarBlock.Children.Add(Row("任务栏抽屉入口", pinTaskbarBtn));
        taskbarBlock.Children.Add(pinHintText);
        Group("任务栏入口", taskbarBlock);

        // --- General ---
        var startup = Toggle(Controller.StartupEnabled(), value =>
        {
            try { Controller.SetStartup(value); return true; }
            catch (Exception error) { DiagnosticsLog.Error(error, "settings.startup"); c.Notify("无法保存开机启动设置。"); return false; }
        });
        var motion = Toggle(data.ReducedMotion, value => c.SaveSetting(() => data.ReducedMotion, v => data.ReducedMotion = v, value));
        var openMode = Choice(new[] { "单击打开", "双击打开" }, data.DoubleClickToOpen ? 1 : 0);
        openMode.SelectionChanged += (_, _) =>
        {
            if (correcting || openMode.SelectedIndex < 0) return;
            if (!c.SaveSetting(() => data.DoubleClickToOpen, v => data.DoubleClickToOpen = v, openMode.SelectedIndex == 1))
            {
                correcting = true; openMode.SelectedIndex = data.DoubleClickToOpen ? 1 : 0; correcting = false;
            }
            else { c.Tiles.ClearDoubleClickState(); c.Drawer?.ApplySelectionVisuals(); }
        };
        Group("常规", Row("开机自启动", startup), Row("减少动画效果", motion), Row("抽屉图标打开方式", openMode));

        // --- Dual independent shortcut bindings (Toggle Drawer & Pin/Unpin Drawer) ---
        int activeRecorder = 0; // 0 = none, 1 = toggle, 2 = pin
        var held = new HashSet<int>();
        var swallowAfterRecord = new HashSet<int>();
        string? recordingError = null;

        var toggleBindBtn = ButtonFor(c.ToggleShortcutDisplay, () => { });
        var toggleClearBtn = ButtonFor("清除", () => { });
        var pinBindBtn = ButtonFor(c.PinShortcutDisplay, () => { });
        var pinClearBtn = ButtonFor("清除", () => { });

        foreach (var b in new[] { toggleBindBtn, pinBindBtn })
        {
            b.MinWidth = 132; b.Padding = new Thickness(12, 0, 12, 0); b.Margin = new Thickness(0); b.Effect = null;
            InputMethod.SetIsInputMethodEnabled(b, false);
        }
        foreach (var b in new[] { toggleClearBtn, pinClearBtn })
        {
            b.MinWidth = 54; b.Padding = new Thickness(11, 0, 11, 0); b.Margin = new Thickness(6, 0, 0, 0); b.Effect = null;
        }

        var shortcutHint = Theme.Text("支持单键或 2～4 键组合，按下录制、松开保存、Esc 取消。两项快捷键自动防冲突，并在全屏游戏和文本输入场景下防误触。", 11.5, true);
        shortcutHint.TextWrapping = TextWrapping.Wrap;
        shortcutHint.LineHeight = 17.5;
        shortcutHint.Margin = new Thickness(0, 5, 0, 3);

        void RefreshShortcutButtons()
        {
            toggleBindBtn.Content = activeRecorder == 1 ? (recordingError ?? "请按下按键…") : c.ToggleShortcutDisplay;
            pinBindBtn.Content = activeRecorder == 2 ? (recordingError ?? "请按下按键…") : c.PinShortcutDisplay;
            System.Windows.Automation.AutomationProperties.SetItemStatus(toggleBindBtn, (string)toggleBindBtn.Content);
            System.Windows.Automation.AutomationProperties.SetItemStatus(pinBindBtn, (string)pinBindBtn.Content);
            toggleClearBtn.IsEnabled = activeRecorder == 0 && c.HasToggleShortcut;
            pinClearBtn.IsEnabled = activeRecorder == 0 && c.HasPinShortcut;
        }

        void EndRecording(bool preserveHeldToSwallow = false)
        {
            activeRecorder = 0;
            c.SetShortcutRecording(false);
            if (preserveHeldToSwallow)
                swallowAfterRecord.UnionWith(held);
            held.Clear();
            recordingError = null;
            RefreshShortcutButtons();
        }

        static Key ResolveKey(KeyEventArgs a)
        {
            var k = a.Key == Key.System ? a.SystemKey : a.Key;
            if (k == Key.ImeProcessed) k = a.ImeProcessedKey;
            return k;
        }

        void StartRecorder(int slot, Button btn)
        {
            if (activeRecorder == slot) { EndRecording(); return; }
            swallowAfterRecord.Clear();
            held.Clear();
            recordingError = null;
            activeRecorder = slot;
            c.SetShortcutRecording(true);
            RefreshShortcutButtons();
            btn.Focus();
        }

        toggleBindBtn.Click += (_, _) => StartRecorder(1, toggleBindBtn);
        pinBindBtn.Click += (_, _) => StartRecorder(2, pinBindBtn);
        toggleClearBtn.Click += (_, _) => { swallowAfterRecord.Clear(); c.SetToggleShortcut(null, out _); EndRecording(); };
        pinClearBtn.Click += (_, _) => { swallowAfterRecord.Clear(); c.SetPinShortcut(null, out _); EndRecording(); };
        RefreshShortcutButtons();

        w.PreviewKeyDown += (_, a) =>
        {
            var key = ResolveKey(a);
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (activeRecorder == 0)
            {
                if (swallowAfterRecord.Contains(vk)) a.Handled = true;
                return;
            }
            a.Handled = true;
            if (key == Key.Escape)
            {
                held.Add(vk);
                EndRecording(preserveHeldToSwallow: true);
                return;
            }
            if (a.IsRepeat) return;
            if (vk <= 0) return;
            if (held.Count == 0) recordingError = null;
            held.Add(vk);
            var keys = held.Select(ShortcutBinding.Normalize).Distinct().ToArray();
            if (recordingError == null)
            {
                if (keys.Length > ShortcutBinding.MaxKeys) recordingError = "最多支持四键，请重试";
                else if (keys.Any(member => !ShortcutBinding.CanRecord(member))) recordingError = "不支持此键，请重试";
                else
                {
                    var targetBtn = activeRecorder == 1 ? toggleBindBtn : pinBindBtn;
                    targetBtn.Content = string.Join(" + ", keys.Select(Native.KeyName));
                }
            }
            if (recordingError != null) RefreshShortcutButtons();
        };

        w.PreviewKeyUp += (_, a) =>
        {
            var key = ResolveKey(a);
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (activeRecorder == 0)
            {
                if (swallowAfterRecord.Remove(vk)) a.Handled = true;
                return;
            }
            a.Handled = true;
            if (!held.Contains(vk)) return;
            var binding = recordingError == null ? ShortcutBinding.Create(held) : null;
            held.Remove(vk);
            if (recordingError != null) return;
            if (binding == null) recordingError = "请搭配主键使用";
            else
            {
                string? err;
                bool ok = activeRecorder == 1 ? c.SetToggleShortcut(binding, out err) : c.SetPinShortcut(binding, out err);
                if (ok) { EndRecording(preserveHeldToSwallow: true); return; }
                recordingError = err ?? "绑定未保存，请重试";
            }
            RefreshShortcutButtons();
        };

        nint SysMenuHook(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
        {
            const int wmSysCommand = 0x0112, scKeyMenu = 0xF100, wmSysChar = 0x0106, wmSysDeadChar = 0x0107;
            if ((activeRecorder != 0 || swallowAfterRecord.Count > 0) &&
                (msg is wmSysChar or wmSysDeadChar || (msg == wmSysCommand && (wp.ToInt64() & 0xFFF0) == scKeyMenu)))
                handled = true;
            return 0;
        }
        w.SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(w).Handle)?.AddHook(SysMenuHook);
        w.Closed += (_, _) => { swallowAfterRecord.Clear(); c.SetShortcutRecording(false); if (PresentationSource.FromVisual(w) is HwndSource src) src.RemoveHook(SysMenuHook); };
        w.Deactivated += (_, _) => { swallowAfterRecord.Clear(); if (activeRecorder != 0) EndRecording(); else c.SetShortcutRecording(false); };

        var togglePanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        togglePanel.Children.Add(toggleBindBtn); togglePanel.Children.Add(toggleClearBtn);
        var pinPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        pinPanel.Children.Add(pinBindBtn); pinPanel.Children.Add(pinClearBtn);
        Group("快捷键", Row("弹出／收起抽屉", togglePanel), Row("固定／取消固定抽屉", pinPanel), shortcutHint);

        // --- Appearance & Display ---
        string[] themes = { "system", "light", "dark" };
        var appearance = Choice(new[] { "跟随 Windows", "浅色", "深色" }, Math.Max(0, Array.IndexOf(themes, data.Appearance)));
        appearance.SelectionChanged += (_, _) =>
        {
            if (correcting || appearance.SelectedIndex < 0) return;
            if (!c.SetAppearance(themes[appearance.SelectedIndex]))
            {
                correcting = true; appearance.SelectedIndex = Array.IndexOf(themes, data.Appearance); correcting = false;
            }
        };
        var monitors = Forms.Screen.AllScreens;
        var monitorIds = new[] { "" }.Concat(monitors.Select(m => m.DeviceName)).ToList();
        var labels = new[] { "自动选择" }.Concat(monitors.Select((m, i) => $"{(m.Primary ? "主显示器" : $"显示器 {i + 1}")} · {m.Bounds.Width}×{m.Bounds.Height}")).ToList();
        if (!monitorIds.Contains(data.Monitor)) { monitorIds.Add(data.Monitor); labels.Add("先前选择的显示器（未连接）"); }
        var display = Choice(labels, monitorIds.IndexOf(data.Monitor));
        display.SelectionChanged += (_, _) =>
        {
            if (correcting || display.SelectedIndex < 0) return;
            if (!c.SetMonitorPreference(monitorIds[display.SelectedIndex]))
            {
                correcting = true; display.SelectedIndex = monitorIds.IndexOf(data.Monitor); correcting = false;
            }
        };
        Group("外观与显示", Row("外观模式", appearance), Row("显示器", display));

        // --- Drawer Layout (icon size + rows/columns) ---
        bool syncingIconUi = false;
        var iconSizeValue = Theme.Text("", 12, true);
        iconSizeValue.MinWidth = 68;
        iconSizeValue.TextAlignment = TextAlignment.Right;
        iconSizeValue.Margin = new Thickness(8, 0, 0, 0);

        var iconSlider = new Slider
        {
            Style = Theme.Style("IconSizeSlider"),
            Minimum = Layout.MinIconSizeDip,
            Maximum = Layout.MaxIconSizeDip,
            TickFrequency = Layout.IconSizeStepDip,
            SmallChange = Layout.IconSizeStepDip,
            LargeChange = Layout.IconSizeStepDip,
            Width = 148,
            VerticalAlignment = VerticalAlignment.Center,
            Value = c.Layout.DrawerIcon
        };
        System.Windows.Automation.AutomationProperties.SetName(iconSlider, "抽屉图标大小");

        var iconMinusBtn = ButtonFor("−", () => { });
        var iconPlusBtn = ButtonFor("+", () => { });
        var iconDefaultBtn = ButtonFor("恢复默认", () => { });
        foreach (var b in new[] { iconMinusBtn, iconPlusBtn })
        {
            b.Width = 28; b.MinWidth = 28; b.Height = 26; b.MinHeight = 26; b.Padding = new Thickness(0);
        }
        iconDefaultBtn.Height = 26; iconDefaultBtn.MinHeight = 26; iconDefaultBtn.Padding = new Thickness(10, 0, 10, 0);
        iconDefaultBtn.Margin = new Thickness(8, 0, 0, 0);

        var iconSaveDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        iconSaveDebounce.Tick += (_, _) => { iconSaveDebounce.Stop(); c.SaveIconSizeDip(); };
        w.Closed += (_, _) => { if (iconSaveDebounce.IsEnabled) { iconSaveDebounce.Stop(); c.SaveIconSizeDip(); } };

        void RefreshIconSizeUi()
        {
            syncingIconUi = true;
            try
            {
                int saved = data.DrawerIconSizeDip;
                double shown = c.Layout.DrawerIcon;
                iconSlider.Value = shown;
                iconSizeValue.Text = saved == 0 ? $"默认 ({shown} DIP)" : $"{saved} DIP";
                iconMinusBtn.IsEnabled = shown > Layout.MinIconSizeDip;
                iconPlusBtn.IsEnabled = shown < Layout.MaxIconSizeDip;
                iconDefaultBtn.IsEnabled = saved != 0;
            }
            finally { syncingIconUi = false; }
        }

        void ApplyIconSizeChange(int nextDip, bool immediateSave)
        {
            c.SetIconSizeDip(nextDip, persist: immediateSave);
            if (!immediateSave) { iconSaveDebounce.Stop(); iconSaveDebounce.Start(); }
            else iconSaveDebounce.Stop();
            RefreshIconSizeUi();
        }

        iconSlider.ValueChanged += (_, e) =>
        {
            if (syncingIconUi) return;
            int snapped = Layout.NormalizeIconSizeDip((int)Math.Round(e.NewValue));
            ApplyIconSizeChange(snapped, immediateSave: false);
        };
        iconMinusBtn.Click += (_, _) =>
        {
            int cur = (int)c.Layout.DrawerIcon;
            ApplyIconSizeChange(Layout.NormalizeIconSizeDip(cur - Layout.IconSizeStepDip), immediateSave: true);
        };
        iconPlusBtn.Click += (_, _) =>
        {
            int cur = (int)c.Layout.DrawerIcon;
            ApplyIconSizeChange(Layout.NormalizeIconSizeDip(cur + Layout.IconSizeStepDip), immediateSave: true);
        };
        iconDefaultBtn.Click += (_, _) => ApplyIconSizeChange(0, immediateSave: true);
        RefreshIconSizeUi();
        c.DisplayLayoutChanged += RefreshIconSizeUi;
        w.Closed += (_, _) => c.DisplayLayoutChanged -= RefreshIconSizeUi;

        var iconControlPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        iconMinusBtn.Margin = new Thickness(0, 0, 6, 0);
        iconPlusBtn.Margin = new Thickness(6, 0, 0, 0);
        iconControlPanel.Children.Add(iconMinusBtn);
        iconControlPanel.Children.Add(iconSlider);
        iconControlPanel.Children.Add(iconPlusBtn);
        iconControlPanel.Children.Add(iconSizeValue);
        var iconDefaultRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 4) };
        DockPanel.SetDock(iconDefaultBtn, Dock.Right);
        iconDefaultBtn.VerticalAlignment = VerticalAlignment.Center;
        iconDefaultRow.Children.Add(iconDefaultBtn);
        var iconHint = Theme.Text("步长 4 DIP，即时生效并自动保存（不影响任务栏固定图标）。", 11.5, true);
        iconHint.TextWrapping = TextWrapping.Wrap;
        iconHint.LineHeight = 16.5;
        iconHint.VerticalAlignment = VerticalAlignment.Center;
        iconHint.Margin = new Thickness(0, 0, 8, 0);
        iconDefaultRow.Children.Add(iconHint);

        ComboBox Numbers(int min, int max, int saved, int automatic) => Choice(new[] { $"自动（{automatic}）" }.Concat(Enumerable.Range(min, max - min + 1).Select(n => n.ToString())), saved < min ? 0 : saved - min + 1);
        var rows = Numbers(2, 8, data.DrawerRows, Layout.AutoRows);
        var columns = Numbers(3, 12, data.DrawerColumns, Layout.AutoColumns);
        int Number(ComboBox box) => int.TryParse(box.SelectedItem as string, out var n) ? n : 0;
        (int, int) Draft() => (Number(rows), Number(columns));
        (int, int) Saved() => (data.DrawerRows, data.DrawerColumns);
        var errorText = Theme.Text("", 12, true);
        errorText.TextWrapping = TextWrapping.Wrap;
        errorText.Visibility = Visibility.Collapsed;
        bool ApplyLayout()
        {
            bool ok = Draft() == Saved() || c.SetLayoutPreference(Draft());
            errorText.Text = ok ? "" : "布局未保存，正在使用上次保存的布局。";
            errorText.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
            return ok;
        }
        var reset = ButtonFor("重置", () =>
        {
            rows.SelectedIndex = columns.SelectedIndex = 0;
            ApplyLayout();
        });
        var save = ButtonFor("保存布局", () => ApplyLayout());
        void SetLayoutButtons() { save.IsEnabled = Draft() != Saved(); reset.IsEnabled = Draft() != (0, 0) || Saved() != (0, 0); }
        foreach (var box in new[] { rows, columns }) box.SelectionChanged += (_, _) => SetLayoutButtons();
        reset.Click += (_, _) => SetLayoutButtons();
        save.Click += (_, _) => SetLayoutButtons(); SetLayoutButtons();
        var layoutActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 5, 0, 0) };
        reset.Margin = new Thickness(0, 0, 7, 0); layoutActions.Children.Add(reset); layoutActions.Children.Add(save);
        Group("抽屉布局", Row("抽屉图标大小", iconControlPanel), iconDefaultRow, Row("抽屉可见行数", rows), Row("抽屉列数", columns), layoutActions, errorText);
        w.Closing += (_, eventArgs) =>
        {
            if (Draft() == Saved()) return;
            var answer = MessageBox.Show(w, "布局尚未保存。选择「是」保存，「否」放弃，或「取消」继续编辑。", "未保存的布局", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            eventArgs.Cancel = answer == MessageBoxResult.Cancel || answer == MessageBoxResult.Yes && !ApplyLayout();
        };

        // --- Diagnostics ---
        var export = ButtonFor("导出", () =>
        {
            var dialog = new SaveFileDialog { Title = "导出 MacDrawer 诊断", Filter = "ZIP 文件|*.zip", FileName = $"MacDrawer-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip", OverwritePrompt = false };
            if (dialog.ShowDialog(w) == true) c.Safe(() => { DiagnosticsLog.Export(dialog.FileName); c.Notify("诊断包已导出。", false); });
        });
        CheckBox VisualToggle(VisualMonitorMode mode) => Toggle(AnimationDiagnostics.VisualMode == mode, value =>
        {
            AnimationDiagnostics.VisualMode = value ? mode : VisualMonitorMode.Off;
            return true;
        });
        var visualBurst = VisualToggle(VisualMonitorMode.ManualBurst);
        var visualContinuous = VisualToggle(VisualMonitorMode.ManualContinuous);
        void RefreshVisualMode()
        {
            void Refresh()
            {
                var mode = AnimationDiagnostics.VisualMode;
                bool forced = AnimationDiagnostics.VisualModeForced;
                visualBurst.IsChecked = !forced && mode == VisualMonitorMode.ManualBurst;
                visualContinuous.IsChecked = forced || mode == VisualMonitorMode.ManualContinuous;
                visualBurst.IsEnabled = visualContinuous.IsEnabled = !forced;
                visualContinuous.ToolTip = forced ? "由 MACDRAWER_VISUAL_DIAG=1 强制开启" : null;
            }
            if (w.Dispatcher.CheckAccess()) Refresh();
            else w.Dispatcher.BeginInvoke(Refresh);
        }
        AnimationDiagnostics.VisualModeChanged += RefreshVisualMode;
        w.Closed += (_, _) => AnimationDiagnostics.VisualModeChanged -= RefreshVisualMode;
        RefreshVisualMode();
        Group("诊断", Row("本地诊断日志", ButtonFor("打开位置", () => c.Safe(DiagnosticsLog.OpenFolder))),
            Row("诊断包", export),
            Row("动画黑匣子", ButtonFor("保存最近现场", () => c.ExportAnimationSnapshot("manual-settings"))),
            Row("视觉像素诊断（按需，12次后自动关闭）", visualBurst),
            Row("持续视觉监测（直到手动关闭）", visualContinuous));

        // --- About & Updates ---
        var update = ButtonFor("检查更新", () => _ = c.CheckUpdates(true, anchor: w));
        var updateText = Theme.Text("", 12, true);
        updateText.TextWrapping = TextWrapping.Wrap;
        void RefreshUpdate()
        {
            var status = c.Updates;
            update.Content = c.UpdateProgress ?? (status.Version == null ? "检查更新" : "立即更新");
            var last = status.Checked?.ToLocalTime().ToString("g") ?? "尚未检查";
            var note = status.Notes is string details && details.Length > 260 ? details[..260] + "…" : status.Notes;
            updateText.Text = (status.Version == null ? "" : (status.IsRevision ? $"发现 v{status.Version} 修订更新" : "发现新版本 · v" + status.Version) + "\n" + note + "\n") +
                (c.UpdateProgress ?? c.UpdateProblem ?? (status.Version == null && status.Checked != null ? "当前已是最新正式版本。" : "")) + "\n上次成功检查：" + last;
        }
        RefreshUpdate();
        c.UpdateStatusChanged += RefreshUpdate;
        w.Closed += (_, _) => c.UpdateStatusChanged -= RefreshUpdate;
        Group("关于与更新", Row("MacDrawer " + ReleaseUpdates.CurrentVersion, update), Row("自动检查更新", Toggle(data.AutoCheckUpdates, c.SetAutoUpdates)), updateText);

        var frame = new DockPanel();
        var title = new DockPanel { Margin = new Thickness(20, 14, 20, 8) };
        var close = ButtonFor("关闭", w.Close);
        DockPanel.SetDock(close, Dock.Right); title.Children.Add(close); title.Children.Add(Theme.Text("设置", 20, false, FontWeights.SemiBold));
        DockPanel.SetDock(title, Dock.Top); frame.Children.Add(title);
        frame.Children.Add(new SmoothScrollViewer { Content = body, Style = Theme.Style("Overlay"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var root = new Grid(); root.Children.Add(frame); root.Children.Add(Theme.Frame(w.MaterialRadius));
        w.SetContentSurface(Theme.Surface(root, w.MaterialRadius));
        title.MouseLeftButtonDown += (_, a) => { if (a.LeftButton == MouseButtonState.Pressed) try { w.DragMove(); } catch (InvalidOperationException) { } };
        return w;
    }

    internal static Window Update(Controller c, Window? anchor)
    {
        var w = WindowShell("MacDrawer 更新", 368, 224);
        if (anchor?.IsVisible == true) w.Owner = anchor;
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Topmost = false;
        var body = new DockPanel { Margin = new Thickness(20, 16, 20, 16), LastChildFill = true };
        var title = Theme.Text("软件更新", 17, false, FontWeights.SemiBold);
        DockPanel.SetDock(title, Dock.Top); body.Children.Add(title);
        var version = Theme.Text("MacDrawer v" + ReleaseUpdates.CurrentVersion, 12, true);
        version.Margin = new Thickness(0, 4, 0, 13);
        DockPanel.SetDock(version, Dock.Top); body.Children.Add(version);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var close = new Button { Style = Theme.Style("Pill"), Content = "关闭", MinWidth = 68 };
        close.Click += (_, _) => w.Close();
        var action = new Button { Style = Theme.Style("Pill"), MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        action.Click += async (_, _) => { if (c.UpdateProblem != null) await c.CheckUpdates(true, anchor: anchor); else await c.InstallUpdate(); };
        buttons.Children.Add(close); buttons.Children.Add(action);
        DockPanel.SetDock(buttons, Dock.Bottom); body.Children.Add(buttons);
        var message = Theme.Text("", 13, false, FontWeights.SemiBold);
        message.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(message, Dock.Top); body.Children.Add(message);
        var detail = Theme.Text("", 12, true);
        detail.TextWrapping = TextWrapping.Wrap; detail.Margin = new Thickness(0, 6, 6, 0);
        body.Children.Add(new ScrollViewer { Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        void Refresh()
        {
            var progress = c.UpdateProgress;
            var error = c.UpdateProblem;
            var result = c.Updates;
            message.Text = progress ?? (error != null ? "更新检查未完成" : result.Version is string next ? (result.IsRevision ? $"发现 v{next} 修订更新" : $"发现新版本 · v{next}") : "当前已是最新版本");
            bool install = c.CanInstallUpdate;
            detail.Text = progress != null ? "" : error ?? (result.Version == null ? "你正在使用最新的正式版本。" : result.Notes + "\n\n" + (install ? "确认后下载并验证安装包，再打开升级向导。" : "便携版可从发布页下载并替换。"));
            action.Content = error != null ? "重试" : install ? "下载并更新" : "打开发布页";
            action.Visibility = progress == null && (error != null || result.Version != null) ? Visibility.Visible : Visibility.Collapsed;
        }
        Refresh(); c.UpdateStatusChanged += Refresh;
        w.Closed += (_, _) => c.UpdateStatusChanged -= Refresh;
        w.Loaded += (_, _) => close.Focus();
        var root = new Grid(); root.Children.Add(body); root.Children.Add(Theme.Frame(w.MaterialRadius));
        w.SetContentSurface(Theme.Surface(root, w.MaterialRadius));
        return w;
    }

    static string? Prompt(Controller c, string title, string hint, string value, int selectLength)
    {
        var w = WindowShell(title, 372, 176);
        if (c.Drawer is { IsVisible: true }) w.Owner = c.Drawer;
        c.TrackOwnedWindow(w);
        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        panel.Children.Add(Theme.Text(title, 15, false, FontWeights.SemiBold));
        var sub = Theme.Text(hint, 11, true); sub.Margin = new Thickness(0, 4, 0, 12);
        panel.Children.Add(sub);
        var input = new TextBox { Style = Theme.Style("Field"), Text = value, Height = 32 };
        panel.Children.Add(input);
        string? result = null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancel = new Button { Style = Theme.Style("Pill"), Content = "取消", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
        cancel.Click += (_, _) => w.Close();
        var save = new Button { Style = Theme.Style("Pill"), Content = "确定", IsDefault = true, Padding = new Thickness(16, 6, 16, 6) };
        void Commit() { if (string.IsNullOrWhiteSpace(input.Text)) return; result = input.Text.Trim(); w.Close(); }
        save.Click += (_, _) => Commit();
        input.KeyDown += (_, a) => { if (a.Key == Key.Enter) { Commit(); a.Handled = true; } };
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        panel.Children.Add(buttons);
        var root = new Grid(); root.Children.Add(panel); root.Children.Add(Theme.Frame(w.MaterialRadius));
        w.SetContentSurface(Theme.Surface(root, w.MaterialRadius));
        w.MouseLeftButtonDown += (_, a) => { if (a.ButtonState == MouseButtonState.Pressed && a.OriginalSource is not TextBox) { try { w.DragMove(); } catch { } } };
        w.Loaded += (_, _) => { input.Focus(); input.Select(0, Math.Clamp(selectLength, 0, input.Text.Length)); };
        w.ShowDialog();
        return result;
    }

    public static void RenameLabel(Controller c, Entry entry)
    {
        var name = Prompt(c, "重命名显示名称", "只改变抽屉中显示的名称，原文件不受影响", entry.Name, entry.Name.Length);
        if (name == null) return;
        entry.Name = name; entry.AutoName = false; c.Changed();
    }

    internal static string? RenameFolder(Controller c, DrawerFolder folder)
        => Prompt(c, "重命名文件夹", "输入文件夹名称，最多 64 个字符", folder.Name, folder.Name.Length);

    public static string? RenameFile(Controller c, Entry entry)
    {
        var current = Path.GetFileName(entry.Path);
        var extension = Path.GetExtension(current);
        var stem = extension.Length > 0 && extension.Length < current.Length ? current[..^extension.Length] : current;
        var name = Prompt(c, "重命名", "将重命名桌面上的真实文件", current, stem.Length);
        if (name == null || name == current) return null;
        return name;
    }
}
