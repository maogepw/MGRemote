using MGRemote.Core.Models;
using MGRemote.Core.Storage;

namespace MGRemote.Core.Tests;

/// <summary>
/// 缩放策略（S7-D）。实测依据：23.160.161.111:43389 只认 100%/150%（远端任务栏横带 100%→39px、
/// 150%→59px，125%/140% 不长大，175% 被服务器自己降到 150%），卡片上的 125% 永远不会生效。
/// </summary>
public class ScalePlannerTests
{
    [Fact]
    public void Effective_Prefers_Learned_Value_Over_Configured()
    {
        Assert.Equal(125, ScalePlanner.EffectiveScale(125, 0));   // 没学过 → 用卡片配置值
        Assert.Equal(125, ScalePlanner.EffectiveScale(125, 99));  // 脏值（<100）当没学过
        Assert.Equal(150, ScalePlanner.EffectiveScale(125, 150)); // 学过 → 用学到的档位
        Assert.Equal(125, ScalePlanner.EffectiveScale(125, ScalePlanner.ScaleIgnored)); // 「这台服务器不缩放」不是档位，别拿它当缩放值协商
    }

    [Fact]
    public void Effective_On_Profile_Falls_Back_To_ScalePercent()
    {
        var p = new ConnectionProfile { ScalePercent = 125 };
        Assert.Equal(125, p.EffectiveScalePercent);
        p.LearnedScalePercent = 150;
        Assert.Equal(150, p.EffectiveScalePercent);
    }

    [Fact]
    public void Follow_System_Ignores_Learned_And_Uses_Local_Scale()
    {
        // 卡片留空（0 = 跟随本机）：EffectiveScalePercent 必须等于本机探测值，
        // 绝不能被 LearnedScalePercent 盖掉——否则把卡片拷到另一台机器就沿用了旧机器的结论。
        var p = new ConnectionProfile { SystemScalePercent = 150, LearnedScalePercent = 175 };
        Assert.Equal(ScalePlanner.ScaleFollowSystem, p.ScalePercent);
        Assert.Equal(150, p.ConfiguredScalePercent);
        Assert.Equal(150, p.EffectiveScalePercent);

        p.SystemScalePercent = 0; // 探测失败（0）→ 夹到 100%，不是 0%，避免协商时传非法值
        Assert.Equal(100, p.ConfiguredScalePercent);
        Assert.Equal(100, p.EffectiveScalePercent);

        p.SystemScalePercent = 144; // 144DPI 之外的比例（125% 档）也要原样用，不许被 NearestStep 拉走
        Assert.Equal(144, p.ConfiguredScalePercent);
    }

    [Fact]
    public void Fixed_Scale_On_The_Card_Still_Wins_Over_Local_Scale()
    {
        var p = new ConnectionProfile { ScalePercent = 125, SystemScalePercent = 150, LearnedScalePercent = 0 };
        Assert.Equal(125, p.ConfiguredScalePercent);
        Assert.Equal(125, p.EffectiveScalePercent);
        p.LearnedScalePercent = 150;
        Assert.Equal(150, p.EffectiveScalePercent);
    }

    [Fact]
    public void Clone_And_Json_Keep_Scale_And_Do_Not_Persist_System_Scale()
    {
        var p = new ConnectionProfile { Name = "跟随本机", ScalePercent = ScalePlanner.ScaleFollowSystem, SystemScalePercent = 150 };
        Assert.Equal(150, p.Clone().SystemScalePercent);

        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        store.Upsert(p);
        var loaded = store.Load()[0];
        Assert.Equal(ScalePlanner.ScaleFollowSystem, loaded.ScalePercent); // 0 必须原样存回来，不能变成 100
        Assert.Equal(0, loaded.SystemScalePercent);                        // [JsonIgnore]：本机探测值不落盘
        Assert.Equal(100, loaded.ConfiguredScalePercent);                  // 未赋值前先按 100 兜底
        loaded.SystemScalePercent = 150;
        Assert.Equal(150, loaded.EffectiveScalePercent);                   // 运行时填上就跟着走
    }

    [Fact]
    public void ClampPercent_Keeps_Only_100_To_500()
    {
        Assert.Equal(100, ScalePlanner.ClampPercent(0));
        Assert.Equal(100, ScalePlanner.ClampPercent(99));
        Assert.Equal(125, ScalePlanner.ClampPercent(125));
        Assert.Equal(500, ScalePlanner.ClampPercent(500));
        Assert.Equal(500, ScalePlanner.ClampPercent(900));
    }

    [Fact]
    public void NearestStep_Maps_To_Mstscax_Legal_Steps()
    {
        // MS-RDPBCGR 2.2.1.3：deviceScaleFactor 只有 100/140/180 时 desktopScaleFactor 才不被忽略
        Assert.Equal(100, ScalePlanner.NearestStep(100));
        Assert.Equal(140, ScalePlanner.NearestStep(125));
        Assert.Equal(180, ScalePlanner.NearestStep(150));
        Assert.Equal(180, ScalePlanner.NearestStep(175));
        Assert.Equal(180, ScalePlanner.NearestStep(500));
    }

    [Fact]
    public void Escalation_Only_Raises_And_Is_Capped_At_Two()
    {
        // 抬档只能按官方 DesktopScaleFactor 档位序列走（.rdp 文档：100/125/150/175/200/250/300/400/500）。
        // 实测 140 和 125 一样被服务器丢掉，所以它不是候选，只在 deviceScaleFactor 那一步用得上。
        Assert.Equal(new[] { 150, 175 }, ScalePlanner.EscalationCandidates(125).ToArray());
        Assert.Equal(new[] { 125, 150 }, ScalePlanner.EscalationCandidates(100).ToArray());
        Assert.Equal(new[] { 150, 175 }, ScalePlanner.EscalationCandidates(140).ToArray());
        Assert.Equal(new[] { 175, 200 }, ScalePlanner.EscalationCandidates(150).ToArray());
        Assert.Empty(ScalePlanner.EscalationCandidates(500)); // 已是最高合法档，不再往上跳
        Assert.DoesNotContain(140, ScalePlanner.EscalationCandidates(100)); // 非官方档位抬了也白抬
        Assert.DoesNotContain(125, ScalePlanner.EscalationCandidates(125)); // 不会「抬」到相等或更低的值
    }

    [Fact]
    public void NextStep_Picks_The_Next_Ladder_Step_For_The_Next_Connect()
    {
        Assert.Equal(150, ScalePlanner.NextStep(125)); // 卡片填 125 被服务器丢了 → 下次连按 150 协商
        Assert.Equal(175, ScalePlanner.NextStep(150));
        Assert.Equal(125, ScalePlanner.NextStep(100));
        Assert.Equal(0, ScalePlanner.NextStep(500));   // 顶格还不认 → 只能记「这台服务器不按缩放出图」
    }

    [Fact]
    public void Growth_Needs_Half_Of_The_Scale_Increase_At_Minimum_4Px()
    {
        // 实测 100% 时横带 39px、150% 时 59px：59-39=20 远大于门限 → 判定为真缩放
        Assert.True(ScalePlanner.IsGrowth(59, 39, 150));
        // 实测 125%/140% 时横带 37-39px 不长大 → 判定为被服务器忽略
        Assert.False(ScalePlanner.IsGrowth(39, 39, 125));
        Assert.False(ScalePlanner.IsGrowth(37, 39, 125));
        // 175% 被服务器降到 150% 出图：按 175 的门槛（(1.75-1)*39/2=14 → 53）也能认出来
        Assert.True(ScalePlanner.IsGrowth(57, 39, 175));
        Assert.False(ScalePlanner.IsGrowth(50, 39, 175));
        Assert.False(ScalePlanner.IsGrowth(59, -1, 150)); // 没有基准带就不下结论
        Assert.False(ScalePlanner.IsGrowth(-1, 39, 150));
    }

    [Fact]
    public void Learned_Scale_Survives_Clone_And_Json_RoundTrip()
    {
        var p = new ConnectionProfile { Name = "测试机", ScalePercent = 125, LearnedScalePercent = 150, LearnedScaleBand = 59 };
        var c = p.Clone();
        Assert.Equal(150, c.LearnedScalePercent);
        Assert.Equal(59, c.LearnedScaleBand);
        Assert.Equal(150, c.EffectiveScalePercent);

        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        store.Upsert(p);
        var loaded = store.Load()[0];
        Assert.Equal(125, loaded.ScalePercent);
        Assert.Equal(150, loaded.LearnedScalePercent);
        Assert.Equal(59, loaded.LearnedScaleBand);
    }

    [Fact]
    public void ComparableSize_Rejects_A_Four_K_Frame_Against_A_Windowed_Baseline()
    {
        Assert.True(ScalePlanner.ComparableSize("", 1330, 957));            // 老数据没记尺寸 → 照旧判
        Assert.True(ScalePlanner.ComparableSize("1330x957", 1310, 957));    // 几像素的重排：同一尺寸
        Assert.True(ScalePlanner.ComparableSize("1330x957", 1242, 957));    // 6% 以内：还是同一窗口
        Assert.False(ScalePlanner.ComparableSize("1330x957", 3840, 2054));  // 全屏：基准在 1330 宽量的，不可比
        Assert.False(ScalePlanner.ComparableSize("1290x957", 540, 957));    // 拖得很小同样不可比
        Assert.True(ScalePlanner.ComparableSize("坏数据", 1330, 957));        // 解析不了就照旧判，不作废已有结论
    }

    [Fact]
    public void NeedsBaselineFirst_Only_True_For_A_Scaled_Card_Without_A_Baseline()
    {
        // 用户的卡片就是这一种：配 150%、这台服务器从没按 100% 连过 → 先自动按 100% 量一次基准
        Assert.True(ScalePlanner.NeedsBaselineFirst(150, 0, 0));
        Assert.False(ScalePlanner.NeedsBaselineFirst(150, 0, 37));   // 有基准（100% 实测 37px）→ 直接连 150%
        Assert.False(ScalePlanner.NeedsBaselineFirst(100, 0, 0));     // 本来就是 100%：这一腿就是在存基准
        // 已记下「这台不按缩放出图」：不用再量，连上直接说明按 100% 显示（RDP_SCALE_SKIPPED）
        Assert.False(ScalePlanner.NeedsBaselineFirst(150, ScalePlanner.ScaleIgnored, 0));
        // 老卡片学到过档位却没留下基准（升级遗留）→ 也补一次，补上之后才能判档
        Assert.True(ScalePlanner.NeedsBaselineFirst(150, 175, 0));
    }
}
