using System.Text.Json.Serialization;

namespace MGRemote.Core.Models;

/// <summary>
/// 单个远程桌面连接配置。Password 为运行时明文（不落盘），
/// PasswordProtected 为 DPAPI 密文（落盘）。
/// </summary>
public sealed class ConnectionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string UserName { get; set; } = "";
    public string Domain { get; set; } = "";

    [JsonIgnore]
    public string Password { get; set; } = "";
    public string? PasswordProtected { get; set; }

    // 显示
    // S7-O：自定义分辨率已砍掉（只剩自适应窗口，对齐 1remote）。connections.json 按数字存枚举，
    // Resolution/CustomWidth/CustomHeight 成员保留只为旧 JSON 能加载（加载时迁移，见 ConnectionStore.Load）。
    public ResolutionMode Resolution { get; set; } = ResolutionMode.FitWindow;
    public int CustomWidth { get; set; } = 1920;
    public int CustomHeight { get; set; } = 1080;

    /// <summary>本次连接真正要协商的画面尺寸覆盖值（用户输入的自定义分辨率比显示器还大时由连接窗口
    /// 按屏幕夹小，见 ConnectionForm.ApplyInitialBounds）。不落盘，卡片里仍是用户自己输入的宽高。</summary>
    [JsonIgnore]
    public int? EffectiveWidth { get; set; }
    [JsonIgnore]
    public int? EffectiveHeight { get; set; }
    public bool FullScreenOnConnect { get; set; }

    /// <summary>卡片上配置的缩放比。0 = 跟随本机（默认，1Remote 同款：直接按使用者电脑的显示缩放比连接，
    /// 用户不用选）；>=100 = 用户在「高级」页手工指定的固定档位。</summary>
    public int ScalePercent { get; set; } = ScalePlanner.ScaleFollowSystem;

    /// <summary>本机主屏缩放比（如 144DPI→150）。不落盘：由 App 层在连接前探测后填入，
    /// 卡片里只存「跟随本机(0)」这个意图，换电脑/换显示器后自动跟着变。</summary>
    [JsonIgnore]
    public int SystemScalePercent { get; set; }

    /// <summary>本次连接真正要协商的缩放比（不含「学到过」的修正）：跟随本机时取探测到的本机缩放比。</summary>
    public int ConfiguredScalePercent =>
        ScalePercent > 0 ? Math.Clamp(ScalePercent, 100, 500) : ScalePlanner.ClampPercent(SystemScalePercent);

    public bool SmartSizing { get; set; } = true;

    /// <summary>实测这台服务器对这张卡真正生效的缩放比（0=还没学过）。连接窗口会用像素带校验缩放是否
    /// 真的生效，没生效就往上抬一档（125→140→180），学到结果后记在这里，下次连接直接按它协商，
    /// 不再每次先连一个被服务器忽略的缩放、再在会话中途改缩放（用户看到的「连上后缩放没生效 + 一次闪烁」）。
    /// 在编辑对话框里保存这张卡会清零，重新学习。</summary>
    public int LearnedScalePercent { get; set; }
    /// <summary>学到 LearnedScalePercent 那一刻量到的任务栏像素带高度（0=未知）。下次连接量一次就知道
    /// 服务器有没有变卦：一致就直接沿用（不再做任何显示通道调用），不一致才重新探测。</summary>
    /// <summary>这台服务器按 100% 出图时远端桌面底部横带（任务栏）的高度 px（0=还没量过）。
    /// 判「某个缩放档位到底有没有生效」必须和它比 —— 没有基准就只能瞎猜，这也是过去误判「服务器不认缩放」的根因
    /// （S7-E：拿 150% 的横带和自己比，量出 band_on=57 band_100=57 就下了「无效」的错结论）。
    /// 用 100% 连一次这台服务器就会自动存下来。</summary>
    public int LearnedScaleBand100 { get; set; }
    /// <summary>LearnedScaleBand100 当时对应的控件尺寸（"1330x957"；空=旧数据没记）。横带高度本身
    /// 只由远端缩放档决定（11-29 实测：100% 在 1330 与 3840 宽都是 37px，150% 在 540 与 1290 宽都是 57px），
    /// 但「这台服务器肯不肯出缩放」会随分辨率变：同一张 150% 的卡片在 1290 宽是 57px（认），
    /// 到了 3840x2054 就量回 37px（不认）。基准换个尺寸比就会得出错的结论，所以基准要带上量的尺寸。</summary>
    public string LearnedScaleBand100Size { get; set; } = "";

    public int LearnedScaleBand { get; set; }

    /// <summary>本次连接实际协商用的缩放比。跟随本机时恒取本机缩放比——「学到过的档位」不能盖过它，
    /// 否则换显示器/换电脑后卡片还按上次那台机器的结论协商；固定档位时才让学到的值优先。</summary>
    public int EffectiveScalePercent => ScalePercent > 0
        ? ScalePlanner.EffectiveScale(ConfiguredScalePercent, LearnedScalePercent)
        : ConfiguredScalePercent;

    // 本地资源
    public bool RedirectClipboard { get; set; } = true;
    public bool RedirectDrives { get; set; }
    public bool RedirectPrinters { get; set; }
    public AudioMode Audio { get; set; } = AudioMode.PlayLocal;

    // 安全与体验
    /// <summary>null=自动（默认），true=强制 NLA，false=禁用 NLA。</summary>
    public bool? RequireNla { get; set; }
    public bool VerifyServerCertificate { get; set; }
    public bool EnableBitmapCaching { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;

    // 代理
    public ProxyMode ProxyMode { get; set; } = ProxyMode.Inherit;
    public ProxyConfig Proxy { get; set; } = new();

    // 分组与元数据
    public string Group { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>上次连接窗口的尺寸/位置（关闭连接窗口时写入，下次连接还原；从未打开过为 null）。</summary>
    public WindowGeometry? Window { get; set; }

    public ConnectionProfile Clone()
    {
        return new ConnectionProfile
        {
            Id = Id,
            Name = Name,
            Host = Host,
            Port = Port,
            UserName = UserName,
            Domain = Domain,
            Password = Password,
            PasswordProtected = PasswordProtected,
            Resolution = Resolution,
            CustomWidth = CustomWidth,
            CustomHeight = CustomHeight,
            EffectiveWidth = EffectiveWidth,
            EffectiveHeight = EffectiveHeight,
            FullScreenOnConnect = FullScreenOnConnect,
            ScalePercent = ScalePercent,
            SystemScalePercent = SystemScalePercent,
            SmartSizing = SmartSizing,
            LearnedScalePercent = LearnedScalePercent,

            LearnedScaleBand100 = LearnedScaleBand100,
            LearnedScaleBand = LearnedScaleBand,
            RedirectClipboard = RedirectClipboard,
            RedirectDrives = RedirectDrives,
            RedirectPrinters = RedirectPrinters,
            Audio = Audio,
            RequireNla = RequireNla,
            VerifyServerCertificate = VerifyServerCertificate,
            EnableBitmapCaching = EnableBitmapCaching,
            AutoReconnect = AutoReconnect,
            ProxyMode = ProxyMode,
            Proxy = Proxy.Clone(),
            Group = Group,
            CreatedUtc = CreatedUtc,
            UpdatedUtc = UpdatedUtc,
            Window = Window?.Clone()
        };
    }
}
