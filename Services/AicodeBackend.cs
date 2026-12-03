using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Models;
using AiStudioProxy.Proto.Aicode;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;

namespace AiStudioProxy.Services;

/// <summary>
/// Client for Google's Android Studio AICode gRPC service (aicode.py).
/// The service ignores the request's model field and selects the model from
/// the aicode.experience name, so every call injects that config.
/// </summary>
public sealed class AicodeBackend : IDisposable
{
    public const string Endpoint = "https://aicode.googleapis.com";
    public const string DefaultModel = "gemini-3.6-flash";
    public const string DefaultExperience = "chat_agent_mode_flash";
    public const string DefaultDisplayName = "Gemini 3.6 Flash (Android Studio)";

    private const int MaxAccountAttempts = 4;

    public static readonly IReadOnlyDictionary<string, ModelInfo> Models =
        new Dictionary<string, ModelInfo>(StringComparer.Ordinal)
        {
            ["gemini-3.6-flash"] = new(
                "chat_agent_mode_flash",
                "Gemini 3.6 Flash (Android Studio)",
                "Android Studio free tier. Agent mode with thinking enabled."),
            ["gemini-3.5-flash-lite"] = new(
                "chat_agent_mode_flash_lite",
                "Gemini 3.5 Flash Lite (Android Studio)",
                "Android Studio free tier. Fastest and cheapest option.")
        };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["gemini-3-flash-preview"] = DefaultModel,
        ["gemini-3.6-flash-preview"] = DefaultModel,
        ["gemini-3-6-flash"] = DefaultModel,
        ["gemini-3.5-flash"] = DefaultModel,
        ["gemini-flash"] = DefaultModel,
        ["gemini-2.5-flash"] = "gemini-3.5-flash-lite",
        ["gemini-3.5-flash-lite-preview"] = "gemini-3.5-flash-lite"
    };

    // Maps the gRPC status enum onto the HTTP status the OpenAI surface reports. This used to be a
    // dictionary keyed by "INVALID_ARGUMENT"-style names while the lookup built its key with
    // StatusCode.ToString().ToUpperInvariant(), which yields "INVALIDARGUMENT" (no underscore).
    // Ten of the sixteen failure codes — including PERMISSION_DENIED and RESOURCE_EXHAUSTED —
    // therefore fell through to 502, so ShouldRotate() never saw a 403/429 and account rotation
    // silently stopped working. A switch on the enum cannot drift out of sync.
    private static int MapStatus(Grpc.Core.StatusCode code) => code switch
    {
        Grpc.Core.StatusCode.InvalidArgument => 400,
        Grpc.Core.StatusCode.OutOfRange => 400,
        Grpc.Core.StatusCode.FailedPrecondition => 400,
        Grpc.Core.StatusCode.Unauthenticated => 401,
        Grpc.Core.StatusCode.PermissionDenied => 403,
        Grpc.Core.StatusCode.NotFound => 404,
        Grpc.Core.StatusCode.AlreadyExists => 409,
        Grpc.Core.StatusCode.ResourceExhausted => 429,
        Grpc.Core.StatusCode.Cancelled => 499,
        Grpc.Core.StatusCode.Unknown => 500,
        Grpc.Core.StatusCode.Internal => 500,
        Grpc.Core.StatusCode.DataLoss => 500,
        Grpc.Core.StatusCode.Unimplemented => 501,
        Grpc.Core.StatusCode.Unavailable => 502,
        Grpc.Core.StatusCode.DeadlineExceeded => 504,
        _ => 502
    };

    /// <summary>
    /// Canonical upper-snake name for a status code, used as the error's <c>code</c> field so
    /// callers can match on it. Kept aligned with <see cref="EmbeddedStatusName"/>.
    /// </summary>
    private static string StatusName(Grpc.Core.StatusCode code) => code switch
    {
        Grpc.Core.StatusCode.InvalidArgument => "INVALID_ARGUMENT",
        Grpc.Core.StatusCode.OutOfRange => "OUT_OF_RANGE",
        Grpc.Core.StatusCode.FailedPrecondition => "FAILED_PRECONDITION",
        Grpc.Core.StatusCode.Unauthenticated => "UNAUTHENTICATED",
        Grpc.Core.StatusCode.PermissionDenied => "PERMISSION_DENIED",
        Grpc.Core.StatusCode.NotFound => "NOT_FOUND",
        Grpc.Core.StatusCode.AlreadyExists => "ALREADY_EXISTS",
        Grpc.Core.StatusCode.ResourceExhausted => "RESOURCE_EXHAUSTED",
        Grpc.Core.StatusCode.Cancelled => "CANCELLED",
        Grpc.Core.StatusCode.Unknown => "UNKNOWN",
        Grpc.Core.StatusCode.Internal => "INTERNAL",
        Grpc.Core.StatusCode.DataLoss => "DATA_LOSS",
        Grpc.Core.StatusCode.Unimplemented => "UNIMPLEMENTED",
        Grpc.Core.StatusCode.Unavailable => "UNAVAILABLE",
        Grpc.Core.StatusCode.DeadlineExceeded => "DEADLINE_EXCEEDED",
        _ => "UNKNOWN"
    };

    private readonly AccountManagerService _accounts;
    private readonly AppSettingsService _settings;
    private readonly SignatureCache _signatures;
    private GrpcChannel? _channel;
    private string? _channelProxy;

    public AicodeBackend(AccountManagerService accounts, AppSettingsService settings)
    {
        _accounts = accounts;
        _settings = settings;
        _signatures = new SignatureCache(
            Path.Combine(settings.StateDir, "signatures.json"));
    }

    public sealed record ModelInfo(string Experience, string DisplayName, string Description);

    // ------------------------------------------------------------------ models

    public static bool Supports(string? model) => ResolveModel(model) is not null;

    /// <summary>
    /// Instance-level resolver that honours the LegacyAliases setting, so turning the
    /// toggle off rejects the older Gemini names instead of silently rewriting them.
    /// </summary>
    public string? Resolve(string? model) => ResolveModel(model, _settings.Settings.LegacyAliases);

    public static string? ResolveModel(string? model, bool legacyAliases = true)
    {
        var name = (model ?? string.Empty).Trim();
        if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            name = name["models/".Length..];

        if (legacyAliases && Aliases.TryGetValue(name, out var alias)) name = alias;

        return Models.ContainsKey(name) ? name : null;
    }

    public static IReadOnlyList<ModelInfo> ListModels() => Models.Values.ToList();

    public static string ExperienceFor(string? model)
    {
        var requested = string.IsNullOrWhiteSpace(model) ? DefaultModel : model!;
        var resolved = ResolveModel(requested);
        if (resolved is null)
        {
            var served = string.Join(", ", Models.Keys);
            throw new ProxyException(404,
                $"Android Studio serves only {served} (requested {requested}).",
                "not_found_error", "model_not_found");
        }

        return Models[resolved].Experience;
    }

    public string ExperienceOf(string? model)
    {
        var requested = string.IsNullOrWhiteSpace(model) ? DefaultModel : model!;
        var resolved = Resolve(requested);
        if (resolved is null)
        {
            var served = string.Join(", ", Models.Keys);
            throw new ProxyException(404,
                $"Android Studio serves only {served} (requested {requested}).",
                "not_found_error", "model_not_found");
        }

        return Models[resolved].Experience;
    }

    // ----------------------------------------------------------------- channel

    private GrpcChannel Channel
    {
        get
        {
            var proxy = _settings.Settings.UpstreamProxy;
            if (_channel is not null && string.Equals(_channelProxy, proxy, StringComparison.Ordinal))
                return _channel;

            _channel?.Dispose();
            _channelProxy = proxy;

            var handler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
                KeepAlivePingDelay = TimeSpan.FromSeconds(60),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(30),
                ConnectTimeout = TimeSpan.FromSeconds(Math.Max(5, _settings.Settings.ConnectTimeoutSeconds))
            };

            if (!string.IsNullOrWhiteSpace(proxy))
            {
                var scheme = proxy.Split("://", 2)[0].ToLowerInvariant();
                if (scheme is "http" or "https")
                    handler.Proxy = new System.Net.WebProxy(proxy);
            }

            _channel = GrpcChannel.ForAddress(Endpoint, new GrpcChannelOptions
            {
                HttpHandler = handler,
                MaxSendMessageSize = 32 * 1024 * 1024,
                MaxReceiveMessageSize = 32 * 1024 * 1024
            });

            return _channel;
        }
    }

    // ---------------------------------------------------------------- requests

    private GenerateContentRequest BuildRequest(JsonObject body, string? model)
    {
        var payload = (JsonObject)body.DeepClone();
        payload.Remove("model");

        if (payload["contents"] is JsonArray contents)
        {
            foreach (var node in contents)
                if (node is JsonObject content && content["role"] is null)
                    content["role"] = "user";
        }

        if (payload["systemInstruction"] is JsonObject system && system["role"] is null)
            system["role"] = "user";

        _signatures.Apply(payload);

        payload["aicode"] = new JsonObject { ["experience"] = ExperienceOf(model) };

        // Stable per-conversation session id: the backend can then reuse server-side session
        // state (prompt prefix work) across the turns of one conversation, which is what the
        // interactive plugin gets for free. Keyed on the durable parts of the prompt.
        payload["sessionId"] = SessionIdOf(payload);

        var request = new GenerateContentRequest();
        ProtobufJson.Fill(request, payload);
        return request;
    }

    private static string SessionIdOf(JsonObject payload)
    {
        var builder = new System.Text.StringBuilder();
        if (payload["systemInstruction"] is JsonObject si)
            builder.Append(si["parts"]?.ToJsonString() ?? string.Empty);
        if (payload["contents"] is JsonArray contents && contents.Count > 0 &&
            contents[0] is JsonObject first && first["parts"] is JsonArray parts && parts.Count > 0 &&
            parts[0] is { })
            builder.Append(parts[0]!.ToJsonString());

        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(builder.ToString()));
        return "sess-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private async Task<CallContext> PrepareAsync(CancellationToken ct, FailureTrail? trail = null)
    {
        var account = _accounts.PickAvailableAccount();
        if (account is null)
        {
            // Every account is parked/disabled — surface the real rotating failure that got us
            // here (401 refresh rejection, 403 verify-gate) instead of a generic 503.
            throw trail?.AsProxyException() ?? new ProxyException(503,
                "No Google account is available. Add an account or wait for its cooldown to expire.",
                "api_error", "no_accounts");
        }

        var token = await _accounts.GetAccessTokenAsync(account, ct);
        var metadata = new Metadata { { "authorization", "Bearer " + token } };
        return new CallContext(account, metadata);
    }

    private async Task<CallContext> PrepareAsync(GoogleAccount account, CancellationToken ct)
    {
        var token = await _accounts.GetAccessTokenAsync(account, ct);
        var metadata = new Metadata { { "authorization", "Bearer " + token } };
        return new CallContext(account, metadata);
    }

    private sealed record CallContext(GoogleAccount Account, Metadata Metadata);

    /// <summary>
    /// Throws the same <see cref="ProxyException"/> the unary path would produce when no account can
    /// serve a request. Stream callers must invoke this before writing response headers, otherwise the
    /// failure can only be reported inside an already-committed 200 event stream.
    /// </summary>
    public void EnsureAccountAvailable()
    {
        if (_accounts.PickAvailableAccount() is null)
            throw new ProxyException(503,
                "No Google account is available. Add an account or wait for its quota cooldown to expire.",
                "api_error", "no_accounts");
    }

    // ------------------------------------------------------------------- unary

    public sealed record GenerationResult(JsonObject Data, string AccountLabel);

    public async Task<GenerationResult> GenerateAsync(JsonObject body, string? model, CancellationToken ct)
    {
        var request = BuildRequest(body, model);
        var client = new PredictionService.PredictionServiceClient(Channel);

        // One rotation slot per request, before the first attempt. Doing it inside the loop would
        // advance past the account a quota failure had just switched to.
        _accounts.BeginRequest();

        var last = new FailureTrail();

        for (var attempt = 0; attempt < MaxAccountAttempts; attempt++)
        {
            var context = await PrepareAsync(ct, last);

            try
            {
                var response = await client.GenerateContentAsync(request, context.Metadata,
                    deadline: BuildDeadline(ct), cancellationToken: ct);

                var data = ProtobufJson.ToJsonObject(response);
                _signatures.Remember(data);
                return new GenerationResult(data, context.Account.Label);
            }
            catch (RpcException ex)
            {
                var mapped = MapRpcException(ex);
                if (!ShouldRotate(mapped, ex, context.Account, out var retryAfter))
                    throw mapped;

                last.Observe(mapped);
                _accounts.MarkQuotaError(context.Account.Id, retryAfter);
            }
        }

        throw last.AsProxyException();
    }

    /// <summary>
    /// Remembers the most specific rotating failure so the "every account failed" error keeps the
    /// real cause (a 401 refresh rejection, a 403 "Verify your account" gate) instead of a blanket
    /// 429 quota message. Precedence: auth (401) beats permission (403) beats rate-limit (429)
    /// beats anything else, because that is the order a user needs to act on.
    /// </summary>
    private sealed class FailureTrail
    {
        private ProxyException? _auth;      // 401
        private ProxyException? _permission; // 403
        private ProxyException? _quota;     // 429
        private ProxyException? _first;

        public void Observe(ProxyException error)
        {
            _first ??= error;
            switch (error.StatusCode)
            {
                case 401: _auth ??= error; break;
                case 403: _permission ??= error; break;
                case 429: _quota ??= error; break;
            }
        }

        public ProxyException AsProxyException()
        {
            if (_auth is not null) return _auth;
            if (_permission is not null) return _permission;
            if (_quota is not null) return _quota;

            return _first ?? new ProxyException(429,
                "Every saved Google account is out of quota right now.",
                "rate_limit_error", "quota_exhausted");
        }
    }

    // ---------------------------------------------------------------- streaming

    /// <summary>
    /// True when a stream frame carries something the client can actually show: a text part, a
    /// thought part, a functionCall or inline data. Usage-only and finish-only frames do not count.
    /// </summary>
    private static bool HasPayload(JsonObject data)
    {
        if (data["candidates"] is not JsonArray candidates) return false;

        foreach (var candidate in candidates)
        {
            if ((candidate as JsonObject)?["content"] is not JsonObject content) continue;
            if (content["parts"] is not JsonArray parts) continue;

            foreach (var part in parts)
            {
                if (part is not JsonObject po) continue;
                if (po["functionCall"] is not null || po["inlineData"] is not null) return true;
                if (po["text"]?.GetValue<string>() is { Length: > 0 }) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Streams upstream chunks. <paramref name="onAccountSelected"/> fires once the account that
    /// will serve this stream is known, so callers can attribute the request to it instead of
    /// reading a mutable "current account" after the fact.
    /// </summary>
    public async IAsyncEnumerable<JsonObject> StreamAsync(
        JsonObject body,
        string? model,
        Action<string>? onAccountSelected = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var request = BuildRequest(body, model);
        var client = new PredictionService.PredictionServiceClient(Channel);

        // One rotation slot per request, before the first attempt, for the same reason as the unary
        // path: the retry loop below must not consume a second slot after a quota failure.
        _accounts.BeginRequest();

        var last = new FailureTrail();

        for (var attempt = 0; attempt < MaxAccountAttempts; attempt++)
        {
            var context = await PrepareAsync(ct, last);
            onAccountSelected?.Invoke(context.Account.Label);

            AsyncServerStreamingCall<GenerateContentResponse>? call = null;
            try
            {
                call = client.StreamGenerateContent(request, context.Metadata,
                    deadline: BuildDeadline(ct), cancellationToken: ct);
            }
            catch (RpcException ex)
            {
                var mapped = MapRpcException(ex);
                if (!ShouldRotate(mapped, ex, context.Account, out var retryAfter))
                    throw mapped;

                last.Observe(mapped);
                _accounts.MarkQuotaError(context.Account.Id, retryAfter);
                continue;
            }

            var yielded = false;
            var rotate = false;

            using (call)
            {
                while (true)
                {
                    GenerateContentResponse? current = null;
                    Exception? failure = null;

                    try
                    {
                        if (!await call.ResponseStream.MoveNext(ct).ConfigureAwait(false)) break;
                        current = call.ResponseStream.Current;
                    }
                    catch (RpcException ex)
                    {
                        failure = ex;
                    }
                    catch (InvalidOperationException ex) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ex.Message, ex, ct);
                    }

                    if (failure is RpcException rpc)
                    {
                        var mapped = MapRpcException(rpc);

                        // Rotating mid-stream would duplicate already-emitted text.
                        if (yielded || !ShouldRotate(mapped, rpc, context.Account, out var retryAfter))
                            throw mapped;

                        last.Observe(mapped);
                        _accounts.MarkQuotaError(context.Account.Id, retryAfter);
                        rotate = true;
                        break;
                    }

                    if (current is null) break;

                    JsonObject data;
                    try
                    {
                        data = ProtobufJson.ToJsonObject(current);
                    }
                    catch (Exception ex)
                    {
                        throw new ProxyException(502, "Could not decode the upstream response: " + ex.Message,
                            "api_error", "decode_error");
                    }

                    _signatures.Remember(data);

                    // Only a frame carrying real content counts as "already delivered". A
                    // metadata-only frame (usageMetadata, promptFeedback, empty candidate) shows
                    // the client nothing, so a failure right after it can still rotate safely;
                    // treating those as delivery made rotation give up on the first response of a
                    // broken account.
                    if (!yielded && HasPayload(data)) yielded = true;
                    yield return data;
                }
            }

            if (!rotate) yield break;
        }

        throw last.AsProxyException();
    }

    // ------------------------------------------------------------------- quota

    public async Task<List<ModelQuota>> FetchQuotaStatusAsync(CancellationToken ct) =>
        await FetchQuotaStatusAsync(account: null, ct).ConfigureAwait(false);

    /// <summary>
    /// Reports remaining quota for one specific saved account. Passing <c>null</c> uses whatever
    /// account the pool would serve next.
    /// </summary>
    public async Task<List<ModelQuota>> FetchQuotaStatusAsync(GoogleAccount? account, CancellationToken ct)
    {
        var context = account is null
            ? await PrepareAsync(ct)
            : await PrepareAsync(account, ct);

        var client = new PredictionService.PredictionServiceClient(Channel);

        try
        {
            var response = await client.FetchQuotaStatusAsync(new FetchQuotaStatusRequest(),
                context.Metadata, deadline: BuildDeadline(ct, 30), cancellationToken: ct);

            var result = new List<ModelQuota>();

            foreach (var bucket in response.Buckets)
            {
                var modelId = bucket.Model?.ModelId;
                var display = bucket.Model?.DisplayName;

                if (string.IsNullOrWhiteSpace(modelId))
                {
                    modelId = Models.FirstOrDefault(kv => kv.Value.Experience == display).Key
                              ?? (string.IsNullOrWhiteSpace(display) ? "unknown" : display);
                }

                result.Add(new ModelQuota
                {
                    Model = modelId!,
                    DisplayName = string.IsNullOrWhiteSpace(display) ? modelId! : display!,
                    Description = bucket.Model?.Description ?? string.Empty,
                    RemainingFraction = bucket.RemainingFraction,
                    ResetTime = bucket.ResetTime?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow.AddHours(1)
                });
            }

            if (result.Count == 0) return DefaultQuotas();

            result = MergeDuplicateBuckets(result);

            // Feed observed headroom back to the pool so the highest-quota strategy can rank
            // accounts; this response is the only place Android Studio reports it. The smallest
            // bucket wins, otherwise a nearly empty model would be hidden by a full one. The reset
            // time of that same bucket becomes the parking deadline, so a used-up account is not
            // retried before Google actually refills it.
            var worst = result.MinBy(q => q.RemainingFraction)!;
            _accounts.RecordQuotaRemaining(context.Account.Id, worst.RemainingFraction,
                worst.ResetTime);

            return result;
        }
        catch (RpcException ex)
        {
            throw MapRpcException(ex);
        }
    }

    public async Task<JsonObject> FetchConfigAsync(CancellationToken ct)
    {
        var context = await PrepareAsync(ct);
        var client = new ManagementService.ManagementServiceClient(Channel);

        try
        {
            var response = await client.FetchConfigAsync(new FetchConfigRequest(), context.Metadata,
                deadline: BuildDeadline(ct), cancellationToken: ct);
            return ProtobufJson.ToJsonObject(response);
        }
        catch (RpcException ex)
        {
            throw MapRpcException(ex);
        }
    }

    public static List<ModelQuota> DefaultQuotas()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(1);
        return Models.Select(kv => new ModelQuota
        {
            Model = kv.Key,
            DisplayName = kv.Value.DisplayName,
            Description = kv.Value.Description,
            RemainingFraction = 1.0,
            ResetTime = reset
        }).ToList();
    }

    /// <summary>
    /// Google reports the same quota bucket twice — once under the preview id and once under the
    /// stable id — so the raw response shows two rows for one budget. They are folded into the
    /// stable name, keeping the lower fraction and the earlier reset, as the reference GUI does.
    /// </summary>
    private static List<ModelQuota> MergeDuplicateBuckets(List<ModelQuota> buckets)
    {
        var merged = new Dictionary<string, ModelQuota>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var bucket in buckets)
        {
            var key = bucket.Model switch
            {
                "gemini-3-flash-preview" => DefaultModel,
                _ => bucket.Model
            };

            if (merged.TryGetValue(key, out var existing))
            {
                existing.RemainingFraction = Math.Min(existing.RemainingFraction, bucket.RemainingFraction);
                if (bucket.ResetTime < existing.ResetTime) existing.ResetTime = bucket.ResetTime;
                continue;
            }

            bucket.Model = key;
            if (Models.TryGetValue(key, out var info))
                bucket.DisplayName = info.DisplayName;

            merged[key] = bucket;
            order.Add(key);
        }

        return order.Select(k => merged[k]).ToList();
    }

    // ---------------------------------------------------------------- failures

    private DateTime BuildDeadline(CancellationToken ct, double? seconds = null) =>
        DateTime.UtcNow.AddSeconds(seconds ?? Math.Max(30, _settings.Settings.TimeoutSeconds));

    private static bool ShouldRotate(ProxyException error, RpcException rpc, GoogleAccount account,
        out double retryAfter)
    {
        retryAfter = ParseRetryAfter(rpc);

        if (error.StatusCode == 429) return true;
        if (error.StatusCode == 403 && error.ErrorType == "rate_limit_error") return true;
        if (error.Code is "quota_exhausted" or "RESOURCE_EXHAUSTED") return true;

        if (error.StatusCode == 401 || error.StatusCode == 403) return true;

        return false;
    }

    private static double ParseRetryAfter(RpcException rpc)
    {
        if (rpc.Trailers is null) return 0;

        if (rpc.Trailers.Get("retry-after")?.Value is { Length: > 0 } retry &&
            double.TryParse(retry, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            return Math.Max(0, seconds);

        if (rpc.Trailers.Get("grpc-retry-delay")?.Value is { Length: > 0 } grpcRetry &&
            double.TryParse(grpcRetry, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var grpcSeconds))
            return Math.Max(0, grpcSeconds);

        return 0;
    }

    private static ProxyException MapRpcException(RpcException ex)
    {
        var status = StatusName(ex.StatusCode);
        var mapped = MapStatus(ex.StatusCode);

        var detail = string.IsNullOrWhiteSpace(ex.Status.Detail)
            ? $"Android Studio AICode returned {status}."
            : ex.Status.Detail.Trim();

        // When Google's frontend rejects a request before the gRPC layer answers (quota project
        // missing, account throttled, login not eligible for Android Studio) the response carries no
        // grpc-status frame, so Grpc.Net.Client can only report INTERNAL/UNKNOWN with a message like
        // "Bad gRPC response. HTTP status code: 403". Mapped at face value that becomes a 5xx, which
        // is neither rotated nor retried: the caller gets a 502 and the client re-sends the entire
        // prompt, appending a second copy of the answer. Recover the real status from the message.
        if (mapped >= 500 && TryReadEmbeddedStatus(detail, out var embedded))
        {
            mapped = embedded;
            status = EmbeddedStatusName(embedded);
        }

        var errorType = mapped switch
        {
            400 => "invalid_request_error",
            401 => "authentication_error",
            403 => "permission_error",
            404 => "not_found_error",
            429 => "rate_limit_error",
            _ => "api_error"
        };

        if (mapped == 403 && LooksLikeQuotaExhaustion(detail))
        {
            mapped = 429;
            errorType = "rate_limit_error";
        }

        return new ProxyException(mapped, detail, errorType, status);
    }

    /// <summary>
    /// Extracts an HTTP status code from a "Bad gRPC response. HTTP status code: 403" style message,
    /// which is how Grpc.Net.Client surfaces a rejection that never reached the gRPC layer.
    /// </summary>
    private static bool TryReadEmbeddedStatus(string detail, out int status)
    {
        status = 0;

        const string marker = "HTTP status code:";
        var at = detail.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;

        var span = detail.AsSpan(at + marker.Length).TrimStart();
        var length = 0;
        while (length < span.Length && char.IsAsciiDigit(span[length])) length++;
        if (length != 3) return false;

        status = int.Parse(span[..length], System.Globalization.CultureInfo.InvariantCulture);
        return status is >= 400 and <= 599;
    }

    private static string EmbeddedStatusName(int status) => status switch
    {
        400 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        429 => "RESOURCE_EXHAUSTED",
        _ => "UNKNOWN"
    };

    private static bool LooksLikeQuotaExhaustion(string detail)
    {
        var text = detail.ToLowerInvariant();

        if (text.Contains("quota project") || text.Contains("user_project") ||
            text.Contains("quota_project"))
            return false;

        return text.Contains("quota") || text.Contains("resource_exhausted") ||
               text.Contains("rate limit") || text.Contains("exhausted");
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _channel = null;
    }

    // ---------------------------------------------------------- signature cache

    /// <summary>
    /// thoughtSignature round-trip. Gemini 3 backends attach these blobs to model parts;
    /// replaying them on the next turn lets the model skip re-planning, which is a large
    /// thinking-token saving over multi-turn conversations.
    ///
    /// Keys:
    /// - functionCall parts: the upstream call id when present, otherwise a deterministic
    ///   id derived from sha256(name + args) so a cache hit survives even when the backend
    ///   omits ids (previously those calls were lost and re-thought every turn).
    /// - text parts: sha256 of the text itself, so a repeated assistant text part replays
    ///   its signature.
    ///
    /// Parallel calls are the tricky case: when the model emits several functionCall parts in
    /// one turn, Google signs only the FIRST of them and leaves the rest unsigned. Replaying
    /// such a turn with only the first signature present makes Google reject the whole request
    /// with INVALID_ARGUMENT "... missing a thought_signature ... position 2". The fix is to
    /// remember the turn's signature blob and stamp it onto every sibling call of that same
    /// assistant turn, which is what <see cref="Remember"/> does below.
    ///
    /// Persisted under StateDir/signatures.json (24 h TTL, 4096 entries) so a proxy restart
    /// no longer drops every signature mid-session.
    /// </summary>
    private sealed class SignatureCache
    {
        private const double TtlSeconds = 24 * 60 * 60;
        private const int Limit = 4096;

        private readonly string? _persistPath;
        private readonly Dictionary<string, (DateTimeOffset Created, string Signature)> _items =
            new(StringComparer.Ordinal);

        // The proxy serves parallel requests, and every request both reads (Apply) and writes
        // (Remember) this table. Without this gate a concurrent write could corrupt the dictionary
        // mid-read — the kind of race that only shows up as an occasional 502 under load.
        private readonly object _gate = new();

        public SignatureCache(string? persistPath = null)
        {
            _persistPath = persistPath;
            Load();
        }

        public void Remember(JsonObject data)
        {
            if (data["candidates"] is not JsonArray candidates) return;

            lock (_gate)
            {
                var changed = false;
                foreach (var candidate in candidates)
                {
                    if ((candidate as JsonObject)?["content"] is not JsonObject content) continue;
                    if (content["parts"] is not JsonArray parts) continue;

                    // First pass: collect every signed part in this candidate (one model turn).
                    // A turn may sign a text part instead of the first call, so all candidates'
                    // parts are scanned before anything is stamped onto siblings.
                    var signatures = new List<string>();
                    foreach (var part in parts)
                    {
                        if (part is not JsonObject po) continue;
                        if (po["thoughtSignature"]?.GetValue<string>() is { Length: > 0 } signature)
                            signatures.Add(signature);
                    }

                    if (signatures.Count == 0) continue;
                    var turnSignature = signatures[0];

                    foreach (var part in parts)
                    {
                        if (part is not JsonObject po) continue;

                        if (po["functionCall"] is JsonObject call)
                        {
                            var callId = call["id"]?.GetValue<string>();
                            if (string.IsNullOrEmpty(callId))
                            {
                                // Deterministic fallback id; ToolCalls() hands the client the same id,
                                // so the next-turn echo hits this entry.
                                callId = ToolCallId.Deterministic(call);
                            }

                            // Prefer the call's own signature; fall back to the turn's first one so
                            // siblings of a parallel call are covered too.
                            var signature = po["thoughtSignature"]?.GetValue<string>() is { Length: > 0 } own
                                ? own
                                : turnSignature;

                            if (_items.TryAdd(callId, (DateTimeOffset.UtcNow, signature))) changed = true;
                        }
                        else if (po["text"]?.GetValue<string>() is { Length: > 0 } text &&
                                 po["thoughtSignature"]?.GetValue<string>() is { Length: > 0 } textSignature)
                        {
                            var textKey = HashKey("text:" + text);
                            if (_items.TryAdd(textKey, (DateTimeOffset.UtcNow, textSignature))) changed = true;
                        }
                    }
                }

                if (changed) { Trim(); Save(); }
            }
        }

        public void Apply(JsonObject body)
        {
            if (body["contents"] is not JsonArray contents) return;

            lock (_gate)
            {
                var changed = false;
                foreach (var content in contents)
                {
                    if ((content as JsonObject)?["parts"] is not JsonArray parts) continue;

                    foreach (var part in parts)
                    {
                        if (part is not JsonObject po) continue;
                        if (po["thoughtSignature"] is not null) continue;

                        string? key = null;
                        if (po["functionCall"] is JsonObject call)
                        {
                            key = call["id"]?.GetValue<string>();
                            if (string.IsNullOrEmpty(key)) key = ToolCallId.Deterministic(call);
                        }
                        else if (po["text"]?.GetValue<string>() is { Length: > 0 } text)
                        {
                            key = HashKey("text:" + text);
                        }

                        if (key is null || !_items.TryGetValue(key, out var entry)) continue;

                        if (DateTimeOffset.UtcNow - entry.Created > TimeSpan.FromSeconds(TtlSeconds))
                        {
                            _items.Remove(key);
                            changed = true;
                            continue;
                        }

                        po["thoughtSignature"] = entry.Signature;
                    }
                }

                if (changed) Save();
            }
        }

        // Keys for text parts and deterministic call ids come from the shared ToolCallId helper
        // so the response path and this cache always agree.
        private static string HashKey(string raw) => ToolCallId.Hash(raw);

        private void Trim()
        {
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(-TtlSeconds);

            foreach (var key in _items.Where(kv => kv.Value.Created < cutoff).Select(kv => kv.Key).ToList())
                _items.Remove(key);

            if (_items.Count <= Limit) return;

            foreach (var key in _items.OrderBy(kv => kv.Value.Created)
                         .Take(_items.Count - Limit)
                         .Select(kv => kv.Key)
                         .ToList())
                _items.Remove(key);
        }

        private void Load()
        {
            try
            {
                if (_persistPath is null || !File.Exists(_persistPath)) return;
                var json = JsonNode.Parse(File.ReadAllText(_persistPath, System.Text.Encoding.UTF8));
                if (json is not JsonObject obj) return;
                foreach (var (key, value) in obj)
                {
                    if (value is not JsonArray entry || entry.Count < 2) continue;
                    if (entry[0] is not JsonValue createdValue ||
                        !createdValue.TryGetValue<long>(out var created)) continue;
                    if (entry[1] is not JsonValue sigValue ||
                        !sigValue.TryGetValue<string>(out var signature)) continue;
                    _items[key] = (DateTimeOffset.FromUnixTimeSeconds(created), signature);
                }
            }
            catch
            {
                // A corrupt cache is worthless; start clean rather than blocking startup.
            }
        }

        private void Save()
        {
            try
            {
                if (_persistPath is null) return;
                var obj = new JsonObject();
                foreach (var (key, entry) in _items.Take(Limit))
                {
                    obj[key] = new JsonArray(
                        entry.Created.ToUnixTimeSeconds(),
                        entry.Signature);
                }
                var dir = Path.GetDirectoryName(_persistPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var temp = _persistPath + ".tmp";
                File.WriteAllText(temp, obj.ToJsonString(), System.Text.Encoding.UTF8);
                File.Move(temp, _persistPath, overwrite: true);
            }
            catch
            {
                // Persistence is best-effort; the in-memory cache keeps working.
            }
        }
    }
}
