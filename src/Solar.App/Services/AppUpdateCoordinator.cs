using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Solar.Core.Settings;
using Solar.Core.Text;
using Solar.Core.Updates;

namespace Solar.App.Services;

/// <summary>
/// 协调应用内更新的界面状态与用户交互：
/// 负责启动静默检查、设置页手动检查、顶栏通知条、更新日志弹窗与下载重启流程。
/// </summary>
public sealed partial class AppUpdateCoordinator : ObservableObject
{
    private readonly IUpdateService _updateService;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly TaskbarProgressService _taskbarProgress;
    private readonly ILogger<AppUpdateCoordinator> _logger;

    private CancellationTokenSource? _downloadCts;
    private bool _isDialogOpen;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBanner))]
    [NotifyPropertyChangedFor(nameof(BannerTitle))]
    [NotifyPropertyChangedFor(nameof(BannerMessage))]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerMessage))]
    private string _downloadStatusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableUpdate))]
    [NotifyPropertyChangedFor(nameof(BannerTitle))]
    [NotifyPropertyChangedFor(nameof(BannerMessage))]
    private UpdateInfo? _availableUpdate;

    [ObservableProperty]
    private string _statusText = "尚未检查更新";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBanner))]
    private bool _isBannerOpen;

    public AppUpdateCoordinator(
        IUpdateService updateService,
        ISettingsService settings,
        IDialogService dialogs,
        TaskbarProgressService taskbarProgress,
        ILogger<AppUpdateCoordinator> logger)
    {
        _updateService = updateService;
        _settings = settings;
        _dialogs = dialogs;
        _taskbarProgress = taskbarProgress;
        _logger = logger;
    }

    public string CurrentVersionText => $"v{_updateService.Runtime.CurrentVersion}";

    public string DistributionText
    {
        get
        {
            var kindText = _updateService.Runtime.DistributionKind == AppDistributionKind.SingleFile
                ? "便携单文件"
                : "便携目录";
            return $"{kindText} · {_updateService.Runtime.ArchitectureRid}";
        }
    }

    public bool HasAvailableUpdate => AvailableUpdate is not null;

    public bool ShowBanner => IsBannerOpen || IsDownloading;

    public string BannerTitle => IsDownloading
        ? $"正在下载更新 v{AvailableUpdate?.Version}"
        : AvailableUpdate is { } update
            ? $"发现新版本 v{update.Version}"
            : "";

    public string BannerMessage => IsDownloading
        ? DownloadStatusText
        : AvailableUpdate is { } update
            ? update.IsPrerelease
                ? "这是预发布版本，点击「查看更新」阅读说明并一键重启更新。"
                : "点击「查看更新」阅读说明并一键重启更新。"
            : "";

    /// <summary>启动器打开后在后台静默检查一次更新（仅当设置开启时）。</summary>
    public async Task CheckOnStartupAsync()
    {
        if (!_settings.Current.AutoCheckUpdates)
        {
            return;
        }

        try
        {
            await Task.Delay(1500);
            await CheckInternalAsync(channelOverride: null, silent: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动静默检查更新异常");
        }
    }

    public Task CheckManuallyAsync(UpdateChannel? channelOverride = null) =>
        CheckInternalAsync(channelOverride, silent: false);

    public async Task IgnoreAvailableUpdateAsync()
    {
        if (AvailableUpdate is { } update)
        {
            _settings.Current.IgnoredUpdateVersion = update.Version.ToString();
            try
            {
                await _settings.SaveAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "保存已忽略的更新版本失败");
            }
        }

        RunOnUi(() => IsBannerOpen = false);
    }

    public void DismissBanner() => RunOnUi(() => IsBannerOpen = false);

    [RelayCommand]
    public void CancelDownload() => _downloadCts?.Cancel();

    public async Task ShowUpdateDialogAndInstallAsync()
    {
        if (AvailableUpdate is not { } update || IsDownloading || _isDialogOpen)
        {
            return;
        }

        var xamlRoot = App.MainWindow?.Content?.XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        _isDialogOpen = true;
        ContentDialogResult result;
        try
        {
            var secondaryBrush = Application.Current.Resources.TryGetValue(
                "TextFillColorSecondaryBrush", out var brushObj)
                ? brushObj as Brush
                : null;

            var subtitle = new TextBlock
            {
                Text = $"当前版本 v{_updateService.Runtime.CurrentVersion} → v{update.Version}"
                       + (update.IsPrerelease ? "（预发布版）" : "")
                       + (update.AssetSize > 0 ? $" · {FormatBytes(update.AssetSize)}" : ""),
                Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
                Foreground = secondaryBrush,
                TextWrapping = TextWrapping.Wrap,
            };

            var notesBlock = new RichTextBlock
            {
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            };

            var markdown = string.IsNullOrWhiteSpace(update.ReleaseNotes)
                ? "本次发布未附带更新说明。"
                : update.ReleaseNotes;
            MarkdownBlockRenderer.Render(notesBlock, MarkdownLite.Parse(markdown), secondaryBrush);

            var scrollViewer = new ScrollViewer
            {
                MaxHeight = 340,
                Padding = new Thickness(0, 4, 8, 4),
                Content = notesBlock,
            };

            var contentPanel = new StackPanel { Spacing = 10 };
            contentPanel.Children.Add(subtitle);
            contentPanel.Children.Add(scrollViewer);

            if (Uri.TryCreate(update.ReleasePageUrl, UriKind.Absolute, out var releaseUri))
            {
                contentPanel.Children.Add(new HyperlinkButton
                {
                    Content = "在 GitHub 查看 Release 页面",
                    NavigateUri = releaseUri,
                    Padding = new Thickness(0),
                });
            }

            var dialog = new ContentDialog
            {
                Title = string.IsNullOrWhiteSpace(update.Title)
                    ? $"发现新版本 v{update.Version}"
                    : update.Title,
                Content = contentPanel,
                PrimaryButtonText = "下载并重启更新",
                SecondaryButtonText = "忽略此版本",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot,
            };

            result = await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (result == ContentDialogResult.Secondary)
        {
            await IgnoreAvailableUpdateAsync();
            return;
        }

        if (result == ContentDialogResult.Primary)
        {
            await DownloadAndApplyAsync(update);
        }
    }

    private async Task CheckInternalAsync(UpdateChannel? channelOverride, bool silent)
    {
        if (IsChecking || IsDownloading)
        {
            return;
        }

        RunOnUi(() =>
        {
            IsChecking = true;
            ErrorMessage = null;
            if (!silent)
            {
                StatusText = "正在从 GitHub Releases 检查更新…";
            }
        });

        try
        {
            var result = await _updateService.CheckForUpdatesAsync(channelOverride, force: !silent);
            RunOnUi(() =>
            {
                AvailableUpdate = result.AvailableUpdate;
                StatusText = result.Message ?? (result.HasUpdate
                    ? $"发现新版本 v{result.AvailableUpdate?.Version}"
                    : $"当前已是最新版本 v{result.CurrentVersion}");

                if (result.HasUpdate && result.AvailableUpdate is { } update)
                {
                    var isIgnored = string.Equals(
                        _settings.Current.IgnoredUpdateVersion,
                        update.Version.ToString(),
                        StringComparison.OrdinalIgnoreCase);

                    // 手动检查始终展开提示；启动静默检查则尊重“忽略此版本”
                    if (!silent || !isIgnored)
                    {
                        IsBannerOpen = true;
                    }
                }
                else
                {
                    IsBannerOpen = false;
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "检查应用内更新失败");
            RunOnUi(() =>
            {
                if (!silent)
                {
                    ErrorMessage = ex.Message;
                    StatusText = $"检查失败：{ex.Message}";
                }
            });
        }
        finally
        {
            RunOnUi(() => IsChecking = false);
        }
    }

    private async Task DownloadAndApplyAsync(UpdateInfo update)
    {
        if (IsDownloading)
        {
            return;
        }

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();

        RunOnUi(() =>
        {
            IsDownloading = true;
            IsBannerOpen = true;
            ErrorMessage = null;
            DownloadProgress = 0;
            DownloadStatusText = "正在准备下载…";
        });

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            RunOnUi(() =>
            {
                if (p.Percentage is { } pct)
                {
                    DownloadProgress = pct;
                    DownloadStatusText = p.TotalBytes is { } total
                        ? $"正在下载 {FormatBytes(p.BytesReceived)} / {FormatBytes(total)} ({pct:0}%)"
                        : $"正在下载 ({pct:0}%)";
                    _taskbarProgress.Report(pct / 100.0);
                }
                else
                {
                    DownloadStatusText = $"已下载 {FormatBytes(p.BytesReceived)}";
                    _taskbarProgress.Report(null);
                }
            });
        });

        try
        {
            var downloadedPath = await _updateService.DownloadUpdateAsync(update, progress, _downloadCts.Token);

            RunOnUi(() =>
            {
                DownloadProgress = 100;
                DownloadStatusText = "下载完成，正在重启并应用更新…";
                StatusText = "正在重启并应用更新…";
            });

            if (!string.IsNullOrEmpty(_settings.Current.IgnoredUpdateVersion))
            {
                _settings.Current.IgnoredUpdateVersion = null;
                try
                {
                    await _settings.SaveAsync();
                }
                catch
                {
                    // 不阻塞更新流程
                }
            }

            _updateService.ApplyUpdateAndRestart(update, downloadedPath);
            _taskbarProgress.Reset();

            RunOnUi(() =>
            {
                App.MainWindow?.Close();
                Application.Current.Exit();
            });
        }
        catch (OperationCanceledException)
        {
            _taskbarProgress.Reset();
            RunOnUi(() =>
            {
                IsDownloading = false;
                DownloadProgress = 0;
                DownloadStatusText = "";
                StatusText = "已取消更新下载";
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "下载或应用更新失败");
            _taskbarProgress.Reset();
            RunOnUi(() =>
            {
                IsDownloading = false;
                DownloadProgress = 0;
                DownloadStatusText = "";
                ErrorMessage = ex.Message;
                StatusText = $"更新失败：{ex.Message}";
            });

            await _dialogs.ShowMessageAsync("更新失败", ex.Message);
        }
    }

    private static void RunOnUi(Action action)
    {
        var dq = App.MainWindow?.DispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            action();
        }
        else
        {
            dq.TryEnqueue(() => action());
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }
}
