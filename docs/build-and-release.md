# 构建与发布

## 前置条件

- Windows 10/11 x64； Visual Studio 2022 或 .NET 8 SDK（Windows 桌面工作负载）。
- 仓库包含 src/MGRemote.App/libs/MSTSCLib.dll（预生成 interop）；若需重新生成，运行 tools/gen-mstsclib-interop.ps1。

## 构建

在仓库根目录执行（确认没有 MGRemote.exe 正在运行）：

```bash
dotnet build MGRemote.sln -c Release
dotnet test tests/MGRemote.Core.Tests -c Release
```

## 发布

```bash
dotnet publish src/MGRemote.App/MGRemote.App.csproj -c Release -r win-x64 --self-contained -o publish/MGRemote-win-x64
```

带 `--self-contained` 发布出来的目录包含 MGRemote.exe、MGRemote.dll、MSTSCLib.dll 及全部 .NET 运行时文件，xcopy 即可部署，不需要目标机器装 .NET。

去掉 `--self-contained` 就是框架依赖发布：目录只有 8 个文件约 1.2 MB（MGRemote.exe、MGRemote.dll、MGRemote.deps.json、MGRemote.runtimeconfig.json、MSTSCLib.dll 等），MGRemote.runtimeconfig.json 要求 Microsoft.NETCore.App 8.0.0 + Microsoft.WindowsDesktop.App 8.0.0，目标机器必须先装 .NET 8 桌面运行时。交付前按上面的命令 publish 成自包含版即可开箱即用。

## 发布版冒烟

```bash
cd publish/MGRemote-win-x64
MGRemote.exe --ui-smoke --host HOST --port 3389 --user USER --pass PASS --resolution fit --scale 100 --screenshot SCREENSHOT.png --exit-after 180000
```

看到日志 UI_SMOKE_OK 即通过。窗口行为取证另需 MGREMOTE_CONN_DEBUG=1，见 docs/testing.md。`--resolution`、`--width`、`--height` 只被接受不生效，留着是为了旧脚本能跑。

## 发布产物与版本号

- 版本号写在 `src/MGRemote.App/MGRemote.App.csproj` 的 `<Version>`，会带进 exe/dll 的 FileVersion/ProductVersion。
- 发布目录：`publish/MGRemote-win-x64`（自包含，xcopy 即用，目录约 161 MB / 259 个文件）。
- 绿色版 zip：把发布目录打包成 `MGRemote-v{版本}-win-x64.zip`，解压即可运行，不需要安装、不写注册表（用户数据仍在 `%APPDATA%/MGRemote`）。
- 当前版本：**v0.1.3（2026-12-01）**；上一版 v0.1.2（2026-11-30）、v0.1.1（2026-11-29）、v0.1.0（2026-11-28）。
- v0.1.3 发布事实：`publish/MGRemote-win-x64` 自包含 467 个文件 / 169,396,114 B（161 MB）；`FileVersion=0.1.3.0`、`ProductVersion=0.1.3+37d271e93b5a672c186e2ad3de98fb5e6707577c`；绿色版 `MGRemote-v0.1.3-win-x64.zip`（70,800,877 B / 68 MB，放桌面，SHA256 `372993A7BF1A6EAA45A7EB3DD4BF65A7B9F234731B3FF6175E0171C7BA11069D`）。发布版与 zip 解压出的 exe 都跑过 `--ui-smoke`：`UI_SMOKE_OK connected+disconnected` + `RDP_SCALE_MEASURE band=57 band100=37 → RDP_SCALE_OK`。
- v0.1.2 发布事实：467 个文件 / 169,396,082 B；绿色版 `MGRemote-v0.1.2-win-x64.zip`（70,800,838 B）。

## 仓库打包

tools/pack-repo.ps1 生成一份仅含源码/文档/必需脚本的干净副本（排除 publish/、bin/、obj/），用于交付或归档。