using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Solar.Core.Versions;

namespace Solar.App.Views.Controls;

/// <summary>
/// 版本徽标控件：优先显示版本自定义图标；未设置时按加载器类型展示扁平化的几何矢量徽标。
/// </summary>
public sealed partial class VersionAvatar : UserControl
{
    public static readonly DependencyProperty IconPathProperty = DependencyProperty.Register(
        nameof(IconPath), typeof(string), typeof(VersionAvatar),
        new PropertyMetadata(null, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty LoaderProperty = DependencyProperty.Register(
        nameof(Loader), typeof(ModLoader), typeof(VersionAvatar),
        new PropertyMetadata(ModLoader.Vanilla, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(VersionAvatar),
        new PropertyMetadata(40.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize), typeof(double), typeof(VersionAvatar),
        new PropertyMetadata(20.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty BadgeCornerRadiusProperty = DependencyProperty.Register(
        nameof(BadgeCornerRadius), typeof(CornerRadius), typeof(VersionAvatar),
        new PropertyMetadata(new CornerRadius(8), OnLayoutPropertyChanged));

    private ImageSource? _cachedImage;
    private string? _cachedPath;

    public VersionAvatar()
    {
        InitializeComponent();
        ApplyLayout();
        ApplyVisualState();
    }

    public string? IconPath
    {
        get => (string?)GetValue(IconPathProperty);
        set => SetValue(IconPathProperty, value);
    }

    public ModLoader Loader
    {
        get => (ModLoader)GetValue(LoaderProperty);
        set => SetValue(LoaderProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public CornerRadius BadgeCornerRadius
    {
        get => (CornerRadius)GetValue(BadgeCornerRadiusProperty);
        set => SetValue(BadgeCornerRadiusProperty, value);
    }

    private static void OnVisualStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (VersionAvatar)d;
        control.RebuildImageIfNeeded();
        control.ApplyVisualState();
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((VersionAvatar)d).ApplyLayout();
    }

    private void RebuildImageIfNeeded()
    {
        var path = IconPath;
        if (string.Equals(_cachedPath, path, StringComparison.Ordinal))
        {
            return;
        }

        _cachedPath = path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _cachedImage = null;
            return;
        }

        try
        {
            _cachedImage = new BitmapImage
            {
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(path),
            };
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _cachedImage = null;
        }
    }

    private void ApplyLayout()
    {
        var size = Size;
        RootGrid.Width = size;
        RootGrid.Height = size;

        var iconSize = IconSize;
        VanillaIconBox.Width = iconSize;
        VanillaIconBox.Height = iconSize;
        FabricIconBox.Width = iconSize;
        FabricIconBox.Height = iconSize;
        ForgeIconBox.Width = iconSize;
        ForgeIconBox.Height = iconSize;
        NeoForgeIconBox.Width = iconSize;
        NeoForgeIconBox.Height = iconSize;
        QuiltIconBox.Width = iconSize;
        QuiltIconBox.Height = iconSize;

        var radius = BadgeCornerRadius;
        CustomImageBorder.CornerRadius = radius;
        VanillaBorder.CornerRadius = radius;
        FabricBorder.CornerRadius = radius;
        ForgeBorder.CornerRadius = radius;
        NeoForgeBorder.CornerRadius = radius;
        QuiltBorder.CornerRadius = radius;
    }

    private void ApplyVisualState()
    {
        var hasCustom = _cachedImage is not null;
        CustomImageBrush.ImageSource = _cachedImage;
        CustomImageBorder.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;

        var loader = Loader;
        VanillaBorder.Visibility = !hasCustom && loader == ModLoader.Vanilla ? Visibility.Visible : Visibility.Collapsed;
        FabricBorder.Visibility = !hasCustom && loader == ModLoader.Fabric ? Visibility.Visible : Visibility.Collapsed;
        ForgeBorder.Visibility = !hasCustom && loader == ModLoader.Forge ? Visibility.Visible : Visibility.Collapsed;
        NeoForgeBorder.Visibility = !hasCustom && loader == ModLoader.NeoForge ? Visibility.Visible : Visibility.Collapsed;
        QuiltBorder.Visibility = !hasCustom && loader == ModLoader.Quilt ? Visibility.Visible : Visibility.Collapsed;
    }
}
