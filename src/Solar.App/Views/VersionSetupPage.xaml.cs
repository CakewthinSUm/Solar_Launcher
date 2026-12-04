using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.ViewModels;

namespace Solar.App.Views;

public sealed partial class VersionSetupPage : PageBase
{
    public VersionSetupPage() : this(App.GetService<VersionSetupViewModel>())
    {
    }

    public VersionSetupPage(VersionSetupViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        ViewModel.VersionDeleted += OnVersionDeleted;
        ViewModel.OpenResourcesRequested += OnOpenResourcesRequested;
    }

    public new VersionSetupViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        ViewModel.VersionId = e.Parameter as string;
        base.OnNavigatedTo(e);
    }

    /// <summary>离开页面时，把还在防抖等待里的自动保存立刻写掉。</summary>
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.VersionDeleted -= OnVersionDeleted;
        ViewModel.OpenResourcesRequested -= OnOpenResourcesRequested;
        _ = ViewModel.FlushPendingSaveAsync();
        base.OnNavigatedFrom(e);
    }

    private void OnVersionDeleted(object? sender, EventArgs e)
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
        else
        {
            Frame.Navigate(typeof(VersionsPage));
        }
    }

    private void OnOpenResourcesRequested(object? sender, EventArgs e) =>
        Frame.Navigate(typeof(ContentPage), "mods", new SuppressNavigationTransitionInfo());
}
