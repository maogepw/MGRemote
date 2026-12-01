using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MGRemote.App.Rdp;
using MGRemote.App.Services;
using MGRemote.Core.Models;
using Color = System.Drawing.Color;

namespace MGRemote.App;

/// <summary>
/// 独立顶层连接窗口（1Remote 风格）：无边框窗口 + 顶部蓝色会话标签条（名称/状态 + 更多/置顶/
/// 最小化/最大化/全屏/关闭按钮），远程桌面占据标签条以下全部区域；状态显示在标签条内。
/// 关闭本窗口即断开 RDP 会话。
/// 与 SmokeRdpForm 同理，RDP 控件的连接只在 WinForms 消息循环（Application.Run）下推进
/// （见 S3 对照实验实测），故本窗口由 ConnectionWindowManager 在独立 STA 线程
/// 内以 Application.Run 驱动；每个连接一个线程，天然支持多开且互不阻塞主界面。
/// 状态变化经 StatusChanged 事件（窗口线程触发）上报，由订阅方 marshal 回 UI 线程。
/// </summary>
public sealed class ConnectionForm : Form
{
    // 状态文案（主界面卡片按前缀着色，勿随意改动前缀词）
    public const string StatusConnectingText = "连接中…";
    public const string StatusConnectedPrefix = "已连接";
    public const string StatusDisconnectedPrefix = "已断开";
    public const string StatusErrorPrefix = "错误";

    /// <summary>顶部标签条高度：远程桌面区域 = 客户区 − 该高度。RDP 控件挂在标签条以下，
    /// 所以算会话尺寸时要减掉这一段。</summary>
    private const int StripHeight = 34;

    // 浅色主题配色（与 App.xaml 浅色一致：浅灰条 + 蓝色会话标签）
    private static readonly Color StripBg = Color.FromArgb(247, 248, 250);
    private static readonly Color TabBlue = Color.FromArgb(47, 129, 247);
    private static readonly Color BtnGlyph = Color.FromArgb(62, 63, 70);
    private static readonly Color BtnHover = Color.FromArgb(232, 234, 237);
    private static readonly Color BtnDown = Color.FromArgb(218, 220, 224);
    private static readonly Color CloseHover = Color.FromArgb(232, 17, 35);

    private readonly ConnectionProfile _profile;
    private readonly Panel _strip;
    private readonly Panel _tab;
    private readonly Label _nameLabel;
    private readonly Label _statusLabel;
    private readonly Button _btnMax;
    private readonly Button _btnFullscreen;
    private readonly Button _btnPin;
    private readonly System.Threading.Timer _uiTimer; // 全屏时标签条悬停显隐（Threading.Timer：WinForms 1x1 窗 WM_TIMER 会被节流）
    private int _hideCount;
    private RdpSession _session = null!;
    private bool _userRequestedDisconnect;
    private bool _fullscreen;
    private bool _reconnectPending;
    private bool _pinned;
    private FormWindowState _lastState = FormWindowState.Normal;
    private System.Drawing.Rectangle? _preFullscreenBounds; // 进入全屏前的窗口边界（退出时还原）
    private readonly System.Windows.Forms.Timer _reconnectTimer;
    // 尺寸变化去抖后让画面跟随新尺寸（见 RequestRefit）。
    // 绝不能用 WinForms.Timer：它和其他定时器共用线程跳转窗的 WM_TIMER，11-29 实测拖边一次后
    // CONN_REFIT_REQ 排进去整整 17.7 秒不 Tick（同期 _scaleCheck 的 WM_TIMER 每秒都在跑），
    // 松手后画面就一直停在旧尺寸、四周露出 171 灰底。改用 Threading.Timer + BeginInvoke。
    private System.Threading.Timer? _refitDebounce;
    private bool _refitPending;          // 已排队、等去抖到期
    private long _refitRequestedAt;      // 最近一次排队的 TickCount64（_uiTimer 兜底自愈用）
    private const int RefitDebounceMs = 500;
    private System.Drawing.Size _connectedSize; // 当前会话画面的真实尺寸（改尺寸的判断基准）
    private System.Drawing.Size? _initialClient; // 初始客户区尺寸（画面 + 标签条）；句柄建好后按真实边框再算一次
    private System.Drawing.Point _clientOrigin;   // 客户区左上角（屏幕坐标），窗口矩形由它减去边框得到

    private string _captionKey = ""; // 最大化/全屏按钮可用态缓存（见 SyncCaptionButtons）
    private readonly Dictionary<Button, ToolTip> _captionTips = new();
    private readonly Dictionary<Button, string> _captionBaseTips = new();
    private System.Threading.Timer? _dynresCheck; // 画面是否跟上新尺寸的校验（一次性，见 DynResCheck_Tick）
    private System.Drawing.Size _dynresPending; // 已请求、等待跟随的尺寸
    private int _dynresChecks; // 校验次数
    private bool? _dynresWorks; // 只有「调用本身报错」才置 false；false 时不再请求（也绝不断开）
    private bool _reconnectedAt; // 本轮是否已用「会话保留的快速重连」按新尺寸重新协商
    private bool _filledOnce; // Reconnect 后已采样到一次真实内容，还要再确认一次（见 DynResCheck_Tick）
    private bool? _reconnectAtWorks; // Reconnect 是否返回过 0（成功）；false 时不再用它，避免反复扰动会话

    // 缩放校验（见 VerifyServerScale）：缩放比只能在连接前协商（DesktopScaleFactor 连接开始后写不进去），
    // 登录后只做一件事：量远端桌面底部横带，和卡片里存的「这台服务器 100% 时的横带高」对照，判它认不认。
    private System.Windows.Forms.Timer? _scaleCheck; // 校验定时器（1s/次，预算 ScaleTotalTries 秒）
    private int _scaleTicks;         // 本轮校验已用掉的 Tick 数
    private int _scaleBandLast = -1; // 上一次采到的远端底部横带高，连续两轮一致才下结论
    private int _scaleBand100 = -1;  // 这台服务器 100% 时的基准横带高（来自卡片 LearnedScaleBand100）
    private int _scaleRequested;     // 本次连接真正协商出去的缩放比（卡片值或已学到的值）
    private bool _scaleKnownIgnored; // 卡片已记下「这台服务器根本不按缩放出图」（ScalePlanner.ScaleIgnored）
    private int _scaleHintFrom;      // 状态栏提示用：卡片上配的缩放比（实际出图比例可能和它不同）
    private System.Drawing.Size _scaleProbeSize; // 横带共用的控件尺寸；变了就重新采（见 ScaleTick）
    private int _scaleGrace;         // 因为「正在重排」而多给的等待轮数，只在这段真在重排时才给（见 ScaleTick）
    private bool _scaleSizeWarned;   // 本轮已经讲过「控件尺寸与基准尺寸不可比」（见 ScaleTick 的采样门），别每秒刷一遍
    /// <summary>本轮校验期间画面被重排过（拖边 / 会话内改分辨率）。这类画面上「横带没长高」不能当结论：
    /// 11-29 真连实测同一张 150% 的卡片，连上时 1062x957 量到 57px（认），紧接着一次会话内改分辨率之后
    /// 在 1084x968 上量回 37px——重排本身会把缩放弄丢，跟「服务器认不认这一档」是两件事。
    /// 所以：重排过的画面只接受「长高了」这种正结论，不据此抬档/记 Ignored（见 DecideScaleOutcome）。</summary>
    private bool _scaleRefitDuringCheck;
    // 「先按 100% 连一腿量基准」这条自动流程（11-29 用户选定）：缺基准的缩放卡片第一次连时自动补一次基准，
    // 量完（或量不到）立刻自动回到用户真正要的档位。整条流程在一条会话里只跑一次，不循环。
    private int _calibTo;            // >0 = 本次连接是校准腿，值是量完要回到的档位（用户卡片上真正要的）
    private bool _calibTried;        // 这条会话已经自动校准过一次，不再第二腿接第二腿地连下去
    private bool _rebuildPending;    // 正在换 RDP 控件重连（见 RebuildSessionAndConnect）
    private System.Windows.Forms.Timer? _calibDelayTimer; // 校准腿断开后等服务器把会话放下再连（见 ContinueAfterCalibrate）
    /// <summary>远端分辨率与控件尺寸「算已经对齐」的容差 px，和 SameSize 用的 8 保持一致：超出就说明
    /// 控件还在等新尺寸的刷新，这时量到的底部横带不可比（灰底会被当成横带）。</summary>
    private const int DynResTolerance = 8;
    /// <summary>会话与控件没对齐只可能是「正在拖边/正在请服务器改分辨率」的中间态，这段等待不该算进校验
    /// 预算：11-29 实测一次拖动之后的重排链把 20 秒预算全烧在对齐上，最后只落下 RDP_SCALE_TIMEOUT，
    /// 用户侧就是「拖完窗口既没生效也没结论」。这里给一段独立的宽限轮数，用完仍按原预算收尾。</summary>
    private const int ScaleGraceTicks = 12;

    /// <summary>
    /// 远端画面是否已跟上窗口当前尺寸（自动化验收轮询用，非 UI 线程读取可接受一次轮询的延迟）。
    /// 见 RequestRefit：先试会话内改分辨率，服务器不跟随时用 Reconnect 按新尺寸重新协商（会话保留，
    /// 不是断开）；两条路都不通就保持原画面裁剪显示，同样不断开。
    /// </summary>
    public bool IsVisualSettled { get; private set; }

    /// <summary>缩放校验（见 VerifyServerScale）是否还在跑。它只量像素不改画面，但结论（生效/被丢）和状态栏
    /// 提示要跑完才落定，自动化验收截图前等它一下，才能拍到最终画面和提示文案（见 App.WhenVisualSettled）。</summary>
    public bool IsScaleProbeRunning => _scaleCheck?.Enabled == true;

    /// <summary>拖边自检（多步拖动 + 连续重按，见 ProbeEdgeResize）是否还在跑。取证链路必须等它结束再切
    /// 全屏/断开，否则注入的鼠标点会落在切换后的窗口上，日志与截图全部串台（S7-M 的多步探针要 20 秒）。</summary>
    public bool IsDragProbeRunning { get; private set; }

    /// <summary>连接标识（ConnectionProfile.Id），供管理器登记与状态回传。</summary>
    public string ConnectionId { get; }

    /// <summary>
    /// 本次窗口的最终尺寸/位置（FormClosing 时捕获，供上层按连接持久化，下次连接还原）。
    /// 窗口未正常关闭过为 null。
    /// </summary>
    public WindowGeometry? LastGeometry { get; private set; }

    /// <summary>状态变化（在窗口线程触发，订阅方负责跨线程 marshal）。</summary>
    public event Action<string, string>? StatusChanged;

    public ConnectionForm(ConnectionProfile profile) : base()
    {
        _profile = profile;
        ConnectionId = profile.Id;

        Text = $"{profile.Name} - {profile.Host}:{profile.Port}";
        // 任务栏/Alt+Tab 用 exe 图标同一份素材（AppIcon 读 Assets/MGRemote.ico）
        Icon = AppIcon.WinForms;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        // 初始尺寸/位置：有上次保存的窗口状态就按它还原（用户要求：上次用自适应尺寸开过一次，
        // 下次连接自动回到上次状态），否则按默认尺寸在主屏居中。
        ApplyInitialBounds();
        ShowInTaskbar = true;
        BackColor = Color.FromArgb(245, 246, 248);

        _nameLabel = MakeStripLabel(profile.Name, 10.5f, true, Color.White);
        _statusLabel = MakeStripLabel(StatusConnectingText, 9f, false, Color.FromArgb(225, 235, 250));
        _tab = new Panel { BackColor = TabBlue, Height = StripHeight, Location = new System.Drawing.Point(0, 0) };
        // 标签条左侧应用图标：与 exe/任务栏同一套 ico 帧（取 16px 那一帧）。
        // 原来是 Segoe MDL2 的显示器字形（\uE7F8），跟任务栏图标对不上。
        var iconLabel = MakeStripLabel(string.Empty, 9f, false, Color.White);
        iconLabel.AutoSize = false; // AutoSize 会按空文本把宽度算成 0，图标被裁没
        iconLabel.Size = new System.Drawing.Size(16, 16);
        iconLabel.Image = AppIcon.Small(16);
        iconLabel.ImageAlign = ContentAlignment.MiddleCenter;
        _tab.Controls.AddRange([iconLabel, _nameLabel, _statusLabel]);

        var btnMore = MakeCaptionButton("\uE712", "更多");
        btnMore.Tag = 5;
        btnMore.Click += (_, _) => ShowMoreMenu(btnMore);
        _btnPin = MakeCaptionButton("\uE718", "窗口置顶"); // Segoe MDL2 图钉
        _btnPin.Tag = 4;
        _btnPin.Click += (_, _) => TogglePin();
        var btnMin = MakeCaptionButton("\uE921", "最小化");
        btnMin.Tag = 3;
        btnMin.Click += (_, _) => WindowState = FormWindowState.Minimized;
        _btnMax = MakeCaptionButton("\uE922", "最大化");
        _btnMax.Tag = 2;
        _btnMax.Click += (_, _) => ToggleMaximize();
        _btnFullscreen = MakeCaptionButton("\uE740", "全屏");
        _btnFullscreen.Tag = 1;
        _btnFullscreen.Click += (_, _) => ToggleFullscreen();
        var btnClose = MakeCaptionButton("\uE8BB", "关闭并断开");
        btnClose.Tag = 0;
        btnClose.FlatAppearance.MouseOverBackColor = CloseHover;
        btnClose.MouseEnter += (_, _) => btnClose.ForeColor = Color.White;
        btnClose.MouseLeave += (_, _) => btnClose.ForeColor = BtnGlyph;
        btnClose.Click += (_, _) => DisconnectAndClose();

        // 标签条不再用 Dock=Top（与 Fill 的 ActiveX 宿主 + 无边框 NCCALCSIZE 组合下，
        // 停靠位置会留出顶部白带）：改在 LayoutStrip 中显式 SetBounds(0,0,W,34)，保证永远贴顶。
        _strip = new Panel { Height = StripHeight, BackColor = StripBg };
        _strip.Controls.AddRange([_tab, btnMore, _btnPin, btnMin, _btnMax, _btnFullscreen, btnClose]);
        EnableStripDrag(_strip);
        EnableStripDrag(_tab);
        _nameLabel.MouseDown += StripDrag_MouseDown;
        _statusLabel.MouseDown += StripDrag_MouseDown;
        _strip.DoubleClick += (_, _) => ToggleMaximize();
        _tab.DoubleClick += (_, _) => ToggleMaximize();

        // 先加 RDP 控件（Fill）再加标签条（Top）：停靠布局按 z 序从后往前处理，
        // 标签条先占据顶部 34px，远程桌面填充其余区域，二者不重叠。
        InstallSession();
        Controls.Add(_strip);

        Shown += (_, _) =>
        {
            AppLog.Write("CONN_WINDOW_SHOWN", $"{_profile.Host}:{_profile.Port}");
            // 「全屏连接」：先铺满所在显示器再发起连接，LayoutStrip/Apply 直接按全屏尺寸请求分辨率，
            // 不会先连一个窗口尺寸再改（省掉一次多余的分辨率协商）。
            if (_profile.FullScreenOnConnect && !_fullscreen) ToggleFullscreen(userInitiated: false);
            LayoutStrip();
            StartConnect();
            if (LayoutDbg)
            {
                // 布局诊断（仅环境变量 MGREMOTE_CONN_DEBUG 开启时）：延迟采样真实坐标，
                // 对比 DWM 可见外框，定位「标签条上方白边」究竟属于 NC 区还是客户区。
                LogLayoutProbe("t0");
                var t = new System.Windows.Forms.Timer { Interval = 3000 };
                t.Tick += (_, _) => { t.Stop(); LogLayoutProbe("t3s"); };
                t.Start();
            }
        };
        // 尺寸变化去抖：拖边/最大化/全屏都会连续触发 Resize，只在停手后跟随一次（见 RequestRefit）。
        // 定时器按需创建（QueueRefit），不在这里预建。

        FormClosing += (_, _) =>
        {
            // 全屏（overlay 激活）时直接关窗会留下一个 TOPMOST 整屏覆盖层冻在屏幕上，
            // 必须先退出 overlay（幂等：非全屏时 _fsOverlayHwnd==Zero 直接返回）。
            if (_fullscreen) ExitOverlayFullscreen();
            // 先记住窗口尺寸/位置（用户要求：下次连接回到上次状态），再做断开。
            var geo = CaptureGeometry();
            LastGeometry = geo;
            AppLog.Write("CONN_GEOMETRY_CAPTURED",
                $"{ConnectionId} {geo.Width}x{geo.Height}@{geo.X},{geo.Y} max={geo.Maximized}");
            UnhookEdges();
            _uiTimer.Dispose();
            _reconnectTimer.Stop();
            _refitDebounce?.Dispose();
            _refitDebounce = null;
            _refitPending = false;
            StopDynResCheck();
            _scaleCheck?.Stop(); // 缩放协商没跑完就关窗：别再在已销毁的控件上做像素探测
            // 关闭远程窗口即断开连接
            if (!_userRequestedDisconnect) _session.Disconnect();
            _session.Dispose(); // 停止代理桥（S5，幂等）
        };
        Resize += (_, _) =>
        {
            if (WindowState is FormWindowState.Normal or FormWindowState.Maximized) _lastState = WindowState;
            // 最小化时 Windows 报的是退化客户区（12-01 实测 237x5），不是用户意图的尺寸。以前这里照单全收：
            // LayoutStrip 把 RDP ActiveX 缩成 237x5，RequestRefit 又真的向服务器发了
            // UpdateSessionDisplaySettings(237,5)（日志 CONN_REFIT 1130x686 -> 237x5，紧随 RDP_DYNRES_FAIL E_FAIL）。
            // 表面上被拆掉，恢复时改回原尺寸、服务器第一帧还没到 —— 画布黑一下再恢复，
            // 就是用户报的「最小化后点任务栏回来闪一下」。最小化期间什么都不做，恢复时 Resize 会带真实尺寸再来一次，
            // 那时 target 与 _connectedSize 相等，不会触发任何 refit。
            if (WindowState == FormWindowState.Minimized) return;
            _btnMax.Text = WindowState == FormWindowState.Maximized ? "\uE923" : "\uE922";
            if (_fullscreen) return; // 真全屏时窗口是 1x1 残影：几何归 overlay 管，Resize 不参与（守卫各自内部已有，这里是显式短路）
            LayoutStrip(); // 先重算 RDP 控件区域，让客户端立刻按新区域绘制（消除「多出一条远程桌面边」）
            RequestRefit(); // 区域变了就请会话跟随新尺寸（不断开连接，见 RequestRefit）
        };

        _reconnectTimer = new System.Windows.Forms.Timer { Interval = 1200 }; // 等旧会话断开完成后再发起新会话
        _reconnectTimer.Tick += (_, _) =>
        {
            _reconnectTimer.Stop();
            RestartSessionAndConnect();
        };

        // 全屏时标签条悬停显隐：光标在顶边 3px 内显示，离开 0.6 秒后隐藏。
        // 同样不能用 WinForms.Timer：全屏时连接窗 1x1，WM_TIMER 被节流到 60~90s，hover 条几秒不响应。
        _uiTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    UpdateFullscreenStrip();
                    RehookEdgesIfChanged(); // 会话重建/全屏切换后 mstscax 会重造子窗：钩子跟着重挂
                    HealStuckRefit();       // 去抖定时器万一没响（线程池饥饿/定时器被回收），这里兜底
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }, null, 200, 200);
    }

    /// <summary>
    /// 兜底自愈：refit 排了太久还没执行就直接做（200ms 定时器在跑，最多迟到 200ms）。
    /// 见 _refitDebounce 字段注释里 17.7 秒不 Tick 的实测。
    /// </summary>
    private void HealStuckRefit()
    {
        if (!_refitPending) return;
        if (Environment.TickCount64 - _refitRequestedAt < RefitDebounceMs + 1500) return;
        _refitPending = false;
        _refitDebounce?.Dispose();
        _refitDebounce = null;
        AppLog.Write("CONN_REFIT_TICK", $"self-heal after {Environment.TickCount64 - _refitRequestedAt}ms");
        RefitNow();
    }

    /// <summary>
    /// 窗口样式：没有可见标题栏，也**不带 WS_THICKFRAME**。
    /// 只要带了 WS_THICKFRAME，系统就为窗口保留一圈真正的非客户区（144DPI 约 10px/边）：
    /// 客户区上沿比窗口可见上沿低 10px，系统按浅色主题把这一条填成白色 —— 就是用户报的
    /// 「标签条上方 10~11px 白带 / 最大化时一条浅色带」；随后用 DwmExtendFrameIntoClientArea
    /// 把这圈 NC 蒙进客户区，DWM 又在内侧压 1~2px 描边，失焦/悬停/点击还各换一张脸。
    /// WinForms 自己按 AdjustWindowRect 记账，WM_NCCALCSIZE 返回 0 也消不掉它。
    /// 所以只留 WS_SYSMENU|WS_MINIMIZEBOX|WS_MAXIMIZEBOX：客户区 == 窗口矩形，
    /// 左/右/下三条边由本类自绘接管（EdgeHitTest + RunEdgeResizeLoop），移动由标签条 HTCAPTION 提供。
    /// </summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_SYSMENU(0x00080000)|WS_MINIMIZEBOX(0x00020000)|WS_MAXIMIZEBOX(0x00010000)：绝不加 WS_THICKFRAME
            cp.Style |= 0x000B0000;
            return cp;
        }
    }

    /// <summary>
    /// 窗口消息：
    /// - WM_NCCALCSIZE：客户区 == 窗口矩形（普通态一个像素都不缩，顶边就是窗口上沿）；最大化 = 显示器工作区。
    /// - WM_GETMINMAXINFO：最小 360x240；最大 = 显示器工作区（画面尺寸不固定，上限恒为工作区）。
    /// - WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE：系统的尺寸循环期间不做分辨率跟随，循环结束补一次。
    /// - WM_SETCURSOR / WM_NCHITTEST / WM_NCLBUTTONDOWN / WM_LBUTTONDOWN：自绘左/右/下三条边的拖动。
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        const int WM_NCCALCSIZE = 0x0083;
        const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        const int WM_NCHITTEST = 0x0084, WM_NCLBUTTONDOWN = 0x00A1, WM_LBUTTONDOWN = 0x0201, HTCLIENT = 1;
        if (m.Msg == WM_ENTERSIZEMOVE)
        {
            _systemSizing = true;
            if (LayoutDbg) AppLog.Write("CONN_SIZE_MOVE", $"{ConnectionId} enter bounds={Bounds}");
        }
        else if (m.Msg == WM_EXITSIZEMOVE)
        {
            // 用户拖成什么样，「初始客户区」就是什么样：全屏还原/DPI 变化都以它为基准。
            _initialClient = RealClientSize();
            _clientOrigin = PointToScreen(System.Drawing.Point.Empty);
            _systemSizing = false;
            if (LayoutDbg) AppLog.Write("CONN_SIZE_MOVE", $"{ConnectionId} exit bounds={Bounds} client={RealClientSize()}");
            LayoutStrip(); // 客户区按最终尺寸重排
            RequestRefit(); // 拖边结束：按最终尺寸安排一次分辨率跟随
            QueueStripRepaint("exitsizemove");
        }
        else if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            var p = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(m.LParam);
            if (WindowState == FormWindowState.Maximized)
            {
                // 最大化：客户区正好等于所在显示器工作区（任务栏不被盖住，画面不多不少一条）。
                var mi = MonitorInfoFor(Handle);
                var pr = p.rgrc0;
                pr.left = Math.Max(pr.left, mi.rcWork.left);
                pr.top = Math.Max(pr.top, mi.rcWork.top);
                pr.right = Math.Min(pr.right, mi.rcWork.right);
                pr.bottom = Math.Min(pr.bottom, mi.rcWork.bottom);
                p.rgrc0 = pr;
            }
            // 普通态：一个像素都不缩 —— 没有 WS_THICKFRAME，客户区本来就等于窗口矩形，
            // 再缩就凭空多出一条窗体底色的边（那条白带就是这么来的）。
            Marshal.StructureToPtr(p, m.LParam, false);
            m.Result = IntPtr.Zero;
            return;
        }
        else if (m.Msg == WM_GETMINMAXINFO)
        {
            var mm = Marshal.PtrToStructure<MINMAXINFO>(m.LParam);
            var mi = MonitorInfoFor(Handle);
            if (_fullscreen)
            {
                // 全屏必须整个显示器（含任务栏）：系统默认按工作区夹就露任务栏。
                var scrB = Screen.FromHandle(Handle).Bounds;
                mm.ptMaxTrackSize = new POINT { x = scrB.Width, y = scrB.Height };
                mm.ptMaxSize = new POINT { x = scrB.Width, y = scrB.Height };
                mm.ptMaxPosition = new POINT { x = scrB.Left, y = scrB.Top };
                Marshal.StructureToPtr(mm, m.LParam, false);
                if (LayoutDbg && m.WParam == IntPtr.Zero)
                    AppLog.Write("CONN_MINMAX", $"fullscreen max={scrB.Width}x{scrB.Height}@{scrB.Left},{scrB.Top}");
                return;
            }
            int workW = mi.rcWork.right - mi.rcWork.left, workH = mi.rcWork.bottom - mi.rcWork.top;
            // 客户区 == 窗口矩形：上下限直接就是工作区，不再换算边框厚度
            mm.ptMinTrackSize = new POINT { x = MinWindowW, y = MinWindowH };
            mm.ptMaxTrackSize = new POINT { x = workW, y = workH };
            mm.ptMaxSize = new POINT { x = workW, y = workH };
            mm.ptMaxPosition = new POINT { x = mi.rcWork.left, y = mi.rcWork.top };
            if (LayoutDbg && m.WParam == IntPtr.Zero)
                AppLog.Write("CONN_MINMAX", $"min={mm.ptMinTrackSize.x}x{mm.ptMinTrackSize.y} maxTrack={mm.ptMaxTrackSize.x}x{mm.ptMaxTrackSize.y} work={workW}x{workH}");
            Marshal.StructureToPtr(mm, m.LParam, false);
            return; // 不再走 base，免得 WinForms 把上下限覆盖掉
        }
        else if (m.Msg == WM_NCACTIVATE)
        {
            // 激活态切换：绝不让 DefWindowProc 去画非客户区（我们这个窗口没有非客户区，
            // 它画的任何东西都会压在标签条上），自己排一次重画就够了。
            QueueStripRepaint((long)m.WParam == 0 ? "deactivate" : "activate");
            m.Result = (IntPtr)1;
            return;
        }
        else if (m.Msg == WM_ACTIVATEAPP || m.Msg == WM_WINDOWPOSCHANGED)
        {
            // WM_ACTIVATEAPP：Alt+Tab / 点任务栏回来；WM_WINDOWPOSCHANGED：拖动/移动后合成面会留旧内容
            QueueStripRepaint(m.Msg == WM_ACTIVATEAPP ? "activateapp" : "windowpos");
        }
        else if (m.Msg == WM_SETCURSOR)
        {
            int hc = (short)((long)m.LParam.ToInt64() & 0xFFFF);
            if (_resizeHit != 0) { Cursor.Current = CursorForHit(_resizeHit); m.Result = (IntPtr)1; return; }
            if (hc is HTLEFT or HTRIGHT or HTBOTTOM or HTBOTTOMLEFT or HTBOTTOMRIGHT)
            {
                Cursor.Current = CursorForHit(hc);
                m.Result = (IntPtr)1;
                return;
            }
            if (hc == HTCLIENT)
            {
                var band = EdgeHitTest(Cursor.Position);
                if (band is not null)
                {
                    Cursor.Current = CursorForHit((int)band.Value);
                    m.Result = (IntPtr)1;
                    return;
                }
            }
        }
        else if (m.Msg is WM_NCLBUTTONDOWN or WM_LBUTTONDOWN)
        {
            int code = m.Msg == WM_NCLBUTTONDOWN
                ? (int)m.WParam.ToInt64()
                : (int)(EdgeHitTest(PointToScreen(ScreenPointFromLParam(m.LParam)))?.ToInt32() ?? 0);
            if (code is HTLEFT or HTRIGHT or HTBOTTOM or HTBOTTOMLEFT or HTBOTTOMRIGHT)
            {
                if (LayoutDbg) AppLog.Write("CONN_EDGE_DOWN", $"{ConnectionId} msg=0x{m.Msg:x} code={code}");
                _ = ReleaseCapture();
                RunEdgeResizeLoop(code);
                m.Result = IntPtr.Zero;
                return;
            }
        }
        else if (m.Msg == WM_NCHITTEST)
        {
            var hit = EdgeHitTest(ScreenPointFromLParam(m.LParam));
            if (hit is not null) { m.Result = hit.Value; return; }
        }
        base.WndProc(ref m);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0, rgrc1, rgrc2;
        public IntPtr lppos;
    }

    private const int HTLEFT = 10, HTRIGHT = 11, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MinWindowW = 360, MinWindowH = 240; // 允许的最小窗口尺寸（沿用 S7 前的取值）
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int WM_WINDOWPOSCHANGED = 0x0047;

    // 激活/位置变化后必须自己补一次重画（见 ForceStripRepaint）：
    // 实测外部探针对同一窗口拍像素 —— 聚焦态顶行是标签蓝 (47,129,247)，点一下桌面（失焦）就变成
    // 一条灰渐变 (191,205,219) 且上面写着窗口 Text；此时 RDW_INVALIDATE|RDW_ALLCHILDREN|RDW_UPDATENOW
    // 一次就恢复成纯蓝。也就是说画面没错、布局没错、Z 序没错（命中测试落到我们自己的 _strip/_nameLabel），
    // 只是激活态切换 / 窗口移动之后没人重画那一块，合成面留着旧内容。
    private const int WM_NCACTIVATE = 0x0086, WM_ACTIVATEAPP = 0x001C;
    private const uint RDW_INVALIDATE = 0x0001, RDW_ALLCHILDREN = 0x0100, RDW_UPDATENOW = 0x0080;

    /// <summary>系统尺寸循环（拖边 / 最大化动画）进行中：期间不做分辨率跟随，WM_EXITSIZEMOVE 后补一次。</summary>
    private bool _systemSizing;


    /// <summary>lParam → 屏幕坐标（两个 16 位有符号短数，必须按 short 解释）。</summary>
    private static System.Drawing.Point ScreenPointFromLParam(IntPtr lParam)
    {
        int v = (int)lParam.ToInt64();
        return new System.Drawing.Point((short)(ushort)(v & 0xFFFF), (short)(ushort)((v >> 16) & 0xFFFF));
    }

    // ===== 自绘边缘调整大小（没有 WS_THICKFRAME，左/右/下三条边由这里接管）=====
    // 为什么不用系统边框：带上 WS_THICKFRAME 就为窗口保留一圈真正的非客户区（144DPI 约 10px/边），
    // 客户区上沿比窗口可见上沿低 10px，系统按浅色主题填成白色 —— 用户报的「标题栏上方一条白带」；
    // 再用 DwmExtendFrameIntoClientArea 去蒙它，DWM 又在内侧压 1~2px 描边，失焦/悬停/点击各换一张脸。
    // 所以干脆不要 NC：客户区 == 窗口矩形（见 CreateParams / WM_NCCALCSIZE），拖边自己实现。

    private readonly List<EdgeResizeHook> _edgeHooks = new();
    private readonly HashSet<IntPtr> _edgeHandles = new();
    private const int WM_QUIT = 0x0018, WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202, WM_SETCURSOR = 0x0020, VK_LBUTTON = 0x01;
    private int _resizeHit; // 0 = 没有正在进行的自绘尺寸循环

    /// <summary>可拖抓取带的厚度：144DPI 下 15px，96DPI 下 10px，最小 8px。</summary>
    private int EdgeBandPx() => Math.Max(8, (int)(10 * DeviceDpi / 96.0));

    /// <summary>屏幕点 → 命中码（HTLEFT 等）；不在可拖状态或落在标签条上时返回 null。</summary>
    private IntPtr? EdgeHitTest(System.Drawing.Point screenPt)
    {
        if (WindowState != FormWindowState.Normal || _fullscreen) return null;
        int e = EdgeBandPx();
        var p = PointToClient(screenPt);
        if (_strip.Visible && p.Y < _strip.Height) return null; // 标签条优先：那里要能拖动窗口/点按钮
        bool left = p.X < e;
        bool right = p.X > ClientSize.Width - e;
        bool bottom = p.Y > ClientSize.Height - e;
        if (left && bottom) return (IntPtr)HTBOTTOMLEFT;
        if (right && bottom) return (IntPtr)HTBOTTOMRIGHT;
        if (left) return (IntPtr)HTLEFT;
        if (right) return (IntPtr)HTRIGHT;
        if (bottom) return (IntPtr)HTBOTTOM;
        return null;
    }

    private static void CollectWindowTree(IntPtr hwnd, List<IntPtr> into, int depth)
    {
        if (hwnd == IntPtr.Zero || depth > 8 || into.Count > 200) return;
        into.Add(hwnd);
        for (var child = GetWindow(hwnd, GW_CHILD); child != IntPtr.Zero; child = GetWindow(child, GW_HWNDNEXT))
            CollectWindowTree(child, into, depth + 1);
    }

    /// <summary>给窗口树里每个句柄挂一份命中钩子（ActiveX 内部子窗会吞命中，必须逐个挂）。</summary>
    private void HookEdges(IntPtr host)
    {
        if (host == IntPtr.Zero) return;
        var tree = new List<IntPtr>();
        CollectWindowTree(host, tree, 0);
        foreach (var h in tree)
        {
            if (h == IntPtr.Zero || _edgeHandles.Contains(h)) continue;
            var hook = new EdgeResizeHook(this);
            hook.AssignHandle(h);
            _edgeHooks.Add(hook);
            _edgeHandles.Add(h);
        }
    }

    private void UnhookEdges()
    {
        foreach (var hook in _edgeHooks)
        {
            try { hook.ReleaseHandle(); } catch { /* 句柄先一步销毁：忽略 */ }
        }
        _edgeHooks.Clear();
        _edgeHandles.Clear();
    }

    /// <summary>会话重建 / 全屏切换会让 mstscax 重造子窗口：句柄集合变了就整棵重挂。</summary>
    private void RehookEdgesIfChanged()
    {
        var host = _session?.Control;
        if (host is null || !host.IsHandleCreated || IsDisposed || !IsHandleCreated) return;
        var tree = new List<IntPtr>();
        CollectWindowTree(host.Handle, tree, 0);
        if (tree.Count == _edgeHandles.Count && tree.TrueForAll(h => _edgeHandles.Contains(h))) return;
        UnhookEdges();
        HookEdges(host.Handle);
        if (LayoutDbg) AppLog.Write("CONN_EDGE_REHOOK", $"{ConnectionId} count={_edgeHandles.Count}");
    }

    /// <summary>
    /// 自绘尺寸循环：SetCapture 拿不到 mstscax 子窗口的鼠标消息（round72/74 实测 moves=0），
    /// 所以按 16ms 轮询光标位置 + 左键状态推进，期间把消息泵排空以免界面冻结。
    /// </summary>
    private void RunEdgeResizeLoop(int hit)
    {
        if (_resizeHit != 0) return;
        _resizeHit = hit;
        var start = Bounds;
        var startCursor = Cursor.Position;
        var last = startCursor;
        long begin = Environment.TickCount64;
        int moves = 0, applied = 0;
        bool finished = false;
        _ = SetCapture(Handle);
        // 自绘尺寸循环不是系统的模态尺寸循环：_systemSizing 要自己置位，否则 Resize 每次都会去排队 refit，
        // 去抖被反复重置（11-29 实测 10 次 Stop/Start），画面就只在彻底停手后才跟上；同时会把
        // _scaleRefitDuringCheck 误置成「校验期间重排过」。置位后由本循环自己按节拍跟随（见下方 live refit）。
        _systemSizing = true;
        CancelRefit();
        long lastLive = Environment.TickCount64;
        var lastLiveAsked = _connectedSize;
        if (LayoutDbg) AppLog.Write("CONN_SIZE_LOOP", $"{ConnectionId} hit={hit} start={start} cursor={startCursor}");
        try
        {
            while (!IsDisposed && !finished)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    if (msg.message is WM_QUIT)
                    {
                        finished = true;
                        PostQuitMessage(0); // 交还外层消息循环
                        break;
                    }
                    if (msg.message == WM_LBUTTONUP) { finished = true; continue; }
                    if (msg.message == WM_MOUSEMOVE) { moves++; continue; }
                    _ = TranslateMessage(ref msg);
                    _ = DispatchMessage(ref msg);
                }
                var now = Cursor.Position;
                if (finished || now != last)
                {
                    last = now;
                    applied++;
                    ApplyEdgeResize(hit, start, startCursor, now);
                }
                if (finished) break;
                Cursor.Current = CursorForHit(hit); // 拖动中持续保持尺寸光标（子窗会把它改回箭头）
                long nowMs = Environment.TickCount64;
                if (nowMs - lastLive >= 400)
                {
                    // 拖动中也让画面跟上：只在「相较上次请求变化够大」时发，避免每帧都向服务器要分辨率。
                    lastLive = nowMs;
                    var want = TargetSize();
                    if (!want.IsEmpty
                        && _dynresCheck == null          // 上一次请求还在等画面：别把它打断，收尾时统一再跟一次
                        && Math.Max(Math.Abs(want.Width - lastLiveAsked.Width), Math.Abs(want.Height - lastLiveAsked.Height)) >= 24
                        && !SameSize(want, _connectedSize, 8))
                    {
                        lastLiveAsked = want;
                        RefitNow(true);
                    }
                }
                long elapsed = Environment.TickCount64 - begin;
                if (elapsed > 30_000) break;                        // 兜底：卡住 30 秒强制退出
                if (elapsed > 120 && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0) break;
                System.Threading.Thread.Sleep(16);
            }
        }
        finally
        {
            _ = ReleaseCapture();
            _resizeHit = 0;
            _systemSizing = false;
            if (LayoutDbg)
                AppLog.Write("CONN_SIZE_LOOP", $"{ConnectionId} end moves={moves} applied={applied} bounds={Bounds} dw={Bounds.Width - start.Width}");
            RequestRefit();
        }
    }

    /// <summary>按光标位移改窗口矩形：顶边不动（顶边就是标签条，不参与缩放）。</summary>
    private void ApplyEdgeResize(int hit, System.Drawing.Rectangle start, System.Drawing.Point startCursor, System.Drawing.Point now)
    {
        int dx = now.X - startCursor.X, dy = now.Y - startCursor.Y;
        int l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
        const int minW = MinWindowW, minH = MinWindowH;
        if (hit is HTLEFT or HTBOTTOMLEFT) l = Math.Min(l + dx, r - minW);
        if (hit is HTRIGHT or HTBOTTOMRIGHT) r = Math.Max(r + dx, l + minW);
        if (hit is HTBOTTOM or HTBOTTOMLEFT or HTBOTTOMRIGHT) b = Math.Max(b + dy, t + minH);
        Bounds = System.Drawing.Rectangle.FromLTRB(l, t, r, b);
    }

    private static System.Windows.Forms.Cursor CursorForHit(int hit) => hit switch
    {
        HTLEFT or HTRIGHT => System.Windows.Forms.Cursors.SizeWE,
        HTBOTTOM => System.Windows.Forms.Cursors.SizeNS,
        HTBOTTOMLEFT => System.Windows.Forms.Cursors.SizeNESW,
        HTBOTTOMRIGHT => System.Windows.Forms.Cursors.SizeNWSE,
        _ => System.Windows.Forms.Cursors.Arrow,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }



    private static MONITORINFO MonitorInfoFor(IntPtr hwnd)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hwnd != IntPtr.Zero && GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */), ref mi))
            return mi;
        var b = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
        mi.rcMonitor = new RECT { left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom };
        mi.rcWork = mi.rcMonitor;
        return mi;
    }



    /// <summary>
    /// 真实客户区尺寸（OS 口径）。客户区由本类的 WM_NCCALCSIZE 改写，而 FormBorderStyle 仍是 None，
    /// WinForms 的 ClientSize 按「客户区 == 窗口矩形」记账，会多算一圈边框 → 布局必须取这里的值。
    /// </summary>
    private System.Drawing.Size RealClientSize()
    {
        if (IsDisposed || !IsHandleCreated) return ClientSize;
        if (!GetClientRect(Handle, out var r)) return ClientSize;
        return new System.Drawing.Size(Math.Max(1, r.right - r.left), Math.Max(1, r.bottom - r.top));
    }



    /// <summary>
    /// 按「客户区左上角 + 客户区尺寸」摆放窗口：没有 WS_THICKFRAME，客户区就等于窗口矩形，
    /// 直接照搬即可，不再做边框加减、也不再三轮收敛（那是给带 NC 的旧方案擦屁股用的）。
    /// </summary>
    private void ApplyWindowFromClient(System.Drawing.Point clientTopLeft, int clientW, int clientH)
    {
        _initialClient = new System.Drawing.Size(clientW, clientH);
        _clientOrigin = clientTopLeft;
        StartPosition = FormStartPosition.Manual;
        Bounds = new System.Drawing.Rectangle(clientTopLeft, new System.Drawing.Size(clientW, clientH));
    }







    private const int GWL_STYLE = -16;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_SYSMENU = 0x00080000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private int _preFullscreenStyle;

    // ===== 真全屏：纯 Win32 顶层覆盖层（不继承 WinForms 的边框/圆角/DWM 体系）=====
    private static IntPtr _fsOverlayClass;
    private IntPtr _fsOverlayHwnd;
    private IntPtr _fsOverlayPrevParent;
    private System.Drawing.Rectangle _fsOverlayPrevBounds;
    private IntPtr _fsCaptionHwnd;
    private IntPtr _fsOverlayPrevStripParent;
    private System.Drawing.Rectangle _fsOverlayPrevStripBounds;
    private System.Drawing.Rectangle _fsOverlayScreen;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate _fsOverlayWndProc = FsOverlayWndProc;

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore;
        public bool fIncUpdate;
        public byte[] rgbReserved;
    }

    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground, lpszMenuName, lpszClassName, hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, IntPtr className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);
    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT ps);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string moduleName);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static IntPtr FsOverlayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x0085 /*WM_NCPAINT*/) return IntPtr.Zero;
        if (msg == 0x0001 || msg == 0x000F) // WM_CREATE/WM_PAINT：标题条子窗自绘浅灰底
        {
            var ps = new PAINTSTRUCT();
            var hdc = BeginPaint(hWnd, ref ps);
            var rc = new RECT();
            GetClientRect(hWnd, out rc);
            using (var g = System.Drawing.Graphics.FromHdc(hdc))
                g.FillRectangle(new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(247, 248, 250)), 0, 0, rc.right - rc.left, rc.bottom - rc.top);
            EndPaint(hWnd, ref ps);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private bool EnterOverlayFullscreen(System.Drawing.Rectangle scr)
    {
        var rdp = _session?.Control;
        if (rdp is null || !rdp.IsHandleCreated) return false;
        _fsOverlayScreen = scr;
        try
        {
            if (_fsOverlayClass == IntPtr.Zero)
            {
                var name = Marshal.StringToHGlobalUni("MGRemoteFsOverlay");
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = _fsOverlayWndProc,
                    hInstance = GetModuleHandle(null),
                    lpszClassName = name
                };
                ushort atom = RegisterClassExW(ref wc);
                _fsOverlayClass = atom == 0 ? new IntPtr(-1) : new IntPtr(atom);
                if (_fsOverlayClass == new IntPtr(-1)) return false;
            }
            _fsOverlayHwnd = CreateWindowExW(0, _fsOverlayClass, "MGRemote Fullscreen",
                0x80000000u | 0x10000000u, scr.Left, scr.Top, scr.Width, scr.Height,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (_fsOverlayHwnd == IntPtr.Zero) return false;
            // HWND_TOPMOST(-1) + SWP_SHOWWINDOW|FRAMECHANGED：整屏覆盖层压过所有本地窗口（含主窗/任务栏）。
            _ = SetWindowPos(_fsOverlayHwnd, new IntPtr(-1), scr.Left, scr.Top, scr.Width, scr.Height,
                0x0040u | 0x0020u);
            var host = rdp.Parent;
            _fsOverlayPrevParent = host is null ? IntPtr.Zero : host.Handle;
            // 关键：先记下原父窗口里的 RDP 控件位置/尺寸，退出全屏时原样还回去，
            // 否则控件以 3840x2160 挂回小窗口，会顶掉标签条并让画面严重错位。
            _fsOverlayPrevBounds = rdp.Bounds;
            SetParent(rdp.Handle, _fsOverlayHwnd);
            rdp.Bounds = new System.Drawing.Rectangle(0, 0, scr.Width, scr.Height);
            _ = SetWindowPos(rdp.Handle, IntPtr.Zero, 0, 0, scr.Width, scr.Height, 0x0040u);
            // 标签条也要一起搬到覆盖层：连接窗被移出屏幕后，留在它上面的标签条（含顶边悬停显隐）
            // 就完全看不见了（10:27 用户反馈「全屏是可以了但没有上面的连接标题栏」）。
            // 标签条放覆盖层顶部 34px、z 序压在 RDP 上；进入全屏默认隐藏，光标到顶边时再显示。
            var strip = _strip;
            if (strip is not null && strip.IsHandleCreated)
            {
                _fsOverlayPrevStripParent = strip.Parent is null ? IntPtr.Zero : strip.Parent.Handle;
                _fsOverlayPrevStripBounds = strip.Bounds;
                var caption = CreateWindowExW(0, _fsOverlayClass, "MGRemote Fullscreen Caption",
                    0x40000000u | 0x10000000u | 0x04000000u, scr.Left, scr.Top, scr.Width, StripHeight,
                    _fsOverlayHwnd, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
                if (caption != IntPtr.Zero)
                {
                    _fsCaptionHwnd = caption;
                    _ = SetWindowPos(caption, new IntPtr(0), 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
                    SetParent(strip.Handle, caption);
                    strip.Bounds = new System.Drawing.Rectangle(0, 0, scr.Width, StripHeight);
                    strip.Visible = false;
                    strip.BringToFront();
                    ShowWindow(caption, 5);
                }
            }
            ShowWindow(_fsOverlayHwnd, 5);
            SetForegroundWindow(_fsOverlayHwnd);
            // 把标题条子窗压在 RDP 之后（初始隐藏）；光标到顶边时再提到最前。
            if (_fsCaptionHwnd != IntPtr.Zero)
            {
                if (rdp is not null && rdp.IsHandleCreated)
                    SetWindowPos(_fsCaptionHwnd, rdp.Handle, 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
                ShowWindow(_fsCaptionHwnd, 0);
            }
                return true;
        }
        catch (Exception ex) { AppLog.Write("CONN_FS_OVERLAY_FAIL", "enter " + ex.Message); return false; }
    }

    private void ExitOverlayFullscreen()
    {
        if (_fsOverlayHwnd == IntPtr.Zero) return;
        try
        {
            var rdp = _session?.Control;
            if (rdp is not null && rdp.IsHandleCreated)
            {
                SetParent(rdp.Handle, _fsOverlayPrevParent);
                rdp.Bounds = _fsOverlayPrevBounds;
                _ = SetWindowPos(rdp.Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0004u);
                AppLog.Write("CONN_FS_OVERLAY", "exit rdp=" + rdp.Handle.ToInt64() + " back=" + _fsOverlayPrevParent.ToInt64());
            }
            var strip = _strip;
            if (_fsCaptionHwnd != IntPtr.Zero)
            {
                DestroyWindow(_fsCaptionHwnd);
                _fsCaptionHwnd = IntPtr.Zero;
            }
            if (strip is not null && strip.IsHandleCreated && _fsOverlayPrevStripParent != IntPtr.Zero)
            {
                SetParent(strip.Handle, _fsOverlayPrevStripParent);
                strip.Bounds = _fsOverlayPrevStripBounds;
                _fsOverlayPrevStripParent = IntPtr.Zero;
            }
        }
        catch (Exception ex) { AppLog.Write("CONN_FS_OVERLAY_FAIL", "exit " + ex.Message); }
        finally
        {
            DestroyWindow(_fsOverlayHwnd);
            _fsOverlayHwnd = IntPtr.Zero;
            _fsOverlayPrevParent = IntPtr.Zero;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>真全屏切成 WS_POPUP（无 NC、无 DWM 不可见边框，客户区=整个窗口矩形）；退出恢复可拖边框。</summary>
    private void SetFullscreenFrameStyle(bool on)
    {
        if (IsDisposed || !IsHandleCreated) return;
        int style = GetWindowLong(Handle, GWL_STYLE);
        int next;
        if (on)
        {
            _preFullscreenStyle = style;
            // 去掉系统菜单/最大化最小化按钮，加 WS_POPUP：这类窗口 DWM 不画不可见 resize 边框。
            next = (style & ~(WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX)) | WS_POPUP;
        }
        else
        {
            // 回到窗口态：只要可见/可最小化/可最大化，绝不再加 WS_THICKFRAME（见 CreateParams）。
            next = (style & ~WS_POPUP) | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
            if (_preFullscreenStyle != 0) next = _preFullscreenStyle; // 精确还原进入前的样式
        }
        if (next != style) SetWindowLong(Handle, GWL_STYLE, next);
        AppLog.Write("CONN_FS_STYLE", $"{ConnectionId} on={on} style={next:X} popup={(next & WS_POPUP) != 0}");
    }

    private void RefreshFrame()
    {
        if (IsDisposed || !IsHandleCreated) return;
        _ = SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
    }



    /// <summary>全屏时窗口必须盖住本地任务栏。TopMost 不能被用户「置顶」状态意外改写：
    /// 全屏时强制开，退出时恢复用户原来的置顶选择。</summary>
    private void UpdateFullscreenTopMost()
    {
        if (IsDisposed) return;
        // 全屏时连接窗本体不能 TopMost：覆盖层自己就是 HWND_TOPMOST 且铺满整屏，
        // 连接窗再置顶会让它的 1x1 残影压在画面上；非全屏才按用户「置顶」按钮置顶。
        TopMost = !_fullscreen && _pinned;
        // TopMost 一改，系统会重排整棵子窗口的 z 序，标签条就又可能落到 RDP 合成面之下。
        RaiseAndRepaintStrip(_fullscreen ? "topmost_fs" : "topmost_win");
    }



    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // 句柄建好后 DPI 才准：客户区 == 窗口矩形，按初始客户区把窗口摆到位
        if (_initialClient is { } c) ApplyWindowFromClient(_clientOrigin, c.Width, c.Height);
    }

    /// <summary>Show 之后 WinForms 会按它自己的边框口径再把窗口矩形放大一遍（03:08 实测：OnHandleCreated
    /// 里已经校正过，Shown 之后客户区仍是 1922x1116），所以首帧之前在这里再收敛一次。</summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_initialClient is { } c && !_fullscreen) ApplyWindowFromClient(_clientOrigin, c.Width, c.Height);
    }

    protected override void OnDpiChanged(System.Windows.Forms.DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        RefreshFrame();
        if (_initialClient is { } c) ApplyWindowFromClient(_clientOrigin, c.Width, c.Height);
        if (LayoutDbg) AppLog.Write("CONN_DPI_CHANGED", $"{ConnectionId} newDpi={DeviceDpi} win={Size} client={RealClientSize()} edge={EdgeBandPx()}");
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);


    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);





    /// <summary>
    /// 初始尺寸/位置（S7-O 之后只有自适应一条路）：优先还原上次保存的窗口状态（含最大化），
    /// 否则按默认尺寸在主屏居中。仍要校验位置在某个已连接显示器内（拔掉副屏后不能把窗口开到
    /// 看不见的地方）。保存的是窗口矩形（OS 口径，含那一圈可拖的非客户区边框，见 CaptureGeometry），
    /// 句柄建好后再按真实边框换算成客户区尺寸。旧的自定义分辨率路径（客户区 = 远端分辨率 + 标签条、
    /// 忽略保存的宽高）已随 S7-O 删除，旧卡片里的 width/height 只作为历史数据留着。
    /// </summary>
    private void ApplyInitialBounds()
    {
        var g = _profile.Window;
        if (g is { IsUsable: true } && OnSomeScreen(g))
        {
            Bounds = FitOnScreen(new System.Drawing.Rectangle(g.X, g.Y, g.Width, g.Height));
            if (g.Maximized) WindowState = FormWindowState.Maximized;
            AppLog.Write("CONN_GEOMETRY_RESTORE",
                $"{ConnectionId} {g.Width}x{g.Height}@{g.X},{g.Y} max={g.Maximized}");
            return;
        }
        ApplyWindowFromClient(StartLocationFor(0, new System.Drawing.Size(1100, 720)), 1100, 720);
        AppLog.Write("CONN_GEOMETRY_DEFAULT", $"{ConnectionId} saved={(g is null ? "none" : $"{g.Width}x{g.Height}@{g.X},{g.Y}")}");
    }

    /// <summary>
    /// 保存的几何是否还能用：判据是「窗口顶部那 34px 标签条有足够一段落在某个显示器里」——
    /// 抓住了标签条就能把窗口拖回来。早期写法要求「窗口左上角点必须在屏内」，用户把窗口往左
    /// 拖出去一点（实测 x=-180）整条几何就被判不可用、退回默认 1100x720，白丢了他刚拖出来的位置。
    /// </summary>
    private static bool OnSomeScreen(WindowGeometry g)
    {
        var strip = new System.Drawing.Rectangle(g.X, g.Y, g.Width, StripHeight);
        foreach (var s in System.Windows.Forms.Screen.AllScreens)
        {
            var i = System.Drawing.Rectangle.Intersect(s.Bounds, strip);
            if (i.Width >= 120 && i.Height >= StripHeight / 2) return true;
        }
        return false;
    }

    /// <summary>
    /// 把保存的矩形夹回显示器范围：换了更小的屏 / 拔了副屏之后，旧尺寸可能比当前桌面还大，
    /// 或者窗口底部沉到任务栏下面。只夹尺寸的越界，位置尽量保留用户原来的选择。
    /// </summary>
    private static System.Drawing.Rectangle FitOnScreen(System.Drawing.Rectangle r)
    {
        var strip = new System.Drawing.Rectangle(r.X, r.Y, r.Width, StripHeight);
        System.Windows.Forms.Screen? best = null;
        int bestArea = 0;
        foreach (var s in System.Windows.Forms.Screen.AllScreens)
        {
            var i = System.Drawing.Rectangle.Intersect(s.Bounds, strip);
            int area = Math.Max(0, i.Width) * Math.Max(0, i.Height);
            if (area > bestArea) { bestArea = area; best = s; }
        }
        if (best is null) return r;
        var wa = best.WorkingArea;
        r.Width = Math.Min(r.Width, wa.Width);
        r.Height = Math.Min(r.Height, wa.Height);
        // 标签条必须整条留在工作区里，否则用户抓不到窗口（左/右边可以出屏，那是常见用法）。
        r.Y = Math.Clamp(r.Y, wa.Top, Math.Max(wa.Top, wa.Bottom - StripHeight));
        // 高度按夹好的 Y 再收一次：原来能放下、现在屏幕矮了，底边会沉到任务栏后面。
        if (r.Bottom > wa.Bottom) r.Height = Math.Max(240, wa.Bottom - r.Y);
        if (r.Right < wa.Left + 120) r.X = wa.Left + 120 - r.Width;
        if (r.X > wa.Right - 120) r.X = wa.Right - 120;
        return r;
    }

    /// <summary>
    /// 关闭时捕获窗口状态（在 FormClosing 里调用，此时边界仍是用户最后看到的样子）。
    /// 最大化/最小化下取 RestoreBounds，保存的是「还原后」的正常边界 + 最大化标志；
    /// 全屏中关闭取进入全屏前的边界（全屏是临时状态，不该把下次连接直接开成无边框铺满）。
    /// </summary>
    private WindowGeometry CaptureGeometry()
    {
        var b = _fullscreen ? _preFullscreenBounds ?? RestoreBounds : RestoreBounds;
        // 普通态才用 OS 矩形（GetWindowRect 拿到的是用户拖出来的真实外框，RestoreBounds 有时会是
        // 0 或滞后一拍）。最大化态必须用 RestoreBounds：窗口已铺满工作区，GetWindowRect 给的是
        // 最大化矩形，存下去下次「还原」就成了一个和最大化一样大的普通窗口。
        if (!_fullscreen && WindowState != FormWindowState.Maximized && IsHandleCreated && GetWindowRect(Handle, out var osr))
            b = System.Drawing.Rectangle.FromLTRB(osr.left, osr.top, osr.right, osr.bottom); // 以 OS 矩形为准
        return new WindowGeometry
        {
            X = b.X,
            Y = b.Y,
            Width = b.Width,
            Height = b.Height,
            Maximized = !_fullscreen && WindowState == FormWindowState.Maximized
        };
    }

    /// <summary>多开时按索引错开初始位置（主线程计算，避免跨线程读屏幕）。</summary>
    public static System.Drawing.Point StartLocationFor(int index) =>
        StartLocationFor(index, new System.Drawing.Size(1100, 720));

    /// <summary>按目标尺寸在primary工作区内居中（多开按索引错开）；窗口比工作区还大时贴左上，
    /// 保证标签条（左上角）一定看得见。</summary>
    public static System.Drawing.Point StartLocationFor(int index, System.Drawing.Size size)
    {
        var b = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
        int w = size.Width, h = size.Height;
        int x = b.Left + Math.Max(0, (b.Width - w) / 2) + index * 32;
        int y = b.Top + Math.Max(0, (b.Height - h) / 2) + index * 32;
        x = Math.Min(x, Math.Max(b.Left, b.Right - w - 16));
        y = Math.Min(y, Math.Max(b.Top, b.Bottom - h - 16));
        return new System.Drawing.Point(x, y);
    }

    /// <summary>用户点击「关闭/断开」：断开 RDP 会话并关闭窗口（主界面经状态/关闭事件更新）。</summary>
    public void DisconnectAndClose()
    {
        if (_userRequestedDisconnect) return;
        _userRequestedDisconnect = true;
        AppLog.Write("CONN_USER_DISCONNECT", ConnectionId);
        SetStatus($"{StatusDisconnectedPrefix}（用户断开）");
        _session.Disconnect();
        Close();
    }

    // ===== 标签条布局与交互 =====

    /// <summary>当前生效的远端画面尺寸：登录完成后以会话实际尺寸为准，否则用卡片里的设置。</summary>
    private System.Drawing.Size RemoteSize() =>
        _connectedSize.IsEmpty
            ? new System.Drawing.Size(
                Math.Max(1, _profile.EffectiveWidth ?? _profile.CustomWidth),
                Math.Max(1, _profile.EffectiveHeight ?? _profile.CustomHeight))
            : _connectedSize;

    /// <summary>
    /// 同步标签条上「最大化/全屏」两个按钮的可用态与提示：S7-O 砍掉自定义分辨率后，两个按钮在任何
    /// 模式都可用（最大化到工作区、全屏走整屏覆盖层，画面尺寸跟随窗口）。每次布局都调，状态没变直接返回。
    /// </summary>
    private void SyncCaptionButtons()
    {
        if (_btnMax is null || _btnFullscreen is null) return;
        bool lockMax = false; // S7-O：自定义分辨率已砍掉，画面尺寸不再固定，最大化永远可用
        // 全屏行为（S7-N 起）任何模式都真进全屏：Custom 不超屏也会铺满整屏，按钮不再置灰，视觉与行为一致。
        bool lockFull = false;
        if ($"{lockMax}|{lockFull}" == _captionKey) return;
        var remote = RemoteSize();
        var scr = System.Windows.Forms.Screen.FromControl(this).Bounds;
        _captionKey = $"{lockMax}|{lockFull}";
        SetCaptionEnabled(_btnMax, !lockMax, "最大化到当前显示器的可用区域，画面尺寸随之跟随");
        SetCaptionEnabled(_btnFullscreen, !lockFull, "画面已小于显示器，全屏不会改变画面尺寸");
        AppLog.Write("CONN_CAPTION_SYNC",
            $"{ConnectionId} res={_profile.Resolution} remote={remote} screen={scr.Width}x{scr.Height} lockMax={lockMax} lockFull={lockFull}");
    }

    private static readonly Color BtnGlyphDisabled = Color.FromArgb(176, 179, 186);

    /// <summary>
    /// 置灰标签条按钮。这里刻意不把 Enabled 关掉：实测 WinForms 对禁用按钮会用自己的禁用文字配色，
    /// 反而把我们指定的灰色忽略（截图里最大化/全屏仍是深色），置灰效果不可控；改为保持可点（点击由
    /// ToggleMaximize/ToggleFullscreen 的守卫直接忽略）+ 自己指定灰色 + 取消悬停高亮与手型光标。
    /// </summary>
    private void SetCaptionEnabled(Button b, bool on, string offTip)
    {
        b.ForeColor = on ? BtnGlyph : BtnGlyphDisabled;
        b.Cursor = on ? Cursors.Hand : Cursors.Default;
        b.FlatAppearance.MouseOverBackColor = on ? BtnHover : StripBg;
        b.FlatAppearance.MouseDownBackColor = on ? BtnDown : StripBg;
        if (_captionTips.TryGetValue(b, out var tt) && tt is not null)
            tt.SetToolTip(b, on && _captionBaseTips.TryGetValue(b, out var baseTip) ? baseTip : offTip);
        if (LayoutDbg)
            AppLog.Write("CONN_CAPTION_BTN", $"{ConnectionId} glyph={b.Text} on={on} fore={b.ForeColor.Name}");
    }

    private void LayoutStrip()
    {
        if (_strip is null) return;
        // 真全屏覆盖层激活时：RDP 控件已 reparent 到独立顶层窗、铺满整屏，不能再按连接窗客户区重排，
        // 否则会被改回窗口尺寸（10:04 实测 target 2929x1236，画面只占左上、其余 overlay 黑底）。
        // 但同一时间标签条也被搬进了覆盖层的标题子窗（EnterOverlayFullscreen :753-754，宽度 = 整屏），
        // 整段早退就把三个标题按钮留在「按窗口客户区宽度」算出来的坐标上：屏幕最右一整条只剩底色，
        // ✕ 停在旧窗口的右端 —— 用户 11-29 图1 实拍的就是这个（他自己的判断也对：读的是全屏前的窗口宽度）。
        // 所以这个分支只重排条上的子控件：条宽按覆盖层屏幕宽度，RDP 一概不碰，
        // 也不读连接窗的客户区（那个窗口已被缩到屏角的 1x1，见 ToggleFullscreen :1602）。
        if (_fullscreen && _fsOverlayHwnd != IntPtr.Zero)
        {
            _strip.SetBounds(0, 0, _fsOverlayScreen.Width, StripHeight);
            LayoutCaptionButtons();
            LayoutTab();
            SyncCaptionButtons();
            RaiseAndRepaintStrip("overlay");
            return;
        }
        // 客户区 == 窗口矩形（无 WS_THICKFRAME），标签条贴 (0,0)，RDP 占标签条以下；
        // 左/右/下三条可拖的边由 EdgeHitTest + EdgeResizeHook 自绘接管（见 WndProc），不占客户区。
        var client = ClientSize;
        _strip.SetBounds(0, 0, client.Width, StripHeight);
        int top = !_fullscreen && _strip.Visible ? StripHeight : 0;
        var rdp = _session?.Control;
        if (rdp is not null)
        {
            rdp.SetBounds(0, top, client.Width, Math.Max(0, client.Height - top));
        }
        LayoutCaptionButtons();
        LayoutTab();
        SyncCaptionButtons();
        // 排完就把 z 序和重绘补回来，理由见 RaiseAndRepaintStrip。
        RaiseAndRepaintStrip("layout");
    }

    /// <summary>
    /// 把标签条压回 z 序最前并整条重画一次。
    /// RDP 是有窗口的 ActiveX 子窗，同层兄弟按 z 序覆盖；标签条在构造函数里是后加的，落在 z 序底部，
    /// 而它自身的底色只靠系统的 WM_ERASEBKGND（没有 Paint 处理）。连接时 RDP 控件先按整块客户区建起来，
    /// 顶部这几像素被它盖住，这段时间标签条压根不会被 invalidate；等 LayoutStrip 把它下移让出顶部，
    /// 系统对被让出的区域只是恢复旧位图、不给标签条发 WM_PAINT —— 于是那几像素显示的是 RDP 之前画在那里的内容，
    /// 而条上的标签与按钮是自己画的子窗口，字照常出现，整体看着就像「标题栏变成了系统样式」。
    /// 实测（22:45 探针，同一条上取两个 x）：错的那次取到 (202,215,229) 与 (208,221,235) —— 底色随 x 变，
    /// 而我们的底色 (247,248,250) 与标签蓝 (47,129,247) 都是常量，说明画上去的不是我们的任何一种底色；
    /// 点一下标题栏（StripDrag_MouseDown 会发 WM_NCLBUTTONDOWN/HTCAPTION）之后同一位置两处都成了 (247,248,250)，
    /// 鼠标移开又反回去 —— 这就是「点一下变图1、划过又变图2」的由来：对不对全看这一刻有没有人替它重画。
    /// 全屏那条路径早就在处理同一件事（ShowHoverStrip 里 BringToFront、:1203-1206 还把 RDP 子窗压到最底），
    /// 窗口态一直没做。八处布局路径（含 WM_EXITSIZEMOVE 的拖动收尾、全屏切换）都走 LayoutStrip，
    /// 所以压在这里；TopMost 会整窗重排 z 序，那边也补一次。
    /// </summary>
    private void RaiseAndRepaintStrip(string why)
    {
        if (_strip is not { IsHandleCreated: true }) return;
        _strip.BringToFront();
        _strip.Invalidate(true);
        _strip.Update();
        if (LayoutDbg) AppLog.Write("CONN_STRIP_RAISE", $"{ConnectionId} why={why}");
    }

    /// <summary>同一轮里可能连着来好几条消息：只排一次，落地时跑最新的那次。</summary>
    private bool _stripRepaintQueued;

    private void QueueStripRepaint(string why)
    {
        if (_stripRepaintQueued || IsDisposed || !IsHandleCreated) return;
        _stripRepaintQueued = true;
        try
        {
            BeginInvoke(new Action(() =>
            {
                _stripRepaintQueued = false;
                if (IsDisposed || !IsHandleCreated) return;
                ForceStripRepaint(why);
            }));
        }
        catch (ObjectDisposedException) { _stripRepaintQueued = false; }
        catch (InvalidOperationException) { _stripRepaintQueued = false; }
    }

    /// <summary>
    /// 把标签条（含全部子控件）当场重画一遍。为什么需要它，见 WM_NCACTIVATE 那段注释：
    /// 失焦 / 移动之后标签条位置的颜色会变成旧内容（实测 (191,205,219)，恢复聚焦也不会自己变回来），
    /// 而 RDW_INVALIDATE|RDW_ALLCHILDREN|RDW_UPDATENOW 一次就恢复成 (47,129,247)。
    /// 只重画标签条子树，不碰 RDP 子窗 —— 免得打断远端画面。必须在 BeginInvoke 里调，
    /// 不能在消息处理里递归触发绘制。
    /// </summary>
    private void ForceStripRepaint(string why)
    {
        if (_strip is not { IsHandleCreated: true }) return;
        _strip.BringToFront();
        _strip.Invalidate(true);
        _strip.Update();
        _ = RedrawWindow(_strip.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
        if (LayoutDbg) AppLog.Write("CONN_STRIP_REPAINT", $"{ConnectionId} why={why}");
    }

    /// <summary>
    /// 三个标题按钮贴标签条右端：Tag 存按钮序号（0=关闭在最右），按 Tag 升序从右往左排，关闭最右、⋯ 在最左。
    /// 条宽取 _strip 自己的宽度，不读连接窗的 ClientSize —— 窗口态它是连接窗客户区宽，
    /// 全屏态它是覆盖层整屏宽（见 EnterOverlayFullscreen），两个状态都要贴各自的右边缘。
    /// </summary>
    private void LayoutCaptionButtons()
    {
        int x = _strip.ClientSize.Width;
        foreach (var b in _strip.Controls.OfType<Button>().OrderBy(b => (int)(b.Tag ?? 0)))
        {
            x -= b.Width;
            b.Location = new System.Drawing.Point(Math.Max(0, x), 0);
        }
    }

    private void LayoutTab()
    {
        int x = 10;
        foreach (Control c in _tab.Controls)
        {
            // Label.Image 不参与 GetPreferredSize（实测返回宽度 0，图标被压成看不到），
            // 带图标的标签按固定 16px 方块排版，其余仍用首选尺寸。
            var sz = c is Label { Image: not null } ? new System.Drawing.Size(16, 16) : c.GetPreferredSize(System.Drawing.Size.Empty);
            c.Size = sz;
            c.Location = new System.Drawing.Point(x, (StripHeight - sz.Height) / 2);
            x += sz.Width + (c == _nameLabel ? 10 : 6);
        }
        _tab.Width = Math.Max(240, x + 12);
        _tab.Height = StripHeight;
    }

    private void EnableStripDrag(Control c) => c.MouseDown += StripDrag_MouseDown;

    private void StripDrag_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_fullscreen) return;
        ReleaseCapture();
        _ = SendMessage(Handle, 0x00A1, new IntPtr(0x0002), IntPtr.Zero); // HTCAPTION 拖拽移动
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
    }

    private void TogglePin()
    {
        _pinned = !_pinned;
        UpdateFullscreenTopMost();
        _btnPin.BackColor = _pinned ? BtnDown : StripBg;
        AppLog.Write("CONN_PIN", _pinned ? "on" : "off");
    }

    private void ShowMoreMenu(Button anchor)
    {
        var menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new LightToolStripColors()) };
        menu.Items.Add("发送 Ctrl+Alt+Del", null, (_, _) => SendCtrlAltDel());
        menu.Items.Add("重新连接", null, (_, _) => Reconnect());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("断开并关闭", null, (_, _) => DisconnectAndClose());
        menu.Show(anchor, new System.Drawing.Point(0, anchor.Height));
    }

    /// <summary>
    /// 显示标签条。全屏时它浮在画面上方，必须显式把 z 序提到 RDP 控件之前：
    /// RDP 是有窗口的 ActiveX 子窗口，同层兄弟窗口按 z 序覆盖，不置顶就被整个盖住
    /// （实测：全屏时悬停显示逻辑已触发，但条看不见）。RDP 重连会重建它的子窗口，
    /// 所以每次显示都要重新置顶。
    /// </summary>
    private void ShowHoverStrip()
    {
        if (!_strip.Visible) _strip.Visible = true;
        if (_fullscreen)
        {
            _strip.BringToFront();
            AppLog.Write("CONN_STRIP_SHOW", "fullscreen hover");
        }
        LayoutStrip();
    }

    /// <summary>全屏时标签条自动隐藏：光标移到顶边显示，离开后隐藏（1Remote 行为）。</summary>
    private void UpdateFullscreenStrip()
    {
        if (!_fullscreen)
        {
            if (!_strip.Visible) { _strip.Visible = true; LayoutStrip(); }
            return;
        }
        // 全屏标题栏仿 1Remote：默认隐藏；光标在覆盖层顶边 3px 内或停在标题条上时显示，
        // 离开后计数 3 次（约 600ms）自动隐藏。连接窗自身已被移到屏外，判定必须用屏幕坐标。
        var cur = Cursor.Position;
        var atTop = cur.Y >= _fsOverlayScreen.Top && cur.Y <= _fsOverlayScreen.Top + 3
                    && cur.X >= _fsOverlayScreen.Left && cur.X < _fsOverlayScreen.Right;
        var overStrip = _strip.Visible && cur.X >= _fsOverlayScreen.Left && cur.X < _fsOverlayScreen.Right
                        && cur.Y >= _fsOverlayScreen.Top && cur.Y < _fsOverlayScreen.Top + StripHeight;
        if (atTop || overStrip)
        {
            _hideCount = 0;
            if (!_strip.Visible)
            {
                _strip.Visible = true;
                _strip.BringToFront();
                // 每次露出都按覆盖层宽度重排一次：按钮要贴屏幕右缘，而不是停在进入全屏前那个窗口的右端
                // （LayoutStrip 的全屏分支只动条上的子控件，不会把 RDP 改回窗口尺寸）。
                LayoutStrip();
                if (_fsCaptionHwnd != IntPtr.Zero)
                    _ = SetWindowPos(_fsCaptionHwnd, new IntPtr(0), 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
                // ActiveX 渲染窗是覆盖层的另一个子窗，内部重绘会把标题条盖回后面；
                // 显示悬停条时把 RDP 子窗压到最底，再把标签条提到最前。
                var rdp = _session?.Control;
                if (rdp is not null && rdp.IsHandleCreated)
                    _ = SetWindowPos(rdp.Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
                _ = SetWindowPos(_strip.Handle, new IntPtr(0), 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
            }
        }
        else if (_strip.Visible && ++_hideCount >= 3)
        {
            _strip.Visible = false;
            if (_fsCaptionHwnd != IntPtr.Zero)
                _ = SetWindowPos(_fsCaptionHwnd, new IntPtr(1), 0, 0, 0, 0, 0x0001u | 0x0002u | 0x0040u);
        }
    }

    private static Label MakeStripLabel(string text, float size, bool bold, Color color) => new()
    {
        Text = text,
        AutoSize = true,
        BackColor = Color.Transparent,
        ForeColor = color,
        Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
        MinimumSize = new System.Drawing.Size(0, 0)
    };

    private Button MakeCaptionButton(string glyph, string tip)
    {
        var b = new Button
        {
            Size = new System.Drawing.Size(34, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = StripBg,
            ForeColor = BtnGlyph,
            Text = glyph,
            Font = new Font("Segoe MDL2 Assets", 11f),
            TabStop = false,
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = BtnHover;
        b.FlatAppearance.MouseDownBackColor = BtnDown;
        var tt = new ToolTip();
        tt.SetToolTip(b, tip);
        _captionTips[b] = tt;
        _captionBaseTips[b] = tip;
        return b;
    }

    // ===== 内部实现 =====

    // 缩放校验预算（单位：Tick ≈ 1 秒）。校验不阻塞画面跟随窗口，但采样要等「尺寸对齐 + 桌面画完」，
    // 两者都可能耗好几秒（实测远端登录后要画十几秒；rk125m 里改分辨率后也要几秒才跟上），所以预算给足；
    // 超预算只记日志并按协商的缩放比继续，绝不断开会话。
    private const int ScaleTotalTries = 20;

    /// <summary>
    /// 校验「元素缩放」到底有没有生效 —— 只看远端像素，绝不在会话中改缩放。
    /// S7-E 把这条路钉死了：DesktopScaleFactor 只在 Connect 之前写得进去（文档 Same time as ConnectServer；
    /// 连接态写 E_FAIL，刚 Disconnect 后立刻写也一样失败，见日志 RDP_SCALE_NEGOTIATE_FAIL），会话内
    /// UpdateSessionDisplaySettings 改缩放因子「被接受但无效」（rk125c/d），IMsRdpClient8::Reconnect 在本机
    /// 要 40~60 秒黑屏还会和自动重连抢会话（s7f-150）。所以缩放只能连前定、连后验：
    /// 登录后量一次远端桌面底部横带（任务栏一类同色横带），和卡片里存的「这台服务器 100% 时的横带高」比 ——
    /// 明显变高就是认，一样高就是被服务器丢了。结论写回卡片（LearnedScalePercent / LearnedScaleBand /
    /// LearnedScaleBand100），下次连接前直接按认的档位协商，会话中途再也不改缩放 —— 用户看到的
    /// 「连上后是 100%、拖窗口才缩一下」和那下闪烁，正是过去在会话里改缩放造成的。
    /// 判据要防的坑：横带高度只在「控件尺寸不变、远端分辨率已与控件对齐、画面已画完」时才可比
    /// （ali125m 实测拖窗口后灰底被当成横带：B 组 17、A 组 39，误判成缩放生效），所以每轮先校验这三条，
    /// 不满足就等下一轮。全程只写日志：不弹框、绝不断开会话。
    /// </summary>
    private void VerifyServerScale()
    {
        _scaleTicks = 0;
        _scaleBandLast = -1;
        _scaleProbeSize = System.Drawing.Size.Empty;
        _scaleRequested = _session?.ScalePercent ?? _profile.EffectiveScalePercent; // 连接前真正协商出去的值
        _scaleHintFrom = _profile.ConfiguredScalePercent; // 跟随本机时提示里显示的是本机实际比例，不是 0
        _scaleBand100 = _profile.LearnedScaleBand100;
        _scaleSizeWarned = false;
        _scaleRefitDuringCheck = false;
        _scaleKnownIgnored = _profile.LearnedScalePercent == MGRemote.Core.Models.ScalePlanner.ScaleIgnored;
        if (_scaleCheck is null)
        {
            _scaleCheck = new System.Windows.Forms.Timer { Interval = 1000 };
            _scaleCheck.Tick += ScaleTick;
        }

        // 卡片已经记下「这台服务器根本不按缩放出图」：连像素都不用再量，直接说明按 100% 显示。
        if (_scaleKnownIgnored && _scaleRequested != 100)
        {
            _scaleCheck.Stop();
            AppLog.Write("RDP_SCALE_SKIPPED",
                $"{ConnectionId} request={_scaleRequested}% 卡片已记下这台服务器不按缩放出图，本次不再量像素");
            SetScaleHint("缩放 " + _scaleRequested + "% 未生效：这台服务器不按缩放出图，按 100% 显示");
            return;
        }

        _scaleCheck.Start();
        AppLog.Write("RDP_SCALE_CHECK",
            $"{ConnectionId} request={_scaleRequested}% band100=" + (_scaleBand100 > 0 ? _scaleBand100.ToString() : "未知") + " 只量像素，不改画面");
    }

    /// <summary>缩放校验的一次采样：等「会话已连上 + 远端分辨率已对齐控件 + 画面铺满 + 底部画完」之后量横带，
    /// 连续两轮一致才下结论。全程不碰分辨率/缩放通道，任何一步不满足都只是这一轮不判，绝不影响会话。</summary>
    private void ScaleTick(object? sender, EventArgs e)
    {
        if (_session?.ConnectionState != 1)
        {
            _scaleCheck?.Stop();
            AppLog.Write("RDP_SCALE_END", $"{ConnectionId} 校验期间会话状态={_session?.ConnectionState}，结束（画面未被动过）");
            return;
        }

        if (++_scaleTicks > ScaleTotalTries + _scaleGrace)
        {
            _scaleCheck?.Stop();
            AppLog.Write("RDP_SCALE_TIMEOUT",
                $"{ConnectionId} request={_scaleRequested}% 等稳定画面超过 {ScaleTotalTries}+{_scaleGrace} 秒（宽限只在拖边/改分辨率真在跑时给），本次不下结论（画面保持按 {_scaleRequested}% 协商）"
                + (_scaleSizeWarned ? $"；期间控件尺寸一直和基准尺寸 {_profile.LearnedScaleBand100Size} 差太远，横带不可比" : ""));
            SettleScaleProbe();
            ContinueAfterCalibrate(); // 校准腿没量到基准也不能把用户留在 100%，照旧回他配的档位
            return;
        }

        var ctrl = TargetSize();
        var (sessW, sessH) = _session.SessionSize;
        if (sessW <= 0 || sessH <= 0 || (!ctrl.IsEmpty && Math.Max(Math.Abs(sessW - ctrl.Width), Math.Abs(sessH - ctrl.Height)) > DynResTolerance))
        {
            _scaleBandLast = -1;
            // 「会话尺寸 ≠ 控件尺寸」在这一段几乎都是正常的中间态：用户正在拖边（_systemSizing）、或分辨率
            // 改动已经排进 _refitTimer（11-29 实测：1100x731 → 1100x686 的 refit 排进去到 CONN_DYNRES_OK
            // 用了 1.2s，可这期间每次都判「还没对齐」）。这段等待是流程本身要花的，不该记在校验预算上，
            // 也不该由校验去催 refit（它已经在路上了）。宽限用完仍未对齐才按原口径继续。
            bool settling = _systemSizing || _refitPending;
            if (settling) _scaleRefitDuringCheck = true; // 画面正在重排：这之后的横带不能用来抬档（见字段注释）
            if (settling && _scaleGrace < ScaleGraceTicks)
            {
                _scaleGrace++;
                AppLog.Write("RDP_SCALE_WAIT_SETTLE",
                    $"{ConnectionId} 会话 {sessW}x{sessH} 期望 {ctrl.Width}x{ctrl.Height}（控件像素）正在重排（拖边/改分辨率在途），宽限 {_scaleGrace}/{ScaleGraceTicks} 轮，不计校验预算");
            }
            else
            {
                AppLog.Write("RDP_SCALE_WAIT_FIT", $"{ConnectionId} 会话 {sessW}x{sessH} 期望 {ctrl.Width}x{ctrl.Height}（控件像素）还没对齐，等下一轮");
            }
            return;
        }
        _scaleGrace = 0;

        // 基准是在某个控件尺寸下量的：尺寸差太远时横带不可比（11-29 实测同一张 150% 的卡片在 1290 宽 57px、
        // 全屏 3840x2054 只有 37px）。这种帧不采样、当它没画到可比状态，等用户把窗口弄回可比尺寸再判；
        // 一直在全屏就等到预算用完，照旧落 RDP_SCALE_TIMEOUT（不下结论），不会把「4K 下不认」错记成卡片结论。
        if (_scaleBand100 > 0 && !MGRemote.Core.Models.ScalePlanner.ComparableSize(_profile.LearnedScaleBand100Size, ctrl.Width, ctrl.Height))
        {
            _scaleBandLast = -1;
            if (!_scaleSizeWarned)
            {
                _scaleSizeWarned = true;
                AppLog.Write("RDP_SCALE_WAIT_SIZE",
                    $"{ConnectionId} 控件 {ctrl.Width}x{ctrl.Height} 与基准尺寸 {_profile.LearnedScaleBand100Size}（band100={_scaleBand100}px）差太远，横带不可比，等可比的尺寸再判");
            }
            return;
        }

        if (!PictureFillsControl())
        {
            _scaleBandLast = -1;
            AppLog.Write("RDP_SCALE_WAIT", $"{ConnectionId} 画面未铺满控件，本轮不采样");
            return;
        }

        int band = BottomBandHeight();
        if (band < 0 || band >= BandMaxHeight)
        {
            _scaleBandLast = -1;
            AppLog.Write("RDP_SCALE_WAIT_PAINT", $"{ConnectionId} 底部横带 band={band} 远端桌面还没画完，本轮不采样");
            return;
        }

        if (!_scaleProbeSize.IsEmpty && !SameSize(_scaleProbeSize, ctrl, 8))
        {
            _scaleProbeSize = ctrl;
            _scaleBandLast = -1;
            AppLog.Write("RDP_SCALE_RESTART", $"{ConnectionId} 校验中窗口尺寸变了 → 重新采 {ctrl.Width}x{ctrl.Height}");
            return;
        }

        if (band != _scaleBandLast)
        {
            _scaleProbeSize = ctrl;
            _scaleBandLast = band;
            return; // 下一轮再采一次，两轮一致才算稳定
        }

        _scaleCheck?.Stop();
        DecideScaleOutcome(band);
        SettleScaleProbe();
    }

    /// <summary>被动对照的结论（到这一步画面一点没动过）：
    /// 100% 连接 → 把量到的横带高存成这台服务器的基准（LearnedScaleBand100），以后连缩放档位就有得比；
    /// 非 100% → 和基准比：明显变高 = 服务器认这一档，记进卡片（下次连接前直接沿用）；
    /// 没变高 = 这一档被服务器丢了，卡片改记下一档（下次连接前就换档，本次画面保持不动），
    /// 爬到 500% 还没变高就记 ScaleIgnored，之后连这台服务器连像素都不再量。
    /// 横带量的是远端任务栏的设备像素高：能走到这一步说明会话尺寸 == 期望远端尺寸（上面那道对齐门，1:1 不拉伸），
    /// 于是这个高只由远端的缩放档决定、和窗口多大无关，基准与实测直接可比。11-29 真连实测：同一台服务器
    /// 100% 在 1330 宽控件上 37px、150% 在 1550 宽控件上 57px，1.54 倍 ≈ 150%，服务器确实按缩放出图。</summary>
    private void DecideScaleOutcome(int band)
    {
        int scale = _scaleRequested;
        var ctrl = TargetSize();
        AppLog.Write("RDP_SCALE_MEASURE",
            $"{ConnectionId} scale={scale}% band={band} band100={_scaleBand100} ctrl={ctrl.Width}x{ctrl.Height} 卡片={RdpSession.ScaleText(_profile.ScalePercent)}");

        if (scale == 100)
        {
            if (_profile.LearnedScaleBand100 != band || _profile.LearnedScaleBand100Size != ctrl + "")
            {
                _profile.LearnedScaleBand100 = band;
                _profile.LearnedScaleBand100Size = ctrl.Width + "x" + ctrl.Height; // 基准只和同尺寸的画面对得上（见 ComparableSize）
                SaveLearnedScale();
            }
            AppLog.Write("RDP_SCALE_BASELINE_SAVED",
                $"{ConnectionId} band100={band} @控件 {ctrl.Width}x{ctrl.Height} 已按 100% 存好这台服务器的基准横带，之后连缩放档位就能判生效");
            ContinueAfterCalibrate(); // 缺基准的卡片：基准到手，立刻接回用户真正要的档位
            return;
        }

        if (_scaleBand100 <= 0)
        {
            AppLog.Write("RDP_SCALE_NO_BASELINE",
                $"{ConnectionId} scale={scale}% band={band} 没有这台服务器的 100% 基准，先不下结论（缺基准的连接本来会自动先按 100% 量一腿，走到这里说明那一腿也没量到，例如画面始终没画完/这台不返回帧）");
            return;
        }

        // 卡片是「跟随本机」时不许把结论写进 LearnedScalePercent：换显示器/换电脑后那台机器的结论
        // 会把本机缩放比盖掉（用户要的就是「永远跟我这台机器走」）。
        bool follow = _profile.ScalePercent <= 0;

        if (MGRemote.Core.Models.ScalePlanner.IsGrowth(band, _scaleBand100, scale))
        {
            if (!follow)
            {
                _profile.LearnedScalePercent = scale;
                _profile.LearnedScaleBand = band;
                SaveLearnedScale();
            }
            AppLog.Write("RDP_SCALE_OK",
                $"{ConnectionId} scale={scale}% band={band} @控件 {ctrl.Width}x{ctrl.Height} band100={_scaleBand100} 服务器确实按这个缩放出图，已记进卡片");
            if (scale != _scaleHintFrom) SetScaleHint(scale);
            return;
        }

        // 走到这里 = 没长高。但这一轮校验期间画面被重排过（拖边 / 会话内改分辨率）时，「没长高」不可信：
        // 重排本身会把缩放弄丢（见 _scaleRefitDuringCheck）。这种测量只说明「现在这帧看着没缩放」，
        // 不说明服务器不认这一档——真按它抬档，用户的 150% 会被改成 175%，越改越不对。
        if (_scaleRefitDuringCheck)
        {
            AppLog.Write("RDP_SCALE_DEFER_REFIT",
                $"{ConnectionId} scale={scale}% band={band} band100={_scaleBand100} @控件 {ctrl.Width}x{ctrl.Height} 校验期间画面被重排过（拖边/改分辨率），横带没长高不能算数 → 本次不改卡片（缩放保持 {scale}%）");
            SetScaleHint("缩放 " + scale + "% 量到 " + band + "px（100% 基准 " + _scaleBand100 + "px）：校验期间窗口重排过，这次不下结论，断开重连一次就能判定");
            return;
        }

        if (follow)
        {
            // 跟随本机：本机 150% 但服务器不按它出图，只提示，不抬档也不记 Ignored
            //（下次换台认缩放的服务器自然就对了）。
            AppLog.Write("RDP_SCALE_FOLLOW_UNSUPPORTED",
                $"{ConnectionId} 跟随本机 {scale}% band={band} @控件 {ctrl.Width}x{ctrl.Height} band100={_scaleBand100} → 这台服务器没按本机比例出图，画面仍是 100%");
            SetScaleHint("本机缩放 " + scale + "% 这台服务器不按它出图，画面按 100% 显示");
            return;
        }

        int next = MGRemote.Core.Models.ScalePlanner.NextStep(scale);
        if (next == 0)
        {
            _profile.LearnedScalePercent = MGRemote.Core.Models.ScalePlanner.ScaleIgnored;
            _profile.LearnedScaleBand = 0;
            SaveLearnedScale();
            AppLog.Write("RDP_SCALE_IGNORED",
                $"{ConnectionId} request={scale}% band={band} @控件 {ctrl.Width}x{ctrl.Height} band100={_scaleBand100} 爬到 {scale}% 还没放大 → 这台服务器不按缩放出图，已记进卡片");
            SetScaleHint("缩放 " + scale + "% 未生效：这台服务器不按缩放出图，按 100% 显示");
            return;
        }

        _profile.LearnedScalePercent = next;
        _profile.LearnedScaleBand = 0;
        SaveLearnedScale();
        AppLog.Write("RDP_SCALE_SNAP_NEXT",
            $"{ConnectionId} request={scale}% band={band} @控件 {ctrl.Width}x{ctrl.Height} band100={_scaleBand100} 这一档被服务器丢了 → 下次连接直接按 {next}% 协商（本次画面保持不动，不在会话中途改缩放）");
        SetScaleHint("缩放 " + scale + "% 这台服务器不认，画面按 100% 显示；下次连接自动改用 " + next + "%");
    }

    /// <summary>服务器实际出图比例和卡片上配的不一样（被丢了或按更低档出图）时，在状态栏写清楚。</summary>
    private void SetScaleHint(int applied)
        => SetScaleHint("缩放 " + _scaleHintFrom + "%→" + applied + "%");

    /// <summary>把缩放现状写进状态栏：必须保留「已连接」前缀（主界面卡片按前缀着色），后面补一句说明。</summary>
    private void SetScaleHint(string note)
        => SetStatus($"{StatusConnectedPrefix} {_profile.Host}:{_profile.Port}（{note}）");

    /// <summary>把本次学到的缩放结论写回卡片。写失败只记日志：结论丢了大不了下次重新校验，不能影响连接。</summary>
    private void SaveLearnedScale()
    {
        try
        {
            // 只回写这四个学到的字段，绝不整条 Upsert(_profile)：_profile 是打开窗口那一刻的快照，
            // 里面的 Window 是旧几何。整条写回会把用户刚拖出来的尺寸/位置覆盖掉（11-29 13:44
            // 实测：先 PERSISTED 2983x1916，随后缩放校验结束又写回 2092x1480）。
            var learned = _profile;
            new MGRemote.Core.Storage.ConnectionStore().Update(ConnectionId, p =>
            {
                p.LearnedScalePercent = learned.LearnedScalePercent;
                p.LearnedScaleBand = learned.LearnedScaleBand;
                p.LearnedScaleBand100 = learned.LearnedScaleBand100;
                p.LearnedScaleBand100Size = learned.LearnedScaleBand100Size;
            });
            AppLog.Write("RDP_SCALE_LEARNED_SAVED",
                $"{ConnectionId} learned={_profile.LearnedScalePercent}% band={_profile.LearnedScaleBand} band100={_profile.LearnedScaleBand100}");
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_SCALE_LEARNED_SAVE_FAIL", ex.Message);
        }
    }

    /// <summary>校准腿结束：不管有没有量到基准，都要接回用户真正要的档位——人家卡片上配的是 150%，
    /// 不能因为「基准没量到」就把画面留在 100%。量到了，第二腿就能直接判生效（RDP_SCALE_OK）；
    /// 量不到，第二腿照旧不下结论（RDP_SCALE_NO_BASELINE），行为与以前一致，只是用户拿到了他配的档位。
    /// 走 Reconnect（先断开再发起新会话）：缩放只能在 Connect 之前协商，会话内改不动（S7-E 钉死）。</summary>
    private void ContinueAfterCalibrate()
    {
        int to = _calibTo;
        if (to <= 0) return;
        _calibTo = 0;
        int b100 = _profile.LearnedScaleBand100;
        AppLog.Write("RDP_SCALE_CALIBRATE_DONE",
            $"{ConnectionId} 校准腿结束 band100={(b100 > 0 ? b100.ToString() : "仍未量到")} → 自动按 {to}% 重连（同一条会话不再自动校准第二次）");
        // 断开后要等一会儿再连：远端会把「刚断开的那个用户的会话」保留一小段时间，紧接着重连复用的是
        // 这个还热着的会话，桌面 DPI 沿用上一腿的 100%，新协商的 150% 根本不生效。11-29 真连实测：
        // 100% 腿结束 1 秒内重连 150% → 横带 37px（=100%，判成「这档被丢」还可能把卡片改错）；
        // 同一个 150% 隔 40 秒再连 → 57px（认）。所以这里断开、等服务器把会话放下，再换控件连。
        IsVisualSettled = false;
        SetStatus(StatusConnectingText);
        SetScaleHint("正在按 " + to + "% 重新协商显示…");
        _session.Disconnect();
        int wait = CalibSettleMs;
        AppLog.Write("RDP_SCALE_CALIBRATE_WAIT", $"{ConnectionId} 断开后等 {wait}ms 让远端放掉旧的 100% 会话，再按 {to}% 连");
        _calibDelayTimer ??= NewCalibDelayTimer();
        _calibDelayTimer.Interval = wait;
        _calibDelayTimer.Start();
    }

    /// <summary>校准腿断开到第二腿连接之间的等待（毫秒）。太短会复用到还没放下的旧会话（缩放沿用 100%），
    /// 长了用户多干等。8 秒是 11-29 实测能稳定生效的值，可用环境变量临时改（取证用）。</summary>
    private static int CalibSettleMs =>
        int.TryParse(Environment.GetEnvironmentVariable("MGREMOTE_CALIB_SETTLE_MS"), out int ms) && ms >= 0 ? ms : 8000;

    private System.Windows.Forms.Timer NewCalibDelayTimer()
    {
        var t = new System.Windows.Forms.Timer { Interval = CalibSettleMs };
        t.Tick += (_, _) => { t.Stop(); RebuildSessionAndConnect(); };
        return t;
    }

    /// <summary>
    /// 换一个全新的 RDP 控件再连（校准腿专用）。不能复用同一个控件重连：mstscax 在第一次 Connect 时
    /// 就把 DesktopScaleFactor 定下来了，之后 Disconnect→Connect 即使属性读回是 150%，画面仍按旧的 100% 出图。
    /// 11-29 真连实测：同一进程「100% 腿 → 重连 150%」读回 dev=180 readback=150，横带仍是 37px（=100%）；
    /// 换成新进程直接连 150%、同样控件尺寸，横带 57px。所以这一腿必须换控件。
    /// 换控件不能在定时器回调里做：MsRdpClient 的销毁需要可重入的消息泵（round82 实测在 WM_TIMER 里
    /// Dispose 会把窗口线程永久卡住、之后一条日志都没有），用 BeginInvoke 投回正常消息泵里做。
    /// </summary>
    private void RebuildSessionAndConnect()
    {
        if (_rebuildPending) return;
        _rebuildPending = true;
        IsVisualSettled = false;
        SetStatus(StatusConnectingText);
        _session.Disconnect();
        BeginInvoke(new Action(() =>
        {
            try
            {
                if (IsDisposed) return;
                var old = _session;
                Controls.Remove(old.Control); // 先摘下来再销毁：旧控件还在 Controls 里时新控件加进去会叠在画面上
                old.Dispose();
                old.Control.Dispose();
                InstallSession();
                LayoutStrip();
                StartConnect();
            }
            catch (Exception ex)
            {
                AppLog.Write("CONN_REBUILD_FAIL", ex.Message);
                SetStatus($"{StatusErrorPrefix}（{ex.Message}）");
            }
            finally
            {
                _rebuildPending = false;
            }
        }));
    }

    /// <summary>
    /// 校验收尾：校验全程没碰显示通道，此刻远端分辨率就等于控件尺寸；把跟随基准落到这个尺寸，
    /// 之后拖窗口照常走 RequestRefit 跟随（RdpSession 始终带着协商出去的那个缩放因子，不会被冲成 100%）。
    /// </summary>
    private void SettleScaleProbe()
    {
        var (curW, curH) = _session.SessionSize;
        _connectedSize = new System.Drawing.Size(curW, curH);
        var ctrl = TargetSize();
        IsVisualSettled = !ctrl.IsEmpty && SameSize(_connectedSize, ctrl, 8);
        RequestRefit(); // 校验期间可能改过窗口尺寸：按最终确定的缩放模式再对齐一次
    }

    private void InstallSession()
    {
        _session = new RdpSession();
        _session.Connecting += () => { IsVisualSettled = false; SetStatus(StatusConnectingText); };
        _session.Connected += () => SetStatus($"{StatusConnectedPrefix} {_profile.Host}:{_profile.Port}");
        _session.LoginComplete += () =>
        {
            // 新会话的动态分辨率能力要重新验证（换服务器/重连后行为可能不同）
            _dynresWorks = null;
            _reconnectedAt = false;
            // 记下服务端实际使用的桌面尺寸，作为「是否需要跟随新窗口尺寸」的比较基准
            var (w, h) = _session.SessionSize;
            _connectedSize = new System.Drawing.Size(w, h);
            IsVisualSettled = true;
            AppLog.Write("CONN_LOGIN_COMPLETE",
                $"{ConnectionId} session={w}x{h} ctrl={_session.Control.ClientSize.Width}x{_session.Control.ClientSize.Height}");
            // 元素缩放只能在连接前协商（RdpSession.Apply 写 DesktopScaleFactor），登录后这里只做像素校验：
            // 量一次远端底部横带，和卡片里存的 100% 基准比，判这台服务器认不认刚协商的档位，结论写回卡片，
            // 下次连接前就按认的档位协商（见 VerifyServerScale / DecideScaleOutcome）。100% 的连接也要跑：
            // 它负责把「这台服务器 100% 时横带多高」的基准存进卡片，没有基准就永远判不了别的档位。
            // 每次登录完成都重新起一轮（会话可能已换服务器/换了窗口尺寸，旧结论对应不上当前画面）。
            VerifyServerScale();
        };
        _session.Disconnected += code =>
        {
            if (!_reconnectPending) SetStatus($"{StatusDisconnectedPrefix}（代码 {code}）");
        };
        _session.FatalError += code =>
        {
            SetStatus($"{StatusErrorPrefix}（代码 0x{code:X}）");
            AppLog.Write("CONN_FATAL_ERROR", $"{ConnectionId} code=0x{code:X}");
        };
        _session.LogonError += code => AppLog.Write("CONN_LOGON_ERROR", $"{ConnectionId} code=0x{code:X}");

        var control = _session.Control;
        // 不用 Dock=Fill：区域在 LayoutStrip 中显式计算（标签条以下/全屏时整窗）
        // 标签条与 RDP 是同级兄弟，外壳边缘要能拖就得命中每个子窗口：句柄建好就挂自绘边缘钩子
        control.HandleCreated += (_, _) => { UnhookEdges(); HookEdges(control.Handle); };
        control.BackColor = Color.FromArgb(245, 246, 248);
        Controls.Add(control);
        control.SendToBack();
    }

    private void StartConnect()
    {
        try
        {
            // 卡片缩放比 = 0 时是「跟随本机」（1Remote 同款）：连接前探测使用者电脑的主屏缩放比填进卡片克隆，
            // 换显示器/换电脑自动跟着变，卡片里只存「跟随」这个意图。
            _profile.SystemScalePercent = Services.ScreenScale.SystemPercent;
            // 缩放档位没有基准就判不了（只能落回 RDP_SCALE_NO_BASELINE）。11-29 定的流程：这种卡片第一次连
            // 先按 100% 连一腿把基准量下来，紧接着自动重连回用户要的档位——用户不用手动改档位连两次。
            bool calib = !_calibTried && MGRemote.Core.Models.ScalePlanner.NeedsBaselineFirst(
                _profile.ConfiguredScalePercent, _profile.LearnedScalePercent, _profile.LearnedScaleBand100);
            _calibTo = calib ? _profile.EffectiveScalePercent : 0;
            if (calib)
            {
                _calibTried = true; // 先记上：连接异常也要能看出来是校准腿失败了，不是没跑过
                AppLog.Write("RDP_SCALE_CALIBRATE_FIRST",
                    $"{ConnectionId} card={RdpSession.ScaleText(_profile.ScalePercent)} 这台服务器还没有 100% 基准 → 先按 100% 连一腿量基准，完了自动回来连 {_calibTo}%");
                SetScaleHint("先按 100% 连一次测这台服务器的基准，随后自动按 " + _calibTo + "% 重连");
            }
            _session.Apply(_profile, calib ? 100 : 0);
            // 连接前重算一次布局：Apply 按控件当前客户区请求分辨率，两者必须一致，否则画面比可见区域
            // 大几像素、四周被裁。
            LayoutStrip();
            _session.Connect();
            AppLog.Write("CONN_CONNECT_CALLED", $"{_profile.Host}:{_profile.Port}");
        }
        catch (Exception ex)
        {
            // 校准腿没跑起来（连接都没发起）：把标记清掉，用户重试时还能再走一次自动校准
            _calibTo = 0;
            _calibTried = false;
            AppLog.Write("CONN_CONNECT_EXCEPTION", ex.Message);
            SetStatus($"{StatusErrorPrefix}（{ex.Message}）");
        }
    }

    private void SetStatus(string text)
    {
        _statusLabel.Text = text.Length > 60 ? text[..60] : text;
        LayoutTab();
        StatusChanged?.Invoke(ConnectionId, text);
    }

    /// <summary>供自动化验收切换全屏（连接窗口线程内由管理器调用）。</summary>
    public void ToggleFullscreenForTest()
    {
        ToggleFullscreen(userInitiated: false);
    }

    /// <summary>供自动化验收发送 Ctrl+Alt+Del（连接窗口线程内由管理器调用）。</summary>
    public void SendCtrlAltDelForTest() => SendCtrlAltDel();

    /// <summary>
    /// 切换全屏：用「无边框窗口铺满所在显示器」实现，而不是控件自带的 FullScreen ——
    /// 控件全屏模式按远端原始尺寸居中绘制（四周黑边）。窗口铺满后 RDP 控件区域随之变大，
    /// 由 RequestRefit 请会话改到新尺寸（不断开连接），画面才真正铺满整屏。
    /// 退出全屏：还原窗口边界、显示标签条并重新布局（否则 RDP 控件仍占整窗会把标签条盖住 ——
    /// 用户反馈的「全屏后再回来就这样」），同样会按还原后的尺寸重连。
    /// </summary>
    /// <param name="userInitiated">保留参数以兼容自动化调用；用户点击与自选分辨率都允许进入全屏
    /// （真正的无边框全屏由本方法把窗口置顶并铺满显示器实现）。</param>
    private void ToggleFullscreen(bool userInitiated = true)
    {
        try
        {
            _fullscreen = !_fullscreen;
            if (_fullscreen)
            {
                _preFullscreenBounds = Bounds;
                var scr = Screen.FromControl(this).Bounds;
                // 真全屏：把 RDP 控件挂到纯 Win32 顶层 WS_POPUP 覆盖层（无 NC/圆角/阴影/DWM），
                // 不再靠把 WinForms 窗口放大到整屏 —— 那条路系统仍按窗口规矩在四周留 2px 缝。
                bool overlay = EnterOverlayFullscreen(scr);
                if (!overlay)
                {
                if (!overlay)
                {
                    // 控件句柄尚未建立等边缘情况：退回原路径，保证不抛异常、不破坏连接。
                    WindowState = FormWindowState.Normal;
                    Bounds = scr;
                    SetFullscreenFrameStyle(true);
                    _ = SetWindowPos(Handle, new IntPtr(-1), scr.Left, scr.Top, scr.Width, scr.Height,
                        SWP_SHOWWINDOW | SWP_FRAMECHANGED);
                }
                }
                // 连接窗本体缩到屏幕角落的 1x1，保持 Visible：Hide 或移到屏外都会让本线程的
                // WinForms Timer 被系统节流到 60~90 秒（10:24/10:32 实测），导致标题栏悬停不出、
                // DYNRES 校验迟迟不完成。放在屏内且非 TopMost，Timer 恢复 1s 正常触发；
                // 覆盖层是 HWND_TOPMOST 且铺满整屏，会完全盖住这个 1x1 残影。
                Bounds = new System.Drawing.Rectangle(scr.Left, scr.Top, 1, 1);
                UpdateFullscreenTopMost();
                _session.SetFillMode(true);
                _btnFullscreen.Text = "\uE740";
                UpdateFullscreenTopMost(); // 关键：真正的全屏要盖住本地任务栏，不能只把窗口放大到屏幕边界
                _strip.Visible = false; // 全屏：标题栏默认隐藏（附在覆盖层顶部），光标移到屏幕顶边才显示
                LayoutStrip();
                AppLog.Write("CONN_FULLSCREEN", $"on {scr.Width}x{scr.Height} topmost={TopMost}");
            }
            else
            {
                ExitOverlayFullscreen();
                if (!Visible) Show();
                if (_preFullscreenBounds is { } r) Bounds = r;
                _preFullscreenBounds = null;
                WindowState = _lastState;
                SetFullscreenFrameStyle(false); // 回到窗口态：恢复可拖的系统边框
                _strip.Visible = true;
                // 退回窗口时恢复用户设置的填充方式（全屏期间为铺满而强制开启的拉伸要在此复位）
                _session.SetFillMode(_profile.SmartSizing);
                UpdateFullscreenTopMost();
                AppLog.Write("CONN_FULLSCREEN", "off");
            }
            // 客户区 == 窗口矩形（无 WS_THICKFRAME，见 CreateParams）：进出全屏只需让系统重算一次非客户区
            RefreshFrame();
            if (!_fullscreen && _initialClient is { } back)
                ApplyWindowFromClient(PointToScreen(System.Drawing.Point.Empty), back.Width, back.Height);
            // 两种方向都要重算区域：全屏时 RDP 占整窗，退出时退回标签条以下（否则控件盖住标签条）
            LayoutStrip();
            RequestRefit(); // 全屏/退出全屏都换了尺寸：显式安排按新尺寸重连（不依赖 Resize 事件与标签条显隐的先后）
            _hideCount = 0;
        }
        catch (Exception ex)
        {
            AppLog.Write("CONN_FULLSCREEN_FAIL", ex.Message);
        }
    }

    private void SendCtrlAltDel()
    {
        // 实际调用在 AxRdpClient.SendAltCtrlDel（注入真实按键 Ctrl+Alt+End，即微软给出的
        // 远程会话 SAS 官方写法，见那里的注释与实测结论）。
        try
        {
            _session.Control.SendAltCtrlDel();
            AppLog.Write("CONN_SEND_CAD", "ok");
        }
        catch (Exception ex)
        {
            AppLog.Write("CONN_SEND_CAD_FAIL", ex.Message);
        }
    }

    /// <summary>按新尺寸/新参数重连，复用同一个 RDP 控件。注意：同一个控件换缩放档位不生效
    /// （mstscax 在第一次 Connect 时就定了 DesktopScaleFactor，见 RebuildSessionAndConnect），
    /// 换档位必须换控件。</summary>
    private void Reconnect()
    {
        if (_reconnectPending) return;
        _reconnectPending = true;
        IsVisualSettled = false;
        AppLog.Write("CONN_RECONNECT_REQUEST", ConnectionId);
        SetStatus(StatusConnectingText);
        _session.Disconnect();
        _reconnectTimer.Start();
    }

    /// <summary>
    /// 断开完成后重新发起会话（复用窗口、标签条与 RDP 控件）。
    /// 不在这里销毁重建控件：MsRdpClient 的销毁需要可重入的消息泵，而定时器回调（WM_TIMER）
    /// 不嵌套泵消息，在回调里 Dispose 会把窗口线程永久卡住（round82 实测：重连后窗口线程再无一条日志）。
    /// 控件断开后可直接再次 Connect：先 Apply 按当前控件区域装配参数（含新的桌面分辨率）。
    /// </summary>
    private void RestartSessionAndConnect()
    {
        LayoutStrip(); // 以当前窗口的最新区域为准（Apply 据此请求分辨率）
        StartConnect();
        _reconnectPending = false;
    }

    // ===== 让远端画面跟随窗口尺寸（只保留一条软件边，且绝不断开连接）=====

    /// <summary>
    /// 安排一次「画面跟随新尺寸」：窗口尺寸变化后去抖 800ms，等用户停手再执行
    /// （拖动过程中每移一像素都会触发 Resize，不能每次都向服务器发请求）。
    /// 会话内改分辨率（UpdateSessionDisplaySettings），这台服务器不跟随时才退到
    /// Reconnect（按新尺寸重新协商显示、服务端保留同一会话，程序不会丢）；两条路都不通就保持原画面
    /// （按原尺寸裁剪显示）—— 用户明确要求拖动时远程不能断开。
    /// </summary>
    private void RequestRefit()
    {
        if (_userRequestedDisconnect || _reconnectPending) return;
        if (WindowState == FormWindowState.Minimized)
        {
            // 最小化态没有可信的客户区（见 Resize 里的注释）：任何一条路径都别据此改分辨率。
            if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", "skip_minimized");
            return;
        }
        if (_systemSizing)
        {
            if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", "skip_dragging sizing");
            return; // 正在系统的尺寸循环里拖边，结束（WM_EXITSIZEMOVE）后再跟随
        }
        if (_connectedSize.IsEmpty)
        {
            if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", "skip_no_session");
            return; // 还没登录完成（_connectedSize 在连接回调里赋值）
        }
        if (SameSize(TargetSize(), _connectedSize, 8))
        {
            IsVisualSettled = true; // 已跟上，取消排队中的请求
            CancelRefit();
            if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", $"already target={TargetSize()} connected={_connectedSize}");
            return;
        }
        IsVisualSettled = false;
        if (_fullscreen && _fsOverlayHwnd != IntPtr.Zero)
        {
            // 覆盖层激活时连接窗本体被 Hide；隐藏窗口上的 WinForms Timer 不再 Tick（10:07 实测
            // CONN_REFIT_REQ 排队后一分钟都没有 CONN_REFIT_TICK），所以全屏 refit 必须立即执行。
            CancelRefit();
            RefitNow();
            if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", $"fullscreen immediate target={TargetSize()} connected={_connectedSize}");
            return;
        }
        QueueRefit();
        if (LayoutDbg) AppLog.Write("CONN_REFIT_REQ", $"queued target={TargetSize()} connected={_connectedSize} pending={_refitPending}");
    }

    /// <summary>
    /// 排一次去抖 refit（Threading.Timer，见字段注释：WinForms.Timer 在这里会十几秒不 Tick）。
    /// 每次重排都换一个新定时器，旧的一次性定时器自然作废。
    /// </summary>
    private void QueueRefit()
    {
        _refitPending = true;
        _refitRequestedAt = Environment.TickCount64;
        _refitDebounce?.Dispose();
        _refitDebounce = new System.Threading.Timer(_ =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || !_refitPending) return;
                    _refitPending = false;
                    _refitDebounce?.Dispose();
                    _refitDebounce = null;
                    if (LayoutDbg) AppLog.Write("CONN_REFIT_TICK", $"debounce elapsed after {Environment.TickCount64 - _refitRequestedAt}ms");
                    RefitNow();
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }, null, RefitDebounceMs, System.Threading.Timeout.Infinite);
    }

    private void CancelRefit()
    {
        _refitPending = false;
        _refitDebounce?.Dispose();
        _refitDebounce = null;
    }

    /// <summary>期望的远端桌面尺寸（= 控件区域物理像素，标签条以下/全屏时整窗，见 LayoutStrip）。
    /// 不乘缩放比：WinForms 的 ClientSize 在 PerMonitorV2 感知下已经是物理像素（本机 144DPI，
    /// 1352x968 就是物理值）；乘 1.5 会请求 2028x1452 塞进 1352x968 的控件，11-29 09:30 实测服务器
    /// 接受该尺寸却一帧画面都不画（底部横带恒 200=黑画布）。元素缩放只由 DesktopScaleFactor 表达，
    /// 远端桌面尺寸与控件物理像素一比一，连接（RdpSession.Apply）与会话内跟随（RefitNow）同一口径。</summary>
    private System.Drawing.Size TargetSize()
    {
        // 真全屏：目标是整块显示器（不是连接窗里那个已被 Hide 的控件尺寸），否则会话只按窗口大小跟。
        if (_fullscreen && _fsOverlayHwnd != IntPtr.Zero)
            return new System.Drawing.Size(_fsOverlayScreen.Width, _fsOverlayScreen.Height);
        return _session?.Control?.ClientSize ?? System.Drawing.Size.Empty;
    }

    private static bool SameSize(System.Drawing.Size a, System.Drawing.Size b, int tolerance) =>
        Math.Abs(a.Width - b.Width) <= tolerance && Math.Abs(a.Height - b.Height) <= tolerance;

    /// <summary>去抖到期：请求服务器把会话改成当前区域尺寸（不断开），再按画面实际是否铺满来校验。</summary>
    private void RefitNow(bool duringDrag = false)
    {
        if (_reconnectPending || (_systemSizing && !duringDrag))
        {
            if (LayoutDbg) AppLog.Write("CONN_REFIT_SKIP", $"reconnectPending={_reconnectPending} sizing={_systemSizing}");
            return;
        }
        var target = TargetSize();
        if (target.IsEmpty || SameSize(target, _connectedSize, 8))
        {
            IsVisualSettled = true;
            if (LayoutDbg) AppLog.Write("CONN_REFIT_SKIP", $"same target={target} connected={_connectedSize}");
            return;
        }
        if (_session.ConnectionState != 1)
        {
            // 正在连接：连上时 Apply 已按当前区域请求过分辨率
            if (LayoutDbg) AppLog.Write("CONN_REFIT_SKIP", $"state={_session.ConnectionState} target={target}");
            return;
        }
        if (_dynresWorks == false && _reconnectAtWorks == false)
        {
            IsVisualSettled = true; // 两条路都不可用：保持原画面裁剪显示，不打扰用户、不断开
            if (LayoutDbg) AppLog.Write("CONN_REFIT_SKIP", $"both_ways_dead target={target} connected={_connectedSize}");
            return;
        }
        var (curW, curH) = _session.SessionSize;
        AppLog.Write("CONN_REFIT",
            $"{curW}x{curH} -> {target.Width}x{target.Height} fullscreen={_fullscreen}");
        // 校验正在跑的时候改分辨率，会把刚协商好的元素缩放弄丢（11-29 实测：150% 连上时横带 57px，
        // 一次会话内改分辨率之后同一档量回 37px，像极了「服务器不认 150%」）。这种画面只许出正结论，
        // 不许据此抬档——见 DecideScaleOutcome 里的 RDP_SCALE_DEFER_REFIT。
        if (_scaleCheck?.Enabled == true)
        {
            _scaleRefitDuringCheck = true;
            _scaleBandLast = -1;
        }
        IsVisualSettled = false;
        _reconnectedAt = false;
        _filledOnce = false;
        if (_dynresWorks != false && !_session.TryChangeResolution(target.Width, target.Height))
        {
            _dynresWorks = false; // 这台服务器不支持该接口；下面靠 Reconnect 或保持裁剪显示
        }
        _dynresPending = target;
        _dynresChecks = 0;
        StartDynResCheck();
    }

    /// <summary>
    /// 校验画面是否跟上了新尺寸：每 1 秒看一次控件的实际绘制结果，最多 6 次。
    /// 判据必须是像素：round86 实测读回的 DesktopWidth 会先于画面更新（读回已是 3840x2160，
    /// 截图里画面仍是上一档尺寸 + 灰底），只凭读回判定会得到假阳性。
    /// 第 3 次仍未铺满且服务器不响应改分辨率时，退到 Reconnect（按新尺寸重新协商、会话保留）。
    /// 最终仍未铺满就保持原画面裁剪显示：仍是一条软件边，也绝不断开（用户明确要求）。
    /// </summary>
    private void StartDynResCheck()
    {
        // 用 Threading.Timer 而不是 WinForms.Timer：全屏时连接窗被缩成 1x1（或 reparent RDP 到覆盖层），
        // Windows 会把发给该窗的 WM_TIMER 节流到 60~90 秒一次（10:24/10:34 实测），导致画面早已铺满
        // 但 _dynresCheck 一直不 Tick，UI_SMOKE_SETTLE_TIMEOUT。Threading.Timer 走线程池，不受 WM_TIMER
        // 节流；回调里用 BeginInvoke（PostMessage，不是 WM_TIMER）把采样搬回 UI 线程。
        StopDynResCheck();
        _dynresCheck = new System.Threading.Timer(_ =>
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed) DynResCheck_Tick(null, EventArgs.Empty);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { } // 句柄在排队期间销毁
        }, null, 1000, 1000);
    }

    private void StopDynResCheck()
    {
        var t = _dynresCheck;
        _dynresCheck = null;
        t?.Dispose();
    }

    private void DynResCheck_Tick(object? sender, EventArgs e)
    {
        if (_session.ConnectionState != 1)
        {
            FinishDynRes($"session={_session.ConnectionState}"); // 连接状态本身变了（例如服务器要求重连）
            return;
        }
        var pictureFills = PictureFillsControl();
        if (pictureFills)
        {
            // Reconnect 之后控件会先继续显示旧画面（真实内容），过一两秒才清空等新帧 —— 单次采样会
            // 把旧画面当成新尺寸已到位（round89：Reconnect 后 1.2s 判 OK，5s 后截图仍是黑画布）。
            // 所以走过 Reconnect 就要求连续两次（间隔 1 秒）都采样到真实内容。
            if (_reconnectedAt && !_filledOnce)
            {
                _filledOnce = true;
                return;
            }
            _dynresWorks = true;
            _connectedSize = _dynresPending;
            IsVisualSettled = true;
            StopDynResCheck();
                AppLog.Write("CONN_DYNRES_OK",
                $"{_dynresPending.Width}x{_dynresPending.Height} checks={_dynresChecks} reconnected={_reconnectedAt}");
            return;
        }
        if (++_dynresChecks >= 3 && !_reconnectedAt && _reconnectAtWorks != false)
        {
            _reconnectedAt = true;
            var status = _session.TryReconnectAt(_dynresPending.Width, _dynresPending.Height);
            _reconnectAtWorks = status == 0;
            if (status != 0) FinishDynRes($"reconnect_status={status}"); // 需要凭据或不支持：不动它，保持当前画面
            return;
        }
        if (_dynresChecks < 6) return;
        FinishDynRes(_reconnectedAt ? "still_not_filled" : "no_dynres");
    }

    /// <summary>结束一次跟随请求：记下服务端真实尺寸（避免反复重发同一个请求），并保持连接不变。</summary>
    private void FinishDynRes(string reason)
    {
        var (w, h) = _session.SessionSize;
        if (w > 0 && h > 0) _connectedSize = new System.Drawing.Size(w, h);
        IsVisualSettled = true; // 画面按原尺寸裁剪显示（或重连失败）：不再等待，也不断开
        StopDynResCheck();
        AppLog.Write("CONN_DYNRES_IGNORED",
            $"asked={_dynresPending.Width}x{_dynresPending.Height} readback={w}x{h} session={_session.ConnectionState} {reason}");
    }

    /// <summary>RDP 控件未绘制区域的颜色（实测该控件把没收到位图的区域画成这个灰底，外部像素探针同判据）。</summary>
    private const int NoDrawRgb = 0xABABAB;

    /// <summary>
    /// 画面是否真的跟上了新尺寸。两种「没跟上」的表现都要认出来：
    /// - 控件没收到更大的位图：多出来的区域画成 171 灰底（round86 那台服务器）；
    /// - 请求被接受但服务器不推新画面：整块画布是纯黑（round87/88 两台服务器都是这样，
    ///   而 Reconnect 之后截图就是真实内容）。
    /// 所以既采样灰底，也统计「接近纯黑」的比例：绝大多数采样点都是纯黑就判定画布没更新。
    /// 真实桌面不会 90% 以上都是纯黑，误判的代价只是一次会话保留的 Reconnect，可以接受。
    /// 采样避开顶部标签条区域（全屏时它是浮层，会把采样点带成蓝色）。
    /// 用 GDI 取屏幕像素：本项目只引用了 System.Drawing.Primitives，没有 Bitmap/Graphics 可用。
    /// </summary>
    private bool PictureFillsControl()
    {
        var ctrl = _session.Control;
        if (!ctrl.IsHandleCreated) return true;
        var r = ctrl.RectangleToScreen(ctrl.ClientRectangle);
        if (r.Width < 64 || r.Height < 64) return true;
        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return true;
        try
        {
            var pts = SamplePoints(r);
            int dark = 0;
            foreach (var p in pts)
            {
                var c = GetPixel(hdc, p.X, p.Y) & 0xFFFFFF; // COLORREF 低位是 0x00BBGGRR
                if (c == NoDrawRgb) return false; // 未绘制的灰底：位图比控件小
                if ((c & 0xFF) <= 24 && ((c >> 8) & 0xFF) <= 24 && ((c >> 16) & 0xFF) <= 24) dark++;
            }
            return dark * 10 < pts.Length * 9; // 几乎整片纯黑 = 服务器没推新画面
        }
        finally { ReleaseDC(IntPtr.Zero, hdc); }
    }

    // 横带探测参数：任务栏这类横带远不到 200px；不足 8px 的多半是壁纸噪声或窗口下缘，不作基准。
    private const int BandMaxHeight = 200;
    private const int BandMinHeight = 8;
    private const int BandColorTolerance = 24;

    /// <summary>
    /// 远端画面底部「同色横带」的高度（物理像素），用来量化界面元素是否真的变大：服务端缩放或
    /// 拉伸兜底生效时，远端任务栏这类横带会按缩放比等比变高。只看比例，与本机 DPI、远端配色无关。
    /// 逐列探测取最大值：任务栏上的图标（开始菜单在左、固定应用在中间、托盘时钟在右）会把落在
    /// 图标上的那一列截短（实测四列同色判据只量到 13px，真实任务栏约 45px），取最大值才接近真实高度。
    /// 返回 -1 表示无法量化（画布未绘制 / 采样落到屏幕外）；返回 BandMaxHeight 表示横带上边界顶到
    /// 探测上限（壁纸这类缓慢渐变的背景会被算成横带），调用方据此降级为「只校验画面是否铺满」。
    /// 与 PictureFillsControl 同理用 GDI 取屏幕像素
    /// （本项目只引用了 System.Drawing.Primitives，没有 Bitmap/Graphics 可用）。
    /// 性能教训（实测）：本机 GDI GetPixel 约 5ms/像素，逐行扫 200 行会把这个探测变成 26 秒并占住
    /// 连接窗口线程（缩放调用因此延迟到断开前才发出），故每列的上边界用「指数扩张 + 二分」定位，
    /// 最多约 4 列 × 16 行 ≈ 0.3 秒（与 PictureFillsControl 同量级）。
    /// </summary>
    private int BottomBandHeight()
    {
        var ctrl = _session.Control;
        if (!ctrl.IsHandleCreated) return -1;
        var r = ctrl.RectangleToScreen(ctrl.ClientRectangle);
        if (r.Width < 320 || r.Height < 320) return -1;
        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return -1;
        try
        {
            // 让出全屏时的浮层标签条；窗口超出屏幕时底部采样会落到屏幕外（GetPixel 取到 CLR_INVALID）
            int top = r.Top + 40;
            int bottom = Math.Min(r.Bottom - 3, SystemInformation.VirtualScreen.Bottom - 3);
            if (bottom <= top) return -1;
            int best = -1;
            for (int i = 0; i < 4; i++) // 20/40/60/80%：避开左右边缘，四列分布总能落在图标之间
            {
                int x = r.Left + r.Width * (20 + i * 20) / 100;
                int h = ColumnBandHeight(hdc, x, bottom, top);
                if (h > best) best = h;
            }
            if (best < 0) return -1;
            // 不足 BandMinHeight 的多半是壁纸噪声或窗口下缘（远短于任何真实任务栏），不足以当基准
            return best >= BandMinHeight ? best : -1;
        }
        finally { ReleaseDC(IntPtr.Zero, hdc); }
    }

    /// <summary>
    /// 单列探测：从底部那一行往上数「与底部同色」的连续行数（逐通道差超过 BandColorTolerance 即算
    /// 横带结束）。指数扩张定位上界再二分精确到 2px，每列约 16 次采样；上界顶到 BandMaxHeight 时按
    /// 上限返回，由调用方识别为「这段同色区不可信」。
    /// </summary>
    private static int ColumnBandHeight(IntPtr hdc, int x, int bottom, int top)
    {
        int baseColor = GetPixel(hdc, x, bottom);
        if (baseColor == unchecked((int)0xFFFFFFFF)) return -1; // 屏幕外取不到像素
        int lo = 0, hi = -1, step = 1;
        while (step <= BandMaxHeight)
        {
            int y = bottom - step;
            if (y <= top || ColorDelta(GetPixel(hdc, x, y), baseColor) > BandColorTolerance)
            {
                hi = step;
                break;
            }
            lo = step;
            step = step == 1 ? 2 : step * 2;
        }
        if (hi < 0) return BandMaxHeight; // 一路上升到上限都没找到边界：按上限返回，调用方据此判「不可信」
        while (hi - lo > 2) // 判据是 15% 的比例，精确到 2px 已足够
        {
            int mid = (lo + hi) / 2;
            int y = bottom - mid;
            if (y > top && ColorDelta(GetPixel(hdc, x, y), baseColor) <= BandColorTolerance) lo = mid;
            else hi = mid;
        }
        return lo + 1;
    }

    /// <summary>两个像素的最大通道差（GetPixel 返回 COLORREF，按通道比较即可，不解释成具体颜色）。</summary>
    private static int ColorDelta(int a, int b)
    {
        int d0 = Math.Abs((a & 0xFF) - (b & 0xFF));
        int d1 = Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF));
        int d2 = Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF));
        return Math.Max(d0, Math.Max(d1, d2));
    }

    /// <summary>
    /// 采样点：6x6 网格（顶边让出浮层标签条的高度）+ 右下角、右中、下中三个最容易暴露
    /// 「位图比控件小」的点（位图偏小时缺的就是右边与下边）。
    /// </summary>
    private static System.Drawing.Point[] SamplePoints(System.Drawing.Rectangle r)
    {
        var pts = new List<System.Drawing.Point>(39);
        int top = r.Top + Math.Min(48, r.Height / 3);
        int h = Math.Max(1, r.Bottom - top);
        for (int iy = 0; iy < 6; iy++)
        {
            for (int ix = 0; ix < 6; ix++)
            {
                pts.Add(new System.Drawing.Point(r.Left + r.Width * (ix + 1) / 7, top + h * (iy + 1) / 7));
            }
        }
        pts.Add(new System.Drawing.Point(r.Right - 6, r.Bottom - 6));
        pts.Add(new System.Drawing.Point(r.Right - 6, r.Top + r.Height / 2));
        pts.Add(new System.Drawing.Point(r.Left + r.Width / 2, r.Bottom - 6));
        return [.. pts];
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDCEx(IntPtr hWnd, IntPtr hrgnClip, uint flags);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetPixel(IntPtr hdc, int nXPos, int nYPos);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>布局诊断开关（环境变量 MGREMOTE_CONN_DEBUG 存在时输出实测坐标到日志）。</summary>
    private static readonly bool LayoutDbg = Environment.GetEnvironmentVariable("MGREMOTE_CONN_DEBUG") is not null;
    /// <summary>拖边探针每次的步长（默认 +50，共 5 步 = 右边缘 +250）；设成负值就是往回收，
    /// 自适应下用来验收「拖小窗口后远端尺寸跟着变小」：日志应出现 CONN_REFIT / CONN_DYNRES_OK，
    /// 且 ScrollBarsVisible 保持 0。</summary>
    private static readonly int LayoutDragDx = int.TryParse(Environment.GetEnvironmentVariable("MGREMOTE_CONN_DRAG_DX"), out var dx) ? dx : 50;
    /// <summary>拖边探针收尾时额外把窗口高度缩短的像素数（0=不动），配合 DX 一次验到横竖两条滚动条。</summary>
    private static readonly int LayoutShrinkH = int.TryParse(Environment.GetEnvironmentVariable("MGREMOTE_CONN_SHRINK_H"), out var sh) ? sh : 0;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT pv, int cb);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    // GetWindow 关系常量（勿与 GW_HWNDNEXT 混淆：GW_CHILD=5，GW_HWNDNEXT=2）
    private const uint GW_CHILD = 5, GW_HWNDNEXT = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint n, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point lpPoint);

    // ===== 自绘调整尺寸循环所需的消息循环 API =====

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int ptX, ptY;
    }

    private const uint PM_REMOVE = 1;

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint msgFilterMin, uint msgFilterMax, uint msgRemove);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point pt);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    /// <summary>诊断：某屏幕坐标实际落在哪个窗口上（类名 + 进程），用于确认注入的输入去向。</summary>
    private static string WindowAtPoint(int x, int y)
    {
        var hwnd = WindowFromPoint(new System.Drawing.Point(x, y));
        if (hwnd == IntPtr.Zero) return "none";
        var sb = new System.Text.StringBuilder(64);
        _ = GetClassName(hwnd, sb, 64);
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        return $"{hwnd}/{sb}/{pid}{(pid == Environment.ProcessId ? "(self)" : "")}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    /// <summary>发送绝对坐标的鼠标输入（绝对值按主屏尺寸归一到 0..65535）。返回注入的事件数。</summary>
    private static uint SendMouse(int x, int y, uint flags)
    {
        var b = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
        var input = new INPUT
        {
            type = 0, // INPUT_MOUSE
            mi = new MOUSEINPUT
            {
                dx = (int)((x - b.Left) * 65535.0 / Math.Max(1, b.Width - 1)),
                dy = (int)((y - b.Top) * 65535.0 / Math.Max(1, b.Height - 1)),
                dwFlags = flags | ((flags & 0x0001) != 0 ? 0x8000u : 0u) // MOVE 时按绝对坐标解释
            }
        };
        uint n = SendInput(1, [input], Marshal.SizeOf<INPUT>());
        if (n == 0) AppLog.Write("CONN_DRAG_DBG", $"send_input_fail flags=0x{flags:X} err={Marshal.GetLastWin32Error()} cbSize={Marshal.SizeOf<INPUT>()}");
        return n;
    }

    /// <summary>当前光标位置（诊断：验证输入注入是否真的生效）。</summary>
    private static string CursorNow() =>
        GetCursorPos(out var p) ? $"({p.X},{p.Y})" : "get_cursor_fail";

    /// <summary>
    /// 拖边自检（仅 MGREMOTE_CONN_DEBUG 下执行），模仿真实用户的拖法：
    /// - MGREMOTE_CONN_DRAG_SEQ="-100:5000,+50:2000,-600:3000"：在右边缘中点按下后按「位移:停顿ms」
    ///   逐步移动（停顿用来验证停顿期间边界不自己变、恢复移动还能接着拖），松手后再在当前边缘
    ///   连续重按 3 次（每次都先松手再按）—— 用户报的「第二下窗口锁死」就是这么试出来的。
    /// - MGREMOTE_CONN_DRAG_DX=±N：旧的 5 步 *N 单段拖动；MGREMOTE_CONN_DRAG_AGAIN 等价于只跑重按。
    /// 每一步/每一次重按都打 CONN_DRAG_STEP / CONN_DRAG_PRESS，dw/dh 为该步之后的窗口尺寸变化。
    /// </summary>
    public void ProbeEdgeResize()
    {
        if (!LayoutDbg || WindowState != FormWindowState.Normal || _fullscreen) return;
        // 自检「指定分辨率下最大化/全屏失效」：真的点一次按钮，看是否只写 SKIP 日志、窗口尺寸不变
        if (Environment.GetEnvironmentVariable("MGREMOTE_CONN_CLICK_CAPTION") is not null)
        {
            var b0 = Bounds;
            _btnMax.PerformClick();
            var bMid = Bounds;
            _btnFullscreen.PerformClick();
            AppLog.Write("CONN_CLICK_CAPTION",
                $"{ConnectionId} before={b0} afterMax={bMid} afterFull={Bounds}");
            // 用户报的第 5 张图是「退出全屏、取消最大化之后」的普通窗口顶栏，所以这里把同一条路走回原状：
            // 退出全屏（回到进入前的 Maximized）→ 再点一次最大化按钮回 Normal。
            // Before/After 必须走同一条路径，否则两张截图不可比。
            _btnFullscreen.PerformClick();
            var bOut = Bounds;
            if (WindowState == FormWindowState.Maximized) _btnMax.PerformClick();
            AppLog.Write("CONN_CLICK_CAPTION_END",
                $"{ConnectionId} afterExitFull={bOut} afterRestore={Bounds} state={WindowState} " +
                $"screenTop={PointToScreen(System.Drawing.Point.Empty)} client={RealClientSize()} " +
                $"style={GetWindowLong(Handle, GWL_STYLE):X}");
        }
        // 先确保自己在前台：主界面窗口若覆盖右边缘，注入的鼠标输入会落到主窗口上（round67/68 实测）
        TopMost = true;
        TopMost = false;
        Activate();
        var before = Bounds;
        int edge = EdgeBandPx();
        int x = before.Right - Math.Max(2, edge / 2);      // 右边缘落在自绘的抓取带里
        int y = before.Top + Math.Max(edge + 60, before.Height / 2);
        AppLog.Write("CONN_DRAG_DBG",
            $"{ConnectionId} start before={before} pt=({x},{y}) edge={edge} client={RealClientSize()} bars={ScrollBarState()}");
        IsDragProbeRunning = true;
        if (Environment.GetEnvironmentVariable("MGREMOTE_CONN_DRAG_AGAIN") is not null) { Repress(0, 3, x, y); return; }
        var steps = ParseDragSeq();
        SendMouse(x, y, 0x0001 /*MOVE*/ | 0x8000 /*ABS*/);
        SendMouse(x, y, 0x0002 /*LEFTDOWN*/); // 命中码/尺寸循环全部由系统给
        int i = 0, total = 0;
        var t = new System.Windows.Forms.Timer { Interval = Math.Max(250, steps[0].Pause) };
        t.Tick += (_, _) =>
        {
            if (i < steps.Count)
            {
                var (dx, pause) = steps[i];
                total += dx;
                int nx = x + total;
                SendMouse(nx, y, 0x0001 /*MOVE*/ | 0x8000 /*ABS*/);
                AppLog.Write("CONN_DRAG_STEP",
                    $"{ConnectionId} seq={i} want={dx} total={total} cursor={CursorNow()} bounds={Bounds} " +
                    $"dw={Bounds.Width - before.Width} dh={Bounds.Height - before.Height} sizing={_systemSizing} bars={ScrollBarState()}");
                t.Interval = pause;
                i++;
                return;
            }
            t.Stop();
            SendMouse(x + total, y, 0x0004 /*LEFTUP*/);
            AppLog.Write("CONN_DRAG_SEQ",
                $"{ConnectionId} released dw={Bounds.Width - before.Width} dh={Bounds.Height - before.Height} " +
                $"bounds={Bounds} session={_session.SessionSize} bars={ScrollBarState()}");
            if (LayoutShrinkH > 0)
            {
                // 再缩短高度：自适应下远端尺寸应跟着变小（右/下不出滚动条），同时验证上下边缘的
                // 拖拽不受顶部标签条影响——标签条只吃客户区顶部那 34px，不接管 resize。
                // 必须等 WM_EXITSIZEMOVE（系统尺寸循环收尾）之后再改：03:04 实测在循环里改 Bounds
                // 会被循环结束时按循环记的旧矩形覆盖回去（缩掉的 500px 又变回 1136）。
                var th = new System.Windows.Forms.Timer { Interval = 600 };
                th.Tick += (_, _) =>
                {
                    th.Stop();
                    var h0 = Bounds;
                    Bounds = System.Drawing.Rectangle.FromLTRB(h0.Left, h0.Top, h0.Right,
                        Math.Max(h0.Top + MinWindowH, h0.Bottom - LayoutShrinkH));
                    AppLog.Write("CONN_DRAG_SHRINKH",
                        $"{ConnectionId} want=-{LayoutShrinkH} from={h0.Size} bounds={Bounds} sizing={_systemSizing} " +
                        $"session={_session.SessionSize} bars={ScrollBarState()}");
                    Repress(0, 3, x, y); // 缩完高度再做连续重按，滚动条状态一并取证
                };
                th.Start();
                return;
            }
            Repress(0, 3, x, y); // 松手后连续再按 3 次：第二下起就拖不动的话，这里会 dw=0
        };
        t.Start();

        void Repress(int round, int rounds, int probeX, int probeY)
        {
            var ag = Bounds;
            int edge = EdgeBandPx();
            int ax = ag.Right - Math.Max(2, edge / 2);
            int ay = ag.Top + Math.Max(edge + 60, ag.Height / 2);
            if (round == 0) AppLog.Write("CONN_DRAG_PRESS", $"{ConnectionId} begin bounds={ag} pt=({ax},{ay}) was=({probeX},{probeY})");
            SendMouse(ax, ay, 0x0001 /*MOVE*/ | 0x8000);
            SendMouse(ax, ay, 0x0002 /*LEFTDOWN*/);
            var tp = new System.Windows.Forms.Timer { Interval = 500 };
            int st = 0;
            tp.Tick += (_, _) =>
            {
                st++;
                if (st == 1) { SendMouse(ax - 90, ay, 0x0001 | 0x8000); return; }   // 先真拖一段
                if (st == 2) { SendMouse(ax - 90, ay, 0x0004 /*LEFTUP*/); return; } // 再松手
                tp.Stop();
                AppLog.Write("CONN_DRAG_PRESS",
                    $"{ConnectionId} n={round} start={ag} shrink={ag.Width - Bounds.Width} dw={Bounds.Width - ag.Width} " +
                    $"bounds={Bounds} sizing={_systemSizing} session={_session.SessionSize} bars={ScrollBarState()}");
                if (round + 1 >= rounds)
                {
                    AppLog.Write("CONN_DRAG_SEQ", $"{ConnectionId} repress_done bounds={Bounds} bars={ScrollBarState()}");
                    FinishDragProbe();
                    return;
                }
                var tn = new System.Windows.Forms.Timer { Interval = 500 };
                tn.Tick += (_, _) => { tn.Stop(); Repress(round + 1, rounds, probeX, probeY); };
                tn.Start();
            };
            tp.Start();
        }
    }

    /// <summary>
    /// 拖边自检的收尾，继续取证用户另外两种常见操作（都要求做完才算探针结束，见 IsDragProbeRunning）：
    /// - MGREMOTE_CONN_MAXIMIZE：最大化 → 等自适应跟随 → 还原（最大化时客户区必须正好等于显示器工作区）；
    /// - MGREMOTE_CONN_MOVE：按住标签条（自绘标题栏）拖动窗口，验证窗口跟着鼠标走、尺寸不变。
    /// </summary>
    private void FinishDragProbe()
    {
        if (Environment.GetEnvironmentVariable("MGREMOTE_CONN_MAXIMIZE") is not null)
        {
            ProbeMaximizeRestore(() => ProbeOrFree());
            return;
        }
        ProbeOrFree();

        void ProbeOrFree()
        {
            if (Environment.GetEnvironmentVariable("MGREMOTE_CONN_MOVE") is not null)
            {
                ProbeCaptionMove(() => IsDragProbeRunning = false);
                return;
            }
            IsDragProbeRunning = false;
        }
    }

    /// <summary>最大化/还原取证：最大化后客户区必须正好等于工作区（任务栏不被盖住），且会话尺寸要
    /// 跟到新的客户区尺寸（日志 CONN_REFIT / CONN_DYNRES_OK、ScrollBarsVisible 保持 0），随后还原回原尺寸。</summary>
    private void ProbeMaximizeRestore(Action done)
    {
        var work = (System.Windows.Forms.Screen.FromControl(this).WorkingArea).Size;
        var before = RealClientSize();
        AppLog.Write("CONN_MAX_PROBE", $"{ConnectionId} begin client={before} work={work} res={_profile.Resolution} state={WindowState}");
        WindowState = FormWindowState.Maximized;
        var t1 = new System.Windows.Forms.Timer { Interval = 2000 };
        t1.Tick += (_, _) =>
        {
            t1.Stop();
            var c = RealClientSize();
            AppLog.Write("CONN_MAX_PROBE",
                $"{ConnectionId} maximized client={c} work={work} " +
                $"exact={(c.Width == work.Width && c.Height == work.Height)} " +
                $"win={Bounds} bars={ScrollBarState()} session={_session?.SessionSize}");
            var t2 = new System.Windows.Forms.Timer { Interval = 7000 }; // 自适应要等会话内改分辨率落地
            t2.Tick += (_, _) =>
            {
                t2.Stop();
                AppLog.Write("CONN_MAX_PROBE",
                    $"{ConnectionId} after_fit client={RealClientSize()} session={_session?.SessionSize} " +
                    $"visual={IsVisualSettled} bars={ScrollBarState()}");
                WindowState = FormWindowState.Normal;
                var t3 = new System.Windows.Forms.Timer { Interval = 3000 };
                t3.Tick += (_, _) =>
                {
                    t3.Stop();
                    AppLog.Write("CONN_MAX_PROBE",
                        $"{ConnectionId} restored client={RealClientSize()} win={Bounds} session={_session?.SessionSize} bars={ScrollBarState()}");
                    done();
                };
                t3.Start();
            };
            t2.Start();
        };
        t1.Start();
    }

    /// <summary>按住标签条拖动窗口。注入鼠标事件在后台线程做：标签条按下后 WinForms 会
    /// SendMessage(WM_NCLBUTTONDOWN, HTCAPTION) 进系统的移动模态循环（见 StripDrag_MouseDown），
    /// UI 线程被占住，用 UI 定时器分步就会被拖慢或卡住；SendInput 与线程无关，读窗口矩形用 Win32 也安全。</summary>
    private void ProbeCaptionMove(Action done)
    {
        var pt = PointToScreen(new System.Drawing.Point(Math.Max(80, ClientSize.Width / 2), 12));
        var start = default(RECT);
        _ = GetWindowRect(Handle, out start);
        var steps = new (int Dx, int Dy, int Pause)[] { (80, 50, 400), (220, 130, 700), (-70, 40, 500) };
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            SendMouse(pt.X, pt.Y, 0x0001); // 先移到标签条上
            System.Threading.Thread.Sleep(120);
            SendMouse(pt.X, pt.Y, 0x0002); // 左键按下
            var mid = new RECT();
            _ = GetWindowRect(Handle, out mid);
            AppLog.Write("CONN_MOVE_PROBE",
                $"{ConnectionId} pressed pt={pt} win=({mid.left},{mid.top},{mid.right},{mid.bottom}) start=({start.left},{start.top}) sizing={_systemSizing}");
            int cx = pt.X, cy = pt.Y;
            foreach (var (dx, dy, pause) in steps)
            {
                cx += dx; cy += dy;
                SendMouse(cx, cy, 0x0001);
                System.Threading.Thread.Sleep(pause);
                var cur = new RECT();
                _ = GetWindowRect(Handle, out cur);
                AppLog.Write("CONN_MOVE_PROBE",
                    $"{ConnectionId} drag by=({dx},{dy}) cursor=({cx},{cy}) win=({cur.left},{cur.top},{cur.right},{cur.bottom}) " +
                    $"moved=({cur.left - start.left},{cur.top - start.top}) size=({cur.right - cur.left},{cur.bottom - cur.top})");
            }
            SendMouse(cx, cy, 0x0004); // 松手：移动循环结束
            System.Threading.Thread.Sleep(700);
            var fin = new RECT();
            _ = GetWindowRect(Handle, out fin);
            _ = BeginInvoke(new Action(() =>
            {
                AppLog.Write("CONN_MOVE_PROBE",
                    $"{ConnectionId} released win=({fin.left},{fin.top},{fin.right},{fin.bottom}) " +
                    $"movedTotal=({fin.left - start.left},{fin.top - start.top}) client={RealClientSize()} sizing={_systemSizing}");
                done();
            }));
        });
    }

    /// <summary>解析 MGREMOTE_CONN_DRAG_SEQ（「位移:停顿ms」逗号分隔）；没配就用旧的 5 步 *DX。</summary>
    private static List<(int Dx, int Pause)> ParseDragSeq()
    {
        var steps = new List<(int, int)>();
        if (Environment.GetEnvironmentVariable("MGREMOTE_CONN_DRAG_SEQ") is { Length: > 0 } seq)
        {
            foreach (var part in seq.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pieces = part.Split(':', 2);
                if (!int.TryParse(pieces[0], out int dx)) continue;
                int pause = pieces.Length > 1 && int.TryParse(pieces[1], out int p) ? Math.Clamp(p, 100, 30000) : 600;
                steps.Add((dx, pause));
            }
        }
        if (steps.Count == 0)
            for (int i = 0; i < 5; i++) steps.Add((LayoutDragDx, 150));
        return steps;
    }

    /// <summary>诊断用：控件滚动条状态（仅连接后可读，未连接时返回 n/a）。</summary>
    private string ScrollBarState()
    {
        string ctrl = _session?.ConnectionState == 1 ? _session.ScrollBarsVisible() : "n/a";
        return "ctrl:" + ctrl;
    }

    private void LogLayoutProbe(string tag)
    {
        try
        {
            var r = default(RECT);
            int hr = DwmGetWindowAttribute(Handle, 9, out r, Marshal.SizeOf<RECT>()); // DWMWA_EXTENDED_FRAME_BOUNDS
            var rdp = _session?.Control;
            AppLog.Write("CONN_LAYOUT_DBG",
                $"{tag} win={Bounds} client={RealClientSize()} winClient={ClientSize} edge={EdgeBandPx()} loc={Location} dpi={DeviceDpi} state={WindowState} " +
                $"dwmFrame=({r.left},{r.top},{r.right},{r.bottom}) hr={hr} " +
                $"strip=({_strip.Location},{_strip.Size}) vis={_strip.Visible} " +
                $"tab=({_tab.Location},{_tab.Size}) " +
                $"rdp={(rdp is null ? "null" : $"({rdp.Location},{rdp.Size})")} " +
                $"res={_profile.Resolution} session={_session?.SessionSize} scrollbars={ScrollBarState()} " +
                $"clientTopScreen={PointToScreen(System.Drawing.Point.Empty)}");
            if (rdp is not null) ProbeEdgeHits(rdp.Handle);
        }
        catch (Exception ex)
        {
            AppLog.Write("CONN_LAYOUT_DBG_FAIL", ex.Message);
        }
    }

    /// <summary>
    /// 边缘命中自检（仅诊断）：向窗口本身与 RDP 子窗口发 WM_NCHITTEST，验证自绘边缘拖拽
    /// 是否对二者都生效。期望边缘点返回 10/11/15/16/17（HTLEFT/HTRIGHT/HTBOTTOM/…），
    /// 内部点返回 1（HTCLIENT）；若 RDP 侧边缘点仍为 1，说明 ActiveX 更深层吞掉了命中。
    /// </summary>
    private void ProbeEdgeHits(IntPtr rdpHwnd)
    {
        try
        {
            var b = Bounds;
            var probes = new (string Name, int X, int Y)[]
            {
                ("right", b.Right - 5, b.Top + b.Height / 2),
                ("left", b.Left + 5, b.Top + b.Height / 2),
                ("bottom", b.Left + b.Width / 2, b.Bottom - 5),
                ("inside", b.Left + b.Width / 2, b.Top + 200),
                ("top_edge", b.Left + b.Width / 2, b.Top + 2),
                ("top_above", b.Left + b.Width / 2, b.Top - 3),
                ("top_band", b.Left + b.Width / 2, b.Top + 9),
            };
            string line = "";
            var child = GetWindow(rdpHwnd, GW_CHILD); // ActiveX 内部渲染窗口：真实鼠标命中落点
            foreach (var (name, x, y) in probes)
            {
                IntPtr lp = (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
                long hitForm = SendMessage(Handle, 0x0084, IntPtr.Zero, lp).ToInt64();
                long hitRdp = rdpHwnd == IntPtr.Zero ? -999 : SendMessage(rdpHwnd, 0x0084, IntPtr.Zero, lp).ToInt64();
                long hitChild = child == IntPtr.Zero ? -999 : SendMessage(child, 0x0084, IntPtr.Zero, lp).ToInt64();
                line += $"{name}{{form={hitForm},rdp={hitRdp},child={hitChild}}} ";
            }
            AppLog.Write("CONN_HITTEST_DBG", line + $"rdpChild={child} edge={EdgeBandPx()}");
        }
        catch (Exception ex)
        {
            AppLog.Write("CONN_HITTEST_DBG_FAIL", ex.Message);
        }
    }

    /// <summary>
    /// 子窗口命中钩子：ActiveX（mstscax）的内部渲染窗会吞掉鼠标命中，所以把窗口树里每个句柄都子类化一份，
    /// 命中落在自绘抓取带里时改成 HTLEFT/HTRIGHT/HTBOTTOM[…]（系统才会按边框处理），
    /// 左键按下就直接进自绘的尺寸循环（不依赖系统尺寸模态，系统在这类子窗口上起不来）。
    /// </summary>
    private sealed class EdgeResizeHook : NativeWindow
    {
        private const int WM_NCHITTEST = 0x0084, WM_LBUTTONDOWN = 0x0201, WM_NCLBUTTONDOWN = 0x00A1, WM_SETCURSOR = 0x0020;
        private readonly ConnectionForm _owner;
        private int _hitLogCount;
        private int _cursorLogCount;

        public EdgeResizeHook(ConnectionForm owner) => _owner = owner;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_NCHITTEST)
            {
                if (m.Result.ToInt32() != 1 /* HTCLIENT */) return;
                var hit = _owner.EdgeHitTest(ScreenPointFromLParam(m.LParam));
                if (hit is null) return;
                m.Result = hit.Value;
                if (LayoutDbg && ++_hitLogCount <= 10)
                    AppLog.Write("CONN_EDGE_HIT", $"{_owner.ConnectionId} hwnd={Handle} code={hit}");
            }
            else if (m.Msg == WM_NCLBUTTONDOWN)
            {
                int code = m.WParam.ToInt32();
                if (code is not (HTLEFT or HTRIGHT or HTBOTTOM or HTBOTTOMLEFT or HTBOTTOMRIGHT)) return;
                if (LayoutDbg) AppLog.Write("CONN_EDGE_NCL", $"{_owner.ConnectionId} hwnd={Handle} code={code}");
                _ = ReleaseCapture();
                _owner.RunEdgeResizeLoop(code);
                m.Result = IntPtr.Zero;
            }
            else if (m.Msg == WM_SETCURSOR)
            {
                // mstscax 的内部渲染窗收到 WM_SETCURSOR 会把光标设成箭头，窗体自身的分支管不到这里，
                // 于是光标停在边上不变成拖动形状（11-29 用户实测）。命中自绘抓取带就在这里改回来。
                if (_owner._resizeHit != 0)
                {
                    Cursor.Current = CursorForHit(_owner._resizeHit);
                    m.Result = (IntPtr)1;
                    return;
                }
                var band = _owner.EdgeHitTest(Cursor.Position);
                if (band is null) return;
                if (LayoutDbg && ++_cursorLogCount <= 12)
                    AppLog.Write("CONN_EDGE_CURSOR", $"{_owner.ConnectionId} hwnd={Handle} code={band.Value.ToInt32()} pt={Cursor.Position}");
                Cursor.Current = CursorForHit(band.Value.ToInt32());
                m.Result = (IntPtr)1;
            }
            else if (m.Msg == WM_LBUTTONDOWN)
            {
                var screen = Cursor.Position;
                var hit = _owner.EdgeHitTest(screen);
                if (hit is null) return;
                if (LayoutDbg) AppLog.Write("CONN_EDGE_DOWN", $"{_owner.ConnectionId} hwnd={Handle} hit={hit} pt={screen}");
                _ = ReleaseCapture();
                _owner.RunEdgeResizeLoop(hit.Value.ToInt32());
                m.Result = IntPtr.Zero;
            }
        }
    }

}

/// <summary>浅色菜单配色（ContextMenuStrip/ToolStrip 的 ProfessionalColorTable 定制）。</summary>
internal sealed class LightToolStripColors : ProfessionalColorTable
{
    private static readonly Color Bg = Color.FromArgb(255, 255, 255);
    private static readonly Color Line = Color.FromArgb(229, 230, 235);
    private static readonly Color Hover = Color.FromArgb(235, 241, 251);
    private static readonly Color Blue = Color.FromArgb(47, 129, 247);

    public override Color ToolStripGradientBegin => Bg;
    public override Color ToolStripGradientMiddle => Bg;
    public override Color ToolStripGradientEnd => Bg;
    public override Color ToolStripBorder => Line;
    public override Color MenuBorder => Line;
    public override Color MenuItemBorder => Blue;
    public override Color MenuItemSelected => Hover;
    public override Color MenuItemSelectedGradientBegin => Hover;
    public override Color MenuItemSelectedGradientEnd => Hover;
    public override Color MenuItemPressedGradientBegin => Bg;
    public override Color MenuItemPressedGradientEnd => Bg;
    public override Color MenuStripGradientBegin => Bg;
    public override Color MenuStripGradientEnd => Bg;
    public override Color ToolStripDropDownBackground => Bg;
    public override Color ImageMarginGradientBegin => Bg;
    public override Color ImageMarginGradientMiddle => Bg;
    public override Color ImageMarginGradientEnd => Bg;
    public override Color ButtonPressedHighlight => Hover;
    public override Color ButtonCheckedHighlight => Hover;
    public override Color ButtonPressedBorder => Blue;
    public override Color ButtonSelectedBorder => Blue;
    public override Color ButtonSelectedHighlight => Hover;
    public override Color ButtonSelectedGradientBegin => Hover;
    public override Color ButtonSelectedGradientEnd => Hover;
    public override Color ButtonPressedGradientBegin => Line;
    public override Color ButtonPressedGradientEnd => Line;
    public override Color SeparatorDark => Line;
    public override Color SeparatorLight => Line;
    public override Color ToolStripPanelGradientBegin => Bg;
    public override Color ToolStripPanelGradientEnd => Bg;
    public override Color StatusStripGradientBegin => Bg;
    public override Color StatusStripGradientEnd => Bg;
}
