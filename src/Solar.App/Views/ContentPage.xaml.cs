using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.ViewModels;
using Solar.Core.Content;
using Windows.ApplicationModel.DataTransfer;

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

    /// <summary>安全转换在线图标 URL；空值或非法地址返回 null，避免 x:Bind 调用 ConvertValue 崩溃。</summary>
    public static ImageSource? ToOnlineImageSource(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? new BitmapImage(uri)
            : null;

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

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        ViewModel.CancelBackgroundWork();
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
            if (ViewModel.Section.Kind == ContentKind.Saves)
            {
                picker.FileTypeFilter.Add(".zip");
            }
            else
            {
                picker.FileTypeFilter.Add("*");
            }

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
            "Updatable" => ContentStatusFilter.Updatable,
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

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (!ViewModel.HasActiveVersion || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = ViewModel.DropOverlayTitle;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void Page_DragLeave(object sender, DragEventArgs e) =>
        DropOverlay.Visibility = Visibility.Collapsed;

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!ViewModel.HasActiveVersion || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items
                .Select(i => i.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();

            if (paths.Length > 0)
            {
                await ViewModel.ImportAsync(paths);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法导入拖入的文件：" + ex.Message;
        }
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            OpenDetail(item);
        }
    }

    private void ItemRow_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            OpenDetail(item);
        }
    }

    private void OpenDetail(ContentListItemViewModel item) =>
        Frame.Navigate(typeof(ContentDetailPage), ViewModel.BuildDetailRequest(item));

    private void UpdateItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            ViewModel.UpdateItemCommand.Execute(item);
        }
    }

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

    private void CopyFileName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(item.Pack.Name);
            Clipboard.SetContent(package);
            ViewModel.StatusMessage = $"已复制：{item.Pack.Name}";
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "复制失败：" + ex.Message;
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            ViewModel.DeleteCommand.Execute(item);
        }
    }

    private void OnlineIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            item.MarkOnlineIconFailed();
        }
    }

    private static bool IsInsideButton(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is Button or CheckBox)
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }
}
