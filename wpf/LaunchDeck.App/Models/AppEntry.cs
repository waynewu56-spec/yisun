using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using LaunchDeck.Services;

namespace LaunchDeck.Models;

public sealed class AppEntry : INotifyPropertyChanged
{
    private BitmapSource? _icon;
    private string _name = "";
    private List<AppEntry>? _members;
    private PreviewGridSpec? _previewGrid;
    private int _previewGridFor = -1;
    private bool _isMissing;
    private bool _isSelected;

    public required string Kind { get; init; } // win32 | uwp | folder
    /// <summary>win32 = exe 路径；uwp = AUMID（应用用户模型 ID，用于激活）；folder = 空</summary>
    public required string Target { get; init; }
    /// <summary>v2.6.0：来源标签（开始菜单 / 公共开始菜单 / 桌面快捷方式 / 已安装应用）。
    /// 只用于设置页展示与来源开关说明，不参与任何匹配逻辑；文件夹与旧数据为空串。</summary>
    public string Source { get; init; } = "";
    /// <summary>UWP 条目的图标缓存键（与 Target 相同），win32 为 exe 路径</summary>
    public string IconKey => Target;

    public string Name
    {
        get => _name;
        set
        {
            if (string.Equals(_name, value, StringComparison.Ordinal)) return;
            _name = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 图块 mini 预览的网格规格（BUG-129）：行/列打包成一个对象，绑定端只绑这一个属性，
    /// 成员数变化时只发一次通知 —— 不会出现「Rows 先变、Columns 后变」的中间帧。
    /// </summary>
    public PreviewGridSpec PreviewGrid
    {
        get
        {
            var n = MemberCount;
            // 复用上一次的实例（成员数没变就不换对象，避免无谓刷新）
            if (_previewGrid is not null && _previewGridFor == n) return _previewGrid;
            _previewGridFor = n;
            return _previewGrid = PreviewGridSpec.ForMemberCount(n);
        }
    }

    /// <summary>文件夹成员（Kind=folder 时有效），成员为被移出扁平列表的条目引用</summary>
    public List<AppEntry>? Members
    {
        get => _members;
        set
        {
            _members = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemberCount));
            OnPropertyChanged(nameof(PreviewMembers));
            OnPropertyChanged(nameof(PreviewCols));
            OnPropertyChanged(nameof(PreviewRows));
            OnPropertyChanged(nameof(PreviewGrid));
        }
    }

    public int MemberCount => Members?.Count ?? 0;

    /// <summary>空位占位（Kind=hole）不参与命中测试：删掉的图标原位留白，点穿到背景</summary>
    public bool TileHitTestVisible => Kind != "hole";

    /// <summary>v3.0.0（需求② S-D）：目标已失效（文件/文件夹被移走或删除）。
    /// 只对手动添加的条目生效，扫描项失效会被差量扫描直接移除。</summary>
    public bool IsMissing
    {
        get => _isMissing;
        set
        {
            if (_isMissing == value) return;
            _isMissing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TileOpacity));
            OnPropertyChanged(nameof(MissingBadgeVisibility));
            OnPropertyChanged(nameof(MissingBadgeTip));
        }
    }

    /// <summary>失效条目压暗，但**仍然可点**（点了给轻提示，而不是静默无反应）</summary>
    public double TileOpacity => _isMissing ? 0.45 : 1.0;

    /// <summary>角标（红色 !）：不参与命中，悬停显示「目标不存在」</summary>
    public Visibility MissingBadgeVisibility => _isMissing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>角标提示文案（XAML 直接绑，避免再写转换器）</summary>
    public string MissingBadgeTip => _isMissing ? Loc.T("Main.Tile.MissingTip") : "";

    /// <summary>与 <see cref="TileSlot"/> 对齐：文件夹展开视图直接用条目做数据源时也是可见的</summary>
    public Visibility TileVisibility => Visibility.Visible;

    /// <summary>v1.9.5：图块上的迷你预览 = 最多 9 个成员（九宫格）。实际格数由
    /// <see cref="PreviewRows"/>/<see cref="PreviewCols"/> 按成员数决定：1 → 1×1，2~4 → 2×2，5+ → 3×3</summary>
    public System.Collections.Generic.IEnumerable<AppEntry>? PreviewMembers
        => Members is { Count: > 0 } ? Members.Take(9) : null;

    /// <summary>迷你预览列数（成员 ≤1 → 1，≤4 → 2，其余 3）</summary>
    public int PreviewCols
    {
        get
        {
            var n = MemberCount;
            if (n <= 1) return 1;
            return n <= 4 ? 2 : 3;
        }
    }

    /// <summary>迷你预览行数。I-2：2 成员用 1×2 横排（原来固定 2×2 会让两个图标挤在左上、
    /// 右下留空，看起来像偏左）；3 成员上 2 下 1；≥4 才用 2×2。</summary>
    public int PreviewRows
    {
        get
        {
            var n = MemberCount;
            if (n <= 1) return 1;
            // v2.2.1：把上面这条注释真正落实 —— 2 成员 = 1 行 2 列（横排居中）。
            // 以前这里返回 2，2×2 网格里两枚挤在上排、下排留空，正是注释说要避免的样子；
            // 合并预览（MergeSkin）也是 1×2，这样"预览 == 松手后合出来的样子"。
            if (n <= 2) return 1;
            return n <= 4 ? 2 : 3;
        }
    }

    /// <summary>成员列表原位增删后调用，刷新图块绑定。
    /// BUG-129：成员数是预览规格的唯一输入，这里先作废缓存再通知，保证三个绑定拿到同一份规格。</summary>
    public void RefreshFolderVisual()
    {
        _previewGrid = null;
        _previewGridFor = -1;
        OnPropertyChanged(nameof(Members));
        OnPropertyChanged(nameof(MemberCount));
        OnPropertyChanged(nameof(PreviewMembers));
        OnPropertyChanged(nameof(PreviewCols));
        OnPropertyChanged(nameof(PreviewRows));
        OnPropertyChanged(nameof(PreviewGrid));
    }

    public BitmapSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value)) return;
            _icon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IconVisibility));
            OnPropertyChanged(nameof(PlaceholderVisibility));
        }
    }

    public Visibility IconVisibility => _icon is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlaceholderVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>整理模式多选高亮（不落盘，仅 UI）</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
