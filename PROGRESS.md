# MGRemote 进度

> 用途：跨对话续接上下文。只记当前状态与仍有效的结论，不记逐轮流水、探针读数与历史阶段。
> 项目根：`D:\dsh\MGRemote`（git 仓库）。

## 当前状态

| 阶段 | 状态 |
| --- | --- |
| 主体功能 | ✅ 完成 |
| BUG-1 编辑器「显示」页文字重叠 | ✅ 修完，build/test 过，**用户已点验通过** |
| BUG-2 标题栏上方 (243,243,243) 灰带 | ✅ 修完，逐像素与首次提交同构，**用户已点验通过** |
| BUG-3 标签条上方 10~11px 纯白白带 | ✅ 修完（`WM_NCCALCSIZE` 消息号 0x0031→0x0083 + 普通窗口不再缩顶边），build 0 错误 / test 34/34 / `--ui-smoke` 逐像素过，**用户已点验通过** |
| BUG-4 全屏标签条未贴屏幕右沿（✕ 停在旧窗口右端） | ✅ 修完（全屏分支只重排条上子控件、按钮一律贴 `_strip` 自己的右缘），build 0 错误 / test 34/34 / 几何探针逐像素过（含「全屏进出后精确回到原窗口尺寸」），**用户已点验通过** |
| BUG-5 最大化标签条上方约 5px 浅色带 | ✅ 修完（`WM_NCCALCSIZE` 最大化分支改为按工作区夹取客户区，不再按边框猜），build 0 错误 / test 34/34 / `client=3840x2088@0,0 == work` 逐像素过，**用户已点验通过** |
| BUG-C（用户新报）rk 连接时分辨率/比例未生效、拖窗口后失效 | ✅ **11-29 真因已找到并修复，用户已点验通过**：会话内改分辨率的两个缩放因子之前按 16.16 定点传（0x00018000），服务器当无效值丢掉，于是「连上 150%、拖一下窗口掉回 100%」。改成 1Remote 的百分数口径 `(w, h, w, h, 0, 150, 100)` 后 150% 全程保持（实测横带 59px，拖边/最大化/失焦回焦共 14 态不变），`src/MGRemote.App/Rdp/RdpSession.cs` 的 `TryChangeResolution`。**订正：09:47 那次「DeviceScaleFactor=100 就黑画布」是假象——服务器上残留着被强杀客户端的挂住会话，新连接复用它一帧不画（100% 连也黑），mstsc 正常连一次再正常断开后立刻恢复；探针已全部改成 WM_CLOSE 优雅收场。** 另：容器尺寸仍按控件物理像素请求（不乘缩放比），见 docs/features.md。历史背景与仍待用户定的部分：这台 23.238.50.164:33890 **认缩放**（100% 时远端任务栏横带 37px，150% 时 57px，1.54 倍），拖动窗口的跟随也正常（`CONN_REFIT_REQ queued target=1100x686` → `CONN_REFIT 1100x731->1100x686` → `CONN_DYNRES_OK 1100x686`；全屏 3840x2054→3840x2160 同样 OK）。已改一处：缩放校验不再把「用户正在拖边 / 正在请服务器改分辨率」这段正常等待算进 20 秒预算（`src/MGRemote.App/ConnectionForm.cs` 的 `_scaleGrace` + `ScaleGraceTicks=12`，:85 / :92 / :1384 / :1403-1415，日志 `RDP_SCALE_WAIT_SETTLE`），并撤销两处错误口径（按控件宽折算横带 + `LearnedScaleBandUnit`；清 `WS_CAPTION`——未打补丁的日志里 `CONN_FS_STYLE style=160F0000`，句柄上从来没有那一位）。「没有 100% 基准」已改为自动校准腿（见下方第 2 条与 docs/known-issues.md）。真连验收（`artifacts/rkfix/run-fixed-pair.ps1`，产物 `run-a100.out.txt` / `run-b150.out.txt` / `connections.json.after-acceptance`）：01:37 按 100% 连 → `RDP_SCALE_BASELINE_SAVED band100=37`；01:38 按 150% 连 → `MEASURE band=57 band100=37` → **`RDP_SCALE_OK`**（旧版这里是 6 次 `RDP_SCALE_NO_BASELINE` 或 20 秒 `RDP_SCALE_TIMEOUT`）；01:43 把基准清 0 复现用户卡片状态 → 只有 `RDP_SCALE_NO_BASELINE` 一句、之后不再有 `RDP_SCALE_WAIT_FIT`/`TIMEOUT` 的误导结论；三轮拖动全程 `CONN_DYNRES_OK`。宽限分支 `RDP_SCALE_WAIT_SETTLE` 这三轮都没触发（这台一有基准就秒判，无基准就直接收尾），留作观察项。其余取证：`artifacts/rkfix/`（`run-evidence.ps1`、`probe-col.ps1`、`log-after-b150.log`）。用户的 `connections.json` 已从 `connections.json.bak` 还原（4 张卡、`band100` 仍为 0，测试写进的是 id 为 ui-smoke 的那张）。 |
| 缩放跟随本机 + 编辑器整理（用户 m05904） | ✅ **11-29 真连验收通过**：画面缩放默认跟随本机显示缩放（1Remote 同款，`ScalePercent = 0` + `Services/ScreenScale.cs` 探测 DPI 填 `SystemScalePercent`），缩放下拉从「显示」页挪到「高级」页，代理页预填 `127.0.0.1 : 7890`。真连 150% 跟随本机：连接 1352x1002 横带 59 / 拖宽 1652x1002 仍 59 / 拖回 1712x1002 仍 59（`RDP_SCALE_MEASURE band=57 band100=37` → `RDP_SCALE_OK`，全程 `CONN_DYNRES_OK`），截图壁纸铺满、图标 5 列密排，与用户给的 1Remote 证据图同形态。build 0 错误 0 警告 / test 34/34。 |
| 连接窗口记住拖动后的尺寸/位置（用户 m06264） | ✅ **11-29 真连验收过，待用户点验**：正常关闭连接窗口时把几何写回卡片 `Window`，下次连接直接还原。新增 `ConnectionStore.Update(id, mutate)` 只改目标字段（原来是整条 `Upsert` 旧快照，把 `MainWindow` 刚存下的几何和缩放校验学到的档位一起盖回去 —— 13:44 实测重现），`MainWindow.WindowClosed` 存完同步内存卡片；`CaptureGeometry` 最大化时保留 `RestoreBounds`（否则下次「还原」得到跟屏幕等大的普通窗）；还原前 `OnSomeScreen` 改判「标签条与任一屏交集 ≥120px 宽」+ 新增 `FitOnScreen` 按工作区夹取（5000x3000 卡片实测还原 3840x1988）。build 0 错误 / test 36/36；真连 4 阶段见 docs/changelog.md 0.1.1 条（几何小节）。 |
| 应用图标（用户 m06832） | ✅ **11-30 完成，待用户点验**：猫帽男孩头像一份素材全覆盖 —— exe 资源（`ApplicationIcon`）、主窗口/编辑器/设置三个 WPF 窗口标题栏、任务栏分组、托盘（含溢出面板）、连接窗口标签条左侧 16x16、`SmokeRdpForm`。新增 `Services/AppIcon.cs` 统一出口（`WinForms` / `WindowIcon` / `Png` / `Small(n)`），删掉原来手绘的蓝底 "M" 位图。素材 `Assets/MGRemote.ico`（10 帧 16…256）+ `Assets/MGRemote.png`。build 0 错误 / test 36/36；六处截图取证见 docs/changelog.md 0.1.2 条。 |
| 最小化→恢复闪黑（用户 m07441） | ✅ **12-01 修完，用户已点验通过**（「测试通过」）：根因是最小化瞬间 WinForms 的 `Resize` 带退化客户区 `237x5` 进来，程序当成用户意图的新尺寸，`RequestRefit()` 真的向服务器发了 `UpdateSessionDisplaySettings(237,5)`（日志 `CONN_REFIT 1130x686 -> 237x5` → `RDP_DYNRES_FAIL E_FAIL` → 恢复时 `1130x686 -> 1130x686`），控件表面重建、恢复后等服务器首帧 → 黑一下。改成最小化态两道守卫：`Resize` 里 `WindowState == Minimized` 直接 return，`RequestRefit()` 加 `skip_minimized` 短路。取证（干净探针 `artifacts/minfix_probe9.py`，150%，3 秒逐帧）：修前 `UNIQ=6` 且 `dark=0.367`，修后三轮均 `UNIQ=1`、日志零 `CONN_REFIT`。build 0 错误 / test 36/36；详见 docs/changelog.md 0.1.3 条。 |

11-29 BUG-C 已被用户点验通过（「我这边测试通过」）。随后按用户要求做了一次仓库整理：清空远端 `github.com/maogepw/MGRemote` 并重传当前这版源码+文档（单一历史，旧 7 个提交不保留）；整理内容见 docs/changelog.md 的 0.1.1 条（明文口令改为环境变量、文档测试数 30/30、8 处失效文档引用重定向、`.gitignore` 重新忽略 `artifacts/`）。用户按「一个一个修、改完点验」的节奏逐个报远程桌面 bug。

## 技术形态

WPF 主界面 + 独立 STA 线程 WinForms（`ConnectionForm`）承载 mstscax ActiveX（CLSID `8B918B82-7985-4C24-89DF-C33AD2BBFBCD`，RDP 控件 v10）。代理走本地 TCP 转发桥（HTTP CONNECT / SOCKS5）。凭据 DPAPI 加密，entropy `MGRemote.v1`。窗口只有自适应与全屏两种模式。

## 关键约束

- 连接过程不得弹对话框；改窗口尺寸不得断开会话；定点修复、不顺手重构。
- 每次改动必须 `dotnet build MGRemote.sln -c Release`（0 错误）+ `dotnet test tests/MGRemote.Core.Tests -c Release`（36/36）。
- 窗口几何改动必须 `MGREMOTE_CONN_DEBUG=1 --ui-smoke` 取证；见 docs/testing.md。
- ui-smoke 会改写 `%APPDATA%/MGRemote/connections.json` 的 `ui-smoke-test` 卡片，收尾从备份恢复。
- 文档与代码不一致时以源码为准：写文档前 grep 确认标签/参数真在 src 里存在。
- 窗口几何的硬事实：`WM_NCCALCSIZE = 0x0083`（0x0031 是 WM_GETFONT，曾写错导致自定义客户区整段失效）。现在顶边无非客户区，上边不是系统尺寸柄，只有左/右/下是；实测边框 11px/边（144 DPI），纵向 NC = 11（只有下边）。

## 发布

- **v0.1.3（2026-12-01）已发布**：`publish/MGRemote-win-x64`（自包含 win-x64，467 个文件 / 169,396,114 B）+ 绿色版 `MGRemote-v0.1.3-win-x64.zip`（70,800,877 B，桌面）；仓库打 tag `v0.1.3`，提交 `37d271e`。发布版冒烟 `UI_SMOKE_OK connected+disconnected`、`RDP_SCALE_MEASURE band=57 band100=37` → `RDP_SCALE_OK`；从 zip 解出来的 exe 同样跑通。版本号在 `src/MGRemote.App/MGRemote.App.csproj` 的 `<Version>`（= **0.1.3**）。
- **v0.1.2（2026-11-30）已发布**：`publish/MGRemote-win-x64`（自包含 win-x64，467 个文件 / 169,396,082 B）+ 绿色版 `MGRemote-v0.1.2-win-x64.zip`（70,800,838 B，桌面）；仓库打 tag `v0.1.2`，提交 `f43e466`。发布版冒烟 `UI_SMOKE_OK connected+disconnected`、`RDP_SCALE_MEASURE band=57 band100=37` → `RDP_SCALE_OK`；从 zip 解出来的 exe 同样跑通。
- v0.1.1（2026-11-29）已发布：`publish/MGRemote-win-x64`（自包含 win-x64，259 个文件 / 161 MB）+ 绿色版 `MGRemote-v0.1.1-win-x64.zip`（67 MB，解压即用）；仓库打 tag `v0.1.1`，上一版打 `v0.1.0`。发布版冒烟：`MGRemote.exe --ui-smoke` 走通 `UI_SMOKE_OK connected+disconnected`、`RDP_SCALE_MEASURE band=57 band100=37` → `RDP_SCALE_OK`，从 zip 解出来的 exe 同样跑通。

版本号唯一来源是 `src/MGRemote.App/MGRemote.App.csproj` 的 `<Version>`（当前 **0.1.3**，ProductVersion 形如 `0.1.3+commit`）。发布流程见 docs/build-and-release.md。

## 下一步

1. BUG-1 / BUG-2 / BUG-3 / BUG-4 / BUG-5 / BUG-C、「缩放跟随本机 + 编辑器整理」、「连接窗口记住拖动后的尺寸/位置」已由用户点验通过；「应用图标」「最小化→恢复闪黑」均已由用户点验通过，其中**最小化→恢复闪黑作为 v0.1.3 打包发布**。v0.1.1 / v0.1.2 / v0.1.3 均已重新 publish、打包 zip 并跑过发布版 smoke（见「发布」段）。
2. 卡片没有 100% 基准的拿法已定并实现：自动校准腿——`ScalePlanner.NeedsBaselineFirst` 为真时先按 100% 连一腿量基准，`ContinueAfterCalibrate` 断开等 `CalibSettleMs`（默认 8000ms，`MGREMOTE_CALIB_SETTLE_MS` 可覆盖）再按用户档位重连，`_calibTried` 保证一条会话只校准一次。详见 docs/known-issues.md 与 docs/changelog.md 的 0.1.1 条（自动校准腿）。
3. 新增观察项：服务器上被强杀客户端留下的挂住会话，会让新连接整块黑画布且一帧不重绘（100% / 150% 都一样），只能等服务器放掉它或用别的客户端（mstsc）连一次。真连判据连续刷 `RDP_SCALE_WAIT_PAINT band=200` 二十轮时，先怀疑这个，不要去调缩放参数。

## 取证速查

- 日志在 `%APPDATA%\MGRemote\logs\app-YYYYMMDD.log`（git-bash 里写 `"$APPDATA/MGRemote/logs/…"`）。
- ui-smoke 用法与回归矩阵见 docs/testing.md。
