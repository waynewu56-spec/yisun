# -*- coding: utf-8 -*-
"""生成 Resources/Lang.zh.xaml 与 Lang.en.xaml（v2.9.0 多语言）。
两本字典 key 集合完全一致，英文由我方原创撰写，IT 术语按统一对照表：
热键 Hotkey / 热角 Hot corner / 文件夹 Folder / 来源 Source / 网格 Grid /
整理模式 Arrange mode / 隐藏列表 Hidden items / 毛玻璃 Acrylic / 纯色 Solid
"""
import os
from xml.sax.saxutils import escape

import os
ROOT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "wpf", "LaunchDeck.App")

# (key, zh, en)
T = [
    # ================= 品牌 / 导航 =================
    ("Brand.Name", "一瞬", "Yisun"),
    ("Common.Sep", "，", "; "),
    ("Common.ListSep", "、", ", "),
    ("Common.NotRegistered", "（未注册）", "(not registered)"),
    ("Mail.Subject", "一瞬 Yisun 反馈", "Yisun feedback"),
    ("Brand.Line", "一瞬 Yisun · MIT", "Yisun · MIT"),
    ("Set.WindowTitle", "一瞬 设置", "Yisun Settings"),
    ("Nav.General", "通用", "General"),
    ("Nav.Appearance", "外观", "Appearance"),
    ("Nav.Behavior", "行为", "Behavior"),
    ("Nav.Hidden", "隐藏列表", "Hidden items"),
    ("Nav.Help", "帮助与诊断", "Help & diagnostics"),
    ("Nav.Sponsor", "赞助", "Sponsor"),
    ("Nav.About", "关于", "About"),

    # ================= 通用页 =================
    ("Set.General.PageTitle", "通用", "General"),
    ("Set.Hotkey.Title", "唤起热键", "Hotkey"),
    ("Set.Hotkey.Desc", "用于唤起或隐藏网格的组合键。若被其他软件占用，会自动按顺序降级。",
     "The key combination that shows or hides the grid. If another app takes it, Yisun falls back automatically."),
    ("Set.Hotkey.Auto", "自动（冲突时降级）", "Automatic (fallback)"),
    ("Set.Hotkey.Effective", "当前生效", "In use"),
    ("Set.HotCorner.Title", "热角唤起", "Hot corner"),
    ("Set.HotCorner.Desc", "鼠标移到屏幕角落即可唤起网格。",
     "Move the pointer to a screen corner to open the grid."),
    ("Set.HotCorner.Pos", "角落位置", "Corner"),
    ("Set.Corner.TopLeft", "左上", "Top left"),
    ("Set.Corner.TopRight", "右上", "Top right"),
    ("Set.Corner.BottomLeft", "左下", "Bottom left"),
    ("Set.Corner.BottomRight", "右下", "Bottom right"),
    ("Set.Middle.Title", "鼠标中键双击唤起", "Double middle-click"),
    ("Set.Middle.Desc", "在任意位置双击鼠标中键唤起网格。",
     "Double-click the middle mouse button anywhere to open the grid."),
    ("Set.HotCornerToggle.Title", "热角切换显示/隐藏", "Hot corner toggles"),
    ("Set.HotCornerToggle.Desc", "关闭后热角只负责唤起，不会隐藏正在显示的网格（隐藏仍可用 Esc / 热键 / 点击窗口外）。",
     "When off, the hot corner only opens the grid and never hides it. You can still hide with Esc, the hotkey, or a click outside."),
    ("Set.General.Footnote", "全屏游戏 / 全屏视频播放时，热角与中键双击会自动忽略，热键仍然可用。",
     "Hot corner and middle-click are ignored in fullscreen games or videos. The hotkey keeps working."),
    ("Set.Language.Title", "界面语言", "Language"),
    ("Set.Language.Desc", "切换后立即生效，选择会被记住。应用名称跟随各软件自身语言，不在这里翻译。",
     "Takes effect immediately and is remembered. App names keep their own language."),
    ("Set.Language.System", "跟随系统", "Follow system"),
    ("Set.Language.Zh", "简体中文", "简体中文"),
    ("Set.Language.En", "English", "English"),

    # ================= 外观页 =================
    ("Set.Appearance.PageTitle", "外观", "Appearance"),
    ("Set.Auto.Title", "自动适配", "Auto fit"),
    ("Set.Auto.Desc", "开着＝软件按屏幕自己算；关着＝用下面三个滑块。想微调就先关掉它。",
     "On: Yisun sizes the grid for your screen. Off: use the three sliders below."),
    ("Set.Cols", "列数", "Columns"),
    ("Set.Rows", "行数", "Rows"),
    ("Set.IconSize", "图标大小", "Icon size"),
    ("Set.FolderGrid.Title", "文件夹展开列数", "Folder columns"),
    ("Set.FolderGrid.Desc", "文件夹展开视图与主网格同列宽：一屏放得下的成员数与主网格一致，成员更多时卡片内滚动。只有「列数减半」会覆盖成一半列数。",
     "An opened folder uses the same column width as the grid, so the same number of items fit on screen; extra items scroll inside the card. \"Halve columns\" overrides it with half the columns."),
    ("Set.FolderGrid.Follow", "跟随主网格（推荐）", "Same as grid (recommended)"),
    ("Set.FolderGrid.Half", "列数减半（更宽松）", "Half columns (roomier)"),
    ("Set.Background.Title", "背景样式", "Background"),
    ("Set.Background.Acrylic", "毛玻璃（推荐）", "Acrylic (recommended)"),
    ("Set.Background.Solid", "纯色", "Solid color"),
    ("Set.Alpha.Title", "背景模糊强度", "Blur strength"),
    ("Set.Alpha.Desc", "调大背景更糊、图标和文字更清楚。默认适合大多数壁纸；壁纸偏亮、字看不清时改「增强」。",
     "Higher means a blurrier backdrop and clearer icons and text. Default suits most wallpapers; pick Enhanced on bright ones."),
    ("Set.Alpha.Default", "默认", "Default"),
    ("Set.Alpha.Enhanced", "增强", "Enhanced"),

    # ================= 行为页 =================
    ("Set.Behavior.PageTitle", "行为", "Behavior"),
    ("Set.AutoStart.Title", "开机自启", "Start with Windows"),
    ("Set.AutoStart.Desc", "登录后静默驻留托盘，不抢前台窗口。",
     "Stays quietly in the tray after sign-in and never steals focus."),
    ("Set.AutoRefresh.Title", "自动发现新软件", "Discover new apps"),
    ("Set.ClickBlank.Title", "单击空白处隐藏启动台", "Click empty space to hide"),
    ("Set.ClickBlank.Desc", "开着时，点网格空白处即淡出隐藏；拖拽、文件夹视图、菜单打开时不会误触。关掉则只退出搜索。",
     "When on, clicking empty space fades the grid away. Dragging, folder view and open menus are exempt. Turn it off to only clear the search."),
    ("Set.AutoRefresh.Desc", "开着时，新装的程序会自动出现在最后一页；卸载的程序也会自己消失。",
     "When on, newly installed apps appear on the last page and uninstalled ones disappear."),
    ("Set.Source.Title", "应用来源", "App sources"),
    ("Set.Source.StartMenu", "开始菜单", "Start menu"),
    ("Set.Source.Desktop", "桌面快捷方式", "Desktop shortcuts"),
    ("Set.Source.CommonMenu", "公共开始菜单", "All-users Start menu"),
    ("Set.Source.Uwp", "已安装应用", "Installed apps"),
    ("Set.Source.Hint", "关掉某类来源后，从这里进来的图标会消失；新装软件来自「已安装应用」，别轻易关。",
     "Turning a source off removes the icons that came from it. New apps come from \"Installed apps\", so keep it on."),
    ("Set.Source.HintOff", "已关闭：{0}。从这里进来的图标不会出现在网格里；新装软件来自「已安装应用」，别轻易关。",
     "Turned off: {0}. Icons from these sources stay out of the grid. New apps come from \"Installed apps\", so keep it on."),
    ("Set.Source.Reset", "恢复默认", "Reset"),

    # ================= 隐藏列表 =================
    ("Set.Hidden.PageTitle", "隐藏列表", "Hidden items"),
    ("Set.Hidden.Intro", "点每行右侧的 − 即可恢复；也可多选后点底部按钮批量恢复。",
     "Click − on a row to restore it, or select several rows and use the button below."),
    ("Set.Hidden.RestoreOne", "恢复这个条目", "Restore this item"),
    ("Set.Hidden.RestoreSelected", "恢复选中项", "Restore selected"),
    ("Set.Hidden.Count", "共 {0} 条隐藏条目", "{0} hidden item(s)"),

    # ================= 帮助与诊断 =================
    ("Set.Help.PageTitle", "帮助与诊断", "Help & diagnostics"),
    ("Set.Help.Keys", "快捷键", "Keyboard shortcuts"),
    ("Set.Help.KeysBody",
     "Shift+Tab　　唤起 / 隐藏网格（可在「通用」页修改）\n"
     "热角 / 中键双击　唤起网格（「通用」页可开关与换角落）\n"
     "直接键入　　即时搜索（支持中文、拼音首字母、进程名）\n"
     "Enter　　　启动唯一搜索结果；多结果时先选中再回车\n"
     "← → ↑ ↓　移动焦点环　·　Tab / Shift+Tab　顺序切换\n"
     "PgUp / PgDn　翻页\n"
     "Esc　　　　退出搜索 / 文件夹 / 多选 / 整理模式 / 隐藏网格\n"
     "长按图标　　进入整理模式；右键图标 = 打开 / 打开文件位置 / 移除\n"
     "Del　　　　整理模式下隐藏焦点条目\n"
     "Ctrl+单击　整理模式下多选；Ctrl+A 全选当前页；拖任一选中项整组移动\n"
     "拖拽　　　　拖到另一图标上合并为文件夹；拖到屏幕边缘跨页",
     "Shift+Tab — show / hide the grid (change it on the General page)\n"
     "Hot corner / middle double-click — show the grid (toggle and corner on the General page)\n"
     "Just type — instant search (Chinese, pinyin initials, process name)\n"
     "Enter — launch the only result; with several results, select first\n"
     "Arrow keys — move the focus ring · Tab / Shift+Tab to step through\n"
     "PgUp / PgDn — previous / next page\n"
     "Esc — leave search / folder / multi-select / arrange mode / hide the grid\n"
     "Long press — enter arrange mode; right-click = open / show in folder / remove\n"
     "Del — in arrange mode, hide the focused item\n"
     "Ctrl+click — multi-select in arrange mode; Ctrl+A selects the current page; drag any selected item to move the group\n"
     "Drag — drop onto another icon to make a folder; drag to the screen edge to page"),
    ("Set.Help.StatsTitle", "使用统计（本地 90 天，不联网）", "Usage stats (local, 90 days, no network)"),
    ("Set.Help.Diag", "诊断", "Diagnostics"),
    ("Set.Help.DiagHint", "导出包内含脱敏日志与配置（应用路径以哈希代替），可直接发给开发排查；不含任何个人文件。",
     "The export contains redacted logs and settings (app paths are hashed) and nothing personal."),
    ("Set.Help.ExportLog", "导出诊断日志", "Export diagnostics"),
    ("Set.Help.ClearLog", "清理日志", "Clear logs"),
    ("Set.Help.ClearStats", "清空统计", "Clear stats"),
    ("Set.Help.MailTitle", "反馈邮箱", "Contact email"),
    ("Set.Help.MailDesc", "826702018@qq.com　·　点右侧按钮复制，或直接唤起邮件客户端。",
     "826702018@qq.com · copy it or open your mail app with the buttons on the right."),
    ("Set.Help.CopyMail", "复制邮箱", "Copy email"),
    ("Set.Help.WriteMail", "写邮件", "Write email"),
    ("Set.Help.IssuesTitle", "问题反馈（GitHub Issues）", "Feedback (GitHub Issues)"),
    ("Set.Help.IssuesDescPending", "开源仓库上线后可在这里提交问题与建议；在此之前请用上面的邮箱。",
     "Once the repository is public you can file issues here. Until then, please use the email above."),
    ("Set.Help.IssuesDescReady", "在 GitHub 上提交问题与建议，处理进度公开可见。",
     "File issues and suggestions on GitHub; progress is public."),
    ("Set.Help.OpenIssues", "打开 Issues", "Open issues"),

    # ================= 赞助 =================
    ("Set.Sponsor.PageTitle", "赞助", "Sponsor"),
    ("Set.Sponsor.Headline", "♥  喜欢一瞬？", "♥  Enjoying Yisun?"),
    ("Set.Sponsor.Sub", "如果一瞬帮到了你，请作者喝杯咖啡", "If Yisun saves you a few seconds, buy the author a coffee"),
    ("Set.Sponsor.Wechat", "微信", "WeChat"),
    ("Set.Sponsor.Alipay", "支付宝", "Alipay"),
    ("Set.Sponsor.Note", "用微信或支付宝扫一扫即可；一瞬不会因此多弹一次窗、多收一条数据。",
     "Scan with WeChat or Alipay. Yisun shows no extra popup and collects no extra data."),

    # ================= 关于 =================
    ("Set.About.PageTitle", "关于", "About"),
    ("Set.About.Slogan", "一瞬之间，应用已开", "Your apps, in a blink."),
    ("Set.About.Repo", "开源仓库", "Repository"),
    ("Set.About.RepoDescReady", "源码、更新日志与问题追踪都在这里。",
     "Source code, changelog and issue tracker live here."),
    ("Set.About.RepoDescPending", "开源仓库正在准备中，开放后这里会换成可点击的地址。",
     "The repository is being prepared. This will become a clickable link."),
    ("Set.About.OpenRepo", "打开仓库", "Open repository"),
    ("Set.About.OpenIssues", "打开 Issues", "Open issues"),
    ("Set.About.Issues", "问题反馈", "Feedback"),
    ("Set.About.IssuesDescReady", "发现 bug 或有建议，欢迎提交 Issue；也可以直接发邮件。",
     "Found a bug or have an idea? File an issue, or just email us."),
    ("Set.About.IssuesDescPending", "开源仓库上线后可在这里提交问题与建议；在此之前请发邮件到 {0}。",
     "Once the repository is public you can file issues here. Until then, email {0}."),
    ("Set.About.License", "开源协议", "License"),
    ("Set.About.LicenseDesc", "MIT 协议：可自由使用、修改、分发，保留版权声明即可。",
     "MIT: free to use, modify and redistribute as long as the copyright notice stays."),
    ("Set.About.Privacy", "隐私", "Privacy"),
    ("Set.About.PrivacyDesc", "所有数据仅保存在本机，一瞬不联网上传任何信息。检查更新仅在你手动点击时访问 GitHub 获取最新版本号，请求不含任何本地数据或用户标识。",
     "Everything stays on this PC; Yisun uploads nothing. Checking for updates contacts GitHub only when you click it, and the request carries no local data or identifier."),
    ("Set.About.Update", "检查更新", "Check for updates"),
    ("Set.About.UpdateStatus", "当前版本 v{0}。手动检查，不后台轮询，不自动下载安装。",
     "Version {0}. Manual check only: no background polling, no automatic download."),
    ("Set.About.CheckUpdate", "检查更新", "Check for updates"),
    ("Set.About.DataLoc", "数据位置", "Data location"),
    ("Set.About.ConfigPath", "配置文件：{0}", "Settings file: {0}"),
    ("Set.About.LogPath", "诊断日志：{0}", "Diagnostic log: {0}"),
    ("Set.About.SponsorLink", "♥  赞助支持", "♥  Sponsor"),
    ("Set.About.Version", "一瞬 Yisun v{0}　·　.NET {1}　·　{2}", "Yisun v{0} · .NET {1} · {2}"),

    # ================= 设置页：动态文案 =================
    ("Set.Background.NoteSolid", "纯色背景 #141A20，不显示桌面；标题与图标保持浅色。",
     "Solid #141A20 background, desktop hidden; titles and icons stay light."),
    ("Set.Background.NoteWin11", "唤起时抓一张当前桌面、模糊后压一层深色，图标与文字始终清楚；模糊强度在下面单独调。切换后会重建一次窗口。",
     "Yisun captures the current desktop on wake, blurs it and adds a dark layer, so icons and text stay legible. Blur strength is adjusted below. Switching rebuilds the window once."),
    ("Set.Background.NoteWin10", "当前系统（Windows 10）没有系统亚克力，会用模糊桌面代替，观感基本一致。切换后会重建一次窗口。",
     "Windows 10 has no system acrylic, so a blurred desktop is used instead. Switching rebuilds the window once."),
    ("Set.GridLimit", "拖滑杆 160ms 后生效（拖动过程只更新数字）。当前屏幕最多 {0} 列 × {1} 行、图标 {2}px（行数越多，图标上限越低）—— 滑块能停的位置，主网格都画得出来。图标超过列宽 56% 会自动降一档：图标两侧要留出空白，拖拽时「落到图标上」和「落到它旁边」才分得清。",
     "Applies 160ms after you stop dragging (numbers update while dragging). This screen fits up to {0} columns × {1} rows, icons up to {2}px (more rows means a lower icon cap). Anything the slider allows will actually render. Icons above 56% of the column width drop one step automatically, so there is room to tell \"on the icon\" from \"next to it\" while dragging."),
    ("Set.Live.Layout", "当前屏幕实际生效：{0} 列 × {1} 行，图标 {2}px",
     "In effect on this screen: {0} columns × {1} rows, {2}px icons"),
    ("Set.Live.Manual", "（手动）", ", manual"),
    ("Set.Live.Auto", "（自动适配）", ", auto"),
    ("Set.Live.Calculating", "当前屏幕实际生效：正在按屏幕计算…",
     "In effect on this screen: calculating…"),
    ("Set.Live.ColsClamped", "设定 {0} 列，屏幕放不下，已按 {1} 列排",
     "{0} columns requested; the screen fits {1}, so {1} are used"),
    ("Set.Live.RowsClamped", "设定 {0} 行，屏幕放不下，已按 {1} 行排",
     "{0} rows requested; the screen fits {1}, so {1} are used"),
    ("Set.Live.IconClamped", "设定图标 {0}px 太密，已降到 {1}px",
     "{0}px icons are too dense; reduced to {1}px"),
    ("Set.Clamp.Note", "旧布局在当前屏幕放不下，已调整：{0}。",
     "The previous layout does not fit this screen; adjusted: {0}."),
    ("Set.Clamp.Cols", "{0} 列调整为 {1} 列", "{0} columns → {1}"),
    ("Set.Clamp.Rows", "{0} 行调整为 {1} 行", "{0} rows → {1}"),
    ("Set.Clamp.Icon", "图标 {0}px 调整为 {1}px", "icon {0}px → {1}px"),
    ("Set.Update.Querying", "正在向 GitHub 查询最新版本（10 秒超时）…",
     "Asking GitHub for the latest version (10s timeout)…"),
    ("Set.Update.Newer", "发现新版本 {0}（当前 v{1}）。点「前往下载」在浏览器打开下载页。",
     "Version {0} is available (you have {1}). Click \"Go to download\" to open the page."),
    ("Set.Update.UpToDate", "已是最新版本（v{0}）。", "You are up to date (v{0})."),
    ("Set.Update.NotConfigured", "开源仓库尚未开放，暂时无法检查更新。",
     "The repository is not public yet, so updates cannot be checked."),
    ("Set.Update.Fail", "检查失败，请稍后再试（可能无法访问 GitHub）。",
     "Check failed, please try again later (GitHub may be unreachable)."),
    ("Set.Update.GoDownload", "前往下载", "Go to download"),
    ("Set.Update.Checking", "检查中…", "Checking…"),
    ("Set.Migrate.Note", "数据迁移提示：{0}\n如布局丢失，可把 %APPDATA%\\LaunchDeck 里的文件手动复制到 {1} 后重启。",
     "Data migration note: {0}\nIf the layout is missing, copy the files from %APPDATA%\\LaunchDeck to {1} and restart."),
    ("Set.Diag.Exported", "已导出：{0}", "Exported: {0}"),
    ("Set.Diag.ExportFail", "导出失败：{0}", "Export failed: {0}"),
    ("Set.Diag.LogCleared", "日志已清理。", "Logs cleared."),
    ("Set.Diag.ClearFail", "清理失败：{0}", "Failed to clear: {0}"),
    ("Set.Diag.StatsCleared", "本地统计已清空。", "Local stats cleared."),
    ("Set.Diag.StatsClearFail", "统计清空失败（文件被占用）。",
     "Could not clear stats (file in use)."),

    # ================= 设置页：统计文本 =================
    ("Set.Stats.Counts", "条目总数：{0}　·　文件夹：{1} 个　·　隐藏：{2} 个",
     "Items: {0} · Folders: {1} · Hidden: {2}"),
    ("Set.Stats.Activity", "唤起次数：{0}　·　启动次数：{1}　·　自动收录：{2}",
     "Opens: {0} · Launches: {1} · Auto-added: {2}"),
    ("Set.Stats.P95", "扫描耗时 P95：{0}", "Scan time P95: {0}"),
    ("Set.Stats.NoSample", "（暂无样本）", "(no samples yet)"),
    ("Set.Stats.TopTitle", "启动 Top10：", "Top 10 launches:"),
    ("Set.Stats.Empty", "（暂无记录，使用一段时间后自动统计）",
     "(No records yet. Stats build up as you use it.)"),
    ("Set.Stats.Times", "{0} 次", "{0}×"),
    ("Set.Stats.FailedSources", "本次扫描不可用的来源：", "Sources unavailable in this scan:"),
    ("Set.Stats.ReadFail", "统计读取失败：{0}", "Could not read stats: {0}"),

    # ================= 设置页：Toast =================
    ("Toast.ClipboardOk", "已复制邮箱：{0}", "Email copied: {0}"),
    ("Toast.ClipboardFail", "复制失败，请手动记录：{0}", "Copy failed, please note it down: {0}"),
    ("Toast.OpenUrlFail", "打开链接失败：{0}", "Could not open the link: {0}"),
    ("Toast.RepoPending", "开源仓库尚未开放。", "The repository is not public yet."),
    ("Toast.RepoPendingMail", "开源仓库尚未开放，请先发邮件反馈。",
     "The repository is not public yet — please send an email instead."),
    ("Toast.UpdateNew", "发现新版本 {0}", "Version {0} is available"),
    ("Toast.UpdateLatest", "已是最新版本。", "You are up to date."),
    ("Toast.UpdateFail", "检查失败，请稍后再试。", "Check failed, please try again later."),
    ("Toast.AutoRefreshOn", "已开启：新装的程序会自动出现在最后一页。",
     "On: new apps will appear on the last page."),
    ("Toast.ClickBlankOn", "已开启：单击空白处隐藏启动台。", "On: clicking empty space hides the grid."),
    ("Toast.ClickBlankOff", "已关闭：单击空白处只退出搜索，不会隐藏。",
     "Off: clicking empty space only clears the search."),
    ("Toast.AutoRefreshOff", "已关闭：新装的程序不会自动出现，重新打开「自动发现」即可补上。",
     "Off: new apps stay out. Turn discovery back on to catch up."),
    ("Toast.SourceRescanned", "已按新的来源重新扫描。", "Rescanned with the new sources."),
    ("Toast.SourceReset", "已恢复默认：四类来源全部参与扫描。",
     "Reset: all four sources are scanned again."),
    ("Toast.RestoredOne", "已恢复「{0}」，差量扫描完成后回到网格。",
     "Restored \"{0}\"; it returns to the grid after the next scan."),
    ("Toast.RestoredAlready", "这个条目已在网格中（或已被恢复），无需重复操作。",
     "This item is already in the grid."),
    ("Toast.RestoredMany", "已恢复 {0} 条，差量扫描完成后会回到网格。",
     "Restored {0} item(s); they return to the grid after the next scan."),
    ("Toast.RestoredManyAlready", "这些条目已在网格中（或已被恢复），无需重复操作。",
     "These items are already in the grid."),
    ("Toast.NeedSelect", "请先选中要恢复的条目。", "Select the items you want to restore first."),
    ("Toast.DiagExported", "诊断包已导出到一瞬数据目录。",
     "Diagnostics exported to the Yisun data folder."),
    ("Toast.SaveFailed", "设置未能保存，请检查磁盘权限。",
     "Settings could not be saved. Check disk permissions."),
    ("Toast.LanguageChanged", "界面语言已切换。", "Interface language switched."),

    # ================= 主窗 =================
    ("Main.Title", "一瞬", "Yisun"),
    ("Main.Search.Placeholder", "搜索", "Search"),
    ("Main.Search.Hint", "Esc 关闭 · Enter 启动", "Esc to close · Enter to launch"),
    ("Main.Settings.Tip", "设置（也可以右键托盘图标）", "Settings (or right-click the tray icon)"),
    ("Main.SearchEmpty", "没有匹配的应用　·　Enter 重新扫描",
     "No matching apps  ·  Enter to rescan"),
    ("Main.Scanning", "正在扫描应用…", "Scanning apps…"),
    ("Main.Empty.Title", "还没有发现应用", "No apps found yet"),
    ("Main.Rescan", "重新扫描", "Rescan"),
    ("Main.Menu.Wiggle", "整理图标（隐藏不需要的）", "Arrange icons (hide the ones you don't need)"),
    ("Main.Menu.Open", "打开", "Open"),
    ("Main.Menu.Locate", "打开文件位置", "Show in folder"),
    ("Main.Menu.Remove", "移除", "Remove"),
    ("Main.Folder.Untitled", "未命名文件夹", "Untitled folder"),
    ("Main.Folder.RenameTip", "点击重命名", "Click to rename"),
    ("Main.Status", "共 {0} 个条目 · 第 {1}/{2} 页 · {3}",
     "{0} items · page {1}/{2} · {3}"),
    ("Main.Status.Searching", "搜索中：{0} 个结果 · ", "Searching: {0} results · "),
    ("Main.Status.Scanning", "扫描中…", "Scanning…"),
    ("Main.Status.ScanFail", "扫描失败", "Scan failed"),
    ("Main.Status.ScanningIcons", "扫描 {0}ms · 图标加载中…", "Scanned in {0}ms · loading icons…"),
    ("Main.Status.NoIcon", "（--noicon 跳过图标）", "(--noicon: icons skipped)"),
    ("Main.Fps.Line", "{0,5:F1} fps · Tier {1} · {2}", "{0,5:F1} fps · Tier {1} · {2}"),
    ("Main.Fps.Software", "软件渲染", "software rendering"),
    ("Main.Toast.Results", "共 {0} 个结果，方向键选择后回车", "{0} results — use the arrow keys, then Enter"),
    ("Main.Toast.LocateFail", "无法打开文件位置", "Could not open the file location"),
    ("Main.Toast.LaunchFail", "启动失败：{0} — {1}", "Failed to launch: {0} — {1}"),
    ("Main.Toast.ScanFail", "扫描失败，请稍后在设置 → 帮助与诊断查看日志",
     "Scan failed. See Settings → Help & diagnostics for the log."),
    ("Main.Toast.ScanException", "扫描失败：{0}", "Scan failed: {0}"),
    ("Main.Toast.PartialSources", "部分扫描来源不可用：{0}", "Some sources are unavailable: {0}"),
    ("Main.Toast.SettingsFail", "设置窗口打开失败：{0}", "Could not open settings: {0}"),

    # ================= 托盘 / 气泡 / 弹窗 =================
    ("Tray.ShowHide", "唤起 / 隐藏网格", "Show / hide grid"),
    ("Tray.Hotkey", "热键：{0}", "Hotkey: {0}"),
    ("Tray.HotkeyUnknown", "（未知）", "(unknown)"),
    ("Tray.AutoStart", "开机自启", "Start with Windows"),
    ("Tray.Settings", "设置…", "Settings…"),
    ("Tray.Rescan", "重新扫描", "Rescan"),
    ("Tray.Exit", "退出", "Exit"),
    ("Tray.Ready", "一瞬 已就绪", "Yisun is ready"),
    ("Tray.ReadyBody", "唤起热键：{0}\n也可以双击托盘图标唤起",
     "Hotkey: {0}\nYou can also double-click the tray icon"),
    ("Tray.Tooltip", "{0}　·　{1}", "{0} · {1}"),
    ("Balloon.ConfigCorrupt", "配置文件已损坏，已备份为 config.json.corrupt 并恢复默认设置。",
     "The settings file was damaged. It was backed up as config.json.corrupt and defaults were restored."),
    ("Balloon.HiddenCorrupt", "隐藏列表文件已损坏，已备份为 hidden.json.corrupt；隐藏记录已重置。",
     "The hidden-items file was damaged. It was backed up as hidden.json.corrupt and the list was reset."),
    ("Balloon.SaveFailed", "设置未能保存，请检查磁盘权限或磁盘空间。",
     "Settings could not be saved. Check disk permissions or free space."),
    ("Dialog.Fatal", "一瞬遇到无法恢复的错误，即将退出。\n诊断文件已写入：\n{0}",
     "Yisun hit an unrecoverable error and will exit.\nDiagnostics were written to:\n{0}"),

    # ================= v3.0.0 需求①：多显示器唤起 =================
    ("Set.Screen.Title", "唤起屏幕", "Open on monitor"),
    ("Set.Screen.Desc", "多显示器时选择启动台出现在哪块屏。默认跟随鼠标所在屏。",
     "On a multi-monitor setup, choose which monitor the grid opens on. The default follows the pointer."),
    ("Set.Screen.Follow", "跟随鼠标所在屏", "Follow the pointer"),
    ("Set.Screen.Fix", "固定到屏幕 {0}（{1}×{2} @{3}%）", "Always on monitor {0} ({1}×{2} @{3}%)"),
    ("Set.Screen.SingleNote", "仅在检测到多显示器时可用。当前只有一块屏幕，启动台始终铺满它。",
     "Available only with more than one monitor. Right now the grid always fills this single screen."),
    ("Set.Live.Screen", "当前目标屏：屏幕 {0}（{1}×{2} @{3}%）", "Target monitor: {0} ({1}×{2} @{3}%)"),
    ("Main.Guide.Title", "检测到 {0} 块屏幕", "Detected {0} displays"),
    ("Main.Guide.Desc", "启动台要出现在哪块屏？之后可在「设置 → 通用 → 唤起屏幕」里修改。",
     "Which monitor should the grid open on? You can change this later in Settings → General → Open on monitor."),
    ("Main.Guide.FollowMouse", "跟随鼠标（推荐）", "Follow the pointer (recommended)"),
    # P-07：删掉「固定到屏幕 N」按钮行，Main.Guide.FixShort 随之退休（屏幕卡片本身即选项）；
    # 3 屏以上「副屏」语义混乱，统一改叫「扩展屏」。
    ("Main.Guide.Primary", "主屏", "Primary"),
    ("Main.Guide.Secondary", "扩展屏", "Extended"),
    ("Main.Guide.ScreenNo", "屏幕 {0}", "Display {0}"),
    ("Main.Guide.CloseTip", "关闭（等于「跟随鼠标」）", "Close (= follow the pointer)"),
    ("Main.Guide.CloseHint", "关闭卡片或按 Esc，等同选择「跟随鼠标」。",
     "Closing this card or pressing Esc is the same as choosing “Follow the pointer”."),
    ("Main.Toast.ScreenLost", "固定的第 {0} 屏已断开，本次回落到第 {1} 屏",
     "Monitor {0} is gone. The grid opened on monitor {1} this time."),
    ("Main.Toast.ScreenFollow", "已按「跟随鼠标」启动", "Set to follow the pointer"),
    ("Main.Toast.ScreenSet", "启动台固定在第 {0} 屏", "The grid now always opens on monitor {0}"),

    # ================= v3.0.0 需求②：快捷方式自由加入 =================
    ("Main.Menu.AddIcon", "添加图标", "Add icon"),
    ("Main.Menu.Settings", "设置…", "Settings…"),
    ("Main.Menu.OpenFolder", "打开文件夹", "Open folder"),
    ("Main.Menu.RemoveFolder", "移除文件夹（含 {0} 个应用）", "Remove folder ({0} apps)"),
    ("Main.Menu.LocateTipUwp", "UWP 应用没有独立文件路径", "UWP apps have no file path"),
    ("Main.Menu.LocateTipMissing", "目标文件不存在", "The target file no longer exists"),
    ("Main.Menu.Relink", "重新定位…", "Relink…"),
    # P-04：删掉「页面管理 / 排序设置（后续版本）」两个置灰入口，路线图不放产品 UI
    ("Main.Add.Title", "添加图标", "Add icon"),
    ("Main.Add.RelinkTitle", "重新定位目标", "Relink target"),
    ("Main.Add.FilterName", "应用程序和快捷方式 (*.lnk;*.exe;*.url)",
     "Apps and shortcuts (*.lnk;*.exe;*.url)"),
    ("Main.Add.Ok", "添加到启动台", "Add to grid"),
    # P-05：原生对话框底部两行说明删除，Main.Add.Hint / Hint2 与对应 AddText 一并退休；
    # P-01：查重不再劫持原生标题/按钮，Main.Add.Locate / Duplicate 也随旧提示链路退休。
    # Main.Add.Invalid 仍被降级路径（普通打开对话框）的 toast 使用，保留。
    ("Main.Add.Invalid", "这个选择不能添加。请选 .lnk / .exe / .url 文件，或选中（进入）一个文件夹。",
     "This selection can't be added. Pick a .lnk / .exe / .url file, or select (enter) a folder."),
    # P-01：重复目标的应用内确认卡片（原生对话框关掉后弹出，一次点击完成）
    ("Main.Dup.Title", "这个图标已经有了", "This icon is already here"),
    ("Main.Dup.Body", "「{0}」已在第 {1} 页", "\"{0}\" is already on page {1}"),
    ("Main.Dup.Locate", "定位到已有", "Go to existing"),
    ("Main.Dup.Reselect", "重新选择", "Choose again"),
    ("Main.Tile.MissingTip", "目标不存在（右键可重新定位）", "Target missing (right-click to relink)"),
    ("Main.Toast.Added", "「{0}」已添加到第 {1} 页", "\"{0}\" added on page {1}"),
    ("Main.Toast.Located", "该图标在第 {0} 页，已为你翻过去", "That icon is on page {0} — jumped there"),
    ("Main.Toast.Missing", "「{0}」的目标已不存在，右键可重新定位",
     "\"{0}\" points to a missing target. Right-click to relink."),
    ("Main.Toast.MissingKept", "已保留失效图标（灰化显示，右键可重新定位）",
     "Missing icons were kept (shown dimmed; right-click to relink)"),
    ("Main.Toast.Relinked", "「{0}」已重新定位", "\"{0}\" was relinked"),
    ("Main.Toast.OpenFolderFail", "打开文件夹失败：{0}", "Could not open the folder: {0}"),
    ("Main.Toast.CustomCorrupt", "自定义图标文件已损坏，已备份为 custom-apps.json.corrupt",
     "The custom-icons file was damaged and backed up as custom-apps.json.corrupt"),
    ("Main.Dialog.MissingTitle", "目标已失效", "Missing targets"),
    ("Main.Dialog.MissingBody", "有 {0} 个手动添加的图标，目标已不存在。\n要从启动台移除吗？\n\n选「否」会保留并灰化显示，之后可以在图标上右键「重新定位」。",
     "{0} manually added icons point to missing targets.\nRemove them from the deck?\n\nChoose No to keep them dimmed — you can right-click and relink later."),
]


def xaml(value: str) -> str:
    # 换行显式编码，避免元素内容里的缩进被当成空格
    return escape(value).replace("\n", "&#10;")


def build(lang_index: int, header: str) -> str:
    out = ['<?xml version="1.0" encoding="utf-8"?>',
           '<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"',
           '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"',
           '                    xmlns:sys="clr-namespace:System;assembly=System.Runtime">',
           f'    <!-- {header} -->']
    for key, zh, en in T:
        val = zh if lang_index == 1 else en
        out.append(f'    <sys:String x:Key="{key}">{xaml(val)}</sys:String>')
    out.append('</ResourceDictionary>')
    return "\n".join(out) + "\n"


zh_path = os.path.join(ROOT, "Resources", "Lang.zh.xaml")
en_path = os.path.join(ROOT, "Resources", "Lang.en.xaml")
with open(zh_path, "w", encoding="utf-8-sig", newline="\r\n") as f:
    f.write(build(1, "v2.9.0 简体中文文案（界面可见文本；日志不在其中）"))
with open(en_path, "w", encoding="utf-8-sig", newline="\r\n") as f:
    f.write(build(2, "v2.9.0 English UI strings (visible text only; logs stay Chinese)"))

# 自检：key 唯一 / 两本等长 / 占位符一致
keys = [k for k, _, _ in T]
assert len(keys) == len(set(keys)), "duplicate key"
import re
ph = re.compile(r"\{\d+\}")
for k, zh, en in T:
    a, b = sorted(set(ph.findall(zh))), sorted(set(ph.findall(en)))
    assert a == b, f"placeholder mismatch: {k} {a} vs {b}"
print(f"ok: {len(T)} keys -> {zh_path}")
