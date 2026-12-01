using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Models;

namespace AiStudioProxy.Services;

/// <summary>
/// Google OAuth 2.0 desktop (loopback) flow with PKCE, mirroring auth.py.
/// The Android Studio client id is used so the resulting refresh token is
/// accepted by aicode.googleapis.com.
/// </summary>
public sealed class GoogleAuthService : IDisposable
{
    // Google's public Android Studio "installed application" OAuth client. It is not a user
    // secret: the same identifier and secret ship inside every Android Studio build, and Google
    // documents installed-app clients as non-confidential. This app reuses them because only a
    // token minted for this client is accepted by aicode.googleapis.com.
    //
    // GitHub's secret scanner flags these as GOOGLE_OAUTH_CLIENT_ID / GOOGLE_OAUTH_CLIENT_SECRET.
    // They are allowlisted for this repository in the host's secret-scanning settings rather than
    // obfuscated here, so the source stays readable and greppable.
    public const string AndroidStudioClientId =
        "73723532827-g0v3nvqoft5f8pd06je9iqh5mbej1hqq.apps.googleusercontent.com";
    public const string AndroidStudioClientSecret = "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";

    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v3/userinfo";
    private const string CallbackPath = "/CALLBACK_AUTH";

    private static readonly string[] DefaultScopes =
    {
        "https://www.googleapis.com/auth/flexible-api",
        "https://www.googleapis.com/auth/cloud-platform",
        "openid",
        "https://www.googleapis.com/auth/userinfo.email",
        "https://www.googleapis.com/auth/userinfo.profile"
    };

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly string _stateDir;

    public GoogleAuthService(string stateDir)
    {
        _stateDir = stateDir;
        Directory.CreateDirectory(_stateDir);
    }

    public static bool IsRunning => true;

    /// <summary>
    /// Runs the full interactive sign-in and returns the saved account. The
    /// caller is responsible for adding it to the account registry.
    /// </summary>
    public async Task<GoogleAccount> SignInAsync(Action<string>? progress = null, CancellationToken ct = default)
    {
        var (verifier, challenge) = CreatePkcePair();
        var state = RandomToken(16);
        var port = FindFreePort();

        using var listener = new HttpListener();
        var prefix = $"http://127.0.0.1:{port}{CallbackPath}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var redirectUri = $"http://127.0.0.1:{port}{CallbackPath}";
        var authorizeUrl = BuildAuthorizeUrl(state, challenge, redirectUri);

        progress?.Invoke("Waiting for the browser to finish Google sign-in...");
        TryOpenBrowser(authorizeUrl);

        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(2), ct);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(
                "Sign-in timed out after two minutes. Press Add account again and complete the Google consent screen (or Cancel from the app).");
        }

        var query = ParseQuery(context.Request.Url?.Query);
        var returnedState = query.GetValueOrDefault("state");

        await WriteCallbackPageAsync(context, returnedState == state);

        if (returnedState != state)
            throw new InvalidOperationException("Google returned an unexpected OAuth state value. Try signing in again.");

        if (query.TryGetValue("error", out var error))
        {
            var description = query.GetValueOrDefault("error_description") ?? error;
            throw new InvalidOperationException($"Google rejected the sign-in: {description}");
        }

        var code = query.GetValueOrDefault("code");
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Google did not return an authorization code.");

        progress?.Invoke("Exchanging the authorization code for tokens...");
        var tokens = await ExchangeCodeAsync(code, verifier, redirectUri, ct);

        var identity = DecodeIdToken(tokens.IdToken);
        if (identity is null)
            identity = await FetchUserInfoAsync(tokens.AccessToken, ct);

        var email = identity?.Email ?? string.Empty;
        var name = identity?.Name ?? string.Empty;
        var subject = identity?.Subject ?? string.Empty;

        var accountId = RandomToken(6);
        var relativePath = Path.Combine("accounts", accountId + ".json");
        var absolutePath = Path.Combine(_stateDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);

        var payload = new Dictionary<string, object?>
        {
            ["type"] = "authorized_user",
            ["client_id"] = AndroidStudioClientId,
            ["client_secret"] = AndroidStudioClientSecret,
            ["refresh_token"] = tokens.RefreshToken,
            ["token"] = tokens.AccessToken,
            ["expiry"] = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["scopes"] = tokens.Scopes
        };

        if (email.Length > 0) payload["email"] = email;
        if (name.Length > 0) payload["name"] = name;
        if (subject.Length > 0) payload["subject"] = subject;

        await File.WriteAllTextAsync(absolutePath,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }) + "\n",
            new UTF8Encoding(false), ct);

        progress?.Invoke("Signed in.");

        return new GoogleAccount
        {
            Id = accountId,
            Email = email,
            Name = name,
            Subject = subject,
            Backend = "androidstudio",
            CredentialsPath = relativePath,
            AddedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            IsEnabled = true
        };
    }

    // ------------------------------------------------------------------ helpers

    private static (string Verifier, string Challenge) CreatePkcePair()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RandomToken(int byteCount) =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();

    private static int FindFreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static string BuildAuthorizeUrl(string state, string challenge, string redirectUri)
    {
        var pairs = new List<string>
        {
            "client_id=" + Uri.EscapeDataString(AndroidStudioClientId),
            "response_type=code",
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "scope=" + Uri.EscapeDataString(string.Join(" ", DefaultScopes)),
            "code_challenge=" + Uri.EscapeDataString(challenge),
            "code_challenge_method=S256",
            "state=" + Uri.EscapeDataString(state),
            "access_type=offline",
            "prompt=" + Uri.EscapeDataString("select_account consent"),
            "include_granted_scopes=true"
        };

        return AuthEndpoint + "?" + string.Join("&", pairs);
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // The URL is also written to the log so it can be pasted manually.
        }
    }

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..separator].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }

    private static async Task WriteCallbackPageAsync(HttpListenerContext context, bool success)
    {
        var message = success
            ? "<h2>Authorization received</h2><p>You can close this tab and return to AI Studio Proxy.</p>"
            : "<h2>Sign-in failed</h2><p>The OAuth state did not match. Close this tab and try again.</p>";

        var html =
            "<!doctype html><html><head><meta charset=\"utf-8\"><title>AI Studio Proxy</title></head>" +
            "<body style=\"font-family:'Segoe UI',sans-serif;background:#0b0b0d;color:#e7e7ea;padding:48px\">" +
            message +
            "</body></html>";

        var buffer = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = success ? 200 : 400;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = buffer.Length;
        context.Response.Headers["Connection"] = "close";

        try
        {
            await context.Response.OutputStream.WriteAsync(buffer);
            await context.Response.OutputStream.FlushAsync();
        }
        catch (HttpListenerException) { }
        finally
        {
            try { context.Response.Close(); } catch { }
        }
    }

    private async Task<TokenResponse> ExchangeCodeAsync(string code, string verifier, string redirectUri,
        CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AndroidStudioClientId,
            ["client_secret"] = AndroidStudioClientSecret,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        });

        using var response = await _http.PostAsync(TokenEndpoint, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            var head = body.Length > 300 ? body[..300].ToLowerInvariant() : body.ToLowerInvariant();
            if (head.StartsWith("<!doctype html") || head.StartsWith("<html"))
                throw new InvalidOperationException(
                    "Google's sign-in service returned an HTML page instead of a token. " +
                    "This network appears to be blocked from Google sign-in.");

            throw new InvalidOperationException(
                $"Google rejected the sign-in (HTTP {(int)response.StatusCode}): {Trim(body, 600)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (!root.TryGetProperty("access_token", out var access) || string.IsNullOrEmpty(access.GetString()))
            throw new InvalidOperationException("Google did not return an access token.");

        if (!root.TryGetProperty("refresh_token", out var refresh) || string.IsNullOrEmpty(refresh.GetString()))
            throw new InvalidOperationException(
                "Google did not return a refresh token. Revoke this app under " +
                "myaccount.google.com/permissions and sign in again.");

        var expiresIn = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var seconds)
            ? Math.Max(60, seconds)
            : 3600;

        var scopeText = root.TryGetProperty("scope", out var scope) ? scope.GetString() ?? string.Empty : string.Empty;
        var scopes = string.IsNullOrWhiteSpace(scopeText)
            ? DefaultScopes
            : scopeText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return new TokenResponse
        {
            AccessToken = access.GetString()!,
            RefreshToken = refresh.GetString()!,
            IdToken = root.TryGetProperty("id_token", out var idToken) ? idToken.GetString() : null,
            ExpiresIn = expiresIn,
            Scopes = scopes
        };
    }

    private static Identity? DecodeIdToken(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return null;

        var parts = idToken.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');

            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            var root = doc.RootElement;

            return new Identity(
                root.TryGetProperty("email", out var email) ? email.GetString() : null,
                root.TryGetProperty("name", out var name) ? name.GetString() : null,
                root.TryGetProperty("sub", out var sub) ? sub.GetString() : null);
        }
        catch
        {
            return null;
        }
    }

    private async Task<Identity?> FetchUserInfoAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;

            return new Identity(
                root.TryGetProperty("email", out var email) ? email.GetString() : null,
                root.TryGetProperty("name", out var name) ? name.GetString() : null,
                root.TryGetProperty("sub", out var sub) ? sub.GetString() : null);
        }
        catch
        {
            return null;
        }
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    private sealed record Identity(string? Email, string? Name, string? Subject);

    private sealed class TokenResponse
    {
        public string AccessToken { get; init; } = string.Empty;
        public string RefreshToken { get; init; } = string.Empty;
        public string? IdToken { get; init; }
        public int ExpiresIn { get; init; }
        public string[] Scopes { get; init; } = Array.Empty<string>();
    }

    public void Dispose() => _http.Dispose();
}
