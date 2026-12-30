using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.Services;
using Solar.App.ViewModels;
using Solar.App.Views;
using Solar.Core.Accounts;
using Solar.Core.Launch;

namespace Solar.App;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private const int WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInstance, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private IntPtr _smallIcon;
    private IntPtr _bigIcon;

    /// <summary>
    /// 最小窗口尺寸（逻辑像素）。取 800×600：再窄侧栏会退到只剩图标，
    /// 页面里的表单和卡片（版本页的四列表单、设置页的说明文字）就挤不下了。
    /// </summary>
    private const int MinimumLogicalWidth = 800;
    private const int MinimumLogicalHeight = 600;

    /// <summary>最近一次导航携带的参数，用于判断同一个页面的不同分区是否需要重新导航。</summary>
    private object? _currentParameter;

    /// <summary>上次停留的下载子分区；点父项「下载」时回到这里，而不是每次都跳到 Minecraft。</summary>
    private NavigationViewItem _lastDownloadItem;

    /// <summary>用户已决定离开设置页，本次重新发起的导航不再询问一次。</summary>
    private bool _leavingSettingsConfirmed;

    /// <summary>正在询问是否保存设置；期间忽略新的导航请求，避免叠出多个对话框。</summary>
    private bool _askingToSaveSettings;

    private readonly TaskbarProgressService _taskbarProgress = App.GetService<TaskbarProgressService>();
    private readonly AppUpdateCoordinator _updateCoordinator = App.GetService<AppUpdateCoordinator>();
    private readonly GameProcessCoordinator _processCoordinator = App.GetService<GameProcessCoordinator>();
    private readonly McpHostCoordinator _mcpCoordinator = App.GetService<McpHostCoordinator>();
    private readonly IAccountStore _accountStore = App.GetService<IAccountStore>();
    private readonly IAvatarCacheService _avatarCache = App.GetService<IAvatarCacheService>();
    private readonly ObservableCollection<HomeAccountItem> _sidebarAccounts = new();

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ApplyWindowIcon();
        ResizeToLogicalSize(1180, 760);
        ApplyMinimumSize();

        App.RegisterMainWindow(this);

        // 把窗口句柄交给任务栏进度服务，之后下载进度就能画在任务栏图标上
        _taskbarProgress.Attach(WinRT.Interop.WindowNative.GetWindowHandle(this));

        _updateCoordinator.PropertyChanged += UpdateCoordinator_PropertyChanged;
        _processCoordinator.PropertyChanged += ProcessCoordinator_PropertyChanged;
        Closed += (_, _) =>
        {
            _updateCoordinator.PropertyChanged -= UpdateCoordinator_PropertyChanged;
            _processCoordinator.PropertyChanged -= ProcessCoordinator_PropertyChanged;
            _processCoordinator.CloseAllLogWindows();
            _mcpCoordinator.Shutdown();
        };
        SyncUpdateInfoBar();
        RunningGamesListView.ItemsSource = _processCoordinator.RunningSessions;
        SyncRunningGamesPill();
        SidebarAccountsListView.ItemsSource = _sidebarAccounts;
        _ = RefreshSidebarAccountAsync();

        // 还没进过下载页时，点父项默认落在 Minecraft 分区
        _lastDownloadItem = MinecraftNavItem;

        // 首页与导航项同一次导航，避免启动时出现两次页面切换动画
        NavigateTo(typeof(HomePage), null);
    }

    private void UpdateCoordinator_PropertyChanged(object? sender, PropertyChangedEventArgs e) => SyncUpdateInfoBar();

    private void ProcessCoordinator_PropertyChanged(object? sender, PropertyChangedEventArgs e) => SyncRunningGamesPill();

    private void SyncRunningGamesPill()
    {
        RunningGamesButton.Visibility = _processCoordinator.HasRunningGames
            ? Visibility.Visible
            : Visibility.Collapsed;
        RunningGamesText.Text = _processCoordinator.RunningPillText;
    }

    private void RunningGameLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameProcessSession session })
        {
            RunningGamesFlyout.Hide();
            _processCoordinator.ShowLogWindow(session);
        }
    }

    private void RunningGameKill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameProcessSession session })
        {
            RunningGamesFlyout.Hide();
            _ = _processCoordinator.RequestKillSessionAsync(session);
        }
    }

    private void SyncUpdateInfoBar()
    {
        UpdateInfoBar.IsOpen = _updateCoordinator.ShowBanner;
        UpdateInfoBar.Title = _updateCoordinator.BannerTitle;
        UpdateInfoBar.Message = _updateCoordinator.BannerMessage;
        UpdateInfoBar.IsClosable = !_updateCoordinator.IsDownloading;

        UpdateDownloadProgressBar.Visibility = _updateCoordinator.IsDownloading
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateDownloadProgressBar.Value = _updateCoordinator.DownloadProgress;
        UpdateActionButton.Content = _updateCoordinator.IsDownloading ? "取消下载" : "查看更新";
    }

    private void UpdateInfoBar_CloseButtonClick(InfoBar sender, object args) => _updateCoordinator.DismissBanner();

    private void UpdateActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCoordinator.IsDownloading)
        {
            _updateCoordinator.CancelDownload();
            return;
        }

        _ = _updateCoordinator.ShowUpdateDialogAndInstallAsync();
    }

    /// <summary>
    /// 设置窗口图标。
    /// <para>
    /// 单文件发布时程序从临时解压目录运行，相对路径 <c>Assets/AppIcon.ico</c> 不一定找得到，
    /// 而且任务栏用的是小图标（16×16），只设大图标时任务栏仍会显示默认图标。
    /// 这里两个尺寸都显式设置，找不到 ico 时回退到 exe 内嵌图标。
    /// </para>
    /// </summary>
    private void ApplyWindowIcon()
    {
        var iconPath = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
            Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "Assets", "AppIcon.ico"),
        }.FirstOrDefault(File.Exists);

        if (iconPath is not null)
        {
            _smallIcon = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 16, 16, LrLoadFromFile);
            _bigIcon = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 32, 32, LrLoadFromFile);
        }
        else if (Environment.ProcessPath is { } exe
                 && ExtractIconEx(exe, 0, out var large, out var small, 1) > 0)
        {
            _bigIcon = large;
            _smallIcon = small;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (_smallIcon != IntPtr.Zero)
        {
            SendMessage(hwnd, WmSetIcon, IconSmall, _smallIcon);
        }

        if (_bigIcon != IntPtr.Zero)
        {
            SendMessage(hwnd, WmSetIcon, IconBig, _bigIcon);
        }

        Closed += (_, _) =>
        {
            // 句柄用完要销毁，但必须等窗口关闭之后
            if (_smallIcon != IntPtr.Zero)
            {
                DestroyIcon(_smallIcon);
            }

            if (_bigIcon != IntPtr.Zero)
            {
                DestroyIcon(_bigIcon);
            }
        };
    }

    /// <summary>AppWindow 使用物理像素，按当前 DPI 换算成逻辑尺寸，保证各缩放下观感一致。</summary>
    private void ResizeToLogicalSize(int width, int height)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
    }

    /// <summary>
    /// 最小窗口尺寸。以逻辑像素给出，再按当前 DPI 换算成物理像素——
    /// <c>PreferredMinimumWidth</c> 收的是物理像素，而 125%/150% 缩放下
    /// 直接填逻辑值会让窗口缩得比预期小。
    /// </summary>
    private void ApplyMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        presenter.PreferredMinimumWidth = (int)(MinimumLogicalWidth * scale);
        presenter.PreferredMinimumHeight = (int)(MinimumLogicalHeight * scale);
    }

    private void AppTitleBar_PaneToggleRequested(TitleBar sender, object args) =>
        NavView.IsPaneOpen = !NavView.IsPaneOpen;

    /// <summary>标题栏的返回键：没有可回退的页面时禁用，避免点了没反应。</summary>
    private void AppTitleBar_BackRequested(TitleBar sender, object args)
    {
        if (!ContentFrame.CanGoBack)
        {
            return;
        }

        // 返回同样算离开设置页
        if (TryDeferLeavingSettings(null, ContentFrame.GoBack))
        {
            return;
        }

        ContentFrame.GoBack();
    }

    private bool _syncingNav;

    /// <summary>供子页面（如主页 InfoBar 快捷操作）跳转并保持侧边栏同步。</summary>
    public void NavigateToManage() => NavigateTo(typeof(VersionsPage), null);

    public void NavigateToVersionSetup(string versionId) =>
        NavigateTo(typeof(VersionSetupPage), versionId);

    public void NavigateToContent(string sectionKey = "mods") =>
        NavigateTo(typeof(ContentPage), sectionKey);

    public void NavigateToAccounts() => NavigateTo(typeof(AccountsPage), null);

    public void NavigateToSettings() => NavigateTo(typeof(SettingsPage), null);

    public void NavigateToModDownload() => NavigateTo(typeof(AddonDownloadPage), "mod");

    public void NavigateToDownloadMinecraft() => NavigateTo(typeof(DownloadPage), "minecraft");

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack;

        // 页面自己发起的导航（管理页里的分区栏）不经过 NavigateTo，
        // 这里同步一次参数，免得之后点侧边栏时把同一页误判成另一个分区。
        _currentParameter = e.Parameter;
        SyncNavSelection(e.SourcePageType, e.Parameter);
        _ = RefreshSidebarAccountAsync();
    }

    private void SyncNavSelection(Type? pageType, object? parameter)
    {
        NavigationViewItem? target = pageType switch
        {
            var t when t == typeof(HomePage) => HomeNavItem,
            var t when t == typeof(VersionsPage) || t == typeof(VersionSetupPage) || t == typeof(ContentPage) || t == typeof(ContentDetailPage) => ManageNavItem,
            var t when t == typeof(AccountsPage) => AccountsNavItem,
            var t when t == typeof(SettingsPage) => SettingsNavItem,
            var t when t == typeof(DownloadPage) || t == typeof(VersionCreatePage) => MinecraftNavItem,
            var t when t == typeof(AddonDownloadPage) || t == typeof(AddonProjectPage) =>
                FindDownloadNavItem(parameter as string) ?? _lastDownloadItem,
            _ => null,
        };

        if (target is null || ReferenceEquals(NavView.SelectedItem, target))
        {
            return;
        }

        _syncingNav = true;
        try
        {
            if (DownloadNavItem.MenuItems.Contains(target))
            {
                _lastDownloadItem = target;
                ExpandAndSelect(DownloadNavItem, target);
            }
            else
            {
                NavView.SelectedItem = target;
            }
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private NavigationViewItem? FindDownloadNavItem(string? sectionKey)
    {
        if (string.IsNullOrWhiteSpace(sectionKey))
        {
            return null;
        }

        var expectedTag = "download-" + sectionKey;
        return DownloadNavItem.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, expectedTag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 父项「下载」是 <c>SelectsOnInvoked=False</c>：点击只展开/收起，自己不参与选中，
    /// 页面切到上次停留的子分区，选中项等父项展开后再补上。
    /// <para>
    /// 「管理」是可选中项，第一次点击由 <see cref="NavView_SelectionChanged"/> 导航；
    /// 这里再处理一次，是为了让已经在管理里（例如停在 Mods）时再点一次能回到版本列表。
    /// </para>
    /// </summary>
    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem { Tag: string parentTag })
        {
            return;
        }

        switch (parentTag)
        {
            case "download":
                NavigateToDownloadSection(_lastDownloadItem);
                ExpandAndSelect(DownloadNavItem, _lastDownloadItem);
                break;

            case "manage":
                NavigateTo(typeof(VersionsPage), null);
                break;

            case "sidebar-account":
                _ = RefreshSidebarAccountAsync();
                FlyoutBase.ShowAttachedFlyout(SidebarAccountNavItem);
                break;
        }
    }

    public static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility CollapsedIf(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static ImageSource? ToLocalImageSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        return Uri.TryCreate(path, UriKind.Absolute, out var uri)
            ? new BitmapImage(uri)
            : null;
    }

    private async Task RefreshSidebarAccountAsync()
    {
        try
        {
            var accounts = await _accountStore.GetAllAsync();
            var active = accounts.FirstOrDefault(a => a.Id == _accountStore.ActiveAccountId);

            _sidebarAccounts.Clear();
            foreach (var account in accounts)
            {
                var cached = _avatarCache.TryGetCachedPath(account.Id);
                _sidebarAccounts.Add(new HomeAccountItem(account, account.Id == active?.Id, cached));
            }

            SidebarAccountsListView.Visibility = _sidebarAccounts.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            SidebarNoAccountsText.Visibility = _sidebarAccounts.Count > 0
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (active is null)
            {
                SidebarAccountNameText.Text = "未登录";
                ToolTipService.SetToolTip(SidebarAccountNavItem, "点击登录账户");
                SidebarAccountNavItem.Icon = new FontIcon { Glyph = "\uE77B" };
                return;
            }

            SidebarAccountNameText.Text = active.Username;
            var subtitle = HomeViewModel.FormatAccountSubtitle(active.MicrosoftAccount, "微软正版");
            ToolTipService.SetToolTip(SidebarAccountNavItem, $"{active.Username} · {subtitle}");

            var activeAvatar = _avatarCache.TryGetCachedPath(active.Id);
            ApplySidebarAvatarIcon(activeAvatar);

            // 后台静默补全缺失的头像缓存
            foreach (var item in _sidebarAccounts.ToList())
            {
                if (item.HasAvatar)
                {
                    continue;
                }

                var fetched = await _avatarCache.GetAvatarPathAsync(item.Id);
                if (string.IsNullOrEmpty(fetched))
                {
                    continue;
                }

                item.AvatarPath = fetched;
                if (item.Id == active.Id)
                {
                    ApplySidebarAvatarIcon(fetched);
                }
            }
        }
        catch
        {
            // 侧栏头像刷新失败不影响主导航流程
        }
    }

    private void ApplySidebarAvatarIcon(string? avatarPath)
    {
        if (!string.IsNullOrEmpty(avatarPath) && File.Exists(avatarPath) && Uri.TryCreate(avatarPath, UriKind.Absolute, out var uri))
        {
            SidebarAccountNavItem.Icon = new BitmapIcon
            {
                UriSource = uri,
                ShowAsMonochrome = false,
            };
        }
        else
        {
            SidebarAccountNavItem.Icon = new FontIcon { Glyph = "\uE77B" };
        }
    }

    private async void SidebarAccountItem_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not HomeAccountItem item)
        {
            return;
        }

        SidebarAccountFlyout.Hide();
        await _accountStore.SetActiveAsync(item.Id);
        await RefreshSidebarAccountAsync();
        if (ContentFrame.Content is HomePage home)
        {
            home.ViewModel.RefreshCommand.Execute(null);
        }
    }

    private void SidebarGoToAccounts_Click(object sender, RoutedEventArgs e)
    {
        SidebarAccountFlyout.Hide();
        NavigateToAccounts();
    }

    /// <summary>
    /// 展开与补选都必须推迟到 NavigationView 处理完本次点击之后：
    /// 同步改这两个状态会和它自己的展开/选中流程打架（子项重复渲染或直接崩溃），
    /// 而父项折叠时子项容器不存在，过早设 SelectedItem 又会被丢掉。
    /// </summary>
    private void ExpandAndSelect(NavigationViewItem parent, NavigationViewItem child)
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            parent.IsExpanded = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => NavView.SelectedItem = child);
        });
    }

    /// <summary>子项 Tag 去掉前缀后的分区键，如 <c>download-shaders</c> → <c>shaders</c>。</summary>
    private static string? SectionKey(NavigationViewItem item, string prefix) =>
        item.Tag as string is { } tag && tag.StartsWith(prefix, StringComparison.Ordinal)
            ? tag[prefix.Length..]
            : null;

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNav)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavigateTo(typeof(SettingsPage), null);
        }
        else if (args.SelectedItem is NavigationViewItem { Tag: string tag } selected)
        {
            switch (tag)
            {
                case "settings":
                    NavigateTo(typeof(SettingsPage), null);
                    break;

                case "accounts":
                    NavigateTo(typeof(AccountsPage), null);
                    break;

                // 子项的 Tag 形如 download-shaders，后缀就是下载页的分区键。
                // 父项「下载」是 SelectsOnInvoked=False，永远不会成为 SelectedItem。
                case not null when tag.StartsWith("download-", StringComparison.Ordinal):
                    // 记住这次停留的分区，下次点父项「下载」直接回到这里。
                    // 必须用 args.SelectedItem：事件触发时 sender.SelectedItem 还是旧值。
                    _lastDownloadItem = selected;

                    NavigateToDownloadSection(selected);
                    break;

                // 「管理」是单个入口：点开就是版本列表，
                // Mods / 资源包 / 光影 由页面顶部的分区栏切换，不再占用侧边栏。
                case "manage":
                    NavigateTo(typeof(VersionsPage), null);
                    break;

                default:
                    NavigateTo(typeof(HomePage), null);
                    break;
            }
        }
    }

    /// <summary>
    /// 「下载」的子项：「Minecraft」是版本列表页；其余五项（Mod / 光影 / 整合包 /
    /// 资源包 / 数据包）共用 <see cref="AddonDownloadPage"/>，只靠导航参数切换分区。
    /// 它们需要自己的搜索、详情页与安装对话框，所以不塞进 <see cref="DownloadPage"/>。
    /// </summary>
    private void NavigateToDownloadSection(NavigationViewItem item)
    {
        var key = SectionKey(item, "download-");
        if (key is null or "minecraft")
        {
            NavigateTo(typeof(DownloadPage), "minecraft");
            return;
        }

        NavigateTo(typeof(AddonDownloadPage), key);
    }

    /// <summary>
    /// 下载页与内容页的分区都是同一个页面、只是参数不同，
    /// 所以除了页面类型，参数变化时也要重新导航，否则切换子项不会刷新内容。
    /// </summary>
    private void NavigateTo(Type pageType, object? parameter)
    {
        if (ContentFrame.CurrentSourcePageType == pageType && Equals(_currentParameter, parameter))
        {
            return;
        }

        if (TryDeferLeavingSettings(pageType, () => NavigateTo(pageType, parameter)))
        {
            return;
        }

        _currentParameter = parameter;
        ContentFrame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
    }

    /// <summary>
    /// 离开设置页时若有未保存的修改，先把导航停下来问用户。
    /// 返回 true 表示已经推迟，调用方不要再继续导航。
    /// <para>
    /// <paramref name="targetPageType"/> 是设置页本身时直接放行——
    /// 那不是离开，例如用户取消后把侧栏选中项拨回设置。
    /// </para>
    /// </summary>
    private bool TryDeferLeavingSettings(Type? targetPageType, Action proceed)
    {
        if (_leavingSettingsConfirmed || targetPageType == typeof(SettingsPage))
        {
            return false;
        }

        if (ContentFrame.Content is not SettingsPage page || !page.ViewModel.HasUnsavedChanges)
        {
            return false;
        }

        // 对话框还开着时又来了导航请求（展开父项后补选子项就会这样）：
        // 一起拦下，等用户选完再统一处理，不能悄悄放行
        if (_askingToSaveSettings)
        {
            return true;
        }

        _ = ConfirmLeavingSettingsAsync(page, proceed);
        return true;
    }

    private async Task ConfirmLeavingSettingsAsync(SettingsPage page, Action proceed)
    {
        _askingToSaveSettings = true;
        bool canLeave;
        try
        {
            canLeave = await page.ConfirmLeaveAsync();
        }
        finally
        {
            _askingToSaveSettings = false;
        }

        if (!canLeave)
        {
            // 侧栏已经跳到用户点的那一项，页面却停在设置：把选中项拨回去，
            // 否则高亮的菜单项和实际显示的内容对不上。
            _syncingNav = true;
            try
            {
                NavView.SelectedItem = SettingsNavItem;
            }
            finally
            {
                _syncingNav = false;
            }

            return;
        }

        // 用户已经决定，重新执行刚才被拦下的导航
        _leavingSettingsConfirmed = true;
        try
        {
            proceed();
        }
        finally
        {
            _leavingSettingsConfirmed = false;
        }
    }
}
