using System.Text.Json.Nodes;
using Solar.Core.Settings;
using Solar.Mcp.Protocol;

namespace Solar.Mcp.Tools;

public sealed record McpToolRegistration(
    McpToolDefinition Definition,
    McpPermissionLevel RequiredPermission,
    Func<JsonObject, CancellationToken, Task<McpToolCallResult>> Handler);

public interface IMcpToolProvider
{
    IEnumerable<McpToolRegistration> GetTools();
}

/// <summary>JSON Schema 与参数解析辅助方法，让每个工具定义简洁且强校验。</summary>
public static class McpSchema
{
    public static JsonObject Object(
        Dictionary<string, JsonObject>? properties = null,
        params string[] required)
    {
        var propsNode = new JsonObject();
        if (properties is not null)
        {
            foreach (var (k, v) in properties)
            {
                propsNode[k] = v;
            }
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = propsNode,
        };

        if (required.Length > 0)
        {
            var req = new JsonArray();
            foreach (var r in required)
            {
                req.Add(r);
            }

            schema["required"] = req;
        }

        return schema;
    }

    public static JsonObject String(string description, params string[] enumValues)
    {
        var obj = new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
        };
        if (enumValues.Length > 0)
        {
            var arr = new JsonArray();
            foreach (var v in enumValues)
            {
                arr.Add(v);
            }

            obj["enum"] = arr;
        }

        return obj;
    }

    public static JsonObject Integer(string description, int? min = null, int? max = null)
    {
        var obj = new JsonObject
        {
            ["type"] = "integer",
            ["description"] = description,
        };
        if (min.HasValue)
        {
            obj["minimum"] = min.Value;
        }

        if (max.HasValue)
        {
            obj["maximum"] = max.Value;
        }

        return obj;
    }

    public static JsonObject Bool(string description) => new()
    {
        ["type"] = "boolean",
        ["description"] = description,
    };

    public static JsonObject StringArray(string description) => new()
    {
        ["type"] = "array",
        ["description"] = description,
        ["items"] = new JsonObject { ["type"] = "string" },
    };

    public static string? GetString(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var s)
            ? s
            : null;

    public static string RequireString(JsonObject args, string key)
    {
        var value = GetString(args, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"缺少必需参数：{key}");
        }

        return value.Trim();
    }

    public static bool? GetBool(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out var b))
            {
                return b;
            }

            if (val.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    public static int? GetInt(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i))
            {
                return i;
            }

            if (val.TryGetValue<double>(out var d))
            {
                return (int)Math.Round(d);
            }

            if (val.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    public static IReadOnlyList<string> GetStringArray(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node is null)
        {
            return [];
        }

        if (node is JsonArray arr)
        {
            var list = new List<string>();
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s.Trim());
                }
            }

            return list;
        }

        if (node is JsonValue single && single.TryGetValue<string>(out var singleStr) && !string.IsNullOrWhiteSpace(singleStr))
        {
            return [singleStr.Trim()];
        }

        return [];
    }

    public static bool HasKey(JsonObject args, string key) => args.ContainsKey(key);
}
