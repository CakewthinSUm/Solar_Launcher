using System.Text;
using Microsoft.Extensions.Logging;
using Solar.Core.Content;
using Solar.Core.Paths;

namespace Solar.Core.Mods;

/// <summary>单条 Mod / 光影 / 资源包 / 整合包 / 数据包 的中文译名词条。</summary>
public sealed record ModTranslationEntry(
    ModProjectType ProjectType,
    IReadOnlyList<string> ModrinthSlugs,
    IReadOnlyList<string> CurseForgeSlugs,
    IReadOnlyList<string> ModIds,
    string ChineseName,
    IReadOnlyList<string> Aliases,
    int? McModId = null)
{
    /// <summary>用于向上游英文 API 发起检索的首选关键词。</summary>
    public string PrimarySearchTerm
    {
        get
        {
            foreach (var alias in Aliases)
            {
                var trimmed = alias.Trim();
                if (trimmed.Length > 0 && !ModTranslationService.ContainsCjkStatic(trimmed))
                {
                    return trimmed;
                }
            }

            var slug = ModrinthSlugs.FirstOrDefault() ?? CurseForgeSlugs.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(slug))
            {
                return slug.Replace('-', ' ').Replace('_', ' ').Trim();
            }

            return ChineseName;
        }
    }
}

/// <summary>中文搜索词条匹配结果，分数越高越精准。</summary>
public sealed record ModTranslationMatch(ModTranslationEntry Entry, int Score);

public interface IModTranslationService
{
    ModTranslationEntry? FindForProject(ModProject project);

    ModTranslationEntry? FindForLocal(ContentKind kind, string? modId, string? title, string? slug = null);

    IReadOnlyList<ModTranslationMatch> SearchChinese(string query, ModProjectType? projectType = null, int maxResults = 12);

    bool ContainsCjk(string? text);
}

/// <summary>
/// 离线 Mod 中文译名索引：内置 EmbeddedResource 词典，
/// 并支持从 <c>%APPDATA%\SolarLauncher\mod-translations.tsv</c> 叠加用户自定义词条
/// （同时兼容 PCL <c>WikiEntries.txt</c> 行格式 <c>mrSlug@cfSlug|中文名(英文名)</c>）。
/// </summary>
public sealed class ModTranslationService : IModTranslationService
{
    private const string EmbeddedResourceName = "Solar.Core.Mods.Data.mod-translations.tsv";
    private const string UserOverrideFileName = "mod-translations.tsv";
    private const int MinTitleKeyLength = 3;

    private readonly AppPaths? _paths;
    private readonly ILogger<ModTranslationService>? _logger;
    private readonly Lazy<TranslationIndex> _index;

    public ModTranslationService(AppPaths? paths = null, ILogger<ModTranslationService>? logger = null)
    {
        _paths = paths;
        _logger = logger;
        _index = new Lazy<TranslationIndex>(BuildDefaultIndex, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal ModTranslationService(IEnumerable<ModTranslationEntry> entries)
    {
        var built = TranslationIndex.Build(entries);
        _index = new Lazy<TranslationIndex>(() => built, LazyThreadSafetyMode.None);
    }

    internal ModTranslationService(Stream embeddedStream, Stream? overrideStream = null)
    {
        var list = ParseStream(embeddedStream);
        if (overrideStream is not null)
        {
            list.AddRange(ParseStream(overrideStream));
        }

        var built = TranslationIndex.Build(list);
        _index = new Lazy<TranslationIndex>(() => built, LazyThreadSafetyMode.None);
    }

    public ModTranslationEntry? FindForProject(ModProject project) => _index.Value.FindForProject(project);

    public ModTranslationEntry? FindForLocal(ContentKind kind, string? modId, string? title, string? slug = null) =>
        _index.Value.FindForLocal(kind, modId, title, slug);

    public IReadOnlyList<ModTranslationMatch> SearchChinese(string query, ModProjectType? projectType = null, int maxResults = 12) =>
        _index.Value.SearchChinese(query, projectType, maxResults);

    public bool ContainsCjk(string? text) => ContainsCjkStatic(text);

    internal static bool ContainsCjkStatic(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF')
            {
                return true;
            }
        }

        return false;
    }

    private TranslationIndex BuildDefaultIndex()
    {
        var entries = new List<ModTranslationEntry>();

        try
        {
            var assembly = typeof(ModTranslationService).Assembly;
            using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (stream is not null)
            {
                entries.AddRange(ParseStream(stream));
            }
            else
            {
                _logger?.LogWarning("未找到内嵌 Mod 译名资源: {Resource}", EmbeddedResourceName);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "读取内嵌 Mod 译名库失败");
        }

        if (_paths is not null)
        {
            var overridePath = Path.Combine(_paths.Data, UserOverrideFileName);
            if (File.Exists(overridePath))
            {
                try
                {
                    using var stream = File.OpenRead(overridePath);
                    var overrides = ParseStream(stream);
                    entries.AddRange(overrides);
                    _logger?.LogInformation("已加载用户自定义 Mod 译名覆盖：{Count} 条 ({Path})", overrides.Count, overridePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "读取用户自定义 Mod 译名文件失败: {Path}", overridePath);
                }
            }
        }

        return TranslationIndex.Build(entries);
    }

    internal static List<ModTranslationEntry> ParseStream(Stream stream)
    {
        var result = new List<ModTranslationEntry>();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            if (TryParseLine(rawLine, out var entry))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    internal static bool TryParseLine(string rawLine, out ModTranslationEntry entry)
    {
        entry = null!;
        var line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
        {
            return false;
        }

        // 标准 TSV 格式：Type\tModrinthSlug\tCurseForgeSlug\tModIds\tChineseName\tAliases\tMcModId
        if (line.Contains('\t'))
        {
            var parts = rawLine.Split('\t');
            if (parts.Length < 5)
            {
                return false;
            }

            var type = ParseProjectType(parts[0].Trim());
            var mrSlugs = SplitCsv(parts[1]);
            var cfSlugs = SplitCsv(parts[2]);
            var modIds = SplitCsv(parts[3]);
            var chineseName = parts[4].Trim();
            if (chineseName.Length == 0)
            {
                return false;
            }

            var aliases = parts.Length > 5 ? SplitCsv(parts[5]) : [];
            int? mcModId = null;
            if (parts.Length > 6 && int.TryParse(parts[6].Trim(), out var parsedId) && parsedId > 0)
            {
                mcModId = parsedId;
            }

            entry = new ModTranslationEntry(type, mrSlugs, cfSlugs, modIds, chineseName, aliases, mcModId);
            return true;
        }

        // 兼容 PCL WikiEntries.txt 行格式：mrSlug@cfSlug|中文名(英文名)
        var pipeIndex = line.IndexOf('|');
        if (pipeIndex > 0 && pipeIndex < line.Length - 1)
        {
            var slugPart = line[..pipeIndex].Trim();
            var namePart = line[(pipeIndex + 1)..].Trim();
            if (namePart.Length == 0)
            {
                return false;
            }

            string? mrRaw = null;
            string? cfRaw = null;
            var atIndex = slugPart.IndexOf('@');
            if (atIndex >= 0)
            {
                mrRaw = slugPart[..atIndex];
                cfRaw = slugPart[(atIndex + 1)..];
            }
            else
            {
                mrRaw = slugPart;
                cfRaw = slugPart;
            }

            var mrSlugs = SplitCsv(mrRaw);
            var cfSlugs = SplitCsv(cfRaw);
            if (mrSlugs.Count == 0 && cfSlugs.Count == 0)
            {
                return false;
            }

            var chineseName = namePart;
            var aliases = new List<string>();

            var openParen = namePart.IndexOf('(');
            var closeParen = namePart.LastIndexOf(')');
            if (openParen > 0 && closeParen > openParen)
            {
                var cn = namePart[..openParen].Trim();
                var en = namePart[(openParen + 1)..closeParen].Trim();
                if (cn.Length > 0)
                {
                    chineseName = cn;
                }

                if (en.Length > 0)
                {
                    aliases.Add(en);
                }
            }

            entry = new ModTranslationEntry(ModProjectType.Mod, mrSlugs, cfSlugs, [], chineseName, aliases);
            return true;
        }

        return false;
    }

    private static ModProjectType ParseProjectType(string value) => value.ToLowerInvariant() switch
    {
        "shader" or "shaders" or "shaderpack" => ModProjectType.Shader,
        "resourcepack" or "resourcepacks" => ModProjectType.ResourcePack,
        "modpack" or "modpacks" => ModProjectType.Modpack,
        "datapack" or "datapacks" => ModProjectType.DataPack,
        _ => ModProjectType.Mod,
    };

    private static List<string> SplitCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var list = new List<string>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0 && !list.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(part);
            }
        }

        return list;
    }

    private static string NormalizeModId(string modId) =>
        modId.Trim().ToLowerInvariant().Replace('-', '_');

    private static string? TryExtractSlugFromUrl(string? websiteUrl)
    {
        if (string.IsNullOrWhiteSpace(websiteUrl) || !Uri.TryCreate(websiteUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        var last = segments[^1];
        if (last.Equals("files", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
        {
            last = segments[^2];
        }

        return Uri.UnescapeDataString(last);
    }

    private sealed class TranslationIndex
    {
        private readonly List<ModTranslationEntry> _entries = [];
        private readonly Dictionary<(ModProjectType, string), ModTranslationEntry> _mrTyped = new();
        private readonly Dictionary<string, ModTranslationEntry> _mrAny = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(ModProjectType, string), ModTranslationEntry> _cfTyped = new();
        private readonly Dictionary<string, ModTranslationEntry> _cfAny = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModTranslationEntry> _modIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(ModProjectType, string), ModTranslationEntry> _titleTyped = new();
        private readonly Dictionary<string, ModTranslationEntry> _titleUnique = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ambiguousTitles = new(StringComparer.Ordinal);

        public static TranslationIndex Build(IEnumerable<ModTranslationEntry> rawEntries)
        {
            var index = new TranslationIndex();

            // 后加载的条目（用户覆盖）覆盖前面的同名条目
            foreach (var entry in rawEntries)
            {
                index.AddOrReplace(entry);
            }

            return index;
        }

        private void AddOrReplace(ModTranslationEntry entry)
        {
            // 若用户覆盖了相同类型 + slug / modId，先标记替换
            _entries.Add(entry);

            foreach (var slug in entry.ModrinthSlugs)
            {
                var key = slug.ToLowerInvariant();
                _mrTyped[(entry.ProjectType, key)] = entry;
                _mrAny[key] = entry;
            }

            foreach (var slug in entry.CurseForgeSlugs)
            {
                var key = slug.ToLowerInvariant();
                _cfTyped[(entry.ProjectType, key)] = entry;
                _cfAny[key] = entry;
            }

            foreach (var modId in entry.ModIds)
            {
                _modIds[NormalizeModId(modId)] = entry;
            }

            foreach (var alias in entry.Aliases)
            {
                IndexTitle(entry, alias);
            }

            IndexTitle(entry, entry.ChineseName);
        }

        private void IndexTitle(ModTranslationEntry entry, string rawTitle)
        {
            var trimmed = rawTitle.Trim();
            var candidates = new List<string> { trimmed };
            var paren = trimmed.IndexOf('(');
            if (paren > 0)
            {
                candidates.Add(trimmed[..paren].Trim());
            }

            foreach (var candidate in candidates)
            {
                var norm = ModCatalogService.NormalizeTitle(candidate);
                if (norm.Length < MinTitleKeyLength)
                {
                    continue;
                }

                _titleTyped[(entry.ProjectType, norm)] = entry;

                if (_ambiguousTitles.Contains(norm))
                {
                    continue;
                }

                if (_titleUnique.TryGetValue(norm, out var existing))
                {
                    if (existing.ProjectType != entry.ProjectType && !string.Equals(existing.ChineseName, entry.ChineseName, StringComparison.OrdinalIgnoreCase))
                    {
                        _titleUnique.Remove(norm);
                        _ambiguousTitles.Add(norm);
                    }
                    else
                    {
                        _titleUnique[norm] = entry;
                    }
                }
                else
                {
                    _titleUnique[norm] = entry;
                }
            }
        }

        public ModTranslationEntry? FindForProject(ModProject project)
        {
            var slug = string.IsNullOrWhiteSpace(project.Slug)
                ? TryExtractSlugFromUrl(project.WebsiteUrl)
                : project.Slug.Trim();

            if (!string.IsNullOrWhiteSpace(slug))
            {
                var hit = LookupSlug(project.Source, project.ProjectType, slug);
                if (hit is not null)
                {
                    return hit;
                }
            }

            foreach (var alt in project.AlsoOn)
            {
                // AlsoOn 只存了 Id，若 Id 本身不是 slug 则无害返回 null
                var hit = LookupSlug(alt.Source, project.ProjectType, alt.Id);
                if (hit is not null)
                {
                    return hit;
                }
            }

            // 按规范化英文标题兜底匹配（要求长度 >= 3）
            var norm = ModCatalogService.NormalizeTitle(project.Title);
            if (norm.Length >= MinTitleKeyLength)
            {
                if (_titleTyped.TryGetValue((project.ProjectType, norm), out var typed))
                {
                    return typed;
                }

                if (_titleUnique.TryGetValue(norm, out var unique))
                {
                    return unique;
                }
            }

            return null;
        }

        public ModTranslationEntry? FindForLocal(ContentKind kind, string? modId, string? title, string? slug)
        {
            if (kind == ContentKind.Saves)
            {
                return null;
            }

            var projectType = kind switch
            {
                ContentKind.ResourcePacks => ModProjectType.ResourcePack,
                ContentKind.ShaderPacks => ModProjectType.Shader,
                _ => ModProjectType.Mod,
            };

            if (!string.IsNullOrWhiteSpace(slug))
            {
                var key = slug.Trim().ToLowerInvariant();
                if (_mrTyped.TryGetValue((projectType, key), out var mrHit))
                {
                    return mrHit;
                }

                if (_cfTyped.TryGetValue((projectType, key), out var cfHit))
                {
                    return cfHit;
                }

                if (_mrAny.TryGetValue(key, out var mrAnyHit))
                {
                    return mrAnyHit;
                }

                if (_cfAny.TryGetValue(key, out var cfAnyHit))
                {
                    return cfAnyHit;
                }
            }

            if (kind == ContentKind.Mods && !string.IsNullOrWhiteSpace(modId))
            {
                if (_modIds.TryGetValue(NormalizeModId(modId), out var modIdHit))
                {
                    return modIdHit;
                }
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                var norm = ModCatalogService.NormalizeTitle(title);
                if (norm.Length >= MinTitleKeyLength)
                {
                    if (_titleTyped.TryGetValue((projectType, norm), out var typed))
                    {
                        return typed;
                    }

                    if (_titleUnique.TryGetValue(norm, out var unique))
                    {
                        return unique;
                    }
                }
            }

            return null;
        }

        public IReadOnlyList<ModTranslationMatch> SearchChinese(string query, ModProjectType? projectType, int maxResults)
        {
            var trimmed = query.Trim();
            if (trimmed.Length == 0 || maxResults <= 0)
            {
                return [];
            }

            var tokens = trimmed.Split([' ', '\t', '·', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // 去重：后出现的覆盖条目前移，避免重复返回相同词条
            var bestByKey = new Dictionary<string, ModTranslationMatch>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in _entries)
            {
                if (projectType is { } targetType && entry.ProjectType != targetType)
                {
                    continue;
                }

                var score = ScoreEntry(entry, trimmed, tokens);
                if (score <= 0)
                {
                    continue;
                }

                var dedupKey = $"{(int)entry.ProjectType}|{entry.ChineseName}|{entry.PrimarySearchTerm}";
                if (!bestByKey.TryGetValue(dedupKey, out var existing) || score >= existing.Score)
                {
                    bestByKey[dedupKey] = new ModTranslationMatch(entry, score);
                }
            }

            return bestByKey.Values
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.Entry.ChineseName.Length)
                .ThenBy(m => m.Entry.ChineseName, StringComparer.Ordinal)
                .Take(maxResults)
                .ToList();
        }

        private static int ScoreEntry(ModTranslationEntry entry, string query, string[] tokens)
        {
            if (string.Equals(entry.ChineseName, query, StringComparison.OrdinalIgnoreCase)
                || entry.Aliases.Any(a => string.Equals(a, query, StringComparison.OrdinalIgnoreCase)))
            {
                return 100;
            }

            if (entry.ChineseName.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                || entry.Aliases.Any(a => a.StartsWith(query, StringComparison.OrdinalIgnoreCase)))
            {
                return 80;
            }

            if (entry.ChineseName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Aliases.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                return 60;
            }

            if (tokens.Length > 1 && tokens.All(token =>
                    entry.ChineseName.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || entry.Aliases.Any(a => a.Contains(token, StringComparison.OrdinalIgnoreCase))
                    || entry.ModrinthSlugs.Any(s => s.Contains(token, StringComparison.OrdinalIgnoreCase))
                    || entry.CurseForgeSlugs.Any(s => s.Contains(token, StringComparison.OrdinalIgnoreCase))))
            {
                return 40;
            }

            return 0;
        }

        private ModTranslationEntry? LookupSlug(ModSource source, ModProjectType type, string slug)
        {
            var key = slug.ToLowerInvariant();
            if (source == ModSource.Modrinth)
            {
                if (_mrTyped.TryGetValue((type, key), out var typed))
                {
                    return typed;
                }

                if (_mrAny.TryGetValue(key, out var any))
                {
                    return any;
                }
            }
            else
            {
                if (_cfTyped.TryGetValue((type, key), out var typed))
                {
                    return typed;
                }

                if (_cfAny.TryGetValue(key, out var any))
                {
                    return any;
                }
            }

            return null;
        }
    }
}
