using System.Windows;
using System.Windows.Controls;
using MGRemote.App.Services;
using MGRemote.Core.Models;
using MGRemote.Core.Storage;

namespace MGRemote.App;

/// <summary>
/// 全局设置对话框（S5）：全局默认代理（模式/地址/端口/用户名/口令），保存到 settings.json（口令 DPAPI 保护）。
/// 连接编辑器里 ProxyMode=Inherit 的连接经 ProxyResolver 使用这里的设置。
/// </summary>
public partial class SettingsDialog : Window
{
    /// <summary>下拉索引对应的全局代理模式（全局设置本身没有「继承」语义）。</summary>
    private static readonly ProxyMode[] Modes = { ProxyMode.Direct, ProxyMode.Http, ProxyMode.Socks5 };

    private readonly SettingsStore _store = new();

    public SettingsDialog()
    {
        InitializeComponent();
        var s = _store.Load();
        CmbProxyMode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, s.GlobalProxyMode));
        TxtProxyHost.Text = s.GlobalProxy.Host;
        TxtProxyPort.Text = s.GlobalProxy.Port.ToString();
        TxtProxyUser.Text = s.GlobalProxy.User ?? "";
        TxtProxyPass.Password = s.GlobalProxy.Password ?? "";
        UpdateProxyEnabled();
    }

    private ProxyMode SelectedMode => Modes[Math.Max(0, CmbProxyMode.SelectedIndex)];

    private void CmbProxyMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtProxyHost is null) return; // InitializeComponent 期间
        UpdateProxyEnabled();
    }

    private void UpdateProxyEnabled()
    {
        bool editable = SelectedMode is ProxyMode.Http or ProxyMode.Socks5;
        TxtProxyHost.IsEnabled = editable;
        TxtProxyPort.IsEnabled = editable;
        TxtProxyUser.IsEnabled = editable;
        TxtProxyPass.IsEnabled = editable;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var s = _store.Load();
        var mode = SelectedMode;
        var cfg = s.GlobalProxy;
        cfg.Host = TxtProxyHost.Text.Trim();
        cfg.User = string.IsNullOrWhiteSpace(TxtProxyUser.Text) ? null : TxtProxyUser.Text.Trim();
        cfg.Password = string.IsNullOrEmpty(TxtProxyPass.Password) ? null : TxtProxyPass.Password;
        if (mode is ProxyMode.Http or ProxyMode.Socks5)
        {
            if (cfg.Host.Length == 0)
            {
                ErrText.Text = "请填写代理地址";
                return;
            }
            if (!int.TryParse(TxtProxyPort.Text.Trim(), out int pport) || pport is < 1 or > 65535)
            {
                ErrText.Text = "代理端口须为 1~65535";
                return;
            }
            cfg.Port = pport;
        }
        s.GlobalProxyMode = mode;
        try
        {
            _store.Save(s);
        }
        catch (Exception ex)
        {
            AppLog.Write("SETTINGS_SAVE_FAIL", ex.Message);
            ErrText.Text = "保存失败：" + ex.Message;
            return;
        }
        AppLog.Write("SETTINGS_SAVED", $"globalProxy={mode} {cfg.Host}:{cfg.Port}");
        DialogResult = true;
    }
}
