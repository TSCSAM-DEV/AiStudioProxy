using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using AiStudioProxy.Models;
using AiStudioProxy.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiStudioProxy.ViewModels;

public sealed partial class LogsViewModel : ObservableObject
{
    private const int MaxEntries = 2000;

    [ObservableProperty] private bool _autoScroll = true;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private int _totalCount;

    private readonly ObservableCollection<ProxyLogEntry> _all = new();
    private int _pendingRefresh;

    public LogsViewModel(ProxyServerService proxy)
    {
        foreach (var entry in proxy.Snapshot) _all.Add(entry);
        Items = new ObservableCollection<ProxyLogEntry>(_all);
        TotalCount = Items.Count;

        proxy.LogEntryAdded += Add;
    }

    public ObservableCollection<ProxyLogEntry> Items { get; }

    public event Action? ScrollToEndRequested;

    public bool IsEmpty => Items.Count == 0;

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    /// <summary>
    /// Log entries arrive on Kestrel request threads. Appending to a bound ObservableCollection from
    /// those threads tears the ItemsControl's container generation, so every entry is marshalled and
    /// the refresh is coalesced: a burst of requests produces one UI update per frame.
    /// </summary>
    public void Add(ProxyLogEntry entry)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Add(entry), DispatcherPriority.Background);
            return;
        }

        _all.Add(entry);
        while (_all.Count > MaxEntries) _all.RemoveAt(0);

        TotalCount = _all.Count;

        if (Interlocked.Exchange(ref _pendingRefresh, 1) == 1) return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _pendingRefresh, 0);
            ApplyFilter();

            if (AutoScroll) ScrollToEndRequested?.Invoke();
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        Items.Clear();
        TotalCount = 0;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void ApplyFilter()
    {
        var filtered = _all.Where(Matches).ToList();

        // Reconcile rather than clear+refill so the scroll position and the selected row survive a
        // filter change.
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!filtered.Contains(Items[i]))
                Items.RemoveAt(i);

        for (var i = 0; i < filtered.Count; i++)
        {
            if (i < Items.Count && ReferenceEquals(Items[i], filtered[i])) continue;
            if (Items.Contains(filtered[i])) continue;
            Items.Insert(Math.Min(i, Items.Count), filtered[i]);
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    private bool Matches(ProxyLogEntry entry)
    {
        if (string.IsNullOrWhiteSpace(FilterText)) return true;

        var needle = FilterText.Trim();
        return entry.Path.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || entry.Model.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || entry.Account.Contains(needle, StringComparison.OrdinalIgnoreCase)
               || entry.StatusCode.ToString().Contains(needle, StringComparison.Ordinal);
    }
}
