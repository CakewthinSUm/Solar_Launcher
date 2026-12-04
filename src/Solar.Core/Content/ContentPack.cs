namespace Solar.Core.Content;

/// <summary>内容管理页签对应的游戏目录子文件夹。</summary>
public enum ContentKind
{
    Mods,
    ResourcePacks,
    ShaderPacks,
    Saves,
}

public static class ContentFolders
{
    /// <summary>该类型内容在游戏目录下的文件夹名。</summary>
    public static string GetFolderName(ContentKind kind) => kind switch
    {
        ContentKind.Mods => "mods",
        ContentKind.ResourcePacks => "resourcepacks",
        ContentKind.ShaderPacks => "shaderpacks",
        ContentKind.Saves => "saves",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>
/// 游戏目录里的一个内容条目（模组 / 资源包 / 光影包 / 存档）。
/// 资源包与光影包既可以是 zip，也可以是解压后的文件夹；存档始终是文件夹。
/// </summary>
public sealed record ContentPack(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset ModifiedAt)
{
    private const string DisabledSuffix = ".disabled";

    /// <summary>文件是否处于禁用状态（文件名以 <c>.disabled</c> 结尾）。</summary>
    public bool IsDisabled => !IsDirectory && Name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);

    public bool IsEnabled => !IsDisabled;

    /// <summary>去掉 <c>.disabled</c> 后缀的展示名称。</summary>
    public string DisplayName => IsDisabled ? Name[..^DisabledSuffix.Length] : Name;

    public string StatusText => IsDisabled ? "已禁用" : "";

    /// <summary>文件夹不统计体积（资源包、存档展开后文件数很多，每次列表都遍历代价太大）。</summary>
    public string SizeText => IsDirectory ? "文件夹" : FormatSize(SizeBytes);

    public string MetaText => IsDisabled
        ? $"{SizeText} · {ModifiedAt.LocalDateTime:yyyy-MM-dd HH:mm} · 已禁用"
        : $"{SizeText} · {ModifiedAt.LocalDateTime:yyyy-MM-dd HH:mm}";

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
