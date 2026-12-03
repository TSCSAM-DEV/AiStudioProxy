using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AiStudioProxy.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiStudioProxy.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettingsService _settings;
    private readonly ProxyServerService _proxy;
    private readonly NotificationService _notifications;

    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private int _port = 5050;
    [ObservableProperty] private string _model = "gemini-3.6-flash";
    [ObservableProperty] private string _theme = "System";
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _startOnLaunch = true;
    [ObservableProperty] private string _rotationStrategy = "RoundRobin";
    [ObservableProperty] private string _thinkingLevel = "LOW";
    [ObservableProperty] private bool _includeThoughts;
    [ObservableProperty] private double _cooldownSeconds = 60;
    [ObservableProperty] private double _timeoutSeconds = 300;
    [ObservableProperty] private string _upstreamProxy = string.Empty;
    [ObservableProperty] private bool _legacyAliases = true;
    [ObservableProperty] private bool _isDirty;

    public SettingsViewModel(AppSettingsService settings, ProxyServerService proxy,
        NotificationService notifications)
    {
        _settings = settings;
        _proxy = proxy;
        _notifications = notifications;

        LoadFromSettings();
    }

    public string StateDirectory => _settings.StateDir;

    public string TokenPath => _settings.ProxyTokenPath;

    // String item sources: a ComboBox whose children are ComboBoxItem objects can never match a
    // string SelectedItem, which silently renders an empty box.
    public IReadOnlyList<string> ModelChoices { get; } = new[]
    {
        "gemini-3.6-flash",
        "gemini-3.5-flash-lite"
    };

    public IReadOnlyList<string> RotationChoices { get; } = new[]
    {
        "RoundRobin",
        "HighestRemainingQuota",
        "SequentialFailover"
    };

    // "" means "leave the model's own default in place". LOW is the shipped default because the
    // Android Studio experiences default to HIGH, which burns 100-250 thinking tokens per turn
    // and an agent client pays that again on every step of a conversation.
    public IReadOnlyList<string> ThinkingLevelChoices { get; } = new[]
    {
        "Low (recommended)",
        "Minimal",
        "Medium",
        "High",
        "Model default"
    };

    // The combo shows readable labels; the settings file keeps Google's enum names. An empty
    // upstream level is what leaves the model default alone.
    private static string LevelToDisplay(string level) => level switch
    {
        "MINIMAL" => "Minimal",
        "MEDIUM" => "Medium",
        "HIGH" => "High",
        "LOW" => "Low (recommended)",
        _ => "Model default"
    };

    private static string DisplayToLevel(string display) => display switch
    {
        "Minimal" => "MINIMAL",
        "Medium" => "MEDIUM",
        "High" => "HIGH",
        "Low (recommended)" => "LOW",
        _ => string.Empty
    };

    public IReadOnlyList<string> ThemeChoices { get; } = new[]
    {
        "System",
        "Dark",
        "Light"
    };

    public Action<string>? ThemeChangeRequested { get; set; }

    public Func<bool, Task<bool>>? StartWithWindowsRequested { get; set; }

    private void LoadFromSettings()
    {
        var s = _settings.Settings;
        Host = s.Host;
        Port = s.Port;
        Model = s.Model;
        Theme = s.Theme;
        MinimizeToTray = s.MinimizeToTray;

        // The registry is the source of truth: the user may have removed the Run entry by hand
        // or a previous install left it behind.
        StartWithWindows = AiStudioProxy.Services.StartWithWindows.IsEnabled();
        s.StartWithWindows = StartWithWindows;

        StartOnLaunch = s.StartOnLaunch;
        RotationStrategy = s.RotationStrategy;
        ThinkingLevel = LevelToDisplay(s.ThinkingLevel);
        IncludeThoughts = s.IncludeThoughts;
        CooldownSeconds = s.AccountCooldownSeconds;
        TimeoutSeconds = s.TimeoutSeconds;
        UpstreamProxy = s.UpstreamProxy ?? string.Empty;
        LegacyAliases = s.LegacyAliases;
        IsDirty = false;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var s = _settings.Settings;
        var hostChanged = s.Host != Host.Trim() || s.Port != Port;

        s.Host = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim();
        s.Port = Port;
        s.Model = Model;
        s.Theme = Theme;
        s.MinimizeToTray = MinimizeToTray;
        s.StartWithWindows = StartWithWindows;
        s.StartOnLaunch = StartOnLaunch;
        s.RotationStrategy = RotationStrategy;
        s.ThinkingLevel = DisplayToLevel(ThinkingLevel);
        s.IncludeThoughts = IncludeThoughts;
        s.AccountCooldownSeconds = CooldownSeconds;
        s.TimeoutSeconds = TimeoutSeconds;
        s.UpstreamProxy = string.IsNullOrWhiteSpace(UpstreamProxy) ? null : UpstreamProxy.Trim();
        s.LegacyAliases = LegacyAliases;

        _settings.Save();
        IsDirty = false;

        ThemeChangeRequested?.Invoke(Theme);

        if (StartWithWindowsRequested is not null)
            await StartWithWindowsRequested(StartWithWindows);
        if (hostChanged && _proxy.IsRunning)
        {
            try
            {
                await _proxy.RestartAsync();
                _notifications.Success("Settings saved", "The proxy restarted on the new endpoint.");
                return;
            }
            catch (Exception ex)
            {
                _notifications.Error("Restart failed", ex.Message);
                return;
            }
        }

        _notifications.Success("Settings saved", "Your changes are active.");
    }

    [RelayCommand]
    private void Reload()
    {
        LoadFromSettings();
        _notifications.Show("Settings reloaded", "Unsaved edits were discarded.");
    }

    [RelayCommand]
    private void OpenStateFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _settings.StateDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _notifications.Error("Could not open the folder", ex.Message);
        }
    }

    partial void OnHostChanged(string value) => IsDirty = true;
    partial void OnPortChanged(int value) => IsDirty = true;
    partial void OnModelChanged(string value) => IsDirty = true;
    partial void OnThemeChanged(string value) => IsDirty = true;
    partial void OnMinimizeToTrayChanged(bool value) => IsDirty = true;
    partial void OnStartWithWindowsChanged(bool value) => IsDirty = true;
    partial void OnStartOnLaunchChanged(bool value) => IsDirty = true;
    partial void OnRotationStrategyChanged(string value) => IsDirty = true;
    partial void OnThinkingLevelChanged(string value) => IsDirty = true;
    partial void OnIncludeThoughtsChanged(bool value) => IsDirty = true;
    partial void OnCooldownSecondsChanged(double value) => IsDirty = true;
    partial void OnTimeoutSecondsChanged(double value) => IsDirty = true;
    partial void OnUpstreamProxyChanged(string value) => IsDirty = true;
    partial void OnLegacyAliasesChanged(bool value) => IsDirty = true;
}
