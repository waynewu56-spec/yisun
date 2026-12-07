using System.Runtime.InteropServices;

namespace LaunchDeck.Services;

/// <summary>
/// v3.0.0（需求① FR-M01/M03/M04）：一块显示器的物理几何与缩放。
///
/// 全部是**物理像素**（虚拟桌面坐标系），DIP 只作为派生属性给出 ——
/// 这是本需求最容易踩的坑：WPF 的 Left/Top/Width/Height 是 DIP，
/// 而 EnumDisplayMonitors 给的 rcMonitor 是物理像素，两者不能混用。
/// </summary>
public readonly record struct MonitorInfo(
    int Index, string Device, bool Primary, int X, int Y, int Width, int Height, double Scale)
{
    /// <summary>该屏的 DIP 宽度（WPF 布局求解输入）</summary>
    public double DipW => Scale > 0 ? Width / Scale : Width;

    /// <summary>该屏的 DIP 高度</summary>
    public double DipH => Scale > 0 ? Height / Scale : Height;

    public int Right => X + Width;
    public int Bottom => Y + Height;

    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;

    /// <summary>日志用的一句话描述</summary>
    public string Describe()
        => $"#{Index} {Device} {Width}x{Height}@{Scale * 100:0}%{(Primary ? " 主屏" : "")} @({X},{Y})";
}

/// <summary>
/// v3.0.0（需求①）：多显示器枚举 + 目标屏解析。
///
/// 放在 Services 且**不引用 WPF**，这样 ContractTests 里可以对着固定输入跑纯函数
/// （<see cref="FromPoint"/> / <see cref="Resolve"/> / <see cref="NormalizeChoice"/>），
/// 不需要真实多屏环境也能覆盖"鼠标在哪块屏 → 唤起哪块屏"的判定。
/// </summary>
public static class ScreenTarget
{
    /// <summary>配置值：跟随鼠标所在屏（默认，M-A 定稿）</summary>
    public const string FollowMouse = "mouse";

    /// <summary>配置值：不再提示多屏引导（等价于继续跟随鼠标，但不再弹卡片）</summary>
    public const string ChoiceNever = "never";

    // ---------------- Win32 ----------------

    private const int MONITORINFOF_PRIMARY = 0x00000001;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int CCHDEVICENAME = 32;
    private const int MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHDEVICENAME)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    // ---------------- 枚举 ----------------

    /// <summary>
    /// 枚举所有显示器，编号 1..N：**主屏固定为 1 号**，其余按「上→下、左→右」排序。
    ///
    /// 为什么主屏必须排第一：设置页写的是「固定到屏幕 1」，用户心里的 1 号就是主屏；
    /// 而且固定的序号要跨会话稳定，不能因为显示器枚举顺序（驱动无关但平台未保证）而漂移。
    /// 枚举失败（远程桌面/异常会话）返回空表，调用方走单屏兜底。
    /// </summary>
    public static List<MonitorInfo> Enumerate()
    {
        var raw = new List<(RECT Rc, string Dev, bool Primary, double Scale)>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
            {
                var info = new MONITORINFOEXW
                {
                    cbSize = Marshal.SizeOf<MONITORINFOEXW>(),
                    szDevice = ""
                };
                if (!GetMonitorInfoW(hMon, ref info)) return true; // 单块屏取不到就跳过，不影响其它屏

                var scale = 1.0;
                try
                {
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX >= 72)
                    {
                        scale = dpiX / 96.0;
                    }
                }
                catch
                {
                    // Win7 / 极老系统没有 shcore：按 100% 处理，几何仍然正确
                }

                raw.Add((info.rcMonitor, info.szDevice ?? "", (info.dwFlags & MONITORINFOF_PRIMARY) != 0, scale));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            return new List<MonitorInfo>();
        }

        if (raw.Count == 0) return new List<MonitorInfo>();

        // 主屏优先，其余从上到下、从左到右（上下叠放时会得到"主屏 = 1、副屏 = 2"的直觉编号）
        var ordered = raw
            .OrderByDescending(x => x.Primary)
            .ThenBy(x => x.Rc.Top)
            .ThenBy(x => x.Rc.Left)
            .ToList();

        var list = new List<MonitorInfo>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var (rc, dev, primary, scale) = ordered[i];
            list.Add(new MonitorInfo(i + 1, dev, primary, rc.Left, rc.Top,
                Math.Max(1, rc.Right - rc.Left), Math.Max(1, rc.Bottom - rc.Top), scale));
        }
        return list;
    }

    /// <summary>鼠标当前位置（虚拟桌面物理像素）</summary>
    public static (int X, int Y) CursorPx()
    {
        try
        {
            return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>主屏；没有标记主屏时取第一块</summary>
    public static MonitorInfo? Primary(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) return null;
        foreach (var m in monitors)
        {
            if (m.Primary) return m;
        }
        return monitors[0];
    }

    /// <summary>
    /// 点所在的屏；不在任何屏内（负坐标缝隙、虚拟桌面边界外）时返回**最近**的一块 ——
    /// 等价于系统 MonitorFromPoint(MONITOR_DEFAULTTONEAREST) 的语义。
    /// 纯函数，方便单测。
    /// </summary>
    public static MonitorInfo? FromPoint(IReadOnlyList<MonitorInfo> monitors, int x, int y)
    {
        if (monitors.Count == 0) return null;
        foreach (var m in monitors)
        {
            if (m.Contains(x, y)) return m;
        }

        // 点到矩形的距离（dx/dy 分别取到最近的边的距离，屏外为正值）
        MonitorInfo best = monitors[0];
        var bestDist = double.MaxValue;
        foreach (var m in monitors)
        {
            var dx = x < m.X ? m.X - x : (x >= m.Right ? x - m.Right + 1 : 0);
            var dy = y < m.Y ? m.Y - y : (y >= m.Bottom ? y - m.Bottom + 1 : 0);
            var dist = (double)dx * dx + (double)dy * dy;
            if (dist >= bestDist) continue;
            bestDist = dist;
            best = m;
        }
        return best;
    }

    /// <summary>
    /// 按配置解出本次唤起的目标屏。
    /// <paramref name="fellBack"/> = true 表示"用户固定了第 N 屏，但这台机器上已经没有第 N 屏"
    /// —— 只有这种情况才回落到主屏并弹一次性 toast（FR-M07 / AC-M5）。
    /// </summary>
    public static MonitorInfo? Resolve(string? choice, IReadOnlyList<MonitorInfo> monitors,
        int cursorX, int cursorY, out bool fellBack)
    {
        fellBack = false;
        if (monitors.Count == 0) return null;

        var normalized = NormalizeChoice(choice);
        if (normalized == FollowMouse)
        {
            return FromPoint(monitors, cursorX, cursorY) ?? Primary(monitors);
        }

        if (TryParseIndex(normalized, out var index))
        {
            foreach (var m in monitors)
            {
                if (m.Index == index) return m;
            }
            // 固定的屏被拔掉了：回落主屏 + 提示一次
            fellBack = true;
            return Primary(monitors);
        }

        return FromPoint(monitors, cursorX, cursorY) ?? Primary(monitors);
    }

    /// <summary>解析「固定第 N 屏」；只认 1..9（再多屏也用不到两位数）</summary>
    public static bool TryParseIndex(string? choice, out int index)
    {
        index = 0;
        if (string.IsNullOrWhiteSpace(choice)) return false;
        if (!int.TryParse(choice.Trim(), out var n)) return false;
        if (n < 1 || n > 9) return false;
        index = n;
        return true;
    }

    /// <summary>把配置值规范化：非法值一律落回"跟随鼠标"，保证运行期只有两种形态</summary>
    public static string NormalizeChoice(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return FollowMouse;
        var trimmed = choice.Trim().ToLowerInvariant();
        if (trimmed == FollowMouse || trimmed == ChoiceNever) return FollowMouse;
        return TryParseIndex(trimmed, out var idx) ? idx.ToString() : FollowMouse;
    }

    /// <summary>
    /// 屏幕配置指纹：屏数 / 每块屏的几何与缩放。用来判断"屏幕配置变了没有"，
    /// 变了才允许再弹一次多屏引导（FR-M02 / AC-M3）。
    /// </summary>
    public static string Signature(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0) return "";
        var parts = new List<string>(monitors.Count);
        foreach (var m in monitors)
        {
            parts.Add($"{m.X},{m.Y},{m.Width}x{m.Height}@{m.Scale:0.##}");
        }
        return string.Join(";", parts);
    }
}
