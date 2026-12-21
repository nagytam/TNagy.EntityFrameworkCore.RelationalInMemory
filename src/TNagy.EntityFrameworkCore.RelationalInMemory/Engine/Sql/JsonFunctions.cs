using System.Text.Json.Nodes;
using TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>
/// The JSON functions beyond the SQL/JSON query functions: validation, modification (JSON_MODIFY, and the MySQL
/// JSON_SET, JSON_INSERT, JSON_REPLACE and JSON_REMOVE), extraction and inspection, and RFC 7396 merge patches.
/// Paths are the lax SQL/JSON paths that <see cref="ScalarFunctions"/> reads.
/// </summary>
internal static class JsonFunctions
{
    private enum Write
    {
        /// <summary>Creates the member or element when it is missing, and replaces it when it is present (JSON_SET, JSON_MODIFY).</summary>
        Set,

        /// <summary>Creates the member or element only when it is missing (JSON_INSERT).</summary>
        Insert,

        /// <summary>Replaces the member or element only when it is present (JSON_REPLACE).</summary>
        Replace,
    }

    public static bool TryInvoke(string name, object?[] args, out object? result)
    {
        result = null;
        switch (name.ToUpperInvariant())
        {
            case "ISJSON":
                ScalarFunctions.Arity(name, args, 1, 2);
                result = args[0] is null ? null : ScalarFunctions.Bool(IsJson(args[0]!));
                return true;

            case "JSON_MODIFY":
                ScalarFunctions.Arity(name, args, 3, 3);
                // SQL Server: a NULL value removes the member.
                result = args[0] is null ? null : Modify(args[0]!, [(args[1]!, args[2], Write.Set, true)]);
                return true;

            case "JSON_SET":
            case "JSON_INSERT":
            case "JSON_REPLACE":
            {
                ScalarFunctions.Arity(name, args, 3, int.MaxValue);
                var mode = name.ToUpperInvariant() switch
                {
                    "JSON_INSERT" => Write.Insert,
                    "JSON_REPLACE" => Write.Replace,
                    _ => Write.Set,
                };
                if (args[0] is null)
                {
                    return true;
                }

                if (args.Length % 2 == 0)
                {
                    throw ScalarFunctions.Invalid($"{name} takes a document and then path and value pairs.");
                }

                var edits = new List<(object Path, object? Value, Write Mode, bool RemoveOnNull)>();
                for (var i = 1; i + 1 < args.Length; i += 2)
                {
                    edits.Add((args[i]!, args[i + 1], mode, false));
                }

                result = Modify(args[0]!, edits);
                return true;
            }

            case "JSON_REMOVE":
            {
                ScalarFunctions.Arity(name, args, 2, int.MaxValue);
                if (args[0] is null)
                {
                    return true;
                }

                var edits = args.Skip(1).Select(p => ((object)p!, (object?)null, Write.Replace, true)).ToList();
                result = Modify(args[0]!, edits, removing: true);
                return true;
            }

            case "JSON_EXTRACT":
            {
                ScalarFunctions.Arity(name, args, 2, int.MaxValue);
                if (args[0] is null || args.Skip(1).Any(p => p is null))
                {
                    return true;
                }

                var root = ScalarFunctions.JsonRoot(args[0]!);
                var found = args.Skip(1)
                    .Select(p => ScalarFunctions.JsonNavigate(root, ScalarFunctions.JsonPath(ScalarFunctions.S(p!))))
                    .Where(n => n is not null)
                    .Select(n => (JsonNode)n!)
                    .ToList();
                if (found.Count == 0)
                {
                    return true;
                }

                // One path gives its value; several paths give an array of the values found.
                result = args.Length == 2
                    ? found[0].ToJsonString()
                    : new JsonArray(found.Select(n => JsonNode.Parse(n.ToJsonString())).ToArray()).ToJsonString();
                return true;
            }

            case "JSON_LENGTH":
            {
                ScalarFunctions.Arity(name, args, 1, 2);
                if (args[0] is null)
                {
                    return true;
                }

                var node = Target(args);
                if (node.Found)
                {
                    result = node.Node switch
                    {
                        JsonArray array => (long)array.Count,
                        JsonObject obj => (long)obj.Count,
                        _ => 1L,
                    };
                }

                return true;
            }

            case "JSON_KEYS":
            {
                ScalarFunctions.Arity(name, args, 1, 2);
                if (args[0] is null)
                {
                    return true;
                }

                var node = Target(args);
                if (node.Node is JsonObject obj)
                {
                    result = new JsonArray(obj.Select(kv => (JsonNode)JsonValue.Create(kv.Key)!).ToArray()).ToJsonString();
                }

                return true;
            }

            case "JSON_CONTAINS":
            {
                ScalarFunctions.Arity(name, args, 2, 3);
                if (args[0] is null || args[1] is null)
                {
                    return true;
                }

                var target = args.Length == 3
                    ? Target([args[0], args[2]]).Node
                    : ScalarFunctions.JsonRoot(args[0]!);
                var candidate = ScalarFunctions.JsonRoot(args[1]!);
                result = ScalarFunctions.Bool(JsonValues.Contains(target, candidate));
                return true;
            }

            case "JSON_MERGE_PATCH":
            {
                ScalarFunctions.Arity(name, args, 2, int.MaxValue);
                if (args.Any(a => a is null))
                {
                    return true;
                }

                JsonNode? merged = ScalarFunctions.JsonRoot(args[0]!);
                for (var i = 1; i < args.Length; i++)
                {
                    merged = MergePatch(merged, ScalarFunctions.JsonRoot(args[i]!));
                }

                result = merged?.ToJsonString() ?? "null";
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>True when the value is text that parses as one JSON value.</summary>
    private static bool IsJson(object value)
    {
        if (value is not string text)
        {
            return false;
        }

        try
        {
            JsonNode.Parse(text);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>The node at the path given as the second argument, or the whole document when there is none.</summary>
    private static (JsonNode? Node, bool Found) Target(object?[] args)
    {
        var root = ScalarFunctions.JsonRoot(args[0]!);
        if (args.Length < 2 || args[1] is null)
        {
            return (root, true);
        }

        var node = ScalarFunctions.JsonNavigate(root, ScalarFunctions.JsonPath(ScalarFunctions.S(args[1])));
        return (node, node is not null);
    }

    /// <summary>
    /// Applies the edits in order to a fresh parse of the document. A missing parent of the path is left alone, so the edit
    /// does nothing; a NULL value removes the member when <c>removeOnNull</c> is set.
    /// </summary>
    private static string Modify(object document, List<(object Path, object? Value, Write Mode, bool RemoveOnNull)> edits, bool removing = false)
    {
        var root = ScalarFunctions.JsonRoot(document);
        foreach (var (path, value, mode, removeOnNull) in edits)
        {
            var segments = ScalarFunctions.JsonPath(ScalarFunctions.S(path));
            if (segments.Count == 0)
            {
                throw ScalarFunctions.Invalid("The root of a JSON document cannot be replaced by a path edit.");
            }

            var parent = ScalarFunctions.JsonNavigate(root, segments.Take(segments.Count - 1).ToList());
            if (parent is null)
            {
                continue;
            }

            var last = segments[^1];
            if (removing || (removeOnNull && value is null))
            {
                Remove(parent, last);
                continue;
            }

            var exists = Exists(parent, last);
            if ((mode == Write.Insert && exists) || (mode == Write.Replace && !exists))
            {
                continue;
            }

            var replacement = ScalarFunctions.ToJsonNode(value);
            if (parent is JsonObject obj && last is string key)
            {
                obj[key] = replacement;
            }
            else if (parent is JsonArray array && last is long index)
            {
                var position = index < 0 ? array.Count + index : index;
                if (position >= 0 && position < array.Count)
                {
                    array[(int)position] = replacement;
                }
                else if (position == array.Count)
                {
                    array.Add(replacement);
                }
            }
        }

        return root?.ToJsonString() ?? "null";
    }

    private static bool Exists(JsonNode parent, object key) => key switch
    {
        string name when parent is JsonObject obj => obj.ContainsKey(name),
        long index when parent is JsonArray array => index < array.Count && index >= -array.Count,
        _ => false,
    };

    private static void Remove(JsonNode parent, object key)
    {
        switch (key)
        {
            case string name when parent is JsonObject obj:
                obj.Remove(name);
                break;

            case long index when parent is JsonArray array:
                var position = index < 0 ? array.Count + index : index;
                if (position >= 0 && position < array.Count)
                {
                    array.RemoveAt((int)position);
                }

                break;
        }
    }

    /// <summary>RFC 7396: an object patch merges into the target, a null member removes it, and any other patch replaces it.</summary>
    private static JsonNode? MergePatch(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject patchObject)
        {
            return patch is null ? null : JsonNode.Parse(patch.ToJsonString());
        }

        var result = target is JsonObject targetObject
            ? JsonNode.Parse(targetObject.ToJsonString())!.AsObject()
            : new JsonObject();
        foreach (var (key, value) in patchObject)
        {
            if (value is null)
            {
                result.Remove(key);
            }
            else
            {
                var current = result.ContainsKey(key) ? result[key] : null;
                result[key] = MergePatch(current, value);
            }
        }

        return result;
    }
}
