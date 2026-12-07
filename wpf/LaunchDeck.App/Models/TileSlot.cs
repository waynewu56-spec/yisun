using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Imaging;

namespace LaunchDeck.Models;

/// <summary>
/// 网格格位（图块容器复用单元）。
/// 图块模板绑定的是「格位」而不是条目本身：换内容只改 <see cref="Current"/>，
/// 已有可视树原样保留 —— 搜索逐键过滤时不再销毁/重建 40 个图块（本机实测每块约 5ms）。
/// 属性名与 <see cref="AppEntry"/> 对齐，同一套模板也能直接用于文件夹展开视图。
/// </summary>
public sealed class TileSlot : INotifyPropertyChanged
{
    private AppEntry? _current;

    public AppEntry? Current
    {
        get => _current;
        set
        {
            if (ReferenceEquals(_current, value)) return;
            if (_current is not null) _current.PropertyChanged -= OnCurrentPropertyChanged;
            _current = value;
            if (_current is not null) _current.PropertyChanged += OnCurrentPropertyChanged;
            RaiseAll();
        }
    }

    // 图标是后台异步补上的、文件夹成员会变 → 需要把条目的属性变化转发给绑定
    private void OnCurrentPropertyChanged(object? sender, PropertyChangedEventArgs e) => RaiseAll();

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(IconVisibility));
        OnPropertyChanged(nameof(PlaceholderVisibility));
        OnPropertyChanged(nameof(TileHitTestVisible));
        OnPropertyChanged(nameof(TileVisibility));
        OnPropertyChanged(nameof(PreviewMembers));
        OnPropertyChanged(nameof(PreviewCols));
        OnPropertyChanged(nameof(PreviewRows));
        OnPropertyChanged(nameof(PreviewGrid));
        OnPropertyChanged(nameof(MemberCount));
        // v3.0.0（需求② S-D）：失效目标三件套。漏转发会让图块上的绑定静默失败 ——
        // MissingBadgeVisibility 失败回退默认 Visible → 每个图标都长红点！；
        // TileOpacity 失败回退 1.0 → 失效项不再灰化。转发属性名必须与 AppEntry 对齐。
        OnPropertyChanged(nameof(IsMissing));
        OnPropertyChanged(nameof(TileOpacity));
        OnPropertyChanged(nameof(MissingBadgeVisibility));
        OnPropertyChanged(nameof(MissingBadgeTip));
    }

    public string Name => _current?.Name ?? "";
    public string Kind => _current?.Kind ?? "empty";
    public string Target => _current?.Target ?? "";
    public BitmapSource? Icon => _current?.Icon;
    public Visibility IconVisibility => _current?.IconVisibility ?? Visibility.Collapsed;
    public Visibility PlaceholderVisibility => _current?.PlaceholderVisibility ?? Visibility.Collapsed;

    /// <summary>空位/空格位不参与命中（点击穿透到背景）</summary>
    public bool TileHitTestVisible => _current is { Kind: not "hole" and not "empty" };

    /// <summary>内容不足一页时多余格位折叠（WrapPanel 不留空位）</summary>
    public Visibility TileVisibility => _current is null ? Visibility.Collapsed : Visibility.Visible;

    public IEnumerable<AppEntry>? PreviewMembers => _current?.PreviewMembers;
    public int PreviewCols => _current?.PreviewCols ?? 2;
    public int PreviewRows => _current?.PreviewRows ?? 2;

    /// <summary>bug-129：图块预览只认这一个规格对象（行/列不会分帧错位）</summary>
    public PreviewGridSpec PreviewGrid => _current?.PreviewGrid ?? PreviewGridSpec.Default;

    public int MemberCount => _current?.MemberCount ?? 0;

    // v3.0.0（需求② S-D）：失效目标状态转发。图块模板绑的是格位不是条目，
    // 这四个属性缺一个，对应绑定就会静默失败（红点全量显示 / 灰化失效 / 无悬停提示）。
    public bool IsMissing => _current?.IsMissing ?? false;
    public double TileOpacity => _current?.TileOpacity ?? 1.0;
    public Visibility MissingBadgeVisibility => _current?.MissingBadgeVisibility ?? Visibility.Collapsed;
    public string MissingBadgeTip => _current?.MissingBadgeTip ?? "";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
