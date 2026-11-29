using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MGRemote.App.Services;
using MGRemote.Core.Models;
using MGRemote.Core.Storage;
// UseWindowsForms 的隐式 using 与 WPF 同名类型冲突，显式别名消歧
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using WinForms = System.Windows.Forms;

namespace MGRemote.App;

/// <summary>主窗口：左侧导航 + 连接卡片列表 + 编辑器入口 + 连接窗口状态回显；关闭进托盘（1Remote 方式）。</summary>
public partial class MainWindow : Window
{
    private readonly ConnectionStore _store = new();
    private readonly ConnectionWindowManager _manager = new();
    private WinForms.NotifyIcon? _tray;
    private bool _realExit;
    private bool _trayHintShown;

    public ConnectionWindowManager Manager => _manager;

    public MainWindow()
    {
        InitializeComponent();
        _manager.StatusChanged += OnConnStatus;
        _manager.WindowClosed += (id, geo) =>
        {
            // 记住该连接上次的窗口尺寸/位置，下次连接自动回到上次状态（用户要求）。
            // 事件在连接窗口线程触发，读写 _store 统一在 UI 线程做（与 OnConnStatus 同一约定）。
            if (geo is null) return;
            // 退出程序（托盘菜单退出）时会先 CloseAll 再关主窗口：连接窗口收尾时 Dispatcher
            // 可能已经在关停，Invoke 会抛 TaskCanceledException 把关闭流程搅黄。
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.Invoke(() =>
            {
                var saved = _store.Update(id, p => p.Window = geo).Find(x => x.Id == id);
                // 内存里的卡片也要跟着换：卡片列表是 RefreshList 那一刻的快照，ConnectTo 直接把
                // item.Profile 交给连接窗口。只写盘不同步这里，下次连接读到的还是旧几何（实测：
                // 12:47 存下 1777 宽，13 秒后重连又回到 2105 宽）。
                var item = ConnectionsList.Items.OfType<ConnectionItem>().FirstOrDefault(i => i.Profile.Id == id);
                if (item is not null && saved is not null) item.Profile = saved;
                AppLog.Write("GEOMETRY_PERSISTED", $"{id} {geo.Width}x{geo.Height}@{geo.X},{geo.Y} max={geo.Maximized}");
            });
        };
        StateChanged += (_, _) =>
            BtnMax.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        InitTray();
        RefreshList();
    }

    /// <summary>按连接状态文本查询当前卡片状态（ui-smoke 轮询用）。</summary>
    public string? TryGetStatus(string id) =>
        ConnectionsList.Items.OfType<ConnectionItem>().FirstOrDefault(i => i.Profile.Id == id)?.StatusText;

    // ===== 托盘（1Remote 方式：关闭主窗口=隐藏到托盘，托盘菜单退出才真正退出） =====

    private void InitTray()
    {
        var icon = CreateAppIcon();
        Icon = Imaging.CreateBitmapSourceFromHBitmap(
            CreateAppBitmap().GetHbitmap(), IntPtr.Zero, Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        _tray = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "MGRemote",
            Visible = true
        };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 MGRemote", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    private static System.Drawing.Bitmap CreateAppBitmap()
    {
        var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(47, 129, 247));
            g.FillRectangle(bg, 2, 2, 28, 28);
            using var fg = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.DrawString("M", new System.Drawing.Font("Segoe UI", 16, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel), fg, 7, 6);
        }
        return bmp;
    }

    private static System.Drawing.Icon CreateAppIcon()
    {
        using var bmp = CreateAppBitmap();
        return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(bmp.GetHicon()).Clone();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        AppLog.Write("TRAY_EXIT", "user");
        _realExit = true;
        _manager.CloseAll();
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_realExit)
        {
            // 关闭主窗口 = 隐藏到托盘（连接窗口不受影响，仍在各自线程运行）
            e.Cancel = true;
            Hide();
            AppLog.Write("MAIN_WINDOW_HIDDEN_TO_TRAY", "");
            if (!_trayHintShown && _tray is not null)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(2500, "MGRemote", "已最小化到托盘，双击图标恢复主窗口。", WinForms.ToolTipIcon.Info);
            }
            return;
        }
        _tray?.Dispose();
        _tray = null;
        base.OnClosing(e);
    }

    // ===== 列表 =====

    public void RefreshList()
    {
        var profiles = _store.Load();
        var q = (SearchBox?.Text ?? "").Trim();
        if (q.Length > 0)
        {
            profiles = profiles.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Host.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var existing = ConnectionsList.Items.OfType<ConnectionItem>().ToDictionary(i => i.Profile.Id);
        var items = new List<ConnectionItem>();
        foreach (var p in profiles)
        {
            if (existing.TryGetValue(p.Id, out var old))
            {
                old.Profile = p; // 保留当前状态显示
                items.Add(old);
            }
            else
            {
                items.Add(new ConnectionItem(p));
            }
        }
        ConnectionsList.ItemsSource = items;
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = q.Length > 0 ? $"{items.Count} 个结果（搜索：{q}）" : $"共 {items.Count} 个连接";
    }

    private void OnConnStatus(string id, string text)
    {
        Dispatcher.Invoke(() =>
        {
            var item = ConnectionsList.Items.OfType<ConnectionItem>().FirstOrDefault(i => i.Profile.Id == id);
            if (item is not null) item.StatusText = text;
            StatusText.Text = $"{item?.Profile.Name ?? id}：{text}";
        });
    }

    // ===== 操作 =====

    private void ConnectTo(ConnectionItem item)
    {
        AppLog.Write("UI_CONNECT", $"{item.Profile.Name} {item.Profile.Host}:{item.Profile.Port}");
        item.StatusText = ConnectionForm.StatusConnectingText;
        StatusText.Text = $"{item.Profile.Name}：正在打开连接窗口…";
        if (!_manager.Open(item.Profile))
        {
            item.StatusText = $"{ConnectionForm.StatusErrorPrefix}（窗口创建失败）";
            StatusText.Text = $"{item.Profile.Name}：连接窗口创建失败";
        }
    }

    private void EditConnection(ConnectionItem item)
    {
        var dlg = new ConnectionEditorDialog(item.Profile) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _store.Upsert(dlg.Result);
            AppLog.Write("UI_PROFILE_SAVED", $"{dlg.Result.Name} {dlg.Result.Host}:{dlg.Result.Port}");
            RefreshList();
        }
    }

    private void DeleteConnection(ConnectionItem item)
    {
        var r = MessageBox.Show(this, $"确定删除连接「{item.Profile.Name}」？", "删除连接",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        _manager.Disconnect(item.Profile.Id);
        _store.Delete(item.Profile.Id);
        AppLog.Write("UI_PROFILE_DELETED", $"{item.Profile.Name} {item.Profile.Id}");
        RefreshList();
    }

    /// <summary>
    /// 编辑器截图模式（开发验证用）：设置环境变量 MGREMOTE_EDITOR_SHOT=输出路径后启动，
    /// 首帧渲染后自动打开新建连接编辑器，短暂延迟后整屏截图并退出。
    /// 可选 MGREMOTE_EDITOR_SHOT_TAB=标签页序号，用于分别截取各页（验收 ③ 需要全量选项）。
    /// </summary>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        var shot = Environment.GetEnvironmentVariable("MGREMOTE_EDITOR_SHOT");
        if (string.IsNullOrEmpty(shot)) return;
        var dlg = new ConnectionEditorDialog(null) { Owner = this, Topmost = true };
        if (int.TryParse(Environment.GetEnvironmentVariable("MGREMOTE_EDITOR_SHOT_TAB"), out var tab) &&
            tab >= 0 && tab < dlg.Tabs.Items.Count)
        {
            dlg.Tabs.SelectedIndex = tab;
        }
        dlg.Show();
        dlg.Activate();
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            ScreenCapture.ToFile(shot);
            ExitApp();
        };
        t.Start();
    }

    /// <summary>
    /// 卡片右键菜单：代码内逐卡片构建（XAML DataTemplate.Resources 里的 ContextMenu
    /// 事件不会被接线——模板资源不在可视树事件连接范围内，Click 静默失效）。
    /// 点击时经 PlacementTarget → DataContext 解析当前连接项。
    /// </summary>
    private void CardBorder_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border border || border.ContextMenu is not null) return;
        var menu = new ContextMenu { PlacementTarget = border };
        void Add(string header, Action<ConnectionItem> act)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) =>
            {
                if ((menu.PlacementTarget as FrameworkElement)?.DataContext is ConnectionItem item) act(item);
            };
            menu.Items.Add(mi);
        }
        Add("连接", ConnectTo);
        Add("编辑", EditConnection);
        menu.Items.Add(new Separator());
        Add("删除", DeleteConnection);
        border.ContextMenu = menu;
    }

    // ===== 事件 =====

    private void BtnNew_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ConnectionEditorDialog(null) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _store.Upsert(dlg.Result);
            AppLog.Write("UI_PROFILE_CREATED", $"{dlg.Result.Name} {dlg.Result.Host}:{dlg.Result.Port}");
            RefreshList();
            StatusText.Text = $"已创建连接「{dlg.Result.Name}」，双击卡片即可连接";
        }
    }

    // ===== 自绘标题栏 =====

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMax_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close(); // 关闭=进托盘（OnClosing 拦截）

    private void BtnMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.ContextMenu is { } cm)
        {
            cm.PlacementTarget = b;
            cm.IsOpen = true;
        }
    }

    private void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            AppLog.Write("UI_SETTINGS", "saved");
            StatusText.Text = "全局设置已保存";
        }
        else
        {
            AppLog.Write("UI_SETTINGS", "cancelled");
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitApp();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            e.Handled = true;
        }
    }

    /// <summary>卡片悬停 ≡ 按钮：打开该卡片的右键菜单（1Remote 交互）。</summary>
    private void CardMenuBtn_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var border = FindAncestor<Border>(fe);
        if (border?.ContextMenu is { } cm)
        {
            cm.PlacementTarget = border;
            cm.IsOpen = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null and not T) current = VisualTreeHelper.GetParent(current);
        return current as T;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshList();

    private void ConnectionsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)e.OriginalSource).DataContext is ConnectionItem item) ConnectTo(item);
    }

    private void ConnectionsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ConnectionsList.SelectedItem is ConnectionItem item)
        {
            ConnectTo(item);
            e.Handled = true;
        }
    }
}

/// <summary>列表项视图模型：连接配置 + 实时状态（状态文本前缀决定颜色）。</summary>
public sealed class ConnectionItem : INotifyPropertyChanged
{
    private static readonly Brush IdleBrush = Frozen(Color.FromRgb(0x86, 0x90, 0x9C));
    private static readonly Brush ConnectingBrush = Frozen(Color.FromRgb(0xD2, 0x7E, 0x1D));
    private static readonly Brush ConnectedBrush = Frozen(Color.FromRgb(0x18, 0xA0, 0x5D));
    private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xD5, 0x49, 0x41));

    private ConnectionProfile _profile;
    private string _statusText = "未连接";
    private Brush _statusBrush = IdleBrush;

    public ConnectionItem(ConnectionProfile profile) => _profile = profile;

    public ConnectionProfile Profile
    {
        get => _profile;
        set { _profile = value; Raise(nameof(Profile)); }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            _statusText = value;
            _statusBrush = value switch
            {
                _ when value.StartsWith(ConnectionForm.StatusConnectedPrefix) => ConnectedBrush,
                _ when value.StartsWith(ConnectionForm.StatusErrorPrefix) => ErrorBrush,
                _ when value == ConnectionForm.StatusConnectingText => ConnectingBrush,
                _ => IdleBrush
            };
            Raise(nameof(StatusText));
            Raise(nameof(StatusBrush));
        }
    }

    public Brush StatusBrush => _statusBrush;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
