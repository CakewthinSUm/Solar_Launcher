using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Solar.Core.Versions;

namespace Solar.App.ViewModels;

/// <summary>版本列表行包装模型：把核心层版本数据与列表选中的启动状态隔离开。</summary>
public sealed partial class VersionListItemViewModel : ObservableObject
{
    public VersionListItemViewModel(GameVersion version, bool isSelected)
    {
        Version = version;
        _isSelected = isSelected;
        _isFavorite = version.IsFavorite;
        _isHidden = version.IsHidden;
    }

    public GameVersion Version { get; }

    public string Id => Version.Id;

    public string Name => Version.Name;

    public string MinecraftVersion => Version.MinecraftVersion;

    public string DisplayLoader => Version.DisplayLoader;

    public string IsolationBadge => Version.IsolationBadge;

    public string? IconPath => Version.IconPath;

    public bool HasIcon => Version.HasIcon;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HiddenMenuText))]
    private bool _isHidden;

    public string HiddenMenuText => IsHidden ? "取消隐藏" : "隐藏版本";

    public void SyncFromVersion(bool isSelected)
    {
        IsSelected = isSelected;
        IsFavorite = Version.IsFavorite;
        IsHidden = Version.IsHidden;
    }
}

/// <summary>
/// 版本列表里的一个可折叠分组。分组对象在页面生命周期内保持不变，
/// 只更新 <see cref="Versions"/> 的内容，这样重新分组时展开状态和滚动位置都不会丢。
/// </summary>
public sealed partial class VersionGroupViewModel : ObservableObject
{
    public VersionGroupViewModel(VersionGroupKind kind)
    {
        Kind = kind;
        Title = VersionGrouping.GetTitle(kind);
    }

    public VersionGroupKind Kind { get; }

    public string Title { get; }

    public ObservableCollection<VersionListItemViewModel> Versions { get; } = new();

    public int Count => Versions.Count;

    /// <summary>分组标题右侧的数量，如 <c>(18)</c>。</summary>
    public string CountText => $"({Count})";

    public bool IsEmpty => Count == 0;

    /// <summary>收藏夹始终显示；其余分组没有内容时整组收起。</summary>
    public bool IsVisible => Kind == VersionGroupKind.Favorites || Count > 0;

    [ObservableProperty]
    private bool _isExpanded = true;

    /// <summary>用新的分组结果刷新内容；版本顺序没变时只原地同步选中与状态，避免重排视觉树。</summary>
    public void Apply(IReadOnlyList<GameVersion> versions, string? selectedVersionId)
    {
        if (Versions.Select(v => v.Version).SequenceEqual(versions))
        {
            foreach (var item in Versions)
            {
                item.SyncFromVersion(string.Equals(item.Id, selectedVersionId, StringComparison.Ordinal));
            }

            return;
        }

        Versions.Clear();
        foreach (var version in versions)
        {
            var isSelected = string.Equals(version.Id, selectedVersionId, StringComparison.Ordinal);
            Versions.Add(new VersionListItemViewModel(version, isSelected));
        }

        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsVisible));
    }

    public void UpdateSelection(string? selectedVersionId)
    {
        foreach (var item in Versions)
        {
            item.IsSelected = string.Equals(item.Id, selectedVersionId, StringComparison.Ordinal);
        }
    }
}
