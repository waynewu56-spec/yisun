# 一瞬 Yisun v3.0.4 — 拖拽三项回归修复

> 真人实测验收通过后的正式发布。基于 v3.0.3，集中修复恢复整页滑动动画后暴露的三项拖拽回归问题（用户实测 4 张截图，第 3 条「文件夹内长按」经产品裁定维持现状不改）。

## 本版修复 / Fixed in this release

**1. 翻页往返出现两个图标（P0）**
拖动图标翻到下一页再翻回来，原格位会出现「复活」的第二个图标，与鼠标处幽灵并存。现将「拖拽中原位隐藏」从一次性的 `Opacity=0` 改为可重放状态（`DragHiddenState`），在翻页图块复用、结构刷新、抖动重播后统一由 `ApplyDragHiddenVisual()` 重新施加，保证任意时刻一个条目只有一个可见实例。多选整组拖动保留 0.28 半透明提示。
*Page round-trips no longer resurrect a duplicate icon; drag-time hiding is now replayable across page rebuilds.*

**2. 从文件夹拖出成员时其余图标瞬移（P1）**
此前「拖入文件夹」有弹簧补位动画，但「从文件夹拖出」没有，观感不一致。现为 `DropMemberOutOfFolder` 补齐 `SnapshotPageOrder` + `AnimateReflowFrom`，其余图标的弹簧滑入与被拖成员的 130ms 快落同批启动（`_skipReflowEntry` 排除，避免双动画打架）；自动解散分支同样覆盖，遮罩透明不挡网格，补位动效与卡片收起并行播放。
*Dragging a member out of a folder now animates the remaining icons' reflow, symmetric with dragging in.*

**3. 拖到屏幕边缘停住鼠标不翻页（P1）**
此前边缘翻页的计时只靠鼠标移动推进，停住不动时光带卡住、永远不翻。现将计时从 MouseMove 驱动挪到 40ms 心跳自驱（R11），抽出纯逻辑状态机 `EdgeFlipState` 保证双驱动幂等；并改为连续翻页（R12，冷却 150ms、动画期间暂停计时），感应区从 48 放宽到 64 DIP（R13），光带进度严格等于 `dwell / 340ms`、与翻页同帧，日志区分 `mouse` / `heartbeat` 触发源。
*Edge flipping is now heartbeat-driven — holding still at the edge flips pages automatically and continuously.*

## 验证 / Verification

- Release 构建 `-warnaserror`：**0 警告 0 错误**
- 单元测试：**98/98 通过**（本版新增 9 条，含 `DragHiddenState` 4 条、`EdgeFlipState` 5 条纯逻辑契约测试）
- 应用内自检：`langtest` 7/7 · `v260test` 24/24 · `v300test` 23/23
- 版本一致性：exe FileVersion / 安装包 ProductVersion / 产物文件名均为 3.0.4
- CI：`build / test / package` 双次触发均 success

## 下载 / Downloads

| 文件 | 说明 |
|---|---|
| `Yisun-Setup-v3.0.4.exe` | 安装版：向导式安装，可选开机自启，支持卸载（保留个人配置） |
| `Yisun-Portable-v3.0.4.zip` | 绿色版：解压即用，不写注册表 |

首次运行需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)。项目暂未购买代码签名证书，Windows SmartScreen 可能提示「未知发布者」——点「更多信息 → 仍要运行」即可；建议下载后自行用 SHA256 校验文件完整性。

Full changelog: https://github.com/waynewu56-spec/yisun/compare/v3.0.2...v3.0.4
