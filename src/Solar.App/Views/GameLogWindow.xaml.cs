using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Solar.App.Services;
using Solar.App.ViewModels;
using Solar.Core.Launch;
using Windows.ApplicationModel.DataTransfer;

namespace Solar.App.Views;

/// <summary>独立的游戏实时日志窗口，支持按级别过滤、关键词搜索与自动滚动。</summary>
public sealed partial class GameLogWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private const int MinimumLogicalWidth = 640;
    private const int MinimumLogicalHeight = 420;

    private readonly GameProcessCoordinator _coordinator;
    private readonly DispatcherQueueTimer _flushTimer;

    public GameLogWindow(GameProcessSession session, GameProcessCoordinator coordinator)
    {
        _coordinator = coordinator;
        ViewModel = new GameLogWindowViewModel(session, coordinator);

        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(LogTitleBar);
        ResizeToLogicalSize(920, 620);
        ApplyMinimumSize();

        _flushTimer = DispatcherQueue.CreateTimer();
        _flushTimer.Interval = TimeSpan.FromMilliseconds(80);
        _flushTimer.Tick += (_, _) => FlushAndMaybeScroll();
        _flushTimer.Start();

        ViewModel.ProcessStateUpdated += OnProcessStateUpdated;
        Closed += OnClosed;

        if (ViewModel.AutoScroll && ViewModel.DisplayedLogs.Count > 0)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ScrollToBottom);
        }
    }

    public GameLogWindowViewModel ViewModel { get; }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    private void OnProcessStateUpdated(object? sender, GameProcessState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            FlushAndMaybeScroll();
            ViewModel.SyncStateFromSession();
        });
    }

    private void FlushAndMaybeScroll()
    {
        var added = ViewModel.FlushPendingLogs();
        if (added && ViewModel.AutoScroll && ViewModel.DisplayedLogs.Count > 0)
        {
            ScrollToBottom();
        }
    }

    private void ScrollToBottom()
    {
        if (ViewModel.DisplayedLogs.Count > 0)
        {
            LogListView.ScrollIntoView(ViewModel.DisplayedLogs[^1]);
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _flushTimer.Stop();
        ViewModel.ProcessStateUpdated -= OnProcessStateUpdated;
        ViewModel.Dispose();
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogListView.SelectedItems
            .OfType<GameLogItemViewModel>()
            .Select(i => i.Text)
            .ToList();

        var text = selected.Count > 1
            ? string.Join(Environment.NewLine, selected)
            : ViewModel.BuildAllLogsText();

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private void CopyLineMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string text } && !string.IsNullOrEmpty(text))
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
    }

    private void OpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        var path = ViewModel.Session.LogPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                {
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
        }
    }

    private void KillProcess_Click(object sender, RoutedEventArgs e) =>
        _ = _coordinator.RequestKillSessionAsync(ViewModel.Session, Content?.XamlRoot);

    private void OpenCrashAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Session.CrashAnalysis is not { } analysis)
        {
            return;
        }

        if (App.MainWindow is { } mainWindow)
        {
            if (mainWindow.AppWindow?.Presenter is OverlappedPresenter presenter
                && presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            mainWindow.Activate();
            _ = _coordinator.ShowCrashReportAsync(analysis, ViewModel.Session);
        }
    }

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
}
