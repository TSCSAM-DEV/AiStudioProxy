using System;
using AiStudioProxy.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AiStudioProxy.Views;
using Microsoft.Extensions.DependencyInjection;

namespace AiStudioProxy;

public partial class App : Application
{
    public static IServiceProvider? Services { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Services is not null)
        {
            var window = Services.GetRequiredService<MainWindow>();
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            // ShutdownRequested fires for desktop.Shutdown() and for the last window closing, which
            // covers the Exit button, the tray Exit item, and the title-bar close button. Without
            // this the Kestrel listener would outlive the UI process and keep port 5050 bound.
            desktop.ShutdownRequested += (_, _) => ShutdownServices();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Closing the app must also close the listening socket. Stopping is done through
    /// <see cref="ProxyServerService.ShutdownBlocking"/> because the shutdown event runs on the UI
    /// thread and a plain blocking wait there would deadlock on the captured context.
    /// </summary>
    private static void ShutdownServices()
    {
        if (Services?.GetService<ProxyServerService>() is { } proxy)
            proxy.ShutdownBlocking(TimeSpan.FromSeconds(5));
    }
}
