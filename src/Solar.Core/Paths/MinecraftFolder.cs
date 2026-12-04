namespace Solar.Core.Paths;

/// <summary>
/// 一个已登记的 MC 文件夹（<c>.minecraft</c> 根目录），对应 PCL 的 <c>McFolderList</c> 条目。
/// 各自记住上次选中的启动版本，切换文件夹时无需重新选择。
/// </summary>
public sealed class MinecraftFolder
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>
    /// 目录路径；空字符串表示便携默认目录（<see cref="AppPaths.DefaultMinecraft"/>）。
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>该文件夹下上次选中的启动版本 Id。</summary>
    public string? SelectedVersionId { get; set; }
}
