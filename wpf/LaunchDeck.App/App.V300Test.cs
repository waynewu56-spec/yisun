#if DEBUG
using System.IO;
using System.Text;
using LaunchDeck.Interop;
using LaunchDeck.Models;
using LaunchDeck.Services;

namespace LaunchDeck;

/// <summary>
/// v3.0.0 自检。
///
///   --screentest  多屏唤起的目标屏判定（需求① 的纯函数部分）
///   --customtest  自定义启动项的规范化 / 查重 / 合并 / 持久化 + 原生对话框 COM 链路（需求②）
///
/// 两个都**不建窗口、不碰真实用户数据**（写到 %TEMP% 下的临时目录），
/// 因此可以在单屏机器 / 无桌面会话上跑，用来守住 AC-M1/M5 与 AC-S5/S6 的判定逻辑。
/// 结果写 %TEMP%\yisun-v300test.log。
/// </summary>
public partial class App
{
    private static void RunV300Tests(bool doScreen, bool doCustom)
    {
        var log = new List<string>();
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; log.Add($"PASS {name} — {detail}"); }
            else { fail++; log.Add($"FAIL {name} — {detail}"); }
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "yisun-v300test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (doScreen) RunScreenChecks(Check);
            if (doCustom) RunCustomChecks(Check, tempRoot);
        }
        catch (Exception ex)
        {
            fail++;
            log.Add($"FAIL 异常 — {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
            catch { /* 临时目录清理失败不影响结论 */ }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"===== yisun v300test {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        foreach (var line in log) sb.AppendLine(line);
        sb.AppendLine($"汇总：PASS {pass} / FAIL {fail}");
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "yisun-v300test.log"), sb.ToString(), Encoding.UTF8);
        }
        catch { /* ignore */ }
    }

    // ================= 需求①：多屏目标屏判定 =================

    private static void RunScreenChecks(Action<string, bool, string> check)
    {
        // 约定：Index 从 1 起，主屏固定 1 号（设置页写"固定到屏幕 1"时用户指的就是主屏）
        var primary = new MonitorInfo(1, @"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 1.0);
        var below = new MonitorInfo(2, @"\\.\DISPLAY2", false, 0, 1080, 2560, 1440, 1.25);
        var stacked = new List<MonitorInfo> { primary, below };

        // M1：鼠标在副屏 → 副屏（AC-M1 的判定核心）
        var m1 = ScreenTarget.FromPoint(stacked, 100, 1200);
        check("M1 鼠标在副屏 → 命中副屏", m1?.Index == 2, m1?.Describe() ?? "null");

        // M2：鼠标在主屏 → 主屏（AC-M2）
        var m2 = ScreenTarget.FromPoint(stacked, 100, 100);
        check("M2 鼠标在主屏 → 命中主屏", m2?.Index == 1, m2?.Describe() ?? "null");

        // M3：点在屏外（负坐标/缝隙）→ 最近的一块（等价 MONITOR_DEFAULTTONEAREST）
        var m3 = ScreenTarget.FromPoint(stacked, -200, -200);
        check("M3 屏外坐标 → 回落最近屏", m3?.Index == 1, m3?.Describe() ?? "null");

        // M4：跟随鼠标策略
        var m4 = ScreenTarget.Resolve(ScreenTarget.FollowMouse, stacked, 100, 1200, out var fb4);
        check("M4 策略=mouse 解出副屏且不算回落", m4?.Index == 2 && !fb4, m4?.Describe() ?? "null");

        // M5：固定屏 2 且屏还在 → 与鼠标位置无关
        var m5 = ScreenTarget.Resolve("2", stacked, 100, 100, out var fb5);
        check("M5 固定屏 2 → 忽略鼠标位置", m5?.Index == 2 && !fb5, m5?.Describe() ?? "null");

        // M6：固定屏 2 但副屏已拔（AC-M5）→ 回落主屏 + fellBack=true（调用方据此弹一次性 toast）
        var onlyPrimary = new List<MonitorInfo> { primary };
        var m6 = ScreenTarget.Resolve("2", onlyPrimary, 100, 100, out var fb6);
        check("M6 固定屏已断连 → 回落主屏 + 标记回落", m6?.Index == 1 && fb6, $"{m6?.Describe()} fellBack={fb6}");

        // M7：配置值规范化（非法值必须收敛到 mouse，否则运行期会出现第三种形态）
        var normCases = new (string? In, string Expect)[]
        {
            (null, "mouse"), ("", "mouse"), ("  ", "mouse"), ("mouse", "mouse"), ("MOUSE", "mouse"),
            ("1", "1"), (" 3 ", "3"), ("0", "mouse"), ("10", "mouse"), ("abc", "mouse"), ("never", "mouse")
        };
        var badNorm = normCases.Where(c => ScreenTarget.NormalizeChoice(c.In) != c.Expect)
            .Select(c => $"{c.In ?? "(null)"}→{ScreenTarget.NormalizeChoice(c.In)}(期望 {c.Expect})").ToList();
        check("M7 配置值规范化", badNorm.Count == 0,
            badNorm.Count == 0 ? $"{normCases.Length} 个用例" : string.Join("；", badNorm));

        // M8：混合 DPI 的 DIP 换算（1920 物理 @125% → 1536 DIP），且绝不拿主屏参数算副屏
        var dipOk = Math.Abs(below.DipW - 2048) < 0.01 && Math.Abs(below.DipH - 1152) < 0.01;
        check("M8 副屏 DIP 换算按自身 DPI", dipOk, $"2560×1440@125% → {below.DipW:F0}×{below.DipH:F0} DIP");

        // M9：屏幕指纹能识别"屏配置变了"（AC-M3 再提示一次的触发条件）
        var sig1 = ScreenTarget.Signature(stacked);
        var sig2 = ScreenTarget.Signature(onlyPrimary);
        var sig3 = ScreenTarget.Signature(new List<MonitorInfo> { primary, below with { Width = 1920 } });
        check("M9 指纹随屏配置变化", sig1 != sig2 && sig1 != sig3 && sig1.Length > 0,
            $"两屏={sig1} / 单屏={sig2}");

        // M10：真实枚举（单屏机器上也必须给出 1 块屏 + 主屏标记）
        var real = ScreenTarget.Enumerate();
        var realPrimary = ScreenTarget.Primary(real);
        check("M10 真实枚举可用", real.Count >= 1 && realPrimary is not null && real[0].Index == 1,
            real.Count == 0 ? "枚举为空（远程会话？）" : string.Join(" | ", real.Select(m => m.Describe())));
    }

    // ================= 需求②：自定义启动项 =================

    private static void RunCustomChecks(Action<string, bool, string> check, string tempRoot)
    {
        Directory.CreateDirectory(tempRoot);

        // C1：规范化 —— 大小写 / 尾斜杠 / 引号 / 相对片段必须收敛到同一个键
        var normCases = new (string? In, string? Same)[]
        {
            (@"C:\Tools\App.exe", @"c:\tools\app.exe"),
            (@"  ""C:\Tools\App.exe""  ", @"C:\Tools\App.exe"),
            (@"C:\Tools\Folder\", @"c:\tools\folder"),
            (@"C:\Tools\Folder///", @"C:\Tools\Folder"),
            (@"C:\", @"c:\"),
            ("", null),
            ("   ", null)
        };
        var badNorm = new List<string>();
        foreach (var (input, same) in normCases)
        {
            var got = CustomApps.Normalize(input);
            if (same is null) { if (got.Length != 0) badNorm.Add($"{input} → {got}（期望空）"); continue; }
            if (!string.Equals(got, CustomApps.Normalize(same), StringComparison.Ordinal))
                badNorm.Add($"{input} → {got}（期望 {CustomApps.Normalize(same)}）");
        }
        check("C1 路径规范化", badNorm.Count == 0,
            badNorm.Count == 0 ? $"{normCases.Length} 个用例" : string.Join("；", badNorm));

        // C2：环境变量展开（用户可能粘 %ProgramFiles% 这种路径）
        var expanded = CustomApps.Normalize("%SystemRoot%\\System32\\notepad.exe");
        check("C2 环境变量展开", expanded.Contains("system32") && !expanded.Contains('%'), expanded);

        // C3：白名单 —— 只认 .lnk/.exe/.url，且必须真实存在（FR-S09：只解析不执行）
        var exeA = Path.Combine(tempRoot, "a.exe");
        File.WriteAllText(exeA, "stub");
        var txt = Path.Combine(tempRoot, "b.txt");
        File.WriteAllText(txt, "stub");
        check("C3 白名单校验",
            CustomApps.IsAllowedFile(exeA) && !CustomApps.IsAllowedFile(txt)
            && !CustomApps.IsAllowedFile(Path.Combine(tempRoot, "ghost.exe")),
            $"exe={CustomApps.IsAllowedFile(exeA)} txt={CustomApps.IsAllowedFile(txt)} 不存在={CustomApps.IsAllowedFile(Path.Combine(tempRoot, "ghost.exe"))}");

        // C4：文件夹判定 + 取名
        var sub = Path.Combine(tempRoot, "我的工具");
        Directory.CreateDirectory(sub);
        var folderItem = CustomApps.FromPick(sub, "folder");
        var nameOk = folderItem.IsFolder && folderItem.Name == "我的工具" && CustomApps.Exists(folderItem);
        check("C4 文件夹项取名与存在性", nameOk, $"{folderItem.Name} / folder={folderItem.IsFolder}");

        // C5：Merge —— 手动项顶替同目标的扫描项（S-C 手动优先），且不产生重复
        var scanned = new List<AppEntry>
        {
            new() { Kind = "win32", Target = exeA, Name = "扫描到的A", Source = ScanSources.StartMenuLabel },
            new() { Kind = "win32", Target = Path.Combine(tempRoot, "c.exe"), Name = "扫描到的C", Source = ScanSources.DesktopLabel }
        };
        var customs = new List<CustomItem> { CustomApps.FromPick(exeA, "app", null, "我起的名字") };
        var merged = CustomApps.Merge(scanned, customs);
        var dupCount = merged.Count(e => CustomApps.SameTarget(e.Target, exeA));
        check("C5 合并：手动项优先且不重复",
            merged.Count == 2 && dupCount == 1
            && merged[0].Name == "我起的名字" && merged[0].Source == ScanSources.CustomLabel,
            $"合并 {merged.Count} 条，同目标 {dupCount} 条，首位='{merged[0].Name}'");

        // C6：Merge 追加未命中的手动项
        var extra = CustomApps.FromPick(sub, "folder");
        var merged2 = CustomApps.Merge(scanned, new List<CustomItem> { extra });
        check("C6 合并：未命中的手动项追加末尾",
            merged2.Count == 3 && merged2[^1].Kind == CustomApps.FolderKind,
            $"末位 kind={merged2[^1].Kind} name={merged2[^1].Name}");

        // C7：持久化往返（原子写）
        var list = new List<CustomItem> { CustomApps.FromPick(exeA, "app"), folderItem };
        var saved = CustomApps.Save(tempRoot, list);
        var loaded = CustomApps.Load(tempRoot, out var reset);
        check("C7 落盘往返", saved && !reset && loaded.Count == 2 && CustomApps.SameTarget(loaded[0].Target, exeA),
            $"saved={saved} reset={reset} 条数={loaded.Count}");

        // C8：存档里本来就有重复 → 只留第一条（防历史脏数据把网格搞出重复图标）
        var dupJson = Path.Combine(tempRoot, CustomApps.FileName);
        File.WriteAllText(dupJson,
            "{\"items\":[{\"target\":\"C:\\\\Tools\\\\App.exe\",\"name\":\"A\",\"kind\":\"app\"},"
            + "{\"target\":\"c:\\\\tools\\\\app.exe\",\"name\":\"A2\",\"kind\":\"app\"}]}");
        var deduped = CustomApps.Load(tempRoot, out _);
        check("C8 存档内重复项自动去重", deduped.Count == 1, $"读入 {deduped.Count} 条");

        // C9：损坏存档 → 备份 .corrupt + 空表（不因为一个坏文件启动不了）
        File.WriteAllText(dupJson, "{ this is not json");
        var broken = CustomApps.Load(tempRoot, out var resetBroken);
        check("C9 损坏存档容错", broken.Count == 0 && resetBroken && File.Exists(dupJson + ".corrupt"),
            $"reset={resetBroken} 备份={File.Exists(dupJson + ".corrupt")}");

        // C10：Remove 按规范化目标删除
        CustomApps.Save(tempRoot, list);
        var afterRemove = CustomApps.Remove(list, exeA.ToUpperInvariant());
        check("C10 按规范化目标移除", afterRemove.Count == 1 && !CustomApps.HasCustom(afterRemove, exeA),
            $"剩余 {afterRemove.Count} 条");

        // C11：查重能命中文件夹成员（用户把应用拖进文件夹后再添加同一目标）
        var member = new AppEntry { Kind = "win32", Target = exeA, Name = "A" };
        var folder = new AppEntry { Kind = "folder", Target = "", Name = "F" };
        folder.Members = new List<AppEntry> { member };
        var hit = CustomApps.FindDuplicate(new List<AppEntry> { folder }, exeA);
        check("C11 查重命中文件夹成员", ReferenceEquals(hit, folder), hit?.Name ?? "未命中");

        // C12：ResolvePick 的分类（应用 / 文件夹 / 非白名单）
        var (tExe, lnkExe, folderExe) = AddIconDialog.ResolvePick(exeA);
        var (tDir, lnkDir, folderDir) = AddIconDialog.ResolvePick(sub);
        var (tBad, _, _) = AddIconDialog.ResolvePick(txt);
        check("C12 选择结果分类",
            tExe.Length > 0 && !folderExe && lnkExe is null
            && tDir.Length > 0 && folderDir && lnkDir is null
            && tBad.Length == 0,
            $"exe→{(folderExe ? "folder" : "app")} / dir→{(folderDir ? "folder" : "app")} / txt→拒绝={tBad.Length == 0}");

        // C13：原生对话框 COM 链路（类厂 → 接口 → 自定义按钮 → 事件挂接），不弹窗
        try
        {
            // v3.0.1 首发前修正（P-05）：产品对话框已不再 AddText；ProbeCom 里保留一次
            // AddText/SetControlLabel 只为验证 IFileDialogCustomize vtable 第 9/10 槽
            // （BUG-0025 的回归证据），不显示给用户。文案对象因此收缩为 4 个参数。
            var texts = new AddIconTexts("添加图标", "应用程序和快捷方式 (*.lnk;*.exe;*.url)",
                "*.lnk;*.exe;*.url", "添加到启动台");
            var detail = AddIconDialog.ProbeCom(_ => false, texts);
            // BUG-0038：GetCurrentSelection 在对话框未 Show 时返回 E_FAIL(0x80004005) 属正常，
            // 只要不是 E_NOINTERFACE(0x80004002) 就证明 vtable 第 12 槽声明正确、方法可调用。
            var selSlotOk = !detail.Contains("sel=0x80004002");
            check("C13 原生对话框 COM 链路",
                detail.Contains("advise=0x00000000")
                && detail.Contains("hint=0x00000000")
                && detail.Contains("label=0x00000000")
                && selSlotOk, detail);
        }
        catch (Exception ex)
        {
            check("C13 原生对话框 COM 链路", false, $"{ex.GetType().Name} {ex.Message}");
        }
    }
}
#endif
