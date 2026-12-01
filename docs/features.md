# 功能清单

## 连接管理

- 新建/编辑/删除连接卡片；卡片字段：名称、主机、端口、用户名、域、密码、全屏连接、画面缩放比例、智能缩放、剪贴板/磁盘/打印机重定向、音频、证书校验、位图缓存、自动重连、代理模式与配置。
- 编辑器五页：连接 / 显示 / 代理 / 高级 / 关于。「显示」页只放分辨率（自适应窗口尺寸，画面跟随窗口）与全屏、拉伸复选；画面缩放比例挪到「高级」页底部。
- 代理页默认预填本机 Clash 混合端口 `127.0.0.1 : 7890`（HTTP 与 SOCKS5 通用），只在卡片本身没填过地址时预填，已有配置照原样显示。
- 主界面搜索框过滤连接；分类分组；按连接保存窗口位置/尺寸/最大化状态。
- 凭据用 DPAPI（entropy 固定）加密保存，读取时按当前用户解密。

## 连接窗口

- 主界面双击卡片弹出独立连接窗口；每个窗口一条 RDP 会话，可同时开多个。
- 顶部自绘标签条显示连接名与目标地址，提供最小化/最大化/关闭/全屏按钮；标签条本身可拖动整窗。
- 系统非客户区边框（Win11 圆角）支持鼠标拖四边/四角改变窗口尺寸；窗口尺寸只受显示器工作区限制。
- 只保留自适应窗口（对齐 1Remote）。旧 connections.json 里的 CustomWidth/CustomHeight 保留为只读兼容字段，resolution=1 的旧卡片加载时自动迁移为自适应（见 ConnectionStore.Load）。
- 自适应模式：窗口尺寸变化时会话分辨率跟随新客户区，不主动断开；全屏时画面铺满整块显示器，退出全屏精确回到原窗口尺寸。
- 最大化时客户区等于显示器工作区（不盖任务栏）。
- **最小化期间不改会话分辨率**（用户 m07441）：最小化瞬间 Windows 报给窗口的是退化客户区（12-01 实测 `237x5`），与用户真实窗口尺寸无关。`Resize` 处理器在 `WindowState == Minimized` 时直接返回，`RequestRefit()` 入口也有 `skip_minimized` 短路兜底 —— 否则程序会把这个假尺寸当意图，向服务器发 `UpdateSessionDisplaySettings(237,5)`，控件表面被拆掉重建，恢复后要等服务器第一帧，画面就黑一下。恢复时 Resize 带真实尺寸再来一次，此时 `TargetSize()` 与 `_connectedSize` 相等，走既有的 `already` 分支静默返回，不会触发 refit。
- **按连接记住窗口几何**（用户 m06264）：用户拖过大小/位置、或进入最大化后**正常关闭**连接窗口，几何写回卡片的 `Window`（`WindowGeometry{X,Y,Width,Height,Maximized}`），下次连接直接还原，不用再拖。几个刻意的取舍：
  - 保存的是**还原后的正常边界**：最大化时 `CaptureGeometry` 不用 `GetWindowRect` 覆盖，保留 `RestoreBounds`，所以「最大化 → 关闭 → 下次连接还原成最大化」再点还原会回到用户原来的窗口大小，而不是一个跟屏幕等大的普通窗。
  - 全屏是临时状态，不进 `Window`。
  - 写得窄、读得宽：保存走 `ConnectionStore.Update(id, p => p.Window = geo)` 只改几何字段（不再整条 `Upsert` 旧快照，那种写法会把缩放校验刚学到的字段、以及别处刚写入的几何一起盖回去 —— 11-29 13:44 实测重现过）；主界面同时把内存里的卡片换成 Update 返回的那份，否则下次连接用的还是开机时的旧快照。
  - 还原前过两道闸：`OnSomeScreen` 判「标签条与任一屏有 ≥120px 宽、≥半个标签条高的交集」（只看左上角点会把「往左拖出屏幕一点」判成不可用、白丢位置），`FitOnScreen` 再按交集面积最大的那块屏的工作区夹一遍（宽高不超过工作区、标签条不被顶出屏、底边不沉到任务栏后面、至少留 120px 标签条在屏内）——显示器换了/分辨率降了都还落在能用得到的地方。
- 悬停显示操作条，支持发送 Ctrl+Alt+Del。

## RDP 能力

- 基于 mstscax ActiveX（CLSID 8B918B82-7985-4C24-89DF-C33AD2BBFBCD，RDP 控件 v10）的会话，连接前设置 DesktopScaleFactor / DeviceScaleFactor。
- 画面缩放比例默认**跟随本机显示缩放**（1Remote 同款）：卡片 `ScalePercent = 0` 即跟随，连接前由 `Services/ScreenScale.cs` 探测本机 DPI 并填进 `ConnectionProfile.SystemScalePercent`，协商时取最近合法档（本机 150% → DesktopScaleFactor 150、DeviceScaleFactor 180）。用户仍可在「高级」页把某张卡钉死成 100/125/150/175/200%。跟随本机时不写 `LearnedScalePercent`，换显示器不会被旧机器的结论盖住。
- 缩放档位 100/125/150/175/200/250/300/400/500；对忽略缩放的服务器记录标记并在下次连接使用已学到的生效档位。
- 远端桌面尺寸始终等于控件客户区的物理像素（不乘缩放比：本进程是 PerMonitorV2 感知，ClientSize 已是物理值），元素缩放只由连接前的 DesktopScaleFactor 表达。
- 会话内跟随窗口改分辨率（`UpdateSessionDisplaySettings`）按 1Remote 的口径传参数：`(w, h, w, h, 0, 缩放百分比, 100)` —— 缩放因子是**百分数**（150 而非 0x00018000），DeviceScaleFactor 恒 100。传 16.16 定点或让 device 跟着档位走，服务器会把元素缩放丢掉，表现为「连上时是 150%，拖一下窗口就变回 100%」。
- 代理：直连、HTTP CONNECT、SOCKS5 或继承全局设置；进程内本地 TCP 桥负责转发，RDP 仍走原生控件。

## 应用图标

- 图标是统一的猫帽男孩头像，一份素材覆盖全部出口：exe 资源图标（资源管理器/任务栏固定）、主窗口标题栏左上 20x20、任务栏分组图标、托盘（含溢出面板）、三个 WPF 窗口（主界面 / 连接编辑器 / 设置）的标题栏、连接窗口标签条左侧 16x16、`SmokeRdpForm`。
- 素材在 `src/MGRemote.App/Assets/MGRemote.ico`（10 帧：16/20/24/32/40/48/64/96/128/256）与 `Assets/MGRemote.png`（256x256，WPF 用）。`MGRemote.App.csproj` 用 `<ApplicationIcon>` 写进 PE 资源，两条 `<Resource Include>` 打进程序集资源。
- 运行期统一走 `Services/AppIcon.cs`：`WinForms`（`Form.Icon`）、`WindowIcon`（托盘，从 ico 里挑 ≥32 的最大帧）、`Png`（WPF，`BitmapImage` 已 `Freeze`）、`Small(n)`（WinForms 标签条用的 n×n Bitmap）。不要再在各处自己 `new Icon(...)` 或画位图。
- 生成脚本 `artifacts/icon/build6.py`（Python + Pillow）。两条必须守住的细节：源图透明处的 RGB 是杂色，缩放前要把 `alpha==0` 的像素 RGB 抹白再合成，否则轮廓渗紫边；ICO 多帧要显式传 `sizes` 列表并保存 256 那帧，否则 Pillow 只写单帧。

## 验收模式

- `--smoke`：无界面直连截图；`--ui-smoke`：走真实主界面+连接窗口，可配 `--host --port --user --pass --proxy --scale --screenshot --exit-after`（`--resolution`、`--width`、`--height` 仍接受但一律忽略）。配合 MGREMOTE_CONN_DEBUG 加 7 个探针变量（MGREMOTE_CONN_DRAG_SEQ / _DRAG_DX / _DRAG_AGAIN / _SHRINK_H / _MAXIMIZE / _MOVE / _CLICK_CAPTION）做窗口行为取证。详见 docs/testing.md。