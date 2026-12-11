using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LaunchDeck.Interop;
using LaunchDeck.Models;
using LaunchDeck.Services;
// UseWindowsForms 会把 System.Drawing 带进隐式 using，这里显式消歧
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace LaunchDeck;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x4C44;
    /// <summary>实际注册成功的热键（供托盘菜单显示）</summary>
    public string CurrentHotkey { get; private set; } = Loc.T("Common.NotRegistered");

    /// <summary>当前网格条目数（设置页统计展示用，含文件夹条目，不含空位）</summary>
    public int EntryCount => _all.Count;

    /// <summary>当前布局的列/行/图标像素（设置页滑杆初始化用）</summary>
    public int LayoutColumns => _cols;
    public int LayoutRows => _rows;
    public int LayoutIconPx => (int)Math.Round(IconSize);

    /// <summary>v2.6.0：当前屏幕 DIP 尺寸（设置页算滑杆上限 / 实况条用）。
    /// v3.0.0：改为取**目标屏**的 DIP（见 MainWindow.Displays.cs ScreenDipCore），
    /// 单屏与枚举失败时与旧实现完全等价。</summary>
    public (double W, double H) ScreenDip => ScreenDipCore();

    /// <summary>v2.6.0：布局真的重排了（列/行/图标/页数有变化）→ 设置页实况条刷新。
    /// 只在 UI 线程触发，订阅方无需调度。</summary>
    public event Action? LayoutChanged;

    /// <summary>本次扫描不可用的来源（设置页展示）</summary>
    public IReadOnlyList<string> FailedSources => _failedSources;

    // FR-30 布局基准（DIP）
    private const double BaseGap = 8;
    // 布局规范 v1.2：R-3 左右边距由 cellW/2 闭式给出，PageGutterPx 常量已废除（spec §04）

    private HwndSource? _source;
    private bool _hotkeyRegistered;
    private bool _isScanning;
    private bool _suppressHide;
    private DateTime _lastScanAt = DateTime.MinValue; // FR-11：差量扫描触发依据

    private const int WM_SETTINGCHANGE = 0x001A;
    private System.Windows.Threading.DispatcherTimer? _envChangeTimer; // 安装变化广播去抖

    // ---------------- BUG-001 热角 / 中键双击（低层鼠标钩子，空闲零轮询） ----------------
    private IntPtr _mouseHook;
    private NativeMethods.LowLevelMouseProc? _mouseProc; // 持有引用，避免委托被 GC 回收导致钩子失效
    private DateTime _lastMiddleDown = DateTime.MinValue;
    private bool _hotCornerArmed = true;
    private const int HotCornerSizePx = 8;          // 热角判定区：角落 8×8 物理像素（3px 在高分屏几乎无法命中）
    private const int MiddleDoubleClickMs = 400;    // 中键双击间隔阈值

    // ---------------- BUG-003 隐藏后归还前台焦点 ----------------
    private IntPtr _previousForeground = IntPtr.Zero;

    // ---------------- BUG-020 窗口状态机防抖 ----------------
    private DateTime _lastToggleAt = DateTime.MinValue;
    private const int ToggleDebounceMs = 200;

    // ---------------- BUG-024 系统"减少动态效果" ----------------
    private bool _reduceMotion;
#if DEBUG
    /// <summary>--bgswitch 诊断只执行一次（换档会重建窗口并重跑诊断）</summary>
    private static bool _bgSwitchTested;
#endif

    // ---------------- BUG-038 部分扫描来源不可用 ----------------
    private List<string> _failedSources = new();

    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    // ---------------- 分页状态 ----------------
    private List<AppEntry> _all = new();
    /// <summary>网格物理格位（含删除后留下的空位 hole）：决定翻页内容，删除不补齐</summary>
    private List<AppEntry> _slots = new();
    private int _cols, _rows, _pageCount, _currentPage;
    // 布局规范 v1.2 §09：列数滞回 6% + SizeChanged 160ms 防抖
    private double _lastLayoutW;
    private System.Windows.Threading.DispatcherTimer? _layoutDebounce;
    private bool _activeIsA = true;
    private bool _animating;

    // ---------------- FR-50 搜索 ----------------
    private bool _searchMode;
    private List<AppEntry> _filtered = new();
    /// <summary>逐键过滤去抖：快速输入/输入法组合期间合并成一次重排</summary>
    private System.Windows.Threading.DispatcherTimer? _searchDebounce;

    // ---------------- 分页容器（格位复用，避免逐键整页重建） ----------------
    private readonly ObservableCollection<TileSlot> _pageAItems = new();
    private readonly ObservableCollection<TileSlot> _pageBItems = new();
    /// <summary>渲染视图：搜索中用过滤结果，否则全量</summary>
    private List<AppEntry> View => _searchMode ? _filtered : _all;

    /// <summary>翻页视图：搜索中按过滤结果，平时按格位（含删除后的空位）</summary>
    private List<AppEntry> Deck => _searchMode ? _filtered : _slots;

    /// <summary>空位占位条目（Kind=hole）：只占格位，不渲染、不可命中</summary>
    private static AppEntry CreateHole() => new() { Kind = "hole", Target = "", Name = "" };

    // 拖拽翻页手势
    private System.Windows.Point? _dragStart;
    private bool _dragMoved;
    private DateTime _lastWheel = DateTime.MinValue;
    /// <summary>手势起点判定：距上次事件 ≥120ms 视为一次新的主动滑动（惯性尾事件间隔通常 &lt;60ms，不会误触）</summary>
    private const int WheelGestureResetMs = 120;
    /// <summary>一次翻页所需的累计滑动量：够小，轻扫一下也能翻；但同手势内累计只翻一页</summary>
    private const double WheelFireAccum = 90;
    // v2.0 T1：可打断翻页后不再需要"动画期间缓存方向"的接力状态（_pendingAccum/_pendingFresh/
    // _pendingWheelDir 已删除）—— 新输入直接改目标，动画就地续接。
    /// <summary>翻页后同一连续手势再翻一页所需的追加累计量（触控板持续滚动接力，
    /// 消除"翻一页后必须停顿才能再翻"的 CD 感；阈值取 2.5 倍翻页量，惯性尾不会误触）</summary>
    private const double WheelCoastAccum = 260;
    private double _coastAccum;     // 翻页后同一连续手势的追加累计量
    /// <summary>BUG-068：单事件达到该值即认定为"快速甩动"手势（触控板一下大范围划动）。
    /// 甩动只翻一页：其余量是惯性尾/同一次甩动的延续，不该再接力翻第二页。</summary>
    private const double WheelFlickPeak = 88;
    private double _gesturePeak;    // 当前手势段内最大的单事件滑动量
    private bool _flickGesture;     // 当前手势段是否为快速甩动（甩动不参与 coast 接力）
    private double _wheelAccum;     // 当前手势累计滑动量
    private bool _gestureFired;     // 当前手势是否已翻过一页
    // v3.0.4（规则 R13）：感应区 48→64 DIP，给蓄力光带留出可见距离；dwell 保持 340ms。
    private const double EdgeFlipZonePx = 64; // 拖拽贴近屏幕左右边缘的翻页感应区（R13 可调）
    /// <summary>v2.0 T3：边缘停留多久才翻页（快速掠过不误翻）；R13 可调，建议 320~340。</summary>
    private const int EdgeDwellMs = 340;
    /// <summary>v3.0.4（R12）：连续翻页冷却，防止一停就连翻过头。</summary>
    private const int EdgeFlipCooldownMs = 150;
    // v3.0.4（R11/R12）：计时状态机（纯逻辑、幂等）—— 心跳与 MouseMove 双驱动共用同一份状态。
    private readonly EdgeFlipState _edgeFlip = new(EdgeDwellMs, EdgeFlipCooldownMs);
    private bool _edgeInside;        // 镜像状态机的"在区内"，供自检/日志读取
    private bool _edgeArmed = true;  // v3.0.4：改为"本帧是否可翻"的镜像（连续翻页下翻后仍为 true，仅离开才 false）
    private bool _dragPageChanged;  // 本次拖拽期间发生过边缘翻页
    private string StatusTail = Loc.T("Main.Status.Scanning");

    // ---------------- FR-20 wiggle / FR-21 拖拽建文件夹状态 ----------------
    private bool _wiggleMode;

    // 整理模式多选（Ctrl+单击）；拖起已选中项且数量>1 时整组移动
    private readonly HashSet<AppEntry> _selected = new();
    private List<AppEntry>? _dragSelection; // 本次拖拽要一起移动的条目（含主拖项），null/单 = 单拖
    // v3.0.4（规则 R8/R9）：拖拽期间应在网格中隐藏的条目 —— 可重放状态，翻页/结构重建后必须重新施加。
    // 不用一次性 Opacity=0，因为翻页三槽复用会重建图块把 Opacity 刷回 1，出现"两个图标"。
    private readonly DragHiddenState _dragHidden = new();
    private bool _pressToggleSelect;        // 本次按下是 Ctrl 切换选中，不进入拖拽
    private bool _multiSelectHintShown;

    // 图块按压/拖拽状态机：按压 → (移动>10px→拖拽) / (500ms→wiggle) / (松手→点击)
    private AppEntry? _pressEntry;
    private FrameworkElement? _pressTile;
    private System.Windows.Point _pressPos;
    private bool _pressInFolderCard;
    private bool _dragging;
    private bool _dragFromFolder;
    private Border? _hoverTile;
    private System.Windows.Threading.DispatcherTimer? _pressTimer;
    private System.Windows.Threading.DispatcherTimer? _mergeTimer;

    // ---- I-1 按压反馈：按下 0.94 → 蓄力脉冲 → 500ms 抬升 1.08 ----
    private System.Windows.Threading.DispatcherTimer? _pulseTimer;
    private FrameworkElement? _pulseTile;

    // ---- I-3 拖拽悬停 / 悬停自动展开文件夹 ----
    private System.Windows.Threading.DispatcherTimer? _folderHoverTimer;
    private System.Windows.Threading.DispatcherTimer? _folderLeaveTimer;
    private AppEntry? _autoOpenFolder;               // 本次拖拽自动展开的文件夹（一次拖拽最多一层）
    private DateTime _autoOpenedAt = DateTime.MinValue; // 自动展开时刻：给用户挪进卡片的缓冲
    private bool _autoTouched;                       // 是否已进入过卡片（未进入时不按"拖离"收起）
    private int _memberDropIndex = -1;               // 二层插入位置（-1 = 追加到末尾）
    private bool _testFreezeMouse = false;            // 诊断（仅 DEBUG 赋值）：屏蔽真实鼠标事件，避免干扰自动化校验
    private bool _captureOnRoot;                      // 拖拽期间鼠标捕获挂在 Root 上（翻页不会把它 Collapsed）
    // v1.9 合帧：拖拽期间的重活每帧只跑一次
    private bool _dragWorkQueued;
    private System.Windows.Point _pendingRootPt;
    private int _hoverSlotIndex = -1;                 // 上次悬停判定所在的槽位（未换格就跳过命中测试）
    private System.Windows.Point _hoverNullPt;        // 上次悬停判定为"无目标"的位置（同格内 3px 才重试命中）
    private DropZone _hoverZone = DropZone.Center;    // 落点相对目标的水平分区（Left/Right = 插前后，Center = 占位替换）
    /// <summary>v2.1.8（BUG-123）：正在驻留计时的目标条目。非 null 时本轮拖拽**不做任何让位** ——
    /// 目标被推开一格，圈/微开就对不准，指针的槽位判定也会撞上被平移过去的邻格图块。
    /// v2.2.0：网格整体冻结后这条不再需要"锁"，但保留作为"当前驻留对象"的单一事实源。</summary>
    private AppEntry? _dwellEntry;
    /// <summary>v2.1.8（BUG-123）：上一次驻留意图因为"速度过快"被跳过。速度降下来后要补一次，
    /// 否则"快速进入后停下"会永远不计时（用户表现为"有时候放不进去"）。</summary>
    private bool _hoverIntentPending;
    // ---- v2.2.0 拖拽入文件夹方案 v1.0：换格滞回 + 静止补判（单一 40ms 心跳） ----
    /// <summary>待转正的悬停候选。指针进入新格子后要先"停留 ≥80ms"才算换目标 ——
    /// 快速扫过（每格 &lt;80ms）不亮任何反馈、不起任何计时，杜绝"路过的格子闪一下描边"。</summary>
    private FrameworkElement? _hoverCandidateTile;
    private int _hoverCandidateSlot = -1;
    /// <summary>v2.2.1（规则 5）：当前悬停目标图标的中心（Root 坐标）。幽灵要往它靠 45% 做"紧凑叠加"。</summary>
    private System.Windows.Point? _hoverCenterRoot;
    private DropZone _hoverCandidateZone = DropZone.Center;
    private DateTime _hoverCandidateFrom = DateTime.MinValue;
    /// <summary>拖拽期的 40ms 心跳：①候选到点转正 ②指针停下后不再有 MouseMove，靠它把速度判 0 补起驻留。</summary>
    private System.Windows.Threading.DispatcherTimer? _hoverTickTimer;
    private AppEntry? _mergePreviewTarget;            // 正在演出"合成文件夹"预览的目标条目
    // v2.2.1（方案 v1.1 / 规则 7）：合并预览不再是一个浮层，而是**目标图块自己的皮肤**。
    // 下面三个字段就是"锁定时被变形的那一格"：收起时逐一还原。
    private FrameworkElement? _mergeSkinTile;         // 被变形的目标图块
    private FrameworkElement? _mergeSkinPanel;        // 图块内的 MergeSkin 层（Tag="merge-skin"）
    private FrameworkElement? _mergeSkinAppPanel;     // 被皮肤盖住的应用面板（临时 Opacity=0）
    private System.Windows.Threading.DispatcherTimer? _folderPeekTimer; // 文件夹"微开"计时
    private AppEntry? _peekTarget;                    // 已微开的文件夹（松手 = 放入它）
    private double _dragSpeed;                        // 拖拽速度（DIP/s，指数平滑）—— 高速掠过不计驻留
    private System.Windows.Point _lastDragPt;         // 上一次采样点（算速度用）
    private DateTime _lastDragAt = DateTime.MinValue;
    // v2.1.3：松手后"从落指处快落"。
    // 旧行为：落库 → 重建图块 → FLIP 把它钉回**拖动起点**再滑到新格位，
    // 用户看到的是"图标先飞回原位、再从原位飞过去"（手上那个明明落在右边，却从左边划过来）。
    // 现在：把被拖图块的起点改成松手时幽灵的位置，130ms 直线收到新格位，其余图标照常让位。
    private System.Windows.Point? _dropLandFrom;      // 松手瞬间幽灵左上角（Root 坐标）
    private AppEntry? _skipReflowEntry;               // 让位动效跳过它（由快落接管）
    // v2.2.2（方案 v1.2）：目标图块自己的"充能"进度（1.0 → 1.06 的慢放大）——
    // 替代旧版那个白色描边蓄力圈（用户明确不要）。取消时靠 ClearHoverVisual 归 1.0。
    private FrameworkElement? _chargeTile;
#if DEBUG
    private double _dragWorkMsTotal;
    private double _dragWorkMaxMs;
    private int _dragWorkCount;
#endif
    private FrameworkElement? _memberHoverTile;      // 二层当前高亮的成员图块
    private bool _memberReflowActive;                // 二层成员让位预演进行中（文件夹内拖拽）
    private int _memberReflowTo = -1;                // 二层让位目标索引（-1 = 无）

    // ---- I-2 文件夹展开动效 ----
    private FrameworkElement? _folderSourceTile;
    private int _folderOpenToken;   // 展开版本号：收起动画收尾时比对，避免连点开合把新卡片也收掉

    /// <summary>
    /// 图块渲染变换四件套：Wobble（整理模式抖动）、Scale（hover/按压）、Lift（悬停抬升）、
    /// Shift（拖拽让位）。全部只跑 Transform，不动布局属性。
    ///
    /// v2.0.1：Wobble 从"占用整个 RenderTransform"改为 Group 的一个成员 ——
    /// 以前 wiggle 把 RenderTransform 换成单个 RotateTransform，导致任何 hover/让位调用
    /// VisualOf 都会把旋转挤掉（图标停抖），翻页重装槽位后更是只能 ClearWiggle+ReplayWiggle
    /// 全量重排（一帧卡顿）。并进 Group 后旋转与位移/缩放真正共存，翻页不必再动它。
    /// 旋转中心由 RenderTransformOrigin(0.5,0.5) 包裹保证，Wobble 自身 Center 保持 0。
    /// </summary>
    private sealed class TileVisual
    {
        public readonly RotateTransform Wobble = new(0);
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly TranslateTransform Lift = new(0, 0);
        public readonly TranslateTransform Shift = new(0, 0);
        public readonly TransformGroup Group = new();
        public TileVisual()
        {
            Group.Children.Add(Wobble); // 旋转最内层：先转再缩放/平移，绕元素中心
            Group.Children.Add(Scale);
            Group.Children.Add(Lift);
            Group.Children.Add(Shift);  // 让位在最外层：位移量不受缩放影响
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, TileVisual>
        TileVisuals = new();

    // 文件夹展开视图
    private AppEntry? _openFolder;

    // ---------------- FR-30 布局依赖属性（XAML 绑定用） ----------------
    public static readonly DependencyProperty TileWProperty = DependencyProperty.Register(
        nameof(TileW), typeof(double), typeof(MainWindow), new PropertyMetadata(104.0));
    public static readonly DependencyProperty TileHProperty = DependencyProperty.Register(
        nameof(TileH), typeof(double), typeof(MainWindow), new PropertyMetadata(108.0));
    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize), typeof(double), typeof(MainWindow), new PropertyMetadata(56.0));
    public static readonly DependencyProperty IconBoxHProperty = DependencyProperty.Register(
        nameof(IconBoxH), typeof(double), typeof(MainWindow), new PropertyMetadata(60.0));
    public static readonly DependencyProperty NameFontSizeProperty = DependencyProperty.Register(
        nameof(NameFontSize), typeof(double), typeof(MainWindow), new PropertyMetadata(11.0));
    // ---- v2.0.3：整理模式角标的外边距。图块宽度改成"吃满列宽"之后，角标若还贴图块右边缘
    //      会比图标本身偏出去 20 多像素，看着脱离图标；这里按 (图块宽 − 图标宽)/2 反算内缩量 ----
    public static readonly DependencyProperty BadgeMarginProperty = DependencyProperty.Register(
        nameof(BadgeMargin), typeof(Thickness), typeof(MainWindow), new PropertyMetadata(new Thickness(2, -7, 2, 0)));
    public static readonly DependencyProperty CellWProperty = DependencyProperty.Register(
        nameof(CellW), typeof(double), typeof(MainWindow), new PropertyMetadata(112.0));
    public static readonly DependencyProperty CellHProperty = DependencyProperty.Register(
        nameof(CellH), typeof(double), typeof(MainWindow), new PropertyMetadata(116.0));
    // ---- BUG-013：整块网格居中（左右留白相等），块内图标仍从左上角起排 ----
    public static readonly DependencyProperty GridBlockWProperty = DependencyProperty.Register(
        nameof(GridBlockW), typeof(double), typeof(MainWindow), new PropertyMetadata(double.NaN));
    public static readonly DependencyProperty GridBlockHProperty = DependencyProperty.Register(
        nameof(GridBlockH), typeof(double), typeof(MainWindow), new PropertyMetadata(double.NaN));
    public static readonly DependencyProperty WiggleBadgeVisibilityProperty = DependencyProperty.Register(
        nameof(WiggleBadgeVisibility), typeof(Visibility), typeof(MainWindow), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty FolderRadiusProperty = DependencyProperty.Register(
        nameof(FolderRadius), typeof(double), typeof(MainWindow), new PropertyMetadata(13.0));
    // ---- BUG-036：浅色纯色档需要深色文字；名称双层阴影随档位减弱 ----
    public static readonly DependencyProperty TileForegroundProperty = DependencyProperty.Register(
        nameof(TileForeground), typeof(Brush), typeof(MainWindow),
        new PropertyMetadata(new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF))));
    public static readonly DependencyProperty LabelShadowBrushProperty = DependencyProperty.Register(
        nameof(LabelShadowBrush), typeof(Brush), typeof(MainWindow),
        new PropertyMetadata(new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, 0x00, 0x00, 0x00))));
    // ---- BUG-033：图标投影开关（真透明档关闭） ----
    public static readonly DependencyProperty IconShadowProperty = DependencyProperty.Register(
        nameof(IconShadow), typeof(bool), typeof(MainWindow), new PropertyMetadata(true));

    public double TileW { get => (double)GetValue(TileWProperty); set => SetValue(TileWProperty, value); }
    public double TileH { get => (double)GetValue(TileHProperty); set => SetValue(TileHProperty, value); }
    public double IconSize { get => (double)GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
    public double IconBoxH { get => (double)GetValue(IconBoxHProperty); set => SetValue(IconBoxHProperty, value); }
    public double NameFontSize { get => (double)GetValue(NameFontSizeProperty); set => SetValue(NameFontSizeProperty, value); }
    public Thickness BadgeMargin { get => (Thickness)GetValue(BadgeMarginProperty); set => SetValue(BadgeMarginProperty, value); }
    public double CellW { get => (double)GetValue(CellWProperty); set => SetValue(CellWProperty, value); }
    public double CellH { get => (double)GetValue(CellHProperty); set => SetValue(CellHProperty, value); }
    public double GridBlockW { get => (double)GetValue(GridBlockWProperty); set => SetValue(GridBlockWProperty, value); }
    public double GridBlockH { get => (double)GetValue(GridBlockHProperty); set => SetValue(GridBlockHProperty, value); }
    public Visibility WiggleBadgeVisibility { get => (Visibility)GetValue(WiggleBadgeVisibilityProperty); set => SetValue(WiggleBadgeVisibilityProperty, value); }
    public double FolderRadius { get => (double)GetValue(FolderRadiusProperty); set => SetValue(FolderRadiusProperty, value); }
    public Brush TileForeground { get => (Brush)GetValue(TileForegroundProperty); set => SetValue(TileForegroundProperty, value); }
    public Brush LabelShadowBrush { get => (Brush)GetValue(LabelShadowBrushProperty); set => SetValue(LabelShadowBrushProperty, value); }
    public bool IconShadow { get => (bool)GetValue(IconShadowProperty); set => SetValue(IconShadowProperty, value); }

    public MainWindow()
    {
        InitializeComponent();

        // 页面内容用 ObservableCollection 承载：过滤时只改动变化的那几格，
        // 复用已有容器（图标位图/文字测量都不用重做），搜索不再每键重建整页。
        PageA.ItemsSource = _pageAItems;
        PageB.ItemsSource = _pageBItems;
        PageC.ItemsSource = _pageCItems;
        InitSlices();   // v2.0 T1：三槽轮转容器就绪

        _searchDebounce = new System.Windows.Threading.DispatcherTimer
        {
            // 过滤本身已是亚毫秒级（格位复用后单键 ~18ms 含布局），去抖只为合并输入法组词的中间态
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce!.Stop();
            ApplySearchFilter();
        };

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        // FR-30：窗口/DPI/显示器变化后重算行列；PageHost 尺寸就绪时也会触发一次
        // 布局规范 v1.2 闸一：SizeChanged 只重置 160ms 防抖计时器，拖窗口过程一帧都不重排
        _layoutDebounce = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        _layoutDebounce.Tick += (_, _) => { _layoutDebounce!.Stop(); ComputeLayout(); };
        SizeChanged += (_, _) => { _layoutDebounce!.Stop(); _layoutDebounce.Start(); };
        PageHost.SizeChanged += (_, _) => { _layoutDebounce!.Stop(); _layoutDebounce.Start(); };
        Deactivated += (_, _) => Deactivated_AutoHide();
        // v3.0.0（多屏）：跨屏后 WPF 会自己收到 DpiChanged（PerMonitorV2），
        // 此时窗口矩形仍是按旧缩放算的 DIP，必须再吸附一次物理像素才不偏。
        DpiChanged += (_, _) => QueueReassert();

        // 拖拽依赖鼠标捕获持续接收 MouseMove。捕获一旦被收走，后续事件全断（幽灵冻在屏幕上、松手也收不到）。
        // 图块捕获 → Root 捕获的转交同样会触发本事件（OriginalSource=图块），只有 Root 自己丢捕获才算异常。
        LostMouseCapture += (_, e) =>
        {
            if (!_dragging || !_captureOnRoot) return;
            if (!ReferenceEquals(e.OriginalSource, Root)) return;
            AbortDrag("Root 捕获被系统收走");
        };

        // FR-65：--fps 探针只在显式开启时挂 Rendering 事件（不带参数零开销）
        if (App.FpsProbe) StartFpsProbe();

        // v2.9.0（I-02）：设置页换语言后，状态条这类"代码拼出来"的文本要跟着刷新
        Loc.Changed += OnLanguageSwitched;

#if DEBUG
        LogMotionTokenChanges(); // PRD 第十章 motion_token_change
#endif
    }

#if DEBUG
    /// <summary>PRD 第十章埋点：DEBUG 下改动 DesignTokens 要留下"旧值 → 新值"的痕迹。
    /// 每次启动与 %APPDATA%\Yisun\motion-tokens.txt 比对，有变化的逐条记
    /// motion_token_change；首次运行只落基线。Release 版整段不编译。</summary>
    private static void LogMotionTokenChanges()
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, "motion-tokens.txt");
            var current = DesignTokens.MotionTokenPairs().ToDictionary(k => k.Key, v => v.Value);
            var old = new Dictionary<string, string>();
            if (File.Exists(path))
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    var i = line.IndexOf('=');
                    if (i > 0) old[line[..i]] = line[(i + 1)..];
                }
            }
            var changed = 0;
            foreach (var kv in current)
            {
                old.TryGetValue(kv.Key, out var ov);
                if (ov == kv.Value) continue;
                changed++;
                LogLaunch($"[motion_token_change] {kv.Key}: {ov ?? "(none)"} → {kv.Value}");
            }
            if (old.Count == 0) LogLaunch($"[motion_token_change] 首次记录动效令牌基线（{current.Count} 项）");
            else if (changed == 0) LogLaunch($"[motion_token_change] 动效令牌无变化（{current.Count} 项）");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, current.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        catch (Exception ex)
        {
            LogLaunch("!! [motion_token_change] " + ex.Message);
        }
    }
#endif

    // ---------------- FR-65 全局 FPS 探针（v1.1.1：NFR-11a 度量口径） ----------------

    private long _fpsFrames;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private DateTime _fpsNextSample = DateTime.UtcNow.AddSeconds(5);
    private System.Windows.Threading.DispatcherTimer? _fpsTimer;
    /// <summary>帧间隔按"发生时所处的场景"分桶：一次 5s 采样里既有翻页又有空转时，
    /// 两边分别成行，不会互相污染（NFR-11a）</summary>
    private readonly Dictionary<string, List<double>> _fpsByScene = new();
    private TimeSpan _fpsLastRenderingTime = TimeSpan.MinValue;
    /// <summary>场景标记：最近一次交互动作 + 发生时刻（6s 内算该场景，否则 idle）</summary>
    private string _fpsScene = "grid";
    private DateTime _fpsSceneAt = DateTime.MinValue;

    // ---------------- v2.7.1 后台空闲管理（E-01/E-02/E-05） ----------------

    /// <summary>隐藏后延时执行一次内存回收；每次隐藏最多一次</summary>
    private System.Windows.Threading.DispatcherTimer? _idleTrimTimer;
    private DateTime _hiddenAt = DateTime.MinValue;
    private bool _trimmedThisHide;
    private bool _fpsPausedByHide;

    /// <summary>NFR-11：按实际动作标场景，QA 才能分别取到 唤起 / 翻页 / 展开 的样本</summary>
    private void MarkScene(string scene)
    {
        if (!App.FpsProbe) return;
        _fpsScene = scene;
        _fpsSceneAt = DateTime.UtcNow;
    }

    private string CurrentSceneLabel(DateTime now)
        => (now - _fpsSceneAt).TotalSeconds <= 6 ? _fpsScene : "idle";

    /// <summary>状态栏常显实时合成帧率（1s 窗口均值）；每 5s 落一条 fps_sample
    /// （场景/均值/最小/P95 间隔/掉帧率/刷新率/档位/Tier，PRD 第十章 + NFR-11a）。
    /// 帧间隔取 RenderingEventArgs.RenderingTime —— 同一帧的重复 Rendering 事件会被去重，
    /// 不会像"按事件计数"那样算出高于刷新率的假数据（N-02）。</summary>
    private void StartFpsProbe()
    {
        FpsText.Visibility = Visibility.Visible;
        var refresh = NativeMethods.GetRefreshRate();
        var tier = RenderCapability.Tier >> 16;
        // 探针在构造函数里启动，此时 ActualWidth 还是 0 —— 尺寸留到布局就绪再记（N-03：留档必须可复现）
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            LogLaunch($"[fps] 探针启动：tier={tier} layered={AllowsTransparency} mode={App.BackgroundMode} "
                + $"size={(int)ActualWidth}×{(int)ActualHeight}dip / {(int)(ActualWidth * dpi)}×{(int)(ActualHeight * dpi)}px "
                + $"refresh={refresh}Hz");
        }));

        System.Windows.Media.CompositionTarget.Rendering += (_, e) =>
        {
            var rt = (e as System.Windows.Media.RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
            if (rt == _fpsLastRenderingTime) return; // 同一帧的重复事件：去重
            if (_fpsLastRenderingTime != TimeSpan.MinValue)
            {
                var dt = (rt - _fpsLastRenderingTime).TotalMilliseconds;
                if (dt > 0 && dt < 2000)
                {
                    var label = CurrentSceneLabel(DateTime.UtcNow);
                    if (!_fpsByScene.TryGetValue(label, out var bucket))
                    {
                        bucket = new List<double>(256);
                        _fpsByScene[label] = bucket;
                    }
                    bucket.Add(dt);
                }
            }
            _fpsLastRenderingTime = rt;
            _fpsFrames++;
        };

        _fpsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _fpsTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            var fps = _fpsFrames / Math.Max(0.001, (now - _fpsWindowStart).TotalSeconds);
            _fpsFrames = 0;
            _fpsWindowStart = now;
            FpsText.Text = Loc.F("Main.Fps.Line", fps, tier, AllowsTransparency ? Loc.T("Main.Fps.Software") : App.BackgroundMode);
            if (now < _fpsNextSample) return;

            _fpsNextSample = now.AddSeconds(5);
#if DEBUG
            _fpsSampleCount++;   // v2.7.1（E-03）：--memtest 用它证明"隐藏期间不再采样"
#endif
            var budget = refresh > 0 ? 1000.0 / refresh : 1000.0 / 60;
            var logged = false;
            foreach (var (sceneName, bucket) in _fpsByScene.ToList())
            {
                var raw = bucket.ToList(); // 必须先拷贝：下面 Clear 的就是这块桶本身
                bucket.Clear();
                if (raw.Count == 0) continue;
                // NFR-11a：只统计"活跃帧"（间隔 ≤ 4 帧预算）。静置期间窗口不合成、间隔很长，
                // 那些空转间隙既不是丢帧也不该拉低 fps —— 分开算，样本才可比。
                var active = raw.Where(x => x <= budget * 4).OrderBy(x => x).ToList();
                if (active.Count == 0) continue;
                logged = true;
                var meanInterval = active.Average();
                var fpsActive = 1000.0 / meanInterval;
                var minFps = 1000.0 / active[^1];                        // 最长活跃间隔 → 最低瞬时帧率
                var p95 = active[Math.Min(active.Count - 1, (int)(active.Count * 0.95))];
                var dropped = active.Count(x => x > budget * 1.5);        // 掉 1 帧以上
                var activeMs = active.Sum();
                // EX-66：fps 高于刷新率 1.05 倍 → 样本物理上不成立，判无效
                var valid = refresh <= 0 || fpsActive <= refresh * 1.05;
                // NFR-11a：一个有效样本至少覆盖 3s 活跃时间
                var enough = activeMs >= 3000;

                LogLaunch($"[fps_sample] scene={sceneName} fps={fpsActive:F1} min={minFps:F1} p95ms={p95:F1} "
                    + $"dropped={dropped}/{active.Count} active={activeMs:F0}ms enough={enough} "
                    + $"refresh={refresh} valid={valid} mode={App.BackgroundMode} "
                    + $"layered={AllowsTransparency} tier={tier} size={(int)ActualWidth}×{(int)ActualHeight}");
            }
            if (!logged) // 整窗口一帧都没有（完全静止）：如实记一条 0，不留空窗
            {
                LogLaunch($"[fps_sample] scene=idle fps=0 min=0 p95ms=0 dropped=0/0 active=0ms enough=False "
                    + $"refresh={refresh} valid=True mode={App.BackgroundMode} "
                    + $"layered={AllowsTransparency} tier={tier} size={(int)ActualWidth}×{(int)ActualHeight}");
            }
        };
        _fpsTimer.Start();
    }

    // ---------------- 窗口与热键 ----------------

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
        RegisterHotkeys(hwnd);

        _reduceMotion = !SystemParameters.ClientAreaAnimation; // BUG-024：遵循系统"减少动态效果"
        InstallMouseHook();                                     // BUG-001：热角 + 中键双击
        StartPeriodicDiffScan();                                // BUG-070：定时差量，卸载/新装自动同步

        if (!AllowsTransparency)
        {
            if (App.BackgroundMode == "acrylic")
            {
                // 关键：WPF 非分层窗口的合成底色默认是不透明黑，只调 DWM 背板+扩展玻璃框也会被它挡住。
                // 把它设成透明，DWM 的亚克力模糊才能真正透到内容后面。
                if (_source?.CompositionTarget is { } ct) ct.BackgroundColor = Colors.Transparent;

                // Win11 22H2+：DWM 系统亚克力背板；失败则回退 SetWindowCompositionAttribute accent 档
                if (NativeMethods.TryApplySystemBackdrop(hwnd))
                {
                    LogLaunch("   [窗口] 亚克力档（DWM 系统背板 + 客户区扩展到玻璃，遮罩负责洗色）");
                }
                else
                {
                    NativeMethods.ExtendFrameToClient(hwnd); // accent 模糊同样要求客户区可透
                    NativeMethods.ApplyAcrylic(hwnd, unchecked((int)0x991C1A18));
                    LogLaunch("   [窗口] 亚克力档（accent 回退：DWM 模糊 + 硬件合成）");
                }
                // 不能铺不透明底色：那会把 DWM 背板整块盖住（这就是之前"亚克力变深色背景"的原因）
                Background = Brushes.Transparent;
            }
            else if (App.BackgroundMode == "solidLight")
            {
                LogLaunch("   [窗口] 纯色浅色档");
            }
            else
            {
                LogLaunch("   [窗口] 纯色深色档");
            }
        }
        else
        {
            // BUG-005：真透明档窗口本身不铺任何底色，遮罩完全由 Overlay 决定（alpha=0 即纯净壁纸）
            Background = Brushes.Transparent;
            LogLaunch("   [窗口] 真透明分层档（软件渲染，帧率上限约 40fps）");
        }
        ApplyOverlayAlpha(App.Config.OverlayAlpha);
        ApplyCardTint();    // v2.3.0 / v2.3.1：卡片颜色层（半透明 + 极轻垂直渐变），压在"背后壁纸裁切"之上
    }

    /// <summary>
    /// BUG-060：亚克力"变灰"自愈。窗口显隐、休眠唤醒、DWM 合成重建之后，系统背板材质会
    /// 退化成纯色（截图采样整块均匀灰、无壁纸模糊）。这里重新走一遍"卸载→装载"，
    /// 让 DWM 重新采样背景。幂等，可随时调用。
    /// </summary>
    private void ReapplyAcrylicBackdrop()
    {
        if (AllowsTransparency) return;
        if (!string.Equals(App.BackgroundMode, "acrylic", StringComparison.OrdinalIgnoreCase)) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible) return;
        // BUG-082：先等 DWM 出一帧再改材质。冷启动时窗口刚 Show 完就设背板，
        // DWM 还没合成过这扇窗，设置会被丢弃 → 用户看到整块灰，重新打开才正常。
        try { NativeMethods.DwmFlush(); } catch { /* 合成关闭时直接返回，忽略 */ }
        if (!NativeMethods.TryApplySystemBackdrop(hwnd))
        {
            // accent 回退档也重放一次：显隐后模糊同样会退化成纯色
            NativeMethods.ExtendFrameToClient(hwnd);
            NativeMethods.ApplyAcrylic(hwnd, unchecked((int)0x991C1A18));
            // FR-61/EX-61：SystemBackdrop 不可用（旧驱动/策略）→ 降级 accent 模糊，记一次日志
            if (!_bgFallbackLogged)
            {
                _bgFallbackLogged = true;
                LogLaunch("[bg_fallback] 期望档=acrylic(SystemBackdrop) 实际档=acrylic(SetWindowCompositionAttribute) 原因=DWM SystemBackdrop 不可用");
            }
        }
        if (_source?.CompositionTarget is { } ct) ct.BackgroundColor = Colors.Transparent;
        Background = Brushes.Transparent;
    }

    /// <summary>BUG-069：显示后按"Loaded → 首帧合成 → 120/160/480/900/1600/2600ms"多段重载背板。
    /// 单一时机不可靠：窗口 Show 之后、DWM 完成首帧合成之前设置的材质会被丢弃，
    /// 用户看到的就是"偶发整块灰底，隐藏再打开又好了"。冷启动（开机首次拉起）DWM 更慢，
    /// 因此尾部补到 2.6s（BUG-082：首开必灰、二次正常）。</summary>
    private int _backdropRefreshToken;
    /// <summary>FR-61：SystemBackdrop 不可用时只记一次降级日志（重载路径会反复进来）</summary>
    private bool _bgFallbackLogged;
    /// <summary>本次 Show 的时刻：窗口激活后几秒内再补一次背板（冷启动 DWM 更慢）</summary>
    private DateTime _shownAt = DateTime.MinValue;

    private void ScheduleBackdropRefresh()
    {
        if (AllowsTransparency) return;
        if (!string.Equals(App.BackgroundMode, "acrylic", StringComparison.OrdinalIgnoreCase)) return;
        var token = ++_backdropRefreshToken; // 连续显隐时只让最后一轮生效
        _shownAt = DateTime.UtcNow;

        void Once(string why)
        {
            if (token != _backdropRefreshToken || !IsVisible) return;
            ReapplyAcrylicBackdrop();
            LogLaunch($"[窗口] 亚克力背板重载（{why}）");
        }

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => Once("显示之后")));

        // 首帧真正合成完成后再说一次（DWM 会丢弃"尚未合成"时设置的背板）
        EventHandler? onRendering = null;
        onRendering = (_, _) =>
        {
            System.Windows.Media.CompositionTarget.Rendering -= onRendering;
            Once("首帧合成");
        };
        System.Windows.Media.CompositionTarget.Rendering += onRendering;

        // 兜底：唤醒 / 显隐动画期间 DWM 重建背板可能更慢（冷启动尤其明显）
        foreach (var ms in new[] { 120, 160, 480, 900, 1600, 2600 })
        {
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (_, _) => { t.Stop(); Once($"{ms}ms 兜底"); };
            t.Start();
        }
    }

    /// <summary>FR-40：背景遮罩透明度 0-100，即时生效（0 = 完全无遮罩；BUG-005/036）
    /// v2.7.0（M-04）：下限钳到 20 —— 「关闭」档已删除，配置被手工改回 0 也按「默认」渲染，
    /// 否则又会出现"设了没效果"（快照亮色时 0 档仍要压 52 的保底遮罩）。</summary>
    public void ApplyOverlayAlpha(int pct)
    {
        var a = App.EffectiveOverlayAlpha(pct);
        var light = string.Equals(App.BackgroundMode, "solidLight", StringComparison.OrdinalIgnoreCase);
        var solid = light || string.Equals(App.BackgroundMode, "solid", StringComparison.OrdinalIgnoreCase);
        var transparent = string.Equals(App.BackgroundMode, "transparent", StringComparison.OrdinalIgnoreCase);
        var acrylic = string.Equals(App.BackgroundMode, "acrylic", StringComparison.OrdinalIgnoreCase);

        // BUG-033：真透明档走软件渲染，关闭图标投影以免额外合成开销
        IconShadow = !transparent;

        if (solid)
        {
            var c = light ? Color.FromRgb(0xEE, 0xF1, 0xF4) : Color.FromRgb(0x14, 0x1A, 0x20);
            Background = new SolidColorBrush(c);
            Overlay.Background = Brushes.Transparent;
            OverlayVignette.Visibility = Visibility.Collapsed; // 纯色底再叠渐变会显脏
            ApplyForeground(light);
            return;
        }

        ApplyForeground(false);
        // v2.0.2：洗色按"背板类型"分开定，并用底图实际亮度做自适应。
        //
        // 快照档（snapshot，默认）：背景里已经有桌面图标糊成的浅斑，压太狠会变成"一片深蓝"
        //   （用户 v2.0.1 的原话：55% 太闷、看不出轮廓），所以保底从 30% 降到 ~20%，
        //   同时按亮度自适应 —— 抓到浅色界面（资源管理器、网页）时自动加压，白字不会糊。
        // 壁纸档（wallpaper）：图更干净，保底再低一点（16%）。
        // 亚克力档（acrylic）：DWM 半径小、带噪点，必须压狠才不花，保底 140（55%）。
        var src = App.BackdropSource;
        var wallpaper = string.Equals(src, "wallpaper", StringComparison.OrdinalIgnoreCase);
        var snapshot = string.Equals(src, "snapshot", StringComparison.OrdinalIgnoreCase);

        // v2.6.0（方案 §3.2）：已经铺上模糊底时不要再走亚克力那套 140 保底洗色，
        // 否则会觉得"调了没效果"。
        // v2.6.1：这里只关掉 acrylic，**不要顺手把 wallpaper 置真** ——
        // 亮度必须按真实来源取（snapshot 抓屏 / wallpaper 壁纸），否则快照档会读到壁纸的旧亮度。
        if (acrylic && BackdropShot.Visibility == Visibility.Visible) acrylic = false;

        // v2.7.0（M-01/M-04）：「关闭」档已删除，入口已把 a 钳在 ≥20，
        // 原来"a = 0 就透明 + 收渐晕"的分支不会再走到，直接去掉，免得有人以为还支持真透明。
        OverlayVignette.Visibility = Visibility.Visible;

        // 亮度自适应：暗背景 40 起步，亮背景最多抬到 104（41%）
        var luma = wallpaper ? BackdropWallpaper.LastMeanLuma : BackdropSnapshot.LastMeanLuma;
        var floor = (byte)Math.Clamp(40 + (int)Math.Round((luma - 110) * 0.45), 40, 104);
        var snapFloor = Math.Max((int)floor, 52);   // 快照档带图标残影，保底略高一点

        var alpha = wallpaper
            ? (byte)Math.Clamp(Math.Max((int)floor, 40) + Math.Round(a * 1.35), floor, 190)
            : snapshot
                ? (byte)Math.Clamp(snapFloor + Math.Round(a * 1.30), snapFloor, 200)
                : acrylic
                    ? (byte)Math.Clamp(140 + Math.Round(a * 1.0), 140, 240)
                    : (byte)Math.Round(a * 2.2);
        Overlay.Background = new SolidColorBrush(Color.FromArgb(alpha, 0x10, 0x14, 0x1A));

        // 顶/底渐变同理：底图已经不闷，再压会把上下边缘压成黑带
        OverlayVignette.Opacity = wallpaper ? 0.46 : snapshot ? 0.52 : 1.0;
    }

    /// <summary>BUG-036：浅色纯色档需要深色文字 + 更弱的文字阴影</summary>
    private void ApplyForeground(bool light)
    {
        TileForeground = new SolidColorBrush(light ? Color.FromRgb(0x1F, 0x29, 0x33) : Colors.White);
        // v2.0.3：字号 11 → 16 之后，40% 的黑色投影在浅灰背景上会从"托底"变成"糊边"，
        // 收到 30%（0x4D）—— 大字本身已经够重，不需要那么厚的描边撑可读性。
        LabelShadowBrush = new SolidColorBrush(light
            ? Color.FromArgb(0x1F, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x4D, 0x00, 0x00, 0x00));
        StatusText.Foreground = new SolidColorBrush(light
            ? Color.FromArgb(0x99, 0x1F, 0x29, 0x33)
            : Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        // v2.3.0：文件夹标题移到卡片外，直接压在背景上 —— 浅色档必须是深字，否则白字看不见。
        // v2.3.1（方案 v1.1 §二.3）：白 90%（#E6）；另外**浅色壁纸也要用深字** ——
        // 展开时主网格已经淡出，标题压的就是壁纸本身，光是"白字 + 黑投影"在浅灰壁纸上实测偏糊。
        var titleDark = light || _backdropLuma > 130;
        FolderTitle.Foreground = new SolidColorBrush(titleDark
            ? Color.FromArgb(0xE6, 0x1F, 0x29, 0x33)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
        if (FolderTitle.Effect is System.Windows.Media.Effects.DropShadowEffect titleShadow)
        {
            // 深字配浅色柔光（壁纸有暗块时仍托得住），白字配黑投影
            titleShadow.Color = titleDark ? Colors.White : Colors.Black;
            titleShadow.Opacity = titleDark ? 0.45 : 0.70;
        }
        UpdateDots();
    }

    /// <summary>FR-60：设置修改后重注册热键、重算布局、应用透明度</summary>
    public void ApplySettings()
    {
        if (_hotkeyRegistered && _source is not null)
        {
            NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
            _hotkeyRegistered = false;
        }
        if (_source is not null) RegisterHotkeys(_source.Handle);
        ApplyOverlayAlpha(App.Config.OverlayAlpha);
        // v2.0（T2-B）：切换背景材质来源后立即换底。
        // 壁纸档有缓存、也不怕照到自己，窗口可见时就能换；抓屏档必须等窗口不可见。
        if (!IsVisible || string.Equals(App.BackdropSource, "wallpaper", StringComparison.OrdinalIgnoreCase))
            RefreshBackdropSnapshot();
        ApplyFolderGridSide();     // v1.9.5：文件夹九宫格 / 四宫格
        ComputeLayout(force: true); // 图标手动档位
        _hotCornerArmed = true;     // 热角开关/位置变更后重新武装
        LogLaunch($"[设置] 已应用：热键={CurrentHotkey} 图标={App.Config.IconSizeMode}"
            + $" 透明度={App.Config.OverlayAlpha}% 重扫间隔={App.Config.RescanIntervalMin}min"
            + $" 热角={App.Config.HotCornerEnabled}/{App.Config.HotCornerPosition}"
            + $" 中键双击={App.Config.MiddleDoubleClickEnabled}");
    }

    /// <summary>v2.3.0（方案 §二.5）：应用"文件夹展开布局"设置。
    /// 3 = 跟随主网格列数（新默认，废弃九宫格语义）；2 = 列数减半（覆盖开关，默认关）。
    /// 正在展开的文件夹就地重算尺寸与列数，不重开卡片（避免闪一下）。</summary>
    private void ApplyFolderGridSide()
    {
        var side = App.Config.FolderGridSide == 2 ? 2 : 3;
        if (App.FolderGridSide == side) return;
        App.FolderGridSide = side;
        if (_openFolder is { } expanded)
        {
            ClearMemberReflow();
            ClearMemberHover();
            FitFolderCard(expanded);
            FolderCard.UpdateLayout();
            FolderSheetShift.Y = -(FolderTitleHost.ActualHeight + FolderTitleGap) / 2;
            UpdateFolderGlassRect();
        }
        LogLaunch($"[设置] 文件夹展开布局 → {(side == 2 ? "列数减半" : "跟随主网格列数")}");
    }

    /// <summary>FR-60/9.2：从隐藏表恢复条目 → 差量扫描重新收录（Hidden → Active 仅手动恢复）。
    /// BUG-011/040：返回真实恢复条数（大小写不敏感匹配），调用方按实际值提示。</summary>
    public int RestoreHiddenTargets(IReadOnlyCollection<string> targets)
    {
        if (targets.Count == 0) return 0;
        var hidden = LayoutStore.LoadHidden();
        var changed = 0;
        foreach (var t in targets)
        {
            if (hidden.Remove(t)) changed++;
        }
        if (changed == 0) return 0;
        if (!LayoutStore.SaveHidden(hidden)) (System.Windows.Application.Current as App)?.NotifySaveFailed();
        LogLaunch($"[隐藏] 恢复 {changed} 条，差量扫描重新收录");
        _ = DiffScanAsync("隐藏恢复");
        return changed;
    }

    private void RegisterHotkeys(IntPtr hwnd)
    {
        var candidates = new (string Label, uint Mods, uint Vk)[]
        {
            ("Shift+Tab", NativeMethods.MOD_SHIFT, NativeMethods.VK_TAB),
            ("Ctrl+Alt+Space", NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_SPACE),
            ("Ctrl+Shift+Space", NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, NativeMethods.VK_SPACE),
            ("Ctrl+Alt+Q", NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, 0x51)
        };

        // FR-60：用户在设置里选定的热键优先，其余保持降级顺序（RK-06）
        var chosen = App.Config.Hotkey;
        var ordered = new List<(string Label, uint Mods, uint Vk)>();
        var picked = candidates.FirstOrDefault(c => string.Equals(
            c.Label, chosen, StringComparison.OrdinalIgnoreCase));
        if (picked.Label is not null && chosen != "auto")
        {
            ordered.Add(picked);
        }
        ordered.AddRange(candidates.Where(c => !ordered.Contains(c)));

        foreach (var (label, mods, vk) in ordered)
        {
            var ok = NativeMethods.RegisterHotKey(hwnd, HotkeyId, mods | NativeMethods.MOD_NOREPEAT, vk);
            LogLaunch($"   [热键] {label} 注册{(ok ? "成功" : "失败")}");
            if (!ok) continue;

            _hotkeyRegistered = true;
            CurrentHotkey = label;
            // v1.1 修正②：前台不再显示快捷键提示条（说明在 设置 → 帮助与诊断），
            // 提示条只用于整理模式，文字写在 XAML 里
            return;
        }

        CurrentHotkey = Loc.T("Common.NotRegistered");
        LogLaunch("   [热键] 全部候选注册失败，只能通过托盘唤起");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            // BUG-002：热键属用户显式操作，全屏应用下也允许唤起
            ToggleGrid();
            handled = true;
        }
        else if (msg == WM_SETTINGCHANGE)
        {
            // FR-11：安装/环境变化广播 → 去抖 8s 后差量扫描（安装器可能连续发多条）
            _envChangeTimer ??= CreateEnvChangeTimer();
            _envChangeTimer.Stop();
            _envChangeTimer.Start();
        }
        else if (msg == NativeMethods.WM_MOUSEHWHEEL)
        {
            // 触控板双指左右滑：WPF 不转发横向滚轮，只能在这里收
            // 注意：64 位下负 delta 的 wParam 会被符号扩展，ToInt32() 会抛 OverflowException，必须走 64 位截断
            unchecked
            {
                HandleHorizontalWheel((int)wParam.ToInt64());
            }
            handled = true;
        }
        else if (msg == 0x031E) // WM_DWMCOMPOSITIONCHANGED：DWM 合成重建（省电模式切换/驱动重置）
        {
            // BUG-060：合成器重建会把亚克力背板退化成纯色，重载一次
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(ReapplyAcrylicBackdrop));
        }
        else if (msg == 0x0006) // WM_ACTIVATE
        {
            // BUG-082：窗口激活时 DWM 才真正给这扇窗加载材质 —— 冷启动首次 Show 时
            // 前面几次重载都可能落在"未激活"的窗口上被丢掉，激活后再补一次最稳。
            // 只在实际显示后的 8s 内补，避免之后每次点回来都重刷材质（会闪）。
            var activated = (wParam.ToInt64() & 0xFFFF) != 0;
            if (activated && IsVisible && (DateTime.UtcNow - _shownAt).TotalSeconds < 8)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                    new Action(() => ReapplyAcrylicBackdrop()));
            }
        }
        else if (msg is NativeMethods.WM_DPICHANGED or NativeMethods.WM_DISPLAYCHANGE)
        {
            // BUG-015：DPI / 显示器变化 → 重算窗口与行列。
            // v3.0.0：交给 MainWindow.Displays.cs 统一处理 —— DPI 变化只重吸附（不收起，避免闪一下），
            // 显示器拓扑变化才收起 + 重解目标屏 + 允许再弹一次多屏引导。
            OnDisplayChanged(dpiChanged: msg == NativeMethods.WM_DPICHANGED);
        }
        return IntPtr.Zero;
    }

    // ---------------- BUG-001：热角 / 中键双击（WH_MOUSE_LL，无轮询） ----------------

    private void InstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        try
        {
            _mouseProc = MouseHookProc; // 必须持有引用
            _mouseHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _mouseProc, NativeMethods.GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
            {
                LogLaunch("!! [唤起] 鼠标钩子安装失败，热角与中键双击不可用（热键不受影响）");
            }
            else
            {
                LogLaunch($"[唤起] 鼠标钩子已安装：热角={App.Config.HotCornerEnabled}/{App.Config.HotCornerPosition}"
                    + $" 中键双击={App.Config.MiddleDoubleClickEnabled}");
            }
        }
        catch (Exception ex)
        {
            LogLaunch("!! [唤起] 鼠标钩子异常: " + ex.Message);
        }
    }

    private void UninstallMouseHook()
    {
        try
        {
            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }
        catch
        {
            // 退出期卸载失败不影响进程结束
        }
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // BUG-059：不能在 IsVisible 时整体短路——热角"显示后再进角隐藏"要靠钩子送 WM_MOUSEMOVE；
        // 只有中键双击唤起是纯隐藏态职责（CheckMiddleDoubleClick 内自行挡可见态）
        if (nCode < NativeMethods.HC_ACTION)
        {
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        try
        {
            var msg = wParam.ToInt32();
            if (msg is NativeMethods.WM_MOUSEMOVE or NativeMethods.WM_MBUTTONDOWN)
            {
                var info = System.Runtime.InteropServices.Marshal
                    .PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                if (msg == NativeMethods.WM_MOUSEMOVE)
                {
                    CheckHotCorner(info.pt);
                }
                else
                {
                    CheckMiddleDoubleClick();
                }
            }
        }
        catch
        {
            // 钩子内异常必须吞掉：否则会被系统摘除钩子
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>热角：进入角落判定区触发一次，离开后重新武装。全屏应用前台时静默忽略。</summary>
    private void CheckHotCorner(NativeMethods.POINT pt)
    {
        if (!App.Config.HotCornerEnabled) return;
        // 启动器自身可见时它就是全屏顶置前台窗口，SHQueryUserNotificationState 会把自己
        // 误判成"全屏应用"（QUNS_BUSY）→ 热角被吞，表现为"显示后再进角落无法隐藏"（BUG-059）
        if (!IsVisible && NativeMethods.IsFullscreenAppForeground()) return; // BUG-002

        int w, h;
        try
        {
            w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        }
        catch
        {
            return;
        }
        if (w <= 0 || h <= 0) return;

        var pos = App.Config.HotCornerPosition ?? "TopLeft";
        var inside = pos switch
        {
            "TopRight" => pt.X >= w - HotCornerSizePx && pt.Y < HotCornerSizePx,
            "BottomLeft" => pt.X < HotCornerSizePx && pt.Y >= h - HotCornerSizePx,
            "BottomRight" => pt.X >= w - HotCornerSizePx && pt.Y >= h - HotCornerSizePx,
            _ => pt.X < HotCornerSizePx && pt.Y < HotCornerSizePx
        };

        if (!inside)
        {
            _hotCornerArmed = true; // 离开角落 → 重新武装
            return;
        }
        if (!_hotCornerArmed) return;
        _hotCornerArmed = false;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // 热角切换：已经在显示就隐藏，否则唤起（设置里可关成"只唤起"）
            // BUG-071：设置窗打开时不隐藏，避免改设置的过程中网格被热角收走
            if (App.Config.HotCornerToggle && IsVisible && !_hideAnimating
                && (System.Windows.Application.Current as App)?.SettingsOpen != true)
            {
                LogLaunch($"[热角] {pos} 触发隐藏");
                HideAnimated();
                return;
            }
            LogLaunch($"[热角] {pos} 触发唤起");
            ShowGrid();
        }));
    }

    /// <summary>中键双击唤起（阈值取系统双击时间，默认 500ms 内取 400ms 更跟手）</summary>
    private void CheckMiddleDoubleClick()
    {
        if (!App.Config.MiddleDoubleClickEnabled) return;
        if (IsVisible) return; // 可见时钩子已放行（服务热角），中键唤起仍是隐藏态职责
        if (!IsVisible && NativeMethods.IsFullscreenAppForeground()) return; // BUG-002

        var threshold = Math.Min(MiddleDoubleClickMs,
            Math.Max(200, System.Windows.Forms.SystemInformation.DoubleClickTime));
        var now = DateTime.UtcNow;
        if ((now - _lastMiddleDown).TotalMilliseconds <= threshold)
        {
            _lastMiddleDown = DateTime.MinValue;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogLaunch("[中键] 双击触发唤起");
                ShowGrid();
            }));
            return;
        }
        _lastMiddleDown = now;
    }

    private void SettingsBtn_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        e.Handled = true;
        (System.Windows.Application.Current as App)?.OpenSettings();
    }

    private void HandleHorizontalWheel(int delta)
    {
        // 双指右滑（delta>0）→ 下一页；左滑 → 上一页
        HandleWheel(delta, sign: +1);
    }

    /// <summary>
    /// 滚轮/触控板翻页手势核心（sign：delta>0 时对应的页偏移方向）。
    /// 一次手势只翻一页；两次"主动滑动"之间间隔 ≥120ms 即算新手势（惯性尾事件间隔
    /// 通常 &lt;60ms，不会误断）。BUG-065：翻页后同一连续手势追加累计 ≥WheelCoastAccum
    /// 也可接力翻页——触控板持续滚动不再需要"停顿 120ms"才能翻下一页。
    /// BUG-068：快速大幅甩动（单事件 ≥88）整段只翻一页，避免一次滑动翻两页。
    /// </summary>
    /// <summary>
    /// 滚轮 / 触控板翻页手势核心（sign：delta&gt;0 时对应的页偏移方向）。
    ///
    /// 一次"主动滑动"翻一页：同一手势内累计够量只翻一页；快速甩动（单事件 ≥88）整段只翻一页。
    /// 同一手势持续滚动可以接力（WheelCoastAccum），触控板长滑不会卡在第二页。
    ///
    /// v2.0 T1：动画期间不再排队 —— 新输入直接改目标，翻页动画就地续接（可打断）。
    /// 所以这里没有任何 "_animating" 分支，也不需要 pending 方向缓存。
    /// </summary>
    private void HandleWheel(int delta, int sign)
    {
        if (_dragging || _pageCount <= 1) return;
        var now = DateTime.UtcNow;
        var gapMs = (now - _lastWheel).TotalMilliseconds;
        _lastWheel = now;

        // 新手势段：距上次事件 ≥120ms（惯性尾事件间隔通常 <60ms，不会误断）
        if (gapMs >= WheelGestureResetMs)
        {
            _gestureFired = false;
            _wheelAccum = 0;
            _coastAccum = 0;
            _gesturePeak = 0;
            _flickGesture = false;
        }

        var abs = Math.Abs(delta);
        if (abs > _gesturePeak)
        {
            _gesturePeak = abs;
            if (abs >= WheelFlickPeak) _flickGesture = true; // 甩动判定：整段手势按"一页"处理
        }

        if (_gestureFired)
        {
            // 快速甩动：剩余量是惯性/同一次划动的延续，不再接力（否则一次滑动翻两页）
            if (_flickGesture) return;

            // 同一手势的后续事件（含惯性尾）：追加累计够距离就接力翻页。
            // 边界处不接力回弹（避免连续抖动）。
            _coastAccum += abs;
            if (_coastAccum < WheelCoastAccum) return;
            _coastAccum = 0;
            _wheelAccum = 0;
            var target = _currentPage + Math.Sign(delta) * sign;
            if (target >= 0 && target < _pageCount) StepPage(Math.Sign(delta) * sign);
            return;
        }

        _wheelAccum += abs;
        if (_wheelAccum < WheelFireAccum) return;

        _gestureFired = true;
        _wheelAccum = 0;
        _coastAccum = 0;
        StepPage(Math.Sign(delta) * sign);
    }



    /// <summary>Mac 风格边界回弹：内容朝滑动方向短暂位移后弹回原位（BackEase 过冲）</summary>
    /// <summary>
    /// Mac 风格边界回弹：内容朝滑动方向短暂位移后弹回。
    /// v2.0：位移走 EdgeShift（所有在册槽共享的额外像素偏移），不再改单个页的 RenderTransform ——
    /// 这样回弹与三槽翻页可以共存，不会被翻页落位覆盖掉。
    /// </summary>
    private void BounceAtEdge(int pageDelta)
    {
        if (_edgeBouncing || pageDelta == 0) return;
        if (_pageCount <= 1 || _flipLoopRunning) return;
        _edgeBouncing = true;
        MarkScene("page");

        var w = Math.Max(320, PageHost.ActualWidth);
        var peak = -Math.Sign(pageDelta) * Math.Min(52, w * 0.05); // 下页 → 内容左移；上页 → 右移
        // NFR-14/EX-65：reduce-motion 时去程/回程都压到 ≤80ms，且回弹不带过冲
        var outMs = _reduceMotion ? 30 : 110;
        var backMs = MotionMs(320);
        var kf = new DoubleAnimationUsingKeyFrames();
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(outMs)))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        });
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(backMs)))
        {
            // EaseOutBack 在 reduce-motion 下自动退回 quartic（无过冲）
            EasingFunction = EaseOutBack(0.5)
        });
        kf.Completed += (_, _) => EndEdgeBounce();
        EdgeShift = 0;
        BeginAnimation(EdgeShiftProperty, kf);
        LogLaunch($"[翻页] 第 {_currentPage + 1} 页边界回弹（方向 {pageDelta:+0;-0}，{outMs}+{backMs}ms）");
    }

    /// <summary>收掉边界回弹（回弹中被有效翻页打断、或动画正常结束）</summary>
    private void EndEdgeBounce()
    {
        if (!_edgeBouncing) return;
        _edgeBouncing = false;
        BeginAnimation(EdgeShiftProperty, null);
        EdgeShift = 0;
    }

    private System.Windows.Threading.DispatcherTimer CreateEnvChangeTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            // v2.6.0：关掉「自动发现新软件」后不再被动扫描（用户显式操作的那几处不受影响）
            if (!App.Config.AutoRefresh) return;
            _ = DiffScanAsync("安装变化通知");
        };
        return t;
    }

    /// <summary>BUG-070：常驻期间定时差量扫描。卸载程序不一定广播 WM_SETTINGCHANGE，
    /// 靠唤起时扫描仍会漏"一直开着不关"的场景，这里 3 分钟兜底一次。</summary>
    private void StartPeriodicDiffScan()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        t.Tick += (_, _) =>
        {
            if (_isScanning) return;
            if (!App.Config.AutoRefresh) return; // v2.6.0：自动发现关闭 → 不被动扫
            _ = DiffScanAsync("定时差量扫描");
        };
        t.Start();
    }

    public void DisposeHotkey()
    {
        if (_hotkeyRegistered && _source is not null)
        {
            NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
            _hotkeyRegistered = false;
        }
    }

    /// <summary>BUG-004：开机自启路径只创建窗口句柄（注册热键、应用背景），不 Show、不抢前台。</summary>
    public void EnsureCreated()
    {
        try
        {
            new WindowInteropHelper(this).EnsureHandle();
            LogLaunch("[启动] 自启路径：窗口句柄已创建，保持隐藏驻留");
        }
        catch (Exception ex)
        {
            LogLaunch("!! [启动] 创建窗口句柄失败: " + ex.Message);
        }
    }

    public void ShowGrid()
    {
        _suppressHide = true;
        CloseFolder();
        ExitWiggle();
        ExitSearch();
        FitToScreen();

        // BUG-003：先记住唤起前的前台窗口，隐藏时归还焦点
        CaptureForegroundWindow();

        var wasHidden = !IsVisible;
        // v2.0（T2-B）：快照必须在 Show 之前抓，否则截到的是自己的窗口
        if (wasHidden) RefreshBackdropSnapshot();
        Show();
        Activate();
        _suppressHide = false;
        Focus();
        if (wasHidden) StatsStore.RecordOpen(); // BUG-016：唤起次数
        if (wasHidden) ResumeHiddenWork();     // v2.7.1：FPS 统计接回来
#if DEBUG
        if (wasHidden) BeginWakeTiming();      // v2.7.1：--memtest 的唤起延迟口径（Show→首帧）
#endif

        // BUG-060/069：窗口显隐后 DWM 亚克力材质可能失效（整块均匀灰）→ 显示后多个时机重载，
        // 单一 Loaded 时机不可靠：DWM 在窗口首帧合成前设置的背板会被丢弃，等真正合成完成才生效
        if (wasHidden) ScheduleBackdropRefresh();

        // v2.8.0（A-10/A-11）：唤起 = 淡入 180ms + 轻微弹性缩放 + 图标按行错峰（见 MainWindow.Motion.cs）。
        // 注意：整窗不挂 BitmapCache —— 全屏位图（2880×1920 ≈ 22MB）光栅化本身就可能吃掉一帧，
        // 且与 NFR-12 冲突。唤醒只需 opacity + scale，交给 GPU 合成即可（A-15）。
        MarkScene("wake"); // NFR-11：唤起场景单独取样
        PlayWakeMotion();
        if (wasHidden) PlayStagger(ActivePage);

        // v3.0.0（多屏）：窗口刚 Show 完，WPF 的 DpiScale 才真的切到目标屏 ——
        // 这里排队做一次物理像素吸附（混合 DPI 下第一次跨屏必然差一截，见 MainWindow.Displays.cs）。
        QueueReassert();
        if (wasHidden)
        {
            MaybeShowScreenGuide();     // FR-M02：多屏一次性引导
            ConsumeScreenLostToast();   // FR-M07：固定屏断连 → 回落提示（一次性）
            // v3.0.0（需求② S-D）：失效的手动项问一次要不要删。
            // 延后 700ms —— 唤起动画 + 错峰入场还没跑完，这时弹模态最刺眼。
            var missTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(700)
            };
            missTimer.Tick += (_, _) =>
            {
                missTimer.Stop();
                PromptMissingCustomItemsOnce();
            };
            missTimer.Start();
        }

        // FR-11 / BUG-070：每次唤起都做一次差量扫描（10s 去抖），卸载/新装的应用立刻同步。
        // 原来只在"距上次扫描超过重扫间隔（默认 10 分钟）"才扫，用户卸载后马上打开看不到变化。
        // MinValue 时说明还没完成过全量扫描，不能在空表上做差量（会把所有条目当新增）
        if (_lastScanAt != DateTime.MinValue
            && (DateTime.Now - _lastScanAt).TotalSeconds >= 10
            && App.Config.AutoRefresh)   // v2.6.0：自动发现关闭 → 唤起不扫
        {
            _ = DiffScanAsync("唤起差量扫描");
        }
    }

    /// <summary>v2.0（Flare 对标 T2-B/C）：backdrop=wallpaper/snapshot 档在唤起前准备一张模糊底。
    /// wallpaper 读壁纸原图（干净、有缓存），snapshot 抓屏（兜底）。
    /// 只能在窗口不可见时调用；失败则回退 DWM 亚克力（Image 保持 Collapsed）。</summary>
    private void RefreshBackdropSnapshot()
    {
        var source = App.BackdropSource;
        if (string.Equals(source, "system", StringComparison.OrdinalIgnoreCase) || AllowsTransparency)
        {
            BackdropShot.Visibility = Visibility.Collapsed;
            BackdropShot.Source = null;
            return;
        }

        var sw = Stopwatch.StartNew();
        var wall = string.Equals(source, "wallpaper", StringComparison.OrdinalIgnoreCase);
        // v3.0.0（需求① FR-M06）：快照 / 壁纸底图都按**目标屏**取，
        // 否则在副屏唤起时看到的是主屏那块壁纸（M-06 的验收点）。
        var bmp = wall
            ? BackdropWallpaper.Build(monitor: _activeMonitor)
            : BackdropSnapshot.Capture(monitor: _activeMonitor);

        // 壁纸档拿不到图（纯色壁纸、幻灯片、解码失败）→ 退回抓屏，宁可有一层底也不要空。
        // 可见时不能抓屏（会抓到自己），那种情况先保持原图，等下次唤起再说。
        if (bmp is null && wall && !IsVisible)
        {
            bmp = BackdropSnapshot.Capture(monitor: _activeMonitor);
            if (bmp is not null) LogLaunch("[backdrop] 壁纸不可用 → 退回落桌面快照");
        }

        // v2.6.1（固定快照档后的兜底）：抓屏在「显示器休眠 / 锁屏 / 安全桌面」时拿到的是全黑图
        // （实测 720×480、平均亮度=0）。这时宁可退回壁纸模糊，也不要把整个窗口画成黑底 ——
        // 用户锁屏回来第一次唤起就是这块底图。
        if (!wall && bmp is not null && BackdropSnapshot.LastMeanLuma < 6)
        {
            var alt = BackdropWallpaper.Build(monitor: _activeMonitor);
            if (alt is not null)
            {
                bmp = alt;
                wall = true;
                LogLaunch($"[backdrop] 抓屏全黑（平均亮度={BackdropSnapshot.LastMeanLuma:0}，"
                          + "多为锁屏/显示器休眠）→ 退回壁纸模糊");
            }
        }

        if (bmp is null)
        {
            BackdropShot.Visibility = Visibility.Collapsed;
            LogLaunch($"[backdrop] {source} 取底失败 → 回退 DWM 亚克力");
            return;
        }
        BackdropShot.Source = bmp;
        BackdropShot.Visibility = Visibility.Visible;
        if (App.DumpBackdrop)
        {
            // 真机验收用基准：卡片玻璃应该透出"这张图的同一块区域"
            try
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = System.IO.File.Create(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "launchdeck-backdrop.png"));
                enc.Save(fs);
                LogLaunch($"[backdrop] 已导出基准图 {System.IO.Path.GetTempPath()}launchdeck-backdrop.png");
            }
            catch (Exception ex) { LogLaunch($"!! [backdrop] 导出基准图失败：{ex.Message}"); }
        }
        var luma = wall ? BackdropWallpaper.LastMeanLuma : BackdropSnapshot.LastMeanLuma;
        LogLaunch($"[backdrop] {source} {bmp.PixelWidth}×{bmp.PixelHeight} 模糊底 {sw.Elapsed.TotalMilliseconds:F0}ms"
            + $" 平均亮度={(int)luma}");

        // 换底之后按新底图的亮度重算遮罩：浅色背景要压得更实，深色背景可以放开
        _backdropLuma = luma;
        if (!string.Equals(source, "system", StringComparison.OrdinalIgnoreCase))
            ApplyOverlayAlpha(App.Config.OverlayAlpha);
        // v2.3.1：卡片色层也跟着新底图的亮度走（否则浅色壁纸上的玻璃卡片会白字糊掉）
        ApplyCardTint();
    }

    /// <summary>全屏窗口尺寸：v3.0.0 起由 MainWindow.Displays.cs 的 FitToScreen 按**目标屏**铺满。
    /// 这里的旧实现已搬走，单屏路径逐行保留为 FitToPrimaryLegacy（FR-M10 回归保护）。</summary>

    // ---------------- BUG-003 前台焦点保存 / 归还 ----------------

    private void CaptureForegroundWindow()
    {
        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            var self = new WindowInteropHelper(this).Handle;
            if (fg == self) return; // 已在自己身上：保留上一次记录
            NativeMethods.GetWindowThreadProcessId(fg, out var pid);
            if (pid == (uint)Environment.ProcessId) return; // 本进程的其它窗口（设置页等）
            _previousForeground = fg;
            LogLaunch($"[焦点] 记录唤起前前台窗口 0x{fg.ToInt64():X}");
        }
        catch
        {
            // 记录失败则不做归还
        }
    }

    private void RestoreForegroundWindow()
    {
        var h = _previousForeground;
        _previousForeground = IntPtr.Zero;
        if (h == IntPtr.Zero) return;
        try
        {
            if (!NativeMethods.IsWindow(h) || !NativeMethods.IsWindowVisible(h)) return;
            if (NativeMethods.GetForegroundWindow() == h) return;

            var targetThread = NativeMethods.GetWindowThreadProcessId(h, out _);
            var selfThread = NativeMethods.GetCurrentThreadId();
            var attached = false;
            if (targetThread != 0 && targetThread != selfThread)
            {
                // 跨线程前台权限：短暂附加到目标线程，否则 SetForegroundWindow 会被系统拒绝
                attached = NativeMethods.AttachThreadInput(selfThread, targetThread, true);
            }
            NativeMethods.SetForegroundWindow(h);
            if (attached) NativeMethods.AttachThreadInput(selfThread, targetThread, false);
            LogLaunch("[焦点] 已交还原前台窗口");
        }
        catch (Exception ex)
        {
            LogLaunch("!! [焦点] 归还失败: " + ex.Message);
        }
    }

    /// <summary>BUG-020：200ms 防抖 —— 热键连击/托盘双击不会把网格"闪"一下</summary>
    public void ToggleGrid()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastToggleAt).TotalMilliseconds < ToggleDebounceMs) return;
        _lastToggleAt = now;

        if (IsVisible)
        {
            HideAnimated();
        }
        else
        {
            ShowGrid();
        }
    }

    private bool _hideAnimating;

    /// <summary>设计稿动效：网格隐藏 120ms 淡出（ease-out-quart），完成后真正 Hide 并归还焦点。
    /// v2.8.0（A-12）：叠加 1 → 0.985 的轻微缩小，总时长仍守 120ms。</summary>
    private void HideAnimated()
    {
        if (!IsVisible || _hideAnimating) return;
        // P-01/P-07：窗口要收起了，还开着的覆盖层先按"取消 / 已提示"收掉 ——
        // 免得下次唤起残留半张卡片，或引导卡没落盘又弹一次（HideScreenGuide 会写 WakeScreenAskDone）。
        if (DupCardLayer.Visibility == Visibility.Visible) CloseDupCard(DuplicateCardChoice.Cancel);
        if (ScreenGuide.Visibility == Visibility.Visible) HideScreenGuide();
        _hideAnimating = true;
        PlayHideMotion(FinishHide);
    }

    /// <summary>BUG-002：全屏应用切入前台时立即隐藏（跳过动画，避免残留在全屏画面上）</summary>
    private void HideImmediately()
    {
        if (!IsVisible) return;
        _hideAnimating = false;
        FinishHide();
    }

    private void FinishHide()
    {
        Root.BeginAnimation(OpacityProperty, null);
        Root.Opacity = 1;
        Root.RenderTransform = Transform.Identity;
        Hide();
        _hideAnimating = false;
        RestoreForegroundWindow(); // BUG-003

        // v2.7.1（E-01/E-02/E-05）：关上门就把没人看的活停掉
        PauseHiddenWork();
    }

    /// <summary>
    /// v2.7.1 一期：隐藏后的"该歇就歇"。
    ///
    /// 三个都是「没人看时还一直在干」的活：
    ///   ① FPS 统计定时器每秒算一次帧率、写一次 UI 文本、每 5 秒扫一遍分桶记日志；
    ///   ② 离屏页的 BitmapCache（整页光栅化位图）没人看也占着；
    ///   ③ 托管堆里已经用不掉的碎片，等 GC 自然回收要很久。
    ///
    /// 全屏启动器的热键速度取决于"窗口已在内存里"，这些清理都不影响它。
    /// </summary>
    private void PauseHiddenWork()
    {
        try
        {
            _hiddenAt = DateTime.UtcNow;
            _trimmedThisHide = false;

            if (_fpsTimer is { IsEnabled: true })
            {
                _fpsTimer.Stop();
                _fpsPausedByHide = true;
            }
            // 诊断行没必要留着一个格式化好的字符串（下次唤起 1 秒内会重写）
            FpsText.Text = string.Empty;

            ReleasePageCaches();   // 只管非当前页
            ScheduleIdleTrim();    // 3 秒后再说：别和隐藏动画/焦点归还抢时间

            LogLaunch("[mem] 隐藏 → 停 FPS 定时器、清离屏页缓存"
                + $"（fps 暂停={_fpsPausedByHide}）");
        }
        catch (Exception ex)
        {
            LogLaunch("!! [mem] 隐藏清理失败: " + ex.Message);
        }
    }

    /// <summary>v2.7.1（E-01）：唤起时把 FPS 统计接回来，采样窗口归零（否则首条样本的 fps 会被长间隔稀释成 0）</summary>
    private void ResumeHiddenWork()
    {
        try
        {
            _idleTrimTimer?.Stop();

            if (_fpsPausedByHide && _fpsTimer is not null)
            {
                _fpsFrames = 0;
                _fpsWindowStart = DateTime.UtcNow;
                _fpsNextSample = DateTime.UtcNow.AddSeconds(5);
                _fpsTimer.Start();
                _fpsPausedByHide = false;
                LogLaunch($"[mem] 唤起 → 恢复 FPS 定时器（隐藏 {(DateTime.UtcNow - _hiddenAt).TotalSeconds:F0}s）");
            }
        }
        catch (Exception ex)
        {
            LogLaunch("!! [mem] 唤起恢复失败: " + ex.Message);
        }
    }

    /// <summary>v2.7.1（E-05）：隐藏后延时 8s 做一次 GC + 清空工作集。
    /// 为什么是 8s 而不是立刻：清空工作集后首次唤起要软缺页，实测会让唤起慢 70ms 左右；
    /// 短暂开合（几秒内又唤起）的用户不该为这个买单，所以只对"确实离开了一会儿"的情况做。
    /// 只在真正空闲时执行 —— 拖拽中、翻页动画中、文件夹展开中都不碰。</summary>
    private void ScheduleIdleTrim()
    {
        _idleTrimTimer?.Stop();
        _idleTrimTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _idleTrimTimer.Tick += (_, _) =>
        {
            _idleTrimTimer!.Stop();
            if (_trimmedThisHide || !CanTrimNow()) return;
            _trimmedThisHide = true;
            TrimIdleMemory();
        };
        _idleTrimTimer.Start();
    }

    private bool CanTrimNow() =>
        !IsVisible && !_dragging && !_animating && !_flipLoopRunning
        && FolderOverlay.Visibility != Visibility.Visible;

    private void TrimIdleMemory()
    {
        try
        {
            var p = Process.GetCurrentProcess();
            var gcBefore = GC.GetTotalMemory(false);
            var privBefore = p.PrivateMemorySize64;
            var wsBefore = p.WorkingSet64;

            // 两次收集：第一次回收，finalizer 跑完后再收一次才算干净
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: true);
            var gcAfter = GC.GetTotalMemory(false);

            // 实测：传 -1/-1（能清多少清多少）WS 450MB→20MB，唤起首帧多花 9~12ms（软缺页）；
            // 传"保留下限"的写法不会立刻生效（系统要等到内存压力才收），WS 基本不降 —— 所以用全清。
            var trimmed = NativeMethods.TrimWorkingSet(p.Handle);
            p.Refresh();

            LogLaunch($"[mem] 隐藏空闲 8s → GC {b2m(gcBefore)}→{b2m(gcAfter)}，"
                + $"Private {b2m(privBefore)}→{b2m(p.PrivateMemorySize64)}，"
                + $"WS {b2m(wsBefore)}→{b2m(p.WorkingSet64)}，Trim={trimmed}");

            static string b2m(long bytes) => $"{bytes / 1048576.0:F1}MB";
        }
        catch (Exception ex)
        {
            LogLaunch("!! [mem] 空闲回收失败: " + ex.Message);
        }
    }

    // ---------------- BUG-009 轻提示（非模态 Toast） ----------------

    public void ShowToast(string text, int ms = 2000)
    {
        try
        {
            ToastText.Text = text;
            ToastHost.BeginAnimation(OpacityProperty, null);
            ToastHost.Opacity = 1;
            ToastHost.Visibility = Visibility.Visible;

            if (_toastTimer is null)
            {
                _toastTimer = new System.Windows.Threading.DispatcherTimer();
                _toastTimer.Tick += (_, _) =>
                {
                    _toastTimer!.Stop();
                    ToastHost.Visibility = Visibility.Collapsed;
                };
            }
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(600, ms));
            _toastTimer.Start();
        }
        catch
        {
            // 提示失败不影响主流程
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loc.Changed -= OnLanguageSwitched;   // v2.9.0：换背景档会重建窗口，旧窗口不能继续响应
        UninstallMouseHook(); // BUG-001：窗口销毁前摘钩子，避免回调打到已关闭窗口
        base.OnClosed(e);
    }

    /// <summary>v2.9.0（I-02）：XAML 侧由 DynamicResource 自己重绘，这里补一次状态条这类拼出来的文本。</summary>
    private void OnLanguageSwitched()
    {
        try { RefreshStatus(); }
        catch (Exception ex) { LogLaunch("!! [i18n] 主窗文案刷新失败: " + ex.Message); }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // BUG-0040：主桌面偶发"Esc 不隐藏"，隔离桌面复现不出 —— 先在入口落一条带状态的日志，
        // 用户复现时可直接从 launch.log 看这次 Esc 到底走丢在哪一层（没到本函数 = 焦点问题）。
        if (e.Key == Key.Escape)
        {
            LogLaunch("[Esc] 进入 OnPreviewKeyDown "
                + $"搜索={_searchMode} 文件夹={FolderOverlay.Visibility == Visibility.Visible} "
                + $"整理={_wiggleMode} 重复卡={DupCardLayer.Visibility == Visibility.Visible} "
                + $"引导卡={ScreenGuide.Visibility == Visibility.Visible} "
                + $"空白菜单={BlankMenuLayer.Visibility == Visibility.Visible} "
                + $"图块菜单={MenuLayer.Visibility == Visibility.Visible} "
                + $"模态={_modalDialogOpen} 焦点内={IsKeyboardFocusWithin}");
        }

        // P-01：重复目标确认卡片优先吃掉 Esc（等同"取消"），不让 DispatcherFrame 卡住
        if (e.Key == Key.Escape && DupCardLayer.Visibility == Visibility.Visible)
        {
            CloseDupCard(DuplicateCardChoice.Cancel);
            e.Handled = true;
            return;
        }
        // v3.0.1（O-02）：多屏引导 / 空白菜单都是覆盖层，Esc 先关它们。
        // 引导卡没有「不再提示」了 —— × 与 Esc 都等价「跟随鼠标」（方案 §3.2.3 定稿）。
        if (e.Key == Key.Escape && ScreenGuide.Visibility == Visibility.Visible)
        {
            ApplyScreenGuideChoice(ScreenTarget.FollowMouse);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && BlankMenuLayer.Visibility == Visibility.Visible)
        {
            HideBlankMenu();
            e.Handled = true;
            return;
        }
        // 重命名中：其它按键全交给 TextBox，只在这里截住 Esc（否则会连文件夹视图一起关掉）
        if (MenuLayer.Visibility == Visibility.Visible && e.Key == Key.Escape)
        {
            HideTileMenu();
            e.Handled = true;
            return;
        }
        if (_renaming)
        {
            if (e.Key == Key.Escape)
            {
                CancelRename();
                e.Handled = true;
            }
            return;
        }

        // FR-50：非搜索状态下键入可打印字符 → 进入搜索（Alt/Ctrl 组合与系统键除外）
        TryStartSearch(e);
        if (e.Handled) return;

        switch (e.Key)
        {
            case Key.Escape:
                // 退出顺序：搜索 → 文件夹展开视图 → 多选 → wiggle → 隐藏网格
                if (_searchMode)
                {
                    ExitSearch();
                }
                else if (FolderOverlay.Visibility == Visibility.Visible)
                {
                    CloseFolder();
                }
                else if (_wiggleMode && _selected.Count > 0)
                {
                    ClearSelection();
                }
                else if (_wiggleMode)
                {
                    ExitWiggle();
                }
                else
                {
                    HideAnimated();
                }
                e.Handled = true;
                break;
            case Key.A:
                // 整理模式 Ctrl+A：全选当前页非空位
                if (_wiggleMode
                    && FolderOverlay.Visibility != Visibility.Visible
                    && !_searchMode
                    && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    SelectCurrentPage();
                    e.Handled = true;
                }
                break;
            case Key.Up or Key.Down or Key.Left or Key.Right:
                // 设计稿 a11y：方向键移动图标焦点（NFR-08 键盘全流程）
                MoveFocus(e.Key switch
                {
                    Key.Up => -_cols,
                    Key.Down => _cols,
                    Key.Left => -1,
                    _ => 1
                });
                e.Handled = true;
                break;
            case Key.Tab:
                // BUG-023：Tab / Shift+Tab 在图标间前后移动焦点（网格内焦点优先于全局热键）
                MoveFocus(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                e.Handled = true;
                break;
            case Key.Enter:
                // 无焦点时不拦截（搜索模式在搜索框处理）；有焦点则启动
                if (!_searchMode && FolderOverlay.Visibility != Visibility.Visible && _focusEntry is not null)
                {
                    var target = _focusEntry;
                    SetTileFocus(null);
                    LaunchItem(target);
                    e.Handled = true;
                }
                break;
            case Key.Delete:
                // 整理模式：Del 隐藏焦点条目
                if (_wiggleMode && _focusEntry is not null)
                {
                    var del = _focusEntry;
                    SetTileFocus(null);
                    HideEntry(del);
                    e.Handled = true;
                }
                break;
            case Key.PageUp:
                if (_pageCount > 1) { SetTileFocus(null); GoToPage(_currentPage - 1, animate: true); e.Handled = true; }
                break;
            case Key.PageDown:
                if (_pageCount > 1) { SetTileFocus(null); GoToPage(_currentPage + 1, animate: true); e.Handled = true; }
                break;
        }
    }

    // ---------------- 键盘焦点导航（设计稿 a11y：焦点环 2px 白描边） ----------------

    private AppEntry? _focusEntry;

    /// <summary>把焦点环移到指定条目；传 null 清除。只在活动页上寻址。</summary>
    private void SetTileFocus(AppEntry? entry)
    {
        if (_focusEntry is not null)
        {
            var old = GetTileFor(_focusEntry);
            if (old is not null)
            {
                old.BorderThickness = new Thickness(0);
            }
        }
        _focusEntry = entry;
        if (entry is null) return;
        var tile = GetTileFor(entry);
        if (tile is null)
        {
            _focusEntry = null;
            return;
        }
        tile.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
        tile.BorderThickness = new Thickness(2);
    }

    private void MoveFocus(int delta)
    {
        if (_searchMode || _wiggleMode || FolderOverlay.Visibility == Visibility.Visible) return;
        var slice = PageSlice(_currentPage).Where(x => x.Kind != "hole").ToList(); // 空位不可聚焦
        if (slice.Count == 0) return;
        var idx = _focusEntry is not null ? slice.FindIndex(x => ReferenceEquals(x, _focusEntry)) : -1;
        idx = idx < 0
            ? (delta > 0 ? 0 : slice.Count - 1)
            : Math.Clamp(idx + delta, 0, slice.Count - 1);
        SetTileFocus(slice[idx]);
    }

    /// <summary>在活动页里找条目对应的图块 Border（找不到返回 null）</summary>
    private System.Windows.Controls.Border? GetTileFor(AppEntry entry)
    {
        var page = ActivePage;
        foreach (var item in page.Items)
        {
            if (!ReferenceEquals(EntryOf(item), entry)) continue;
            if (page.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
            return FindItemDescendant(cp) as System.Windows.Controls.Border;
        }
        return null;
    }

    /// <summary>
    /// v3.0.4（规则 R8）：把 DragHiddenState 中登记的隐藏状态重新施加到三槽里所有已物化的图块。
    /// 翻页三槽复用 / RefreshAfterStructureChange / 抖动重播都会重建图块并把 Opacity 刷回 1，
    /// 所以每次重建后都要调用。遍历全部三槽（不只是 ActivePage）—— 被拖条目可能落在预热/相邻槽。
    /// </summary>
    private void ApplyDragHiddenVisual()
    {
        if (_dragHidden.Count == 0) return;
        foreach (var page in _slices)
        {
            foreach (var (slot, tile) in PageTiles(page).ToList())
            {
                var e = slot.Current;
                if (e is null || !_dragHidden.TryGetOpacity(e, out var op)) continue;
                // 先摘掉 Opacity 动画（入场淡入 HoldEnd 会盖回赋值），与 BeginItemDrag 同源。
                tile.BeginAnimation(OpacityProperty, null);
                tile.Opacity = op;
            }
        }
    }

    /// <summary>v3.0.4：松手/取消收尾，把 DragHiddenState 里所有条目在网格中的图块恢复不透明并清空状态。</summary>
    private void RestoreDragHiddenVisual()
    {
        if (_dragHidden.Count == 0) return;
        foreach (var page in _slices)
        {
            foreach (var (slot, tile) in PageTiles(page).ToList())
            {
                var e = slot.Current;
                if (e is null || !_dragHidden.TryGetOpacity(e, out _)) continue;
                tile.BeginAnimation(OpacityProperty, null);
                tile.Opacity = 1;
            }
        }
        _dragHidden.Clear();
    }

    private void Deactivated_AutoHide()
    {
        if (App.NoAutoHide) return;
        // v3.0.0（需求②）：原生「添加图标」对话框 / 失效确认框会抢焦点，
        // 此时收起网格在用户看来就是"点了添加，启动台自己没了"。
        if (_modalDialogOpen) return;
        // BUG-071：设置窗打开时网格保持显示，改设置能实时看到效果（设置窗会抢走激活）
        if ((System.Windows.Application.Current as App)?.SettingsOpen == true) return;
        // 重命名中：中文输入法候选窗等会瞬时抢走激活，此时隐藏窗口在用户看来就是"闪退"。
        // 编辑态一律不自动隐藏，等用户 Enter/Esc 或点空白处收尾。
        if (_renaming) return;
        // BUG-002：前台切到全屏应用（游戏/全屏视频）→ 立即隐藏，不留残影
        if (NativeMethods.IsFullscreenAppForeground())
        {
            LogLaunch("[窗口] 前台切换为全屏应用，立即隐藏（跳过动画）");
            HideImmediately();
            return;
        }
        if (!_isScanning && !_suppressHide)
        {
            HideAnimated();
        }
    }

    // ---------------- FR-30 布局计算 ----------------

    /// <summary>布局规范 v1.2：调 LayoutSpec.Solve 闭式求解，再应用手动覆盖。
    /// 边距 = 半个列宽（闭式），列数看宽、行数看高、图标填行。返回是否发生重排。</summary>
    private bool ComputeLayout(bool force = false)
    {
        // 全窗口 DIP 尺寸即求解输入（PageHost 覆盖全屏，上下留白由 band 公式给出）
        // v3.0.0：ScreenDip 已改为"目标屏 DIP"，混合 DPI 下不再拿主屏参数算副屏
        var (w, h) = ScreenDip;

        var L = LayoutSpec.Solve(w, h, searchVisible: true);
        var bandH = L.BandBottom - L.BandTop;

        // 设置页滑杆手动覆盖：各自只改一个变量，绝不触发联动（spec §07；0 = 该维度跟随屏幕）
        var cfg = App.Config;
        var manualCols = Math.Clamp(cfg.Columns, 0, LayoutLimits.MaxColsHard);
        var manualRows = Math.Clamp(cfg.Rows, 0, LayoutLimits.MaxRowsHard);
        var manualIcon = Math.Clamp(cfg.IconPx, 0, LayoutSpec.IconSteps[0]);

        // v2.6.0（方案 §2 F-2）：手动值一律按当前屏幕的「画得出」上限收口。
        // 老配置里存的 16 列 / 7 行 / 96px 在窄屏上画不出来（设置页曾承诺过），
        // 这里兜底，保证"滑块可拖到的每一个值都能 1:1 画出"。
        var maxCols = LayoutLimits.MaxCols(w);
        var maxRows = LayoutLimits.MaxRows(w, h);
        if (manualCols > maxCols)
        {
            LogLaunch($"[布局] 列数 {manualCols} 超过当前屏幕上限 {maxCols}（屏宽 {w:F0}）→ 取 {maxCols}");
            manualCols = maxCols;
        }
        if (manualRows > maxRows)
        {
            LogLaunch($"[布局] 行数 {manualRows} 超过当前屏幕上限 {maxRows}（屏幕 {w:F0}×{h:F0}）→ 取 {maxRows}");
            manualRows = maxRows;
        }
        if (manualCols > 0) L.Cols = Math.Clamp(manualCols, LayoutLimits.MinCols, maxCols);
        if (manualRows > 0) L.Rows = Math.Clamp(manualRows, LayoutLimits.MinRows, maxRows);
        if (manualIcon > 0)
        {
            // v2.1.2：手动档也要守密度上限。超过 56% 列宽后，图标两侧只剩十几像素，
            // 「落到图标上」与「落到它旁边」两块区域几乎重叠 —— 拖拽手感直接崩。
            // 超限时向下取最近的档位（不四舍五入：宁可小一档，也不让边界糊在一起）。
            // v2.6.2：再叠一条行高约束 —— 行距铺满后 pitch = bandH / rows，图标 + 标签得放得进去。
            var eff = LayoutLimits.ClampIcon(manualIcon, w, L.Cols, h, L.Rows);
            if (eff != manualIcon)
            {
                LogLaunch($"[布局] 图标 {manualIcon} 超过密度上限 " +
                          $"（列宽 {w / (L.Cols + 1):0} × {LayoutSpec.IconFillMax:P0}）→ 取 {eff}");
            }
            L.Icon = eff;
        }

        // 闸三 · 列数滞回 6%：屏宽卡在换列边界附近时维持原列数（手动列数不受限；DPI/显示器变更 force 重排）
        if (manualCols == 0 && !force && _cols > 0 && L.Cols != _cols && _lastLayoutW > 0
            && Math.Abs(w - _lastLayoutW) < _lastLayoutW * 0.06)
        {
            L.Cols = _cols;
        }
        LayoutSpec.ApplyGeometry(L, w, bandH); // 列宽/边距/行距永远重算，不接受外部赋值
        // v2.6.2：这里原来有一段「手动档把行距摊满 band、Air 清零」的特例，自动档走不到 ——
        // 同一组 7 列 × 5 行 × 96px 因此出现 134 与 178 两种行距。特例已并入 ApplyGeometry，
        // 现在两种模式同一套几何（详见 LayoutSpec.ApplyGeometry 注释）。

        var pageCount = (int)Math.Ceiling(Math.Max(1, Deck.Count) / (double)(L.Cols * L.Rows));
        if (!force && L.Cols == _cols && L.Rows == _rows && pageCount == _pageCount) return false;

        _cols = L.Cols;
        _rows = L.Rows;
        _pageCount = pageCount;
        _lastLayoutW = w;

        var icon = L.Icon;
        // v2.0.3：图块宽度不再固定"图标 + 16"。字号提到 16 之后那条只剩 6 个汉字的宽度，
        // 「华为应用市场」「Microsoft Store」这类名字会被提前截断。改为尽量吃满列宽：
        // 首选 图标 + 96，上限是列宽 − 20（两侧各留 10px 空档，防误触与视觉粘连），
        // 下限退回 图标 + 36（窄屏多列时至少保证一行短名字放得下）。
        var textRoom = Math.Max(icon + 36, Math.Min(icon + 96, L.CellW - 20));
        TileW = Math.Round(Math.Min(textRoom, L.CellW - 8));
        TileH = Math.Round(icon + LayoutSpec.LabelAllowanceFor(icon));  // 图标盒(+4) + 标签行，恰好收进行距
        // 整理模式角标：钉在图标右上角，不跟着图块宽度跑（图块宽已不再等于图标宽）
        BadgeMargin = new Thickness(2, -7, Math.Max(2, (TileW - icon) / 2 - 2), 0);
        IconSize = icon;
        IconBoxH = icon + 4;
        // 标签字号只在档位内变（半像素值不可辨，只会糊）
        NameFontSize = LayoutSpec.LabelFontFor(icon);
        FolderRadius = Math.Round(icon * 0.24); // 设计令牌：圆角 = 尺寸 × 24%
        CellW = L.CellW;
        CellH = L.PitchY;

        GridBlockW = Math.Round(_cols * CellW);  // cols × cellW = W − 2×margin
        GridBlockH = Math.Round(_rows * CellH);

        // ---- R-1 搜索框与网格可用区：随屏幕推导，不再写死 ----
        SearchBox.Width = L.SearchW;
        SearchBox.Height = LayoutSpec.SearchH;
        SearchBox.CornerRadius = new CornerRadius(LayoutSpec.SearchH / 2);
        SearchBox.Margin = new Thickness(0, L.SearchTop, 0, 0);
        HeaderStack.Height = L.SearchTop + LayoutSpec.SearchH;
        // 上下留白严格相等：air 均分在 band 两端（v3.0.0：用目标屏 DIP 高度，窗口还没 Show 时 ActualHeight 是 0）
        PageHost.Margin = new Thickness(0, L.BandTop + L.Air, 0,
            Math.Max(0, h - L.BandBottom + L.Air));

        // R-5 像素密度：解码宽 = min(256, ceil(图标 × DPI))（200 固定值在 200% 缩放下会放大 1.2 倍发虚）
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            IconCache.DecodeWidth = Math.Min(256, (int)Math.Ceiling(IconSize * dpi));
        }
        catch
        {
            // 窗口未完成可视化时跳过，保持默认解码宽
        }

        if (_currentPage >= _pageCount) _currentPage = _pageCount - 1;
        UpdateDots();
        RefreshStatus();
        LogLaunch($"   [布局] 屏幕 {w:F0}×{h:F0} → {_cols}列×{_rows}行 = {_cols * _rows}/页"
            + $"，{_pageCount} 页，图标 {IconSize:F0}，列宽 {CellW:F0}，左右边距 {L.MarginX:F0}，行距 {L.PitchY:F0}");
        if (_all.Count > 0) ResetPagesInstant();

        // v2.3.1：窗口尺寸/布局变了 → 卡片位置与玻璃裁切也要跟着重算（卡片是按成员数定的，尺寸不变，
        // 但屏幕正中变了：不重算的话玻璃里透出的就不是"卡片背后那块壁纸"了）
        if (_openFolder is not null) UpdateFolderGlassRect();

        // v2.6.0：实况条订阅方（设置页）刷新「当前屏幕实际生效」
        try { LayoutChanged?.Invoke(); } catch { /* 订阅方异常不影响布局 */ }

        return true;
    }

    /// <summary>v1.9.3 自检：拖拽建页 / 新页放置 / 空页回收 / 超容量接住。
    /// 走与真实拖拽完全相同的落库函数（CreateDragPage / PlaceEntryAt /
    /// AppendEntryToNewPage / TrimTrailingEmptyPages），全程快照，跑完恢复原布局。</summary>
    /// <summary>v1.9.4 自检：拖拽落点分区（左/中/右）、原位置隐身、合成文件夹预览。
    /// 全部走真实函数（ZoneOf / PlaceEntryBeside / ShowMergePreview / BeginItemDrag），
    /// 快照后恢复，不改动真实布局。</summary>
    private void RunDragZoneTest()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            var savedSlots = new List<AppEntry>(_slots);
            var savedPage = _currentPage;
            GoToPage(0, animate: false);
            UpdateLayout();

            var tiles = PageTiles(ActivePage).ToList();
            var entries = tiles.Where(x => x.Slot.Current is { } e && e.Kind != "hole")
                               .Select(x => x.Slot.Current!).ToList();

            // T0 命中测试基线：拖拽悬停/落点全靠 HitTestTile，先确认它对前 3 个图块有效
            var hitLog = new List<string>();
            foreach (var (slot, tile) in tiles.Take(3))
            {
                var c = tile.TranslatePoint(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2), PageHost);
                var hb = HitTestTile(c, exclude: null);
                hitLog.Add($"{slot.Name}→{(hb is null ? "null" : EntryOf(hb.DataContext)?.Name ?? "?")}");
            }
            LogLaunch($"[zonetest] T0 命中测试 {string.Join(" | ", hitLog)}"
                + $" → {(hitLog.All(x => !x.Contains("null")) ? "PASS" : "FAIL")}");

            // T1 分区判定：同一图块的 10% / 50% / 90% 横向位置
            if (tiles.Count > 0 && tiles[0].Tile is { } t0 && t0.ActualWidth > 0)
            {
                var o = t0.TranslatePoint(new System.Windows.Point(0, 0), PageHost);
                var w = t0.ActualWidth;
                var zl = ZoneOf(t0, new System.Windows.Point(o.X + w * 0.10, o.Y + t0.ActualHeight / 2));
                var zc = ZoneOf(t0, new System.Windows.Point(o.X + w * 0.50, o.Y + t0.ActualHeight / 2));
                var zr = ZoneOf(t0, new System.Windows.Point(o.X + w * 0.90, o.Y + t0.ActualHeight / 2));
                LogLaunch($"[zonetest] T1 分区 10%={zl} 50%={zc} 90%={zr}（期望 Left/Center/Right）"
                    + $" → {(zl == DropZone.Left && zc == DropZone.Center && zr == DropZone.Right ? "PASS" : "FAIL")}");
            }
            else LogLaunch("[zonetest] T1 FAIL：没有可测图块");

            // T2 插到目标左侧：把第 4 个条目搬到第 1 个条目左边
            if (entries.Count >= 4)
            {
                var d = entries[3];
                var ok = PlaceEntryBeside(d, entries[0], after: false);
                var di = _slots.IndexOf(d);
                var ai = _slots.IndexOf(entries[0]);
                LogLaunch($"[zonetest] T2 插到左侧 ok={ok} '{d.Name}'@{di} / '{entries[0].Name}'@{ai}"
                    + $"（期望 {di} = {ai - 1}）→ {(ok && di == ai - 1 ? "PASS" : "FAIL")}");

                // T3 插到目标右侧（同一个条目搬回去的邻位）
                var ok2 = PlaceEntryBeside(entries[0], d, after: true);
                var ai2 = _slots.IndexOf(entries[0]);
                var di2 = _slots.IndexOf(d);
                LogLaunch($"[zonetest] T3 插到右侧 ok={ok2} '{entries[0].Name}'@{ai2} / '{d.Name}'@{di2}"
                    + $"（期望 {ai2} = {di2 + 1}）→ {(ok2 && ai2 == di2 + 1 ? "PASS" : "FAIL")}");
            }
            else LogLaunch("[zonetest] T2/T3 SKIP：条目不足 4 个");

            // T4 原位置隐身 + T5 合成预览：两者都在同一次模拟拖拽里跑（更贴近真实状态）
            var appTiles = tiles.Where(x => x.Tile is Border && x.Slot.Current is { } e
                && e.Kind != "folder" && e.Kind != "hole").ToList();
            if (tiles.Count > 0 && tiles[0].Tile is Border pt && tiles[0].Slot.Current is { } pe)
            {
                _pressEntry = pe;
                _pressTile = pt;
                _pressInFolderCard = false;
                BeginItemDrag(new System.Windows.Point(ActualWidth / 2, ActualHeight / 2));
                var hidden = Math.Abs(pt.Opacity) < 0.01;
                CaptureSelfTest("drag-origin");

                // T5 合成预览（v2.2.1 / 规则 7）：目标**格内原地变形**，不再是浮层
                var dst = appTiles.FirstOrDefault(x => !ReferenceEquals(x.Slot.Current, pe));
                if (dst.Tile is Border dstTile && dst.Slot.Current is { } dstEntry)
                {
                    ShowMergePreview(dstTile, dstEntry);
                    var skin = FindTagged(dstTile, "merge-skin");
                    var skinImgA = FindTagged(skin, "merge-skin-a") as System.Windows.Controls.Image;
                    var skinImgB = FindTagged(skin, "merge-skin-b") as System.Windows.Controls.Image;
                    var shown = skin is { Visibility: Visibility.Visible };
                    var appPanelHidden = FindTagged(dstTile, "app-panel") is { Opacity: < 0.01 };
                    var iconOk = skinImgA?.Source is not null && skinImgB?.Source is not null;
                    // 定格终态再截图（90ms 淡入还在跑，直接截会拿到半透明）
                    if (skin is not null) { skin.BeginAnimation(OpacityProperty, null); skin.Opacity = 1; }
                    CaptureSelfTest("merge-preview");
                    HideMergePreview();
                    var cleared = skin is not null && skin.Visibility == Visibility.Collapsed
                        && FindTagged(dstTile, "app-panel") is { Opacity: > 0.99 } && _mergePreviewTarget is null;
                    LogLaunch($"[zonetest] T5 合成预览（格内变形）'{_pressEntry?.Name}' + '{dstEntry.Name}' "
                        + $"shown={shown} 应用面板隐藏={appPanelHidden} 双图标={iconOk} 收尾={cleared}"
                        + $" → {(shown && appPanelHidden && iconOk && cleared ? "PASS" : "FAIL")}");
                }
                else LogLaunch("[zonetest] T5 SKIP：没有第二个可测普通图标");

                AbortDrag("zonetest 收尾");
                var restored = Math.Abs(pt.Opacity - 1) < 0.01;
                LogLaunch($"[zonetest] T4 原位隐身 hidden={hidden} 收尾恢复={restored}"
                    + $" → {(hidden && restored ? "PASS" : "FAIL")}");
            }
            else LogLaunch("[zonetest] T4/T5 SKIP：没有可测图块");

            _slots = new List<AppEntry>(savedSlots);
            _currentPage = Math.Min(savedPage, _pageCount - 1);
            RefreshAfterStructureChange();
            SaveFoldersFromGrid();
            LogLaunch($"[zonetest] 恢复后 {_pageCount} 页 {DeckSignature()}（应与起始一致）");

            // T6（v1.9.6）：文件夹内拖成员 —— 原位置必须隐身；幽灵尺寸 = 图标尺寸且以鼠标为中心。
            // 必须等展开动效跑完再测：BUG-083 只在 Opacity 上还挂着 HoldEnd 动画时才复现。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(async () =>
            {
                await Task.Delay(420);
                var folder = _slots.FirstOrDefault(x => x.Kind == "folder" && x.Members is { Count: >= 2 });
                if (folder is null) { LogLaunch("[zonetest] T6 SKIP：没有可测文件夹"); return; }

                // 文件夹可能不在第 1 页：先翻到它所在页，容器才存在
                var pageSize = Math.Max(1, _cols * _rows);
                var folderPage = Math.Clamp(_slots.IndexOf(folder) / pageSize, 0, Math.Max(0, _pageCount - 1));
                GoToPage(folderPage, animate: false);
                UpdateLayout();
                var ftile = GetTileFor(folder);
                if (ftile is null) { LogLaunch($"[zonetest] T6 SKIP：第 {folderPage + 1} 页没有 '{folder.Name}' 的图块"); return; }

                OpenFolder(folder, ftile);
                await Task.Delay(700); // 成员入场动效（80 + 18n + 140ms）跑完
                var memberTile = FolderMemberTiles().FirstOrDefault();
                var member = memberTile is null ? null : EntryOf(memberTile.DataContext);
                if (memberTile is null || member is null)
                {
                    LogLaunch("[zonetest] T6 SKIP：成员容器未生成");
                    CloseFolder();
                    return;
                }

                var opacityBefore = memberTile.Opacity;
                _pressEntry = member;
                _pressTile = memberTile;
                _pressInFolderCard = true;
                var pt = new System.Windows.Point(ActualWidth / 2, ActualHeight / 2);
                BeginItemDrag(pt);
                Ghost.UpdateLayout();
                var hidden = Math.Abs(memberTile.Opacity) < 0.01;
                var ghostW = Ghost.ActualWidth;
                var centerX = GhostMove.X + ghostW / 2;
                var dx = centerX - pt.X;
                var dy = GhostMove.Y + Ghost.ActualHeight / 2 - pt.Y;
                CaptureSelfTest("drag-member");
                LogLaunch($"[zonetest] T6 文件夹成员 '{member.Name}' 本体隐身={hidden}"
                    + $"（拖前 opacity={opacityBefore:F2}）幽灵 {ghostW:F0}px / 图标 {IconSize:F0}px，"
                    + $"中心偏差 ({dx:F1}, {dy:F1})px"
                    + $" → {(hidden && Math.Abs(ghostW - IconSize) < 0.6 && Math.Abs(dx) < 0.6 && Math.Abs(dy) < 0.6 ? "PASS" : "FAIL")}");

                AbortDrag("zonetest T6 收尾");
                _pressInFolderCard = false;
                CloseFolder();
                LogLaunch($"[zonetest] T6 收尾：成员 opacity={memberTile.Opacity:F2}（期望 1.00）");
                await Task.Delay(340); // 等文件夹收起动画（MotionFolder 240ms）走完，否则面板会挡住 T11 的截图

                // T11（v2.0 T3）：文件夹"微开" —— 拖拽悬停在已有文件夹中心时，毛玻璃容器提亮 +
                // 描边 1.0→1.5，明确预告"松手会放进这个文件夹"。旧版只有 1.08 放大，
                // 和普通图标 hover 长得一样，用户看不出落点语义。
                var fBox = FindVisualChild<Border>(ftile, b => string.Equals(b.Tag as string, "folderbox", StringComparison.Ordinal));
                if (fBox is not null)
                {
                    var bg0Brush = fBox.Background;
                    var bt0 = fBox.BorderThickness.Left;
                    PeekFolder(ftile as FrameworkElement, true);

                    var bgNow = fBox.Background as SolidColorBrush;
                    var bt1 = fBox.BorderThickness.Left;
                    var brushSwapped = !ReferenceEquals(fBox.Background, bg0Brush);
                    var colorAnimating = bgNow?.HasAnimatedProperties == true;
                    var scaleAnimating = VisualOf(ftile).Scale.HasAnimatedProperties;

                    // 定格到终态再截图：150ms 淡入还在跑，直接截只能拿到半透明的提亮
                    if (bgNow is not null)
                    {
                        bgNow.BeginAnimation(SolidColorBrush.ColorProperty, null);
                        bgNow.Color = Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF);
                    }
                    if (fBox.BorderBrush is SolidColorBrush bb)
                    {
                        bb.BeginAnimation(SolidColorBrush.ColorProperty, null);
                        bb.Color = Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF);
                    }
                    // 缩放也定格到终态，否则截图里是 1.08 的半程
                    var sc = VisualOf(ftile).Scale;
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    sc.ScaleX = 1.12;
                    sc.ScaleY = 1.12;
                    CaptureSelfTest("folder-peek");

                    PeekFolder(ftile as FrameworkElement, false);
                    AnimateScale(ftile, 1.0, DesignTokens.MotionFast);
                    AnimateLift(ftile, 0, DesignTokens.MotionFast);
                    var bt2 = fBox.BorderThickness.Left;

                    var peekOk = brushSwapped && colorAnimating && bt1 > bt0 + 0.2 && Math.Abs(bt2 - bt0) < 0.01;
                    LogLaunch($"[zonetest] T11 文件夹微开 '{folder.Name}' "
                        + $"底色换刷={brushSwapped} 颜色动画={colorAnimating} 描边 {bt0:F1}→{bt1:F1}→{bt2:F1} "
                        + $"缩放动画={scaleAnimating} → {(peekOk && scaleAnimating ? "PASS" : "FAIL")}");
                }
                else LogLaunch("[zonetest] T11 SKIP：文件夹容器里找不到 folderbox");

                // T7（v1.9.6）：文件夹成员拖出 → 按落点插入 + 挤掉空位，网格必须连续、无洞
                await Task.Delay(260);
                var snapAll = new List<AppEntry>(_all);
                var snapSlots = new List<AppEntry>(_slots);
                var snapPage = _currentPage;
                var f2 = _slots.FirstOrDefault(x => x.Kind == "folder" && x.Members is { Count: >= 3 })
                         ?? _slots.FirstOrDefault(x => x.Kind == "folder" && x.Members is { Count: >= 2 });
                if (f2?.Members is not { Count: >= 2 } members2)
                {
                    LogLaunch("[zonetest] T7 SKIP：没有成员 ≥2 的文件夹");
                    return;
                }
                var snapMembers = members2.ToList();
                var dragged2 = members2[^1];
                GoToPage(0, animate: false);
                UpdateLayout();
                var pageSize2 = Math.Max(1, _cols * _rows);
                var target2 = Math.Min(_slots.Count - 1, Math.Max(1, pageSize2 / 2)); // 第 1 页中间格
                DropMemberOutOfFolder(f2, dragged2, target2);
                var landedAt = _slots.IndexOf(dragged2);
                // BUG-087 断言：落点页没有残留空位，且后面页的图标没有被拉进落点页
                var holesPage1 = _slots.Take(pageSize2).Count(s => s.Kind == "hole");
                var page1Before = new HashSet<AppEntry>(snapSlots.Take(pageSize2).Where(s => s.Kind != "hole"));
                page1Before.Add(dragged2);
                var pulledIn = _slots.Take(pageSize2).Any(s => s.Kind != "hole" && !page1Before.Contains(s));
                LogLaunch($"[zonetest] T7 拖出排序 '{dragged2.Name}' 落点 {target2} → 实际 {landedAt}，"
                    + $"落点页空位 {holesPage1} 个，跨页倒灌={pulledIn}，共 {_slots.Count} 格"
                    + $" → {(holesPage1 == 0 && landedAt == target2 && !pulledIn ? "PASS" : "FAIL")}");

                // 还原：成员表 + 格位 + 顶层顺序都回到自检前
                f2.Members ??= new List<AppEntry>();
                f2.Members.Clear();
                f2.Members.AddRange(snapMembers);
                f2.RefreshFolderVisual();
                _all = new List<AppEntry>(snapAll);
                _slots = new List<AppEntry>(snapSlots);
                RefreshAfterStructureChange();
                GoToPage(Math.Min(snapPage, Math.Max(0, _pageCount - 1)), animate: false);
                SaveFoldersFromGrid();
                LogLaunch($"[zonetest] T7 恢复后 {_pageCount} 页 {DeckSignature()}（应与起始一致）");

                // T8（v1.9.9）：跨页拖拽落到"下一页的空位区" —— 落定后落点页必须压紧
                // （用户看到的是"图标停在行末、左边空一排"，即 BUG-088）。
                await Task.Delay(120);
                var snapAll3 = new List<AppEntry>(_all);
                var snapSlots3 = new List<AppEntry>(_slots);
                var snapPage3 = _currentPage;
                var pageSize3 = Math.Max(1, _cols * _rows);
                var pool3 = _slots.Where(s => s.Kind != "hole").ToList();
                if (pool3.Count >= pageSize3 + 5)
                {
                    // 造场景：第 1 页排满，第 2 页只有 5 个（其余是空位）
                    var testSlots = new List<AppEntry>(pool3.Take(pageSize3));
                    testSlots.AddRange(pool3.Skip(pageSize3).Take(5));
                    while (testSlots.Count < pageSize3 * 2) testSlots.Add(CreateHole());
                    _slots = testSlots;
                    _currentPage = 1;
                    UpdateLayout();

                    var moved3 = _slots[0];
                    var dropCell3 = pageSize3 + 25; // 第 2 页第 26 格（空位区中间）
                    var ok3 = PlaceEntryAt(moved3, dropCell3, fromSlots: true);
                    var page2Items = PageSlice(1).Count(x => x.Kind != "hole");
                    var page2Holes = PageSlice(1).Count(x => x.Kind == "hole");
                    var landed3 = _slots.IndexOf(moved3);
                    var expect3 = pageSize3 + 5; // 5 条之后（第 6 条），页面从左上起排
                    LogLaunch($"[zonetest] T8 跨页落到空位 ok={ok3} 落点 {dropCell3} → 实际 {landed3}"
                        + $"（期望 {expect3}），第 2 页 {page2Items} 条 / 空位 {page2Holes} 个"
                        + $" → {(ok3 && landed3 == expect3 && page2Holes == 0 && page2Items == 6 ? "PASS" : "FAIL")}");

                    _all = new List<AppEntry>(snapAll3);
                    _slots = new List<AppEntry>(snapSlots3);
                    _currentPage = Math.Min(snapPage3, Math.Max(0, _pageCount - 1));
                    RefreshAfterStructureChange();
                    SaveFoldersFromGrid();
                    LogLaunch($"[zonetest] T8 恢复后 {_pageCount} 页 {DeckSignature()}（应与起始一致）");
                }
                else LogLaunch($"[zonetest] T8 SKIP：条目不足（{pool3.Count} < {pageSize3 + 5}）");

                // T9（v1.1.2，FR-69）：按住 0–500ms 只允许保持在 0.94，不得出现 1.04 蓄力脉冲
                var tile9 = PageTiles(ActivePage).Select(x => x.Tile).FirstOrDefault();
                if (tile9 is not null)
                {
                    AnimateScale(tile9, 0.94, DesignTokens.MotionPress,
                        new QuadraticEase { EasingMode = EasingMode.EaseOut });
                    var lo = 2.0;
                    var hi = 0.0;
                    var settle = true;
                    for (var i = 0; i < 30; i++) // ≈480ms
                    {
                        await Task.Delay(16);
                        var s = VisualOf(tile9).Scale.ScaleX;
                        // 前 128ms 是"从当前值收敛到 0.94"的过渡段（按下动画 MotionPress=70ms），
                        // 不计入区间 —— 否则起点值（可能还停在上一个动画的 0.96）会被误判成脉冲。
                        // FR-69 要验的是"到达 0.94 之后不再起伏"，只统计稳态段。
                        if (i < 8) continue;
                        lo = Math.Min(lo, s);
                        hi = Math.Max(hi, s);
                        if (s < 0.93 || s > 0.95) settle = false;
                    }
                    ResetTileVisual(tile9);
                    LogLaunch($"[zonetest] T9 按住 480ms scale 区间 [{lo:F3}, {hi:F3}]，100ms 后稳定={settle}"
                        + $"（期望稳态恒 ≈0.94、无 1.04 脉冲） → {(settle && hi < 0.96 && lo > 0.92 ? "PASS" : "FAIL")}");
                }
                else LogLaunch("[zonetest] T9 SKIP：当前页没有图块");

                // T10（v1.1.2，FR-62/63）：翻页期间进出两页都要挂降档，动画结束自动恢复。
                // 实测结论：逐块缓存比不挂更慢 → 翻页改为"整页一份 BitmapCache + LowQuality"，
                // 所以这里断言的是**页面级**缓存（不是每块图块）。
                if (_pageCount > 1)
                {
                    var backPage = _currentPage == 0 ? 1 : 0;
                    var visibleBefore = _currentPage;
                    GoToPage(backPage, animate: true);
                    await Task.Delay(100); // 动画进行中
                    // v2.0：三槽轮转，降档挂在"在册且在屏"的槽上（可能落在 PageA/PageC）
                    int CachedCount() => _slices.Count(p => p.Visibility == Visibility.Visible && p.CacheMode is BitmapCache);
                    int LqCount() => _slices.Where(p => p.Visibility == Visibility.Visible)
                        .SelectMany(ImagesOf)
                        .Count(i => RenderOptions.GetBitmapScalingMode(i) == BitmapScalingMode.LowQuality);
                    var inFlight = CachedCount();
                    var lqNow = LqCount();
                    await Task.Delay(700); // 动画结束 + 收尾
                    var afterFlip = CachedCount();
                    var lqAfter = LqCount();
                    LogLaunch($"[zonetest] T10 翻页降档：动画中 页面缓存 {inFlight}/{_slicePage.Count(p => p >= 0)}、"
                        + $"LowQuality 图标 {lqNow} 个；结束后 缓存 {afterFlip}、LowQuality {lqAfter}"
                        + $" → {(inFlight >= 1 && lqNow > 0 && afterFlip == 0 && lqAfter == 0 ? "PASS" : "FAIL")}");
                    GoToPage(visibleBefore, animate: false);
                }
                else LogLaunch("[zonetest] T10 SKIP：只有 1 页");

                // T12（v2.0.1）：整理模式下翻页 —— 抖动不能被"清掉再重挂"打断，
                // 也不能因为翻页重装槽位而让新页图标不抖。
                if (_pageCount >= 2)
                {
                    int WiggleCount(ItemsControl p) => PageTiles(p)
                        .Count(x => VisualOf(x.Tile).Wobble.HasAnimatedProperties);
                    int SlotCount(ItemsControl p) => PageTiles(p)
                        .Count(x => EntryOf(x.Tile.DataContext) is { Kind: not "hole" });

                    EnterWiggle();
                    await Task.Delay(160);
                    var beforePage = ActivePage;
                    var beforeCount = WiggleCount(beforePage);
                    var beforeNeed = SlotCount(beforePage);

                    var targetPage = (_currentPage + 1) % _pageCount;
                    GoToPage(targetPage, animate: true);
                    await Task.Delay(200);   // 动画中途：旧页必须还在抖
                    var midCount = WiggleCount(beforePage);
                    await Task.Delay(700);   // 等落位 + 补挂

                    var nowPage = ActivePage;
                    var nowCount = WiggleCount(nowPage);
                    var nowNeed = SlotCount(nowPage);

                    var midOk = midCount == beforeCount && beforeCount > 0 && beforeCount == beforeNeed;
                    var endOk = nowCount == nowNeed && nowCount > 0;
                    LogLaunch($"[zonetest] T12 整理模式翻页：翻页前 {beforeCount}/{beforeNeed} 块在抖，"
                        + $"动画中途 {midCount} 块（应仍为 {beforeCount}），落位后当前页 {nowCount}/{nowNeed} 块"
                        + $" → {(midOk && endOk ? "PASS" : "FAIL")}");

                    ExitWiggle();
                    GoToPage(0, animate: false);
                }
                else LogLaunch("[zonetest] T12 SKIP：不足 2 页");

                // T13（v2.0.1 BUG-102）：第 3 页前面凭空出现空位（用户截图 p3:2/4）时，
                // 落库前必须被自动压紧回 p3:2/2。这里直接在内存里造这个坏状态验证兜底。
                {
                    var ps13 = Math.Max(1, _cols * _rows);
                    var savedSlots13 = new List<AppEntry>(_slots);
                    var savedPage13 = _currentPage;
                    var savedCount13 = _pageCount;
                    try
                    {
                        // 精确复刻用户截图的状态：p1/p2 原样，第 3 页"前两格空、后两格有条目"= p3:2/4
                        var reals13 = savedSlots13.Where(x => x.Kind != "hole").ToList();
                        var fake13 = new List<AppEntry>();
                        for (var i = 0; i < ps13 * 2 && i < savedSlots13.Count; i++) fake13.Add(savedSlots13[i]);
                        while (fake13.Count < ps13 * 2) fake13.Add(CreateHole());
                        fake13.Add(CreateHole());
                        fake13.Add(CreateHole());
                        fake13.Add(reals13[0]);
                        fake13.Add(reals13[1]);
                        _slots = fake13;
                        _pageCount = Math.Max(_pageCount, 3);

                        static int LeadHoles(List<AppEntry> slots, int start, int pageSize)
                        {
                            var n = 0;
                            var end = Math.Min(slots.Count, start + pageSize);
                            for (var i = start; i < end && slots[i].Kind == "hole"; i++) n++;
                            return n;
                        }
                        var leadBefore = LeadHoles(_slots, ps13 * 2, ps13);
                        var sigBefore = DeckSignature();
                        NormalizePageStarts();
                        var leadAfter = LeadHoles(_slots, ps13 * 2, ps13);
                        var sigAfter = DeckSignature();
                        var ok13 = leadBefore >= 2 && leadAfter == 0;
                        LogLaunch($"[zonetest] T13 前导空位兜底：第 3 页前导空位 {leadBefore} → {leadAfter}，"
                            + $"签名 {sigBefore} → {sigAfter} → {(ok13 ? "PASS" : "FAIL")}");
                    }
                    finally
                    {
                        _slots = new List<AppEntry>(savedSlots13);
                        _currentPage = savedPage13;
                        _pageCount = savedCount13;
                        RefreshAfterStructureChange();
                        LogLaunch($"[zonetest] T13 已恢复：{DeckSignature()}");
                    }
                }
            }));
        }));
    }

    /// <summary>自检用：把当前窗口离屏渲染成 %TEMP%\launchdeck-{name}.png（仅 DEBUG 自检路径调用）</summary>
    private void CaptureSelfTest(string name)
    {
        try
        {
            UpdateLayout();
            var w = Math.Max(1, (int)Math.Round(ActualWidth));
            var h = Math.Max(1, (int)Math.Round(ActualHeight));
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(this);
            var path = Path.Combine(Path.GetTempPath(), $"launchdeck-{name}.png");
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
            LogLaunch($"[zonetest] 截图 {path}");
        }
        catch (Exception ex)
        {
            LogLaunch("!! [zonetest] 截图失败: " + ex.Message);
        }
    }

    /// <summary>NFR-11a：翻页 / 展开基准（--flipbench，发布版可用）。
    /// 连续翻页 6 次（往返换向，避免撞到页边界回弹）、再展开收起一次文件夹，
    /// 覆盖 ≥3s 的翻页与展开场景；逐次落合成帧率（已按 RenderingTime 去重），供 QA 留档。</summary>
    private void RunFlipBench()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
        {
            await Task.Delay(800);
            if (_pageCount < 2)
            {
                LogLaunch("[flipbench] 只有 1 页，无法翻页");
                return;
            }
            LogLaunch($"[flipbench] 开始：{_pageCount} 页，mode={App.BackgroundMode} "
                + $"layered={AllowsTransparency} refresh={NativeMethods.GetRefreshRate()}Hz");
            for (var i = 0; i < 10; i++) // 10 次 × ~300ms ≈ 3s 活跃时间（NFR-11a 的有效样本门槛）
            {
                // 往返换向：偶数次往后翻、奇数次往前翻，永远不会撞到页边界（撞了会走回弹，样本就废了）
                var target = i % 2 == 0
                    ? Math.Min(_currentPage + 1, _pageCount - 1)
                    : Math.Max(_currentPage - 1, 0);
                if (target == _currentPage) target = i % 2 == 0 ? Math.Max(_currentPage - 1, 0) : Math.Min(_currentPage + 1, _pageCount - 1);
                if (target == _currentPage) break;
                MarkScene("page");
                var sw = Stopwatch.StartNew();
                GoToPage(target, animate: true);
                while (_animating && sw.ElapsedMilliseconds < 1500) await Task.Delay(16);
                await Task.Delay(40);
            }

            // 展开 / 收起一次文件夹（展开场景样本）：先翻到有文件夹的那页（不带动画，不污染样本）
            var anyFolder = _slots.FirstOrDefault(x => x.Kind == "folder" && x.Members is { Count: >= 2 });
            if (anyFolder is not null)
            {
                var pageSizeB = Math.Max(1, _cols * _rows);
                var folderPage = _slots.IndexOf(anyFolder) / pageSizeB;
                if (folderPage != _currentPage) GoToPage(folderPage, animate: false);
                await Task.Delay(220);
                if (GetTileFor(anyFolder) is { } ftile)
                {
                    // 展开 ↔ 收起往复 8 次：展开 240 + 收起 160 ≈ 400ms/次 → 累计 ≈3.2s 活跃时间
                    for (var k = 0; k < 8; k++)
                    {
                        MarkScene("folder");
                        OpenFolder(anyFolder, ftile);
                        await Task.Delay(420);
                        MarkScene("folder");
                        CloseFolder();
                        await Task.Delay(320);
                    }
                    LogLaunch("[flipbench] 文件夹展开/收起完成（展开场景见上方 fps_sample）");
                }
                else LogLaunch("[flipbench] 文件夹图块未生成，展开场景跳过");
            }
            else LogLaunch("[flipbench] 没有可测文件夹，展开场景跳过");
            LogLaunch("[flipbench] 完成（逐次帧率见上方的 [翻页] 行）");
        }));
    }

    private void RunPageTest()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            var pageSize = Math.Max(1, _cols * _rows);
            var savedSlots = new List<AppEntry>(_slots);
            var savedPage = _currentPage;
            LogLaunch($"[pagetest] 起始 {_pageCount} 页 {DeckSignature()}");

            // T1 新建页
            GoToPage(_pageCount - 1, animate: false);
            var pages0 = _pageCount;
            var okNew = CreateDragPage();
            LogLaunch($"[pagetest] T1 新建页 ok={okNew} 页数 {pages0}→{_pageCount}（期望 +1）"
                + $"，圆点数 {DotsPanel.Children.Count}");

            // T2 跨页放到新页格位 0（与拖拽落库同语义）
            var srcPage = _pageCount - 2;
            var entry = PageSlice(srcPage).FirstOrDefault(x => x.Kind != "hole" && x.Kind != "folder");
            var destAbs = (_pageCount - 1) * pageSize;
            var okPlace = entry is not null && PlaceEntryAt(entry, destAbs, fromSlots: true);
            RefreshAfterStructureChange();
            var placedIdx = entry is null ? -1 : _slots.IndexOf(entry);
            LogLaunch($"[pagetest] T2 放置 '{entry?.Name}' 到新页格位 0 ok={okPlace} "
                + $"实际 abs={placedIdx}（期望 {destAbs}）→ {_pageCount} 页");

            // T3 空页回收：再建一页不放东西 → 回收
            CreateDragPage();
            var pagesBeforeTrim = _pageCount;
            TrimTrailingEmptyPages();
            LogLaunch($"[pagetest] T3 空页回收 {pagesBeforeTrim}→{_pageCount}（期望 = T2 后页数）");

            // T4 超容量追加：AppendEntryToNewPage = 移出源页 + 追加到末尾新页
            //（“末页已满才触发”的守卫在 HandleDrop 里，这里直接验证机制本身）
            var entry2 = PageSlice(0).FirstOrDefault(x => x.Kind != "hole" && x.Kind != "folder");
            var okAppend = false;
            if (entry2 is not null)
            {
                AppendEntryToNewPage(entry2, crossedPage: false);
                okAppend = _slots.IndexOf(entry2) >= (_pageCount - 1) * pageSize;
            }
            LogLaunch($"[pagetest] T4 超容量追加 ok={okAppend} → {_pageCount} 页 {DeckSignature()}");

            // 恢复原布局
            _slots = new List<AppEntry>(savedSlots);
            _currentPage = Math.Min(savedPage, _pageCount - 1);
            RefreshAfterStructureChange();
            SaveFoldersFromGrid();
            LogLaunch($"[pagetest] 恢复后 {_pageCount} 页 {DeckSignature()}（应与起始一致）");
        }));
    }

    /// <summary>布局规范 v1.2 §08：13 种分辨率验收表逐行断言 + 三个强等式。
    /// 表值直接来自规范（未做人工微调），纯函数求解应与其完全一致。</summary>
    /// <summary>
    /// v1.9 帧率拆解：逐项关掉可疑开销（图标投影 / 全屏遮罩 / DWM 背板 / 光栅化），
    /// 看哪一项决定了帧率上限。只跑诊断，跑完全部复原。
    /// </summary>
#if DEBUG
    private void RunFpsTest()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
        {
            await Task.Delay(900);
            LogLaunch($"[fps] 窗口 {ActualWidth:F0}×{ActualHeight:F0}，分层={AllowsTransparency}，"
                + $"Tier={System.Windows.Media.RenderCapability.Tier >> 16}，档={App.BackgroundMode}，页数={_pageCount}");
            if (_pageCount <= 1)
            {
                LogLaunch("!! --fpstest 需要 ≥2 页内容");
                return;
            }

            async Task<double> Flips(string tag, int n = 4)
            {
                var totalFrames = 0;
                var totalMs = 0.0;
                for (var i = 0; i < n; i++)
                {
                    var frames = 0;
                    EventHandler onFrame = (_, _) => frames++;
                    System.Windows.Media.CompositionTarget.Rendering += onFrame;
                    var sw = Stopwatch.StartNew();
                    GoToPage(_currentPage == 0 ? 1 : 0, animate: true);
                    while (_animating) await Task.Delay(16);
                    sw.Stop();
                    System.Windows.Media.CompositionTarget.Rendering -= onFrame;
                    totalFrames += frames;
                    totalMs += Math.Max(1, sw.Elapsed.TotalMilliseconds);
                    await Task.Delay(220);
                }
                var fps = totalFrames * 1000.0 / totalMs;
                LogLaunch($"[fps] {tag} → {fps:F0}fps（{totalFrames} 帧 / {totalMs:F0}ms）");
                return fps;
            }

            await Flips("① 基线");

            IconShadow = false;
            UpdateLayout();
            await Task.Delay(200);
            await Flips("② 关图标投影");

            IconShadow = true;
            UpdateLayout();
            Overlay.Visibility = Visibility.Collapsed;
            await Task.Delay(200);
            await Flips("③ 关全屏遮罩");
            Overlay.Visibility = Visibility.Visible;

            var hwnd = new WindowInteropHelper(this).Handle;
            var off = NativeMethods.DWMSBT_NONE;
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref off, sizeof(int));
            await Task.Delay(350);
            await Flips("④ 关 DWM 背板");
            NativeMethods.TryApplySystemBackdrop(hwnd);

            var cache = new System.Windows.Media.BitmapCache(1.0);
            foreach (var p in _slices) p.CacheMode = cache;
            await Task.Delay(350);
            await Flips("⑤ 页面位图缓存");
            foreach (var p in _slices) p.CacheMode = null;

            var probe = new Border { Width = 120, Height = 120, Background = Brushes.Transparent, IsHitTestVisible = false };
            var tt = new TranslateTransform();
            probe.RenderTransform = tt;
            Root.Children.Add(probe);
            var frames2 = 0;
            EventHandler f2 = (_, _) => frames2++;
            System.Windows.Media.CompositionTarget.Rendering += f2;
            var sw2 = Stopwatch.StartNew();
            tt.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, 240, TimeSpan.FromMilliseconds(600)) { EasingFunction = EaseOutQuart() });
            await Task.Delay(800);
            sw2.Stop();
            System.Windows.Media.CompositionTarget.Rendering -= f2;
            Root.Children.Remove(probe);
            LogLaunch($"[fps] ⑥ 单元素位移（纯合成上限参照）→ "
                + $"{frames2 * 1000.0 / Math.Max(1, sw2.Elapsed.TotalMilliseconds):F0}fps");
        }));
    }
#endif

    private void RunLayoutTest()
    {
        // w, h, 期望列数, 行数, 图标, 列宽, 左右边距, 搜索框宽, 距顶
        // v2.0.3：标签字号提到图标 × 20%（原 11~12 固定），行距里的标签占用随之变高，
        // 于是 5 行布局下"图标放不放得下"的判定线抬高了一档 —— 1280×800、1366×768、
        // 1440×960 三行的图标期望各降一档（120→112 / 112→104 / 120→112）。
        // 这是有意的取舍：这些分辨率本来就把行距用到极限，字大一点比图标大一点更影响可读性。
        (double w, double h, int cols, int rows, int icon, double cellW, double margin, double sw, double stop)[] table =
        {
            (1280, 720, 6, 4, 96, 182.9, 91.4, 384, 26),
            (1280, 800, 6, 4, 112, 182.9, 91.4, 384, 26),
            (1366, 768, 6, 4, 104, 195.1, 97.6, 410, 26),
            (1440, 900, 7, 5, 104, 180.0, 90.0, 432, 29),
            (1440, 960, 7, 5, 112, 180.0, 90.0, 432, 31),
            (1536, 864, 7, 5, 96, 192.0, 96.0, 461, 28),
            (1600, 900, 7, 5, 104, 200.0, 100.0, 480, 29),
            (1920, 1080, 9, 5, 128, 192.0, 96.0, 480, 35),
            (1920, 1200, 9, 6, 128, 192.0, 96.0, 480, 38),
            (2560, 1440, 12, 7, 128, 196.9, 98.5, 480, 44),
            (2880, 1620, 14, 7, 128, 192.0, 96.0, 480, 44),
            (3440, 1440, 16, 7, 128, 202.4, 101.2, 480, 44),
            (3840, 2160, 16, 7, 128, 225.9, 112.9, 480, 44),
        };
        var pass = 0;
        foreach (var t in table)
        {
            var L = LayoutSpec.Solve(t.w, t.h);
            var okCols = L.Cols == t.cols;
            var okRows = L.Rows == t.rows;
            var okIcon = (int)L.Icon == t.icon;
            var okCell = Math.Abs(L.CellW - t.cellW) <= 0.6;
            var okMargin = Math.Abs(L.MarginX - t.margin) <= 0.6;
            var okSearch = L.SearchW == t.sw && L.SearchTop == t.stop;
            // 强等式①②：边距 = 半列宽且左右绝对相等；cols×cellW + 2×margin = W
            var eq1 = Math.Abs(L.MarginX - L.CellW / 2) < 0.01;
            var eq2 = Math.Abs(t.cols * L.CellW + 2 * L.MarginX - t.w) < 0.5;
            // 强等式③：网格永不侵入搜索框与页码点
            var gridTop = L.BandTop + L.Air;
            var gridBottom = gridTop + t.rows * L.PitchY;
            var eq3 = gridBottom <= L.BandBottom + 0.01 && gridTop >= t.stop + LayoutSpec.SearchH + LayoutSpec.SearchToGridGap - 0.01;
            var ok = okCols && okRows && okIcon && okCell && okMargin && okSearch && eq1 && eq2 && eq3;
            pass += ok ? 1 : 0;
            LogLaunch($"[layouttest] {t.w}×{t.h} → {L.Cols}×{L.Rows} 图标{L.Icon:F0} 列宽{L.CellW:F1} 边距{L.MarginX:F1} "
                + $"搜索框{L.SearchW:F0}@{L.SearchTop:F0} air{L.Air:F1}  "
                + (ok ? "PASS" : $"FAIL(cols={okCols} rows={okRows} icon={okIcon} cell={okCell} margin={okMargin} search={okSearch} eq1={eq1} eq2={eq2} eq3={eq3})"));
        }
        LogLaunch($"[layouttest] 完成：{pass}/{table.Length} 通过");
    }

    /// <summary>状态栏：条目数/页数/耗时，布局变化后可重建</summary>
    private void RefreshStatus()
    {
        // 首次启动空态：网格中央提示 + 重新扫描按钮（设计稿状态卡，不弹窗）
        // D-04：扫描进行中显示"正在扫描应用…"，完成且结果为空才显示空态
        EmptyState.Visibility = (_all.Count == 0 && !_searchMode && !_isScanning) ? Visibility.Visible : Visibility.Collapsed;
        ScanningState.Visibility = (_all.Count == 0 && _isScanning && !_searchMode) ? Visibility.Visible : Visibility.Collapsed;
        // BUG-038：部分扫描来源不可用时如实提示（不再悄悄少收应用）
        if (_failedSources.Count > 0)
        {
            var tip = Loc.F("Main.Toast.PartialSources", string.Join(Loc.T("Common.Sep"), _failedSources.Take(3)));
            EmptyState.ToolTip = tip;
            StatusText.ToolTip = tip;
            if (_all.Count == 0)
            {
                // 空态时把原因直接写在状态条上（状态条平时隐藏，空态下可见）
                StatusText.Visibility = Visibility.Visible;
                StatusText.Text = tip;
            }
        }
        if (View.Count == 0 && !_searchMode) return;
        var tail = App.NoIconMode ? Loc.T("Main.Status.NoIcon") : StatusTail;
        var scope = _searchMode ? Loc.F("Main.Status.Searching", View.Count) : "";
        StatusText.Text = scope + Loc.F("Main.Status", _all.Count, _currentPage + 1, _pageCount, tail);
    }

    /// <summary>重排后立即就地刷新双面板（不带动画），避免残影与半页</summary>
    /// <summary>重排后立即就地刷新（不带动画），避免残影与半页。v2.0：走三槽重置</summary>
    private void ResetPagesInstant()
    {
        _activeIsA = true;
        SetTileFocus(null);
        ResetSlicesInstant();
        if (_wiggleMode)
        {
            // v2.0.1：容器重建后只补挂缺抖动的图块（已在抖的跳过），不再全清全挂
            WiggleSlicesIfNeeded();
        }
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(WarmSlices));
    }

    /// <summary>
    /// 预热翻页目标页：格位容器是复用的，但第一次让某一页参与布局时，WPF 要现建一整页
    /// 内容容器并跑一遍绑定（实测 15 项要 157ms）。在空闲时先以 Opacity=0 量一遍，
    /// 真正翻页时就只剩合成平移，不再有首帧顿挫。
    /// </summary>
    /// <summary>预热相邻页（v2.0：交给三槽引擎的 WarmSlices）</summary>
    private void WarmBackPage() => WarmSlices();

    private void ResetTileVisualsIn(ItemsControl page)
    {
        StopAllSprings();   // v2.0：弹簧位移不能跨布局存活
        page.UpdateLayout();
        foreach (var (_, tile) in PageTiles(page).ToList())
        {
            ResetTileVisual(tile); // v2.0.1：旋转在 Group 里，复位不会波及 Wobble
            tile.BeginAnimation(OpacityProperty, null);
            tile.Opacity = 1;
        }
        // v3.0.4（规则 R8）：上面把 Opacity 无条件刷回 1，会"复活"正在拖的源图块。
        // 重建后立刻重放拖拽隐藏状态，保证任意时刻同一条目只有一个可见实例。
        ApplyDragHiddenVisual();
    }

    private ObservableCollection<TileSlot> ItemsOf(ItemsControl page)
    {
        if (ReferenceEquals(page, PageA)) return _pageAItems;
        if (ReferenceEquals(page, PageC)) return _pageCItems;
        return _pageBItems;
    }

    /// <summary>
    /// 把一页内容填进固定格位：格位对象不变 → 图块容器复用，只更新绑定值。
    /// 内容比一页少时，多余格位置空（Collapsed），WrapPanel 不占位。
    /// </summary>
    private void FillPage(ItemsControl page, IReadOnlyList<AppEntry> items)
    {
        var slots = ItemsOf(page);
        var pageSize = Math.Max(1, _cols * _rows);
        var wanted = Math.Max(pageSize, items.Count);
        while (slots.Count < wanted) slots.Add(new TileSlot());
        for (var i = 0; i < slots.Count; i++)
        {
            slots[i].Current = i < items.Count ? items[i] : null;
        }
    }

    /// <summary>把一页的所有格位置空（不销毁容器，下次直接复用）</summary>
    private void ClearPage(ItemsControl page)
    {
        foreach (var slot in ItemsOf(page)) slot.Current = null;
    }

    /// <summary>图块的数据上下文可能是格位（网格）或条目本身（文件夹展开视图）</summary>
    private static AppEntry? EntryOf(object? dataContext) => dataContext switch
    {
        AppEntry entry => entry,
        TileSlot slot => slot.Current,
        _ => null
    };


    /// <summary>wiggle 重放：Loaded / ContextIdle 两个优先级各试一次，400ms 后再兜底一次。
    /// 容器生成时机在不同负载下有差异，单次调度偶尔漏掉补位的图块。</summary>
    private void ReplayWiggle()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(ApplyWiggle));
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(ApplyWiggle));
        var fallback = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        fallback.Tick += (_, _) =>
        {
            fallback.Stop();
            if (_wiggleMode) ApplyWiggle();
        };
        fallback.Start();
    }

    // ---------------- 分页与滑动动画 ----------------

    /// <summary>当前页所在的槽（v2.0：三槽里按装载页号查找，找不到退化为 PageA）</summary>
    private ItemsControl ActivePage => SliceOf(_currentPage) ?? PageA;

    /// <summary>与当前页相邻、正在参与过渡的槽（没有则退化为 PageB，仅为兼容旧调用面）</summary>
    private ItemsControl BackPage
        => _slices.FirstOrDefault(p => !ReferenceEquals(p, ActivePage) && p.Visibility == Visibility.Visible)
           ?? (_activeIsA ? PageB : PageA);

    /// <summary>
    /// v2.0 T1：翻页入口。实际驱动在 MainWindow.Slices.cs（三槽轮转 + 连续偏移），
    /// 这里只保留旧签名的调用面 —— 全项目 20 多处调用无需逐个改。
    /// 语义变化：动画期间不再排队，新调用就地改目标（可打断）。
    /// </summary>
    private void GoToPage(int page, bool animate) => SetPageTarget(page, animate);

    /// <summary>FR-21：按持久化文件夹定义重组列表；文件夹条目占据其首个成员出现的位置</summary>
    private static List<AppEntry> RebuildWithFolders(List<AppEntry> entries)
    {
        var defs = LayoutStore.LoadFolders();
        if (defs.Count == 0) return entries;

        var defByTarget = new Dictionary<string, FolderData>();
        foreach (var def in defs)
        {
            foreach (var t in def.Targets)
            {
                defByTarget.TryAdd(t, def);
            }
        }

        var emitted = new HashSet<FolderData>();
        var result = new List<AppEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (!defByTarget.TryGetValue(entry.Target, out var def) || def is null)
            {
                result.Add(entry);
                continue;
            }
            if (emitted.Contains(def)) continue; // 后续成员跳过（已并入文件夹）

            // 成员顺序沿用 folders.json 里保存的顺序（不用扫描顺序，否则每次重建都会悄悄重排预览）
            var members = new List<AppEntry>();
            foreach (var t in def.Targets)
            {
                var member = entries.FirstOrDefault(x => string.Equals(x.Target, t, StringComparison.OrdinalIgnoreCase));
                if (member is not null) members.Add(member);
            }
            emitted.Add(def);
            if (members.Count == 0) continue;
            result.Add(new AppEntry
            {
                Kind = "folder",
                Target = "",
                Name = def.Name,
                Members = members
            });
        }
        return result;
    }

#if DEBUG
    /// <summary>诊断：实时刷新图块屏幕坐标（--rects 定时，用于外部注入点击）</summary>
    private void LogLiveTileRects()
    {
        var page = ActivePage;
        LogLaunch($"[rect-live] win={Left:F0},{Top:F0} {ActualWidth:F0}x{ActualHeight:F0} page={_currentPage + 1}");
        foreach (var item in page.Items)
        {
            if (page.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
            var tile = FindItemDescendant(cp);
            if (tile is null || EntryOf(tile.DataContext) is not { } entry) continue;
            try
            {
                var center = tile.TransformToAncestor(this).Transform(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2));
                var screen = PointToScreen(center);
                LogLaunch($"   [rect-live] {entry.Name}\t{(int)screen.X}\t{(int)screen.Y}");
            }
            catch
            {
                // 未完成布局的图块跳过
            }
        }
    }

#endif

    /// <summary>诊断：把活动页图块中心点换算成屏幕像素写入日志（--rects）</summary>
    public void LogTileRects()
    {
        var page = ActivePage;
        foreach (var item in page.Items)
        {
            if (page.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
            var tile = FindItemDescendant(cp);
            if (tile is null || EntryOf(tile.DataContext) is not { } entry) continue;
            try
            {
                var center = tile.TransformToAncestor(this).Transform(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2));
                var screen = PointToScreen(center);
                LogLaunch($"   [rect] {entry.Name}\t{(int)screen.X}\t{(int)screen.Y}");
            }
            catch
            {
                // 未完成布局的图块跳过
            }
        }
    }

    /// <summary>结构变化（合并/解散文件夹等）后彻底重排格位，不留空位</summary>
    private void CompactSlots()
    {
        _slots = _all.ToList();
    }

    /// <summary>
    /// 让格位与条目对齐：仍在的条目保持原位；被删掉的条目所在格位变成空位（后续图标不移动过来）；
    /// 新增条目**只追加到末尾**；末尾连续空位裁掉（避免多出一页空白）。
    ///
    /// BUG-130（v2.3.2）：以前新增条目会"先填前面页的空位" —— 用户手动留出的空位属于他的排版，
    /// 新装应用一进来就被占用，且与 <see cref="DiffScanAsync"/> 注释「新装应用追加到网格末尾」矛盾。
    /// 现在空位只由"条目被卸载"产生，新增一律追加（见 TAPD 1145429151001000015）。
    /// </summary>
    private void SyncSlots()
    {
        var alive = new HashSet<AppEntry>(_all);
        var placed = new HashSet<AppEntry>();
        var next = new List<AppEntry>(Math.Max(_slots.Count, _all.Count) + 4);

        foreach (var slot in _slots)
        {
            if (slot.Kind != "hole")
            {
                if (alive.Contains(slot) && placed.Add(slot))
                {
                    next.Add(slot);
                    continue;
                }
                next.Add(CreateHole()); // 条目已不存在 → 原地留空位
                continue;
            }
            next.Add(slot);
        }

        // BUG-130（v2.3.2）：新增条目一律追加到末尾，不占用用户手动留出的空位。
        // 空位的语义是"这一页摆到这里为止"（见 HoleKey 注释），只有条目被卸载才会产生，
        // 不能由新装应用来消费，否则用户的排版会被自动改写。
        var fresh = _all.Where(e => !placed.Contains(e)).ToList();
        foreach (var entry in fresh) next.Add(entry);

        while (next.Count > 0 && next[^1].Kind == "hole") next.RemoveAt(next.Count - 1);
        _slots = next;

        var holes = _slots.Select((s, i) => (s, i))
            .Where(t => t.s.Kind == "hole")
            .Select(t => t.i)
            .ToList();
        if (holes.Count > 0)
        {
            LogLaunch($"[格位] 共 {_slots.Count} 格，空位 {holes.Count} 个：{string.Join(",", holes.Take(12))}");
        }
    }

    private List<AppEntry> PageSlice(int page)
    {
        var pageSize = _cols * _rows;
        return Deck.Skip(page * pageSize).Take(pageSize).ToList();
    }

    private void UpdateDots()
    {
        DotsPanel.Children.Clear();
        DotsPanel.Visibility = _pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        // BUG-036：浅色纯色档用深色圆点，保证对比度
        var light = string.Equals(App.BackgroundMode, "solidLight", StringComparison.OrdinalIgnoreCase);
        var active = light ? Color.FromArgb(0xE6, 0x1F, 0x29, 0x33) : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        var inactive = light ? Color.FromArgb(0x59, 0x1F, 0x29, 0x33) : Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF);
        for (var i = 0; i < _pageCount; i++)
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(4, 0, 4, 0),
                Fill = new SolidColorBrush(i == _currentPage ? active : inactive),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = i
            };
            dot.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                GoToPage((int)((System.Windows.Shapes.Ellipse)e.OriginalSource).Tag, animate: true);
            };
            DotsPanel.Children.Add(dot);
        }
    }

    // ---------------- 翻页手势：滚轮 / 拖拽 ----------------

    private void Root_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (_dragging) { e.Handled = true; return; }
        if (_pageCount <= 1) return;
        // 纵向滚轮：向上滚 → 上一页；向下滚 → 下一页（同一手势核心，带边界回弹与接力）
        HandleWheel(e.Delta, sign: -1);
        e.Handled = true;
    }

    private void Root_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 文件夹展开视图覆盖全屏：其中的点击由卡片/遮罩自己的处理器负责，
        // 这里不能再记拖拽起点，否则卡片里按住拖动会顺带翻页
        if (MenuLayer.Visibility == Visibility.Visible) HideTileMenu();
        if (FolderOverlay.Visibility == Visibility.Visible) return;
        // 记录起点，交给 MouseUp 决定：拖拽翻页 or 点空白隐藏
        _dragStart = e.GetPosition(PageHost);
        _dragMoved = false;
    }

    private void Root_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_testFreezeMouse) return;

        // 拖拽中：捕获在 Root 上，后续拖动全部由这里驱动（含跨页边缘翻页）
        if (_dragging)
        {
            // v1.9：幽灵立刻跟手（纯变换一层），让位/悬停/边缘判定合并到本帧一次
            var pos = e.GetPosition(Root);
            MoveGhost(pos);
            QueueDragWork(pos);
            return;
        }

        if (FolderOverlay.Visibility == Visibility.Visible) return;
        if (_dragStart is not { } start || _animating || _pageCount <= 1) return;
        if (e.MouseDevice.LeftButton != MouseButtonState.Pressed) return;

        var now = e.GetPosition(PageHost);
        var dx = now.X - start.X;
        if (Math.Abs(dx) > 90)
        {
            _dragMoved = true;
            _dragStart = null;
            GoToPage(_currentPage + (dx < 0 ? 1 : -1), animate: true);
        }
    }

    private void Root_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 拖拽松手（捕获在 Root）：交给统一的落库逻辑
        if (_dragging)
        {
            var entry = _pressEntry;
            var tile = _pressTile;
            if (entry is not null)
            {
                HandleDrop(e, entry, tile);
            }
            else
            {
                AbortDrag("松手时没有待放置条目");
            }
            return;
        }

        // 文件夹视图开着：卡片内的点击（含标题、重命名框、空白处）都不该触发"点空白隐藏启动器"
        if (FolderOverlay.Visibility == Visibility.Visible) return;
        // 刚刚点了遮罩把文件夹关掉：这次松手不算"点空白"
        if ((DateTime.UtcNow - _folderClosedAt).TotalMilliseconds < 300) return;
        // P-03：菜单在 Down 里就 Collapsed 了，同一次点击的 Up 到这里会误判成"点空白"；
        // P-01 的确认卡片同理。两者共用 300ms guard。
        if ((DateTime.UtcNow - _menuClosedAt).TotalMilliseconds < 300) return;

        var wasDrag = _dragMoved;
        _dragStart = null;
        _dragMoved = false;
        if (wasDrag) return;

        // 点击空白区域：wiggle 模式退出整理；搜索态先退出搜索；
        // v3.0.1（O-03）：两者都不是时，按配置「单击空白处隐藏启动台」淡出（默认开）。
        // 注意：重排导致旧容器脱离可视树时，OriginalSource 指向已断开的元素——不能算"点空白"。
        if (e.OriginalSource is DependencyObject src
            && (src is not FrameworkElement srcFe || srcFe.IsLoaded)
            && FindItemAncestor(src) is null)
        {
            if (_wiggleMode)
            {
                ExitWiggle();
            }
            else if (_searchMode)
            {
                ExitSearch();   // 第一次点击只退出搜索态，第二次才隐藏（AC-O3-3）
            }
            else if (App.Config.ClickBlankToHide
                     && !_modalDialogOpen
                     && ScreenGuide.Visibility != Visibility.Visible
                     && DupCardLayer.Visibility != Visibility.Visible
                     && BlankMenuLayer.Visibility != Visibility.Visible)
            {
                // 拖拽已在上面 wasDrag 分支返回；文件夹视图与刚关闭的文件夹也在前面返回（AC-O3-2）
                LogLaunch("[交互] 单击空白处 → 隐藏启动台（O-03）");
                HideAnimated();
            }
        }
    }

    // ---------------- 图块渲染变换（仅 Transform / Opacity，不触发布局） ----------------

    /// <summary>取出（或建立）图块的变换组。v2.0.1 起抖动旋转也在组内，这里不会再挤掉任何动画。</summary>
    private static TileVisual VisualOf(FrameworkElement fe)
    {
        if (!TileVisuals.TryGetValue(fe, out var v))
        {
            v = new TileVisual();
            TileVisuals.Add(fe, v);
        }
        if (!ReferenceEquals(fe.RenderTransform, v.Group)) fe.RenderTransform = v.Group;
        fe.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        return v;
    }

    private static QuarticEase EaseOutQuart() => new() { EasingMode = EasingMode.EaseOut };
    private static QuarticEase EaseInQuart() => new() { EasingMode = EasingMode.EaseIn };
    /// <summary>FR-66 弹性过冲（BackEase EaseOut）；reduce-motion 时自动退回 ease-out-quart（EX-65）</summary>
    private IEasingFunction EaseOutBack(double amplitude)
        => _reduceMotion ? EaseOutQuart() : new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };
    private IEasingFunction EaseInBack(double amplitude)
        => _reduceMotion ? EaseInQuart() : new BackEase { EasingMode = EasingMode.EaseIn, Amplitude = amplitude };

    private int MotionMs(int ms) => _reduceMotion ? Math.Min(ms, 80) : ms;

    private void AnimateScale(FrameworkElement fe, double to, int ms, IEasingFunction? ease = null)
    {
        var v = VisualOf(fe);
        var dur = TimeSpan.FromMilliseconds(MotionMs(ms));
        var e = ease ?? EaseOutQuart();
        var token = BeginAnimDegraded(fe, ms, cache: false); // FR-62：缩放只降采样（缓存放大反而更慢更糊）
        var from = v.Scale.ScaleX;
        var ax = new DoubleAnimation(from, to, dur) { EasingFunction = e };
        // V11-06：恢复走 Completed（正确机制），定时器只做"动画被替换"时的兜底
        ax.Completed += (_, _) => EndAnimDegradedIfToken(fe, token);
        v.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
        v.Scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(from, to, dur) { EasingFunction = e });
    }

    private void AnimateLift(FrameworkElement fe, double to, int ms)
    {
        var v = VisualOf(fe);
        v.Lift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(v.Lift.Y, to, TimeSpan.FromMilliseconds(MotionMs(ms))) { EasingFunction = EaseOutQuart() });
    }

    /// <summary>让位位移：v2.0 起走弹簧（见 MainWindow.Spring.cs），目标中途变化时速度连续</summary>
    /// <summary>实时让位的默认时长：I-3 规格 A 定的 180ms（QuarticEase EaseOut）</summary>
    private const int DragReflowMs = 240;

    private void AnimateShift(FrameworkElement fe, double dx, double dy, int ms = DragReflowMs)
    {
        VisualOf(fe);                 // 确保 TileVisual 已建立（弹簧要写 Shift）
        SpringShiftTo(fe, dx, dy, _reduceMotion ? 90 : ms);
    }

    // ---------------- FR-62/63 动画期渲染降档（低质量缩放 + 位图缓存） ----------------

    /// <summary>收集图块子树里的 Image（图标都在这里，BitmapScalingMode 只对它生效）</summary>
    private static IEnumerable<System.Windows.Controls.Image> ImagesOf(System.Windows.DependencyObject node)
    {
        if (node is System.Windows.Controls.Image img) yield return img;
        var n = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            foreach (var x in ImagesOf(child)) yield return x;
        }
    }

    /// <summary>降档状态按元素存放（ConditionalWeakTable）：图块、拖拽幽灵、文件夹卡片、
    /// 合并预览都能挂，不依赖 TileVisual 是否已建立。</summary>
    private sealed class DegradeState
    {
        public int Token;
        public System.Windows.Threading.DispatcherTimer? Timer;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, DegradeState>
        DegradeStates = new();

    private static DegradeState DegradeStateOf(FrameworkElement fe)
        => DegradeStates.GetValue(fe, _ => new DegradeState());

    /// <summary>A/B 开关：LAUNCHDECK_NO_DEGRADE=1 时关闭降档（QA 对照测量用，默认开）</summary>
    private static readonly bool DegradeDisabled =
        Environment.GetEnvironmentVariable("LAUNCHDECK_NO_DEGRADE") == "1";

    /// <summary>只改渲染设置、不建计时器（拖拽幽灵这类"持续期未知"的场景用）。
    /// <paramref name="cache"/>：只有**平移**动画值得挂位图缓存（整块搬位图不重绘）；
    /// 缩放动画挂缓存反而更慢更糊（缓存于 0.55 倍再放大会先降采样再插值）—— 那种只降采样。</summary>
    private static void ApplyDegraded(FrameworkElement fe, bool cache = true)
    {
        if (DegradeDisabled) return;
        foreach (var img in ImagesOf(fe)) RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);
        if (!cache) return;
        RenderOptions.SetCacheInvalidationThresholdMinimum(fe, 1.3);
        RenderOptions.SetCacheInvalidationThresholdMaximum(fe, 4.0);
        if (fe.CacheMode is not BitmapCache) fe.CacheMode = new BitmapCache(1);
    }

    /// <summary>FR-62/63：动画开始时把子树图标切 LowQuality 缩放 + 挂 BitmapCache
    /// （失效阈值 1.3，动画放大到 1.3 倍内不重新光栅化）。返回令牌，动画 Completed 时收尾；
    /// 定时器只兜底"动画被新动画替换导致 Completed 不来"的情况。
    /// 只在动画期挂载，静止期不常驻 —— NFR-12 内存不回退的硬约束。</summary>
    private int BeginAnimDegraded(FrameworkElement fe, int ms, bool cache = true)
    {
        if (_reduceMotion || DegradeDisabled) return -1; // ≤80ms 或 A/B 关档时不值得降
        ApplyDegraded(fe, cache);

        var st = DegradeStateOf(fe);
        var token = ++st.Token;
        st.Timer?.Stop();
        var t = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(MotionMs(ms) + 120)
        };
        st.Timer = t;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (token == st.Token) EndAnimDegraded(fe);
        };
        t.Start();
        return token;
    }

    /// <summary>Completed 回调入口：令牌过期（已有新动画接管）就不动，避免把新动画的高清需求掐掉。</summary>
    private static void EndAnimDegradedIfToken(FrameworkElement fe, int token)
    {
        if (token < 0) return;
        if (DegradeStates.TryGetValue(fe, out var st) && st.Token != token) return;
        EndAnimDegraded(fe);
    }

    /// <summary>FR-62/63：恢复高清。复位路径（ResetTileVisual）也会强制调用，
    /// 复用容器/动画中断都不会残留 LowQuality 或 BitmapCache（EX-63）。</summary>
    private static void EndAnimDegraded(FrameworkElement fe)
    {
        foreach (var img in ImagesOf(fe)) RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        fe.CacheMode = null;
        if (!DegradeStates.TryGetValue(fe, out var st)) return;
        st.Timer?.Stop();
        st.Timer = null;
        st.Token++; // 让还在飞的 Completed 回调失效
    }

    /// <summary>把图块视觉复位到静止态（重排/落定后必须调用，否则复用的容器会带着旧位移）</summary>
    private static void ResetTileVisual(FrameworkElement fe)
    {
        if (!TileVisuals.TryGetValue(fe, out var v)) return;
        EndAnimDegraded(fe); // EX-63：复位路径统一清理降档状态
        v.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        v.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        v.Lift.BeginAnimation(TranslateTransform.YProperty, null);
        v.Shift.BeginAnimation(TranslateTransform.XProperty, null);
        v.Shift.BeginAnimation(TranslateTransform.YProperty, null);
        v.Scale.ScaleX = 1;
        v.Scale.ScaleY = 1;
        v.Lift.Y = 0;
        v.Shift.X = 0;
        v.Shift.Y = 0;
        // v2.0.1：RenderTransform 保持 Group 不摘 —— 摘掉会连带清掉 Wobble，
        // 整理模式翻页后新页图标就不抖了（旧版靠 ClearWiggle+ReplayWiggle 兜，代价是整帧重排）。
    }

    /// <summary>遍历某一页里已生成的图块（容器复用：格子 ↔ 可视元素）</summary>
    private IEnumerable<(TileSlot Slot, FrameworkElement Tile)> PageTiles(ItemsControl page)
    {
        foreach (var item in page.Items)
        {
            if (item is not TileSlot slot) continue;
            if (page.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
            var fe = FindItemDescendant(cp);
            if (fe is not null) yield return (slot, fe);
        }
    }

    private IEnumerable<FrameworkElement> FolderMemberTiles()
    {
        foreach (var item in FolderMembers.Items)
        {
            if (FolderMembers.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
            var fe = FindItemDescendant(cp);
            if (fe is not null) yield return fe;
        }
    }

    // ---------------- 图标交互 ----------------

    private static FrameworkElement? FindItemAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is FrameworkElement fe && string.Equals(fe.Tag as string, "item", StringComparison.Ordinal))
            {
                return fe;
            }
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>设计稿动效：悬停抬升 -4px + scale 1.06（180ms ease-out）；移出 120ms 回落</summary>
    private void Item_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragging || _wiggleMode) return; // 拖拽/整理中不做 hover 抬升
        MarkScene("grid");                    // NFR-11：网格浏览场景取样
        if (_reduceMotion) return;            // BUG-024：系统开启"减少动态效果"→ 不做缩放/位移
        if (sender is not FrameworkElement fe) return;
        if (_pressEntry is not null) return;  // 按住期间由按压状态机接管（避免和 0.94 抢同一属性）
        AnimateScale(fe, 1.06, DesignTokens.MotionHover); // FR-67：悬停反馈 100–120ms
        AnimateLift(fe, -4, DesignTokens.MotionHover);
    }

    private void Item_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_wiggleMode) return; // 整理模式中图块挂着旋转变换，不能覆盖
        if (sender is not FrameworkElement fe) return;
        if (!TileVisuals.TryGetValue(fe, out _)) return;
        AnimateScale(fe, 1.0, DesignTokens.MotionFast);
        AnimateLift(fe, 0, 120);
    }

    // ---------------- 图标交互：按压 / 长按 wiggle / 拖拽建文件夹 ----------------

    private void Item_Press(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_animating) return;
        if (sender is not FrameworkElement fe || EntryOf(fe.DataContext) is not { } entry) return;
        if (entry.Kind == "hole") return; // 空位不可交互

        _pressInFolderCard = IsInsideFolderCard(fe);
        _pressToggleSelect = false;

        // 整理模式 + Ctrl+单击：切换多选，不进入拖拽/长按
        if (_wiggleMode
            && !_pressInFolderCard
            && FolderOverlay.Visibility != Visibility.Visible
            && !_searchMode
            && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ToggleSelection(entry);
            _pressToggleSelect = true;
            return;
        }

        _pressEntry = entry;
        _pressTile = fe;
        _pressPos = e.GetPosition(Root);
        fe.CaptureMouse();

        _pressTimer ??= CreatePressTimer();
        _pressTimer.Stop();
        if (!_wiggleMode)
        {
            // I-1 ①按下：1.00 → 0.94（90ms ease-out）
            AnimateScale(fe, 0.94, DesignTokens.MotionPress, new QuadraticEase { EasingMode = EasingMode.EaseOut });
            // I-1 ②蓄力：150ms 后单次脉冲 0.94 → 1.04 → 0.94（400ms），提示"继续按住会进入拖拽/整理"。
            // 只脉冲一次、不循环 —— 循环会读成"按住在抖"。
            StartHoldPulse(fe);
            _pressTimer.Start();
        }
    }

    /// <summary>I-1 ②蓄力：150ms 后 0.94 → 1.04 → 0.94（400ms，仅一次），提示"继续按住可整理/拖动"</summary>
    private void StartHoldPulse(FrameworkElement fe)
    {
        _pulseTimer?.Stop();
        _pulseTile = fe;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _pulseTimer = t;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!ReferenceEquals(_pulseTile, fe) || _pressEntry is null || _dragging || _reduceMotion) return;
            var v = VisualOf(fe);
            var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(400) };
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseInOut };
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(v.Scale.ScaleX, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(1.04, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), ease));
            frames.KeyFrames.Add(new EasingDoubleKeyFrame(0.94, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(400)), ease));
            v.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, frames);
            v.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, frames.Clone());
        };
        t.Start();
    }

    /// <summary>BUG-017：计时器全局复用，但 Tick 里取"当前按下的图块"（_pressTile），
    /// 不能在创建时捕获首个图块，否则长按其它图标会释放错误的鼠标捕获。</summary>
    private System.Windows.Threading.DispatcherTimer CreatePressTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            // v2.9.2：已开始拖拽则绝不进整理；也不提前 ReleaseMouseCapture（否则 500ms 后拖不动）
            if (_pressEntry is null || _dragging) return;
            // v2.9.2：文件夹展开视图内长按禁止进整理——EnterWiggle 会 CloseFolder，
            // 捕获随成员树销毁，表现为"文件夹里的应用拖不出来"。
            if (_pressInFolderCard || FolderOverlay.Visibility == Visibility.Visible) return;

            _pulseTimer?.Stop();
            _pulseTile = null;
            var tile = _pressTile;

            // I-1 ③达阈值：先"拎起"到 1.08，再进入整理模式（wiggle 会接管旋转，留一点时间让抬升被看见）
            if (tile is not null && !_wiggleMode) AnimateScale(tile, 1.08, DesignTokens.MotionBase);
            var delay = _reduceMotion ? 0 : 110;
            var lift = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
            lift.Tick += (_, _) =>
            {
                lift.Stop();
                if (_dragging || _pressEntry is null) return; // 期间已经开始拖拽 → 不走整理模式
                if (_pressInFolderCard || FolderOverlay.Visibility == Visibility.Visible) return;
                // 仅在确认进入整理时才释放捕获；保留 _pressTile 供 EnterWiggle 使用
                tile?.ReleaseMouseCapture();
                EnterWiggle();         // FR-20：长按 ≥500ms 进入整理模式
            };
            lift.Start();
        };
        return t;
    }

    private void Item_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_testFreezeMouse) return;
        if (_pressEntry is null) return;
        var pos = e.GetPosition(Root);

        if (!_dragging)
        {
            if (e.MouseDevice.LeftButton != MouseButtonState.Pressed)
            {
                CancelPress(sender as FrameworkElement);
                return;
            }
            var dx = pos.X - _pressPos.X;
            var dy = pos.Y - _pressPos.Y;
            if (Math.Abs(dx) > 10 || Math.Abs(dy) > 10)
            {
                // v2.9.2：位移过阈值即作废长按进整理，避免与拖拽合并抢手势
                _pressTimer?.Stop();
                _pulseTimer?.Stop();
                _pulseTile = null;
                // 搜索结果是过滤视图，顺序 ≠ 真实格位：拖拽重排会打乱布局，直接不允许
                if (_searchMode) return;
                BeginItemDrag(pos);
            }
        }

        if (_dragging)
        {
            // v1.9：同 Root_MouseMove —— 跟手只走变换，重活按帧合并
            MoveGhost(pos);
            QueueDragWork(pos);
        }
    }

    /// <summary>
    /// v1.9：把拖拽期间的"重活"（命中测试 / 让位动画 / 边缘翻页判定）合并到每个渲染帧一次。
    /// 高回报率鼠标（500-1000Hz）原来每秒会跑几百次可视树命中测试，UI 线程直接被压满，
    /// 表现就是"拖不动、不跟手"。合帧后每帧只算一次，视觉上完全等价。
    /// </summary>
    private void QueueDragWork(System.Windows.Point rootPos)
    {
        _pendingRootPt = rootPos;
#if DEBUG
        _dragMoveEvents++;
#endif
        if (_dragWorkQueued) return;
        _dragWorkQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(FlushDragWork));
    }

#if DEBUG
    private int _dragMoveEvents;

    /// <summary>拖拽收尾时把单帧处理耗时打出来：>16ms 就会吃掉一整帧，用户感知就是"不跟手"</summary>
    private void LogDragPerf()
    {
        if (_dragWorkCount > 0)
        {
            LogLaunch($"[perf] 拖拽处理 {_dragWorkCount} 帧 / {_dragMoveEvents} 次鼠标事件（合帧 "
                + $"{(_dragMoveEvents > 0 ? 1.0 * _dragMoveEvents / _dragWorkCount : 0):F1}:1），"
                + $"平均 {_dragWorkMsTotal / _dragWorkCount:F2}ms，最大 {_dragWorkMaxMs:F2}ms（16.7ms = 一帧预算）");
        }
        _dragWorkCount = 0;
        _dragWorkMsTotal = 0;
        _dragWorkMaxMs = 0;
        _dragMoveEvents = 0;
    }
#endif

    private void FlushDragWork()
    {
        _dragWorkQueued = false;
        if (!_dragging) return;
        var root = _pendingRootPt;
        if (!IsVisible || Root.ActualWidth <= 0) return;

#if DEBUG
        // 压测：单帧拖拽处理的耗时（>16ms 就会吃掉一整帧，用户感知为"不跟手"）
        var swWork = Stopwatch.StartNew();
#endif
        if (_dragFromFolder)
        {
            UpdateFolderDragOpacity(Root.TranslatePoint(root, FolderCard));
            UpdateMemberReflow(Root.TranslatePoint(root, FolderMembers)); // 文件夹内拖拽也实时让位
        }
        else if (_dragSelection is { Count: > 1 })
        {
            // 多选整组拖：禁用合并/微开/入夹悬停，只跟手 + 边缘翻页
            ClearHoverVisual();
            CancelMergePreview();
            var ptPageHost = Root.TranslatePoint(root, PageHost);
            UpdateDragSpeed(ptPageHost);
        }
        else
        {
            var ptPageHost = Root.TranslatePoint(root, PageHost);
            UpdateDragSpeed(ptPageHost);
            // v2.2.0（方案 v1.0 / 规则 3）：合并锁定态只跟手，且**半格内抖动不退锁**。
            // 旧实现是 16px 硬阈值：用户手停在原地也会因为一点抖动把预览收回，看着像"差一点就成"。
            // 现在按格子尺寸给容忍半径（半格），拖出半格以上才退锁、回 [拖起]。
            var previewHold = false;
            if (_mergePreviewTarget is not null)
            {
                if ((ptPageHost - _mergePreviewAnchor).Length <= MergeLockTolerancePx()
                    && _dragSpeed <= PreviewCancelSpeed)
                {
                    previewHold = true;
                }
                else
                {
                    CancelMergePreview();
                }
            }
            if (!previewHold)
            {
                UpdateHover(ptPageHost);
                // v2.2.0（方案 v1.0 / 规则 1）：这里**不再做实时让位**。
                // 旧实现边拖边挪：目标被推开一格 → 悬停目标变了 → 650ms 计时被打断/计错对象，
                // 用户看到的就是"目标 icon 一直动、文件夹合并不了"。现在悬停期间网格完全冻结，
                // 所有重排只在松手那一刻算一次（见 HandleDrop → AnimateReflowFrom）。
                MaintainAutoOpenedFolder(Root.TranslatePoint(root, FolderCard), Root.TranslatePoint(root, FolderMembers));
            }
            // v2.2.2：旧版这里要跟着 hover 放大重算蓄力圈的圆心 —— 圈已删除，充能就是目标自己的缩放，
            // 缩放以图块中心为原点，不需要任何跟随计算。
        }
        TryEdgeFlip(root, "mouse"); // 跨页整理：拖到屏幕左右边缘触发翻页（文件夹成员也能拖到别页）
#if DEBUG
        _dragWorkMsTotal += swWork.Elapsed.TotalMilliseconds;
        _dragWorkCount++;
        _dragWorkMaxMs = Math.Max(_dragWorkMaxMs, swWork.Elapsed.TotalMilliseconds);
#endif
    }

    /// <summary>文件夹卡片边缘视为拖出带（卡片常几乎铺满屏宽，左右几乎没有外面）</summary>
    private const double FolderDragOutEdgePx = 24.0;

    /// <summary>指针是否仍在文件夹卡片「核心区」（不含边缘拖出带）</summary>
    private bool IsInFolderCardCore(System.Windows.Point ptInCard)
    {
        if (FolderCard.ActualWidth <= 0 || FolderCard.ActualHeight <= 0) return false;
        var edge = FolderDragOutEdgePx;
        return ptInCard.X >= edge && ptInCard.Y >= edge
            && ptInCard.X <= FolderCard.ActualWidth - edge
            && ptInCard.Y <= FolderCard.ActualHeight - edge;
    }

    /// <summary>从文件夹里往外拖时把卡片淡下去，让用户看清要落到的格子</summary>
    private void UpdateFolderDragOpacity(System.Windows.Point ptInCard)
    {
        if (FolderOverlay.Visibility != Visibility.Visible) return;
        // 与 HandleFolderMemberDrop 同源：边缘带也算"外面"，提前淡出提示可拖出
        var inside = IsInFolderCardCore(ptInCard);
        var target = inside ? 1.0 : 0.28;
        if (Math.Abs(FolderOverlay.Opacity - target) < 0.02) return;
        FolderOverlay.BeginAnimation(OpacityProperty, null);
        FolderOverlay.Opacity = target;

        // v2.3.1：主网格在展开时已经淡到 0，卡片再淡下去就"什么都没有"了 ——
        // 从文件夹里往外拖时必须把主网格叫回来（否则用户看不到要落到的格子），拖回卡片内再淡出。
        SetChromeVisible(!inside, 140);
    }

    /// <summary>拖拽跨页：鼠标贴近屏幕左右边缘时翻到相邻页（v3.0.4：心跳自驱 + 连续翻页）</summary>
#if DEBUG
    private DateTime _edgeLogAt = DateTime.MinValue;
#endif

    /// <summary>
    /// 拖拽跨页：鼠标贴到屏幕左右边缘并**停留** ≥EdgeDwellMs 才翻页（v2.0 T3）。
    ///
    /// v3.0.4（规则 R11/R12）：计时交给 <see cref="EdgeFlipState"/> 状态机 —— 由 40ms 心跳推进，
    /// 鼠标停在边缘不动也会到点自动翻；每次翻页后重新蓄力，持续停着会连续翻页（有冷却兜底）。
    /// 心跳与 MouseMove 双驱动共用同一状态机，靠"只在刚进入时设起点"保证幂等。
    /// 停留期间边缘有一条竖光带做蓄力反馈，进度严格 = dwell/EdgeDwellMs（光带满格与翻页同帧）。
    /// </summary>
    private void TryEdgeFlip(System.Windows.Point rootPos, string source = "mouse")
    {
        if (_pageCount <= 1) return;
        var w = Root.ActualWidth;
        if (w <= 0) return;

        var atLeft = rootPos.X < EdgeFlipZonePx;
        var atRight = rootPos.X > w - EdgeFlipZonePx;
        var result = _edgeFlip.Sample(DateTime.UtcNow, atLeft, atRight, _animating);
        _edgeInside = result.Direction != 0;
        // R12：连续翻页不再"翻后锁死"；镜像字段保持 true（可翻），只在离开区时置 false。
        _edgeArmed = result.Direction != 0;

        if (result.Direction == 0)
        {
            SetEdgeHint(0, 0);
            return;
        }

        // 光带进度严格取 dwell/EdgeDwellMs；心跳每帧刷新，到点那帧 progress=0（翻页归零重新蓄力）
        SetEdgeHint(result.Direction, result.Progress);
        if (!result.ShouldFlip) return;
        if (_animating) return;             // 防御性：动画期间不翻（状态机已暂停计时）

        var target = result.Direction < 0 ? _currentPage - 1 : _currentPage + 1;
        if (target < 0) return;
        if (target >= _pageCount)
        {
            // BUG-074：最后一页继续往右拖 → 直接新建一页（补一整页空位），翻过去后
            // 图标可放到新页任意格位；松手没放上去由 TrimTrailingEmptyPages 收掉空页
            if (!CreateDragPage()) return;
            _dragPageChanged = true;
            ClearHoverVisual();
            SetEdgeHint(0, 0);
            LogEdgeFlip("新建页", source);
            GoToPage(target, animate: true);
            return;
        }
        _dragPageChanged = true;
        ClearHoverVisual();
        SetEdgeHint(0, 0);
        LogEdgeFlip($"第 {target + 1}/{_pageCount} 页", source);
        // v3.0.3（R3）：恢复整页滑动；命中靠实时 _pageOffset，无需瞬切兜底
        GoToPage(target, animate: true);
    }

    /// <summary>v3.0.4（方案 §4.5 step 8）：边缘翻页日志补 dwell 与触发源（mouse/heartbeat）。</summary>
    private void LogEdgeFlip(string where, string source)
    {
#if DEBUG
        // 心跳每 40ms 调一次，翻页日志按源节流：mouse 每次都记，heartbeat 每秒最多一条
        if (source == "heartbeat")
        {
            if ((DateTime.UtcNow - _edgeLogAt).TotalMilliseconds < 1000) return;
            _edgeLogAt = DateTime.UtcNow;
        }
#endif
        LogLaunch($"[拖拽] 边缘翻页({source}) → {where}，dwell={EdgeDwellMs}ms，冷却={EdgeFlipCooldownMs}ms");
    }

    /// <summary>边缘蓄力光带：dir<0 左、>0 右、0 隐藏；progress 0~1 驱动亮度与长度</summary>
    private void SetEdgeHint(int dir, double progress)
    {
        var left = dir < 0 ? progress : 0;
        var right = dir > 0 ? progress : 0;
        EdgeHintLeft.Opacity = left <= 0 ? 0 : 0.12 + 0.78 * left;
        EdgeHintLeft.Height = 120 + 170 * left;
        EdgeHintRight.Opacity = right <= 0 ? 0 : 0.12 + 0.78 * right;
        EdgeHintRight.Height = 120 + 170 * right;
    }

    /// <summary>跨页拖拽松手在空白处：把图标放到当前页末尾（标准重排语义，总数不变）</summary>
    private void MoveEntryToPageEnd(AppEntry entry)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        if (!_slots.Remove(entry)) return;

        var pageStart = _currentPage * pageSize;
        var pageEnd = Math.Min(_slots.Count, pageStart + pageSize);

        // 目标页内优先占用最后一个空位
        var holeAt = -1;
        for (var i = pageStart; i < pageEnd; i++)
        {
            if (_slots[i].Kind == "hole") holeAt = i;
        }

        if (holeAt >= 0)
        {
            _slots[holeAt] = entry;
        }
        else if (pageStart >= _slots.Count)
        {
            _slots.Add(entry); // 目标页为空（超出当前格位）→ 直接追加
        }
        else
        {
            _slots.Insert(Math.Max(pageStart, pageEnd - 1), entry); // 页满 → 落页末格，后续整体后移
        }

        while (_slots.Count > 0 && _slots[^1].Kind == "hole") _slots.RemoveAt(_slots.Count - 1);
        SaveFoldersFromGrid();
        RefreshAfterStructureChange();
        LogLaunch($"[拖拽] '{entry.Name}' 移至第 {_currentPage + 1} 页末尾");
    }

    private void Item_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_pressToggleSelect)
        {
            _pressToggleSelect = false;
            return;
        }

        var entry = _pressEntry;
        var tile = _pressTile;
        var wasDragging = _dragging;
        _pressTimer?.Stop();
        _pulseTimer?.Stop();
        _pulseTile = null;
        _pressEntry = null;
        _pressTile = null;
        (sender as FrameworkElement)?.ReleaseMouseCapture();

        if (wasDragging)
        {
            HandleDrop(e, entry!, tile);
            return;
        }

        // I-1 ④松手未达阈值：FR-69 不对称回弹 160ms ease-out-back 轻过冲（指针还在图标上则回到 hover 值）
        if (sender is FrameworkElement upTile && !_wiggleMode && !_reduceMotion)
        {
            AnimateScale(upTile, upTile.IsMouseOver ? 1.06 : 1.0, DesignTokens.MotionRelease,
                EaseOutBack(DesignTokens.OvershootRelease));
        }

        // P-06：整理态下单击文件夹仍要能打开（展开成员、保持整理态不退出），
        // 只是不启动应用；文件夹的 × 角标已由 TileTemplate 的 DataTrigger 隐藏，不会"连锅端"。
        if (_wiggleMode)
        {
            if (entry is { Kind: "folder" }) OpenFolder(entry, sender as FrameworkElement);
            return;
        }
        if (entry is null) return;

        if (entry.Kind == "folder")
        {
            OpenFolder(entry, sender as FrameworkElement); // FR-51：单击文件夹仅展开，不启动（I-2 以图标中心为原点）
        }
        else
        {
            LaunchItem(entry);
        }
    }

    private void CancelPress(FrameworkElement? tile)
    {
        _pressTimer?.Stop();
        _pulseTimer?.Stop();
        _pulseTile = null;
        _pressEntry = null;
        _pressTile = null;
        ReleaseDragCapture();
        tile?.ReleaseMouseCapture();
        if (tile is not null && !_wiggleMode && !_reduceMotion)
            AnimateScale(tile, 1.0, DesignTokens.MotionRelease, EaseOutBack(DesignTokens.OvershootRelease));
    }

    /// <summary>拖拽结束：把 Root 上的鼠标捕获还回去（不还的话窗口会一直"粘"着鼠标）</summary>
    private void ReleaseDragCapture()
    {
        if (!_captureOnRoot) return;
        _captureOnRoot = false;
        if (ReferenceEquals(System.Windows.Input.Mouse.Captured, Root)) Root.ReleaseMouseCapture();
    }

    /// <summary>异常中断拖拽（捕获被抢、状态不一致）：把视觉和状态都复位，避免幽灵冻在屏幕上</summary>
    private void AbortDrag(string reason)
    {
        LogLaunch($"[拖拽] 中断：{reason}");
#if DEBUG
        LogDragPerf();
#endif
        var tile = _pressTile;
        _dragging = false;
        _captureOnRoot = false;
        _dragFromFolder = false;
        _dragPageChanged = false;
        _dragWorkQueued = false;
        _hoverSlotIndex = -1;
        _pressTimer?.Stop();
        _pulseTimer?.Stop();
        _pressEntry = null;
        _pressTile = null;
        _memberDropIndex = -1;
        HideGhost(tile);
        _dragSelection = null;
        ClearReflow(immediate: true);
        ClearMemberReflow();
        ClearHoverVisual();
        TrimTrailingEmptyPages(); // BUG-074：中断时收掉没用上的新页
        _mergeTimer?.Stop();
        _folderHoverTimer?.Stop();
        _folderLeaveTimer?.Stop();
        _folderLeaveTimer = null;
        if (_autoOpenFolder is not null)
        {
            _autoOpenFolder = null;
            CloseFolder();
        }
        if (ReferenceEquals(System.Windows.Input.Mouse.Captured, Root)) Root.ReleaseMouseCapture();
    }

    private void BeginItemDrag(System.Windows.Point startPos)
    {
        HideTileMenu();
        // 边缘翻页动画若未完全归零，页 TranslateTransform 残留会让槽位命中整格偏移
        SnapPageOffsetForHitTest();
        _dragging = true;
        _dragSpeed = 0;
        _lastDragAt = DateTime.MinValue;
        // 关键：拖拽期间捕获交给 Root。翻页时旧页会被 Visibility.Collapsed，图块一旦不可见，
        // 系统就释放它持有的鼠标捕获 → 之后的 MouseMove/MouseUp 全丢，表现为"拖到边缘就卡住"。
        // Root（窗口根 Grid）永远可见，不会因翻页/重排失去捕获。
        _captureOnRoot = Mouse.Capture(Root, System.Windows.Input.CaptureMode.Element);
        _dragFromFolder = _pressInFolderCard;
        if (_dragFromFolder)
            ShowToast(Loc.T("Main.Toast.DragOutHint"), 1800);
        _dragPageChanged = false;
        _edgeFlip.Reset();              // v3.0.4：每次拖拽从零开始蓄力
        _edgeInside = false;
        _edgeArmed = true;
        _hoverTile = null;
        _hoverSlotIndex = -1;
        _hoverZone = DropZone.Center;
        _dragWorkQueued = false;
        // v3.0.4（R11）：心跳在第一次 MouseMove 之前就会跑，先同步拖起位置，避免用陈旧坐标误判边缘。
        _pendingRootPt = startPos;
        _autoOpenFolder = null;
        _memberDropIndex = -1;
        _pulseTimer?.Stop();
        _pulseTile = null;

        // 多选整组拖：仅一层网格、非文件夹视图；拖的是已选中项且选中数>1
        _dragSelection = null;
        if (!_dragFromFolder
            && FolderOverlay.Visibility != Visibility.Visible
            && _pressEntry is { } press
            && _selected.Count > 1
            && _selected.Contains(press))
        {
            _dragSelection = OrderedSelection();
            if (_dragSelection.Count <= 1) _dragSelection = null;
        }
        else if (_pressEntry is { } solo && !_selected.Contains(solo))
        {
            // 拖未选中项 → 清空多选，走单拖
            ClearSelection();
        }

        if (_pressTile is not null)
        {
            // 整理模式下图块挂着抖动旋转变换，别清掉（清了会突然停摆，且在无变化的落点上不会自动恢复）
            if (!_wiggleMode) ResetTileVisual(_pressTile);
            // BUG-083：先摘掉 Opacity 上的动画！文件夹展开时成员入场用 BeginAnimation 做了
            // 淡入，FillBehavior 默认 HoldEnd，动画一直压着这个属性；直接赋 0 会被动画盖回 1。
            // 直接赋值覆盖"文件夹成员图块"（在 FolderMembers 里，不在网格槽，重放遍历不到）；
            // 网格图块则由下面的 DragHiddenState 负责重建后重放。
            _pressTile.BeginAnimation(OpacityProperty, null);
            _pressTile.Opacity = 0;
        }
        // v3.0.4（规则 R8/R9）：把"原位隐藏"登记为可重放状态，而不是一次性赋值。
        // 旧做法只有上面的 _pressTile.Opacity=0：翻页重建图块时 ResetTileVisualsIn 把 Opacity
        // 无条件刷回 1，源图块"复活"，与 DragLayer 幽灵并存成两个图标。
        // 现在同时写入 DragHiddenState，任何重建后都由 ApplyDragHiddenVisual 重新施加。
        if (_pressEntry is { } primaryEntry)
            _dragHidden.Begin(primaryEntry, _dragSelection);
        ApplyDragHiddenVisual();
        if (_pressEntry is { } entry)
        {
            // BUG-084：幽灵复用图块视觉 —— 应用显示原图标，文件夹显示毛玻璃 + 九宫格预览，
            // 尺寸 = IconSize（原来写死 68px，比图标小一圈，和鼠标也对不上）
            Ghost.Content = entry;
        }
        Ghost.BeginAnimation(OpacityProperty, null);
        Ghost.Opacity = 0.95;
        GhostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        GhostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        GhostScale.ScaleX = GhostScale.ScaleY = 1;
        if (_dragSelection is { Count: > 1 } sel)
        {
            GhostCountText.Text = $"×{sel.Count}";
            GhostCountBadge.Visibility = Visibility.Visible;
        }
        else
        {
            GhostCountBadge.Visibility = Visibility.Collapsed;
        }
        // v3.0.4（规则 R11）：心跳无条件启动 —— 多选整组拖也要能贴边翻页（V1-3 跨页往返）。
        // 心跳内部的"合并驻留补判"已加多选守卫，不会误触发合并预览。
        StartHoverTick();
        DragLayer.Visibility = Visibility.Visible;
        // V11-02（FR-62/63）：拖拽期幽灵每帧都在平移 —— 挂位图缓存，只光栅化一次
        ApplyDegraded(Ghost);
        MarkScene(_dragFromFolder ? "folder" : "drag");
        MoveGhost(startPos);
        // v2.1.4：不再整屏压暗（DragScrim 已删）。"选中"只做在被拖起的这枚图标上，
        // 由 GhostTemplate 里的 GhostMask（图标自身做透明度蒙版）静态承担，无需代码开关。
    }

    /// <summary>FR-62/63：翻页期的降档作用域。逐块缓存 vs 整页一份缓存 vs 只降采样，
    /// 用 LAUNCHDECK_DEGRADE=off|tile|page|lq + --flipbench 现场对照测量，默认取实测最快的一种。</summary>
    private sealed class FlipDegrade
    {
        public string Mode = "off";
        public readonly List<(FrameworkElement Tile, int Token)> Tiles = new();
        public readonly List<FrameworkElement> Pages = new();
    }

    private static readonly string FlipDegradeMode =
        (Environment.GetEnvironmentVariable("LAUNCHDECK_DEGRADE") ?? "page").ToLowerInvariant();

    /// <summary>缩放类动画是否也挂位图缓存（A/B 用：LAUNCHDECK_SCALE_CACHE=1 开启）</summary>
    private static readonly bool ScaleAnimCache =
        Environment.GetEnvironmentVariable("LAUNCHDECK_SCALE_CACHE") == "1";

    private FlipDegrade DegradePagesForFlip(ItemsControl incoming, ItemsControl outgoing, int ms)
    {
        var state = new FlipDegrade { Mode = FlipDegradeMode };
        if (_reduceMotion || state.Mode == "off") return state;

        foreach (var page in new[] { incoming, outgoing })
        {
            switch (state.Mode)
            {
                case "tile": // 逐块：每块一份缓存（实测反而更慢，留作对照）
                    foreach (var t in PageTiles(page).Select(x => x.Tile).ToList())
                        state.Tiles.Add((t, BeginAnimDegraded(t, ms)));
                    break;
                case "lq": // 只降采样，不挂缓存
                    foreach (var img in ImagesOf(page))
                        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);
                    state.Pages.Add(page);
                    break;
                default: // page：整页一份缓存（1 次光栅化，整页平移直接搬位图）
                    foreach (var img in ImagesOf(page))
                        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);
                    if (page.CacheMode is not BitmapCache) page.CacheMode = new BitmapCache(1);
                    state.Pages.Add(page);
                    break;
            }
        }
        return state;
    }

    private static void EndDegradePagesForFlip(FlipDegrade state)
    {
        foreach (var (tile, token) in state.Tiles) EndAnimDegradedIfToken(tile, token);
        foreach (var page in state.Pages)
        {
            page.CacheMode = null;
            foreach (var img in ImagesOf(page))
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        }
        state.Tiles.Clear();
        state.Pages.Clear();
    }

    /// <summary>拖拽速度（DIP/s，指数平滑）：驻留判定用它挡掉"快速掠过"（I-5 / I-3 防误触）。</summary>
    private double DragSpeed => _dragSpeed;

    private void UpdateDragSpeed(System.Windows.Point pt)
    {
        var now = DateTime.UtcNow;
        if (_lastDragAt != DateTime.MinValue)
        {
            var dt = (now - _lastDragAt).TotalMilliseconds;
            if (dt >= 1)
            {
                var inst = (pt - _lastDragPt).Length / dt * 1000.0;
                _dragSpeed = _dragSpeed * 0.55 + inst * 0.45;
            }
        }
        _lastDragPt = pt;
        _lastDragAt = now;
    }

    private void MoveGhost(System.Windows.Point rootPos)
    {
        // 纯合成层平移：不触发 measure/arrange，鼠标事件再密也只改两个 double。
        // BUG-085：幽灵以鼠标位置为中心（原来左上角对齐 pos-34，且按 68px 算，
        // 图标尺寸一变就偏；横向那点距离就是 34 和实际半宽之差）
        var half = (IconSize > 0 ? IconSize : 68) / 2;
        // v3.0.3（规则 R1 跟手优先）：幽灵中心严格等于鼠标热点，任何悬停状态都不改位置/尺寸。
        // 旧版中心带吸附（GhostPullRatio 0.45→0.25）已移除 —— 用户实测判定"图标飘在旁边、看不出落点"。
        // 状态反馈只允许作用在目标格（微放大/掀开），不允许动被拖物。多选 ×N 角标逻辑见下。
        var cx = rootPos.X;
        var cy = rootPos.Y;
        GhostMove.X = cx - half;
        GhostMove.Y = cy - half;
        if (GhostCountBadge.Visibility == Visibility.Visible)
        {
            GhostCountMove.X = cx + half - 10;
            GhostCountMove.Y = cy - half - 6;
        }
    }

    /// <summary>图块里图标图片的中心（Root 坐标）。幽灵叠加/蓄力框都按这个点对准，
    /// 不吃图块自身的 hover 缩放 —— 缩放绕中心，中心点不变。</summary>
    private System.Windows.Point IconCenterRoot(FrameworkElement tile)
    {
        var img = FindVisualChild<System.Windows.Controls.Image>(tile);
        if (img is { ActualWidth: > 0 })
            return img.TranslatePoint(
                new System.Windows.Point(img.ActualWidth / 2, img.ActualHeight / 2), Root);
        return tile.TranslatePoint(
            new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2), Root);
    }

    private void HideGhost(FrameworkElement? tile)
    {
        DragLayer.Visibility = Visibility.Collapsed;
        GhostCountBadge.Visibility = Visibility.Collapsed;
        // v2.2.0：拖拽收尾 —— 心跳/候选/幽灵遮挡度一并复位，别带到下一次拖拽
        _hoverTickTimer?.Stop();
        _hoverTickTimer = null;
        _hoverCandidateTile = null;
        _hoverCandidateSlot = -1;
        Ghost.BeginAnimation(OpacityProperty, null);
        Ghost.Opacity = 0.95;
        GhostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        GhostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        GhostScale.ScaleX = GhostScale.ScaleY = 1;
        // v2.2.2：充能（目标慢放大）在松手时已由 ClearHoverVisual / 落库重建接管，
        // 这里只把残留指针清掉，避免下次拖拽误判"还在那一格充能"。
        _chargeTile = null;
        // 拖拽结束：边缘蓄力光带必须熄灭，状态机清零
        _edgeFlip.Reset();
        _edgeInside = false;
        _edgeArmed = true;
        SetEdgeHint(0, 0);
        EndAnimDegraded(Ghost); // V11-02：拖拽结束摘掉位图缓存（NFR-12 静止期不常驻）
        if (tile is not null)
        {
            // 与 BeginItemDrag 对称：动画可能还压着 Opacity（文件夹成员淡入），先摘掉再还原。
            // 文件夹成员图块在 FolderMembers 里，不在网格槽，RestoreDragHiddenVisual 遍历不到。
            tile.BeginAnimation(OpacityProperty, null);
            tile.Opacity = 1;
        }
        // v3.0.4（规则 R8）：解除网格中所有被登记条目的隐藏（含重建后的新图块实例），并清空状态。
        // 替代旧版"只按 _pressTile + 多选组当场可见实例还原"，避免 AbortDrag / 翻页后残留隐藏图块。
        RestoreDragHiddenVisual();
    }

    /// <summary>FR-21：拖拽悬停命中检测（捕获状态下路由事件不可用，走手动 HitTest）</summary>
    private FrameworkElement? HitTestTile(System.Windows.Point ptPageHost, FrameworkElement? exclude)
    {
        FrameworkElement? hit = null;
        VisualTreeHelper.HitTest(PageHost, null, r =>
        {
            var el = FindItemAncestor(r.VisualHit);
            // v1.9：Collapsed 的页仍可能持有上一次布局的几何（翻页预热过的那页），
            // 命中测试会照样命中它的图块 —— 必须自己按 IsVisible 过滤，否则会命中看不见的那一页。
            if (el is not null && el.IsVisible && !ReferenceEquals(el, exclude))
            {
                hit = el;
                return HitTestResultBehavior.Stop;
            }
            return HitTestResultBehavior.Continue;
        }, new PointHitTestParameters(ptPageHost));
        return hit;
    }



    /// <summary>落点相对目标图块的水平分区。
    /// v2.1.2 起边界改成**图标矩形**（用户眼界可达的边），不再是"图块宽的 26%"：
    /// 图标正上/正下方那一条竖带 = Center（放到这个格位上）；图标左右两侧的空白 = Left / Right
    /// （插到它前/后）。旧版中心带只有图块宽的 48%，比图标还窄 —— 落在图标左边缘 20px 会被判成
    /// "插到它前面"，挥动时看起来完全随机。中心带停留 ≥650ms 演出"合成文件夹"后松手才是合并
    /// （BUG-1000006：原先中心带无条件合并，用户只想换位置却建出了文件夹）。</summary>
    private enum DropZone { Left, Center, Right, Outside }

    /// <summary>文件夹目标的中心带放大倍数（v2.1.8 / BUG-123：热区对齐"看起来能放进去"的范围）</summary>
    private const double FolderZoneScale = 1.4;

    /// <summary>应用目标中心带放大倍数（v2.9.2：略放宽，减少"叠在图标上却判成侧带/只换位"）</summary>
    private const double AppZoneScale = 1.15;

    /// <summary>
    /// 当前页网格左上角（PageHost 坐标）。必须取「装载 _currentPage 的那一槽」的真实变换后位置 ——
    /// 翻页槽带 TranslateTransform；ActivePage 回退到 PageA 时可能指错页。
    /// </summary>
    private System.Windows.Point GridOriginInPageHost()
    {
        ItemsControl? page = null;
        if (_slicesReady)
        {
            for (var i = 0; i < _slices.Length; i++)
            {
                if (_slicePage[i] == _currentPage) { page = _slices[i]; break; }
            }
        }
        page ??= ActivePage;
        if (page is { IsVisible: true, ActualWidth: > 0 })
        {
            try { return page.TranslatePoint(new System.Windows.Point(0, 0), PageHost); }
            catch { /* 未接入可视树 */ }
        }
        var blockW = double.IsNaN(GridBlockW) || GridBlockW <= 0 ? _cols * CellW : GridBlockW;
        var blockH = double.IsNaN(GridBlockH) || GridBlockH <= 0 ? _rows * CellH : GridBlockH;
        return new System.Windows.Point(
            (PageHost.ActualWidth - blockW) / 2,
            (PageHost.ActualHeight - blockH) / 2);
    }

    /// <summary>拖拽开始时若页偏移已接近整数，钉死变换，避免命中坐标差半格/一格。</summary>
    private void SnapPageOffsetForHitTest()
    {
        if (!_slicesReady) return;
        if (Math.Abs(_pageOffset - _currentPage) >= 0.02
            || Math.Abs(_offsetTarget - _currentPage) >= 0.02) return;
        _pageOffset = _currentPage;
        _offsetTarget = _currentPage;
        for (var i = 0; i < _slices.Length; i++)
        {
            if (_slicePage[i] == _currentPage) _sliceTx[i].X = 0;
        }
    }

    /// <summary>
    /// 图块所在格位的左上角（PageHost 坐标）。**不能用图块 TranslatePoint** —— 它会把图块的
    /// RenderTransform（让位 / 互换预览的 Shift、hover 的 Scale）算进去，图块被推开一格后
    /// 同一指针会被判成另一个分区，松手时位移归零又变回来（R6 就是守着这一点）。
    /// 页级翻页位移则必须计入（见 <see cref="GridOriginInPageHost"/>）。
    /// </summary>
    private System.Windows.Point SlotOriginOf(FrameworkElement tile)
    {
        var e = EntryOf(tile.DataContext);
        var abs = e is null ? -1 : _slots.IndexOf(e);
        var pageSize = Math.Max(1, _cols * _rows);
        if (abs >= 0 && _cols > 0 && _rows > 0 && abs / pageSize == _currentPage)
        {
            var idx = abs - _currentPage * pageSize;
            var origin = GridOriginInPageHost();
            return new System.Windows.Point(
                origin.X + (idx % _cols) * CellW,
                origin.Y + (idx / _cols) * CellH);
        }
        return tile.TranslatePoint(new System.Windows.Point(0, 0), PageHost);
    }

    /// <summary>
    /// v3.0.3（规则 R6）：落点是否落在文件夹**图块本体外接框外扩 ≤12px** 内。
    /// 图块本体 = 格中心 ± IconSize/2（与 TileRoot 里的 folderbox 一致）；用数据格位算中心
    /// （不吃让位/缩放 RenderTransform），页级位移由 GridOriginInPageHost 实时计入。
    /// 这是 R5 路径③"指针直接命中文件夹图块本体/外扩带"与旧"整格兜底"的分界。
    /// </summary>
    private bool IsDropOnFolderTileBounds(System.Windows.Point ptPageHost, AppEntry folder)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var abs = _slots.IndexOf(folder);
        if (abs < 0 || _cols <= 0 || _rows <= 0 || abs / pageSize != _currentPage) return false;
        var idx = abs - _currentPage * pageSize;
        var origin = GridOriginInPageHost();
        var cx = origin.X + (idx % _cols) * CellW + CellW / 2.0;
        var cy = origin.Y + (idx / _cols) * CellH + CellH / 2.0;
        var half = (IconSize > 0 ? IconSize : 68) / 2.0;
        var expand = LaunchDeck.Services.FolderDropPolicy.EffectiveExpandPx(Math.Min(CellW, CellH));
        return LaunchDeck.Services.FolderDropPolicy.IsInTileBand(
            ptPageHost.X, ptPageHost.Y, cx - half, cy - half, half * 2, half * 2, expand);
    }

    private DropZone ZoneOf(FrameworkElement tile, System.Windows.Point ptPageHost)
    {
        var hit = EntryOf(tile.DataContext);
        var origin = SlotOriginOf(tile);

        // v2.9.2：文件夹按整格判定（含格间隙），命中即 Center=放入。
        // 必须在 Outside 之前：原点稍偏时旧逻辑先 Outside，随后仍带回文件夹，
        // DropIntoGrid 把 Outside 当侧带 →「插到文件夹左侧」。
        if (hit is { Kind: "folder" })
        {
            var cw = Math.Max(1, CellW);
            var ch = Math.Max(1, CellH);
            var pad = Math.Max(8, Math.Min(cw, ch) * 0.12);
            var fx = ptPageHost.X - origin.X;
            var fy = ptPageHost.Y - origin.Y;
            if (fx < -pad || fy < -pad || fx > cw + pad || fy > ch + pad)
                return DropZone.Outside;
            return DropZone.Center;
        }

        var w = tile.ActualWidth;
        var h = tile.ActualHeight;
        if (w <= 0 || h <= 0) return DropZone.Center;
        // 分区一律按槽位坐标算（SlotOriginOf），不量图块当前位置。
        if (CellW > w) origin.X += (CellW - w) / 2;
        if (CellH > h) origin.Y += (CellH - h) / 2;
        var lx = ptPageHost.X - origin.X;
        var ly = ptPageHost.Y - origin.Y;
        if (lx < -2 || ly < -2 || lx > w + 2 || ly > h + 2) return DropZone.Outside;

        var icon = IconSize > 0 && IconSize < w ? IconSize : w;
        var cx = w / 2;
        var half = Math.Min(w / 2, icon / 2 * AppZoneScale);
        if (lx >= cx - half && lx <= cx + half) return DropZone.Center;
        return lx < cx ? DropZone.Left : DropZone.Right;
    }

    /// <summary>
    /// 当前页里"数据槽位 = abs"的那枚图块。**不用可视树命中测试**（v2.1.8 / BUG-123）：
    /// 让位预览会把图块整体平移一格，可视位置与数据槽位不再一致，指针明明对着文件夹，
    /// VisualTreeHelper 命中的却是刚被推进来的邻格图块 —— 分区随之判成 Left，
    /// 驻留计时根本不启动，松手就退化成"换位"（用户："从前往后怎么都放不进去"）。
    /// </summary>
    private FrameworkElement? TileAtSlot(int abs)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        if (abs < 0 || abs >= _slots.Count || abs / pageSize != _currentPage) return null;
        var entry = _slots[abs];
        foreach (var (slot, tile) in PageTiles(ActivePage))
        {
            if (slot.Current is { } e && ReferenceEquals(e, entry)) return tile;
        }
        return null;
    }

    /// <summary>
    /// 拖拽悬停判定（v2.2.0 重写，对齐《拖拽入文件夹交互优化方案 v1.0》规则 1~4）。
    ///
    /// 三件事和旧版不同：
    /// ①换格要过 <see cref="CellEnterHysteresisMs"/>ms 滞回 —— 快速扫过不亮描边、不起计时（规则 4）；
    /// ②网格已冻结，目标"数据槽位在哪、画在哪"一致，命中一律按槽位算（规则 1）；
    /// ③候选转正由 40ms 心跳负责，指针停下不再有 MouseMove 也能转正（否则停住就永远等不到反馈）。
    /// </summary>
    private void UpdateHover(System.Windows.Point ptPageHost)
    {
        // 悬停自动展开后视线已转到二层，一层不再判悬停
        if (_autoOpenFolder is not null) return;

        // 格位是等宽网格："指针落在哪一格"由槽位几何直接算出（O(1)），
        // 结果与命中测试等价，但不吃任何变换（BUG-123 的根因）。
        var slotNow = NearestSlotIndex(ptPageHost);
        var target = TileAtSlot(slotNow);
        var zone = target is null ? DropZone.Outside : ZoneOf(target, ptPageHost);
        var tileNow = zone == DropZone.Outside ? null : target as Border;   // 格间隙 / 网格外：不算悬停
        if (tileNow is not null)
        {
            var hitEntry = EntryOf(tileNow.DataContext);
            if (hitEntry is null || ReferenceEquals(hitEntry, _pressEntry) || hitEntry.Kind == "hole")
                tileNow = null;   // 自己 / 空位：不参与
        }

        _hoverNullPt = ptPageHost;

        // 已经在目标上：同格内不换意图 —— 左右微小移动不重启驻留计时（手抖不会把 dwell 清零）
        if (slotNow == _hoverSlotIndex && ReferenceEquals(tileNow, _hoverTile))
        {
            _hoverCandidateSlot = -1;
            _hoverCandidateTile = null;
            if (tileNow is not null && zone != _hoverZone) UpdateHoverZone(zone);
            return;
        }

        // 换目标：先只记候选，满 80ms 才转正（规则 4：扫过的格子闪一下描边 = 视觉噪音）
        if (slotNow != _hoverCandidateSlot || !ReferenceEquals(tileNow, _hoverCandidateTile))
        {
            _hoverCandidateSlot = slotNow;
            _hoverCandidateTile = tileNow;
            _hoverCandidateZone = zone;
            _hoverCandidateFrom = DateTime.UtcNow;
            return;
        }

        if ((DateTime.UtcNow - _hoverCandidateFrom).TotalMilliseconds >= CellEnterHysteresisMs)
            PromoteHoverCandidate();
    }

    /// <summary>候选转正：正式成为"当前悬停目标"（亮反馈 + 起驻留计时）。由心跳或下一次 MouseMove 触发。</summary>
    private void PromoteHoverCandidate()
    {
        var tile = _hoverCandidateTile;
        var slot = _hoverCandidateSlot;
        var zone = _hoverCandidateZone;
        _hoverCandidateTile = null;
        _hoverCandidateSlot = -1;
        if (slot < 0) return;
        if (slot == _hoverSlotIndex && ReferenceEquals(tile, _hoverTile)) return;

        ClearHoverVisual();
        _hoverSlotIndex = slot;
        if (tile is null) return;   // 空格：无反馈、无 dwell（松手 = 移到该格，规则 2 后半句）

        _hoverTile = tile as Border;
        _hoverZone = zone;
        _hoverCenterRoot = IconCenterRoot(tile);
        LogLaunch($"[hover] 目标 '{EntryOf(tile.DataContext)?.Name}' 分区={zone}（槽位 {slot}，滞回 {CellEnterHysteresisMs}ms 已满）");
        RefreshGhostLook();
        RestartHoverIntent();
    }

    /// <summary>同一枚目标上换了分区（中心带 ↔ 左右带）：
    /// 应用：滑到左右带 = 意图改成"插到它旁边"，驻留/合并预览取消。
    /// 文件夹：格内恒为 Center（见 ZoneOf），此分支基本只对应用生效。</summary>
    private void UpdateHoverZone(DropZone zone)
    {
        var wasCenter = _hoverZone == DropZone.Center;
        _hoverZone = zone;
        if (zone != DropZone.Center)
        {
            RefreshGhostLook();   // 中心带 → 侧带：幽灵从 0.55 叠加回到 1.0 跟手
            var hoverEntry = _hoverTile is null ? null : EntryOf(_hoverTile.DataContext);
            // 防守：若仍落在文件夹上（旧路径/外部调用），侧带不拆微开与放入计时
            if (hoverEntry?.Kind == "folder")
            {
                _mergeTimer?.Stop();
                return;
            }
            _dwellEntry = null;
            _mergeTimer?.Stop();
            _folderPeekTimer?.Stop();
            _folderHoverTimer?.Stop();
            // v2.2.2：充能中断 —— 从"合并意图"改判成"插到旁边"，目标得退回小反馈档，
            // 否则它会一直挂在 1.06，像"这一格已经被选中了"。
            StopCharge();
            PeekFolder(null, false);
            HideMergePreview();
            return;
        }
        if (!wasCenter)
        {
            RefreshGhostLook();                 // 侧带 → 中心带：幽灵缩到叠加档
            RestartHoverIntent();               // 回到中心带：重新等满驻留时长
        }
    }

    // ---------------- v2.0 T3：文件夹"微开" ----------------

    private FrameworkElement? _peekTile;
    private Border? _peekBox;

    /// <summary>
    /// 拖拽悬停到已有文件夹时，让毛玻璃容器"掀开一条缝"：底色提亮、描边变亮加粗、整体放大到 1.12。
    ///
    /// 这一步补的是"意图预告"：以前只有一个 1.08 的放大，和普通图标 hover 长得一样，
    /// 用户看不出"松手会放进这个文件夹"还是"松手只是换个位置"。
    /// Flare 的做法是 hover 放大 → 就地微开 → 停留吸附，我们取中间那一档。
    /// </summary>
    private void PeekFolder(FrameworkElement? tile, bool on)
    {
        if (!on)
        {
            if (_peekBox is null) return;
            var box = _peekBox;
            var ms = _reduceMotion ? 60 : 140;
            var bg = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));
            var br = new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
            box.Background = bg;
            box.BorderBrush = br;
            bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
                Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF),
                TimeSpan.FromMilliseconds(ms)));
            br.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
                Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF),
                TimeSpan.FromMilliseconds(ms)));
            box.BorderThickness = new Thickness(1);
            _peekTile = null;
            _peekBox = null;
            _peekTarget = null;
            return;
        }

        if (ReferenceEquals(_peekTile, tile) || tile is null) return;
        PeekFolder(null, false);

        var target = FindVisualChild<Border>(tile, b => string.Equals(b.Tag as string, "folderbox", StringComparison.Ordinal));
        if (target is null) return;
        _peekTile = tile;
        _peekBox = target;

        var msOn = _reduceMotion ? 60 : 150;
        var bgOn = new SolidColorBrush(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF));
        var brOn = new SolidColorBrush(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF));
        target.Background = bgOn;
        target.BorderBrush = brOn;
        bgOn.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
            Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF),
            TimeSpan.FromMilliseconds(msOn)));
        brOn.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
            Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF),
            TimeSpan.FromMilliseconds(msOn)));
        target.BorderThickness = new Thickness(1.5);
        if (!_wiggleMode)
        {
            AnimateScale(tile, 1.12, DesignTokens.MotionFast);
            AnimateLift(tile, -4, DesignTokens.MotionFast);
        }
    }

    /// <summary>
    /// 拖拽落点状态机（v2.2.0：网格冻结后只剩"停多久"这一个分歧器）。
    /// 默认语义永远是"插入顺延"（该槽位腾空、其余条目依次后移一位，
    /// 不做交换式换位 —— 交换会让用户找不到图标去了哪，iOS / macOS / Flare 都没有）。
    ///   App 图标中心带上停 600ms → 合并预览（松手成文件夹）
    ///   文件夹中心带上停 300ms → 微开（松手即放入）；停 600ms → 自动展开二层
    /// 快速掠过（速度 &gt; 800px/s）不计入驻留；网格在此期间一个像素都不动。
    /// </summary>
    private void RestartHoverIntent()
    {
        _folderHoverTimer?.Stop();
        _folderPeekTimer?.Stop();
        _mergeTimer?.Stop();

        if (_hoverTile is not { } tile) return;
        if (EntryOf(tile.DataContext) is not { } tEntry) return;
        if (ReferenceEquals(tEntry, _pressEntry) || tEntry.Kind == "hole") return;
        if (_pressEntry is not { } dragged) return;

        // 高速掠过不进入任何"驻留"分支：用户是在赶路，不是要停在这里。
        // v2.1.8（BUG-123）：但要记一笔 —— 速度降下来 / 指针停下时补一次，
        // 否则"快速进入后停下"会永远不计时（用户表现为"有时怎么都放不进去"）。
        if (DragSpeed > PreviewCancelSpeed)
        {
            _hoverIntentPending = true;
            StartHoverTick();
            return;
        }
        _hoverIntentPending = false;

        // v2.2.2（方案 v1.2 / 规则 2、规则 7）：**充能 = 目标自己的慢放大**，不画任何描边。
        // 中心带（合并/放入意图）= 1.0 → 1.06 在整段驻留里渐进；侧带（插到旁边）= 立刻 1.03 小反馈。
        // 旧版的白色蓄力圈（MergeRing）已按用户要求整体删除。
        // v2.9.2：整理模式（wiggle）也要跑充能——否则用户长按进整理后再拖，看起来完全没反应。
        if (_hoverZone == DropZone.Center)
            ChargeTile(tile, tEntry.Kind == "folder" ? FolderPeekMs : MergePreviewDelayMs);
        else
        {
            StopCharge();
            if (!_wiggleMode) AnimateScale(tile, SideBandFeedbackScale, DesignTokens.MotionFast);
        }

        // 换到非文件夹目标：上一个是文件夹的话要把"掀开"收回去（同格内移动不触发，防闪）
        if (tEntry.Kind != "folder" && _peekTile is not null && !ReferenceEquals(_peekTile, tile))
            PeekFolder(null, false);

        // 拖文件夹 = 调整位置（拖到别的图标上就是插入），不合并、不吸收
        if (dragged.Kind == "folder") return;

        // 拖的是应用，落点是文件夹：停 300ms 微开（松手即放入），停 600ms 自动展开二层。
        // v2.9.2：整理模式下同样允许放入已有文件夹（对齐 macOS Launchpad）。
        if (tEntry.Kind == "folder")
        {
            if (_openFolder is not null) { StopCharge(); return; }
            _dwellEntry = tEntry;
            StartFolderPeekTimer(tile, tEntry);
            StartFolderSpringTimer(tile, tEntry);
            return;
        }

        // 应用落应用：驻留 600ms 充能满 → 演出合并预览（没看到预览就不会合并）
        // v2.9.2：整理模式也允许合并（此前 if (_wiggleMode) return 导致长按后再拖永远建不成文件夹）
        _dwellEntry = tEntry;
        StartMergePreviewTimer(tile, tEntry);
    }

    /// <summary>
    /// v2.2.0：拖拽期的单一 40ms 心跳，管两件"没有事件也得推进"的事：
    /// ①悬停候选满 80ms 转正（指针停在两格之间时不会再产生 MouseMove，只能靠定时器）；
    /// ②被"速度过快"挡掉的驻留意图补判 —— 静止 ≥120ms 就把速度判 0，或速度已降到阈值以下就直接补起。
    /// 旧版是 140ms 的 <c>ScheduleHoverReArm</c>，只管②；现在与①合并成一个计时器，避免多路计时互相打架。
    /// </summary>
    private void StartHoverTick()
    {
        if (_hoverTickTimer is not null) return;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _hoverTickTimer = t;
        t.Tick += (_, _) =>
        {
            if (!_dragging) { t.Stop(); _hoverTickTimer = null; return; }

            // ⓪ v3.0.4（规则 R11）：边缘翻页计时自驱 —— 用最后已知指针位置推进 dwell，
            // 鼠标停在边缘不动（没有 MouseMove）时也能到点自动翻页。心跳与 MouseMove
            // 共用 EdgeFlipState 状态机，幂等，不会重复重置起点。
            TryEdgeFlip(_pendingRootPt, "heartbeat");

            // ①候选转正 / ②驻留补判只服务"合并文件夹预览"：多选整组拖不合并，跳过以免误触发。
            if (_dragSelection is { Count: > 1 }) return;

            // ① 候选转正
            if (_hoverCandidateSlot >= 0
                && (DateTime.UtcNow - _hoverCandidateFrom).TotalMilliseconds >= CellEnterHysteresisMs)
            {
                PromoteHoverCandidate();
            }

            // ② 驻留补判
            if (!_hoverIntentPending || _hoverTile is null) return;
            var stillMs = (DateTime.UtcNow - _lastDragAt).TotalMilliseconds;
            if (stillMs >= 120)
            {
                _dragSpeed = 0;
                _hoverIntentPending = false;
                LogLaunch("[hover] 指针静止 ≥120ms → 速度归零，补起驻留计时");
                RestartHoverIntent();
            }
            else if (DragSpeed <= PreviewCancelSpeed)
            {
                _hoverIntentPending = false;   // 还在动但已经很慢：直接补起（RestartHoverIntent 会自己再置位）
                RestartHoverIntent();
            }
        };
        t.Start();
    }

    /// <summary>
    /// 应用图标上驻留多久才演出"合成文件夹"（低于这个时长一律按插入顺延落位）。
    /// v2.2.0：《拖拽入文件夹交互优化方案 v1.0》规则 2 —— 650 → 600/700ms；Flare 约 1s 偏慢、
    /// mac Launchpad 约 0.5s，取 600ms 折中。
    /// </summary>
    private const int MergePreviewDelayMs = 600;

    /// <summary>文件夹上驻留多久自动展开二层</summary>
    private const int FolderSpringMs = 600;

    /// <summary>文件夹上驻留多久"微开"（松手 = 放进这个文件夹）</summary>
    private const int FolderPeekMs = 300;

    /// <summary>v2.2.0：换悬停目标前的停留门槛（ms）—— 快速扫过不亮反馈、不起计时</summary>
    private const int CellEnterHysteresisMs = 80;

    /// <summary>v2.2.0：合并锁定后允许的抖动半径（相对格子短边）—— 半格内不退锁</summary>
    private const double MergeLockToleranceRatio = 0.5;

    /// <summary>
    /// v3.0.3（规则 R1/R2 跟手优先 + 所见即所得）：幽灵尺寸**恒定 1.0**，任何悬停/锁定状态都不缩放，
    /// 只靠透明度区分状态（中心带 0.85 / 锁定 0 淡出）。旧版 0.55 把幽灵缩到半尺寸、被用户实测否定。
    /// </summary>
    private const double GhostMergeScale = 1.0;
    private const double GhostMergeOpacity = 0.85;

    /// <summary>幽灵向目标图标中心靠拢的比例。v3.0.3 起恒为 0 = 完全跟手，保留常量仅供追溯。</summary>
    private const double GhostPullRatio = 0.0;

    /// <summary>
    /// v3.0.3（规则 R1）：锁定态幽灵保持原尺寸，仅靠 opacity→0 淡出（120ms），严禁"缩小吸入"演出。
    /// 旧版 0.14 会把幽灵缩到几乎消失，用户无法判断拖的是谁。
    /// </summary>
    private const double GhostLockedScale = 1.0;

    /// <summary>合并锁定后的抖动容忍半径：半格（格宽/格高取小者的一半）</summary>
    private double MergeLockTolerancePx()
        => Math.Max(PreviewCancelPx, Math.Min(CellW, CellH) * MergeLockToleranceRatio);

    /// <summary>合并锁定后抖动容忍的下限（DIP）：格子算出来比这还小时（密集模式）按它兜底</summary>
    private const double PreviewCancelPx = 16;

    /// <summary>驻留/预览取消的速度上限（DIP/s）</summary>
    private const double PreviewCancelSpeed = 800;

    /// <summary>合并预览的锚点（PageHost 坐标）：取消判定按"离锚点多远"算，
    /// 不能用命中测试 —— 预览弹出时让位会回滚，图块位置变了会把自己判成"已离开"。</summary>
    private System.Windows.Point _mergePreviewAnchor;

    private void StartMergePreviewTimer(FrameworkElement tile, AppEntry target)
    {
        // v2.9.2：一进入合并驻留就给可见提示（充能缩放仍偏弱时用户也能知道在等什么）
        ShowToast(Loc.T("Main.Toast.MergeHint"), 1600);
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(MergePreviewDelayMs) };
        _mergeTimer = t;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_dragging) return;
            if (!ReferenceEquals(_hoverTile, tile)) return;
            ShowMergePreview(tile, target);
        };
        t.Start();
    }

    /// <summary>I-3 规格 B：拖应用悬停在文件夹上 600ms → 自动展开二层</summary>
    private void StartFolderSpringTimer(FrameworkElement tile, AppEntry folder)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FolderSpringMs) };
        _folderHoverTimer = t;
        LogLaunch($"[hover] 驻留计时开始 '{folder.Name}'（{FolderSpringMs}ms 展开）");
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_dragging || _openFolder is not null) return;
            if (!ReferenceEquals(_hoverTile, tile)) return;
            LogLaunch($"[拖拽] 悬停 '{folder.Name}' {FolderSpringMs}ms → 自动展开二层");
            OpenFolder(folder, tile);
            _autoOpenFolder = folder;
            _autoOpenedAt = DateTime.UtcNow;
            _autoTouched = false;
                _memberDropIndex = -1;
        };
        t.Start();
    }

    /// <summary>应用悬停在文件夹上 300ms → 微开（掀开一条缝）：这是"松手会放进这个文件夹"的承诺。
    /// 快速掠过不给这个承诺 —— 那时落点按占位替换处理，文件夹整体让开。</summary>
    private void StartFolderPeekTimer(FrameworkElement tile, AppEntry folder)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FolderPeekMs) };
        _folderPeekTimer = t;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_dragging || _pressEntry is null) return;
            if (!ReferenceEquals(_hoverTile, tile)) return;
            if (_pressEntry.Kind == "folder") return;
            if (_openFolder is not null) return;
            PeekFolder(tile, true);
            _peekTarget = folder;
            LogLaunch($"[hover] 停留 '{folder.Name}' {FolderPeekMs}ms → 微开，松手即放入");
        };
        t.Start();
    }

    /// <summary>
    /// v2.2.2（方案 v1.2 / 规则 2、规则 7）：**充能 = 目标图标自己的慢放大**，不再是白色描边框。
    ///
    /// 用户实测 v2.2.1 后的原话是"白描边框太突兀"，方案因此把充能反馈改成"目标微放大 1.0 → 1.06 渐进"，
    /// 并且明确"不再保留任何描边/外框类反馈"。所以旧版的 MergeRing（外壳白框 + 外侧柔光 + 收缩动画）
    /// 整块删掉了，进度感全靠这一条缩放：前 <see cref="ChargeHeadMs"/> 快速到 1.02（0ms 反馈，
    /// 不然停上去像没反应），剩下的驻留时间慢慢爬到 1.06（"再等一下就成了"）。
    ///
    /// 为什么用关键帧而不是一次 ease-out：单段 ease-out 的形变几乎全发生在头 150ms，
    /// 后 450ms 眼睛看不出变化 —— 那就是"没有进度"。两段式能把 1.02→1.06 摊到整段驻留里。
    ///
    /// 只动 RenderTransform.Scale，不触发任何重排（方案实现提示第 3 条）。
    /// </summary>
    private void ChargeTile(FrameworkElement tile, int dwellMs)
    {
        // v2.9.2：整理模式也充能（缩放与抖动旋转不在同一轴，可并存）
        _chargeTile = tile;
        var v = VisualOf(tile);

        if (_reduceMotion)
        {
            v.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            v.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            v.Scale.ScaleX = v.Scale.ScaleY = DwellChargeScale;
            return;
        }

        var total = Math.Max(ChargeHeadMs + 40, dwellMs);
        var head = Math.Min(ChargeHeadMs, total / 2);
        var token = BeginAnimDegraded(tile, total, cache: false);
        var ax = BuildChargeAnimation(total, head);
        var ay = BuildChargeAnimation(total, head);
        ax.Completed += (_, _) => EndAnimDegradedIfToken(tile, token);
        v.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
        v.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
    }

    /// <summary>充能的形变曲线：0 → head 到 1.02（立刻有反应），head → total 到 1.06（**匀速**慢慢充）。
    /// 第二段特意不用 ease-out：ease-out 的形变集中在段首，后 300ms 几乎看不出变化 —— 那就是"没有进度"。</summary>
    private static DoubleAnimationUsingKeyFrames BuildChargeAnimation(int total, int head)
    {
        var a = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.HoldEnd };
        a.KeyFrames.Add(new EasingDoubleKeyFrame(DwellChargeKick, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(head)))
        { EasingFunction = EaseOutQuart() });
        a.KeyFrames.Add(new LinearDoubleKeyFrame(DwellChargeScale, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(total))));
        return a;
    }

    /// <summary>停掉充能：目标回 1.0（或侧带小反馈档），并清掉"正在充能"的指针。</summary>
    private void StopCharge(double to = 1.0)
    {
        var tile = _chargeTile;
        _chargeTile = null;
        if (tile is null) return;
        // v2.9.2：整理模式也要把充能缩回，否则目标会卡在 1.12
        AnimateScale(tile, to, DesignTokens.MotionFast);
    }

    /// <summary>立刻反馈档（充能头 120ms 到这里）</summary>
    private const double DwellChargeKick = 1.04;

    /// <summary>充能满档（v2.9.2：1.06→1.12，原先 6% 太弱，用户反馈"停 0.6s 完全没反应"）</summary>
    private const double DwellChargeScale = 1.12;

    /// <summary>侧带（插到旁边）的即时反馈档：比 hover 小一点，避免和"要合并"混淆</summary>
    private const double SideBandFeedbackScale = 1.03;

    /// <summary>充能"起手"阶段时长：0ms 反馈必须有，但不能快到像弹一下</summary>
    private const int ChargeHeadMs = 120;

    /// <summary>图块模板里按 Tag 找节点（皮肤层/两个 mini 图标/应用面板都靠它拿）。</summary>
    private static FrameworkElement? FindTagged(DependencyObject? root, string tag)
    {
        if (root is null) return null;
        if (root is FrameworkElement fe && fe.Tag is string s && s == tag) return fe;
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
            if (FindTagged(VisualTreeHelper.GetChild(root, i), tag) is { } hit) return hit;
        return null;
    }

    /// <summary>
    /// v2.2.1（方案 v1.1 / 规则 7）：合并锁定 = **目标格原地变成文件夹**。
    ///
    /// 旧实现（v2.1.x~v2.2.0）是在 DragLayer 上弹一个独立的毛玻璃卡片：尺寸虽然等于图标，
    /// 但它是"屏幕上多出来的一层"——0.86→1 的缩放弹出、自己一套排版（文字基线、圆角都可能差 1px），
    /// 松手后图块重建还会再跳一下。规则 7 明确禁止这种形态（V10 验收）。
    ///
    /// 现在直接切目标图块自己的 MergeSkin 层（TileTemplate 里那一块，与一层文件夹图块同尺寸同圆角同字号）：
    /// 零浮层、零缩放弹出，松手落库后看到的就是同一个东西，不会有"第二层动画"。
    /// </summary>
    private void ShowMergePreview(FrameworkElement tile, AppEntry target)
    {
        if (_pressEntry is null) return;
        if (ReferenceEquals(_mergePreviewTarget, target) && _mergeSkinPanel is not null) return;

        var skin = FindTagged(tile, "merge-skin");
        var imgA = FindTagged(skin, "merge-skin-a") as System.Windows.Controls.Image;
        var imgB = FindTagged(skin, "merge-skin-b") as System.Windows.Controls.Image;
        if (skin is null || imgA is null || imgB is null)
        {
            LogLaunch("[hover] 图块里找不到 MergeSkin（模板未更新？）→ 放弃预览，退回插入顺延");
            return;
        }

        HideMergePreview();
        _chargeTile = null;          // 充能"收满"变文件夹：缩放由下面那一句归 1.0 接管
        // I-5 ①：锁定前把任何让位预演回滚，目标格恢复占用（v2.2.0 起拖动中本来就不让位，这里是双保险）
        ClearReflow();
        ClearMemberReflow();
        _mergePreviewAnchor = Mouse.GetPosition(PageHost);

        // 顺序必须与落库完全一致：MergeIntoNewFolder 建的是 Members = { target, dragged }
        // （目标在左、被拖的在右）。反过来的话松手那一帧两个小图标会互换位置 —— 又是一次"闪现"。
        imgA.Source = target.Icon;
        imgB.Source = _pressEntry.Icon;

        // 悬停期目标被充能放大到 1.06；原地变形必须是**槽位尺寸**，先归 1.0
        // （120ms，眼睛跟着看就是"贴合"而不是"弹出"；v1.2 之后这是唯一的收尾动作，没有描边框要收）
        AnimateScale(tile, 1.0, 120);
        _mergeSkinAppPanel = FindTagged(tile, "app-panel");
        if (_mergeSkinAppPanel is not null) _mergeSkinAppPanel.Opacity = 0;

        skin.BeginAnimation(OpacityProperty, null);
        skin.Opacity = _reduceMotion ? 1 : 0;
        skin.Visibility = Visibility.Visible;
        if (!_reduceMotion)
            skin.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(MotionMs(90))) { EasingFunction = EaseOutQuart() });

        _mergeSkinTile = tile;
        _mergeSkinPanel = skin;
        _mergePreviewTarget = target;
        // 规则 5：锁定后被拖图标缩进这一格里（幽灵 0.55 → 0.14 淡出，见 RefreshGhostLook）
        RefreshGhostLook();
        LogLaunch($"[hover] '{_pressEntry.Name}' 停留在 '{target.Name}' 中心 {MergePreviewDelayMs}ms"
            + " → 该格原地变形为文件夹（无浮层），松手即合并");
    }

    /// <summary>收起"原地变形"：皮肤藏起来、应用面板复原。位置/尺寸从来没动过，所以不需要任何收尾动画。</summary>
    private void HideMergePreview(bool fade = false)
    {
        _ = fade;
        if (_mergeSkinPanel is { } skin)
        {
            skin.BeginAnimation(OpacityProperty, null);
            skin.Opacity = 1;
            skin.Visibility = Visibility.Collapsed;
        }
        if (_mergeSkinAppPanel is { } ap) ap.Opacity = 1;
        var hadTile = _mergeSkinTile;
        _mergeSkinPanel = null;
        _mergeSkinAppPanel = null;
        _mergeSkinTile = null;
        _mergePreviewTarget = null;
        // 退锁但指针还在这一格上：把放大还原成 hover 档（1.08），否则格子看着"没被选中"
        if (hadTile is not null && !_wiggleMode && ReferenceEquals(hadTile, _hoverTile))
            AnimateScale(hadTile, 1.08, DesignTokens.MotionFast);
        RefreshGhostLook();
    }

    /// <summary>合并预览立即收起（兼容旧调用点）</summary>
    private void CollapseMergePreview() => HideMergePreview();

    /// <summary>I-5 ③：拖离预览锚点 / 速度超限 → 收起预览，回到插入顺延语义，驻留计时清零。</summary>
    private void CancelMergePreview()
    {
        if (_mergePreviewTarget is null) return;
        LogLaunch("[hover] 合并预览取消（拖离锚点或速度超限）→ 回到插入顺延");
        HideMergePreview(fade: true);
        _mergeTimer?.Stop();
        _hoverSlotIndex = -1;   // 允许重新判定悬停与驻留
    }

    private void ClearHoverVisual()
    {
        _dwellEntry = null;
        _hoverIntentPending = false;
        _folderHoverTimer?.Stop();
        _folderPeekTimer?.Stop();
        _mergeTimer?.Stop();
        HideMergePreview();
        StopCharge();                // 移走/换目标：充能目标回 1.0（v2.2.2 起没有描边框要淡出）
        PeekFolder(null, false);
        _hoverSlotIndex = -1;
        _hoverZone = DropZone.Center;
        if (_hoverTile is not null && !_wiggleMode)
        {
            AnimateScale(_hoverTile, 1.0, DesignTokens.MotionFast);
            AnimateLift(_hoverTile, 0, DesignTokens.MotionFast);
        }
        _hoverTile = null;
        _hoverCenterRoot = null;
        RefreshGhostLook();   // 离开目标 → 幽灵回到跟手原尺寸
    }

    /// <summary>
    /// v3.0.3（规则 R1/R2）：幽灵尺寸恒定 1.0、中心恒跟手，状态只用透明度表达 ——
    /// 中心带 0.85（两态可区分）、锁定 0（120ms 淡出交给文件夹 tile 承接）、其余 0.95。
    /// 旧版在这里按状态算 scale（0.55/0.14）被用户实测否定，已移除；不再触发任何缩放动画。
    /// </summary>
    private void RefreshGhostLook()
    {
        if (!_dragging || Ghost is null) return;
        var locked = _mergePreviewTarget is not null;
        var mergeIntent = !locked && _hoverTile is not null && _hoverZone == DropZone.Center;
        var opacity = locked ? 0.0 : (mergeIntent ? GhostMergeOpacity : 0.95);

        // 尺寸恒定：任何时刻都把缩放动画摘掉并钉在 1.0（含从旧状态恢复的路径）
        GhostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        GhostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        GhostScale.ScaleX = GhostScale.ScaleY = 1.0;

        var ms = _reduceMotion ? 0 : 120;
        Ghost.BeginAnimation(OpacityProperty, null);
        if (ms == 0)
        {
            Ghost.Opacity = opacity;
            return;
        }
        Ghost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(Ghost.Opacity, opacity, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOutQuart() });
    }

    // ---------------- I-3 拖拽实时让位（只动 Transform，不重排数据） ----------------

    /// <summary>离鼠标最近的槽位（按格中心判定 = 越过相邻槽位中线才换目标，防边界抖动）</summary>
    private int NearestSlotIndex(System.Windows.Point ptPageHost)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        if (_cols <= 0 || _rows <= 0) return _currentPage * pageSize;

        var origin = GridOriginInPageHost();
        var col = (int)Math.Round((ptPageHost.X - origin.X - CellW / 2) / Math.Max(1, CellW), MidpointRounding.AwayFromZero);
        var row = (int)Math.Round((ptPageHost.Y - origin.Y - CellH / 2) / Math.Max(1, CellH), MidpointRounding.AwayFromZero);
        col = Math.Clamp(col, 0, _cols - 1);
        row = Math.Clamp(row, 0, _rows - 1);
        return _currentPage * pageSize + row * _cols + col;
    }

    // v2.2.0（方案 v1.0 / 规则 1）：原来这里有一个 UpdateReflow —— 拖到哪就把"松手后的顺序"
    // 实时演一遍。它是用户所有"飘"的来源：
    //   ①一让位，原来那个"有图标的目标格"就变成空格/别的图标 → 驻留对象变了、计时被打断；
    //   ②光标动几个像素就在"插入让位"和"合并预览"之间来回跳（玻璃描边时有时无）；
    //   ③松手时预览顺序若与落库顺序有半点出入，整排图标会再翻一次（用户："等松手时闪现地变一下"）。
    // Flare 与 mac Launchpad 都是"拖着的时候网格根本不动、松手后一次补位"，现在照此执行：
    // 悬停阶段只做 目标反馈 + 驻留计时，任何位移都留到 HandleDrop → AnimateReflowFrom 一次算完。

    private void ClearReflow(bool immediate = false)
    {
        foreach (var page in _slices)
        {
            foreach (var (_, tile) in PageTiles(page).ToList())
            {
                if (!TileVisuals.TryGetValue(tile, out var v)) continue;
                if (immediate)
                {
                    StopSpring(tile);
                    v.Shift.BeginAnimation(TranslateTransform.XProperty, null);
                    v.Shift.BeginAnimation(TranslateTransform.YProperty, null);
                    v.Shift.X = 0;
                    v.Shift.Y = 0;
                }
                else
                {
                    AnimateShift(tile, 0, 0);
                }
            }
        }
    }

    // ---------------- I-3 悬停自动展开的二层拖放 ----------------

    private void MaintainAutoOpenedFolder(System.Windows.Point ptInCard, System.Windows.Point ptInMembers)
    {
        if (_autoOpenFolder is not { } folder) return;
        if (!ReferenceEquals(_openFolder, folder))
        {
            _autoOpenFolder = null;
            return;
        }

        var inside = ptInCard.X >= 0 && ptInCard.Y >= 0
            && ptInCard.X <= FolderCard.ActualWidth && ptInCard.Y <= FolderCard.ActualHeight;
        if (inside)
        {
            _autoTouched = true;
            _folderLeaveTimer?.Stop();
            UpdateMemberHover(ptInMembers);
            return;
        }

        // 刚展开、鼠标还没挪进卡片（卡片是居中的，图标常在卡片外）→ 给 700ms 缓冲，不算"拖离"
        if (!_autoTouched && (DateTime.UtcNow - _autoOpenedAt).TotalMilliseconds < 700) return;

        // 离开卡片 ≥300ms 才收起（防手抖），收起后继续一层让位
        if (_folderLeaveTimer is not null) return;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _folderLeaveTimer = t;
        t.Tick += (_, _) =>
        {
            t.Stop();
            _folderLeaveTimer = null;
            if (_autoOpenFolder is null) return;
            ClearMemberHover();
            CloseFolder();
            _autoOpenFolder = null;
            _autoTouched = false;
                LogLaunch("[拖拽] 拖离自动展开的文件夹 300ms → 收起回一层");
        };
        t.Start();
    }

    private void UpdateMemberHover(System.Windows.Point ptInMembers)
    {
        if (_autoOpenFolder is not { } folder || folder.Members is null) return;

        // BUG-080：悬停也改走几何取格，与让位预览同源（命中测试会被平移后的图块骗到）
        var idx = MemberIndexAt(ptInMembers);
        var newIdx = idx < 0 || idx >= folder.Members.Count ? folder.Members.Count : idx;
        if (newIdx == _memberDropIndex) return;
        _memberDropIndex = newIdx;

        if (_memberHoverTile is { } old) AnimateScale(old, 1.0, DesignTokens.MotionFast);
        _memberHoverTile = null;
        if (newIdx >= folder.Members.Count) return;
        if (FolderMembers.ItemContainerGenerator.ContainerFromIndex(newIdx) is not ContentPresenter cp) return;
        var fe = FindItemDescendant(cp);
        if (fe is null) return;
        _memberHoverTile = fe;
        AnimateScale(fe, 1.08, DesignTokens.MotionFast);
    }

    private void ClearMemberHover()
    {
        _memberDropIndex = -1;
        if (_memberHoverTile is { } old) AnimateScale(old, 1.0, DesignTokens.MotionFast);
        _memberHoverTile = null;
    }

    /// <summary>
    /// 文件夹展开视图内拖动成员：把松手后的重排提前演出来（remove+insert，网格位移）。
    /// 落点语义与 HandleFolderMemberDrop 完全一致：指针所在格 → 插到该格之前；
    /// 落在末尾空白格 → 追加到末位；在网格外 → 吸附回原样。
    /// </summary>
    private void UpdateMemberReflow(System.Windows.Point ptInMembers)
    {
        if (!_dragging || _openFolder is not { } folder || folder.Members is null
            || _pressEntry is not { } dragged)
        {
            ClearMemberReflow();
            return;
        }

        var to = MemberIndexAt(ptInMembers);
        if (to < 0)
        {
            ClearMemberReflow();
            return;
        }
        var members = folder.Members;
        var from = members.IndexOf(dragged);
        if (from < 0)
        {
            ClearMemberReflow();
            return;
        }
        // BUG-080：插入点 = "摘掉自己之后"的下标；插回原位 = 不需要让位
        var insertAt = Math.Clamp(to > from ? to - 1 : to, 0, members.Count - 1);
        if (insertAt == from)
        {
            ClearMemberReflow();
            return;
        }
        if (_memberReflowActive && insertAt == _memberReflowTo) return;
        _memberReflowTo = insertAt;

        var (cellW, cellH) = MemberCellSize();
        var cols = MemberColumns();
        if (cellW <= 0 || cellH <= 0 || cols <= 0) return;

        var order = new List<AppEntry>(members);
        order.RemoveAt(from);
        order.Insert(insertAt, dragged);

        var movedCount = 0;
        foreach (var tile in FolderMemberTiles())
        {
            if (EntryOf(tile.DataContext) is not { } me) continue;
            if (ReferenceEquals(me, dragged)) continue; // 被拖成员本体是影子，不动
            var oldIdx = members.IndexOf(me);
            var newIdx = order.IndexOf(me);
            if (oldIdx < 0 || newIdx < 0) continue;
            var dx = (newIdx % cols - oldIdx % cols) * cellW;
            var dy = (newIdx / cols - oldIdx / cols) * cellH;
            if (dx != 0 || dy != 0) movedCount++;
            AnimateShift(tile, dx, dy);
        }
        _memberReflowActive = true;
        LogLaunch($"[reflow-文件夹] '{dragged.Name}' 在 '{folder.Name}' 内预演 {from}→{insertAt}，需让位 {movedCount} 个");
    }

    private void ClearMemberReflow()
    {
        if (!_memberReflowActive) return;
        _memberReflowActive = false;
        _memberReflowTo = -1;
        foreach (var tile in FolderMemberTiles()) AnimateShift(tile, 0, 0);
    }

    /// <summary>二层成员网格列数（FitFolderCard 里按主网格列数定的；退化时也跟主网格走）</summary>
    private int MemberColumns()
    {
        var uniform = FindVisualChild<System.Windows.Controls.Primitives.UniformGrid>(FolderMembers);
        return uniform is { Columns: > 0 } ? uniform.Columns : Math.Max(1, _cols);
    }

    /// <summary>
    /// 指针落在成员网格的第几格（0-based；落在末尾空白格 → 成员数；网格外 → -1）。
    /// BUG-080：这里必须用几何算，不能用命中测试 —— 让位预览会把图块整格平移，
    /// 命中测试打到的是"已经被推走"的图块，插入点会在两个值之间来回翻转，
    /// 表现为左边的图标疯狂瞬移。
    /// </summary>
    private int MemberIndexAt(System.Windows.Point ptInMembers)
    {
        if (_openFolder is not { } folder || folder.Members is null) return -1;
        var count = folder.Members.Count;
        if (count == 0) return -1;

        var uniform = FindVisualChild<System.Windows.Controls.Primitives.UniformGrid>(FolderMembers);
        var cols = MemberColumns();
        var (cellW, cellH) = MemberCellSize();
        if (uniform is null || cols <= 0 || cellW <= 0 || cellH <= 0) return -1;

        System.Windows.Point origin;
        try
        {
            origin = uniform.TranslatePoint(new System.Windows.Point(0, 0), FolderMembers);
        }
        catch
        {
            return -1;
        }

        var x = ptInMembers.X - origin.X;
        var y = ptInMembers.Y - origin.Y;
        if (x < 0 || y < 0 || x >= uniform.ActualWidth || y >= uniform.ActualHeight) return -1;

        var col = Math.Min(cols - 1, (int)(x / cellW));
        var idx = (int)(y / cellH) * cols + col;
        return Math.Clamp(idx, 0, count);
    }

    /// <summary>二层成员单元格尺寸（由 UniformGrid 实测布局反推）</summary>
    private (double W, double H) MemberCellSize()
    {
        var uniform = FindVisualChild<System.Windows.Controls.Primitives.UniformGrid>(FolderMembers);
        if (uniform is null || uniform.Columns <= 0 || uniform.ActualWidth <= 0 || uniform.ActualHeight <= 0)
            return (0, 0);
        var cols = uniform.Columns;
        var rows = Math.Max(1, (int)Math.Ceiling(Math.Max(1, FolderMembers.Items.Count) / (double)cols));
        return (uniform.ActualWidth / cols, uniform.ActualHeight / rows);
    }

    private void HandleDrop(System.Windows.Input.MouseButtonEventArgs e, AppEntry entry, FrameworkElement? tile)
    {
        _dragging = false;
#if DEBUG
        LogDragPerf();
#endif
        // I-5：合并预览已经演出过 → 用户看到的就是"合好的文件夹"，松手必须真的合并。
        // 状态要在收尾清理前抓下来。
        var mergeTarget = _mergePreviewTarget;
        // 已经"微开"的文件夹（看到它掀开了，松手就是放进去）—— 同样在清理前抓
        var peekTarget = entry.Kind == "folder" ? null : _peekTarget;
        ReleaseDragCapture();
        HideGhost(tile);
        ClearHoverVisual();
        _mergeTimer?.Stop();
        _folderHoverTimer?.Stop();
        _folderPeekTimer?.Stop();
        _folderLeaveTimer?.Stop();
        _folderLeaveTimer = null;

        var wasFromFolder = _dragFromFolder;
        _dragFromFolder = false;
        var crossedPage = _dragPageChanged; // 本次拖拽期间靠边缘翻过页
        _dragPageChanged = false;

        // I-3：在自动展开的文件夹里松手 → 插入到高亮成员的位置（二层放置）
        if (_autoOpenFolder is { } autoFolder && ReferenceEquals(_openFolder, autoFolder))
        {
            var inCard = e.GetPosition(FolderCard);
            var inside = inCard.X >= 0 && inCard.Y >= 0
                && inCard.X <= FolderCard.ActualWidth && inCard.Y <= FolderCard.ActualHeight;
            if (inside)
            {
                var at = _memberDropIndex < 0 ? autoFolder.Members?.Count ?? 0 : _memberDropIndex;
                ClearMemberHover();
                _autoOpenFolder = null;
                AddToFolderAt(autoFolder, entry, at);
                CloseFolder();
                return;
            }
            // 卡片外松手：视为放回一层，收起后继续按落点放置
            ClearMemberHover();
            _autoOpenFolder = null;
            CloseFolder();
        }

        // 让位只是视觉预演：落库前先归零，命中测试才对得上真实格位
        ClearReflow(immediate: true);
        ClearMemberReflow();
        TrimTrailingEmptyPages(); // BUG-074：拖拽中新建的页若最终没放上图标，收掉

        // 文件夹展开视图内拖动：卡片内 → 文件夹内排序；卡片外 → 移到松手位置（不再固定跟在文件夹后面）
        if (wasFromFolder)
        {
            HandleFolderMemberDrop(e, entry);
            return;
        }

        // v2.1.3：记下松手瞬间幽灵的左上角（Root 坐标）。落库重建图块后，被拖的那个
        // 从这里 130ms 直线收到新格位 —— 不再"先飞回拖动起点、再从起点划过去"。
        var dropRoot = e.GetPosition(Root);
        var halfIcon = (IconSize > 0 ? IconSize : 68) / 2;
        _dropLandFrom = new System.Windows.Point(dropRoot.X - halfIcon, dropRoot.Y - halfIcon);
        _skipReflowEntry = entry;
        // v2.2.0：不再"松手定格"。拖动中网格是冻结的，所以落库这一刻必须把整页的让位/补位
        // **一次补齐**（AnimateReflowFrom 240ms 弹簧，同一批启动）—— 这才是方案规则 6 说的
        // "松手后一次完成"，而不是让图标瞬移到位。
        try
        {
            DropIntoGrid(e, entry, tile, mergeTarget, peekTarget, crossedPage);
        }
        finally
        {
            AnimateDropLand(entry);
            _skipReflowEntry = null;
            _dropLandFrom = null;
        }
    }

    /// <summary>一层网格落库（从 HandleDrop 里拆出来，便于"松手快落"统一收尾）</summary>
    private void DropIntoGrid(System.Windows.Input.MouseButtonEventArgs e, AppEntry entry, FrameworkElement? tile,
        AppEntry? mergeTarget, AppEntry? peekTarget, bool crossedPage)
    {
        var dropPt = e.GetPosition(PageHost);

        // 多选整组：按相对顺序连续插入，禁用合并 / 入夹
        if (_dragSelection is { Count: > 1 } group)
        {
            DropSelectionIntoGrid(dropPt, group, crossedPage);
            return;
        }

        // I-5 状态机 ①：合并预览已演出 → 松手即建文件夹（v3.0.3 入夹来源=merge-preview）
        if (mergeTarget is not null && !ReferenceEquals(mergeTarget, entry)
            && _slots.IndexOf(mergeTarget) >= 0)
        {
            LogLaunch($"[拖拽] 入夹 merge-preview → 与 '{mergeTarget.Name}' 建新文件夹");
            MergeIntoNewFolder(entry, mergeTarget);
            return;
        }

        // BUG-075：松手点落在网格块外（最后一页放不下）且本页已满 → 不把后续图标整体
        // 后移挤乱之前的排布，直接新开一页接住这个图标
        if (entry.Kind != "folder"
            && IsBeyondGridBlock(dropPt)
            && _currentPage == _pageCount - 1
            && PageOccupiedCount(_currentPage) >= Math.Max(1, _cols * _rows))
        {
            AppendEntryToNewPage(entry, crossedPage);
            return;
        }

        // v2.1.7 落点语义（BUG-121）：一律"插入顺延"，唯一的分歧器是驻留时间（合并/微开）。
        //   命中图块 → 插到"指针所落格位"，目标及其后顺延一格（不再和对方互换格位）
        //   未命中（格间隙/空白格）→ 同上，放到最近格位
        // 组合动作（合并成文件夹 / 放进文件夹）必须"看到预览或掀开"才生效，见上面的状态机。
        var (dropTarget, dropZone, dropTile) = ResolveDropTargetEx(dropPt, entry, tile);

        // v2.9.2 硬约束：应用 → 文件夹 = 并入，绝不 PlaceEntryBeside。
        // 日志里反复出现「插到 '未命名文件夹' 的左侧」就是 Outside/Left 分区把放入打成换位。
        if (entry.Kind != "folder")
        {
            var folderHit = ResolveFolderDropTarget(dropPt, entry, tile, dropTarget, peekTarget);
            if (folderHit is not null)
            {
                LogLaunch($"[拖拽] '{entry.Name}' 命中文件夹 '{folderHit.Name}'（zone={dropZone}）→ 并入");
                AddToFolder(folderHit, entry);
                return;
            }
        }

        if (dropTarget is not null && !ReferenceEquals(dropTarget, entry))
        {
            if (dropZone == DropZone.Center || dropZone == DropZone.Outside)
            {
                // Outside 也按插入格位处理，避免再退化成「插到左侧」
                CommitInsertAtSlot(entry, dropPt, crossedPage);
                return;
            }
            PlaceEntryBesideAnimated(entry, dropTarget, after: dropZone == DropZone.Right);
            return;
        }

        // 空白处：放到最近的格位（后续条目顺延）
        CommitInsertAtSlot(entry, dropPt, crossedPage);
    }

    /// <summary>
    /// 松手时解析「要并入的文件夹」—— v3.0.3（R5/R7）只认四条用户已看见反馈的路径：
    /// 合并预览（mergeTarget，在调用方处理）/ 已掀开且落点仍在该夹 / 图块本体外扩带直接命中 / 展开卡片。
    /// P0 修复：删除旧的"左右邻格文件夹无条件收"容错 —— 落点在普通图标格时绝不改成入夹。
    /// </summary>
    private AppEntry? ResolveFolderDropTarget(
        System.Windows.Point dropPt,
        AppEntry dragged,
        FrameworkElement? excludeTile,
        AppEntry? dropTarget,
        AppEntry? peekTarget)
    {
        // 路径③：指针/落点直接命中文件夹图块本体或其外扩带（≤12px）
        if (dropTarget is { Kind: "folder" } && _slots.IndexOf(dropTarget) >= 0
            && !ReferenceEquals(dropTarget, dragged)
            && IsDropOnFolderTileBounds(dropPt, dropTarget))
        {
            LogLaunch($"[拖拽] 入夹 tile-hit → '{dropTarget.Name}'");
            return dropTarget;
        }
        // 路径②：文件夹已掀开，且落点仍在该文件夹所在格（不再扫邻格）
        if (peekTarget is { Kind: "folder" } && _slots.IndexOf(peekTarget) >= 0
            && IsDropStillOnPeekFolder(dropPt, dragged, excludeTile, peekTarget))
        {
            LogLaunch($"[拖拽] 入夹 peek → '{peekTarget.Name}'");
            return peekTarget;
        }
        // 落点在普通图标格 / 空白处：不因邻格有文件夹而入夹，交回插入顺延/换位语义（R7）
        return null;
    }

    /// <summary>松手时指针是否仍对着已微开的文件夹图块本体/外扩带或其所在格（v3.0.3：删除 ±1 邻格扫描）。</summary>
    private bool IsDropStillOnPeekFolder(
        System.Windows.Point dropPt, AppEntry dragged, FrameworkElement? excludeTile, AppEntry peekFolder)
    {
        var (dropTarget, _, _) = ResolveDropTargetEx(dropPt, dragged, excludeTile);
        if (ReferenceEquals(dropTarget, peekFolder)) return true;
        if (IsDropOnFolderTileBounds(dropPt, peekFolder)) return true;
        var slot = SlotIndexAt(dropPt);
        if (slot >= 0 && slot < _slots.Count && ReferenceEquals(_slots[slot], peekFolder)) return true;
        return false;
    }

    /// <summary>多选整组落到一层网格：抽出后按原相对顺序在落点连续插入。</summary>
    private void DropSelectionIntoGrid(System.Windows.Point dropPt, List<AppEntry> ordered, bool crossedPage)
    {
        var dest = SlotIndexAt(dropPt);
        if (dest < 0) dest = Math.Max(0, _slots.Count);

        var pageSize = Math.Max(1, _cols * _rows);
        var reflowFrom = SnapshotPageOrder();
        var before = DeckSignature();
        _slots = MultiSelectLayout.MoveBlock(
            _slots,
            ordered,
            dest,
            pageSize,
            CreateHole,
            static e => e.Kind == "hole");

        while (_slots.Count > 0 && _slots[^1].Kind == "hole")
            _slots.RemoveAt(_slots.Count - 1);

        SaveFoldersFromGrid();
        ClearSelection();
        _dragSelection = null;
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom);
        LogLaunch($"[多选] 整组 {ordered.Count} 项插入格位 {dest}"
            + $"{(crossedPage ? "（拖拽中翻页）" : "")}：{before} → {DeckSignature()}");
    }

    /// <summary>指针是否落在图块右半（中心带内再分左右：决定"插到目标前还是后"）</summary>
    private bool IsRightHalfOf(FrameworkElement? tile, System.Windows.Point ptPageHost)
    {
        if (tile is null || tile.ActualWidth <= 0) return false;
        var origin = tile.TranslatePoint(new System.Windows.Point(0, 0), PageHost);
        return ptPageHost.X - origin.X > tile.ActualWidth / 2;
    }

    /// <summary>
    /// 中心带落库（v2.1.7 / BUG-121）：被拖条目**插到目标的格位**，目标及其后整体顺延一格。
    ///
    /// 旧实现是"两个条目直接互换格位"（_slots[from]=target; _slots[to]=entry）。相邻时看起来
    /// 像随手换了一下，隔着几格时中间条目一个没动 —— 与拖动中的让位预览（顺延）演的不是一回事，
    /// 松手瞬间画面会翻一次，用户描述为"等松手时出现闪现的变化"。
    /// 现在统一走插入（与 UpdateReflow 的 order 推演同源）：
    ///   rightHalf=true  → 插到目标之后（目标不动，其后顺延）
    ///   rightHalf=false → 插到目标之前（目标让到后一位，其后顺延）
    /// 条目不在格位（从文件夹拖出 / 搜索态）时退回 PlaceEntryBeside 的同语义实现。
    /// </summary>
    private bool PlaceEntryOnto(AppEntry entry, AppEntry target, bool rightHalf)
    {
        var reflowFrom = SnapshotPageOrder();
        var from = _slots.IndexOf(entry);
        var to = _slots.IndexOf(target);
        if (from < 0 || to < 0)
        {
            if (!PlaceEntryBeside(entry, target, after: rightHalf)) return false;
            RefreshAfterStructureChange();
            AnimateReflowFrom(reflowFrom);
            return true;
        }
        if (ReferenceEquals(entry, target)) return false;

        var destAbs = rightHalf ? to + 1 : to;
        if (!PlaceEntryAt(entry, destAbs, fromSlots: true))
        {
            RefreshAfterStructureChange();
            return false;
        }
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom);
        LogLaunch($"[拖拽] '{entry.Name}' {(rightHalf ? "插到" : "占住")} '{target.Name}' "
            + $"{(rightHalf ? "之后" : "的格位")}：{from}→{_slots.IndexOf(entry)}（'{target.Name}' 现在 "
            + $"{_slots.IndexOf(target)}，其后顺延）→ {DeckSignature()}");
        return true;
    }

    /// <summary>左右窄带插入 + 补位动效（插到目标前/后，其余条目顺移一格）</summary>
    private void PlaceEntryBesideAnimated(AppEntry entry, AppEntry target, bool after)
    {
        // 应用绝不「插到文件夹旁边」——那是拖入失败的主诉
        if (entry.Kind != "folder" && target.Kind == "folder")
        {
            LogLaunch($"[拖拽] 拦截 PlaceEntryBeside → 改并入 '{target.Name}'");
            AddToFolder(target, entry);
            return;
        }
        var reflowFrom = SnapshotPageOrder();
        if (!PlaceEntryBeside(entry, target, after)) return;
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom);
    }

    /// <summary>
    /// I-5 规格 A 的落库实现：把条目插到"拖拽中心点所落的槽位"，其余条目依次顺延。
    ///
    /// <paramref name="previewDest"/> = 拖动中实时让位演过的落点（-1 = 没演过）。
    /// 演过且与落点一致 → 不再播 FLIP：重建后的图块本来就在预览位置，再播就是"第二层"。
    /// </summary>
    private bool CommitInsertAtSlot(AppEntry entry, System.Windows.Point dropPt, bool crossedPage)
    {
        var dest = SlotIndexAt(dropPt);
        if (dest < 0) return false;
        var reflowFrom = SnapshotPageOrder();
        if (!PlaceEntryAt(entry, dest, fromSlots: true)) return false;
        RefreshAfterStructureChange();
        // v2.2.0：拖动中网格冻结 → 每次落库都要补这一次让位动画（一批启动，见 AnimateReflowFrom）
        AnimateReflowFrom(reflowFrom);
        LogLaunch($"[拖拽] '{entry.Name}' 插入第 {_currentPage + 1} 页格位 {dest}"
            + $"（其余顺延，松手后一次补位）{(crossedPage ? "（拖拽中翻页）" : "")} → {DeckSignature()}");
        return true;
    }

    /// <summary>图块当前让位位移的绝对值（受动画驱动，读的是实时值）</summary>
    private static double ShiftMagnitudeOf(FrameworkElement tile)
    {
        if (!TileVisuals.TryGetValue(tile, out var v)) return 0;
        return Math.Abs(v.Shift.X) + Math.Abs(v.Shift.Y);
    }

    /// <summary>
    /// 解析松手命中的条目。图块比它的格子小（四周有 7px 左右空隙），落在空隙里纯命中测试
    /// 会判成"空白 → 重排"，用户看到的就是"拖到文件夹上却放不进去"。
    /// 因此命中不到图块时按格位再判一次：该格是文件夹就并入（只对文件夹做这层容错，
    /// 避免在图标之间的小缝里误触发"合并为新文件夹"）。
    /// </summary>
    private AppEntry? ResolveDropTarget(System.Windows.Point dropPt, AppEntry dragged, FrameworkElement? excludeTile)
        => ResolveDropTargetEx(dropPt, dragged, excludeTile).Entry;

    /// <summary>同 ResolveDropTarget，另外给出落点在目标图块上的水平分区（左/中/右）与命中的图块。
    /// 图块要回传给落库分支：中心带按"指针在图块左半/右半"决定插到目标前还是后。</summary>
    private (AppEntry? Entry, DropZone Zone, FrameworkElement? Tile) ResolveDropTargetEx(
        System.Windows.Point dropPt, AppEntry dragged, FrameworkElement? excludeTile)
    {
        // v2.1.8（BUG-123）：落点也按**槽位**解析，不再走可视树命中 ——
        // 松手那一刻图块可能正带着让位位移或快落位移，"看起来在哪"和"数据在哪"不是一回事，
        // 命中测试会取到被推开的邻格图块，于是"拖到文件夹上松手"变成"插到别人旁边"。
        var slotFirst = SlotIndexAt(dropPt);
        var tileFirst = TileAtSlot(slotFirst);
        var t = tileFirst is null ? null : EntryOf(tileFirst.DataContext);
        if (ReferenceEquals(t, dragged) || t?.Kind == "hole" || ReferenceEquals(tileFirst, excludeTile))
            t = null;
        if (t is not null && tileFirst is not null)
        {
            // 文件夹：分区强制 Center，避免 Outside/Left 落入 PlaceEntryBeside
            if (t.Kind == "folder") return (t, DropZone.Center, tileFirst);
            var zone0 = ZoneOf(tileFirst, dropPt);
            if (zone0 != DropZone.Outside) return (t, zone0, tileFirst);
        }

        var target = HitTestTile(dropPt, exclude: excludeTile);
        t = EntryOf(target?.DataContext);
        if (ReferenceEquals(t, dragged) || t?.Kind == "hole") t = null;
        if (t is not null)
        {
            if (t.Kind == "folder") return (t, DropZone.Center, target);
            var zone = target is null ? DropZone.Center : ZoneOf(target, dropPt);
            return (t, zone, target);
        }

        if (dragged.Kind == "folder" || _searchMode) return (null, DropZone.Center, null);
        var slotAt = SlotIndexAt(dropPt);
        if (slotAt < 0 || slotAt >= _slots.Count) return (null, DropZone.Center, null);
        var atSlot = _slots[slotAt];
        if (atSlot.Kind != "folder") return (null, DropZone.Center, null);
        // v3.0.3（R6）：BUG-123 的"整格算命中"收窄为"图块外接框外扩 ≤12px 内才算"。
        // 超出外扩带的格间隙按空白处理（走 CommitInsertAtSlot），不再吞并隔了一格的文件夹。
        if (!IsDropOnFolderTileBounds(dropPt, atSlot)) return (null, DropZone.Center, null);
        LogLaunch($"[拖拽] '{dragged.Name}' 落在格位 {slotAt} 文件夹 '{atSlot.Name}' 图块外扩带（tile-band）");
        return (atSlot, DropZone.Center, null);
    }

    /// <summary>把条目插到目标条目的左/右邻位（不是替换它、也不是合并）。</summary>
    private bool PlaceEntryBeside(AppEntry entry, AppEntry target, bool after)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var from = _slots.IndexOf(entry);
        var tAbs0 = _slots.IndexOf(target);
        if (tAbs0 < 0) return false;

        if (from >= 0 && from / pageSize == tAbs0 / pageSize)
        {
            // 同页：先摘掉自己，再按目标在"摘掉之后"的位置插到它左/右邻位，
            // 这样不管原本在目标哪一侧，结果都是紧邻目标
            _slots.RemoveAt(from);
            var ti = _slots.IndexOf(target);
            if (ti < 0) return false;
            var pageEnd = Math.Min(_slots.Count, (ti / pageSize + 1) * pageSize);
            var ins = Math.Clamp(after ? ti + 1 : ti, ti / pageSize * pageSize, pageEnd);
            _slots.Insert(ins, entry);
            // v2.1.7：与拖动预览（按条目序列推演、不含空位）对齐 —— 本页压紧，否则页内
            // 残留空位会让落库结果比预览多偏一格
            PackPage(ins);
            SaveFoldersFromGrid();
            LogLaunch($"[拖拽] '{entry.Name}' 插到 '{target.Name}' 的{(after ? "右" : "左")}侧（同页）→ {DeckSignature()}");
            return true;
        }

        // 跨页：先按原页前移补齐，再在目标页按插入语义落位（会消耗目标页空位）
        if (from >= 0) RemoveSlotKeepPageQuiet(entry);
        var tAbs = _slots.IndexOf(target);
        if (tAbs < 0) return false;
        var ok = PlaceEntryAt(entry, after ? tAbs + 1 : tAbs, fromSlots: false);
        if (ok) LogLaunch($"[拖拽] '{entry.Name}' 插到 '{target.Name}' 的{(after ? "右" : "左")}侧（跨页）");
        return ok;
    }

    /// <summary>松手点在页面上的格子序号（整块网格居中，块内左上起排）</summary>
    /// <summary>
    /// 落点所在槽位。**必须与拖动预览（UpdateReflow → NearestSlotIndex）同一个函数** ——
    /// 两套算法（Floor 取格 vs 中线取最近）在图块间隙、行首会给出不同结论，
    /// 于是"预览演的是 A 格、落库写的是 B 格"，松手瞬间画面再翻一次，用户看到的就是多一层动画。
    /// I-5：越过相邻槽位中线才换目标，防边界抖动。
    /// </summary>
    private int SlotIndexAt(System.Windows.Point ptPageHost) => NearestSlotIndex(ptPageHost);

    /// <summary>BUG-074：拖拽中在最后一页再往右 → 新建一页（补一整页空位）供放置</summary>
    private bool CreateDragPage()
    {
        if (_cols <= 0 || _rows <= 0) return false;
        var pageSizeN = Math.Max(1, _cols * _rows);
        _slots.AddRange(Enumerable.Range(0, pageSizeN).Select(_ => CreateHole()));
        _pageCount++;
        UpdateDots();
        LogLaunch($"[拖拽] 新建第 {_pageCount} 页（拖拽中）");
        return true;
    }

    /// <summary>松手点是否落在网格块外（左右边距/上下留白/页码点区域）</summary>
    private bool IsBeyondGridBlock(System.Windows.Point ptPageHost)
    {
        var blockW = double.IsNaN(GridBlockW) || GridBlockW <= 0 ? _cols * CellW : GridBlockW;
        var blockH = double.IsNaN(GridBlockH) || GridBlockH <= 0 ? _rows * CellH : GridBlockH;
        var origin = GridOriginInPageHost();
        return ptPageHost.X < origin.X || ptPageHost.X > origin.X + blockW
            || ptPageHost.Y < origin.Y || ptPageHost.Y > origin.Y + blockH;
    }

    /// <summary>指定页已放置的条目数（不含空位）</summary>
    private int PageOccupiedCount(int page)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        return PageSlice(page).Count(x => x.Kind != "hole");
    }

    /// <summary>BUG-075：把条目追加为一页新页（源页前移补齐），并翻到新页让用户看到落位</summary>
    private void AppendEntryToNewPage(AppEntry entry, bool crossedPage)
    {
        RemoveSlotKeepPageQuiet(entry);
        _slots.Add(entry);
        SaveFoldersFromGrid();
        RefreshAfterStructureChange();
        LogLaunch($"[拖拽] '{entry.Name}' 超出第 {_pageCount} 页容量 → 新建第 {_pageCount + 1} 页接住"
            + (crossedPage ? "（拖拽中翻页）" : "") + $" → {DeckSignature()}");
        if (_pageCount > 1) GoToPage(_pageCount - 1, animate: true);
    }

    /// <summary>BUG-074：拖拽中右边缘新建的页，若最终没放上图标（拖拽中断/放到别的页），收掉</summary>
    private void TrimTrailingEmptyPages()
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var changed = false;
        // 只回收当前页之后的空页；用户正停留的页不回收（可能正要往上放）
        while (_pageCount - 1 > _currentPage)
        {
            var start = (_pageCount - 1) * pageSize;
            if (_slots.Count <= start || _slots.Skip(start).All(s => s.Kind == "hole"))
            {
                if (_slots.Count > start) _slots.RemoveRange(start, _slots.Count - start);
                _pageCount--;
                changed = true;
            }
            else break;
        }
        if (changed)
        {
            if (_currentPage >= _pageCount) _currentPage = _pageCount - 1;
            UpdateDots();
            LogLaunch($"[拖拽] 空页回收 → 共 {_pageCount} 页");
        }
    }

    /// <summary>
    /// 把条目放到目标格位：
    /// 同页 → 直接挪位（页内条目数不变，其他页完全不动）；
    /// 跨页 → 源页内前移补齐，目标页按位置插入，优先消耗该页空位（页大小不变），页满才整体后移一格。
    /// </summary>
    private bool PlaceEntryAt(AppEntry entry, int destAbs, bool fromSlots)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        destAbs = Math.Max(0, destAbs);

        if (fromSlots)
        {
            var from = _slots.IndexOf(entry);
            if (from < 0) return false;
            if (from == destAbs) return false;
            if (from / pageSize == destAbs / pageSize)
            {
                // BUG-121（v2.1.7）：落库语义 = **插入顺延**，与拖拽预览（UpdateReflow）严格同源。
                //
                // 旧实现直接 `Insert(destAbs, entry)`：destAbs 是"移除前"的格位索引，而移除后
                // 目标及其后的条目已经整体前移一格 —— 于是插到 destAbs 等于插到目标的**后面**，
                // 相邻格看起来就是原封不动的"互换"：A 到 B 的格位、B 却退到 A 的旧格位，
                // 中间条目一个没动。用户看到的是"松手时突然换了一下"，与拖动预览（顺延）不符。
                //
                // 现在先按"落点格位之前的最后一个条目"定锚点，再把 A 插到锚点之后：
                // 落点格里的条目被推到后一位，其后条目依次顺延 —— 正是预览演的那一套。
                var samePageStart = from / pageSize * pageSize;
                var samePageEnd0 = Math.Min(_slots.Count, samePageStart + pageSize);
                AppEntry? anchor = null;
                for (var i = Math.Min(destAbs, samePageEnd0) - 1; i >= samePageStart; i--)
                {
                    var s = _slots[i];
                    if (s.Kind == "hole" || ReferenceEquals(s, entry)) continue;
                    anchor = s;
                    break;
                }
                _slots.RemoveAt(from);
                // BUG-102：插入位置必须留在这**一页**内（原来 Clamp 到 (0, _slots.Count)，
                // 落点在页末时 destAbs 等于下一页起点 → 条目插进下一页，后面所有页整体后移一格）。
                var pageEndAfter = Math.Max(samePageStart, Math.Min(_slots.Count, samePageStart + pageSize));
                var to = samePageStart;
                if (anchor is not null)
                {
                    var ai = _slots.IndexOf(anchor);
                    if (ai >= 0) to = ai + 1;
                }
                to = Math.Clamp(to, samePageStart, pageEndAfter);
                _slots.Insert(to, entry);
                PackPage(to);
                SaveFoldersFromGrid();
                LogLaunch($"[拖拽] '{entry.Name}' 同页重排 {from}→{_slots.IndexOf(entry)}（本页压紧）");
                return true;
            }
            if (!RemoveSlotKeepPageQuiet(entry)) return false;
            LogLaunch($"[拖拽] '{entry.Name}' 离开第 {from / pageSize + 1} 页（源页前移补齐）");
        }
        else
        {
            // 从文件夹拖出的条目不在格位里；异常数据下若已在，先摘掉
            if (_slots.IndexOf(entry) >= 0) RemoveSlotKeepPageQuiet(entry);
        }

        var pageStart = destAbs / pageSize * pageSize;
        // BUG-075：RemoveSlotKeepPageQuiet 会清掉后续页的尾部空位（含拖拽中新建的页），
        // _slots.Count 可能已经小于目标页起点 —— 原 Clamp(pageStart, pageEnd) 在
        // min>max 时抛 ArgumentException，落库中断，用户看到的就是"之前的拖拽全部回退"。
        // 这里按需补空位到目标页起点，保证区间合法。
        while (_slots.Count < pageStart) _slots.Add(CreateHole());
        var pageEnd = Math.Min(_slots.Count, pageStart + pageSize);
        destAbs = Math.Clamp(destAbs, pageStart, Math.Max(pageStart, pageEnd));

        // BUG-088：插入后一律压紧落点页 —— 页面永远是"从左上角起连续排列"。
        // 原来落点是空位就"直接占住"（v1.9.5 自由摆放），会把落点前面的空位全留着：
        // 跨页拖到下一页的中下部时，图标停在行末、左边空一排，看起来像"没排序"。
        // 空位是否计算在落点之前已无意义：压紧后它落在本页第几个条目之后就是哪儿。
        _slots.Insert(destAbs, entry);
        PackPage(destAbs);
        SaveFoldersFromGrid();
        LogLaunch($"[拖拽] '{entry.Name}' 放到第 {pageStart / pageSize + 1} 页格位 {destAbs}"
            + $" → 实际 {_slots.IndexOf(entry)}（本页压紧）");
        return true;
    }

    /// <summary>把 <paramref name="absInPage"/> 所在页压紧：本页条目按顺序对齐到页首，页内不留空洞。
    /// 页面边界严格保留，绝不跨页搬运（BUG-087/088）。</summary>
    private void PackPage(int absInPage) => SqueezeHoles(absInPage);

    /// <summary>文件夹成员松手：卡片内拖到另一成员上 = 文件夹内排序；卡片外 = 移出到落点格位</summary>
    private void HandleFolderMemberDrop(System.Windows.Input.MouseButtonEventArgs e, AppEntry entry)
    {
        _dropLandFrom = null; // 先清残留：卡片内重排路径不设快落起点，不能带着上一次的值返回
        // v2.9.2：若展开态在拖拽途中被关掉，仍按"含该成员的文件夹"落库，避免静默 return 把拖出吞掉
        var folder = _openFolder;
        if (folder?.Members is null || !folder.Members.Contains(entry))
        {
            folder = _slots.FirstOrDefault(x =>
                x.Kind == "folder" && x.Members is { Count: > 0 } && x.Members.Contains(entry));
        }
        if (folder?.Members is null)
        {
            LogLaunch($"[文件夹] 拖出失败：找不到 '{entry.Name}' 所属文件夹");
            ShowToast(Loc.T("Main.Toast.DragOutFail"), 2000);
            return;
        }

        if (FolderOverlay.Visibility == Visibility.Visible && FolderCard.ActualWidth > 0)
        {
            var inCard = e.GetPosition(FolderCard);
            // 卡片几乎铺满屏宽时，左右几乎没有"外面"：边缘带与 UpdateFolderDragOpacity 同源当拖出
            if (IsInFolderCardCore(inCard))
            {
                // BUG-080：与让位预览同源（几何取格），松手落点 = 预览停下的位置
                var memberAt = MemberIndexAt(e.GetPosition(FolderMembers));
                if (memberAt >= 0) ReorderMemberTo(folder, entry, memberAt);
                else ShowToast(Loc.T("Main.Toast.DragOutHint"), 1800);
                return; // 卡片核心区其它位置：吸附回，不变
            }
        }

        var dest = SlotIndexAt(e.GetPosition(PageHost));
        // v3.0.4（规则 R10 / V2-3）：与一层网格落库对称，记下松手瞬间幽灵左上角，
        // 落库后给被拖成员一段 130ms 快落（其余成员由 AnimateReflowFrom 补位，两者不打架）。
        // 旧版 wasFromFolder 分支在 HandleDrop 里提前 return，没走这段，拖出的成员是瞬移出现的。
        var dropRoot = e.GetPosition(Root);
        var halfIcon = (IconSize > 0 ? IconSize : 68) / 2;
        _dropLandFrom = new System.Windows.Point(dropRoot.X - halfIcon, dropRoot.Y - halfIcon);
        DropMemberOutOfFolder(folder, entry, dest);
    }

    /// <summary>
    /// 把文件夹成员放到网格第 <paramref name="dest"/> 格（拖出文件夹的落库动作，自检也走这里）。
    /// 语义：按落点插入 → 后面图标顺移一格 → 挤掉残留空位，网格永远连续（BUG-086）。
    /// </summary>
    private void DropMemberOutOfFolder(AppEntry folder, AppEntry entry, int dest)
    {
        if (folder.Members is null) return;
        if (!folder.Members.Remove(entry)) return;
        // v3.0.4（规则 R10）：与 AddToFolder / DropIntoGrid 对称 —— 结构变化前拍快照，
        // 落库重建后让其余图标弹簧滑入补位。旧版这里漏了，从文件夹拖出时其他图标瞬移。
        var reflowFrom = SnapshotPageOrder();
        folder.RefreshFolderVisual();
        SearchIndex.Invalidate(folder);
        FolderMembers.Items.Refresh();
        LogLaunch($"[文件夹] '{entry.Name}' 拖出 '{folder.Name}' → 第 {_currentPage + 1} 页格位 {dest}");

        if (folder.Members.Count <= 1)
        {
            // 只剩一个成员：自动解散（成员归还网格）
            DissolveFolder(folder, closeOverlay: false);
        }
        // BUG-064：拖出的条目不在格位里，走插入语义（fromSlots:true 会因 IndexOf<0
        // 静默失败 → 图标直接消失）。先入 _slots，再加回顶层 _all。
        // BUG-086/088：拖出后要"自动排好" —— PlaceEntryAt 内部按落点插入并把落点页压紧，
        // 页面永远从左上角起连续排列，不靠这里再补一次压缩。
        PlaceEntryAt(entry, dest, fromSlots: false);
        // BUG-064：成员必须同时回顶层 _all——否则后续差量扫描 SyncSlots 会把
        // 这个不在 _all 里的格位当成失效条目清成空位（图标二次消失）。
        if (!_all.Contains(entry)) _all.Add(entry);
        ResyncAllOrder(); // _all 顺序跟随真实格位，扫描/新条目补齐都以网格为准
        SaveFoldersFromGrid();
        LogLaunch($"[文件夹] '{entry.Name}' 已放回网格：第 {_currentPage + 1} 页格位 {_slots.IndexOf(entry)}"
            + $"（顶层 {KeyOf(entry)}，解散={folder.Members.Count <= 1}，落点 {dest}，本页已压紧）");
        RefreshAfterStructureChange();
        CloseFolder();
        // v3.0.4（规则 R10）：CloseFolder 已启动卡片淡出（遮罩是 Transparent，不挡网格），
        // 此刻补位动效与卡片收起并行播，观感与"拖进文件夹"对称。
        // 被拖成员用 _skipReflowEntry 排除：它只走下面 AnimateDropLand 那一段快落，避免两段打架。
        // 解散分支（成员归还网格）同样在 reflowFrom 快照里，AnimateReflowFrom 会把它们一起滑入。
        _skipReflowEntry = entry;
        try
        {
            AnimateReflowFrom(reflowFrom);
            AnimateDropLand(entry);
        }
        finally
        {
            _skipReflowEntry = null;
            _dropLandFrom = null;
        }
    }

    /// <summary>文件夹内成员重排（顺序写入 folders.json，扫描重建后仍保持）。
    /// <paramref name="insertAt"/> 是"摘掉自己之后"的插入下标（0..Count）。</summary>
    private void ReorderMemberTo(AppEntry folder, AppEntry member, int insertAt)
    {
        if (folder.Members is null) return;
        var from = folder.Members.IndexOf(member);
        if (from < 0) return;
        insertAt = Math.Clamp(insertAt > from ? insertAt - 1 : insertAt, 0, folder.Members.Count - 1);
        if (insertAt == from) return;
        folder.Members.RemoveAt(from);
        folder.Members.Insert(insertAt, member);
        folder.RefreshFolderVisual();
        SearchIndex.Invalidate(folder);
        FolderMembers.Items.Refresh();
        // 落定后清掉让位预览的位移：容器复用会把旧 Shift 带到新格位上
        _memberReflowActive = false;
        _memberReflowTo = -1;
        foreach (var t in FolderMemberTiles()) ResetTileVisual(t);
        SaveFoldersFromGrid();
        LogLaunch($"[文件夹] '{member.Name}' 在 '{folder.Name}' 内重排 {from}→{insertAt}");
    }

    /// <summary>
    /// 把指定页内的空位挤掉：空位之后的条目在该页内前移补齐，页面边界绝不跨页 ——
    /// BUG-087：原来的全局压缩会把第 3 页的图标拉进第 2 页的空位（用户看到的就是
    /// "第 2 页拖出一个 icon，第 3 页的图标自动被带过来了"）。只压 <paramref name="pageStartAbs"/>
    /// 所在的这一页，其他页原样不动。
    /// </summary>
    private int SqueezeHoles(int pageStartAbs)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var pageStart = Math.Max(0, pageStartAbs) / pageSize * pageSize;
        var pageEnd = Math.Min(_slots.Count, pageStart + pageSize);
        var write = pageStart;
        var removed = 0;
        for (var i = pageStart; i < pageEnd; i++)
        {
            if (_slots[i].Kind == "hole") { removed++; continue; }
            if (write != i) _slots[write] = _slots[i];
            write++;
        }
        // 页尾多出来的槽位还原成空位（中间页允许"未排满"，只有最后一页的尾空位会被裁掉）
        for (var i = write; i < pageEnd; i++) _slots[i] = CreateHole();
        while (_slots.Count > 0 && _slots[^1].Kind == "hole") _slots.RemoveAt(_slots.Count - 1);
        if (removed > 0)
            LogLaunch($"[格位] 第 {pageStart / pageSize + 1} 页压缩：挤掉 {removed} 个空位（仅本页，不跨页）");
        return removed;
    }

    /// <summary>让 _all 的顺序跟随真实格位（空位剔除，格位里没有的条目保序追加到末尾）</summary>
    private void ResyncAllOrder()
    {
        var ordered = _slots.Where(x => x.Kind != "hole" && KeyOf(x).Length > 0).ToList();
        var seen = new HashSet<AppEntry>(ordered);
        ordered.AddRange(_all.Where(e => !seen.Contains(e)));
        _all = ordered;
    }


    /// <summary>FR-21：A 拖到 B 上合并为新文件夹；D-02：默认名用"未命名文件夹"，
    /// 不再沿用目标图标名（否则用户意识不到新建了文件夹）；放在 B 的位置；
    /// 格位只做"本页内补齐"——A 所在页后面的图标前移一格，其他页完全不动。</summary>
    private void MergeIntoNewFolder(AppEntry dragged, AppEntry target)
    {
        var idx = _all.IndexOf(target);
        if (idx < 0) return;
        var reflowFrom = SnapshotPageOrder(); // BUG-006：记录补位前的格位，用于滑入动效
        _all.Remove(dragged);
        idx = _all.IndexOf(target); // 移除后重取，防越界
        if (idx < 0) return;
        var folder = new AppEntry
        {
            Kind = "folder",
            Target = "",
            Name = Loc.T("Main.Folder.Untitled"),
            Members = new List<AppEntry> { target, dragged }
        };
        _all.RemoveAt(idx);
        _all.Insert(idx, folder);

        // 格位：文件夹占住目标原来的格子；被拖条目只在自己那页内前移补齐
        var slotAt = _slots.IndexOf(target);
        if (slotAt >= 0) _slots[slotAt] = folder;
        RemoveSlotKeepPageQuiet(dragged);

        SaveFoldersFromGrid();
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom); // BUG-006：其余图标前移补位 → 弹簧滑入，不再瞬间跳位
        LogLaunch($"[文件夹] '{dragged.Name}' + '{target.Name}' → '{folder.Name}'（{folder.MemberCount} 项，仅本页补齐）");
    }

    /// <summary>FR-21：拖到已有文件夹上 → 并入（格位只做本页内补齐）</summary>
    private void AddToFolder(AppEntry folder, AppEntry entry)
    {
        if (folder.Members is null) return;
        var reflowFrom = SnapshotPageOrder(); // BUG-006
        _all.Remove(entry);
        folder.Members.Add(entry);
        folder.RefreshFolderVisual();
        SearchIndex.Invalidate(folder); // 成员变了 → 搜索索引重建
        RemoveSlotKeepPageQuiet(entry); // 条目原格所在页内前移补齐，其他页不动
        SaveFoldersFromGrid();
        if (_openFolder == folder) FolderMembers.Items.Refresh();
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom); // BUG-006：前移补位带滑入动效
        LogLaunch($"[文件夹] '{entry.Name}' 并入 '{folder.Name}'（{folder.MemberCount} 项，仅本页补齐）");
    }

    /// <summary>I-3：插入到文件夹成员的指定位置（二层拖放用；at = 成员数即追加到末尾）</summary>
    private void AddToFolderAt(AppEntry folder, AppEntry entry, int at)
    {
        if (folder.Members is null) return;
        var reflowFrom = SnapshotPageOrder(); // BUG-006
        _all.Remove(entry);
        at = Math.Clamp(at, 0, folder.Members.Count);
        folder.Members.Insert(at, entry);
        folder.RefreshFolderVisual();
        SearchIndex.Invalidate(folder);
        RemoveSlotKeepPageQuiet(entry);
        SaveFoldersFromGrid();
        if (_openFolder == folder) FolderMembers.Items.Refresh();
        RefreshAfterStructureChange();
        AnimateReflowFrom(reflowFrom); // BUG-006：前移补位带滑入动效
        LogLaunch($"[文件夹] '{entry.Name}' 放入 '{folder.Name}' 第 {at + 1} 位（{folder.MemberCount} 项）");
    }

    /// <summary>FR-21：解散文件夹，成员按顺序回到原位置。
    ///
    /// BUG-131（v2.3.2）：这里以前调用 <see cref="CompactSlots"/>（全局压紧 _slots = _all），
    /// 完全无视页边界 —— 把仅剩 1 个成员的文件夹拖空触发自动解散时，第 2/3 页的图标被整体
    /// 拉进第 1 页，页数 3 塌成 2（TAPD 1145429151001000016）。现在改为**页内就地归还**：
    /// 成员接住文件夹原来的格子，其余成员在同页内顺移，最后只压这一页（复用 SqueezeHoles
    /// 的页内语义，其他页一格不动）—— 与 BUG-087/088 的既定口径一致。</summary>
    private void DissolveFolder(AppEntry folder, bool closeOverlay)
    {
        var idx = _all.IndexOf(folder);
        if (idx < 0) return;
        _all.RemoveAt(idx);
        var members = folder.Members?.ToList() ?? new List<AppEntry>();
        for (var i = 0; i < members.Count; i++)
        {
            _all.Insert(idx + i, members[i]);
        }

        var slotAt = _slots.IndexOf(folder);
        if (slotAt >= 0)
        {
            var pageSize = Math.Max(1, _cols * _rows);
            _slots.RemoveAt(slotAt);
            // 成员接住文件夹的格子（多成员时同页内顺移，不跨页搬运其他页内容）
            for (var i = 0; i < members.Count; i++) _slots.Insert(slotAt + i, members[i]);
            if (members.Count == 0) _slots.Insert(slotAt, CreateHole()); // 空文件夹：留空位交给页内压紧
            var before = _slots.Count;
            SqueezeHoles(slotAt);
            var pages = (int)Math.Ceiling(_slots.Count / (double)pageSize);
            LogLaunch($"[文件夹] '{folder.Name}' 解散落格：格位 {slotAt}（第 {slotAt / pageSize + 1} 页），"
                + $"{before} → {_slots.Count} 格 / {pages} 页（仅本页压紧，其他页不动）");
        }
        else
        {
            SyncSlots(); // 格位里找不到（异常数据）：退回"保持原位 + 追加末尾"的对齐逻辑
        }

        SaveFoldersFromGrid();
        RefreshAfterStructureChange();
        LogLaunch($"[文件夹] '{folder.Name}' 已解散（{members.Count} 项归还）");
        if (closeOverlay) CloseFolder();
    }

    /// <summary>FR-20：wiggle 模式点 × —— 应用隐藏（持久化、扫描不复活）；文件夹连同成员一并隐藏。
    /// 删除后整理模式保持不退出；重排延后到本次点击序列结束后执行。</summary>
    private void HideEntry(AppEntry entry)
    {
        if (entry.Kind == "hole") return; // 空位没有可删的内容

        if (_selected.Remove(entry)) entry.IsSelected = false;

        if (entry.Kind == "folder")
        {
            var members = entry.Members ?? new List<AppEntry>();
            var hiddenSet = LayoutStore.LoadHidden();
            var customTouched = false;
            foreach (var m in members)
            {
                if (m.Target.Length == 0) continue;
                // v3.0.0：手动项必须从 custom-apps.json 删，写隐藏表是无效的（重扫又回来 = "删不掉"）
                if (string.Equals(m.Source, ScanSources.CustomLabel, StringComparison.Ordinal))
                {
                    _customApps = CustomApps.Remove(_customApps, m.Target);
                    customTouched = true;
                    continue;
                }
                hiddenSet.Add(m.Target);
            }
            LayoutStore.SaveHidden(hiddenSet);
            if (customTouched) CustomApps.Save(AppPaths.Root, _customApps);
            _all.Remove(entry);
            SaveFoldersFromGrid();
            LogLaunch($"[隐藏] 文件夹 '{entry.Name}'（{members.Count} 项一并隐藏，手动项 {customTouched}）");
        }
        else if (string.Equals(entry.Source, ScanSources.CustomLabel, StringComparison.Ordinal))
        {
            // 手动项：不过隐藏表，直接改 custom-apps.json
            _all.Remove(entry);
            _customApps = CustomApps.Remove(_customApps, entry.Target);
            CustomApps.Save(AppPaths.Root, _customApps);
            LogLaunch($"[移除] 手动项 '{entry.Name}'（{MaskTarget(entry.Target)}）已从 custom-apps.json 删除");
        }
        else
        {
            _all.Remove(entry);
            var hidden = LayoutStore.LoadHidden();
            hidden.Add(entry.Target);
            LayoutStore.SaveHidden(hidden);
            LogLaunch($"[隐藏] '{entry.Name}'（{MaskTarget(entry.Target)}）");
        }

        // 重排必须延后到 MouseUp 之后：立即重建容器会让本次点击的命中目标脱离可视树，
        // 后续事件被误判为"点空白"→ 退出整理模式。延后同时保证 _wiggleMode 连续保留。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            RemoveSlotKeepPage(entry); // 当页前移补齐，其他页格位不动
            RefreshAfterStructureChange();
        });
    }

    /// <summary>
    /// 删除格位：被删条目所在页内，后续图标整体前移一格补齐，页尾空出一格；
    /// 其他页的图标位置完全不动（不跨页补齐）。若是最后一页，页尾空位直接裁掉。
    /// </summary>
    private void RemoveSlotKeepPage(AppEntry entry)
    {
        if (!RemoveSlotKeepPageQuiet(entry))
        {
            SyncSlots(); // 兜底：格位里找不到（如刚全量重扫过）
            return;
        }
        var pageSize = Math.Max(1, _cols * _rows);
        var idx = _slots.IndexOf(entry);
        LogLaunch($"[格位] '{entry.Name}' 移除：第 {(idx < 0 ? 0 : idx / pageSize + 1)} 页内前移补齐，其他页不动");
    }

    /// <summary>格位移除核心：只在条目所在页内前移补齐（页尾留空，末页裁掉），其他页一格不动。返回是否命中。</summary>
    private bool RemoveSlotKeepPageQuiet(AppEntry entry)
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var idx = _slots.IndexOf(entry);
        if (idx < 0) return false;
        var pageEnd = Math.Min(_slots.Count, (idx / pageSize + 1) * pageSize);
        for (var i = idx; i < pageEnd - 1; i++)
        {
            _slots[i] = _slots[i + 1];
        }
        _slots[pageEnd - 1] = CreateHole();
        while (_slots.Count > 0 && _slots[^1].Kind == "hole") _slots.RemoveAt(_slots.Count - 1);
        return true;
    }

    /// <summary>诊断用：每页条目数 / 格位数 / 首个条目名（验证结构变化只影响本页）</summary>
    private string DeckSignature()
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var parts = new List<string>();
        for (var p = 0; p * pageSize < _slots.Count; p++)
        {
            var slice = _slots.Skip(p * pageSize).Take(pageSize).ToList();
            var items = slice.Count(x => x.Kind != "hole");
            var first = slice.FirstOrDefault(x => x.Kind != "hole")?.Name ?? "-";
            parts.Add($"p{p + 1}:{items}/{slice.Count}首={first}");
        }
        return string.Join(" | ", parts);
    }

    private void RefreshAfterStructureChange()
    {
        if (_searchMode) ApplySearchFilter(); // 搜索中结构变化 → 重过滤
        ComputeLayout(force: true);
    }

    // ---------------- FR-50 即时搜索 ----------------

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_searchMode) return;
        SearchPlaceholder.Visibility = SearchInput.Text.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
        SearchHint.Visibility = SearchInput.Text.Length == 0
            ? Visibility.Collapsed : Visibility.Visible;
        // 逐键去抖：连打或输入法组词期间合并成一次过滤，避免每个中间态都重排整页
        _searchDebounce?.Stop();
        _searchDebounce?.Start();
    }

    /// <summary>去抖里的改动立即生效（回车 / Esc 前调用，避免用到上一轮结果）</summary>
    private void FlushSearchDebounce()
    {
        if (_searchDebounce?.IsEnabled != true) return;
        _searchDebounce.Stop();
        ApplySearchFilter();
    }

    private void SearchInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FlushSearchDebounce();
            // FR-50：仅"唯一结果"时回车直接启动；多结果不误启动第一个（BUG-008）
            if (View.Count == 1)
            {
                var only = View[0];
                if (only.Kind == "folder") OpenFolder(only);
                else LaunchItem(only);
            }
            else if (View.Count > 1)
            {
                // 多结果：焦点挂到第一个结果上，等用户用方向键/鼠标挑选
                SetTileFocus(View[0]);
                ShowToast(Loc.F("Main.Toast.Results", View.Count), 2200);
                LogLaunch($"[搜索] 多结果（{View.Count}），回车不启动");
            }
            else
            {
                // 设计稿空态：没有匹配的应用 · Enter 重新扫描
                _ = ScanAsync();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _searchDebounce?.Stop();
            ExitSearch();
            e.Handled = true;
        }
    }

    /// <summary>任意窗口按下可打印字符 → 进入搜索模式（文件夹重命名框聚焦时不触发）</summary>
    private void TryStartSearch(System.Windows.Input.KeyEventArgs e)
    {
        if (_searchMode) return;
        if (FolderTitleBox.Visibility == Visibility.Visible) return;
        if (e.Key == Key.System) return; // Alt 组合（Key.System）
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;

        var key = e.Key;
        var printable = key is >= Key.A and <= Key.Z
            or >= Key.D0 and <= Key.D9
            or >= Key.NumPad0 and <= Key.NumPad9
            or Key.Space or Key.OemPeriod or Key.OemMinus or Key.ImeProcessed;
        if (!printable) return;

        _searchMode = true;
        // v1.1 修正②：搜索框常驻，这里只需聚焦并接入键入
        SearchInput.Focus();
        if (e.Key != Key.ImeProcessed)
        {
            SearchInput.Text += KeyToChar(key);
            SearchInput.CaretIndex = SearchInput.Text.Length;
        }
        SearchPlaceholder.Visibility = SearchInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplySearchFilter();
        LogLaunch($"[搜索] 进入搜索模式（'{SearchInput.Text}'）");
        e.Handled = true;
    }

    private static string KeyToChar(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString().ToLowerInvariant(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
        Key.Space => " ",
        Key.OemPeriod => ".",
        Key.OemMinus => "-",
        _ => ""
    };

    /// <summary>
    /// 搜索过滤（FR-50 / BUG-007）：名称 / 拼音首字母 / 进程文件名，多关键词空格分隔全部命中。
    /// 文件夹成员也参与搜索：文件夹名命中 → 显示文件夹；只有成员命中 → 直接显示该成员（可回车直接启动）。
    /// 逐键路径只做字符串 IndexOf（见 SearchIndex），不再逐条重算拼音与文件名，也不重建整页容器。
    /// </summary>
    private void ApplySearchFilter()
    {
        _searchDebounce?.Stop();
        var sw = Stopwatch.StartNew();
        SetTileFocus(null); // 过滤后切片变化，焦点环失效

        var raw = _searchMode ? SearchInput.Text.Trim() : "";
        var tokens = SearchIndex.Tokenize(raw);
        if (tokens.Length == 0)
        {
            _filtered = new List<AppEntry>(_all);
        }
        else
        {
            var list = new List<AppEntry>(Math.Min(_all.Count, 64));
            foreach (var entry in _all)
            {
                if (entry.Kind == "folder")
                {
                    if (SearchIndex.MatchesOwn(entry, tokens)) { list.Add(entry); continue; }
                    if (entry.Members is not { Count: > 0 }) continue;
                    foreach (var member in entry.Members)
                    {
                        if (SearchIndex.Matches(member, tokens)) list.Add(member);
                    }
                    continue;
                }
                if (SearchIndex.Matches(entry, tokens)) list.Add(entry);
            }
            _filtered = list;
        }

        var filterMs = sw.Elapsed.TotalMilliseconds;
        _currentPage = 0;
        if (_cols <= 0 || _rows <= 0)
        {
            ComputeLayout(force: true);
        }
        else
        {
            UpdatePageCount();   // 只更新页数：行列与格子尺寸不重算，搜索时不再抖动
            ResetPagesInstant(); // 增量同步内容，复用已有容器
        }
        if (tokens.Length > 0) AnimateSearchStagger(); // FR-68：搜索刷新 → 结果交错入场
        SearchEmpty.Visibility = View.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshStatus();
        LogLaunch($"[搜索] '{raw}' → {_filtered.Count} 个结果（过滤 {filterMs:F1}ms）");
    }

    /// <summary>
    /// FR-68 搜索结果交错入场：图块按 18ms 间隔依次淡入 + 上移 6px→0，单块 140ms；
    /// 交错总时长封顶 400ms（EX-64：超出部分同帧入场），大结果集不拖沓；
    /// reduce-motion 退化为整体 80ms 单次淡入（EX-65）。
    /// 只走 BeginAnimation（异步、不占 UI 主逻辑），连续输入每次刷新重播、ResetTileVisual 清残影。
    /// </summary>
    private void AnimateSearchStagger()
    {
        ActivePage.UpdateLayout();
        var tiles = PageTiles(ActivePage).Where(t => t.Slot.Kind != "hole").Select(t => t.Tile).ToList();
        for (var i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            ResetTileVisual(tile); // 复用容器：清掉上一轮的位移/降档残留
            if (_reduceMotion)
            {
                tile.BeginAnimation(OpacityProperty, new DoubleAnimation(tile.Opacity, 1, TimeSpan.FromMilliseconds(80)));
                continue;
            }
            var begin = TimeSpan.FromMilliseconds(Math.Min(i * 18, 400 - 140)); // 封顶：最后一块 400ms 内入场完
            var dur = TimeSpan.FromMilliseconds(140);
            var v = VisualOf(tile);
            v.Shift.Y = 6;
            v.Shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(6, 0, dur) { BeginTime = begin, EasingFunction = EaseOutQuart() });
            tile.Opacity = 0;
            tile.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, dur) { BeginTime = begin, EasingFunction = EaseOutQuart() });
        }
    }

    /// <summary>搜索结果数变化后只更新页数（不重算行列/格子尺寸）</summary>
    private void UpdatePageCount()
    {
        var pageSize = Math.Max(1, _cols * _rows);
        var pages = Math.Max(1, (int)Math.Ceiling(Deck.Count / (double)pageSize));
        if (pages == _pageCount) return;
        _pageCount = pages;
        if (_currentPage >= _pageCount) _currentPage = _pageCount - 1;
        UpdateDots();
    }

    private void ExitSearch()
    {
        if (!_searchMode) return;
        ClearSelection();
        _searchDebounce?.Stop();
        _searchMode = false;
        _filtered = new List<AppEntry>();
        SearchEmpty.Visibility = Visibility.Collapsed;
        SearchHint.Visibility = Visibility.Collapsed;
        SearchInput.Text = "";
        _currentPage = 0;
        ComputeLayout(force: true);
    }

    /// <summary>
    /// 不变量：除最后一页外，每一页都必须"从本页第一格起连续摆放"。
    ///
    /// BUG-102 的现象是"我只动了第 2 页，第 3 页的图标却整体后移了"——
    /// 也就是第 3 页前面凭空出现空位。这类空位没有任何合法来源（跨页操作只允许
    /// 在源页内前移补齐、在落点页按位置插入），一旦出现就是某条落库路径漏了压紧。
    /// 这里统一兜底：发现即压紧并记日志（页号 + 空位数），既修现象也留证据。
    /// </summary>
    private void NormalizePageStarts()
    {
        var pageSize = Math.Max(1, _cols * _rows);
        if (pageSize <= 0 || _slots.Count == 0) return;
        var pages = (_slots.Count + pageSize - 1) / pageSize;
        for (var p = 0; p < pages; p++)
        {
            var start = p * pageSize;
            var end = Math.Min(_slots.Count, start + pageSize);
            var lead = 0;
            for (var i = start; i < end && _slots[i].Kind == "hole"; i++) lead++;
            if (lead == 0) continue;
            LogLaunch($"!! [格位] 第 {p + 1} 页有 {lead} 个前导空位（本应不可能，BUG-102）→ 压紧");
            SqueezeHoles(start);
        }
    }

    private void SaveFoldersFromGrid()
    {
        NormalizePageStarts(); // BUG-102：落库前统一抹平前导空位（幂等）
        var list = _all
            .Where(x => x.Kind == "folder" && x.Members is not null)
            .Select(x => new FolderData
            {
                Name = x.Name,
                Targets = x.Members!.Select(m => m.Target).ToList()
            })
            .ToList();
        LayoutStore.SaveFolders(list);
        SaveLayoutFromGrid();
    }

    /// <summary>条目的稳定键：应用 = Target，文件夹 = "folder:名称"（layout.json 持久化用）</summary>
    private static string KeyOf(AppEntry e)
        => e.Kind == "folder" ? "folder:" + e.Name : e.Target;

    /// <summary>
    /// v2.0.4（BUG-004）：layout.json 里的"空格位"占位键。
    ///
    /// 旧实现只把真实条目写进 layout.json，空位信息在落盘时就丢了。重启后
    /// `_all` 是一张没有洞的扁平表，`CompactSlots()` 一压 → 前几页没排满的位置
    /// 被后面的图标顶上来填掉。用户看到的就是"我什么都没动，重启后图标自己跨页搬家"。
    /// 空位不是垃圾数据：它是"这一页就摆到这里为止"的唯一凭据，必须一起存。
    /// 选这个字面量是因为它不可能和任何 Target（路径 / AUMID / folder:xxx）撞。
    /// </summary>
    private const string HoleKey = "__hole__";

    /// <summary>把当前格位顺序写入 layout.json（BUG-057：拖拽排序重启/重扫不再丢；
    /// v2.0.4 起连空位一起写，重启后页结构照原样还原，不再跨页挪用图标）</summary>
    private void SaveLayoutFromGrid()
    {
        var keys = new List<string>(_slots.Count);
        foreach (var s in _slots)
        {
            if (s.Kind != "hole")
            {
                var k = KeyOf(s);
                if (k.Length > 0) { keys.Add(k); continue; }
            }
            keys.Add(HoleKey); // 空位 / 无键条目都按占位处理，保住这一格的位置
        }
        while (keys.Count > 0 && keys[^1] == HoleKey) keys.RemoveAt(keys.Count - 1);
        LayoutStore.SaveLayout(keys);
    }

    /// <summary>
    /// 全量扫描重建后按 layout.json 还原用户整理的顺序：保存过的条目按保存序排，
    /// 新装应用（不在保存表里）按扫描序追加末尾，已卸载的键自然跳过。
    /// </summary>
    private void ApplySavedOrder(List<AppEntry> list)
    {
        var saved = LayoutStore.LoadLayout();
        if (saved.Count == 0) return;

        var byKey = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
        {
            var k = KeyOf(e);
            if (k.Length > 0) byKey.TryAdd(k, e);
        }

        var result = new List<AppEntry>(list.Count);
        var used = new HashSet<AppEntry>();
        foreach (var k in saved)
        {
            if (!byKey.TryGetValue(k, out var e) || !used.Add(e)) continue;
            result.Add(e);
        }
        var appended = list.Count - used.Count;
        foreach (var e in list)
        {
            if (!used.Contains(e)) result.Add(e);
        }
        list.Clear();
        list.AddRange(result);
        LogLaunch($"[布局] 按保存顺序还原 {used.Count} 项，新增按扫描序追加 {appended} 项");
    }

    /// <summary>
    /// v2.0.4（BUG-004）：重启/重扫后**还原页结构**，而不是重新密集重排。
    ///
    /// ApplySavedOrder 只还原了"条目的先后顺序"，但格位是紧凑的 —— 3 页图标、前 2 页没排满时，
    /// 压紧会把第 3 页的图标顶上来补第 1 页的空位（用户描述的现象）。
    /// 这里按 layout.json 里的 __hole__ 把空位原样摆回去：页内没排满就留着空，后面几页不动。
    ///
    /// 三条兜底：
    ///   · 已卸载条目的键直接跳过（不留洞，避免页首凭空出现空位）；
    ///   · 新装应用只追加末尾（BUG-130：不占用用户留出的空位）；
    ///   · 尾部空位裁掉（最后一页尾巴不该多出一页空白）。
    /// </summary>
    private void RestoreSlotsFromSaved()
    {
        var saved = LayoutStore.LoadLayout();
        if (saved.Count == 0)
        {
            CompactSlots();
            return;
        }

        // v2.2.1（BUG-128）：一个键对应**一队**条目，不再只留第一个。
        // 文件夹的键是 "folder:名称"，同名文件夹（用户拖出好几个"未命名文件夹"太常见）会撞键：
        // 旧实现 TryAdd 只保留第一个，剩下 3 个同名文件夹在还原时全部被跳过 →
        // 每跳一个，后面的条目就整体前移一格（实测 4 个同名文件夹把第 1 页从 8 个挤成 11 个、
        // 第 3 页从 7 个剩 4 个）。现在按队列依次取，同名文件夹各归各位。
        var byKey = new Dictionary<string, Queue<AppEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in _all)
        {
            var k = KeyOf(e);
            if (k.Length == 0) continue;
            if (!byKey.TryGetValue(k, out var q)) byKey[k] = q = new Queue<AppEntry>();
            q.Enqueue(e);
        }

        var used = new HashSet<AppEntry>();
        var next = new List<AppEntry>(Math.Max(saved.Count, _all.Count));
        var holes = 0;
        foreach (var k in saved)
        {
            if (string.Equals(k, HoleKey, StringComparison.Ordinal))
            {
                next.Add(CreateHole());
                holes++;
                continue;
            }
            // 这一格有对应条目：取队首（同名条目按出现顺序分配）
            if (byKey.TryGetValue(k, out var queue) && queue.Count > 0)
            {
                var e = queue.Dequeue();
                used.Add(e);
                next.Add(e);
                continue;
            }
            // 真的没有对应条目 = 应用已卸载：跳过这一格（保持原有的"压缩"语义）
        }

        if (next.Count == 0)
        {
            CompactSlots(); // 保存表整张失效（应用全卸载/键全变）→ 退回密集重排
            LogLaunch("[布局] 保存表无可用条目 → 密集重排");
            return;
        }

        // 新装应用：只追加到末尾（BUG-130）。空位属于用户排版，不接收新增条目。
        var fresh = _all.Where(e => !used.Contains(e)).ToList();
        foreach (var e in fresh) next.Add(e);

        while (next.Count > 0 && next[^1].Kind == "hole") next.RemoveAt(next.Count - 1);
        _slots = next;
        // 冷启动时 _cols/_rows 可能还没算出来（pageSize 会退化成 1，把所有空位都当"页首空位"删掉），
        // 那种情况下跳过压紧，等 ComputeLayout 之后由 SaveFoldersFromGrid 那条幂等路径兜。
        if (_cols > 0 && _rows > 0) NormalizePageStarts(); // 换过列数/行数后页边界会变，页首空位就地压紧（页内，不跨页）

        var pageSize = Math.Max(1, _cols * _rows);
        var pages = (int)Math.Ceiling(_slots.Count / (double)pageSize);
        LogLaunch($"[布局] 还原页结构：{saved.Count} 键（含 {holes} 个空位）→ {_slots.Count} 格 / {pages} 页"
            + $" → {DeckSignature()}");
    }

    // ---------------- FR-20 wiggle 模式 ----------------

    private void EnterWiggle()
    {
        if (_wiggleMode) return;
        // v2.9.2：拖成员过程中不要关文件夹（捕获/视觉树会跟着塌），否则拖出必失败
        if (!_dragging) CloseFolder();
        _wiggleMode = true;
        WiggleBadgeVisibility = Visibility.Visible;
        ApplyWiggle();
        LogLaunch("[wiggle] 进入整理模式");
    }

    private void ExitWiggle()
    {
        if (!_wiggleMode) return;
        ClearSelection();
        _wiggleMode = false;
        WiggleBadgeVisibility = Visibility.Collapsed;
        ClearWiggle();
        LogLaunch("[wiggle] 退出整理模式");
    }

    // ---------------- 整理模式多选 ----------------

    private void ToggleSelection(AppEntry entry)
    {
        if (entry.Kind == "hole") return;
        if (_selected.Contains(entry))
        {
            _selected.Remove(entry);
            entry.IsSelected = false;
        }
        else
        {
            _selected.Add(entry);
            entry.IsSelected = true;
            if (!_multiSelectHintShown && _selected.Count >= 2)
            {
                _multiSelectHintShown = true;
                ShowToast(Loc.T("Main.Toast.MultiSelectHint"), 2200);
            }
        }
        LogLaunch($"[多选] {(entry.IsSelected ? "选中" : "取消")} '{entry.Name}' → {_selected.Count} 项");
    }

    private void SelectCurrentPage()
    {
        var slice = PageSlice(_currentPage).Where(x => x.Kind != "hole").ToList();
        foreach (var e in slice)
        {
            if (_selected.Add(e)) e.IsSelected = true;
        }
        if (slice.Count >= 2 && !_multiSelectHintShown)
        {
            _multiSelectHintShown = true;
            ShowToast(Loc.T("Main.Toast.MultiSelectHint"), 2200);
        }
        LogLaunch($"[多选] Ctrl+A 当前页 → {_selected.Count} 项");
    }

    private void ClearSelection()
    {
        if (_selected.Count == 0) return;
        foreach (var e in _selected) e.IsSelected = false;
        _selected.Clear();
        _dragSelection = null;
    }

    /// <summary>按 _slots 顺序取出当前选中项（排除 hole / 不在格位的）</summary>
    private List<AppEntry> OrderedSelection()
    {
        if (_selected.Count == 0) return new List<AppEntry>();
        return _slots.Where(s => s.Kind != "hole" && _selected.Contains(s)).ToList();
    }

    private void WiggleMenu_Click(object sender, RoutedEventArgs e)
    {
        EnterWiggle(); // FR-20：右键菜单"整理"
    }

    private void RescanBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = ScanAsync(); // 空态"重新扫描"按钮
    }

    private void Badge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (FindItemAncestor(sender as DependencyObject) is { } tile
            && EntryOf(tile.DataContext) is { } entry
            && entry.Kind != "hole"
            && entry.Kind != "folder")   // P-06：文件夹不挂 ×，也不允许从这里连成员一起隐藏
        {
            HideEntry(entry);
        }
    }

    // ---------------- 右键菜单：打开 / 打开文件位置 / 移除 ----------------

    /// <summary>右键作用于哪个条目（菜单在窗口内，DataContext 不继承，点开时记下）</summary>
    private AppEntry? _menuEntry;

    private void Item_RightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var entry = EntryOf(fe.DataContext);
        if (entry is null || entry.Kind == "hole") return;
        ShowTileMenu(entry, e.GetPosition(Root));
        e.Handled = true;
        LogLaunch($"[菜单] 打开 '{entry.Name}' 的右键菜单");
    }

    /// <summary>在窗口内显示图块菜单（不使用 WPF ContextMenu：它是独立 HWND，会被 Topmost 主窗口压在图块下面）</summary>
    private void ShowTileMenu(AppEntry entry, System.Windows.Point ptInRoot)
    {
        HideBlankMenu();
        HideScreenGuide();
        _menuEntry = entry;
        var isFolder = entry.Kind == "folder";
        var isCustom = string.Equals(entry.Source, ScanSources.CustomLabel, StringComparison.Ordinal);
        MenuOpenItem.Content = isFolder ? Loc.T("Main.Menu.OpenFolder") : Loc.T("Main.Menu.Open");

        var canLocate = !isFolder && entry.Kind != "uwp"
            && entry.Target.Length > 0 && (File.Exists(entry.Target) || Directory.Exists(entry.Target));
        MenuLocateItem.Visibility = isFolder ? Visibility.Collapsed : Visibility.Visible;
        MenuLocateItem.IsEnabled = canLocate;
        MenuLocateItem.ToolTip = canLocate ? entry.Target
            : (entry.Kind == "uwp" ? Loc.T("Main.Menu.LocateTipUwp") : Loc.T("Main.Menu.LocateTipMissing"));
        // v3.0.0（需求② S-D）：「重新定位」只对手动添加的条目出现（扫描项失效会被差量扫描自然移除）
        MenuRelinkItem.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        MenuRemoveItem.Content = isFolder
            ? Loc.F("Main.Menu.RemoveFolder", entry.MemberCount)
            : Loc.T("Main.Menu.Remove");

        MenuLayer.Visibility = Visibility.Visible;
        TileMenuPanel.UpdateLayout();
        var w = TileMenuPanel.ActualWidth > 0 ? TileMenuPanel.ActualWidth : 196;
        var h = TileMenuPanel.ActualHeight > 0 ? TileMenuPanel.ActualHeight : 140;
        var maxX = Math.Max(8, Root.ActualWidth - w - 8);
        var maxY = Math.Max(8, Root.ActualHeight - h - 8);
        Canvas.SetLeft(TileMenuPanel, Math.Min(Math.Max(8, ptInRoot.X), maxX));
        Canvas.SetTop(TileMenuPanel, Math.Min(Math.Max(8, ptInRoot.Y), maxY));
    }

    private void HideTileMenu()
    {
        if (MenuLayer.Visibility != Visibility.Visible) return;
        MenuLayer.Visibility = Visibility.Collapsed;
        // P-03：图块菜单同样在 Down 里被关掉，同一次 Up 不能触发"点空白隐藏启动台"
        _menuClosedAt = DateTime.UtcNow;
    }

    private void TileMenuOpen_Click(object sender, RoutedEventArgs e)
    {
        var entry = _menuEntry;
        HideTileMenu();
        if (entry is null) return;
        LogLaunch($"[菜单] 打开 '{entry.Name}'");
        if (entry.Kind == "folder") OpenFolder(entry);
        else LaunchItem(entry);
    }

    private void TileMenuLocate_Click(object sender, RoutedEventArgs e)
    {
        var entry = _menuEntry;
        HideTileMenu();
        if (entry is null) return;
        if (entry.Kind == "folder" || entry.Target.Length == 0 || !File.Exists(entry.Target)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.Target}\"")
            {
                UseShellExecute = true
            });
            LogLaunch($"[菜单] 打开文件位置 '{entry.Name}'");
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [菜单] 打开文件位置失败: {ex.GetType().Name} {ex.Message}");
            ShowToast(Loc.T("Main.Toast.LocateFail"), 2000);
        }
    }

    private void TileMenuRemove_Click(object sender, RoutedEventArgs e)
    {
        var entry = _menuEntry;
        HideTileMenu();
        if (entry is null) return;
        LogLaunch($"[菜单] 移除 '{entry.Name}'");
        HideEntry(entry);
    }

    /// <summary>
    /// 给在册且在屏的槽挂抖动。v2.0.1 起按槽增量挂（不遍历全三页、不清再重挂），
    /// 翻页/重排后只需对"新装进槽的页"补挂一次，不再整帧重排。
    /// </summary>
    private void ApplyWiggle()
    {
        // BUG-024：系统要求减少动态效果 → 只显示 × 角标，不做抖动
        if (_reduceMotion)
        {
            if (!_wiggleReduceMotionLogged)
            {
                _wiggleReduceMotionLogged = true;
                LogLaunch("[wiggle] 已遵循系统\"减少动态效果\"，跳过抖动动画");
            }
            return;
        }
        WiggleSlicesIfNeeded(forceRestart: true);
    }

    private bool _wiggleReduceMotionLogged;

    /// <summary>
    /// 只给"还没有抖动"的图块补挂，已在抖的跳过（幂等）。
    /// forceRestart=true 时重放一次（进入整理模式）；false 用于翻页/换页后的增量补齐。
    /// </summary>
    private void WiggleSlicesIfNeeded(bool forceRestart = false)
    {
        if (!_wiggleMode || _reduceMotion) return;
        var index = 0;
        foreach (var page in _slices)
        {
            if (page.Visibility != Visibility.Visible) continue;
            foreach (var (_, tile) in PageTiles(page))
            {
                if (EntryOf(tile.DataContext) is not { } entry || entry.Kind == "hole") continue;
                WiggleOneTile(tile, ref index, forceRestart);
            }
        }

        // BUG-0037：整理态展开文件夹后，成员图块在独立的 FolderMembers ItemsControl 里，
        // 不在 _slices 中，以前从未挂抖动（只有 × 不抖）。这里补挂，沿用同一套相位/延迟算法。
        if (FolderOverlay.Visibility == Visibility.Visible)
        {
            foreach (var tile in FolderMemberTiles())
            {
                WiggleOneTile(tile, ref index, forceRestart);
            }
        }
    }

    /// <summary>给单个图块挂抖动；index 决定交错相位与延迟，主页/文件夹成员共用。</summary>
    private void WiggleOneTile(FrameworkElement tile, ref int index, bool forceRestart)
    {
        var v = VisualOf(tile);
        if (!forceRestart && v.Wobble.HasAnimatedProperties) { index++; return; }

        if (forceRestart) v.Wobble.BeginAnimation(RotateTransform.AngleProperty, null);
        // BUG-034：相邻图块起始相位相反（±2.4°），整片网格呈错落抖动而非同向摆动
        var start = index % 2 == 0 ? -2.4 : 2.4;
        // 设计稿动效：交错入场，每图标延迟 20ms（只在前 15 个之后不再累加）
        var begin = TimeSpan.FromMilliseconds(20 * Math.Min(index, 15));
        var anim = new DoubleAnimation(start, -start, TimeSpan.FromMilliseconds(DesignTokens.MotionBase))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = begin
        };
        v.Wobble.BeginAnimation(RotateTransform.AngleProperty, anim);
        index++;
    }

    private void ClearWiggle()
    {
        foreach (var page in _slices)
        {
            foreach (var (_, tile) in PageTiles(page))
            {
                ClearWiggleOne(tile);
            }
        }
        // BUG-0037：退出整理态时同步清掉文件夹成员的抖动，避免残留相位
        foreach (var tile in FolderMemberTiles())
        {
            ClearWiggleOne(tile);
        }
    }

    private static void ClearWiggleOne(FrameworkElement tile)
    {
        if (!TileVisuals.TryGetValue(tile, out var v)) return;
        v.Wobble.BeginAnimation(RotateTransform.AngleProperty, null);
        v.Wobble.Angle = 0;
    }

    /// <summary>清掉活动页所有图块的 RenderTransform（wiggle 退出 / 结构变化后）</summary>
    private void ResetTileTransforms()
    {
        foreach (var page in _slices)
        {
            foreach (var item in page.Items)
            {
                if (EntryOf(item) is not { } entry || entry.Kind == "hole") continue; // 空位/空格位不参与动画
                if (page.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter cp) continue;
                var tile = FindItemDescendant(cp);
                if (tile is not null)
                {
                    ResetTileVisual(tile); // 连 Scale/Shift 的动画值一起清，否则会复现 1.08
                    if (TileVisuals.TryGetValue(tile, out var tv))
                    {
                        tv.Wobble.BeginAnimation(RotateTransform.AngleProperty, null);
                        tv.Wobble.Angle = 0;
                    }
                }
            }
        }
    }

    // ---------------- 诊断：窗口内截图（不含 DWM 背景，只看布局/动效几何） ----------------

    private void CaptureRoot(string fileName)
    {
        try
        {
            Root.UpdateLayout();
            var w = (int)Math.Round(Root.ActualWidth);
            var h = (int)Math.Round(Root.ActualHeight);
            if (w <= 0 || h <= 0) return;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x24, 0x2C)), null, new Rect(0, 0, w, h));
            }
            rtb.Render(bg);
            rtb.Render(Root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, fileName);
            using var fs = System.IO.File.Create(path);
            enc.Save(fs);
            LogLaunch($"[shot] {fileName} {w}×{h}");
        }
        catch (Exception ex)
        {
            LogLaunch($"[shot] 截图失败：{ex.Message}");
        }
    }

    // ---------------- FR-21 文件夹展开视图 ----------------

    /// <summary>
    /// I-2：卡片以「被点文件夹图标中心」为原点缩放展开（0.55→1.0，220ms ease-out-quart），
    /// 遮罩 180ms 淡入到 0.40，成员自下而上交错入场，来源图标缩小让位。
    /// </summary>
    private void OpenFolder(AppEntry folder, FrameworkElement? sourceTile = null)
    {
        if (folder.Members is null || folder.Members.Count == 0) return;

        _folderOpenToken++;
        _openFolder = folder;
        _folderSourceTile = sourceTile;
        MarkScene("folder"); // NFR-11：展开场景单独取样
        FolderTitle.Text = folder.Name;
        FolderMembers.ItemsSource = folder.Members;
        CancelRename();

        // v2.3.1（方案 v1.1）：展开 = 主网格/搜索框/圆点整体淡出到 0，背后只留壁纸（mac 同款）
        SetChromeVisible(false);

        FolderOverlay.BeginAnimation(OpacityProperty, null);
        FolderOverlay.Opacity = 1;
        // Collapsed 的元素不参与布局：先透明可见，量到卡片真实尺寸后再套缩放
        FolderCard.BeginAnimation(OpacityProperty, null);
        FolderCard.Opacity = 0;
        FolderCard.RenderTransform = Transform.Identity;
        FolderTitleHost.BeginAnimation(OpacityProperty, null);
        FolderTitleHost.Opacity = 0;          // v2.3.0：标题随卡片一起淡入（不再是卡片内的一行，不能"先出现")
        FolderOverlay.Visibility = Visibility.Visible;
        FolderCard.UpdateLayout();
        // v2.3.0（方案 §二.4）：卡片宽高按「主网格列数 × 格宽」与成员行数算，成员网格列数同时定下来
        FitFolderCard(folder);
        FolderCard.UpdateLayout();

        // 布局还有一轮收尾（成员容器生成、列数生效），把"量原点 + 起动画"推到 Loaded 优先级：
        // 这样卡片尺寸已是最终值，原点换算才准；期间卡片 opacity=0，不会闪
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!ReferenceEquals(_openFolder, folder)) return; // 期间已关闭或切到别的文件夹
            FolderCard.UpdateLayout();

            // v2.3.0：标题在卡片**外**上方，整条纵向内容居中的话卡片会被标题顶下去半个标题高；
            // 这里把整条内容上移同样距离 → 卡片本体仍然落在屏幕正中（方案 §二.4 "垂直居中不变"）
            FolderSheetShift.Y = -(FolderTitleHost.ActualHeight + FolderTitleGap) / 2;

            // v2.3.1：位置定下来之后再取玻璃裁切。FolderSheetShift 是 RenderTransform，
            // 直接调会读到"还没上移"的坐标（实测差 21px = 半个标题块），所以排到 Render 优先级。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render,
                new Action(UpdateFolderGlassRect));

            // 原点换算：图标中心与卡片左上角都换算到窗口根坐标，再归一化到卡片尺寸
            var origin = new System.Windows.Point(0.5, 0.5);
            if (sourceTile is not null && sourceTile.ActualWidth > 0
                && FolderCard.ActualWidth > 0 && FolderCard.ActualHeight > 0)
            {
                try
                {
                    var iconCenter = sourceTile.TransformToAncestor(Root)
                        .Transform(new System.Windows.Point(sourceTile.ActualWidth / 2, sourceTile.ActualHeight / 2));
                    var cardTopLeft = FolderCard.TransformToAncestor(Root).Transform(new System.Windows.Point(0, 0));
                    origin = new System.Windows.Point(
                        // 不夹到 [0,1]：图标常在卡片外（第一行/边缘列），原点落在卡片外才会"从图标方向长出来"
                        Math.Clamp((iconCenter.X - cardTopLeft.X) / FolderCard.ActualWidth, -1.5, 2.5),
                        Math.Clamp((iconCenter.Y - cardTopLeft.Y) / FolderCard.ActualHeight, -1.5, 2.5));
                }
                catch
                {
                    // 布局未就绪 → 退回居中展开
                }
            }
            FolderCard.RenderTransformOrigin = origin;

            var cardScale = new ScaleTransform(0.55, 0.55);
            FolderCard.RenderTransform = cardScale;
            if (_reduceMotion)
            {
                FolderCard.Opacity = 1;
                FolderTitleHost.Opacity = 1;
                cardScale.ScaleX = 1;
                cardScale.ScaleY = 1;
            }
            else
            {
                FolderCard.Opacity = 0;
                FolderTitleHost.Opacity = 0;
                // FR-66：展开用带过冲的弹性曲线（峰值 ≈1.06 上限内），reduce-motion 自动退回 ease-out
                var ease = EaseOutBack(DesignTokens.OvershootOpen);
                // v2.3.0：标题晚 60ms 淡入（先看见"卡片从图标里长出来"，再看见名字）
                FolderTitleHost.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(MotionMs(160)))
                    {
                        BeginTime = TimeSpan.FromMilliseconds(MotionMs(60)),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    });
                var dur = TimeSpan.FromMilliseconds(DesignTokens.MotionFolder); // FR-67：展开 220–260ms
                // V11-07：整张卡片（毛玻璃 + 九宫格预览）在缩放期挂降档，避免每帧重绘模糊层
                var cardToken = BeginAnimDegraded(FolderCard, DesignTokens.MotionFolder, cache: ScaleAnimCache);
                var cardIn = new DoubleAnimation(0.55, 1.0, dur) { EasingFunction = ease };
                cardIn.Completed += (_, _) => EndAnimDegradedIfToken(FolderCard, cardToken);
                cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, cardIn);
                cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1.0, dur) { EasingFunction = ease });
                FolderCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = EaseOutQuart() });
            }

            // 来源图标"缩小让位"，收起时还原。
            // v2.3.1：整页主网格已经淡到 0（SetChromeVisible），这里再降透明度没有意义，
            // 只保留轻微的 scale 让"从这一格长出来"的 FLIP 原点更自然，收起时还原。
            if (sourceTile is not null && !_wiggleMode)
                AnimateScale(sourceTile, 0.94, DesignTokens.MotionFolder);

            AnimateFolderMembers();

            // BUG-0037：整理态下展开的成员图块要跟主页一样抖动。成员容器此时已生成，
            // WiggleSlicesIfNeeded 会给 FolderMemberTiles 补挂（_reduceMotion 时自身跳过，只显 ×）。
            if (_wiggleMode) WiggleSlicesIfNeeded(forceRestart: true);
        }));
    }

    /// <summary>成员交错入场：逐个 translateY 10→0 + 淡入，每个 140ms、交错 18ms、80ms 后启动（最多 24 个参与）</summary>
    private void AnimateFolderMembers()
    {
        FolderMembers.UpdateLayout();
        var tiles = FolderMemberTiles().ToList();
        for (var i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            ResetTileVisual(tile);
            var v = VisualOf(tile);
            if (_reduceMotion)
            {
                tile.Opacity = 1;
                continue;
            }
            var begin = TimeSpan.FromMilliseconds(80 + 18 * Math.Min(i, 24));
            var dur = TimeSpan.FromMilliseconds(140);
            var ease = EaseOutQuart();
            v.Shift.Y = 10;
            v.Shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, dur) { BeginTime = begin, EasingFunction = ease });
            tile.Opacity = 0;
            tile.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = begin, EasingFunction = ease });
        }
    }

    // ---------------- v2.3.x 文件夹卡片：尺寸自适应 + 毛玻璃 + 主网格淡出（方案《文件夹打开样式优化》v1.1） ----------------

    /// <summary>卡片内边距（四边）</summary>
    private const double CardPad = 20;

    /// <summary>卡片 1px 描边占的宽度（算宽高时要一起扣掉，否则单元格会比主网格窄 2px）</summary>
    private const double CardFrame = 1;

    /// <summary>成员图块左右各自的留白（方案 v1.1 建议 ≥8px）</summary>
    private const double MemberGapX = 8;

    /// <summary>成员图块上下各自的留白（方案 v1.1 建议 ≥12px；这里 14 是为了"两行之间明显看到卡片底色"）</summary>
    private const double MemberGapY = 14;

    /// <summary>卡片宽度上限 = 窗口宽 × 该比例。
    /// 方案给的是 0.82，但那会把单元格压到 163（小于图块 176）→ 图标横向互相压住。
    /// v2.3.1 加了成员左右留白（每格 = 176 + 16 = 192），7 列需要 1386，所以上限放到 0.97 兜底；
    /// 真正的宽度仍由"列数 × (图块宽 + 2×留白)"决定。</summary>
    private const double CardMaxWidthRatio = 0.97;

    /// <summary>卡片高度上限 = 窗口高 × 该比例（超出滚动，ScrollViewer 保留）</summary>
    private const double CardMaxHeightRatio = 0.72;

    /// <summary>卡片色层的兜底不透明度（没有壁纸可透时用，≈ 76%，和 v2.3.0 一致）。</summary>
    private const byte CardTintAlpha = 0xC4;

    /// <summary>当前底图平均亮度（0~255）。RefreshBackdropSnapshot 里更新，卡片色层用它自适应。</summary>
    private double _backdropLuma = 128;

    /// <summary>
    /// v2.3.1：卡片色层的透明度**跟着背景亮度走**。
    ///
    /// 固定 55% 在浅色壁纸上会让卡片变成"浅灰玻璃"，白字标签直接糊掉（实测本机浅灰壁纸就是这样）；
    /// 固定 76% 又会让深色壁纸的玻璃感全无。所以按"压到目标亮度 ≈70"反推：
    ///   α = (L − 70) / (L − 35)   （L = 壁纸平均亮度，35 ≈ 卡片色层本身的亮度）
    /// 亮度 200 的浅壁纸 → 79%，亮度 80 的深壁纸 → 22%（夹到 55% 下限，别把玻璃压成实心板）。
    /// </summary>
    private byte CardTintAlphaForBackdrop()
    {
        var glassOn = BackdropShot.Visibility == Visibility.Visible && BackdropShot.Source is not null;
        if (!glassOn) return CardTintAlpha;
        var l = Math.Clamp(_backdropLuma, 40, 235);
        var a = (l - 70.0) / (l - 35.0);
        return (byte)Math.Round(Math.Clamp(a, 0.55, 0.86) * 255);
    }

    /// <summary>标题与卡片之间的间距（方案 §二.3：~16px）</summary>
    private const double FolderTitleGap = 16;

    /// <summary>标题字号（方案 v1.1：14 实测偏小，取 17；做成常量便于微调）</summary>
    private const double FolderTitleFontSize = 17;

    /// <summary>主网格淡出/淡入时长（方案 v1.1：约 200ms）</summary>
    private const int ChromeFadeMs = 200;

    /// <summary>
    /// v2.3.0（方案 §二.2 基础档 + v1.1 增强档叠层）：卡片颜色层 = 半透明深色 + 顶亮下暗的极轻渐变。
    ///
    /// 它压在 FolderGlass（背后壁纸的原位裁切）上面：玻璃提供"背后是什么颜色"，
    /// 这一层负责把亮度压到白字可读、并给边缘一点受光 —— 两层一起才是"磨砂玻璃"。
    /// 之前（v2.3.0）没有玻璃层，只靠 76% 实色盖住主网格，观感是"深色对话框"。
    /// </summary>
    private void ApplyCardTint()
    {
        var a = CardTintAlphaForBackdrop();
        var b = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0, 1)
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Min(255, a + 14), 0x2E, 0x34, 0x3E), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(a, 0x22, 0x27, 0x30), 0.42));
        b.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Max(0, a - 12), 0x1A, 0x1E, 0x26), 1.0));
        b.Freeze();
        FolderTint.Background = b;
    }

    /// <summary>
    /// v2.3.1（方案 v1.1 / 改造 1 口径修正）：展开文件夹时**主网格整体淡出**。
    ///
    /// mac 的实际行为是"展开后背后只剩模糊壁纸、一个图标都没有"，而 v2.3.0 只删了黑遮罩，
    /// 结果卡片四周的主网格图标与卡片内成员同名同形，读数很乱。所以这里把
    /// ①主网格（含被打开的源文件夹图块）②顶部搜索框 ③底部页码圆点 一起淡到 0，壁纸保持。
    ///
    /// 淡出后同时摘掉命中：否则"看不见的图标"仍会接住点击（用户以为点空白、其实启动了应用）。
    /// </summary>
    private void SetChromeVisible(bool visible, int ms = ChromeFadeMs)
    {
        var to = visible ? 1.0 : 0.0;
        foreach (var el in new FrameworkElement[] { PageHost, ChromeDock, SearchBox })
        {
            el.BeginAnimation(OpacityProperty, null);
            if (_reduceMotion)
            {
                el.Opacity = to;
                continue;
            }
            el.BeginAnimation(OpacityProperty,
                new DoubleAnimation(to, TimeSpan.FromMilliseconds(MotionMs(ms)))
                { EasingFunction = visible ? EaseOutQuart() : new QuadraticEase { EasingMode = EasingMode.EaseIn } });
        }

        // 交互跟着可见性走：淡出后主网格不吃点击（FolderOverlay 盖在上面本来也点不到，
        // 但 IsHitTestVisible 能让 Tab 键/滚轮也不落到隐藏的网格上）
        PageHost.IsHitTestVisible = visible;
        SearchBox.IsHitTestVisible = visible;
        ChromeDock.IsHitTestVisible = visible;
    }

    /// <summary>主网格当前是否处于"文件夹展开、已淡出"的状态（自检与关闭动画判定用）</summary>
    private bool ChromeHidden => PageHost.Opacity < 0.02;

    /// <summary>
    /// v2.3.1（方案 §二.2 增强档）：卡片里的玻璃 = 背后那块壁纸的**原位裁切**。
    ///
    /// 用 VisualBrush 直接引用主背景那张已模糊的壁纸图，Viewbox 设成"卡片在 BackdropShot 坐标系里的矩形"，
    /// 于是卡片显示的就是"卡片背后那块背景"，不需要自己算 cover 裁剪与 1/4 缩略图的换算。
    /// 卡片位置会随标题高度、窗口尺寸变化，所以每次定位后都要重算一次（成本 = 一个 Rect）。
    ///
    /// 纯色/系统背景档（BackdropShot 被收起）时没有壁纸可透，玻璃层收起，退回 v2.3.0 的半透明色层。
    /// </summary>
    private void UpdateFolderGlassRect()
    {
        if (FolderOverlay.Visibility != Visibility.Visible)
        {
            FolderGlass.Visibility = Visibility.Collapsed;
            return;
        }

        var usable = BackdropShot.Visibility == Visibility.Visible && BackdropShot.Source is not null
                     && FolderCard.ActualWidth > 1 && FolderCard.ActualHeight > 1;
        if (!usable)
        {
            FolderGlass.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            FolderCard.UpdateLayout();
            // 用「父容器的位置 + 卡片的布局偏移」而不是 FolderCard.TranslatePoint：
            // TranslatePoint 会把卡片自己的 RenderTransform（FLIP 缩放 0.55→1）算进去，
            // 展开动画期间取到的是"缩小的卡片"，玻璃裁切会小一圈；布局偏移天然不含自身变换。
            var parent = VisualTreeHelper.GetParent(FolderCard) as FrameworkElement ?? FolderSheet;
            var origin = parent.TranslatePoint(new System.Windows.Point(0, 0), BackdropShot);
            var off = VisualTreeHelper.GetOffset(FolderCard);
            FolderGlassBrush.Viewbox = new Rect(origin.X + off.X, origin.Y + off.Y,
                FolderCard.ActualWidth, FolderCard.ActualHeight);
            FolderGlass.Visibility = Visibility.Visible;
        }
        catch
        {
            // 布局还没就绪（刚 Visible、还没量过）→ 这帧先不贴玻璃，下一次定位再补
            FolderGlass.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// v2.3.0（方案 §二.4，本次核心改动）+ v2.3.1（成员留白）。
    ///
    /// 宽 = 列数 × (图块宽 + 左右留白×2) + 内边距×2；高 = 行数 × (图块高 + 上下留白×2) + 内边距×2。
    /// 列数跟主网格生效列数走（当前 7，密度调整上线后自动跟随 8），**成员少也不缩列** ——
    /// 缩列会让 UniformGrid 把单元格拉宽，图块尺寸就和主网格对不上了（2 个成员会被拉成一格 300+），
    /// 所以 2 个成员就是"满列宽 × 1 行高"的矮横条（方案 F4）。
    ///
    /// 宽度不能用 CellW：CellW 里含"手动钉列数"摊出的空气，而且没有成员留白；
    /// 用 TileW + 2×留白 才能保证每个成员格 = 图块 + 明确留白（方案 v1.1 的"行间距加大"）。
    /// </summary>
    private void FitFolderCard(AppEntry folder) => FitFolderCardForCount(folder.MemberCount, folder.Name);

    /// <summary>按成员数算卡片尺寸（自检也直接用它：给一个"8 个成员"的假数量就能验两行的行距）</summary>
    private void FitFolderCardForCount(int memberCount, string name)
    {
        var count = Math.Max(1, memberCount);
        var cols = Math.Max(1, _cols);
        // 旧"四宫格"设置项保留为覆盖开关（列数减半），默认 3 = 跟随主网格
        if (App.FolderGridSide == 2) cols = Math.Max(2, (int)Math.Ceiling(cols / 2.0));

        var uniform = FindVisualChild<System.Windows.Controls.Primitives.UniformGrid>(FolderMembers);
        if (uniform is not null) uniform.Columns = cols;

        var rows = Math.Max(1, (int)Math.Ceiling(count / (double)cols));
        var winW = ActualWidth > 200 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
        var winH = ActualHeight > 200 ? ActualHeight : SystemParameters.PrimaryScreenHeight;

        var frame = (CardPad + CardFrame) * 2;
        var cellW = TileW + MemberGapX * 2;
        var cellH = TileH + MemberGapY * 2;
        var desiredW = cols * cellW + frame;
        var floorW = cols * TileW + frame;    // 图块不能被拉成一格比图标还窄
        var capW = winW * CardMaxWidthRatio;
        var capH = winH * CardMaxHeightRatio;
        var w = Math.Round(Math.Min(desiredW, Math.Max(capW, floorW)));
        var h = Math.Round(Math.Min(rows * cellH + frame, capH));

        FolderCard.Width = w;
        FolderCard.MaxHeight = Math.Round(capH);
        FolderCard.Height = h;

        LogLaunch($"[文件夹] '{name}' 展开：{count} 项 / {cols} 列 × {rows} 行 → "
            + $"卡片 {w:0}×{h:0}（成员格 {(int)cellW}×{(int)cellH} = 图块 {TileW:0}×{TileH:0} + 留白 {MemberGapX * 2:0}×{MemberGapY * 2:0}；"
            + $"主网格格宽 {CellW:0.#} 行距 {CellH:0.#}；上限 {capW:0}×{capH:0}）");

        UpdateFolderGlassRect();
    }

    /// <summary>I-2 收起：卡片 1→0.85 淡出（160ms ease-in），遮罩 120ms 淡出，结束后才 Collapsed</summary>
    private void CloseFolder()
    {
        if (FolderOverlay.Visibility != Visibility.Visible) return;
        _folderClosedAt = DateTime.UtcNow; // 松手事件可能晚于淡出结束，用它挡住"点空白隐藏"
        CommitRename(); // 仍在编辑态：先把名字落盘
        ClearMemberReflow(); // 收起前把成员位移复位，复用容器不带旧变换
        _openFolder = null;
        CancelRename();
        _folderHoverTimer?.Stop();
        _folderLeaveTimer?.Stop();
        _folderLeaveTimer = null;
        RestoreFolderSourceTile();

        // v2.3.1（方案 v1.1）：关闭 = 主网格/搜索框/圆点淡回（和卡片缩小同时开始，200ms）
        SetChromeVisible(true);

        var token = _folderOpenToken;
        // v2.3.0：没有整页遮罩要淡出；标题跟着卡片一起收
        FolderTitleHost.BeginAnimation(OpacityProperty, new DoubleAnimation(FolderTitleHost.Opacity, 0,
            TimeSpan.FromMilliseconds(MotionMs(120)))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });

        var dur = TimeSpan.FromMilliseconds(MotionMs(160));
        if (FolderCard.RenderTransform is ScaleTransform st)
        {
            // FR-66：关闭也走弹性（BackEase EaseIn，轻微回 squeeze）；reduce-motion 退回 ease-in-quart。
            // 关闭时长 ≤ 进入（FR-67 退出 ≤ 进入原则）。
            var easeIn = EaseInBack(0.12);
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(st.ScaleX, 0.85, dur) { EasingFunction = easeIn });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(st.ScaleY, 0.85, dur) { EasingFunction = easeIn });
        }

        var fade = new DoubleAnimation(FolderCard.Opacity, 0, dur) { EasingFunction = EaseInQuart() };
        fade.Completed += (_, _) =>
        {
            EndAnimDegraded(FolderCard); // V11-07：收起后摘掉卡片缓存
            if (token != _folderOpenToken) return; // 期间又展开了别的文件夹 → 不做收尾
            FolderOverlay.BeginAnimation(OpacityProperty, null);
            FolderOverlay.Opacity = 1; // 拖出文件夹时整层会临时变淡，收起后必需复位
            FolderCard.BeginAnimation(OpacityProperty, null);
            FolderCard.Opacity = 1;
            FolderCard.RenderTransform = Transform.Identity;
            FolderTitleHost.BeginAnimation(OpacityProperty, null);
            FolderTitleHost.Opacity = 1;
            FolderSheetShift.Y = 0;
            FolderMembers.ItemsSource = null;
            FolderGlass.Visibility = Visibility.Collapsed;
            FolderOverlay.Visibility = Visibility.Collapsed;
        };
        FolderCard.BeginAnimation(OpacityProperty, fade);
    }

    private void RestoreFolderSourceTile()
    {
        if (_folderSourceTile is not { } tile) return;
        _folderSourceTile = null;
        if (_wiggleMode) return;
        AnimateScale(tile, 1.0, DesignTokens.MotionBase);
        tile.BeginAnimation(OpacityProperty,
            new DoubleAnimation(tile.Opacity, 1, TimeSpan.FromMilliseconds(MotionMs(160))) { EasingFunction = EaseOutQuart() });
    }

    private void FolderBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseFolder();
    }

    private void FolderCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true; // 卡片内点击不冒泡到遮罩
    }

    /// <summary>是否正在重命名文件夹（此状态下键盘输入、失焦都不该被当成网格操作）</summary>
    private bool _renaming;
    private DateTime _renameShownAt = DateTime.MinValue;
    private DateTime _folderClosedAt = DateTime.MinValue; // 挡住关闭文件夹那一下的"点空白"
    /// <summary>P-03：右键菜单 / P-01 确认卡片刚关闭的时间戳 —— 与 _folderClosedAt 同一套 300ms 防误触</summary>
    private DateTime _menuClosedAt = DateTime.MinValue;

    private void FolderTitle_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_openFolder is null) return;
        BeginRename();
    }

    /// <summary>进入重命名：延到本次点击处理完再抢焦点。
    /// 若在 MouseDown 里 Focus()，鼠标抬起时输入系统会把焦点交给光标下的元素，
    /// TextBox 立刻 LostFocus → 提交 → 收起，用户看到的就是"编辑框闪一下就没了"。</summary>
    private void BeginRename()
    {
        if (_openFolder is not { } folder) return;
        _renaming = true;
        _renameShownAt = DateTime.UtcNow;
        FolderTitleBox.Text = folder.Name;
        FolderTitle.Visibility = Visibility.Collapsed;
        FolderTitleBox.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (!_renaming) return; // 已被提交/取消
            FolderTitleBox.Focus();
            Keyboard.Focus(FolderTitleBox);
            FolderTitleBox.SelectAll();
            LogLaunch($"[文件夹] 开始重命名 '{FolderTitleBox.Text}'");
        }));
    }

    private void FolderTitleBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelRename();
            e.Handled = true;
        }
    }

    private void FolderTitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // 点击标题那一瞬间的焦点抖动不算"用户点了别处"：刚展开 250ms 内忽略
        if (!_renaming) return;
        if ((DateTime.UtcNow - _renameShownAt).TotalMilliseconds < 250) return;
        // 窗口失活（输入法候选窗弹出、切到别的程序）不提交：
        // 否则中文输入法一开就把编辑框收起，表现就是"打不了字 / 编辑退出了"
        if (!IsActive) return;
        CommitRename();
    }

    private void CommitRename()
    {
        if (!_renaming) return;
        _renaming = false;
        try
        {
            if (_openFolder is { } folder)
            {
                var name = FolderTitleBox.Text.Trim();
                if (name.Length > 0 && name != folder.Name)
                {
                    folder.Name = name;
                    SearchIndex.Invalidate(folder); // 改名后搜索索引重建
                    SaveFoldersFromGrid();
                    LogLaunch($"[文件夹] 重命名 → '{name}'");
                }
                FolderTitle.Text = folder.Name;
            }
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [文件夹] 重命名失败: {ex.Message}");
        }
        finally
        {
            CancelRename();
        }
    }

    private void CancelRename()
    {
        _renaming = false;
        FolderTitleBox.Visibility = Visibility.Collapsed;
        FolderTitle.Visibility = Visibility.Visible;
    }

    private bool IsInsideFolderCard(DependencyObject? node)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, FolderCard)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>在可视树里找 Tag="item" 的图块（跳过装饰层）</summary>
    private static FrameworkElement? FindItemDescendant(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Tag as string, "item", StringComparison.Ordinal))
            {
                return fe;
            }
            var found = FindItemDescendant(child);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>在可视树里找指定类型的第一个子元素</summary>
    private static T? FindVisualChild<T>(DependencyObject root, Func<T, bool>? match = null)
        where T : DependencyObject
    {
        return FindVisualChildCore(root, match);
    }

    private static T? FindVisualChildCore<T>(DependencyObject root, Func<T, bool>? match)
        where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T typed && (match is null || match(typed))) return typed;
            var deeper = FindVisualChildCore(child, match);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    private void LaunchItem(AppEntry entry)
    {
        if (entry.Kind == "folder")
        {
            OpenFolder(entry); // 防御：文件夹不启动，只展开
            return;
        }
        // BUG-039：日志只记名称 + 目标哈希，不落完整安装路径
        LogLaunch($"→ 点击 entry='{entry.Name}' kind={entry.Kind} target={MaskTarget(entry.Target)}");

        // v3.0.0（需求② S-D）：失效的手动项仍然可点，但只给提示，不装作启动失败
        if (entry.IsMissing)
        {
            ShowToast(Loc.F("Main.Toast.Missing", entry.Name), 2400);
            LogLaunch("    目标已失效（灰化条目），不执行");
            return;
        }

        // v3.0.0（需求② FR-S04）：文件夹图标用资源管理器打开该目录
        if (entry.Kind == CustomApps.FolderKind)
        {
            try
            {
                if (!Directory.Exists(entry.Target))
                {
                    ShowToast(Loc.F("Main.Toast.Missing", entry.Name), 2400);
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{entry.Target}\"") { UseShellExecute = true });
                StatsStore.RecordLaunch(entry.Name);
                HideAnimated();
                LogLaunch("    已用资源管理器打开文件夹");
            }
            catch (Exception ex)
            {
                LogLaunch($"    !! 打开文件夹失败: {ex.GetType().Name} {ex.Message}");
                ShowToast(Loc.F("Main.Toast.OpenFolderFail", ex.Message), 2400);
            }
            return;
        }

        try
        {
            if (entry.Kind == "uwp")
            {
                NativeMethods.ActivateUwp(entry.Target);
                LogLaunch("    UWP 激活返回成功");
            }
            else
            {
                var psi = new ProcessStartInfo(entry.Target)
                {
                    UseShellExecute = true
                };
                if (Path.GetDirectoryName(entry.Target) is { } dir && Directory.Exists(dir))
                {
                    psi.WorkingDirectory = dir;
                }
                var proc = Process.Start(psi);
                LogLaunch($"    win32 已拉起 pid={proc?.Id}");
            }
            StatsStore.RecordLaunch(entry.Name); // BUG-016：启动计数（只记名称）
            HideAnimated(); // 启动成功即收起（120ms 淡出），保持启动器的瞬时语义
            LogLaunch("    HideAnimated() 完成");
        }
        catch (Exception ex)
        {
            LogLaunch($"    !! 失败: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            // BUG-009：失败必须可见 —— 轻提示（非模态 2.4s）并收起网格，不留在前台装作没事
            var reason = ex is System.ComponentModel.Win32Exception w32 && w32.NativeErrorCode == 1223
                ? "启动被取消（需要管理员权限）"
                : ex.Message;
            ShowToast(Loc.F("Main.Toast.LaunchFail", entry.Name, reason), 2400);
            HideAnimated();
        }
    }

    /// <summary>BUG-039：目标脱敏 —— 文件名 + 路径哈希前 8 位，日志不暴露完整安装路径</summary>
    private static string MaskTarget(string target)
    {
        if (string.IsNullOrEmpty(target)) return "-";
        try
        {
            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(target.ToLowerInvariant())))[..8].ToLowerInvariant();
            var name = Path.GetFileName(target);
            return string.IsNullOrEmpty(name) ? $"#{hash}" : $"{name}#{hash}";
        }
        catch
        {
            return "?";
        }
    }

    private static void LogLaunch(string msg) => LogFile.Write(msg);

    // ---------------- 扫描 ----------------

    /// <summary>BUG-018：全量扫描带一次重试（间隔 5s，PRD 9.4）；两次都失败返回 null。
    /// v2.6.0：按「应用来源」开关决定扫哪些目录，UWP 也受开关控制。</summary>
    private async Task<ScanResult?> ScanWithRetryAsync()
    {
        var sources = ScanSources.FromConfig(App.Config);
        for (var attempt = 0; attempt <= 1; attempt++)
        {
            try
            {
                return await Task.Run(() =>
                {
                    var result = ShortcutScanner.ScanDetailed(sources);
                    if (sources.Uwp) result.Entries.AddRange(UwpScanner.Scan());
                    result.Entries.Sort((a, b) =>
                        string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
                    return result;
                });
            }
            catch (Exception ex)
            {
                LogLaunch($"!! [扫描] 第 {attempt + 1} 次失败: {ex.GetType().Name} {ex.Message}");
                if (attempt == 0) await Task.Delay(5000);
            }
        }
        return null;
    }

    /// <summary>v2.6.0：记一份「目标 → 来源」映射（隐藏列表第二行要显示来源，而隐藏条目本身不再参与扫描）。
    /// v3.0.0：改为**增量合并**——扫描流程里会调两次（扫描结果 / 合并后的结果），
    /// 整表覆盖会把前一次的条目冲掉。</summary>
    private static void SaveSourceMap(IReadOnlyCollection<AppEntry> entries)
    {
        try
        {
            var map = LayoutStore.LoadSources();
            foreach (var e in entries)
            {
                if (e.Target.Length == 0 || string.IsNullOrEmpty(e.Source)) continue;
                map[e.Target] = e.Source;
            }
            if (map.Count > 0) LayoutStore.SaveSources(map);
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [扫描] 来源映射保存失败：{ex.GetType().Name}");
        }
    }

    public async Task ScanAsync()
    {
        if (_isScanning) return;
        _isScanning = true;
        var sw = Stopwatch.StartNew();

        // BUG-021：整个流程（扫描 → 过滤 → 提交 → 图标）都在 try 内，finally 一定复位标志
        try
        {
            RefreshStatus(); // D-04：扫描期间显示"正在扫描应用…"，不再提前弹出空态
            StatusTail = Loc.T("Main.Status.Scanning");
            StatusText.Text = StatusTail;

            var scan = await ScanWithRetryAsync();
            if (scan is null)
            {
                StatusTail = Loc.T("Main.Status.ScanFail");
                RefreshStatus();
                ShowToast(Loc.T("Main.Toast.ScanFail"), 2600);
                LogLaunch("!! [扫描] 两次尝试均失败，保留现有网格");
                return;
            }

            var entries = scan.Entries;
            _failedSources = scan.FailedSources; // BUG-038：无权限来源如实上报
            SaveSourceMap(entries);              // v2.6.0：来源标签映射（含随后被隐藏过滤掉的条目）
            var scanMs = sw.ElapsedMilliseconds;
            _lastScanAt = DateTime.Now;

            // FR-20：应用隐藏表，扫描不复活（Hidden → Active 仅手动恢复）
            var hidden = LayoutStore.LoadHidden();
            var hiddenRemoved = entries.RemoveAll(x => hidden.Contains(x.Target));
            if (hiddenRemoved > 0)
            {
                LogLaunch($"[隐藏] 过滤 {hiddenRemoved} 条隐藏条目");
            }

            // v3.0.0（需求② S-B/S-C）：读出手动添加项并合并（手动项优先，且**必须**并进 entries，
            // 否则差量扫描会把它们当成"已卸载"删掉）
            _customApps = CustomApps.Load(AppPaths.Root, out var customReset);
            if (customReset)
            {
                ShowToast(Loc.T("Main.Toast.CustomCorrupt"), 2600);
                LogLaunch("!! [添加图标] custom-apps.json 损坏，已备份为 .corrupt 并按空表运行");
            }
            var merged = CustomApps.Merge(entries, _customApps);
            SaveSourceMap(merged);

            // FR-21：按 folders.json 重建文件夹（成员从扁平列表摘出，文件夹占首个成员的位置）
            _all = RebuildWithFolders(merged);
            ApplySavedOrder(_all); // BUG-057：用户手动整理的顺序重启/重扫后照旧
            // v2.0.4（BUG-004）：格位要按保存的页结构还原（含空位），不能一律密集压紧，
            // 否则前几页没排满时，后面页的图标会被顶上来"补位"。
            RestoreSlotsFromSaved();
            ResyncAllOrder(); // _all 跟随真实格位顺序（空位剔除）
            _currentPage = 0;
            ComputeLayout(force: true);
            StatusTail = Loc.F("Main.Status.ScanningIcons", scanMs);
            RefreshStatus();

            if (App.NoIconMode)
            {
                StatusTail = $"扫描 {scanMs}ms";
                RefreshStatus();
                StatsStore.RecordScan(scanMs);
                NoteMissingCustomItems();
                return;
            }

            await Task.Run(() =>
            {
                foreach (var entry in merged)
                {
                    if (entry.Kind == "folder") continue; // 文件夹无自有图标，用首成员图标
                    // win32 回源提取；uwp 只读扫描阶段写入的 logo 缓存
                    var icon = entry.Kind == "uwp"
                        ? IconCache.GetCachedIcon(entry.Target)
                        : IconCache.GetIcon(entry.Target);
                    if (icon is null) continue;
                    Dispatcher.Invoke(() => entry.Icon = icon);
                }
            });

            StatusTail = $"扫描 {scanMs}ms · 图标就绪 {sw.ElapsedMilliseconds}ms · Tier{RenderCapability.Tier >> 16}";
            RefreshStatus();
            StatsStore.RecordScan(scanMs); // BUG-016：扫描耗时（P95）
            NoteMissingCustomItems();       // v3.0.0：标记失效的手动项（灰化 + 角标）
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [扫描] 未预期异常: {ex.GetType().Name} {ex.Message}");
            StatusTail = Loc.T("Main.Status.ScanFail");
            RefreshStatus();
            ShowToast(Loc.F("Main.Toast.ScanException", ex.Message), 2600);
        }
        finally
        {
            _isScanning = false;
            RefreshStatus(); // D-04：扫描结束（含失败）后再决定是否显示空态
            RunStartupDiagnostics();
        }
    }

    /// <summary>启动诊断开关统一入口（仅 Debug 构建；发布版整段剔除 —— BUG-031）。
    /// 例外：NFR-11a 的翻页基准（--flipbench）是发布版可用的度量工具，放在 DEBUG 块外。</summary>
    private void RunStartupDiagnostics()
    {
        // NFR-11a：翻页 / 展开基准（发布版可用，QA 用它取"翻页 ≥3s"的有效样本）
        if (App.FlipBench) RunFlipBench();
#if DEBUG
        LogLaunch($"[诊断] settings={App.SettingsTest} search={App.SearchTestSpec ?? "-"} noicon={App.NoIconMode}");

        // 诊断开关：--layers=<page|header|overlay|dots> 隐藏单层（1px 接缝二分定位）
        if (App.LayerTest is { Length: > 0 } layer)
        {
            switch (layer.ToLowerInvariant())
            {
                case "page":
                    PageHost.Visibility = Visibility.Collapsed;
                    break;
                case "header":
                    HeaderStack.Visibility = Visibility.Collapsed;
                    break;
                case "overlay":
                    Overlay.Visibility = Visibility.Collapsed;
                    break;
                case "dots":
                    DotsPanel.Visibility = Visibility.Collapsed;
                    break;
            }
            LogLaunch($"   [诊断] 隐藏层 {layer}");
        }

        // 诊断开关：--probe 命中测试可疑细线坐标，输出元素边界（渲染接缝排查）
        if (App.ProbeTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                foreach (var p in new[]
                {
                    new System.Windows.Point(500, 125), new System.Windows.Point(63, 400),
                    new System.Windows.Point(960, 125), new System.Windows.Point(30, 125)
                })
                {
                    var hit = VisualTreeHelper.HitTest(Root, p)?.VisualHit;
                    var chain = new List<string>();
                    var node = hit;
                    while (node is not null && chain.Count < 10)
                    {
                        chain.Add(node is FrameworkElement fe
                            ? $"{fe.GetType().Name}({fe.Name}){fe.ActualWidth:F0}x{fe.ActualHeight:F0}"
                            : node.GetType().Name);
                        node = VisualTreeHelper.GetParent(node);
                    }
                    LogLaunch($"   [probe] ({p.X},{p.Y}) → {string.Join(" < ", chain)}");
                }
                // Root 每个直接子元素的边界（找整条横线的来源）
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(Root); i++)
                {
                    if (VisualTreeHelper.GetChild(Root, i) is not FrameworkElement child) continue;
                    try
                    {
                        var b = child.TransformToAncestor(Root).TransformBounds(
                            new System.Windows.Rect(0, 0, child.ActualWidth, child.ActualHeight));
                        LogLaunch($"   [probe-child] {child.GetType().Name}({child.Name}) {b.X:F0},{b.Y:F0} {b.Width:F0}x{b.Height:F0} vis={child.Visibility}");
                    }
                    catch
                    {
                        // 未布局子元素跳过
                    }
                }
                // 深度遍历：顶边落在可疑横线（y≈93-96）上的元素，逐个报类型/宽度
                var hits = new List<string>();
                void Walk(DependencyObject node, int depth)
                {
                    if (depth > 24 || hits.Count > 30) return;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is FrameworkElement fe && fe.Visibility == Visibility.Visible
                            && fe.ActualWidth > 1 && fe.ActualHeight > 0)
                        {
                            try
                            {
                                var b = fe.TransformToAncestor(Root).TransformBounds(
                                    new System.Windows.Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                                if (b.Y is > 91 and < 97)
                                {
                                    hits.Add($"{fe.GetType().Name}({fe.Name}) {b.X:F1},{b.Y:F1} {b.Width:F1}x{b.Height:F1}");
                                }
                            }
                            catch
                            {
                                // ignore
                            }
                        }
                        Walk(child, depth + 1);
                    }
                }
                Walk(Root, 0);
                foreach (var h in hits) LogLaunch("   [probe-edge] " + h);

                // 细长元素扫描：宽>200 高<=2，或 高>200 宽<=2（1px 细线的直接嫌疑人）
                void WalkThin(DependencyObject node, int depth)
                {
                    if (depth > 24) return;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is FrameworkElement fe && fe.Visibility == Visibility.Visible)
                        {
                            var w = fe.ActualWidth;
                            var h = fe.ActualHeight;
                            if ((w > 200 && h > 0 && h <= 2) || (h > 200 && w > 0 && w <= 2))
                            {
                                var extra = fe is System.Windows.Controls.Border bd
                                    ? $" brush={bd.BorderBrush} thick={bd.BorderThickness}"
                                    : "";
                                LogLaunch($"   [probe-thin] {fe.GetType().Name}({fe.Name}) {w:F1}x{h:F1}{extra}");
                            }
                        }
                        WalkThin(child, depth + 1);
                    }
                }
                WalkThin(Root, 0);

                // PageHost 子树全量边界 + 笔刷（定位 1px 接缝）
                void DumpSubtree(DependencyObject node, int depth)
                {
                    if (depth > 10) return;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is FrameworkElement fe)
                        {
                            try
                            {
                                var b = fe.TransformToAncestor(Root).TransformBounds(
                                    new System.Windows.Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                                var brush = fe switch
                                {
                                    System.Windows.Controls.Border bd => $"border={bd.BorderBrush}/{bd.BorderThickness} bg={bd.Background}",
                                    System.Windows.Controls.Control ctl => $"border={ctl.BorderBrush}/{ctl.BorderThickness} bg={ctl.Background}",
                                    _ => ""
                                };
                                LogLaunch($"   [probe-tree] {new string(' ', depth * 2)}{fe.GetType().Name}({fe.Name}) "
                                    + $"{b.X:F1},{b.Y:F1} {b.Width:F1}x{b.Height:F1} vis={fe.Visibility} {brush}");
                            }
                            catch
                            {
                                // ignore
                            }
                        }
                        DumpSubtree(child, depth + 1);
                    }
                }
                DumpSubtree(PageHost, 0);

                // 可疑控件边框笔刷
                foreach (var el in new FrameworkElement[] { PageHost, PageA, PageB, DotsPanel, SearchBox, HeaderStack })
                {
                    if (el is System.Windows.Controls.Border bd2)
                    {
                        LogLaunch($"   [probe-brush] {el.Name}: thick={bd2.BorderThickness} brush={bd2.BorderBrush} bg={bd2.Background}");
                    }
                    else if (el is System.Windows.Controls.Control ctl)
                    {
                        LogLaunch($"   [probe-brush] {el.Name}: thick={ctl.BorderThickness} brush={ctl.BorderBrush} bg={ctl.Background}");
                    }
                    else
                    {
                        LogLaunch($"   [probe-brush] {el.Name}: {el.GetType().Name} (无边框属性)");
                    }
                }
            }));
        }

        // 诊断开关：合并两个匹配项为文件夹（FR-21 验证用）
        if (!string.IsNullOrEmpty(App.FolderTestSpec))
        {
            var parts = App.FolderTestSpec.Split('|', 2);
            var a = _all.FirstOrDefault(x => x.Kind != "folder"
                && x.Name.Contains(parts[0], StringComparison.OrdinalIgnoreCase));
            var b = parts.Length > 1
                ? _all.FirstOrDefault(x => x.Kind != "folder"
                    && x.Name.Contains(parts[1], StringComparison.OrdinalIgnoreCase))
                : null;
            if (a is not null && b is not null && !ReferenceEquals(a, b))
            {
                LogLaunch($"[格位] 合并前 {DeckSignature()}");
                MergeIntoNewFolder(a, b);
                LogLaunch($"[格位] 合并后 {DeckSignature()}");
            }
            else
            {
                // 兜底：直接取前两个应用条目，保证测试可复现
                var apps = _all.Where(x => x.Kind != "folder").Take(2).ToList();
                if (apps.Count == 2) MergeIntoNewFolder(apps[0], apps[1]);
                else LogLaunch("!! --folder 条目不足，跳过合并测试");
            }

            if (App.FolderOpenTest && _all.FirstOrDefault(x => x.Kind == "folder") is { } folder)
            {
                OpenFolder(folder);
            }
        }
        else if (App.FolderOpenTest
            && _all.FirstOrDefault(x => x.Kind == "folder") is { } existingFolder)
        {
            // 单独 --open：直接展开现有的第一个文件夹（诊断/截图用，不改动持久化数据）
            OpenFolder(existingFolder);
        }

        // 诊断开关：导出当前页图块的屏幕坐标（鼠标注入测试用）
        if (App.RectsMode)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(LogTileRects));
            // 窗口可能在启动后重新定位/缩放：定时再记一次实时坐标，避免外部按旧坐标点击落空
            var liveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            var ticks = 0;
            liveTimer.Tick += (_, _) =>
            {
                if (++ticks > 12) { liveTimer.Stop(); return; }
                LogLiveTileRects();
            };
            liveTimer.Start();
        }

        // 诊断开关：直接进入整理模式（FR-20 验证用）
        if (App.WiggleTest)
        {
            EnterWiggle();
        }

        // 诊断开关：隐藏首个匹配项（验证 hidden.json 持久化）
        if (!string.IsNullOrEmpty(App.HideTestName))
        {
            var hit = _all.FirstOrDefault(x =>
                x.Name.Contains(App.HideTestName, StringComparison.OrdinalIgnoreCase));
            if (hit is null) LogLaunch($"!! --hide={App.HideTestName} 未匹配到条目");
            else HideEntry(hit);
        }

        // 诊断开关：模拟触控板横向滑动（验证"一次手势一页 / 停顿后再滑能翻 / 边界回弹"）
        if (App.WheelTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
            {
                async Task SwipeAsync()
                {
                    for (var i = 0; i < 5; i++)
                    {
                        HandleHorizontalWheel(60);
                        await Task.Delay(16);
                    }
                }

                LogLaunch($"[wheeltest] 起始 第 {_currentPage + 1}/{_pageCount} 页");
                await Task.Delay(200);
                await SwipeAsync();
                LogLaunch($"[wheeltest] 第1次手势（5×60 密集事件）后 → 第 {_currentPage + 1}/{_pageCount} 页（应只翻1页）");
                await Task.Delay(150);
                await SwipeAsync();
                LogLaunch($"[wheeltest] 停顿仅150ms后再滑 → 第 {_currentPage + 1}/{_pageCount} 页（应再翻1页，证明跟手）");

                for (var guard = 0; guard < _pageCount + 2; guard++)
                {
                    await Task.Delay(500);
                    await SwipeAsync();
                    await Task.Delay(300);
                }
                LogLaunch($"[wheeltest] 连滑到边界 → 第 {_currentPage + 1}/{_pageCount} 页（应停在末页并出现回弹日志）");
            }));
        }

        // 诊断开关：跨页移动格位运算（--dragtest）
        if (App.DragTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                var pageSize = Math.Max(1, _cols * _rows);
                var entry = _slots.FirstOrDefault(x => x.Kind != "hole" && x.Kind != "folder");
                if (entry is null || _pageCount <= 1)
                {
                    LogLaunch("!! --dragtest 条件不足（无条目或只有一页）");
                    return;
                }
                var before = _slots.Count;
                _currentPage = Math.Min(1, _pageCount - 1);
                MoveEntryToPageEnd(entry);
                var idx = _slots.IndexOf(entry);
                var lo = _currentPage * pageSize;
                var hi = Math.Min(_slots.Count, lo + pageSize) - 1;
                var distinct = _slots.Where(x => x.Kind != "hole").Distinct().Count();
                var holes = _slots.Count(x => x.Kind == "hole");
                LogLaunch($"[dragtest] '{entry.Name}' → idx={idx}，目标页 {_currentPage + 1} 范围 [{lo},{hi}]，"
                    + $"格位 {before}→{_slots.Count}，去重条目 {distinct}，空位 {holes}，命中={(idx >= lo && idx <= hi)}");
            }));
        }

        // 诊断开关：逐键搜索耗时（按键 → 像素，含过滤 + 布局）
        if (App.SearchPerfTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
            {
                await Task.Delay(250);
                _searchMode = true;
                var queries = new[] { "w", "we", "wei", "weix", "weixin", "q", "qq", "y", "yy", "yyy", "" };

                double RunPass(string tag)
                {
                    var total = 0.0;
                    foreach (var q in queries)
                    {
                        SearchInput.Text = q;
                        var sw2 = Stopwatch.StartNew();
                        ApplySearchFilter();
                        var t1 = sw2.Elapsed.TotalMilliseconds;
                        ActivePage.UpdateLayout();
                        var t2 = sw2.Elapsed.TotalMilliseconds;
                        Root.UpdateLayout();
                        sw2.Stop();
                        total += sw2.Elapsed.TotalMilliseconds;
                        LogLaunch($"[perf] {tag} '{q}' → {View.Count} 条，过滤+同步 {t1:F1}ms，页布局 {t2 - t1:F1}ms，整窗 {sw2.Elapsed.TotalMilliseconds - t2:F1}ms");
                    }
                    LogLaunch($"[perf] {tag} 平均 {total / queries.Length:F1}ms/键（{_pageCount} 页，{_cols}×{_rows}）");
                    return total / queries.Length;
                }

                RunPass("投影");
                LogLaunch($"[perf] 渲染层级 Tier={System.Windows.Media.RenderCapability.Tier >> 16}");

                // 对照：同一查询连做 5 次（内容不再变化）→ 只剩布局/合成的固定开销
                for (var rep = 0; rep < 5; rep++)
                {
                    SearchInput.Text = "y";
                    var sw3 = Stopwatch.StartNew();
                    ApplySearchFilter();
                    UpdateLayout();
                    sw3.Stop();
                    LogLaunch($"[perf] 重复 'y' #{rep + 1} {sw3.Elapsed.TotalMilliseconds:F1}ms（{View.Count} 条）");
                }

                IconShadow = false; // 对照：关掉图标跟随投影，量化特效开销
                UpdateLayout();
                RunPass("无投影");

                // 对照：换成空模板（默认容器），量化“模板实例化”本身的开销 —— 这是格位复用前的真正瓶颈
                var perfPage = ActivePage;
                var savedTemplate = perfPage.ItemTemplate;
                try
                {
                    perfPage.ItemTemplate = null;
                    SearchInput.Text = "";
                    ApplySearchFilter();
                    UpdateLayout();
                    SearchInput.Text = "y";
                    var swT = Stopwatch.StartNew();
                    ApplySearchFilter();
                    perfPage.UpdateLayout();
                    LogLaunch($"[perf] 空模板 'y' → {View.Count} 条，页布局 {swT.Elapsed.TotalMilliseconds:F1}ms");
                }
                finally
                {
                    perfPage.ItemTemplate = savedTemplate;
                }
                IconShadow = true;
                ExitSearch();
            }));
        }

        // 诊断开关：拖拽落点 —— 文件夹排序 + 文件夹成员拖出到指定格位
        if (App.DropTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                var pageSize = Math.Max(1, _cols * _rows);
                LogLaunch($"[droptest] 起始 {DeckSignature()}");

                var folder = _slots.FirstOrDefault(x => x.Kind == "folder");
                var target = _slots.FirstOrDefault(x => x.Kind == "folder" && !ReferenceEquals(x, folder))
                             ?? _slots.FirstOrDefault(x => x.Kind != "folder" && x.Kind != "hole");
                if (folder is null || target is null)
                {
                    LogLaunch("!! --droptest 条件不足（缺少文件夹或目标格位）");
                    return;
                }

                var dest = _slots.IndexOf(target);
                var ok = PlaceEntryAt(folder, dest, fromSlots: true);
                RefreshAfterStructureChange();
                LogLaunch($"[droptest] 文件夹 '{folder.Name}' 落到 '{target.Name}' 的格位 idx={dest} ok={ok}");
                LogLaunch($"[droptest] 排序后 {DeckSignature()}");

                // D-01 回归：拖到右侧相邻格必须改变位置（旧实现净效果为原位不动）
                var folderAdj = _slots.FirstOrDefault(x => x.Kind == "folder");
                if (folderAdj is not null)
                {
                    var fi = _slots.IndexOf(folderAdj);
                    var adjDest = fi + 1;
                    if (adjDest < _slots.Count && adjDest / pageSize == fi / pageSize)
                    {
                        var ok3 = PlaceEntryAt(folderAdj, adjDest, fromSlots: true);
                        RefreshAfterStructureChange();
                        var moved = _slots.IndexOf(folderAdj) != fi;
                        LogLaunch($"[droptest] D-01 相邻格 {fi}→+1 ok={ok3} 位置变化={moved}（期望 True）");
                    }
                    else
                    {
                        LogLaunch("[droptest] D-01 无同页右侧相邻格，跳过");
                    }
                }

                var withMembers = _slots.FirstOrDefault(x => x.Kind == "folder" && x.MemberCount > 1);
                if (withMembers?.Members is not { Count: > 1 })
                {
                    LogLaunch("!! --droptest 没有可测试的文件夹成员");
                    return;
                }
                var member = withMembers.Members[0];
                var folderSlot = _slots.IndexOf(withMembers);
                var destSlot = folderSlot / pageSize * pageSize + 2; // 本页第 3 格
                withMembers.Members.Remove(member);
                withMembers.RefreshFolderVisual();
                SearchIndex.Invalidate(withMembers);
                var ok2 = PlaceEntryAt(member, destSlot, fromSlots: false);
                RefreshAfterStructureChange();
                LogLaunch($"[droptest] 成员 '{member.Name}' 拖出到格位 {destSlot} ok={ok2}（不再固定跟在文件夹后面）");
                LogLaunch($"[droptest] 拖出后 {DeckSignature()}");
            }));
        }

        // 诊断开关：应用拖到文件夹 —— 图块中心与格子空隙两处都应解析成目标文件夹
        if (App.MergeTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                var pageSize = Math.Max(1, _cols * _rows);
                var folder = _slots.FirstOrDefault(x => x.Kind == "folder" && x.MemberCount > 0);
                var app = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp");
                if (folder is null || app is null)
                {
                    LogLaunch("!! --mergetest 缺少文件夹或应用");
                    return;
                }
                var folderIdx = _slots.IndexOf(folder);
                var page = folderIdx / pageSize;
                if (page != _currentPage)
                {
                    _currentPage = Math.Clamp(page, 0, Math.Max(0, _pageCount - 1));
                    ResetPagesInstant();
                    UpdateLayout();
                }

                var tile = GetTileFor(folder);
                if (tile is null || tile.ActualWidth <= 0)
                {
                    LogLaunch("!! --mergetest 文件夹图块未生成");
                    return;
                }
                var center = tile.TransformToAncestor(PageHost).Transform(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2));
                var gap = Math.Max(1, (CellW - tile.ActualWidth) / 2);
                var gapPt = new System.Windows.Point(center.X + tile.ActualWidth / 2 + gap / 2, center.Y);

                var hitCenter = ResolveDropTarget(center, app, null);
                var hitGap = ResolveDropTarget(gapPt, app, null);
                LogLaunch($"[mergetest] 文件夹 '{folder.Name}'（{folder.MemberCount} 项）← 应用 '{app.Name}'");
                LogLaunch($"[mergetest] 图块中心 → {hitCenter?.Name ?? "null"} 是文件夹={hitCenter?.Kind == "folder"}（期望 True）");
                LogLaunch($"[mergetest] 格子空隙 → {hitGap?.Name ?? "null"} 是文件夹={hitGap?.Kind == "folder"}（期望 True）");

                if (hitCenter?.Kind == "folder" && hitGap?.Kind == "folder")
                {
                    var before = folder.MemberCount;
                    AddToFolder(folder, app);
                    LogLaunch($"[mergetest] 实际并入：成员 {before}→{folder.MemberCount}（期望 +1）");
                }
            }));
        }

        // 诊断开关：v2.0.4 三条缺陷回归（BUG-004 页结构还原 / BUG-005 悬浮数量 / BUG-006 补位动效）
        if (App.V204Test) RunV204Test();

        // 诊断开关：v1.8 拖拽跨页边缘翻页自检
        if (App.EdgeTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
            {
                await Task.Delay(700);
                var app = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp");
                if (app is null || _pageCount < 2)
                {
                    LogLaunch($"!! --edgetest 需要 ≥2 页且有应用（pageCount={_pageCount}, slots={_slots.Count}）");
                    return;
                }
                var w = Root.ActualWidth;
                var mid = new System.Windows.Point(w / 2, Root.ActualHeight / 2);
                var edgeR = new System.Windows.Point(w - 8, Root.ActualHeight / 2);
                var edgeL = new System.Windows.Point(8, Root.ActualHeight / 2);

                LogLaunch($"[edgetest] Root {w:F0}×{Root.ActualHeight:F0}，{_pageCount} 页，当前 {_currentPage + 1}");
                _testFreezeMouse = true;
                _pressEntry = app;
                _pressTile = GetTileFor(app) as FrameworkElement;
                BeginItemDrag(mid);

                // v3.0.4（规则 R11/R12）：核心是"停住不动也能翻页 + 连续翻页"。
                // 这里只手动把指针放到边缘建立"进入"，之后不再发送 MouseMove，纯靠 40ms 心跳推进。
                var page0 = _currentPage;
                _pendingRootPt = edgeR;
                TryEdgeFlip(edgeR, "mouse"); // 刚进区：只启动计时，不翻
                var noFlipOnEnter = _currentPage == page0;
                LogLaunch($"[edgetest] ①刚进右边缘（0ms）：page={_currentPage + 1}（应不变）"
                    + $" → {(noFlipOnEnter ? "PASS" : "FAIL")}");

                // ② 停住 400ms 不再发 MouseMove —— 心跳自驱应在 ~340ms 翻一页（R11）
                await Task.Delay(400);
                var afterHold = _currentPage;
                var heartbeatFlipped = afterHold > page0;
                LogLaunch($"[edgetest] ②停住 400ms（无 MouseMove，靠心跳）：page={afterHold + 1}（期望 >{page0 + 1}）"
                    + $" → {(heartbeatFlipped ? "PASS" : "FAIL")}");

                // ③ 继续停住 1.2s —— 连续翻页 2~3 页（R12），超过 3 页视为翻过头
                var beforeHold = _currentPage;
                await Task.Delay(1200);
                var flippedCount = _currentPage - beforeHold;
                var continuousOk = flippedCount >= 1 && flippedCount <= 3;
                LogLaunch($"[edgetest] ③持续停右边缘 1.2s：翻 {flippedCount} 页（期望 1~3，冷却 {EdgeFlipCooldownMs}ms）"
                    + $" → {(continuousOk ? "PASS" : "FAIL")}");

                // ④ 离开边缘：心跳推进清零（_pendingRootPt 移回中间，不再手动调）
                _pendingRootPt = mid;
                await Task.Delay(80);
                var rearmed = !_edgeInside && EdgeHintRight.Opacity <= 0.001;
                LogLaunch($"[edgetest] ④离开边缘 inside={_edgeInside} 光带灭={EdgeHintRight.Opacity <= 0.001}"
                    + $" → {(rearmed ? "PASS" : "FAIL")}");

                // ⑤ 再进入并停住 400ms —— 重新蓄力后再翻一页
                var pageBefore5 = _currentPage;
                _pendingRootPt = edgeR;
                TryEdgeFlip(edgeR, "mouse");
                await Task.Delay(400);
                var reenterFlipped = _currentPage > pageBefore5;
                LogLaunch($"[edgetest] ⑤再进入停住 400ms：page={_currentPage + 1}（期望 >{pageBefore5 + 1}）"
                    + $" → {(reenterFlipped ? "PASS" : "FAIL")}");

                // ⑥ 左边缘停住 400ms —— 回退一页
                _pendingRootPt = mid;
                await Task.Delay(80);
                var pageBefore6 = _currentPage;
                _pendingRootPt = edgeL;
                TryEdgeFlip(edgeL, "mouse");
                await Task.Delay(400);
                var leftFlipped = _currentPage < pageBefore6;
                LogLaunch($"[edgetest] ⑥左边缘停住 400ms：page={_currentPage + 1}（期望 <{pageBefore6 + 1}）"
                    + $" → {(leftFlipped ? "PASS" : "FAIL")}");
                await Task.Delay(120);

                // ⑦ 离开后光带收起
                _pendingRootPt = mid;
                await Task.Delay(80);
                var hintOff = EdgeHintLeft.Opacity <= 0.001 && EdgeHintRight.Opacity <= 0.001;
                LogLaunch($"[edgetest] ⑦蓄力光带收起={hintOff}（离开后应熄灭）→ {(hintOff ? "PASS" : "FAIL")}");

                LogLaunch($"[edgetest] 收尾 _dragging={_dragging} page={_currentPage + 1}");
                _dragging = false;
                _dragFromFolder = false;
                ReleaseDragCapture();
                DragLayer.Visibility = Visibility.Collapsed;
                EndAnimDegraded(Ghost);
                if (_pressTile is not null) ResetTileVisual(_pressTile);
                _pressEntry = null;
                _pressTile = null;
                _testFreezeMouse = false;

                // ⑤ 在末页继续往右拖会新建一页（BUG-074 的建页逻辑），测完必须收掉，
                // 否则空页会留在内存里，用户下次唤起会多出一个空页。
                TrimTrailingEmptyPages();
                GoToPage(0, animate: false);
                LogLaunch($"[edgetest] 已恢复：{_pageCount} 页，回第 1 页");
            }));
        }

        // 诊断开关：布局规范 v1.2 —— 13 分辨率验收表逐行断言 + 三个强等式（纯函数，无需窗口就绪）
        if (App.LayoutTest) RunLayoutTest();

        // 诊断开关：v1.9 帧率拆解 —— 逐项关掉可疑开销，看哪个决定了帧率上限
        if (App.FpsTest) RunFpsTest();

        // 诊断开关：v1.9.3 拖拽建页 / 超容量接住 / 空页回收自检（快照后恢复，不改真实布局）
        if (App.PageTest) RunPageTest();

        // 诊断开关：v2.0 T1 可打断翻页自检（三槽一致性 / 中途改目标 / 中途反向 / 边界回弹）
        if (App.FlipTest) RunFlipTest();

        // 诊断开关：v2.0.2 背板参数对比图（旧/新/叠加遮罩/抓屏对照）
        if (App.BgTest) RunBackdropTest();

        // 诊断开关：v2.0.3 标签字号三档对比图（12 / 16 / 18）
        if (App.FontTest) RunFontTest();

        // 诊断开关：v1.9.4 拖拽落点分区 / 原位置隐身 / 合成预览自检
        if (App.ZoneTest) RunDragZoneTest();

        // 诊断开关：v1.8 长按/展开动效/拖拽让位自检
        if (App.UxTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(async () =>
            {
                await Task.Delay(700);
                LogLaunch($"[uxtest] 窗口 {ActualWidth:F0}×{ActualHeight:F0}，"
                    + $"PageHost {PageHost.ActualWidth:F0}×{PageHost.ActualHeight:F0}（期望宽度≈屏宽）");
                LogLaunch($"[uxtest] 网格块 {GridBlockW:F0}×{GridBlockH:F0}，"
                    + $"左右留白 {((PageHost.ActualWidth - GridBlockW) / 2):F0}px（应两侧相等）");

                // ① 文件夹展开动效：原点 / 缩放终态 / 成员交错 / 收起复位
                var folder = _slots.FirstOrDefault(x => x.Kind == "folder");
                if (folder is not null && GetTileFor(folder) is FrameworkElement ftile && ftile.ActualWidth > 0)
                {
                    var iconCenter = ftile.TransformToAncestor(Root).Transform(
                        new System.Windows.Point(ftile.ActualWidth / 2, ftile.ActualHeight / 2));
                    OpenFolder(folder, ftile);
                    await Task.Delay(140); // 展开动画在 Loaded 优先级启动，等它量好原点
                    UpdateLayout();
                    CaptureRoot("uxtest-1-open-mid.png");
                    var cardTop = FolderCard.TransformToAncestor(Root).Transform(new System.Windows.Point(0, 0));
                    var expectX = (iconCenter.X - cardTop.X) / FolderCard.ActualWidth;
                    var expectY = (iconCenter.Y - cardTop.Y) / FolderCard.ActualHeight;
                    var o = FolderCard.RenderTransformOrigin;
                    LogLaunch($"[uxtest] 展开原点 ({o.X:F3},{o.Y:F3})，期望 ({expectX:F3},{expectY:F3})，"
                        + $"偏差 {Math.Abs(o.X - expectX) + Math.Abs(o.Y - expectY):F3}（期望 <0.01）");
                    LogLaunch($"[uxtest] 卡片 {FolderCard.ActualWidth:F0}×{FolderCard.ActualHeight:F0}，"
                        + $"成员 {folder.MemberCount}，生成成员图块 {FolderMemberTiles().Count()}");
                    await Task.Delay(450);
                    var st = FolderCard.RenderTransform as ScaleTransform;
                    LogLaunch($"[uxtest] 450ms 后卡片 scale {st?.ScaleX ?? double.NaN:F2}（期望 1.00）、"
                        + $"opacity {FolderCard.Opacity:F2}、标题 {FolderTitleHost.Opacity:F2}、"
                        + $"成员透明 {FolderMemberTiles().Select(t => t.Opacity).DefaultIfEmpty(-1).Max():F2}（期望 1.00）");
                    CaptureRoot("uxtest-2-open-end.png");
                    CloseFolder();
                    await Task.Delay(280);
                    LogLaunch($"[uxtest] 收起后 overlay={FolderOverlay.Visibility}（期望 Collapsed）、"
                        + $"卡片 opacity {FolderCard.Opacity:F2}、来源图标 scale "
                        + $"{(TileVisuals.TryGetValue(ftile, out var fv) ? fv.Scale.ScaleX : double.NaN):F2}/opacity {ftile.Opacity:F2}（期望 1.00）");
                }
                else
                {
                    LogLaunch("!! [uxtest] 没有文件夹，跳过展开动效检查");
                }

                // ② 拖拽实时让位：模拟拖到最后格，检查受影响图块数与落库结果一致
                var pageSize = Math.Max(1, _cols * _rows);
                var items = PageSlice(_currentPage);
                var dragged = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp");
                var fromIdx = items.IndexOf(dragged!);
                if (dragged is not null && fromIdx >= 0 && items.Count > 2)
                {
                    var blockW = double.IsNaN(GridBlockW) ? _cols * CellW : GridBlockW;
                    var blockH = double.IsNaN(GridBlockH) ? _rows * CellH : GridBlockH;
                    var originX = (PageHost.ActualWidth - blockW) / 2;
                    var originY = (PageHost.ActualHeight - blockH) / 2;
                    var pageCountHere = Math.Min(items.Count, pageSize);
                    var destIdx = Math.Min(pageCountHere - 1, fromIdx + 3); // 向右跨 3 格
                    var pt = new System.Windows.Point(
                        originX + (destIdx % _cols + 0.5) * CellW,
                        originY + (destIdx / _cols + 0.5) * CellH);

                    _testFreezeMouse = true;
                    _dragging = true;
                    _pressEntry = dragged;
                    _pressTile = GetTileFor(dragged) as FrameworkElement;
                    // v2.2.0：拖拽中网格冻结（不再有实时让位），这里只判"没有位移"
                    await Task.Delay(230);
                    CaptureRoot("uxtest-3-reflow.png");

                    var moved = 0;
                    var detail = new List<string>();
                    foreach (var (slot, tile) in PageTiles(ActivePage).ToList())
                    {
                        if (slot.Current is not { } e || ReferenceEquals(e, dragged)) continue;
                        if (e.Kind == "hole") continue; // 空洞格位不可见，不计入
                        if (!TileVisuals.TryGetValue(tile, out var v)) continue;
                        if (Math.Abs(v.Shift.X) < 0.5 && Math.Abs(v.Shift.Y) < 0.5) continue;
                        moved++;
                        detail.Add($"{e.Name}({v.Shift.X:F0},{v.Shift.Y:F0})");
                    }
                    LogLaunch($"[uxtest] 拖拽冻结：'{dragged.Name}' 朝 {fromIdx}→{destIdx} 拖，"
                        + $"受影响图块 {moved}（期望 0 = 拖动中网格不动）"
                        + $"{(detail.Count > 0 ? "：" + string.Join(" ", detail.Take(4)) : "")}");

                    _dragging = false;
                    ClearReflow(immediate: true);
                    PlaceEntryAt(dragged, _currentPage * pageSize + destIdx, fromSlots: true);
                    var landed = PageSlice(_currentPage).IndexOf(dragged);
                    LogLaunch($"[uxtest] 落库后 '{dragged.Name}' 位于页内 {landed}（期望 {destIdx}，与让位预览一致）");
                    RefreshAfterStructureChange();
                    _pressEntry = null;
                    _pressTile = null;
                }
                else
                {
                    LogLaunch("!! [uxtest] 条目不足，跳过让位检查");
                }

                // ③ 悬停 600ms 自动展开文件夹 → 拖离 300ms 自动收起
                var folder2 = _slots.FirstOrDefault(x => x.Kind == "folder");
                var dragApp = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp");
                if (folder2 is not null && dragApp is not null && GetTileFor(folder2) is FrameworkElement ft2
                    && ft2.ActualWidth > 0 && !ReferenceEquals(folder2, dragApp))
                {
                    var center = ft2.TransformToAncestor(PageHost).Transform(
                        new System.Windows.Point(ft2.ActualWidth / 2, ft2.ActualHeight / 2));
                    _dragging = true;
                    _pressEntry = dragApp;
                    _pressTile = GetTileFor(dragApp) as FrameworkElement;
                    UpdateHover(center);
                    await Task.Delay(850);
                    LogLaunch($"[uxtest] 悬停 600ms 自动展开：_openFolder={_openFolder?.Name ?? "null"}、"
                        + $"_autoOpenFolder={_autoOpenFolder?.Name ?? "null"}（期望均为 '{folder2.Name}'）");
                    CaptureRoot("uxtest-4-autohover.png");

                    var outside = new System.Windows.Point(FolderCard.ActualWidth + 260, FolderCard.ActualHeight + 260);
                    MaintainAutoOpenedFolder(outside, outside);
                    await Task.Delay(820); // 越过 700ms 挪入缓冲（真实场景靠持续的 MouseMove 复判）
                    MaintainAutoOpenedFolder(outside, outside);
                    await Task.Delay(450);
                    LogLaunch($"[uxtest] 拖离 300ms 后：_openFolder={_openFolder?.Name ?? "null"}、"
                        + $"_autoOpenFolder={_autoOpenFolder?.Name ?? "null"}（期望均为 null）");
                    _dragging = false;
                    _pressEntry = null;
                    _pressTile = null;
                    CloseFolder();
                    await Task.Delay(220);
                }
                else
                {
                    LogLaunch("!! [uxtest] 缺少文件夹/应用，跳过悬停自动展开检查");
                }

                LogLaunch("[uxtest] 自检结束");
            }));
        }

        // 诊断开关：图块右键菜单 —— 命中测试 + 菜单项内容
        if (App.MenuTest)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(async () =>
            {
                await Task.Delay(1200); // 等首屏布局完成后再测命中
                var entry = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp");
                if (entry is null)
                {
                    LogLaunch("!! --menutest 没有可测条目");
                    return;
                }
                var tile = GetTileFor(entry) as FrameworkElement;
                if (tile is null || tile.ActualWidth <= 0)
                {
                    LogLaunch("!! --menutest 图块未生成");
                    return;
                }
                // 用另一个条目当"拖拽源"：拿自己测会被排除，测不出真实落点
                var other = _slots.FirstOrDefault(x => x.Kind is "win32" or "uwp" && !ReferenceEquals(x, entry));
                var center = tile.TransformToAncestor(PageHost).Transform(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2));
                var hit = other is null ? null : ResolveDropTarget(center, other, null);
                LogLaunch($"[menutest] 图块 {tile.ActualWidth:F0}×{tile.ActualHeight:F0} 中心命中 → {hit?.Name ?? "null"}"
                    + $"（期望 {entry.Name}）");

                var ptInRoot = tile.TransformToAncestor(Root).Transform(
                    new System.Windows.Point(tile.ActualWidth / 2, tile.ActualHeight / 2 - 20));
                ShowTileMenu(entry, ptInRoot);
                LogLaunch($"[menutest] 菜单已显示 visible={MenuLayer.Visibility}，项："
                    + $"{MenuOpenItem.Content} | {MenuLocateItem.Content}(enabled={MenuLocateItem.IsEnabled}) | {MenuRemoveItem.Content}");
            }));
        }

        // 诊断开关：模拟点击匹配项，验证启动链路
        if (!string.IsNullOrEmpty(App.LaunchTestName))
        {
            var hit = _all.FirstOrDefault(x =>
                x.Name.Contains(App.LaunchTestName, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                LogLaunch($"!! --launch={App.LaunchTestName} 未匹配到条目");
            }
            else
            {
                LaunchItem(hit);
            }
        }

        // 诊断开关：进入搜索模式并填入查询词（FR-50 截图验证）
        if (!string.IsNullOrEmpty(App.SearchTestSpec))
        {
            _searchMode = true;
            SearchBox.Visibility = Visibility.Visible;
            SearchInput.Text = App.SearchTestSpec;
            SearchPlaceholder.Visibility = Visibility.Collapsed;
            ApplySearchFilter();
        }

        // 诊断开关：自动打开设置窗口（FR-60 截图验证）
        if (App.SettingsTest)
        {
            (System.Windows.Application.Current as App)?.OpenSettings();
        }

        // 诊断开关：切一次背景档，验证"换档重建窗口"不会崩、且立即生效
        if (!string.IsNullOrEmpty(App.BackgroundSwitchTest) && !_bgSwitchTested)
        {
            _bgSwitchTested = true; // 新窗口会重新跑诊断，必须只切一次
            var target = App.BackgroundSwitchTest;
            LogLaunch($"[诊断] 背景换档测试 → {target}");
            Dispatcher.BeginInvoke(new Action(() =>
                (System.Windows.Application.Current as App)?.ApplyBackgroundMode(target)));
        }

        // 诊断开关：从隐藏表恢复匹配项（FR-60 恢复链路验证）
        if (!string.IsNullOrEmpty(App.RestoreTestName))
        {
            var hiddenSet = LayoutStore.LoadHidden();
            var hits = hiddenSet
                .Where(t => t.Contains(App.RestoreTestName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hits.Count == 0) LogLaunch($"!! --restore={App.RestoreTestName} 未命中隐藏表");
            else RestoreHiddenTargets(hits);
        }

        // 诊断开关：导出条目清单
        if (App.DumpMode)
        {
            try
            {
                var dir = AppPaths.Root;
                File.WriteAllLines(Path.Combine(dir, "items.txt"),
                    _all.Select(x => $"{x.Kind}\t{x.Name}\t{x.Target}"));
                LogLaunch($"已导出 {_all.Count} 条到 items.txt");
            }
            catch (Exception ex)
            {
                LogLaunch("导出失败: " + ex.Message);
            }
        }

        // 诊断开关：进入文件夹重命名并提交（验证编辑态不会被立即收起、名称能落盘）
        if (!string.IsNullOrEmpty(App.RenameTestName) && _openFolder is { } renFolder)
        {
            var original = renFolder.Name;
            var target = App.RenameTestName;
            BeginRename();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                LogLaunch($"   [诊断] 编辑态可见={FolderTitleBox.Visibility} 有键盘焦点={FolderTitleBox.IsKeyboardFocused} 原名='{original}'");
                FolderTitleBox.Text = target;
                CommitRename();
                var saved = LayoutStore.LoadFolders().Any(f => f.Name == target);
                LogLaunch($"   [诊断] 提交后 folder='{renFolder.Name}' 编辑态={_renaming} 已落盘={saved}");
                // 诊断不留痕：改回原名
                BeginRename();
                FolderTitleBox.Text = original;
                CommitRename();
                LogLaunch($"   [诊断] 已还原 '{original}'（落盘={LayoutStore.LoadFolders().Any(f => f.Name == original)}）");
            }));
        }

        // 诊断开关：整窗离屏渲染成 PNG 后退出（无人值守截图）
        if (!string.IsNullOrEmpty(App.RenderTestPath))
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                await Task.Delay(700); // 等抖动/布局稳定
                try
                {
                    var w = Math.Max(1, (int)Math.Round(ActualWidth));
                    var h = Math.Max(1, (int)Math.Round(ActualHeight));
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        w, h, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(this);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = File.Create(App.RenderTestPath);
                    enc.Save(fs);
                    LogLaunch($"[诊断] 已渲染 {App.RenderTestPath}（{w}×{h}）");
                }
                catch (Exception ex)
                {
                    LogLaunch("!! [诊断] 渲染失败: " + ex);
                }
                (System.Windows.Application.Current as App)?.ExitApp();
            }));
        }
#endif
    }

    // ---------------- FR-11 差量扫描 + FR-12 失效清理 ----------------

    /// <summary>展开所有叶子条目（含文件夹成员）</summary>
    private IEnumerable<AppEntry> EnumerateLeaves()
    {
        foreach (var e in _all)
        {
            if (e.Kind == "folder" && e.Members is not null)
            {
                foreach (var m in e.Members) yield return m;
            }
            else
            {
                yield return e;
            }
        }
    }

    /// <summary>从网格移除一个叶子条目；若在文件夹内则先移出，成员 ≤1 自动解散</summary>
    private void RemoveLeaf(AppEntry leaf)
    {
        var folder = _all.FirstOrDefault(f => f.Kind == "folder" && f.Members?.Contains(leaf) == true);
        if (folder is not null)
        {
            folder.Members!.Remove(leaf);
            folder.RefreshFolderVisual();
            if (_openFolder == folder) FolderMembers.Items.Refresh();
            if (folder.Members!.Count <= 1)
            {
                DissolveFolder(folder, closeOverlay: false);
            }
            return;
        }
        _all.Remove(leaf);
    }

    /// <summary>FR-11/FR-12：差量扫描 —— 新装应用追加到网格末尾，目标丢失的条目移除</summary>
    public async Task DiffScanAsync(string reason)
    {
        if (_isScanning) return;
        _isScanning = true;
        var sw = Stopwatch.StartNew();

        // BUG-021：差量扫描同样整段 try/finally，异常不会把 _isScanning 卡在 true
        try
        {
            var scan = await ScanWithRetryAsync();
            if (scan is null)
            {
                LogLaunch($"!! [差量] 扫描失败（{reason}）：两次尝试均失败，保留现有网格");
                return;
            }
            _failedSources = scan.FailedSources; // BUG-038
            var fresh = scan.Entries;
            SaveSourceMap(fresh);                // v2.6.0：来源标签映射（差量也刷新）
            var scanMs = sw.ElapsedMilliseconds; // 只统计扫描本身，不含后续图标提取

            // 隐藏豁免：已隐藏的应用不复活
            var hidden = LayoutStore.LoadHidden();
            fresh.RemoveAll(x => hidden.Contains(x.Target));

            // v3.0.0（需求②）：手动项必须并进 fresh ——
            // 下面的 stale = shown - freshByTarget，漏了它们就会被判成"已卸载"而 RemoveLeaf（用户看到"我加的东西自己没了"）
            _customApps = CustomApps.Load(AppPaths.Root, out _);
            fresh = CustomApps.Merge(fresh, _customApps);
            SaveSourceMap(fresh);

        // 以 Target 去重（同一应用系统级/用户级两份快捷方式只收一条）
        var freshByTarget = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in fresh)
        {
            if (e.Target.Length > 0) freshByTarget.TryAdd(e.Target, e);
        }

        var shown = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var leaf in EnumerateLeaves())
        {
            if (leaf.Target.Length > 0) shown.TryAdd(leaf.Target, leaf);
        }

        // FR-12：目标已卸载/移动 → 移除（含文件夹成员，成员 ≤1 解散）
        var stale = shown.Keys.Where(t => !freshByTarget.ContainsKey(t)).ToList();
        LogLaunch($"[差量] fresh={freshByTarget.Count} shown={shown.Count} stale候选={stale.Count}"
            + (stale.Count > 0 ? "：" + string.Join(",", stale.Take(5)) : ""));
        if (App.DumpMode)
        {
            try
            {
                var dir = AppPaths.Root;
                File.WriteAllLines(Path.Combine(dir, "fresh.txt"),
                    freshByTarget.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            }
            catch { /* ignore */ }
        }
        foreach (var t in stale)
        {
            if (shown.TryGetValue(t, out var leaf)) RemoveLeaf(leaf);
        }

        // FR-11：新装应用 → 追加到网格末尾（保持排序语义：新条目不重排现有位置）
        var added = new List<AppEntry>();
        foreach (var (target, src) in freshByTarget)
        {
            if (shown.ContainsKey(target)) continue;
            _all.Add(src);
            added.Add(src);
        }

        _lastScanAt = DateTime.Now;
        SyncSlots(); // 失效条目原地留空位，新条目填空位/追加，不移动其它图标
        if (stale.Count > 0 || added.Count > 0)
        {
            SaveFoldersFromGrid();
            ComputeLayout(force: true);
        }
        StatusTail = $"差量 +{added.Count}/-{stale.Count} · {reason} {sw.ElapsedMilliseconds}ms";
        RefreshStatus();
        RefreshCustomMissingState(); // v3.0.0：手动项失效状态随每次扫描刷新
        LogLaunch($"[差量] {reason}：新增 {added.Count}，移除 {stale.Count}，耗时 {sw.ElapsedMilliseconds}ms，共 {_all.Count} 条");

        // 新条目图标后台补齐（不阻塞）
        if (added.Count > 0 && !App.NoIconMode)
        {
            await Task.Run(() =>
            {
                foreach (var entry in added)
                {
                    var icon = entry.Kind == "uwp"
                        ? IconCache.GetCachedIcon(entry.Target)
                        : IconCache.GetIcon(entry.Target);
                    if (icon is null) continue;
                    Dispatcher.Invoke(() => entry.Icon = icon);
                }
            });
            RefreshStatus();
        }
            // BUG-016：自动收录数与扫描耗时
            StatsStore.RecordCaptured(added.Count);
            StatsStore.RecordScan(scanMs);
        }
        catch (Exception ex)
        {
            LogLaunch($"!! [差量] 未预期异常（{reason}）: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            _isScanning = false;
        }
    }
}
