using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using ValheimServerGUI.App.Infrastructure;
using ValheimServerGUI.App.Startup;
using ValheimServerGUI.App.Styles;
using ValheimServerGUI.App.ViewModels;
using ValheimServerGUI.App.Views;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;
using ValheimServerGUI.Tools.Logging;

namespace ValheimServerGUI.App;

public partial class App : Application
{
    private IServiceProvider? _services;

    /// <summary>Used by the Avalonia visual designer / test harness, which construct the App without a provider.</summary>
    public App()
    {
    }

    /// <summary>Composition-root constructor: the running app is handed the fully-built provider from <c>Program.Main</c>.</summary>
    public App(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>The running <see cref="App"/> instance (the desktop lifetime constructs it).</summary>
    internal static App Instance => (App)Current!;

    /// <summary>The DI provider. Lazily builds a default one for the designer / any host that did not inject one.</summary>
    public IServiceProvider Services => _services ??= ServiceConfiguration.BuildServiceProvider(Array.Empty<string>());

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        RegisterGlobalExceptionHandlers();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The app lives until the last window closes (multi-window). The splash is shown first,
            // then closed once the main window(s) are up, so the count never hits zero mid-startup.
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            // Servers are shared app-wide and outlive individual windows, so the save-flush guard lives here
            // (app shutdown) rather than per-window close.
            desktop.ShutdownRequested += OnShutdownRequested;
            HandleTerminationSignals(desktop);

            // Subscribed before anything loads the preferences; shown once there is a window to show it over.
            _preferencesNotices = new PreferencesNotices(Services.GetRequiredService<IUserPreferencesProvider>());
            _ = StartShellAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private PreferencesNotices? _preferencesNotices;

    /// <summary>Completes once any settings problem found during startup has been shown and closed.</summary>
    internal Task StartupNoticesClosed => _preferencesNotices?.StartupNoticesClosed ?? Task.CompletedTask;

    // Kept for the app's lifetime: a registration stops working once it is collected.
    private readonly List<PosixSignalRegistration> _signalRegistrations = new();
    private bool _terminating;

    // On Linux a logout, a system shutdown, or a plain `kill` ends the app with a signal, whose default is to exit at
    // once and leave the servers running unattended. Take the graceful way out instead. (Windows reports the end of
    // the session through ShutdownRequested.)
    private void HandleTerminationSignals(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
        {
            _signalRegistrations.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_terminating) return;
                    _terminating = true;
                    Services.GetRequiredService<IApplicationLogger>().Information("Received {signal}, shutting down application", signal);
                    _ = StopAllThenShutdownAsync(desktop, Services.GetRequiredService<IServerManager>());
                });
            }));
        }
    }

    private bool _shutdownApproved;
    private bool _exitPromptOpen;

    // Safe shutdown, aggregated over every running server. Two entry points:
    //
    // 1. OnMainWindowClosing — the user closes the last main window (title-bar X, tray Close). The question is asked
    //    HERE, while the window still exists: the close is cancelled, the prompt is owned by (and centered on) that
    //    window, and Yes stops every server before exiting while No simply leaves the window open.
    // 2. OnShutdownRequested — Avalonia's app-level shutdown. On a window close it only fires AFTER the last window has
    //    been destroyed, so it must never prompt: with no window left, a prompt has no owner, and closing that prompt
    //    is itself "the last window closed", which re-raises this event (an endless prompt loop). It only flushes
    //    saves: an OS shutdown / logoff, or any exit that bypassed the window prompt, stops servers gracefully first.
    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_shutdownApproved) return;
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

        var manager = Services.GetRequiredService<IServerManager>();
        if (manager.All.All(s => s.Status == ServerStatus.Stopped))
        {
            Services.GetRequiredService<IApplicationLogger>().Information("Shutting down application");
            manager.StopAllAndDispose(); // all Stopped already → returns immediately
            _shutdownApproved = true;
            return;
        }

        e.Cancel = true;
        _ = StopAllThenShutdownAsync(desktop, manager);
    }

    /// <summary>
    /// Called from a main window's <see cref="Window.Closing"/>. When it is the last main window and a server is still
    /// running or stopping, cancels the close and asks what to do (see <see cref="OnShutdownRequested"/>).
    /// </summary>
    internal void OnMainWindowClosing(Window window, WindowClosingEventArgs e)
    {
        if (_shutdownApproved) return;
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

        // Another main window stays open: closing this one doesn't exit the app, and servers outlive windows.
        if (desktop.Windows.OfType<MainWindow>().Any(w => w != window)) return;

        var manager = Services.GetRequiredService<IServerManager>();
        var statuses = manager.All.Select(s => s.Status).ToList();
        if (statuses.All(s => s == ServerStatus.Stopped)) return; // nothing to flush: close normally

        e.Cancel = true;
        if (_exitPromptOpen) return; // a second close click while the prompt is already up
        _ = ConfirmExitAsync(window, desktop, manager, statuses);
    }

    private async Task ConfirmExitAsync(
        Window window, IClassicDesktopStyleApplicationLifetime desktop, IServerManager manager, IReadOnlyCollection<ServerStatus> statuses)
    {
        _exitPromptOpen = true;
        CloseDecision decision;
        try
        {
            decision = await CloseDecider.DecideAsync(
                statuses, message => MessageBox.ConfirmAsync(window, Strings.Prompt_Warning_Title, message));
        }
        finally
        {
            _exitPromptOpen = false;
        }

        switch (decision)
        {
            case CloseDecision.Cancel:
                return; // the close was cancelled; the window stays open

            case CloseDecision.Proceed: // "exit anyway" while a server is still shutting down
                Services.GetRequiredService<IApplicationLogger>().Information("Shutting down application");
                _shutdownApproved = true;
                desktop.Shutdown();
                return;

            case CloseDecision.StopThenClose:
                await StopAllThenShutdownAsync(desktop, manager);
                return;
        }
    }

    private async Task StopAllThenShutdownAsync(IClassicDesktopStyleApplicationLifetime desktop, IServerManager manager)
    {
        // Off the UI thread: block until every server reports Stopped (the graceful world-save flush
        // completes; returning early loses the save), then approve and re-trigger the shutdown. No scheduled
        // restart may bring a server back up meanwhile.
        Services.GetRequiredService<ScheduledRestartService>().Dispose();
        Services.GetRequiredService<CrashRestartService>().Dispose();
        Services.GetRequiredService<DiscordNotifier>().Dispose();
        await Task.Run(manager.StopAllAndDispose);
        _shutdownApproved = true;
        Dispatcher.UIThread.Post(() => desktop.Shutdown());
    }

    /// <summary>
    /// Starts installing a downloaded update and exits. The caller has checked that no server is running, so there is
    /// nothing to flush; the installer (or the swapped portable exe) starts the new version once this process is gone.
    /// Throws, leaving the app running, when the install cannot start.
    /// </summary>
    internal void InstallUpdateAndExit(string downloadedFile)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

        Services.GetRequiredService<IAppUpdater>().LaunchInstall(downloadedFile);
        Services.GetRequiredService<IApplicationLogger>().Information("Shutting down application to install an update");
        Services.GetRequiredService<ScheduledRestartService>().Dispose();
        Services.GetRequiredService<CrashRestartService>().Dispose();
        Services.GetRequiredService<DiscordNotifier>().Dispose();
        _shutdownApproved = true;
        desktop.Shutdown();
    }

    /// <summary>The shortest time the splash stays up, so its steps can be read even when they all finish at once.</summary>
    private static readonly TimeSpan SplashMinimumTime = TimeSpan.FromSeconds(1.2);

    // Splash → async startup tasks → main window(s) → hide splash → begin serving second-launch forwards.
    private async Task StartShellAsync()
    {
        try
        {
            ApplyTheme(Services.GetRequiredService<IUserPreferencesProvider>().LoadPreferences().Theme);

            var splashViewModel = Services.GetRequiredService<SplashViewModel>();
            var splash = new SplashWindow(splashViewModel);
            splash.Show();

            var shownAt = System.Diagnostics.Stopwatch.StartNew();
            var coordinator = Services.GetRequiredService<ShellCoordinator>();
            await coordinator.RunStartupTasksAsync(splashViewModel);

            // The local steps take milliseconds: hold the finished list a moment so it can be read, not just flashed.
            var remaining = SplashMinimumTime - shownAt.Elapsed;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
            splashViewModel.ReportOpening();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); // paint it before the build
            coordinator.CreateAndShowStartupWindows();

            // The exe a portable update replaced, and the downloads, are no longer needed.
            Services.GetRequiredService<IAppUpdater>().CleanUpPreviousUpdate();

            // Profiles' daily restart times apply to every running server, whichever window shows it.
            Services.GetRequiredService<ScheduledRestartService>().Start();

            // A crashed server is started again by itself (when its profile allows it), whichever window shows it.
            Services.GetRequiredService<CrashRestartService>().Start();

            // Profiles with a Discord webhook tell their channel what their server does.
            Services.GetRequiredService<DiscordNotifier>().Start();

            // The startup check ran above; keep watching for new releases while the app stays open.
            Services.GetRequiredService<UpdateWatcher>().Start();

            splash.Close();
            _preferencesNotices?.ShowOver(() => WindowLocator.ActiveWindow);

            Services.GetRequiredService<IApplicationLogger>().Information(
                "ValheimServerGUI v{version} - Loaded OK", AssemblyHelper.GetApplicationVersion());

            var singleInstance = Services.GetRequiredService<SingleInstanceManager>();
            singleInstance.ArgsReceived += forwarded =>
                Dispatcher.UIThread.Post(() => coordinator.OpenOrFocusProfile(forwarded.FirstOrDefault()));
            singleInstance.StartListening();
        }
        catch (Exception ex)
        {
            HandleException(ex, "Startup failed");
        }
    }

    // Route the three unhandled-exception channels through the Core exception handler.
    private void RegisterGlobalExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                HandleException(ex, "Unhandled AppDomain exception");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            HandleException(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            HandleException(e.Exception, "Unhandled dispatcher exception");
            e.Handled = true;
        };
    }

    /// <summary>Applies the user's theme preference. Called at startup and when Preferences saves.</summary>
    public void ApplyTheme(AppTheme theme)
    {
        // Fluent only takes palettes for Light and Dark, and the Valheim variant inherits Dark's resources, so the
        // wood-and-gold palette is installed as Dark's while Valheim is the theme and removed for every other one.
        var fluent = Styles.OfType<FluentTheme>().FirstOrDefault();
        if (fluent is not null)
        {
            if (theme == AppTheme.Valheim) fluent.Palettes[ThemeVariant.Dark] = AppThemeVariants.CreateValheimPalette();
            else fluent.Palettes.Remove(ThemeVariant.Dark);
        }

        RequestedThemeVariant = theme switch
        {
            AppTheme.Light => ThemeVariant.Light,
            AppTheme.Dark => ThemeVariant.Dark,
            AppTheme.Valheim => AppThemeVariants.Valheim,
            _ => ThemeVariant.Default,
        };
    }

    private void HandleException(Exception ex, string context)
    {
        try
        {
            Services.GetRequiredService<IExceptionHandler>().HandleException(ex, context);
        }
        catch
        {
            // Never let the exception handler itself take the process down.
        }
    }
}
