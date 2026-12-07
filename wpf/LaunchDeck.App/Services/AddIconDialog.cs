using System.IO;
using System.Runtime.InteropServices;
using LaunchDeck.Interop;
using static LaunchDeck.Interop.FileDialogNative;

namespace LaunchDeck.Services;

public enum AddOutcomeKind
{
    /// <summary>用户取消（Esc / 关闭）</summary>
    Cancel,
    /// <summary>有效且不重复的目标，可以新增</summary>
    Add,
    /// <summary>v3.0.1 首发前修正（P-01）：目标已存在 —— 关掉原生对话框，由应用内确认卡片接管</summary>
    Duplicate,
    /// <summary>目标已存在，翻到第 <see cref="AddOutcome.Page"/> 页并高亮（降级路径用）</summary>
    Locate
}

/// <summary>添加图标对话框的结果</summary>
public sealed record AddOutcome(
    AddOutcomeKind Kind,
    string Target = "",
    bool IsFolder = false,
    string? OriginalLnk = null,
    int Page = 0,
    /// <summary>P-01：重复目标的名字，卡片正文要用</summary>
    string Name = "",
    /// <summary>P-01：「重新选择」要回到本次对话框最后所在的目录</summary>
    string LastFolder = "");

/// <summary>对话框里所有用户可见文案（由调用方从 Lang 字典取，便于双语与自检）</summary>
/// <remarks>v3.0.1 首发前修正（P-05）：删掉 Hint/Hint2 —— 原生对话框底部不再显示说明文字。
/// P-01 之后标题与按钮都不再被改写，LocateLabel / DuplicateFormat 也一并退休。</remarks>
public sealed record AddIconTexts(
    string Title,
    string FilterName,
    string FilterSpec,
    string OkLabel);

/// <summary>
/// v3.0.0（需求② §3.5）/ v3.0.1（O-01）：一步到位的「添加图标」原生对话框。
///
/// 一个对话框同时覆盖两类目标，**只有一个主按钮「添加到启动台」**（O-01 定稿）：
///   · 选中 .lnk/.exe/.url → 解析成目标路径（.lnk 解析到 exe，与扫描项同口径，才能查重）；
///   · 选中文件夹 / 什么都不选（= 当前目录）→ 添加目录本身。
///
/// 首发前修正（v3.0.1）：
///   · P-01：查重命中**不再劫持标题、不再改按钮、不再要求点两次**，直接关窗返回
///     <see cref="AddOutcomeKind.Duplicate"/>，由应用内确认卡片问「定位 / 重新选择」；
///   · P-02 / BUG-0038：主按钮接管先读 <c>IFileDialog.GetCurrentSelection()</c>（文件模式
///     可用），GetSelectedItems() 仅兜底。过滤器为 *.lnk;*.exe;*.url 时单击文件夹不会把
///     名字写进"文件名"框，只看文件框长度会把"选中 af-ZA"误判成"未选中"→ 加了父目录
///     System32；e4ef5eb 仅用 GetSelectedItems() 实测无效（文件模式静默失败），故换方案；
///   · P-05：删掉底部两行 AddText 说明，选中项即目标、未选中即当前目录，符合直觉。
///
/// 任何 COM 环节失败都不抛到界面：调用方拿不到对话框时降级到普通「打开」对话框。
/// </summary>
public static class AddIconDialog
{
    /// <summary>自检用的占位控件 ID（P-05 之后只有 ProbeCom 会用到，不显示给用户）</summary>
    private const int HintId = 1001;

    /// <summary>0x800704C7 = ERROR_CANCELLED</summary>
    private const int ErrorCancelled = unchecked((int)0x800704C7);

    /// <summary>查重回调：命中返回 true 并给出**1 起**的页码</summary>
    public delegate bool DuplicateProbe(string target, out int page);

    // ---------------- 路径解析 ----------------

    /// <summary>
    /// 把对话框选中的路径解析成"要不要执行、算什么类型、目标是什么"。
    /// <c>Target</c> 为空表示这个选择不可用（非白名单类型 / 快捷方式指向的目标已不存在）。
    ///
    /// 三点刻意为之：
    ///   ① .lnk 解析到**真实 exe**，与 ShortcutScanner 同口径 —— 否则用户添加开始菜单里已有的
    ///      应用时查重查不出来（一个存 lnk 路径、一个存 exe 路径）；
    ///   ② .url 保存 **.url 文件本身**而不是里面的 URL：URL 不是路径，进不了规范化/去重/图标提取；
    ///      启动时 Process.Start(".url") 由 Shell 打开，行为与双击一致；
    ///   ③ 全程只读路径，**绝不执行**被添加的文件（FR-S09）。
    /// </summary>
    public static (string Target, string? OriginalLnk, bool IsFolder) ResolvePick(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return ("", null, false);

        if (CustomApps.IsFolderPath(path))
        {
            return (CustomApps.CleanPath(path), null, true);
        }

        var ext = Path.GetExtension(path);
        if (string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = ShortcutScanner.ResolveLnk(path);
            // 快捷方式指向的目标不存在：原样带回 lnk 路径，让界面提示"目标不存在"而不是静默失败
            return resolved is null ? ("", CustomApps.CleanPath(path), false)
                : (CustomApps.CleanPath(resolved), CustomApps.CleanPath(path), false);
        }

        if (string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists(path)
                ? (CustomApps.CleanPath(path), CustomApps.CleanPath(path), false)
                : ("", CustomApps.CleanPath(path), false);
        }

        if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists(path) ? (CustomApps.CleanPath(path), null, false) : ("", null, false);
        }

        return ("", null, false); // 非白名单类型：明确拒绝（FR-S09）
    }

    // ---------------- 事件接收器 ----------------

    /// <summary>
    /// 对话框事件接收器。
    ///
    /// 必须同一个对象实现 <see cref="IFileDialogEvents"/> 与 <see cref="IFileDialogControlEvents"/>
    /// —— MSDN 对 IFileDialogControlEvents 的备注明确写了这一点，对话框会自行 QI，
    /// 拆成两个对象会静默收不到按钮回调（这个坑很难从日志看出来）。
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class Sink : IFileDialogEvents, IFileDialogControlEvents
    {
        private readonly DuplicateProbe _probe;
        private readonly Action<string>? _log;

        public string OkTarget = "";
        public string? OkLnk;
        public bool OkIsFolder;
        public string DuplicateTarget = "";
        public int DuplicatePage;
        public string DuplicateName = "";
        /// <summary>本次对话框最后所在目录（P-01「重新选择」要回到这里）</summary>
        public string LastFolder = "";

        public Sink(DuplicateProbe probe, Action<string>? log)
        {
            _probe = probe;
            _log = log;
        }

        /// <summary>给主按钮接管用：走同一套查重规则，避免两条路径判定不一致</summary>
        public bool ProbeTarget(string target, out int page) => _probe(target, out page);

        /// <summary>记下当前目录，供「重新选择」恢复（拿不到就留空，调用方退回默认目录）</summary>
        public void RememberFolder(IFileDialog pfd)
        {
            try
            {
                if (pfd.GetFolder(out var folder) == S_OK && folder is not null)
                {
                    try { LastFolder = TryGetPath(folder) ?? ""; }
                    finally { Release(folder); }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"!! [添加图标] 记录当前目录失败：{ex.Message}");
            }
        }

        /// <summary>
        /// P-01/P-02 的统一落点：解析 → 查重 → 记录结果。
        /// 返回 false = 这个选择不可用（非白名单 / 目标已失效），调用方保持对话框打开。
        /// 命中查重时**不再**改标题或按钮，只记下 Duplicate*，让调用方弹应用内卡片。
        /// </summary>
        public bool CommitPath(string? path)
        {
            var (target, lnk, isFolder) = ResolvePick(path);
            if (target.Length == 0) return false;

            if (_probe(target, out var page))
            {
                DuplicateTarget = target;
                DuplicatePage = page;
                DuplicateName = CustomApps.NameFor(target, isFolder ? "folder" : "app", lnk);
                _log?.Invoke($"[添加图标] 目标已存在（第 {page} 页）→ 交应用内确认卡片：{target}");
                return true;
            }

            OkTarget = target;
            OkLnk = lnk;
            OkIsFolder = isFolder;
            return true;
        }

        // ---- IFileDialogEvents ----

        public int OnFileOk(IFileDialog pfd)
        {
            try
            {
                RememberFolder(pfd);

                // GetResult = 用户选中的那一项；什么都没选时它给的是**当前目录**，
                // 正好对上 O-01 的「不选中 = 添加当前文件夹」。取不到再退 GetFolder 兜一层。
                IShellItem? item = null;
                var hrResult = pfd.GetResult(out var picked);
                if (hrResult == S_OK && picked is not null)
                {
                    item = picked;
                }
                else
                {
                    var hrFolder = pfd.GetFolder(out var cur);
                    _log?.Invoke($"[添加图标] 未选中项：GetResult=0x{hrResult:X8} GetFolder=0x{hrFolder:X8}");
                    if (hrFolder == S_OK && cur is not null) item = cur;
                }
                if (item is null)
                {
                    _log?.Invoke("!! [添加图标] 取不到当前目录，保持对话框打开");
                    return S_FALSE;
                }

                string? path;
                try { path = TryGetPath(item); }
                finally { Release(item); }

                // P-01：无论新增还是重复都放行关窗 —— 重复由应用内卡片接管，不再点两次。
                // 无效目标才保持打开，且**不改标题**（原生标题栏任何情况下都只显示"添加图标"）。
                if (!CommitPath(path))
                {
                    _log?.Invoke("[添加图标] 选择不可用，保持对话框打开（标题未被改写）");
                    return S_FALSE;
                }
                return S_OK;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"!! [添加图标] OnFileOk 异常：{ex.GetType().Name} {ex.Message}");
                return S_OK; // 异常时不阻塞用户：让对话框关掉，外层再兜底校验
            }
        }

        public int OnFolderChanging(IFileDialog pfd, IShellItem psiFolder) => S_OK;

        // P-01 之后标题/按钮不再被改写，这两个回调不需要复位任何东西。
        public int OnFolderChange(IFileDialog pfd) => S_OK;

        public int OnSelectionChange(IFileDialog pfd) => S_OK;

        public int OnShareViolation(IFileDialog pfd, IShellItem psi, out int pResponse)
        {
            pResponse = 0;
            return S_OK;
        }

        public int OnTypeChange(IFileDialog pfd) => S_OK;

        public int OnOverwrite(IFileDialog pfd, IShellItem psi, out int pResponse)
        {
            pResponse = 0;
            return S_OK;
        }

        // ---- IFileDialogControlEvents ----
        // O-01 之后对话框里已经没有自定义按钮，这几个回调只是接口占位（缺了会错位）。

        public int OnButtonClicked(IFileDialogCustomize pfdc, int dwIDCtl) => S_OK;

        public int OnItemSelected(IFileDialogCustomize pfdc, int dwIDCtl, int dwIDItem) => S_OK;

        public int OnCheckButtonToggled(IFileDialogCustomize pfdc, int dwIDCtl, bool bChecked) => S_OK;

        public int OnControlActivating(IFileDialogCustomize pfdc, int dwIDCtl) => S_OK;
    }

    // ---------------- 主按钮接管（O-01 的关键 / P-02 修正） ----------------

    /// <summary>
    /// v3.0.1 真机发现：原生「打开」对话框在**文件名为空**时点主按钮，shell 内部直接 return ——
    /// 既不关窗也不发 <c>OnFileOk</c>，用户点了像没点。"不选中 = 添加当前文件夹"这条
    /// 因此完全走不到。这里用窗口子类化抢在 shell 前面处理 IDOK。
    ///
    /// v3.0.1 首发前修正（P-02）：**先读 shell 选中项**。过滤器为 *.lnk;*.exe;*.url 时
    /// 单击文件夹不会把文件夹名写进"文件名"框，于是 `FileNameTextLength == 0` 被误判为
    /// "未选中"→ 取了当前目录（加 af-ZA 却加了 System32）。现在：
    ///   · GetSelectedItems 恰好 1 项且是文件夹 → 加**该文件夹本身**；
    ///   · 有选中文件 / 文件名框非空 → 原样交回 shell，走 OnFileOk；
    ///   · 无选中项且文件名为空 → 才用当前目录。
    ///
    /// 双击文件夹导航不经过 IDOK，不受影响。子类化回调在 UI 线程的模态消息循环里执行，
    /// 直接调 STA 的 COM 接口是安全的。
    /// </summary>
    private sealed class OkFallback : IDisposable
    {
        private readonly IFileOpenDialog _dialog;
        private readonly Sink _sink;
        private readonly Action<string>? _log;
        private readonly NativeMethods.WndProcDelegate _proc;   // 必须存字段，否则委托被 GC 回收后崩
        private IntPtr _hwnd;
        private IntPtr _oldProc;

        public OkFallback(IFileOpenDialog dialog, Sink sink, Action<string>? log)
        {
            _dialog = dialog;
            _sink = sink;
            _log = log;
            _proc = OnMessage;
        }

        public void Install(IntPtr hwnd)
        {
            if (_hwnd != IntPtr.Zero || hwnd == IntPtr.Zero) return;
            var fn = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_proc);
            var old = NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_WNDPROC, fn);
            if (old == IntPtr.Zero)
            {
                _log?.Invoke($"!! [添加图标] 主按钮接管安装失败 err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
                return;
            }
            _oldProc = old;
            _hwnd = hwnd;
            _log?.Invoke("[添加图标] 主按钮接管已就绪（先读 shell 选中项）");
        }

        private IntPtr OnMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            if (uMsg == (uint)NativeMethods.WM_COMMAND)
            {
                var w = wParam.ToInt64();
                var id = (int)(w & 0xFFFF);
                var code = (int)((w >> 16) & 0xFFFF);
                if (id == NativeMethods.IDOK && code == NativeMethods.BN_CLICKED && TryTakeOver(hWnd))
                {
                    return IntPtr.Zero;
                }
            }
            return NativeMethods.CallWindowProc(_oldProc, hWnd, uMsg, wParam, lParam);
        }

        /// <summary>
        /// 读对话框当前的选中项路径，并判断是否文件夹。
        ///
        /// BUG-0038（P1）：e4ef5eb 用 IFileOpenDialog.GetSelectedItems() 在普通文件模式
        /// （带 *.lnk;*.exe;*.url 过滤器）下**拿不到视图选中项且静默失败**（hr 非 S_OK /
        /// count=0，无异常无日志），导致"单击选中子文件夹"永远落到"未选文件 → 加父目录"。
        /// 改用 IFileDialog.GetCurrentSelection() —— 对话框打开期间有效、文件模式同样可用；
        /// GetSelectedItems() 保留作兜底（兼容将来可能的 FOS_PICKFOLDERS 调用方）。
        /// 两条路径的 HRESULT 都写日志，便于下次一眼定位走丢在哪一层。
        /// </summary>
        private bool TryReadSelectedPath(out string? picked, out bool isFolder)
        {
            picked = null;
            isFolder = false;

            // ① 首选 GetCurrentSelection（文件模式可用）
            IShellItem? item = null;
            int hr = S_FALSE;
            try
            {
                hr = _dialog.GetCurrentSelection(out item);
                if (hr == S_OK && item is not null)
                {
                    picked = TryGetPath(item);
                    if (!string.IsNullOrEmpty(picked))
                    {
                        isFolder = Directory.Exists(picked);
                        _log?.Invoke($"[添加图标] GetCurrentSelection → {picked}（{(isFolder ? "文件夹" : "文件")}）");
                        return true;
                    }
                }
                _log?.Invoke($"[添加图标] GetCurrentSelection 无选中项 hr=0x{hr:X8}");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"!! [添加图标] GetCurrentSelection 异常：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                Release(item);
            }

            // ② 兜底 GetSelectedItems（文件夹选择模式下有效）
            IShellItemArray? array = null;
            try
            {
                hr = _dialog.GetSelectedItems(out array);
                if (hr == S_OK && array is not null
                    && array.GetCount(out var count) == S_OK && count == 1
                    && array.GetItemAt(0, out var selected) == S_OK && selected is not null)
                {
                    try { picked = TryGetPath(selected); }
                    finally { Release(selected); }
                    if (!string.IsNullOrEmpty(picked))
                    {
                        isFolder = Directory.Exists(picked);
                        _log?.Invoke($"[添加图标] GetSelectedItems 兜底 → {picked}（{(isFolder ? "文件夹" : "文件")}）");
                        return true;
                    }
                }
                else
                {
                    _log?.Invoke($"[添加图标] GetSelectedItems 无有效选中项 hr=0x{hr:X8}");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"!! [添加图标] GetSelectedItems 兜底异常：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                Release(array);
            }
            return false;
        }

        /// <summary>返回 true 表示这一下由我们处理掉了（已记下目标并关窗）</summary>
        private bool TryTakeOver(IntPtr hWnd)
        {
            // ---- ① 先读当前选中项（BUG-0038：GetCurrentSelection 优先）----
            // 选中项是文件夹 → 加该文件夹本身；多选时取焦点项（单个），绝不回退成加父目录。
            if (TryReadSelectedPath(out var picked, out var isFolder)
                && !string.IsNullOrEmpty(picked) && isFolder)
            {
                _sink.RememberFolder(_dialog);
                if (_sink.CommitPath(picked))
                {
                    _log?.Invoke($"[添加图标] 选中文件夹 → 添加该文件夹：{picked}");
                    NativeMethods.PostMessage(hWnd, (uint)NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return true;
                }
            }

            // ---- ② 文件名框有内容（用户选了文件或手输了路径）→ 交回 shell 走 OnFileOk ----
            if (NativeMethods.FileNameTextLength(hWnd) > 0) return false;

            // ---- ③ 无选中项、文件名为空 → 当前目录 ----
            _sink.RememberFolder(_dialog);
            string? path = null;
            try
            {
                if (_dialog.GetFolder(out var folder) == S_OK && folder is not null)
                {
                    try { path = TryGetPath(folder); }
                    finally { Release(folder); }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"!! [添加图标] 取当前目录失败：{ex.GetType().Name} {ex.Message}");
                return false;
            }

            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
            if (!_sink.CommitPath(path)) return false;
            _log?.Invoke($"[添加图标] 未选文件 → 添加当前文件夹：{path}");

            // 目标已经记下，关窗即可；Show 看到 hr=cancelled 也不会当成"用户取消"
            NativeMethods.PostMessage(hWnd, (uint)NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return true;
        }

        public void Dispose()
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                // 对话框关掉后窗口已经销毁，这里只是兜一层：窗口还在、且当前 WndProc 仍是
                // 我们装的那个，才还原成原来的 —— 否则会把别人装的钩子冲掉。
                if (NativeMethods.IsWindow(_hwnd))
                {
                    var fn = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_proc);
                    if (NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWLP_WNDPROC) == fn)
                    {
                        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWLP_WNDPROC, _oldProc);
                    }
                }
            }
            catch { /* 窗口已销毁 */ }
            _hwnd = IntPtr.Zero;
        }
    }

    // ---------------- 前台看护 ----------------

    /// <summary>
    /// v3.0.1 真机发现：启动台是 Topmost 全屏窗，原生对话框抢前台失败时会被压在下面 ——
    /// 用户看得见按钮却点不到（点击落到网格上，还会被"单击空白处隐藏"吃掉，对话框随即以
    /// hr=0x800704C7 取消）。这里起一条几十毫秒的看护线程，对话框一出现就把它提为置顶，
    /// 关掉即结束（最多看护 4 秒，不常驻、不占 UI 线程）。
    /// </summary>
    private sealed class ForegroundNudge : IDisposable
    {
        private readonly ManualResetEventSlim _stop = new(false);
        private Thread? _thread;

        public static ForegroundNudge Start(IntPtr owner, Action<string>? log, OkFallback? okFallback)
        {
            var nudge = new ForegroundNudge();
            nudge._thread = new Thread(() => nudge.Run(owner, log, okFallback))
            {
                IsBackground = true,
                Name = "DialogNudge"
            };
            nudge._thread.Start();
            return nudge;
        }

        private void Run(IntPtr owner, Action<string>? log, OkFallback? okFallback)
        {
            var deadline = Environment.TickCount64 + 4000;
            while (!_stop.IsSet && Environment.TickCount64 < deadline)
            {
                var dlg = NativeMethods.FindOwnedDialog(owner);
                if (dlg != IntPtr.Zero)
                {
                    try
                    {
                        NativeMethods.SetWindowPos(dlg, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
                        NativeMethods.SetForegroundWindow(dlg);
                        log?.Invoke($"[添加图标] 对话框已提到前台 hwnd=0x{dlg.ToInt64():X}");
                    }
                    catch (Exception ex)
                    {
                        // 提不上来也不阻塞用户：对话框还在，只是可能被压一次
                        log?.Invoke($"!! [添加图标] 提前台失败：{ex.GetType().Name} {ex.Message}");
                    }
                    // 顺手把主按钮接管装上（见 OkFallback 注释：空文件名时 shell 会吞掉 IDOK）
                    okFallback?.Install(dlg);
                    return;
                }
                _stop.Wait(50);
            }
        }

        public void Dispose()
        {
            try
            {
                _stop.Set();
                _thread?.Join(200);
            }
            catch
            {
                // 关窗竞态：忽略
            }
            finally
            {
                _stop.Dispose();
            }
        }
    }

    // ---------------- 宿主 ----------------

    /// <summary>
    /// 弹出对话框并返回结果。COM 起不来（极老系统 / 被安全软件拦）时抛异常，
    /// 由调用方降级到普通打开对话框。
    /// <paramref name="startFolder"/> 是 P-01「重新选择」要恢复的上次目录。
    /// </summary>
    public static AddOutcome Show(IntPtr owner, AddIconTexts texts,
        DuplicateProbe probe, Action<string>? log = null, string? startFolder = null)
    {
        object? rcw = null;
        IFileOpenDialog? dialog = null;
        uint cookie = 0;
        var advised = false;
        Sink? sink = null;
        ForegroundNudge? nudge = null;
        OkFallback? okFallback = null;
        try
        {
            rcw = new FileOpenDialogRCW();
            dialog = (IFileOpenDialog)rcw;

            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST
                | FOS_NOCHANGEDIR | FOS_DONTADDTORECENT);
            dialog.SetTitle(texts.Title);
            dialog.SetOkButtonLabel(texts.OkLabel);
            ApplyFilter(dialog, texts.FilterName, texts.FilterSpec);

            // P-05：对话框底部不再加任何说明文字。选中项就是目标、未选中就是当前目录，
            // 这本身就是 Windows 文件对话框的直觉，无需文字解释。
            // P-01：「重新选择」回到上次目录。
            if (!string.IsNullOrEmpty(startFolder)) TrySetFolder(dialog, startFolder, log);

            sink = new Sink(probe, log);
            if (dialog.Advise(sink, out cookie) == S_OK)
            {
                advised = true;
            }
            else
            {
                // 没有事件 → 查重与"添加文件夹"都收不到回调，属于不可用状态
                log?.Invoke("!! [添加图标] Advise 失败：对话框事件未接上，降级到普通打开对话框");
                throw new InvalidOperationException("IFileDialog.Advise failed");
            }

            // 先挂看护再 Show：对话框一出现就被提为置顶，否则会被 Topmost 主窗压在下面；
            // 同一趟里把主按钮接管装上（空文件名 = 加当前文件夹 / 选中文件夹 = 加该文件夹）。
            okFallback = new OkFallback(dialog, sink, log);
            nudge = ForegroundNudge.Start(owner, log, okFallback);
            var hr = dialog.Show(owner);
            log?.Invoke($"[添加图标] 对话框返回 hr=0x{hr:X8}");
            // 主按钮接管时是我们自己 PostMessage(WM_CLOSE) 关的窗，hr 同样是"取消"，
            // 所以要优先看 sink 里记下的目标，而不是 hr。
            if (sink.DuplicateTarget.Length > 0)
            {
                return new AddOutcome(AddOutcomeKind.Duplicate, sink.DuplicateTarget,
                    Page: sink.DuplicatePage, Name: sink.DuplicateName, LastFolder: sink.LastFolder);
            }
            if (sink.OkTarget.Length > 0)
            {
                return new AddOutcome(AddOutcomeKind.Add, sink.OkTarget, sink.OkIsFolder, sink.OkLnk,
                    LastFolder: sink.LastFolder);
            }
            return new AddOutcome(AddOutcomeKind.Cancel, LastFolder: sink.LastFolder);
        }
        finally
        {
            okFallback?.Dispose();
            nudge?.Dispose();
            if (advised && dialog is not null)
            {
                try { dialog.Unadvise(cookie); } catch { /* 已关闭时反注册可能失败 */ }
            }
            Release(sink);
            Release(dialog);
            Release(rcw);
        }
    }

    /// <summary>P-01「重新选择」：把对话框的起始目录设回上次所在目录（失败不阻塞）</summary>
    private static void TrySetFolder(IFileDialog dialog, string folder, Action<string>? log)
    {
        IShellItem? item = null;
        try
        {
            if (!Directory.Exists(folder)) return;
            // IID_IShellItem = 43826D1E-E718-42EE-BC55-A1E261C37BFE
            NativeMethods.SHCreateItemFromParsingNameAsShellItem(
                folder, IntPtr.Zero,
                new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), out item);
            if (item is null) return;
            dialog.SetFolder(item);
            log?.Invoke($"[添加图标] 重新选择：回到上次目录 {folder}");
        }
        catch (Exception ex)
        {
            log?.Invoke($"!! [添加图标] 恢复上次目录失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Release(item);
        }
    }

    /// <summary>过滤器：文件区只列可添加的应用；文件夹不受过滤器影响，照常显示与导航</summary>
    private static void ApplyFilter(IFileDialog dialog, string name, string spec)
    {
        var size = Marshal.SizeOf<COMDLG_FILTERSPEC>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            var item = new COMDLG_FILTERSPEC { pszName = name, pszSpec = spec };
            Marshal.StructureToPtr(item, ptr, false);
            dialog.SetFileTypes(1, ptr);
        }
        finally
        {
            try { Marshal.DestroyStructure<COMDLG_FILTERSPEC>(ptr); } catch { /* 字符串已由 CLR 分配 */ }
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>自检用：不弹窗，只验证 COM 链路（类厂 → 接口 → 自定义控件 → 事件挂接）能走通</summary>
    /// <remarks>P-05 之后产品对话框不再 AddText；这里保留一次 AddText 仅为验证
    /// <see cref="IFileDialogCustomize"/> vtable 第 9/10 槽（BUG-0025 的回归证据），不显示给用户。</remarks>
    public static string ProbeCom(Func<string, bool> probeStub, AddIconTexts texts)
    {
        object? rcw = null;
        IFileOpenDialog? dialog = null;
        uint cookie = 0;
        Sink? sink = null;
        try
        {
            rcw = new FileOpenDialogRCW();
            dialog = (IFileOpenDialog)rcw;
            dialog.GetOptions(out var options);
            var hrOpt = dialog.SetOptions(options | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
            var hrTitle = dialog.SetTitle(texts.Title);
            ApplyFilter(dialog, texts.FilterName, texts.FilterSpec);

            var customize = (IFileDialogCustomize)rcw;
            var hrHint = customize.AddText(HintId, "self-test");
            var hrLabel = customize.SetControlLabel(HintId, "self-test");

            // BUG-0038：验证 GetCurrentSelection 的 vtable 槽位可用（P1 修复的核心 API）。
            // 对话框未 Show 时 GetCurrentSelection 返回当前文件夹 —— 只要 hr=S_OK 且能取出
            // 一个 shell item，就证明第 12 槽没错位、文件模式下可调用（换 GetSelectedItems 无效的根因）。
            var hrSel = S_FALSE;
            IShellItem? selItem = null;
            try
            {
                hrSel = dialog.GetCurrentSelection(out selItem);
            }
            catch (Exception ex)
            {
                hrSel = unchecked((int)0x80004002); // 用 E_NOINTERFACE 当"槽位错位"的哨兵
                _ = ex;
            }
            finally
            {
                Release(selItem);
            }

            sink = new Sink((string t, out int p) => { p = 1; return probeStub(t); }, null);
            var hrAdvise = dialog.Advise(sink, out cookie);
            if (hrAdvise == S_OK)
            {
                try { dialog.Unadvise(cookie); } catch { /* ignore */ }
                cookie = 0;
            }

            return $"options=0x{hrOpt:X8} title=0x{hrTitle:X8} hint=0x{hrHint:X8} "
                 + $"label=0x{hrLabel:X8} advise=0x{hrAdvise:X8} sel=0x{hrSel:X8}";
        }
        finally
        {
            Release(sink);
            Release(dialog);
            Release(rcw);
        }
    }
}
