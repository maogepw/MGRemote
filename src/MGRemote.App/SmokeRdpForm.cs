using System.Windows.Forms;
using MGRemote.App.Rdp;
using MGRemote.App.Services;
using MGRemote.Core.Models;

namespace MGRemote.App;

/// <summary>
/// S3 smoke 验收窗口：独立顶层窗口承载 RDP 控件，直连目标主机并记录事件。
/// 实测（见 S3 对照实验实测）：RDP 控件的连接只在 WinForms 消息循环
/// （Application.Run）下推进，WPF Dispatcher 消息循环下 Connect 不发起连接，
/// 故本窗口由 App 构造函数以 System.Windows.Forms.Application.Run(form) 驱动
/// （与 1remote 的连接窗口架构一致）。
/// 登录完成 → 截图（可选）→ SMOKE_OK → 退出码 0；致命错误/超时 → SMOKE_FAIL → 退出码 1。
/// 退出码经 PendingExitCode 交由 App（WPF 侧）转发为进程退出码。
/// </summary>
public sealed class SmokeRdpForm : Form
{
    private readonly RdpSession _session = new();
    private readonly ConnectionProfile _profile;
    private readonly string? _screenshotPath;
    private readonly int _exitAfterMs;
    private readonly System.Windows.Forms.Timer _timeoutTimer;
    private bool _finished;
    private bool _connectStarted;

    /// <summary>收尾退出码（0=登录成功，1=失败/超时），由 App 转发为进程退出码。</summary>
    public int? PendingExitCode { get; private set; }

    public SmokeRdpForm(ConnectionProfile profile, string? screenshotPath, int exitAfterMs)
    {
        _profile = profile;
        _screenshotPath = screenshotPath;
        _exitAfterMs = Math.Max(1000, exitAfterMs);
        Text = "MGRemote Smoke RDP";
        Icon = AppIcon.WinForms;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(80, 60);
        ClientSize = new System.Drawing.Size(1280, 800);
        ShowInTaskbar = true;

        var control = _session.Control;
        control.Dock = DockStyle.Fill;
        Controls.Add(control);

        _session.Connecting += () => AppLog.Write("ON_CONNECTING", profile.Host);
        _session.Connected += () => AppLog.Write("ON_CONNECTED", $"{profile.Host}:{profile.Port}");
        _session.LoginComplete += OnLoginComplete;
        _session.Disconnected += code => AppLog.Write("ON_DISCONNECTED", $"code={code}");
        _session.FatalError += code => Fail("FATAL_ERROR", code);
        _session.LogonError += code => AppLog.Write("ON_LOGON_ERROR", $"code=0x{code:X}");

        // 与探针一致：Form 显示（控件就地激活完成）后立即连接
        Shown += (_, _) =>
        {
            AppLog.Write("RDP_WINDOW_SHOWN", $"{profile.Host}:{profile.Port}");
            _timeoutTimer.Start();
            StartConnect();
        };
        FormClosing += (_, _) =>
        {
            _timeoutTimer.Stop();
            _session.Disconnect();
            _session.Dispose(); // 停止代理桥（S5，幂等）
        };

        // 超时兜底：到时仍未登录成功则截图取证并以 1 收尾
        _timeoutTimer = new System.Windows.Forms.Timer { Interval = _exitAfterMs };
        _timeoutTimer.Tick += (_, _) =>
        {
            _timeoutTimer.Stop();
            AppLog.Write("SMOKE_TIMEOUT", $"after={_exitAfterMs}ms");
            // 取证：超时时刻截图，用于判断控件显示的是对话框、错误文本还是空白
            if (!string.IsNullOrEmpty(_screenshotPath))
            {
                try
                {
                    ScreenCapture.ToFile(_screenshotPath);
                    AppLog.Write("SMOKE_TIMEOUT_SCREENSHOT", _screenshotPath);
                }
                catch (Exception ex)
                {
                    AppLog.Write("SMOKE_TIMEOUT_SCREENSHOT_FAIL", ex.Message);
                }
            }
            Finish(1);
        };
    }

    private void StartConnect()
    {
        if (_connectStarted) return;
        _connectStarted = true;
        try
        {
            _profile.SystemScalePercent = Services.ScreenScale.SystemPercent; // 跟随本机（缩放比 0）时也要有值可协商
            _session.Apply(_profile);
            _session.Connect();
            AppLog.Write("RDP_CONNECT_CALLED", $"ok client={_session.Control.ClientSize.Width}x{_session.Control.ClientSize.Height}");
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_CONNECT_EXCEPTION", ex.Message);
            Fail("CONNECT_EXCEPTION", 0);
        }
    }

    private void OnLoginComplete()
    {
        AppLog.Write("ON_LOGIN_COMPLETE", "ok");
        // 登录完成后远端画面还需短暂时间渲染首帧，延迟 3 秒再截图（验收要求截图可见远端桌面）
        var t = new System.Windows.Forms.Timer { Interval = 3000 };
        t.Tick += (_, _) =>
        {
            t.Stop();
            t.Dispose();
            CaptureAndPass();
        };
        t.Start();
    }

    private void CaptureAndPass()
    {
        if (_finished) return;
        if (!string.IsNullOrEmpty(_screenshotPath))
        {
            try
            {
                ScreenCapture.ToFile(_screenshotPath);
                AppLog.Write("SMOKE_SCREENSHOT", _screenshotPath);
            }
            catch (Exception ex)
            {
                AppLog.Write("SMOKE_SCREENSHOT_FAIL", ex.Message);
            }
        }
        AppLog.Write("SMOKE_OK", "rdp-login-complete");
        Finish(0);
    }

    private void Fail(string tag, int code)
    {
        AppLog.Write(tag, $"code={code}");
        AppLog.Write("SMOKE_FAIL", tag);
        Finish(1);
    }

    private void Finish(int exitCode)
    {
        if (_finished) return;
        _finished = true;
        _timeoutTimer.Stop();
        PendingExitCode = exitCode;
        // 关闭窗口使 Application.Run 返回，App 读取 PendingExitCode 转发进程退出码。
        // BeginInvoke 而非直接 Close：Finish 可能在控件内部模态泵中被调用。
        BeginInvoke(new Action(Close));
    }
}
