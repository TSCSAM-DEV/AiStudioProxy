using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiStudioProxy.Services;

/// <summary>
/// OpenAI &lt;-&gt; Gemini translation, ported from the Python reference
/// (aistudio_proxy/convert.py) so behaviour stays identical.
/// </summary>
public static class GeminiConvert
{
    private static readonly HashSet<string> GeminiSchemaTypes = new(StringComparer.Ordinal)
    {
        "string", "number", "integer", "boolean", "array", "object", "null"
    };

    private const int MaxSchemaDepth = 32;

    public static string NewRequestId() =>
        "chatcmpl-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    // ------------------------------------------------------------------ parts

    // Shared client for remote media downloads. Configured per request by ProxyServerService
    // (proxy + timeout), sized well above any practical inline payload.
    private static readonly SemaphoreSlim MediaFetchGate = new(4, 4);

    public static async Task<List<JsonObject>> PartsFromContentAsync(
        JsonNode? content, HttpClient? mediaClient, CancellationToken ct = default)
    {
        var parts = new List<JsonObject>();
        if (content is null) return parts;

        if (content is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (!string.IsNullOrEmpty(text)) parts.Add(new JsonObject { ["text"] = text });
            return parts;
        }

        if (content is not JsonArray array) return parts;

        foreach (var item in array)
        {
            ct.ThrowIfCancellationRequested();

            if (item is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                if (!string.IsNullOrEmpty(s)) parts.Add(new JsonObject { ["text"] = s });
                continue;
            }

            if (item is not JsonObject obj) continue;
            var kind = obj["type"]?.GetValue<string>();

            if (kind is "text" or "input_text")
            {
                if (obj["text"] is JsonValue tv && tv.TryGetValue<string>(out var t) && !string.IsNullOrEmpty(t))
                    parts.Add(new JsonObject { ["text"] = t });
            }
            else if (kind is "image_url" or "input_image")
            {
                var image = obj["image_url"];
                string? url = null;
                if (image is JsonObject io) url = io["url"]?.GetValue<string>();
                else if (image is JsonValue iv) url = iv.GetValue<string>();

                if (string.IsNullOrEmpty(url))
                    throw new ProxyException(400, "image_url.url is required.");

                parts.Add(await InlineFromUrlAsync(url, mediaClient, "image_url", ct));
            }
            else if (kind is "input_audio" && obj["input_audio"] is JsonObject audio)
            {
                var data = audio["data"]?.GetValue<string>();
                var format = audio["format"]?.GetValue<string>() ?? "wav";
                if (string.IsNullOrEmpty(data))
                    throw new ProxyException(400, "input_audio.data (base64) is required.");
                parts.Add(InlinePart("audio/" + format.Trim().ToLowerInvariant(), data));
            }
            else if (kind is "file" or "input_file")
            {
                var file = obj["file"] as JsonObject ?? obj;
                var data = file["file_data"]?.GetValue<string>()
                           ?? file["data"]?.GetValue<string>();
                var filename = file["filename"]?.GetValue<string>();
                var mime = file["mime_type"]?.GetValue<string>()
                           ?? GuessMimeFromFilename(filename)
                           ?? GuessMimeFromDataUrl(data);

                if (string.IsNullOrEmpty(data))
                {
                    if (file["file_id"] is not null)
                        throw new ProxyException(400,
                            "file_id is not supported by this proxy; send file_data (base64) or a data URL instead.");
                    if (file["file_url"]?.GetValue<string>() is { Length: > 0 } fileUrl)
                    {
                        parts.Add(await InlineFromUrlAsync(fileUrl, mediaClient, "file.file_url", ct));
                        continue;
                    }
                    throw new ProxyException(400,
                        "file part needs file_data (base64) or file_url (http/https).");
                }

                parts.Add(InlinePart(mime ?? "application/octet-stream", data));
            }
            else if (kind is not null)
            {
                throw new ProxyException(400,
                    $"Unsupported content part type: '{kind}'. Supported: text, image_url, input_image, input_audio, file, input_file.");
            }
        }
        return parts;
    }

    private static JsonObject InlinePart(string mime, string base64) => new()
    {
        ["inlineData"] = new JsonObject { ["mimeType"] = mime, ["data"] = base64 }
    };

    private static async Task<JsonObject> InlineFromUrlAsync(
        string url, HttpClient? mediaClient, string field, CancellationToken ct)
    {
        if (url.StartsWith("data:", StringComparison.Ordinal))
        {
            var commaIndex = url.IndexOf(',');
            if (commaIndex < 0 || !url.Contains(";base64,", StringComparison.Ordinal) &&
                !url.Contains(":base64,", StringComparison.Ordinal))
                throw new ProxyException(400, $"{field}: malformed data URL.");
            var header = url[..commaIndex];
            var data = url[(commaIndex + 1)..];
            var mime = header.Length > 5 ? header[5..].Split(';')[0] : string.Empty;
            if (string.IsNullOrEmpty(mime)) mime = "application/octet-stream";
            return InlinePart(mime, data);
        }

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new ProxyException(400,
                $"{field}: only data URLs and http(s) URLs are supported (got '{url[..Math.Min(url.Length, 60)]}').");

        if (mediaClient is null)
            throw new ProxyException(400,
                $"{field}: remote media fetching is disabled (FetchRemoteMedia=false). Send a base64 data URL instead.");

        try
        {
            await MediaFetchGate.WaitAsync(ct);
            using var response = await mediaClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var mime = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            return InlinePart(mime, Convert.ToBase64String(bytes));
        }
        catch (ProxyException) { throw; }
        catch (HttpRequestException ex)
        {
            throw new ProxyException(400, $"{field}: could not fetch '{url[..Math.Min(url.Length, 60)]}': {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProxyException(400, $"{field}: timed out fetching '{url[..Math.Min(url.Length, 60)]}'.");
        }
        finally
        {
            MediaFetchGate.Release();
        }
    }

    private static string? GuessMimeFromFilename(string? filename)
    {
        if (string.IsNullOrEmpty(filename)) return null;
        var ext = filename.Contains('.') ? filename[(filename.LastIndexOf('.') + 1)..].ToLowerInvariant() : "";
        return ext switch
        {
            "pdf" => "application/pdf",
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            "gif" => "image/gif",
            "mp3" => "audio/mpeg",
            "wav" => "audio/wav",
            "ogg" => "audio/ogg",
            "mp4" => "video/mp4",
            "webm" => "video/webm",
            "txt" => "text/plain",
            "md" => "text/markdown",
            "csv" => "text/csv",
            "json" => "application/json",
            _ => null
        };
    }

    private static string? GuessMimeFromDataUrl(string? data)
    {
        if (string.IsNullOrEmpty(data) || !data.StartsWith("data:", StringComparison.Ordinal)) return null;
        var end = data.IndexOf(';');
        return end > 5 ? data[5..end] : null;
    }

    private static string TextFromContent(JsonNode? content)
    {
        var sb = new StringBuilder();
        if (content is JsonValue value && value.TryGetValue<string>(out var single)) return single;
        if (content is not JsonArray array) return string.Empty;
        foreach (var item in array)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s)) sb.Append(s);
            else if (item is JsonObject o && o["type"] is not null &&
                     o["text"] is JsonValue tv && tv.TryGetValue<string>(out var t)) sb.Append(t);
        }
        return sb.ToString();
    }

    private static void MergeContent(List<JsonObject> contents, string role, List<JsonObject> parts)
    {
        if (parts.Count == 0) return;
        if (contents.Count > 0 && contents[^1]["role"]?.GetValue<string>() == role)
        {
            var existing = contents[^1]["parts"]!.AsArray();
            foreach (var part in parts) existing.Add(part);
        }
        else
        {
            var arr = new JsonArray();
            foreach (var part in parts) arr.Add(part);
            contents.Add(new JsonObject { ["role"] = role, ["parts"] = arr });
        }
    }

    private static Dictionary<string, string> ToolNameMap(IEnumerable<JsonNode?> messages)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message is not JsonObject mo) continue;
            if (mo["tool_calls"] is not JsonArray calls) continue;
            foreach (var call in calls)
            {
                if (call is not JsonObject co) continue;
                var callId = co["id"]?.GetValue<string>();
                var function = co["function"] as JsonObject;
                var name = function?["name"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(callId) && !string.IsNullOrEmpty(name))
                    names[callId] = name;
            }
        }
        return names;
    }

    private static JsonObject ParseArguments(JsonNode? raw)
    {
        if (raw is JsonObject obj) return (JsonObject)obj.DeepClone();
        if (raw is null) return new JsonObject();

        string? text = raw is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (string.IsNullOrEmpty(text)) return new JsonObject();

        try
        {
            var parsed = JsonNode.Parse(text);
            return parsed is JsonObject po ? po : new JsonObject { ["value"] = parsed?.DeepClone() };
        }
        catch (JsonException)
        {
            throw new ProxyException(400, $"Tool call arguments are not valid JSON: {text[..Math.Min(text.Length, 200)]}");
        }
    }

    private static JsonObject ParseToolResult(JsonNode? content)
    {
        if (content is JsonObject obj) return (JsonObject)obj.DeepClone();
        var text = TextFromContent(content);
        try
        {
            var parsed = JsonNode.Parse(text);
            return parsed is JsonObject po ? po : new JsonObject { ["result"] = parsed?.DeepClone() };
        }
        catch (Exception)
        {
            return new JsonObject { ["result"] = text };
        }
    }

    // --------------------------------------------------------------- messages

    public static async Task<(List<JsonObject> Contents, JsonObject? System)> ConvertMessagesAsync(
        JsonArray messages, HttpClient? mediaClient, CancellationToken ct = default)
    {
        if (messages.Count == 0)
            throw new ProxyException(400, "messages must be a non-empty array.");

        var names = ToolNameMap(messages);
        var contents = new List<JsonObject>();
        var systemParts = new List<JsonObject>();

        foreach (var node in messages)
        {
            if (node is not JsonObject message)
                throw new ProxyException(400, "Each message must be an object.");

            var role = message["role"]?.GetValue<string>();
            var content = message["content"];

            switch (role)
            {
                case "system":
                case "developer":
                    systemParts.AddRange(await PartsFromContentAsync(content, mediaClient, ct));
                    continue;

                case "user":
                    MergeContent(contents, "user", await PartsFromContentAsync(content, mediaClient, ct));
                    continue;

                case "assistant":
                {
                    var parts = await PartsFromContentAsync(content, mediaClient, ct);
                    if (message["tool_calls"] is JsonArray calls)
                    {
                        foreach (var call in calls)
                        {
                            if (call is not JsonObject co) continue;
                            var function = co["function"] as JsonObject;
                            var name = function?["name"]?.GetValue<string>();
                            if (string.IsNullOrEmpty(name))
                                throw new ProxyException(400, "assistant.tool_calls[].function.name is required.");

                            var functionCall = new JsonObject
                            {
                                // The declaration went upstream under SafeToolName(name); the echoed
                                // call must use the same form or Google treats it as an undeclared
                                // function and rejects the turn (thought_signature mismatch).
                                ["name"] = SafeToolName(name),
                                ["args"] = ParseArguments(function?["arguments"])
                            };
                            var callId = co["id"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(callId)) functionCall["id"] = callId;
                            parts.Add(new JsonObject { ["functionCall"] = functionCall });
                        }
                    }
                    MergeContent(contents, "model", parts);
                    continue;
                }

                case "tool":
                {
                    var callId = message["tool_call_id"]?.GetValue<string>();
                    string? name = null;
                    if (!string.IsNullOrEmpty(callId)) names.TryGetValue(callId, out name);
                    name ??= message["name"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(name))
                        throw new ProxyException(400,
                            "tool message needs a tool_call_id that matches an earlier assistant tool call.");

                    var functionResponse = new JsonObject
                    {
                        // Same sanitization as the declaration and the echoed call.
                        ["name"] = SafeToolName(name),
                        ["response"] = ParseToolResult(content)
                    };
                    if (!string.IsNullOrEmpty(callId)) functionResponse["id"] = callId;

                    MergeContent(contents, "user", new List<JsonObject>
                    {
                        new() { ["functionResponse"] = functionResponse }
                    });
                    continue;
                }

                default:
                    throw new ProxyException(400, $"Unsupported message role: {role}");
            }
        }

        if (contents.Count == 0)
            throw new ProxyException(400, "No user/assistant content was provided.");

        // Google rejects a request whose conversation ends on a plain model turn ("Requests
        // ending with a model turn are not supported"). That happens whenever a client retries
        // after an aborted generation: the assistant message it already received is the last
        // entry. Append a minimal user nudge so the model continues instead of failing.
        // A trailing turn that still has unanswered functionCalls is left alone — that history
        // is genuinely malformed and a nudge would just hide the client's missing tool results.
        if (contents[^1]["role"]?.GetValue<string>() == "model" &&
            !HasPendingToolCalls(contents[^1]["parts"] as JsonArray))
        {
            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = "Continue." })
            });
        }

        JsonObject? system = null;
        if (systemParts.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var part in systemParts) arr.Add(part);
            system = new JsonObject { ["parts"] = arr };
        }
        return (contents, system);
    }

    // Synchronous alias for callers that only handle text (no media fetch needed).
    public static (List<JsonObject> Contents, JsonObject? System) ConvertMessages(JsonArray messages) =>
        ConvertMessagesAsync(messages, null, CancellationToken.None).GetAwaiter().GetResult();

    private static bool HasPendingToolCalls(JsonArray? parts)
    {
        if (parts is null) return false;
        foreach (var part in parts)
            if (part is JsonObject po && po["functionCall"] is not null) return true;
        return false;
    }

    // ----------------------------------------------------------------- schema

    private static Dictionary<string, JsonObject> CollectSchemaDefinitions(JsonNode? value)
    {
        var definitions = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var key in new[] { "$defs", "definitions" })
                    {
                        if (obj[key] is not JsonObject block) continue;
                        foreach (var (name, schema) in block)
                            if (schema is JsonObject so) definitions.TryAdd(name, so);
                    }
                    foreach (var (_, child) in obj) Walk(child);
                    break;
                case JsonArray arr:
                    foreach (var child in arr) Walk(child);
                    break;
            }
        }

        Walk(value);
        return definitions;
    }

    private static JsonObject? ResolveSchemaRef(JsonNode? root, Dictionary<string, JsonObject> definitions, string reference)
    {
        if (reference.StartsWith("#/", StringComparison.Ordinal))
        {
            JsonNode? node = root;
            foreach (var raw in reference[2..].Split('/'))
            {
                var token = raw.Replace("~1", "/").Replace("~0", "~");
                if (node is JsonObject obj && obj.ContainsKey(token)) node = obj[token];
                else if (node is JsonArray arr && int.TryParse(token, out var index) && index >= 0 && index < arr.Count) node = arr[index];
                else return null;
            }
            if (node is JsonObject result) return result;
        }

        var name = reference.Contains('/') ? reference[(reference.LastIndexOf('/') + 1)..] : reference;
        name = name.Replace("~1", "/").Replace("~0", "~");
        return definitions.TryGetValue(name, out var found) ? found : null;
    }

    private static JsonObject MergeSchema(JsonObject baseSchema, JsonObject extra)
    {
        var merged = (JsonObject)baseSchema.DeepClone();
        foreach (var (key, value) in extra)
        {
            switch (key)
            {
                case "properties":
                {
                    var properties = merged["properties"] as JsonObject ?? new JsonObject();
                    properties = (JsonObject)properties.DeepClone();
                    if (value is JsonObject vo)
                        foreach (var (k, v) in vo) properties[k] = v?.DeepClone();
                    merged["properties"] = properties;
                    break;
                }
                case "required":
                {
                    var required = new JsonArray();
                    if (merged["required"] is JsonArray existing)
                        foreach (var item in existing) required.Add(item?.DeepClone());
                    if (value is JsonArray items)
                        foreach (var item in items)
                        {
                            var text = item?.GetValue<string>();
                            if (text is null) continue;
                            if (!required.Any(r => r?.GetValue<string>() == text))
                                required.Add(text);
                        }
                    merged["required"] = required;
                    break;
                }
                default:
                    merged[key] = value?.DeepClone();
                    break;
            }
        }
        return merged;
    }

    public static JsonObject CleanSchema(
        JsonNode? value,
        JsonNode? root = null,
        Dictionary<string, JsonObject>? definitions = null,
        int depth = 0,
        List<string>? activeRefs = null)
    {
        if (depth > MaxSchemaDepth || value is not JsonObject obj) return new JsonObject();
        root ??= obj;
        definitions ??= CollectSchemaDefinitions(root);
        activeRefs ??= new List<string>();

        var reference = obj["$ref"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(reference))
        {
            if (activeRefs.Contains(reference))
            {
                var cycle = ResolveSchemaRef(root, definitions, reference);
                var rawType = cycle?["type"]?.GetValue<string>();
                if (rawType is not null && GeminiSchemaTypes.Contains(rawType))
                    return new JsonObject { ["type"] = rawType };
                return new JsonObject();
            }

            var resolved = ResolveSchemaRef(root, definitions, reference);
            if (resolved is not null)
            {
                var siblings = new JsonObject();
                foreach (var (k, v) in obj)
                    if (k != "$ref") siblings[k] = v?.DeepClone();

                var nextRefs = new List<string>(activeRefs) { reference };
                return CleanSchema(MergeSchema(resolved, siblings), root, definitions, depth + 1, nextRefs);
            }

            var stripped = new JsonObject();
            foreach (var (k, v) in obj)
                if (k != "$ref") stripped[k] = v?.DeepClone();
            obj = stripped;
        }

        var cleaned = new JsonObject();

        if (obj["allOf"] is JsonArray allOf)
        {
            foreach (var item in allOf)
            {
                if (item is not JsonObject) continue;
                var merged = MergeSchema(cleaned, CleanSchema(item, root, definitions, depth + 1, activeRefs));
                cleaned = merged;
            }
        }

        var typeNode = obj["type"];
        if (typeNode is JsonValue tv && tv.TryGetValue<string>(out var singleType))
        {
            if (GeminiSchemaTypes.Contains(singleType)) cleaned["type"] = singleType;
        }
        else if (typeNode is JsonArray typeArray)
        {
            var types = typeArray
                .Select(t => t is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .Where(t => t is not null && GeminiSchemaTypes.Contains(t))
                .Select(t => t!)
                .ToList();

            if (types.Contains("null"))
            {
                types.RemoveAll(t => t == "null");
                cleaned["nullable"] = true;
            }

            if (types.Count == 1)
            {
                cleaned["type"] = types[0];
            }
            else if (types.Count > 1)
            {
                var anyOf = new JsonArray();
                foreach (var t in types) anyOf.Add(new JsonObject { ["type"] = t });
                cleaned["anyOf"] = anyOf;
            }
        }

        if (obj["properties"] is JsonObject properties)
        {
            var target = cleaned["properties"] as JsonObject ?? new JsonObject();
            foreach (var (name, schema) in properties)
                target[name] = CleanSchema(schema, root, definitions, depth + 1, activeRefs);
            cleaned["properties"] = target;
        }

        if (obj["required"] is JsonArray required)
        {
            var current = cleaned["required"] as JsonArray ?? new JsonArray();
            foreach (var item in required)
            {
                var text = item?.GetValue<string>();
                if (text is null) continue;
                if (!current.Any(r => r?.GetValue<string>() == text)) current.Add(text);
            }
            cleaned["required"] = current;
        }

        if (obj["items"] is JsonObject items)
        {
            cleaned["items"] = CleanSchema(items, root, definitions, depth + 1, activeRefs);
        }
        else if (obj["items"] is JsonArray itemArray)
        {
            var variants = itemArray
                .Where(i => i is JsonObject)
                .Select(i => CleanSchema(i, root, definitions, depth + 1, activeRefs))
                .Where(v => v.Count > 0)
                .ToList();

            if (variants.Count == 1)
            {
                cleaned["items"] = variants[0];
            }
            else if (variants.Count > 1)
            {
                var anyOf = new JsonArray();
                foreach (var v in variants) anyOf.Add(v);
                cleaned["items"] = new JsonObject { ["anyOf"] = anyOf };
            }
        }

        foreach (var source in new[] { "anyOf", "oneOf" })
        {
            if (obj[source] is not JsonArray branch) continue;

            var variants = branch
                .Where(i => i is JsonObject)
                .Select(i => CleanSchema(i, root, definitions, depth + 1, activeRefs))
                .Where(v => v.Count > 0)
                .ToList();

            var nullable = variants.Any(v => v.Count == 1 && v["type"]?.GetValue<string>() == "null");
            if (nullable)
            {
                variants.RemoveAll(v => v.Count == 1 && v["type"]?.GetValue<string>() == "null");
                cleaned["nullable"] = true;
            }

            if (variants.Count == 0) continue;

            if (variants.Count == 1)
            {
                cleaned = MergeSchema(cleaned, variants[0]);
            }
            else
            {
                var target = cleaned["anyOf"] as JsonArray ?? new JsonArray();
                foreach (var v in variants) target.Add(v);
                cleaned["anyOf"] = target;
            }
        }

        if (obj["const"] is JsonValue cv && cv.TryGetValue<string>(out var constValue) && cleaned["enum"] is null)
            cleaned["enum"] = new JsonArray(constValue);

        if (obj["enum"] is JsonArray enumValues)
        {
            var values = new JsonArray();
            foreach (var item in enumValues)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) values.Add(s);
            if (values.Count > 0) cleaned["enum"] = values;
        }

        if (cleaned["enum"] is not null && cleaned["type"] is null && cleaned["anyOf"] is null)
            cleaned["type"] = "string";

        foreach (var key in new[] { "title", "description", "pattern", "format" })
        {
            if (obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                cleaned[key] = s;
        }

        if (obj["nullable"] is JsonValue nv && nv.TryGetValue<bool>(out var nullableFlag))
            cleaned["nullable"] = nullableFlag;

        foreach (var key in new[] { "minimum", "maximum" })
        {
            if (obj[key] is JsonValue v && v.TryGetValue<double>(out var number))
                cleaned[key] = number;
        }

        foreach (var (key, target) in new[] { ("exclusiveMinimum", "minimum"), ("exclusiveMaximum", "maximum") })
        {
            if (obj[key] is JsonValue v && v.TryGetValue<double>(out var number) && cleaned[target] is null)
                cleaned[target] = number;
        }

        foreach (var key in new[] { "minLength", "maxLength", "minItems", "maxItems", "minProperties", "maxProperties" })
        {
            if (obj[key] is JsonValue v && v.TryGetValue<int>(out var number) && number >= 0)
                cleaned[key] = number;
        }

        foreach (var key in new[] { "default", "example" })
        {
            if (obj[key] is not null) cleaned[key] = obj[key]!.DeepClone();
        }

        if (obj["propertyOrdering"] is JsonArray ordering)
        {
            var order = new JsonArray();
            foreach (var item in ordering)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) order.Add(s);
            if (order.Count > 0) cleaned["propertyOrdering"] = order;
        }

        if (cleaned["type"] is null && cleaned["anyOf"] is null)
        {
            if (cleaned["properties"] is not null || cleaned["required"] is not null) cleaned["type"] = "object";
            else if (cleaned["items"] is not null) cleaned["type"] = "array";
        }

        return cleaned;
    }

    // OpenAI clients express thinking depth as reasoning_effort (minimal/low/medium/high).
    // Mapping it onto Google's ThinkingLevel lets one proxy serve agents that ask for less
    // thinking per request instead of forcing a single global budget.
    private static string? ThinkingLevelFrom(JsonObject data)
    {
        var effort = data["reasoning_effort"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(effort)) return null;

        return effort.Trim().ToLowerInvariant() switch
        {
            "minimal" or "none" => "MINIMAL",
            "low" => "LOW",
            "medium" => "MEDIUM",
            "high" => "HIGH",
            _ => null
        };
    }

    public static JsonArray? ConvertTools(JsonNode? tools, bool rawSchemas = true)
    {
        if (tools is not JsonArray array || array.Count == 0) return null;

        var declarations = new JsonArray();
        foreach (var tool in array)
        {
            if (tool is not JsonObject to) continue;
            if (to["type"]?.GetValue<string>() != "function") continue;

            var function = to["function"] as JsonObject;
            var name = function?["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(name))
                throw new ProxyException(400, "tools[].function.name is required.");

            var parameters = function?["parameters"] as JsonObject
                             ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };

            // Two schema paths:
            // - raw (default): the client's JSON Schema goes upstream verbatim via the
            //   FunctionDeclaration.parameters_json_schema field (google.protobuf.Value), so
            //   $defs/$ref/oneOf survive 1:1. This is what keeps MCP-scale tool lists compact.
            // - cleaned (legacy): the restricted Schema message path via CleanSchema, kept as a
            //   fallback behind the RawToolSchemas setting.
            var declaration = new JsonObject { ["name"] = SafeToolName(name) };
            var description = function?["description"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(description)) declaration["description"] = description;

            if (rawSchemas)
            {
                declaration["parametersJsonSchema"] = parameters.DeepClone();
            }
            else
            {
                declaration["parameters"] = CleanSchema(parameters);
            }

            declarations.Add(declaration);
        }

        if (declarations.Count == 0) return null;
        return new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
    }

    // Google rejects function names outside [a-zA-Z0-9_.-]; the OpenAI protocol is looser.
    // The sanitizer maps offending names to a safe form and remembers the reverse mapping so
    // tool calls coming back can be translated to the original name the client expects.
    // ConcurrentDictionary: a proxy serves parallel requests, and a plain Dictionary corrupted by
    // two simultaneous declares would throw or spin. The map is process-wide on purpose — a
    // given safe name always restores to the same client spelling, so a shared table is correct
    // and collision resolution stays deterministic across requests.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string>
        ToolNameRestore = new(StringComparer.Ordinal);

    private const int ToolNameRestoreLimit = 4096;

    private static string SafeToolName(string name)
    {
        // Even an already-safe name goes through the map: without that registration a different
        // client name that sanitizes to the same text could claim the reverse mapping, and the
        // safe name would later be handed back to the client as the other tool's spelling.
        var needsRewrite = name.Length > 64 ||
                           !System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-zA-Z0-9_.-]+$");

        var safe = name;
        if (needsRewrite)
        {
            var chars = name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'
                ? c : '_').ToArray();
            safe = new string(chars);
            if (safe.Length > 64) safe = safe[..64];
        }

        // Collisions between different originals mapping to the same safe form are resolved by
        // appending a short hash suffix derived from the original name. The suffix is deterministic,
        // so calling this again for the same name returns the same result; an exact re-registration
        // is a no-op.
        if (ToolNameRestore.TryGetValue(safe, out var taken) && taken != name)
        {
            var suffix = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(name)))[..6].ToLowerInvariant();
            safe = (safe[..Math.Min(safe.Length, 57)]) + "_" + suffix;
        }

        // A pathological client could stream endless unique tool names; keep the table bounded.
        if (ToolNameRestore.Count >= ToolNameRestoreLimit && !ToolNameRestore.ContainsKey(safe))
            return safe;

        ToolNameRestore[safe] = name;
        return safe;
    }

    public static string RestoreToolName(string name) =>
        ToolNameRestore.TryGetValue(name, out var original) ? original : name;

    public static JsonObject? ConvertToolChoice(JsonNode? toolChoice, bool hasTools)
    {
        if (!hasTools) return null;

        var config = new JsonObject();
        if (toolChoice is null)
        {
            config["mode"] = "AUTO";
        }
        else if (toolChoice is JsonValue value && value.TryGetValue<string>(out var mode))
        {
            switch (mode)
            {
                case "auto": config["mode"] = "AUTO"; break;
                case "none": config["mode"] = "NONE"; break;
                case "required": config["mode"] = "ANY"; break;
                default: throw new ProxyException(400, "Unsupported tool_choice value.");
            }
        }
        else if (toolChoice is JsonObject obj)
        {
            var name = (obj["function"] as JsonObject)?["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(name))
                throw new ProxyException(400, "Invalid tool_choice object.");
            config["mode"] = "ANY";
            config["allowedFunctionNames"] = new JsonArray(name);
        }
        else
        {
            throw new ProxyException(400, "Unsupported tool_choice value.");
        }

        return new JsonObject { ["functionCallingConfig"] = config };
    }

    // ------------------------------------------------------------------- body

    public static async Task<JsonObject> BuildGeminiBodyAsync(
        JsonObject data, bool rawSchemas = true, HttpClient? mediaClient = null,
        CancellationToken ct = default, string? thinkingLevel = null, bool includeThoughts = false)
    {
        var messages = data["messages"] as JsonArray ?? new JsonArray();
        var (contents, system) = await ConvertMessagesAsync(messages, mediaClient, ct);

        var generation = new JsonObject();

        void CopyFloat(string source, string target)
        {
            if (data[source] is JsonValue v && v.TryGetValue<double>(out var number))
                generation[target] = number;
        }

        CopyFloat("temperature", "temperature");
        CopyFloat("top_p", "topP");
        CopyFloat("presence_penalty", "presencePenalty");
        CopyFloat("frequency_penalty", "frequencyPenalty");

        if (data["seed"] is JsonValue seedValue && seedValue.TryGetValue<int>(out var seed))
            generation["seed"] = seed;

        int? maxTokens = null;
        if (data["max_completion_tokens"] is JsonValue mct && mct.TryGetValue<int>(out var mctValue)) maxTokens = mctValue;
        else if (data["max_tokens"] is JsonValue mt && mt.TryGetValue<int>(out var mtValue)) maxTokens = mtValue;
        if (maxTokens is > 0) generation["maxOutputTokens"] = maxTokens.Value;

        if (data["stop"] is JsonValue stopValue && stopValue.TryGetValue<string>(out var stopText) && !string.IsNullOrEmpty(stopText))
        {
            generation["stopSequences"] = new JsonArray(stopText);
        }
        else if (data["stop"] is JsonArray stopArray && stopArray.Count > 0)
        {
            var sequences = new JsonArray();
            foreach (var item in stopArray)
                if (item is not null) sequences.Add(item.ToString());
            if (sequences.Count > 0) generation["stopSequences"] = sequences;
        }

        if (data["n"] is JsonValue nValue && nValue.TryGetValue<int>(out var n) && n > 1)
        {
            if (n > 8) throw new ProxyException(400, "n cannot be greater than 8.");
            generation["candidateCount"] = n;
        }

        if (data["response_format"] is JsonObject responseFormat)
        {
            var kind = responseFormat["type"]?.GetValue<string>();
            if (kind == "json_object")
            {
                generation["responseMimeType"] = "application/json";
            }
            else if (kind == "json_schema")
            {
                var schema = (responseFormat["json_schema"] as JsonObject)?["schema"];
                if (schema is JsonObject schemaObject)
                {
                    generation["responseMimeType"] = "application/json";
                    generation["responseJsonSchema"] = schemaObject.DeepClone();
                }
            }
        }

        var extra = data["extra_body"] as JsonObject ?? new JsonObject();
        if (extra["generationConfig"] is JsonObject extraGeneration)
        {
            foreach (var (key, value) in extraGeneration)
                generation[key] = value?.DeepClone();
        }

        // Thinking budget. Android Studio's agent experiences default to HIGH, which spends
        // 100-250 thinking tokens on even a one-word answer; an agent client replays the whole
        // history at every step, so that is paid again each turn. A per-request value (from
        // reasoning_effort, below) wins over the app setting, and an explicit thinkingConfig
        // supplied through extra_body wins over both.
        var explicitThinking = generation["thinkingConfig"] as JsonObject;
        var requestedLevel = ThinkingLevelFrom(data) ?? thinkingLevel;
        if (explicitThinking is null && (!string.IsNullOrEmpty(requestedLevel) || includeThoughts))
        {
            var thinking = new JsonObject();
            if (!string.IsNullOrEmpty(requestedLevel)) thinking["thinkingLevel"] = requestedLevel;
            if (includeThoughts) thinking["includeThoughts"] = true;
            if (thinking.Count > 0) generation["thinkingConfig"] = thinking;
        }

        var tools = ConvertTools(data["tools"], rawSchemas);
        if (extra["tools"] is JsonArray extraTools)
        {
            tools ??= new JsonArray();
            foreach (var tool in extraTools) tools.Add(tool?.DeepClone());
        }
        // An unset tool_choice means the model decides; the proto's UNSPECIFIED mode already
        // behaves that way, so the explicit AUTO object is only needed for real constraints.
        var toolConfig = data["tool_choice"] is null
            ? null
            : ConvertToolChoice(data["tool_choice"], tools is not null && tools.Count > 0);

        var body = new JsonObject();
        foreach (var (key, value) in extra)
        {
            if (key is "generationConfig" or "tools") continue;
            body[key] = value?.DeepClone();
        }

        var contentsArray = new JsonArray();
        foreach (var item in contents) contentsArray.Add(item);
        body["contents"] = contentsArray;

        if (system is not null) body["systemInstruction"] = system;
        if (generation.Count > 0) body["generationConfig"] = generation;
        if (tools is not null) body["tools"] = tools;
        if (toolConfig is not null) body["toolConfig"] = toolConfig;

        return body;
    }

    // Synchronous text-only variant kept for tests and the /chat convenience path.
    public static JsonObject BuildGeminiBody(JsonObject data, bool rawSchemas = true) =>
        BuildGeminiBodyAsync(data, rawSchemas).GetAwaiter().GetResult();

    // --------------------------------------------------------------- response

    public static string ExtractText(JsonObject data)
    {
        var builder = new StringBuilder();
        if (data["candidates"] is not JsonArray candidates) return string.Empty;

        foreach (var candidate in candidates)
        {
            if (candidate is not JsonObject co) continue;
            if (co["content"] is not JsonObject content) continue;
            if (content["parts"] is not JsonArray parts) continue;

            foreach (var part in parts)
            {
                if (part is not JsonObject po) continue;
                if (po["thought"] is JsonValue thought && thought.TryGetValue<bool>(out var isThought) && isThought) continue;
                var text = po["text"]?.GetValue<string>();
                if (text is not null) builder.Append(text);
            }
        }
        return builder.ToString();
    }

    public static string? PromptBlockReason(JsonObject data)
    {
        if (data["promptFeedback"] is not JsonObject feedback) return null;
        var reason = feedback["blockReason"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(reason)) return reason;
        return feedback["blockReasonMessage"]?.GetValue<string>();
    }

    public static JsonArray ToolCalls(JsonArray parts)
    {
        var calls = new JsonArray();
        foreach (var part in parts)
        {
            if (part is not JsonObject po) continue;
            if (po["functionCall"] is not JsonObject call) continue;

            var name = call["name"]?.GetValue<string>() ?? "tool";
            var args = call["args"]?.DeepClone() ?? new JsonObject();

            // The id handed to the client MUST match what the signature cache keyed: an id-less
            // upstream call gets the deterministic name+args id, so the next-turn echo replays
            // its thoughtSignature instead of Google rejecting the turn with INVALID_ARGUMENT.
            var callId = call["id"]?.GetValue<string>() is { Length: > 0 } id
                ? id
                : ToolCallId.Deterministic(call);

            calls.Add(new JsonObject
            {
                ["id"] = callId,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    // Names were sanitized before going upstream (SafeToolName); restore the
                    // client's original spelling here.
                    ["name"] = RestoreToolName(name),
                    ["arguments"] = args.ToJsonString()
                }
            });
        }
        return calls;
    }

    public static string MapFinishReason(string? reason, bool hasToolCalls)
    {
        if (hasToolCalls) return "tool_calls";
        return reason switch
        {
            null or "" => "stop",
            "STOP" => "stop",
            "MAX_TOKENS" => "length",
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY" => "content_filter",
            _ => "stop"
        };
    }

    /// <summary>
    /// Google reports a broken tool call through the finish reason, not through an error: the
    /// response simply ends with no text and no functionCall. Mapping that to <c>stop</c> told the
    /// client "the model finished normally", so an agent that had asked for a file write reported
    /// success while nothing had happened. These two reasons must surface as an upstream failure.
    /// </summary>
    public static bool IsBrokenToolCall(string? reason) =>
        reason is "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL";

    public static JsonObject? UsageFrom(JsonObject data)
    {
        if (data["usageMetadata"] is not JsonObject usage) return null;

        static int Count(JsonObject source, string key) =>
            source[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

        var result = new JsonObject
        {
            ["prompt_tokens"] = Count(usage, "promptTokenCount"),
            ["completion_tokens"] = Count(usage, "candidatesTokenCount"),
            ["total_tokens"] = Count(usage, "totalTokenCount")
        };

        var thoughts = Count(usage, "thoughtsTokenCount");
        if (thoughts > 0)
            result["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = thoughts };

        return result;
    }

    public static JsonObject OpenAiResponse(JsonObject data, string model, string requestId)
    {
        var block = PromptBlockReason(data);
        if (block is not null && data["candidates"] is not JsonArray { Count: > 0 })
            throw new ProxyException(400, $"Prompt was blocked by Google safety filters ({block}).",
                errorType: "content_filter", code: "content_filter");

        if (data["candidates"] is not JsonArray candidates || candidates.Count == 0)
            throw new ProxyException(502, "Google returned no response candidates.", errorType: "api_error");

        var choices = new JsonArray();
        var index = 0;
        foreach (var candidate in candidates)
        {
            if (candidate is not JsonObject co) continue;

            var finishReason = co["finishReason"]?.GetValue<string>();
            if (IsBrokenToolCall(finishReason))
                throw new ProxyException(502,
                    $"Google rejected the model's tool call ({finishReason}); retry the turn.",
                    "api_error", "malformed_tool_call");

            var parts = (co["content"] as JsonObject)?["parts"] as JsonArray ?? new JsonArray();
            var text = string.Concat(parts
                .OfType<JsonObject>()
                .Where(p => p["thought"] is not JsonValue v || !v.TryGetValue<bool>(out var t) || !t)
                .Select(p => p["text"]?.GetValue<string>() ?? string.Empty));

            var calls = ToolCalls(parts);
            var message = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = text.Length > 0 ? text : (calls.Count > 0 ? null : string.Empty)
            };
            if (calls.Count > 0) message["tool_calls"] = calls;

            choices.Add(new JsonObject
            {
                ["index"] = co["index"] is JsonValue iv && iv.TryGetValue<int>(out var ci) ? ci : index,
                ["message"] = message,
                ["finish_reason"] = MapFinishReason(co["finishReason"]?.GetValue<string>(), calls.Count > 0)
            });
            index++;
        }

        return new JsonObject
        {
            ["id"] = requestId,
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = model,
            ["choices"] = choices,
            ["usage"] = UsageFrom(data)
        };
    }

    // --------------------------------------------------------------- streaming

    public sealed class OpenAiStreamTranslator
    {
        private readonly string _model;
        private readonly string _id;
        private readonly long _created;
        private readonly bool _includeUsage;
        private bool _sentRole;
        private bool _sentFinish;
        private int _toolIndex;
        private JsonObject? _usage;
        private bool _sawToolCall;

        public OpenAiStreamTranslator(string model, string requestId, bool includeUsage)
        {
            _model = model;
            _id = requestId;
            _created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _includeUsage = includeUsage;
        }

        private JsonObject Chunk(JsonObject delta, string? finishReason = null, int choiceIndex = 0)
        {
            return new JsonObject
            {
                ["id"] = _id,
                ["object"] = "chat.completion.chunk",
                ["created"] = _created,
                ["model"] = _model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = choiceIndex,
                    ["delta"] = delta,
                    ["finish_reason"] = finishReason
                })
            };
        }

        public List<JsonObject> Feed(JsonObject data)
        {
            var chunks = new List<JsonObject>();

            var usage = UsageFrom(data);
            if (usage is not null) _usage = usage;

            var block = PromptBlockReason(data);
            if (block is not null && data["candidates"] is not JsonArray { Count: > 0 })
                throw new ProxyException(400, $"Prompt was blocked by Google safety filters ({block}).",
                    errorType: "content_filter", code: "content_filter");

            if (!_sentRole)
            {
                chunks.Add(Chunk(new JsonObject { ["role"] = "assistant" }));
                _sentRole = true;
            }

            if (data["candidates"] is JsonArray candidates)
            {
                foreach (var candidate in candidates)
                {
                    if (candidate is not JsonObject co) continue;
                    // Honour the candidate's own index so streaming with n>1 keeps choices apart
                    // instead of collapsing everything into choice 0.
                    var choiceIndex = co["index"] is JsonValue iv && iv.TryGetValue<int>(out var ci) ? ci : 0;
                    var parts = (co["content"] as JsonObject)?["parts"] as JsonArray ?? new JsonArray();

                    var reasoning = string.Concat(parts
                        .OfType<JsonObject>()
                        .Where(p => p["thought"] is JsonValue th && th.TryGetValue<bool>(out var isThought) && isThought)
                        .Select(p => p["text"]?.GetValue<string>() ?? string.Empty));

                    var text = string.Concat(parts
                        .OfType<JsonObject>()
                        .Where(p => p["thought"] is not JsonValue v || !v.TryGetValue<bool>(out var t) || !t)
                        .Select(p => p["text"]?.GetValue<string>() ?? string.Empty));

                    // Reasoning deltas ride along as the DeepSeek-style extension field; OpenAI
                    // clients ignore unknown delta fields, agent clients render them.
                    if (reasoning.Length > 0)
                        chunks.Add(Chunk(new JsonObject { ["reasoning_content"] = reasoning }, choiceIndex: choiceIndex));

                    if (text.Length > 0)
                        chunks.Add(Chunk(new JsonObject { ["content"] = text }, choiceIndex: choiceIndex));

                    foreach (var call in ToolCalls(parts))
                    {
                        _sawToolCall = true;
                        // ToolCalls() attached each call to its own array; a JsonNode can only
                        // have one parent, so the chunk array needs a fresh copy.
                        var callClone = call is JsonObject cco ? (JsonObject)cco.DeepClone() : new JsonObject();
                        callClone["index"] = _toolIndex;
                        _toolIndex++;
                        chunks.Add(Chunk(new JsonObject { ["tool_calls"] = new JsonArray(callClone) }, choiceIndex: choiceIndex));
                    }

                    var reason = co["finishReason"]?.GetValue<string>();
                    if (IsBrokenToolCall(reason))
                        throw new ProxyException(502,
                            $"Google rejected the model's tool call ({reason}); retry the turn.",
                            "api_error", "malformed_tool_call");

                    if (!string.IsNullOrEmpty(reason) && !_sentFinish)
                    {
                        _sentFinish = true;
                        chunks.Add(Chunk(new JsonObject(), MapFinishReason(reason, _sawToolCall), choiceIndex));
                    }
                }
            }

            return chunks;
        }

        public List<JsonObject> Finish()
        {
            var chunks = new List<JsonObject>();
            if (!_sentRole)
            {
                chunks.Add(Chunk(new JsonObject { ["role"] = "assistant" }));
                _sentRole = true;
            }
            if (!_sentFinish)
            {
                _sentFinish = true;
                chunks.Add(Chunk(new JsonObject(), _sawToolCall ? "tool_calls" : "stop"));
            }
            if (_includeUsage && _usage is not null)
            {
                chunks.Add(new JsonObject
                {
                    ["id"] = _id,
                    ["object"] = "chat.completion.chunk",
                    ["created"] = _created,
                    ["model"] = _model,
                    ["choices"] = new JsonArray(),
                    ["usage"] = _usage.DeepClone()
                });
            }
            return chunks;
        }
    }

    // ------------------------------------------------------------------ models

    public static string NormalizeModel(string? requested, bool legacyAliases = true)
    {
        var name = (requested ?? string.Empty).Trim();
        if (name.StartsWith("models/", StringComparison.Ordinal)) name = name["models/".Length..];

        if (legacyAliases)
        {
            name = name switch
            {
                "gemini-1.5-pro-latest" => "gemini-pro-latest",
                "gemini-1.5-pro" => "gemini-pro-latest",
                "gemini-1.5-flash-latest" => "gemini-flash-latest",
                "gemini-1.5-flash" => "gemini-flash-latest",
                "gemini-1.5-flash-8b-latest" => "gemini-flash-lite-latest",
                "gemini-1.5-flash-8b" => "gemini-flash-lite-latest",
                _ => name
            };
        }

        if (string.IsNullOrEmpty(name) || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$"))
            throw new ProxyException(400, $"Invalid model name: '{name}'");

        return name;
    }

    public static JsonObject Sse(JsonNode payload) =>
        new() { ["__sse"] = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) };
}

/// <summary>An error that maps to an HTTP status on the proxy surface.</summary>
public sealed class ProxyException : Exception
{
    public ProxyException(int statusCode, string message, string errorType = "invalid_request_error",
        string? code = null, string? retryAfter = null) : base(message)
    {
        StatusCode = statusCode;
        ErrorType = errorType;
        Code = code;
        RetryAfter = retryAfter;
    }

    public int StatusCode { get; }
    public string ErrorType { get; }
    public string? Code { get; }
    public string? RetryAfter { get; }

    public JsonObject ToPayload() => new()
    {
        ["error"] = new JsonObject
        {
            ["message"] = Message,
            ["type"] = ErrorType,
            ["code"] = Code
        }
    };
}
