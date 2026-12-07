using Microsoft.Win32;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Forms; // NotifyIcon / ContextMenuStrip
using LaunchDeck.Interop;
using LaunchDeck.Services;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace LaunchDeck;

public partial class App : Application
{
    // D-05：用 Local\（会话级）而不是 Global\（机器级）——远程桌面/多用户会话里
    // 启动不会把其他会话正在运行的实例顶掉。
    // v2.4.0：改名后互斥量与事件名同步换成 Yisun（老实例与新实例视为两个程序，不互相"吃"，属预期）。
    private const string MutexName = "Local\\Yisun.SingleInstance";
    /// <summary>BUG-006：第二实例通过命名事件通知首实例唤起网格</summary>
    private const string ShowEventName = "Local\\Yisun.ShowGrid";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Yisun";
    /// <summary>v2.4.0：老版本写在 HKCU\Run 的值名，迁移后清掉（否则指向已不存在的 LaunchDeck.exe）</summary>
    private const string LegacyRunValueName = "LaunchDeck";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private Thread? _showEventThread;
    private volatile bool _exiting;
    private NotifyIcon? _tray;
    private MainWindow? _window;
    private SettingsWindow? _settings;
    private bool _balloonShown;

    public static AppConfig Config { get; private set; } = new();
    /// <summary>背景档位：transparent / acrylic / solid / solidLight（FR-40；诊断参数可覆盖）</summary>
    public static string BackgroundMode { get; private set; } = "transparent";

    /// <summary>v2.0：背景材质来源
    /// snapshot（唤起前抓屏自模糊，v2.6.1 起为固定档）/ wallpaper（壁纸原图自模糊）/ system（DWM 亚克力）</summary>
    public static string BackdropSource
    {
        get
        {
            var v = Config.BackdropSource;
            if (string.Equals(v, "wallpaper", StringComparison.OrdinalIgnoreCase)) return "wallpaper";
            if (string.Equals(v, "snapshot", StringComparison.OrdinalIgnoreCase)) return "snapshot";
            return "system";
        }
    }

    /// <summary>文件夹展开视图网格边（3 = 九宫格 / 2 = 四宫格）；OpenFolder 与让位计算都读这里</summary>
    public static int FolderGridSide { get; set; } = 3;

    /// <summary>I-5：合并成文件夹后自动展开并聚焦命名框（设置项，默认开）</summary>

    public static bool BlankMode { get; private set; }
    public static bool SmallMode { get; private set; }
    /// <summary>FR-65：--fps 启动时状态栏常显实时合成帧率（1s 窗口均值）</summary>
    public static bool FpsProbe { get; private set; }
    /// <summary>诊断/偏好开关：--transparent 使用真透明分层窗口</summary>
    public static bool TransparentMode { get; private set; }
    public static bool NoIconMode { get; private set; }
    /// <summary>诊断开关：--launch=&lt;名称子串&gt; 扫描后直接启动匹配的第一项（冒烟测试用）</summary>
    public static string? LaunchTestName { get; private set; }
    /// <summary>诊断开关：--dump 扫描后导出条目清单到 items.txt</summary>
    public static bool DumpMode { get; private set; }
    /// <summary>诊断开关：--nohide 失焦不自动隐藏（截图/交互测试用）</summary>
    public static bool NoAutoHide { get; private set; }
    /// <summary>诊断开关：--wiggle 扫描完成后直接进入整理模式</summary>
    public static bool WiggleTest { get; private set; }
    /// <summary>诊断开关：--folder=A|B 扫描后把两个匹配项合并为文件夹</summary>
    public static string? FolderTestSpec { get; private set; }
    /// <summary>诊断开关：--open 合并测试文件夹后自动展开（配合 --folder）</summary>
    public static bool FolderOpenTest { get; private set; }
    /// <summary>诊断开关：--hide=&lt;名称子串&gt; 隐藏首个匹配条目</summary>
    public static string? HideTestName { get; private set; }
    /// <summary>诊断开关：--dumpbackdrop 把备好的模糊底图存到 %TEMP%\launchdeck-backdrop.png
    /// （真机验收「卡片玻璃透出的是不是在它背后那块底」时当基准图）</summary>
    public static bool DumpBackdrop { get; private set; }
    /// <summary>诊断开关：--rects 把当前页图块屏幕坐标写入日志</summary>
    public static bool RectsMode { get; private set; }
    /// <summary>诊断开关：--diff 启动后跑差量扫描而非全量扫描</summary>
    public static bool DiffStartup { get; private set; }
    /// <summary>诊断开关：--search=&lt;词&gt; 扫描后进入搜索模式填入该词</summary>
    public static string? SearchTestSpec { get; private set; }
    /// <summary>诊断开关（DEBUG）：--lang=en 强制界面语言，用来截图核验英文布局</summary>
    public static string? LangOverride { get; private set; }
    /// <summary>诊断开关：--settings 启动后自动打开设置窗口</summary>
    public static bool SettingsTest { get; private set; }
    /// <summary>诊断开关：--combotest 与 --settings 同用，自动展开「通用」页的热键下拉（截 Popup 皮肤用）</summary>
    public static bool ComboTest { get; private set; }
    /// <summary>诊断开关：--settingspage=&lt;0-6&gt; 打开设置后直接切到该页签（截图验证用）</summary>
    public static int SettingsPage { get; private set; } = -1;
    /// <summary>诊断开关：--settingsact=&lt;restoreone&gt; 打开设置后触发一次真实控件动作（无鼠标验收用）</summary>
    public static string? SettingsAct { get; private set; }
    /// <summary>诊断开关：--restore=&lt;目标子串&gt; 从隐藏表恢复匹配项并差量扫描</summary>
    public static string? RestoreTestName { get; private set; }
    /// <summary>诊断开关：--probe 命中测试可疑细线坐标</summary>
    public static bool ProbeTest { get; private set; }
    /// <summary>诊断开关：--layers=&lt;page|header|overlay|dots&gt; 隐藏该层</summary>
    public static string? LayerTest { get; private set; }
    /// <summary>诊断开关：--render=&lt;png&gt; 扫描后离屏渲染整窗到 PNG 并退出</summary>
    public static string? RenderTestPath { get; private set; }
    /// <summary>诊断开关：--rename=&lt;新名&gt; 展开文件夹后进入重命名并提交</summary>
    public static string? RenameTestName { get; private set; }
    /// <summary>诊断开关：--wheeltest 模拟横向滑动序列</summary>
    public static bool WheelTest { get; private set; }
    /// <summary>诊断开关：--dragtest 把首项移到第 2 页末尾</summary>
    public static bool DragTest { get; private set; }
    /// <summary>诊断开关：--bgswitch=&lt;mode&gt; 启动后切一次背景档（验证重建窗口链路）</summary>
    public static string? BackgroundSwitchTest { get; private set; }
    /// <summary>诊断开关：--searchperf 逐键模拟搜索并记录“按键→像素”耗时</summary>
    public static bool SearchPerfTest { get; private set; }
    /// <summary>诊断开关：--droptest 模拟“文件夹排序”与“成员拖出到指定格位”</summary>
    public static bool DropTest { get; private set; }
    /// <summary>诊断开关：验证"应用拖到文件夹"的落点判定（图块间隙容错）</summary>
    public static bool MergeTest { get; private set; }
    /// <summary>v2.0.4 自检：BUG-004 页结构还原 / BUG-005 文件夹悬浮无数量 / BUG-006 补齐位移动效</summary>
    public static bool V204Test { get; private set; }
    /// <summary>v2.4.0 自检：改名后旧数据迁移（--migratetest，全在 %TEMP% 里跑）</summary>
    public static bool MigrateTest { get; private set; }

    /// <summary>v2.5.1 自检：检查更新的三条路径（已最新 / 有新版本 / 超时）</summary>
    public static bool UpdateTest { get; private set; }
    /// <summary>v2.6.0 自检：布局上限矩阵 / 设置项迁移 / 应用来源开关 / 隐藏列表来源映射</summary>
    public static bool V260Test { get; private set; }

    /// <summary>v2.7.1（E-03）：内存自检（--memtest），静置秒数默认 30</summary>
    public static bool MemTest { get; private set; }
    public static int MemTestSettle { get; private set; } = 30;

    /// <summary>v2.8.0（A-16）：动效自检（--animetest）—— 时长/峰值/降级/无位图缓存</summary>
    public static bool AnimeTest { get; private set; }

    /// <summary>v2.9.0（I-07）：多语言自检（--langtest）—— key 对齐/占位符/英文无中文</summary>
    public static bool LangTest { get; private set; }

    /// <summary>v3.0.0：多屏目标屏判定自检（纯函数，不建窗口）</summary>
    public static bool ScreenTest { get; private set; }

    /// <summary>v3.0.0：自定义启动项 + 原生对话框 COM 链路自检（不建窗口）</summary>
    public static bool CustomTest { get; private set; }

    /// <summary>诊断：--updateurl=&lt;url&gt; 把「检查更新」指向本地桩，用来验收「有新版本」的界面态。
    /// 仅 Debug 编译会赋值，发布版恒为 null。</summary>
    public static string? UpdateApiOverride { get; private set; }
    /// <summary>v1.8：长按/展开动效/拖拽让位自检</summary>
    public static bool UxTest { get; private set; }
    /// <summary>v1.8：边缘翻页诊断</summary>
    public static bool EdgeTest { get; private set; }
    /// <summary>布局规范 v1.2：13 分辨率验收表 + 三个强等式自检</summary>
    public static bool LayoutTest { get; private set; }
    /// <summary>诊断开关：验证图块右键菜单（命中 + 菜单项）</summary>
    public static bool MenuTest { get; private set; }
    /// <summary>v1.9：逐项拆解合成帧率（定位"不跟手"的真实开销来源）</summary>
    public static bool FpsTest { get; private set; }
    /// <summary>v1.9.3：拖拽建页 / 超容量接住 / 空页回收自检</summary>
    public static bool PageTest { get; private set; }
    /// <summary>v1.9.4：拖拽落点分区（左/中/右）+ 原位置隐身 + 合成预览自检</summary>
    public static bool ZoneTest { get; private set; }

    /// <summary>v2.0 T1 自检：可打断翻页（单页/中途加目标/中途反向/边界回弹/槽位一致性）</summary>
    public static bool FlipTest { get; private set; }

    /// <summary>v2.0.2：背板参数自检 —— 生成"旧参数/新参数/叠加遮罩/抓屏对照"四张 PNG，供人工比对</summary>
    public static bool BgTest { get; private set; }
    /// <summary>--bgtest 的输出目录（缺省为进程工作目录）；--fonttest 复用同一参数</summary>
    public static string? BgTestOut { get; private set; }

    /// <summary>v2.0.3：标签字号自检 —— 同一界面按 12 / 16 / 18 三档字号各渲染一张，供人工挑选</summary>
    public static bool FontTest { get; private set; }

    /// <summary>NFR-11a：翻页场景基准（发布版可用）—— 连续翻页若干次，逐次落合成帧率，
    /// 供 QA 取"翻页 ≥3s"的有效样本，不用人工连续滑动</summary>
    public static bool FlipBench { get; private set; }

    /// <summary>BUG-004：本次是否为开机自启（静默启动，不抢前台、不弹气泡）</summary>
    public static bool IsAutoStartLaunch { get; private set; }

    private static string DataDir => AppPaths.Root;

    /// <summary>v2.4.0：本次启动的数据迁移结果（设置页「关于」里展示；正常迁移成功则不打扰用户）</summary>
    public static string? MigrateNote { get; private set; }

#if DEBUG
    /// <summary>自检类开关（需要独立互斥名，避免被正式实例"吃"掉）。
    /// 整段只在 Debug 编 —— 发布版连这些参数字符串都不该出现（v2.9.0 复核时查出过）。</summary>
    private static readonly string[] SelfTestArgs =
    {
        "--bgtest", "--fonttest", "--v204test", "--uxtest", "--edgetest", "--layouttest",
        "--migratetest",
        "--updatetest",
        "--v260test",
        "--memtest",
        "--animetest",
        "--langtest",
        "--screentest", "--customtest",
        "--menutest", "--fpstest", "--pagetest", "--zonetest", "--fliptest", "--searchperf",
        "--droptest", "--mergetest", "--dragtest", "--wheeltest", "--wiggle", "--probe",
        "--combotest",
        "--diag"   // 纯"另开一个实例"开关：不改任何行为，只为了在正式实例运行时做肉眼验收
    };

    private static bool IsSelfTestArg(string a) =>
        SelfTestArgs.Any(f => a.Equals(f, StringComparison.OrdinalIgnoreCase))
        // 带值的诊断开关（--updateurl=...）也要走独立互斥名，否则会被正在运行的正式实例吃掉
        || a.StartsWith("--updateurl=", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--memtest=", StringComparison.OrdinalIgnoreCase)   // BUG-22：--memtest=15 曾被吞
        || a.StartsWith("--animetest=", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--settingspage=", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--settingsact=", StringComparison.OrdinalIgnoreCase);
#else
    /// <summary>发布版没有任何诊断实例：所有参数一律走正式单实例逻辑</summary>
    private static bool IsSelfTestArg(string a) => false;
#endif

    protected override void OnStartup(StartupEventArgs e)
    {
        // v2.0.2：诊断实例（--bgtest）走独立的互斥/事件名 —— 否则会被正在运行的正式实例
        // 当成"第二次启动"，直接唤起网格后退出，自检根本跑不起来。
        // v2.1.3：自检类开关统一并进来（原来只认 bgtest/fonttest，--v204test 在正式实例
        // 运行期间会静默退出，自检结果一行都不写，排查时极易误判成"自检没跑"）。
        var diag = e.Args.Any(IsSelfTestArg);
        var mutexName = diag ? MutexName + ".diag" : MutexName;
        var showEventName = diag ? ShowEventName + ".diag" : ShowEventName;

        _mutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            // BUG-006：已有实例 → 通知它唤起网格后退出，用户不再"以为打不开"
            try
            {
                if (EventWaitHandle.TryOpenExisting(showEventName, out var existing))
                {
                    existing.Set();
                    existing.Dispose();
                }
            }
            catch
            {
                // 通知失败时仍退出（至少不产生第二个实例）
            }
            Shutdown();
            return;
        }

        // BUG-006：首实例监听命名事件，第二实例触发时唤起网格
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        _showEventThread = new Thread(() =>
        {
            while (!_exiting)
            {
                try
                {
                    if (!_showEvent.WaitOne(500)) continue;
                    if (_exiting) break;
                    Dispatcher.BeginInvoke(new Action(() => _window?.ToggleGrid()));
                }
                catch
                {
                    // 退出期间事件已释放：结束监听
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "Yisun.ShowEvent"
        };
        _showEventThread.Start();

        DispatcherUnhandledException += (_, args) => HandleUnhandled(args);        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) WriteCrashFile(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashFile(args.Exception);
            args.SetObserved();
        };

        ParseArguments(e.Args);

        // v2.4.0：迁移自检（临时目录）—— 必须排在真实迁移之前，否则会先搬真实数据
        if (MigrateTest)
        {
            RunMigrateTest();
            Shutdown();
            return;
        }

        // v2.5.1：检查更新自检（本地桩 + 一次真实请求）。
        // 必须丢到线程池跑：本方法在 UI 线程同步等待，若在 UI 线程起 await，
        // 续体会往已被阻塞的 Dispatcher 排队 → 自检永远不返回、也写不出日志。
        if (UpdateTest)
        {
            Task.Run(RunUpdateTestAsync).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

#if DEBUG
        // v2.6.0：布局上限 / 设置迁移 / 来源开关自检（纯逻辑，不建窗口）
        if (V260Test)
        {
            RunV260Test();
            Shutdown();
            return;
        }

        // v2.9.0（I-07）：多语言自检（纯字典，不建窗口）
        if (LangTest)
        {
            RunLangTest();
            Shutdown();
            return;
        }

        // v3.0.0：多屏目标屏判定 / 自定义启动项自检（都不建窗口，不碰用户数据）
        if (ScreenTest || CustomTest)
        {
            RunV300Tests(ScreenTest, CustomTest);
            Shutdown();
            return;
        }
#endif

        // v2.4.0：改名后首次启动把老数据（布局/文件夹/隐藏表/配置/图标缓存）整目录搬过来。
        // 必须在任何 Store 读取之前执行；互斥量已持有，不会两个实例同时搬。
        var migrateOutcome = AppPaths.Migrate(out var migrateDetail);
        if (migrateOutcome != AppPaths.MigrateOutcome.NotNeeded)
        {
            Log($"[迁移] {migrateDetail}");
            // 失败才打扰用户（设置页「关于」里展示）；正常迁移/无旧数据都不提示
            if (migrateOutcome == AppPaths.MigrateOutcome.Failed) MigrateNote = migrateDetail;
        }

        // FR-60：config.json 加载；损坏自动备份重建（EX-07）
        Config = ConfigStore.Load(out var corrupted);

        // v2.9.0（I-05）：界面语言要在建任何窗口之前定下来，否则窗口会先按中文布局一次再重刷。
        // 老配置没有这个字段 → "system"，跟随系统，不弹窗、不改任何其他设置。
#if DEBUG
        Loc.Init(LangOverride ?? Config.Language);
#else
        Loc.Init(Config.Language);
#endif
        Log($"[i18n] 界面语言：选择 {Config.Language ?? "(空)"} / 生效 {Loc.Current}");
        // v2.6.0（方案 §3/§5）：删掉的控件对应字段保留不删、静默迁移默认值，
        // 避免老用户升级后配置错乱（详见 MigrateConfigV260）
        MigrateConfigV260();

        // v1.9.5：文件夹网格边（3 = 九宫格默认 / 2 = 四宫格），非法值回落 3
        FolderGridSide = Config.FolderGridSide == 2 ? 2 : 3;

        // v2.4.0：改名收尾 —— 老版本 HKCU\Run 里的 "LaunchDeck" 指向已不存在的 exe，清掉；
        // 用户开着自启的，按新名字 + 当前 exe 路径校准，升级/挪目录后仍然开机自启。
        SyncAutoStartValue();

        base.OnStartup(e);

        // BUG-010：Windows 10 无 SystemBackdrop 亚克力 → 半透明档；DWM 合成关闭 → 纯色档
        // FR-61/EX-61：回退链必须记日志（bg_fallback：期望档/实际档/原因），不弹窗不裸崩
        var mode = TransparentMode ? "transparent" : ResolveBackgroundMode(Config.BackgroundMode);
        BackgroundMode = mode;

        _window = new MainWindow { AllowsTransparency = BackgroundMode == "transparent" };

        if (IsAutoStartLaunch)
        {
            // BUG-004：自启只建句柄（注册热键）不显示，绝不抢前台
            _window.EnsureCreated();
        }
        else
        {
            _window.ShowGrid();   // 先 Show，SourceInitialized 里才知道热键注册结果
        }
        SetupTray(silent: IsAutoStartLaunch);

#if DEBUG
        // v2.7.0：--settingspage=N 直接打开设置页并定位到第 N 页（截验收图用；
        // 原来该参数只在用户手动点开设置后才生效，自动化截图根本等不到那一刻）
        if (SettingsPage >= 0)
        {
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            t.Tick += (_, _) => { t.Stop(); OpenSettings(); };
            t.Start();
        }

        // v2.7.1（E-03）：内存自检在真实窗口上跑（唤起/隐藏两采样点 + 唤起延迟）
        if (MemTest)
        {
            _ = _window.RunMemTestAsync(MemTestSettle);
        }

        // v2.8.0（A-16）：动效自检（时长/峰值/降级/无位图缓存 + 挂载耗时）
        if (AnimeTest)
        {
            _ = _window.RunAnimeTestAsync();
        }
#endif

        if (corrupted)
        {
            Balloon(Loc.T("Balloon.ConfigCorrupt"), ToolTipIcon.Warning);
        }

        _ = LayoutStore.LoadHidden(out var hiddenReset);
        if (hiddenReset)
        {
            // BUG-011：隐藏表损坏 → 已备份，按空表运行并提示一次
            Balloon(Loc.T("Balloon.HiddenCorrupt"), ToolTipIcon.Warning);
        }

        if (!BlankMode)
        {
            _ = DiffStartup ? _window.DiffScanAsync("启动诊断") : _window.ScanAsync();
        }
    }

    /// <summary>
    /// v2.6.0（方案 v1.0 §3/§5）：设置项减法的配置迁移入口。规则见 ConfigMigration.Apply（纯函数，可自检）。
    /// 只在确实需要改写时落盘一次；--bgtest 截图自检不写盘，免得污染对照基准。
    /// </summary>
    private static void MigrateConfigV260()
    {
        var notes = ConfigMigration.Apply(Config);
        if (notes.Count == 0) return;
        if (!BgTest) ConfigStore.Save(Config);
        Log("[迁移] 设置项迁移（v2.6.x）：" + string.Join("；", notes));
    }

    /// <summary>v2.7.0：模糊强度两档 = 20% / 45%，老的自定义值（含 0）取最近档</summary>
    public static int SnapOverlayAlpha(int pct) => ConfigMigration.SnapOverlayAlpha(pct);

    /// <summary>v2.7.0（M-04）：渲染层实际使用的强度值 —— 下限 20，配置被手工改回 0 也按「默认」画。
    /// 抽成一处是为了自检能直接断言（L7d），不必起窗口。</summary>
    public static int EffectiveOverlayAlpha(int pct) => Math.Clamp(pct, ConfigMigration.AlphaMin, 100);

    /// <summary>背景档位归一化：未知值按纯透明处理</summary>
    private static string NormalizeMode(string? mode) => mode switch
    {
        "acrylic" => "acrylic",
        "solid" => "solid",
        "solidLight" => "solidLight",
        _ => "transparent"
    };

    /// <summary>
    /// v2.6.0：把用户选择解析成"这台机器上真正能跑的档"。启动与运行时换档共用同一套规则，
    /// 否则会在 Win10 上出现"启动是半透明、设置里换一次变成亚克力"的割裂。
    /// 返回的仍是 internal 档位名（transparent 只在 Win10 回退时出现）。
    /// </summary>
    public static string ResolveBackgroundMode(string? choice)
    {
        var mode = NormalizeMode(choice);
        if (mode != "acrylic") return mode;
        if (Environment.OSVersion.Version.Build < 22000)
        {
            Log("[bg_fallback] 期望档=acrylic 实际档=transparent 原因=Windows 10 不支持亚克力系统背板（Build < 22000）");
            return "transparent";
        }
        if (!NativeMethods.IsCompositionEnabled())
        {
            Log("[bg_fallback] 期望档=acrylic 实际档=solid 原因=DWM 合成已关闭（远程会话/省电模式）");
            return "solid";
        }
        return "acrylic";
    }

    private void ParseArguments(string[] args)
    {
        // 功能开关（发布版保留）
        IsAutoStartLaunch = args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        // FR-65：全局 FPS 探针（发布版可用；不带参数零开销——不挂 Rendering 事件）
        FpsProbe = args.Any(a => a.Equals("--fps", StringComparison.OrdinalIgnoreCase));
        // NFR-11a：翻页基准（发布版可用，QA 用它取"翻页 ≥3s"的有效样本）
        FlipBench = args.Any(a => a.Equals("--flipbench", StringComparison.OrdinalIgnoreCase));

#if DEBUG
        // BUG-031：诊断开关仅在 Debug 构建可用，发布版不暴露
        BlankMode = Has("--blank");
        SmallMode = Has("--small");
        TransparentMode = Has("--transparent");
        NoIconMode = Has("--noicon");
        LaunchTestName = Value("--launch=");
        DumpMode = Has("--dump");
        NoAutoHide = Has("--nohide");
        WiggleTest = Has("--wiggle");
        FolderTestSpec = Value("--folder=");
        FolderOpenTest = Has("--open");
        HideTestName = Value("--hide=");
        RectsMode = Has("--rects");
        DumpBackdrop = Has("--dumpbackdrop");
        DiffStartup = Has("--diff");
        SearchTestSpec = Value("--search=");
        SettingsTest = Has("--settings");
        ComboTest = Has("--combotest");
        if (Value("--settingspage=") is { Length: > 0 } sp && int.TryParse(sp, out var spIdx))
        {
            SettingsPage = Math.Clamp(spIdx, 0, 6);
        }
        SettingsAct = Value("--settingsact=");
        RestoreTestName = Value("--restore=");
        ProbeTest = Has("--probe");
        LayerTest = Value("--layers=");
        RenderTestPath = Value("--render=");
        RenameTestName = Value("--rename=");
        WheelTest = Has("--wheeltest");
        DragTest = Has("--dragtest");
        BackgroundSwitchTest = Value("--bgswitch=");
        SearchPerfTest = Has("--searchperf");
        DropTest = Has("--droptest");
        MergeTest = Has("--mergetest");
        V204Test = Has("--v204test");
        MigrateTest = Has("--migratetest");
        UpdateTest = Has("--updatetest");
        V260Test = Has("--v260test");
        // v2.7.1（E-03）：内存自检；--memtest=10 可缩短静置（默认 30s × 3）
        MemTest = Has("--memtest") || args.Any(a => a.StartsWith("--memtest=", StringComparison.OrdinalIgnoreCase));
        if (Value("--memtest=") is { Length: > 0 } mt && int.TryParse(mt, out var mtSec)) MemTestSettle = mtSec;
        AnimeTest = Has("--animetest");
        LangTest = Has("--langtest");
        ScreenTest = Has("--screentest");
        CustomTest = Has("--customtest");
        UpdateApiOverride = Value("--updateurl=");
        UxTest = Has("--uxtest");
        EdgeTest = Has("--edgetest");
        LayoutTest = Has("--layouttest");
        MenuTest = Has("--menutest");
        FpsTest = Has("--fpstest");
        PageTest = Has("--pagetest");
        ZoneTest = Has("--zonetest");
        FlipTest = Has("--fliptest");
        BgTest = Has("--bgtest");
        FontTest = Has("--fonttest");
        BgTestOut = Value("--bgout=");
        LangOverride = Value("--lang=");

        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        string? Value(string prefix) => args
            .FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            ?[prefix.Length..];
#endif
    }

    /// <summary>BUG-019：区分可恢复/致命异常；致命写 crash 文件并提示（不静默吞掉一切）</summary>
    private void HandleUnhandled(System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
    {
        var ex = args.Exception;
        var fatal = ex is OutOfMemoryException or StackOverflowException or AccessViolationException;
        Log($"[异常] {ex.GetType().Name}: {ex.Message}");
        if (fatal)
        {
            WriteCrashFile(ex);
            try
            {
                MessageBox.Show(
                    Loc.F("Dialog.Fatal", DataDir),
                    AppPaths.DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch
            {
                // 提示失败也要退出
            }
            ExitApp();
            return;
        }
        // 可恢复异常：记录并继续（避免整个托盘图标消失）
        args.Handled = true;
    }

    private static void WriteCrashFile(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var path = Path.Combine(DataDir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path,
                $"Yisun crash {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                $"OS: {Environment.OSVersion}\n.NET: {Environment.Version}\n\n" +
                $"{ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}");
        }
        catch
        {
            // 写盘失败不阻断
        }
    }

    private void SetupTray(bool silent)
    {
        _tray = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            Text = TrayTooltip(),
            ContextMenuStrip = BuildTrayMenu()
        };
        _tray.DoubleClick += (_, _) => _window?.ToggleGrid();
        Loc.Changed += OnLanguageSwitched;

        // BUG-004：自启路径不弹任何气泡（改为 tooltip 已足够）
        if (!silent)
        {
            Balloon(Loc.F("Tray.ReadyBody", _window?.CurrentHotkey ?? Loc.T("Tray.HotkeyUnknown")),
                ToolTipIcon.Info, Loc.T("Tray.Ready"));
        }
    }

    private string TrayTooltip()
        => Loc.F("Tray.Tooltip", AppPaths.DisplayName,
            _window?.CurrentHotkey ?? Loc.T("Tray.HotkeyUnknown"));

    /// <summary>v2.9.0：托盘菜单是 WinForms 控件，不吃 ResourceDictionary，换语言只能整张重建。</summary>
    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();
        // BUG-022：托盘菜单按可见状态切换显示/隐藏
        menu.Items.Add(Loc.T("Tray.ShowHide"), null, (_, _) => _window?.ToggleGrid());
        menu.Items.Add(new ToolStripMenuItem(
            Loc.F("Tray.Hotkey", _window?.CurrentHotkey ?? Loc.T("Tray.HotkeyUnknown")))
        {
            Enabled = false
        });

        // FR-60：开机自启托盘开关
        var autoStartItem = new ToolStripMenuItem(Loc.T("Tray.AutoStart"))
        {
            Checked = Config.AutoStart,
            CheckOnClick = true
        };
        autoStartItem.Click += (_, _) =>
        {
            Config.AutoStart = autoStartItem.Checked;
            SetAutoStart(autoStartItem.Checked);
            if (!ConfigStore.Save(Config)) Balloon(Loc.T("Balloon.SaveFailed"), ToolTipIcon.Warning);
        };
        menu.Items.Add(autoStartItem);

        menu.Items.Add(Loc.T("Tray.Settings"), null, (_, _) => OpenSettings());
        menu.Items.Add(Loc.T("Tray.Rescan"), null, (_, _) => _ = _window?.ScanAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Loc.T("Tray.Exit"), null, (_, _) => ExitApp());
        return menu;
    }

    private void OnLanguageSwitched()
    {
        try
        {
            if (_tray is not null)
            {
                var old = _tray.ContextMenuStrip;
                _tray.ContextMenuStrip = BuildTrayMenu();
                old?.Dispose();
                _tray.Text = TrayTooltip();
            }
            if (_settings is { IsLoaded: true }) _settings.Activate();
        }
        catch (Exception ex)
        {
            Log("!! [i18n] 托盘菜单重建失败: " + ex.Message);
        }
    }

    /// <summary>托盘气泡（同一会话内只对同类提示弹一次，避免骚扰）</summary>
    private void Balloon(string text, ToolTipIcon icon, string? title = null)
    {
        try
        {
            _tray?.ShowBalloonTip(4000, title ?? AppPaths.DisplayName, text, icon);
        }
        catch
        {
            // 通知失败不影响主流程
        }
    }

    /// <summary>BUG-037：写入失败统一提示一次</summary>
    public void NotifySaveFailed()
    {
        if (_balloonShown) return;
        _balloonShown = true;
        Balloon(Loc.T("Balloon.SaveFailed"), ToolTipIcon.Warning);
    }

    /// <summary>BUG-071：设置窗口是否打开。主窗口失去激活时据此跳过自动隐藏，
    /// 让用户能一边改设置一边实时看到网格的变化。</summary>
    public bool SettingsOpen => _settings is { IsLoaded: true };

    public void OpenSettings()
    {
        try
        {
            if (_settings is { IsLoaded: true })
            {
                _settings.Activate();
                return;
            }
            // BUG-071：不再先收起网格——设置窗旁置显示，改一项立刻能在网格上看到效果
            _window?.ShowGrid();
            _settings = new SettingsWindow(_window!);
            _settings.Closed += (_, _) =>
            {
                _settings = null;
                _window?.Activate();
            };
            _settings.Show();
            _settings.Activate();
            if (SettingsPage >= 0) _settings.SelectPane(SettingsPage);
            Log($"[设置] 打开设置窗口（热键={_window?.CurrentHotkey}）");
#if DEBUG
            RunSettingsAction(_settings);
#endif
        }
        catch (Exception ex)
        {
            Log($"!! [设置] 打开失败: {ex}");
            MessageBox.Show(Loc.F("Main.Toast.SettingsFail", ex.Message), AppPaths.DisplayName);
        }
    }

#if DEBUG
    /// <summary>v2.6.0 诊断：打开设置后按 --settingsact= 触发一次真实控件动作，
    /// 结果写日志（PASS/FAIL），用来在没有可靠鼠标注入的环境里验证绑定与处理器。</summary>
    private void RunSettingsAction(SettingsWindow win)
    {
        if (string.IsNullOrEmpty(SettingsAct)) return;
        // 隐藏列表是异步加载的：等 3 秒再动，避免点在空列表上误判
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try
            {
                if (SettingsAct == "restoreone")
                {
                    var ok = win.InvokeFirstRowRestore();
                    Log($"[诊断] settingsact=restoreone → {(ok ? "PASS 已触发首行恢复" : "FAIL 未找到行内按钮")}");
                }
                else if (SettingsAct == "langen")
                {
                    var ok = win.SwitchLanguage(Loc.Parse("en"));
                    Log($"[诊断] settingsact=langen → {(ok ? "PASS 已切到英文" : "FAIL 未找到语言下拉")}");
                    LogFile.Flush();   // 诊断实例可能被强杀，别让结论留在缓冲区里
                }
                else if (SettingsAct == "langzh")
                {
                    var ok = win.SwitchLanguage(Loc.Parse("zh"));
                    Log($"[诊断] settingsact=langzh → {(ok ? "PASS 已切回中文" : "FAIL 未找到语言下拉")}");
                }
                else if (SettingsAct == "clickblank")
                {
                    var before = Config.ClickBlankToHide;
                    var ok = win.ToggleClickBlank();
                    Log($"[诊断] settingsact=clickblank → {(ok ? "PASS" : "FAIL 未找到开关")}"
                        + $"（{before} → {Config.ClickBlankToHide}）");
                    LogFile.Flush();
                }
            }
            catch (Exception ex)
            {
                Log($"!! [诊断] settingsact 执行失败：{ex.GetType().Name} {ex.Message}");
            }
        };
        t.Start();
    }
#endif

    /// <summary>
    /// BUG-005：背景档位即时生效 —— AllowsTransparency 无法在窗口句柄创建后修改，
    /// 因此换档时重建窗口（保留托盘/热键/配置），不再要求重启应用。
    /// </summary>
    public void ApplyBackgroundMode(string mode)
    {
        // v2.6.0：配置里存"用户的选择"，实际渲染用"这台机器能跑的档"（Win10 → 半透明）
        var choice = NormalizeMode(mode);
        var resolved = TransparentMode ? "transparent" : ResolveBackgroundMode(choice);
        if (string.Equals(BackgroundMode, resolved, StringComparison.OrdinalIgnoreCase))
        {
            // 渲染档没变（比如 Win10 上 毛玻璃/半透明 是同一种），但用户选择要记下来
            if (!string.Equals(Config.BackgroundMode, choice, StringComparison.OrdinalIgnoreCase))
            {
                Config.BackgroundMode = choice;
                if (!ConfigStore.Save(Config)) NotifySaveFailed();
            }
            return;
        }

        var settingsWasOpen = _settings is { IsLoaded: true };
        try { _settings?.Close(); } catch { /* ignore */ }
        _settings = null;

        var old = _window;
        old?.DisposeHotkey();          // 先释放热键，避免新窗口注册失败
        BackgroundMode = resolved;
        Config.BackgroundMode = choice;
        if (!ConfigStore.Save(Config)) NotifySaveFailed();

        _window = new MainWindow { AllowsTransparency = resolved == "transparent" };
        _window.ShowGrid();
        _ = _window.ScanAsync();

        old?.Close();
        if (_tray is not null) _tray.Text = TrayTooltip();
        Log($"[设置] 背景档位切换 → 选择 {choice} / 实际 {resolved}（窗口已重建，配置保留）");

        // 换档要重建窗口，设置窗会一起关掉；用户本来就在改设置，改完自动回到设置页
        if (settingsWasOpen) OpenSettings();
    }

    /// <summary>统一诊断日志（与 MainWindow.LogLaunch 同文件；经 LogFile 批量落盘）</summary>
    public static void Log(string msg) => LogFile.Write(msg);

    /// <summary>v2.4.0：让自启项与「当前 exe 路径 + 配置里的开关」保持一致。
    /// ① 老值 "LaunchDeck" 指向的 exe 改名后已不存在，清掉；
    /// ② 值还在但路径不对（绿色版换目录、装了新版覆盖旧路径）→ 按当前路径重写；
    /// ③ 配置里已关闭自启但注册表还有值 → 删掉。
    /// 不这样做的话，用户把绿色版文件夹挪一下就会开机报"找不到文件"。</summary>
    private static void SyncAutoStartValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (key.GetValue(LegacyRunValueName) is not null)
            {
                key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
                Log("[迁移] 已清除旧自启项 HKCU\\Run\\LaunchDeck");
            }

            var exe = Environment.ProcessPath;
            var expected = string.IsNullOrEmpty(exe) ? null : $"\"{exe}\" --autostart";
            var current = key.GetValue(RunValueName) as string;

            if (Config.AutoStart && expected is not null
                && !string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(RunValueName, expected);
                Log($"[迁移] 已重写自启项 HKCU\\Run\\Yisun → {exe}");
            }
            else if (!Config.AutoStart && current is not null)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                Log("[迁移] 配置里自启已关闭，清除 HKCU\\Run\\Yisun");
            }
        }
        catch (Exception ex)
        {
            Log($"[迁移] 自启项处理失败（不阻断启动）：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>FR-03/FR-60：开机自启 = HKCU Run 值；关闭时删除该值（不写其他注册表）。
    /// BUG-004：自启命令带 --autostart，登录后静默驻留托盘。</summary>
    public static void SetAutoStart(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (on)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    key.SetValue(RunValueName, $"\"{exe}\" --autostart");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 注册表失败不阻断
        }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(path))
            {
                return new System.Drawing.Icon(path);
            }
        }
        catch
        {
            // 忽略，退回系统图标
        }
        return System.Drawing.SystemIcons.Application;
    }

    public void ExitApp()
    {
        _exiting = true;
        _tray?.Dispose();
        _window?.DisposeHotkey();
        try { _showEvent?.Set(); } catch { /* ignore */ }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _tray?.Dispose();
        try { _showEvent?.Dispose(); } catch { /* ignore */ }
        LogFile.Flush(); // 缓冲日志退出前落盘
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
