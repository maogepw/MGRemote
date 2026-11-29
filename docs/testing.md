# 测试与验收

## 单元测试

`dotnet test tests/MGRemote.Core.Tests -c Release`：36/36 通过（代理桥、缩放策略、存储往返）。缩放策略一组覆盖「跟随本机忽略已学到档位」「卡片固定档位优先于本机」「跟随本机克隆不把本机值写进 JSON」「ClampPercent 夹 100–500」；存储一组覆盖「Update 只改目标字段、不覆盖刚写入的几何」「删卡后 Update 不复活」「WindowGeometry.IsUsable 不落盘」。

## 命令行验收模式

- `--smoke`：无界面直连并截图。
- `--ui-smoke`：走真实主界面 + 独立连接窗口，参数 `--host --port --user --pass --proxy --scale --screenshot --exit-after`。解析在 src/MGRemote.App/Services/CommandLine.cs。
- `--resolution custom|fit`、`--width`、`--height` 仍接受但一律忽略（只为旧脚本兼容），行为恒为自适应。
- 内置测试机口令**不写在源码里**：没给 `--pass` 时从环境变量 `MGREMOTE_SMOKE_PASS` 取（`src/MGRemote.App/App.xaml.cs:149`），都没有就留空让登录自己失败。自动化脚本一律走 `--pass` 或该变量。
- 探针环境变量（src 里全部 8 个，都要配合 MGREMOTE_CONN_DEBUG=1 才有输出）：
  - MGREMOTE_CONN_DEBUG=1：输出窗口几何诊断（CONN_MINMAX、CONN_REFIT、GEOMETRY_PERSISTED 等）。
  - MGREMOTE_CONN_DRAG_SEQ="dx:pause,dx:pause"：多段拖右边缘，每段后停顿再取证。
  - MGREMOTE_CONN_DRAG_DX=<px>：单次拖边位移。
  - MGREMOTE_CONN_DRAG_AGAIN=1：对同一边连续重按三次。
  - MGREMOTE_CONN_SHRINK_H=<px>：拖完再缩高度（验证上下边不受标签条影响）。
  - MGREMOTE_CONN_MAXIMIZE=1：最大化/还原探针。
  - MGREMOTE_CONN_MOVE=1：标签条拖动探针。
  - MGREMOTE_CONN_CLICK_CAPTION=1：点自绘标签条上的按钮（CONN_CLICK_CAPTION、CONN_CAPTION_BTN）。
  - MGREMOTE_UI_SMOKE_HOLD=1：连上并截图后不断开，窗口留着给外部探针/人工取证（配合 WM_CLOSE 收场，别 Kill）。
  - MGREMOTE_CALIB_SETTLE_MS=<ms>：覆盖自动校准腿断开到第二腿连接之间的等待（默认 8000，见 docs/known-issues.md）。
  - MGREMOTE_EDITOR_SHOT=<png 路径>、MGREMOTE_EDITOR_SHOT_TAB=<0..4>：首帧后自动打开新建连接编辑器、切到指定页并截图退出。

## 回归矩阵

改窗口几何至少要跑下面两类，每组都要多段拖边+停顿、连续重按三次、标签条拖动、全屏进出、最大化/还原，再看日志 CONN_* 与截图像素：

1. 自适应常规组：拖动后会话分辨率跟随（CONN_REFIT、CONN_DYNRES_OK，checks=0，reconnected=False）；无宿主滚动条；最大化客户区=工作区 3840x2088；全屏进出后精确回到原窗口尺寸；scan_grey.py 复核无连续灰带。
2. 旧数据兼容组：RUN1 用含 `resolution: 1` 的旧 connections.json 启动，确认加载不抛异常、保存后迁成 0；RUN2 带 `--resolution custom --width 1920 --height 1080` 启动，确认实际按自适应跑、截图无灰边无滚动条。

## 关键日志标签

按 src 实况列。常用：CONN_WINDOW_OPENED、CONN_WINDOW_SHOWN、CONN_GEOMETRY_CAPTURED、CONN_GEOMETRY_DEFAULT、CONN_GEOMETRY_RESTORE、CONN_CLIENT_FIX、CONN_CLIENT_UNRESOLVED、CONN_MINMAX、CONN_SIZE_MOVE、CONN_HITTEST_DBG、CONN_DRAG_PRESS、CONN_DRAG_STEP、CONN_DRAG_SEQ、CONN_DRAG_SHRINKH、CONN_MOVE_PROBE、CONN_MAX_PROBE、CONN_MAX_FIX、CONN_MAX_NC、CONN_REFIT、CONN_REFIT_REQ、CONN_REFIT_TICK、CONN_REFIT_SKIP、CONN_DYNRES_OK、CONN_DYNRES_IGNORED、CONN_DPI_CHANGED、CONN_FULLSCREEN、CONN_FS_STYLE、CONN_FS_OVERLAY、CONN_CAPTION_BTN、CONN_CAPTION_SYNC、CONN_STRIP_SHOW、CONN_CLICK_CAPTION、CONN_SEND_CAD、CONN_LOGIN_COMPLETE、CONN_LOGON_ERROR、CONN_USER_DISCONNECT、CONN_RECONNECT_REQUEST、CONN_WINDOW_CLOSED、GEOMETRY_PERSISTED、UI_SMOKE_START、UI_SMOKE_SCREENSHOT、UI_SMOKE_PROFILE_SAVED、UI_SMOKE_DISCONNECT、UI_SMOKE_OK、UI_SMOKE_FAIL。日志位于 %APPDATA%/MGRemote/logs/app-YYYYMMDD.log。

## 像素复核

截图复核画面铺满客户区、无连续灰带、窗口顶边无异常色带；缩放相关还要看「远端任务栏横带高」是否随档位变（150% 时 57~59px、100% 时 37~39px，同一台服务器同一控件尺寸下比），横带不变就是元素缩放被服务器丢了；顶边的合格形态是「2px DWM 描边之后紧跟标签条底色 (247,248,250)」，不得出现整行纯白（那是 WM_NCCALCSIZE 未生效的表现）；顶边判读时 Y 必须取同一次 `CONN_LAYOUT_DBG` 的 `win=` 顶边（窗口每轮会移动几像素，沿用旧 Y 会错位）。截图与日志存临时目录，复跑 smoke 即可再生成，不入库。
