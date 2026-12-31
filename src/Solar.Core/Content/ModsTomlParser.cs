using System.Globalization;
using System.Text;

namespace Solar.Core.Content;

internal sealed record ModsTomlData(
    string? ModId,
    string? DisplayName,
    string? Version,
    string? Description,
    string? Authors,
    string? DisplayUrl,
    string? IssueTrackerUrl,
    string? LogoFile,
    string? License,
    IReadOnlyList<string> Dependencies,
    string? MinecraftVersionRange = null);

/// <summary>
/// 面向 Forge <c>META-INF/mods.toml</c> 与 NeoForge <c>META-INF/neoforge.mods.toml</c> 的精简解析器，
/// 以及 <c>META-INF/MANIFEST.MF</c> 行折叠键值读取器。
/// 遇到不认识的 TOML 语法时静默跳过，避免因为个别 mod 的奇特写法抛异常。
/// </summary>
internal static class ModsTomlParser
{
    public static ModsTomlData Parse(string text)
    {
        var root = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? firstMod = null;
        var dependencies = new List<Dictionary<string, string>>();
        Dictionary<string, string>? current = root;
        var sectionKind = SectionKind.Root;

        var pos = 0;
        while (pos < text.Length)
        {
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length)
            {
                break;
            }

            if (text[pos] == '\r' || text[pos] == '\n')
            {
                pos++;
                continue;
            }

            if (text[pos] == '[')
            {
                var header = ReadTableHeader(text, ref pos, out var isArray);
                if (header is null)
                {
                    SkipToEndOfLine(text, ref pos);
                    continue;
                }

                if (isArray && header.Equals("mods", StringComparison.OrdinalIgnoreCase))
                {
                    if (firstMod is null)
                    {
                        firstMod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        current = firstMod;
                        sectionKind = SectionKind.FirstMod;
                    }
                    else
                    {
                        // 仅展示主 mod（第一条 [[mods]]）
                        current = null;
                        sectionKind = SectionKind.Other;
                    }
                }
                else if (isArray && header.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase))
                {
                    var dep = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    dependencies.Add(dep);
                    current = dep;
                    sectionKind = SectionKind.Dependency;
                }
                else
                {
                    current = null;
                    sectionKind = SectionKind.Other;
                }

                SkipToEndOfLine(text, ref pos);
                continue;
            }

            var key = ReadKey(text, ref pos);
            SkipInlineWhitespace(text, ref pos);
            if (string.IsNullOrEmpty(key) || pos >= text.Length || text[pos] != '=')
            {
                SkipToEndOfLine(text, ref pos);
                continue;
            }

            pos++; // '='
            SkipInlineWhitespace(text, ref pos);
            var value = ReadValue(text, ref pos);
            SkipToEndOfLine(text, ref pos);

            if (current is not null && value is not null && sectionKind != SectionKind.Other)
            {
                current[key] = value;
            }
        }

        string? Get(Dictionary<string, string>? dict, string key) =>
            dict is not null && dict.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
                ? val.Trim()
                : null;

        var primaryModId = Get(firstMod, "modId");
        var depIds = new List<string>();
        string? minecraftVersionRange = null;
        foreach (var dep in dependencies)
        {
            var depId = Get(dep, "modId");
            if (depId is null)
            {
                continue;
            }

            if (depId.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
            {
                minecraftVersionRange ??= Get(dep, "versionRange");
                continue;
            }

            if (depId.Equals("forge", StringComparison.OrdinalIgnoreCase)
                || depId.Equals("neoforge", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isRequired = false;
            if (dep.TryGetValue("mandatory", out var mandatory))
            {
                isRequired = mandatory.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (dep.TryGetValue("type", out var depType))
            {
                isRequired = depType.Equals("required", StringComparison.OrdinalIgnoreCase);
            }

            if (isRequired && !depIds.Contains(depId, StringComparer.OrdinalIgnoreCase))
            {
                depIds.Add(depId);
            }
        }

        return new ModsTomlData(
            ModId: primaryModId,
            DisplayName: Get(firstMod, "displayName"),
            Version: Get(firstMod, "version"),
            Description: Get(firstMod, "description"),
            Authors: Get(firstMod, "authors") ?? Get(firstMod, "credits"),
            DisplayUrl: Get(firstMod, "displayURL") ?? Get(root, "displayURL"),
            IssueTrackerUrl: Get(root, "issueTrackerURL"),
            LogoFile: Get(firstMod, "logoFile") ?? Get(root, "logoFile"),
            License: Get(root, "license"),
            Dependencies: depIds,
            MinecraftVersionRange: minecraftVersionRange);
    }

    /// <summary>解析 <c>META-INF/MANIFEST.MF</c>（支持 RFC 续行折叠）。</summary>
    public static Dictionary<string, string> ParseManifest(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        string? lastKey = null;
        foreach (var raw in lines)
        {
            if (string.IsNullOrEmpty(raw))
            {
                // 只看主段，遇到空行后停止，避免把文件签名摘要混进来
                if (result.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (raw[0] == ' ' && lastKey is not null)
            {
                result[lastKey] += raw[1..];
                continue;
            }

            var colon = raw.IndexOf(':');
            if (colon <= 0)
            {
                lastKey = null;
                continue;
            }

            var key = raw[..colon].Trim();
            var val = raw[(colon + 1)..].Trim();
            if (key.Length > 0)
            {
                result[key] = val;
                lastKey = key;
            }
        }

        return result;
    }

    private static string? ReadTableHeader(string text, ref int pos, out bool isArray)
    {
        isArray = false;
        if (pos >= text.Length || text[pos] != '[')
        {
            return null;
        }

        pos++;
        if (pos < text.Length && text[pos] == '[')
        {
            isArray = true;
            pos++;
        }

        var start = pos;
        while (pos < text.Length && text[pos] != ']' && text[pos] != '\r' && text[pos] != '\n')
        {
            pos++;
        }

        var header = text[start..pos].Trim().Trim('"', '\'');
        if (pos < text.Length && text[pos] == ']')
        {
            pos++;
        }

        if (isArray && pos < text.Length && text[pos] == ']')
        {
            pos++;
        }

        return header.Length > 0 ? header : null;
    }

    private static string ReadKey(string text, ref int pos)
    {
        if (pos < text.Length && text[pos] is '"' or '\'')
        {
            return ReadSingleQuotedOrBasicString(text, ref pos) ?? "";
        }

        var start = pos;
        while (pos < text.Length && (char.IsLetterOrDigit(text[pos]) || text[pos] is '_' or '-' or '.'))
        {
            pos++;
        }

        return text[start..pos].Trim();
    }

    private static string? ReadValue(string text, ref int pos)
    {
        if (pos >= text.Length)
        {
            return null;
        }

        if (Match(text, pos, "\"\"\""))
        {
            return ReadMultilineBasicString(text, ref pos);
        }

        if (Match(text, pos, "'''"))
        {
            return ReadMultilineLiteralString(text, ref pos);
        }

        if (text[pos] == '"' || text[pos] == '\'')
        {
            return ReadSingleQuotedOrBasicString(text, ref pos);
        }

        if (text[pos] == '[')
        {
            return ReadStringArrayAsJoined(text, ref pos);
        }

        var start = pos;
        while (pos < text.Length && text[pos] != '#' && text[pos] != '\r' && text[pos] != '\n')
        {
            pos++;
        }

        return text[start..pos].Trim();
    }

    private static string ReadMultilineBasicString(string text, ref int pos)
    {
        pos += 3;
        if (pos < text.Length && text[pos] == '\r')
        {
            pos++;
        }

        if (pos < text.Length && text[pos] == '\n')
        {
            pos++;
        }

        var sb = new StringBuilder();
        while (pos < text.Length)
        {
            if (Match(text, pos, "\"\"\""))
            {
                pos += 3;
                break;
            }

            if (text[pos] == '\\' && pos + 1 < text.Length)
            {
                pos++;
                if (text[pos] is '\r' or '\n')
                {
                    while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                    {
                        pos++;
                    }

                    continue;
                }

                sb.Append(ReadEscape(text, ref pos));
                continue;
            }

            sb.Append(text[pos++]);
        }

        return sb.ToString();
    }

    private static string ReadMultilineLiteralString(string text, ref int pos)
    {
        pos += 3;
        if (pos < text.Length && text[pos] == '\r')
        {
            pos++;
        }

        if (pos < text.Length && text[pos] == '\n')
        {
            pos++;
        }

        var start = pos;
        var end = text.IndexOf("'''", pos, StringComparison.Ordinal);
        if (end < 0)
        {
            pos = text.Length;
            return text[start..];
        }

        pos = end + 3;
        return text[start..end];
    }

    private static string? ReadSingleQuotedOrBasicString(string text, ref int pos)
    {
        var quote = text[pos++];
        var isBasic = quote == '"';
        var sb = new StringBuilder();

        while (pos < text.Length && text[pos] != quote && text[pos] != '\r' && text[pos] != '\n')
        {
            if (isBasic && text[pos] == '\\' && pos + 1 < text.Length)
            {
                pos++;
                sb.Append(ReadEscape(text, ref pos));
                continue;
            }

            sb.Append(text[pos++]);
        }

        if (pos < text.Length && text[pos] == quote)
        {
            pos++;
        }

        return sb.ToString();
    }

    private static string? ReadStringArrayAsJoined(string text, ref int pos)
    {
        pos++; // '['
        var items = new List<string>();
        var depth = 1;

        while (pos < text.Length && depth > 0)
        {
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length)
            {
                break;
            }

            var ch = text[pos];
            if (ch == ']')
            {
                depth--;
                pos++;
                break;
            }

            if (ch == ',')
            {
                pos++;
                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                var item = ReadSingleQuotedOrBasicString(text, ref pos);
                if (!string.IsNullOrWhiteSpace(item))
                {
                    items.Add(item.Trim());
                }
            }
            else if (ch == '[')
            {
                depth++;
                pos++;
            }
            else
            {
                pos++;
            }
        }

        return items.Count > 0 ? string.Join(", ", items) : null;
    }

    private static string ReadEscape(string text, ref int pos)
    {
        var ch = text[pos++];
        return ch switch
        {
            'n' => "\n",
            'r' => "\r",
            't' => "\t",
            'b' => "\b",
            'f' => "\f",
            '"' => "\"",
            '\\' => "\\",
            'u' when pos + 4 <= text.Length &&
                     int.TryParse(text.AsSpan(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp)
                => AdvanceAndConvert(ref pos, 4, cp),
            'U' when pos + 8 <= text.Length &&
                     int.TryParse(text.AsSpan(pos, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp)
                => AdvanceAndConvert(ref pos, 8, cp),
            _ => ch.ToString(),
        };
    }

    private static string AdvanceAndConvert(ref int pos, int count, int codePoint)
    {
        pos += count;
        return codePoint is >= 0 and <= 0x10FFFF ? char.ConvertFromUtf32(codePoint) : "";
    }

    private static bool Match(string text, int pos, string token) =>
        pos + token.Length <= text.Length
        && string.CompareOrdinal(text, pos, token, 0, token.Length) == 0;

    private static void SkipWhitespaceAndComments(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            if (char.IsWhiteSpace(text[pos]))
            {
                pos++;
                continue;
            }

            if (text[pos] == '#')
            {
                SkipToEndOfLine(text, ref pos);
                continue;
            }

            break;
        }
    }

    private static void SkipInlineWhitespace(string text, ref int pos)
    {
        while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t'))
        {
            pos++;
        }
    }

    private static void SkipToEndOfLine(string text, ref int pos)
    {
        while (pos < text.Length && text[pos] != '\r' && text[pos] != '\n')
        {
            pos++;
        }
    }

    private enum SectionKind
    {
        Root,
        FirstMod,
        Dependency,
        Other,
    }
}
