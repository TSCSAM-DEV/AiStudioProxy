using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AiStudioProxy.Services;

/// <summary>
/// Stable identity for upstream function calls that arrive without an id. The signature cache
/// keys the call's thoughtSignature under this id, and the OpenAI-facing tool_calls payload uses
/// the same id so the client's next-turn echo matches the cache. A random id here would
/// orphan the signature and make Google reject the replayed call with INVALID_ARGUMENT
/// ("Function call is missing a thought_signature").
/// </summary>
public static class ToolCallId
{
    public static bool IsSynthetic(string? id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("auto-", StringComparison.Ordinal);

    public static string Deterministic(JsonObject call)
    {
        var raw = (call["name"]?.GetValue<string>() ?? string.Empty) + "\u001f" +
                  (call["args"]?.ToJsonString() ?? string.Empty);
        return "auto-" + Hash(raw);
    }

    public static string Hash(string raw)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }
}
