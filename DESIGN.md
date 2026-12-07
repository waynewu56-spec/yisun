# 一瞬 Yisun · 设计规范（DESIGN）

> **文档与代码不一致时，以代码为准。** 改代码里的设计数值必须同步改本文档（见 CONTRIBUTING.md 的 PR 检查清单）。
> 本文所有数值均取自源码，每个数值后面标注了常量名/文件，便于核对。
> 最后校对：v3.0.1（2026-12-07）· 校对方式：逐项对照 `Services/DesignTokens.cs`、`Services/LayoutSpec.cs`、`Services/LayoutLimits.cs`、`Services/ScreenTarget.cs`、`MainWindow.Motion.cs`、`MainWindow.Displays.cs`、`MainWindow.xaml`、`Styles/SettingsTheme.xaml`

---

## 一、设计基线

一瞬的视觉基调是「**桌面的一块玻璃**」：不造页面、不造边框，只是把桌面模糊一下、把图标按网格摆好。
所以设计规范只回答四件事：**动多快（时长）**、**怎么动（曲线与缩放）**、**多大（字号/圆角/间距）**、**什么时候不动（减动效）**。

| 基线参数 | 值 | 出处 |
|---|---|---|
| 设计基准分辨率 | 1440 × 960（DIP） | 开发机实测基线 |
| DPI 感知 | PerMonitorV2（`app.manifest`） | 125% / 150% / 200% 下按物理像素渲染 |
| 布局密度基准 | 目标列宽 192 DIP = 图标 128 + 两侧各 32 呼吸 | `LayoutSpec.Solve` R-2 |
| 图标密度上限 | 图标 ≤ 列宽 × **56%** | `LayoutSpec.IconFillMax = 0.56` |

---

## 二、动效时长（Motion）

时长分级的依据是 macOS HIG 的三条经验：**直接操作 < 100ms 才像"跟着手"**、**转场 150~250ms 才"顺"而不"慢"**、
**退出必须比进入快**（不然用户会等）。一瞬在这三条上各取了一个数，并把它们收成常量不允许就地写字面量。

### 2.1 时长阶梯

| 用途 | 时长 | 常量 | 依据 |
|---|---|---|---|
| 按压按下 | **70 ms** | `DesignTokens.MotionPress` | 按下必须"立刻"有反馈；超过 100ms 会觉得键没响应。HIG 的 pressed state 是即时的 |
| 即时反馈（悬停缩放回落、让位滑动的短过渡） | **100 ms** | `DesignTokens.MotionFast` | Fluent 的 fast 档（~100ms），用于跟随指针的小动作 |
| 悬停反馈 | **110 ms** | `DesignTokens.MotionHover` | 略长于 fast，让"亮起"有轻微渐入而不是闪一下 |
| 常规过渡（让位滑动、淡入淡出、状态复位） | **160 ms** | `DesignTokens.MotionBase` | Fluent normal 档；HIG 的 150~200ms 区间取下沿，启动台要"利索" |
| 松手/取消回弹 | **160 ms** | `DesignTokens.MotionRelease` | 与常规过渡同档，带轻微过冲（见 2.3） |
| **唤起整窗** | **180 ms** | `DesignTokens.MotionWake` | 全屏转场里偏快的一档：全屏面积大，200ms 以上会有"推出来"的迟滞感；180ms 与 macOS Launchpad 的观感一致 |
| 重点转场（旧调用兼容） | 200 ms | `DesignTokens.MotionEmphasized` | 保留常量，新代码请用分级常量 |
| 文件夹展开 | **240 ms** | `DesignTokens.MotionFolder` | 有空间变换（图块 → 卡片），需要多一点时间让眼睛跟得上；关闭 ≤ 进入 |
| 翻页 | **300 ms** | `DesignTokens.MotionPage` | 页面级位移，行程长（整屏宽），300ms 是"滑过去"而不是"跳过去"的下限 |
| **收起整窗** | **120 ms** | `DesignTokens.MotionHide` | **退出 ≤ 进入**（FR-67）。收起是"我不想看了"，必须比唤起快，否则每次都要等 |
| 减少动态效果时的淡入淡出 | **80 ms** | `MainWindow.ReduceMotionMs` | 降到"几乎瞬时但仍有过渡"，避免硬切造成的闪烁 |

### 2.2 唤起动效（A-10~A-16 / v2.8.0）

| 参数 | 值 | 常量 | 说明 |
|---|---|---|---|
| 起始缩放 | **0.96** | `MainWindow.WakeScaleFrom` | 1 → 0.96 的"缩进感"约 4%，是全屏转场里能感知又不变形的最小量 |
| 峰值缩放 | **1.03** | `MainWindow.WakeScalePeak` | 过冲 3%：运动感知下限约 2%，低于它人眼读不出来（1.012 实测被判"看不出弹"） |
| 缩放上限（红线） | **1.06** | `MainWindow.WakeScaleCeiling` | 超过 1.06 时全屏四边内容会被窗口裁掉 |
| 冲顶时刻 | **110 ms** | `MainWindow.WakePeakAtMs` | 占 180ms 的 61%：前快后慢 = "弹出"，后快前慢 = "充气" |
| 收起终值缩放 | **0.985** | `MainWindow.HideScaleTo` | 只缩 1.5%，配合淡出就够了；收得太狠会像"被吸走" |
| 错峰单项时长 | **96 ms** | `MainWindow.StaggerItemMs` | 单个图块淡入 |
| 错峰行步长 | **12 ms**（上限） | `MainWindow.StaggerRowStepMs` | `step = min(12, (180−96)/(rows−1))`，行数多时自动压缩，**总时长恒 ≤ 180ms** |
| 错峰方式 | 按**行**错峰，行内同时 | `PlayStagger` | 按列错峰会让整屏像多米诺，太吵 |

### 2.3 缓动曲线

| 曲线 | 用在哪 | 实现 |
|---|---|---|
| **ease-out-quart** | 唤起淡入、冲顶关键帧 | `EaseOutQuart()`：`1-(1-t)^4`，起步快、收尾极缓 |
| **ease-in-out（二次）** | 峰值 → 1.0 的回落到位 | `QuadraticEase { EasingMode = EaseInOut }` |
| **BackEase（过冲）** | 文件夹展开 | `OvershootOpen = 0.13`（0.55→1.0 行程，峰值 ≈ 1.0585） |
| **BackEase（轻）** | 合并预览弹出 | `OvershootPop = 0.25`（0.86→1.0 行程，峰值 ≈ 1.035） |
| **ease-out-back（轻过冲）** | 松手回弹 | `OvershootRelease = 0.15` |
| **线性** | 拖拽跟手 | 不套缓动，指针在哪图块在哪 |

**为什么不用 BackEase 做唤起**：BackEase 的过冲与"行程长度"成正比。唤起只有 0.96→1.0 的 0.04 行程，
amplitude 给到 0.04 实际峰值只有 1.005 —— 肉眼完全不可见。所以唤起改用**显式关键帧**把峰值写成常量（1.03），
既保证可感，又让自检能直接断言。**这条经验对新动效同样适用：小行程的过冲不要指望 Ease 参数，写关键帧。**

### 2.4 减动效（Reduced Motion）

系统的「设置 → 辅助功能 → 视觉效果 → 动画效果」关闭时（程序读 `SystemParameters.ClientAreaAnimation`），
**所有动效降级为纯淡入淡出 80ms**，一次唤起内不出现任何缩放与位移：

| 项 | 常规 | 减动效 |
|---|---|---|
| 整窗淡入 | 180ms + 0.96→1.03→1.0 缩放 | 80ms 纯淡入，无缩放 |
| 图标错峰 | 按行错峰，最长 180ms | **完全跳过**（并清掉上一轮的残留透明度） |
| 收起 | 120ms + 1→0.985 | 80ms 纯淡出 |
| 文件夹展开 / 翻页 / 让位 | 240 / 300 / 160ms | 保留时长但去掉过冲与位移放大（位移仍需要，否则看不出结果） |

> 实现位置：`MainWindow.Motion.cs`（`WakeDurationMs/HideDurationMs` 按 `reduceMotion` 取值；
> `PlayStagger` 在减动效时先复位再返回）。自检：`--animetest` 的 T1b / T5。

---

## 三、字号阶梯

| 场景 | 字号 | 出处 |
|---|---|---|
| 应用名（图块下的标签） | `clamp(round(图标 × 0.20), 14, 20)` → 88px 图标 18 / 128px 图标 20（上限） | `LayoutSpec.LabelFontFor` |
| 标签行高占位 | `round(字号 × 1.32) + 13` | `LayoutSpec.LabelAllowanceFor`（1.32 = 雅黑行距，13 = 图标间距 8 + 底部呼吸 5） |
| 文件夹标题 | 17 | `FolderTitleFontSize`（v2.3.1 由 14 上调） |
| 设置页页面标题 | 18 | `Styles/SettingsTheme.xaml` |
| 设置项标题 | 14 | 同上 |
| 设置项说明 | 12 | 同上（`#A6FFFFFF`，对比度 6.9:1） |
| 页脚/脚注 | 12 | 同上（`#8CFFFFFF`，5.4:1） |

**为什么标签字号跟图标走而不是写死**：手动档可以把图标从 88 调到 128，字号写死就会出现"大图标小字"或"小图标撑破格"。
按 20% 比例算并夹在 14~20 之间，是"任何档位都不难看"的区间。

---

## 四、圆角阶梯

| 用途 | 圆角 | 出处 |
|---|---|---|
| 菜单项、小气泡、滑杆填充 | **8** | `DesignTokens.RadiusSmall` |
| 占位图标、菜单面板、设置卡片内控件 | **12** | `DesignTokens.RadiusMedium` |
| 拖拽幽灵、面板 | **16** | `DesignTokens.RadiusLarge` |
| 搜索框（胶囊） | **20**（= 高 40 ÷ 2） | `DesignTokens.RadiusChip` / `LayoutSpec.SearchH` |
| 图块 / 文件夹图标 | **图标边长 × 24%** | `MainWindow.FolderRadius = Math.Round(icon * 0.24)` |
| 文件夹展开卡片 | **24** | `FolderCard.CornerRadius`（`--v204test` 断言） |

### 4.1 同心圆角公式

容器与内层元素的圆角必须"同心"，否则视觉上会出现厚薄不均的黑边。公式：

```
r_inner = max(0, r_outer − padding)
```

即**内层圆角 = 外层圆角 − 两者之间的内边距**（padding 指内层到外层边缘的距离）。
推论：当 `padding ≥ r_outer` 时内层应为直角（0）。

应用示例（当前代码里的实际取值）：

| 场景 | 外层 | padding | 内层应为 |
|---|---|---|---|
| 设置卡片（12/24）内的控件行 | 12 | 0（行紧贴卡片边） | 12 |
| 文件夹卡片 24 内的成员图块 | 24 | 未知（随布局） | 图块按自身 `icon × 24%`，**不参与同心**（图块是"内容物"不是"嵌套容器"） |
| 搜索框胶囊 20 内的按钮 | 20 | 8 | 12 |

> 现状说明：代码里目前**没有**把这条公式封装成公共函数，仅在视觉上手工遵守。后续改版如果出现
> "卡片里再套卡片"，请先把 `r_inner = r_outer − padding` 抽成工具函数再用，别各写各的。

---

## 五、色彩

| 语义 | 值 | 出处 |
|---|---|---|
| 品牌蓝（开关开启、主按钮、链接） | `#4C8DFF` | `SettingsTheme.xaml` → `Brand` |
| 设置窗背景 | `#1B1F27` | `WinBg` |
| 侧边栏背景 | `#161A21` | `SideBg` |
| 卡片底 | `#0DFFFFFF`（≈5% 白） | `CardBg` |
| 卡片描边 / 行分隔线 | `#14FFFFFF` / `#0FFFFFFF` | `CardLine` / `RowLine` |
| 正文 / 说明 / 脚注 | `#F5FFFFFF` / `#A6FFFFFF` / `#8CFFFFFF` | `TxtPrimary/Secondary/Tertiary` |
| 控件底 / 悬停底 | `#14FFFFFF` / `#1FFFFFFF` | `CtrlBg` / `CtrlBgHover` |
| 背景洗色层 | 黑，α = **0.03** | `DesignTokens.ScrimAlpha` |
| 模糊强度档 | **20% / 45%**（两档，无「关闭」） | `ConfigMigration.AlphaStops` |

对比度要求：正文对卡片底 ≥ 4.5:1（实测 13.3:1），说明文字 ≥ 4.5:1（实测 6.9:1），脚注 ≥ 4.5:1（实测 5.4:1）。

---

## 六、布局约束（Layout）

### 6.1 闭式规则

| 规则 | 公式 | 出处 |
|---|---|---|
| R-1 搜索框 | 宽 `clamp(round(W×0.30), 320, 480)`；距顶 `clamp(round(H×0.032), 26, 44)`；高 **40** | `LayoutSpec.Solve` |
| R-2 列数（自动） | `clamp(round(W/192) − 1, 4, 16)` | 同上 |
| R-3 列宽与边距 | `CellW = W / (cols + 1)`，`MarginX = CellW / 2`（左右绝对相等） | `LayoutSpec.ApplyGeometry` |
| R-4 行数（自动） | H<820 → 4；<1100 → 5；<1350 → 6；否则 7 | `LayoutSpec.Solve` |
| R-5 图标档 | 六档 `{128,120,112,104,96,88}`，取"既 ≤ 列宽×56%、又放得下标签"的最大档 | `LayoutSpec.IconSteps` |
| 行距 | `PitchY = bandH / rows`（**铺满**，`Air = 0`）；自动/手动同一公式 | `ApplyGeometry`（v2.6.2 统一） |
| 网格可用区 | 上界 = 搜索框底 + 32；下界 = H − `clamp(round(H×0.02),16,24)` − 28（页码点） − 32（底部呼吸） | `Solve` |

### 6.2 滑杆上限（不能承诺画不出的值）

| 项 | 公式 | 例 |
|---|---|---|
| 列数上限 | `floor(W × 0.56 / 88) − 1` | 1920→11、1366→7、2560→15 |
| 行数上限 | `floor(bandH / (88 + LabelAllowanceFor(88)))`，夹在 3~7 | 1080→7、768→4 |
| 图标上限 | 列宽 × 56% 之内最大档；再加行高约束（图标 + 标签 ≤ PitchY） | 1366×768 四行 → 104 |

出处：`Services/LayoutLimits.cs`。**设置页滑杆的最大值就是这个结果** —— 滑块能停的组合，主网格一定画得出来。

### 6.3 背景材质

| 项 | 值 | 出处 |
|---|---|---|
| 快照缩放 | **1/4**（720×480 级别），GPU 放大 | `BackdropSnapshot.Capture(downscale: 4)` |
| 模糊半径 | σ ≈ 屏宽 **1.8%**，3 遍高斯 | `BackdropSnapshot.Finish` |
| 洗色 | 黑 α 0.03 + 按背景亮度自适应压深色 | `ScrimAlpha` / `ApplyCardGlass` |
| 档位 | 毛玻璃（桌面快照）/ 纯色 | `BackgroundMode` |

### 6.4 多屏定位（v3.0.0）

多屏不是「把主屏参数乘个系数」—— 每块屏有自己的原点与缩放比例，混着算必歪。规则：

| 项 | 规则 | 出处 |
|---|---|---|
| 屏幕编号 | **主屏固定 1 号**，其余按「上→下、左→右」排序；编号跨会话稳定（"固定到屏幕 2"不会明天变成别的屏） | `ScreenTarget.Enumerate` |
| 目标屏 | 默认跟随鼠标（`MonitorFromPoint`）；可固定到 N 号；目标屏断连 → 回落主屏并提示一次 | `ScreenTarget.Resolve` |
| 尺寸来源 | 目标屏的 `rcMonitor`（物理像素）+ `GetDpiForMonitor(MDT_EFFECTIVE_DPI)`，DIP = 像素 / scale | 同上 |
| 定位方式 | **两段式**：① 写 DIP 属性（`Left/Top/Width/Height`）让 WPF 同步 `DpiScale`；② 再用 `SetWindowPos` 以**物理像素**重钉一次 | `MainWindow.Displays.ApplyMonitorGeometry` |
| 吸附校正 | `GetWindowRect` 比对目标矩形，偏 > 1px 才钉；`DpiChanged` / `Show` 后排队一次，`_reassertQueued` 去重 | `SnapToMonitor` / `QueueReassert` |
| 快照 | 按**目标屏**的 `X/Y/Width/Height` 抓，再按虚拟桌面比例裁 | `BackdropSnapshot.Capture(monitor)` |
| 单屏兜底 | 拿不到屏表 → 走 v2.9.1 的 `FitToPrimaryLegacy()`，行为逐行一致 | `MainWindow.Displays.cs` |

> 为什么必须两段式：混合 DPI 下第一次跨屏时 WPF 的 DIP→像素换算仍按旧屏的比例，直接算会差一截；
> 先让它把 `DpiScale` 刷新过来，再用物理像素钉死，才不会出现「差 1~2px 的边框留在屏幕上」。

### 6.5 多屏引导卡（v3.0.1 首发前修正，方向 A 卡片式选屏）

**首次**检测到 2 块及以上屏幕时，在**目标屏正中**弹一张不透明卡片，压半透明遮罩；之后**永不自动弹**（含分辨率变化、插拔屏、单双屏切换、右键打断）：

| 项 | 值 | 出处 |
|---|---|---|
| 遮罩 | `#73000000`（约 45% 黑），铺满目标屏 | `MainWindow.xaml` → `ScreenGuide` |
| 卡片 | 圆角 20、`Padding=30,24,30,20`、`MaxWidth=480`、不透明 | 同上 |
| 屏卡 | **卡片即选项**：点卡片 = 固定到该屏；宽 138、矩形框标「主屏 / 扩展屏」，下方「屏幕 N」+ 分辨率 · 缩放；当前策略对应卡片高亮 | `MainWindow.Displays.MakeScreenCard` / `ScreenCard_Click` |
| 排布 | `WrapPanel` 每行 ≤3 自动换行；`ScrollViewer` 承接 >9 屏（不无限撑高） | `MainWindow.xaml` → `ScreenGuideCards` |
| 按钮 | 底部 `UniformGrid Columns = 1`，**只保留 1 个「跟随鼠标（推荐）」**；「固定到屏幕 N」按钮行已删（改由卡片承担） | `MakeGuideButton` |
| 推荐态 | 实底白胶囊 `GuideButtonPrimaryStyle`，其余幽灵 `GuideButtonStyle` | `MainWindow.xaml` |
| 关闭 | 右上角 × 与 `Esc` 都等于「跟随鼠标」，toast「已按「跟随鼠标」启动」；点卡片 / 按钮 / × / Esc 一律落盘并关闭 | `ApplyScreenGuideChoice` |

> 弹出条件只看 `WakeScreenAskDone`（首次之后永不自动弹），不再看 `WakeScreenAskSig`（保留字段仅作诊断）。
> 所有关闭路径都必须写 `WakeScreenAskDone=true` 并 `ConfigStore.Save`；右键菜单打断时只落盘、不偷改 `WakeScreen`。
> 3 屏以上「副屏」语义混乱，统一改叫「扩展屏」（`Main.Guide.Secondary`）。卡片底部小字写明「关闭 = 跟随鼠标」。

---

## 七、动效自检口径（改数值前先看这里）

| 断言 | 期望 | 自检 |
|---|---|---|
| 唤起时长 | 180ms（减动效 80ms） | `--animetest` T1a/T1b |
| 弹性峰值 | ≤ 1.06 且 > 1.0（当前 1.03） | T2a/T2b |
| 错峰总时长 | 任意行数 ≤ 180ms | T3 |
| 收起时长 | ≤ 120ms 且 ≤ 唤起 | T4 |
| 减动效 | 无缩放、无错峰 | T5 |
| 整窗缓存 | `Root.CacheMode == null`（禁止全屏 BitmapCache） | T6 |
| 退出 ≤ 进入 | `MotionHide ≤ MotionWake` | `dotnet test`：`DesignTokenTests.退出不慢于进入` |
| 过冲不越红线 | 展开峰值 ≤ 1.06 | `dotnet test`：`弹性峰值不超过缩放上限` |

---

## 八、数值抽查（本版校对记录）

| # | 文档值 | 代码 | 一致 |
|---|---|---|---|
| 1 | 唤起 180ms | `DesignTokens.MotionWake = 180` | ✅ |
| 2 | 收起 120ms | `DesignTokens.MotionHide = 120` | ✅ |
| 3 | 弹性峰值 1.03 | `MainWindow.WakeScalePeak = 1.03` | ✅ |
| 4 | 图标密度 56% | `LayoutSpec.IconFillMax = 0.56` | ✅ |
| 5 | 胶囊圆角 20 | `DesignTokens.RadiusChip = 20` | ✅ |
| 6 | 洗色 0.03 | `DesignTokens.ScrimAlpha = 0.03` | ✅ |
| 7 | 模糊强度两档 20/45 | `ConfigMigration.AlphaStops = {20,45}` | ✅ |
| 8 | 错峰行步长 12ms | `MainWindow.StaggerRowStepMs = 12` | ✅ |
| 9 | 主屏固定 1 号 | `ScreenTarget.Enumerate`（主屏优先，其余上→下、左→右） | ✅ |
| 10 | 吸附容差 1px | `MainWindow.Displays.SnapToMonitor`（`> 1px` 才重钉） | ✅ |

> 这 10 条里有 6 条已被自动化测试覆盖（`tests/LaunchDeck.Tests`），其余（峰值、步长、屏号、容差）由 `--animetest` / `--screentest` 覆盖。
