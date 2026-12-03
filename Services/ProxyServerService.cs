using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiStudioProxy.Services;

/// <summary>
/// Embedded Kestrel proxy exposing the OpenAI-compatible surface from
/// aistudio_proxy/app.py: /health, /v1/models, /v1/quota, /v1/accounts,
/// /chat and /v1/chat/completions (streaming included).
/// </summary>
public sealed class ProxyServerService : IDisposable
{
    private const double StreamKeepaliveSeconds = 15.0;
    private const int MaxLogEntries = 2000;

    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private readonly AppSettingsService _settings;
    private readonly AccountManagerService _accounts;
    private readonly AicodeBackend _backend;
    private readonly ConcurrentQueue<ProxyLogEntry> _logs = new();

    // Fetches remote media referenced by image_url/file_url parts. Recreated when the
    // upstream proxy setting changes so requests follow the same egress as the gRPC channel.
    private HttpClient? _mediaClient;
    private string? _mediaClientProxy;

    private IHost? _app;
    private CancellationTokenSource? _lifetime;

    // Per-account quota buckets, keyed by account id. The Accounts page renders these on each
    // card, so the result of a /v1/quota read (or a background refresh) is kept here instead of
    // being thrown away after the HTTP response.
    private readonly ConcurrentDictionary<string, QuotaSnapshot> _quotaByAccount =
        new(StringComparer.Ordinal);

    public sealed record QuotaSnapshot(
        IReadOnlyList<ModelQuota> Buckets,
        DateTimeOffset FetchedAt,
        string? Error);

    public ProxyServerService(AppSettingsService settings, AccountManagerService accounts)
    {
        _settings = settings;
        _accounts = accounts;
        _backend = new AicodeBackend(accounts, settings);
    }

    private HttpClient? MediaClient
    {
        get
        {
            if (!_settings.Settings.FetchRemoteMedia) return null;
            var proxy = _settings.Settings.UpstreamProxy;
            if (_mediaClient is not null && string.Equals(_mediaClientProxy, proxy, StringComparison.Ordinal))
                return _mediaClient;

            _mediaClient?.Dispose();
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 4,
                MaxResponseHeadersLength = 64,
                ConnectTimeout = TimeSpan.FromSeconds(30)
            };
            if (!string.IsNullOrWhiteSpace(proxy) && proxy.Split("://", 2)[0].ToLowerInvariant() is "http" or "https")
                handler.Proxy = new System.Net.WebProxy(proxy);
            _mediaClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            _mediaClientProxy = proxy;
            return _mediaClient;
        }
    }

    public event Action<ProxyLogEntry>? LogEntryAdded;
    public event Action<bool>? RunningChanged;

    /// <summary>
    /// Raised whenever a per-account quota snapshot changes. Handlers must marshal to the UI
    /// thread themselves; this fires from whichever thread completed the gRPC read.
    /// </summary>
    public event Action? QuotaChanged;

    public bool IsRunning => _app is not null;

    public string? BaseUrl { get; private set; }

    public string ProxyToken { get; private set; } = string.Empty;

    public IReadOnlyList<ProxyLogEntry> Snapshot => _logs.ToArray();

    // ------------------------------------------------------------------ startup

    public string PrepareToken(bool rotate = false)
    {
        ProxyToken = _settings.GetOrCreateProxyToken(rotate);
        return ProxyToken;
    }

    public async Task StartAsync()
    {
        if (_app is not null) return;

        var host = _settings.Settings.Host;
        var port = _settings.Settings.Port;

        if (string.IsNullOrWhiteSpace(ProxyToken)) PrepareToken();

        _lifetime = new CancellationTokenSource();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            if (System.Net.IPAddress.TryParse(host, out var address))
                options.Listen(address, port);
            else
                options.ListenLocalhost(port);
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            if (await AuthorizeAsync(context)) await next();
        });

        app.MapGet("/health", () => Results.Json(new { status = "ok", service = "aistudio-proxy" }));
        app.MapGet("/v1/models", HandleModelsAsync);
        app.MapGet("/v1/models/{**modelId}", HandleSingleModelAsync);
        app.MapGet("/v1/quota", HandleQuotaAsync);
        app.MapGet("/v1/accounts", HandleAccountsAsync);
        app.MapPost("/chat", HandleAgentChatAsync);
        app.MapPost("/v1/chat/completions", HandleChatCompletionsAsync);

        app.MapFallback(context => WriteErrorAsync(context, 404,
            "Unknown endpoint. See /health, /v1/models and /v1/chat/completions.",
            "invalid_request_error", "not_found"));

        await app.StartAsync(_lifetime.Token);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        BaseUrl = addresses?.Addresses.FirstOrDefault() ?? $"http://{host}:{port}";

        _app = app;
        RunningChanged?.Invoke(true);
        AddLog("GET", "/health", 200, "-", "-", Stopwatch.StartNew(), 0);
    }

    public async Task StopAsync()
    {
        var app = _app;
        if (app is null) return;

        _app = null;

        try { await app.StopAsync(TimeSpan.FromSeconds(5)); } catch { }
        try { app.Dispose(); } catch { }

        _lifetime?.Dispose();
        _lifetime = null;

        BaseUrl = null;
        RunningChanged?.Invoke(false);
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    // --------------------------------------------------------------------- auth

    private async Task<bool> AuthorizeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;

        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase) || path.Length == 0)
            return true;

        string? supplied = context.Request.Headers["x-api-key"].FirstOrDefault();

        var authorization = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrEmpty(authorization))
        {
            var space = authorization.IndexOf(' ');
            if (space > 0 && authorization[..space].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                supplied = authorization[(space + 1)..].Trim();
        }

        var expected = ProxyToken;
        var accepted = !string.IsNullOrEmpty(supplied) && !string.IsNullOrEmpty(expected) &&
                       System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                           Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));

        if (accepted) return true;

        context.Response.Headers.WWWAuthenticate = "Bearer";
        await WriteErrorAsync(context, 401, "Invalid or missing proxy token.",
            "authentication_error", "invalid_api_key");
        return false;
    }

    // ------------------------------------------------------------------- routes

    private static Task HandleModelsAsync(HttpContext context)
    {
        var data = new JsonArray();

        foreach (var (id, info) in AicodeBackend.Models)
        {
            data.Add(new JsonObject
            {
                ["id"] = id,
                ["object"] = "model",
                ["created"] = 0,
                ["owned_by"] = "google",
                ["description"] = info.Description
            });
        }

        return WriteJsonAsync(context, 200, new JsonObject
        {
            ["object"] = "list",
            ["data"] = data
        });
    }

    private Task HandleSingleModelAsync(HttpContext context, string modelId)
    {
        var requested = Uri.UnescapeDataString(modelId);
        var resolved = _backend.Resolve(requested);

        if (resolved is null)
        {
            var served = string.Join(", ", AicodeBackend.Models.Keys);
            return WriteErrorAsync(context, 404,
                $"Model '{requested}' is not served. Available: {served}.",
                "not_found_error", "model_not_found");
        }

        return WriteJsonAsync(context, 200, new JsonObject
        {
            ["id"] = resolved,
            ["object"] = "model",
            ["created"] = 0,
            ["owned_by"] = "google",
            ["description"] = AicodeBackend.Models[resolved].Description
        });
    }

    private async Task HandleQuotaAsync(HttpContext context)
    {
        var accounts = new JsonArray();

        foreach (var state in _accounts.AccountStates())
        {
            var account = _accounts.Accounts.FirstOrDefault(a => a.Id == state.Id);

            var entry = new JsonObject
            {
                ["id"] = state.Id,
                ["account"] = state.Label,
                ["backend"] = state.Backend,
                ["serving"] = state.Serving
            };

            if (account is null)
            {
                entry["error"] = "Account is no longer registered.";
                accounts.Add(entry);
                continue;
            }

            var snapshot = await ReadQuotaAsync(account, context.RequestAborted);

            if (snapshot.Error is not null)
            {
                entry["buckets"] = new JsonArray();
                entry["error"] = snapshot.Error;
                accounts.Add(entry);
                continue;
            }

            var array = new JsonArray();

            foreach (var bucket in snapshot.Buckets)
            {
                array.Add(new JsonObject
                {
                    ["model"] = bucket.Model,
                    ["display_name"] = bucket.DisplayName,
                    ["remaining_fraction"] = Math.Round(bucket.RemainingFraction, 4),
                    ["reset_time"] = bucket.ResetTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["quota_type"] = "REQUESTS"
                });
            }

            entry["buckets"] = array;
            entry["error"] = null;
            accounts.Add(entry);
        }

        await WriteJsonAsync(context, 200, new JsonObject { ["accounts"] = accounts });
    }

    /// <summary>
    /// Reads one account's quota and publishes the result to the UI. Failures are stored as an
    /// error string instead of thrown, so a single dead credential cannot blank the whole page.
    /// </summary>
    public async Task<QuotaSnapshot> ReadQuotaAsync(GoogleAccount account, CancellationToken ct)
    {
        QuotaSnapshot snapshot;

        try
        {
            var buckets = await _backend.FetchQuotaStatusAsync(account, ct);
            snapshot = new QuotaSnapshot(buckets, DateTimeOffset.UtcNow, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProxyException ex)
        {
            snapshot = new QuotaSnapshot(Array.Empty<ModelQuota>(), DateTimeOffset.UtcNow, ex.Message);
        }
        catch (Exception ex)
        {
            snapshot = new QuotaSnapshot(Array.Empty<ModelQuota>(), DateTimeOffset.UtcNow, ex.Message);
        }

        _quotaByAccount[account.Id] = snapshot;
        QuotaChanged?.Invoke();
        return snapshot;
    }

    public QuotaSnapshot? CachedQuota(string accountId) =>
        _quotaByAccount.TryGetValue(accountId, out var snapshot) ? snapshot : null;

    /// <summary>
    /// Refreshes every enabled account's quota in sequence. Accounts are queried one at a time on
    /// purpose: parallel calls against the same OAuth client get throttled and produce 403s that
    /// look like exhausted quota.
    /// </summary>
    public async Task RefreshAllQuotasAsync(CancellationToken ct = default)
    {
        foreach (var account in _accounts.Accounts.Where(a => a.IsEnabled))
        {
            if (ct.IsCancellationRequested) return;

            try
            {
                await ReadQuotaAsync(account, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // ReadQuotaAsync already records the failure on the snapshot.
            }
        }
    }

    private Task HandleAccountsAsync(HttpContext context)
    {
        var accounts = new JsonArray();

        foreach (var state in _accounts.AccountStates())
        {
            accounts.Add(new JsonObject
            {
                ["id"] = state.Id,
                ["account"] = state.Label,
                ["backend"] = state.Backend,
                ["serving"] = state.Serving,
                ["enabled"] = state.Enabled,
                ["cooldown_seconds"] = state.CooldownSeconds
            });
        }

        return WriteJsonAsync(context, 200, new JsonObject { ["accounts"] = accounts });
    }

    // -------------------------------------------------------------- /chat (agent)

    private async Task HandleAgentChatAsync(HttpContext context)
    {
        var stopwatch = Stopwatch.StartNew();

        JsonObject? payload;
        try
        {
            payload = await ReadBodyAsync(context) as JsonObject;
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(context, 400, "Invalid JSON body: " + ex.Message);
            AddLog("POST", "/chat", 400, "-", "-", stopwatch, 0);
            return;
        }

        if (payload is null)
        {
            await WriteErrorAsync(context, 400, "Request body must be a JSON object.");
            AddLog("POST", "/chat", 400, "-", "-", stopwatch, 0);
            return;
        }

        var prompt = payload["prompt"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await WriteErrorAsync(context, 400, "prompt: field required");
            AddLog("POST", "/chat", 400, "-", "-", stopwatch, 0);
            return;
        }

        var model = _backend.Resolve(payload["model"]?.GetValue<string>() ?? _settings.Settings.Model)
                    ?? AicodeBackend.DefaultModel;

        var temperature = payload["temperature"] is JsonValue tv && tv.TryGetValue<double>(out var t)
            ? Math.Clamp(t, 0, 2)
            : 0.5;

        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt })
            }),
            ["generationConfig"] = new JsonObject { ["temperature"] = temperature }
        };

        try
        {
            var result = await _backend.GenerateAsync(body, model, context.RequestAborted);
            var data = result.Data;

            var block = GeminiConvert.PromptBlockReason(data);
            if (block is not null && data["candidates"] is not JsonArray { Count: > 0 })
                throw new ProxyException(400, $"The prompt was blocked ({block}).", "content_filter", "content_filter");

            var text = GeminiConvert.ExtractText(data);
            if (string.IsNullOrEmpty(text))
                throw new ProxyException(502, "Google returned an empty response.", "api_error", "empty_response");

            await WriteJsonAsync(context, 200, new JsonObject { ["response"] = text });
            AddLog("POST", "/chat", 200, model, result.AccountLabel, stopwatch, 0);
        }
        catch (ProxyException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.Message, ex.ErrorType, ex.Code);
            AddLog("POST", "/chat", ex.StatusCode, model, _accounts.CurrentLabel, stopwatch, 0);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            AddLog("POST", "/chat", 499, model, _accounts.CurrentLabel, stopwatch, 0);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(context, 502, "Upstream error: " + ex.Message, "api_error", "upstream_error");
            AddLog("POST", "/chat", 502, model, _accounts.CurrentLabel, stopwatch, 0);
        }
    }

    // ----------------------------------------------------- /v1/chat/completions

    private async Task HandleChatCompletionsAsync(HttpContext context)
    {
        var stopwatch = Stopwatch.StartNew();
        var path = context.Request.Path.Value ?? "/v1/chat/completions";

        JsonObject? payload;
        try
        {
            payload = await ReadBodyAsync(context) as JsonObject;
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(context, 400, "Invalid JSON body: " + ex.Message);
            AddLog("POST", path, 400, "-", "-", stopwatch, 0);
            return;
        }

        if (payload is null)
        {
            await WriteErrorAsync(context, 400, "Request body must be a JSON object.");
            AddLog("POST", path, 400, "-", "-", stopwatch, 0);
            return;
        }

        var requested = payload["model"]?.GetValue<string>() ?? _settings.Settings.Model;
        var model = _backend.Resolve(requested);
        if (model is null)
        {
            var served = string.Join(", ", AicodeBackend.Models.Keys);
            await WriteErrorAsync(context, 404,
                $"Android Studio serves only {served} (requested {requested}).",
                "not_found_error", "model_not_found");
            AddLog("POST", path, 404, requested, _accounts.CurrentLabel, stopwatch, 0);
            return;
        }

        JsonObject body;
        try
        {
            body = await GeminiConvert.BuildGeminiBodyAsync(
                payload, _settings.Settings.RawToolSchemas, MediaClient, context.RequestAborted,
                _settings.Settings.ThinkingLevel, _settings.Settings.IncludeThoughts);
        }
        catch (ProxyException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.Message, ex.ErrorType, ex.Code);
            AddLog("POST", path, ex.StatusCode, model, _accounts.CurrentLabel, stopwatch, 0);
            return;
        }

        var requestId = GeminiConvert.NewRequestId();
        var stream = payload["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var streaming) && streaming;
        var includeUsage = (payload["stream_options"] as JsonObject)?["include_usage"] is JsonValue uv &&
                           uv.TryGetValue<bool>(out var usageFlag) && usageFlag;

        if (stream)
        {
            await StreamCompletionAsync(context, body, model, requestId, includeUsage, stopwatch, path);
            return;
        }

        try
        {
            var result = await _backend.GenerateAsync(body, model, context.RequestAborted);
            var response = GeminiConvert.OpenAiResponse(result.Data, model, requestId);

            var tokens = 0L;
            if (response["usage"]?["total_tokens"] is JsonValue tv && tv.TryGetValue<int>(out var total))
                tokens = total;

            await WriteJsonAsync(context, 200, response);
            AddLog("POST", path, 200, model, result.AccountLabel, stopwatch, tokens);
        }
        catch (ProxyException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.Message, ex.ErrorType, ex.Code);
            AddLog("POST", path, ex.StatusCode, model, _accounts.CurrentLabel, stopwatch, 0);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            AddLog("POST", path, 499, model, _accounts.CurrentLabel, stopwatch, 0);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(context, 502, "Upstream error: " + ex.Message, "api_error", "upstream_error");
            AddLog("POST", path, 502, model, _accounts.CurrentLabel, stopwatch, 0);
        }
    }

    // --------------------------------------------------------------- streaming

    private async Task StreamCompletionAsync(HttpContext context, JsonObject body, string model,
        string requestId, bool includeUsage, Stopwatch stopwatch, string path)
    {
        var ct = context.RequestAborted;

        // Fail before the SSE headers go out so clients get a real status code instead of a 200
        // whose only body content is an error frame.
        try
        {
            _backend.EnsureAccountAvailable();
        }
        catch (ProxyException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.Message, ex.ErrorType, ex.Code);
            AddLog("POST", path, ex.StatusCode, model, _accounts.CurrentLabel, stopwatch, 0);
            return;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var translator = new GeminiConvert.OpenAiStreamTranslator(model, requestId, includeUsage);

        var status = 200;
        var tokens = 0L;
        var accountLabel = _accounts.CurrentLabel;

        async Task EmitAsync(JsonNode node)
        {
            await context.Response.WriteAsync("data: " + node.ToJsonString(CompactJson) + "\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
        }

        try
        {
            await using var enumerator = _backend
                .StreamAsync(body, model, label => accountLabel = label, ct)
                .GetAsyncEnumerator(ct);

            // Exactly one MoveNextAsync stays in flight and is re-awaited after every keepalive
            // tick. Awaiting a second one while the first is pending throws InvalidOperationException,
            // which used to abort any generation that outlived the 15 s keepalive interval — every
            // thinking response does.
            var move = enumerator.MoveNextAsync().AsTask();

            while (true)
            {
                using var keepalive = CancellationTokenSource.CreateLinkedTokenSource(ct);
                keepalive.CancelAfter(TimeSpan.FromSeconds(StreamKeepaliveSeconds));

                bool moved;
                try
                {
                    moved = await move.WaitAsync(keepalive.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await context.Response.WriteAsync(": keepalive\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                    continue;
                }

                if (!moved) break;

                var data = enumerator.Current;

                // Start the next read before emitting so the upstream keeps producing while the
                // chunk is being written.
                move = enumerator.MoveNextAsync().AsTask();

                if (GeminiConvert.UsageFrom(data)?["total_tokens"] is JsonValue tv &&
                    tv.TryGetValue<int>(out var total))
                    tokens = Math.Max(tokens, total);

                foreach (var chunk in translator.Feed(data))
                    await EmitAsync(chunk);
            }

            foreach (var chunk in translator.Finish())
                await EmitAsync(chunk);

            await context.Response.WriteAsync("data: [DONE]\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
        }
        catch (ProxyException ex)
        {
            status = ex.StatusCode;
            await EmitAsync(ex.ToPayload());
            await context.Response.WriteAsync("data: [DONE]\n\n", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = 499;
        }
        catch (Exception ex)
        {
            status = 502;
            await EmitAsync(new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = "Upstream stream failed: " + ex.Message,
                    ["type"] = "api_error",
                    ["code"] = "stream_error"
                }
            });
            try { await context.Response.WriteAsync("data: [DONE]\n\n", ct); } catch { }
        }

        AddLog("POST", path, status, model, accountLabel, stopwatch, tokens);
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<JsonNode?> ReadBodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(context.RequestAborted);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private static async Task WriteJsonAsync(HttpContext context, int statusCode, JsonNode payload)
    {
        if (context.Response.HasStarted) return;

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(payload.ToJsonString(CompactJson), context.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message,
        string errorType = "invalid_request_error", string? code = null) =>
        WriteJsonAsync(context, statusCode, new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = message,
                ["type"] = errorType,
                ["code"] = code
            }
        });

    private void AddLog(string method, string path, int status, string model, string account,
        Stopwatch stopwatch, long tokens)
    {
        var entry = new ProxyLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Method = method,
            Path = path,
            StatusCode = status,
            Model = model,
            Account = account,
            LatencyMs = (int)stopwatch.Elapsed.TotalMilliseconds,
            Tokens = tokens
        };

        _logs.Enqueue(entry);
        while (_logs.Count > MaxLogEntries) _logs.TryDequeue(out _);

        LogEntryAdded?.Invoke(entry);
    }

    public void Dispose()
    {
        try { _app?.Dispose(); } catch { }
        _lifetime?.Dispose();
        _mediaClient?.Dispose();
        _backend.Dispose();
    }

    /// <summary>
    /// Stops the server and waits for the socket to close, without deadlocking the UI thread.
    /// <see cref="IHost.StopAsync"/> captures the synchronization context, so blocking on it from
    /// the Avalonia dispatcher with <c>GetAwaiter().GetResult()</c> stalls the continuation it is
    /// waiting for. Running the shutdown on the thread pool keeps the dispatcher free.
    /// </summary>
    public void ShutdownBlocking(TimeSpan timeout)
    {
        try
        {
            Task.Run(StopAsync).Wait(timeout);
        }
        catch
        {
            // Shutting down: a failed or timed-out stop must not keep the process alive.
        }

        Dispose();
    }
}
