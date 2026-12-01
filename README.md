# LMU Power Pack

[![Latest release](https://img.shields.io/github/v/release/sNaticY/lmu-power-pack?label=release)](https://github.com/sNaticY/lmu-power-pack/releases/latest)
[![Windows release](https://github.com/sNaticY/lmu-power-pack/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/sNaticY/lmu-power-pack/actions/workflows/release.yml)
[![Support on Patreon](https://img.shields.io/badge/Patreon-Support-E85D4A?logo=patreon&logoColor=white)](https://www.patreon.com/cw/lmupowerpack)

LMU Power Pack is an unofficial Windows career companion for Le Mans Ultimate. It sets up practice and race weekends, loads them to the pit garage, and reads completed sessions for your career record. You click **Start Driving** in LMU when you are ready.

LMU Power Pack 是面向《Le Mans Ultimate》的非官方 Windows 生涯助手。它会配置练习和赛事周末、加载至维修车库，并读取已完成的节次以更新生涯记录。准备就绪后，由你在 LMU 中点击 **开始驾驶**。

## Build from source / 从源码构建

Use Windows x64, the .NET 10 SDK selected by [global.json](global.json), PowerShell 7 (`pwsh`), and a Rust toolchain for `x86_64-pc-windows-msvc` with Rust 2024 edition support. The desktop app uses Microsoft Edge WebView2 Runtime. Install Le Mans Ultimate separately to use the game integration.

使用 Windows x64、[global.json](global.json) 指定的 .NET 10 SDK、PowerShell 7（`pwsh`），以及支持 Rust 2024 版的 `x86_64-pc-windows-msvc` Rust 工具链。桌面应用需要 Microsoft Edge WebView2 Runtime。游戏联动需要单独安装《Le Mans Ultimate》。

```powershell
dotnet build LMUPowerPack.slnx -c Release
dotnet run --project App/LMUPowerPack.App.csproj -c Release --no-build
```

In the app, complete the LMU installation and career profile setup, then choose a practice session or **Qualify and Race** on the map. The optional artwork import uses your local LMU installation. The Windows installer build script takes a release version, the path to Inno Setup's `ISCC.exe`, and the signed Microsoft WebView2 Evergreen Standalone Installer for Windows x64. [Installer script](Installer/Build-Installer.ps1)

在应用中完成 LMU 安装路径和生涯档案设置，然后在地图上选择练习或 **排位和正赛**。可选的素材导入使用本机 LMU 安装。Windows 安装包脚本接收版本号、Inno Setup 的 `ISCC.exe` 路径和经 Microsoft 签名的 Windows x64 WebView2 Evergreen 独立安装程序。[安装包脚本](Installer/Build-Installer.ps1)

## Tests and content / 测试与生涯内容

Run the automated checks from the repository root. The JavaScript tests require Node.js. These checks can run without LMU installed.

从仓库根目录运行以下自动化检查。JavaScript 测试需要 Node.js。这些检查无需安装 LMU。

```powershell
dotnet test LMUPowerPack.slnx -c Release
node --test Tests/map-connections.test.mjs Tests/error-reporting.test.mjs Native/LmuContextBridge/context.test.mjs
```

The app loads the file-authored career pack from its installed `Content` directory. Edit the source file to change events, goals or map layout. [Career content](App/Content/careers.json)

应用从安装目录的 `Content` 读取生涯内容。赛事、目标和地图布局通过编辑源文件修改。[生涯内容](App/Content/careers.json)

## Privacy and feedback / 隐私与反馈

Career data, local logs and driving recordings are stored on your PC. Automatic error reporting and automatic update checks are off by default. When enabled in Settings, error reporting sends limited diagnostic data to Sentry and update checks contact GitHub Releases. Settings also describes what error reports contain and how to disable sending or request deletion. If you share a diagnostics export, review its contents before attaching it to a public issue. [Bug report template](.github/ISSUE_TEMPLATE/bug_report.yml)

生涯数据、本地日志和驾驶录制保存在本机。自动错误上报和自动检查更新默认关闭。在设置中开启后，错误上报会向 Sentry 发送有限的诊断信息，检查更新会访问 GitHub Releases。设置中也列出了上报的数据和关闭上报、申请删除的方法。向公开 Issue 附加诊断文件前，请先检查内容。[问题反馈模板](.github/ISSUE_TEMPLATE/bug_report.yml)

The bundled DejaVu Sans font includes its own license notice. [Font license](App/wwwroot/assets/font-license.txt)

随附的 DejaVu Sans 字体带有独立的许可声明。[字体许可](App/wwwroot/assets/font-license.txt)
