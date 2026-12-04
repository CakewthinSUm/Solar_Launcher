using System.Net;
using System.Text.Json;
using CmlLib.Core.Auth.Microsoft.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Solar.Core.Accounts;
using Solar.Core.Paths;
using Xunit;

namespace Solar.Core.Tests;

public class AccountStoreTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private AppPaths NewPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "solar-acc-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dir);
        return new AppPaths(dir);
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static GameAccount NewAccount(string id, string name = "Steve") => new()
    {
        Id = id,
        Username = name,
        Uuid = MicrosoftAuthService.FormatUuid(id),
        Xuid = "2535400000000000",
    };

    [Fact]
    public async Task SaveAndGetRoundTrip()
    {
        var paths = NewPaths();
        var store = new AccountStore(paths);

        await store.SaveAsync(NewAccount("8667ba71b85a4004af54457a9734eed7"));

        var loaded = await store.GetAsync("8667ba71b85a4004af54457a9734eed7");
        Assert.NotNull(loaded);
        Assert.Equal("Steve", loaded.Username);
        Assert.Equal("2535400000000000", loaded.Xuid);
    }

    [Fact]
    public async Task SavingSameIdUpdatesInsteadOfDuplicating()
    {
        var paths = NewPaths();
        var store = new AccountStore(paths);

        await store.SaveAsync(NewAccount("abc", "Steve"));
        await store.SaveAsync(NewAccount("abc", "Alex"));

        var all = await store.GetAllAsync();
        Assert.Single(all);
        Assert.Equal("Alex", all[0].Username);
    }

    [Fact]
    public async Task FirstSavedAccountBecomesActive()
    {
        var paths = NewPaths();
        var store = new AccountStore(paths);

        await store.SaveAsync(NewAccount("abc"));
        Assert.Equal("abc", store.ActiveAccountId);
    }

    [Fact]
    public async Task DeletingActiveAccountFallsBackToRemaining()
    {
        var paths = NewPaths();
        var store = new AccountStore(paths);

        await store.SaveAsync(NewAccount("first"));
        await store.SaveAsync(NewAccount("second"));

        store.ActiveAccountId = "first";
        await store.DeleteAsync("first");

        Assert.Equal("second", store.ActiveAccountId);
        Assert.Single(await store.GetAllAsync());
    }

    [Fact]
    public async Task PersistsAcrossInstances()
    {
        var paths = NewPaths();
        var first = new AccountStore(paths);
        await first.SaveAsync(NewAccount("abc", "Steve"));

        var second = new AccountStore(paths);
        var loaded = await second.GetAsync("abc");

        Assert.NotNull(loaded);
        Assert.Equal("Steve", loaded.Username);
    }

    [Fact]
    public async Task EmptyStoreReturnsNothing()
    {
        var store = new AccountStore(NewPaths());
        Assert.Empty(await store.GetAllAsync());
        Assert.Null(await store.GetAsync("missing"));
    }

    [Fact]
    public async Task AccountFileContainsNoTokens()
    {
        var paths = NewPaths();
        var store = new AccountStore(paths);
        await store.SaveAsync(NewAccount("abc"));

        var json = await File.ReadAllTextAsync(paths.AccountsFile);

        // 令牌由 CmlLib 的账户管理器单独保管，这个文件只放展示信息
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("xsts", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SetActivePersistsAcrossInstancesAndSurvivesSave()
    {
        var paths = NewPaths();
        var first = new AccountStore(paths);
        await first.SaveAsync(NewAccount("first", "Steve"));
        await first.SaveAsync(NewAccount("second", "Alex"));

        await first.SetActiveAsync("second");
        await first.SaveAsync(NewAccount("first", "Steve2"));
        Assert.Equal("second", first.ActiveAccountId);

        var reloaded = new AccountStore(paths);
        await reloaded.LoadAsync();
        Assert.Equal("second", reloaded.ActiveAccountId);
    }
}

public class UuidFormattingTests
{
    [Theory]
    [InlineData("8667ba71b85a4004af54457a9734eed7", "8667ba71-b85a-4004-af54-457a9734eed7")]
    [InlineData("8667BA71B85A4004AF54457A9734EED7", "8667ba71-b85a-4004-af54-457a9734eed7")]
    [InlineData("8667ba71-b85a-4004-af54-457a9734eed7", "8667ba71-b85a-4004-af54-457a9734eed7")]
    public void FormatUuidNormalizesBothForms(string input, string expected)
    {
        Assert.Equal(expected, MicrosoftAuthService.FormatUuid(input));
    }

    [Fact]
    public void NormalizeIdStripsDashesAndLowercases()
    {
        Assert.Equal("8667ba71b85a4004af54457a9734eed7",
            MicrosoftAuthService.NormalizeId("8667BA71-B85A-4004-AF54-457A9734EED7"));
    }

    [Fact]
    public void MalformedUuidIsReturnedUnchanged()
    {
        Assert.Equal("not-a-uuid", MicrosoftAuthService.FormatUuid("not-a-uuid"));
    }
}

public class AccountErrorTranslationTests
{
    [Theory]
    [InlineData("2148916227", AccountErrorKind.XboxBanned)]
    [InlineData("2148916233", AccountErrorKind.XboxAccountRequired)]
    [InlineData("2148916235", AccountErrorKind.RegionBlocked)]
    [InlineData("2148916236", AccountErrorKind.NeedsAdultVerification)]
    [InlineData("2148916237", AccountErrorKind.NeedsAdultVerification)]
    [InlineData("2148916238", AccountErrorKind.ChildAccountRestricted)]
    public void XstsErrorCodesMapToKinds(string xerr, AccountErrorKind expected)
    {
        // XSTS 失败时错误码藏在异常消息里，UI 需要据此给出具体指引
        var ex = new InvalidOperationException($"Xbox auth failed. XErr: {xerr}");
        Assert.Equal(expected, MicrosoftAuthService.Translate(ex).Kind);
    }

    [Fact]
    public void OwnershipErrorIsDetected()
    {
        var ex = new InvalidOperationException("{\"error\":\"NOT_FOUND\"}");
        Assert.Equal(AccountErrorKind.NoMinecraftOwnership, MicrosoftAuthService.Translate(ex).Kind);
    }

    [Fact]
    public void MinecraftServiceForbiddenMapsToClientNotApproved()
    {
        // 真实场景：OAuth/Xbox/XSTS 全过，最后 api.minecraftservices.com 只回一个裸 403。
        // 用户需要知道这不是账户问题，而是应用没通过审核。
        var ex = new InvalidOperationException("403: Forbidden");
        var translated = MicrosoftAuthService.Translate(ex);

        Assert.Equal(AccountErrorKind.ClientNotApproved, translated.Kind);
        Assert.Contains("mce-reviewappid", translated.Message);
        Assert.Contains("Minecraft 服务拒绝", translated.Message);
    }

    [Fact]
    public void UnknownErrorFallsBack()
    {
        var ex = new InvalidOperationException("something odd");
        Assert.Equal(AccountErrorKind.Unknown, MicrosoftAuthService.Translate(ex).Kind);
    }

    [Fact]
    public void TranslatedMessageIsUserFacingChinese()
    {
        var ex = new InvalidOperationException("2148916233");
        var translated = MicrosoftAuthService.Translate(ex);

        Assert.Contains("Xbox", translated.Message);
        Assert.DoesNotContain("2148916233", translated.Message);
    }
}

public class AuthOptionsTests
{
    /// <summary>内置的客户端 ID 不能丢：丢了普通用户就登不上了。</summary>
    [Fact]
    public void DefaultClientIdIsBundled() => Assert.True(new AuthOptions().IsConfigured);

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("00000000-0000-0000-0000-000000000000", true)]
    public void IsConfiguredRequiresNonBlankClientId(string? clientId, bool expected)
    {
        var options = new AuthOptions { ClientId = clientId ?? "" };
        Assert.Equal(expected, options.IsConfigured);
    }

    [Fact]
    public void AccountSerializerOptionsSupportsJEProfileRoundTrip()
    {
        var options = MicrosoftAuthService.CreateAccountSerializerOptions();
        var profile = new JEProfile
        {
            UUID = "ba56e0247ec243f09f148e4a86ae76cc",
            Username = "CakewthinSUm_35",
        };

        var json = JsonSerializer.Serialize(profile, options);
        var roundTripped = JsonSerializer.Deserialize<JEProfile>(json, options);

        Assert.NotNull(roundTripped);
        Assert.Equal(profile.UUID, roundTripped!.UUID);
        Assert.Equal(profile.Username, roundTripped.Username);
    }
}

public class AvatarCacheServiceTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private AppPaths NewPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "solar-avatar-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dir);
        return new AppPaths(dir);
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static byte[] FakePngBytes() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../evil")]
    [InlineData("not-a-uuid")]
    public async Task InvalidUuidReturnsNullWithoutHttpCalls(string? uuid)
    {
        var calls = 0;
        var http = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var sut = new AvatarCacheService(http, NewPaths(), NullLogger<AvatarCacheService>.Instance);

        Assert.Null(sut.TryGetCachedPath(uuid));
        Assert.Null(await sut.GetAvatarPathAsync(uuid));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FreshCacheHitSkipsNetwork()
    {
        var paths = NewPaths();
        Directory.CreateDirectory(paths.Avatars);
        var uuid = "ba56e024-7ec2-43f0-9f14-8e4a86ae76cc";
        var cachedFile = Path.Combine(paths.Avatars, "ba56e0247ec243f09f148e4a86ae76cc.png");
        await File.WriteAllBytesAsync(cachedFile, FakePngBytes());

        var calls = 0;
        var http = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var sut = new AvatarCacheService(http, paths, NullLogger<AvatarCacheService>.Instance);

        Assert.Equal(cachedFile, sut.TryGetCachedPath(uuid));
        Assert.Equal(cachedFile, await sut.GetAvatarPathAsync(uuid));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FallsBackWhenPrimaryFailsAndRejectsNonPng()
    {
        var paths = NewPaths();
        var requested = new List<string>();
        var http = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requested.Add(url);
            if (url.Contains("mc-heads.net"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("<html>error</html>"u8.ToArray()),
                };
            }

            if (url.Contains("minotar.net"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(FakePngBytes()),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));

        var sut = new AvatarCacheService(http, paths, NullLogger<AvatarCacheService>.Instance);
        var result = await sut.GetAvatarPathAsync("BA56E024-7EC2-43F0-9F14-8E4A86AE76CC");

        Assert.NotNull(result);
        Assert.True(File.Exists(result));
        Assert.Equal(2, requested.Count);
        Assert.Contains("mc-heads.net", requested[0]);
        Assert.Contains("minotar.net", requested[1]);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
