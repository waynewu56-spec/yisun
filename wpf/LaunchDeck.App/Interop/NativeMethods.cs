using System.Runtime.InteropServices;
using System.Text;

namespace LaunchDeck.Interop;

internal static class NativeMethods
{
    // ---------- 全局热键 ----------
    public const int WM_HOTKEY = 0x0312;
    /// <summary>触控板双指左右滑 / 横向滚轮（WPF 不转发，需窗口钩子处理）</summary>
    public const int WM_MOUSEHWHEEL = 0x020E;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_NOREPEAT = 0x4000;
    public const uint VK_TAB = 0x09;
    public const uint VK_SPACE = 0x20;

    // ---------- 内存 ----------

    /// <summary>v2.7.1（E-05）：把工作集交还系统（等价任务管理器里"清空工作集"）。
    /// 传 -1 / -1 由系统决定大小；只在后台空闲时调用一次，避免唤起瞬间大量缺页。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSize(
        IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    /// <summary>配合 SetProcessWorkingSetSize 的 -1 语义（(SIZE_T)-1）</summary>
    public static readonly IntPtr WorkingSetDefault = new(-1);

    /// <summary>v2.7.1：清空工作集；失败只返回 false，调用方记日志不抛。
    /// 传 -1/-1 会"能清多少清多少"（实测 WS 334MB→20MB），但下次唤起要软缺页 +12ms；
    /// 传一个下限则保留这段常驻页，软缺页少一半 —— 本版用后者（64MB 下限）。</summary>
    public static bool TrimWorkingSet(IntPtr hProcess, long minBytes = 0, long maxBytes = 0)
    {
        try
        {
            if (minBytes <= 0 && maxBytes <= 0)
                return SetProcessWorkingSetSize(hProcess, WorkingSetDefault, WorkingSetDefault);
            return SetProcessWorkingSetSize(hProcess, new IntPtr(minBytes), new IntPtr(maxBytes));
        }
        catch { return false; }
    }

    // ---------- 窗口消息（DPI/显示器变化、鼠标） ----------
    public const int WM_DPICHANGED = 0x02E0;
    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;

    // ---------- 全屏应用检测（BUG-002） ----------
    public enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE state);

    /// <summary>前台是否为全屏独占应用（游戏/全屏视频）：QUNS_BUSY 或 D3D 全屏</summary>
    public static bool IsFullscreenAppForeground()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) != 0) return false;
            return state is QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                or QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN;
        }
        catch
        {
            return false;
        }
    }

    // ---------- 前台窗口焦点归还（BUG-003） ----------
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    // ---------- DWM 合成状态（BUG-010 黑底检测前置条件） ----------
    [DllImport("dwmapi.dll")]
    public static extern int DwmIsCompositionEnabled(out bool enabled);

    public static bool IsCompositionEnabled()
    {
        try
        {
            return DwmIsCompositionEnabled(out var on) == 0 && on;
        }
        catch
        {
            return false;
        }
    }

    // ---------- 低层鼠标钩子（BUG-001 热角 / 中键双击；不轮询，空闲零开销） ----------
    public const int WH_MOUSE_LL = 14;
    public const int HC_ACTION = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // ---------- 亚克力/模糊背景（DWM 合成，避免分层窗口的软件渲染开销） ----------
    public const int WCA_ACCENT_POLICY = 19;
    public const int ACCENT_ENABLE_BLURBEHIND = 3;
    public const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    // ---------- Win11 系统背板（DWMWA_SYSTEMBACKDROP_TYPE，26xxx 新版本上 accent 亚克力已不可靠） ----------
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE); // 不画边框
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    public const int DWMSBT_NONE = 1;           // 关闭背板（卸载材质）
    public const int DWMSBT_TRANSIENTWINDOW = 3; // 亚克力背板

    // 弹出菜单（ContextMenu 是独立 HWND）在主窗口 Topmost 之上时必须自己置顶，否则被图块盖住
    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);
    public static readonly IntPtr HWND_TOP = new(0);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOOWNERZORDER = 0x0200;
    public const uint SWP_SHOWWINDOW = 0x0040;

    // ---------- v3.0.1：把原生模态对话框从置顶主窗下面捞出来 ----------
    // 启动台是 Topmost 全屏窗（MainWindow.xaml 里写死 Topmost="True"）。原生 #32770 文件对话框
    // 抢前台失败时会被压在下面：用户看得到按钮却点不到，鼠标点击落到启动台网格上。
    // 这里的做法是"先降主窗置顶，再把对话框提到前台"，两条都做才稳。

    public const uint GW_OWNER = 4;

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    public delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    /// <summary>找出属于当前进程、owner 为主窗的 #32770 模态对话框（找不到返回 Zero）</summary>
    public static IntPtr FindOwnedDialog(IntPtr owner)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != owner) return true;
            var sb = new StringBuilder(64);
            if (GetClassName(hwnd, sb, sb.Capacity) == 0) return true;
            if (!string.Equals(sb.ToString(), "#32770", StringComparison.OrdinalIgnoreCase)) return true;
            found = hwnd;
            return false; // 找到就停
        }, IntPtr.Zero);
        return found;
    }

    // ---------- v3.0.1：给原生对话框的主按钮补一条自己的处理路径 ----------
    // 原生「打开」对话框在文件名为空时点主按钮，shell 内部直接 return —— 既不关窗也不发
    // OnFileOk，导致「不选中 = 添加当前文件夹」这条无法实现。这里用 comctl32 的子类化
    // 抢在 shell 前面处理 WM_COMMAND/IDOK：文件名空 → 由我们接管。

    public const int WM_COMMAND = 0x0111;
    public const int WM_CLOSE = 0x0010;
    public const int IDOK = 1;
    public const int BN_CLICKED = 0;

    public delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass);

    [DllImport("comctl32.dll")]
    public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    // SetWindowSubclass 在 WPF 进程里会返回 FALSE（comctl32 未初始化，err=0），
    // 所以老实走 SetWindowLongPtr 换 WndProc 这条老路。
    public const int GWLP_WNDPROC = -4;

    public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    public static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>原生文件对话框的「文件名」输入框 ID（cmb13）</summary>
    public const int FileNameEditId = 1148;

    /// <summary>在 parent 下按窗口类名找第一个子窗口（找不到返回 Zero）</summary>
    public static IntPtr FindChildByClass(IntPtr parent, string className)
    {
        var found = IntPtr.Zero;
        EnumChildWindows(parent, (hwnd, _) =>
        {
            var sb = new StringBuilder(64);
            if (GetClassName(hwnd, sb, sb.Capacity) == 0) return true;
            if (!string.Equals(sb.ToString(), className, StringComparison.OrdinalIgnoreCase)) return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 「文件名」框里的文字长度。cmb13 是 ComboBoxEx，文本有时落在它的子 Edit 上，
    /// 两处都要看 —— 判错会让我们把"用户明明选了文件"误当成"什么都没选"。
    /// </summary>
    public static int FileNameTextLength(IntPtr hDlg)
    {
        var cmb = GetDlgItem(hDlg, FileNameEditId);
        if (cmb == IntPtr.Zero) return 0;
        var n = GetWindowTextLength(cmb);
        if (n > 0) return n;
        var edit = FindChildByClass(cmb, "Edit");
        return edit == IntPtr.Zero ? 0 : GetWindowTextLength(edit);
    }

    /// <summary>v3.0.0（多屏）：取窗口在虚拟桌面里的**物理像素**矩形。
    /// 混合 DPI 下 WPF 的 Left/Top/Width 是 DIP，跨屏后不可直接比对，必须回读真实像素做吸附校正。</summary>
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>阻塞到下一帧合成完成（最多约 16ms）。改背板材质前先 flush，
    /// 保证 DWM 已经出过一帧，不会被"合成前设置"丢弃</summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    // ---------- 显示器刷新率（NFR-11a 度量有效性：fps > 刷新率×1.05 判无效） ----------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    public const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODEW devMode);

    /// <summary>当前主显示器刷新率（Hz）；取不到返回 0（探针按"无法判定"处理）</summary>
    public static int GetRefreshRate()
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            return EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) ? (int)dm.dmDisplayFrequency : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref RECT margins);

    /// <summary>尝试启用 Win11 亚克力系统背板；成功返回 true。失败时调用方回退 accent 档。</summary>
    public static bool TryApplySystemBackdrop(IntPtr hwnd)
    {
        try
        {
            var dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // BUG-060：DWM 对"相同值重设"判定为无变化，窗口显隐/休眠唤醒后材质失效（表现为
            // 整块均匀灰）时直接重设 ACRYLIC 是无效的 —— 必须先置 NONE 卸载旧材质，
            // 再设 ACRYLIC 才会重新加载模糊。首次应用多这一步也无副作用。
            var off = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref off, sizeof(int));

            var backdrop = DWMSBT_TRANSIENTWINDOW;
            if (DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) != 0)
            {
                return false;
            }

            // 关键：只设 SYSTEMBACKDROP_TYPE 而不把玻璃框扩到整个客户区，背板会被窗口自己的
            // 底色完全盖住（用户看到的就是"亚克力没生效，还是深色背景"）。
            // 扩展成 -1 后客户区成为 DWM 合成区，WPF 的透明背景才能真正透出背板模糊。
            ExtendFrameToClient(hwnd);

            // 扩展玻璃框会在内容边缘留 1px 描边，用"不画边框"消掉
            var none = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把玻璃框扩展到整个客户区（DWM 背板/Mica/亚克力的前置条件）</summary>
    public static void ExtendFrameToClient(IntPtr hwnd)
    {
        var margins = new RECT { Left = -1, Top = -1, Right = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    public static void ApplyAcrylic(IntPtr hwnd, int gradientColor)
    {
        var policy = new AccentPolicy
        {
            AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            GradientColor = gradientColor
        };
        var size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // ---------- 图标提取：IShellItemImageFactory ----------
    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx;
        public int cy;
    }

    public const int SIIGBF_ICONONLY = 0x00000004;

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    public static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    /// <summary>
    /// v3.0.1 首发前修正（P-01）：确认卡片上的「重新选择」要把原生对话框的起始目录
    /// 设回本次最后所在目录。<c>IFileDialog.SetFolder</c> 收的是 <c>IShellItem</c>，而上面那个
    /// 重载按 riid 只给 <c>IShellItemImageFactory</c> —— 同一个 Win32 API 按 riid 返回不同接口，
    /// 所以这里单独声明一份 out IShellItem 的签名（IID_IShellItem = 43826D1E-...）。
    /// </summary>
    /// <remarks>
    /// BUG-0039：shell32.dll 的真实导出名只有 SHCreateItemFromParsingName（同一 API 按 riid
    /// 返回不同接口），不存在 SHCreateItemFromParsingNameAsShellItem。不指定 EntryPoint 时
    /// CLR 用方法名当导出名，抛 EntryPointNotFoundException。签名不动，仅指定真实导出名。
    /// </remarks>
    [DllImport("shell32.dll", EntryPoint = "SHCreateItemFromParsingName", CharSet = CharSet.Unicode, PreserveSig = false)]
    public static extern void SHCreateItemFromParsingNameAsShellItem(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out FileDialogNative.IShellItem ppv);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    /// <summary>BUG-073：直接取 exe/dll 资源里的指定尺寸图标（Shell 对部分快捷方式只给 32px，
    /// 放大到 240px 会糊成一团）。返回取到的图标数（0 = 没有该尺寸资源）。</summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint PrivateExtractIcons(
        string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    // ---------- UWP 启动：ApplicationActivationManager ----------
    [ComImport]
    [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([In] string appUserModelId, [In] string arguments, [In] int options, [Out] out uint processId);

        [PreserveSig]
        int ActivateForFile([In] string appUserModelId, IntPtr file, [In] string verb, [Out] out uint processId);

        [PreserveSig]
        int ActivateForProtocol([In] string appUserModelId, IntPtr shellItemArray, [Out] out uint processId);
    }

    /// <summary>按 AUMID 激活 UWP 应用（同步，无需打包调用方）</summary>
    public static void ActivateUwp(string aumid)
    {
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
        var mgr = (IApplicationActivationManager)Activator.CreateInstance(type!)!;
        try
        {
            Marshal.ThrowExceptionForHR(mgr.ActivateApplication(aumid, string.Empty, 0, out _));
        }
        finally
        {
            Marshal.ReleaseComObject(mgr);
        }
    }

    // ---------- .lnk 解析 ----------
    public const uint SLGP_RAWPATH = 0x00000004;

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    public class ShellLinkCoClass
    {
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        [PreserveSig]
        int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        [PreserveSig]
        int Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, bool fRemember);
        [PreserveSig]
        int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
