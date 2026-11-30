using SvuSessionsLauncher.Localization;
using SvuSessionsLauncher.Services;

namespace SvuSessionsLauncher.ViewModels;

/// <summary>Backs the sign-in window.</summary>
public sealed class LoginViewModel : ObservableObject
{
    private readonly IWebDemoService _service;
    private readonly AppSettings _settings;
    private readonly ICredentialStore _credentials;
    private readonly bool _allowAutoSignIn;

    private string _username = string.Empty;
    private string _password = string.Empty;
    private bool _savePassword;
    private bool _isBusy;
    private bool _showPassword;
    private string? _errorKey;

    public LoginViewModel(
        IWebDemoService service,
        AppSettings settings,
        ICredentialStore credentials,
        bool allowAutoSignIn = true)
    {
        _service = service;
        _settings = settings;
        _credentials = credentials;
        _allowAutoSignIn = allowAutoSignIn;

        SignInCommand = new RelayCommand(SignInAsync, () => CanSignIn);

        _username = _settings.LastUserName ?? string.Empty;
        _savePassword = _settings.RememberPassword;
        if (_savePassword && !string.IsNullOrEmpty(_username))
        {
            _password = _credentials.Load(_username) ?? string.Empty;
        }

        // Register before any service call so an echoed account or password
        // is masked by exact value, not by guessing which words are secrets.
        Log.RegisterSensitive(_username);
        Log.RegisterSensitive(_password);
    }

    /// <summary>Raised once credentials are accepted.</summary>
    public event EventHandler? SignedIn;

    /// <summary>Raised when the account is a tutor, which this student-only build does not support.</summary>
    public event EventHandler? TutorBlocked;

    /// <summary>
    /// Raised as soon as a sign-in attempt starts, before the service responds.
    /// The sign-in window stays visible and its page shows the busy state; the
    /// host uses this event for flow logging.
    /// </summary>
    public event EventHandler? SignInStarted;

    /// <summary>
    /// Raised when an attempt finishes without accepting the credentials. The
    /// host re-activates the sign-in window if it was hidden.
    /// </summary>
    public event EventHandler? SignInFailed;

    /// <summary>The shared settings instance, used by the sign-in surface for theming.</summary>
    public AppSettings Settings => _settings;

    public RelayCommand SignInCommand { get; }

    /// <summary>The validated username, available after a successful sign-in.</summary>
    public string? AuthenticatedUser { get; private set; }

    public string Username
    {
        get => _username;
        set
        {
            if (SetProperty(ref _username, value))
            {
                SignInCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                SignInCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool SavePassword
    {
        get => _savePassword;
        set
        {
            if (!SetProperty(ref _savePassword, value))
            {
                return;
            }

            // Auto sign-in needs the stored password, so dropping the password
            // must drop auto sign-in with it (otherwise it would silently fail).
            if (!value && AutoSignIn)
            {
                AutoSignIn = false;
            }
        }
    }

    /// <summary>
    /// When true the launcher signs the user in automatically on the next
    /// start, using the saved credentials (no prompts). Persisted immediately.
    /// </summary>
    public bool AutoSignIn
    {
        get => _settings.AutoSignIn;
        set
        {
            if (_settings.AutoSignIn == value)
            {
                return;
            }

            _settings.AutoSignIn = value;
            _settings.Save();

            // Auto sign-in needs the password, so keep "remember" on with it.
            if (value && !_savePassword)
            {
                _savePassword = true;
                OnPropertyChanged(nameof(SavePassword));
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Signs in silently when auto sign-in is enabled and saved credentials are
    /// present. Returns true when a sign-in was attempted (the window will close
    /// on success, or show the error on failure); false when it did not apply.
    /// Auto sign-in only runs on the first (startup) prompt: after an explicit
    /// sign-out the user must enter their password again, so the setting stays
    /// saved for the next launch instead of looping them straight back in.
    /// </summary>
    public async Task<bool> TryAutoSignInAsync()
    {
        if (!_allowAutoSignIn ||
            !_settings.AutoSignIn ||
            string.IsNullOrWhiteSpace(_username) ||
            string.IsNullOrWhiteSpace(_password))
        {
            return false;
        }

        await SignInAsync();
        return true;
    }

    public bool ShowPassword
    {
        get => _showPassword;
        set => SetProperty(ref _showPassword, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                SignInCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotBusy => !IsBusy;

    /// <summary>
    /// The sign-in error, resolved from its key on every read. Storing the key
    /// instead of the rendered sentence is what lets a language switch while
    /// the page is open re-post the same error in the new language.
    /// </summary>
    public string? ErrorMessage => _errorKey is null ? null : Loc.Instance[_errorKey];

    public bool HasError => _errorKey is not null;

    private void SetError(string? key)
    {
        if (string.Equals(_errorKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _errorKey = key;
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    public bool CanSignIn =>
        !IsBusy && !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);

    private async Task SignInAsync()
    {
        SetError(null);
        IsBusy = true;
        SignInStarted?.Invoke(this, EventArgs.Empty);
        try
        {
            var user = Username.Trim();

            // The account and password may appear in a vendor error reply.
            // Register them before the call; the sanitizer masks exact values
            // in any surrounding shape.
            Log.RegisterSensitive(user);
            Log.RegisterSensitive(Password);

            var result = await _service.CheckUserPasswordAsync(user, Password);
            if (!result.Success)
            {
                SetError(result.Message ?? "login.error.invalid");
                SignInFailed?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (await _service.IsUserTrainerAsync() != 0)
            {
                SetError("login.error.tutorBlocked");
                TutorBlocked?.Invoke(this, EventArgs.Empty);
                SignInFailed?.Invoke(this, EventArgs.Empty);
                return;
            }

            AuthenticatedUser = user;
            _settings.LastUserName = user;
            var remember = SavePassword || AutoSignIn;
            _settings.RememberPassword = remember;
            if (remember)
            {
                _credentials.Save(user, Password);
            }
            else
            {
                _credentials.Remove(user);
            }

            _settings.Save();
            SignedIn?.Invoke(this, EventArgs.Empty);
        }
        catch (WebDemoServiceException ex)
        {
            // Known keys (network, invalid credentials) are safe to show as-is.
            // Anything else is a transport/HTTP/SOAP fault: keep the UI copy
            // friendly and leave the raw reply in the log for bug reports.
            Log.Write($"WebDemo service error during sign-in: {ex}");
            SetError(ex.Message is "login.error.network" or "login.error.invalid" or "login.error.tutorBlocked"
                ? ex.Message
                : "service.error");
            SignInFailed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Write($"Sign-in transport failure: {ex}");
            SetError("login.error.network");
            SignInFailed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
