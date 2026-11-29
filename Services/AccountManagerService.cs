using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Models;

namespace AiStudioProxy.Services;

/// <summary>
/// Saved Google accounts, credential refresh and quota-aware rotation.
/// Mirrors aistudio_proxy/accounts.py plus AccountPool in auth.py.
/// </summary>
public sealed class AccountManagerService : IDisposable
{
    private const double RefreshSkewMinutes = 2.0;
    private const double MinCooldownSeconds = 60.0;
    private const double MaxCooldownSeconds = 3600.0;

    // A quota reading below this fraction counts as "used up" for SequentialFailover.
    private const double QuotaExhaustedFraction = 0.01;

    // How long a recorded quota fraction is trusted for ranking and parking decisions.
    private static readonly TimeSpan QuotaObservationTtl = TimeSpan.FromMinutes(30);

    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    private readonly AppSettingsService _settings;
    private readonly SecureStorageService _storage;
    private readonly GoogleAuthService _auth;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly object _gate = new();

    private readonly List<GoogleAccount> _accounts = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.Ordinal);

    // Last observed remaining-quota fraction per account, used by the highest-quota strategy.
    // The timestamp matters for SequentialFailover: a measurement is only allowed to park an
    // account while it is fresh, otherwise an old zero would lock an account out for good.
    private readonly Dictionary<string, double> _remainingQuota = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _quotaObservedAt = new(StringComparer.Ordinal);
    private int _currentIndex;

    // LastUsed is rewritten on every token fetch. Persisting and notifying on each request would
    // rewrite accounts.json per call and reload the Accounts page from a request thread, so the
    // in-memory value always moves but the disk write and the event are throttled.
    private DateTimeOffset _lastUsedPersisted = DateTimeOffset.MinValue;
    private static readonly TimeSpan LastUsedPersistInterval = TimeSpan.FromSeconds(20);

    public AccountManagerService(AppSettingsService settings, SecureStorageService storage, GoogleAuthService auth)
    {
        _settings = settings;
        _storage = storage;
        _auth = auth;
    }

    public event Action? AccountsChanged;
    public event Action? RotationChanged;

    public IReadOnlyList<GoogleAccount> Accounts
    {
        get { lock (_gate) return _accounts.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _accounts.Count; }
    }

    public bool HasEnabledAccounts
    {
        get { lock (_gate) return _accounts.Any(a => a.IsEnabled); }
    }

    public string CurrentLabel
    {
        get
        {
            lock (_gate)
            {
                if (_accounts.Count == 0) return "no account";
                var index = Math.Clamp(_currentIndex, 0, _accounts.Count - 1);
                return _accounts[index].Label;
            }
        }
    }

    public GoogleAccount? Current
    {
        get
        {
            lock (_gate)
            {
                if (_accounts.Count == 0) return null;
                return _accounts[Math.Clamp(_currentIndex, 0, _accounts.Count - 1)];
            }
        }
    }

    // ------------------------------------------------------------------ mutations

    public GoogleAccount AddAccount(GoogleAccount account)
    {
        GoogleAccount result;

        lock (_gate)
        {
            var existing = _accounts.FirstOrDefault(a =>
                (!string.IsNullOrEmpty(account.Subject) && a.Subject == account.Subject) ||
                (!string.IsNullOrEmpty(account.Email) &&
                 string.Equals(a.Email, account.Email, StringComparison.OrdinalIgnoreCase)));

            if (existing is not null)
            {
                existing.Email = string.IsNullOrEmpty(account.Email) ? existing.Email : account.Email;
                existing.Name = string.IsNullOrEmpty(account.Name) ? existing.Name : account.Name;
                existing.Subject = string.IsNullOrEmpty(account.Subject) ? existing.Subject : account.Subject;
                existing.CredentialsPath = account.CredentialsPath;
                existing.Backend = account.Backend;
                existing.IsEnabled = true;
                _cooldowns[existing.Id] = DateTimeOffset.MinValue;
                result = existing;
            }
            else
            {
                _accounts.Add(account);
                _cooldowns[account.Id] = DateTimeOffset.MinValue;
                result = account;
            }

            PersistRegistry();
        }

        AccountsChanged?.Invoke();
        return result;
    }

    public void RemoveAccount(GoogleAccount account)
    {
        lock (_gate)
        {
            if (_accounts.RemoveAll(a => a.Id == account.Id) == 0) return;

            _cooldowns.Remove(account.Id);
            _remainingQuota.Remove(account.Id);
            _quotaObservedAt.Remove(account.Id);
            if (_accounts.Count == 0) _currentIndex = 0;
            else if (_currentIndex >= _accounts.Count) _currentIndex = 0;

            try
            {
                var path = Path.Combine(_settings.StateDir, account.CredentialsPath);
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // The registry entry is gone even if the file could not be removed.
            }

            PersistRegistry();
        }

        AccountsChanged?.Invoke();
    }

    public void SetEnabled(GoogleAccount account, bool enabled)
    {
        lock (_gate)
        {
            var found = _accounts.FirstOrDefault(a => a.Id == account.Id);
            if (found is null || found.IsEnabled == enabled) return;

            found.IsEnabled = enabled;
            _cooldowns[found.Id] = enabled ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue;
            PersistRegistry();
        }

        AccountsChanged?.Invoke();
    }

    public void MarkUsed(GoogleAccount account)
    {
        lock (_gate)
        {
            var found = _accounts.FirstOrDefault(a => a.Id == account.Id);
            if (found is null) return;

            found.LastUsed = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

            // The event is what the Accounts page listens to. Firing it on every proxied request
            // would rebuild the card list from a request thread dozens of times per minute; the
            // only field that changed is a timestamp, so a 20 s cadence is enough.
            if (DateTimeOffset.UtcNow - _lastUsedPersisted < LastUsedPersistInterval) return;

            _lastUsedPersisted = DateTimeOffset.UtcNow;
            PersistRegistry();
        }

        AccountsChanged?.Invoke();
    }

    // ------------------------------------------------------------------- rotation

    public GoogleAccount? PickAvailableAccount() => Select();

    /// <summary>
    /// Called once at the start of every proxied request. Round-robin consumes a slot here so the
    /// next request lands on the next account. It is deliberately separate from
    /// <see cref="PickAvailableAccount"/> because that one also runs inside the retry loop, where
    /// advancing again would skip the account a quota failure had just switched to.
    /// </summary>
    public void BeginRequest()
    {
        lock (_gate)
        {
            if (_accounts.Count == 0 || !IsRoundRobinStrategy()) return;

            var now = DateTimeOffset.UtcNow;
            for (var offset = 1; offset <= _accounts.Count; offset++)
            {
                var index = (_currentIndex + offset) % _accounts.Count;
                if (!IsUsable(index, now)) continue;

                if (index == _currentIndex) return;

                _currentIndex = index;
                RotationChanged?.Invoke();
                return;
            }
        }
    }

    private GoogleAccount? Select()
    {
        lock (_gate)
        {
            if (_accounts.Count == 0) return null;

            var now = DateTimeOffset.UtcNow;
            ExpireStaleQuotaObservations(now);

            // HighestRemainingQuota starts each pick at the account with the most headroom; the
            // measured fractions are recorded by the backend after every successful generation.
            if (IsHighestQuotaStrategy()) return SelectHighestQuota(now);

            // SequentialFailover and RoundRobin both stay on the current account until it is used
            // up, then move to the next usable one in list order. RoundRobin differs only in that
            // BeginRequest already advanced the cursor before the request started.
            return SelectNextUsable(now);
        }
    }

    private GoogleAccount? SelectHighestQuota(DateTimeOffset now)
    {
        var best = -1;
        var bestScore = double.NegativeInfinity;

        for (var i = 0; i < _accounts.Count; i++)
        {
            if (!IsUsable(i, now)) continue;

            var score = Score(_accounts[i]);
            if (score <= bestScore) continue;

            bestScore = score;
            best = i;
        }

        if (best < 0) return null;
        if (best != _currentIndex)
        {
            _currentIndex = best;
            RotationChanged?.Invoke();
        }

        return _accounts[best];
    }

    /// <summary>
    /// Stays on the current account while it is usable and otherwise moves forward through the list
    /// in order. Nothing here is random: with accounts A, B, C the order is always A, B, C.
    /// </summary>
    private GoogleAccount? SelectNextUsable(DateTimeOffset now)
    {
        if (IsUsable(_currentIndex, now)) return _accounts[_currentIndex];

        for (var offset = 1; offset <= _accounts.Count; offset++)
        {
            var index = (_currentIndex + offset) % _accounts.Count;
            if (!IsUsable(index, now)) continue;

            _currentIndex = index;
            RotationChanged?.Invoke();
            return _accounts[index];
        }

        return null;
    }

    /// <summary>
    /// A measurement only describes the moment it was taken. Once it ages out it is dropped, so an
    /// old reading cannot keep ranking an account last after Google refilled it.
    /// </summary>
    private void ExpireStaleQuotaObservations(DateTimeOffset now)
    {
        foreach (var accountId in _quotaObservedAt.Keys.ToList())
        {
            if (now - _quotaObservedAt[accountId] < QuotaObservationTtl) continue;

            _quotaObservedAt.Remove(accountId);
            _remainingQuota.Remove(accountId);
        }
    }

    private bool IsHighestQuotaStrategy() =>
        string.Equals(_settings.Settings.RotationStrategy, "HighestRemainingQuota",
            StringComparison.OrdinalIgnoreCase);

    private bool IsRoundRobinStrategy() =>
        string.Equals(_settings.Settings.RotationStrategy, "RoundRobin",
            StringComparison.OrdinalIgnoreCase);

    private bool IsSequentialStrategy() =>
        string.Equals(_settings.Settings.RotationStrategy, "SequentialFailover",
            StringComparison.OrdinalIgnoreCase);

    private double Score(GoogleAccount account) =>
        _remainingQuota.TryGetValue(account.Id, out var fraction) ? fraction : 1.0;

    /// <summary>
    /// Records the smallest remaining-quota fraction seen for an account, so the highest-quota
    /// strategy can rank accounts by headroom and the sequential strategy can tell when the serving
    /// account is used up. A reading at or near zero parks the account until
    /// <paramref name="resetsAt"/> (or the configured cooldown when no reset time is known):
    /// waiting for the next request to fail wastes a round trip and shows the caller an error that
    /// another account could have served.
    /// </summary>
    public void RecordQuotaRemaining(string accountId, double fraction, DateTimeOffset? resetsAt = null)
    {
        if (double.IsNaN(fraction) || double.IsInfinity(fraction)) return;

        var value = Math.Clamp(fraction, 0.0, 1.0);
        var parked = false;

        lock (_gate)
        {
            _remainingQuota[accountId] = value;
            _quotaObservedAt[accountId] = DateTimeOffset.UtcNow;

            if (value <= QuotaExhaustedFraction && IsSequentialStrategy())
            {
                var account = _accounts.FirstOrDefault(a => a.Id == accountId);
                if (account is { IsEnabled: true })
                {
                    _cooldowns[accountId] = ParkingDeadline(resetsAt);
                    parked = true;
                }
            }
        }

        if (parked) AccountsChanged?.Invoke();
    }

    /// <summary>
    /// When Google reports the reset time, park until then; otherwise fall back to the configured
    /// cooldown. Both are clamped so a bogus far-future timestamp cannot park an account for days.
    /// </summary>
    private DateTimeOffset ParkingDeadline(DateTimeOffset? resetsAt)
    {
        var now = DateTimeOffset.UtcNow;
        var configured = Math.Clamp(_settings.Settings.AccountCooldownSeconds,
            MinCooldownSeconds, MaxCooldownSeconds);

        if (resetsAt is not { } reset || reset <= now) return now.AddSeconds(configured);

        var untilReset = (reset - now).TotalSeconds;
        return now.AddSeconds(Math.Clamp(untilReset, MinCooldownSeconds, MaxCooldownSeconds));
    }

    /// <summary>
    /// Latest observed remaining fraction for an account (1.0 when nothing has been measured yet).
    /// </summary>
    public double RemainingQuota(string accountId)
    {
        lock (_gate) return _remainingQuota.TryGetValue(accountId, out var fraction) ? fraction : 1.0;
    }

    public Task<GoogleAccount?> PickAvailableAccountAsync(CancellationToken ct = default) =>
        Task.FromResult(PickAvailableAccount());

    private bool IsUsable(int index, DateTimeOffset now)
    {
        if (index < 0 || index >= _accounts.Count) return false;
        var account = _accounts[index];
        if (!account.IsEnabled) return false;
        return !_cooldowns.TryGetValue(account.Id, out var until) || until <= now;
    }

    /// <summary>
    /// Marks the account as quota-limited and advances to the next usable one.
    /// Returns true when a different account took over.
    /// </summary>
    public bool MarkQuotaError(string accountId, double retryAfterSeconds = 0)
    {
        GoogleAccount? next = null;
        var switched = false;

        lock (_gate)
        {
            var index = _accounts.FindIndex(a => a.Id == accountId);
            if (index < 0) return false;

            var configured = _settings.Settings.AccountCooldownSeconds;
            var seconds = Math.Max(configured, Math.Max(retryAfterSeconds, 0));
            seconds = Math.Clamp(seconds, MinCooldownSeconds, MaxCooldownSeconds);
            _cooldowns[accountId] = DateTimeOffset.UtcNow.AddSeconds(seconds);

            _currentIndex = index;
            var now = DateTimeOffset.UtcNow;

            for (var offset = 1; offset <= _accounts.Count; offset++)
            {
                var candidate = (_currentIndex + offset) % _accounts.Count;
                if (!IsUsable(candidate, now)) continue;

                _currentIndex = candidate;
                next = _accounts[candidate];
                switched = true;
                break;
            }
        }

        AccountsChanged?.Invoke();
        if (!switched) return false;

        RotationChanged?.Invoke();
        return next is not null;
    }

    public void ClearCooldown(string accountId)
    {
        lock (_gate)
        {
            if (_cooldowns.ContainsKey(accountId))
                _cooldowns[accountId] = DateTimeOffset.MinValue;
        }

        AccountsChanged?.Invoke();
    }

    public IReadOnlyList<AccountState> AccountStates()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var states = new List<AccountState>(_accounts.Count);

            for (var index = 0; index < _accounts.Count; index++)
            {
                var account = _accounts[index];
                var cooldown = _cooldowns.TryGetValue(account.Id, out var until)
                    ? Math.Max(0, (until - now).TotalSeconds)
                    : 0;

                var serving = index == _currentIndex && account.IsEnabled && cooldown <= 0;
                states.Add(new AccountState(account.Label, account.Id, account.Backend, serving,
                    account.IsEnabled, Math.Round(cooldown, 1)));
            }

            return states;
        }
    }

    // -------------------------------------------------------------- access tokens

    public async Task<string> GetAccessTokenAsync(GoogleAccount account, CancellationToken ct = default)
    {
        var path = Path.Combine(_settings.StateDir, account.CredentialsPath);
        if (!File.Exists(path))
            throw new ProxyException(401,
                $"Saved credentials for {account.Label} are missing. Add the account again.",
                "authentication_error", "credentials_missing");

        var text = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        if (JsonNode.Parse(text) is not JsonObject root)
            throw new ProxyException(401,
                $"The saved login for {account.Label} is not valid JSON. Add the account again.",
                "authentication_error", "credentials_invalid");

        var token = root["token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(token))
            throw new ProxyException(401,
                $"The saved login for {account.Label} has no access token. Add the account again.",
                "authentication_error", "credentials_invalid");

        if (!NeedsRefresh(root))
        {
            MarkUsed(account);
            return token;
        }

        var refreshed = await RefreshAsync(root, path, account, ct);
        MarkUsed(account);
        return refreshed;
    }

    private static bool NeedsRefresh(JsonObject root)
    {
        var expiryText = root["expiry"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(expiryText)) return false;

        if (!DateTimeOffset.TryParse(expiryText, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal |
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var expiry))
            return false;

        return DateTimeOffset.UtcNow >= expiry.AddMinutes(-RefreshSkewMinutes);
    }

    private async Task<string> RefreshAsync(JsonObject root, string path, GoogleAccount account,
        CancellationToken ct)
    {
        var refreshToken = root["refresh_token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new ProxyException(401,
                $"{account.Label} has no refresh token. Remove the account and sign in again.",
                "authentication_error", "refresh_token_missing");

        var clientId = root["client_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(clientId)) clientId = GoogleAuthService.AndroidStudioClientId;

        var clientSecret = root["client_secret"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(clientSecret)) clientSecret = GoogleAuthService.AndroidStudioClientSecret;

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        });

        using var response = await _http.PostAsync(TokenEndpoint, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            var head = (body.Length > 300 ? body[..300] : body).ToLowerInvariant();
            if (head.StartsWith("<!doctype html") || head.StartsWith("<html"))
                throw new ProxyException(502,
                    "Google's sign-in service returned an HTML page instead of a token. " +
                    "This network appears to be blocked from Google sign-in.",
                    "api_error", "network_blocked");

            throw new ProxyException(401,
                $"Google rejected the token refresh for {account.Label} " +
                $"(HTTP {(int)response.StatusCode}). Remove the account and sign in again.",
                "authentication_error", "refresh_rejected");
        }

        using var doc = JsonDocument.Parse(body);
        var element = doc.RootElement;

        if (!element.TryGetProperty("access_token", out var access) ||
            string.IsNullOrWhiteSpace(access.GetString()))
            throw new ProxyException(502, "Google did not return a refreshed access token.",
                "api_error", "refresh_failed");

        var accessToken = access.GetString()!;
        var expiresIn = element.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var seconds)
            ? Math.Max(60, seconds)
            : 3600;

        root["token"] = accessToken;
        root["expiry"] = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("yyyy-MM-ddTHH:mm:ssZ");

        if (element.TryGetProperty("refresh_token", out var newRefresh) &&
            !string.IsNullOrWhiteSpace(newRefresh.GetString()))
            root["refresh_token"] = newRefresh.GetString();

        if (element.TryGetProperty("scope", out var scope) &&
            scope.GetString() is { Length: > 0 } scopeText)
            root["scopes"] = new JsonArray(scopeText
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => (JsonNode?)JsonValue.Create(s))
                .ToArray());

        await WriteCredentialsAsync(path, root, ct);
        return accessToken;
    }

    private static async Task WriteCredentialsAsync(string path, JsonObject root, CancellationToken ct)
    {
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var temp = path + ".tmp";

        await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), ct);

        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException)
        {
            // A locked file must not break the generation; the in-memory token
            // remains valid for this process.
            try { File.Delete(temp); } catch { }
        }
    }

    // ---------------------------------------------------------------- persistence

    private string RegistryPath => Path.Combine(_settings.StateDir, "accounts.json");

    public void LoadRegistry()
    {
        if (!File.Exists(RegistryPath)) return;

        try
        {
            var text = File.ReadAllText(RegistryPath, Encoding.UTF8);
            if (JsonNode.Parse(text) is not JsonObject root) return;
            if (root["accounts"] is not JsonArray array) return;

            var loaded = new List<GoogleAccount>();

            foreach (var node in array)
            {
                if (node is not JsonObject obj) continue;

                var id = obj["id"]?.GetValue<string>();
                var credentials = obj["credentials"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(credentials)) continue;

                loaded.Add(new GoogleAccount
                {
                    Id = id,
                    Email = obj["email"]?.GetValue<string>() ?? string.Empty,
                    Name = obj["name"]?.GetValue<string>() ?? string.Empty,
                    Subject = obj["subject"]?.GetValue<string>() ?? string.Empty,
                    Backend = obj["backend"]?.GetValue<string>() ?? "androidstudio",
                    CredentialsPath = credentials,
                    AddedAt = obj["added_at"]?.GetValue<string>() ?? string.Empty,
                    LastUsed = obj["last_used"]?.GetValue<string>(),
                    IsEnabled = obj["enabled"]?.GetValue<bool>() ?? true
                });
            }

            lock (_gate)
            {
                _accounts.Clear();
                _accounts.AddRange(loaded);
                _cooldowns.Clear();
                foreach (var account in _accounts)
                    _cooldowns[account.Id] = DateTimeOffset.MinValue;
                _currentIndex = 0;
            }
        }
        catch
        {
            // Keep whatever is already in memory.
        }
    }

    private void PersistRegistry()
    {
        var payload = new JsonObject
        {
            ["version"] = 1,
            ["legacy_imported"] = true,
            ["accounts"] = new JsonArray(_accounts.Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id,
                ["email"] = a.Email,
                ["name"] = a.Name,
                ["subject"] = a.Subject,
                ["backend"] = a.Backend,
                ["credentials"] = a.CredentialsPath,
                ["added_at"] = a.AddedAt,
                ["last_used"] = a.LastUsed,
                ["enabled"] = a.IsEnabled
            }).ToArray())
        };

        try
        {
            Directory.CreateDirectory(_settings.StateDir);
            var temp = RegistryPath + ".tmp";
            File.WriteAllText(temp, payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                new UTF8Encoding(false));
            File.Move(temp, RegistryPath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}

public sealed record AccountState(
    string Label,
    string Id,
    string Backend,
    bool Serving,
    bool Enabled,
    double CooldownSeconds);
