using System.Text.Json;
using Microsoft.Extensions.Logging;
using Solar.Core.Launch;
using Solar.Core.Versions;

namespace Solar.Core.Content;

public interface IModProfileService
{
    ModProfileConfig Load(string gameDirectory);

    void Save(string gameDirectory, ModProfileConfig config);

    ModProfile CreateProfile(
        string gameDirectory,
        string name,
        string? minecraftVersion,
        ModLoader? loader,
        IReadOnlyList<ModProfileEntry> entries,
        bool activate = false);

    ModProfile CreateFromCurrentEnabled(
        string gameDirectory,
        string name,
        GameVersion? version,
        IContentMetadataReader? metadataReader = null,
        bool activate = true);

    ModProfile DuplicateProfile(string gameDirectory, string sourceProfileId, string newName);

    ModProfile UpdateProfileMetadata(
        string gameDirectory,
        string profileId,
        string newName,
        string? minecraftVersion,
        ModLoader? loader);

    void DeleteProfile(string gameDirectory, string profileId);

    ModProfileCompatibility CheckCompatibility(ModProfile profile, GameVersion? version);

    ModProfileSwitchResult SwitchProfile(string gameDirectory, string profileId);

    bool ReconcileActiveProfile(string gameDirectory, IContentMetadataReader? metadataReader = null);

    bool SyncActiveProfileEntry(
        string gameDirectory,
        string fileName,
        string? modId,
        string? displayName,
        bool enabled);

    bool SetFileMembership(
        string gameDirectory,
        string profileId,
        string fileName,
        string? modId,
        string? displayName,
        bool included);

    IReadOnlyList<ModProfile> GetProfilesForFile(string gameDirectory, string fileName);

    IReadOnlyList<ModProfile> GetOtherProfilesForFile(
        string gameDirectory,
        string fileName,
        string? excludeProfileId = null);

    HashSet<string> GetProtectedFileNames(string gameDirectory, string? excludeProfileId = null);

    int OnFileReplaced(
        string gameDirectory,
        string oldFileName,
        string newFileName,
        string? newModId,
        string? newDisplayName,
        ModProfileUpdateMode mode = ModProfileUpdateMode.SyncAllReferencingProfiles);

    int OnFileDeleted(string gameDirectory, string fileName);

    int RemoveMissingEntries(string gameDirectory, string profileId);
}

/// <summary>
/// 管理 <c>&lt;gameDirectory&gt;/.solar/mod-profiles.json</c> 及 <c>mods/</c> ↔ <c>modslibrary/</c> 同盘原子切换。
/// 切换前校验进程占用并捕获快捷键快照，移动过程维护回滚栈，失败时无损恢复。
/// </summary>
public sealed class ModProfileService(
    IGameProcessManager? processManager = null,
    IKeybindVaultService? keybindVault = null,
    ILogger<ModProfileService>? logger = null) : IModProfileService
{
    private const string ConfigFileName = "mod-profiles.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _sync = new();

    public static string GetConfigPath(string gameDirectory) =>
        Path.Combine(gameDirectory, ".solar", ConfigFileName);

    /// <summary>剥离目录路径与末尾 <c>.disabled</c> 后缀，得到用于 Mod 集锚定的纯净文件名。</summary>
    public static string NormalizeBaseFileName(string fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return "";
        }

        var name = Path.GetFileName(fileNameOrPath.Trim());
        if (name.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^ContentPack.DisabledSuffix.Length];
        }

        return name;
    }

    public ModProfileConfig Load(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return new ModProfileConfig();
        }

        lock (_sync)
        {
            return LoadUnsafe(gameDirectory);
        }
    }

    public void Save(string gameDirectory, ModProfileConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        ArgumentNullException.ThrowIfNull(config);

        lock (_sync)
        {
            SaveUnsafe(gameDirectory, config);
        }
    }

    public ModProfile CreateProfile(
        string gameDirectory,
        string name,
        string? minecraftVersion,
        ModLoader? loader,
        IReadOnlyList<ModProfileEntry> entries,
        bool activate = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        var trimmedName = name?.Trim() ?? "";
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("Mod 集名称不能为空。", nameof(name));
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var normalizedEntries = DeduplicateEntries(entries);
            var profile = new ModProfile
            {
                Id = GenerateUniqueId(trimmedName, config.Profiles),
                Name = trimmedName,
                MinecraftVersion = NormalizeOptional(minecraftVersion),
                Loader = loader,
                Entries = normalizedEntries,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            config.Profiles.Add(profile);
            if (activate)
            {
                config.ActiveProfileId = profile.Id;
            }

            SaveUnsafe(gameDirectory, config);
            return profile;
        }
    }

    public ModProfile CreateFromCurrentEnabled(
        string gameDirectory,
        string name,
        GameVersion? version,
        IContentMetadataReader? metadataReader = null,
        bool activate = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);

        var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(ContentKind.Mods));
        var entries = new List<ModProfileEntry>();

        if (Directory.Exists(modsDir))
        {
            foreach (var path in Directory.EnumerateFiles(modsDir))
            {
                var fileName = Path.GetFileName(path);
                if (!IsEnabledModFile(fileName))
                {
                    continue;
                }

                string? modId = null;
                string? displayName = null;
                if (metadataReader is not null)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        var pack = new ContentPack(fileName, path, IsDirectory: false, info.Length, info.LastWriteTimeUtc);
                        var meta = metadataReader.Read(ContentKind.Mods, pack, computeHash: false);
                        modId = meta.ModId;
                        displayName = meta.Name;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                    }
                }

                entries.Add(new ModProfileEntry
                {
                    FileName = fileName,
                    ModId = modId,
                    DisplayName = displayName,
                });
            }
        }

        return CreateProfile(
            gameDirectory,
            name,
            version?.MinecraftVersion,
            version?.Loader,
            entries,
            activate);
    }

    public ModProfile DuplicateProfile(string gameDirectory, string sourceProfileId, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        var trimmedName = newName?.Trim() ?? "";
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("新 Mod 集名称不能为空。", nameof(newName));
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var source = FindProfile(config, sourceProfileId)
                         ?? throw new InvalidOperationException($"找不到要复制的 Mod 集：{sourceProfileId}");

            var copy = new ModProfile
            {
                Id = GenerateUniqueId(trimmedName, config.Profiles),
                Name = trimmedName,
                MinecraftVersion = source.MinecraftVersion,
                Loader = source.Loader,
                Entries = source.Entries
                    .Select(e => new ModProfileEntry
                    {
                        FileName = e.FileName,
                        ModId = e.ModId,
                        DisplayName = e.DisplayName,
                    })
                    .ToList(),
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            config.Profiles.Add(copy);
            SaveUnsafe(gameDirectory, config);
            return copy;
        }
    }

    public ModProfile UpdateProfileMetadata(
        string gameDirectory,
        string profileId,
        string newName,
        string? minecraftVersion,
        ModLoader? loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        var trimmedName = newName?.Trim() ?? "";
        if (trimmedName.Length == 0)
        {
            throw new ArgumentException("Mod 集名称不能为空。", nameof(newName));
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var profile = FindProfile(config, profileId)
                          ?? throw new InvalidOperationException($"找不到 Mod 集：{profileId}");

            profile.Name = trimmedName;
            profile.MinecraftVersion = NormalizeOptional(minecraftVersion);
            profile.Loader = loader;
            profile.UpdatedAt = DateTimeOffset.UtcNow;

            SaveUnsafe(gameDirectory, config);
            return profile;
        }
    }

    public void DeleteProfile(string gameDirectory, string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var targetIndex = config.Profiles.FindIndex(p =>
                string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (targetIndex < 0)
            {
                return;
            }

            var wasActive = string.Equals(config.ActiveProfileId, profileId, StringComparison.OrdinalIgnoreCase);
            if (wasActive && config.Profiles.Count > 1)
            {
                EnsureGameNotRunning(gameDirectory);
            }

            config.Profiles.RemoveAt(targetIndex);

            if (wasActive)
            {
                if (config.Profiles.Count == 0)
                {
                    config.ActiveProfileId = null;
                    SaveUnsafe(gameDirectory, config);
                }
                else
                {
                    SwitchProfileUnsafe(config, gameDirectory, config.Profiles[0], reconcilePrevious: false);
                }
            }
            else
            {
                SaveUnsafe(gameDirectory, config);
            }
        }
    }

    public ModProfileCompatibility CheckCompatibility(ModProfile profile, GameVersion? version)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (version is null || profile.IsEnvironmentCompatible(version))
        {
            return new ModProfileCompatibility(true);
        }

        var versionLabel = $"{version.MinecraftVersion} · {version.Loader}";
        return new ModProfileCompatibility(
            false,
            $"Mod 集「{profile.Name}」标记为 {profile.EnvironmentLabel}，与当前版本（{versionLabel}）不匹配。仍要切换吗？");
    }

    public ModProfileSwitchResult SwitchProfile(string gameDirectory, string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var targetProfile = FindProfile(config, profileId)
                                ?? throw new InvalidOperationException($"找不到 Mod 集：{profileId}");

            return SwitchProfileUnsafe(config, gameDirectory, targetProfile, reconcilePrevious: true);
        }
    }

    public bool ReconcileActiveProfile(string gameDirectory, IContentMetadataReader? metadataReader = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return false;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            if (!ReconcileActiveProfileUnsafe(config, gameDirectory, metadataReader))
            {
                return false;
            }

            SaveUnsafe(gameDirectory, config);
            return true;
        }
    }

    private bool ReconcileActiveProfileUnsafe(
        ModProfileConfig config,
        string gameDirectory,
        IContentMetadataReader? metadataReader)
    {
        if (string.IsNullOrWhiteSpace(config.ActiveProfileId))
        {
            return false;
        }

        var activeProfile = FindProfile(config, config.ActiveProfileId);
        if (activeProfile is null)
        {
            return false;
        }

        var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(ContentKind.Mods));
        var currentEnabledFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(modsDir))
        {
            foreach (var path in Directory.EnumerateFiles(modsDir))
            {
                var fileName = Path.GetFileName(path);
                if (!IsEnabledModFile(fileName))
                {
                    continue;
                }

                var baseName = NormalizeBaseFileName(fileName);
                if (baseName.Length > 0)
                {
                    currentEnabledFiles[baseName] = fileName;
                }
            }
        }

        var changed = false;

        var removed = activeProfile.Entries.RemoveAll(e =>
        {
            var baseName = NormalizeBaseFileName(e.FileName);
            return baseName.Length == 0 || !currentEnabledFiles.ContainsKey(baseName);
        });
        if (removed > 0)
        {
            changed = true;
        }

        var existingByBase = new Dictionary<string, ModProfileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in activeProfile.Entries)
        {
            var baseName = NormalizeBaseFileName(entry.FileName);
            if (baseName.Length > 0)
            {
                existingByBase[baseName] = entry;
            }
        }

        foreach (var (baseName, actualFileName) in currentEnabledFiles)
        {
            if (existingByBase.TryGetValue(baseName, out var existing))
            {
                if (!string.Equals(existing.FileName, actualFileName, StringComparison.Ordinal))
                {
                    existing.FileName = actualFileName;
                    changed = true;
                }

                continue;
            }

            string? modId = null;
            string? displayName = null;
            if (metadataReader is not null)
            {
                try
                {
                    var fullPath = Path.Combine(modsDir, actualFileName);
                    var info = new FileInfo(fullPath);
                    var pack = new ContentPack(actualFileName, fullPath, IsDirectory: false, info.Length, info.LastWriteTimeUtc);
                    var meta = metadataReader.Read(ContentKind.Mods, pack, computeHash: false);
                    modId = meta.ModId;
                    displayName = meta.Name;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                }
            }

            activeProfile.Entries.Add(new ModProfileEntry
            {
                FileName = actualFileName,
                ModId = NormalizeOptional(modId),
                DisplayName = NormalizeOptional(displayName),
            });
            changed = true;
        }

        if (changed)
        {
            activeProfile.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return changed;
    }

    private ModProfileSwitchResult SwitchProfileUnsafe(
        ModProfileConfig config,
        string gameDirectory,
        ModProfile targetProfile,
        bool reconcilePrevious)
    {
        EnsureGameNotRunning(gameDirectory);

        if (reconcilePrevious
            && !string.IsNullOrWhiteSpace(config.ActiveProfileId)
            && !string.Equals(config.ActiveProfileId, targetProfile.Id, StringComparison.OrdinalIgnoreCase))
        {
            ReconcileActiveProfileUnsafe(config, gameDirectory, metadataReader: null);
        }

        keybindVault?.CaptureFromOptions(gameDirectory);

        var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(ContentKind.Mods));
        var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);

        var targetSet = new HashSet<string>(
            targetProfile.Entries
                .Select(e => NormalizeBaseFileName(e.FileName))
                .Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var enabledCount = 0;
        var disabledCount = 0;
        var unchangedCount = 0;
        var appliedMoves = new List<(string From, string To)>();

        try
        {
            // 1. 处理当前 mods/ 目录：不在目标集中的移入 modslibrary/；在目标集中但带 .disabled 的就地启用
            if (Directory.Exists(modsDir))
            {
                foreach (var path in Directory.EnumerateFiles(modsDir).ToList())
                {
                    var fileName = Path.GetFileName(path);
                    if (!IsManagedModFile(fileName))
                    {
                        continue;
                    }

                    var baseName = NormalizeBaseFileName(fileName);
                    var isDisabledSuffix = fileName.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase);

                    if (!targetSet.Contains(baseName))
                    {
                        Directory.CreateDirectory(libraryDir);
                        var destination = Path.Combine(libraryDir, baseName);

                        // 若 modslibrary/ 中已存在同名文件（极少见），先备份原有副本再移入，全部压入回滚栈
                        if (File.Exists(destination))
                        {
                            var backupPath = ContentBackupHelper.BuildBackupPath(destination);
                            File.Move(destination, backupPath);
                            appliedMoves.Add((destination, backupPath));
                        }

                        File.Move(path, destination);
                        appliedMoves.Add((path, destination));
                        disabledCount++;
                    }
                    else if (isDisabledSuffix)
                    {
                        var enabledPath = Path.Combine(modsDir, baseName);
                        if (File.Exists(enabledPath))
                        {
                            var backupPath = ContentBackupHelper.BuildBackupPath(path);
                            File.Move(path, backupPath);
                            appliedMoves.Add((path, backupPath));
                            unchangedCount++;
                        }
                        else
                        {
                            File.Move(path, enabledPath);
                            appliedMoves.Add((path, enabledPath));
                            enabledCount++;
                        }
                    }
                    else
                    {
                        unchangedCount++;
                    }
                }
            }

            // 2. 处理 modslibrary/ 目录：在目标集中的移入 mods/
            if (Directory.Exists(libraryDir))
            {
                foreach (var path in Directory.EnumerateFiles(libraryDir).ToList())
                {
                    var fileName = Path.GetFileName(path);
                    if (!IsManagedModFile(fileName))
                    {
                        continue;
                    }

                    var baseName = NormalizeBaseFileName(fileName);
                    if (!targetSet.Contains(baseName))
                    {
                        continue;
                    }

                    Directory.CreateDirectory(modsDir);
                    var destination = Path.Combine(modsDir, baseName);
                    if (!File.Exists(destination))
                    {
                        File.Move(path, destination);
                        appliedMoves.Add((path, destination));
                        enabledCount++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RollbackMoves(appliedMoves);
            logger?.LogError(ex, "切换 Mod 集「{Profile}」失败，已回滚 {Count} 项移动", targetProfile.Name, appliedMoves.Count);
            throw;
        }

        // 3. 统计目标集中磁盘缺失的条目
        var missingFiles = new List<string>();
        foreach (var entry in targetProfile.Entries)
        {
            var baseName = NormalizeBaseFileName(entry.FileName);
            if (baseName.Length == 0)
            {
                continue;
            }

            var expectedPath = Path.Combine(modsDir, baseName);
            if (!File.Exists(expectedPath))
            {
                missingFiles.Add(baseName);
            }
        }

        config.ActiveProfileId = targetProfile.Id;
        SaveUnsafe(gameDirectory, config);

        keybindVault?.RestoreMissingToOptions(gameDirectory);

        logger?.LogInformation(
            "已切换至 Mod 集「{Profile}」：启用 {Enabled}，移至仓库 {Disabled}，不变 {Unchanged}，缺失 {Missing}",
            targetProfile.Name,
            enabledCount,
            disabledCount,
            unchangedCount,
            missingFiles.Count);

        return new ModProfileSwitchResult(
            targetProfile.Id,
            targetProfile.Name,
            enabledCount,
            disabledCount,
            unchangedCount,
            missingFiles);
    }

    public bool SyncActiveProfileEntry(
        string gameDirectory,
        string fileName,
        string? modId,
        string? displayName,
        bool enabled)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            if (string.IsNullOrWhiteSpace(config.ActiveProfileId))
            {
                return false;
            }

            var profile = FindProfile(config, config.ActiveProfileId);
            if (profile is null)
            {
                return false;
            }

            var changed = SetEntryMembershipUnsafe(profile, fileName, modId, displayName, enabled);
            if (changed)
            {
                profile.UpdatedAt = DateTimeOffset.UtcNow;
                SaveUnsafe(gameDirectory, config);
            }

            return changed;
        }
    }

    public bool SetFileMembership(
        string gameDirectory,
        string profileId,
        string fileName,
        string? modId,
        string? displayName,
        bool included)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        if (string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var profile = FindProfile(config, profileId);
            if (profile is null)
            {
                return false;
            }

            var changed = SetEntryMembershipUnsafe(profile, fileName, modId, displayName, included);
            if (changed)
            {
                profile.UpdatedAt = DateTimeOffset.UtcNow;
                SaveUnsafe(gameDirectory, config);
            }

            return changed;
        }
    }

    public IReadOnlyList<ModProfile> GetProfilesForFile(string gameDirectory, string fileName)
    {
        var baseName = NormalizeBaseFileName(fileName);
        if (string.IsNullOrWhiteSpace(gameDirectory) || baseName.Length == 0)
        {
            return [];
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            return config.Profiles
                .Where(p => p.Entries.Any(e => string.Equals(NormalizeBaseFileName(e.FileName), baseName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    public IReadOnlyList<ModProfile> GetOtherProfilesForFile(
        string gameDirectory,
        string fileName,
        string? excludeProfileId = null)
    {
        var baseName = NormalizeBaseFileName(fileName);
        if (string.IsNullOrWhiteSpace(gameDirectory) || baseName.Length == 0)
        {
            return [];
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var excludeId = excludeProfileId ?? config.ActiveProfileId;

            return config.Profiles
                .Where(p => !string.Equals(p.Id, excludeId, StringComparison.OrdinalIgnoreCase)
                            && p.Entries.Any(e => string.Equals(NormalizeBaseFileName(e.FileName), baseName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    public HashSet<string> GetProtectedFileNames(string gameDirectory, string? excludeProfileId = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return result;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var excludeId = excludeProfileId ?? config.ActiveProfileId;

            foreach (var profile in config.Profiles)
            {
                if (string.Equals(profile.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var entry in profile.Entries)
                {
                    var baseName = NormalizeBaseFileName(entry.FileName);
                    if (baseName.Length > 0)
                    {
                        result.Add(baseName);
                    }
                }
            }

            return result;
        }
    }

    public int OnFileReplaced(
        string gameDirectory,
        string oldFileName,
        string newFileName,
        string? newModId,
        string? newDisplayName,
        ModProfileUpdateMode mode = ModProfileUpdateMode.SyncAllReferencingProfiles)
    {
        var oldBase = NormalizeBaseFileName(oldFileName);
        var newBase = NormalizeBaseFileName(newFileName);
        if (string.IsNullOrWhiteSpace(gameDirectory) || oldBase.Length == 0 || newBase.Length == 0)
        {
            return 0;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var updatedProfiles = 0;

            foreach (var profile in config.Profiles)
            {
                if (mode == ModProfileUpdateMode.ForkCurrentProfileOnly
                    && !string.Equals(profile.Id, config.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var index = profile.Entries.FindIndex(e =>
                    string.Equals(NormalizeBaseFileName(e.FileName), oldBase, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    continue;
                }

                var existingNewIndex = profile.Entries.FindIndex(e =>
                    string.Equals(NormalizeBaseFileName(e.FileName), newBase, StringComparison.OrdinalIgnoreCase));

                if (existingNewIndex >= 0 && existingNewIndex != index)
                {
                    // 新文件已在该集中，去掉旧引用避免重复
                    profile.Entries.RemoveAt(index);
                }
                else
                {
                    var entry = profile.Entries[index];
                    entry.FileName = newBase;
                    if (!string.IsNullOrWhiteSpace(newModId))
                    {
                        entry.ModId = newModId;
                    }

                    if (!string.IsNullOrWhiteSpace(newDisplayName))
                    {
                        entry.DisplayName = newDisplayName;
                    }
                }

                profile.UpdatedAt = DateTimeOffset.UtcNow;
                updatedProfiles++;
            }

            if (updatedProfiles > 0)
            {
                SaveUnsafe(gameDirectory, config);
            }

            return updatedProfiles;
        }
    }

    public int OnFileDeleted(string gameDirectory, string fileName)
    {
        var baseName = NormalizeBaseFileName(fileName);
        if (string.IsNullOrWhiteSpace(gameDirectory) || baseName.Length == 0)
        {
            return 0;
        }

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var updated = 0;

            foreach (var profile in config.Profiles)
            {
                var removed = profile.Entries.RemoveAll(e =>
                    string.Equals(NormalizeBaseFileName(e.FileName), baseName, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    profile.UpdatedAt = DateTimeOffset.UtcNow;
                    updated++;
                }
            }

            if (updated > 0)
            {
                SaveUnsafe(gameDirectory, config);
            }

            return updated;
        }
    }

    public int RemoveMissingEntries(string gameDirectory, string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);

        lock (_sync)
        {
            var config = LoadUnsafe(gameDirectory);
            var profile = FindProfile(config, profileId);
            if (profile is null)
            {
                return 0;
            }

            var modsDir = Path.Combine(gameDirectory, ContentFolders.GetFolderName(ContentKind.Mods));
            var libraryDir = ContentFolders.GetModsLibraryDirectory(gameDirectory);

            var removed = profile.Entries.RemoveAll(e =>
            {
                var baseName = NormalizeBaseFileName(e.FileName);
                if (baseName.Length == 0)
                {
                    return true;
                }

                return !File.Exists(Path.Combine(modsDir, baseName))
                       && !File.Exists(Path.Combine(modsDir, baseName + ContentPack.DisabledSuffix))
                       && !File.Exists(Path.Combine(libraryDir, baseName))
                       && !File.Exists(Path.Combine(libraryDir, baseName + ContentPack.DisabledSuffix));
            });

            if (removed > 0)
            {
                profile.UpdatedAt = DateTimeOffset.UtcNow;
                SaveUnsafe(gameDirectory, config);
            }

            return removed;
        }
    }

    private void EnsureGameNotRunning(string gameDirectory)
    {
        if (processManager is null)
        {
            return;
        }

        var normalizedTarget = NormalizeDirectoryPath(gameDirectory);
        foreach (var session in processManager.ActiveSessions)
        {
            if (string.Equals(NormalizeDirectoryPath(session.GameDirectory), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("当前游戏目录有进程正在运行，请先关闭游戏再切换 Mod 集。");
            }
        }
    }

    private void RollbackMoves(List<(string From, string To)> appliedMoves)
    {
        for (var i = appliedMoves.Count - 1; i >= 0; i--)
        {
            var (from, to) = appliedMoves[i];
            try
            {
                if (File.Exists(to) && !File.Exists(from))
                {
                    File.Move(to, from);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "回滚移动失败: {To} -> {From}", to, from);
            }
        }
    }

    private static bool SetEntryMembershipUnsafe(
        ModProfile profile,
        string fileName,
        string? modId,
        string? displayName,
        bool included)
    {
        var baseName = NormalizeBaseFileName(fileName);
        if (baseName.Length == 0)
        {
            return false;
        }

        var index = profile.Entries.FindIndex(e =>
            string.Equals(NormalizeBaseFileName(e.FileName), baseName, StringComparison.OrdinalIgnoreCase));

        if (included)
        {
            if (index >= 0)
            {
                var changed = false;
                var entry = profile.Entries[index];
                if (!string.IsNullOrWhiteSpace(modId) && !string.Equals(entry.ModId, modId, StringComparison.Ordinal))
                {
                    entry.ModId = modId;
                    changed = true;
                }

                if (!string.IsNullOrWhiteSpace(displayName) && !string.Equals(entry.DisplayName, displayName, StringComparison.Ordinal))
                {
                    entry.DisplayName = displayName;
                    changed = true;
                }

                return changed;
            }

            profile.Entries.Add(new ModProfileEntry
            {
                FileName = baseName,
                ModId = NormalizeOptional(modId),
                DisplayName = NormalizeOptional(displayName),
            });
            return true;
        }

        if (index < 0)
        {
            return false;
        }

        profile.Entries.RemoveAt(index);
        return true;
    }

    private static ModProfileConfig LoadUnsafe(string gameDirectory)
    {
        var path = GetConfigPath(gameDirectory);
        if (!File.Exists(path))
        {
            return new ModProfileConfig();
        }

        try
        {
            var json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<ModProfileConfig>(json, JsonOptions);
            if (config is null)
            {
                return new ModProfileConfig();
            }

            config.Profiles ??= [];
            foreach (var profile in config.Profiles)
            {
                profile.Entries ??= [];
            }

            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ModProfileConfig();
        }
    }

    private static void SaveUnsafe(string gameDirectory, ModProfileConfig config)
    {
        var path = GetConfigPath(gameDirectory);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static ModProfile? FindProfile(ModProfileConfig config, string? profileId) =>
        string.IsNullOrWhiteSpace(profileId)
            ? null
            : config.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

    private static List<ModProfileEntry> DeduplicateEntries(IReadOnlyList<ModProfileEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ModProfileEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var baseName = NormalizeBaseFileName(entry.FileName);
            if (baseName.Length == 0 || !seen.Add(baseName))
            {
                continue;
            }

            result.Add(new ModProfileEntry
            {
                FileName = baseName,
                ModId = NormalizeOptional(entry.ModId),
                DisplayName = NormalizeOptional(entry.DisplayName),
            });
        }

        return result;
    }

    private static string GenerateUniqueId(string name, List<ModProfile> existing)
    {
        var sanitized = new string(name
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray())
            .Trim('-');
        while (sanitized.Contains("--", StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace("--", "-", StringComparison.Ordinal);
        }

        if (sanitized.Length == 0)
        {
            sanitized = "profile";
        }

        if (sanitized.Length > 24)
        {
            sanitized = sanitized[..24].TrimEnd('-');
        }

        var candidate = sanitized;
        var index = 2;
        while (existing.Any(p => string.Equals(p.Id, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{sanitized}-{index++}";
        }

        return candidate;
    }

    private static bool IsEnabledModFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)
            || fileName.StartsWith('.')
            || fileName.StartsWith('_')
            || fileName.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(ContentPack.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is ".jar" or ".zip";
    }

    private static bool IsManagedModFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)
            || fileName.StartsWith('.')
            || fileName.StartsWith('_')
            || fileName.EndsWith(ContentPack.BackupSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var baseName = NormalizeBaseFileName(fileName);
        var ext = Path.GetExtension(baseName).ToLowerInvariant();
        return ext is ".jar" or ".zip";
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
