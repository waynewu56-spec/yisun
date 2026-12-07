using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
// UseWindowsForms 的隐式 using 会带进 System.Drawing.Color；Window 自身又有 HorizontalAlignment/VerticalAlignment 属性
using Color = System.Windows.Media.Color;
using LaunchDeck.Interop;
using LaunchDeck.Services;
// UseWindowsForms 会把 System.Windows.Forms 带进隐式 using，这里显式消歧
using Button = System.Windows.Controls.Button;

namespace LaunchDeck;

/// <summary>
/// v3.0.0（需求① M-01~M-03）：多显示器唤起。
///
/// 老实现的根因不是"选不到副屏"，而是**整条链路没有屏幕概念**：
/// FitToScreen 写死主屏尺寸 + Left/Top=0、ScreenDip 回退主屏参数、快照抓整块虚拟桌面。
/// 这里把"目标屏"变成一个显式对象（<see cref="_activeMonitor"/>），
/// 窗口几何、布局求解、背景快照三处都从它取值。
///
/// 三条硬约束：
///   ① **单屏零变化**：枚举失败 / 只有一块屏时走 <see cref="FitToPrimaryLegacy"/>，
///      与 v2.9.1 的实现逐行一致（FR-M10 / AC-M8）。
///   ② **混合 DPI 必须两段式定位**：先写 DIP 属性让 WPF 同步 DpiScale，
///      再用 SetWindowPos 按物理像素精确重钉 —— 只做前者，跨屏第一次必然偏一截。
///   ③ WM_DPICHANGED **不收起**窗口（只重吸附），WM_DISPLAYCHANGE 才收起重算，
///      否则用户会看到网格无端闪一下。
/// </summary>
public partial class MainWindow
{
    /// <summary>本次唤起实际铺的那块屏（null = 没有屏信息，走老路径）</summary>
    private MonitorInfo? _activeMonitor;

    /// <summary>本次唤起是否因"固定的屏不在了"回落主屏（要在 Show 之后弹 toast，窗口没显示时弹了看不见）</summary>
    private bool _wakeFellBack;
    private MonitorInfo? _wakeFallback;

    /// <summary>主窗口开着模态对话框（添加图标 / 失效确认）时不要因为失焦而自动隐藏</summary>
    private bool _modalDialogOpen;

    /// <summary>吸附重钉已排队（DpiChanged 与 Show 都会触发，去重避免同帧多次 SetWindowPos）</summary>
    private bool _reassertQueued;

    /// <summary>引导卡片当前对应的屏幕指纹（用户点选后写进 config，下次同指纹不再弹）</summary>
    private string _screenGuideSig = "";

    // ---------------- 对外（设置页） ----------------

    /// <summary>当前所有显示器（设置页「唤起屏幕」下拉用）</summary>
    public IReadOnlyList<MonitorInfo> Displays => ScreenTarget.Enumerate();

    /// <summary>当前生效的目标屏（实况条显示）</summary>
    public MonitorInfo? ActiveMonitor => _activeMonitor;

    /// <summary>配置里的唤起屏选择，已规范化（"mouse" 或 "1".."9"）</summary>
    public string WakeScreenChoice => ScreenTarget.NormalizeChoice(App.Config.WakeScreen);

    /// <summary>设置页切换唤起屏幕：落盘 + 立刻按新策略重铺（用户马上能看到效果）</summary>
    public void SetWakeScreen(string choice)
    {
        var normalized = ScreenTarget.NormalizeChoice(choice);
        if (string.Equals(App.Config.WakeScreen, normalized, StringComparison.Ordinal)) return;
        App.Config.WakeScreen = normalized;
        ConfigStore.Save(App.Config);
        LogLaunch($"[多屏] 用户切换唤起屏幕 → {normalized}");

        if (IsVisible)
        {
            FitToScreen();
            ComputeLayout(force: true);
            QueueReassert();
            if (_wakeFellBack) ConsumeScreenLostToast();
        }
        else
        {
            // 隐藏着就只重算目标屏，下次唤起自然落到新屏上
            ResolveTargetMonitor(out _, out _);
        }
    }

    // ---------------- 屏幕尺寸（布局求解输入） ----------------

    /// <summary>
    /// 布局求解用的 DIP 尺寸。
    /// 有目标屏就取**目标屏**的 DIP（混屏时不再拿主屏参数算副屏 —— M-04 的根因）；
    /// 没有屏信息（枚举失败 / 窗口还没起来）退回老口径。
    /// </summary>
    private (double W, double H) ScreenDipCore()
    {
        // --small 诊断模式：窗口就是 900×640，按整屏求解会让布局整体溢出，仍以实际窗口为准
        if (App.SmallMode && ActualWidth > 200 && ActualHeight > 200)
        {
            return (ActualWidth, ActualHeight);
        }
        if (_activeMonitor is { } m) return (m.DipW, m.DipH);
        return (ActualWidth > 200 ? ActualWidth : SystemParameters.PrimaryScreenWidth,
                ActualHeight > 200 ? ActualHeight : SystemParameters.PrimaryScreenHeight);
    }

    /// <summary>按配置解出目标屏；屏幕枚举为空时返回 null（调用方走单屏兜底）</summary>
    private MonitorInfo? ResolveTargetMonitor(out bool fellBack, out IReadOnlyList<MonitorInfo> monitors)
    {
        monitors = ScreenTarget.Enumerate();
        fellBack = false;
        if (monitors.Count == 0) return null;
        var (cx, cy) = ScreenTarget.CursorPx();
        return ScreenTarget.Resolve(App.Config.WakeScreen, monitors, cx, cy, out fellBack);
    }

    // ---------------- 窗口几何 ----------------

    /// <summary>
    /// 全屏窗口尺寸：铺满**目标屏**；--small 为居中小窗（居中于目标屏）。
    /// 单屏 / 枚举失败时走 <see cref="FitToPrimaryLegacy"/>，与 v2.9.1 完全一致。
    /// </summary>
    private void FitToScreen()
    {
        var target = ResolveTargetMonitor(out var fellBack, out var monitors);
        if (target is null)
        {
            _activeMonitor = null;
            FitToPrimaryLegacy();
            return;
        }

        _activeMonitor = target.Value;
        ApplyMonitorGeometry(target.Value, App.SmallMode);

        _wakeFellBack = fellBack;
        _wakeFallback = fellBack ? ScreenTarget.Primary(monitors) : null;
        if (fellBack)
        {
            LogLaunch($"[多屏] 固定的第 {ScreenTarget.NormalizeChoice(App.Config.WakeScreen)} 屏已不在 → "
                + $"回落主屏 #{_wakeFallback?.Index}（{target.Value.Describe()}）");
        }
    }

    /// <summary>v2.9.1 的老实现，原样保留：单屏与枚举失败时行为零变化（FR-M10）</summary>
    private void FitToPrimaryLegacy()
    {
        if (App.SmallMode)
        {
            Width = 900;
            Height = 640;
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = (SystemParameters.PrimaryScreenHeight - Height) / 2;
        }
        else
        {
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
        }
    }

    /// <summary>
    /// 两段式定位：
    ///   第一段写 DIP 属性（Left/Top/Width/Height）—— 让 WPF 把 DpiScale 切到目标屏；
    ///   第二段用 SetWindowPos 以**物理像素**把矩形钉死 ——
    /// 只做第一段的话，混合 DPI 下 WPF 用的还是"上一块屏"的缩放比，跨屏必然错一截（M-04 的真因）。
    /// </summary>
    private void ApplyMonitorGeometry(MonitorInfo m, bool small)
    {
        // WPF 的 Left/Top 是**绝对 DIP**（PerMonitorV2 下按窗口所在屏的缩放换算到物理像素），
        // 不是"目标屏内的相对原点"。原先这里在全屏分支写死 0、注释称"绝对位置交给第二段"，
        // 实测混合 DPI 双屏会与 SetWindowPos 反复互踢：
        //   SetWindowPos 钉到 (2880,0) → 跨屏触发 WM_DPICHANGED →
        //   WPF 拿 Left=0 把窗口拉回 (0,0)、并按旧的 2.0 倍放大成 3840x1950 → 再重钉 → …
        // 一秒刷几十行日志，最终停在主屏左上角（窗口尺寸对、位置错）。
        // 正确做法：按**目标屏自身**的缩放把物理原点换成 DIP。这样窗口落到目标屏、
        // DpiScale 切过来之后，WPF 用新缩放重放 Left/Top 恰好等于我们钉的物理矩形，收敛。
        var scale = m.Scale > 0 ? m.Scale : 1.0;
        var originX = m.X / scale;
        var originY = m.Y / scale;

        try
        {
            if (small)
            {
                var w = Math.Min(900, Math.Max(320, m.DipW));
                var h = Math.Min(640, Math.Max(240, m.DipH));
                Width = w;
                Height = h;
                Left = originX + (m.DipW - w) / 2;
                Top = originY + (m.DipH - h) / 2;
            }
            else
            {
                Left = originX;
                Top = originY;
                Width = m.DipW;
                Height = m.DipH;
            }
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [多屏] 设置窗口 DIP 尺寸失败：{ex.GetType().Name} {ex.Message}");
        }

        SnapToMonitor(m, small);
    }

    /// <summary>把窗口精确钉到目标屏矩形上（物理像素）。已经对齐就一个字节都不动。</summary>
    private void SnapToMonitor(MonitorInfo m, bool small)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            var wantW = small ? (int)Math.Round(Width * m.Scale) : m.Width;
            var wantH = small ? (int)Math.Round(Height * m.Scale) : m.Height;
            wantW = Math.Max(64, Math.Min(wantW, m.Width));
            wantH = Math.Max(64, Math.Min(wantH, m.Height));
            var wantX = small ? m.X + (m.Width - wantW) / 2 : m.X;
            var wantY = small ? m.Y + (m.Height - wantH) / 2 : m.Y;

            if (!NativeMethods.GetWindowRect(hwnd, out var rc)) return;
            if (Math.Abs(rc.Left - wantX) <= 1 && Math.Abs(rc.Top - wantY) <= 1
                && Math.Abs(rc.Right - rc.Left - wantW) <= 1 && Math.Abs(rc.Bottom - rc.Top - wantH) <= 1)
            {
                return; // 已经在位：不动，避免 DpiChanged ↔ SetWindowPos 互踢
            }

            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, wantX, wantY, wantW, wantH,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
            LogLaunch($"[多屏] 吸附重钉 → ({wantX},{wantY}) {wantW}x{wantH} @{m.Scale * 100:0}%"
                + $"（原 {rc.Left},{rc.Top} {rc.Right - rc.Left}x{rc.Bottom - rc.Top}）");
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [多屏] 吸附失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>把重吸附排到下一次 Loaded 优先级的空档（DpiChanged 回调里直接 SetWindowPos 会被 WPF 覆盖）</summary>
    private void QueueReassert()
    {
        if (_reassertQueued) return;
        _reassertQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            _reassertQueued = false;
            if (_activeMonitor is not { } m) return;
            SnapToMonitor(m, App.SmallMode);
        }));
    }

    // ---------------- 显示配置变化 ----------------

    /// <summary>
    /// WM_DPICHANGED / WM_DISPLAYCHANGE 的统一入口（替换原来 WndProc 里的两行内联处理）。
    ///
    /// DPI 变化 = 同一块屏换了缩放：**不收起**窗口，只重吸附 + 重算（收起会让用户看到闪一下）；
    /// 显示器拓扑变化 = 插拔/换主屏：收起 → 重新解目标屏 → 重算 → 允许再弹一次引导。
    /// </summary>
    private void OnDisplayChanged(bool dpiChanged)
    {
        LogLaunch($"[布局] 收到 {(dpiChanged ? "WM_DPICHANGED" : "WM_DISPLAYCHANGE")}，重算窗口尺寸与行列");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!dpiChanged && IsVisible) HideAnimated();

            // DPI 变了但屏没变：只要重吸附（避免重新解析目标屏把"用户固定屏"解成别的屏）
            if (dpiChanged && _activeMonitor is { } current)
            {
                var monitors = ScreenTarget.Enumerate();
                var same = monitors.FirstOrDefault(x => x.Index == current.Index);
                if (same.Width > 0)
                {
                    _activeMonitor = same;
                    ApplyMonitorGeometry(same, App.SmallMode);
                }
                else
                {
                    FitToScreen();
                }
            }
            else
            {
                FitToScreen();
            }

            ComputeLayout(force: true);
            QueueReassert();

            if (!dpiChanged)
            {
                MaybeShowScreenGuide();
                // 屏配置变了 → 缓存的底图不再对应当前屏
                BackdropWallpaper.Invalidate();
            }
        }));
    }

    /// <summary>Show 之后把"回落主屏"的提示吐出来（窗口没显示时弹了用户看不见）</summary>
    private void ConsumeScreenLostToast()
    {
        if (!_wakeFellBack) return;
        _wakeFellBack = false;
        if (_screenLostToasted) return;   // 一次性：同一次运行只提示一次（M-D 定稿）
        _screenLostToasted = true;
        var fixedIndex = ScreenTarget.NormalizeChoice(App.Config.WakeScreen);
        var fallbackIndex = _wakeFallback?.Index ?? 1;
        ShowToast(Loc.F("Main.Toast.ScreenLost", fixedIndex, fallbackIndex), 2800);
        LogLaunch($"[多屏] 已提示：固定的第 {fixedIndex} 屏不在，本次回落到第 {fallbackIndex} 屏");
    }

    /// <summary>是否已经提示过"固定的屏不在了"（一次性，M-D）</summary>
    private bool _screenLostToasted;

    // ---------------- 一次性引导（FR-M02 / AC-M3） ----------------

    /// <summary>
    /// P-07（首发前产品决策变更）：首次检测到多屏且**从没问过** → 弹一次引导卡；
    /// 之后无论插拔屏、改分辨率、切单双屏、右键菜单打断，都不再自动弹 —— 用户已明确
    /// 不愿重复做选择题，策略随时可在「设置 → 通用 → 唤起屏幕」改，不需要靠弹窗。
    /// WakeScreenAskSig 保留作诊断，不再作为再弹条件。单屏不弹的规则不变。
    /// 只在窗口可见时调用（卡片是窗口内的元素）。
    /// </summary>
    private void MaybeShowScreenGuide()
    {
        if (!IsVisible) return;
        var monitors = ScreenTarget.Enumerate();
        if (monitors.Count < 2) return;
        if (App.Config.WakeScreenAskDone) return;

        ShowScreenGuide(monitors, ScreenTarget.Signature(monitors));
    }

    /// <summary>
    /// v3.0.1（O-02 方向 A + P-07 样式补充）：卡片即选项。
    ///   · 每块屏一张**可点击**示意卡，三行信息：主屏/扩展屏 · 屏幕编号 · 分辨率与缩放；
    ///     当前 WakeScreen 对应的卡片高亮；点卡片 = 固定到该屏并关闭引导；
    ///   · 删掉「固定到屏幕 N」按钮行，底部恒定只有 1 个「跟随鼠标（推荐）」主按钮；
    ///   · 卡片放进 WrapPanel（每行 ≤3 自动换行），>9 屏由 XAML 的 ScrollViewer 滚动；
    ///   · 「不再提示」已删：×/Esc 等价跟随鼠标，语义写在卡片底部小字里。
    /// </summary>
    private void ShowScreenGuide(IReadOnlyList<MonitorInfo> monitors, string sig)
    {
        if (ScreenGuideCards is null || ScreenGuideButtons is null) return;

        _screenGuideSig = sig;

        if (ScreenGuideTitle is not null)
        {
            ScreenGuideTitle.Text = Loc.F("Main.Guide.Title", monitors.Count);
        }

        var current = WakeScreenChoice;
        ScreenGuideCards.Children.Clear();
        foreach (var m in monitors) ScreenGuideCards.Children.Add(MakeScreenCard(m, current));

        ScreenGuideButtons.Children.Clear();
        ScreenGuideButtons.Columns = 1;   // P-07：按钮数量恒定 1，3 屏以上也不会挤爆
        ScreenGuideButtons.Children.Add(MakeGuideButton(
            Loc.T("Main.Guide.FollowMouse"), ScreenTarget.FollowMouse,
            primary: true, last: true));

        ScreenGuide.Visibility = Visibility.Visible;
        LogLaunch($"[多屏] 弹出一次性引导（{monitors.Count} 块屏，指纹 {sig}，当前策略 {current}，卡片即选项）");
    }

    /// <summary>一块屏的**可点击**示意卡：主屏/扩展屏 · 屏幕编号 · 分辨率与缩放；命中当前策略则高亮</summary>
    private Border MakeScreenCard(MonitorInfo m, string current)
    {
        var dim = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
        var badgeColor = m.Primary ? Color.FromRgb(0x8F, 0xD8, 0xFF) : Color.FromRgb(0xB8, 0xC4, 0xD4);
        var selected = string.Equals(current, m.Index.ToString(), StringComparison.Ordinal);

        var rect = new Border
        {
            Height = 48,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                // P-07：3 屏以上「副屏」语义混乱，统一改叫「扩展屏」（文案在 Main.Guide.Secondary）
                Text = m.Primary ? Loc.T("Main.Guide.Primary") : Loc.T("Main.Guide.Secondary"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(badgeColor),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }
        };

        var name = new TextBlock
        {
            Text = Loc.F("Main.Guide.ScreenNo", m.Index),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 10, 0, 3)
        };

        var spec = new TextBlock
        {
            Text = $"{m.Width}×{m.Height} · {(int)Math.Round(m.Scale * 100)}%",
            FontSize = 11,
            Foreground = new SolidColorBrush(dim)
        };

        var stack = new StackPanel();
        stack.Children.Add(rect);
        stack.Children.Add(name);
        stack.Children.Add(spec);

        var card = new Border
        {
            // 128 + 右/下留白 10 = 138；3 张 = 414 < 480 弹窗宽度（扣掉左右 padding 约 426），
            // 因此 WrapPanel 每行恰好最多 3 张，第 4 张自动换行（P-07 多屏排布规则）。
            Width = 128,
            Margin = new Thickness(0, 0, 10, 10),
            Padding = new Thickness(10, 10, 10, 9),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(selected
                ? Color.FromArgb(0x33, 0x8F, 0xD8, 0xFF) : Color.FromArgb(0x17, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(selected
                ? Color.FromArgb(0xCC, 0x8F, 0xD8, 0xFF) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Tag = m.Index.ToString(),
            Child = stack
        };
        card.MouseLeftButtonUp += ScreenGuideCard_Click;
        return card;
    }

    /// <summary>P-07：卡片即选项 —— 点屏幕卡片 = 固定到该屏（与按钮共用 ApplyScreenGuideChoice）</summary>
    private void ScreenGuideCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;   // 别冒泡到 Root 触发"点空白隐藏启动台"
        if (sender is FrameworkElement fe && fe.Tag is string tag) ApplyScreenGuideChoice(tag);
    }

    private Button MakeGuideButton(string text, string tag, bool primary, bool last)
    {
        var btn = new Button
        {
            Content = text,
            Tag = tag,
            Style = (Style)FindResource(primary ? "GuideButtonPrimaryStyle" : "GuideButtonStyle"),
            Margin = new Thickness(0, 0, last ? 0 : 10, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch
        };
        btn.Click += ScreenGuideChoice_Click;
        return btn;
    }

    private void ScreenGuideChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag) return;
        ApplyScreenGuideChoice(tag);
    }

    /// <summary>右上角 ×：等价「跟随鼠标」（O-02 定稿，方案 §3.2.3）</summary>
    private void ScreenGuideClose_Click(object sender, RoutedEventArgs e)
        => ApplyScreenGuideChoice(ScreenTarget.FollowMouse);

    /// <summary>
    /// 落盘 + 立刻按新策略重铺 + 提示。×/Esc 也走这里（tag = mouse）。
    ///
    /// 注意：**不能**自己先写 cfg.WakeScreen —— SetWakeScreen 首行是幂等短路，
    /// 预写会让它直接 return，重铺被跳过（v3.0.0 的 Bug C 就是这么来的）。
    /// 反过来 AskDone/Sig 必须自己写，因为策略没变时 SetWakeScreen 同样不落盘。
    /// </summary>
    private void ApplyScreenGuideChoice(string tag)
    {
        var normalized = ScreenTarget.NormalizeChoice(tag);
        var cfg = App.Config;
        cfg.WakeScreenAskDone = true;
        cfg.WakeScreenAskSig = _screenGuideSig;

        SetWakeScreen(normalized);
        ConfigStore.Save(cfg);   // 幂等短路时兜住 AskDone / AskSig

        var isMouse = string.Equals(normalized, ScreenTarget.FollowMouse, StringComparison.Ordinal);
        ShowToast(isMouse
            ? Loc.T("Main.Toast.ScreenFollow")
            : Loc.F("Main.Toast.ScreenSet", normalized), 2200);
        LogLaunch($"[多屏] 引导卡选择：{(isMouse ? "跟随鼠标" : $"固定第 {normalized} 屏")}");
        HideScreenGuide();
    }

    /// <summary>
    /// P-07：所有关闭路径（点卡片 / 跟随鼠标按钮 / × / Esc / 右键菜单打断 / 窗口隐藏）都走这里。
    /// 统一写 <c>WakeScreenAskDone=true</c> 并落盘 —— 首次之后永不自动弹。
    /// **刻意不改 WakeScreen**：被右键菜单打断时保持用户当前策略，不偷偷改成「跟随鼠标」；
    /// 只有用户主动点卡片 / 按钮 / × / Esc 才由 <see cref="ApplyScreenGuideChoice"/> 改策略。
    /// </summary>
    private void HideScreenGuide()
    {
        if (ScreenGuide is null) return;
        if (ScreenGuide.Visibility == Visibility.Collapsed) return;
        ScreenGuide.Visibility = Visibility.Collapsed;

        var cfg = App.Config;
        if (!cfg.WakeScreenAskDone)
        {
            cfg.WakeScreenAskDone = true;
            ConfigStore.Save(cfg);
            LogLaunch("[多屏] 引导卡关闭 → 标记已提示并落盘（此后不再自动弹）");
        }
        // 与菜单同一套防误触：这一下的 MouseUp 不该被"点空白隐藏"吃掉
        _menuClosedAt = DateTime.UtcNow;
    }

    /// <summary>--screentest 自检用：把当前策略解一遍并回读几何，纯读不动窗口</summary>
    internal string DescribeScreenState()
    {
        var monitors = ScreenTarget.Enumerate();
        var (cx, cy) = ScreenTarget.CursorPx();
        var target = ScreenTarget.Resolve(App.Config.WakeScreen, monitors, cx, cy, out var fellBack);
        var sb = new System.Text.StringBuilder();
        sb.Append($"屏数={monitors.Count} 策略={WakeScreenChoice} 鼠标=({cx},{cy}) 回落={fellBack}");
        foreach (var m in monitors) sb.Append("\n  ").Append(m.Describe());
        if (target is { } t) sb.Append($"\n  目标={t.Describe()} DIP={t.DipW:0}x{t.DipH:0}");
        if (_activeMonitor is { } a) sb.Append($"\n  当前生效={a.Describe()}");
        return sb.ToString();
    }
}
