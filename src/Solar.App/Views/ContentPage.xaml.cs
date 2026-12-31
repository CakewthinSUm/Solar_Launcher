using Microsoft.UI.Text;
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
using Windows.UI.Text;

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

        NavigationCacheMode = NavigationCacheMode.Disabled;

        ViewModel.GoToVersionsRequested += (_, _) =>
            Frame.Navigate(typeof(VersionsPage), null, new SuppressNavigationTransitionInfo());
    }

    public new ContentViewModel ViewModel { get; }

    public static Visibility AndVisible(bool a, bool b) =>
        a && b ? Visibility.Visible : Visibility.Collapsed;

    public static string SortIndicator(ContentSortColumn current, bool descending, string columnName) =>
        Enum.TryParse<ContentSortColumn>(columnName, ignoreCase: true, out var target) && current == target
            ? descending ? "▼" : "▲"
            : "";

    public static Brush FunnelIconBrush(bool hasActiveFilters) =>
        hasActiveFilters
            ? GetThemeBrush("AccentTextFillColorPrimaryBrush")
            : GetThemeBrush("TextFillColorPrimaryBrush");

    public static Brush MutedIfMissingBrush(bool hasValue) =>
        hasValue
            ? GetThemeBrush("TextFillColorSecondaryBrush")
            : GetThemeBrush("TextFillColorTertiaryBrush");

    public static Brush LoaderTextBrush(string loader) => loader switch
    {
        "Fabric" => GetThemeBrush("TextFillColorSecondaryBrush"),
        "NeoForge" or "Forge" => GetThemeBrush("SystemFillColorCautionBrush"),
        "Quilt" => GetThemeBrush("AccentTextFillColorPrimaryBrush"),
        "—" or "" => GetThemeBrush("TextFillColorTertiaryBrush"),
        _ => GetThemeBrush("TextFillColorSecondaryBrush"),
    };

    public static Brush ProfileCellBrush(bool hasProfiles) =>
        hasProfiles
            ? GetThemeBrush("AccentTextFillColorPrimaryBrush")
            : GetThemeBrush("TextFillColorTertiaryBrush");

    public static Brush StatusTextBrush(string status) => status switch
    {
        "已启用" => GetThemeBrush("SystemFillColorSuccessBrush"),
        "可更新" => GetThemeBrush("AccentTextFillColorPrimaryBrush"),
        "冲突" => GetThemeBrush("SystemFillColorCautionBrush"),
        _ => GetThemeBrush("TextFillColorTertiaryBrush"),
    };

    public static ImageSource? ToLocalImageSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            return null;
        }

        try
        {
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 64,
                DecodePixelType = DecodePixelType.Logical,
            };
            if (!path.Contains("contentcache", StringComparison.OrdinalIgnoreCase))
            {
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            }

            bitmap.UriSource = new Uri(path);
            return bitmap;
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            return null;
        }
    }

    public static ImageSource? ToOnlineImageSource(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return new BitmapImage(uri)
        {
            DecodePixelWidth = 64,
            DecodePixelType = DecodePixelType.Logical,
        };
    }

    public static FontWeight BoolToFontWeight(bool isSelected) =>
        isSelected ? FontWeights.SemiBold : FontWeights.Normal;

    public static string ProfileGlyph(bool isActive) =>
        isActive ? "\uE73E" : "\uE8F1";

    public static Brush SidebarItemBackground(bool isSelected) =>
        isSelected
            ? GetThemeBrush("SubtleFillColorSecondaryBrush")
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public static Brush LibraryTextBrush(bool isSelected, bool isWarning) =>
        isWarning
            ? GetThemeBrush("SystemFillColorCautionBrush")
            : isSelected
                ? GetThemeBrush("AccentTextFillColorPrimaryBrush")
                : GetThemeBrush("TextFillColorPrimaryBrush");

    public static Brush ProfileTitleBrush(bool isSelected) =>
        isSelected
            ? GetThemeBrush("AccentTextFillColorPrimaryBrush")
            : GetThemeBrush("TextFillColorPrimaryBrush");

    public static Brush ProfileIconBrush(bool isActive) =>
        isActive
            ? GetThemeBrush("SystemFillColorSuccessBrush")
            : GetThemeBrush("TextFillColorSecondaryBrush");

    public static Brush BannerBackground(bool isError, bool isWarning, bool isSuccess) =>
        isError
            ? GetThemeBrush("SystemFillColorCriticalBackgroundBrush")
            : isWarning
                ? GetThemeBrush("SystemFillColorCautionBackgroundBrush")
                : isSuccess
                    ? GetThemeBrush("SystemFillColorSuccessBackgroundBrush")
                    : GetThemeBrush("ControlFillColorSecondaryBrush");

    public static Brush BannerForeground(bool isError, bool isWarning, bool isSuccess) =>
        isError
            ? GetThemeBrush("SystemFillColorCriticalBrush")
            : isWarning
                ? GetThemeBrush("SystemFillColorCautionBrush")
                : isSuccess
                    ? GetThemeBrush("SystemFillColorSuccessBrush")
                    : GetThemeBrush("AccentTextFillColorPrimaryBrush");

    private static Brush GetThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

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
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        ViewModel.CancelBackgroundWork(stopWatcher: true);
    }

    private void RefreshAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.HasActiveVersion)
        {
            ViewModel.LoadCommand.Execute(null);
            args.Handled = true;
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

    private void VersionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveVersion is { } version)
        {
            Frame.Navigate(typeof(VersionSetupPage), version.Id);
        }
    }

    private void AllProfilesNav_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SelectAllProfilesOverview();

    private void ProfileCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice })
        {
            ViewModel.SelectSidebarProfile(choice);
        }
    }

    private async void ProfileCardSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice })
        {
            await ViewModel.ActivateProfileAsync(choice.Id);
        }
    }

    private void ProfileCardOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice })
        {
            ViewModel.SelectSidebarProfile(choice);
        }
    }

    private void ProfileCardMembers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice } && choice.Id is { } id)
        {
            ViewModel.EditProfileMembersCommand.Execute(id);
        }
    }

    private void ProfileCardEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice } && choice.Id is { } id)
        {
            ViewModel.EditProfileCommand.Execute(id);
        }
    }

    private async void ImportProfileFolder_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id)
            {
                CommitButtonText = "导入为 Mod 集",
            };
            var folder = await picker.PickSingleFolderAsync();
            if (folder?.Path is { Length: > 0 } path)
            {
                await ViewModel.ImportProfileFromFolderAsync(path);
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法打开文件夹选择器：" + ex.Message;
        }
    }

    private void LibraryNavListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ContentLibraryNavItem item)
        {
            ViewModel.SelectLibraryFilter(item.Filter);
        }
    }

    private void SidebarProfilesListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ModProfileChoiceItem choice)
        {
            ViewModel.SelectSidebarProfile(choice);
        }
    }

    private async void SidebarProfileItem_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModProfileChoiceItem choice })
        {
            await ViewModel.ActivateProfileAsync(choice.Id);
        }
    }

    private void SidebarProfileContextFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout
            || flyout.Target is not FrameworkElement { DataContext: ModProfileChoiceItem choice }
            || choice.Id is not { } profileId)
        {
            return;
        }

        flyout.Items.Clear();

        if (!choice.IsActive)
        {
            flyout.Items.Add(CreateMenuItem(
                "切换为此集",
                "\uE73E",
                () => _ = ViewModel.ActivateProfileAsync(profileId)));
        }

        flyout.Items.Add(CreateMenuItem(
            "编辑成员…",
            "\uE71D",
            () => ViewModel.EditProfileMembersCommand.Execute(profileId)));
        flyout.Items.Add(CreateMenuItem(
            "重命名 / 改环境",
            "\uE70F",
            () => ViewModel.EditProfileCommand.Execute(profileId)));
        flyout.Items.Add(CreateMenuItem(
            "复制 Mod 集",
            "\uE8C8",
            () => ViewModel.DuplicateProfileByIdCommand.Execute(profileId)));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateMenuItem(
            "删除 Mod 集",
            "\uE74D",
            () => ViewModel.DeleteProfileByIdCommand.Execute(profileId)));
    }

    private void MoreMenuFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Items.Clear();

        if (ViewModel.IsViewingProfile && ViewModel.ViewingProfileId is { } viewingId)
        {
            flyout.Items.Add(CreateMenuItem(
                "重命名 / 改环境",
                "\uE70F",
                () => ViewModel.EditProfileCommand.Execute(viewingId)));
            flyout.Items.Add(CreateMenuItem(
                "复制 Mod 集",
                "\uE8C8",
                () => ViewModel.DuplicateProfileByIdCommand.Execute(viewingId)));
            flyout.Items.Add(CreateMenuItem(
                "删除 Mod 集",
                "\uE74D",
                () => ViewModel.DeleteProfileByIdCommand.Execute(viewingId)));
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (ViewModel.IsModsSection && ViewModel.HasActiveProfile)
        {
            flyout.Items.Add(CreateMenuItem(
                "切换至自由模式（不限集）",
                "\uE711",
                () => ViewModel.SwitchToFreeModeCommand.Execute(null)));
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (ViewModel.CanToggleEnabled)
        {
            var onlyEnabledToggle = new ToggleMenuFlyoutItem
            {
                Text = "仅更新已启用",
                IsChecked = ViewModel.OnlyUpdateEnabled,
                IsEnabled = ViewModel.CanChangeUpdateScope,
            };
            onlyEnabledToggle.Click += (_, _) => ViewModel.OnlyUpdateEnabled = onlyEnabledToggle.IsChecked;
            flyout.Items.Add(onlyEnabledToggle);
        }

        flyout.Items.Add(CreateMenuItem(
            "打开当前目录",
            "\uE8B7",
            () => ViewModel.OpenFolderCommand.Execute(null)));

        if (ViewModel.IsModsSection)
        {
            flyout.Items.Add(CreateMenuItem(
                "打开 modslibrary 仓库",
                "\uE8F1",
                () => ViewModel.OpenModsLibraryCommand.Execute(null)));
        }

        if (ViewModel.HasBackups)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem(
                ViewModel.BackupButtonText,
                "\uE74D",
                () => ViewModel.CleanBackupsCommand.Execute(null)));
        }
    }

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
            picker.FileTypeFilter.Add(ViewModel.Section.Kind == ContentKind.Saves ? ".zip" : "*");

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

    private void SelectAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (SelectAllCheckBox.IsChecked == true)
        {
            ContentListView.SelectAll();
        }
        else
        {
            ContentListView.SelectedItems.Clear();
        }
    }

    private void ContentListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = ContentListView.SelectedItems
            .OfType<ContentListItemViewModel>()
            .ToList();
        ViewModel.UpdateSelection(selected);

        if (SelectAllCheckBox is not null)
        {
            SelectAllCheckBox.IsChecked = selected.Count == 0
                ? false
                : selected.Count == ViewModel.Items.Count && ViewModel.Items.Count > 0
                    ? true
                    : null;
        }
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

    private void ItemContextFlyout_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout
            || flyout.Target is not FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            return;
        }

        flyout.Items.Clear();

        var selected = ContentListView.SelectedItems
            .OfType<ContentListItemViewModel>()
            .ToList();

        if (selected.Count > 1 && selected.Contains(item))
        {
            BuildMultiSelectMenu(flyout, selected);
        }
        else
        {
            BuildSingleItemMenu(flyout, item);
        }
    }

    private void BuildSingleItemMenu(MenuFlyout flyout, ContentListItemViewModel item)
    {
        if (item.CanToggle)
        {
            var toggleItem = CreateMenuItem(
                ViewModel.IsViewingProfile && !ViewModel.IsViewingActiveProfile ? "从此集移出" : item.ToggleButtonText,
                ViewModel.IsViewingProfile && !ViewModel.IsViewingActiveProfile ? "\uE711" : item.ToggleButtonGlyph,
                () => ViewModel.TogglePackEnabledCommand.Execute(item));
            flyout.Items.Add(toggleItem);
        }

        if (item.CanUpdateItem)
        {
            flyout.Items.Add(CreateMenuItem(
                $"更新至 {item.UpdateCandidate!.VersionNumber}",
                "\uE896",
                () => ViewModel.UpdateItemCommand.Execute(item)));
        }

        if (ViewModel.IsModsSection && ViewModel.HasAnyProfiles && !item.Pack.IsDirectory)
        {
            var sub = new MenuFlyoutSubItem
            {
                Text = "所属 Mod 集",
                Icon = new FontIcon { Glyph = "\uE8F1" },
            };
            foreach (var choice in ViewModel.ProfileChoices.Where(p => p.IsRealProfile))
            {
                var profileId = choice.Id!;
                var toggle = new ToggleMenuFlyoutItem
                {
                    Text = choice.Name,
                    IsChecked = ViewModel.IsFileInProfile(item, profileId),
                };
                toggle.Click += (_, _) => ViewModel.ToggleItemProfileMembership(item, profileId, toggle.IsChecked);
                sub.Items.Add(toggle);
            }

            flyout.Items.Add(sub);
        }

        if (flyout.Items.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        flyout.Items.Add(CreateMenuItem("查看详情", "\uE946", () => OpenDetail(item)));
        flyout.Items.Add(CreateMenuItem("在资源管理器中定位", "\uE8B7", () => ViewModel.RevealCommand.Execute(item)));
        flyout.Items.Add(CreateMenuItem("复制完整文件名", "\uE8C8", () => CopyFileNames([item])));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateMenuItem("删除", "\uE74D", () => ViewModel.DeleteCommand.Execute(item)));
    }

    private void BuildMultiSelectMenu(MenuFlyout flyout, IReadOnlyList<ContentListItemViewModel> selected)
    {
        if (ViewModel.CanToggleEnabled)
        {
            var enableCount = ViewModel.SelectedEnableCount;
            var enableItem = CreateMenuItem(
                enableCount > 0 ? $"启用 ({enableCount})" : "启用",
                "\uE930",
                () => ViewModel.EnableSelectedCommand.Execute(null));
            enableItem.IsEnabled = ViewModel.CanEnableSelected;
            flyout.Items.Add(enableItem);

            var disableCount = ViewModel.SelectedDisableCount;
            var disableItem = CreateMenuItem(
                disableCount > 0 ? $"禁用 ({disableCount})" : "禁用",
                "\uF140",
                () => ViewModel.DisableSelectedCommand.Execute(null));
            disableItem.IsEnabled = ViewModel.CanDisableSelected;
            flyout.Items.Add(disableItem);
        }

        if (ViewModel.SelectedUpdatableCount > 0)
        {
            var updateItem = CreateMenuItem(
                $"更新 ({ViewModel.SelectedUpdatableCount})",
                "\uE896",
                () => ViewModel.UpdateSelectedCommand.Execute(null));
            updateItem.IsEnabled = ViewModel.CanUpdateSelected;
            flyout.Items.Add(updateItem);
        }

        if (ViewModel.IsModsSection && ViewModel.HasAnyProfiles)
        {
            var sub = new MenuFlyoutSubItem
            {
                Text = "加入 Mod 集",
                Icon = new FontIcon { Glyph = "\uE8F1" },
            };
            foreach (var choice in ViewModel.ProfileChoices.Where(p => p.IsRealProfile))
            {
                var profileId = choice.Id!;
                var addItem = new MenuFlyoutItem { Text = choice.Name };
                addItem.Click += (_, _) => ViewModel.AddSelectedToProfile(profileId);
                sub.Items.Add(addItem);
            }

            flyout.Items.Add(sub);
        }

        if (flyout.Items.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        flyout.Items.Add(CreateMenuItem(
            $"复制文件名 ({selected.Count})",
            "\uE8C8",
            () => CopyFileNames(selected)));
        flyout.Items.Add(CreateMenuItem(
            "取消选择",
            "\uE711",
            () => ContentListView.SelectedItems.Clear()));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateMenuItem(
            $"删除 ({selected.Count})",
            "\uE74D",
            () => ViewModel.DeleteSelectedCommand.Execute(null)));
    }

    private static MenuFlyoutItem CreateMenuItem(string text, string glyph, Action onClick)
    {
        var menuItem = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph },
        };
        menuItem.Click += (_, _) => onClick();
        return menuItem;
    }

    private void CopyFileNames(IReadOnlyList<ContentListItemViewModel> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            var text = string.Join(Environment.NewLine, items.Select(i => i.Pack.Name));
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ViewModel.StatusMessage = items.Count == 1
                ? $"已复制：{items[0].Pack.Name}"
                : $"已复制 {items.Count} 个文件名";
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "复制失败：" + ex.Message;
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

    private void LocalIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentListItemViewModel item })
        {
            item.MarkLocalIconFailed();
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
