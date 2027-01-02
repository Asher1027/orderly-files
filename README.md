<div align="center">
  <img src="assets/guixu-logo.png" alt="归序 Logo" width="96">

  # 归序 2.0 · Orderly Files

  **把散乱文件，放回属于它们的位置。**

  Windows 本地文件工作台（WinUI 3 + .NET 10 Native AOT 后台服务）：支持目录结构扫描、自然语言与多模态 AI 智能分流、多窗口双栏与快速预览、悬浮球拖拽、全操作可撤销。

  [下载安装版](https://github.com/Asher1027/orderly-files/releases/download/v2.0.2/Guixu-2.0.2-Setup-win-x64.exe) · [下载便携版 (ZIP)](https://github.com/Asher1027/orderly-files/releases/download/v2.0.2/Guixu-2.0.2-Portable-win-x64.zip) · [使用指南](使用指南2.0.md)

  ![平台](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-4067d9?style=flat-square)
  ![版本](https://img.shields.io/badge/version-2.0.2-8b72df?style=flat-square)
  ![许可](https://img.shields.io/badge/license-MIT-24292f?style=flat-square)
</div>

## 下载与使用

前往 [Releases · 归序 2.0.2](https://github.com/Asher1027/orderly-files/releases/tag/v2.0.2) 下载，两个版本均内置运行时，无需额外安装 .NET：

| 版本 | 文件名 | 说明 |
| --- | --- | --- |
| **安装版** | `Guixu-2.0.2-Setup-win-x64.exe` | 双击安装，自动创建开始菜单快捷方式，可选桌面图标、开机自启与右键菜单 |
| **便携版** | `Guixu-2.0.2-Portable-win-x64.zip` | 完整解压后双击 `Guixu.App.exe` 即可运行 |

## 核心特性

- **目录结构扫描与自然语言优先**：添加托管文件夹时自动扫描已有子目录并沿用原有分类结构；支持填写自然语言整理说明，分类前对文档/PDF/Office/压缩包预读内容，对图片启用多模态视觉识别，无法确定去向的文件进入「建议中心」等待确认。
- **独立「AI 配置」工作台**：在自动化页提供顶层 AI 配置入口，支持 OpenAI Chat Completions、OpenAI Responses API（含 SSE 流式）及本地 Ollama，API Key 使用 Windows DPAPI 本地加密保存。
- **高效文件浏览与资源管理器级右键**：多窗口独立浏览、多标签页、双栏视图、收藏夹与懒加载目录树、标签与智能文件夹、空格键快速预览（Office 独立进程隔离）、批量重命名、精确查重与空间分析；完整覆盖「打开方式」、PowerShell / 终端适配、原生属性、可撤销 ZIP 压缩解压及 `Shift+右键` 系统原生扩展菜单。
- **零静默覆盖与可撤销**：重名自动编号、跨盘移动校验 SHA-256、归序回收区、悬浮球四区投放与全局搜索条（`Alt+S`），所有整理操作均可在时间线中随时 `Ctrl+Z` 撤销。

## 源码结构

```text
v2/
├── Guixu.slnx
├── Directory.Build.props
├── packaging/                 # Inno Setup 安装脚本与打包脚本
└── src/
    ├── Guixu.Core/            # 文件操作引擎、托管库、结构扫描、自然语言与多模态 AI 路由
    ├── Guixu.Ipc/             # 命名管道 IPC 协议与后台服务端
    ├── Guixu.Agent/           # Native AOT 后台常驻服务、托盘、悬浮球与全局热键
    ├── Guixu.App/             # WinUI 3 主工作台、聚光灯新手引导与快速搜索条
    └── Guixu.PreviewHost/     # Native AOT 独立隔离预览宿主
```

## 从源码构建

需要 Windows 10/11 x64 与 .NET 10 SDK：

```powershell
dotnet build v2/Guixu.slnx -c Release
dotnet publish v2/src/Guixu.Agent/Guixu.Agent.csproj -c Release -o v2/artifacts/agent
dotnet publish v2/src/Guixu.PreviewHost/Guixu.PreviewHost.csproj -c Release -o v2/artifacts/preview-host
dotnet publish v2/src/Guixu.App/Guixu.App.csproj -c Release -r win-x64 --self-contained true -o v2/artifacts/app
```

## 致谢

本项目由 [@Asher1027](https://github.com/Asher1027) 维护，[Google Gemini](https://github.com/apps/gemini-code-assist) 与 [Claude](https://github.com/claude) 协助开发与完善。
