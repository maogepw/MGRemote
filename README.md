# MGRemote

Windows 上的轻量级远程桌面客户端。WPF 主界面 + 独立 WinForms 连接窗口承载 Microsoft RDP ActiveX（mstscax），对标 1Remote 的窗口形式：画面铺满客户区、系统非客户区边框可拖、自适应尺寸与全屏、代理转发、缩放协商与凭据保存。

## 版本

当前 v0.1.1（2026-11-29）。发布产物：自包含 win-x64 目录与绿色版 zip，见 docs/build-and-release.md。历史变更见 docs/changelog.md。

## 功能

- 连接管理：新建/编辑/删除/搜索连接卡片，分组，按连接记住窗口位置与尺寸。
- 画面尺寸自适应：窗口尺寸变化时会话分辨率跟随新客户区、不断连，全屏铺满整块显示器。旧 connections.json 里的 `resolution: 1` 加载时自动迁成自适应。
- 窗口行为：标签条拖动、四边/四角系统拖放缩放、最大化客户区贴合工作区、退出全屏精确还原尺寸。
- RDP 功能面：剪贴板/磁盘/打印机重定向、音频模式、位图缓存、证书校验、自动重连、Ctrl+Alt+Del 发送。
- 缩放：默认跟随本机显示缩放（1Remote 同款），也可在「高级」页把单张卡钉死成 100/125/150/175/200%；协商 DesktopScaleFactor（100/125/150/175/200/250/300/400/500），记录服务器实际生效档位。
- 代理页默认预填本机 Clash 混合端口 127.0.0.1 : 7890（HTTP 与 SOCKS5 通用）。
- 代理：每连接可直连/HTTP CONNECT/SOCKS5，或继承全局设置；本地 TCP 桥在进程内转发。
- 安全：凭据用 Windows DPAPI 加密后存于 %APPDATA%/MGRemote/connections.json，不落明文。

## 快速开始

源码运行：

```bash
dotnet build MGRemote.sln -c Release
dotnet run --project src/MGRemote.App -c Release
```

发布版：

```bash
dotnet publish src/MGRemote.App/MGRemote.App.csproj -c Release -r win-x64 --self-contained -o publish/MGRemote-win-x64
cd publish/MGRemote-win-x64 && ./MGRemote.exe
```

带 `--self-contained` 发布出来的目录开箱即用，不需要目标机器装 .NET。详见 docs/build-and-release.md。

## 目录结构

| 路径 | 内容 |
| --- | --- |
| src/MGRemote.App | WPF 主程序、连接窗口（RDP ActiveX 集成） |
| src/MGRemote.Core | 配置模型、DPAPI 存储、代理桥、缩放策略（无 UI 依赖） |
| tests/MGRemote.Core.Tests | xUnit 单元测试（36 个） |
| tools | 构建辅助脚本（发布只需 gen-mstsclib-interop.ps1） |
| docs | 规范文档（features/architecture/build-and-release/testing/known-issues/changelog） |
| publish | 发布输出（发布时生成，不入库） |

## 文档

- 功能清单：docs/features.md
- 架构说明：docs/architecture.md
- 构建与发布：docs/build-and-release.md
- 测试与验收：docs/testing.md
- 已知问题：docs/known-issues.md
- 变更记录：docs/changelog.md

## 环境要求

Windows 10/11 x64；RDP 服务器开启远程桌面。源码构建需要 .NET 8 SDK（Windows 桌面工作负载）。