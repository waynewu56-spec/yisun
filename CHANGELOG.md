# 更新日志 / Changelog

所有值得注意的版本变化都记在这里。版本号遵循语义化版本，唯一来源为 `wpf/LaunchDeck.App/LaunchDeck.App.csproj` 的 `<Version>`；每个版本都有对应的 git tag 与 [Release 页面](https://github.com/waynewu56-spec/yisun/releases)。

> All notable changes are listed here. The version number has a single source of truth — `<Version>` in `wpf/LaunchDeck.App/LaunchDeck.App.csproj` — and every release has a matching git tag and [Release page](https://github.com/waynewu56-spec/yisun/releases).

---

## v3.0.4 — 拖拽三项回归修复（2026-12-11）

> 基于真人第二轮实测 4 张截图（第 3 条经产品裁定维持现状不改），修复 v3.0.3 恢复翻页动画后暴露的三项拖拽回归。已经真人验收通过并发布到 GitHub。

### 修复 / Fixed

- **翻页往返出现两个图标（P0）**：把"拖拽中原位隐藏"从一次性 `Opacity=0` 改为可重放状态 `DragHiddenState`；翻页三槽复用 / 结构刷新 / 抖动重播后统一由 `ApplyDragHiddenVisual()` 重新施加，任意时刻一个条目只有一个可见实例。多选整组保留 0.28 半透明提示。
  *Drag-time source hiding is now a replayable state, so page rebuilds no longer resurrect a second icon.*
- **从文件夹拖出缺少补位动效（P1）**：`DropMemberOutOfFolder` 补齐 `SnapshotPageOrder` + `AnimateReflowFrom`，其余成员弹簧滑入与被拖成员 130ms 快落同批启动（`_skipReflowEntry` 排除避免双动画）；解散分支同样覆盖。遮罩透明不挡网格，动效与卡片收起并行播。
  *Dragging a member out of a folder now animates the remaining icons' reflow, symmetric with dragging in.*
- **贴边停住不翻页（P1）**：把边缘计时从 MouseMove 驱动挪到 40ms 心跳自驱（规则 R11），抽纯逻辑状态机 `EdgeFlipState` 保证双驱动幂等；改为连续翻页（R12，冷却 150ms / 动画期间暂停计时），感应区 48→64 DIP（R13），光带进度严格 = dwell/340ms 与翻页同帧，日志补 `mouse/heartbeat` 触发源。
  *Edge flipping is now driven by a heartbeat, so holding still at the edge flips pages automatically and continuously.*

### 契约测试 / Contract tests

- 新增 `DragHiddenState`（4 条）与 `EdgeFlipState`（5 条）纯逻辑契约测试；单测总数 89 → 98。

---

## v3.0.3 — 拖拽手感回归修复（2026-12-11）

> 基于真人验收 3 张截图与 PR#1 拖拽改动的副作用定位，集中修复三项拖拽语义/手感问题。v3.0.3 为中间版本，其修复已随 v3.0.4 一并发布。

### 修复 / Fixed

- **幽灵图标严格跟手（P1）**：移除中心带 25% 吸附与 0.55/0.14 缩放；幽灵中心恒等于鼠标热点、尺寸恒定 1.0，只用透明度区分状态（中心带 0.85、锁定 120ms 淡出），状态反馈全部交给目标格微放大与文件夹预览。
  *Ghost icon now follows the cursor exactly at constant size; state is conveyed by the target tile only.*
- **拖拽边缘翻页恢复整页滑动（P1）**：`TryEdgeFlip` 两处 `animate:false` 恢复为 `animate:true`，与点击页码/键盘翻页同一套演出；命中改用实时页位移（`GridOriginInPageHost` 走 `TranslatePoint`），不再靠瞬切钉死变换；`RunFlipTest` 新增 F6 命中跟随自检。
  *Edge-flip during drag restores the full-page slide; hit-testing follows the live page offset.*
- **未看见反馈松手误入夹（P0）**：删除 `ResolveFolderDropTarget` 左右邻格扫描与 `IsDropStillOnPeekFolder` ±1 邻格扫描；整格兜底收窄为"图块外接框外扩 ≤12px"，普通图标间落点恒走插入顺延/换位；成功入夹记录来源分支（merge-preview / peek / tile-hit / card）。
  *Removes the neighbor-folder scan that swallowed icons into an adjacent folder before feedback appeared.*

### 工程与验收 / Engineering

- 新增纯逻辑契约 `FolderDropPolicy` + 3 条单测：单测 **89/89** 通过（原 86 + 3）。
- Release 构建 `-warnaserror` 零警告；`langtest` 7/7、`v260` 24/24、`v300` 23/23（含新增 F6 需真人跑）。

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
