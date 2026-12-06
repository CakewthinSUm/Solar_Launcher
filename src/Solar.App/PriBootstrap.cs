using System.Reflection;
using System.Runtime.CompilerServices;

namespace Solar.App;

/// <summary>
/// WinUI 3 非打包应用会按当前 exe 文件名在程序目录（单文件为临时解压目录
/// <see cref="AppContext.BaseDirectory"/>）查找同名 <c>.pri</c> 资源索引。
/// 若用户或应用内更新把单文件 exe 改成了任意名字，在 WinUI 初始化前自动
/// 复制一份同名 <c>.pri</c>，使启动器免疫任何重命名。
/// </summary>
internal static class PriBootstrap
{
    [ModuleInitializer]
    internal static void EnsurePriMatchesExecutableName()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(processPath))
            {
                return;
            }

            var exeName = Path.GetFileNameWithoutExtension(processPath);
            if (string.IsNullOrEmpty(exeName)
                || string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var baseDir = AppContext.BaseDirectory;
            var targetPri = Path.Combine(baseDir, exeName + ".pri");
            if (File.Exists(targetPri))
            {
                return;
            }

            var assemblyPri = Path.Combine(
                baseDir,
                (Assembly.GetExecutingAssembly().GetName().Name ?? "SolarLauncher") + ".pri");

            var sourcePri = File.Exists(assemblyPri)
                ? assemblyPri
                : FindFallbackAppPri(baseDir);

            if (sourcePri is null || !File.Exists(sourcePri))
            {
                return;
            }

            var tempPri = Path.Combine(baseDir, $"{exeName}.{Environment.ProcessId}.pri.tmp");
            File.Copy(sourcePri, tempPri, overwrite: true);
            File.Move(tempPri, targetPri, overwrite: true);
        }
        catch (IOException)
        {
            // 多实例并发启动时另一个进程可能已完成复制，忽略竞争异常
        }
        catch
        {
            // 兜底不阻塞主程序启动流程
        }
    }

    private static string? FindFallbackAppPri(string baseDir)
    {
        if (!Directory.Exists(baseDir))
        {
            return null;
        }

        return Directory.EnumerateFiles(baseDir, "*.pri", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(path =>
            {
                var fileName = Path.GetFileName(path);
                return !fileName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(fileName, "resources.pri", StringComparison.OrdinalIgnoreCase);
            });
    }
}
