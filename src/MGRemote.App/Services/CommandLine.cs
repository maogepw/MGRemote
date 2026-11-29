namespace MGRemote.App.Services;

/// <summary>smoke 验收模式参数。</summary>
public sealed class SmokeOptions
{
    public bool Enabled { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; } = 3389;
    public string? User { get; set; }
    public string? Pass { get; set; }
    public string? Proxy { get; set; }
    public string? ScreenshotPath { get; set; }
    public int ExitAfterMs { get; set; } = 3000;
}

/// <summary>UI 验收模式参数（S4）：走真实主界面 + 独立连接窗口流程，自动截图收尾。</summary>
public sealed class UiSmokeOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 3389;
    public string? User { get; set; }
    public string? Pass { get; set; }
    /// <summary>显式给了才改写测试卡片的代理（S6 验收 ⑤ 需要走代理路径的连接窗口）。</summary>
    public string? Proxy { get; set; }
    public string? ScreenshotPath { get; set; }
    public string? Screenshot2Path { get; set; }
    /// <summary>S6 验收 ②：用 --scale 指定元素缩放百分比，验证缩放参数在两条路径上都能连上。</summary>
    public int? ScalePercent { get; set; }
    /// <summary>S7-O：自定义分辨率已砍掉；--resolution/--width/--height 仍被解析（兼容旧脚本）但恒按自适应窗口。</summary>
    public int ExitAfterMs { get; set; } = 60000;
}

/// <summary>命令行解析结果。</summary>
public sealed class AppArgs
{
    public string? LogPath { get; set; }
    public SmokeOptions? Smoke { get; set; }
    public UiSmokeOptions? UiSmoke { get; set; }
}

public static class CommandLine
{
    public static AppArgs Parse(string[] args)
    {
        var result = new AppArgs();
        SmokeOptions? smoke = null;
        UiSmokeOptions? ui = null;

        // --ui-smoke 之后目标参数写入 UiSmoke；否则按原逻辑写入 Smoke
        void SetTarget(Action<SmokeOptions> onSmoke, Action<UiSmokeOptions> onUi)
        {
            if (ui is not null) onUi(ui);
            else { smoke ??= new SmokeOptions { Enabled = true }; onSmoke(smoke); }
        }

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--smoke":
                    smoke ??= new SmokeOptions();
                    smoke.Enabled = true;
                    break;
                case "--ui-smoke":
                    ui ??= new UiSmokeOptions();
                    break;
                case "--log" when i + 1 < args.Length:
                    result.LogPath = args[++i];
                    break;
                case "--host" when i + 1 < args.Length:
                    SetTarget(s => s.Host = args[i + 1], u => u.Host = args[i + 1]); i++;
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var port):
                    SetTarget(s => s.Port = port, u => u.Port = port); i++;
                    break;
                case "--user" when i + 1 < args.Length:
                    SetTarget(s => s.User = args[i + 1], u => u.User = args[i + 1]); i++;
                    break;
                case "--pass" when i + 1 < args.Length:
                    SetTarget(s => s.Pass = args[i + 1], u => u.Pass = args[i + 1]); i++;
                    break;
                case "--proxy" when i + 1 < args.Length:
                    SetTarget(s => s.Proxy = args[i + 1], u => u.Proxy = args[i + 1]); i++;
                    break;
                case "--screenshot" when i + 1 < args.Length:
                    SetTarget(s => s.ScreenshotPath = args[i + 1], u => u.ScreenshotPath = args[i + 1]); i++;
                    break;
                case "--screenshot2" when i + 1 < args.Length:
                    if (ui is not null) ui.Screenshot2Path = args[++i];
                    else i++;
                    break;
                case "--scale" when i + 1 < args.Length && int.TryParse(args[i + 1], out var scale):
                    if (ui is not null) ui.ScalePercent = scale;
                    else i++;
                    break;
                case "--resolution" when i + 1 < args.Length:
                    i++; // S7-O：仍接受（旧脚本兼容），恒按自适应窗口
                    break;
                case "--width" when i + 1 < args.Length && int.TryParse(args[i + 1], out var cw):
                    i++;
                    break;
                case "--height" when i + 1 < args.Length && int.TryParse(args[i + 1], out var chs):
                    i++;
                    break;
                case "--exit-after" when i + 1 < args.Length && int.TryParse(args[i + 1], out var ms):
                    SetTarget(s => s.ExitAfterMs = ms, u => u.ExitAfterMs = ms); i++;
                    break;
                default:
                    break;
            }
        }

        result.Smoke = smoke;
        result.UiSmoke = ui;
        return result;
    }
}
