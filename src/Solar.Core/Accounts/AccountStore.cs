using System.Text.Json;
using Solar.Core.Json;
using Solar.Core.Paths;

namespace Solar.Core.Accounts;

public interface IAccountStore
{
    Task<IReadOnlyList<GameAccount>> GetAllAsync(CancellationToken ct = default);
    Task<GameAccount?> GetAsync(string id, CancellationToken ct = default);
    Task SaveAsync(GameAccount account, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>当前选中的账户 Id；为空表示还没有选择。</summary>
    string? ActiveAccountId { get; set; }

    /// <summary>切换当前选中的账户并持久化到磁盘。</summary>
    Task SetActiveAsync(string? id, CancellationToken ct = default);

    Task LoadAsync(CancellationToken ct = default);
}

/// <summary>
/// 账户列表持久化到 <c>%APPDATA%\SolarLauncher\accounts.json</c>。
/// <para>
/// 这里只存展示信息（用户名、UUID、XUID），不含任何令牌：
/// <list type="bullet">
/// <item>Xbox / XSTS / Minecraft 会话由 <see cref="ProtectedJsonStorage"/> 经 Windows DPAPI 加密存在 <c>msa-accounts.json</c>；</item>
/// <item>Microsoft OAuth Refresh Token 由 MSAL.NET 经 Windows DPAPI 加密存在 <c>msal-cache.bin</c>。</item>
/// </list>
/// </para>
/// </summary>
public sealed class AccountStore(AppPaths paths) : IAccountStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AccountFile? _cache;

    public string? ActiveAccountId { get; set; }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cache ??= await ReadUnlockedAsync(ct).ConfigureAwait(false);
            ActiveAccountId ??= _cache.ActiveAccountId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetActiveAsync(string? id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await ReadUnlockedAsync(ct).ConfigureAwait(false);
            file.ActiveAccountId = id;
            ActiveAccountId = id;
            await WriteUnlockedAsync(file, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<GameAccount>> GetAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await ReadUnlockedAsync(ct).ConfigureAwait(false);
            return file.Accounts.OrderByDescending(a => a.LastUsedAt ?? a.AddedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GameAccount?> GetAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await ReadUnlockedAsync(ct).ConfigureAwait(false);
            return file.Accounts.FirstOrDefault(a => a.Id == id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(GameAccount account, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await ReadUnlockedAsync(ct).ConfigureAwait(false);
            var index = file.Accounts.FindIndex(a => a.Id == account.Id);
            if (index >= 0)
            {
                file.Accounts[index] = account;
            }
            else
            {
                file.Accounts.Add(account);
            }

            // 优先保留调用方显式设置的 ActiveAccountId，仅在尚未选定任何账户时默认选中当前账户
            var effectiveActive = ActiveAccountId ?? file.ActiveAccountId ?? account.Id;
            file.ActiveAccountId = effectiveActive;
            ActiveAccountId = effectiveActive;

            await WriteUnlockedAsync(file, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = await ReadUnlockedAsync(ct).ConfigureAwait(false);
            file.Accounts.RemoveAll(a => a.Id == id);

            if (file.ActiveAccountId == id || ActiveAccountId == id)
            {
                file.ActiveAccountId = file.Accounts.FirstOrDefault()?.Id;
                ActiveAccountId = file.ActiveAccountId;
            }

            await WriteUnlockedAsync(file, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AccountFile> ReadUnlockedAsync(CancellationToken ct)
    {
        try
        {
            _cache = await JsonFile.ReadAsync<AccountFile>(paths.AccountsFile, ct, new AccountFile())
                         .ConfigureAwait(false)
                     ?? new AccountFile();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _cache = new AccountFile();
        }

        return _cache;
    }

    private Task WriteUnlockedAsync(AccountFile file, CancellationToken ct)
    {
        _cache = file;
        return JsonFile.WriteAsync(paths.AccountsFile, file, ct);
    }

    private sealed class AccountFile
    {
        public List<GameAccount> Accounts { get; set; } = new();
        public string? ActiveAccountId { get; set; }
    }
}
