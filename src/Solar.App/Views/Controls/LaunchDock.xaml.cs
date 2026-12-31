using System.Collections.Specialized;
using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Solar.App.ViewModels;
using Windows.UI.ViewManagement;

namespace Solar.App.Views.Controls;

/// <summary>
/// 内联在主页主版本卡片中的启动进度与诊断面板。
/// 空闲时完全折叠，启动时平滑淡入展开，不再遮挡下方版本卡片。
/// </summary>
public sealed partial class LaunchDock : UserControl
{
    private const double CompactStepperBreakpoint = 560;

    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel), typeof(HomeViewModel), typeof(LaunchDock),
        new PropertyMetadata(null, OnViewModelChanged));

    private bool _isLoaded;
    private bool _isCompactStepper;
    private HomeViewModel? _subscribed;
    private INotifyCollectionChanged? _subscribedStages;

    public LaunchDock()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public HomeViewModel? ViewModel
    {
        get => (HomeViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        AttachViewModel(ViewModel);
        UpdateCompactStepper(DockRoot.ActualWidth);
        SyncVisibility(animate: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        DetachViewModel();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var dock = (LaunchDock)d;
        if (dock._isLoaded)
        {
            dock.AttachViewModel(e.NewValue as HomeViewModel);
            dock.ApplyCompactStepperToStages();
            dock.SyncVisibility(animate: true);
        }
    }

    private void AttachViewModel(HomeViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribed, viewModel))
        {
            return;
        }

        DetachViewModel();

        _subscribed = viewModel;
        if (_subscribed is not null)
        {
            _subscribed.PropertyChanged += OnViewModelPropertyChanged;
            _subscribedStages = _subscribed.LaunchStages;
            _subscribedStages.CollectionChanged += OnLaunchStagesCollectionChanged;
        }
    }

    private void DetachViewModel()
    {
        if (_subscribedStages is not null)
        {
            _subscribedStages.CollectionChanged -= OnLaunchStagesCollectionChanged;
            _subscribedStages = null;
        }

        if (_subscribed is not null)
        {
            _subscribed.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribed = null;
        }
    }

    private void OnLaunchStagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ApplyCompactStepperToStages();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.IsLaunchCardOpen))
        {
            SyncVisibility(animate: true);
        }
    }

    private void SyncVisibility(bool animate)
    {
        var isOpen = ViewModel?.IsLaunchCardOpen == true;
        if (!isOpen)
        {
            DockRoot.Visibility = Visibility.Collapsed;
            return;
        }

        var wasCollapsed = DockRoot.Visibility != Visibility.Visible;
        DockRoot.Visibility = Visibility.Visible;

        if (!animate || !wasCollapsed || !_isLoaded || !AnimationsEnabled())
        {
            var visual = ElementCompositionPreview.GetElementVisual(CardContent);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Offset");
            visual.Opacity = 1f;
            visual.Offset = Vector3.Zero;
            return;
        }

        var contentVisual = ElementCompositionPreview.GetElementVisual(CardContent);
        var compositor = contentVisual.Compositor;
        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.1f, 0.9f),
            new Vector2(0.2f, 1.0f));

        contentVisual.Opacity = 0f;
        contentVisual.Offset = new Vector3(0f, -6f, 0f);

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, easeOut);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(180);

        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.InsertKeyFrame(0f, new Vector3(0f, -6f, 0f));
        offsetAnim.InsertKeyFrame(1f, Vector3.Zero, easeOut);
        offsetAnim.Duration = TimeSpan.FromMilliseconds(180);

        contentVisual.StartAnimation("Opacity", opacityAnim);
        contentVisual.StartAnimation("Offset", offsetAnim);
    }

    private void DockRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCompactStepper(e.NewSize.Width);
    }

    private void UpdateCompactStepper(double width)
    {
        var compact = width > 0 && width < CompactStepperBreakpoint;
        if (_isCompactStepper == compact)
        {
            return;
        }

        _isCompactStepper = compact;
        ApplyCompactStepperToStages();
    }

    private void ApplyCompactStepperToStages()
    {
        if (ViewModel is null)
        {
            return;
        }

        foreach (var stage in ViewModel.LaunchStages)
        {
            stage.IsCompact = _isCompactStepper;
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
