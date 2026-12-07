using System.Reflection;
using System.Runtime.InteropServices;

namespace Solar.Core.Updates;

/// <summary>当前启动器的便携分发形态。</summary>
public enum AppDistributionKind
{
    /// <summary>单文件自解压 exe。</summary>
    SingleFile = 0,

    /// <summary>解压即用的便携目录（exe 旁边放着依赖 dll 与 .xbf）。</summary>
    PortableDirectory = 1,
}

/// <summary>GitHub Releases 更新源配置。</summary>
public sealed record UpdateOptions(
    string RepositoryOwner = "CakewthinSUm",
    string RepositoryName = "Solar_Launcher",
    string ApiBaseUrl = "https://api.github.com",
    string? ManifestUrl = null,
    string? LegacyManifestUrl = null)
{
    public string GetManifestUrl() =>
        !string.IsNullOrWhiteSpace(ManifestUrl)
            ? ManifestUrl.Trim()
            : $"https://raw.githubusercontent.com/{RepositoryOwner}/{RepositoryName}/main/updates/latest.json";

    public string GetLegacyManifestUrl() =>
        !string.IsNullOrWhiteSpace(LegacyManifestUrl)
            ? LegacyManifestUrl.Trim()
            : $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/latest/download/latest.json";
}

/// <summary>发版附带的静态 <c>latest.json</c> 清单结构（支持 v2 双通道与 v1 单条目，用于绕过 GitHub API 60 次/小时限流）。</summary>
public sealed class UpdateManifestDto
{
    public int SchemaVersion { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public UpdateManifestChannelsDto? Channels { get; set; }
    public string? Version { get; set; }
    public string? Tag { get; set; }
    public string? Title { get; set; }
    public bool Prerelease { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? Notes { get; set; }
    public string? ReleaseUrl { get; set; }
    public Dictionary<string, UpdateManifestAssetDto>? Assets { get; set; }
}

/// <summary>v2 静态更新清单的双通道容器。</summary>
public sealed class UpdateManifestChannelsDto
{
    public UpdateManifestDto? Stable { get; set; }
    public UpdateManifestDto? Prerelease { get; set; }
}

/// <summary>静态清单中的单个更新包条目。</summary>
public sealed class UpdateManifestAssetDto
{
    public string? Name { get; set; }
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
    public long Size { get; set; }
}

/// <summary>当前进程的运行环境信息：版本、架构、分发形态与真实安装目录。</summary>
public sealed record AppRuntimeEnvironment(
    SemanticVersion CurrentVersion,
    string ArchitectureRid,
    AppDistributionKind DistributionKind,
    string ProcessPath,
    string InstallDirectory,
    int ProcessId)
{
    /// <summary>探测当前运行实例的版本、架构与便携形态。</summary>
    public static AppRuntimeEnvironment DetectCurrent()
    {
        var entry = Assembly.GetEntryAssembly();
        var infoVersion = entry?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!SemanticVersion.TryParse(infoVersion, out var currentVersion) || currentVersion is null)
        {
            var asmVersion = entry?.GetName().Version;
            currentVersion = asmVersion is not null
                ? new SemanticVersion(
                    Math.Max(0, asmVersion.Major),
                    Math.Max(0, asmVersion.Minor),
                    Math.Max(0, asmVersion.Build))
                : new SemanticVersion(0, 0, 0);
        }

        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => "win-x64",
        };

        var processPath = Environment.ProcessPath;
        var isDotnetHost = string.IsNullOrEmpty(processPath)
            || string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase);

        string installDir;
        if (isDotnetHost)
        {
            installDir = Path.GetFullPath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            processPath = Path.Combine(installDir, "SolarLauncher.exe");
        }
        else
        {
            processPath = Path.GetFullPath(processPath!);
            installDir = Path.GetDirectoryName(processPath)
                ?? Path.GetFullPath(AppContext.BaseDirectory);
        }

        // 单文件运行时依赖被解压到 %TEMP%，真实程序目录下不会出现 Solar.Core.dll
        var kind = File.Exists(Path.Combine(installDir, "Solar.Core.dll"))
            ? AppDistributionKind.PortableDirectory
            : AppDistributionKind.SingleFile;

        return new AppRuntimeEnvironment(
            currentVersion,
            rid,
            kind,
            processPath,
            installDir,
            Environment.ProcessId);
    }
}

/// <summary>一个可用的远程更新包描述。</summary>
public sealed record UpdateInfo(
    SemanticVersion Version,
    string TagName,
    string Title,
    string ReleaseNotes,
    DateTimeOffset? PublishedAt,
    bool IsPrerelease,
    string ReleasePageUrl,
    string AssetName,
    string DownloadUrl,
    long AssetSize,
    string? ExpectedSha256);

/// <summary>检查更新的结果。</summary>
public sealed record UpdateCheckResult(
    bool HasUpdate,
    SemanticVersion CurrentVersion,
    UpdateInfo? AvailableUpdate,
    string? Message = null);

/// <summary>更新包下载进度。</summary>
public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double? Percentage);
