namespace MGRemote.Core.Models;

/// <summary>
/// 连接窗口的尺寸与位置（用户要求：用「自适应尺寸」开过一次远程桌面后，软件记住上次的窗口
/// 尺寸与位置，下次连接自动回到上次状态）。
/// X/Y 是虚拟屏幕坐标，多显示器下据此落回上次所在显示器；Width/Height 始终是「还原后」的
/// 正常边界，Maximized 单独记录最大化状态（退出最大化仍能回到正常尺寸）。
/// 全屏是临时状态、不落盘：全屏中关闭时保存的是进入全屏前的边界。
/// </summary>
public sealed class WindowGeometry
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }

    /// <summary>明显不合理的尺寸（窗口没正常显示过）不接受，避免下次打开成 0×0。
    /// [JsonIgnore]：这是算出来的判断，不是数据；不忽略就会在 connections.json 里写一行
    /// "isUsable": true（System.Text.Json 默认写出只读属性）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUsable => Width >= 320 && Height >= 200;

    public WindowGeometry Clone() => new()
    {
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        Maximized = Maximized
    };
}
