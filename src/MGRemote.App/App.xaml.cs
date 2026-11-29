using System.Windows;
using System.Windows.Threading;
using MGRemote.App.Services;
using MGRemote.Core.Models;
using MGRemote.Core.Net;

namespace MGRemote.App;

/// <summary>
/// App 入口：解析命令行（smoke 验收模式），创建主窗口。
/// smoke 模式用于自动化验收：启动外壳/连接 RDP，写日志，到时自动退出。
/// </summary>
public partial class App : System.Windows.Application
{
    /// <summary>ui-smoke 测试连接固定 Id（重复运行时更新同一连接，不累积）。</summary>
    private const string UiSmokeProfileId = "ui-smoke-test";

    private bool _rdpSmokeMode;

    public App()
    {
        var args = Environment.GetCommandLineArgs();
        var tail = args.Length > 1 ? args[1..] : Array.Empty<string>();
        var parsed = CommandLine.Parse(tail);
        AppLog.Init(parsed.LogPath);
        AppLog.Write("APP_START", $"pid={Environment.ProcessId} args=[{string.Join(' ', tail)}]");

        // 全局异常兜底：崩溃前落盘，便于 smoke 定位（构造函数注册，覆盖所有模式）
        DispatcherUnhandledException += (_, ex) =>
        {
            AppLog.Write("UNHANDLED_DISPATCHER", ex.Exception.ToString());
            ex.Handled = false;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            AppLog.Write("UNHANDLED_DOMAIN", ex.ExceptionObject?.ToString() ?? "null");
        };

        if (parsed.Smoke is { Enabled: true } smoke && !string.IsNullOrEmpty(smoke.Host))
        {
            // 实测（S3 对照实验，见 S3 对照实验实测）：RDP ActiveX 控件的连接只在
            // WinForms 消息循环（Application.Run）下推进；在 WPF Dispatcher 消息循环下
            // （无论窗口何时创建/Show：OnStartup 内、Loaded 优先级、Run 之前均实测失败），
            // Connect 立即返回或永久阻塞在控件内部模态泵，Connected 恒 0。
            // 故 rdp-smoke 在构造函数内以纯 WinForms 消息循环运行连接窗口（与探针成功
            // 配置完全一致）。注意：该消息循环会泵动 WPF 启动操作使 OnStartup 提前执行
            // （此时 App.xaml 资源尚未加载），_rdpSmokeMode 标志用于抑制其创建主窗口；
            // 循环结束后直接 Environment.Exit 收尾，WPF 不再参与。
            _rdpSmokeMode = true;
            AppLog.Write("SMOKE_TARGET", $"{smoke.Host}:{smoke.Port} proxy={smoke.Proxy ?? "-"}");
            var profile = new Core.Models.ConnectionProfile
            {
                Name = "smoke",
                Host = smoke.Host,
                Port = smoke.Port,
                UserName = smoke.User ?? "",
                Password = smoke.Pass ?? "",
                VerifyServerCertificate = false
            };
            // S5：--proxy http://… / socks5://… 写入连接配置（RdpSession.Apply 据此启动代理桥）
            if (!string.IsNullOrEmpty(smoke.Proxy))
            {
                if (ProxyUrl.TryParse(smoke.Proxy, out var pm, out var pc))
                {
                    profile.ProxyMode = pm;
                    profile.Proxy = pc;
                }
                else
                {
                    AppLog.Write("PROXY_URL_BAD", smoke.Proxy);
                }
            }
            int code;
            try
            {
                var form = new SmokeRdpForm(profile, smoke.ScreenshotPath, smoke.ExitAfterMs);
                System.Windows.Forms.Application.Run(form);
                code = form.PendingExitCode ?? 1; // 未走完流程（如手动关窗）视为失败
            }
            catch (Exception ex)
            {
                AppLog.Write("RDP_WINDOW_EXCEPTION", ex.ToString());
                code = 1;
            }
            AppLog.Write("SMOKE_RDP_LOOP_EXIT", $"code={code}");
            Environment.Exit(code);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (_rdpSmokeMode)
        {
            // rdp-smoke 已在构造函数内收尾（见构造函数注释），此处可能在其消息循环中被提前触发
            AppLog.Write("ONSTARTUP_SKIPPED", "rdp-smoke");
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
        AppLog.Write("WINDOW_SHOWN", "main");

        var parsed = CommandLine.Parse(e.Args);
        if (parsed.UiSmoke is { } ui)
        {
            RunUiSmoke(win, ui);
            return;
        }

        if (parsed.Smoke is { Enabled: true } shellSmoke)
        {
            // S1 阶段：仅验证外壳可启动，到时正常退出（0）
            AppLog.Write("SMOKE_OK", "shell");
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(500, shellSmoke.ExitAfterMs))
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                AppLog.Write("SMOKE_EXIT", $"after={shellSmoke.ExitAfterMs}ms");
                Shutdown(0);
            };
            timer.Start();
        }
    }

    /// <summary>
    /// S4 UI 验收流程（--ui-smoke）：程序化新建测试连接 → 双击等效地打开独立连接窗口 →
    /// 状态到达「已连接」后全屏截图（同时包含主界面与独立窗口）→ 程序化断开 →
    /// 窗口关闭且状态到达「已断开」后再次截图 → UI_SMOKE_OK 退出码 0；超时失败退出码 1。
    /// </summary>
    private void RunUiSmoke(MainWindow win, UiSmokeOptions o)
    {
        var store = new Core.Storage.ConnectionStore();
        var list = store.Load();
        var profile = list.Find(p => p.Id == UiSmokeProfileId);
        if (profile is null)
        {
            // 没有测试卡片时才用内置测试机地址（便于人工验收直接跑 --ui-smoke）。
            // 口令不落明文（AGENTS.md：不把凭据明文写入任何文件），只从 --pass 或
            // MGREMOTE_SMOKE_PASS 取；都没有就留空，让登录自己失败而不是把口令写进仓库。
            if (string.IsNullOrEmpty(o.Host))
            {
                o.Host = "23.160.161.111";
                o.Port = 43389;
                o.User ??= "Administrator";
                o.Pass ??= Environment.GetEnvironmentVariable("MGREMOTE_SMOKE_PASS");
            }
            profile = new ConnectionProfile
            {
                Id = UiSmokeProfileId,
                Name = "UI-Smoke 测试机",
                Host = o.Host ?? "",
                Port = o.Port,
                UserName = o.User ?? "",
                Password = o.Pass ?? "",
                VerifyServerCertificate = false
            };
        }
        else
        {
            // 已有测试卡片就按卡片连：命令行没显式给主机时不改写卡片
            // （验收要连用户自己改好的那台测试机，round89/90 曾被内置地址覆盖掉）
            if (!string.IsNullOrEmpty(o.Host))
            {
                profile.Host = o.Host;
                profile.Port = o.Port;
                profile.UserName = o.User ?? profile.UserName;
            }
            if (!string.IsNullOrEmpty(o.Pass)) profile.Password = o.Pass;
        }
        // 显式给了 --proxy 才改写卡片（与 --host 同样的约定）：S6 验收 ⑤ 要的是「走代理的连接窗口」，
        // 只有走桥路径才有跨进程嵌入窗口那个拖边问题。
        if (!string.IsNullOrEmpty(o.Proxy))
        {
            if (o.Proxy.Equals("direct", StringComparison.OrdinalIgnoreCase) ||
                o.Proxy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                // 直连回归用：卡片可能已被上一轮代理验收改成 Http，必须能显式改回直连
                profile.ProxyMode = ProxyMode.Direct;
                profile.Proxy = new ProxyConfig();
            }
            else if (ProxyUrl.TryParse(o.Proxy, out var pm, out var pc))
            {
                profile.ProxyMode = pm;
                profile.Proxy = pc;
            }
            else
            {
                AppLog.Write("PROXY_URL_BAD", o.Proxy);
            }
        }
        // S6 验收 ②：smoke 必须带重定向/缩放参数（经 mstscax 控件属性装配，代理与直连同一条路径），
        // 因此这几项显式写死，不受磁盘上卡片当前值的影响。
        profile.RedirectClipboard = true;
        profile.RedirectDrives = true;
        profile.RedirectPrinters = true;
        if (o.ScalePercent is int scale) profile.ScalePercent = scale;
        store.Upsert(profile);
        win.RefreshList();
        AppLog.Write("UI_SMOKE_START", $"{profile.Host}:{profile.Port} proxy={profile.ProxyMode}/{profile.Proxy.Host}:{profile.Proxy.Port}");
        AppLog.Write("UI_SMOKE_PROFILE_SAVED",
            $"{profile.Name} {profile.Host}:{profile.Port} user={profile.UserName} " +
            $"clip={profile.RedirectClipboard} drives={profile.RedirectDrives} printers={profile.RedirectPrinters} " +
            $"audio={profile.Audio} bitmap={profile.EnableBitmapCaching} autoreconnect={profile.AutoReconnect} " +
            $"scale={profile.ScalePercent}% res={profile.Resolution}" +
            $" fullscreen={profile.FullScreenOnConnect}");

        if (!win.Manager.Open(profile))
        {
            AppLog.Write("UI_SMOKE_FAIL", "window_create");
            Environment.Exit(1);
        }

        int phase = 0; // 0=等待已连接 1=已截图，等待已断开 2=完成
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            var status = win.TryGetStatus(profile.Id) ?? "";
            if (phase == 0 && status.StartsWith(ConnectionForm.StatusConnectedPrefix))
            {
                phase = 1;
                // 登录完成后远端画面还需短暂时间渲染首帧（S3 实测结论）：先等 6 秒避开首帧渲染，
                // 再等缩放校验判完（S7-D：它可能在会话中途抬档改画面，提前截图拍到的是抬档前的旧画面）
                DelayThen(() => WhenScaleProbeIdle(win, profile.Id, () =>
                {
                    // 取证技巧：两窗口都居中必然重叠，主窗口白色页头垫在连接窗口顶边之上
                    // 容易被误读为「连接窗口顶部白边」（S4-Y 截图教训）。connected 截图时
                    // 先最小化主窗口，让连接窗口四周只剩桌面背景；截图后再还原。
                    win.WindowState = System.Windows.WindowState.Minimized;
                    win.Manager.BringToFront(profile.Id);
                    DelayThen(() =>
                    {
                        CaptureUiSmoke(o.ScreenshotPath, "connected");
                        Action finish = () =>
                        {
                            win.WindowState = System.Windows.WindowState.Normal;
                            AppLog.Write("UI_SMOKE_DISCONNECT", profile.Id);
                            win.Manager.Disconnect(profile.Id);
                        };
                        if (DebugVisualChecks)
                        {
                            // 诊断链路（MGREMOTE_CONN_DEBUG）：拖右边 → 全屏 → 退出全屏，见 RunVisualProbe
                            RunVisualProbe(win, o, profile.Id, finish);
                            return;
                        }
                        if (HoldOpen)
                        {
                            // 取证/人工验收：连接窗口一直留着（外部探针要失焦、移动、反复激活），
                            // 由 --exit-after 到点收场，不再自动断开。
                            AppLog.Write("UI_SMOKE_HOLD", profile.Id);
                            return;
                        }
                        DelayThen(finish, 2600);
                    }, 800);
}), 6000);
            }
            else if (phase == 1 && win.Manager.OpenCount == 0 &&
                     status.StartsWith(ConnectionForm.StatusDisconnectedPrefix))
            {
                phase = 2;
                timer.Stop();
                // 等待窗口关闭动画与 DWM 合成完全结束再截图（round45/46 实测关闭后立即截图有残影）
                DelayThen(() =>
                {
                    RaiseForScreenshot(win, profile.Id);
                    DelayThen(() =>
                    {
                        CaptureUiSmoke(o.Screenshot2Path, "disconnected");
                        AppLog.Write("UI_SMOKE_OK", "connected+disconnected");
                        Environment.Exit(0);
                    }, 800);
                }, 2500);
            }
            // 下限 180 秒：登录十几秒 + 缩放校验最多三组重新协商（S7-D 之后 connected 截图要等它判完），
            // 原来的 15 秒下限会让带缩放的验收轮在证据到手前就以 UI_SMOKE_TIMEOUT 收场。
            else if (sw.ElapsedMilliseconds > Math.Max(180000, o.ExitAfterMs))
            {
                timer.Stop();
                AppLog.Write("UI_SMOKE_TIMEOUT", $"phase={phase} status={status}");
                Environment.Exit(1);
            }
        };
        timer.Start();
    }

    /// <summary>等这张连接的缩放校验（见 ConnectionForm.VerifyServerScale）判完再截图：没登录完成时
    /// IsVisualSettled 仍为假（登录完成才是缩放校验的起点），判完之前画面还可能被抬档改动。
    /// 超过 180 秒仍在判才照常截图（一组重新协商要「Reconnect＋重新登录＋重画」，实测一组 25~40 秒，
    /// 最多要跑三组），不拖死 smoke。</summary>
    private static void WhenScaleProbeIdle(MainWindow win, string id, Action next)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            if (win.Manager.IsVisualSettled(id) && !win.Manager.IsScaleProbeRunning(id))
            {
                t.Stop();
                next();
                return;
            }
            if (sw.ElapsedMilliseconds > 180000)
            {
                t.Stop();
                AppLog.Write("UI_SMOKE_SCALE_TIMEOUT", $"{id} 缩放校验没判完就先截图，画面可能仍是抬档前的状态");
                next();
            }
        };
        t.Start();
    }

    /// <summary>
    /// 截图前把 MGRemote 窗口置于前台：用户桌面上可能有其它进程的焦点窗口（任务管理器等）
    /// 会挡住截图。TopMost 切换技巧可越过前台锁定；连接窗口在其自身线程内同样处理。
    /// </summary>
    private static void RaiseForScreenshot(MainWindow win, string profileId)
    {
        win.Topmost = true;
        win.Topmost = false;
        win.Activate();
        win.Manager.BringToFront(profileId);
    }

    /// <summary>诊断视觉链路开关：与连接窗口的布局诊断用同一个环境变量（默认关闭）。</summary>
    private static bool DebugVisualChecks => Environment.GetEnvironmentVariable("MGREMOTE_CONN_DEBUG") is not null;

    /// <summary>取证开关（MGREMOTE_UI_SMOKE_HOLD）：连上并截图后不自动断开，窗口留着给外部探针/人工取证。</summary>
    private static bool HoldOpen => Environment.GetEnvironmentVariable("MGREMOTE_UI_SMOKE_HOLD") is not null;

    /// <summary>
    /// 诊断取证链路：拖右边 → 截图 → 全屏 → 截图 → 退出全屏 → 截图 → 发送 Ctrl+Alt+Del → 截图 → 收尾（finish）。
    /// 每一步之后都要等「远端画面已跟上窗口尺寸」才截图：改尺寸会在会话内改分辨率
    /// （ConnectionForm.RequestRefit，不断开连接），用固定延时截图会拍到切换途中的旧画面或灰底，
    /// 判定就失真了（round81、round85 的教训）。
    /// </summary>
    private static void RunVisualProbe(MainWindow win, UiSmokeOptions o, string id, Action finish)
    {
        win.Manager.ProbeEdgeResize(id);
        // 探针自身要跑约 1 秒（分 5 次注入鼠标移动），留出余量再开始等待
        DelayThen(() => WhenVisualSettled(win, id, () =>
        {
            CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "resized"), "resized");
            DelayThen(() =>
            {
                win.Manager.ToggleFullscreen(id);
                DelayThen(() => WhenVisualSettled(win, id, () =>
                {
                    // 顺带取证「全屏悬停操作条」：把光标放到屏幕顶边（全屏窗口的客户区顶边就是屏幕顶边），
                    // 等标签条显隐定时器（200ms）把它显示出来再截图 —— 截图里顶部应当出现蓝色会话标签。
                    var scr = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                    System.Windows.Forms.Cursor.Position = new System.Drawing.Point(scr.X + scr.Width / 2, scr.Y + 1);
                    DelayThen(() =>
                    {
                        CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "fullscreen"), "fullscreen");
                        DelayThen(() =>
                        {
                            win.Manager.ToggleFullscreen(id);
                            DelayThen(() => WhenVisualSettled(win, id, () =>
                            {
                                win.Manager.BringToFront(id);
                                CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "restored"), "restored");
                                // 取证「发送 Ctrl+Alt+Del」放在最后一步：远端安全注意序列（SAS）画面会占住
                                // 远端桌面，若放在前面会干扰尺寸/全屏的像素判定；截完图就直接断开。
                                // live1/live2 是对照帧（中间不发送任何按键）：两帧应当完全一致，
                                // 而 cad 帧与 live2 的差异就只能由这次按键产生（round97 实测 94.7% 像素变化）。
                                DelayThen(() =>
                                {
                                    CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "live1"), "live1");
                                    DelayThen(() =>
                                    {
                                        CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "live2"), "live2");
                                        win.Manager.SendCtrlAltDel(id);
                                        DelayThen(() =>
                                        {
                                            CaptureUiSmoke(ShotTagged(o.ScreenshotPath, "cad"), "cad");
                                            DelayThen(finish, 1200);
                                        }, 2500);
                                    }, 2500);
                                }, 600);
                            }), 900);
                        }, 900);
                    }, 700);
                }), 900);
            }, 900);
        }), 1600);
    }

    /// <summary>
    /// 等连接窗口的远端画面跟上窗口尺寸（会话内改分辨率被服务端采纳）且缩放校验跑完，再等足够时间让
    /// 新画面的首帧真正传到本地，然后执行 next；超过 60 秒仍未就绪则记日志后继续（便于定位取证卡住的
    /// 原因，不拖死 smoke）。
    /// 教训（round85）：读回的 DesktopWidth 会先于画面更新 —— 一到「读回一致」就截图会拍到旧画面
    /// （全屏截图仍是上一档尺寸 + 灰底），所以这里的余量取 3 秒。
    /// 教训（S7-D）：IsVisualSettled 在登录完成时就为真，而缩放校验可能要十几秒才判完（判不过还会抬档
    /// 改画面）—— 不等它，验收截图拍到的永远是抬档前的画面，111/114 轮就是这样看不出缩放结果的。
    /// </summary>
    private static void WhenVisualSettled(MainWindow win, string id, Action next)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        t.Tick += (_, _) =>
        {
            if (!win.Manager.IsVisualSettled(id) || win.Manager.IsScaleProbeRunning(id) || win.Manager.IsDragProbeRunning(id))
            {
                if (sw.ElapsedMilliseconds > 60000)
                {
                    t.Stop();
                    AppLog.Write("UI_SMOKE_SETTLE_TIMEOUT", id);
                    next();
                }
                return;
            }
            t.Stop();
            DelayThen(next, 3000);
        };
        t.Start();
    }

    /// <summary>在截图路径的文件名后追加阶段标记（如 s4-connected76-resized.png）。</summary>
    private static string? ShotTagged(string? basePath, string tag)
    {
        if (string.IsNullOrEmpty(basePath)) return null;
        var dir = System.IO.Path.GetDirectoryName(basePath) ?? "";
        var name = System.IO.Path.GetFileNameWithoutExtension(basePath);
        var ext = System.IO.Path.GetExtension(basePath);
        return System.IO.Path.Combine(dir, $"{name}-{tag}{ext}");
    }

    private static void CaptureUiSmoke(string? path, string stage)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            ScreenCapture.ToFile(path);
            AppLog.Write("UI_SMOKE_SCREENSHOT", $"{stage} {path}");
        }
        catch (Exception ex)
        {
            AppLog.Write("UI_SMOKE_SCREENSHOT_FAIL", $"{stage} {ex.Message}");
        }
    }

    private static void DelayThen(Action action, int ms)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); action(); };
        t.Start();
    }
}
