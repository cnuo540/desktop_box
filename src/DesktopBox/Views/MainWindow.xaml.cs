using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DesktopBox.Controls;
using DesktopBox.Services;
using DesktopBox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Application = System.Windows.Application;
using Forms = System.Windows.Forms;

namespace DesktopBox.Views;

public partial class MainWindow : Window
{
    private readonly uint _taskbarCreatedMessage = Native.User32.RegisterWindowMessage("TaskbarCreated");
    private readonly MainViewModel _vm;
    private readonly SettingsViewModel _settingsVm;
    private readonly SettingsWindow _settings;
    private readonly ILocalizerService _localizer;
    private readonly Dictionary<Guid, BoxWindow> _boxWindows = new();
    private DesktopLayerWindow? _layerWindow;
    private Native.LowLevelKeyboardHook? _keyboardHook;
    private IntPtr _layerHost;
    private IntPtr _desktopHost;
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;
    private bool _ownedResourcesDisposed;
    private Timer? _desktopHostRetry;
    private DateTime _lastPersistenceFailureNotificationUtc;
    private DateTime _lastRefreshUtc;
    private IntPtr _mainHwnd = IntPtr.Zero;
    private System.Windows.Interop.HwndSourceHook? _hwndHook;

    public MainWindow(MainViewModel vm, SettingsViewModel settingsVm, SettingsWindow settings)
    {
        InitializeComponent();
        _vm = vm;
        _settingsVm = settingsVm;
        _settings = settings;
        _localizer = App.Services.GetRequiredService<ILocalizerService>();
        DataContext = _vm;
        _vm.LoadCommand.Execute(null);
        _vm.RefreshDesktopIconsState();

        _vm.ScreenWidth = SystemParametersHelper.LayoutWidth;
        _vm.Boxes.CollectionChanged += OnBoxesChanged;
        _vm.LooseItemsChanged += OnLooseItemsChanged;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.PersistenceFailed += OnPersistenceFailed;
        _settingsVm.PersistenceFailed += OnPersistenceFailed;

        // 鼠标钩子/键盘钩子都补"我们的窗口拿不到焦点"这件事:Delete 删除选中项靠键盘钩子
        _keyboardHook = new Native.LowLevelKeyboardHook();
        _keyboardHook.KeyDown += OnGlobalKeyDown;

        SetupTray();
        // WinForms 托盘菜单不像 WPF DynamicResource 会自动刷新,语言切换后需手动重建菜单文本
        _localizer.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        Hide();
        RefreshDesktopLayer();
        // 开机自启时资源管理器桌面层可能尚未就绪,周期性重试挂接盒子窗口。
        ScheduleDesktopHostRetry();
    }

    // 系统图标自动刷新:窗口句柄就绪后注册接收 shell 变化通知(回收站空/满切换等),
    // 并挂 HwndSource hook 拦截通知消息转发给 ShellChangeNotifierService。
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var src = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            if (src is null) return;
            _mainHwnd = hwnd;
            var notifier = App.Services.GetRequiredService<IShellChangeNotifierService>();
            _hwndHook = (IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if ((uint)msg == _taskbarCreatedMessage)
                {
                    // explorer 重启：新 DefView 半初始化，此时立即 SetParent 会挂到将死窗口
                    // （建完即毁→循环闪）。失效缓存 + 延迟 1.5s 等新桌面层建完再挂。
                    _desktopHost = IntPtr.Zero;
                    Native.User32.InvalidateWorkerWCache();
                    Services.LogService.Warn("DesktopHost.TaskbarCreated", "explorer 重启，延迟重挂桌面层");
                    try { notifier.Register(hwnd, force: true); } catch (Exception ex) { App.LogError(ex, "MainWindow.ReRegisterShellNotify"); }
                    RestoreTrayIcon();
                    _ = Task.Delay(1500).ContinueWith(_ =>
                    {
                        try
                        {
                            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!_ownedResourcesDisposed) RefreshDesktopLayer();
                            }));
                        }
                        catch { }
                    }, TaskScheduler.Default);
                    handled = true;
                    return IntPtr.Zero;
                }

                if (notifier.NotifyMessageId != 0 && (uint)msg == notifier.NotifyMessageId)
                {
                    notifier.OnShellNotify(wParam, lParam);
                    handled = true;
                    return IntPtr.Zero;
                }

                return IntPtr.Zero;
            };
            src.AddHook(_hwndHook);
            notifier.Register(hwnd);
        }
        catch (Exception ex) { App.LogError(ex, "MainWindow.ShellChangeNotify"); }
    }

    private void SetupTray()
    {
        _trayIcon = MakeIcon();
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Visible = true
        };
        RebuildTrayMenu();
        _tray.DoubleClick += (_, _) => ShowBoxes();
    }

    /// <summary>重建托盘菜单文本 + tooltip(启动时 + 语言切换时调用)。</summary>
    private void RebuildTrayMenu()
    {
        if (_tray is null) return;
        _tray.Text = $"DesktopBox {_localizer["app.trayText"]} v{App.Version}";
        var oldMenu = _tray.ContextMenuStrip;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_localizer["menu.showBoxes"], null, (_, _) => ShowBoxes());
        menu.Items.Add(_localizer["menu.newBox"], null, (_, _) => _vm.AddBoxCommand.Execute(null));
        menu.Items.Add(_localizer["menu.addSysIcons"], null, (_, _) => _vm.AddSystemIconsBoxCommand.Execute(null));
        menu.Items.Add(_localizer["menu.organize"], null, (_, _) => OrganizeAndShowBoxes());
        menu.Items.Add(_localizer["menu.toggleIcons"], null, (_, _) => _vm.ToggleDesktopIconsCommand.Execute(null));
        // explorer 自己那套"自动排列图标"在图标层关掉后是灰的(它按"看得到的图标"算),
        // 所以桌面上散落项的重新排列由我们自己提供入口。
        menu.Items.Add(_localizer["menu.arrangeIcons"], null, (_, _) => _layerWindow?.ResetPositions());
        menu.Items.Add(_localizer["menu.refreshItems"], null, (_, _) => RefreshMissingItemsFromTray());
        menu.Items.Add(_localizer["menu.settings"], null, (_, _) => OnOpenSettings(null, null));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_localizer["menu.openLog"], null, (_, _) => Services.LogService.OpenLogDirectory());
        // 制作人署名:灰色不可点,只是个信息行
        menu.Items.Add(new Forms.ToolStripMenuItem(_localizer["menu.author"]) { Enabled = false });
        menu.Items.Add(_localizer["menu.quit"], null, (_, _) => OnQuit(null, null));
        _tray.ContextMenuStrip = menu;
        oldMenu?.Dispose();
    }

    private void RefreshMissingItemsFromTray()
    {
        var removed = _vm.PruneMissingItems();
        RefreshDesktopLayer();
        if (_tray is null) return;
        var message = string.Format(_localizer["dialog.refreshItems.done"], removed);
        // 和盒子里那一处保持一致:成功类提示走自动消失的提示条(不透明度 90%),不再用气泡/模态框
        Views.ToastWindow.Show(message, opacity: 0.9);
    }

    private void ScheduleDesktopHostRetry()
    {
        _desktopHostRetry?.Dispose();
        var attempts = 0;
        _desktopHostRetry = new Timer(_ =>
        {
            attempts++;
            var disp = Application.Current?.Dispatcher;
            if (disp is null || disp.HasShutdownStarted || _ownedResourcesDisposed)
            {
                Interlocked.Exchange(ref _desktopHostRetry, null)?.Dispose();
                return;
            }

            disp.BeginInvoke(new Action(() =>
            {
                if (_ownedResourcesDisposed) return;
                RefreshDesktopLayer();
                var hasHost = _desktopHost != IntPtr.Zero && Native.User32.IsWindow(_desktopHost);
                var hasWindows = _boxWindows.Count > 0 || _vm.Boxes.Count == 0;
                if ((hasHost && hasWindows) || attempts >= 30)
                {
                    Interlocked.Exchange(ref _desktopHostRetry, null)?.Dispose();
                }
            }));
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    }

    private void ShowBoxes()
    {
        // 用户显式点"显示盒子"：绕过防抖强制重建 + 落诊断日志，看窗到底建没建。
        RefreshDesktopLayer(force: true);
        LogBoxWindows("ShowBoxes");
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => RebuildTrayMenu();

    private void OnPersistenceFailed(object? sender, Exception exception)
    {
        var message = string.Format(_localizer["notification.saveFailed"], exception.Message);
        if (App.IsShuttingDown)
        {
            MessageBox.Show(message, _localizer["app.errorTitle"], MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_tray is null) return;
        var now = DateTime.UtcNow;
        if (now - _lastPersistenceFailureNotificationUtc < TimeSpan.FromSeconds(30)) return;
        _lastPersistenceFailureNotificationUtc = now;
        _tray.ShowBalloonTip(5000, _localizer["app.errorTitle"], message, Forms.ToolTipIcon.Warning);
    }

    private static System.Drawing.Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(System.Drawing.Color.FromArgb(255, 56, 130, 226));
            g.FillRectangle(brush, 4, 4, 24, 24);
            using var pen = new Pen(System.Drawing.Color.White, 2f);
            g.DrawRectangle(pen, 10, 10, 12, 12);
        }
        var handle = bmp.GetHicon();
        try
        {
            using var icon = System.Drawing.Icon.FromHandle(handle);
            return (System.Drawing.Icon)icon.Clone();
        }
        finally
        {
            Native.User32.DestroyIcon(handle);
        }
    }

    private void OnNewBox(object sender, RoutedEventArgs e) => _vm.AddBoxCommand.Execute(null);
    private void OnAddSystemIcons(object sender, RoutedEventArgs e) => _vm.AddSystemIconsBoxCommand.Execute(null);
    private void OnOrganize(object sender, RoutedEventArgs e)
        => OrganizeAndShowBoxes();

    private void OrganizeAndShowBoxes()
    {
        _vm.OrganizeCommand.Execute(null);
        RefreshDesktopLayer(force: true);
        LogBoxWindows("Organize");
    }
    private void OnToggleIcons(object sender, RoutedEventArgs e) => _vm.ToggleDesktopIconsCommand.Execute(null);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.DesktopIconsVisible))
            RepairBoxWindowsAfterDesktopIconToggle();
    }

    private async void RepairBoxWindowsAfterDesktopIconToggle()
    {
        try
        {
            // 显隐切换会重建 DefView：原来 0/120/450ms 三连刷会和 explorer 重建竞态导致闪烁。
            // 改为立即一次 + 500ms 后防抖一次。
            RefreshDesktopLayer();
            await Task.Delay(500);
            if (Application.Current?.Dispatcher.HasShutdownStarted == true) return;
            if (_ownedResourcesDisposed) return;
            RefreshDesktopLayer();
        }
        catch (Exception ex)
        {
            App.LogError(ex, "MainWindow.RepairBoxWindowsAfterDesktopIconToggle");
        }
    }

    private void RepairBoxWindowsOnDesktopLayer()
    {
        var host = GetDesktopHost(refresh: true);
        if (host == IntPtr.Zero)
            return;

        foreach (var window in _boxWindows.Values.ToList())
        {
            if (!window.IsHandleAlive)
                continue;

            try
            {
                // 形参现在是"盒子该排在谁上面"(桌面层),不是父窗口 —— 两者都是普通档顶层窗口。
                var above = _layerWindow is { IsHandleAlive: true } layer ? layer.Handle : IntPtr.Zero;
                window.EnsureVisibleOnDesktopHost(above);
            }
            catch (Exception ex)
            {
                App.LogError(ex, "MainWindow.RepairBoxWindowsOnDesktopLayer");
            }
        }
    }

    private void RefreshDesktopLayer(bool force = false)
    {
        // 防抖：重试风暴（2s×30）+ 图标切换连刷会狂调 GetWorkerW（0x052C 新建壁纸窗口）。
        // 200ms 内重复调用直接合并；用户显式操作（显示盒子/整理）用 force 绕过。
        var now = DateTime.UtcNow;
        if (!force && (now - _lastRefreshUtc).TotalMilliseconds < 200)
            return;
        _lastRefreshUtc = now;

        var prev = _desktopHost;
        _desktopHost = Native.User32.ResolveDesktopHost();
        if (_desktopHost == IntPtr.Zero)
        {
            Services.LogService.Warn("DesktopHost.Resolve", "桌面宿主未就绪（explorer 可能正在启动），等待重试");
            return;
        }
        if (prev != _desktopHost)
            Services.LogService.Info("DesktopHost.Resolve", $"host 切换 0x{prev:X} -> 0x{_desktopHost:X} boxes={_vm.Boxes.Count}");

        SyncBoxWindows();
    }

    private void OnBoxesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (BoxViewModel box in e.OldItems)
            {
                if (_boxWindows.Remove(box.Id, out var window))
                    window.CloseForRemoval();
            }
        }

        if (e.NewItems is not null)
        {
            foreach (BoxViewModel box in e.NewItems)
                EnsureBoxWindow(box);
        }
    }

    private void SyncBoxWindows()
    {
        EnsureLayerWindow(_desktopHost);

        var liveIds = _vm.Boxes.Select(b => b.Id).ToHashSet();
        int removed = 0;
        foreach (var (id, window) in _boxWindows.ToList())
        {
            if (!liveIds.Contains(id) || !window.IsHandleAlive)
            {
                // 诊断（缩放抖动调查）：窗口被销毁/移除时留痕——若是拖动中被销毁重建，
                // 就会出现"同盒子两块画面/尺寸跳变"。
                bool wasAlive = window.IsHandleAlive;
                Services.LogService.Warn("DesktopHost.Dispose",
                    $"{(wasAlive ? "非存活" : "已不在集合")} 移除窗 id={id} {window.Describe()}");
                _boxWindows.Remove(id);
                window.CloseForRemoval();
                removed++;
            }
        }

        int before = _boxWindows.Count;
        foreach (var box in _vm.Boxes)
            EnsureBoxWindow(box);

        RepairBoxWindowsOnDesktopLayer();

        Services.LogService.Info("DesktopHost.Sync",
            $"boxes={_vm.Boxes.Count} windows={_boxWindows.Count} new={_boxWindows.Count - before} removed={removed}");
    }

    /// <summary>诊断：逐窗记录 HWND/可见性/矩形，定位"盒子不可见"（窗没建 vs 建了看不见）。</summary>
    private void LogBoxWindows(string source)
    {
        try
        {
            Services.LogService.Info("DesktopHost.Windows",
                $"{source}: boxes={_vm.Boxes.Count} windows={_boxWindows.Count} host=0x{_desktopHost:X}");
            foreach (var (id, window) in _boxWindows.ToList())
            {
                BoxViewModel? box = null;
                try { box = _vm.Boxes.FirstOrDefault(b => b.Id == id); } catch { }
                Services.LogService.Info("DesktopHost.Windows",
                    $"{source}: id={id} header={Services.LogService.Truncate(box?.Header)} {window.Describe()}");
            }
            LogOcclusion(source);
        }
        catch { }
    }

    /// <summary>
    /// 遮挡检测：IsWindowVisible 只代表"没被隐藏"，被盖住时同样为 true。
    /// 取首个存活盒子中心点看 WindowFromPoint 落在谁头上——是自己=顶层可见，
    /// 是别人（DefView/WorkerW…）=被盖住。v1.7.12 日志靠这个确诊了 Progman 遮挡。
    /// </summary>
    private void LogOcclusion(string source)
    {
        try
        {
            var first = _boxWindows.Values.FirstOrDefault(w => w.IsHandleAlive);
            if (first is null) return;
            if (!Native.User32.GetWindowRect(first.Handle, out var r)) return;
            int cx = r.Left + (r.Right - r.Left) / 2;
            int cy = r.Top + (r.Bottom - r.Top) / 2;
            var top = Native.User32.WindowFromPoint(cx, cy);
            var ours = top == first.Handle;
            string cls = "";
            try
            {
                var sb = new System.Text.StringBuilder(256);
                Native.User32.GetClassName(top, sb, 256);
                cls = sb.ToString();
            }
            catch { }
            Services.LogService.Info("DesktopHost.Occlusion",
                $"{source}: center=({cx},{cy}) top=0x{top:X} class={cls} ours={ours}");
        }
        catch { }
    }

    /// <summary>桌面层:只在"隐藏原生图标"时存在 —— 原生图标层开着时两边同时画会重影。</summary>
    private void EnsureLayerWindow(IntPtr host)
    {
        if (_vm.DesktopIconsVisible || host == IntPtr.Zero)
        {
            DisposeLayerWindow();
            return;
        }

        if (_layerWindow is not null && _layerHost == host && _layerWindow.IsHandleAlive)
        {
            _layerWindow.Update();
            return;
        }

        DisposeLayerWindow();
        try
        {
            var icons = App.Services.GetRequiredService<IIconExtractorService>();
            _layerWindow = new DesktopLayerWindow(host, _vm, icons);
            _layerHost = host;
            Services.LogService.Info("DesktopHost.Ensure",
                $"已建桌面层 host=0x{host:X} hwnd=0x{_layerWindow.Handle:X}");
        }
        catch (Exception ex)
        {
            App.LogError(ex, "MainWindow.EnsureLayerWindow");
        }
    }

    /// <summary>删掉光标所在盒子里选中的条目(移到回收站)。返回是否处理了。</summary>
    private bool DeleteBoxSelectionAt(int screenX, int screenY)
    {
        foreach (var (_, window) in _boxWindows.ToList())
        {
            if (!window.IsHandleAlive) continue;
            if (!Native.User32.GetWindowRect(window.Handle, out var rect)) continue;
            if (screenX < rect.Left || screenX >= rect.Right || screenY < rect.Top || screenY >= rect.Bottom) continue;

            var selected = window.Box.DisplayItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0) return false;

            var removed = _vm.MoveToRecycleBin(selected.Select(i => i.TargetPath));
            Services.LogService.Info("Box.Delete", $"Delete 键:光标在盒子 {Services.LogService.Truncate(window.Box.Header)} 上,删了 {removed} 项");
            return removed > 0;
        }

        return false;
    }

    private const int VK_C = 0x43;
    private const int VK_V = 0x56;

    /// <summary>全局按键:我们的窗口是子窗口、拿不到键盘焦点,所以 Delete / Ctrl+C / Ctrl+V
    /// 只能从钩子进来。每条都先确认"光标压在我们的界面/桌面上",免得在别的程序里误触发。
    ///
    /// Ctrl+V 是唯一会<b>吞掉</b>按键的地方:剪贴板里是"从盒子复制的条目"、又粘贴在桌面上时,
    /// 必须由我们处理(移动),否则 explorer 会执行一次原生复制,弹出"源文件名和目标文件名相同"。</summary>
    private void OnGlobalKeyDown(int virtualKey)
    {
        try
        {
            if (virtualKey == Native.LowLevelKeyboardHook.VK_DELETE)
            {
                var c = Forms.Cursor.Position;
                if (DeleteBoxSelectionAt(c.X, c.Y)) return;
                _layerWindow?.TryDeleteSelectionAt(c.X, c.Y);
                return;
            }

            if ((Forms.Control.ModifierKeys & Forms.Keys.Control) == 0) return;
            if (virtualKey != VK_C && virtualKey != VK_V) return;

            var cursor = Forms.Cursor.Position;
            var hwnd = Native.User32.WindowFromPoint(cursor.X, cursor.Y);
            if (hwnd == IntPtr.Zero) return;

            var cls = Native.User32.GetClassNameOf(hwnd);
            Native.User32.GetWindowThreadProcessId(hwnd, out var pid);
            var overOurs = pid == (uint)Environment.ProcessId;
            var overDesktop = cls is "SHELLDLL_DefView" or "Progman" or "WorkerW"
                              || cls.Contains("SysListView32", StringComparison.Ordinal);

            if (virtualKey == VK_C)
            {
                // 复制意图与光标位置无关:用户选中桌面文件后,鼠标常常已经移到浏览器/微信窗口上了。
                // 所以除了"光标在桌面区域",还要认"刚选过桌面项"(5 秒内) —— 否则会一路放行,
                // 表现为"按了好几次 Ctrl+C 才成功"(真实反馈)。
                var loosePaths = _layerWindow?.SelectedPaths;
                var looseCount = loosePaths?.Count ?? 0;
                var recentlySelected = _layerWindow?.LastSelectUtc is { } t
                    && DateTime.UtcNow - t < Views.DesktopLayerWindow.SelectionFreshWindow;

                if (!overOurs && !overDesktop && !(looseCount > 0 && recentlySelected))
                {
                    Services.LogService.Info("MainWindow.Copy",
                        $"Ctrl+C 未接管:光标不桌面区域({cursor.X},{cursor.Y}) cls={cls},桌面选中 {looseCount} 个,刚选过={recentlySelected}");
                    return;
                }

                // ⚠️ 绝不能在键盘钩子回调里同步写剪贴板:
                // SetDataObject 会走 OleFlushClipboard,它会泵消息 → 钩子回调里泵消息会把
                // 钩子卡死,系统超时(默认 300ms)后直接摘除钩子,之后所有快捷键都失效
                // (实测:改成同步后"粘贴彻底没反应,比之前更糟")。
                // 正确做法:回调里只取快照 + 用最高优先级派发,让它在下一个消息循环立即执行。
                var overOursAtPress = overOurs;
                var overDesktopAtPress = overDesktop;
                _ = Application.Current?.Dispatcher?.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Send,
                    new Action(() =>
                    {
                        try
                        {
                            var copied = _vm.CopySelectionToClipboard(loosePaths);
                            Services.LogService.Info("MainWindow.Copy",
                                $"Ctrl+C:复制 {copied} 个文件(桌面选中 {looseCount} 个,overOurs={overOursAtPress},overDesktop={overDesktopAtPress})");
                        }
                        catch (Exception ex)
                        {
                            App.LogError(ex, "MainWindow.CtrlC");
                        }
                    }));
                return;
            }

            // 落点算不算"桌面":系统桌面(explorer) **或** 我们自己的桌面层窗口。
            // 后者是关键 —— 桌面图标是我们画的磁贴,WindowFromPoint 返回的是我们自己的窗口,
            // 只认 SHELLDLL_DefView 的话就接管不到 → explorer 拿 FileDrop 自己复制 → 源=目标
            // → 弹"跳过/取消"对话框(真实反馈)。
            var overOurLayer = _layerWindow is not null && hwnd == _layerWindow.Handle;
            var overDesktopArea = overDesktop || overOurLayer;

            // 情况 A:剪贴板里是"我们复制的盒子条目" → 粘贴到桌面 = 移动(出盒 + 落桌面)
            if (MainViewModel.ReadCopiedItemIds() is not null)
            {
                if (!overDesktopArea)
                {
                    Services.LogService.Info("MainWindow.Paste",
                        $"Ctrl+V 未接管(盒子条目):光标不在桌面区域({cursor.X},{cursor.Y}) cls={cls}");
                    return;
                }
                var pasted = _vm.PasteOntoDesktop();
                if (pasted > 0 && _keyboardHook is not null)
                {
                    _keyboardHook.SuppressCurrentKey = true;   // 吞掉,别让 explorer 再原生复制一次
                    Services.LogService.Info("MainWindow.Paste", $"Ctrl+V 桌面:移动 {pasted} 项(已吞掉原生粘贴)");
                }
                return;
            }

            // 情况 B:剪贴板里是"我们复制的桌面文件" → 自己生成"xxx - 副本"。
            // explorer 对外部塞进来的 FileDrop 只会判同名冲突 (源=目标) 并弹「跳过/取消」,
            // 所以我们复制桌面文件时不放 FileDrop,粘贴也由自己接管。
            var copiedPaths = MainViewModel.ReadCopiedPaths();
            if (copiedPaths is null)
            {
                // 既不是盒子条目、也不是桌面文件 → 完全是外部复制粘贴,一律不碰
                Services.LogService.Info("MainWindow.Paste",
                    $"Ctrl+V 未接管:剪贴板里没有我们的标记 cls={cls}");
                return;
            }

            if (!overDesktopArea)
            {
                Services.LogService.Info("MainWindow.Paste",
                    $"Ctrl+V 未接管(桌面文件 {copiedPaths.Count} 个):光标不在桌面区域({cursor.X},{cursor.Y}) cls={cls}");
                return;
            }
            var duplicated = _vm.PasteAsDuplicates(copiedPaths);
            if (duplicated > 0 && _keyboardHook is not null)
            {
                _keyboardHook.SuppressCurrentKey = true;
                Services.LogService.Info("MainWindow.Paste", $"Ctrl+V 桌面:生成 {duplicated} 份副本(已吞掉原生粘贴)");
            }
            else
            {
                Services.LogService.Info("MainWindow.Paste", "Ctrl+V 桌面:没有生成副本(见 Item.Duplicate 日志)");
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex, "MainWindow.OnGlobalKeyDown");
        }
    }

    private void DisposeLayerWindow()
    {
        _layerWindow?.Dispose();
        _layerWindow = null;
        _layerHost = IntPtr.Zero;
    }

    /// <summary>"未收纳项"集合变了 → 桌面层重画(事件可能来自后台线程)。</summary>
    private void OnLooseItemsChanged(object? sender, EventArgs e)
    {
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(new Action(() => _layerWindow?.Update()));
        }
        catch { }
    }

    private void EnsureBoxWindow(BoxViewModel box)
    {
        if (_boxWindows.TryGetValue(box.Id, out var existing))
        {
            if (existing.IsHandleAlive)
                return;

            _boxWindows.Remove(box.Id);
        }

        var host = GetDesktopHost();
        if (host == IntPtr.Zero)
        {
            Services.LogService.Warn("DesktopHost.Ensure",
                $"host=0 未建窗 header={Services.LogService.Truncate(box.Header)}");
            return;
        }

        try
        {
            var window = new BoxWindow(box, _vm, host);
            _boxWindows[box.Id] = window;
            Services.LogService.Info("DesktopHost.Ensure",
                $"已建窗 header={Services.LogService.Truncate(box.Header)} host=0x{host:X} {window.Describe()}");

            // 盒子与桌面层都是普通档的顶层窗口 —— 把盒子排到桌面层之上,保证磁贴不会压在盒子上。
            var above = _layerWindow is { IsHandleAlive: true } layer ? layer.Handle : IntPtr.Zero;
            window.EnsureVisibleOnDesktopHost(above);
        }
        catch (Exception ex)
        {
            App.LogError(ex, "MainWindow.EnsureBoxWindow");
        }
    }

    private IntPtr GetDesktopHost(bool refresh = false)
    {
        if (!refresh && _desktopHost != IntPtr.Zero && Native.User32.IsWindow(_desktopHost))
            return _desktopHost;

        _desktopHost = Native.User32.ResolveDesktopHost();
        return _desktopHost;
    }

    private void RestoreTrayIcon()
    {
        if (_tray is null) return;

        try
        {
            _tray.Visible = false;
            _tray.Visible = true;
            RebuildTrayMenu();
        }
        catch (Exception ex)
        {
            App.LogError(ex, "MainWindow.RestoreTrayIcon");
        }
    }

    private void OnOpenSettings(object? sender, RoutedEventArgs? e)
    {
        // 不设 Owner(主窗口贴桌面层后作 Owner 会抛"未显示过"异常);屏幕居中即可
        _settings.Show();
        _settings.Activate();
    }

    private void DisposeOwnedResources()
    {
        if (_ownedResourcesDisposed)
            return;

        _ownedResourcesDisposed = true;
        Interlocked.Exchange(ref _desktopHostRetry, null)?.Dispose();
        DisposeLayerWindow();
        _keyboardHook?.Dispose();
        _keyboardHook = null;
        try { _vm.LooseItemsChanged -= OnLooseItemsChanged; } catch { }
        // 移除 HwndSource hook：否则 explorer 的 shellNotify 会打到半析构窗口。
        try
        {
            if (_mainHwnd != IntPtr.Zero && _hwndHook is not null)
            {
                var src = System.Windows.Interop.HwndSource.FromHwnd(_mainHwnd);
                src?.RemoveHook(_hwndHook);
            }
        }
        catch { }
        _hwndHook = null;
        _mainHwnd = IntPtr.Zero;
        _vm.Boxes.CollectionChanged -= OnBoxesChanged;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.PersistenceFailed -= OnPersistenceFailed;
        _settingsVm.PersistenceFailed -= OnPersistenceFailed;
        _localizer.LanguageChanged -= OnLanguageChanged;

        foreach (var window in _boxWindows.Values.ToList())
        {
            try
            {
                window.CloseForRemoval();
            }
            catch (Exception ex)
            {
                App.LogError(ex, "MainWindow.DisposeBoxWindow");
            }
        }
        _boxWindows.Clear();

        if (_tray is not null)
        {
            var menu = _tray.ContextMenuStrip;
            _tray.ContextMenuStrip = null;
            menu?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private void OnQuit(object? sender, RoutedEventArgs? e)
    {
        App.BeginShutdown();
        if (!_vm.TrySave())
        {
            App.CancelShutdown();
            return;
        }
        DisposeOwnedResources();
        Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeOwnedResources();
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_tray is { Visible: true } && !App.IsShuttingDown)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }
}
