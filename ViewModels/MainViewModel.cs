using System;
using System.Collections.Generic;
using AiStudioProxy.Models;
using AiStudioProxy.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiStudioProxy.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ProxyServerService _proxy;
    private readonly AccountManagerService _accounts;
    private readonly AppSettingsService _settings;
    private readonly NotificationService _notifications;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _proxyUrl = "http://127.0.0.1:5050";
    [ObservableProperty] private string _proxyToken = string.Empty;
    [ObservableProperty] private bool _tokenVisible;
    [ObservableProperty] private string _statusText = "Stopped";
    [ObservableProperty] private string _statusDetail = "Proxy is not running.";
    [ObservableProperty] private string _endpointDisplay = string.Empty;
    [ObservableProperty] private int _accountCount;
    [ObservableProperty] private string _currentAccount = "no account";

    public MainViewModel(
        ProxyServerService proxy,
        AccountManagerService accounts,
        AppSettingsService settings,
        NotificationService notifications,
        AccountsViewModel accountsVm,
        LogsViewModel logsVm,
        SettingsViewModel settingsVm,
        AboutViewModel aboutVm)
    {
        _proxy = proxy;
        _accounts = accounts;
        _settings = settings;
        _notifications = notifications;

        AccountsVm = accountsVm;
        LogsVm = logsVm;
        SettingsVm = settingsVm;
        AboutVm = aboutVm;

        _accounts.AccountsChanged += RefreshAccountSummary;
        _accounts.RotationChanged += RefreshAccountSummary;
        _proxy.LogEntryAdded += entry => LogsVm.Add(entry);

        ProxyToken = _proxy.PrepareToken();
        ProxyUrl = $"http://{_settings.Settings.Host}:{_settings.Settings.Port}";
        EndpointDisplay = ProxyUrl + "/v1";

        RefreshAccountSummary();
    }

    public AccountsViewModel AccountsVm { get; }
    public LogsViewModel LogsVm { get; }
    public SettingsViewModel SettingsVm { get; }
    public AboutViewModel AboutVm { get; }

    public string MaskedToken => TokenVisible ? ProxyToken : Mask(ProxyToken);

    public bool CanStart => !IsRunning && !IsBusy;
    public bool CanStop => IsRunning && !IsBusy;

    public event Action<string>? CopyRequested;

    /// <summary>
    /// Set by the window: the tray has to be torn down and the lifetime shut down, which only the
    /// window can do. The view model stays free of Avalonia lifetime types.
    /// </summary>
    public Action? ExitRequested { get; set; }

    [RelayCommand]
    private void Exit() => ExitRequested?.Invoke();

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    partial void OnProxyTokenChanged(string value) => OnPropertyChanged(nameof(MaskedToken));

    partial void OnTokenVisibleChanged(bool value) => OnPropertyChanged(nameof(MaskedToken));

    // ------------------------------------------------------------------ lifecycle

    [RelayCommand]
    private async System.Threading.Tasks.Task StartAsync()
    {
        if (IsRunning || IsBusy) return;

        IsBusy = true;
        try
        {
            await _proxy.StartAsync();
            ProxyToken = _proxy.ProxyToken;
            ProxyUrl = _proxy.BaseUrl ?? ProxyUrl;
            EndpointDisplay = ProxyUrl + "/v1";
            IsRunning = true;
            StatusText = "Running";
            StatusDetail = AccountCount == 0
                ? "Listening. Add a Google account to serve requests."
                : $"Serving as {CurrentAccount}";
            _notifications.Success("Proxy started", "Listening on " + ProxyUrl);
        }
        catch (Exception ex)
        {
            StatusText = "Stopped";
            StatusDetail = "Start failed: " + ex.Message;
            _notifications.Error("Could not start the proxy", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task StopAsync()
    {
        if (!IsRunning || IsBusy) return;

        IsBusy = true;
        try
        {
            await _proxy.StopAsync();
            IsRunning = false;
            StatusText = "Stopped";
            StatusDetail = "Proxy is not running.";
            _notifications.Show("Proxy stopped", "The local endpoint is closed.");
        }
        catch (Exception ex)
        {
            _notifications.Error("Could not stop the proxy", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ToggleAsync()
    {
        if (IsRunning) await StopAsync();
        else await StartAsync();
    }

    [RelayCommand]
    private void ToggleToken() => TokenVisible = !TokenVisible;

    [RelayCommand]
    private void RegenerateToken()
    {
        ProxyToken = _proxy.PrepareToken(rotate: true);
        _notifications.Warning("Token regenerated",
            "Every client must be reconfigured with the new token.");
    }

    [RelayCommand]
    private void CopyUrl() => CopyRequested?.Invoke(ProxyUrl);

    [RelayCommand]
    private void CopyToken() => CopyRequested?.Invoke(ProxyToken);

    [RelayCommand]
    private void CopyEndpoint() => CopyRequested?.Invoke(EndpointDisplay);

    // -------------------------------------------------------------------- helpers

    public void RefreshAccountSummary()
    {
        AccountCount = _accounts.Count;
        CurrentAccount = _accounts.Current?.Label ?? "no account";

        if (IsRunning && AccountCount > 0)
            StatusDetail = "Serving as " + CurrentAccount;
    }

    public void ApplyTheme(string theme)
    {
        if (Avalonia.Application.Current is not { } app) return;

        app.RequestedThemeVariant = theme switch
        {
            "Dark" => Avalonia.Styling.ThemeVariant.Dark,
            "Light" => Avalonia.Styling.ThemeVariant.Light,
            _ => Avalonia.Styling.ThemeVariant.Default
        };
    }

    private static string Mask(string token)
    {
        if (string.IsNullOrEmpty(token)) return "(none)";
        if (token.Length <= 16) return new string('•', token.Length);

        return token[..8] + new string('•', 20) + token[^4..];
    }
}
