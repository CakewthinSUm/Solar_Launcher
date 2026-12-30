using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Solar.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Solar.App.Views;

public sealed partial class ContentDetailPage : PageBase
{
    public ContentDetailPage() : this(App.GetService<ContentDetailViewModel>())
    {
    }

    public ContentDetailPage(ContentDetailViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        // 每次点击不同条目进入详情页，禁用缓存避免残留上一项的内容
        NavigationCacheMode = NavigationCacheMode.Disabled;
    }

    public new ContentDetailViewModel ViewModel { get; }

    /// <summary>安全转换在线图标 URL；空值或非法地址返回 null，避免 x:Bind 调用 ConvertValue 崩溃。</summary>
    public static ImageSource? ToOnlineImageSource(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? new BitmapImage(uri)
            : null;

    private void StatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.StatusMessage = null;
        ViewModel.LastExportedZipPath = null;
    }

    private void ErrorInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ViewModel.ErrorMessage = null;

    private async void ExportSave_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window || !ViewModel.CanExportSave)
        {
            return;
        }

        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(window.AppWindow.Id)
            {
                SuggestedFileName = ViewModel.GetSuggestedSaveArchiveName(),
                CommitButtonText = "保存存档",
            };
            picker.FileTypeChoices.Add("ZIP 压缩包", [".zip"]);

            var picked = await picker.PickSaveFileAsync();
            if (string.IsNullOrWhiteSpace(picked?.Path))
            {
                return;
            }

            await ViewModel.ExportSaveAsync(picked.Path);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "无法打开保存对话框：" + ex.Message;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (await ViewModel.DeleteAsync() && Frame.CanGoBack)
        {
            Frame.GoBack();
        }
    }

    private void OpenMatchedProject_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.GetMatchedProjectRequest() is { } request)
        {
            Frame.Navigate(typeof(AddonProjectPage), request);
        }
    }

    private void OpenSearchHit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentSearchHitViewModel hit })
        {
            Frame.Navigate(typeof(AddonProjectPage), ViewModel.BuildSearchHitRequest(hit));
        }
    }

    private void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentBackupItemViewModel backup })
        {
            ViewModel.RestoreBackupCommand.Execute(backup);
        }
    }

    private void DeleteBackup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentBackupItemViewModel backup })
        {
            ViewModel.DeleteBackupCommand.Execute(backup);
        }
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.HasSearchQuery && !ViewModel.IsSearching)
        {
            ViewModel.SearchOnlineCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void CopyFileName_Click(object sender, RoutedEventArgs e) =>
        CopyText(ViewModel.FullFileName, "文件名");

    private void CopyFullPath_Click(object sender, RoutedEventArgs e) =>
        CopyText(ViewModel.FullPath, "路径");

    private void CopySha1_Click(object sender, RoutedEventArgs e) =>
        CopyText(ViewModel.Sha1, "SHA-1");

    private void CopySeed_Click(object sender, RoutedEventArgs e) =>
        CopyText(ViewModel.WorldSeed, "世界种子");

    private void CopyText(string text, string label)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ViewModel.StatusMessage = $"已复制{label}：{text}";
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = "复制失败：" + ex.Message;
        }
    }

    private void HeaderOnlineIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e) =>
        ViewModel.MarkOnlineIconFailed();

    private void SearchHitIcon_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContentSearchHitViewModel hit })
        {
            hit.MarkIconFailed();
        }
    }
}
