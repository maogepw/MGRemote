# AGENTS.md

## 项目约定

- 目标框架 net8.0-windows，WPF + WinForms 互操作；RDP 走 mstscax ActiveX（libs/MSTSCLib.dll）。
- 每次改动后必须 `dotnet build MGRemote.sln -c Release`（0 错误）和 `dotnet test tests/MGRemote.Core.Tests -c Release`（30/30）。
- 连接窗口几何改动必须用 MGREMOTE_CONN_DEBUG=1 的 --ui-smoke 取证；回归矩阵与探针变量见 docs/testing.md。
- 发布前确认无 MGRemote.exe 运行；发布目录 publish/MGRemote-win-x64 重新 publish 后再跑一遍发布版 smoke。
- ui-smoke 会改写 %APPDATA%/MGRemote/connections.json 的 ui-smoke-test 卡片；收尾务必从备份恢复。
- 日志/截图/发布包等临时产物不入库；源码构建缓存 bin/obj 也忽略。

## 代码风格

- 用中文注释解释「为什么」（尤其是 Win32/WinForms 时序坑），代码标识符保持英文。
- Win32 P/Invoke 集中在 ConnectionForm.cs 附近，使用显式 DllImport；保守处理可空引用（Nullable enable）。
- 新功能写进 docs/features.md，改动写进 docs/changelog.md，当前状态写进 PROGRESS.md。
- 规范文档只留 docs/ 下六份（features/architecture/build-and-release/testing/known-issues/changelog）。
- 文档与代码不一致时以源码为准：先 grep 确认标签名、环境变量、命令行参数真在 src 里存在，再往文档里写。

## 不做的改动

- 不恢复 wfreerdp 外部引擎方案；不用自绘子公司窗口边框替代系统非客户区。
- 不把凭据明文写入任何文件；DPAPI entropy 保持 MGRemote.v1。
