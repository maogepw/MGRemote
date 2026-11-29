using System.Windows;
using MGRemote.App.Services;
using MGRemote.Core.Models;
// 类名 ConnectionEditorDialog 与命名空间 ...Controls 中的 Controls 段冲突，用别名引用 WPF 控件类型
using WControls = System.Windows.Controls;

namespace MGRemote.App;

/// <summary>
/// 连接编辑器对话框：常规/显示/本地资源/代理/高级 五个分页。
/// 编辑对象为传入 profile 的克隆（取消即丢弃）；保存时校验后写回克隆并置 DialogResult=true，
/// 由调用方（主窗口）经 ConnectionStore.Upsert 落盘（口令自动 DPAPI 加密）。
/// </summary>
public partial class ConnectionEditorDialog : Window
{
    private readonly ConnectionProfile _editing;

    /// <summary>新建卡片时预填的代理端点（本机 Clash 混合端口，HTTP 与 SOCKS5 通用）。</summary>
    private const string DefaultProxyHost = "127.0.0.1";
    private const string DefaultProxyPort = "7890";

    public ConnectionProfile Result { get; private set; }

    public ConnectionEditorDialog(ConnectionProfile? profile)
    {
        InitializeComponent();
        _editing = profile?.Clone() ?? new ConnectionProfile();
        Result = _editing;
        LoadFrom(_editing);
        Title = profile is null ? "新建连接" : $"编辑连接 - {profile.Name}";
    }

    private void LoadFrom(ConnectionProfile p)
    {
        TxtName.Text = p.Name;
        TxtHost.Text = p.Host;
        TxtPort.Text = p.Port.ToString();
        TxtUser.Text = p.UserName;
        TxtDomain.Text = p.Domain;
        TxtPass.Password = p.Password;

        CmbScale.SelectedIndex = ScaleIndex(p.ScalePercent);
        LblScaleDetail.Text =
            $"说明：远端元素按这个比例出图（服务端缩放，登录完成后生效；改窗口尺寸时保持同一比例）。本机当前 {ScreenScale.SystemPercent}%。";
        ChkFullScreen.IsChecked = p.FullScreenOnConnect;
        ChkSmartSizing.IsChecked = p.SmartSizing;

        ChkClipboard.IsChecked = p.RedirectClipboard;
        ChkDrives.IsChecked = p.RedirectDrives;
        ChkPrinters.IsChecked = p.RedirectPrinters;
        CmbAudio.SelectedIndex = (int)p.Audio;

        CmbProxyMode.SelectedIndex = (int)p.ProxyMode;
        // 代理地址/端口默认填本机 Clash 混合端口：新建卡片时省一次输入，用户要别的地址改掉即可
        // （只在卡片自身没填过时预填，已有配置一律照原样显示）。
        TxtProxyHost.Text = string.IsNullOrWhiteSpace(p.Proxy.Host) ? DefaultProxyHost : p.Proxy.Host;
        TxtProxyPort.Text = p.Proxy.Port > 0 ? p.Proxy.Port.ToString() : DefaultProxyPort;
        TxtProxyUser.Text = p.Proxy.User ?? "";
        TxtProxyPass.Password = p.Proxy.Password ?? "";
        UpdateProxyEnabled();

        CmbNla.SelectedIndex = p.RequireNla switch { null => 0, true => 1, _ => 2 };
        ChkVerifyCert.IsChecked = p.VerifyServerCertificate;
        ChkBitmapCache.IsChecked = p.EnableBitmapCaching;
        ChkAutoReconnect.IsChecked = p.AutoReconnect;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var p = _editing;
        p.Name = TxtName.Text.Trim();
        p.Host = TxtHost.Text.Trim();
        p.UserName = TxtUser.Text.Trim();
        p.Domain = TxtDomain.Text.Trim();
        p.Password = TxtPass.Password;

        if (p.Name.Length == 0) { Fail("请填写连接名称"); return; }
        if (p.Host.Length == 0) { Fail("请填写主机地址"); return; }
        if (!int.TryParse(TxtPort.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            Fail("端口必须是 1-65535 的整数"); return;
        }
        p.Port = port;

        // 下拉第 0 项是「跟随本机」（存 0，连接时按使用者电脑的显示缩放比取档）；其余是固定档位。
        // 固定档位要先把本机缩放比填进 SystemScalePercent，否则 ConfiguredScalePercent 解析不出值。
        p.ScalePercent = CmbScale.SelectedIndex <= 0 ? ScalePlanner.ScaleFollowSystem : 100 + 25 * (CmbScale.SelectedIndex - 1);
        p.SystemScalePercent = ScreenScale.SystemPercent;
        // 用户手改过这张卡（含缩放比/全屏/智能缩放），之前学到的「这台服务器只认 150%」不再作准，清掉重学。
        p.LearnedScalePercent = 0;
        p.LearnedScaleBand = 0;
        p.FullScreenOnConnect = ChkFullScreen.IsChecked == true;        p.SmartSizing = ChkSmartSizing.IsChecked == true;

        p.RedirectClipboard = ChkClipboard.IsChecked == true;
        p.RedirectDrives = ChkDrives.IsChecked == true;
        p.RedirectPrinters = ChkPrinters.IsChecked == true;
        p.Audio = (AudioMode)Math.Max(0, CmbAudio.SelectedIndex);

        p.ProxyMode = (ProxyMode)Math.Max(0, CmbProxyMode.SelectedIndex);
        p.Proxy.Host = TxtProxyHost.Text.Trim();
        p.Proxy.User = string.IsNullOrWhiteSpace(TxtProxyUser.Text) ? null : TxtProxyUser.Text.Trim();
        p.Proxy.Password = string.IsNullOrEmpty(TxtProxyPass.Password) ? null : TxtProxyPass.Password;
        if (p.ProxyMode is ProxyMode.Http or ProxyMode.Socks5)
        {
            if (p.Proxy.Host.Length == 0) { Fail("请填写代理地址"); return; }
            if (!int.TryParse(TxtProxyPort.Text.Trim(), out int pport) || pport is < 1 or > 65535)
            {
                Fail("代理端口必须是 1-65535 的整数"); return;
            }
            p.Proxy.Port = pport;
        }
        else if (p.Proxy.Port <= 0 && int.TryParse(TxtProxyPort.Text.Trim(), out int dport) && dport is >= 1 and <= 65535)
        {
            // 继承/直连也把预填的端口存下来：以后在这张卡上改成 HTTP/SOCKS5 时端口已经在，不用再填。
            p.Proxy.Port = dport;
        }

        p.RequireNla = CmbNla.SelectedIndex switch { 1 => true, 2 => false, _ => (bool?)null };
        p.VerifyServerCertificate = ChkVerifyCert.IsChecked == true;
        p.EnableBitmapCaching = ChkBitmapCache.IsChecked == true;
        p.AutoReconnect = ChkAutoReconnect.IsChecked == true;

        AppLog.Write("UI_EDITOR_SAVE", $"{p.Name} {p.Host}:{p.Port}");
        Result = p;
        DialogResult = true;
    }

    private void Fail(string message)
    {
        ErrText.Text = message;
        AppLog.Write("UI_EDITOR_INVALID", message);
    }

    /// <summary>缩放百分比 → 下拉项索引（0=跟随本机，1..5=100/125/150/175/200）。0/负数一律算「跟随本机」，
    /// 其余按 25% 就近归到固定档。</summary>
    private static int ScaleIndex(int percent)
        => percent <= 0 ? 0 : 1 + Math.Clamp((percent - 100) / 25, 0, 4);

    private void CmbProxyMode_SelectionChanged(object sender, WControls.SelectionChangedEventArgs e)
    {
        if (TxtProxyHost is null) return; // InitializeComponent 期间
        UpdateProxyEnabled();
    }

    private void UpdateProxyEnabled()
    {
        bool editable = CmbProxyMode.SelectedIndex is 2 or 3;
        TxtProxyHost.IsEnabled = editable;
        TxtProxyPort.IsEnabled = editable;
        TxtProxyUser.IsEnabled = editable;
        TxtProxyPass.IsEnabled = editable;
    }
}
