using System.Text.Json.Serialization;
using Solar.Core.Versions;

namespace Solar.Core.Content;

/// <summary>Mod 集中的一个模组引用条目，以去掉 <c>.disabled</c> 后的精确基础文件名为唯一锚点。</summary>
public sealed class ModProfileEntry
{
    public string FileName { get; set; } = "";

    public string? ModId { get; set; }

    public string? DisplayName { get; set; }
}

/// <summary>扁平化的 Mod 集定义；同一时刻只允许激活一个 Mod 集（或自由模式）。</summary>
public sealed class ModProfile
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>可选：关联的 Minecraft 版本（如 <c>1.21.4</c>），为空表示不限。</summary>
    public string? MinecraftVersion { get; set; }

    /// <summary>可选：关联的加载器，为空表示不限。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ModLoader? Loader { get; set; }

    public List<ModProfileEntry> Entries { get; set; } = [];

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string EnvironmentLabel
    {
        get
        {
            var hasMc = !string.IsNullOrWhiteSpace(MinecraftVersion);
            var hasLoader = Loader is not null && Loader != ModLoader.Vanilla;
            if (hasMc && hasLoader)
            {
                return $"{MinecraftVersion!.Trim()} · {Loader}";
            }

            if (hasMc)
            {
                return MinecraftVersion!.Trim();
            }

            if (hasLoader)
            {
                return Loader!.Value.ToString();
            }

            if (Loader == ModLoader.Vanilla)
            {
                return "原版";
            }

            return "不限环境";
        }
    }

    /// <summary>
    /// 检查该 Mod 集声明的环境是否兼容目标游戏版本。
    /// 字段留空表示不限；Quilt 版本兼容标记为 Fabric 的 Mod 集。
    /// </summary>
    public bool IsEnvironmentCompatible(GameVersion? version)
    {
        if (version is null)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(MinecraftVersion)
            && !string.Equals(MinecraftVersion.Trim(), version.MinecraftVersion?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Loader is { } requiredLoader && requiredLoader != version.Loader)
        {
            if (version.Loader == ModLoader.Quilt && requiredLoader == ModLoader.Fabric)
            {
                return true;
            }

            return false;
        }

        return true;
    }
}

/// <summary>存储在 <c>&lt;gameDirectory&gt;/.solar/mod-profiles.json</c> 中的 Mod 集配置。</summary>
public sealed class ModProfileConfig
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>当前激活的 Mod 集 ID；为 null 表示自由模式（不受 Mod 集约束）。</summary>
    public string? ActiveProfileId { get; set; }

    public List<ModProfile> Profiles { get; set; } = [];
}

/// <summary>切换 Mod 集后的统计结果。</summary>
public sealed record ModProfileSwitchResult(
    string? ActiveProfileId,
    string? ActiveProfileName,
    int EnabledCount,
    int DisabledCount,
    int UnchangedCount,
    IReadOnlyList<string> MissingFiles);

/// <summary>Mod 集与当前目标游戏版本的兼容性检查结果。</summary>
public sealed record ModProfileCompatibility(bool IsCompatible, string? WarningMessage = null);

/// <summary>更新多集共享 Mod 文件时的引用更新策略。</summary>
public enum ModProfileUpdateMode
{
    /// <summary>默认：旧文件归档为 .bak，所有引用旧文件的 Mod 集同步改指新文件。</summary>
    SyncAllReferencingProfiles,

    /// <summary>分叉：旧文件保留在 modslibrary/ 供其他集继续使用，仅当前激活集改指新文件。</summary>
    ForkCurrentProfileOnly,
}
