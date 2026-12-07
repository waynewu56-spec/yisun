using System.IO;
using System.Text.Json;

namespace LaunchDeck.Services;

/// <summary>FR-60 设置项（config.json 持久化）</summary>
public class AppConfig
{
    /// <summary>热键：shift+tab / ctrl+alt+space / ctrl+shift+space / ctrl+alt+q / auto（冲突自动降级）</summary>
    public string Hotkey { get; set; } = "auto";
    /// <summary>图标大小档位：auto / small / medium / large（FR-30 手动档覆盖自动计算）</summary>
    public string IconSizeMode { get; set; } = "auto";
    /// <summary>手动列数（0 = 自动；设置页滑杆）</summary>
    public int Columns { get; set; }
    /// <summary>手动行数（0 = 自动；设置页滑杆）</summary>
    public int Rows { get; set; }
    /// <summary>手动图标像素 48-128（0 = 自动；设置页滑杆）</summary>
    public int IconPx { get; set; }
    /// <summary>背景档位：acrylic / solid（v2.6.0 起界面只有这两档）。
    /// transparent / solidLight 仅作历史值与运行时回退（Win10 无系统背板 → transparent），
    /// 老配置在启动迁移里改写成 acrylic / solid。
    /// FR-61：默认档从"真透明"改为"亚克力"（GPU 合成，动效可跑满刷新率）。</summary>
    public string BackgroundMode { get; set; } = "acrylic";
    /// <summary>文件夹展开视图的网格边：3 = 九宫格（默认），2 = 四宫格（v1.9.5）</summary>
    public int FolderGridSide { get; set; } = 3;
    /// <summary>I-5 创建后行为：合并成文件夹后自动展开并聚焦命名框（默认开，对齐 macOS/iOS）。
    /// 关掉则只建"未命名文件夹"，用户自己点开改名。</summary>
    /// <summary>背景遮罩不透明度 20-45（FR-40；v2.7.0 起只有两档：默认 20 / 增强 45）。
    /// 「关闭」档已删，默认即 20；字段保留不删，老配置 0 静默升到 20。</summary>
    public int OverlayAlpha { get; set; } = ConfigMigration.AlphaMin;
    /// <summary>背景材质来源（v2.0 对标 Flare T2-B/C）：
    /// system = DWM 系统亚克力（半径小、带噪点，需要重压洗色）；
    /// snapshot = 唤起前抓一张桌面自己模糊（动态壁纸/覆盖层场景下能看到真实背景）；
    /// wallpaper = 读壁纸文件自己模糊（有缓存、唤起零开销、不会有桌面图标残影）。
    /// v2.6.0（方案 §3.1）：界面不再提供选择；v2.6.1 按产品反馈把固定值从 wallpaper 改回
    /// snapshot —— 抓屏自模糊能看清桌面轮廓，观感更接近 Flare（代价：亮度随画面浮动、略带图标残影）。
    /// 字段保留不删，老配置静默迁移。</summary>
    public string BackdropSource { get; set; } = "snapshot";

    /// <summary>背板来源的用户选择版本。0/1 = 老配置（快照前）→ 迁移到 snapshot；
    /// 2 = 快照版默认；≥3 = v2.0.2 之后的版本，用户明确选过的值必须尊重。</summary>
    public int BackdropSourceRev { get; set; }
    /// <summary>开机自启（HKCU Run）</summary>
    public bool AutoStart { get; set; }
    /// <summary>差量扫描兜底间隔（分钟）。v2.6.0 起界面不再展示，固定 30 分钟；
    /// 字段保留，供高级用户手改 config.json。</summary>
    public int RescanIntervalMin { get; set; } = 30;

    // ---- v2.6.0（方案 §3.3 / §4） ----
    /// <summary>自动发现新软件：开着时唤起 / 安装广播 / 定时兜底都做一次差量扫描，
    /// 新装程序自动出现在末页。关掉则只在用户显式操作（恢复隐藏项、改来源开关）时扫。</summary>
    public bool AutoRefresh { get; set; } = true;

    // ---- v2.6.0（方案 §4，L-07）：哪些来源参与扫描，默认全开 ----
    public bool SourceStartMenu { get; set; } = true;
    public bool SourceCommonStartMenu { get; set; } = true;
    public bool SourceDesktop { get; set; } = true;
    public bool SourceUwp { get; set; } = true;

    // ---- FR-01 唤起方式（BUG-001） ----
    /// <summary>热角唤起开关（鼠标移到屏幕角落触发；全屏应用前台时静默忽略）</summary>
    public bool HotCornerEnabled { get; set; } = true;
    /// <summary>热角位置：TopLeft / TopRight / BottomLeft / BottomRight</summary>
    public string HotCornerPosition { get; set; } = "TopLeft";
    /// <summary>热角切换显示/隐藏（true：已显示时再次触发即隐藏；false：只唤起不隐藏）</summary>
    public bool HotCornerToggle { get; set; } = true;
    /// <summary>鼠标中键双击唤起开关</summary>
    public bool MiddleDoubleClickEnabled { get; set; } = true;

    // ---- v2.9.0（I-05）：界面语言 ----
    /// <summary>system = 跟随系统（老用户默认，升级后不弹窗）/ zh = 简体中文 / en = English。
    /// 字段缺失时反序列化保留初始化值，因此老配置升级后自动落到 system。</summary>
    public string Language { get; set; } = "system";

    // ---- v3.0.0（需求① M-A）：唤起目标屏 ----
    /// <summary>"mouse" = 跟随鼠标所在屏（默认）；"1".."9" = 固定到第 N 屏。
    /// 单屏机器上这个值不生效（目标屏恒为主屏），行为与 v2.9.1 完全一致。</summary>
    public string WakeScreen { get; set; } = ScreenTarget.FollowMouse;

    /// <summary>是否已经就多屏唤起方式做过选择（弹过一次就不再弹，FR-M02）</summary>
    public bool WakeScreenAskDone { get; set; }

    /// <summary>上次弹引导时的屏幕配置指纹：配置变化（插拔屏）后允许再提示一次（AC-M3）</summary>
    public string WakeScreenAskSig { get; set; } = "";

    // ---- v3.0.1（O-03）：空白处单击隐藏 ----
    /// <summary>
    /// 单击网格空白区域即隐藏启动台（默认**开**，用户 2026-12-07 拍板）。
    /// 这是对 D-03 旧决策的推翻：当年因为"手滑即启动器消失太伤"改成只清搜索态，
    /// 现在按真实使用诉求恢复，并把误触风险交给几处防误触约束（拖拽/文件夹/菜单/引导卡/首击退态）。
    /// 关掉即回到 D-03 旧行为（只清搜索态）。
    /// </summary>
    public bool ClickBlankToHide { get; set; } = true;
}

/// <summary>config.json 读写；损坏自动备份并按默认值重建（EX-07）</summary>
public static class ConfigStore
{
    private static readonly string Dir = AppPaths.Root;
    private static readonly string ConfigPath = System.IO.Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static AppConfig Load(out bool corrupted)
    {
        corrupted = false;
        try
        {
            if (!File.Exists(ConfigPath))
            {
                var def = new AppConfig();
                Save(def); // 首次启动即生成默认配置，便于用户查看/编辑
                return def;
            }
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
            if (cfg is null) throw new JsonException("deserialize null");
            return cfg;
        }
        catch (Exception)
        {
            corrupted = true;
            // EX-07：备份损坏文件 → 默认值重建
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var bak = ConfigPath + ".corrupt";
                    File.Copy(ConfigPath, bak, overwrite: true);
                }
                var fresh = new AppConfig();
                Save(fresh);
                return fresh;
            }
            catch
            {
                return new AppConfig();
            }
        }
    }

    /// <summary>保存配置；返回是否成功（BUG-037：失败由调用方提示一次，不再静默）</summary>
    public static bool Save(AppConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, JsonOpts));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
