using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.ViewModels;

namespace Solar.App.Views;

public sealed partial class VersionsPage : PageBase
{
    public VersionsPage() : this(App.GetService<VersionsViewModel>())
    {
    }

    public VersionsPage(VersionsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        NavigationCacheMode = NavigationCacheMode.Disabled;
        SectionBar.SelectedKey = "Versions";
    }

    public new VersionsViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        SectionBar.SelectedKey = "Versions";
    }

    private void SectionBar_SectionSelected(object? sender, string key)
    {
        if (key == "Versions")
        {
            return;
        }

        Frame.Navigate(typeof(ContentPage), key, new SuppressNavigationTransitionInfo());
    }

    private void NewVersion_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(VersionCreatePage));

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id)
            {
                CommitButtonText = "选择此文件夹",
            };

            var folder = await picker.PickSingleFolderAsync();
            if (!string.IsNullOrEmpty(folder?.Path))
            {
                await ViewModel.AddFolderAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法打开文件夹选择器：" + ex.Message;
        }
    }

    private void SetupVersion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            Frame.Navigate(typeof(VersionSetupPage), item.Id);
        }
    }

    private void SelectVersion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.SelectVersionCommand.Execute(item);
        }
    }

    private void OpenVersionFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.OpenVersionFolderCommand.Execute(item);
        }
    }

    private void ToggleHidden_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.ToggleHiddenCommand.Execute(item);
        }
    }

    private void DeleteVersion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.DeleteCommand.Execute(item);
        }
    }

    /// <summary>列表里的心形按钮：切换收藏，条目会自己移动到收藏夹或移回原组。</summary>
    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.ToggleFavoriteCommand.Execute(item);
        }
    }

    private void VersionRow_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: VersionListItemViewModel item })
        {
            ViewModel.SelectVersionCommand.Execute(item);
        }
    }

    private static bool IsInsideButton(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is Button)
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private void VersionRow_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetRowHover(sender, isHovered: true);

    // 指针在行内移动（包括经过子按钮）时保持悬停背景
    private void VersionRow_PointerMoved(object sender, PointerRoutedEventArgs e) =>
        SetRowHover(sender, isHovered: true);

    private void VersionRow_PointerExited(object sender, PointerRoutedEventArgs e) =>
        SetRowHover(sender, isHovered: false);

    private void SetRowHover(object sender, bool isHovered)
    {
        if (sender is Border border)
        {
            border.Background = (Brush)Resources[isHovered
                ? "VersionRowHoverBrush"
                : "VersionRowTransparentBrush"];
        }
    }
}
