using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Solar.App.Services;
using Solar.Core.Launch;
using Windows.ApplicationModel.DataTransfer;

namespace Solar.App.Views;

/// <summary>统一承接启动期与运行期游戏崩溃的诊断与导出弹窗。</summary>
public sealed partial class CrashReportDialog : ContentDialog
{
    private readonly GameProcessCoordinator _coordinator;
    private readonly GameProcessSession? _session;

    public CrashReportDialog(
        CrashAnalysisResult analysis,
        GameProcessCoordinator coordinator,
        GameProcessSession? session = null)
    {
        Analysis = analysis;
        _coordinator = coordinator;
        _session = session;

        InitializeComponent();

        MetaSubtitleText.Text =
            $"{analysis.VersionName} · {analysis.MinecraftVersion} · {analysis.LoaderDisplay}"
            + $" · {(analysis.OccurredDuringStartup ? "启动阶段" : "运行阶段")}"
            + $" · 退出码 {analysis.ExitCodeDisplay}"
            + $" · 运行 {CrashAnalysisResult.FormatDuration(analysis.RunDuration)}";

        XamlRoot = App.MainWindow?.Content?.XamlRoot;
        PrimaryButtonClick += OnPrimaryButtonClick;
        SecondaryButtonClick += OnSecondaryButtonClick;
    }

    public CrashAnalysisResult Analysis { get; }

    public bool HasSuspectedMods => Analysis.SuspectedMods.Count > 0;

    public bool HasSuggestions => Analysis.Suggestions.Count > 0;

    public bool HasKeyLogExcerpt => !string.IsNullOrWhiteSpace(Analysis.KeyLogExcerpt);

    public bool HasSession => _session is not null;

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // 保持对话框打开，允许用户查看导出结果或继续操作
        args.Cancel = true;
        IsPrimaryButtonEnabled = false;

        try
        {
            var exportedPath = await _coordinator.ExportCrashReportInteractiveAsync(Analysis);
            if (!string.IsNullOrWhiteSpace(exportedPath))
            {
                ShowFeedback(InfoBarSeverity.Success, $"已导出脱敏日志包：{exportedPath}");
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, $"导出日志包失败：{ex.Message}");
        }
        finally
        {
            IsPrimaryButtonEnabled = true;
        }
    }

    private void OnSecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;

        try
        {
            var package = new DataPackage();
            package.SetText(Analysis.FormatPlainTextSummary());
            Clipboard.SetContent(package);
            ShowFeedback(InfoBarSeverity.Success, "已将诊断摘要与关键日志复制到剪贴板。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, $"复制失败：{ex.Message}");
        }
    }

    private void OpenLogLocation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var filePath = Analysis.PrimaryFilePath;
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            var directory = Analysis.PrimaryDirectory;
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            ShowFeedback(InfoBarSeverity.Warning, "未找到可打开的日志文件或目录。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, $"无法打开目录：{ex.Message}");
        }
    }

    private void OpenLogViewer_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        Hide();
        _coordinator.ShowLogWindow(_session);
    }

    private void ShowFeedback(InfoBarSeverity severity, string message)
    {
        ActionInfoBar.Severity = severity;
        ActionInfoBar.Message = message;
        ActionInfoBar.IsOpen = true;
    }
}
