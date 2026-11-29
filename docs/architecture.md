# 架构说明

## 分层

- **MGRemote.App**（WPF）：MainWindow/ConnectionEditorDialog/SettingsDialog 构成主界面；每个连接由 ConnectionWindowManager 创建一个独立 STA 线程，线程上跑 ConnectionForm（WinForms）+ RdpSession + AxRdpClient。用独立 STA 线程是为了让 mstscax ActiveX 与 WPF UI 线程解耦。
- **MGRemote.Core**：纯数据/网络层。Models（ConnectionProfile / AppSettings / ProxyConfig / WindowGeometry / ScalePlanner）、Storage（ConnectionStore / SettingsStore / SecretProtector，DPAPI）、Net（ProxyResolver / ProxyUrl / ProxyBridge，本地 TCP 桥同时支持 HTTP CONNECT 与 SOCKS5 握手）。
- **MGRemote.Core.Tests**：xUnit，覆盖代理桥、缩放策略、存储往返，36 个测试。

## RDP 控件集成

- libs/MSTSCLib.dll 是从 mstscax.dll 类型库预生成的 interop（tools/gen-mstsclib-interop.ps1），Application 里手工实现 AxHost 派生类承载控件；所有连接统一走原生 ActiveX。

## 窗口几何（自适应一种模式）

- ConnectionForm 用 FormBorderStyle=None + CreateParams 加 WS_THICKFRAME|WS_SYSMENU|WS_MINIMIZEBOX|WS_MAXIMIZEBOX；WM_NCCALCSIZE 把非客户区缩到 0，实际由 DWM 画系统边框（DwmExtendFrameIntoClientArea margin=1 + 圆角属性）。
- 客户区换算：FramePx() 取 SM_CXSIZEFRAME + SM_CXPADDEDBORDER（144DPI 为 11）；凡把「客户区尺寸」换成「窗口矩形尺寸」的地方都用 MeasuredFramePx()（GetWindowRect 与 GetClientRect 之差的一半，实测 10/边），避免 2px 灰边。
- ApplyWindowFromClient 以 GetClientRect 为准做最多三轮收敛，消掉 WinForms 自己按 10px/边二次换算窗口矩形带来的 2px 漂移；OnShown 后再收敛一次；退出全屏按当前客户区左上角还原。
- WM_GETMINMAXINFO 写 min=360x240+边框、maxTrack/maxSize=工作区+边框；全屏分支把 maxSize/maxTrack/maxPosition 改成整块显示器（含任务栏），否则系统按工作区夹成 3840x2088，任务栏会露在底部；最大化分支客户区贴合工作区，并有 CorrectMaximizedClient 兜底修正 WinForms 的状态时序。
- 画面跟随：Resize 末了用 RequestRefit 安排会话分辨率跟随（拖动过程中跳过）。

## 数据流

连接卡片 → ConnectionProfile → RdpSession 组装连接参数 → AxRdpClient.Connect；代理配置 → ProxyResolver → ProxyBridge（本地监听）→ mstscax 的 RDP 服务器地址改为本地桥；凭据 → SecretProtector（DPAPI）→ RdpSession 设置用户名/密码。

connections.json 里枚举按数字序列化（没有 JsonStringEnumConverter），所以 ConnectionStore.Load 在反序列化后做历史值迁移：resolution=1（已砍掉的 Custom）→ FitWindow。迁移放在 Load 里而不是 [JsonOnDeserialized]，因为后者在 net8.0-windows 下会 CS0246。

## 运行数据位置

%APPDATA%/MGRemote/ 下：connections.json、settings.json、servers.json、credentials/、logs/。日志标签见 docs/testing.md。