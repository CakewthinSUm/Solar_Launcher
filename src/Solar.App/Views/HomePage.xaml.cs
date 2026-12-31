using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Solar.App.ViewModels;
using Solar.Core.Versions;
using Windows.UI.ViewManagement;

namespace Solar.App.Views;

public sealed partial class HomePage : PageBase
{
    private Storyboard? _warningStoryboard;
    private RectangleGeometry? _warningClip;
    private bool _warningVisible;
    private bool _syncingFilterBar;

    public HomePage() : this(App.GetService<HomeViewModel>())
    {
    }

    public HomePage(HomeViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        // 展开/收起时按当前高度裁剪，避免文字溢出到卡片外面
        _warningClip = new RectangleGeometry();
        NoVersionWarning.Clip = _warningClip;
        NoVersionWarning.SizeChanged += (_, _) => UpdateWarningClip();

        Loaded += HomePage_Loaded;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public new HomeViewModel ViewModel { get; }

    private void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, SyncRecentFilterBar);
    }

    private void HeroTitleColumn_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0)
        {
            VersionTitleText.MaxWidth = Math.Max(120, e.NewSize.Width - 124);
        }
    }

    private void SyncRecentFilterBar()
    {
        var target = ViewModel.IsFavoritesFilter ? FavoritesFilterItem : RecentFilterItem;
        if (ReferenceEquals(RecentFilterBar.SelectedItem, target))
        {
            return;
        }

        _syncingFilterBar = true;
        try
        {
            RecentFilterBar.SelectedItem = target;
        }
        finally
        {
            _syncingFilterBar = false;
        }
    }

    private void GoToManage_Click(object sender, RoutedEventArgs e) =>
        (App.MainWindow as MainWindow)?.NavigateToManage();

    private void GoToAccounts_Click(object sender, RoutedEventArgs e) =>
        (App.MainWindow as MainWindow)?.NavigateToAccounts();

    private void GoToSettings_Click(object sender, RoutedEventArgs e) =>
        (App.MainWindow as MainWindow)?.NavigateToSettings();

    private void GoToDownload_Click(object sender, RoutedEventArgs e) =>
        (App.MainWindow as MainWindow)?.NavigateToDownloadMinecraft();

    private void GoToModDownload_Click(object sender, RoutedEventArgs e) =>
        (App.MainWindow as MainWindow)?.NavigateToModDownload();

    private void OpenMods_Click(object sender, RoutedEventArgs e) =>
        _ = NavigateToSelectedContentAsync("mods");

    private void OpenSaves_Click(object sender, RoutedEventArgs e) =>
        _ = NavigateToSelectedContentAsync("saves");

    private void OpenResourcePacks_Click(object sender, RoutedEventArgs e) =>
        _ = NavigateToSelectedContentAsync("resourcepacks");

    private void OpenShaders_Click(object sender, RoutedEventArgs e) =>
        _ = NavigateToSelectedContentAsync("shaderpacks");

    private async Task NavigateToSelectedContentAsync(string sectionKey)
    {
        await ViewModel.CommitSelectedVersionAsync();
        (App.MainWindow as MainWindow)?.NavigateToContent(sectionKey);
    }

    private void OpenVersionSetup_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedVersion is { } version)
        {
            (App.MainWindow as MainWindow)?.NavigateToVersionSetup(version.Id);
        }
    }

    private void VersionSwitcherFlyout_Opened(object sender, object e)
    {
        ViewModel.VersionSearchQuery = "";
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            VersionSearchBox.Focus(FocusState.Programmatic));
    }

    private void VersionFlyout_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GameVersion version)
        {
            ViewModel.SelectVersionCommand.Execute(version);
            VersionSwitcherFlyout.Hide();
        }
    }

    private void VersionFlyoutFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GameVersion version })
        {
            ViewModel.ToggleFavoriteCommand.Execute(version);
        }
    }

    private void ManageFromFlyout_Click(object sender, RoutedEventArgs e)
    {
        VersionSwitcherFlyout.Hide();
        (App.MainWindow as MainWindow)?.NavigateToManage();
    }

    private void ModProfileFlyout_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ModProfileChoiceItem choice)
        {
            ModProfileSwitcherFlyout.Hide();
            ViewModel.SwitchHomeModProfileCommand.Execute(choice);
        }
    }

    private void ManageModProfilesFromHome_Click(object sender, RoutedEventArgs e)
    {
        ModProfileSwitcherFlyout.Hide();
        (App.MainWindow as MainWindow)?.NavigateToContent("mods");
    }

    private void RecentFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingFilterBar || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        ViewModel.IsFavoritesFilter = tag == "favorites";
    }

    private void QuickCard_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetQuickCardVersion(sender) is { } version)
        {
            ViewModel.SelectVersionCommand.Execute(version);
        }
    }

    private void QuickCardLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetQuickCardVersion(sender) is { } version)
        {
            ViewModel.QuickLaunchVersionCommand.Execute(version);
        }
    }

    private void QuickCardFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (TryGetQuickCardVersion(sender) is { } version)
        {
            ViewModel.ToggleFavoriteCommand.Execute(version);
        }
    }

    private static GameVersion? TryGetQuickCardVersion(object sender) =>
        sender switch
        {
            FrameworkElement { Tag: GameVersion version } => version,
            FrameworkElement { DataContext: HomeVersionCardItem item } => item.Version,
            _ => null,
        };

    private void LaunchKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsLaunching || ShouldIgnoreEnterLaunch())
        {
            return;
        }

        if (ViewModel.LaunchCommand.CanExecute(null))
        {
            args.Handled = true;
            ViewModel.LaunchCommand.Execute(null);
        }
    }

    private bool ShouldIgnoreEnterLaunch()
    {
        if (XamlRoot is null)
        {
            return true;
        }

        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
            .Any(popup => popup.IsOpen && popup.Child is not ToolTip))
        {
            return true;
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot);
        return focused switch
        {
            NavigationViewItem navItem => !navItem.IsSelected,
            TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox or ComboBox
                or SelectorBarItem or ListViewItem or MenuFlyoutItem => true,
            Button { Name: "QuickCardButton" } => false,
            ButtonBase => true,
            _ => false,
        };
    }

    private void StatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ViewModel.DismissStatusMessage();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(HomeViewModel.IsNoVersionWarningOpen))
        {
            return;
        }

        if (ViewModel.IsNoVersionWarningOpen)
        {
            ShowNoVersionWarning();
        }
        else
        {
            HideNoVersionWarning();
        }
    }

    /// <summary>从 0 高度展开到内容高度，让空状态提示平滑长高。</summary>
    private void ShowNoVersionWarning()
    {
        if (_warningVisible)
        {
            return;
        }

        _warningVisible = true;
        StopWarningAnimation();

        NoVersionWarning.IsOpen = true;
        NoVersionWarning.Height = double.NaN;
        NoVersionWarning.Opacity = 1;
        NoVersionWarning.UpdateLayout();

        var targetHeight = Math.Max(NoVersionWarning.ActualHeight, NoVersionWarning.DesiredSize.Height);
        if (!AnimationsEnabled() || targetHeight <= 0)
        {
            NoVersionWarning.Height = double.NaN;
            UpdateWarningClip();
            return;
        }

        NoVersionWarning.Height = 0;
        NoVersionWarning.Opacity = 0;
        UpdateWarningClip();

        AnimateWarning(
            fromHeight: 0,
            toHeight: targetHeight,
            fromOpacity: 0,
            toOpacity: 1,
            duration: TimeSpan.FromMilliseconds(180),
            easing: EasingMode.EaseOut,
            onCompleted: () =>
            {
                NoVersionWarning.Height = double.NaN;
                NoVersionWarning.Opacity = 1;
                UpdateWarningClip();
            });
    }

    /// <summary>收起到 0 高度后再关闭，卡片跟着平滑缩回去。</summary>
    private void HideNoVersionWarning()
    {
        if (!_warningVisible)
        {
            return;
        }

        _warningVisible = false;
        StopWarningAnimation();

        var startHeight = NoVersionWarning.ActualHeight;
        if (!AnimationsEnabled() || startHeight <= 0)
        {
            ApplyWarningClosed();
            return;
        }

        AnimateWarning(
            fromHeight: startHeight,
            toHeight: 0,
            fromOpacity: NoVersionWarning.Opacity,
            toOpacity: 0,
            duration: TimeSpan.FromMilliseconds(150),
            easing: EasingMode.EaseIn,
            onCompleted: ApplyWarningClosed);
    }

    private void AnimateWarning(
        double fromHeight,
        double toHeight,
        double fromOpacity,
        double toOpacity,
        TimeSpan duration,
        EasingMode easing,
        Action onCompleted)
    {
        var heightAnimation = new DoubleAnimation
        {
            From = fromHeight,
            To = toHeight,
            Duration = new Duration(duration),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = easing },
        };
        var opacityAnimation = new DoubleAnimation
        {
            From = fromOpacity,
            To = toOpacity,
            Duration = new Duration(duration),
            EasingFunction = new CubicEase { EasingMode = easing },
        };

        Storyboard.SetTarget(heightAnimation, NoVersionWarning);
        Storyboard.SetTargetProperty(heightAnimation, "Height");
        Storyboard.SetTarget(opacityAnimation, NoVersionWarning);
        Storyboard.SetTargetProperty(opacityAnimation, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(heightAnimation);
        storyboard.Children.Add(opacityAnimation);
        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_warningStoryboard, storyboard))
            {
                _warningStoryboard = null;
                onCompleted();
            }
        };

        _warningStoryboard = storyboard;
        storyboard.Begin();
    }

    private void ApplyWarningClosed()
    {
        NoVersionWarning.IsOpen = false;
        NoVersionWarning.Height = double.NaN;
        NoVersionWarning.Opacity = 1;
        UpdateWarningClip();
    }

    private void StopWarningAnimation()
    {
        if (_warningStoryboard is { } storyboard)
        {
            _warningStoryboard = null;
            storyboard.Stop();
        }
    }

    private void UpdateWarningClip()
    {
        if (_warningClip is not null)
        {
            _warningClip.Rect = new Windows.Foundation.Rect(
                0,
                0,
                NoVersionWarning.ActualWidth,
                NoVersionWarning.ActualHeight);
        }
    }

    private static bool AnimationsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }
}
