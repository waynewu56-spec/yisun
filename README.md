<div align="center">

<img src="docs/screenshots/icon-256.png" width="128" alt="一瞬 Yisun">

# 一瞬 Yisun — Windows 全屏应用启动器（macOS Launchpad for Windows）

[![Release](https://img.shields.io/github/v/release/waynewu56-spec/yisun?label=version&style=flat-square)](https://github.com/waynewu56-spec/yisun/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue?style=flat-square)](#下载)
[![.NET 8](https://img.shields.io/badge/.NET-8-512BD4?style=flat-square)](#构建)
[![build](https://github.com/waynewu56-spec/yisun/actions/workflows/build.yml/badge.svg)](https://github.com/waynewu56-spec/yisun/actions/workflows/build.yml)
[![tests](https://img.shields.io/badge/tests-82%20passed-4C8DFF.svg)](tests/LaunchDeck.Tests)

**一瞬之间，应用已开 —— 按一下热键，所有应用都在眼前。**

简体中文 | [English](README.en.md)

A free and open-source **full-screen app launcher for Windows**, inspired by **macOS Launchpad**: hotkey to open a beautiful app grid, pinyin search, drag-and-drop folders, and a live blurred desktop backdrop.<br/>
Windows 全屏网格启动器 / 应用管理器：热键唤起、拼音搜索、拖拽建文件夹、毛玻璃背景。替代开始菜单找应用，像 iPhone 主屏幕一样整理你的电脑。

[下载 / Download](#下载) · [功能 / Features](#功能) · [更新日志 / Changelog](CHANGELOG.md) · [干净承诺 / Trust](#干净承诺) · [构建 / Build](#构建) · [使用说明](#使用说明) · [常见问题 / FAQ](#常见问题--faq)

</div>

> 前身为 **LaunchDeck**（v2.3.x 及以前）；v2.4.0 起改名为「一瞬 Yisun」，老版本数据首次启动自动迁移，布局不丢。

## 这是什么？/ What is it?

如果你在找 **Windows 版 Launchpad**、**替代开始菜单的应用启动器**、**全屏应用网格**或**桌面图标整理工具**——就是它。

- **解决什么问题**：应用一多，开始菜单翻页难找、桌面快捷方式越堆越乱。
- **怎么用**：按热键 → 全屏图标墙铺开 → 输入拼音首字母秒搜 → 点一下打开，Esc 收起。
- **适合谁**：效率党、Mac 转 Windows 用户、桌面美化爱好者、老电脑用户。
- **凭什么选它**：免费开源（MIT）、约 6 MB、收起后台只占十几 MB 内存、不联网无遥测、中文原生、Win10/11 通用。

![主界面](docs/screenshots/main-grid.png)

| 文件夹展开（真毛玻璃 + 主网格淡出） | 双行成员留白 |
|---|---|
| ![](docs/screenshots/folder-open.png) | ![](docs/screenshots/folder-2rows.png) |

设置窗口（卡片行 + Toggle 开关，深色标题栏）：

| 通用 | 外观 |
|---|---|
| ![](docs/screenshots/settings-general.png) | ![](docs/screenshots/v270-appearance.png) |
| **行为** | **赞助** |
| ![](docs/screenshots/settings-behavior.png) | ![](docs/screenshots/settings-sponsor.png) |
| **关于** | **隐藏列表一键恢复** |
| ![](docs/screenshots/settings-about.png) | ![](docs/screenshots/v260-restore-one.png) |

自动适配开 / 关，同值同排布（v2.6.2）：

| 自动适配 | 手动钉行列 |
|---|---|
| ![](docs/screenshots/v262-auto.png) | ![](docs/screenshots/v262-manual.png) |

## 功能

- **热键唤起**：一键铺满全屏，Esc 或点空白收起，不打断当前工作
- **多页网格**：按列数自适应排布，滚轮 / 边缘翻页，末尾空页自动回收；行列滑杆按屏幕自动设上限，设置页实况条显示当前屏幕实际生效的行列与图标尺寸，说了就能做到
- **拖拽整理**：拖到格位松手排序、拖到图块上合并成文件夹、拖到屏幕边缘翻页
- **文件夹**：拖拽合并有「充能」进度反馈；展开后是真毛玻璃卡片（透出背后壁纸），主网格整体淡出
- **搜索**：拼音首字母 / 全拼 / 英文名，输入即筛
- **背景**：桌面快照自模糊（锁屏 / 显示器休眠抓屏全黑时自动退回壁纸模糊），模糊强度两档（默认 / 增强），支持动态壁纸（Lively）
- **设置**：卡片式深色界面、改一项立即生效并落盘；应用来源四个开关自由组合、隐藏列表行内一键恢复；关于页可手动检查更新（只在点击时访问 GitHub），赞助页静置收款码、不弹窗
- **省内存**：收起后台后自动「歇下来」——停掉后台空转的统计定时器、释放离屏页位图缓存、静置片刻后把工作集交还系统。任务管理器「内存」列从 300+ MB 降到约 20 MB，静置多久都不涨；唤起速度不受影响（实测劣化 ≤ +15ms，不可感知）
- **中英双语界面**（v2.9.0）：设置页一键切换简体中文 / English，当场生效不用重启
- **多屏唤起**（v3.0）：默认在鼠标所在屏唤起，也可固定到指定屏；不同缩放（如 100% + 200%）混用不跑偏，屏幕编号跨会话稳定，目标屏断连自动回落主屏。设置页「通用 → 唤起屏幕」随时可改（单屏时置灰）
- **自由添加图标**（v3.0）：网格空白处右键 →「添加图标」，用系统原生对话框选 `.lnk` / `.exe` / `.url` 加应用，或直接加一个文件夹；自动查重、失效目标灰化标红点并支持「重新定位」，**只解析路径、绝不执行**
- **单击空白隐藏**（v3.0）：默认开启，设置页「行为」可关；拖拽、文件夹展开、右键菜单、搜索/整理态首次只退态等场景均有防误触
- **首次多屏引导卡**（v3.0）：第一次检测到多块屏幕时弹一次卡片式选屏，之后不再自动打扰，随时可在设置里改

## 干净承诺

一瞬是**抓屏类**应用 —— 唤起时要截一张桌面来做毛玻璃背景，所以「它拿我的屏幕干什么」必须先说清楚。
下面每一条都对照代码逐条核实过，与 [SECURITY.md](SECURITY.md) §四 的口径完全一致（两处同步维护，改一处必须改另一处）。

| 承诺 | 实现事实 |
|---|---|
| **不安装系统服务、不装驱动** | 只有一个用户态进程 + 托盘图标，没有服务、没有计划任务、没有驱动 |
| **不需要管理员权限** | `app.manifest` 声明 `asInvoker`；安装包按用户安装（`PrivilegesRequired=lowest`），全程不弹 UAC |
| **屏幕内容不落盘、不上传** | 截屏得到的位图只用于本地模糊合成，进程退出即释放；发布版没有任何把屏幕写盘的代码路径。唯一的 `--dumpbackdrop` 诊断开关只存在于 Debug 构建，发布版连参数解析都被编译掉 |
| **只有一次联网，且由你触发** | 「关于」页点「检查更新」时才 `GET github.com/.../releases/latest`，不带设备信息、不带使用数据；**无遥测、无广告、无后台轮询** |
| **不修改系统文件、不改系统设置** | 只写 `%APPDATA%\Yisun`（配置 / 布局 / 日志 / 图标缓存）与自己的安装目录 |
| **只碰一个注册表项，且可关** | `HKCU\...\Run\Yisun`（开机自启，设置里关掉即删除该值）；另有一处**只读**壁纸路径 |
| **全局钩子只读坐标** | 热角 / 中键双击用 `WH_MOUSE_LL` 判断「光标是否到角落」「是否双击」，只读坐标与时刻，不记录按键内容、不外发，随进程退出注销 |
| **退出即干净** | 热键与钩子随进程注销；卸载删程序目录与自启项，**保留**你的配置与布局 |

### English · What Yisun does and does not do

- **No service, no driver, no admin rights.** A single user-mode process; installer runs per-user (`lowest` privileges, no UAC prompt).
- **Screen capture stays in memory.** The desktop snapshot is used only to render the blurred backdrop and is released when the process exits. Nothing is written to disk or sent anywhere. (A `--dumpbackdrop` flag can dump the bitmap to `%TEMP%`, but it exists **only in Debug builds** and is compiled out of every release.)
- **One network request, only on demand.** Clicking *Check for updates* performs `GET api.github.com/repos/.../releases/latest` with no payload and no identifiers. No telemetry, no ads, no background polling.
- **Writes only to `%APPDATA%\Yisun`.** One optional registry value (`HKCU\...\Run\Yisun`) for autostart, removable from Settings.
- **Global input hooks read coordinates only** (hot corner / middle double-click); no keystrokes are logged or transmitted.

## 构建

需要 .NET 8 SDK（Windows 10 **2004 / 内部版本 19041** 及以上 / Windows 11）。

```bash
cd wpf/LaunchDeck.App
dotnet build -c Debug     # 编译
dotnet run                # 启动
```

跑测试（纯函数契约，不需要桌面会话；CI 跑的就是这一份）：

```bash
dotnet test tests/LaunchDeck.Tests
```

一键出发布物（绿色 zip + 安装包；安装包需 [Inno Setup 6](https://jrsoftware.org/isdl.php)）：

```powershell
powershell -ExecutionPolicy Bypass -File tools\build-release.ps1
# → dist\Yisun-Portable-v3.0.4.zip
# → dist\Yisun-Setup-v3.0.4.exe
```

> 版本号只在 `wpf/LaunchDeck.App/LaunchDeck.App.csproj` 的 `<Version>` 里写一次，
> exe 属性 / 安装包版本 / 产物文件名 / CI artifact 名全部由它派生（CI 会回读产物校验一致性）。

图标重新生成（改设计才需要）：`python tools/make-icon.py`，输出 `Assets/app.ico`（16/24/32/48/64/128/256 七个尺寸，≤24px 自动切简化版）。

## 使用说明

| 操作 | 效果 |
|---|---|
| 热键（默认见设置页） | 唤起 / 收起全屏网格 |
| 点击空白 / `Esc` | 收起 |
| 拖图块到另一个图块 | 停留约 0.6s 合并成文件夹 |
| 拖到屏幕左右边缘 | 翻页（停留约 0.4s） |
| 拖出卡片 / 解散文件夹 | 成员按原格位回到网格，页边界不动 |
| 右键图块 | 打开 / 隐藏 / 重命名（文件夹）/ 隐藏应用 / 失效目标重新定位 |
| 右键网格空白处 | 「添加图标」→ 系统原生对话框选应用 / 快捷方式 / 文件夹 |
| 设置页 | 热键、翻页方式、背景档位、文件夹网格、隐藏清单、开机自启、界面语言、**唤起屏幕**（多屏）、**单击空白隐藏**、自定义图标管理 |

数据目录：`%APPDATA%\Yisun`（`layout.json` 排列、`folders.json` 文件夹、`hidden.json` 隐藏清单、`config.json` 设置、`custom-apps.json` 自定义图标、`cache\` 图标缓存、`launch.log` 诊断日志）。

## 目录

| 路径 | 说明 |
|---|---|
| `wpf/LaunchDeck.App/` | 主线工程（WPF / .NET 8）。**命名空间仍为 `LaunchDeck`**，只改了程序集名，避免 7000 行 using 大搬迁 |
| `wpf/LaunchDeck.App/Services/AppPaths.cs` | 数据目录唯一来源 + 老版本一次性迁移 |
| `wpf/LaunchDeck.App/MainWindow.xaml.cs` | 主窗口：拖拽落点、悬停意图、合并预览、文件夹 |
| `wpf/LaunchDeck.App/MainWindow.Displays.cs` + `Services/ScreenTarget.cs` | v3.0 多屏定位：屏幕枚举/编号、跟随鼠标或固定屏、混合 DPI 换算、断连回落 |
| `wpf/LaunchDeck.App/MainWindow.AddIcon.cs` + `Services/AddIconDialog.cs` / `CustomApps.cs` | v3.0 添加图标：原生对话框接管、路径解析白名单、查重与原子落盘 |
| `wpf/LaunchDeck.App/MainWindow.Spring.cs` | 让位弹簧、FLIP 补位动效、翻页位移 |
| `wpf/LaunchDeck.App/MainWindow.V204Test.cs` | 自检 `--v204test`（R1~R19） |
| `wpf/LaunchDeck.App/MainWindow.MemTest.cs` | 自检 `--memtest`（内存 6 断言，仅 Debug 构建） |
| `wpf/LaunchDeck.App/App.MigrateTest.cs` | 迁移自检 `--migratetest`（N1/N2/N2b/N3） |
| `installer/` | Inno Setup 脚本 + 简体中文语言包 + 绿色版说明模板 |
| `tools/build-release.ps1` | 一键发版（publish → zip → Setup） |
| `tools/make-icon.py` | 图标生成（squircle + 3×3 糖果块 + 中央闪电） |
| `tests/LaunchDeck.Tests/` | 契约测试（布局几何 / 上限 / 迁移 / 语言解析 / 设计令牌不变量），`dotnet test` 直接跑 |
| `DESIGN.md` | 设计规范：动效时长与曲线、字号阶梯、圆角与同心圆角公式、布局闭式规则、色彩 token |
| `CONTRIBUTING.md` | 环境要求、构建与自检、分支与 PR 规范、PR 检查清单 |
| `SECURITY.md` | 漏洞私密上报通道、Scope 表、抓屏与联网行为的事实说明 |
| `CHANGELOG.md` | 对外版本更新日志（每次发版在此追加） |
| `.github/workflows/build.yml` | CI：构建（警告即错误）→ 测试 → 打包 → 版本一致性校验 → 上传产物 / tag 发 Release |
| `docs/screenshots/` | README 截图 |

> 版本台账、缺陷跟踪等内部过程资料不随开源仓库发布；问题反馈请用 [Issues](https://github.com/waynewu56-spec/yisun/issues) 或邮箱。

## 下载

到 [Releases](https://github.com/waynewu56-spec/yisun/releases/latest) 下载两种格式。**当前最新版本为 v3.0.4**（拖拽三项回归修复：翻页重影、拖出补位动效、贴边心跳自驱连续翻页，基于 v3.0.3；逐版变化见 [更新日志](CHANGELOG.md)）：

| 文件 | 说明 |
|---|---|
| `Yisun-Setup-vX.Y.Z.exe` | 安装版：向导式安装，可选开机自启，支持卸载（保留个人配置） |
| `Yisun-Portable-vX.Y.Z.zip` | 绿色版：解压即用，不写注册表 |

> 首次运行需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（安装版缺失时会弹窗引导）。

**SmartScreen 提示**：本项目暂未购买代码签名证书，首次运行安装包时 Windows 可能弹出「未知发布者」蓝色警告——点「更多信息 → 仍要运行」即可；介意的话可以从源码自行编译（见上方构建命令），或等 Release 附带的 SHA256 校验核对文件完整性。

## 常见问题 / FAQ

<details>
<summary>Windows 弹「未知发布者」警告，是病毒吗？</summary>

不是。项目未购买代码签名证书（年费昂贵），首次运行安装包会弹 SmartScreen；点「更多信息 → 仍要运行」即可。代码全部开源可审查，无联网、无遥测、无广告。介意的话可用 Release 页 SHA256 校验，或从源码自行编译。
</details>

<details>
<summary>需要联网吗？会上传我的应用列表吗？</summary>

不需要。软件默认完全离线；唯一的网络请求是你**手动点击**「检查更新」时访问 GitHub Releases API 取版本号，不上传任何数据。
</details>

<details>
<summary>支持 Windows 7 / 8 / Mac / Linux 吗？</summary>

目前仅支持 Windows 10 1809+ / Windows 11。Mac 自带 Launchpad，Linux 有同类桌面环境，暂不移植。
</details>

<details>
<summary>升级后我的图标排列会丢吗？会偷偷改我的设置吗？</summary>

不会。老版本（LaunchDeck）数据首次启动自动迁移；布局、文件夹、隐藏清单都保留。配置迁移是幂等的——升级多次也只提示一次、不重复改写。
</details>

<details>
<summary>绿色版和安装版选哪个？以后收费吗？</summary>

绿色版解压即用、不写注册表；安装版支持开机自启与干净卸载。两种都免费，MIT 开源协议永久有效。
</details>

## 致谢 / Acknowledgments

感谢社区贡献者 [@lino6688](https://github.com/lino6688) 通过 PR#1 贡献了四项交互改进：整理模式多选整组移动、整理态长按合并文件夹、从文件夹拖出成员、拖入文件夹命中修复（自 v3.0.2 引入）。这些能力为后续的拖拽体验打磨打下了基础，谢谢！

## 许可证

[MIT](LICENSE)
