using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using LaunchDeck.Models;

namespace LaunchDeck.Services;

/// <summary>
/// v3.0.0（需求② S-B）：用户手动添加的一个启动目标。
///
/// 与扫描结果**分开存**（<c>%APPDATA%\Yisun\custom-apps.json</c>），
/// 否则下一次差量扫描会把它当成"未安装应用"删掉 —— 这是方案 S-B 明确要规避的坑。
/// </summary>
public sealed class CustomItem
{
    /// <summary>启动目标：应用是 exe / .url 解析后的路径，文件夹是目录路径
    /// （保留用户看到的大小写，比较时走 <see cref="CustomApps.Normalize"/>）</summary>
    public string Target { get; set; } = "";

    /// <summary>显示名（默认取文件名/文件夹名，可后续改名）</summary>
    public string Name { get; set; } = "";

    /// <summary>app | folder</summary>
    public string Kind { get; set; } = "app";

    /// <summary>若由 .lnk 添加，保留原快捷方式路径，便于失效后"重新定位"时知道原始来源</summary>
    public string? OriginalLnk { get; set; }

    /// <summary>来源标签（固定 "自定义"，隐藏列表第二行要显示它）</summary>
    public string Source { get; set; } = ScanSources.CustomLabel;

    /// <summary>添加时间（ISO 8601，仅作排查线索，不参与任何逻辑）</summary>
    public string AddedAt { get; set; } = "";

    [JsonIgnore]
    public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// v3.0.0（需求②）：自定义启动项的全部纯逻辑 —— 路径规范化、查重、与扫描结果合并、原子写。
///
/// 刻意不碰 UI：对话框、菜单、落位都在 MainWindow.AddIcon.cs 里，
/// 这里只保证"同一路径不会进网格两次"这条硬约束可以被单测覆盖（AC-S5）。
/// </summary>
public static class CustomApps
{
    public const string FileName = "custom-apps.json";

    /// <summary>白名单：只允许这三类（FR-S09 安全红线，非白名单一律拒绝）</summary>
    public static readonly string[] AllowedExtensions = { ".lnk", ".exe", ".url" };

    /// <summary>条目 Kind：文件夹快捷方式（不可用 "folder"，那会被当成真文件夹参与合并/解散）</summary>
    public const string FolderKind = "folderlink";

    // ---------------- 路径 ----------------

    public static string PathFor(string dir) => System.IO.Path.Combine(dir, FileName);

    /// <summary>展开环境变量 + 绝对化 + 去掉尾部斜杠（根目录保留），不改大小写</summary>
    public static string CleanPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim().Trim('"').Trim();
        if (s.Length == 0) return "";
        try { s = Environment.ExpandEnvironmentVariables(s); } catch { /* 展开失败保留原值 */ }
        try { s = System.IO.Path.GetFullPath(s); } catch { /* 非法路径保留原值，交给调用方判存在性 */ }

        // 去尾斜杠：C:\ 要留着（GetFullPath("C:") 已经给出 "C:\"）
        if (s.Length > 3 && (s[^1] == '\\' || s[^1] == '/')) s = s.TrimEnd('\\', '/');
        if (s.Length == 2 && s[1] == ':') s += "\\";
        return s;
    }

    /// <summary>查重口径：CleanPath + 小写（Windows 路径大小写不敏感）</summary>
    public static string Normalize(string? raw)
    {
        var clean = CleanPath(raw);
        return clean.Length == 0 ? "" : clean.ToLowerInvariant();
    }

    public static bool SameTarget(string? a, string? b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        return na.Length > 0 && na == nb;
    }

    /// <summary>是否白名单内的**文件**（只判扩展名与存在性，绝不执行 — FR-S09）</summary>
    public static bool IsAllowedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = System.IO.Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        var ok = false;
        foreach (var allowed in AllowedExtensions)
        {
            if (string.Equals(ext, allowed, StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
        }
        return ok && File.Exists(path);
    }

    public static bool IsFolderPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    /// <summary>目标现在还在不在（文件夹看目录，应用看文件）</summary>
    public static bool Exists(CustomItem item)
        => item.IsFolder ? IsFolderPath(item.Target) : File.Exists(item.Target);

    /// <summary>取名字：文件夹名 / .lnk 名 / exe 文件名，都取不到时退回目标本身</summary>
    public static string NameFor(string path, string kind, string? originalLnk = null)
    {
        try
        {
            var isFolder = string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase);
            if (!isFolder && !string.IsNullOrEmpty(originalLnk))
            {
                var lnkName = System.IO.Path.GetFileNameWithoutExtension(originalLnk);
                if (!string.IsNullOrWhiteSpace(lnkName)) return lnkName;
            }

            var trimmed = (path ?? "").TrimEnd('\\', '/');
            if (isFolder)
            {
                var dir = new DirectoryInfo(trimmed);
                if (!string.IsNullOrWhiteSpace(dir.Name)) return dir.Name;
            }
            var name = System.IO.Path.GetFileNameWithoutExtension(trimmed);
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return trimmed;
        }
        catch
        {
            return path ?? "";
        }
    }

    public static CustomItem FromPick(string target, string kind, string? originalLnk = null, string? name = null)
    {
        var clean = CleanPath(target);
        var isFolder = string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase);
        return new CustomItem
        {
            Target = clean,
            Kind = isFolder ? "folder" : "app",
            Name = string.IsNullOrWhiteSpace(name) ? NameFor(clean, isFolder ? "folder" : "app", originalLnk) : name.Trim(),
            OriginalLnk = string.IsNullOrWhiteSpace(originalLnk) ? null : CleanPath(originalLnk),
            Source = ScanSources.CustomLabel,
            AddedAt = DateTime.Now.ToString("s")
        };
    }

    // ---------------- 查重 / 合并 ----------------

    /// <summary>
    /// 在现有条目（含文件夹成员）里找同目标的那一条。
    /// 命中即代表"再加就重复了"，调用方应改用「定位到已有」（S-C：禁止重复数据）。
    /// </summary>
    public static AppEntry? FindDuplicate(IEnumerable<AppEntry> entries, string target)
    {
        var norm = Normalize(target);
        if (norm.Length == 0) return null;
        foreach (var e in entries)
        {
            if (e.Kind == "hole") continue;
            if (e.Kind == "folder")
            {
                if (e.Members is null) continue;
                foreach (var m in e.Members)
                {
                    if (Normalize(m.Target) == norm) return e; // 落在文件夹里也算"已有"
                }
                continue;
            }
            if (Normalize(e.Target) == norm) return e;
        }
        return null;
    }

    public static bool HasCustom(IEnumerable<CustomItem> items, string target)
    {
        var norm = Normalize(target);
        if (norm.Length == 0) return false;
        foreach (var c in items)
        {
            if (Normalize(c.Target) == norm) return true;
        }
        return false;
    }

    /// <summary>自定义项 → 网格条目</summary>
    public static AppEntry ToEntry(CustomItem c) => new()
    {
        Kind = c.IsFolder ? FolderKind : "win32",
        Target = c.Target,
        Name = string.IsNullOrWhiteSpace(c.Name) ? NameFor(c.Target, c.IsFolder ? "folder" : "app") : c.Name,
        Source = ScanSources.CustomLabel
    };

    /// <summary>
    /// 扫描结果 + 自定义项合并（S-C：**手动项优先**）。
    ///
    /// 命中同一目标时用自定义条目**顶替同位置**的扫描条目 —— 不是简单追加，
    /// 否则同一目标会在网格里出现两次，且用户手动加的那条会被挤到最后一页。
    /// 未命中的自定义项按添加顺序追加到末尾。
    /// </summary>
    public static List<AppEntry> Merge(IReadOnlyList<AppEntry> scanned, IReadOnlyList<CustomItem> custom)
    {
        var result = new List<AppEntry>(scanned.Count + custom.Count);
        if (custom.Count == 0)
        {
            result.AddRange(scanned);
            return result;
        }

        // 规范化目标 → 自定义项（同一个目标多条时取最先添加的那条，后加的不覆盖先加的）
        var byTarget = new Dictionary<string, CustomItem>(StringComparer.Ordinal);
        foreach (var c in custom)
        {
            var norm = Normalize(c.Target);
            if (norm.Length == 0) continue;
            byTarget.TryAdd(norm, c);
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in scanned)
        {
            var norm = Normalize(e.Target);
            if (norm.Length > 0 && byTarget.TryGetValue(norm, out var c) && used.Add(norm))
            {
                result.Add(ToEntry(c));
                continue;
            }
            result.Add(e);
        }

        foreach (var c in custom)
        {
            var norm = Normalize(c.Target);
            if (norm.Length == 0 || !used.Add(norm)) continue;
            // 扫描结果里没有 → 追加；但如果它本来就在扫描结果中（前面已顶替）就跳过
            if (byTarget.TryGetValue(norm, out var first) && !ReferenceEquals(first, c)) continue;
            result.Add(ToEntry(c));
        }
        return result;
    }

    // ---------------- 持久化 ----------------

    private sealed class FileModel
    {
        public List<CustomItem> Items { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 读取自定义项。损坏时备份为 .corrupt 并按空表运行（与 hidden.json 同一套容错），
    /// 不因为一个坏文件就启动不了。
    /// </summary>
    public static List<CustomItem> Load(string dir, out bool reset)
    {
        reset = false;
        var path = PathFor(dir);
        try
        {
            if (!File.Exists(path)) return new List<CustomItem>();
            var json = File.ReadAllText(path);
            var model = JsonSerializer.Deserialize<FileModel>(json, JsonOpts);
            if (model?.Items is null) return new List<CustomItem>();

            var list = new List<CustomItem>(model.Items.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in model.Items)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Target)) continue;
                var norm = Normalize(item.Target);
                if (norm.Length == 0 || !seen.Add(norm)) continue; // 存档里就有重复 → 只留第一条
                if (string.IsNullOrWhiteSpace(item.Source)) item.Source = ScanSources.CustomLabel;
                if (string.IsNullOrWhiteSpace(item.Name)) item.Name = NameFor(item.Target, item.Kind);
                // AUMID 之类非路径目标不可能出现在这里；统一把路径规范化一次（老存档可能带尾斜杠）
                item.Target = CleanPath(item.Target);
                list.Add(item);
            }
            return list;
        }
        catch
        {
            reset = true;
            try
            {
                if (File.Exists(path)) File.Copy(path, path + ".corrupt", overwrite: true);
            }
            catch
            {
                // 备份失败不影响运行
            }
            return new List<CustomItem>();
        }
    }

    public static List<CustomItem> Load(string dir) => Load(dir, out _);

    /// <summary>原子写：先写 .tmp 再 File.Move(overwrite)，断电不会留下半个 JSON</summary>
    public static bool Save(string dir, IReadOnlyList<CustomItem> items)
    {
        var path = PathFor(dir);
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            var model = new FileModel { Items = new List<CustomItem>(items) };
            File.WriteAllText(tmp, JsonSerializer.Serialize(model, JsonOpts));
            if (File.Exists(path))
            {
                File.Move(tmp, path, overwrite: true);
            }
            else
            {
                File.Move(tmp, path);
            }
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            return false;
        }
    }

    /// <summary>移除指定目标（手动项"删不掉"的老坑：必须改 JSON，写 hidden.json 是无效的）</summary>
    public static List<CustomItem> Remove(IReadOnlyList<CustomItem> items, string target)
    {
        var norm = Normalize(target);
        var next = new List<CustomItem>(items.Count);
        foreach (var c in items)
        {
            if (Normalize(c.Target) == norm) continue;
            next.Add(c);
        }
        return next;
    }

    /// <summary>自定义项的图标：Shell 对目录也返回图标，所以文件夹与应用同一套调用
    /// （失败返回 null，界面显示占位齿轮）</summary>
    public static BitmapSource? LoadIcon(CustomItem item)
    {
        try
        {
            return IconCache.GetIcon(item.Target);
        }
        catch
        {
            return null;
        }
    }
}
