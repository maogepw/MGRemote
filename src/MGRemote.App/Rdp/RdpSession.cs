using System.Windows.Forms;
using MGRemote.App.Services;
using MGRemote.Core.Models;
using MGRemote.Core.Net;
using MGRemote.Core.Storage;
using MSTSCLib;

namespace MGRemote.App.Rdp;

/// <summary>
/// 一次 RDP 会话：封装 AxRdpClient 的参数装配与事件转发（S3 最小集，S6 全量接线）。
/// </summary>
public sealed class RdpSession : IDisposable
{
    public AxRdpClient Control { get; } = new();

    public event Action? Connecting;
    public event Action? Connected;
    public event Action? LoginComplete;
    public event Action<int>? Disconnected;
    public event Action<int>? FatalError;
    public event Action<int>? LogonError;

    private ConnectionProfile? _profile;

    // S5 代理桥：存在生效代理时 RDP 客户端连桥的本地端口，桥经 HTTP CONNECT / SOCKS5 拨到真实目标
    // （方案见 docs/architecture.md 的代理桥段落）。控件自动重连会再次连同一本地端口，因此桥在会话期间保持运行。
    private ProxyBridge? _bridge;

    // S5 曾判定「mstscax 控件经桥 NLA/CredSSP 不通」，因此走桥时改用 wfreerdp.exe 引擎
    // （/parent-window 嵌入控件的 HWND）。该判定已在 S6-E 复测中被推翻：控件连桥的本地端口
    // 能正常登录并跟随窗口尺寸改分辨率（取证见 docs/changelog.md 的 S6-E 条目），代理与直连自此同走控件、
    // 同一条参数装配路径；wfreerdp 方案已在 S6-F 整体删除（引擎代码与 libs\wfreerdp 均已移除）。
    private string _bridgeHost = "";
    private int _bridgePort;


    public RdpSession()
    {
        Control.Connecting += () => Connecting?.Invoke();
        Control.Connected += () => Connected?.Invoke();
        Control.LoginComplete += () => LoginComplete?.Invoke();
        Control.Disconnected += c => Disconnected?.Invoke(c);
        Control.FatalError += c => FatalError?.Invoke(c);
        Control.LogonError += c => LogonError?.Invoke(c);
    }

    /// <summary>把连接配置写入 RDP 控件（必须在 Connect 之前调用）。
    /// forceScalePercent >= 100 时本次连接按这个档位协商，忽略卡片上的值/学到的档位——
    /// 只有一种用途：ConnectionForm 的「先按 100% 量一次基准」校准腿（见 NeedsBaselineFirst）。
    /// 0 表示照常取卡片的有效档位。</summary>
    public void Apply(ConnectionProfile profile, int forceScalePercent = 0)
    {
        _profile = profile;
        var c = Control.Client;

        // 2026-04 安全更新（CVE-2026-26151）新增"未知的远程连接"连接安全对话框：
        // 官方 FAQ 指明 ActiveX 应用通过 IMsRdpExtendedSettings 的 RedirectionWarningDialogVersion=1
        // 恢复旧行为（NotSafeForScripting 宿主旧行为即不弹任何对话框）。必须传 VT_UI4（uint），传 int 报 E_FAIL。
        try
        {
            object v = (uint)1;
            ((IMsRdpExtendedSettings)c).set_Property("RedirectionWarningDialogVersion", ref v);
        }
        catch (Exception ex) { AppLog.Write("RDP_EXT_PROP_FAIL", ex.Message); }

        // S5 代理桥：解析本次连接实际生效的代理（连接级配置优先，Inherit 取全局设置）。
        // 重连会再次进入 Apply：先停旧桥再建新桥（新本地端口随参数传给控件）。
        // 走桥时控件连桥的本地端口即可（S6-E 实测：经桥登录、改分辨率、全屏均正常），真实目标由桥转发。
        StopBridge();
        _bridgeHost = "";
        _bridgePort = 0;
        var (proxyMode, proxyCfg) = ProxyResolver.Resolve(profile);
        if (proxyCfg is not null)
        {
            try
            {
                var bridge = new ProxyBridge(profile.Host, profile.Port, proxyCfg, proxyMode);
                bridge.ConnectionFailed += ex => AppLog.Write("PROXY_BRIDGE_FAIL",
                    $"{proxyMode} {proxyCfg.Host}:{proxyCfg.Port} -> {profile.Host}:{profile.Port} {ex.Message}");
                bridge.Start();
                _bridge = bridge;
                _bridgeHost = "127.0.0.1";
                _bridgePort = bridge.LocalPort;
                AppLog.Write("PROXY_BRIDGE_START",
                    $"{proxyMode} {proxyCfg.Host}:{proxyCfg.Port} -> {profile.Host}:{profile.Port} local={_bridgeHost}:{_bridgePort}");
            }
            catch (Exception ex)
            {
                StopBridge();
                AppLog.Write("PROXY_BRIDGE_START_FAIL", ex.Message); // 建桥失败按直连继续
            }
        }

        // 到这里是直连，或走桥且走控件：走桥时目标是桥的本地端口，真实目标由桥转发
        bool bridged = !string.IsNullOrEmpty(_bridgeHost);
        c.Server = bridged ? _bridgeHost : profile.Host;
        c.Domain = profile.Domain;
        c.UserName = profile.UserName;

        // version 9 控件的 AdvancedSettings7 属性即 IMsRdpClientAdvancedSettings6（含所需全部成员）
        var adv = (IMsRdpClientAdvancedSettings6)c.AdvancedSettings7;
        adv.RDPPort = bridged ? _bridgePort : profile.Port;
        var password = ResolvePassword(profile);
        adv.ClearTextPassword = password;
        // 官方为非脚本化自定义宿主提供的正式口令接口：IMsTscNonScriptable.ClearTextPassword（只写，
        // 自定义宿主自动登录、连接时不弹 Windows 登录框的途径）。与 AdvancedSettings 的同名属性写同一
        // 内部凭据属性，补设一次覆盖控件可能忽略前者的情形。
        try { ((IMsTscNonScriptable)c).ClearTextPassword = password; }
        catch (Exception ex) { AppLog.Write("RDP_SET_PASSWORD_FAIL", ex.Message); }
        // CredSSP(NLA)：1Remote 同款组合为 NotSafeForScripting 控件 + CredSSP=true + AuthenticationLevel=0，
        // 探针实测该组合对证书不受信任的服务器无任何对话框直连成功；
        // 关闭 CredSSP 反而会让要求 NLA 的服务器报"未启用身份验证"错误对话框。默认开启，仅当配置显式关闭时禁用。
        adv.EnableCredSspSupport = profile.RequireNla ?? true;
        adv.RedirectClipboard = profile.RedirectClipboard;
        adv.RedirectDrives = profile.RedirectDrives;
        adv.RedirectPrinters = profile.RedirectPrinters;
        adv.AudioRedirectionMode = (uint)profile.Audio; // PlayRemote=0 PlayLocal=1 DoNotPlay=2
        adv.BitmapPersistence = profile.EnableBitmapCaching ? 1 : 0;
        adv.EnableAutoReconnect = profile.AutoReconnect;
        // 服务器证书校验：0=不校验 2=校验并告警。走桥时控件连的是 127.0.0.1，证书名与真实主机必然
        // 不匹配（校验失败会弹对话框，违反「连接过程不弹框」），因此按设计强制不校验（见 docs/architecture.md 的代理桥段落）。
        bool verifyCert = profile.VerifyServerCertificate && !bridged;
        adv.AuthenticationLevel = (uint)(verifyCert ? 2 : 0);
        if (bridged && profile.VerifyServerCertificate)
            AppLog.Write("RDP_CERT_CHECK_OFF", "经代理桥连接：证书名与实际主机不匹配，按设计不校验");

        c.FullScreen = false; // 见下方注释：全屏由窗口实现，不用控件自带的全屏模式
        // 元素缩放只能在「连接协商」阶段确定：文档明确 IMsRdpExtendedSettings.DesktopScaleFactor
        // 「连接开始后不能再改」；会话内用 IMsRdpClient9::UpdateSessionDisplaySettings 传缩放因子，
        // 控件会「接受但无效」（rk125c/rk125d 取证：调用成功、远端任务栏高度不变），直连的服务器甚至
        // 直接返回 E_UNEXPECTED（ali125）。因此改到 Connect 之前写 DesktopScaleFactor（100–500 百分比）。
        // S7-D：协商值取 profile.EffectiveScalePercent（这张卡学到过的档位优先，见 ConnectionForm 的像素校验），
        // 并按 MS-RDPBCGR 2.2.1.3 一并写 DeviceScaleFactor —— 规范说 deviceScaleFactor 不是 100/140/180 时
        // 整个 desktopScaleFactor 必须被忽略，mstsc 自己也只写这三档；实测 23.160.161.111 只认 100% 和 150%。
        int scale = forceScalePercent >= 100
            ? ScalePlanner.NearestStep(forceScalePercent) // 校准腿：这一腿必须是 100%，基准才可比
            : profile.EffectiveScalePercent;              // 「跟随本机」已在 ConfiguredScalePercent 里解析成具体百分比
        SetScalePercent(scale);
        if (scale != 100)
        {
            string learned = profile.LearnedScalePercent >= 100 ? profile.LearnedScalePercent + "%"
                : profile.LearnedScalePercent == ScalePlanner.ScaleIgnored ? "ignored" : "none";
            AppLog.Write("RDP_SCALE_NEGOTIATE",
                $"card={ScaleText(profile.ScalePercent)} learned={learned} request={scale}% " + WriteScaleProperties(scale));
        }
        else if (forceScalePercent >= 100)
        {
            // 100% 本来不写缩放属性，日志也要留一条：不然看不出「这张 150% 的卡片为什么按 100% 连」
            AppLog.Write("RDP_SCALE_FORCE", $"→ {scale}%（覆盖卡片的 {profile.ScalePercent}%：先量基准，见 ConnectionForm 的 RDP_SCALE_CALIBRATE_FIRST）");
        }
        AppLog.Write("RDP_OPTIONS",
            $"addr={c.Server}:{adv.RDPPort} real={profile.Host}:{profile.Port} bridged={bridged} " +
            $"clip={profile.RedirectClipboard} drives={profile.RedirectDrives} printers={profile.RedirectPrinters} " +
            $"audio={profile.Audio} bitmap={profile.EnableBitmapCaching} autoreconnect={profile.AutoReconnect} " +
            $"nla={(profile.RequireNla?.ToString() ?? "auto")} cert={verifyCert} " +
            $"scale={scale}% card={ScaleText(profile.ScalePercent)} res=fit " +
            $"fullscreen={profile.FullScreenOnConnect}");

        // 分辨率：探针实测显式设置 DesktopWidth/Height 后连接正常推进，
        // 未显式设置时控件不发起连接（round30 实测），故自适应模式按控件客户区尺寸显式设置。
        if (!profile.FullScreenOnConnect)        {
            // 自适应窗口尺寸：连上即按当前控件区域请求分辨率（全屏连接由窗口侧铺满后再改尺寸，
            // 走 TryChangeResolution，不在这里请求，避免先连一个窗口尺寸再改导致闪烁与多余协商）。
            // 元素缩放不在这里改分辨率：取证（rk125h）把初始分辨率按缩放比缩小后再连接，画面仍按原始
            // 尺寸画在控件左上角、右/下留灰底（filled=False），说明 SmartSizing 对完整桌面会话不做拉伸
            // （文档把它限定在 RemoteApp 场景）；控件 interop 里也没有 ZoomLevel 之类的客户端缩放接口
            // （反射 libs\MSTSCLib.dll 确认）。
            // 也不乘缩放比：1Remote 的 RdpInitDisplay 里 width 是 WPF 的 DIP（设备无关像素），
            // DesktopWidth = width * scale 得到的是「物理像素」；本项目 WinForms 的 ClientSize 在
            // PerMonitorV2 感知下**已经是物理像素**（本机 144DPI，1352x968 就是物理值），再乘 1.5
            // 就成了「物理像素乘两次」，远端桌面被请求成 2028x1452 而控件只有 1352x968。
            // 远端桌面尺寸 == 控件物理像素，元素缩放只由 DesktopScaleFactor 表达。
            c.DesktopWidth = Math.Max(64, Control.ClientSize.Width);
            c.DesktopHeight = Math.Max(64, Control.ClientSize.Height);
        }
        // 「全屏连接」不设置控件的 FullScreen 属性：实测控件自带的全屏模式按远端原始尺寸居中绘制
        // （四周黑边、不跟随窗口），而本项目的全屏是「无边框窗口铺满显示器」（ConnectionForm.ToggleFullscreen），
        // 控件按客户区尺寸请求分辨率即可铺满整屏。

        // 「智能大小」：按文档应把远端画面缩放填满控件客户区，且可在连接后设置。
        // 实测（round80/81）这台服务器上不缩放（读回 True，画面仍按原始分辨率居中留灰底），
        // 因此它只是「在支持该特性的服务器上免重连跟随窗口」的开关；本项目让画面跟随窗口的手段是
        // 会话内改分辨率（ConnectionForm.RequestRefit）。放在最后设置，避免设分辨率时把它复位。
        adv.SmartSizing = profile.SmartSizing;
        try { AppLog.Write("RDP_SMARTSIZING", $"readback={adv.SmartSizing} session={c.DesktopWidth}x{c.DesktopHeight} ctrl={Control.ClientSize.Width}x{Control.ClientSize.Height}"); }
        catch (Exception ex) { AppLog.Write("RDP_SMARTSIZING_READBACK_FAIL", ex.Message); }
    }

    public void Connect()
    {
        // 控件初始化早期不提供连接点，须在 Connect 前挂接事件（日志验证）
        Control.AdviseEventSink();
        // 同一个控件可能重连（按新窗口尺寸重连、手动重新连接）：清掉上一轮的状态标志，
        // 否则新会话的 Connected/LoginComplete 不会被合成（见 AxRdpClient.RestartStatusPolling）
        Control.RestartStatusPolling();
        Control.Client.Connect();
    }

    /// <summary>卡片缩放值的日志写法：0 表示「跟随本机」，写成 follow(本机 N%) 免得日志里是个 0 看不出含义。</summary>
    public static string ScaleText(int cardPercent)
        => cardPercent > 0 ? cardPercent + "%" : "follow(" + ScreenScale.SystemPercent + "%)";

    /// <summary>连接前（或会话保留的 Reconnect 之前）写缩放协商属性：DesktopScaleFactor 是百分比，
    /// 按 MS-RDPBCGR 2.2.1.3 一并写 DeviceScaleFactor（不是 100/140/180 时整个 desktopScaleFactor 会被
    /// 服务器忽略）。这两个属性只在「连接开始」那一刻被读，所以 Reconnect 之前重写一次是有效的——
    /// 与「会话内 UpdateSessionDisplaySettings 传缩放因子被接受却无效」（rk125c/d、S7-D 抬档实测）不同。
    /// 09:47 那次「device=100 时这台服务器整块黑画布」是假象：上一轮被强杀客户端留下的挂住会话
    /// 还没被服务器放下，复用它就一帧不重绘（100%、150% 都黑）。用 mstsc 正常连一次再正常断开后，
    /// device=100 + desktop=150 立刻出图、横带 57px。故此处仍按 NearestStep 写 device（本项目一直
    /// 这么写且验收过），不做无谓改动。
    /// 返回写日志用的一行说明；控件不认这些属性时只记下来，不影响主路径。</summary>
    private string WriteScaleProperties(int percent)
    {
        try
        {
            var ext = (IMsRdpExtendedSettings)Control.Client;
            string deviceNote = "dev=skip";
            try
            {
                object dev = (uint)ScalePlanner.NearestStep(percent);
                ext.set_Property("DeviceScaleFactor", ref dev);
                object devBack = ext.get_Property("DeviceScaleFactor");
                deviceNote = "dev=" + devBack;
            }
            catch (Exception dx) { deviceNote = "dev_fail:" + dx.Message; }
            object v = (uint)percent;
            ext.set_Property("DesktopScaleFactor", ref v);
            string readback;
            try
            {
                object back = ext.get_Property("DesktopScaleFactor");
                readback = back?.ToString() ?? "null";
            }
            catch (Exception gx) { readback = "readback_fail:" + gx.Message; }
            return $"{deviceNote} readback={readback}";
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_SCALE_NEGOTIATE_FAIL", $"request={percent}% {ex.Message}");
            return "write_fail:" + ex.Message;
        }
    }

    public void Disconnect()
    {
        try { Control.Client.Disconnect(); } catch { /* 控件未连接时 Disconnect 可能抛 COM 异常 */ }
    }

    /// <summary>结束会话资源：停止代理桥（连接窗口关闭时调用；幂等）。不断开 RDP 控件，断开仍由 Disconnect 负责。</summary>
    public void Dispose()
    {
        StopBridge();
    }

    private void StopBridge()
    {
        var b = _bridge;
        _bridge = null;
        if (b is null) return;
        try
        {
            b.Dispose();
            AppLog.Write("PROXY_BRIDGE_STOP", $"local=127.0.0.1:{b.LocalPort}");
        }
        catch { }
    }

    /// <summary>
    /// 会话内改分辨率（不断开连接）：IMsRdpClient9::UpdateSessionDisplaySettings。
    /// 按文档：宽高为像素值；缩放因子是 16.16 定点（0x00010000 = 100%）；physical 传 0 由服务器推算。
    /// 返回值只表示调用被接受，不代表服务器真的改了画面 —— 调用方要看控件的实际绘制
    /// （round86：读回的 DesktopWidth 会先于画面变化，据此判定会出现「已生效」的假阳性）。
    /// </summary>
    /// <summary>诊断用：读回控件自己的滚动条可见状态（IMsRdpClient 的 *ScrollBarVisible）。
    /// 自适应模式下远端尺寸跟着窗口走，正常应始终是 0 —— 一旦出现 1，说明远端尺寸没跟上窗口尺寸，
    /// 画面右/下会露出控件自画的滚动条。S7-O 之后控件直挂客户区、没有中间的滚动宿主，
    /// 所以这里读到什么就是用户看到的，不需要再对比宿主层的 AutoScroll。</summary>
    public string ScrollBarsVisible()
    {
        try
        {
            var c = Control.Client;
            return $"h={c.HorizontalScrollBarVisible} v={c.VerticalScrollBarVisible}";
        }
        catch (Exception ex) { return "readback_fail:" + ex.Message; }
    }

    public bool TryChangeResolution(int width, int height)
    {
        try
        {
            // 参数按 1Remote SetRdpResolution（AxMsRdpClient09Host.xaml.cs:1085）原样：
            //   UpdateSessionDisplaySettings(w, h, w, h, 0, desktopScalePercent, 100)
            // 即 physical 宽高 = 逻辑宽高、DeviceScaleFactor 恒 100，元素缩放只由 DesktopScaleFactor 表达。
            // 关键是这两个缩放因子填**百分数**（150 和 100），不是 16.16 定点。11-29 真连实测（150% 连接，
            // 量远端任务栏横带；100% 基准 37px）：旧写法传 0x00018000/0x00018000 → 拖宽后 39px（掉回 100%）；
            // 传 0x00018000/0x00010000 → 也 39px；改成 150/100 → 拖宽后仍 59px。
            // 也就是「连上时是 150%、拖一下窗口就变回 100%」的根因就在这里。
            Control.Client.UpdateSessionDisplaySettings((uint)width, (uint)height, (uint)width, (uint)height, 0, (uint)Math.Clamp(_scalePercent, 100, 500), DeviceScalePercent);
            AppLog.Write("RDP_DYNRES_SCALE", $"{width}x{height} scale={_scalePercent}% device={DeviceScalePercent}%");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_DYNRES_FAIL", $"{width}x{height} {ex.Message}");
            return false;
        }
    }

    /// <summary>会话内改分辨率时的 DeviceScaleFactor：恒 100（1Remote RdpInitDisplay:549 / SetRdpResolution:1085 同一口径）。</summary>
    private const uint DeviceScalePercent = 100;

    private int _scalePercent = 100;

    /// <summary>
    /// 把会话内改分辨率用的缩放因子临时复位为 100%：只作 ConnectionForm.VerifyServerScale 的
    /// 「100% 对照组」（量一个基准像素带），量完必须用 ApplyScale 恢复到生效值。
    /// S7-B 的教训：当时对照失败后就停在这里，下一次改窗口尺寸把已经生效的缩放冲回 100%，
    /// 用户看到的就是「连上时是好的，拖一下窗口缩放就没了」。
    /// </summary>
    public void DegradeScale() => SetScalePercent(100);

    /// <summary>恢复按配置缩放比（连接前协商的 DesktopScaleFactor 对应的因子），改分辨率时带上它。</summary>
    public void RestoreScaleFactor() => SetScalePercent(_profile?.EffectiveScalePercent ?? 100);

    /// <summary>本次会话当前携带的缩放比（探测抬档期间会变，见 ConnectionForm.ScaleTick）。</summary>
    public int ScalePercent => _scalePercent;

    /// <summary>设定后续 UpdateSessionDisplaySettings 携带的缩放因子（百分数）：抬档、恢复、对照组都走这里。</summary>
    public void SetScalePercent(int percent)
    {
        _scalePercent = Math.Clamp(percent, 100, 500);
    }

    /// <summary>
    /// 按新分辨率重新协商显示：IMsRdpClient8::Reconnect —— 服务器保留同一个会话（远程程序不会丢、
    /// 不要求重新输入凭据），只重建显示通道，与「断开后 Connect」不同。mRemoteNG 等基于该 ActiveX 的
    /// 客户端改分辨率用的就是这个接口。返回 ControlReconnectStatus：
    /// 0=已发起 1=失败 2=需要凭据 3=只能断开重连（后三种都不应打断用户当前的会话）。
    /// </summary>
    public int TryReconnectAt(int width, int height)
    {
        try
        {
            var status = (int)Control.Client.Reconnect((uint)width, (uint)height);
            AppLog.Write("RDP_RECONNECT_AT", $"{width}x{height} status={status} session={ConnectionState}");
            return status;
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_RECONNECT_AT_FAIL", $"{width}x{height} {ex.Message}");
            return 1;
        }
    }

    /// <summary>服务器当前实际使用的桌面尺寸（读回，用于判断动态分辨率是否被采纳）。</summary>
    public (int Width, int Height) SessionSize
    {
        get
        {
            try { return (Control.Client.DesktopWidth, Control.Client.DesktopHeight); }
            catch { return (0, 0); }
        }
    }

    /// <summary>会话状态：0=未连接 1=已连接 2=正在连接（读取失败按 0）。</summary>
    public int ConnectionState
    {
        get
        {
            try { return Control.Client.Connected; } catch { return 0; }
        }
    }

    /// <summary>
    /// 开关「远端画面拉伸填满控件区域」（AdvancedSettings.SmartSizing）。
    /// 该属性正常应在 Connect 之前设置（见 Apply），这里只用于全屏切换时保证画面铺满整个窗口；
    /// 注意控件自带的 FullScreen 模式按远端原始尺寸居中绘制、不遵循该设置，所以全屏用「窗口铺满显示器」实现。
    /// </summary>
    public void SetFillMode(bool enabled)
    {
        try { ((IMsRdpClientAdvancedSettings6)Control.Client.AdvancedSettings7).SmartSizing = enabled; }
        catch (Exception ex) { AppLog.Write("RDP_FILL_FAIL", ex.Message); }
    }

    private static string ResolvePassword(ConnectionProfile profile)
    {
        if (!string.IsNullOrEmpty(profile.Password)) return profile.Password;
        if (!string.IsNullOrEmpty(profile.PasswordProtected))
        {
            return SecretProtector.Unprotect(profile.PasswordProtected) ?? "";
        }
        return "";
    }
}
