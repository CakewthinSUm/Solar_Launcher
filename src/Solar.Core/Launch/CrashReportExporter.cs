using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Solar.Core.Memory;

namespace Solar.Core.Launch;

public interface ICrashReportExporter
{
    Task ExportZipAsync(CrashAnalysisResult analysis, string destinationZipPath, CancellationToken ct = default);
}

/// <summary>将崩溃诊断结论、环境信息与各类脱敏日志打包为单个 .zip 文件。</summary>
public sealed class CrashReportExporter(ISystemMemoryInfo memoryInfo) : ICrashReportExporter
{
    public async Task ExportZipAsync(
        CrashAnalysisResult analysis,
        string destinationZipPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);

        var directory = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempZipPath = destinationZipPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];

        try
        {
            await Task.Run(() =>
            {
                using (var archive = ZipFile.Open(tempZipPath, ZipArchiveMode.Create))
                {
                    ct.ThrowIfCancellationRequested();
                    WriteTextEntry(archive, "diagnosis.txt", BuildDiagnosisAndEnvText(analysis));

                    ct.ThrowIfCancellationRequested();
                    TryWriteRedactedFileEntry(archive, "launcher-game.log", analysis.LauncherLogPath);

                    ct.ThrowIfCancellationRequested();
                    TryWriteRedactedFileEntry(archive, "crash-report.txt", analysis.CrashReportPath);

                    if (!string.IsNullOrWhiteSpace(analysis.HsErrLogPath))
                    {
                        ct.ThrowIfCancellationRequested();
                        TryWriteRedactedFileEntry(
                            archive,
                            Path.GetFileName(analysis.HsErrLogPath),
                            analysis.HsErrLogPath);
                    }

                    ct.ThrowIfCancellationRequested();
                    TryWriteRedactedFileEntry(archive, "latest.log", analysis.LatestLogPath);
                }

                File.Move(tempZipPath, destinationZipPath, overwrite: true);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempZipPath);
            throw;
        }
    }

    private string BuildDiagnosisAndEnvText(CrashAnalysisResult analysis)
    {
        var sb = new StringBuilder();
        sb.AppendLine(analysis.FormatPlainTextSummary());
        sb.AppendLine();
        sb.AppendLine("=== 运行环境 ===");
        sb.AppendLine($"操作系统：{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"进程架构：{RuntimeInformation.ProcessArchitecture}");

        try
        {
            var mem = memoryInfo.GetCurrent();
            if (mem.TotalMb > 0)
            {
                sb.AppendLine($"物理内存：{mem.TotalMb} MB，崩溃导出时可用：{mem.AvailableMb} MB");
            }
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(analysis.GameDirectory))
        {
            sb.AppendLine($"游戏目录：{CrashDataRedactor.Redact(analysis.GameDirectory)}");
            var modsDir = Path.Combine(analysis.GameDirectory, "mods");
            if (Directory.Exists(modsDir))
            {
                try
                {
                    var mods = Directory.EnumerateFiles(modsDir)
                        .Select(Path.GetFileName)
                        .Where(n => !string.IsNullOrWhiteSpace(n)
                                    && (n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                                        || n.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)))
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    sb.AppendLine();
                    sb.AppendLine($"mods 目录文件（共 {mods.Count} 个）：");
                    foreach (var mod in mods)
                    {
                        sb.AppendLine($"- {mod}");
                    }
                }
                catch
                {
                }
            }
        }

        return CrashDataRedactor.Redact(sb.ToString());
    }

    private static void TryWriteRedactedFileEntry(ZipArchive archive, string entryName, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var content = reader.ReadToEnd();
            WriteTextEntry(archive, entryName, CrashDataRedactor.Redact(content));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
