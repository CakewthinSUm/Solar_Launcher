using System.Text.Json;
using Solar.Core.Json;
using Solar.Core.Paths;
using Solar.Core.Security;

namespace Solar.Core.Settings;

public interface ISettingsService
{
    LauncherSettings Current { get; }
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(CancellationToken ct = default);
}

public sealed class SettingsService(AppPaths paths) : ISettingsService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LauncherSettings Current { get; private set; } = new();

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await JsonFile.ReadAsync<LauncherSettings>(paths.SettingsFile, ct, new LauncherSettings())
                             .ConfigureAwait(false)
                         ?? new LauncherSettings();

            // 透明解密敏感凭据（同时向后兼容旧版明文配置）
            loaded.CurseForgeApiKey = DataProtection.UnprotectString(loaded.CurseForgeApiKey);
            loaded.McpAuthToken = DataProtection.UnprotectString(loaded.McpAuthToken);
            loaded.MinecraftFolders ??= [];
            loaded.CustomJavaPaths ??= [];
            Current = loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 配置文件损坏时回退默认值，避免启动器直接打不开
            Current = new LauncherSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 写入前拷贝一份并将 CurseForgeApiKey 经 Windows DPAPI 加密，内存中始终保持明文供调用方使用
            var snapshot = new LauncherSettings
            {
                MemoryAllocationMode = Current.MemoryAllocationMode,
                MaxMemoryMb = Current.MaxMemoryMb,
                MinecraftDirectory = Current.MinecraftDirectory,
                ActiveFolderId = Current.ActiveFolderId,
                MinecraftFolders = Current.MinecraftFolders
                    .Select(f => new Paths.MinecraftFolder
                    {
                        Id = f.Id,
                        Name = f.Name,
                        Path = f.Path,
                        SelectedVersionId = f.SelectedVersionId,
                    })
                    .ToList(),
                JavaPath = Current.JavaPath,
                AutoDownloadJava = Current.AutoDownloadJava,
                CustomJavaPaths = [.. Current.CustomJavaPaths],
                ExtraJvmArguments = Current.ExtraJvmArguments,
                ExtraGameArguments = Current.ExtraGameArguments,
                DownloadThreads = Current.DownloadThreads,
                VersionManifestUrl = Current.VersionManifestUrl,
                DownloadMirrorUrl = Current.DownloadMirrorUrl,
                ModSourcePreference = Current.ModSourcePreference,
                ModMirrorUrl = Current.ModMirrorUrl,
                CurseForgeApiKey = DataProtection.ProtectString(Current.CurseForgeApiKey),
                AfterLaunchAction = Current.AfterLaunchAction,
                AutoOpenLogWindow = Current.AutoOpenLogWindow,
                DefaultIsolationScope = Current.DefaultIsolationScope,
                GameLanguage = Current.GameLanguage,
                UpdateChannel = Current.UpdateChannel,
                AutoCheckUpdates = Current.AutoCheckUpdates,
                IgnoredUpdateVersion = Current.IgnoredUpdateVersion,
                McpEnabled = Current.McpEnabled,
                McpPort = Math.Clamp(Current.McpPort, 1024, 65535),
                McpPermissionLevel = Current.McpPermissionLevel,
                McpAuthToken = DataProtection.ProtectString(Current.McpAuthToken),
            };

            await JsonFile.WriteAsync(paths.SettingsFile, snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
