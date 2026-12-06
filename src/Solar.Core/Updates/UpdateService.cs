using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Solar.Core.Paths;
using Solar.Core.Settings;

namespace Solar.Core.Updates;

public interface IUpdateService
{
    AppRuntimeEnvironment Runtime { get; }

    Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateChannel? channelOverride = null,
        bool force = true,
        CancellationToken ct = default);

    Task<string> DownloadUpdateAsync(
        UpdateInfo update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);

    void ApplyUpdateAndRestart(UpdateInfo update, string downloadedFilePath);
}

/// <summary>
/// 应用内更新核心服务：检查 GitHub Releases、流式下载与 SHA-256 校验、
/// 解压暂存并通过外部 PowerShell 更新脚本在退出后原地替换并重启为
/// <c>SolarLauncher_&lt;arch&gt;.exe</c>（便携目录版仍为 <c>SolarLauncher.exe</c>）。
/// </summary>
public sealed class UpdateService : IUpdateService
{
    private const string DefaultExecutableName = "SolarLauncher.exe";
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    private readonly GitHubReleaseClient _releaseClient;
    private readonly HttpClient _downloadHttp;
    private readonly AppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly ILogger<UpdateService> _logger;

    public UpdateService(
        GitHubReleaseClient releaseClient,
        HttpClient downloadHttp,
        AppPaths paths,
        ISettingsService settings,
        AppRuntimeEnvironment runtime,
        ILogger<UpdateService> logger)
    {
        _releaseClient = releaseClient;
        _downloadHttp = downloadHttp;
        _paths = paths;
        _settings = settings;
        Runtime = runtime;
        _logger = logger;
    }

    public AppRuntimeEnvironment Runtime { get; }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateChannel? channelOverride = null,
        bool force = true,
        CancellationToken ct = default)
    {
        var channel = channelOverride ?? _settings.Current.UpdateChannel;
        var latest = await _releaseClient.FindLatestUpdateAsync(
            Runtime.CurrentVersion,
            Runtime.ArchitectureRid,
            Runtime.DistributionKind,
            channel,
            force,
            ct);

        if (latest is null)
        {
            return new UpdateCheckResult(
                HasUpdate: false,
                CurrentVersion: Runtime.CurrentVersion,
                AvailableUpdate: null,
                Message: $"当前已是最新版本 v{Runtime.CurrentVersion}");
        }

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: Runtime.CurrentVersion,
            AvailableUpdate: latest,
            Message: $"发现新版本 v{latest.Version}");
    }

    public async Task<string> DownloadUpdateAsync(
        UpdateInfo update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        Directory.CreateDirectory(_paths.Updates);
        var safeAssetName = Path.GetFileName(update.AssetName);
        var destinationPath = Path.Combine(_paths.Updates, safeAssetName);

        // 若本地已有完整且校验通过的缓存包，直接复用
        if (File.Exists(destinationPath))
        {
            var cachedValid = await VerifyCachedFileAsync(destinationPath, update, ct);
            if (cachedValid)
            {
                var length = new FileInfo(destinationPath).Length;
                progress?.Report(new UpdateDownloadProgress(length, length, 100));
                return destinationPath;
            }

            File.Delete(destinationPath);
        }

        var partPath = destinationPath + ".part";
        if (File.Exists(partPath))
        {
            File.Delete(partPath);
        }

        using (var response = await _downloadHttp.GetAsync(
                   update.DownloadUrl,
                   HttpCompletionOption.ResponseHeadersRead,
                   ct))
        {
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength
                ?? (update.AssetSize > 0 ? update.AssetSize : null);

            await using var sourceStream = await response.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

            var buffer = new byte[81920];
            long received = 0;
            int read;

            progress?.Report(new UpdateDownloadProgress(0, totalBytes, totalBytes > 0 ? 0 : null));

            while ((read = await sourceStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;

                double? percentage = totalBytes is > 0
                    ? Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100)
                    : null;
                progress?.Report(new UpdateDownloadProgress(received, totalBytes, percentage));
            }

            await fileStream.FlushAsync(ct);
        }

        if (!string.IsNullOrWhiteSpace(update.ExpectedSha256))
        {
            var actual = await ComputeSha256HexAsync(partPath, ct);
            if (!string.Equals(actual, update.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(partPath);
                }
                catch
                {
                    // 清理失败不掩盖校验异常
                }

                throw new InvalidDataException(
                    $"更新包 {safeAssetName} 的 SHA-256 校验失败：期望 {update.ExpectedSha256}，实际 {actual}。");
            }
        }

        File.Move(partPath, destinationPath, overwrite: true);
        return destinationPath;
    }

    public void ApplyUpdateAndRestart(UpdateInfo update, string downloadedFilePath)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!File.Exists(downloadedFilePath))
        {
            throw new FileNotFoundException("找不到已下载的更新文件。", downloadedFilePath);
        }

        var stagingDir = PrepareStagingDirectory(update, downloadedFilePath);
        var scriptPath = Path.Combine(_paths.Updates, "apply-update.ps1");
        var scriptContent = BuildApplyScript(
            stagingDir,
            Runtime.InstallDirectory,
            Runtime.ProcessPath,
            Runtime.ProcessId,
            Runtime.DistributionKind,
            Runtime.ArchitectureRid,
            downloadedFilePath);

        // Windows PowerShell 5.1 需要 UTF-8 BOM 才能正确读取含中文的路径
        File.WriteAllText(scriptPath, scriptContent, Utf8WithBom);

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            WorkingDirectory = _paths.Updates,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("无法启动 PowerShell 更新进程。");
        }

        _logger.LogInformation(
            "已启动外部更新进程 (PID={Pid})，准备将 {Kind} 更新到 v{Version}",
            process.Id,
            Runtime.DistributionKind,
            update.Version);
    }

    internal static string GetTargetExecutableName(AppDistributionKind kind, string architectureRid)
    {
        if (kind == AppDistributionKind.PortableDirectory)
        {
            return DefaultExecutableName;
        }

        var arch = string.IsNullOrWhiteSpace(architectureRid)
            ? "x64"
            : architectureRid.Trim().ToLowerInvariant();
        if (arch.StartsWith("win-", StringComparison.Ordinal))
        {
            arch = arch["win-".Length..];
        }

        if (string.IsNullOrWhiteSpace(arch))
        {
            arch = "x64";
        }

        return $"SolarLauncher_{arch}.exe";
    }

    internal string PrepareStagingDirectory(UpdateInfo update, string downloadedFilePath)
    {
        var targetExeName = GetTargetExecutableName(Runtime.DistributionKind, Runtime.ArchitectureRid);
        var stagingDir = Path.Combine(_paths.Updates, $"staging-{update.Version}");
        if (Directory.Exists(stagingDir))
        {
            Directory.Delete(stagingDir, recursive: true);
        }

        Directory.CreateDirectory(stagingDir);

        if (downloadedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZipSafely(downloadedFilePath, stagingDir);

            // 若是单文件压缩包且内部 exe 仍带版本号，统一归一化为 SolarLauncher_<arch>.exe
            var expectedExe = Path.Combine(stagingDir, targetExeName);
            if (!File.Exists(expectedExe) && Runtime.DistributionKind == AppDistributionKind.SingleFile)
            {
                var topLevelExes = Directory.GetFiles(stagingDir, "*.exe", SearchOption.TopDirectoryOnly);
                if (topLevelExes.Length == 1)
                {
                    File.Move(topLevelExes[0], expectedExe);
                }
            }
        }
        else if (downloadedFilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // Release 资产名带版本号（如 SolarLauncher-0.3.0-win-x64-singlefile.exe），
            // 暂存时直接规范化为 SolarLauncher_<arch>.exe，替换后无需再改名。
            File.Copy(downloadedFilePath, Path.Combine(stagingDir, targetExeName), overwrite: true);
        }
        else
        {
            throw new NotSupportedException($"不支持的更新包格式: {Path.GetExtension(downloadedFilePath)}");
        }

        if (!File.Exists(Path.Combine(stagingDir, targetExeName)))
        {
            throw new InvalidDataException($"更新包中缺少 {targetExeName}。");
        }

        return stagingDir;
    }

    internal static string BuildApplyScript(
        string stagingDir,
        string installDir,
        string currentProcessPath,
        int processId,
        AppDistributionKind kind,
        string architectureRid,
        string downloadedFilePath)
    {
        var targetExeName = GetTargetExecutableName(kind, architectureRid);
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$targetPid = {processId}");
        sb.AppendLine($"$stagingDir = '{EscapePsSingleQuoted(stagingDir)}'");
        sb.AppendLine($"$installDir = '{EscapePsSingleQuoted(installDir)}'");
        sb.AppendLine($"$currentExe = '{EscapePsSingleQuoted(currentProcessPath)}'");
        sb.AppendLine($"$downloadedFile = '{EscapePsSingleQuoted(downloadedFilePath)}'");
        sb.AppendLine($"$targetExe = Join-Path $installDir '{EscapePsSingleQuoted(targetExeName)}'");
        sb.AppendLine();
        sb.AppendLine("for ($i = 0; $i -lt 60; $i++) {");
        sb.AppendLine("    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 500");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("function Copy-WithRetry([string]$src, [string]$dst) {");
        sb.AppendLine("    $dstDir = Split-Path -Parent $dst");
        sb.AppendLine("    if (-not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }");
        sb.AppendLine("    for ($attempt = 1; $attempt -le 10; $attempt++) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            Copy-Item -LiteralPath $src -Destination $dst -Force");
        sb.AppendLine("            return");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            if ($attempt -eq 10) { throw }");
        sb.AppendLine("            Start-Sleep -Milliseconds 500");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        if (kind == AppDistributionKind.SingleFile)
        {
            sb.AppendLine($"$stagedExe = Join-Path $stagingDir '{EscapePsSingleQuoted(targetExeName)}'");
            sb.AppendLine($"$backupExe = Join-Path $installDir '{EscapePsSingleQuoted(targetExeName)}.bak'");
            sb.AppendLine("$hadBackup = $false");
            sb.AppendLine("if (Test-Path -LiteralPath $targetExe) {");
            sb.AppendLine("    Copy-WithRetry $targetExe $backupExe");
            sb.AppendLine("    $hadBackup = $true");
            sb.AppendLine("}");
            sb.AppendLine("try {");
            sb.AppendLine("    Copy-WithRetry $stagedExe $targetExe");
            sb.AppendLine("    if ($hadBackup -and (Test-Path -LiteralPath $backupExe)) { Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("    if (-not [string]::Equals([System.IO.Path]::GetFullPath($currentExe), [System.IO.Path]::GetFullPath($targetExe), [System.StringComparison]::OrdinalIgnoreCase)) {");
            sb.AppendLine("        if (Test-Path -LiteralPath $currentExe) { Remove-Item -LiteralPath $currentExe -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("    }");
            sb.AppendLine("} catch {");
            sb.AppendLine("    if ($hadBackup -and (Test-Path -LiteralPath $backupExe)) {");
            sb.AppendLine("        Copy-Item -LiteralPath $backupExe -Destination $targetExe -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("        Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("    }");
            sb.AppendLine("    throw");
            sb.AppendLine("}");
        }
        else
        {
            // 便携目录只逐文件覆盖，绝不清理或触碰程序目录下的 .minecraft / SolarData
            sb.AppendLine("$stagingPrefix = ([System.IO.Path]::GetFullPath($stagingDir)).TrimEnd('\\', '/') + '\\'");
            sb.AppendLine("Get-ChildItem -LiteralPath $stagingDir -Recurse -File | ForEach-Object {");
            sb.AppendLine("    $rel = $_.FullName.Substring($stagingPrefix.Length)");
            sb.AppendLine("    $dst = Join-Path $installDir $rel");
            sb.AppendLine("    Copy-WithRetry $_.FullName $dst");
            sb.AppendLine("}");
        }

        sb.AppendLine();
        sb.AppendLine("Start-Process -FilePath $targetExe -WorkingDirectory $installDir");
        sb.AppendLine("Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("Remove-Item -LiteralPath $downloadedFile -Force -ErrorAction SilentlyContinue");
        return sb.ToString();
    }

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDestDir = Path.GetFullPath(destinationDir);
        if (!fullDestDir.EndsWith(Path.DirectorySeparatorChar))
        {
            fullDestDir += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            // 跳过目录项
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(fullDestDir, entry.FullName));
            if (!targetPath.StartsWith(fullDestDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"更新包内存在非法路径: {entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static async Task<bool> VerifyCachedFileAsync(string path, UpdateInfo update, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(update.ExpectedSha256))
        {
            var actual = await ComputeSha256HexAsync(path, ct);
            return string.Equals(actual, update.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
        }

        if (update.AssetSize > 0)
        {
            return new FileInfo(path).Length == update.AssetSize;
        }

        return false;
    }

    internal static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
