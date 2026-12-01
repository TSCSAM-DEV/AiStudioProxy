using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Models;
using AiStudioProxy.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiStudioProxy.ViewModels;

public sealed partial class AccountsViewModel : ObservableObject
{
    private readonly AccountManagerService _accounts;
    private readonly GoogleAuthService _auth;
    private readonly ProxyServerService _proxy;
    private readonly NotificationService _notifications;

    // AccountsChanged fires from request threads and from rotation. Reloading synchronously on
    // every one of those rebuilt the ObservableCollection off the UI thread, which corrupts the
    // ItemsControl (cards duplicated) and can throw "call from invalid thread" inside the proxy
    // request itself. One queued reload per UI frame is enough for a card list.
    private int _reloadQueued;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = string.Empty;
    [ObservableProperty] private bool _isRefreshingQuota;

    // Cancellation for the interactive sign-in flow; the busy strip's Cancel button triggers it.
    private CancellationTokenSource? _signInCts;

    public AccountsViewModel(AccountManagerService accounts, GoogleAuthService auth,
        ProxyServerService proxy, NotificationService notifications)
    {
        _accounts = accounts;
        _auth = auth;
        _proxy = proxy;
        _notifications = notifications;

        _accounts.AccountsChanged += QueueReload;
        _accounts.RotationChanged += QueueReload;
        _proxy.QuotaChanged += QueueReload;
        _proxy.RunningChanged += OnRunningChanged;

        Reload();
    }

    public ObservableCollection<AccountCardViewModel> Items { get; } = new();

    public bool IsEmpty => Items.Count == 0;
    public bool HasItems => Items.Count > 0;

    partial void OnSearchTextChanged(string value) => Reload();

    private void OnRunningChanged(bool running)
    {
        QueueReload();

        // Quota needs a signed-in account and a live channel; reading it the moment the proxy comes
        // up means the cards are populated before the user opens the page.
        if (running) _ = RefreshQuotaAsync();
    }

    /// <summary>
    /// Queues a single reload on the UI thread. Repeated signals between frames collapse into one.
    /// </summary>
    private void QueueReload()
    {
        if (Interlocked.Exchange(ref _reloadQueued, 1) == 1) return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _reloadQueued, 0);
            Reload();
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        BusyText = "Opening Google sign-in...";
        _signInCts = new CancellationTokenSource();

        try
        {
            var account = await _auth.SignInAsync(text => BusyText = text, _signInCts.Token);
            _accounts.AddAccount(account);
            _notifications.Success("Account added", account.Label + " is ready to serve requests.");
            await RefreshQuotaAsync();
        }
        catch (OperationCanceledException)
        {
            _notifications.Warning("Sign-in cancelled", "No account was added.");
        }
        catch (Exception ex)
        {
            _notifications.Error("Could not add the account", ex.Message);
        }
        finally
        {
            _signInCts?.Dispose();
            _signInCts = null;
            BusyText = string.Empty;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        // Aborts the loopback wait in SignInAsync; the listener closes via its using scope and
        // AddAccountAsync reports the cancellation through the notification path.
        _signInCts?.Cancel();
    }

    [RelayCommand]
    private async Task RefreshQuotaAsync()
    {
        if (IsRefreshingQuota) return;
        if (_accounts.Count == 0) return;

        IsRefreshingQuota = true;

        try
        {
            await _proxy.RefreshAllQuotasAsync();
        }
        catch (Exception ex)
        {
            _notifications.Error("Could not read quota", ex.Message);
        }
        finally
        {
            IsRefreshingQuota = false;
            Reload();
        }
    }

    [RelayCommand]
    private void Remove(AccountCardViewModel? card)
    {
        if (card is null) return;

        var label = card.Label;
        _accounts.RemoveAccount(card.Account);
        _notifications.Show("Account removed", label + " was removed.");
    }

    [RelayCommand]
    private void Toggle(AccountCardViewModel? card)
    {
        if (card is null) return;

        _accounts.SetEnabled(card.Account, !card.Account.IsEnabled);
        _notifications.Show(
            card.Account.IsEnabled ? "Account enabled" : "Account disabled",
            card.Account.Label);
    }

    public void Reload()
    {
        // Defensive: a caller that is not the UI thread must not touch Items.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            QueueReload();
            return;
        }

        var states = _accounts.AccountStates().ToDictionary(s => s.Id, StringComparer.Ordinal);
        var filter = SearchText.Trim();

        // In-place reconciliation instead of Clear() + Add(): clearing a bound collection makes the
        // ItemsControl tear down and rebuild every container, which is what produced the duplicated
        // cards. Existing cards are updated, missing ones inserted, removed ones dropped.
        var desired = new List<CardState>();

        foreach (var account in _accounts.Accounts)
        {
            if (filter.Length > 0 &&
                !account.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !account.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            states.TryGetValue(account.Id, out var state);
            desired.Add(new CardState(account, state?.Serving ?? false, state?.CooldownSeconds ?? 0,
                _proxy.CachedQuota(account.Id)));
        }

        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (desired.Any(d => d.Account.Id == Items[i].Account.Id)) continue;
            Items.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var target = desired[i];
            var existingIndex = IndexOf(target.Account.Id);

            if (existingIndex < 0)
            {
                Items.Insert(Math.Min(i, Items.Count), new AccountCardViewModel(
                    target.Account, target.Serving, target.CooldownSeconds, target.Quota));
                continue;
            }

            Items[existingIndex].Update(target.Account, target.Serving, target.CooldownSeconds, target.Quota);
            if (existingIndex != i) Items.Move(existingIndex, i);
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
    }

    private int IndexOf(string accountId)
    {
        for (var i = 0; i < Items.Count; i++)
            if (Items[i].Account.Id == accountId)
                return i;
        return -1;
    }

    private readonly record struct CardState(
        GoogleAccount Account,
        bool Serving,
        double CooldownSeconds,
        ProxyServerService.QuotaSnapshot? Quota);
}

public sealed partial class AccountCardViewModel : ObservableObject
{
    public AccountCardViewModel(GoogleAccount account, bool serving, double cooldownSeconds,
        ProxyServerService.QuotaSnapshot? quota)
    {
        Account = account;
        IsServing = serving;
        CooldownSeconds = cooldownSeconds;
        ApplyQuota(quota);
    }

    public GoogleAccount Account { get; private set; }

    public string Label => Account.Label;
    public string Initials => Account.Initials;
    public string Backend => Account.Backend == "androidstudio" ? "Android Studio" : Account.Backend;
    public string AddedDisplay => "Added " + Account.AddedDisplay;
    public string LastUsedDisplay => "Last used " + Account.LastUsedDisplay;
    public bool IsEnabled => Account.IsEnabled;

    [ObservableProperty] private bool _isServing;
    [ObservableProperty] private double _cooldownSeconds;

    public ObservableCollection<ModelQuotaRow> QuotaRows { get; } = new();

    public bool HasQuota => QuotaRows.Count > 0;
    public bool HasQuotaError => !string.IsNullOrEmpty(QuotaError);
    public string QuotaError { get; private set; } = string.Empty;

    public string QuotaCaption
    {
        get
        {
            if (HasQuotaError) return "Quota unavailable";
            if (QuotaRows.Count == 0) return "Quota not read yet";
            return QuotaFetchedAt is { } when
                ? "Remaining quota · read " + when.ToLocalTime().ToString("HH:mm")
                : "Remaining quota";
        }
    }

    public DateTimeOffset? QuotaFetchedAt { get; private set; }

    public bool IsCoolingDown => CooldownSeconds > 0;

    public string StatusText => !IsEnabled
        ? "Disabled"
        : IsCoolingDown
            ? "Cooldown " + Math.Ceiling(CooldownSeconds).ToString("0") + "s"
            : IsServing
                ? "Serving"
                : "Ready";

    public string StatusKey => !IsEnabled ? "idle" : IsCoolingDown ? "warning" : IsServing ? "success" : "idle";

    public string ToggleLabel => IsEnabled ? "Disable" : "Enable";

    partial void OnIsServingChanged(bool value) => RaiseStatus();
    partial void OnCooldownSecondsChanged(double value) => RaiseStatus();

    private void RaiseStatus()
    {
        OnPropertyChanged(nameof(IsCoolingDown));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusKey));
    }

    public void Update(GoogleAccount account, bool serving, double cooldownSeconds,
        ProxyServerService.QuotaSnapshot? quota)
    {
        var identityChanged = Account.Email != account.Email || Account.Name != account.Name;

        Account = account;
        IsServing = serving;
        CooldownSeconds = cooldownSeconds;
        ApplyQuota(quota);

        if (!identityChanged) return;

        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(LastUsedDisplay));
    }

    private void ApplyQuota(ProxyServerService.QuotaSnapshot? quota)
    {
        QuotaRows.Clear();
        QuotaError = string.Empty;
        QuotaFetchedAt = null;

        if (quota is not null)
        {
            QuotaFetchedAt = quota.FetchedAt;
            QuotaError = quota.Error ?? string.Empty;

            foreach (var bucket in quota.Buckets.OrderByDescending(b => b.RemainingFraction))
                QuotaRows.Add(new ModelQuotaRow(bucket));
        }

        OnPropertyChanged(nameof(HasQuota));
        OnPropertyChanged(nameof(HasQuotaError));
        OnPropertyChanged(nameof(QuotaCaption));
        OnPropertyChanged(nameof(QuotaFetchedAt));
    }
}

/// <summary>One model's remaining quota, rendered as a labelled bar under an account card.</summary>
public sealed class ModelQuotaRow
{
    public ModelQuotaRow(ModelQuota quota)
    {
        Model = quota.Model;
        Name = string.IsNullOrWhiteSpace(quota.DisplayName) ? quota.Model : quota.DisplayName;
        Percent = quota.RemainingPercent;
        PercentText = quota.RemainingPercent.ToString("0.#") + "%";
        ResetText = "resets " + quota.ResetDisplay;
        StatusKey = quota.Status switch
        {
            "Healthy" => "success",
            "Low" => "warning",
            _ => "danger"
        };
    }

    public string Model { get; }
    public string Name { get; }
    public double Percent { get; }
    public string PercentText { get; }
    public string ResetText { get; }
    public string StatusKey { get; }
}
