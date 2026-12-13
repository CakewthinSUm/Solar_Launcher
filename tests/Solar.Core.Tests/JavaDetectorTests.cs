using Solar.Core.Java;
using Solar.Core.Paths;
using Xunit;

namespace Solar.Core.Tests;

public class JavaDetectorTests
{
    [Theory]
    [InlineData("1.8.0_402", 8)]
    [InlineData("8u51", 8)]
    [InlineData("17.0.9", 17)]
    [InlineData("21", 21)]
    [InlineData("21.0.1+12-LTS", 21)]
    [InlineData("1.7.0_80", 7)]
    public void ParseMajor_HandlesLegacyAndModernVersions(string version, int expected)
    {
        Assert.Equal(expected, JavaDetector.ParseMajor(version));
    }

    [Fact]
    public void ParseMajor_ReturnsZeroForGarbage()
    {
        Assert.Equal(0, JavaDetector.ParseMajor("not-a-version"));
    }

    private static JavaDetector CreateDetector()
    {
        var app = new AppPaths(Path.Combine(Path.GetTempPath(), "solar-java-" + Guid.NewGuid().ToString("N")[..8]));
        return new(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JavaDetector>.Instance,
            new MinecraftPaths(app, new TestSettings()));
    }

    private static JavaRuntime[] Runtimes() =>
    [
        new("j8.exe", "1.8.0_402", 8),
        new("j17.exe", "17.0.9", 17),
        new("j21.exe", "21.0.1", 21),
    ];

    [Fact]
    public void Select_PrefersExactMajor()
    {
        Assert.Equal("j17.exe", CreateDetector().Select(Runtimes(), new JavaRequirement(17))!.Path);
    }

    [Fact]
    public void Select_FallsBackToLowestHigherVersion()
    {
        // 要求 18+ 时选 21 而不是跳回 17
        Assert.Equal("j21.exe", CreateDetector().Select(Runtimes(), new JavaRequirement(18))!.Path);
    }

    [Fact]
    public void Select_ReturnsNullWhenNothingSatisfies()
    {
        // 26.2 这类需要 Java 25 的版本：没有合适的 Java 时不能拿 21 硬启动
        Assert.Null(CreateDetector().Select(Runtimes(), new JavaRequirement(25)));
    }

    [Fact]
    public void Select_RespectsMaxMajor()
    {
        Assert.Equal("j8.exe", CreateDetector().Select(Runtimes(), new JavaRequirement(8, 8))!.Path);
        Assert.Null(CreateDetector().Select([Runtimes()[2]], new JavaRequirement(8, 8)));
    }

    [Fact]
    public void CompareVersion_OrdersMinorPatchAndUpdate()
    {
        Assert.True(JavaDetector.CompareVersion("1.8.0_402", "1.8.0_392") > 0);
        Assert.True(JavaDetector.CompareVersion("21.0.5+11-LTS", "21.0.4+7") > 0);
        Assert.Equal(0, JavaDetector.CompareVersion("17.0.9", "17.0.9"));
    }

    [Fact]
    public void Select_Prefers64BitAndLatestMinorWithinMajor()
    {
        JavaRuntime[] candidates =
        [
            new("j21-32.exe", "21.0.6", 21, Is64Bit: false),
            new("j21-old.exe", "21.0.1", 21, Is64Bit: true, IsJdk: false),
            new("j21-new-jre.exe", "21.0.5", 21, Is64Bit: true, IsJdk: false),
            new("j21-new-jdk.exe", "21.0.5", 21, Is64Bit: true, IsJdk: true),
        ];

        var selected = CreateDetector().Select(candidates, new JavaRequirement(21));
        Assert.NotNull(selected);
        Assert.Equal("j21-new-jdk.exe", selected.Path);
    }

    [Fact]
    public void ParseReleaseImplementor_ExtractsVendorAndIgnoresNa()
    {
        var dir = Path.Combine(Path.GetTempPath(), "solar-rel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var releasePath = Path.Combine(dir, "release");
            File.WriteAllText(releasePath, "JAVA_VERSION=\"21.0.5\"\nIMPLEMENTOR=\"Eclipse Adoptium\"\n");
            Assert.Equal("Eclipse Adoptium", JavaDetector.ParseReleaseImplementor(releasePath));

            File.WriteAllText(releasePath, "IMPLEMENTOR=\"N/A\"\n");
            Assert.Null(JavaDetector.ParseReleaseImplementor(releasePath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("OpenJDK Runtime Environment Microsoft-10377968", "Microsoft")]
    [InlineData("OpenJDK Runtime Environment Temurin-21.0.5+11", "Eclipse Temurin")]
    [InlineData("OpenJDK Runtime Environment Zulu21.38+21-CA", "Azul Zulu")]
    [InlineData("OpenJDK Runtime Environment Corretto-21.0.5.11.1", "Amazon Corretto")]
    public void ParseVendorFromStderr_DetectsCommonVendors(string stderr, string expected)
    {
        Assert.Equal(expected, JavaDetector.ParseVendorFromStderr(stderr));
    }

    [Fact]
    public void ResolveJavaExecutablePath_HandlesDirectoryAndJavaw()
    {
        var dir = Path.Combine(Path.GetTempPath(), "solar-jpath-" + Guid.NewGuid().ToString("N")[..8]);
        var bin = Path.Combine(dir, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            var javaExe = Path.Combine(bin, "java.exe");
            var javawExe = Path.Combine(bin, "javaw.exe");
            File.WriteAllBytes(javaExe, []);
            File.WriteAllBytes(javawExe, []);

            Assert.Equal(Path.GetFullPath(javaExe), JavaDetector.ResolveJavaExecutablePath(dir));
            Assert.Equal(Path.GetFullPath(javaExe), JavaDetector.ResolveJavaExecutablePath(javawExe));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
