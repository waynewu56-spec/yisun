namespace LaunchDeck.Services;

/// <summary>
/// v2.6.0（方案 §4 / L-07）：哪些来源参与扫描。
///
/// 方案明确否决"把 Flare 那套逐路径开关搬过来"——普通用户看到
/// <c>%APPDATA%\Microsoft\Windows\Start Menu\Programs</c> 只会懵，还会放大人为误操作。
/// 这里只暴露 4 个语义化开关，覆盖 5 个物理目录（用户桌面 + 公共桌面合并成一类）。
/// </summary>
public sealed class ScanSources
{
    public const string StartMenuLabel = "开始菜单";
    public const string CommonStartMenuLabel = "公共开始菜单";
    public const string DesktopLabel = "桌面快捷方式";
    public const string InstalledLabel = "已安装应用";
    /// <summary>v3.0.0（需求②）：用户手动添加的条目。不进扫描，来源标签只用于隐藏列表与排查。</summary>
    public const string CustomLabel = "自定义";

    public bool StartMenu { get; set; } = true;
    public bool CommonStartMenu { get; set; } = true;
    public bool Desktop { get; set; } = true;
    public bool Uwp { get; set; } = true;

    public bool AllOn => StartMenu && CommonStartMenu && Desktop && Uwp;

    public static ScanSources FromConfig(AppConfig cfg) => new()
    {
        StartMenu = cfg.SourceStartMenu,
        CommonStartMenu = cfg.SourceCommonStartMenu,
        Desktop = cfg.SourceDesktop,
        Uwp = cfg.SourceUwp
    };

    /// <summary>哪些来源被关掉了（人话，用于提醒一行）</summary>
    public string DescribeOff()
    {
        // v2.9.0：常量保留中文（sources.json 里存的就是它，老数据不动），显示时再翻译
        var off = new List<string>(4);
        if (!StartMenu) off.Add(Loc.T("Set.Source.StartMenu"));
        if (!CommonStartMenu) off.Add(Loc.T("Set.Source.CommonMenu"));
        if (!Desktop) off.Add(Loc.T("Set.Source.Desktop"));
        if (!Uwp) off.Add(Loc.T("Set.Source.Uwp"));
        return string.Join(Loc.T("Common.ListSep"), off);
    }
}
