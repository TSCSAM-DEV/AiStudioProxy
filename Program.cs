using System;
using AiStudioProxy.Services;
using AiStudioProxy.ViewModels;
using AiStudioProxy.Views;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;

namespace AiStudioProxy;

internal static class Program
{
    // A tray app is easy to launch twice (autostart plus a Start-menu click). The second
    // process would fight the first for port 5050 and add a duplicate tray icon, so the
    // loser hands a wake-up signal to the winner and exits instead.
    private const string InstanceMutexName = @"Local\AiStudioProxy.SingleInstance";
    private const string ActivateEventName = @"Local\AiStudioProxy.Activate";

    [STAThread]
    public static int Main(string[] args)
    {
        using var instanceLock = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirstInstance);

        if (!isFirstInstance)
        {
            SignalRunningInstance();
            return 0;
        }

        // Created before the window exists so an early second launch still finds something to set.
        try
        {
            ActivateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        }
        catch
        {
            ActivateSignal = null;
        }

        var services = new ServiceCollection();

        services.AddSingleton<AppSettingsService>(_ => new AppSettingsService());
        services.AddSingleton<SecureStorageService>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<GoogleAuthService>(sp =>
            new GoogleAuthService(sp.GetRequiredService<AppSettingsService>().StateDir));
        services.AddSingleton<AccountManagerService>(sp =>
        {
            var manager = new AccountManagerService(
                sp.GetRequiredService<AppSettingsService>(),
                sp.GetRequiredService<SecureStorageService>(),
                sp.GetRequiredService<GoogleAuthService>());
            manager.LoadRegistry();
            return manager;
        });
        services.AddSingleton<ProxyServerService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<AccountsViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddSingleton<MainWindow>(sp =>
        {
            var window = new MainWindow();
            window.Attach(
                sp.GetRequiredService<MainViewModel>(),
                sp.GetRequiredService<NotificationService>());
            return window;
        });

        App.Services = services.BuildServiceProvider();

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// Auto-reset event the first instance listens on so a second launch can surface its window.
    /// </summary>
    internal static EventWaitHandle? ActivateSignal;

    private static void SignalRunningInstance()
    {
        try
        {
#pragma warning disable CA1416 // Named EventWaitHandle is a Windows concept; on Linux TryOpenExisting throws, caught below.
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var handle))
            {
                using (handle) handle.Set();
            }
#pragma warning restore CA1416
        }
        catch
        {
            // A failed hand-off still leaves the first instance running; nothing else to do.
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
