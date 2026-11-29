using System;
using System.Diagnostics;
using System.Reflection;
using AiStudioProxy.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiStudioProxy.ViewModels;

/// <summary>
/// Static identity of the build. The version comes from the assembly so bumping it in the project
/// file is the only edit needed for a release; nothing is duplicated here.
/// </summary>
public sealed partial class AboutViewModel : ObservableObject
{
    private const string FallbackVersion = "0.1.0";

    private readonly NotificationService _notifications;

    public AboutViewModel(NotificationService notifications)
    {
        _notifications = notifications;
        Version = ResolveVersion();
    }

    public string AppName => "AI Studio Proxy";

    public string Version { get; }

    public string VersionLabel => "v" + Version;

    /// <summary>The one-line description shown under the app name.</summary>
    public string Tagline =>
        "A local, OpenAI-compatible proxy for Gemini models that signs in with your own Google account.";

    public string BuildLine =>
        "Built with .NET 8 and Avalonia. Self-contained: no Python runtime, no virtualenv, one executable.";

    public string Copyright => "Copyright \u00A9 2026 TSCSAM";

    [RelayCommand]
    private void OpenLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return;

        // Only ever hand http(s) to the shell: a file:// or custom scheme arriving here would be an
        // arbitrary local launch, and the About page has no business doing that.
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _notifications.Error("Could not open the link", ex.Message);
        }
    }

    private static string ResolveVersion()
    {
        var assembly = typeof(AboutViewModel).Assembly;

        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            // SourceLink appends "+<commit>" to the informational version; that is not user facing.
            var plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        if (assembly.GetName().Version is { } version)
        {
            return version.Build > 0
                ? $"{version.Major}.{version.Minor}.{version.Build}"
                : $"{version.Major}.{version.Minor}";
        }

        return FallbackVersion;
    }
}
