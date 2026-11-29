using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;

namespace AiStudioProxy.Services;

/// <summary>
/// Dynamic Gemini-style JSON &lt;-&gt; protobuf bridging, mirroring fill_message()
/// and message_to_dict() from the Python reference.
/// </summary>
public static class ProtobufJson
{
    private static readonly HashSet<string> JsonValueTypes = new(StringComparer.Ordinal)
    {
        "google.protobuf.Struct",
        "google.protobuf.Value",
        "google.protobuf.ListValue"
    };

    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithFormatDefaultValues(false));
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    // ------------------------------------------------------------------ write

    public static void Fill(IMessage message, JsonObject data)
    {
        if (data.Count == 0) return;
        var descriptor = message.Descriptor;

        foreach (var (key, node) in data)
        {
            if (node is null) continue;

            var field = FindField(descriptor, key);
            if (field is null) continue;

            var target = message.GetType().GetProperty(field.PropertyName(),
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            if (field.IsRepeated)
            {
                if (field.IsMap)
                {
                    FillMap(message, field, node);
                    continue;
                }

                if (target?.GetValue(message) is IList list)
                {
                    if (node is not JsonArray array) continue;
                    foreach (var item in array)
                    {
                        if (item is null) continue;
                        list.Add(ConvertValue(field, item, message));
                    }
                }
                continue;
            }

            var value = ConvertValue(field, node, message);
            if (value is null) continue;

            try { target?.SetValue(message, value); }
            catch (ArgumentException) { /* mismatched JSON type: ignore like the reference */ }
        }
    }

    private static void FillMap(IMessage message, FieldDescriptor field, JsonNode node)
    {
        if (node is not JsonObject obj) return;

        var mapField = field.MessageType.Fields.InFieldNumberOrder().FirstOrDefault();
        if (mapField is null) return;

        var entryType = field.MessageType;
        var valueField = entryType.Fields.InFieldNumberOrder().Skip(1).FirstOrDefault();
        if (valueField is null) return;

        var mapProperty = message.GetType().GetProperty(field.PropertyName(),
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        if (mapProperty?.GetValue(message) is not IDictionary map) return;

        var keyType = entryType.Fields.InFieldNumberOrder()[0];

        foreach (var (rawKey, rawValue) in obj)
        {
            if (rawValue is null) continue;

            object mapKey = keyType.FieldType switch
            {
                FieldType.String => rawKey,
                FieldType.Int32 or FieldType.SInt32 or FieldType.SFixed32 => int.Parse(rawKey, CultureInfo.InvariantCulture),
                FieldType.Int64 or FieldType.SInt64 or FieldType.SFixed64 => long.Parse(rawKey, CultureInfo.InvariantCulture),
                FieldType.UInt32 or FieldType.Fixed32 => uint.Parse(rawKey, CultureInfo.InvariantCulture),
                FieldType.UInt64 or FieldType.Fixed64 => ulong.Parse(rawKey, CultureInfo.InvariantCulture),
                FieldType.Bool => bool.Parse(rawKey),
                _ => rawKey
            };

            object? mapValue;
            if (valueField.FieldType == FieldType.Message)
            {
                var instance = NewMessage(valueField.MessageType);
                if (instance is null) continue;
                if (IsJsonValueType(valueField.MessageType))
                {
                    if (instance is Value v) ParseInto(v, rawValue);
                }
                else if (rawValue is JsonObject vo)
                {
                    Fill(instance, vo);
                }
                mapValue = instance;
            }
            else
            {
                mapValue = ConvertScalar(valueField, rawValue);
            }

            if (mapValue is not null) map[mapKey] = mapValue;
        }
    }

    private static object? ConvertValue(FieldDescriptor field, JsonNode node, IMessage parent)
    {
        switch (field.FieldType)
        {
            case FieldType.Message:
            {
                var instance = NewMessage(field.MessageType);
                if (instance is null) return null;

                if (IsJsonValueType(field.MessageType))
                {
                    if (instance is Value value) ParseInto(value, node);
                    return instance;
                }

                if (node is JsonObject obj) Fill(instance, obj);
                return instance;
            }

            case FieldType.Enum:
            {
                if (node is JsonValue ev && ev.TryGetValue<string>(out var name))
                {
                    var enumValue = field.EnumType.FindValueByName(name.ToUpperInvariant());
                    if (enumValue is not null) return enumValue.Number;
                    var camel = field.EnumType.FindValueByNumber(0);
                    return camel?.Number ?? 0;
                }
                if (node is JsonValue nv && nv.TryGetValue<int>(out var number)) return number;
                return null;
            }

            case FieldType.Bytes:
            {
                if (node is JsonValue bv && bv.TryGetValue<string>(out var base64))
                {
                    try { return ByteString.CopyFrom(Convert.FromBase64String(base64)); }
                    catch (FormatException) { return null; }
                }
                return null;
            }

            case FieldType.Bool:
                return node is JsonValue boolValue && boolValue.TryGetValue<bool>(out var flag) ? flag : null;

            case FieldType.Double:
                return node is JsonValue dv && dv.TryGetValue<double>(out var d) ? d : null;

            case FieldType.Float:
                return node is JsonValue fv && fv.TryGetValue<float>(out var f) ? f
                    : node is JsonValue fd && fd.TryGetValue<double>(out var dd) ? (float)dd : null;

            case FieldType.Int32 or FieldType.SInt32 or FieldType.SFixed32:
                return node is JsonValue i32 && i32.TryGetValue<int>(out var i) ? i : null;

            case FieldType.Int64 or FieldType.SInt64 or FieldType.SFixed64:
                return node is JsonValue i64 && i64.TryGetValue<long>(out var l) ? l : null;

            case FieldType.UInt32 or FieldType.Fixed32:
                return node is JsonValue u32 && u32.TryGetValue<uint>(out var u) ? u : null;

            case FieldType.UInt64 or FieldType.Fixed64:
                return node is JsonValue u64 && u64.TryGetValue<ulong>(out var ul) ? ul : null;

            case FieldType.String:
                if (node is JsonValue sv && sv.TryGetValue<string>(out var s)) return s;
                if (node is JsonValue raw) return raw.ToJsonString();
                return null;

            default:
                return null;
        }
    }

    private static object? ConvertScalar(FieldDescriptor field, JsonNode node) => field.FieldType switch
    {
        FieldType.String => node is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : node.ToString(),
        FieldType.Bool => node is JsonValue bv && bv.TryGetValue<bool>(out var b) ? b : null,
        FieldType.Int32 => node is JsonValue i32 && i32.TryGetValue<int>(out var i) ? i : null,
        FieldType.Int64 => node is JsonValue i64 && i64.TryGetValue<long>(out var l) ? l : null,
        FieldType.Double => node is JsonValue dv && dv.TryGetValue<double>(out var d) ? d : null,
        FieldType.Float => node is JsonValue fv && fv.TryGetValue<float>(out var f) ? f : null,
        _ => null
    };

    private static IMessage? NewMessage(MessageDescriptor descriptor)
    {
        var type = descriptor.ClrType;
        if (type is null) return null;
        try { return (IMessage?)Activator.CreateInstance(type); }
        catch { return null; }
    }

    private static void ParseInto(Value target, JsonNode node)
    {
        var json = node.ToJsonString();
        var parsed = Parser.Parse<Value>(json);
        target.MergeFrom(parsed);
    }

    private static bool IsJsonValueType(MessageDescriptor descriptor) =>
        JsonValueTypes.Contains(descriptor.FullName);

    private static FieldDescriptor? FindField(MessageDescriptor descriptor, string key)
    {
        var field = descriptor.FindFieldByName(key);
        if (field is not null) return field;

        foreach (var candidate in descriptor.Fields.InDeclarationOrder())
        {
            if (string.Equals(candidate.JsonName, key, StringComparison.Ordinal)) return candidate;
        }
        return null;
    }

    private static string PropertyName(this FieldDescriptor field) => field.CSharpName();

    private static string CSharpName(this FieldDescriptor field)
    {
        var name = field.Name;
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var builder = new System.Text.StringBuilder();
        foreach (var part in parts)
            builder.Append(char.ToUpperInvariant(part[0])).Append(part[1..]);
        return builder.ToString();
    }

    // ------------------------------------------------------------------- read

    public static JsonObject ToJsonObject(IMessage message)
    {
        var json = Formatter.Format(message);
        return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
    }

    public static string ToJson(IMessage message) => Formatter.Format(message);
}
