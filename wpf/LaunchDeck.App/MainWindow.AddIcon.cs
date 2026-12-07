using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LaunchDeck.Interop;
using LaunchDeck.Models;
using LaunchDeck.Services;
// UseWindowsForms 会把 System.Windows.Forms 带进隐式 using，这里显式消歧
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace LaunchDeck;

/// <summary>
/// v3.0.0（需求②）：快捷方式自由加入。
///
/// 入口只有两个（§3.5）：网格**空白处右键** + 搜索框「…」按钮，都打开同一张菜单，
/// 菜单第一项「添加图标」直接弹原生文件对话框 —— 没有三选一、没有系统目标（v1.2 定稿）。
///
/// 三个反复踩过的坑，这里都做了针对性处理：
///   ① **失焦自动隐藏**：对话框会抢焦点，主窗一 Deactivated 就把网格收走 →
///      用 <see cref="_modalDialogOpen"/> 顶住（否则用户点"添加"会看到启动台自己消失）；
///   ② **差量扫描误删**：手动项不并进 fresh 会被判成"已卸载"而 RemoveLeaf →
///      合并逻辑在 ScanAsync / DiffScanAsync 两处都要走 CustomApps.Merge；
///   ③ **删不掉**：手动项不过隐藏表，移除必须从 custom-apps.json 删（写 hidden.json 无效）。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前手动添加的条目（与磁盘 custom-apps.json 保持同步）</summary>
    private List<CustomItem> _customApps = new();

    /// <summary>本次运行是否已经问过"失效目标要不要删除"（S-D：只问一次）</summary>
    private bool _missingPrompted;

    private int _missingCount;

    // ---------------- 菜单入口 ----------------

    /// <summary>网格空白处右键（图块自己的右键菜单会 Handled=true，不会冒泡到这里）</summary>
    private void Root_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_wiggleMode || _openFolder is not null) return;
        ShowBlankMenu(e.GetPosition(Root));
        e.Handled = true;
    }

    private void ShowBlankMenu(System.Windows.Point ptInRoot)
    {
        HideTileMenu();
        HideScreenGuide();
        BlankMenuLayer.Visibility = Visibility.Visible;
        BlankMenuPanel.UpdateLayout();

        var w = BlankMenuPanel.ActualWidth > 0 ? BlankMenuPanel.ActualWidth : 220;
        var h = BlankMenuPanel.ActualHeight > 0 ? BlankMenuPanel.ActualHeight : 260;
        var maxX = Math.Max(8, Root.ActualWidth - w - 8);
        var maxY = Math.Max(8, Root.ActualHeight - h - 8);
        Canvas.SetLeft(BlankMenuPanel, Math.Min(Math.Max(8, ptInRoot.X), maxX));
        Canvas.SetTop(BlankMenuPanel, Math.Min(Math.Max(8, ptInRoot.Y), maxY));
    }

    private void HideBlankMenu()
    {
        if (BlankMenuLayer is null) return;
        if (BlankMenuLayer.Visibility == Visibility.Collapsed) return;
        BlankMenuLayer.Visibility = Visibility.Collapsed;
        // P-03：Backdrop 在 Down 里关菜单，但同一次点击的 Up 还会到 Root_MouseLeftButtonUp，
        // 那时菜单已 Collapsed，"单击空白隐藏"条件恰好成立 → 整个启动台被带走。
        // 记一个时间戳，与 _folderClosedAt 同一套 300ms 防误触。
        _menuClosedAt = DateTime.UtcNow;
    }

    private void BlankMenuBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        HideBlankMenu();
        e.Handled = true;
    }

    private void MenuAddIcon_Click(object sender, RoutedEventArgs e)
    {
        HideBlankMenu();
        AddIcon();
    }

    private void MenuWiggle_Click(object sender, RoutedEventArgs e)
    {
        HideBlankMenu();
        if (_wiggleMode) ExitWiggle();
        else EnterWiggle();
    }

    private void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        HideBlankMenu();
        SettingsBtn_Click(sender, e);
    }

    // ---------------- 添加图标主流程 ----------------

    /// <summary>
    /// BUG-0040：原生「添加图标」对话框关闭后，键盘焦点可能留在已销毁的对话框上，
    /// 导致主窗的 PreviewKeyDown 收不到 Esc（用户感觉"按 Esc 没反应"）。
    /// 对话框是 Win32 模态、不是 WPF ShowDialog，关闭时不会自动把焦点还给 owner，
    /// 所以这里显式用 AttachThreadInput + SetForegroundWindow 把前台抢回来，再给 WPF 焦点。
    /// 延后到 ContextIdle 执行，避开对话框销毁流程把焦点反向夺走。
    /// </summary>
    private void RefocusAfterDialog()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!IsVisible) return;
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd))
                {
                    if (NativeMethods.GetForegroundWindow() != hwnd)
                    {
                        var selfThread = NativeMethods.GetCurrentThreadId();
                        var fgThread = NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out _);
                        var attached = fgThread != 0 && fgThread != selfThread
                            && NativeMethods.AttachThreadInput(selfThread, fgThread, true);
                        NativeMethods.SetForegroundWindow(hwnd);
                        if (attached) NativeMethods.AttachThreadInput(selfThread, fgThread, false);
                    }
                }
                Activate();
                Focus();
                LogLaunch("[焦点] 原生对话框关闭后已把焦点还给启动台（BUG-0040）");
            }
            catch (Exception ex)
            {
                LogLaunch($"!! [焦点] 归还启动台焦点失败：{ex.Message}");
            }
        }));
    }

    /// <summary>
    /// 弹原生对话框 → 校验/查重（对话框内完成）→ 落盘 → 插入当前页 → 高亮。
    ///
    /// v3.0.1 首发前修正（P-01）：查重命中时原生对话框直接关窗返回
    /// <see cref="AddOutcomeKind.Duplicate"/>，由应用内确认卡片问「定位到已有 / 重新选择」；
    /// 选「重新选择」时带 <see cref="AddOutcome.LastFolder"/> 重开对话框，一次点击即完成闭环。
    /// </summary>
    public void AddIcon()
    {
        if (_modalDialogOpen) return;
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        string? startFolder = null;
        _modalDialogOpen = true;
        try
        {
            while (true)
            {
                var outcome = ShowAddDialog(owner, startFolder);
                if (outcome.Kind == AddOutcomeKind.Duplicate)
                {
                    var choice = ShowDuplicateCard(outcome);
                    if (choice == DuplicateCardChoice.Locate)
                    {
                        JumpToExisting(outcome.Page);
                        return;
                    }
                    if (choice == DuplicateCardChoice.Reselect)
                    {
                        startFolder = outcome.LastFolder;
                        LogLaunch("[添加图标] 重复目标 → 重新选择（回到上次目录）");
                        continue;
                    }
                    LogLaunch("[添加图标] 重复目标卡片：用户关闭");
                    return;
                }

                switch (outcome.Kind)
                {
                    case AddOutcomeKind.Locate:
                        JumpToExisting(outcome.Page);
                        return;
                    case AddOutcomeKind.Add:
                        CommitCustomItem(outcome);
                        return;
                    default:
                        LogLaunch("[添加图标] 用户取消");
                        return;
                }
            }
        }
        finally
        {
            _modalDialogOpen = false;
            RefocusAfterDialog(); // BUG-0040：焦点还给启动台，否则 Esc 收不到
        }
    }

    // ---------------- P-01：重复目标的应用内确认卡片 ----------------

    private enum DuplicateCardChoice { Cancel, Locate, Reselect }

    private System.Windows.Threading.DispatcherFrame? _dupFrame;
    private DuplicateCardChoice _dupChoice;

    /// <summary>
    /// 显示应用内确认卡片并同步等待用户点选（DispatcherFrame 开一层嵌套消息循环，
    /// 不阻塞 UI 线程、不用 Win32 模态框，也不会触发主窗 Deactivated 自动隐藏）。
    /// 卡片可见期间 _modalDialogOpen 由调用方统一保持 true。
    /// </summary>
    private DuplicateCardChoice ShowDuplicateCard(AddOutcome outcome)
    {
        if (DupCardLayer is null) return DuplicateCardChoice.Cancel;
        DupCardTitle.Text = Loc.T("Main.Dup.Title");
        var name = string.IsNullOrEmpty(outcome.Name) ? outcome.Target : outcome.Name;
        DupCardBody.Text = Loc.F("Main.Dup.Body", name, Math.Max(1, outcome.Page));

        _dupChoice = DuplicateCardChoice.Cancel;
        DupCardLayer.Visibility = Visibility.Visible;
        _dupFrame = new System.Windows.Threading.DispatcherFrame();
        try
        {
            // PushFrame 是 Dispatcher 的静态方法，不能用 Window.Dispatcher 实例去点
            System.Windows.Threading.Dispatcher.PushFrame(_dupFrame);
        }
        finally
        {
            _dupFrame = null;
            DupCardLayer.Visibility = Visibility.Collapsed;
            // 卡片刚关，这一下的 MouseUp 不该被"点空白隐藏"吃掉（与菜单/文件夹同一套 guard）
            _menuClosedAt = DateTime.UtcNow;
        }
        return _dupChoice;
    }

    private void CloseDupCard(DuplicateCardChoice choice)
    {
        _dupChoice = choice;
        if (_dupFrame is { } frame) frame.Continue = false;
    }

    private void DupLocate_Click(object sender, RoutedEventArgs e)
        => CloseDupCard(DuplicateCardChoice.Locate);

    private void DupReselect_Click(object sender, RoutedEventArgs e)
        => CloseDupCard(DuplicateCardChoice.Reselect);

    /// <summary>只有点在卡片外的遮罩上才取消；卡片内（含按钮）交给按钮自己处理</summary>
    private void DupBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        e.Handled = true;
        CloseDupCard(DuplicateCardChoice.Cancel);
    }

    /// <summary>构建对话框文案；COM 不可用时降级到普通「打开」对话框（功能不至于整块不可用）</summary>
    private AddOutcome ShowAddDialog(IntPtr owner, string? startFolder = null)
    {
        // P-05：底部两行说明与 AddIconTexts 的 Hint/Hint2/Locate/Invalid/Duplicate 一并退休，
        // 原生对话框只保留标题、过滤器、主按钮文案；标题与按钮任何情况下都不再被改写。
        var texts = new AddIconTexts(
            Loc.T("Main.Add.Title"),
            Loc.T("Main.Add.FilterName"),
            "*.lnk;*.exe;*.url",
            Loc.T("Main.Add.Ok"));

        try
        {
            return AddIconDialog.Show(owner, texts, ProbeDuplicate, LogLaunch, startFolder);
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [添加图标] 原生对话框不可用：{ex.GetType().Name} {ex.Message} → 降级为普通打开对话框");
            return FallbackPick(texts);
        }
    }

    /// <summary>降级路径：Microsoft.Win32.OpenFileDialog（只有文件，没有"添加文件夹"按钮）</summary>
    private AddOutcome FallbackPick(AddIconTexts texts)
    {
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = texts.Title,
                Filter = $"{texts.FilterName}|{texts.FilterSpec}",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dlg.ShowDialog(this) != true) return new AddOutcome(AddOutcomeKind.Cancel);

            var (target, lnk, isFolder) = AddIconDialog.ResolvePick(dlg.FileName);
            if (target.Length == 0)
            {
                ShowToast(Loc.T("Main.Add.Invalid"), 2600);
                return new AddOutcome(AddOutcomeKind.Cancel);
            }
            if (ProbeDuplicate(target, out var page))
            {
                // P-01：降级路径同样交应用内确认卡片，避免"一处弹卡片、一处直接跳页"两套语义
                return new AddOutcome(AddOutcomeKind.Duplicate, target, isFolder, lnk,
                    Page: page, Name: CustomApps.NameFor(target, isFolder ? "folder" : "app", lnk));
            }
            return new AddOutcome(AddOutcomeKind.Add, target, isFolder, lnk);
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [添加图标] 降级对话框也失败：{ex.GetType().Name} {ex.Message}");
            ShowToast(Loc.T("Main.Add.Invalid"), 2600);
            return new AddOutcome(AddOutcomeKind.Cancel);
        }
    }

    // ---------------- 查重 ----------------

    /// <summary>对话框回调：命中返回 true 并给出 1 起页码（S-C：禁止重复数据）</summary>
    private bool ProbeDuplicate(string target, out int page)
    {
        page = 0;
        var existing = FindEntryByTarget(target);
        if (existing is null) return false;
        page = PageOfEntry(existing);
        return true;
    }

    /// <summary>在网格里找同目标的条目（含文件夹成员）</summary>
    private AppEntry? FindEntryByTarget(string target)
    {
        var entry = CustomApps.FindDuplicate(_all, target);
        if (entry is not null) return entry;
        // 存档里有但没进网格（极少见：刚删过又加）：也算重复，避免写出重复 JSON
        return CustomApps.HasCustom(_customApps, target)
            ? _all.FirstOrDefault(e => CustomApps.SameTarget(e.Target, target))
            : null;
    }

    /// <summary>条目所在页码（1 起）；不在格位里返回 1</summary>
    private int PageOfEntry(AppEntry entry)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var idx = _slots.IndexOf(entry);
        return idx < 0 ? 1 : idx / pageSize + 1;
    }

    /// <summary>翻到那一页并闪一下（AC-S5：定位到已有，不新增数据）</summary>
    private void JumpToExisting(int page)
    {
        if (page < 1) page = 1;
        ShowToast(Loc.F("Main.Toast.Located", page), 2000);
        LogLaunch($"[添加图标] 目标已存在，翻到第 {page} 页");
        if (page - 1 == _currentPage)
        {
            PulsePageTile(_currentPage, page);
            return;
        }
        GoToPage(page - 1, animate: true);
        // 翻页 300ms 左右，落地后再闪，否则闪的是还没到位的那一页
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            PulsePageTile(_currentPage, page);
        };
        timer.Start();
    }

    /// <summary>高亮：把该页图块轻轻脉冲一次（不改变任何数据，仅视觉定位）</summary>
    private void PulsePageTile(int visualPage, int pageNumber)
    {
        try
        {
            var page = SliceOf(visualPage);
            if (page is null) return;
            var tiles = PageTiles(page).Select(x => x.Tile).ToList();
            if (tiles.Count == 0) return;

            // 走已有的 AnimateScale（内含降档与复位），不自己塞 RenderTransform ——
            // 图块的 RenderTransform 是 Scale+Lift+Shift 的 Group，覆盖掉会连带清掉抖动与让位动画
            foreach (var tile in tiles) AnimateScale(tile, 1.06, 150);
            var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
            back.Tick += (_, _) =>
            {
                back.Stop();
                foreach (var tile in tiles) AnimateScale(tile, 1.0, 220);
            };
            back.Start();
            LogLaunch($"[添加图标] 第 {pageNumber} 页已高亮（{tiles.Count} 个图块）");
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [添加图标] 高亮失败：{ex.Message}");
        }
    }

    // ---------------- 落库 ----------------

    private void CommitCustomItem(AddOutcome outcome)
    {
        var target = outcome.Target;
        if (!CustomApps.HasCustom(_customApps, target))
        {
            var item = CustomApps.FromPick(target, outcome.IsFolder ? "folder" : "app", outcome.OriginalLnk);
            _customApps.Add(item);
            if (!CustomApps.Save(AppPaths.Root, _customApps))
            {
                LogLaunch("!! [添加图标] custom-apps.json 写入失败");
                ShowToast(Loc.T("Toast.SaveFailed"), 2400);
                _customApps.Remove(item);
                return;
            }
            LogLaunch($"[添加图标] 已写入 custom-apps.json：{target}（{(outcome.IsFolder ? "文件夹" : "应用")}）");
        }

        // 图标（文件夹也走 Shell 取图标；失败就显示占位齿轮，不影响落位）
        var entry = _customApps.FirstOrDefault(c => CustomApps.SameTarget(c.Target, target));
        if (entry is null) return;

        var gridEntry = CustomApps.ToEntry(entry);
        gridEntry.IsMissing = !CustomApps.Exists(entry);
        if (!App.NoIconMode)
        {
            try
            {
                var icon = CustomApps.LoadIcon(entry);
                if (icon is not null) gridEntry.Icon = icon;
            }
            catch (Exception ex)
            {
                LogLaunch($"!! [添加图标] 取图标失败：{ex.Message}");
            }
        }

        InsertEntryAtCurrentPage(gridEntry);
        var page = PageOfEntry(gridEntry);
        ShowToast(Loc.F("Main.Toast.Added", gridEntry.Name, page), 2200);
        LogLaunch($"[添加图标] '{gridEntry.Name}' 已加入第 {page} 页");

        // 刚加完那一下给个脉冲，用户知道东西落在哪
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            PulsePageTile(_currentPage, page);
        };
        timer.Start();
    }

    /// <summary>
    /// 插到**当前页**第一个空位；当前页没空位时插到该页末尾（新条目成为下一页首格）。
    /// 不能直接用 SyncSlots：它按 BUG-130 规则一律追加到末尾，用户会看不到刚加的东西。
    /// </summary>
    private void InsertEntryAtCurrentPage(AppEntry entry)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        _all.Add(entry);

        if (_slots.Count == 0)
        {
            _slots.Add(entry);
        }
        else
        {
            var pageStart = Math.Clamp(_currentPage * pageSize, 0, _slots.Count);
            var pageEnd = Math.Min(_slots.Count, pageStart + pageSize);
            var insertAt = -1;
            for (var i = pageStart; i < pageEnd; i++)
            {
                if (_slots[i].Kind != "hole") continue;
                insertAt = i;
                break;
            }
            if (insertAt < 0) insertAt = Math.Min(pageEnd, _slots.Count);
            _slots.Insert(insertAt, entry);
        }

        // 末尾连续空位裁掉（与 SyncSlots 同一条收尾规则）
        while (_slots.Count > 0 && _slots[^1].Kind == "hole") _slots.RemoveAt(_slots.Count - 1);

        SaveLayoutFromGrid();
        RefreshAfterStructureChange();
    }

    // ---------------- 失效目标（S-D） ----------------

    /// <summary>手动项目标不存在 → 灰化 + 角标（不自动删，S-D 定稿）</summary>
    private void RefreshCustomMissingState()
    {
        _missingCount = 0;
        foreach (var entry in EnumerateLeaves())
        {
            if (!string.Equals(entry.Source, ScanSources.CustomLabel, StringComparison.Ordinal)) continue;
            var exists = TargetExists(entry);
            entry.IsMissing = !exists;
            if (!exists) _missingCount++;
        }
    }

    private static bool TargetExists(AppEntry entry)
    {
        if (entry.Target.Length == 0) return false;
        if (entry.Kind == CustomApps.FolderKind) return Directory.Exists(entry.Target);
        return File.Exists(entry.Target);
    }

    /// <summary>扫描结束后记一笔，等界面稳定再问（别在扫描中途弹模态）</summary>
    public void NoteMissingCustomItems() => RefreshCustomMissingState();

    /// <summary>启动后 700ms 调一次：有失效项且本次还没问过 → 问一次</summary>
    public void PromptMissingCustomItemsOnce()
    {
        if (_missingPrompted) return;
        if (_missingCount <= 0) return;
        _missingPrompted = true;
        PromptMissingCustomItems();
    }

    /// <summary>
    /// 二次确认（FR-S08 / AC-S6）：用户点「是」才移除，点「否」保留灰化 + 重新定位入口。
    /// 用 MessageBox 是刻意的 —— 这是不可逆删除，必须拦一下。
    /// </summary>
    private void PromptMissingCustomItems()
    {
        var missing = EnumerateLeaves()
            .Where(e => string.Equals(e.Source, ScanSources.CustomLabel, StringComparison.Ordinal) && !TargetExists(e))
            .ToList();
        if (missing.Count == 0) return;

        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        _modalDialogOpen = true;
        bool yes;
        try
        {
            var r = MessageBox.Show(this,
                Loc.F("Main.Dialog.MissingBody", missing.Count),
                Loc.T("Main.Dialog.MissingTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            yes = r == MessageBoxResult.Yes;
        }
        finally
        {
            _modalDialogOpen = false;
        }

        if (!yes)
        {
            LogLaunch($"[添加图标] 用户选择保留 {missing.Count} 个失效目标（灰化 + 重新定位入口）");
            ShowToast(Loc.T("Main.Toast.MissingKept"), 2200);
            return;
        }

        foreach (var entry in missing.ToList()) HideEntry(entry);
        LogLaunch($"[添加图标] 用户确认移除 {missing.Count} 个失效目标");
        _missingCount = 0;
    }

    // ---------------- 重新定位 ----------------

    private void TileMenuRelink_Click(object sender, RoutedEventArgs e)
    {
        var entry = _menuEntry;
        HideTileMenu();
        if (entry is null) return;
        RelinkEntry(entry);
    }

    /// <summary>
    /// 失效目标重新指到新路径。AppEntry.Target 是 <c>required ... init</c>，改不了 ——
    /// 只能造一个新对象**顶替原槽位**，否则用户精心摆的位置会跑到末尾。
    /// </summary>
    private void RelinkEntry(AppEntry entry)
    {
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;

        // 查重时要把"自己"排除掉：重新定位到同一个目标不该被自己拦住
        bool Probe(string target, out int page)
        {
            page = 0;
            var hit = FindEntryByTarget(target);
            if (hit is null || ReferenceEquals(hit, entry)) return false;
            page = PageOfEntry(hit);
            return true;
        }

        // P-05：与新增共用 4 参数文案
        var texts = new AddIconTexts(
            Loc.T("Main.Add.RelinkTitle"),
            Loc.T("Main.Add.FilterName"),
            "*.lnk;*.exe;*.url",
            Loc.T("Main.Add.Ok"));

        string? startFolder = null;
        AddOutcome outcome = new(AddOutcomeKind.Cancel);
        _modalDialogOpen = true;
        try
        {
            // P-01：重新定位与新增走同一套重复目标卡片；「重新选择」回到上次目录继续排自己
            while (true)
            {
                try
                {
                    outcome = AddIconDialog.Show(owner, texts, Probe, LogLaunch, startFolder);
                }
                catch (Exception ex)
                {
                    LogLaunch($"!! [重新定位] 对话框不可用：{ex.Message}");
                    outcome = FallbackPick(texts);
                }

                if (outcome.Kind == AddOutcomeKind.Duplicate)
                {
                    var choice = ShowDuplicateCard(outcome);
                    if (choice == DuplicateCardChoice.Locate) { JumpToExisting(outcome.Page); return; }
                    if (choice == DuplicateCardChoice.Reselect) { startFolder = outcome.LastFolder; continue; }
                    return;
                }
                break;
            }
        }
        finally
        {
            _modalDialogOpen = false;
            RefocusAfterDialog(); // BUG-0040：焦点还给启动台，否则 Esc 收不到
        }

        if (outcome.Kind == AddOutcomeKind.Locate) { JumpToExisting(outcome.Page); return; }
        if (outcome.Kind != AddOutcomeKind.Add || outcome.Target.Length == 0) return;

        var old = _customApps.FirstOrDefault(c => CustomApps.SameTarget(c.Target, entry.Target));
        var item = CustomApps.FromPick(outcome.Target, outcome.IsFolder ? "folder" : "app", outcome.OriginalLnk,
            old?.Name);
        var replacement = CustomApps.ToEntry(item);
        replacement.IsMissing = false;
        if (!App.NoIconMode)
        {
            try
            {
                var icon = CustomApps.LoadIcon(item);
                if (icon is not null) replacement.Icon = icon;
            }
            catch { /* 图标失败不影响重定位 */ }
        }

        // 顶替原槽位（含文件夹成员）
        var replaced = false;
        for (var i = 0; i < _slots.Count; i++)
        {
            if (!ReferenceEquals(_slots[i], entry)) continue;
            _slots[i] = replacement;
            replaced = true;
            break;
        }
        for (var i = 0; i < _all.Count; i++)
        {
            if (!ReferenceEquals(_all[i], entry)) continue;
            _all[i] = replacement;
            break;
        }
        foreach (var folder in _all.Where(f => f.Kind == "folder" && f.Members is not null))
        {
            var members = folder.Members!;
            for (var mi = 0; mi < members.Count; mi++)
            {
                if (!ReferenceEquals(members[mi], entry)) continue;
                members[mi] = replacement;
                folder.RefreshFolderVisual();
                if (_openFolder == folder) FolderMembers.Items.Refresh();
                replaced = true;
                break;
            }
        }

        // 存档同步：删旧加新
        if (old is not null) _customApps = CustomApps.Remove(_customApps, old.Target);
        if (!CustomApps.HasCustom(_customApps, item.Target)) _customApps.Add(item);
        CustomApps.Save(AppPaths.Root, _customApps);

        LogLaunch($"[重新定位] '{entry.Name}' → {item.Target}（替换槽位={replaced}）");
        ShowToast(Loc.F("Main.Toast.Relinked", replacement.Name), 2200);
        if (!replaced) _all.Add(replacement); // 兜底：原条目已不在网格里
        SaveLayoutFromGrid();
        RefreshAfterStructureChange();
    }
}
