# 功能清单

## 连接管理

- 新建/编辑/删除连接卡片；卡片字段：名称、主机、端口、用户名、域、密码、全屏连接、缩放百分比、智能缩放、剪贴板/磁盘/打印机重定向、音频、证书校验、位图缓存、自动重连、代理模式与配置。
- 主界面搜索框过滤连接；分类分组；按连接保存窗口位置/尺寸/最大化状态。
- 凭据用 DPAPI（entropy 固定）加密保存，读取时按当前用户解密。

## 连接窗口

- 主界面双击卡片弹出独立连接窗口；每个窗口一条 RDP 会话，可同时开多个。
- 顶部自绘标签条显示连接名与目标地址，提供最小化/最大化/关闭/全屏按钮；标签条本身可拖动整窗。
- 系统非客户区边框（Win11 圆角）支持鼠标拖四边/四角改变窗口尺寸；窗口尺寸只受显示器工作区限制。
- 只保留自适应窗口（对齐 1Remote）。旧 connections.json 里的 CustomWidth/CustomHeight 保留为只读兼容字段，resolution=1 的旧卡片加载时自动迁移为自适应（见 ConnectionStore.Load）。
- 自适应模式：窗口尺寸变化时会话分辨率跟随新客户区，不主动断开；全屏时画面铺满整块显示器，退出全屏精确回到原窗口尺寸。
- 最大化时客户区等于显示器工作区（不盖任务栏）。
- 悬停显示操作条，支持发送 Ctrl+Alt+Del。

## RDP 能力

- 基于 mstscax ActiveX（CLSID 8B918B82-7985-4C24-89DF-C33AD2BBFBCD，RDP 控件 v10）的会话，连接前设置 DesktopScaleFactor / DeviceScaleFactor。
- 缩放档位 100/125/150/175/200/250/300/400/500；对忽略缩放的服务器记录标记并在下次连接使用已学到的生效档位。
- 远端桌面尺寸始终等于控件客户区的物理像素（不乘缩放比：本进程是 PerMonitorV2 感知，ClientSize 已是物理值），元素缩放只由连接前的 DesktopScaleFactor 表达。
- 会话内跟随窗口改分辨率（`UpdateSessionDisplaySettings`）按 1Remote 的口径传参数：`(w, h, w, h, 0, 缩放百分比, 100)` —— 缩放因子是**百分数**（150 而非 0x00018000），DeviceScaleFactor 恒 100。传 16.16 定点或让 device 跟着档位走，服务器会把元素缩放丢掉，表现为「连上时是 150%，拖一下窗口就变回 100%」。
- 代理：直连、HTTP CONNECT、SOCKS5 或继承全局设置；进程内本地 TCP 桥负责转发，RDP 仍走原生控件。

## 验收模式

- `--smoke`：无界面直连截图；`--ui-smoke`：走真实主界面+连接窗口，可配 `--host --port --user --pass --proxy --scale --screenshot --exit-after`（`--resolution`、`--width`、`--height` 仍接受但一律忽略）。配合 MGREMOTE_CONN_DEBUG 加 7 个探针变量（MGREMOTE_CONN_DRAG_SEQ / _DRAG_DX / _DRAG_AGAIN / _SHRINK_H / _MAXIMIZE / _MOVE / _CLICK_CAPTION）做窗口行为取证。详见 docs/testing.md。