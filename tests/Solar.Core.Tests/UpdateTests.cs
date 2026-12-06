using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Paths;
using Solar.Core.Settings;
using Solar.Core.Updates;
using Xunit;

namespace Solar.Core.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "solar-update-" + Guid.NewGuid().ToString("N")[..8]);

    [Theory]
    [InlineData("0.2.3", 0, 2, 3, null, false)]
    [InlineData("v0.2.3-beta", 0, 2, 3, "beta", true)]
    [InlineData("V1.2.10-rc.2+build99", 1, 2, 10, "rc.2", true)]
    public void SemanticVersion_ParsesValidInputs(
        string raw,
        int major,
        int minor,
        int patch,
        string? prerelease,
        bool isPrerelease)
    {
        Assert.True(SemanticVersion.TryParse(raw, out var version));
        Assert.NotNull(version);
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(prerelease, version.Prerelease);
        Assert.Equal(isPrerelease, version.IsPrerelease);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("not-a-version")]
    public void SemanticVersion_RejectsInvalidInputs(string raw)
    {
        Assert.False(SemanticVersion.TryParse(raw, out _));
    }

    [Fact]
    public void SemanticVersion_ComparesPerSemVerRules()
    {
        var ordered = new[]
        {
            "0.2.3-alpha",
            "0.2.3-alpha.1",
            "0.2.3-beta",
            "0.2.3-beta.2",
            "0.2.3-beta.10",
            "0.2.3",
            "0.3.0-alpha",
            "0.3.0",
        }.Select(SemanticVersion.Parse).ToArray();

        for (var i = 0; i < ordered.Length - 1; i++)
        {
            Assert.True(ordered[i] < ordered[i + 1], $"{ordered[i]} should be < {ordered[i + 1]}");
        }
    }

    [Fact]
    public async Task GitHubReleaseClient_RespectsChannelsAndDrafts()
    {
        const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var releasesJson = """
        [
          {
            "tag_name": "v0.4.0",
            "name": "Draft Release",
            "draft": true,
            "prerelease": false,
            "html_url": "https://github.com/CakewthinSUm/Solar_Launcher/releases/tag/v0.4.0",
            "assets": [
              { "name": "SolarLauncher-0.4.0-win-x64-singlefile.exe", "size": 100, "browser_download_url": "https://example.invalid/draft.exe" }
            ]
          },
          {
            "tag_name": "v0.3.0-beta.1",
            "name": "0.3.0 Beta 1",
            "body": "## Changes\n- Added updates",
            "draft": false,
            "prerelease": true,
            "html_url": "https://github.com/CakewthinSUm/Solar_Launcher/releases/tag/v0.3.0-beta.1",
            "assets": [
              { "name": "SolarLauncher-0.3.0-beta.1-win-x64-singlefile.exe", "size": 200, "browser_download_url": "https://example.invalid/0.3.0-beta.1.exe" },
              { "name": "SolarLauncher-0.3.0-beta.1-win-x64.zip", "size": 300, "browser_download_url": "https://example.invalid/0.3.0-beta.1.zip" },
              { "name": "SHA256SUMS.txt", "size": 90, "browser_download_url": "https://example.invalid/SHA256SUMS.txt" }
            ]
          },
          {
            "tag_name": "v0.2.5",
            "name": "0.2.5",
            "draft": false,
            "prerelease": false,
            "html_url": "https://github.com/CakewthinSUm/Solar_Launcher/releases/tag/v0.2.5",
            "assets": [
              { "name": "SolarLauncher-0.2.5-win-x64-singlefile.exe", "size": 150, "browser_download_url": "https://example.invalid/0.2.5.exe" },
              { "name": "SolarLauncher-0.2.5-win-arm64.zip", "size": 250, "browser_download_url": "https://example.invalid/0.2.5-arm64.zip" }
            ]
          }
        ]
        """;

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha}  SolarLauncher-0.3.0-beta.1-win-x64-singlefile.exe\n"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(releasesJson, Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http, new UpdateOptions(), NullLogger<GitHubReleaseClient>.Instance);

        // 当前为 beta 时，Auto 模式接收 prerelease 并解析出 SHA256
        var betaAuto = await client.FindLatestUpdateAsync(
            SemanticVersion.Parse("0.2.3-beta"),
            "win-x64",
            AppDistributionKind.SingleFile,
            UpdateChannel.Auto);
        Assert.NotNull(betaAuto);
        Assert.Equal("0.3.0-beta.1", betaAuto.Version.ToString());
        Assert.Equal("SolarLauncher-0.3.0-beta.1-win-x64-singlefile.exe", betaAuto.AssetName);
        Assert.Equal(sha, betaAuto.ExpectedSha256);

        // 当前为 beta 但切到 Stable 时，只取 0.2.5 正式版
        var stableOnly = await client.FindLatestUpdateAsync(
            SemanticVersion.Parse("0.2.3-beta"),
            "win-x64",
            AppDistributionKind.SingleFile,
            UpdateChannel.Stable);
        Assert.NotNull(stableOnly);
        Assert.Equal("0.2.5", stableOnly.Version.ToString());

        // 当前为正式版且 Auto 模式时，跳过 0.3.0-beta.1
        var stableAuto = await client.FindLatestUpdateAsync(
            SemanticVersion.Parse("0.2.3"),
            "win-x64",
            AppDistributionKind.SingleFile,
            UpdateChannel.Auto);
        Assert.NotNull(stableAuto);
        Assert.Equal("0.2.5", stableAuto.Version.ToString());

        // PortableDirectory + win-arm64 匹配对应的 zip
        var arm64Portable = await client.FindLatestUpdateAsync(
            SemanticVersion.Parse("0.2.3"),
            "win-arm64",
            AppDistributionKind.PortableDirectory,
            UpdateChannel.Prerelease);
        Assert.NotNull(arm64Portable);
        Assert.Equal("SolarLauncher-0.2.5-win-arm64.zip", arm64Portable.AssetName);
    }

    [Fact]
    public async Task UpdateService_DownloadVerifiesSha256AndReusesValidCache()
    {
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(_root);
        paths.EnsureCreated();

        var payload = Encoding.UTF8.GetBytes("fake-exe-binary-content");
        var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var downloadHits = 0;

        var handler = new StubHttpHandler(_ =>
        {
            downloadHits++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
        });

        var service = CreateUpdateService(paths, handler, AppDistributionKind.SingleFile);
        var update = new UpdateInfo(
            Version: SemanticVersion.Parse("0.3.0"),
            TagName: "v0.3.0",
            Title: "0.3.0",
            ReleaseNotes: "",
            PublishedAt: null,
            IsPrerelease: false,
            ReleasePageUrl: "https://example.invalid",
            AssetName: "SolarLauncher-0.3.0-win-x64-singlefile.exe",
            DownloadUrl: "https://example.invalid/SolarLauncher-0.3.0-win-x64-singlefile.exe",
            AssetSize: payload.Length,
            ExpectedSha256: expectedSha);

        var file1 = await service.DownloadUpdateAsync(update);
        var file2 = await service.DownloadUpdateAsync(update);

        Assert.Equal(file1, file2);
        Assert.True(File.Exists(file1));
        Assert.Equal(1, downloadHits);

        var badUpdate = update with
        {
            AssetName = "bad.exe",
            ExpectedSha256 = new string('0', 64),
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadUpdateAsync(badUpdate));
        Assert.False(File.Exists(Path.Combine(paths.Updates, "bad.exe.part")));
    }

    [Fact]
    public void UpdateService_PrepareStagingNormalizesSingleFileExeAndRejectsZipSlip()
    {
        Directory.CreateDirectory(_root);
        var paths = new AppPaths(_root);
        paths.EnsureCreated();

        var singleFileService = CreateUpdateService(paths, new StubHttpHandler(_ => new HttpResponseMessage()), AppDistributionKind.SingleFile);
        var versionedExe = Path.Combine(_root, "SolarLauncher-0.3.0-win-x64-singlefile.exe");
        File.WriteAllText(versionedExe, "exe-bytes");

        var update = new UpdateInfo(
            SemanticVersion.Parse("0.3.0"),
            "v0.3.0",
            "0.3.0",
            "",
            null,
            false,
            "https://example.invalid",
            "SolarLauncher-0.3.0-win-x64-singlefile.exe",
            "https://example.invalid/exe",
            9,
            null);

        var staging = singleFileService.PrepareStagingDirectory(update, versionedExe);
        Assert.True(File.Exists(Path.Combine(staging, "SolarLauncher_x64.exe")));

        // Zip-slip 防护
        var slipZip = Path.Combine(_root, "slip.zip");
        using (var archive = ZipFile.Open(slipZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }

        Assert.Throws<InvalidDataException>(() => singleFileService.PrepareStagingDirectory(update, slipZip));

        // 缺少 SolarLauncher.exe 的压缩包应被拒绝
        var missingExeZip = Path.Combine(_root, "missing.zip");
        using (var archive = ZipFile.Open(missingExeZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("readme.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("ok");
        }

        var portableService = CreateUpdateService(paths, new StubHttpHandler(_ => new HttpResponseMessage()), AppDistributionKind.PortableDirectory);
        Assert.Throws<InvalidDataException>(() => portableService.PrepareStagingDirectory(update, missingExeZip));
    }

    [Fact]
    public void UpdateService_BuildApplyScriptHandlesRenameAndPreservesUserData()
    {
        Assert.Equal("SolarLauncher_x64.exe", UpdateService.GetTargetExecutableName(AppDistributionKind.SingleFile, "win-x64"));
        Assert.Equal("SolarLauncher_arm64.exe", UpdateService.GetTargetExecutableName(AppDistributionKind.SingleFile, "win-arm64"));
        Assert.Equal("SolarLauncher.exe", UpdateService.GetTargetExecutableName(AppDistributionKind.PortableDirectory, "win-x64"));

        var singleScript = UpdateService.BuildApplyScript(
            stagingDir: @"C:\Data\updates\staging-0.3.0",
            installDir: @"D:\Games\Solar",
            currentProcessPath: @"D:\Games\Solar\SolarLauncher-0.2.3-beta-win-x64-singlefile.exe",
            processId: 1234,
            kind: AppDistributionKind.SingleFile,
            architectureRid: "win-x64",
            downloadedFilePath: @"C:\Data\updates\SolarLauncher-0.3.0-win-x64-singlefile.exe");

        Assert.Contains("SolarLauncher_x64.exe", singleScript, StringComparison.Ordinal);
        Assert.Contains("Remove-Item -LiteralPath $currentExe", singleScript, StringComparison.Ordinal);

        var portableScript = UpdateService.BuildApplyScript(
            stagingDir: @"C:\Data\updates\staging-0.3.0",
            installDir: @"D:\Games\Solar",
            currentProcessPath: @"D:\Games\Solar\SolarLauncher.exe",
            processId: 1234,
            kind: AppDistributionKind.PortableDirectory,
            architectureRid: "win-x64",
            downloadedFilePath: @"C:\Data\updates\SolarLauncher-0.3.0-win-x64.zip");

        Assert.Contains("SolarLauncher.exe", portableScript, StringComparison.Ordinal);
        Assert.Contains("Copy-WithRetry $_.FullName $dst", portableScript, StringComparison.Ordinal);
        Assert.DoesNotContain(".minecraft", portableScript, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Remove-Item -LiteralPath $installDir", portableScript, StringComparison.OrdinalIgnoreCase);
    }

    private UpdateService CreateUpdateService(
        AppPaths paths,
        HttpMessageHandler handler,
        AppDistributionKind kind)
    {
        var http = new HttpClient(handler);
        var releaseClient = new GitHubReleaseClient(http, new UpdateOptions(), NullLogger<GitHubReleaseClient>.Instance);
        var settings = new SettingsService(paths);
        var runtime = new AppRuntimeEnvironment(
            SemanticVersion.Parse("0.2.3-beta"),
            "win-x64",
            kind,
            Path.Combine(_root, "SolarLauncher-0.2.3-beta-win-x64-singlefile.exe"),
            _root,
            99999);

        return new UpdateService(
            releaseClient,
            http,
            paths,
            settings,
            runtime,
            NullLogger<UpdateService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
