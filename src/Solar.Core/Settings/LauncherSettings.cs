using Solar.Core.Memory;

namespace Solar.Core.Settings;

/// <summary>全局启动器设置，持久化到 <c>%APPDATA%\SolarLauncher\settings.json</c>。</summary>
public sealed class LauncherSettings
{
    /// <summary>内存分配方式：自动按内存与模组数量计算，或使用 <see cref="MaxMemoryMb"/>。</summary>
    public MemoryAllocationMode MemoryAllocationMode { get; set; } = MemoryAllocationMode.Automatic;

    /// <summary>手动模式下游戏内存上限（MB）；自动模式下不使用。</summary>
    public int MaxMemoryMb { get; set; } = 4096;

    /// <summary>
    /// 当前激活的游戏目录（.minecraft）。所有未隔离版本共用其中的存档、模组与配置。
    /// 留空表示使用程序目录下的 .minecraft；空值才能保持便携性，
    /// 所以填成默认值时也按空值保存。
    /// </summary>
    public string? MinecraftDirectory { get; set; }

    /// <summary>已登记的 MC 文件夹列表（多文件夹切换，对应 PCL 的 McFolderList）。</summary>
    public List<Paths.MinecraftFolder> MinecraftFolders { get; set; } = [];

    /// <summary>当前激活的 MC 文件夹 Id；为空时回退到列表第一项。</summary>
    public string? ActiveFolderId { get; set; }

    /// <summary>自定义 Java 路径；为空时自动探测。</summary>
    public string? JavaPath { get; set; }

    /// <summary>缺少合适 Java 时是否自动下载 Mojang 官方 Java 运行时（对齐 PCL 默认开启）。</summary>
    public bool AutoDownloadJava { get; set; } = true;

    /// <summary>用户手动导入的 java.exe 路径列表，持久化显示在 Java 列表中。</summary>
    public List<string> CustomJavaPaths { get; set; } = [];

    /// <summary>额外 JVM 参数，一行一个。</summary>
    public string ExtraJvmArguments { get; set; } = "";

    /// <summary>额外游戏参数。</summary>
    public string ExtraGameArguments { get; set; } = "";

    /// <summary>下载线程数。</summary>
    public int DownloadThreads { get; set; } = 8;

    /// <summary>版本清单下载源，可替换为国内镜像。</summary>
    public string VersionManifestUrl { get; set; } = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    /// <summary>
    /// 下载镜像根地址，留空表示直连 Mojang。
    /// 例如 BMCLAPI：<c>https://bmclapi2.bangbang93.com</c>。
    /// </summary>
    public string? DownloadMirrorUrl { get; set; }

    /// <summary>
    /// Mod 来源（Modrinth / CurseForge）的访问偏好。
    /// 默认「官方优先」：直连能通时延迟最低，超时后自动降级到镜像。
    /// </summary>
    public Mods.ModSourcePreference ModSourcePreference { get; set; } = Mods.ModSourcePreference.Auto;

    /// <summary>
    /// Mod 源镜像根地址。默认 MCIM，它同时代理 Modrinth 与 CurseForge
    /// （后者不需要 API Key，这是国内可用 CurseForge 的唯一途径）。
    /// </summary>
    public string? ModMirrorUrl { get; set; } = "https://mod.mcimirror.top";

    /// <summary>
    /// 自备的 CurseForge API Key。留空时官方 API 一律 403，只能走镜像。
    /// 启动器不分发 Key——那违反 CurseForge 的使用条款。
    /// </summary>
    public string? CurseForgeApiKey { get; set; }

    /// <summary>游戏窗口出现后对启动器窗口的处理方式。默认保持不动。</summary>
    public AfterLaunchAction AfterLaunchAction { get; set; } = AfterLaunchAction.Nothing;

    /// <summary>启动游戏时是否自动打开独立实时日志窗口。</summary>
    public bool AutoOpenLogWindow { get; set; }

    /// <summary>
    /// 新建版本时版本隔离的默认档位（对齐 PCL 的 5 档）。默认隔离所有版本。
    /// </summary>
    public VersionIsolationScope DefaultIsolationScope { get; set; } = VersionIsolationScope.All;

    /// <summary>
    /// 首次启动时写进 options.txt 的游戏语言（对齐 PCL 的「帮助中文」）。
    /// 只在游戏目录还没有语言设置、或还没有存档时生效，不会覆盖玩家自己改过的语言。
    /// </summary>
    public GameLanguage GameLanguage { get; set; } = GameLanguage.ChineseSimplified;

    /// <summary>应用内更新通道：默认自动跟随当前版本是否为预发布版。</summary>
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Auto;

    /// <summary>是否在启动器启动时静默检查更新。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>用户选择忽略的更新版本号（不带前导 v），仅跳过自动弹窗/横幅提示，仍可手动检查。</summary>
    public string? IgnoredUpdateVersion { get; set; }

    /// <summary>是否启用内置本地 MCP 服务（默认关闭，仅监听 127.0.0.1）。</summary>
    public bool McpEnabled { get; set; }

    /// <summary>内置 MCP 服务的本地监听端口（1024–65535）。</summary>
    public int McpPort { get; set; } = 27182;

    /// <summary>内置 MCP 服务的权限档位。</summary>
    public McpPermissionLevel McpPermissionLevel { get; set; } = McpPermissionLevel.Standard;

    /// <summary>内置 MCP 服务的 Bearer Token（落盘时经 DPAPI 加密，内存中为明文）。</summary>
    public string? McpAuthToken { get; set; }

    /// <summary>内容管理页（Mods / 资源包 / 光影 / 存档）各分区表格的可见列偏好。</summary>
    public Dictionary<string, List<string>>? ContentTableVisibleColumns { get; set; }

}

/// <summary>内置 MCP 服务允许外部 Agent 执行的操作权限级别。</summary>
public enum McpPermissionLevel
{
    /// <summary>只读诊断：仅允许查询状态、版本、Mod、日志、崩溃分析与配置文件读取。</summary>
    ReadOnly = 0,

    /// <summary>调试与调优（推荐）：允许启停游戏、下载/更新/开关 Mod、创建版本与备份后修改配置。</summary>
    Standard = 1,

    /// <summary>完全控制：额外允许删除版本/Mod/存档及修改全局启动器设置。</summary>
    Full = 2,
}

/// <summary>应用内更新的发布通道。</summary>
public enum UpdateChannel
{
    /// <summary>自动跟随：当前为预发布版时包含预发布版，当前为正式版时仅检查正式版。</summary>
    Auto = 0,

    /// <summary>仅检查正式版（忽略预发布版）。</summary>
    Stable = 1,

    /// <summary>包含预发布版（Beta / Alpha）。</summary>
    Prerelease = 2,
}

/// <summary>游戏启动成功后启动器窗口的处理方式。</summary>
public enum AfterLaunchAction
{
    /// <summary>什么都不做，启动器留在原地。</summary>
    Nothing = 0,

    /// <summary>把启动器最小化到任务栏。</summary>
    Minimize = 1,

    /// <summary>关闭启动器。游戏是独立进程，不受影响。</summary>
    Close = 2,
}

/// <summary>首次启动时写进 options.txt 的游戏语言。</summary>
public enum GameLanguage
{
    /// <summary>简体中文（PCL 的默认行为）。</summary>
    ChineseSimplified = 0,

    /// <summary>繁體中文。</summary>
    ChineseTraditional = 1,

    /// <summary>English (US)。</summary>
    English = 2,
}

/// <summary>版本隔离的全局默认档位，对齐 PCL 的 5 档。</summary>
public enum VersionIsolationScope
{
    /// <summary>不隔离，全部共用游戏目录。</summary>
    Off = 0,

    /// <summary>只隔离可安装 Mod 的版本（带加载器或附加组件）。</summary>
    Modable = 1,

    /// <summary>只隔离非正式版（快照、预发布、远古 Beta/Alpha）。</summary>
    Unstable = 2,

    /// <summary>隔离可安装 Mod 的版本与非正式版。</summary>
    ModableOrUnstable = 3,

    /// <summary>隔离所有版本（PCL 的默认行为）。</summary>
    All = 4,
}
