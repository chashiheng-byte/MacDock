# MacDock

[English](README.md) | **简体中文**

专为 Windows 11 打造的 macOS 风格桌面壳层，使用 C#（WinForms）编写，直接通过 Windows 自带编译器构建，无需安装任何 SDK。

原作者 [@gadgetcue](https://github.com/gadgetcue) · [YouTube](https://www.youtube.com/@gadgetcue) · [Instagram](https://www.instagram.com/gadgetcue) · Telegram

查看 [更新日志 (CHANGELOG.md)](CHANGELOG.md) 了解 v3.4 详细变更。

![MacDock 桌面：顶部菜单栏、灵动岛、桌面小组件与程序坞](docs/v3.4/mockups/desktop.jpg)

![程序坞图标缩放动效](docs/v3.4/mockups/clip-magnify.gif)

所有截图与动图均为 Windows 11 实机运行实拍。

## 最新优化与核心特性
- **完整简体中文支持**：全新安装默认使用简体中文，可在「设置 > 通用 > 语言」中随时在简体中文与英文之间切换；覆盖设置页、程序坞、顶部菜单栏、灵动岛、通知提示框、小组件与内置应用。
- **后台应用（系统托盘）静默刷新与右键菜单**：
  - 在 Windows 11 上直接静默读取系统托盘配置，刷新「后台应用」时不再短暂弹出或闪烁 Windows 原生隐藏托盘面板；
  - 已固定到顶部状态栏的后台应用随启动/退出自动同步显示与隐藏，无需手动点击三角箭头；
  - 在「后台应用」面板或顶部状态栏右击图标时，直接在当前鼠标位置弹出 macOS 毛玻璃右键菜单（鼠标不会乱跑到底部），支持**打开**、**固定/取消固定到菜单栏**、**退出**、**强制退出**以及**原生托盘菜单**。
- **macOS 风格右上角通知横幅与微信等 IM 消息提醒**：
  - 默认同时开启右上角毛玻璃通知提示框与灵动岛提示（可在「设置 > 灵动岛 > 通知」自由调整）；
  - 除 Windows 原生通知外，额外通过标准 Win32 Shell Hook 与轻量弹窗检测支持微信（Weixin / WeChat）、QQ、企业微信、钉钉、飞书、Telegram、Discord、Slack 等桌面应用，收到新消息自动在右上角弹出通知横幅，点击直接拉起对应窗口。
- **统一液态毛玻璃「开始 / 启动台」面板**：应用面板与底部程序坞采用一致的实时通透毛玻璃材质、柔和顶光与液态玻璃边缘。
- **更稳定的神奇效果（Genie）与防关闭卡顿**：优化 Electron / 自定义标题栏应用（如 Antigravity）与后台最小化窗口的最小化/展开动效，并加固最小化悬停替身与后台截图策略，防止点击窗口右上角 `×` 关闭时发生遮挡或卡顿。

## v3.4 主要更新
- **灵动岛计时器**：滑动标尺快速定时、实时运行视图与胶囊迷你表盘，与桌面小组件共用计时器与秒表。
- **桌面小组件与灵动岛悬停/按压微动效**。
- **启动台增强**：支持「所有应用」与「已隐藏」分类，可隐藏单个应用。
- **正在播放**：支持指定默认音乐应用，未播放时点击播放自动打开。
- **待机显示（StandBy）与屏保**：新增墙纸风格及桌面到锁屏过渡动效。
- **墙纸系统**：支持分时段动态套装、航拍视频、自定义下载目录与可选内存节省模式。
- **局域网文件共享（File Share）**：传输提速，支持列表/网格/叠放视图及自定义保存目录。

![桌面小组件悬停与按压动效](docs/v3.4/mockups/clip-press.gif)

## 功能一览

### 程序坞（Dock）
图标平滑放大、运行指示点、拖拽排序、拖放文件到应用打开、文件夹扇形/网格/列表展开、最小化窗口缩略图、位置锁定与完整可用的废纸篓。

![程序坞放大效果](docs/v3.4/mockups/dock-magnify.jpg)

### 神奇效果（Genie）最小化与最大化
窗口如 macOS 一般被吸入程序坞图标，再次点击时丝滑展开还原。

![神奇效果最小化与恢复](docs/v3.4/mockups/clip-genie.gif)

![最大化缩放动效](docs/v3.4/mockups/clip-maximize.gif)

### 调度中心、窗口预览与台前调度
调度中心（Mission Control）平铺全部打开窗口；悬停或点击程序坞图标可预览窗口；台前调度（Stage Manager）将当前应用居中并将近期应用收纳在左侧。

![调度中心动效](docs/v3.4/mockups/clip-mission.gif)

![调度中心界面](docs/v3.4/mockups/mission-control.jpg)

<img src="docs/v3.4/mockups/settings-windows-stage.jpg" width="49%" alt="台前调度设置"> <img src="docs/v3.4/mockups/settings-windows-previews.jpg" width="49%" alt="窗口预览设置">

### 启动台（开始面板）与聚焦搜索（Spotlight）
支持应用分类、文件夹分组、重命名、隐藏与卸载，提供**应用程序面板**（默认，与程序坞统一液态毛玻璃风格）、**经典**与**全屏**三种样式；默认按 `Win+Space` 唤出聚焦搜索。

![启动台应用程序面板](docs/v3.4/mockups/launchpad.jpg)

![启动台开合动效](docs/v3.4/mockups/clip-launchpad.gif)

<img src="docs/v3.4/mockups/settings-launchpad.jpg" width="49%" alt="启动台设置">

### 灵动岛（Dynamic Island）
位于屏幕顶部的胶囊交互区，集媒体播放、通知提醒、充电/电量状态、计时器、剪贴板历史、文件暂存架与智能叠放卡片于一体。

![灵动岛展开正在播放与歌词](docs/v3.4/mockups/clip-island.gif)

![灵动岛音乐与日历卡片](docs/v3.4/mockups/island.jpg)

![灵动岛剪贴板标签页](docs/v3.4/mockups/island-clipboard.jpg)

#### 正在播放与本地语音助手
支持专辑封面、进度拖拽、收藏、音量与音频输出设备切换、可选 LRCLIB 歌词；内置本地语音/文字助手（仅在用户主动请求时下载端侧模型）。

![灵动岛正在播放](docs/v3.4/mockups/island-nowplaying.jpg)

![灵动岛助手](docs/v3.4/mockups/island-siri.jpg)

### 通知横幅与手机通知
Windows 应用通知以及微信、QQ、企业微信、钉钉、飞书等后台消息均以 macOS 风格毛玻璃横幅显示在屏幕右上角，支持悬停停留、右滑关闭与点击直达窗口；同时支持通过蓝牙/KDE Connect 接收 iPhone 与 Android 手机通知。

![右上角通知横幅](docs/v3.4/mockups/notification-banner.jpg)

<img src="docs/v3.4/mockups/settings-phone.jpg" width="49%" alt="手机通知设置">

### 控制中心与顶部菜单栏
控制中心涵盖 Wi-Fi、蓝牙、文件共享、专注模式、夜间模式、投屏、录屏、媒体、亮度与音量，并支持自定义卡片排版；顶部菜单栏提供当前应用菜单、系统读数、后台应用面板、天气、世界时钟、日历、声音、电池、Wi-Fi 与蓝牙面板。

![控制中心](docs/v3.4/mockups/control-center.jpg)

![自定义控制中心](docs/v3.4/mockups/control-center-edit.jpg)

<img src="docs/v3.4/mockups/menu-weather.jpg" width="32%" alt="天气"> <img src="docs/v3.4/mockups/menu-worldclock.jpg" width="32%" alt="世界时钟"> <img src="docs/v3.4/mockups/menu-calendar.jpg" width="32%" alt="日历">

<img src="docs/v3.4/mockups/menu-sound.jpg" width="32%" alt="声音"> <img src="docs/v3.4/mockups/menu-wifi.jpg" width="32%" alt="Wi-Fi"> <img src="docs/v3.4/mockups/menu-bluetooth.jpg" width="32%" alt="蓝牙">

### 桌面小组件与内置应用
内置 40+ 款三种尺寸的桌面小组件（支持拖拽吸附与叠放），并集成活动监视器、快速查看（Quick Look）、备忘录、计算器、提醒事项、日历、电脑管家、截图与录屏、本地听写、表情/GIF 选择器、墙纸与待机屏保、LocalSend 局域网互传及图片/PDF 压缩转换工具。

![编辑小组件画廊](docs/v3.4/mockups/widget-gallery.jpg)

![活动监视器](docs/v3.4/mockups/app-activity-monitor.jpg)

<img src="docs/v3.4/mockups/app-notes.jpg" width="49%" alt="备忘录"> <img src="docs/v3.4/mockups/app-reminders.jpg" width="49%" alt="提醒事项">

![截图工具](docs/v3.4/mockups/clip-screenshot.gif)

![待机显示](docs/v3.4/mockups/standby-music-calendar.jpg)

## 安装与使用指南

**系统要求**：Windows 11（Windows 10 大部分功能可用），x64，系统自带 .NET Framework 4.x，无需管理员权限与额外 SDK。

> **注意**：仅支持单实例安装。重新安装或覆盖安装会自动替换 `%LOCALAPPDATA%\MacDock` 中的版本，请直接从资源管理器双击安装包运行。

### 单文件安装包安装
1. 从 [Releases 页面](https://github.com/chashiheng-byte/MacDock/releases/latest) 下载 `MacDock-Setup.exe`（或从源码自行构建）。
2. 双击运行并点击确认；若 SmartScreen 提示未签名，点击「更多信息 > 仍要运行」。
3. 安装程序会自动停止旧实例、部署到 `%LOCALAPPDATA%\MacDock`、创建开始菜单快捷方式与「设置 > 应用 > 已安装的应用」条目，并询问是否开机自启。
4. 静默安装参数：`MacDock-Setup.exe /S`。

### 启动、退出与恢复任务栏
- **启动 / 重启**：从开始菜单打开 *MacDock*，或直接运行 `%LOCALAPPDATA%\MacDock\bin\MacDock.exe`。
- **正常退出**：从顶部菜单栏 MacDock 菜单点击退出，会自动恢复 Windows 原生任务栏。
- **异常退出后任务栏未恢复**：运行 `MacDock.exe /restore` 或仓库根目录下的 `mac-dock\restore-taskbar.bat`。

### 卸载
- 在「Windows 设置 > 应用 > 已安装的应用 > MacDock」中点击卸载，或运行 `%LOCALAPPDATA%\MacDock\Setup.exe /uninstall`（加 `/S` 静默卸载）。
- 卸载会自动恢复任务栏并清理程序与自启项；你的个人固定项与设置保存在 `%APPDATA%\MacDock`，可按需保留或手动删除。

## 从源码构建

仅需 Windows 10/11 环境：

```powershell
# 构建完整安装包（生成 release\MacDock-Setup.exe，不中断当前运行中的 MacDock）
.\installer\build-all.ps1

# 或直接编译并部署到 %LOCALAPPDATA%\MacDock
cd mac-dock
.\build.bat
```

## 关于 Windows Defender 误报说明
由于自编译可执行文件未购买商业代码签名证书，且桌面壳层需要调用低级键盘/手势钩子、DWM 窗口缩略图与任务栏隐藏等系统 API，部分杀软启发式引擎可能出现误报。项目全部源码公开、无任何遥测与账号收集，你可以自行审查代码并本地编译；若被隔离，可在「Windows 安全中心 > 病毒和威胁防护 > 保护历史记录」中还原，并将 `%LOCALAPPDATA%\MacDock` 添加到排除项。

## 配置说明
个人配置文件位于 `%APPDATA%\MacDock\dock.txt`（仓库默认模板在 `mac-dock/dock.txt`）：
- `#` 开头为注释行；`名称 | 目标路径` 自定义图标名称；`---` 分隔右侧区域；
- `@hide-taskbar on|off` 控制是否隐藏 Windows 原生任务栏；
- `@notif-style both|banner|island` 控制通知显示方式（默认 `both`，同时在右上角横幅与灵动岛显示）；
- 可选填写 `@macosicons-key = YOUR_KEY` 启用 macosicons.com 图标检索。

## 参与贡献与分支管理
欢迎提交 Issue 与 Pull Request 一起完善 MacDock！本仓库采用 `main`（稳定发布）+ `develop`（日常集成）的标准分支规范，详情请阅读 [贡献与分支管理指南（CONTRIBUTING.zh-CN.md）](CONTRIBUTING.zh-CN.md)。

## 隐私与致谢
MacDock 不包含账号体系、统计分析或遥测代码；网络请求仅发生在局域网共享及你主动开启的在线功能（天气、歌词、汇率、在线小组件、图标/墙纸下载、更新检查等）。

字体使用 Inter（SIL Open Font License）；图标版权归各自作者所有。原作者 **[@gadgetcue](https://github.com/gadgetcue)**。
