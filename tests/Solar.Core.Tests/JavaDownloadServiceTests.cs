using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Java;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Xunit;

namespace Solar.Core.Tests;

public sealed class JavaDownloadServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-jdl-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public async Task GetAvailableRuntimesAsync_ParsesManifestAndSkipsLauncherExe()
    {
        var allJson = """
        {
          "windows-x64": {
            "jre-legacy": [
              {
                "manifest": { "sha1": "abc", "url": "https://piston-meta.mojang.com/v1/packages/legacy.json" },
                "version": { "name": "8u51" }
              }
            ],
            "java-runtime-delta": [
              {
                "manifest": { "sha1": "def", "url": "https://piston-meta.mojang.com/v1/packages/delta.json" },
                "version": { "name": "21.0.3" }
              }
            ],
            "minecraft-java-exe": [
              {
                "manifest": { "sha1": "ghi", "url": "https://piston-meta.mojang.com/v1/packages/exe.json" },
                "version": { "name": "1.1.0.0" }
              }
            ]
          },
          "windows-arm64": {
            "java-runtime-delta": [
              {
                "manifest": { "sha1": "def", "url": "https://piston-meta.mojang.com/v1/packages/delta.json" },
                "version": { "name": "21.0.3" }
              }
            ]
          }
        }
        """;

        var handler = new StubHandler(req =>
        {
            Assert.Equal(JavaDownloadService.AllRuntimesManifestUrl, req.RequestUri!.AbsoluteUri);
            return TextResponse(allJson);
        });

        var service = CreateService(handler, new StubSettings());
        var list = await service.GetAvailableRuntimesAsync();

        Assert.Equal(2, list.Count);
        Assert.DoesNotContain(list, r => r.Component == "minecraft-java-exe");
        Assert.Equal("java-runtime-delta", list[0].Component);
        Assert.Equal(21, list[0].MajorVersion);
        Assert.Equal("jre-legacy", list[1].Component);
        Assert.Equal(8, list[1].MajorVersion);
    }

    [Fact]
    public async Task DownloadAsync_RewritesMirrorFallsBackToOfficialAndSkipsValidExistingFiles()
    {
        var javaExeBytes = "fake-java-exe"u8.ToArray();
        var releaseBytes = "JAVA_VERSION=\"21.0.3\"\nIMPLEMENTOR=\"Microsoft\"\n"u8.ToArray();
        var javaExeSha1 = Convert.ToHexString(SHA1.HashData(javaExeBytes)).ToLowerInvariant();
        var releaseSha1 = Convert.ToHexString(SHA1.HashData(releaseBytes)).ToLowerInvariant();

        var allJson = """
        {
          "windows-x64": {
            "java-runtime-delta": [
              {
                "manifest": { "sha1": "m1", "url": "https://piston-meta.mojang.com/v1/packages/delta/manifest.json" },
                "version": { "name": "21.0.3" }
              }
            ]
          },
          "windows-arm64": {
            "java-runtime-delta": [
              {
                "manifest": { "sha1": "m1", "url": "https://piston-meta.mojang.com/v1/packages/delta/manifest.json" },
                "version": { "name": "21.0.3" }
              }
            ]
          }
        }
        """;

        var manifestJson = $$"""
        {
          "files": {
            "bin": { "type": "directory" },
            "bin/java.exe": {
              "type": "file",
              "downloads": {
                "raw": {
                  "sha1": "{{javaExeSha1}}",
                  "size": {{javaExeBytes.Length}},
                  "url": "https://piston-data.mojang.com/v1/objects/java.exe"
                }
              }
            },
            "release": {
              "type": "file",
              "downloads": {
                "raw": {
                  "sha1": "{{releaseSha1}}",
                  "size": {{releaseBytes.Length}},
                  "url": "https://piston-data.mojang.com/v1/objects/release"
                }
              }
            }
          }
        }
        """;

        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);

            // 模拟镜像对 objects/release 返回 404，需要回退到 Mojang 官方源
            if (url.StartsWith("https://mirror.example.com/v1/objects/release", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.EndsWith("/all.json", StringComparison.OrdinalIgnoreCase))
            {
                return TextResponse(allJson);
            }

            if (url.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                return TextResponse(manifestJson);
            }

            if (url.EndsWith("/java.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(javaExeBytes) };
            }

            if (url.EndsWith("/release", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(releaseBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new StubSettings
        {
            Current = new LauncherSettings
            {
                DownloadMirrorUrl = "https://mirror.example.com",
                DownloadThreads = 2,
            },
        };
        var detector = new StubJavaDetector();
        var service = CreateService(handler, settings, detector);

        // 预先写入已经完整有效的 bin/java.exe，验证断点续传会直接跳过下载
        var app = new AppPaths(_root);
        var existingExe = Path.Combine(app.Java, "java-runtime-delta", "bin", "java.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(existingExe)!);
        await File.WriteAllBytesAsync(existingExe, javaExeBytes);

        var runtime = await service.DownloadForRequirementAsync(new JavaRequirement(21));

        Assert.True(detector.Invalidated);
        Assert.Equal(Path.GetFullPath(existingExe), Path.GetFullPath(runtime.Path));
        Assert.True(File.Exists(Path.Combine(app.Java, "java-runtime-delta", "release")));
        Assert.Contains("https://mirror.example.com/v1/objects/release", requestedUrls);
        Assert.Contains("https://piston-data.mojang.com/v1/objects/release", requestedUrls);
        Assert.DoesNotContain(requestedUrls, u => u.EndsWith("/java.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteManagedRuntimeAsync_DeletesComponentAndRejectsOutsidePaths()
    {
        var app = new AppPaths(_root);
        var managedDir = Path.Combine(app.Java, "java-runtime-delta", "bin");
        Directory.CreateDirectory(managedDir);
        var managedExe = Path.Combine(managedDir, "java.exe");
        await File.WriteAllBytesAsync(managedExe, [1, 2, 3]);

        var outsideExe = Path.Combine(_root, "external-java", "bin", "java.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(outsideExe)!);
        await File.WriteAllBytesAsync(outsideExe, [4, 5, 6]);

        var detector = new StubJavaDetector();
        var service = CreateService(new StubHandler(_ => TextResponse("{}")), new StubSettings(), detector);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteManagedRuntimeAsync(new JavaRuntime(outsideExe, "21.0.1", 21)));
        Assert.True(File.Exists(outsideExe));

        await service.DeleteManagedRuntimeAsync(
            new JavaRuntime(managedExe, "21.0.3", 21, Source: JavaSource.Managed));

        Assert.False(Directory.Exists(Path.Combine(app.Java, "java-runtime-delta")));
        Assert.True(detector.Invalidated);
    }

    private JavaDownloadService CreateService(
        HttpMessageHandler handler,
        ISettingsService settings,
        IJavaDetector? detector = null)
    {
        var app = new AppPaths(_root);
        app.EnsureCreated();
        return new JavaDownloadService(
            new HttpClient(handler),
            app,
            settings,
            detector ?? new StubJavaDetector(),
            NullLogger<JavaDownloadService>.Instance);
    }

    private static HttpResponseMessage TextResponse(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json"),
        };

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubSettings : ISettingsService
    {
        public LauncherSettings Current { get; set; } = new();
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubJavaDetector : IJavaDetector
    {
        public bool Invalidated { get; private set; }

        public Task<IReadOnlyList<JavaRuntime>> DetectAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JavaRuntime>>([]);

        public Task<IReadOnlyList<JavaRuntime>> DetectAsync(bool forceRefresh, CancellationToken ct = default) =>
            DetectAsync(ct);

        public Task<JavaRuntime?> ProbeAsync(string javaPath, CancellationToken ct = default) =>
            Task.FromResult<JavaRuntime?>(new JavaRuntime(javaPath, "21.0.3", 21, Source: JavaSource.Managed));

        public void InvalidateCache() => Invalidated = true;

        public JavaRuntime? Select(IReadOnlyList<JavaRuntime> runtimes, JavaRequirement requirement) =>
            runtimes.FirstOrDefault(requirement.IsSatisfiedBy);
    }
}
