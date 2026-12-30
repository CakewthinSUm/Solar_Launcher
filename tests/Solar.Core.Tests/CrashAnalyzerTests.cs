using System.IO.Compression;
using Solar.Core.Launch;
using Solar.Core.Memory;
using Solar.Core.Versions;
using Xunit;

namespace Solar.Core.Tests;

public sealed class CrashAnalyzerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-crash-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly CrashAnalyzer _analyzer = new();

    public CrashAnalyzerTests()
    {
        Directory.CreateDirectory(_root);
    }

    private string CreateGameDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static GameVersion CreateVersion() => new()
    {
        Id = "1.21.4-fabric",
        Name = "测试整合包",
        MinecraftVersion = "1.21.4",
        Loader = ModLoader.Fabric,
        LoaderVersion = "0.16.0",
    };

    [Fact]
    public void DetectsJavaHeapOutOfMemory()
    {
        var gameDir = CreateGameDir("oom-heap");
        var logPath = Path.Combine(_root, "oom-heap.log");
        File.WriteAllLines(logPath, [
            "[12:00:00] [Render thread/ERROR]: Reported exception thrown!",
            "java.lang.OutOfMemoryError: Java heap space",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-10),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: false));

        Assert.Equal(CrashCauseKind.OutOfMemory, result.Kind);
        Assert.Contains("内存不足", result.Title);
    }

    [Fact]
    public void DetectsSystemInsufficientMemory()
    {
        var gameDir = CreateGameDir("oom-sys");
        var logPath = Path.Combine(_root, "oom-sys.log");
        File.WriteAllLines(logPath, [
            "# There is insufficient memory for the Java Runtime Environment to continue.",
            "# Native memory allocation (malloc) failed to allocate 1048576 bytes",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-5),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.OutOfMemory, result.Kind);
        Assert.Contains("系统可用内存不足", result.Title);
    }

    [Fact]
    public void DetectsJavaVersionMismatchAndExtractsRequiredVersion()
    {
        var gameDir = CreateGameDir("java-ver");
        var logPath = Path.Combine(_root, "java-ver.log");
        File.WriteAllLines(logPath, [
            "java.lang.UnsupportedClassVersionError: net/minecraft/client/main/Main has been compiled by a more recent version of the Java Runtime (class file version 65.0), this version of the Java Runtime only recognizes class file versions up to 61.0",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-3),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.JavaVersionMismatch, result.Kind);
        Assert.Contains("Java 21", result.Summary);
    }

    [Fact]
    public void DetectsInvalidJvmArguments()
    {
        var gameDir = CreateGameDir("jvm-arg");
        var logPath = Path.Combine(_root, "jvm-arg.log");
        File.WriteAllLines(logPath, [
            "Unrecognized VM option 'UseConcMarkSweepGC'",
            "Error: Could not create the Java Virtual Machine.",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-1),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.JvmArgumentsInvalid, result.Kind);
    }

    [Fact]
    public void DetectsFabricModConflictAndExtractsSuspectedMods()
    {
        var gameDir = CreateGameDir("fabric-mod");
        var logPath = Path.Combine(_root, "fabric-mod.log");
        File.WriteAllLines(logPath, [
            "[12:00:01] [main/ERROR]: Incompatible mod set!",
            "net.fabricmc.loader.impl.FormattedException: Mod resolution encountered an incompatible mod set!",
            "Suspected Mods:",
            "    Sodium (sodium)",
            "    Iris (iris)",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-4),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.ModDependencyOrConflict, result.Kind);
        Assert.Contains(result.SuspectedMods, m => m.Contains("sodium", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.SuspectedMods, m => m.Contains("iris", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectsFabricLoaderTooLowAndCleansLog4jXml()
    {
        var gameDir = CreateGameDir("fabric-loader-low");
        var logPath = Path.Combine(_root, "fabric-loader-low.log");
        File.WriteAllText(logPath, """
          <log4j:Event logger="FabricLoader/Resolution" timestamp="1" level="INFO" thread="main">
            <log4j:Message><![CDATA[Fix: add [], remove [], replace [[fabricloader 0.19.3] -> add:fabricloader 0.20.1 ([[0.20.1,∞)])]]]></log4j:Message>
          </log4j:Event>
          <log4j:Event logger="FabricLoader" timestamp="2" level="ERROR" thread="main">
            <log4j:Message><![CDATA[Incompatible mods found!]]></log4j:Message>
            <log4j:Throwable><![CDATA[net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!
        A potential solution has been determined, this may resolve your problem:
        	 - Replace mod 'Fabric Loader' (fabricloader) 0.19.3 with version 0.20.1 or later.
        More details:
        	 - Mod 'Sodium Extra' (sodium-extra) 0.9.6+mc1.21.11 requires version 0.20.1 or later of mod 'Fabric Loader' (fabricloader), but only the wrong version is present: 0.19.3!]]></log4j:Throwable>
          </log4j:Event>
        """);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-4),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.ModDependencyOrConflict, result.Kind);
        Assert.Equal("Fabric Loader 版本过低", result.Title);
        Assert.Contains("0.19.3", result.Summary);
        Assert.Contains("0.20.1", result.Summary);
        Assert.Contains("Sodium Extra", result.Summary);
        Assert.DoesNotContain("<log4j:Event", result.KeyLogExcerpt);
    }

    [Fact]
    public void DetectsMissingRequiredDependencyConcisely()
    {
        var gameDir = CreateGameDir("missing-dep");
        var logPath = Path.Combine(_root, "missing-dep.log");
        File.WriteAllLines(logPath, [
            "net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!",
            " - Mod 'Sodium' (sodium) 0.6.13 requires version 0.115.0 or later of 'Fabric API' (fabric-api), which is missing!",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-4),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.ModDependencyOrConflict, result.Kind);
        Assert.Equal("缺少前置模组", result.Title);
        Assert.Contains("Fabric API", result.Summary);
    }

    [Fact]
    public void DetectsDuplicateModsConcisely()
    {
        var gameDir = CreateGameDir("dup-mods");
        var logPath = Path.Combine(_root, "dup-mods.log");
        File.WriteAllLines(logPath, [
            "net.minecraftforge.fml.loading.moddiscovery.InvalidModFileException: Duplicate mod id: sodium",
            "DuplicateModsFoundException",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-4),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.ModDependencyOrConflict, result.Kind);
        Assert.Equal("存在重复模组", result.Title);
        Assert.Contains("sodium", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DetectsMinecraftVersionMismatchConcisely()
    {
        var gameDir = CreateGameDir("mc-mismatch");
        var logPath = Path.Combine(_root, "mc-mismatch.log");
        File.WriteAllLines(logPath, [
            "net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!",
            " - Mod 'Litematica Printer' (litematica-printer) 1.3-beta.4 requires any version between 1.21.9 (inclusive) and 1.21.10 (inclusive) of 'Minecraft' (minecraft), but only the wrong version is present: 1.21.11!",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-4),
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.ModDependencyOrConflict, result.Kind);
        Assert.Equal("模组与游戏版本不兼容", result.Title);
        Assert.Contains("Litematica Printer", result.Summary);
        Assert.Contains("1.21.11", result.Summary);
    }

    [Fact]
    public void DetectsMixinFailureAndExtractsModFromMixinConfig()
    {
        var gameDir = CreateGameDir("mixin");
        var logPath = Path.Combine(_root, "mixin.log");
        File.WriteAllLines(logPath, [
            "org.spongepowered.asm.mixin.transformer.throwables.MixinTransformerError: An unexpected critical error was encountered",
            "Caused by: org.spongepowered.asm.mixin.throwables.MixinApplyError: Mixin [lithium.mixins.json:ai.GoalMixin] from phase [DEFAULT] in config [lithium.mixins.json] FAILED during APPLY",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-8),
            DateTimeOffset.Now,
            ExitCode: -1,
            OccurredDuringStartup: false));

        Assert.Equal(CrashCauseKind.ModMixinFailure, result.Kind);
        Assert.Contains("lithium", result.SuspectedMods, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void DetectsGraphicsDriverError()
    {
        var gameDir = CreateGameDir("gl");
        var logPath = Path.Combine(_root, "gl.log");
        File.WriteAllLines(logPath, [
            "[12:00:02] [Render thread/ERROR]: GLFW error 65542: WGL: The driver does not appear to support OpenGL",
        ]);

        var result = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-5),
            DateTimeOffset.Now,
            ExitCode: -1,
            OccurredDuringStartup: true));

        Assert.Equal(CrashCauseKind.GraphicsDriverOrOpenGl, result.Kind);
    }

    [Fact]
    public void FiltersOutStaleHsErrAndMatchesFreshHsErr()
    {
        var gameDir = CreateGameDir("hs-err");
        var logPath = Path.Combine(_root, "hs-err.log");
        File.WriteAllText(logPath, "[12:00:00] [main/INFO]: Starting");

        var staleHsErr = Path.Combine(gameDir, "hs_err_pid100.log");
        File.WriteAllText(staleHsErr, "# A fatal error has been detected");
        File.SetLastWriteTimeUtc(staleHsErr, DateTime.UtcNow.AddHours(-2));

        var startedAt = DateTimeOffset.Now.AddSeconds(-5);
        var noFresh = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            startedAt,
            DateTimeOffset.Now,
            ExitCode: 1,
            OccurredDuringStartup: false));

        Assert.Null(noFresh.HsErrLogPath);
        Assert.Equal(CrashCauseKind.Unknown, noFresh.Kind);

        var freshHsErr = Path.Combine(gameDir, "hs_err_pid200.log");
        File.WriteAllLines(freshHsErr, [
            "# A fatal error has been detected by the Java Runtime Environment:",
            "#  EXCEPTION_ACCESS_VIOLATION (0xc0000005) at pc=0x00007ff",
            "# Problematic frame:",
            "# C  [nvoglv64.dll+0x12345]",
        ]);

        var withFresh = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            startedAt,
            DateTimeOffset.Now,
            ExitCode: -1073741819,
            OccurredDuringStartup: false));

        Assert.Equal(freshHsErr, withFresh.HsErrLogPath);
        Assert.Equal(CrashCauseKind.GraphicsDriverOrOpenGl, withFresh.Kind);
    }

    [Fact]
    public async Task ExporterWritesZipAndRedactsTokensAndUserProfile()
    {
        var gameDir = CreateGameDir("export");
        var modsDir = Path.Combine(gameDir, "mods");
        var crashDir = Path.Combine(gameDir, "crash-reports");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(crashDir);
        File.WriteAllText(Path.Combine(modsDir, "sodium-fabric.jar"), "");

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var secretToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.secretpayload";

        var logPath = Path.Combine(_root, "export-game.log");
        File.WriteAllLines(logPath, [
            $"Launch args: --accessToken {secretToken} --gameDir {userProfile}\\mc",
            "java.lang.OutOfMemoryError: Java heap space",
        ]);

        var crashReportPath = Path.Combine(crashDir, "crash-2026-12-07_20.00.00-client.txt");
        File.WriteAllLines(crashReportPath, [
            "---- Minecraft Crash Report ----",
            $"Path: {userProfile}\\.minecraft\\mods\\sodium-fabric.jar",
            "Description: OutOfMemoryError",
        ]);

        var analysis = _analyzer.Analyze(new CrashAnalysisContext(
            CreateVersion(),
            gameDir,
            logPath,
            DateTimeOffset.Now.AddSeconds(-10),
            DateTimeOffset.Now,
            ExitCode: -1,
            OccurredDuringStartup: false,
            JavaPath: Path.Combine(userProfile, "java", "bin", "java.exe"),
            MaxMemoryMb: 4096));

        var exporter = new CrashReportExporter(new FakeMemoryInfo());
        var zipPath = Path.Combine(_root, "bundle.zip");
        await exporter.ExportZipAsync(analysis, zipPath);

        Assert.True(File.Exists(zipPath));

        using var archive = ZipFile.OpenRead(zipPath);
        var entryNames = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("diagnosis.txt", entryNames);
        Assert.Contains("launcher-game.log", entryNames);
        Assert.Contains("crash-report.txt", entryNames);

        using var logReader = new StreamReader(archive.GetEntry("launcher-game.log")!.Open());
        var exportedLog = await logReader.ReadToEndAsync();
        Assert.DoesNotContain(secretToken, exportedLog);
        Assert.Contains("--accessToken [REDACTED]", exportedLog);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.DoesNotContain(userProfile, exportedLog, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("%USERPROFILE%", exportedLog);
        }

        using var diagReader = new StreamReader(archive.GetEntry("diagnosis.txt")!.Open());
        var diagnosis = await diagReader.ReadToEndAsync();
        Assert.Contains("sodium-fabric.jar", diagnosis);
        Assert.Contains("4096 MB", diagnosis);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeMemoryInfo : ISystemMemoryInfo
    {
        public SystemMemoryInfo GetCurrent() => new(16384, 8192);
    }
}
