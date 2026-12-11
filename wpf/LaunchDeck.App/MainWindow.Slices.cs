using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LaunchDeck.Models;

namespace LaunchDeck;

/// <summary>
/// v2.0 T1：可打断的连续翻页。
///
/// 旧模型：PageA / PageB 双页对向平移，一次 300ms 固定动画，动画期间所有输入排队。
/// 观感问题：连续滑动被切成一段段，每段都要等前一段跑完，且中途不能改主意。
///
/// 新模型：三槽轮转（PageA/PageB/PageC）+ 单一连续偏移 _pageOffset。
///   · 槽 = 可复用的页容器，每槽记录自己装的是第几页（-1 = 空闲）；
///   · 每槽的屏幕位置由 (slotPage - VisualPageOffset) × 页宽 派生，不再各自跑动画；
///   · 偏移用指数逼近（frame-rate independent），任何时刻收到新输入只改 _offsetTarget，
///     当前进度与目标之间无缝续接 —— 这就是"可打断"；
///   · 越界不再是独立回弹动画，而是 rubber band（视觉位移按 0.36 压缩）+ 回中。
///
/// 为什么是指数逼近而不是弹簧：翻页不该过冲（过冲会被读成"晃了一下"），
/// 指数逼近是隐式解，掉帧时数值仍然稳定（显式积分的弹簧在 33ms 帧上会发散）。
/// 需要"弹性手感"的地方（让位/文件夹微开）另走弹簧，见 MainWindow.Reflow.cs。
/// </summary>
public partial class MainWindow
{
    // ---------------- 三槽状态 ----------------

    private ItemsControl[] _slices = Array.Empty<ItemsControl>();
    private ObservableCollection<TileSlot>[] _sliceItems = Array.Empty<ObservableCollection<TileSlot>>();
    private readonly int[] _slicePage = { -1, -1, -1 };
    private readonly TranslateTransform[] _sliceTx =
        { new(), new(), new() };
    private bool _slicesReady;

    private readonly ObservableCollection<TileSlot> _pageCItems = new();

    /// <summary>当前视觉页位置（连续值，允许越界 —— 越界部分由 VisualPageOffset 压缩显示）</summary>
    private double _pageOffset;

    /// <summary>整页目标位置；输入只改这个值，不直接驱动画面</summary>
    private double _offsetTarget;

    private bool _flipLoopRunning;
    private System.Windows.Threading.DispatcherTimer? _flipWatchdog;
    private bool _edgeBouncing;             // 边界回弹进行中（与翻页循环正交）
    private TimeSpan _flipLastTick = TimeSpan.MinValue;
    private FlipDegrade? _flipDegrade;      // 翻页期的降档作用域（含中途新槽也要补挂）
    private long _flipStartTicks;           // 本轮循环起点（日志用）
    private long _flipTargetTicks;          // 目标最近一次变更时刻（强制落位时限从这儿算）
    private int _flipFrameCount;

    /// <summary>翻页位移的收敛速度（1/s）：12 ≈ 时间常数 83ms，250ms 走完 95%，落位沉稳不飘</summary>
    private const double FlipApproachRate = 12;

    /// <summary>
    /// 强制落位时限（ms）。指数逼近的尾巴是渐近的，光靠阈值会拖到 400ms+，
    /// 这段时间里页面不可点（IsHitTestVisible=false）—— 手感上就是"翻完还要等一下"。
    /// 430ms 时剩余位移已不到屏宽 0.4%（肉眼不可辨），直接吸附。
    /// </summary>
    private const double FlipSettleDeadlineMs = 430;

    /// <summary>越界位移的压缩比例（rubber band）：越小越"拉不动"</summary>
    private const double OverscrollDamping = 0.36;

    /// <summary>一次滚动最多允许领先视觉位置多少页（超过就忽略，避免三槽装不下 4 页）</summary>
    private const double MaxLeadPages = 1.9;

    /// <summary>边界回弹的峰值压缩比例（相对 VisualPageOffset 之后的位移）</summary>
    private const double EdgePeakFactor = 0.05;

    // ---------------- 初始化 ----------------

    /// <summary>在 PageA/PageB/PageC 已就绪且 ItemsSource 绑定完成后调用一次</summary>
    private void InitSlices()
    {
        _slices = new[] { PageA, PageB, PageC };
        _sliceItems = new[] { _pageAItems, _pageBItems, _pageCItems };
        for (var i = 0; i < _slices.Length; i++)
        {
            _slices[i].RenderTransform = _sliceTx[i];
            _slices[i].RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        }
        _slicePage[0] = _slicePage[1] = _slicePage[2] = -1;
        _slicesReady = true;
    }

    // ---------------- 视觉偏移 ----------------

    /// <summary>
    /// 把连续偏移映射成屏幕位移：越界部分按 OverscrollDamping 压缩（iOS 式橡皮筋）。
    /// 翻页本身不越界，只有边界回弹时短暂越界。
    /// </summary>
    private double VisualPageOffset
    {
        get
        {
            var max = Math.Max(0, _pageCount - 1);
            if (_pageOffset < 0) return _pageOffset * OverscrollDamping;
            if (_pageOffset > max) return max + (_pageOffset - max) * OverscrollDamping;
            return _pageOffset;
        }
    }

    /// <summary>边界回弹的额外像素位移（只由 BounceAtEdge 驱动，与翻页偏移正交）</summary>
    public static readonly DependencyProperty EdgeShiftProperty =
        DependencyProperty.Register(nameof(EdgeShift), typeof(double), typeof(MainWindow),
            new PropertyMetadata(0.0, (d, _) =>
            {
                var w = (MainWindow)d;
                var v = Math.Abs((double)w.GetValue(EdgeShiftProperty));
                if (v > w._edgePeakAbs) w._edgePeakAbs = v;
                w.LayoutSlices();
            }));

    /// <summary>本次回弹的最大位移（px）—— 自检读取；Task.Delay 在渲染繁忙时不代表真实时长，
    /// 直接在属性回调里记峰值才靠得住</summary>
    private double _edgePeakAbs;

    private double EdgeShift
    {
        get => (double)GetValue(EdgeShiftProperty);
        set => SetValue(EdgeShiftProperty, value);
    }

    // ---------------- 槽位装载 ----------------

    /// <summary>
    /// 保证 [视觉位置, 目标] 之间的页都有槽。三槽上限：
    /// 跨度 ≤2 页时全部覆盖；超过就在 StepPage 侧被 MaxLeadPages 拦掉。
    /// 新装载的页立即 UpdateLayout —— 首帧物化（实测 15 项 157ms）不能落在动画期间。
    /// </summary>
    private void EnsureSlices()
    {
        if (!_slicesReady) return;
        var pc = Math.Max(1, _pageCount);
        var lo = (int)Math.Floor(Math.Min(_pageOffset, _offsetTarget));
        var hi = (int)Math.Ceiling(Math.Max(_pageOffset, _offsetTarget));
        lo = Math.Clamp(lo, 0, pc - 1);
        hi = Math.Clamp(hi, 0, pc - 1);

        var wanted = new List<int>(3);
        // 目标页优先（用户已经"决定"要看的那一页，必须先在位）
        var target = Math.Clamp((int)Math.Round(_offsetTarget), 0, pc - 1);
        wanted.Add(target);
        for (var p = lo; p <= hi && wanted.Count < 3; p++)
        {
            if (!wanted.Contains(p)) wanted.Add(p);
        }

        // 1) 释放不再需要的槽（容器保留，只置空 + 收起）
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] < 0 || wanted.Contains(_slicePage[i])) continue;
            ClearPage(_slices[i]);
            _slicePage[i] = -1;
            _slices[i].Visibility = Visibility.Collapsed;
            _slices[i].IsHitTestVisible = false;
        }

        // 2) 为缺失的页分配空槽
        foreach (var p in wanted)
        {
            if (Array.IndexOf(_slicePage, p) >= 0)
            {
                // 已在册但被上一轮 Trim 收起了：重新亮出来，并补一次布局（Collapsed→Visible 要重新 measure）
                var k = Array.IndexOf(_slicePage, p);
                if (_slices[k].Visibility != Visibility.Visible)
                {
                    _slices[k].Visibility = Visibility.Visible;
                    _slices[k].UpdateLayout();
                }
                continue;
            }
            var idx = Array.IndexOf(_slicePage, -1);
            if (idx < 0) break;

            _slicePage[idx] = p;
            FillPage(_slices[idx], PageSlice(p));
            _slices[idx].Visibility = Visibility.Visible;
            _slices[idx].UpdateLayout();      // 同步物化，别让卡顿落进动画帧
            ResetTileVisualsIn(_slices[idx]);
            _slices[idx].IsHitTestVisible = false; // 由 LayoutSlices 按几何打开
            if (_flipDegrade is not null) ApplyDegradeToSlice(_slices[idx], _flipDegrade);
            // 新装进槽的页没有抖动变换（旧页的还在组里），增量补上
            WiggleSlicesIfNeeded();
        }
        // v3.0.4（规则 R8）：兜底重放拖拽隐藏状态 —— 覆盖"已在册但被 Collapsed→Visible
        // 重新亮出"的分支（那条分支不走 ResetTileVisualsIn），以及三槽复用后的所有可见图块。
        ApplyDragHiddenVisual();
    }

    /// <summary>按当前偏移摆放三槽。纯合成层（只改 TranslateTransform.X），不触发布局</summary>
    private void LayoutSlices()
    {
        if (!_slicesReady) return;
        var w = Math.Max(320, PageHost.ActualWidth);
        var vis = VisualPageOffset;
        var shift = EdgeShift;
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] < 0) continue;
            var x = (_slicePage[i] - vis) * w + shift;
            _sliceTx[i].X = x;
            // 只有整页居中的那一槽可以点：滑动过半时两页都不可点，避免误触错页
            var centered = Math.Abs(x - shift) < w * 0.5;
            _slices[i].IsHitTestVisible = centered && !_flipLoopRunning;
        }
    }

    /// <summary>v2.7.1（E-02）：隐藏时释放离屏页的光栅化缓存（整页 BitmapCache 是几 MB 级）。
    /// 当前页保留 —— 唤起首帧不能重新光栅化；下次唤起 LayoutSlices 会把需要的页重新挂上。</summary>
    private void ReleasePageCaches()
    {
        if (!_slicesReady) return;
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] < 0 || _slicePage[i] == _currentPage) continue;
            _slices[i].CacheMode = null;
            _slices[i].Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>落位后把完全离屏的槽收起（省掉后续每帧的合成开销）</summary>
    private void TrimOffscreenSlices()
    {
        if (!_slicesReady) return;
        var w = Math.Max(320, PageHost.ActualWidth);
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] < 0) continue;
            var far = Math.Abs(_sliceTx[i].X) > w * 1.01;
            var target = far ? Visibility.Collapsed : Visibility.Visible;
            if (_slices[i].Visibility != target) _slices[i].Visibility = target;
        }
        // 居中页恢复可点
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] < 0) continue;
            _slices[i].IsHitTestVisible = _slicePage[i] == _currentPage && Math.Abs(_sliceTx[i].X) < 1;
        }
    }

    // ---------------- 驱动循环 ----------------

    /// <summary>翻页驱动：指数逼近目标，每帧只做一次乘加 + 三次 transform 赋值</summary>
    private void FlipTick(object? sender, EventArgs e)
    {
        var rt = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (rt == _flipLastTick) return;   // 同一帧可能触发多次，按 RenderingTime 去重
        var dt = _flipLastTick == TimeSpan.MinValue ? 1.0 / 60 : (rt - _flipLastTick).TotalSeconds;
        _flipLastTick = rt;
        // 掉帧时按最大 50ms 计：宁可动画慢一点，也不能一步跨过头
        dt = Math.Clamp(dt, 0.001, 0.05);

        var diff = _offsetTarget - _pageOffset;
        var elapsedMs = (Stopwatch.GetTimestamp() - _flipTargetTicks) * 1000.0 / Stopwatch.Frequency;
        if (Math.Abs(diff) < 0.0016 || elapsedMs > FlipSettleDeadlineMs)
        {
            _pageOffset = _offsetTarget;
            LayoutSlices();
            StopFlipLoop();
            return;
        }
        _pageOffset += diff * (1 - Math.Exp(-FlipApproachRate * dt));
        _flipFrameCount++;
        LayoutSlices();
    }

    private void StartFlipLoop()
    {
        if (!_slicesReady) return;
        if (_flipLoopRunning) return;
        _flipLoopRunning = true;
        _animating = true;
        _flipLastTick = TimeSpan.MinValue;
        _flipStartTicks = Stopwatch.GetTimestamp();
        _flipTargetTicks = _flipStartTicks;
        _flipFrameCount = 0;
        MarkScene("page");
        _flipDegrade ??= DegradeSlicesForFlip();
        CompositionTarget.Rendering += FlipTick;

        // 兜底：窗口隐藏/最小化时 CompositionTarget.Rendering 可能完全不触发，
        // 循环起不来但 _animating 一直为 true，会把拖拽和边缘翻页整条路锁死。
        _flipWatchdog ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _flipWatchdog.Stop();
        _flipWatchdog.Tick -= FlipWatchdogTick;
        _flipWatchdog.Tick += FlipWatchdogTick;
        _flipWatchdog.Start();
    }

    private void FlipWatchdogTick(object? sender, EventArgs e)
    {
        _flipWatchdog?.Stop();
        if (!_flipLoopRunning) return;
        LogLaunch("[翻页] 兜底：Rendering 未推进，强制落位（窗口可能已隐藏）");
        _pageOffset = _offsetTarget;
        StopFlipLoop();
    }

    private void StopFlipLoop()
    {
        if (!_flipLoopRunning) return;
        CompositionTarget.Rendering -= FlipTick;
        _flipLoopRunning = false;
        _animating = false;
        _flipWatchdog?.Stop();

        var ms = (Stopwatch.GetTimestamp() - _flipStartTicks) * 1000.0 / Stopwatch.Frequency;
        _currentPage = Math.Clamp((int)Math.Round(_pageOffset), 0, Math.Max(0, _pageCount - 1));
        TrimOffscreenSlices();
        EndFlipDegrade();
        UpdateDots();
        RefreshStatus();
        // v2.0.1：翻页不再 ClearWiggle + ReplayWiggle（那一对是整帧全量重排，用户看到的是
        // 抖动停一下再从头开）。旋转已在 TransformGroup 里，翻页只对"新装进槽的页"补挂一次。
        WiggleSlicesIfNeeded();
        LogLaunch($"    [翻页] {_currentPage + 1}/{_pageCount} 连续偏移落位 {ms:F0}ms/{_flipFrameCount} 帧"
            + $" ≈ {_flipFrameCount * 1000.0 / Math.Max(1, ms):F0}fps");
    }

    // ---------------- 对外入口 ----------------

    /// <summary>
    /// 设置整页目标。可打断：正在跑的动画会就地续接到新目标，不做排队。
    /// 领先视觉位置超过 MaxLeadPages 的输入被忽略（三槽装不下更远的中间页）。
    /// </summary>
    private void SetPageTarget(int page, bool animate)
    {
        page = Math.Clamp(page, 0, Math.Max(0, _pageCount - 1));

        // 有效翻页优先于回弹：回弹中的位移立即收掉，别和翻页抢同一批槽
        EndEdgeBounce();

        // 已经在这一页且没有在跑：什么都不用做（避免每次点页码点都白起一轮循环）
        if (page == _currentPage && !_flipLoopRunning && Math.Abs(_pageOffset - page) < 0.001) return;

        if (!animate || _pageCount <= 1)
        {
            _pageOffset = page;
            _offsetTarget = page;
            _currentPage = page;
            SetTileFocus(null);
            if (_flipLoopRunning)
            {
                CompositionTarget.Rendering -= FlipTick;
                _flipLoopRunning = false;
                _animating = false;
                EndFlipDegrade();
            }
            EdgeShift = 0;
            EnsureSlices();
            LayoutSlices();
            TrimOffscreenSlices();
            UpdateDots();
            RefreshStatus();
            if (_wiggleMode) ReplayWiggle();
            return;
        }

        if (Math.Abs(page - _pageOffset) > MaxLeadPages)
        {
            // 领先太多：这一下吞掉（否则要同时渲染 4 页）。快速连滑时用户感知不到丢帧。
            return;
        }

        _currentPage = page;
        _offsetTarget = page;
        _flipTargetTicks = Stopwatch.GetTimestamp();   // 新目标 → 时限重新计
        SetTileFocus(null);
        EnsureSlices();
        LayoutSlices();
        UpdateDots();
        RefreshStatus();
        StartFlipLoop();
    }

    /// <summary>相对当前页翻 ±1 页；越界则播放回弹</summary>
    private bool StepPage(int dir)
    {
        if (dir == 0) return false;
        var target = _currentPage + dir;
        if (target < 0 || target >= _pageCount)
        {
            BounceAtEdge(dir);
            return false;
        }
        SetPageTarget(target, animate: true);
        return true;
    }

    /// <summary>把三槽全部还原成"只有当前页"的静止态（重排/首帧用，不带动画）</summary>
    private void ResetSlicesInstant()
    {
        _flipLoopRunning = false;
        CompositionTarget.Rendering -= FlipTick;
        _animating = false;
        EndFlipDegrade();
        EdgeShift = 0;

        _pageOffset = _currentPage;
        _offsetTarget = _currentPage;

        for (var i = 0; i < _slices.Length; i++)
        {
            _slicePage[i] = -1;
            ClearPage(_slices[i]);
            _slices[i].Visibility = Visibility.Collapsed;
            _slices[i].IsHitTestVisible = false;
            _sliceTx[i].X = 0;
            _slices[i].CacheMode = null;
        }

        EnsureSlices();
        LayoutSlices();
        TrimOffscreenSlices();
    }

    /// <summary>空闲时预热相邻页：把下一槽的容器先物化一遍，首次翻页不再有 157ms 顿挫</summary>
    private void WarmSlices()
    {
        if (!_slicesReady || _pageCount <= 1 || _searchMode || _flipLoopRunning || _dragging) return;
        if (!IsVisible || PageHost.ActualWidth <= 0) return;

        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] >= 0) continue;
            var p = _currentPage + 1 < _pageCount ? _currentPage + 1 : _currentPage - 1;
            if (p < 0 || p >= _pageCount) return;
            if (Array.IndexOf(_slicePage, p) >= 0) return;

            _slicePage[i] = p;
            FillPage(_slices[i], PageSlice(p));
            _slices[i].Opacity = 0;
            _slices[i].Visibility = Visibility.Visible;
            _slices[i].UpdateLayout();
            _slices[i].Visibility = Visibility.Collapsed;
            _slices[i].Opacity = 1;
            _slices[i].IsHitTestVisible = false;
            _slicePage[i] = -1;
            ClearPage(_slices[i]);
            return;
        }
    }

    // ---------------- 降档（复用原有 FlipDegrade 语义） ----------------

    /// <summary>翻页期给所有在册槽挂降档（整页一份缓存 + LowQuality 缩放）</summary>
    private FlipDegrade DegradeSlicesForFlip()
    {
        var state = new FlipDegrade { Mode = FlipDegradeMode };
        if (_reduceMotion || state.Mode == "off" || !_slicesReady) return state;
        foreach (var page in _slices)
        {
            // 只给真正在册且在屏的槽挂：空槽挂上会先光栅化一次空页，纯浪费
            if (!IsSliceLoaded(page)) continue;
            if (page.Visibility != Visibility.Visible) continue;
            ApplyDegradeToSlice(page, state);
        }
        return state;
    }

    /// <summary>某个逻辑页当前装在哪个槽（没有在册则返回 null）</summary>
    private ItemsControl? SliceOf(int logicalPage)
    {
        if (!_slicesReady) return null;
        var i = Array.IndexOf(_slicePage, logicalPage);
        return i >= 0 ? _slices[i] : null;
    }

    /// <summary>槽 → 它装的是哪个逻辑页（-1 = 空）</summary>
    private int LogicalPageOf(ItemsControl page)
    {
        if (!_slicesReady) return -1;
        var i = Array.IndexOf(_slices, page);
        return i >= 0 ? _slicePage[i] : -1;
    }

    private bool IsSliceLoaded(ItemsControl page)
    {
        var i = Array.IndexOf(_slices, page);
        return i >= 0 && _slicePage[i] >= 0;
    }

    private void ApplyDegradeToSlice(ItemsControl page, FlipDegrade state)
    {
        switch (state.Mode)
        {
            case "tile":
                foreach (var t in PageTiles(page).Select(x => x.Tile).ToList())
                    state.Tiles.Add((t, BeginAnimDegraded(t, 400)));
                break;
            case "lq":
                foreach (var img in ImagesOf(page))
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);
                state.Pages.Add(page);
                break;
            default:
                foreach (var img in ImagesOf(page))
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);
                if (page.CacheMode is not BitmapCache) page.CacheMode = new BitmapCache(1);
                state.Pages.Add(page);
                break;
        }
    }

    private void EndFlipDegrade()
    {
        if (_flipDegrade is null) return;
        EndDegradePagesForFlip(_flipDegrade);
        _flipDegrade = null;
    }

    // ---------------- 自检（--fliptest） ----------------

    /// <summary>
    /// v2.0 T1 自检：验证"可打断"真的成立。五个断言：
    /// F1 单页翻页 200ms 内过半、最终精确落位；
    /// F2 翻页途中追加目标 → 直达新目标，且位移单调（不回头）；
    /// F3 翻页途中反向 → 回到起点（旧模型只能等它翻完再翻回来）；
    /// F4 边界回弹归零、页码不变；
    /// F5 槽位一致：当前页槽 X≈0，在册槽 ≤3。
    /// </summary>
    private void RunFlipTest()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
        {
            // 造 3 页（只在内存里补空位，测完原样恢复）—— 55 项在 28 格/页下只有 2 页，
            // 而"可打断"必须跨页才测得出来（2 页时目标 1 和 2 是同一页）
            var savedSlots = new List<AppEntry>(_slots);
            var savedPage = _currentPage;
            var pageSize = Math.Max(1, _cols * _rows);
            while (_slots.Count < pageSize * 4) _slots.Add(CreateHole());
            _pageCount = Math.Max(4, _pageCount);
            _currentPage = 0;
            ResetPagesInstant();
            UpdateLayout();
            await Task.Delay(120);

            var last = _pageCount - 1;
            GoToPage(0, animate: false);
            UpdateLayout();
            await Task.Delay(120);

            // F1 单页
            GoToPage(1, animate: true);
            await Task.Delay(110);
            var mid1 = _pageOffset;
            var running1 = _flipLoopRunning;
            await Task.Delay(500);
            var ok1 = mid1 > 0.45 && Math.Abs(_pageOffset - 1) < 0.001 && _currentPage == 1 && !_flipLoopRunning;
            LogLaunch($"[fliptest] F1 单页：110ms 时 offset={mid1:F2}（在跑={running1}）→ 落位 {_pageOffset:F2}/{_currentPage}"
                + $" → {(ok1 ? "PASS" : "FAIL")}");

            // F2 中途追加目标（可打断）
            var two = Math.Min(2, last);
            var three = Math.Min(3, last);
            GoToPage(1, animate: false);
            await Task.Delay(80);
            GoToPage(two, animate: true);
            await Task.Delay(70);
            var before = _pageOffset;
            if (three > two)
            {
                GoToPage(three, animate: true);   // 这一下必须被接住，而不是排队
            }
            var mono = true;
            var prev = _pageOffset;
            for (var i = 0; i < 26; i++)
            {
                await Task.Delay(16);
                if (_pageOffset < prev - 0.0008) mono = false;
                prev = _pageOffset;
            }
            await Task.Delay(260);
            var ok2 = three > two
                ? Math.Abs(_pageOffset - three) < 0.001 && mono && _currentPage == three
                : Math.Abs(_pageOffset - two) < 0.001 && mono;
            LogLaunch($"[fliptest] F2 打断续接：{before:F2} → 目标 {three} 实际 {_pageOffset:F2}/{_currentPage}"
                + $" 单调={mono} → {(ok2 ? "PASS" : "FAIL")}");

            // F3 中途反向
            GoToPage(1, animate: false);
            await Task.Delay(80);
            GoToPage(two, animate: true);
            await Task.Delay(70);
            var turnedAt = _pageOffset;
            GoToPage(1, animate: true);          // 半路改主意
            await Task.Delay(600);
            var ok3 = Math.Abs(_pageOffset - 1) < 0.001 && _currentPage == 1 && !_flipLoopRunning;
            LogLaunch($"[fliptest] F3 中途反向：{turnedAt:F2} 处折回 → {_pageOffset:F2}/{_currentPage}"
                + $" → {(ok3 ? "PASS" : "FAIL")}");

            // F4 边界回弹
            GoToPage(0, animate: false);
            await Task.Delay(80);
            _edgePeakAbs = 0;
            BounceAtEdge(-1);
            await Task.Delay(700);
            var peak = _edgePeakAbs;
            var ok4 = Math.Abs(EdgeShift) < 0.01 && _currentPage == 0 && peak > 20 && !_edgeBouncing;
            LogLaunch($"[fliptest] F4 边界回弹：峰值 {peak:F1}px → 归零 {EdgeShift:F2}，页={_currentPage}"
                + $" → {(ok4 ? "PASS" : "FAIL")}");

            // F5 槽位一致
            var cur = SliceOf(_currentPage);
            var loaded = _slicePage.Count(p => p >= 0);
            var curX = cur is null ? double.NaN : _sliceTx[Array.IndexOf(_slices, cur)].X;
            var ok5 = cur is not null && Math.Abs(curX) < 0.6 && loaded <= 3 && loaded >= 1;
            LogLaunch($"[fliptest] F5 槽位：当前页在册={cur is not null} X={curX:F2} 在册槽 {loaded}/3"
                + $" → {(ok5 ? "PASS" : "FAIL")}");

            // F6（v3.0.3 / V2-3）：拖拽翻页中松手的命中跟随。恢复 animate:true 后，
            // 命中坐标必须取实时页变换（GridOriginInPageHost 走 TranslatePoint），不能像旧版
            // Snap 那样把变换钉死 —— 否则"看着在 A 格、落到 B 格"。这里在动画推进途中两次取样，
            // 验证页级 origin 随 _pageOffset 单调滑移、且落位后回到居中，证明命中源是实时的。
            GoToPage(0, animate: false);
            await Task.Delay(80);
            var originStart = GridOriginInPageHost().X;
            GoToPage(1, animate: true);
            await Task.Delay(90);
            var off30 = _pageOffset;
            var origin30 = GridOriginInPageHost().X;
            await Task.Delay(90);
            var off60 = _pageOffset;
            var origin60 = GridOriginInPageHost().X;
            await Task.Delay(500);
            var originEnd = GridOriginInPageHost().X;
            var ok6 = off30 > 0.02 && off60 > off30
                      && origin30 > origin60 + 1 && origin60 > originEnd + 0.5
                      && Math.Abs(originEnd - originStart) < 0.6;
            LogLaunch($"[fliptest] F6 拖拽翻页命中跟随：offset {off30:F2}→{off60:F2}，"
                + $"origin {originStart:F1}→{origin30:F1}→{origin60:F1}→{originEnd:F1}"
                + $" → {(ok6 ? "PASS" : "FAIL")}");

            LogLaunch($"[fliptest] 完成：F1={(ok1 ? "PASS" : "FAIL")} F2={(ok2 ? "PASS" : "FAIL")}"
                + $" F3={(ok3 ? "PASS" : "FAIL")} F4={(ok4 ? "PASS" : "FAIL")} F5={(ok5 ? "PASS" : "FAIL")}"
                + $" F6={(ok6 ? "PASS" : "FAIL")}");

            // 恢复原始格位（不写盘：_slots 是内存视图，RefreshAfterStructureChange 会重算页数）
            _slots = new List<AppEntry>(savedSlots);
            _currentPage = Math.Min(savedPage, Math.Max(0, savedSlots.Count / pageSize));
            RefreshAfterStructureChange();
            LogLaunch($"[fliptest] 已恢复：{_pageCount} 页 {DeckSignature()}");
        }));
    }
}
