namespace MGRemote.Core.Models;

/// <summary>
/// 缩放比策略（S7-D）。mstscax 的 DesktopScaleFactor 只有 100/140/180 会被写进连接协商包
/// （MS-RDPBCGR 2.2.1.3 TS_UD_CS_CORE：deviceScaleFactor 不是 100/140/180 时 desktopScaleFactor
/// 必须被忽略），而且最终是否真的缩放由服务器决定：实测 23.160.161.111:43389 只认 100% 和 150%，
/// 125%/140% 被静默丢弃，175% 被服务器自行降到 150%。所以「卡片上选了 125%」在这类服务器上永远不会生效。
/// 这里集中放三件事：协商时用哪个值、被忽略后往上试哪些值、像素带怎么算才叫「真的缩放了」。</summary>
public static class ScalePlanner
{
    /// <summary>卡片记下的「这台服务器根本不按缩放出图」标记（0=还没探明，100 以上=探明生效的档位）。</summary>
    public const int ScaleIgnored = -1;

    /// <summary>卡片上的 ScalePercent 取这个值 = 「跟随本机」（1Remote 同款：连接时按使用者电脑的显示缩放比
    /// 自动取档，用户不用在卡片里选）。连接前 App 层把探测到的本机缩放比填进 ConnectionProfile.SystemScalePercent。</summary>
    public const int ScaleFollowSystem = 0;

    /// <summary>把任意来源（本机 DPI、旧 JSON、命令行）的缩放百分比夹进 100–500 的整数档。
    /// 探测失败（0/负数）按 100% 处理，绝不把脏值协商出去。</summary>
    public static int ClampPercent(int percent) => percent is >= 100 and <= 500 ? percent : percent > 500 ? 500 : 100;

    /// <summary>MS-RDPBCGR 2.2.1.3 认可的 DeviceScaleFactor 三档：写成别的值会让整个
    /// desktopScaleFactor 被服务器忽略，所以协商时要一并写这三档。</summary>
    public static readonly int[] DeviceScaleSteps = [100, 140, 180];

    /// <summary>DesktopScaleFactor 自己的合法档位（微软 .rdp 文档 desktopscalefactor:i 列出的取值，升序）。
    /// 它和上面那三档不是一回事：抬档只能在这条序列上试 —— 实测 23.160.161.111 认 150%，
    /// 而 140% 和 125% 一样被静默丢弃，所以 125 的下一档必须是 150 而不是 140。</summary>
    public static readonly int[] DesktopScaleSteps = [100, 125, 150, 175, 200, 250, 300, 400, 500];

    /// <summary>本次连接实际协商的缩放比：学到过的值优先（0=没学过、-1=探明无效，都用卡片配置值）。</summary>
    public static int EffectiveScale(int configured, int learned) => learned >= 100 ? learned : configured;

    /// <summary>把请求值抬到最近的合法 DeviceScaleFactor（125→140、150→180、180→180、100→100）。</summary>
    public static int NearestStep(int percent)
    {
        foreach (int s in DeviceScaleSteps)
            if (s >= percent) return s;
        return DeviceScaleSteps[^1];
    }

    /// <summary>这条 DesktopScaleFactor 序列里的下一档（125→150、150→175、500→0 表示已是最高档）。
    /// 缩放只能在连接前定，所以「下一档」是给下一次连接用的：本次量出这一档被服务器丢了，卡片就记下一档，
    /// 用户下次连同一台机器直接按它协商，画面不再闪。EscalationCandidates 是它的一次性多档版本（诊断用）。</summary>
    public static int NextStep(int percent)
    {
        foreach (int s in DesktopScaleSteps)
            if (s > percent) return s;
        return 0;
    }

    /// <summary>比请求值高的后续 DesktopScaleFactor 档位（升序，最多两个）。当前流程只用 NextStep 一档，
    /// 这个序列留给「一次连上后连续试几档」的将来方案，也方便日志里说明还差哪些档。</summary>
    public static IReadOnlyList<int> EscalationCandidates(int percent)
    {
        var list = new List<int>();
        foreach (int s in DesktopScaleSteps)
        {
            if (s > percent && list.Count < 2) list.Add(s);
        }
        return list;
    }

    /// <summary>像素带（远程桌面底部任务栏的高度，单位 px）是否按比例长大了。
    /// 允许一半的比例误差：服务器可能自己降档（175% 实测按 150% 出图）。</summary>
    public static bool IsGrowth(int bandScaled, int band100, int percent)
    {
        if (band100 < 0 || bandScaled < 0) return false;
        double ratio = Math.Clamp(percent, 100, 500) / 100.0;
        int minGrowth = Math.Max(4, (int)(band100 * (ratio - 1) / 2));
        return bandScaled >= band100 + minGrowth;
    }

    /// <summary>这张卡片连这一档之前，是不是该先按 100% 连一次把基准量下来（configured 传解析后的
    /// ConfiguredScalePercent，跟随本机时也已经是具体百分比）。
    /// 判某档缩放有没有生效，只能拿「同一台服务器 100% 时的底部横带高」比（11-29 真连实测：
    /// 100% 在 1330 宽控件上 37px、150% 在 1550 宽控件上 57px）；卡片里没有这个基准时，
    /// 连缩放档只能落回 RDP_SCALE_NO_BASELINE——用户看到的是「连 150% 什么也没变、也没说为什么」。
    /// 已记下「这台服务器不按缩放出图」(ScaleIgnored) 的卡片不用再量：那条结论比基准更硬。</summary>
    public static bool NeedsBaselineFirst(int configured, int learned, int learnedBand100)
        => learned != ScaleIgnored && EffectiveScale(configured, learned) > 100 && learnedBand100 <= 0;

    /// <summary>这次量到的横带能不能和卡片里那条 100% 基准比。基准是在某个控件尺寸下量的
    /// （见 ConnectionProfile.LearnedScaleBand100Size）：差得远就不比了——11-29 真连实测同一张 150% 的卡片
    /// 在 1290x957 上横带 57px（这台服务器认这一档），在 3840x2054 上只有 37px（这一档在 4K 下被丢了）。
    /// 拿 1330 宽的基准去判 3840 宽的画面，会把「4K 下不认」错记成「这台服务器不认 150%」，
    /// 下次连就改用 175%，用户那边是缩放整个不对了。老数据没有尺寸（空串）→ 照旧判，别把已有结论作废。</summary>
    public static bool ComparableSize(string baselineSize, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(baselineSize)) return true;
        var parts = baselineSize.ToLowerInvariant().Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int bw) || !int.TryParse(parts[1], out int bh) || bw <= 0 || bh <= 0)
            return true;
        if (width <= 0 || height <= 0) return false;
        // 25% 以内的尺寸差算同一尺寸：1242→1312 这种几像素的重排要能继续判，1242→3840（3 倍）必须避开。
        return Math.Abs(width - bw) <= bw / 4 && Math.Abs(height - bh) <= bh / 4;
    }
}
