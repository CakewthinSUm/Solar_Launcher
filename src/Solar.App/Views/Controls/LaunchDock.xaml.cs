using System.Collections.Specialized;
using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Solar.App.ViewModels;
using Windows.UI.ViewManagement;

namespace Solar.App.Views.Controls;

/// <summary>
/// 把右下角的启动按钮和底部进度卡片封装在一起：空闲是按钮，启动时通过 Composition 动画展开成通栏卡片。
/// 全程在合成线程裁剪与淡变，无布局重排，并支持在动画途中无缝反向打断。
/// </summary>
public sealed partial class LaunchDock : UserControl
{
    private enum MorphState { Idle, Opening, Open, Closing }

    private const double CompactStepperBreakpoint = 580;

    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel), typeof(HomeViewModel), typeof(LaunchDock),
        new PropertyMetadata(null, OnViewModelChanged));

    private MorphState _state = MorphState.Idle;
    private int _morphGeneration;
    private bool _isLoaded;
    private bool _isCompactStepper;
    private HomeViewModel? _subscribed;
    private INotifyCollectionChanged? _subscribedStages;
    private CompositionRoundedRectangleGeometry? _clipGeometry;
    private CompositionGeometricClip? _geometricClip;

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

        if (ViewModel?.IsLaunchCardOpen == true)
        {
            ApplyOpenState();
        }
        else
        {
            ApplyIdleState();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _morphGeneration++;
        DetachViewModel();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var dock = (LaunchDock)d;
        if (dock._isLoaded)
        {
            dock.AttachViewModel(e.NewValue as HomeViewModel);
            dock.ApplyCompactStepperToStages();

            if (dock.ViewModel?.IsLaunchCardOpen == true)
            {
                dock.Open();
            }
            else
            {
                dock.Close();
            }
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
            if (ViewModel?.IsLaunchCardOpen == true)
            {
                Open();
            }
            else
            {
                Close();
            }
        }
        else if (e.PropertyName == nameof(HomeViewModel.IsLaunchFailed)
                 && ViewModel?.IsLaunchFailed == true
                 && _state == MorphState.Opening)
        {
            // 极快失败时直接释放固定高度，避免错误栏与崩溃分析按钮被裁剪
            ApplyOpenState();
        }
    }

    private void Open()
    {
        if (!_isLoaded || DockRoot.ActualWidth <= 0 || _state is MorphState.Open or MorphState.Opening)
        {
            return;
        }

        if (!AnimationsEnabled())
        {
            ApplyOpenState();
            return;
        }

        var prevState = _state;
        _state = MorphState.Opening;
        var generation = ++_morphGeneration;

        Surface.Visibility = Visibility.Visible;
        Surface.IsHitTestVisible = false;
        CardContent.Visibility = Visibility.Visible;
        CardContent.IsHitTestVisible = false;
        LaunchButton.Visibility = Visibility.Visible;
        LaunchButton.IsHitTestVisible = false;
        DockRoot.UpdateLayout();

        var buttonWidth = (float)(LaunchButton.ActualWidth > 0 ? LaunchButton.ActualWidth : 180);
        var buttonHeight = (float)(LaunchButton.ActualHeight > 0 ? LaunchButton.ActualHeight : 40);
        var surfaceWidth = (float)(Surface.ActualWidth > 0 ? Surface.ActualWidth : DockRoot.ActualWidth);
        var surfaceHeight = (float)Math.Max(Surface.ActualHeight, buttonHeight);

        var surfaceVisual = ElementCompositionPreview.GetElementVisual(Surface);
        var contentVisual = ElementCompositionPreview.GetElementVisual(CardContent);
        var buttonVisual = ElementCompositionPreview.GetElementVisual(LaunchButton);
        var compositor = surfaceVisual.Compositor;

        if (prevState != MorphState.Closing || _clipGeometry is null || _geometricClip is null)
        {
            _clipGeometry = compositor.CreateRoundedRectangleGeometry();
            _clipGeometry.CornerRadius = new Vector2(4f, 4f);
            _clipGeometry.Size = new Vector2(buttonWidth, buttonHeight);
            _clipGeometry.Offset = new Vector2(
                Math.Max(0f, surfaceWidth - buttonWidth),
                Math.Max(0f, surfaceHeight - buttonHeight));

            _geometricClip = compositor.CreateGeometricClip(_clipGeometry);
            surfaceVisual.Clip = _geometricClip;
            surfaceVisual.Opacity = 0f;
            contentVisual.Opacity = 0f;
            buttonVisual.Opacity = 1f;
        }

        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.1f, 0.9f),
            new Vector2(0.2f, 1.0f));

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        StartVector2Animation(
            compositor, _clipGeometry, "Size",
            new Vector2(surfaceWidth, surfaceHeight),
            TimeSpan.FromMilliseconds(280), TimeSpan.Zero, easeOut);
        StartVector2Animation(
            compositor, _clipGeometry, "Offset",
            Vector2.Zero,
            TimeSpan.FromMilliseconds(280), TimeSpan.Zero, easeOut);
        StartVector2Animation(
            compositor, _clipGeometry, "CornerRadius",
            new Vector2(8f, 8f),
            TimeSpan.FromMilliseconds(280), TimeSpan.Zero, easeOut);

        StartScalarAnimation(
            compositor, surfaceVisual, "Opacity",
            1f, TimeSpan.FromMilliseconds(70), TimeSpan.Zero, easeOut);
        StartScalarAnimation(
            compositor, buttonVisual, "Opacity",
            0f, TimeSpan.FromMilliseconds(100), TimeSpan.Zero, easeOut);
        StartScalarAnimation(
            compositor, contentVisual, "Opacity",
            1f, TimeSpan.FromMilliseconds(180), TimeSpan.FromMilliseconds(60), easeOut);

        batch.Completed += (_, _) =>
        {
            if (generation == _morphGeneration && _state == MorphState.Opening)
            {
                ApplyOpenState();
            }
        };
        batch.End();
    }

    private void Close()
    {
        if (!_isLoaded)
        {
            ApplyIdleState();
            return;
        }

        if (_state is MorphState.Idle or MorphState.Closing)
        {
            return;
        }

        if (!AnimationsEnabled())
        {
            ApplyIdleState();
            return;
        }

        var prevState = _state;
        _state = MorphState.Closing;
        var generation = ++_morphGeneration;

        Surface.Visibility = Visibility.Visible;
        Surface.IsHitTestVisible = false;
        CardContent.Visibility = Visibility.Visible;
        CardContent.IsHitTestVisible = false;
        LaunchButton.Visibility = Visibility.Visible;
        LaunchButton.IsHitTestVisible = false;
        DockRoot.UpdateLayout();

        var buttonWidth = (float)(LaunchButton.ActualWidth > 0 ? LaunchButton.ActualWidth : 180);
        var buttonHeight = (float)(LaunchButton.ActualHeight > 0 ? LaunchButton.ActualHeight : 40);
        var surfaceWidth = (float)(Surface.ActualWidth > 0 ? Surface.ActualWidth : DockRoot.ActualWidth);
        var surfaceHeight = (float)Math.Max(Surface.ActualHeight, buttonHeight);

        var surfaceVisual = ElementCompositionPreview.GetElementVisual(Surface);
        var contentVisual = ElementCompositionPreview.GetElementVisual(CardContent);
        var buttonVisual = ElementCompositionPreview.GetElementVisual(LaunchButton);
        var compositor = surfaceVisual.Compositor;

        if (prevState != MorphState.Opening || _clipGeometry is null || _geometricClip is null)
        {
            _clipGeometry = compositor.CreateRoundedRectangleGeometry();
            _clipGeometry.CornerRadius = new Vector2(8f, 8f);
            _clipGeometry.Size = new Vector2(surfaceWidth, surfaceHeight);
            _clipGeometry.Offset = Vector2.Zero;

            _geometricClip = compositor.CreateGeometricClip(_clipGeometry);
            surfaceVisual.Clip = _geometricClip;
            surfaceVisual.Opacity = 1f;
            contentVisual.Opacity = 1f;
            buttonVisual.Opacity = 0f;
        }

        var easeIn = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.55f, 0.0f),
            new Vector2(1.0f, 0.45f));

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        StartVector2Animation(
            compositor, _clipGeometry, "Size",
            new Vector2(buttonWidth, buttonHeight),
            TimeSpan.FromMilliseconds(220), TimeSpan.Zero, easeIn);
        StartVector2Animation(
            compositor, _clipGeometry, "Offset",
            new Vector2(Math.Max(0f, surfaceWidth - buttonWidth), Math.Max(0f, surfaceHeight - buttonHeight)),
            TimeSpan.FromMilliseconds(220), TimeSpan.Zero, easeIn);
        StartVector2Animation(
            compositor, _clipGeometry, "CornerRadius",
            new Vector2(4f, 4f),
            TimeSpan.FromMilliseconds(220), TimeSpan.Zero, easeIn);

        // 内容先快速淡出、按钮再淡入，避免中间帧两套文字叠出重影
        StartScalarAnimation(
            compositor, contentVisual, "Opacity",
            0f, TimeSpan.FromMilliseconds(90), TimeSpan.Zero, easeIn);
        StartScalarAnimation(
            compositor, buttonVisual, "Opacity",
            1f, TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(100), easeIn);
        StartScalarAnimation(
            compositor, surfaceVisual, "Opacity",
            0f, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(140), easeIn);

        batch.Completed += (_, _) =>
        {
            if (generation == _morphGeneration && _state == MorphState.Closing)
            {
                ApplyIdleState();
            }
        };
        batch.End();
    }

    private void ApplyOpenState()
    {
        _state = MorphState.Open;
        _morphGeneration++;

        ClearClip();

        var surfaceVisual = ElementCompositionPreview.GetElementVisual(Surface);
        var contentVisual = ElementCompositionPreview.GetElementVisual(CardContent);
        var buttonVisual = ElementCompositionPreview.GetElementVisual(LaunchButton);
        surfaceVisual.StopAnimation("Opacity");
        contentVisual.StopAnimation("Opacity");
        buttonVisual.StopAnimation("Opacity");
        surfaceVisual.Opacity = 1f;
        contentVisual.Opacity = 1f;
        buttonVisual.Opacity = 0f;

        Surface.Visibility = Visibility.Visible;
        Surface.IsHitTestVisible = true;
        CardContent.Visibility = Visibility.Visible;
        CardContent.IsHitTestVisible = true;
        LaunchButton.Visibility = Visibility.Collapsed;
        LaunchButton.IsHitTestVisible = false;
    }

    private void ApplyIdleState()
    {
        _state = MorphState.Idle;
        _morphGeneration++;

        ClearClip();

        var surfaceVisual = ElementCompositionPreview.GetElementVisual(Surface);
        var contentVisual = ElementCompositionPreview.GetElementVisual(CardContent);
        var buttonVisual = ElementCompositionPreview.GetElementVisual(LaunchButton);
        surfaceVisual.StopAnimation("Opacity");
        contentVisual.StopAnimation("Opacity");
        buttonVisual.StopAnimation("Opacity");
        surfaceVisual.Opacity = 0f;
        contentVisual.Opacity = 0f;
        buttonVisual.Opacity = 1f;

        Surface.Visibility = Visibility.Collapsed;
        Surface.IsHitTestVisible = false;
        CardContent.Visibility = Visibility.Collapsed;
        CardContent.IsHitTestVisible = false;
        LaunchButton.Visibility = Visibility.Visible;
        LaunchButton.IsHitTestVisible = true;
    }

    private void ClearClip()
    {
        ElementCompositionPreview.GetElementVisual(Surface).Clip = null;
        _geometricClip?.Dispose();
        _geometricClip = null;
        _clipGeometry?.Dispose();
        _clipGeometry = null;
    }

    private static void StartVector2Animation(
        Compositor compositor,
        CompositionObject target,
        string propertyName,
        Vector2 toValue,
        TimeSpan duration,
        TimeSpan delay,
        CompositionEasingFunction easing)
    {
        var anim = compositor.CreateVector2KeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, toValue, easing);
        anim.Duration = duration;
        anim.DelayTime = delay;
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyName, anim);
    }

    private static void StartScalarAnimation(
        Compositor compositor,
        CompositionObject target,
        string propertyName,
        float toValue,
        TimeSpan duration,
        TimeSpan delay,
        CompositionEasingFunction easing)
    {
        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, toValue, easing);
        anim.Duration = duration;
        anim.DelayTime = delay;
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        target.StartAnimation(propertyName, anim);
    }

    private void DockRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCompactStepper(e.NewSize.Width);

        if (Math.Abs(e.PreviousSize.Width - e.NewSize.Width) > 0.5)
        {
            if (_state == MorphState.Opening)
            {
                ApplyOpenState();
            }
            else if (_state == MorphState.Closing)
            {
                ApplyIdleState();
            }
        }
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
