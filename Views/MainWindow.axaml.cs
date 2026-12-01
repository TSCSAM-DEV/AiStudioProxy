using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AiStudioProxy.Services;
using AiStudioProxy.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;

namespace AiStudioProxy.Views;

public partial class MainWindow : AppWindow
{
    private TrayIcon? _tray;
    private MainViewModel? _viewModel;
    private bool _allowClose;
    private RegisteredWaitHandle? _activateWait;

    // A TrayIcon without an Icon renders as an empty slot in the notification area: the menu still
    // opens from the invisible hit target, so the app looks like it has no tray presence at all.
    // Window.Icon wants an IImage and TrayIcon.Icon wants a WindowIcon, so both are built once.
    private static readonly Bitmap? AppBitmap = LoadAppBitmap();

    private static readonly WindowIcon? AppTrayIcon =
        AppBitmap is null ? null : new WindowIcon(AppBitmap);

    private static Bitmap? LoadAppBitmap()
    {
        try
        {
            return new Bitmap(AssetLoader.Open(new Uri("avares://AiStudioProxy/Resources/app.ico")));
        }
        catch
        {
            return RenderFallbackIcon();
        }
    }

    /// <summary>
    /// Draws a stand-in glyph when app.ico is missing or cannot be decoded. A null tray icon renders
    /// as an invisible slot whose menu still opens, so the app looked like it had no tray presence.
    /// </summary>
    private static Bitmap? RenderFallbackIcon()
    {
        try
        {
            const int size = 32;
            var target = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));

            using (var ctx = target.CreateDrawingContext())
            {
                var background = new SolidColorBrush(Color.Parse("#2D6CDF"));
                ctx.DrawRectangle(background, null, new RoundedRect(new Rect(0, 0, size, size), 7));

                var glyph = new FormattedText("AI", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                    15, Brushes.White);

                ctx.DrawText(glyph, new Point((size - glyph.Width) / 2, (size - glyph.Height) / 2));
            }

            return target;
        }
        catch
        {
            return null;
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        if (AppBitmap is not null) Icon = AppBitmap;
        TitleBar.ExtendsContentIntoTitleBar = true;
        TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;

        Opened += OnOpened;
        Closing += OnClosing;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Attach(MainViewModel viewModel, NotificationService notifications)
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        viewModel.CopyRequested += text => CopyToClipboard(text);
        viewModel.ExitRequested = ExitApplication;

        if (viewModel.SettingsVm is { } settings)
        {
            settings.ThemeChangeRequested = theme => viewModel.ApplyTheme(theme);
            settings.StartWithWindowsRequested = ApplyStartWithWindowsAsync;
            this.FindControl<SettingsView>("SettingsPage")?.Attach(settings);
        }

        if (viewModel.LogsVm is { } logs)
            this.FindControl<LogsView>("LogsPage")?.Attach(logs);

        notifications.Raised += OnNoticeRaised;

        BuildTray(viewModel);
        Navigate("Accounts");
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_viewModel is not { } viewModel) return;

        viewModel.ApplyTheme(viewModel.SettingsVm?.Theme ?? "System");

        if (viewModel.SettingsVm?.StartOnLaunch == true && !viewModel.IsRunning)
            _ = viewModel.ToggleCommand.ExecuteAsync(null);

        ListenForActivation();

        // Autostart registers "<exe>" --minimized; honour it by going straight to the tray.
        if (StartedMinimized())
            Hide();
    }

    /// <summary>
    /// A second process exits immediately; this listener turns its signal into a window
    /// restore, so re-launching the app from the Start menu behaves like a normal activation.
    /// </summary>
    private void ListenForActivation()
    {
        var signal = Program.ActivateSignal;
        if (signal is null || _activateWait is not null) return;

        _activateWait = ThreadPool.RegisterWaitForSingleObject(signal,
            (_, _) => RestoreFromTray(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private static bool StartedMinimized()
    {
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/minimized", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-m", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (_viewModel?.SettingsVm?.MinimizeToTray != true) return;
        if (_viewModel?.IsRunning != true) return;

        e.Cancel = true;
        Hide();
    }

    private void Nav_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag }) Navigate(tag);
    }

    private void Navigate(string tag)
    {
        var accounts = this.FindControl<AccountsView>("AccountsPage");
        var logs = this.FindControl<LogsView>("LogsPage");
        var settings = this.FindControl<SettingsView>("SettingsPage");
        var about = this.FindControl<AboutView>("AboutPage");

        if (accounts is not null) accounts.IsVisible = tag == "Accounts";
        if (logs is not null) logs.IsVisible = tag == "Logs";
        if (settings is not null) settings.IsVisible = tag == "Settings";
        if (about is not null) about.IsVisible = tag == "About";

        if (tag == "Accounts" && _viewModel?.AccountsVm is { } accountsVm)
        {
            accountsVm.Reload();
            accountsVm.RefreshQuotaCommand.Execute(null);
        }
    }

    // -------------------------------------------------------------------- notices

    private void OnNoticeRaised(Notice notice) => Dispatcher.UIThread.Post(() =>
    {
        // The notice strip is built from stock controls (see MainWindow.axaml): FluentAvalonia's
        // InfoBar localization service constructs CultureInfo("en-US"), which throws under
        // InvariantGlobalization before the window ever appears.
        var bar = this.FindControl<Border>("ShellNotice");
        if (bar is null) return;

        var title = this.FindControl<TextBlock>("ShellNoticeTitle");
        var message = this.FindControl<TextBlock>("ShellNoticeMessage");
        var dot = this.FindControl<Border>("ShellNoticeDot");
        if (title is null || message is null || dot is null) return;

        title.Text = notice.Title;
        message.Text = notice.Message;

        var accent = notice.Level switch
        {
            NoticeLevel.Success => SuccessBrush,
            NoticeLevel.Warning => WarningBrush,
            NoticeLevel.Error => DangerBrush,
            _ => AccentBrush
        };
        dot.Background = accent;
        title.Foreground = accent;

        bar.IsVisible = true;
    });

    private static IBrush? _successBrush, _warningBrush, _dangerBrush, _accentBrush;

    private static IBrush SuccessBrush => _successBrush ??= ResolveBrush("SuccessBrush");
    private static IBrush WarningBrush => _warningBrush ??= ResolveBrush("WarningBrush");
    private static IBrush DangerBrush => _dangerBrush ??= ResolveBrush("DangerBrush");
    private static IBrush AccentBrush => _accentBrush ??= ResolveBrush("AccentBrush");

    private static IBrush ResolveBrush(string key) =>
        Application.Current?.TryGetResource(key, null, out var value) == true && value is IBrush brush
            ? brush
            : Brushes.Gray;

    private void ShellNoticeClose_OnClick(object? sender, RoutedEventArgs e)
    {
        var bar = this.FindControl<Border>("ShellNotice");
        if (bar is not null) bar.IsVisible = false;
    }

    // ----------------------------------------------------------------------- tray

    private void BuildTray(MainViewModel viewModel)
    {
        var menu = new NativeMenu();

        var openItem = new NativeMenuItem("Open AI Studio Proxy");
        openItem.Click += (_, _) => RestoreFromTray();
        menu.Add(openItem);

        var toggleItem = new NativeMenuItem("Start or stop the proxy");
        toggleItem.Click += async (_, _) => await viewModel.ToggleCommand.ExecuteAsync(null);
        menu.Add(toggleItem);

        menu.Add(new NativeMenuItemSeparator());

        var copyUrl = new NativeMenuItem("Copy endpoint");
        copyUrl.Click += (_, _) => CopyToClipboard(viewModel.ProxyUrl);
        menu.Add(copyUrl);

        var copyToken = new NativeMenuItem("Copy API token");
        copyToken.Click += (_, _) => CopyToClipboard(viewModel.ProxyToken);
        menu.Add(copyToken);

        menu.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem("Exit");
        exitItem.Click += (_, _) => ExitApplication();
        menu.Add(exitItem);

        _tray = new TrayIcon
        {
            ToolTipText = "AI Studio Proxy",
            Icon = AppTrayIcon,
            Menu = menu,
            IsVisible = true
        };

        _tray.Clicked += (_, _) => RestoreFromTray();

        if (Avalonia.Application.Current is { } app)
            TrayIcon.SetIcons(app, new TrayIcons { _tray });
    }

    private void RestoreFromTray() => Dispatcher.UIThread.Post(() =>
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    });

    private void ExitApplication()
    {
        _allowClose = true;

        Dispatcher.UIThread.Post(() =>
        {
            if (_activateWait is not null)
            {
                _activateWait.Unregister(null);
                _activateWait = null;
            }

            Program.ActivateSignal?.Dispose();
            Program.ActivateSignal = null;

            if (_tray is not null)
            {
                _tray.IsVisible = false;
                _tray.Dispose();
                _tray = null;
            }

            if (Avalonia.Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
            else
                Close();
        });
    }

    private static async Task<bool> ApplyStartWithWindowsAsync(bool enabled)
    {
        await Task.Yield();
        return StartWithWindows.Apply(enabled);
    }

    private void CopyToClipboard(string text)
    {
        var clipboard = Clipboard;
        if (clipboard is not null) _ = clipboard.SetTextAsync(text ?? string.Empty);
    }
}
