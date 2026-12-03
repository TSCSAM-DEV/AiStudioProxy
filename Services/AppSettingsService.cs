using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiStudioProxy.Services;

/// <summary>
/// Persistent application settings plus the proxy token file, all stored under
/// %LOCALAPPDATA%\AiStudioProxy so a single-file publish never writes next to
/// the executable.
/// </summary>
public sealed class AppSettingsService
{
    private const string SettingsFile = "appsettings.json";
    private const string TokenFile = "proxy-token";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public AppSettings Settings { get; private set; } = new();

    public string StateDir { get; }

    public event Action? SettingsChanged;

    public AppSettingsService(string? stateDir = null)
    {
        StateDir = stateDir ?? DefaultStateDir();
        Directory.CreateDirectory(StateDir);

        // Materialize the defaults on a first run so the file is discoverable and hand-editable
        // instead of appearing only after the user changes something in the UI.
        var existed = File.Exists(SettingsPath);
        Load();
        if (!existed) Save();
    }

    private static string DefaultStateDir() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create),
            "AiStudioProxy");

    public string AccountsDir => Path.Combine(StateDir, "accounts");

    private string SettingsPath => Path.Combine(StateDir, SettingsFile);

    public string ProxyTokenPath => Path.Combine(StateDir, TokenFile);

    // -------------------------------------------------------------------- load

    public void Load()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            if (!File.Exists(SettingsPath)) return;

            var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is not null) Settings = loaded;
        }
        catch
        {
            // Corrupt settings fall back to defaults rather than blocking startup.
        }

        Settings.Normalize();
    }

    public void Save()
    {
        Settings.Normalize();

        try
        {
            Directory.CreateDirectory(StateDir);
            var json = JsonSerializer.Serialize(Settings, JsonOptions);
            var temp = SettingsPath + ".tmp";

            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, SettingsPath, overwrite: true);
        }
        catch
        {
            // Losing a settings write is not fatal.
        }

        SettingsChanged?.Invoke();
    }

    // ------------------------------------------------------------------- token

    public string GetOrCreateProxyToken(bool rotate = false)
    {
        if (!rotate && File.Exists(ProxyTokenPath))
        {
            try
            {
                var existing = File.ReadAllText(ProxyTokenPath, Encoding.UTF8).Trim();
                if (existing.Length is >= 16 and <= 512) return existing;
            }
            catch
            {
                // Fall through and mint a new one.
            }
        }

        var token = "sk-aistudio-" +
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllText(ProxyTokenPath, token + "\n", new UTF8Encoding(false));
        }
        catch
        {
            // An unwritable state dir still gets a usable in-memory token.
        }

        return token;
    }
}

public sealed class AppSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5050;
    public string Backend { get; set; } = "androidstudio";
    public string Model { get; set; } = "gemini-3.6-flash";

    public string Token { get; set; } = string.Empty;

    public double AccountCooldownSeconds { get; set; } = 60.0;
    public double TimeoutSeconds { get; set; } = 300.0;
    public double ConnectTimeoutSeconds { get; set; } = 15.0;

    public bool LegacyAliases { get; set; } = true;
    public bool Validate { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool StartOnLaunch { get; set; } = true;

    // Tool parameter schemas go upstream verbatim via parameters_json_schema (google.protobuf.Value)
    // instead of being re-encoded into the restricted Schema message — keeps $defs/$ref/oneOf
    // intact and avoids duplicating shared definitions at every reference site. Set false only
    // if the backend starts rejecting the raw form.
    public bool RawToolSchemas { get; set; } = true;

    // Remote http(s) media URLs referenced by image_url/input_image parts are downloaded and
    // inlined as base64. Disable to have them rejected with a 400 like before.
    public bool FetchRemoteMedia { get; set; } = true;

    // Thinking budget forwarded to Google. Android Studio's own agent defaults to HIGH, which
    // spends 100-250 thinking tokens even on a one-word answer; an agent client re-sends the
    // whole history every turn, so that cost is paid again at each step. LOW keeps tool-call
    // accuracy while collapsing thinking tokens to ~0. One of "", "MINIMAL", "LOW", "MEDIUM",
    // "HIGH" ("" leaves the model's own default in place).
    public string ThinkingLevel { get; set; } = "LOW";

    // Ask Google to return the model's thinking text too. It reaches the client as OpenAI's
    // reasoning_content deltas, which agent clients render as a progress trace. The thinking
    // tokens are billed either way, so this costs nothing extra.
    public bool IncludeThoughts { get; set; }

    public string Theme { get; set; } = "System";
    public string RotationStrategy { get; set; } = "RoundRobin";

    public string? UpstreamProxy { get; set; }

    internal void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Host)) Host = "127.0.0.1";
        if (Port is < 1 or > 65535) Port = 5050;

        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 30, 1800);
        ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, 5, 120);
        AccountCooldownSeconds = Math.Clamp(AccountCooldownSeconds, 60, 3600);

        if (Theme is not ("System" or "Dark" or "Light")) Theme = "System";
        if (RotationStrategy is not ("RoundRobin" or "HighestRemainingQuota" or "SequentialFailover"))
            RotationStrategy = "RoundRobin";
        if (string.IsNullOrWhiteSpace(Model)) Model = "gemini-3.6-flash";

        ThinkingLevel = (ThinkingLevel ?? string.Empty).Trim().ToUpperInvariant();
        if (ThinkingLevel is not ("" or "MINIMAL" or "LOW" or "MEDIUM" or "HIGH"))
            ThinkingLevel = "LOW";

        if (string.IsNullOrWhiteSpace(UpstreamProxy)) UpstreamProxy = null;
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
