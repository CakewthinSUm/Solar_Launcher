using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Solar.Core.Settings;
using Solar.Mcp.Runtime;
using Solar.Mcp.Server;
using Windows.ApplicationModel.DataTransfer;

namespace Solar.App.Services;

/// <summary>
/// 协调内置 MCP 服务与 WinUI 界面：负责启动器启动/退出时的启停、随机密钥管理、
/// 权限与端口持久化、一键复制客户端配置以及实时展示最近调用审计记录。
/// </summary>
public sealed partial class McpHostCoordinator : ObservableObject, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly McpHttpServer _server;
    private readonly McpAuditLog _auditLog;
    private readonly ILogger<McpHostCoordinator> _logger;

    private bool _syncing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(DisplayedToken))]
    [NotifyPropertyChangedFor(nameof(HasToken))]
    private bool _isEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointUrl))]
    [NotifyPropertyChangedFor(nameof(PortValue))]
    private int _port = McpTokenGenerator.DefaultPort;

    public double PortValue
    {
        get => Port;
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            var rounded = Math.Clamp((int)Math.Round(value), 1024, 65535);
            if (rounded != Port)
            {
                Port = rounded;
            }
        }
    }

    [ObservableProperty]
    private int _permissionLevelIndex = (int)McpPermissionLevel.Standard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedToken))]
    [NotifyPropertyChangedFor(nameof(RevealGlyph))]
    [NotifyPropertyChangedFor(nameof(RevealTooltip))]
    private bool _isTokenRevealed = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedToken))]
    [NotifyPropertyChangedFor(nameof(HasToken))]
    private string _rawToken = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopyFeedback))]
    private string _copyFeedback = "";

    public McpHostCoordinator(
        ISettingsService settings,
        McpHttpServer server,
        McpAuditLog auditLog,
        ILogger<McpHostCoordinator> logger)
    {
        _settings = settings;
        _server = server;
        _auditLog = auditLog;
        _logger = logger;

        _server.StatusChanged += OnServerStatusChanged;
        _auditLog.EntryAdded += OnAuditEntryAdded;
    }

    public ObservableCollection<McpAuditEntry> RecentAuditEntries { get; } = [];

    public bool HasAuditEntries => RecentAuditEntries.Count > 0;

    public bool HasToken => !string.IsNullOrWhiteSpace(RawToken);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasCopyFeedback => !string.IsNullOrWhiteSpace(CopyFeedback);

    public string EndpointUrl => McpTokenGenerator.BuildEndpointUrl(Port);

    public string DisplayedToken => !HasToken
        ? "开启 MCP 服务后将自动生成随机密钥"
        : IsTokenRevealed
            ? RawToken
            : McpTokenGenerator.MaskToken(RawToken);

    public string RevealGlyph => IsTokenRevealed ? "\uED1A" : "\uE7B3";

    public string RevealTooltip => IsTokenRevealed ? "隐藏密钥" : "显示密钥";

    public string StatusText
    {
        get
        {
            if (HasError)
            {
                return ErrorMessage;
            }

            if (IsRunning)
            {
                return "运行中 · 仅监听本机 127.0.0.1（Bearer 密钥鉴权）";
            }

            return IsEnabled ? "正在启动…" : "已关闭（默认关闭，开启后可供本地 AI Agent 接入）";
        }
    }

    public async Task InitializeOnStartupAsync()
    {
        SyncFromSettings();
        SyncAuditEntries();

        if (!_settings.Current.McpEnabled)
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(_settings.Current.McpAuthToken))
            {
                _settings.Current.McpAuthToken = McpTokenGenerator.GenerateToken();
                await _settings.SaveAsync();
            }

            SyncFromSettings();
            _server.Start(_settings.Current.McpPort);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动器初始化时拉起 MCP 服务失败");
            ErrorMessage = ex.Message;
            IsRunning = false;
        }
    }

    public void SyncFromSettings()
    {
        _syncing = true;
        try
        {
            var s = _settings.Current;
            IsEnabled = s.McpEnabled;
            Port = Math.Clamp(s.McpPort, 1024, 65535);
            PermissionLevelIndex = Math.Clamp((int)s.McpPermissionLevel, 0, 2);
            RawToken = s.McpAuthToken ?? "";
            IsRunning = _server.IsRunning;
        }
        finally
        {
            _syncing = false;
        }
    }

    public void Shutdown()
    {
        try
        {
            _server.Stop();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "停止 MCP 服务时发生异常");
        }
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _ = ApplyEnabledChangeAsync(value);
    }

    partial void OnPermissionLevelIndexChanged(int value)
    {
        if (_syncing)
        {
            return;
        }

        _ = ApplyPermissionChangeAsync(value);
    }

    private async Task ApplyEnabledChangeAsync(bool enabled)
    {
        ErrorMessage = "";
        CopyFeedback = "";

        try
        {
            var s = _settings.Current;
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(s.McpAuthToken))
                {
                    s.McpAuthToken = McpTokenGenerator.GenerateToken();
                    RawToken = s.McpAuthToken;
                }

                s.McpEnabled = true;
                s.McpPort = Math.Clamp(Port, 1024, 65535);
                await _settings.SaveAsync();
                _server.Start(s.McpPort);
                IsRunning = _server.IsRunning;
            }
            else
            {
                _server.Stop();
                s.McpEnabled = false;
                await _settings.SaveAsync();
                IsRunning = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换 MCP 服务状态失败");
            ErrorMessage = ex.Message;
            _settings.Current.McpEnabled = false;
            try
            {
                await _settings.SaveAsync();
            }
            catch
            {
            }

            _syncing = true;
            IsEnabled = false;
            IsRunning = false;
            _syncing = false;
        }
    }

    private async Task ApplyPermissionChangeAsync(int index)
    {
        try
        {
            _settings.Current.McpPermissionLevel = (McpPermissionLevel)Math.Clamp(index, 0, 2);
            await _settings.SaveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存 MCP 权限档位失败");
            ErrorMessage = "保存权限档位失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ApplyPortAsync()
    {
        ErrorMessage = "";
        var clamped = Math.Clamp(Port, 1024, 65535);
        Port = clamped;
        _settings.Current.McpPort = clamped;

        try
        {
            await _settings.SaveAsync();
            if (IsEnabled)
            {
                _server.Start(clamped);
                IsRunning = _server.IsRunning;
                ShowFeedback($"已切换到端口 {clamped}");
            }
            else
            {
                ShowFeedback($"已保存端口 {clamped}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "应用 MCP 端口失败: {Port}", clamped);
            ErrorMessage = ex.Message;
            IsRunning = _server.IsRunning;
        }
    }

    [RelayCommand]
    private async Task RegenerateTokenAsync()
    {
        ErrorMessage = "";
        try
        {
            var next = McpTokenGenerator.GenerateToken();
            _settings.Current.McpAuthToken = next;
            await _settings.SaveAsync();
            RawToken = next;
            ShowFeedback("已重新生成随机密钥，旧密钥立即失效");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重新生成 MCP 密钥失败");
            ErrorMessage = "重新生成密钥失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void ToggleRevealToken() => IsTokenRevealed = !IsTokenRevealed;

    [RelayCommand]
    private void CopyEndpoint()
    {
        CopyToClipboard(EndpointUrl);
        ShowFeedback("已复制 MCP 地址");
    }

    [RelayCommand]
    private void CopyToken()
    {
        if (!HasToken)
        {
            return;
        }

        CopyToClipboard(RawToken);
        ShowFeedback("已复制鉴权密钥");
    }

    [RelayCommand]
    private void CopyClientConfig()
    {
        if (!HasToken)
        {
            return;
        }

        var json = McpTokenGenerator.BuildClientConfigJson(Port, RawToken);
        CopyToClipboard(json);
        ShowFeedback("已复制客户端 MCP 配置 JSON");
    }

    [RelayCommand]
    private void ClearAuditLog()
    {
        _auditLog.Clear();
        RecentAuditEntries.Clear();
        OnPropertyChanged(nameof(HasAuditEntries));
    }

    private void OnServerStatusChanged(object? sender, McpServerStatus status)
    {
        RunOnUi(() =>
        {
            IsRunning = status.IsRunning;
            if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                ErrorMessage = status.LastError;
            }
            else if (status.IsRunning)
            {
                ErrorMessage = "";
            }
        });
    }

    private void OnAuditEntryAdded(object? sender, McpAuditEntry entry)
    {
        RunOnUi(() =>
        {
            RecentAuditEntries.Insert(0, entry);
            while (RecentAuditEntries.Count > 30)
            {
                RecentAuditEntries.RemoveAt(RecentAuditEntries.Count - 1);
            }

            OnPropertyChanged(nameof(HasAuditEntries));
        });
    }

    private void SyncAuditEntries()
    {
        RecentAuditEntries.Clear();
        foreach (var entry in _auditLog.GetRecent(30))
        {
            RecentAuditEntries.Add(entry);
        }

        OnPropertyChanged(nameof(HasAuditEntries));
    }

    private void ShowFeedback(string message) => CopyFeedback = message;

    private static void CopyToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }
        catch
        {
        }
    }

    private static void RunOnUi(Action action)
    {
        var dq = App.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        if (dq is null || dq.HasThreadAccess)
        {
            action();
        }
        else
        {
            dq.TryEnqueue(() => action());
        }
    }

    public void Dispose()
    {
        _server.StatusChanged -= OnServerStatusChanged;
        _auditLog.EntryAdded -= OnAuditEntryAdded;
        Shutdown();
    }
}
