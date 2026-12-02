using System.Windows;
using System.Windows.Threading;
using SvuSessionsLauncher.Localization;
using SvuSessionsLauncher.Services;
using SvuSessionsLauncher.Theming;
using SvuSessionsLauncher.ViewModels;
using SvuSessionsLauncher.Views;

namespace SvuSessionsLauncher;

/// <summary>
/// Application entry point. Wires the services together and drives the
/// login &#8594; main &#8594; (sign out) &#8594; login loop.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan AutoSignInGrace = TimeSpan.FromSeconds(1.5);

    private AppSettings _settings = null!;
    private ICredentialStore _credentials = null!;
    private IWebDemoService _service = null!;
    private ISessionLauncher _launcher = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        StartupTrace.Mark("app:startup-enter");
        UiHeartbeat.Start();
        base.OnStartup(e);

        // Remove the retired Java engine's frame dump and legacy account lines
        // before the first new log line. See F-028.
        Log.CleanupLegacyDiagnostics();

        // Name the exact binary first. A live report is otherwise ambiguous
        // when an installed beta and a local bin build both exist.
        Log.Write(BuildIdentity.Describe());
        StartupTrace.Mark("app:identity-logged");

        DispatcherUnhandledException += (_, args) =>
            Log.Write($"Unhandled UI exception: {args.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Write($"Unhandled process exception: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Log.Write($"Unobserved task exception: {args.Exception}");

        // Start the embedded browser now so the first greeting (and, later, the
        // in-session loader) paints without paying a cold start on screen.
        WebViewRuntime.Prewarm();
        StartupTrace.Mark("app:webview-prewarm-requested");

        _settings = AppSettings.Load();
        _credentials = new DpapiCredentialStore();
        DisplayOptions.Use24HourClock = _settings.Use24HourClock;
        StartupTrace.Mark("app:settings-loaded");

        _service = new CachedWebDemoService(new SoapWebDemoService(_settings.ServiceUrl));
        _launcher = new LinktivitySessionLauncher();

        var savedLanguage = string.IsNullOrWhiteSpace(_settings.Language)
            ? Loc.Instance.DetectDefaultLanguage()
            : _settings.Language;
        Loc.Instance.Language = savedLanguage;

        // Loc ignores an unsupported code and keeps its current language. Write
        // the effective value back so a hand-edited or legacy setting cannot
        // disagree with what the app actually shows.
        if (!string.Equals(_settings.Language, Loc.Instance.Language, StringComparison.Ordinal))
        {
            _settings.Language = Loc.Instance.Language;
            _settings.Save();
        }

        // Apply the saved appearance and the script-based font before any window loads.
        ThemeManager.Apply(
            ThemeManager.Parse(_settings.Theme),
            _settings.Accent,
            _settings.Header,
            _settings.Ink,
            _settings.AccentHex);
        ThemeManager.ApplyFont();
        StartupTrace.Mark("app:theme-applied");

        await RunAppAsync();
    }

    private async Task RunAppAsync()
    {
        StartupTrace.Mark("flow:run-start");
        // Auto sign-in applies only to the very first prompt (the app start).
        // After the user signs out we show the sign-in window again but must not
        // immediately sign them back in, otherwise "sign out" would just loop.
        var firstRun = true;
        var updateChecked = false;
        Rect? lastMainBounds = null;

        while (true)
        {
            var allowAutoSignIn = firstRun;
            firstRun = false;

            var loginVm = new LoginViewModel(_service, _settings, _credentials, allowAutoSignIn);

            // The auto attempt starts without a window so a fast sign-in never
            // flashes the form. If it is still running after the grace period,
            // the window is shown in its existing busy state; it closes on
            // success and shows the error on failure.
            LoginWindow? login = null;
            var signedIn = false;
            void OnTutorBlocked(object? sender, EventArgs e)
            {
                if (login is { IsLoaded: true })
                {
                    MessageBox.Show(
                        login,
                        Loc.Instance["login.error.tutorBlocked"],
                        Loc.Instance["app.title"],
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(
                        Loc.Instance["login.error.tutorBlocked"],
                        Loc.Instance["app.title"],
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }

            loginVm.TutorBlocked += OnTutorBlocked;
            try
            {
                if (allowAutoSignIn && _settings.AutoSignIn)
                {
                    StartupTrace.Mark("flow:auto-signin-start");
                    var auto = loginVm.TryAutoSignInAsync();
                    if (await Task.WhenAny(auto, Task.Delay(AutoSignInGrace)) == auto)
                    {
                        await auto;
                    }

                    StartupTrace.Mark(
                        "flow:auto-signin-end result="
                        + (loginVm.AuthenticatedUser is { Length: > 0 } ? "signed-in" : "pending"));
                }

                var silent = loginVm.AuthenticatedUser is { Length: > 0 };

                if (!silent)
                {
                    StartupTrace.Mark("flow:login-create");
                    login = new LoginWindow { DataContext = loginVm };
                    login.PlaceOver(lastMainBounds);
                    StartupTrace.Mark("flow:login-created");

                    // Keep the sign-in surface visible while credentials are checked:
                    // the page already shows the busy state. Hiding it here made a
                    // slow or failed attempt look like the click did nothing.
                    void OnSignInStarted(object? sender, EventArgs e)
                    {
                        Log.Write("[flow] sign-in started");
                    }

                    void OnSignInFailed(object? sender, EventArgs e)
                    {
                        Log.Write("[flow] sign-in failed");
                        if (login is not { IsLoaded: true })
                        {
                            return;
                        }

                        if (!login.IsVisible)
                        {
                            login.Show();
                        }

                        login.Activate();
                    }

                    void OnSignedIn(object? sender, EventArgs e)
                    {
                        Log.Write("[flow] sign-in accepted");
                        signedIn = true;
                        login?.Close();
                    }

                    loginVm.SignInStarted += OnSignInStarted;
                    loginVm.SignInFailed += OnSignInFailed;
                    loginVm.SignedIn += OnSignedIn;

                    try
                    {
                        login.ShowDialog();
                        StartupTrace.Mark("flow:login-closed");
                        Log.Write($"[flow] login dialog closed; authenticated={loginVm.AuthenticatedUser is { Length: > 0 }}");
                        if (!signedIn)
                        {
                            Shutdown();
                            return;
                        }
                    }
                    finally
                    {
                        loginVm.SignInStarted -= OnSignInStarted;
                        loginVm.SignInFailed -= OnSignInFailed;
                        loginVm.SignedIn -= OnSignedIn;
                    }
                }
            }
            finally
            {
                loginVm.TutorBlocked -= OnTutorBlocked;
            }

            var user = loginVm.AuthenticatedUser ?? loginVm.Username;
            StartupTrace.Mark("flow:studio-create-start");
            var mainVm = new MainViewModel(_service, _launcher, _settings, user);

            var main = new MainStudioWindow { DataContext = mainVm };
            StartupTrace.Mark("flow:studio-created");

            // WPF assigns Application.MainWindow to the first window it creates
            // -- here that is the sign-in window, which is gone by now. Left
            // stale, the shell restores/foregrounds the launcher incorrectly
            // after a show-desktop (Win+D) minimise/restore cycle. Point it at
            // the real window.
            MainWindow = main;

            var signOut = false;
            var shuttingDown = false;
            ChatWindow? activeChat = null;
            ChatWindow? preloadedChat = null;
            mainVm.SignOut += (_, _) =>
            {
                lastMainBounds = new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight);
                signOut = true;
                main.Close();
            };
            mainVm.ExitRequested += (_, _) => main.Close();

            mainVm.SessionStarted += (_, bridge) =>
            {
                // Every window is an independent top-level window: opening or
                // closing the chat never locks, hides or pushes the launcher
                // around. The viewer is NOT shown here: it shows itself the
                // moment the first screen-share frame arrives, also independent.
                // No Owner: an owned window is permanently glued above its owner,
                // which made the launcher impossible to bring in front of the chat.
                var chat = preloadedChat is { IsClosed: false } ? preloadedChat : new ChatWindow(_settings);
                preloadedChat = null;

                var viewer = new ViewerWindow(bridge);

                // The connection is dropped first; both surfaces then fade out
                // together instead of snapping off one after the other.
                chat.SessionCloseRequested += async (_, _) =>
                {
                    try
                    {
                        await Task.WhenAll(
                            viewer.FadeOutAndCloseAsync(),
                            chat.FadeOutAndCloseAsync());
                    }
                    catch (Exception ex)
                    {
                        Log.Write($"session close sequence failed: {ex.Message}");
                    }
                };

                // The chat is unowned now, so closing the launcher must end the
                // session explicitly instead of relying on owner teardown.
                main.Closed += (_, _) => chat.Close();

                chat.Closed += (_, _) =>
                {
                    if (viewer.IsLoaded)
                    {
                        viewer.CloseForSession();
                    }
                    else
                    {
                        viewer.Dispose();
                    }

                    // Releasing the session lock lets the launcher join again.
                    mainVm.IsSessionActive = false;
                    if (chat.EndedUnexpectedly)
                    {
                        mainVm.NotifySessionEnded();
                    }

                    Log.Write("session chat closed");

                    if (!shuttingDown)
                    {
                        // Constructing a WPF window and starting WebView2 is
                        // expensive. Do it once the close fade and the studio's
                        // state push have settled, so the visible close path is
                        // not competing with the next window's cold start.
                        // ApplicationIdle also yields to active scrolling. If
                        // the user joins again before this runs, SessionStarted
                        // creates a chat on demand, so a skipped prewarm is safe.
                        main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            if (shuttingDown || mainVm.IsSessionActive
                                || preloadedChat is { IsClosed: false })
                            {
                                return;
                            }

                            var next = new ChatWindow(_settings);
                            next.Prewarm();
                            preloadedChat = next;
                        }));
                    }
                };

                // Joining is locked while a session is live so two sessions can
                // never run at once.
                mainVm.IsSessionActive = true;
                activeChat = chat;
                chat.ShowForSession(bridge);
            };

            // The main window is a normal top-level window too (not a modal
            // dialog), so opening/closing the other windows never hides or
            // disables it. We still block here until it closes to drive the
            // sign-out -> sign-in cycle.
            var mainClosed = new TaskCompletionSource();
            main.Closed += (_, _) =>
            {
                shuttingDown = true;
                preloadedChat?.Close();
                preloadedChat = null;
                mainClosed.TrySetResult();
            };

            Log.Write("[flow] showing main studio");
            StartupTrace.Mark("flow:studio-show");
            main.Show();
            StartupTrace.Mark("flow:studio-shown");

            // The hidden chat exists so the first Join can reveal an already
            // painted loader. Starting its WebView at the same moment as the
            // studio's first paint made both slower, so wait until the studio
            // has revealed before warming the chat.
            async Task PrewarmChatAfterRevealAsync()
            {
                await main.PageRendered;

                // The reveal holds the frozen frame for 60 ms and fades for
                // 120 ms. Give that dissolve time to finish before starting
                // another WebView on the UI thread.
                await Task.Delay(250);
                if (shuttingDown || mainVm.IsSessionActive || preloadedChat is { IsClosed: false })
                {
                    return;
                }

                StartupTrace.Mark("flow:chat-prewarm-start");
                preloadedChat = new ChatWindow(_settings);
                preloadedChat.Prewarm();
                StartupTrace.Mark("flow:chat-prewarm-returned");
            }

            _ = PrewarmChatAfterRevealAsync();

            // One background release check per process. It starts after the
            // studio is visible, never blocks the window, and fails silently
            // offline; the page only shows a banner when something newer
            // exists. See ADR-014.
            if (!updateChecked)
            {
                updateChecked = true;
                _ = CheckForUpdatesAsync(main);
            }

            await mainClosed.Task;

            // Closing the launcher ends any session with it.
            activeChat?.Close();

            if (!signOut)
            {
                Shutdown();
                return;
            }
        }
    }

    private static async Task CheckForUpdatesAsync(MainStudioWindow main)
    {
        try
        {
            var release = await UpdateChecker.CheckAsync(UpdateChecker.CurrentVersion);
            if (release is null)
            {
                return;
            }

            await main.Dispatcher.InvokeAsync(() => main.SetUpdate(release));
        }
        catch (Exception ex)
        {
            Log.Write($"update: check failed: {ex.Message}");
        }
    }
}
