using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.ViewModels;
using Solar.Core.Content;

namespace Solar.App.Views;

public sealed partial class ContentPage : PageBase
{
    public ContentPage() : this(App.GetService<ContentViewModel>())
    {
    }

    public ContentPage(ContentViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        // 这一页要在 Mods / 资源包 / 光影 / 存档 之间切换。
        // 禁用页面缓存，保证每次重建时分区栏和当前激活版本状态都能可靠同步。
        NavigationCacheMode = NavigationCacheMode.Disabled;
    }

    public new ContentViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var key = e.Parameter as string ?? ViewModel.Section.Key;
        SectionBar.SelectedKey = key;

        var kind = ContentSectionInfo.FromKey(key).Kind;
        var canToggle = kind is ContentKind.Mods or ContentKind.ResourcePacks or ContentKind.ShaderPacks;
        ContentListView.SelectionMode = canToggle
            ? ListViewSelectionMode.Multiple
            : ListViewSelectionMode.Single;

        if (StatusFilterBar.Items.Count > 0)
        {
            StatusFilterBar.SelectedItem = StatusFilterBar.Items[0];
        }
    }

    private void SectionBar_SectionSelected(object? sender, string key)
    {
        if (key == "Versions")
        {
            Frame.Navigate(typeof(VersionsPage), null, new SuppressNavigationTransitionInfo());
            return;
        }

        Frame.Navigate(typeof(ContentPage), key, new SuppressNavigationTransitionInfo());
    }

    private void GoToVersions_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(VersionsPage), null, new SuppressNavigationTransitionInfo());

    private void VersionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveVersion is { } version)
        {
            Frame.Navigate(typeof(VersionSetupPage), version.Id);
        }
    }

    private void StatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ViewModel.StatusMessage = null;

    private void ErrorInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ViewModel.ErrorMessage = null;

    private async void ImportFiles_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
            {
                CommitButtonText = "导入",
            };
            picker.FileTypeFilter.Add("*");

            var files = await picker.PickMultipleFilesAsync();
            var paths = files?
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrEmpty(p))
                .ToArray() ?? [];

            if (paths.Length > 0)
            {
                await ViewModel.ImportAsync(paths);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法打开文件选择器：" + ex.Message;
        }
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id)
            {
                CommitButtonText = "导入",
            };

            var folder = await picker.PickSingleFolderAsync();
            if (folder?.Path is { Length: > 0 } path)
            {
                await ViewModel.ImportAsync([path]);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法打开文件夹选择器：" + ex.Message;
        }
    }

    private void StatusFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        ViewModel.StatusFilter = tag switch
        {
            "Enabled" => ContentStatusFilter.Enabled,
            "Disabled" => ContentStatusFilter.Disabled,
            _ => ContentStatusFilter.All,
        };
    }

    private void ContentListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = ContentListView.SelectedItems
            .OfType<ContentListItemViewModel>()
            .ToList();
        ViewModel.UpdateSelection(selected);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e) =>
        ContentListView.SelectedItems.Clear();

    private void TogglePackEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            ViewModel.TogglePackEnabledCommand.Execute(item);
        }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            ViewModel.RevealCommand.Execute(item);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            ViewModel.DeleteCommand.Execute(item);
        }
    }
}
