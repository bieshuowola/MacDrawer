# MacDrawer

轻量、丝滑的 Windows 桌面抽屉应用（.NET 8 WPF + WinForms），将桌面图标与常用应用收纳进可随时唤出的任务栏上方毛玻璃抽屉中，让桌面回归纯净。

## 核心特性

- **实时毛玻璃与 Genie 漏斗动画**：基于 D3D11 / DirectComposition HLSL 渲染的 S 漏斗展开与收起动画（SwapChain 复用），并支持开启「减少动画效果」。
- **Launchpad 风格应用文件夹**：内置应用文件夹系统，可将多个图标拖拽合并归类，支持自定义命名与整理。
- **物理弹簧拖拽让位**：基于临界阻尼弹簧模型驱动的图标拖拽排序，手感顺滑跟手。
- **灵活的外观与布局**：支持跟随系统 / 浅色 / 深色外观模式、多显示器选择、自定义图标大小、可见行数与列数，以及单击或双击打开图标。
- **独立双快捷键录制**：可分别设置「弹出／收起抽屉」与「固定／取消固定抽屉」快捷键，支持单键或 2～4 键组合，自动防冲突，并在全屏游戏和文本输入场景下防误触。
- **静默开机自启**：自启时携带 `--background` 参数静默驻留系统托盘，启动时不弹出抽屉、不抢占焦点，并自动修复丢失参数的启动项。
- **任务栏入口与纯净托盘**：支持一键请求固定到任务栏（单击任务栏图标唤出或收起抽屉），桌面快捷方式用于直接打开设置，单实例运行。

## 系统要求

- **操作系统**：Windows 10 2004（Build 19041）或 Windows 11（64 位 / x64）
- **运行环境**：[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（`v1.1.4` 为框架依赖构建，体积轻巧，首次运行前需确保已安装）

可通过以下命令快速安装 `.NET 8 Desktop Runtime (x64)`：

```powershell
winget install Microsoft.DotNet.DesktopRuntime.8
```

## 下载与安装

前往 [Releases](https://github.com/bieshuowola/MacDrawer/releases/latest) 页面下载 `v1.1.4`：

| 文件 | 说明 |
| --- | --- |
| `MacDrawer-1.1.4-win-x64-Setup.exe` | **推荐安装版**（当前用户目录免管理员权限安装，可选创建桌面快捷方式与开机自启） |
| `MacDrawer-1.1.4-win-x64-Portable.zip` | **便携免安装版**（解压后直接运行 `MacDrawer.exe`） |
| `SHA256SUMS.txt` | 各发布文件的 SHA-256 校验值 |

校验下载文件完整性（PowerShell）：

```powershell
Get-FileHash .\MacDrawer-1.1.4-win-x64-Setup.exe -Algorithm SHA256
```

## 使用说明

1. **唤出抽屉**：点击任务栏固定入口或系统托盘图标即可弹出／收起抽屉；也可打开「设置」→「任务栏入口」一键固定到任务栏。
2. **设置快捷键**：首次安装**默认未预设全局快捷键**。打开「设置」→「快捷键」，点击按钮即可录制：
   - **弹出／收起抽屉**：推荐录制 `Alt + Space`（或其他你顺手的组合键）。
   - **固定／取消固定抽屉**：可按需单独录制一个不冲突的快捷键。
   - 按下组合键录制、松开保存、`Esc` 取消。
3. **开机静默自启**：安装时可勾选「登录 Windows 时自动启动 MacDrawer」，也可随时在「设置」→「常规」→「开机自启动」中开关。自启模式会以 `--background` 参数静默驻留托盘，不会主动展开窗口。
4. **打开设置**：双击桌面上的 `MacDrawer` 快捷方式（含 `--settings` 参数），或右键系统托盘图标选择「设置」。

## 常见注意事项

- **Windows SmartScreen 安全提示**：当前安装包未做商业代码签名，首次下载运行可能出现「Windows 已保护你的电脑」提示。如确认下载自本仓库官方 Releases 且 SHA-256 校验一致，点击「更多信息」→「仍要运行」即可。
- **用户配置与数据位置**：所有个人布局与设置均仅保存在本地 `%LocalAppData%\MacDrawer\config.json`，不会上传任何数据。
- **升级与卸载**：安装包默认安装在 `%LocalAppData%\Programs\MacDrawer\versions\<version>\`，覆盖升级或卸载时会先关闭旧进程并保留本地配置。
- **在线更新说明**：当前公开构建未内置签名在线更新源，后续新版本请在 [Releases](https://github.com/bieshuowola/MacDrawer/releases) 页面手动下载更新。

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（打包安装包还需 [Inno Setup 6](https://jrsoftware.org/isinfo.php)）：

```powershell
# 编译 Release 版本
.\Build.ps1

# 打包安装程序、便携 ZIP 与 SHA256SUMS.txt（输出至 release\product-<version>\）
.\packaging\Build-Product.ps1
```

## 致谢

- Genie 漏斗渲染效果移植参考了开源项目 [Lucent](https://github.com/Ayoub-Yone/Lucent)。
- 安装程序简体中文语言文件来自 [Inno-Setup-Chinese-Simplified-Translation](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)。

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
