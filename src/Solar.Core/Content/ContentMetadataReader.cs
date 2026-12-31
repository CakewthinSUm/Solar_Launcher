using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Solar.Core.Paths;

namespace Solar.Core.Content;

public interface IContentMetadataReader
{
    /// <summary>读取单个本地内容条目的元数据，并按需提取图标到缓存目录与计算 SHA-1。</summary>
    ContentMetadata Read(ContentKind kind, ContentPack pack, bool computeHash = false);

    /// <summary>计算文件的小写十六进制 SHA-1（目录返回 null）。结果按路径/大小/修改时间在内存中缓存。</summary>
    string? ComputeSha1(ContentPack pack);
}

/// <summary>
/// 读取模组 / 资源包 / 光影包 / 存档的本地元数据（名称、版本、描述、作者、链接、依赖、图标与 SHA-1）。
/// 任何格式异常、压缩包损坏或权限错误都只降级到空元数据，不阻断内容列表展示。
/// </summary>
public sealed class ContentMetadataReader(AppPaths paths) : IContentMetadataReader
{
    private const int MaxManifestBytes = 1 * 1024 * 1024;
    private const int MaxIconBytes = 2 * 1024 * 1024;

    private static readonly JsonDocumentOptions RelaxedJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".bmp",
        ".gif",
        ".ico",
    };

    private readonly ConcurrentDictionary<string, string> _sha1Cache = new(StringComparer.OrdinalIgnoreCase);

    private string IconCacheDir => Path.Combine(paths.Data, "contentcache", "icons");

    public ContentMetadata Read(ContentKind kind, ContentPack pack, bool computeHash = false)
    {
        ContentMetadata metadata;
        try
        {
            metadata = kind switch
            {
                ContentKind.Mods => ReadMod(pack),
                ContentKind.ResourcePacks => ReadPack(pack, isShader: false),
                ContentKind.ShaderPacks => ReadPack(pack, isShader: true),
                ContentKind.Saves => ReadSave(pack),
                _ => ContentMetadata.Empty,
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            metadata = ContentMetadata.Empty;
        }

        if (computeHash && !pack.IsDirectory)
        {
            var sha1 = ComputeSha1(pack);
            if (!string.IsNullOrEmpty(sha1))
            {
                metadata = metadata with { Sha1 = sha1 };
            }
        }

        return metadata;
    }

    public string? ComputeSha1(ContentPack pack)
    {
        if (pack.IsDirectory || !File.Exists(pack.FullPath))
        {
            return null;
        }

        var key = $"{pack.FullPath}|{pack.SizeBytes}|{pack.ModifiedAt.UtcTicks}";
        if (_sha1Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        try
        {
            using var stream = File.OpenRead(pack.FullPath);
            var hash = SHA1.HashData(stream);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            if (_sha1Cache.Count > 2048)
            {
                _sha1Cache.Clear();
            }

            _sha1Cache[key] = hex;
            return hex;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ContentMetadata ReadMod(ContentPack pack)
    {
        if (pack.IsDirectory || !File.Exists(pack.FullPath))
        {
            return ContentMetadata.Empty;
        }

        using var zip = ZipFile.OpenRead(pack.FullPath);
        var entries = BuildEntryMap(zip);
        var manifest = ReadManifest(entries);

        if (TryReadFabricMod(pack, entries) is { } fabric)
        {
            return fabric;
        }

        if (TryReadQuiltMod(pack, entries) is { } quilt)
        {
            return quilt;
        }

        if (TryReadModsToml(pack, entries, "META-INF/neoforge.mods.toml", "NeoForge", manifest) is { } neoForge)
        {
            return neoForge;
        }

        if (TryReadModsToml(pack, entries, "META-INF/mods.toml", "Forge", manifest) is { } forge)
        {
            return forge;
        }

        if (TryReadMcModInfo(pack, entries) is { } mcModInfo)
        {
            return mcModInfo;
        }

        if (TryReadLiteMod(entries) is { } liteMod)
        {
            return liteMod;
        }

        if (manifest is not null)
        {
            var title = GetManifestValue(manifest, "Implementation-Title")
                        ?? GetManifestValue(manifest, "Specification-Title");
            var version = GetManifestValue(manifest, "Implementation-Version")
                          ?? GetManifestValue(manifest, "Specification-Version");
            var vendor = GetManifestValue(manifest, "Implementation-Vendor")
                         ?? GetManifestValue(manifest, "Specification-Vendor");

            // 排除无意义的通用占位名（如 jar 的默认 manifest）
            if (IsMeaningfulManifestTitle(title) || !string.IsNullOrWhiteSpace(version))
            {
                return new ContentMetadata
                {
                    Name = IsMeaningfulManifestTitle(title) ? title : null,
                    Version = version,
                    Authors = string.IsNullOrWhiteSpace(vendor) ? [] : [vendor],
                    MetadataSource = "META-INF/MANIFEST.MF",
                };
            }
        }

        return ContentMetadata.Empty;
    }

    private ContentMetadata? TryReadFabricMod(ContentPack pack, Dictionary<string, ZipArchiveEntry> entries)
    {
        var text = ReadEntryText(entries, "fabric.mod.json");
        if (text is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text, RelaxedJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var id = GetString(root, "id");
            var name = GetString(root, "name");
            var version = GetString(root, "version");
            var description = ContentMetadata.StripMinecraftFormatting(GetString(root, "description"));
            var authors = ReadStringOrPersonList(root, "authors");
            var license = ReadStringOrArrayJoined(root, "license");
            string? homepage = null, sources = null, issues = null;

            if (TryGetProperty(root, "contact", out var contact) && contact.ValueKind == JsonValueKind.Object)
            {
                homepage = ContentMetadata.SanitizeHttpUrl(GetString(contact, "homepage"));
                sources = ContentMetadata.SanitizeHttpUrl(GetString(contact, "sources"));
                issues = ContentMetadata.SanitizeHttpUrl(GetString(contact, "issues"));
            }

            var iconEntry = ReadIconPath(root, "icon");
            var iconPath = ExtractIcon(pack, entries, iconEntry);

            var deps = new List<string>();
            string? mcVersion = null;
            if (TryGetProperty(root, "depends", out var depends) && depends.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in depends.EnumerateObject())
                {
                    if (prop.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
                    {
                        mcVersion = ContentMetadata.NormalizeMcVersionSpec(ReadElementStringOrArrayJoined(prop.Value));
                    }

                    if (!IsBuiltInModId(prop.Name))
                    {
                        deps.Add(prop.Name);
                    }
                }
            }

            return new ContentMetadata
            {
                ModId = id,
                Name = EmptyToNull(name),
                Version = EmptyToNull(version),
                Description = EmptyToNull(description),
                Authors = authors,
                Loader = "Fabric",
                MinecraftVersion = mcVersion,
                License = EmptyToNull(license),
                HomepageUrl = homepage,
                SourceUrl = sources,
                IssuesUrl = issues,
                IconPath = iconPath,
                Dependencies = deps,
                MetadataSource = "fabric.mod.json",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ContentMetadata? TryReadQuiltMod(ContentPack pack, Dictionary<string, ZipArchiveEntry> entries)
    {
        var text = ReadEntryText(entries, "quilt.mod.json");
        if (text is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text, RelaxedJson);
            var root = doc.RootElement;
            if (!TryGetProperty(root, "quilt_loader", out var loader) || loader.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var id = GetString(loader, "id");
            var version = GetString(loader, "version");
            string? name = null, description = null, license = null, homepage = null, sources = null, issues = null, iconEntry = null;
            var authors = new List<string>();

            if (TryGetProperty(loader, "metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                name = GetString(meta, "name");
                description = ContentMetadata.StripMinecraftFormatting(GetString(meta, "description"));
                license = ReadStringOrArrayJoined(meta, "license");
                iconEntry = ReadIconPath(meta, "icon");

                if (TryGetProperty(meta, "contributors", out var contributors) && contributors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in contributors.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(prop.Name))
                        {
                            authors.Add(prop.Name.Trim());
                        }
                    }
                }

                if (TryGetProperty(meta, "contact", out var contact) && contact.ValueKind == JsonValueKind.Object)
                {
                    homepage = ContentMetadata.SanitizeHttpUrl(GetString(contact, "homepage"));
                    sources = ContentMetadata.SanitizeHttpUrl(GetString(contact, "sources"));
                    issues = ContentMetadata.SanitizeHttpUrl(GetString(contact, "issues"));
                }
            }

            var deps = new List<string>();
            string? mcVersion = null;
            if (TryGetProperty(loader, "depends", out var depends) && depends.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in depends.EnumerateArray())
                {
                    var depId = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : item.ValueKind == JsonValueKind.Object
                            ? GetString(item, "id")
                            : null;
                    if (depId is not null && depId.Equals("minecraft", StringComparison.OrdinalIgnoreCase) && item.ValueKind == JsonValueKind.Object)
                    {
                        if (TryGetProperty(item, "versions", out var versionsEl))
                        {
                            mcVersion ??= ContentMetadata.NormalizeMcVersionSpec(ReadElementStringOrArrayJoined(versionsEl));
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(depId) && !IsBuiltInModId(depId) && !deps.Contains(depId, StringComparer.OrdinalIgnoreCase))
                    {
                        deps.Add(depId);
                    }
                }
            }

            return new ContentMetadata
            {
                ModId = EmptyToNull(id),
                Name = EmptyToNull(name),
                Version = EmptyToNull(version),
                Description = EmptyToNull(description),
                Authors = authors,
                Loader = "Quilt",
                MinecraftVersion = mcVersion,
                License = EmptyToNull(license),
                HomepageUrl = homepage,
                SourceUrl = sources,
                IssuesUrl = issues,
                IconPath = ExtractIcon(pack, entries, iconEntry),
                Dependencies = deps,
                MetadataSource = "quilt.mod.json",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ContentMetadata? TryReadModsToml(
        ContentPack pack,
        Dictionary<string, ZipArchiveEntry> entries,
        string entryPath,
        string loaderName,
        Dictionary<string, string>? manifest)
    {
        var text = ReadEntryText(entries, entryPath);
        if (text is null)
        {
            return null;
        }

        var data = ModsTomlParser.Parse(text);
        var version = ResolveTomlVersion(data.Version, manifest);
        var authors = SplitAuthors(data.Authors);

        if (data.DisplayName is null && data.ModId is null && data.Description is null)
        {
            return null;
        }

        return new ContentMetadata
        {
            ModId = data.ModId,
            Name = data.DisplayName,
            Version = version,
            Description = EmptyToNull(ContentMetadata.StripMinecraftFormatting(data.Description)),
            Authors = authors,
            Loader = loaderName,
            MinecraftVersion = ContentMetadata.NormalizeMcVersionSpec(data.MinecraftVersionRange),
            License = data.License,
            HomepageUrl = ContentMetadata.SanitizeHttpUrl(data.DisplayUrl),
            IssuesUrl = ContentMetadata.SanitizeHttpUrl(data.IssueTrackerUrl),
            IconPath = ExtractIcon(pack, entries, data.LogoFile),
            Dependencies = data.Dependencies,
            MetadataSource = entryPath,
        };
    }

    private ContentMetadata? TryReadMcModInfo(ContentPack pack, Dictionary<string, ZipArchiveEntry> entries)
    {
        var text = ReadEntryText(entries, "mcmod.info");
        if (text is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text, RelaxedJson);
            JsonElement first;

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                if (doc.RootElement.GetArrayLength() == 0)
                {
                    return null;
                }

                first = doc.RootElement[0];
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && TryGetProperty(doc.RootElement, "modList", out var modList)
                     && modList.ValueKind == JsonValueKind.Array
                     && modList.GetArrayLength() > 0)
            {
                first = modList[0];
            }
            else
            {
                return null;
            }

            if (first.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var authors = ReadStringOrPersonList(first, "authorList");
            if (authors.Count == 0)
            {
                authors = ReadStringOrPersonList(first, "authors");
            }

            return new ContentMetadata
            {
                ModId = EmptyToNull(GetString(first, "modid")),
                Name = EmptyToNull(GetString(first, "name")),
                Version = EmptyToNull(GetString(first, "version")),
                Description = EmptyToNull(ContentMetadata.StripMinecraftFormatting(GetString(first, "description"))),
                Authors = authors,
                Loader = "Forge",
                MinecraftVersion = ContentMetadata.NormalizeMcVersionSpec(GetString(first, "mcversion")),
                HomepageUrl = ContentMetadata.SanitizeHttpUrl(GetString(first, "url")),
                IconPath = ExtractIcon(pack, entries, GetString(first, "logoFile")),
                Dependencies = ReadStringOrPersonList(first, "requiredMods")
                    .Where(d => !IsBuiltInModId(d))
                    .ToList(),
                MetadataSource = "mcmod.info",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ContentMetadata? TryReadLiteMod(Dictionary<string, ZipArchiveEntry> entries)
    {
        var text = ReadEntryText(entries, "litemod.json");
        if (text is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text, RelaxedJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new ContentMetadata
            {
                Name = EmptyToNull(GetString(root, "name")),
                Version = EmptyToNull(GetString(root, "version")),
                Description = EmptyToNull(ContentMetadata.StripMinecraftFormatting(GetString(root, "description"))),
                Authors = SplitAuthors(GetString(root, "author")),
                Loader = "LiteLoader",
                MinecraftVersion = ContentMetadata.NormalizeMcVersionSpec(GetString(root, "mcversion")),
                HomepageUrl = ContentMetadata.SanitizeHttpUrl(GetString(root, "url")),
                FormatInfo = GetString(root, "mcversion") is { Length: > 0 } mc ? $"MC {mc}" : null,
                MetadataSource = "litemod.json",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ContentMetadata ReadPack(ContentPack pack, bool isShader)
    {
        if (pack.IsDirectory)
        {
            if (!Directory.Exists(pack.FullPath))
            {
                return ContentMetadata.Empty;
            }

            var mcMetaPath = Path.Combine(pack.FullPath, "pack.mcmeta");
            var meta = File.Exists(mcMetaPath)
                ? ParsePackMcmeta(ReadFileBounded(mcMetaPath, MaxManifestBytes), isShader)
                : null;

            var iconPath = Path.Combine(pack.FullPath, "pack.png");
            var hasIcon = File.Exists(iconPath);
            var formatInfo = meta?.FormatInfo;
            if (isShader && formatInfo is null && File.Exists(Path.Combine(pack.FullPath, "shaders", "shaders.properties")))
            {
                formatInfo = "Iris / OptiFine 光影包";
            }

            return (meta ?? ContentMetadata.Empty) with
            {
                IconPath = hasIcon ? iconPath : null,
                FormatInfo = formatInfo,
                MetadataSource = meta?.MetadataSource ?? (isShader ? "shaders/shaders.properties" : null),
            };
        }

        if (!File.Exists(pack.FullPath))
        {
            return ContentMetadata.Empty;
        }

        using var zip = ZipFile.OpenRead(pack.FullPath);
        var entries = BuildEntryMap(zip);
        var mcMetaText = ReadEntryText(entries, "pack.mcmeta");
        var parsed = mcMetaText is not null ? ParsePackMcmeta(mcMetaText, isShader) : null;
        var extractedIcon = ExtractIcon(pack, entries, "pack.png");

        var shaderFormat = parsed?.FormatInfo;
        var source = parsed?.MetadataSource;
        if (isShader && shaderFormat is null && entries.ContainsKey("shaders/shaders.properties"))
        {
            shaderFormat = "Iris / OptiFine 光影包";
            source ??= "shaders/shaders.properties";
        }

        return (parsed ?? ContentMetadata.Empty) with
        {
            IconPath = extractedIcon,
            FormatInfo = shaderFormat,
            MetadataSource = source,
        };
    }

    private static ContentMetadata? ParsePackMcmeta(string? text, bool isShader)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text, RelaxedJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(doc.RootElement, "pack", out var packObj)
                || packObj.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var description = TryGetProperty(packObj, "description", out var descEl)
                ? ContentMetadata.StripMinecraftFormatting(FlattenTextComponent(descEl))
                : "";

            var format = FormatPackFormat(packObj);
            if (isShader && format is null)
            {
                format = "Iris / OptiFine 光影包";
            }

            return new ContentMetadata
            {
                Description = EmptyToNull(description),
                FormatInfo = format,
                MetadataSource = "pack.mcmeta",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ContentMetadata ReadSave(ContentPack pack)
    {
        if (!pack.IsDirectory || !Directory.Exists(pack.FullPath))
        {
            return ContentMetadata.Empty;
        }

        var levelDatPath = Path.Combine(pack.FullPath, "level.dat");
        var info = NbtLite.TryReadLevelDat(levelDatPath);

        var iconCandidate = Path.Combine(pack.FullPath, "icon.png");
        var iconPath = File.Exists(iconCandidate) ? iconCandidate : null;

        int? datapackCount = null;
        var datapacksDir = Path.Combine(pack.FullPath, "datapacks");
        if (Directory.Exists(datapacksDir))
        {
            try
            {
                datapackCount = Directory.EnumerateFileSystemEntries(datapacksDir)
                    .Count(p =>
                    {
                        var entryName = Path.GetFileName(p);
                        return !string.IsNullOrEmpty(entryName)
                               && !entryName.StartsWith('.')
                               && (Directory.Exists(p) || entryName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                datapackCount = null;
            }
        }

        if (info is null)
        {
            return new ContentMetadata
            {
                IconPath = iconPath,
                DatapackCount = datapackCount,
            };
        }

        var parts = new List<string>();
        if (FormatGameType(info.GameType, info.Hardcore) is { } gameType)
        {
            parts.Add(gameType);
        }

        if (FormatDifficulty(info.Difficulty) is { } difficulty)
        {
            parts.Add(difficulty);
        }

        if (info.AllowCommands == true)
        {
            parts.Add("允许作弊");
        }

        DateTimeOffset? lastPlayed = null;
        if (info.LastPlayedMs is { } ms && ms > 0)
        {
            try
            {
                lastPlayed = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            catch (ArgumentOutOfRangeException)
            {
                lastPlayed = null;
            }
        }

        return new ContentMetadata
        {
            Name = EmptyToNull(ContentMetadata.StripMinecraftFormatting(info.LevelName)),
            Version = EmptyToNull(info.VersionName),
            FormatInfo = info.VersionName is { Length: > 0 } v ? $"MC {v}" : null,
            GameInfo = parts.Count > 0 ? string.Join(" · ", parts) : null,
            WorldSeed = info.Seed?.ToString(),
            DatapackCount = datapackCount,
            LastPlayedAt = lastPlayed,
            IconPath = iconPath,
            MetadataSource = "level.dat",
        };
    }

    private string? ExtractIcon(ContentPack pack, Dictionary<string, ZipArchiveEntry> entries, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0)
        {
            return null;
        }

        var ext = Path.GetExtension(normalized);
        if (!SupportedImageExtensions.Contains(ext))
        {
            return null;
        }

        if (!entries.TryGetValue(normalized, out var entry))
        {
            return null;
        }

        if (entry.Length <= 0 || entry.Length > MaxIconBytes)
        {
            return null;
        }

        var cacheKey = ComputeCacheKey($"{pack.FullPath}|{pack.SizeBytes}|{pack.ModifiedAt.UtcTicks}|{normalized}");
        var targetPath = Path.Combine(IconCacheDir, cacheKey + ext.ToLowerInvariant());
        if (File.Exists(targetPath))
        {
            return targetPath;
        }

        try
        {
            Directory.CreateDirectory(IconCacheDir);
            using var entryStream = entry.Open();
            var bytes = ReadStreamBounded(entryStream, MaxIconBytes);
            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            var temp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, targetPath, overwrite: true);
            return targetPath;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ComputeCacheKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    private static Dictionary<string, ZipArchiveEntry> BuildEntryMap(ZipArchive zip)
    {
        var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                continue;
            }

            var key = entry.FullName.Replace('\\', '/').TrimStart('/');
            map.TryAdd(key, entry);
        }

        return map;
    }

    private static Dictionary<string, string>? ReadManifest(Dictionary<string, ZipArchiveEntry> entries)
    {
        var text = ReadEntryText(entries, "META-INF/MANIFEST.MF");
        return text is null ? null : ModsTomlParser.ParseManifest(text);
    }

    private static string? GetManifestValue(Dictionary<string, string> manifest, string key) =>
        manifest.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static bool IsMeaningfulManifestTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return !trimmed.Equals("Mod", StringComparison.OrdinalIgnoreCase)
               && !trimmed.Equals("Minecraft", StringComparison.OrdinalIgnoreCase)
               && !trimmed.Contains("${", StringComparison.Ordinal);
    }

    private static string? ResolveTomlVersion(string? rawVersion, Dictionary<string, string>? manifest)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        var trimmed = rawVersion.Trim();
        if (trimmed.Equals("${file.jarVersion}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("${version}", StringComparison.OrdinalIgnoreCase))
        {
            if (manifest is not null)
            {
                var impl = GetManifestValue(manifest, "Implementation-Version")
                           ?? GetManifestValue(manifest, "Specification-Version");
                if (!string.IsNullOrWhiteSpace(impl))
                {
                    return impl;
                }
            }

            return null;
        }

        return trimmed.Contains("${", StringComparison.Ordinal) ? null : trimmed;
    }

    private static string? ReadEntryText(Dictionary<string, ZipArchiveEntry> entries, string path)
    {
        if (!entries.TryGetValue(path, out var entry) || entry.Length > MaxManifestBytes)
        {
            return null;
        }

        try
        {
            using var stream = entry.Open();
            var bytes = ReadStreamBounded(stream, MaxManifestBytes);
            return bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static string? ReadFileBounded(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > maxBytes)
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var bytes = ReadStreamBounded(stream, maxBytes);
            return bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[]? ReadStreamBounded(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static List<string> ReadStringOrPersonList(JsonElement obj, string name)
    {
        var result = new List<string>();
        if (!TryGetProperty(obj, name, out var element))
        {
            return result;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return SplitAuthors(element.GetString());
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in element.EnumerateArray())
        {
            var value = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Object => GetString(item, "name"),
                _ => null,
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                result.Add(value.Trim());
            }
        }

        return result;
    }

    private static string? ReadStringOrArrayJoined(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var element))
        {
            return null;
        }

        return ReadElementStringOrArrayJoined(element);
    }

    private static string? ReadElementStringOrArrayJoined(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var items = element.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            return items.Count > 0 ? string.Join(", ", items) : null;
        }

        return null;
    }

    private static string? ReadIconPath(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        // Fabric/Quilt 的 icon 可能是 { "32": "assets/...", "64": "assets/..." }，选分辨率最大的
        if (element.ValueKind == JsonValueKind.Object)
        {
            var bestSize = -1;
            string? bestPath = null;
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var candidate = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var size = int.TryParse(prop.Name, out var parsed) ? parsed : 0;
                if (size >= bestSize)
                {
                    bestSize = size;
                    bestPath = candidate;
                }
            }

            return bestPath;
        }

        return null;
    }

    private static List<string> SplitAuthors(string? authors)
    {
        if (string.IsNullOrWhiteSpace(authors))
        {
            return [];
        }

        return authors
            .Split([',', ';', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string FlattenTextComponent(JsonElement element)
    {
        var sb = new StringBuilder();
        AppendTextComponent(element, sb, depth: 0);
        return sb.ToString();
    }

    private static void AppendTextComponent(JsonElement element, StringBuilder sb, int depth)
    {
        if (depth > 16)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                sb.Append(element.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AppendTextComponent(item, sb, depth + 1);
                }

                break;
            case JsonValueKind.Object:
                if (TryGetProperty(element, "text", out var text))
                {
                    AppendTextComponent(text, sb, depth + 1);
                }

                if (TryGetProperty(element, "extra", out var extra))
                {
                    AppendTextComponent(extra, sb, depth + 1);
                }

                break;
        }
    }

    private static string? FormatPackFormat(JsonElement packObj)
    {
        if (TryGetProperty(packObj, "supported_formats", out var supported))
        {
            if (supported.ValueKind == JsonValueKind.Number && supported.TryGetInt32(out var single))
            {
                return $"资源格式 {single}";
            }

            if (supported.ValueKind == JsonValueKind.Array && supported.GetArrayLength() >= 2
                && supported[0].TryGetInt32(out var minA) && supported[1].TryGetInt32(out var maxA))
            {
                return minA == maxA ? $"资源格式 {minA}" : $"资源格式 {minA}–{maxA}";
            }

            if (supported.ValueKind == JsonValueKind.Object
                && TryGetProperty(supported, "min_inclusive", out var minEl)
                && TryGetProperty(supported, "max_inclusive", out var maxEl)
                && minEl.TryGetInt32(out var minO) && maxEl.TryGetInt32(out var maxO))
            {
                return minO == maxO ? $"资源格式 {minO}" : $"资源格式 {minO}–{maxO}";
            }
        }

        if (TryGetProperty(packObj, "pack_format", out var format))
        {
            if (format.ValueKind == JsonValueKind.Number && format.TryGetInt32(out var num))
            {
                return $"资源格式 {num}";
            }

            if (format.ValueKind == JsonValueKind.Array && format.GetArrayLength() > 0 && format[0].TryGetInt32(out var major))
            {
                return $"资源格式 {major}";
            }
        }

        if (TryGetProperty(packObj, "min_format", out var minFmt) && TryGetProperty(packObj, "max_format", out var maxFmt))
        {
            var minStr = FormatMajorMinor(minFmt);
            var maxStr = FormatMajorMinor(maxFmt);
            if (minStr is not null && maxStr is not null)
            {
                return minStr == maxStr ? $"资源格式 {minStr}" : $"资源格式 {minStr}–{maxStr}";
            }
        }

        return null;
    }

    private static string? FormatMajorMinor(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var single))
        {
            return single.ToString();
        }

        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0 && el[0].TryGetInt32(out var major))
        {
            return el.GetArrayLength() > 1 && el[1].TryGetInt32(out var minor) ? $"{major}.{minor}" : major.ToString();
        }

        return null;
    }

    private static bool IsBuiltInModId(string modId) =>
        modId.Equals("fabricloader", StringComparison.OrdinalIgnoreCase)
        || modId.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase)
        || modId.Equals("minecraft", StringComparison.OrdinalIgnoreCase)
        || modId.Equals("java", StringComparison.OrdinalIgnoreCase);

    private static string? FormatGameType(int? gameType, bool hardcore)
    {
        if (hardcore)
        {
            return "极限模式";
        }

        return gameType switch
        {
            0 => "生存模式",
            1 => "创造模式",
            2 => "冒险模式",
            3 => "旁观模式",
            _ => null,
        };
    }

    private static string? FormatDifficulty(int? difficulty) => difficulty switch
    {
        0 => "和平",
        1 => "简单",
        2 => "普通",
        3 => "困难",
        _ => null,
    };

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
