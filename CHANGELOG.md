# 更新日志 / Changelog

所有值得注意的版本变化都记在这里。版本号遵循语义化版本，唯一来源为 `wpf/LaunchDeck.App/LaunchDeck.App.csproj` 的 `<Version>`；每个版本都有对应的 git tag 与 [Release 页面](https://github.com/waynewu56-spec/yisun/releases)。

> All notable changes are listed here. The version number has a single source of truth — `<Version>` in `wpf/LaunchDeck.App/LaunchDeck.App.csproj` — and every release has a matching git tag and [Release page](https://github.com/waynewu56-spec/yisun/releases).

---

## v3.0.2 — 社区贡献：整理模式多选与拖拽体验修复（2026-12-11）

> 本版合并社区贡献者 **@lino6688** 的 PR#1（`fix/merge-folder-in-wiggle`，7 个 commit），把整理模式的四项交互改进带进 v3.0.1 主线。贡献者的 commit 与署名完整保留在历史里。

### 社区贡献（@lino6688）/ Community contribution

- **整理模式多选整组移动**：整理态下 `Ctrl+单击` 选多个、`Ctrl+A` 全选当前页，选中项显示蓝色描边；拖任一选中项整组移动，相对顺序不变。
  *Multi-select in arrange mode (Ctrl+click / Ctrl+A); drag any selected item to move the whole group.*
- **整理态长按合并文件夹**：整理模式下把 A 拖到 B 中心停顿约 0.6s 也能合并成文件夹（原来整理态会跳过合并）。
  *Long-press to merge into a folder now works in arrange mode too.*
- **从文件夹拖出成员**：打开文件夹后可直接把成员拖回主网格，拖拽过程不再因进入整理态而关闭文件夹。
  *Drag members straight out of an open folder back to the main grid.*
- **拖入文件夹命中修复**：把应用拖到任意页的已有文件夹上一律「放入」，不再误插到文件夹左边；覆盖跨页、边缘翻页与指针漂移到侧边带的场景。
  *Dropping onto an existing folder always merges into it — no more insert-beside, across pages or edge flips.*

### 工程与验收 / Engineering

- Release 构建 `-warnaserror` 零警告；单元测试 **86/86** 通过（原 82 + 新增 4 条 `MultiSelectLayoutTests`）；多屏/自定义项/语言/布局自检全绿。
- 中英双语字典同步补齐至 **268 条**（新增 4 条多选/拖拽提示 + 快捷键说明补多选）。
- 合并保留 v3.0.1 全部既有修复（多屏唤起、添加图标、失效角标、整理态文件夹成员抖动、Esc 焦点恢复等）。

### 升级说明 / Upgrading

- 从 v3.0.1 直接升级，布局、文件夹、隐藏清单、自定义图标与配置全部保留。
- 下载见 [Releases](https://github.com/waynewu56-spec/yisun/releases/latest)：`Yisun-Setup-v3.0.2.exe` / `Yisun-Portable-v3.0.2.zip`。

---

## v3.0.1 — v3.0 正式首发（2026-12-07）

> **这是 v3.0 对外第一次正式发布。** v3.0.0 只作内部版本，外部用户此前下载到的仍是 v2.9.1；本版把「多屏唤起」「自由添加图标」两套新能力，连同首发前的一轮修复与体验打磨一次性交付，从 v2.9.1 一步升级到 v3.0.1。

### 新增能力 / New in v3.0

- **多屏唤起**：接了副屏也能正常用。默认在鼠标所在的屏幕唤起，也可以固定到某一块屏；不同缩放比例混用（如 100% + 200%）时窗口定位不再跑偏；屏幕编号跨会话稳定，目标屏断开连接会自动回落到主屏并提示一次。设置页「通用 → 唤起屏幕」随时可改（仅一块屏时该选项置灰）。
  *Multi-monitor wake: launch on the screen under the cursor (default) or pin to a specific monitor; correct positioning under mixed DPI; stable monitor numbering; automatic fallback to the primary monitor when the target is disconnected.*
- **自由添加图标**：在网格空白处右键 →「添加图标」，用系统原生对话框选择 `.lnk` / `.exe` / `.url` 添加应用，或直接选中一个文件夹把它加进网格；自动查重（重复项会提示它在第几页并可一键定位），目标失效时灰化 + 标红点 + 右键「重新定位」，不会自动删掉你的数据。**只解析路径，绝不执行所选文件。**
  *Add any shortcut or folder from a native dialog; duplicate detection, graceful greying + re-link for missing targets, path-only parsing (never executes the target).*
- **单击空白处隐藏**：默认开启，可在设置页「行为」里关闭；拖拽、文件夹展开、右键菜单、搜索态与整理态首次按键只退出当前状态等场景都有防误触判断。
  *Click empty space to dismiss (on by default, toggle in Settings → Behavior), with guards against accidental dismissals.*
- **首次多屏引导卡**：第一次检测到多块屏幕时弹一次卡片式选屏，点屏幕卡片即固定到该屏，也可选「跟随鼠标」；**之后不再自动弹出**，随时可在设置里改。
  *A one-time card-style picker on first multi-monitor detection — never shown again automatically.*
- **整理态文件夹成员可整理**：整理模式下进入文件夹，成员图块同样抖动、带删除角标、可拖换位；文件夹本身不会被误删。
  *Folder members are fully editable in jiggle mode; the folder tile itself stays protected.*

### 修复与打磨 / Fixes & polish

- 修复所有图标异常出现红色失效角标的问题（失效状态未正确转发到图块）。
- 修复混合 DPI 双屏下窗口跑回主屏、以及引导卡点「固定到屏幕 2」却不换屏的问题。
- 修复「选中文件夹却把它的父目录加进来」的问题（现按当前选中项判定），以及右键菜单打开时点空白会误关整个启动台。
- 「添加图标」对话框精简为单个「添加到启动台」按钮 + 智能识别；重复目标改为应用内确认卡片，不再改写系统对话框标题。
- 修复「重新选择」不回到上次目录、关闭原生对话框后按 `Esc` 偶发不隐藏等边界。
- 修复原生文件对话框 COM 接口声明错位导致的按钮不可用；中英双语字典同步补齐至 264 条。

### 工程与验收 / Engineering

- 单元测试 **82/82** 通过（新增多屏目标屏解析、自定义启动项路径规范化/查重/原子写等 27 条契约用例），Release 构建 `-warnaserror` 零警告，多组自检（多屏 / 自定义项 / 语言 / 动效 / 内存 / 布局）全绿。
- 版本号只写一处，CI 回读产物做一致性校验；推送 `v*` tag 自动构建、打包并创建 Release。

### 升级说明 / Upgrading

- 从 v2.9.1 及更早版本升级，布局、文件夹、隐藏清单、自定义图标全部自动保留，配置迁移幂等。
- 首次运行需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（安装版缺失时会弹窗引导）。
- 下载见 [Releases](https://github.com/waynewu56-spec/yisun/releases/latest)：`Yisun-Setup-v3.0.1.exe`（安装版）/ `Yisun-Portable-v3.0.1.zip`（绿色版）。项目未购买代码签名证书，首次运行若出现 SmartScreen 提示，点「更多信息 → 仍要运行」；介意可用 Release 页的 SHA256 校验，或从源码自行编译。
- 已知事项：极少数边界（如一次框选多个文件夹、系统开启「减少动态效果」时的整理态动画）仍建议按实际使用反馈持续优化；反馈请走 [Issues](https://github.com/waynewu56-spec/yisun/issues)。

---

## 更早版本 / Earlier releases

| 版本 | 主题 |
|---|---|
| **v2.9.1** | 开源工程规范版：补齐 CONTRIBUTING / SECURITY / CODE_OF_CONDUCT、CI 自动构建打包与版本一致性校验、DESIGN.md 设计规范、契约测试项目（无功能变化） |
| **v2.9.0 / v2.8.0** | 中英双语界面（217 条字典、即时生效）；唤起动效打磨（轻微弹性 + 图标错峰浮现，遵循系统「减少动态效果」） |
| **v2.7.1 / v2.7.0** | 后台省内存一期（收起后停定时器、释放离屏缓存、交还工作集，300+ MB → 约 20 MB）；模糊强度三档精简为两档 |
| **v2.6.2** | 布局实况条、行列动态上限、背景三档、应用来源开关、行距统一 |
| **v2.5.1** | 「关于」页手动检查更新打通线上 GitHub Releases |
| **v2.4.0** | 产品改名「一瞬 Yisun」，老版本 LaunchDeck 数据自动迁移 |
