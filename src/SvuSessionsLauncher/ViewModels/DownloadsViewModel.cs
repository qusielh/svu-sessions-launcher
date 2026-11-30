using System.Collections.ObjectModel;
using System.IO;
using SvuSessionsLauncher.Localization;
using SvuSessionsLauncher.Services;

namespace SvuSessionsLauncher.ViewModels;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Done,
    Failed,
    Cancelled
}

/// <summary>One selectable session row in the downloads list.</summary>
public sealed class DownloadRow : ObservableObject
{
    public DownloadRow(SvuSession session) => Session = session;

    public SvuSession Session { get; }

    public string Order => Session.Order;
    public string Course => Session.Course;
    public string Class => Session.Class;
    public string Term => Session.Term;
    public string Tutor => Session.Tutor;
    public string Date => Session.Date;
    public int FileCount => Session.Files.Count;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private DownloadStatus _status;
    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    private enum NoteSource
    {
        Text,
        Key,
        FileCount
    }

    private string _noteText = "";
    private string? _noteKey;
    private object[]? _noteArgs;
    private NoteSource _noteSource = NoteSource.Text;

    /// <summary>
    /// The status-column note, resolved on every read. Notes fall into three
    /// kinds: a literal path or engine message, a localized key with optional
    /// arguments, and the queued file count whose Arabic plural is recomputed.
    /// Storing translated text here left the note in the old language after a
    /// switch, because the row outlives the page that rendered it.
    /// </summary>
    public string Note
    {
        get => _noteSource switch
        {
            NoteSource.Key => _noteArgs is null
                ? Loc.Instance[_noteKey!]
                : Loc.Instance.Format(_noteKey!, _noteArgs),
            NoteSource.FileCount => Loc.Instance.FileCount(FileCount),
            _ => _noteText
        };
        set
        {
            var wasText = _noteSource == NoteSource.Text;
            _noteSource = NoteSource.Text;
            _noteKey = null;
            _noteArgs = null;

            if (wasText)
            {
                SetProperty(ref _noteText, value);
            }
            else
            {
                _noteText = value;
                OnPropertyChanged(nameof(Note));
            }
        }
    }

    /// <summary>Shows a localized note; the key is resolved again on every read.</summary>
    public void SetNoteKey(string key, params object[] args)
    {
        _noteSource = NoteSource.Key;
        _noteKey = key;
        _noteArgs = args.Length == 0 ? null : args;
        _noteText = "";
        OnPropertyChanged(nameof(Note));
    }

    /// <summary>Shows the queued multi-file count, including the Arabic plural.</summary>
    public void SetFileCountNote()
    {
        _noteSource = NoteSource.FileCount;
        _noteKey = null;
        _noteArgs = null;
        _noteText = "";
        OnPropertyChanged(nameof(Note));
    }

    public string StatusText => Status switch
    {
        DownloadStatus.Downloading => Loc.Instance["download.status.downloading"],
        DownloadStatus.Done => Loc.Instance["download.status.done"],
        DownloadStatus.Failed => Loc.Instance["download.status.failed"],
        DownloadStatus.Cancelled => Loc.Instance["download.status.cancelled"],
        _ => Loc.Instance["download.status.queued"]
    };

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(StatusText));

        // The getter resolves keyed and file-count notes in the active language.
        // Literal paths and engine messages must not be overwritten.
        OnPropertyChanged(nameof(Note));
    }
}

/// <summary>
/// Backs the "Download sessions" window: it walks the university's WebForms
/// filters, lists the matching sessions, and streams the chosen recordings to
/// disk (resuming after dropped connections).
/// </summary>
public sealed class DownloadsViewModel : ObservableObject, IDisposable
{
    public const string AllClassesValue = "__ALL__";

    // Built on first use, on the thread pool. Creating the client constructs
    // its HttpClientHandler, which costs about 40 ms on a cold process; doing
    // that inside the Downloads click handler stalled the drawer before its
    // first frame. The client is thread-safe and owned by this view model.
    private SvuDownloadClient? _client;
    private readonly object _clientGate = new();
    private readonly AppSettings _settings;
    private readonly HashSet<string> _usedNames = new(StringComparer.OrdinalIgnoreCase);

    // The all-classes pass keeps one fully cascaded WebForms client between
    // passes, so a repeat pass inside the reuse window starts at the class grid
    // instead of replaying five requests. It must not be the UI's _client: a
    // filter change cancels the pass and posts a new cascade on the UI client,
    // and two postbacks on one WebForms session corrupt its view state. The
    // semaphore makes a canceled pass finish unwinding before the next pass
    // reuses or replaces the session.
    private SvuDownloadClient? _availabilityClient;
    private FilterChain? _availabilityChain;
    private DateTimeOffset _availabilityPreparedAt;
    private readonly SemaphoreSlim _availabilityGate = new(1, 1);

    // Each all-classes worker owns a WebForms session, so it needs its own
    // client. The availability harness replaces this factory with one that
    // points at a deterministic fake archive; the app keeps the real URL.
    private Func<SvuDownloadClient> _createClient = static () => new SvuDownloadClient();

    // Null for the harness seam: a test pass must not read or write the
    // owner's availability cache. The app passes the on-disk cache.
    private readonly AvailabilityCache? _availability;

    private CancellationTokenSource? _cascadeCts;
    private CancellationTokenSource? _downloadCts;
    private Task _cascade = Task.CompletedTask;
    private bool _suppress;
    private bool _disposed;
    private bool _initializingTerms;
    private bool _pendingTermCascade;
    private bool _restoreAttempted;

    // Set while the saved chain is being replayed. Restoring a saved value is
    // not a user pick: persisting during the replay would overwrite the deeper
    // saved values with nulls before they are read.
    private bool _restoringFilters;

    // The filter-persistence harness swaps this for a temp-file writer. The
    // production path leaves it null and uses the normal settings save, so a
    // white-box check never touches the live profile.
    private Action? _saveSettingsOverride;
    private bool _baseLoaded;
    private CascadeStep? _failedStep;

    // The finished summary is rebuilt from these counts when the language
    // changes, instead of keeping the string it was created in.
    private int _lastDone;
    private int _lastFailed;
    private bool _lastCancelled;
    private bool _hasSummary;

    // The base GET creates the WebForms session every later postback depends on.
    // A retry after it failed must repeat the GET, not a dropdown postback.
    private enum CascadeStep
    {
        Base,
        Term,
        Program,
        Course,
        Tutor,
        Class,
        AllClasses
    }

    public DownloadsViewModel(AppSettings settings)
        : this(settings, null, autoInitialize: true, new AvailabilityCache())
    {
    }

    /// <summary>
    /// Test seam for the filter-persistence harness: it supplies a temp-file
    /// save action, skips the live service load, and leaves the persistent
    /// availability cache out so a harness never reads or writes the owner's
    /// profile. The app always uses the one-argument constructor.
    /// </summary>
    internal DownloadsViewModel(AppSettings settings, Action? saveSettings, bool autoInitialize)
        : this(settings, saveSettings, autoInitialize, null)
    {
    }

    internal DownloadsViewModel(
        AppSettings settings,
        Action? saveSettings,
        bool autoInitialize,
        AvailabilityCache? availability)
    {
        _settings = settings;
        _saveSettingsOverride = saveSettings;
        _availability = availability;
        _saveDirectory = string.IsNullOrWhiteSpace(settings.DownloadDirectory)
            ? ResolveDefaultDirectory()
            : settings.DownloadDirectory;
        _downloadInParallel = settings.DownloadParallel;

        DownloadCommand = new RelayCommand(DownloadAsync, () => !IsDownloading && SelectedCount > 0);
        CancelCommand = new RelayCommand(Cancel, () => IsDownloading);
        SelectAllCommand = new RelayCommand(() => SetAll(true), () => Sessions.Count > 0 && !IsDownloading);
        ClearSelectionCommand = new RelayCommand(() => SetAll(false), () => SelectedCount > 0 && !IsDownloading);

        Loc.LanguageChanged += OnLanguageChanged;
        if (autoInitialize)
        {
            _ = InitializeAsync();
        }
    }

    public RelayCommand DownloadCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }

    public ObservableCollection<SvuOption> Terms { get; } = new();
    public ObservableCollection<SvuOption> Programs { get; } = new();
    public ObservableCollection<SvuOption> Courses { get; } = new();
    public ObservableCollection<SvuOption> Tutors { get; } = new();
    public ObservableCollection<SvuOption> Classes { get; } = new();
    public ObservableCollection<DownloadRow> Sessions { get; } = new();

    private string _saveDirectory;
    public string SaveDirectory
    {
        get => _saveDirectory;
        private set => SetProperty(ref _saveDirectory, value);
    }

    private SvuOption? _selectedTerm;
    public SvuOption? SelectedTerm
    {
        get => _selectedTerm;
        set
        {
            if (SetProperty(ref _selectedTerm, value))
            {
                RaiseEnablement();
                if (!_suppress)
                {
                    // The initial GET owns the WebForms session state. A term
                    // picked while it is still running is kept, but its cascade
                    // waits until the list is ready so two postbacks cannot
                    // interleave and corrupt the view state.
                    if (_initializingTerms)
                    {
                        _pendingTermCascade = true;
                    }
                    else
                    {
                        _cascade = OnTermChosenAsync();
                    }
                }

                PersistFilters();
            }
        }
    }

    private SvuOption? _selectedProgram;
    public SvuOption? SelectedProgram
    {
        get => _selectedProgram;
        set
        {
            if (SetProperty(ref _selectedProgram, value))
            {
                RaiseEnablement();
                if (!_suppress)
                {
                    _cascade = OnProgramChosenAsync();
                }

                PersistFilters();
            }
        }
    }

    private SvuOption? _selectedCourse;
    public SvuOption? SelectedCourse
    {
        get => _selectedCourse;
        set
        {
            if (SetProperty(ref _selectedCourse, value))
            {
                RaiseEnablement();
                if (!_suppress)
                {
                    _cascade = OnCourseChosenAsync();
                }

                PersistFilters();
            }
        }
    }

    private SvuOption? _selectedTutor;
    public SvuOption? SelectedTutor
    {
        get => _selectedTutor;
        set
        {
            if (SetProperty(ref _selectedTutor, value))
            {
                RaiseEnablement();
                if (!_suppress)
                {
                    _cascade = OnTutorChosenAsync();
                }

                PersistFilters();
            }
        }
    }

    private SvuOption? _selectedClass;
    public SvuOption? SelectedClass
    {
        get => _selectedClass;
        set
        {
            if (SetProperty(ref _selectedClass, value))
            {
                RaiseEnablement();
                if (!_suppress)
                {
                    _cascade = OnClassChosenAsync();
                }

                PersistFilters();
            }
        }
    }

    // ---- Cascading enablement -------------------------------------------------
    // Each box unlocks only once the previous one holds a real (non-placeholder)
    // pick, so the user can never pick from a level that has nothing to offer.

    public bool IsTermEnabled => true;
    public bool IsProgramEnabled => !IsPlaceholder(_selectedTerm);
    public bool IsCourseEnabled => !IsPlaceholder(_selectedProgram);
    public bool IsTutorEnabled => !IsPlaceholder(_selectedCourse);
    public bool IsClassEnabled => !IsPlaceholder(_selectedTutor);

    // ---- Per-level loading (drives the inline spinner in each box) -------------

    private bool _isLoadingTerms;
    public bool IsLoadingTerms
    {
        get => _isLoadingTerms;
        private set
        {
            if (SetProperty(ref _isLoadingTerms, value))
            {
                OnPropertyChanged(nameof(ShowTermPlaceholder));
            }
        }
    }

    private bool _isLoadingPrograms;
    public bool IsLoadingPrograms
    {
        get => _isLoadingPrograms;
        private set
        {
            if (SetProperty(ref _isLoadingPrograms, value))
            {
                OnPropertyChanged(nameof(ShowProgramPlaceholder));
            }
        }
    }

    private bool _isLoadingCourses;
    public bool IsLoadingCourses
    {
        get => _isLoadingCourses;
        private set
        {
            if (SetProperty(ref _isLoadingCourses, value))
            {
                OnPropertyChanged(nameof(ShowCoursePlaceholder));
            }
        }
    }

    private bool _isLoadingTutors;
    public bool IsLoadingTutors
    {
        get => _isLoadingTutors;
        private set
        {
            if (SetProperty(ref _isLoadingTutors, value))
            {
                OnPropertyChanged(nameof(ShowTutorPlaceholder));
            }
        }
    }

    private bool _isLoadingClasses;
    public bool IsLoadingClasses
    {
        get => _isLoadingClasses;
        private set
        {
            if (SetProperty(ref _isLoadingClasses, value))
            {
                OnPropertyChanged(nameof(ShowClassPlaceholder));
            }
        }
    }

    // ---- Closed-box placeholders ---------------------------------------------
    // Shown when nothing is selected yet and the level is not mid-load.

    public bool ShowTermPlaceholder => IsPlaceholder(_selectedTerm) && !IsLoadingTerms;
    public bool ShowProgramPlaceholder => IsPlaceholder(_selectedProgram) && !IsLoadingPrograms;
    public bool ShowCoursePlaceholder => IsPlaceholder(_selectedCourse) && !IsLoadingCourses;
    public bool ShowTutorPlaceholder => IsPlaceholder(_selectedTutor) && !IsLoadingTutors;
    public bool ShowClassPlaceholder => IsPlaceholder(_selectedClass) && !IsLoadingClasses;

    /// <summary>Raises the enablement flags after any selection changes.</summary>
    private void RaiseEnablement()
    {
        OnPropertyChanged(nameof(IsTermEnabled));
        OnPropertyChanged(nameof(IsProgramEnabled));
        OnPropertyChanged(nameof(IsCourseEnabled));
        OnPropertyChanged(nameof(IsTutorEnabled));
        OnPropertyChanged(nameof(IsClassEnabled));
        OnPropertyChanged(nameof(ShowTermPlaceholder));
        OnPropertyChanged(nameof(ShowProgramPlaceholder));
        OnPropertyChanged(nameof(ShowCoursePlaceholder));
        OnPropertyChanged(nameof(ShowTutorPlaceholder));
        OnPropertyChanged(nameof(ShowClassPlaceholder));
    }

    private bool _isLoadingSessions;
    public bool IsLoadingSessions
    {
        get => _isLoadingSessions;
        private set
        {
            if (SetProperty(ref _isLoadingSessions, value))
            {
                OnPropertyChanged(nameof(ShowSpinner));
                OnPropertyChanged(nameof(ShowEmpty));
                OnPropertyChanged(nameof(ShowHint));
            }
        }
    }

    private bool _sessionsLoaded;
    public bool SessionsLoaded
    {
        get => _sessionsLoaded;
        private set
        {
            if (SetProperty(ref _sessionsLoaded, value))
            {
                OnPropertyChanged(nameof(ShowEmpty));
                OnPropertyChanged(nameof(ShowHint));
            }
        }
    }

    private bool _hasError;
    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (SetProperty(ref _hasError, value))
            {
                OnPropertyChanged(nameof(ShowHint));
                OnPropertyChanged(nameof(ShowEmpty));
            }
        }
    }

    private string? _errorKey;

    /// <summary>
    /// The drawer error, resolved from its key on every read. A failed pass can
    /// stay on screen across a language switch; storing the sentence meant the
    /// page kept showing the language the failure happened in.
    /// </summary>
    public string ErrorMessage => _errorKey is null ? "" : Loc.Instance[_errorKey];

    private void SetError(string? key)
    {
        if (string.Equals(_errorKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _errorKey = key;
        OnPropertyChanged(nameof(ErrorMessage));
    }

    private bool _isDownloading;
    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                RaiseCommandStates();
            }
        }
    }

    private bool _downloadInParallel;
    public bool DownloadInParallel
    {
        get => _downloadInParallel;
        set
        {
            if (!SetProperty(ref _downloadInParallel, value))
            {
                return;
            }

            _settings.DownloadParallel = value;
            _settings.Save();
        }
    }

    private string? _statusKey;
    private object[]? _statusArgs;

    /// <summary>
    /// The drawer status line, resolved from its key on every read. This covers
    /// the live "cancelling" state and the finished summary, both of which can
    /// survive a language switch.
    /// </summary>
    public string StatusMessage => _statusKey is null
        ? ""
        : _statusArgs is null
            ? Loc.Instance[_statusKey]
            : Loc.Instance.Format(_statusKey, _statusArgs);

    private void SetStatusKey(string key, params object[] args)
    {
        _statusKey = key;
        _statusArgs = args.Length == 0 ? null : args;
        OnPropertyChanged(nameof(StatusMessage));
    }

    public int SelectedCount => Sessions.Count(row => row.IsSelected);

    public string SelectedCountText => Loc.Instance.Format("download.selected", SelectedCount);

    public bool ShowSpinner => IsLoadingSessions;
    public bool ShowEmpty => SessionsLoaded && Sessions.Count == 0 && !IsLoadingSessions && !HasError;
    public bool ShowHint => !SessionsLoaded && Sessions.Count == 0 && !IsLoadingSessions && !HasError;
    public bool ShowHeader => Sessions.Count > 0;
    public bool ShowList => Sessions.Count > 0;

    public void SetSaveDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        SaveDirectory = directory;
        _settings.DownloadDirectory = directory;
        _settings.Save();
    }

    private static string ResolveDefaultDirectory()
    {
        try
        {
            string downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        catch
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }

    /// <summary>
    /// Returns the archive client, constructing it on the thread pool the first
    /// time. Construction is a one-time cold cost (HttpClientHandler setup);
    /// running it in the click handler made the drawer's first frame stutter.
    /// Concurrent callers are safe: the loser of the race is disposed.
    /// </summary>
    private async Task<SvuDownloadClient> GetClientAsync(CancellationToken cancellationToken)
    {
        SvuDownloadClient? existing = _client;
        if (existing is not null)
        {
            return existing;
        }

        SvuDownloadClient created = await Task.Run(
            static () => new SvuDownloadClient(), cancellationToken).ConfigureAwait(true);

        lock (_clientGate)
        {
            if (_disposed)
            {
                created.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }

            _client ??= created;
            if (!ReferenceEquals(_client, created))
            {
                created.Dispose();
            }

            return _client;
        }
    }

    private async Task InitializeAsync()
    {
        if (_disposed)
        {
            return;
        }

        IsLoadingTerms = true;
        _initializingTerms = true;
        bool loaded;
        try
        {
            loaded = await RunAsync(async ct =>
            {
                var client = await GetClientAsync(ct);
                var page = await client.OpenAsync(ct);
                SetOptions(
                    Terms,
                    page.Dropdowns.GetValueOrDefault(SvuDownloadClient.TermControl),
                    () => SelectedTerm,
                    set => SelectedTerm = set);
            }, session: false, CascadeStep.Base);
        }
        finally
        {
            _initializingTerms = false;
            IsLoadingTerms = false;
        }

        // A failed or superseded GET leaves no form state to build on. Do not
        // mark the saved-filter restore as done: a retry must be able to run the
        // GET again and then restore the chain.
        if (_disposed || !loaded)
        {
            return;
        }

        _baseLoaded = true;

        bool termReady = _selectedTerm is { } term
            && !IsPlaceholder(term)
            && Terms.Any(option => string.Equals(option.Value, term.Value, StringComparison.Ordinal));

        // A pick made during the initial load (or kept from a previous attempt)
        // still needs its program list; run it now that the form state is free.
        if (termReady && (_pendingTermCascade || Programs.Count == 0))
        {
            _pendingTermCascade = false;
            _restoreAttempted = true;
            _cascade = OnTermChosenAsync();
            return;
        }

        _pendingTermCascade = false;

        // Restore the last saved filter chain exactly once, and only when the
        // user has not already chosen a term.
        if (!_restoreAttempted)
        {
            _restoreAttempted = true;
            if (_selectedTerm is null)
            {
                await RestoreAsync();
            }
        }
    }

    private async Task RestoreAsync()
    {
        if (_disposed || string.IsNullOrEmpty(_settings.DownloadTerm))
        {
            return;
        }

        _restoringFilters = true;
        try
        {
            SelectIfPresent(Terms, _settings.DownloadTerm, set => SelectedTerm = set);
            await _cascade;
            if (SelectedTerm is null)
            {
                return;
            }

            SelectIfPresent(Programs, _settings.DownloadProgram, set => SelectedProgram = set);
            await _cascade;
            if (SelectedProgram is null)
            {
                return;
            }

            SelectIfPresent(Courses, _settings.DownloadCourse, set => SelectedCourse = set);
            await _cascade;
            if (SelectedCourse is null)
            {
                return;
            }

            SelectIfPresent(Tutors, _settings.DownloadTutor, set => SelectedTutor = set);
            await _cascade;
            if (SelectedTutor is null)
            {
                return;
            }

            SelectIfPresent(Classes, _settings.DownloadClass, set => SelectedClass = set);
        }
        finally
        {
            _restoringFilters = false;

            // Write the validated chain back once. A value that no longer exists
            // on the server is dropped here instead of being retried on every
            // open, and the next user pick is persisted by the setters. A failed
            // cascade is different from a missing value: keep the saved deeper
            // picks so Retry can still reach them.
            if (!HasError)
            {
                PersistFilters();
            }
        }
    }

    private void SelectIfPresent(ObservableCollection<SvuOption> collection, string value, Action<SvuOption?> select)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var option = collection.FirstOrDefault(o => string.Equals(o.Value, value, StringComparison.Ordinal));
        if (option != null)
        {
            select(option);
        }
    }

    /// <summary>
    /// Saves the current filter chain so the next downloads window opens on the
    /// user's last picks. A pick at one level clears every deeper level (the
    /// cascade does that before this runs), so a stale class from a previous
    /// course can never come back.
    /// </summary>
    private void PersistFilters()
    {
        if (_suppress || _restoringFilters)
        {
            return;
        }

        _settings.DownloadTerm = _selectedTerm?.Value ?? "";
        _settings.DownloadProgram = _selectedProgram?.Value ?? "";
        _settings.DownloadCourse = _selectedCourse?.Value ?? "";
        _settings.DownloadTutor = _selectedTutor?.Value ?? "";
        _settings.DownloadClass = _selectedClass?.Value ?? "";
        (_saveSettingsOverride ?? _settings.Save)();
    }

    private async Task OnTermChosenAsync()
    {
        ClearDownstream(1);
        ResetSessions();

        if (_selectedTerm is not { } term || IsPlaceholder(term))
        {
            return;
        }

        IsLoadingPrograms = true;
        try
        {
            await RunAsync(async ct =>
            {
                var client = await GetClientAsync(ct);
                var page = await client.ChooseAsync(SvuDownloadClient.TermControl, term.Value, ct);
                SetOptions(Programs, page.Dropdowns.GetValueOrDefault(SvuDownloadClient.ProgramControl), () => SelectedProgram, set => SelectedProgram = set);
            }, session: false, CascadeStep.Term);
        }
        finally
        {
            IsLoadingPrograms = false;
        }
    }

    private async Task OnProgramChosenAsync()
    {
        ClearDownstream(2);
        ResetSessions();

        if (_selectedProgram is not { } program || IsPlaceholder(program))
        {
            return;
        }

        IsLoadingCourses = true;
        try
        {
            await RunAsync(async ct =>
            {
                var client = await GetClientAsync(ct);
                var page = await client.ChooseAsync(SvuDownloadClient.ProgramControl, program.Value, ct);
                SetOptions(Courses, page.Dropdowns.GetValueOrDefault(SvuDownloadClient.CourseControl), () => SelectedCourse, set => SelectedCourse = set);
            }, session: false, CascadeStep.Program);
        }
        finally
        {
            IsLoadingCourses = false;
        }
    }

    private async Task OnCourseChosenAsync()
    {
        ClearDownstream(3);
        ResetSessions();

        if (_selectedCourse is not { } course || IsPlaceholder(course))
        {
            return;
        }

        IsLoadingTutors = true;
        try
        {
            await RunAsync(async ct =>
            {
                var client = await GetClientAsync(ct);
                var page = await client.ChooseAsync(SvuDownloadClient.CourseControl, course.Value, ct);
                SetOptions(Tutors, page.Dropdowns.GetValueOrDefault(SvuDownloadClient.TutorControl), () => SelectedTutor, set => SelectedTutor = set);
            }, session: false, CascadeStep.Course);
        }
        finally
        {
            IsLoadingTutors = false;
        }
    }

    private async Task OnTutorChosenAsync()
    {
        ClearDownstream(4);
        ResetSessions();

        if (_selectedTutor is not { } tutor || IsPlaceholder(tutor))
        {
            return;
        }

        IsLoadingClasses = true;
        try
        {
            await RunAsync(async ct =>
            {
                var client = await GetClientAsync(ct);
                var page = await client.ChooseAsync(SvuDownloadClient.TutorControl, tutor.Value, ct);
                var options = page.Dropdowns.GetValueOrDefault(SvuDownloadClient.ClassControl);
                SetOptions(Classes, options, () => SelectedClass, set => SelectedClass = set);
                AppendAllClassesOption();
            }, session: false, CascadeStep.Tutor);
        }
        finally
        {
            IsLoadingClasses = false;
        }
    }

    /// <summary>
    /// Re-runs the cascade step that actually failed, so the Retry button in the
    /// downloads drawer repeats the failed request instead of forcing the user to
    /// re-pick a filter. If the base page never loaded, it repeats the GET,
    /// because every dropdown postback depends on that form state.
    /// </summary>
    public async Task RetryAsync()
    {
        if (IsDownloading || IsLoadingSessions || IsLoadingTerms || IsLoadingPrograms
            || IsLoadingCourses || IsLoadingTutors || IsLoadingClasses)
        {
            return;
        }

        // Without the base page the client has no view state, cookies, or term
        // list. A dropdown postback would be posted against an empty form, so
        // retry the GET and let InitializeAsync restore the saved chain.
        if (!_baseLoaded)
        {
            _restoreAttempted = false;
            await InitializeAsync();
            return;
        }

        // Retry the exact step that failed. Inferring it from the deepest
        // selection can skip the failed level when a deeper pick survived an
        // earlier load, or post a child whose parent list was never read.
        switch (_failedStep)
        {
            case CascadeStep.Base:
                _restoreAttempted = false;
                await InitializeAsync();
                return;
            case CascadeStep.Term:
                await OnTermChosenAsync();
                return;
            case CascadeStep.Program:
                await OnProgramChosenAsync();
                return;
            case CascadeStep.Course:
                await OnCourseChosenAsync();
                return;
            case CascadeStep.Tutor:
                await OnTutorChosenAsync();
                return;
            case CascadeStep.Class:
            case CascadeStep.AllClasses:
                await OnClassChosenAsync();
                return;
        }

        if (_selectedClass is { } chosen && !IsPlaceholder(chosen))
        {
            await OnClassChosenAsync();
        }
        else if (_selectedTutor is { } tutor && !IsPlaceholder(tutor))
        {
            await OnTutorChosenAsync();
        }
        else if (_selectedCourse is { } course && !IsPlaceholder(course))
        {
            await OnCourseChosenAsync();
        }
        else if (_selectedProgram is { } program && !IsPlaceholder(program))
        {
            await OnProgramChosenAsync();
        }
        else if (_selectedTerm is { } term && !IsPlaceholder(term))
        {
            await OnTermChosenAsync();
        }
        else
        {
            await InitializeAsync();
        }
    }

    private async Task OnClassChosenAsync()
    {
        ResetSessions();

        if (_selectedClass is not { } chosen || IsPlaceholder(chosen))
        {
            return;
        }

        if (chosen.Value == AllClassesValue)
        {
            await RunAsync(FetchAllClassesAsync, session: true, CascadeStep.AllClasses);
            return;
        }

        await RunAsync(async ct =>
        {
            var client = await GetClientAsync(ct);
            var page = await client.ChooseAsync(SvuDownloadClient.ClassControl, chosen.Value, ct);
            await PopulateAvailableSessionsAsync(
                page.HasSessionsGrid ? page.Sessions : new List<SvuSession>(), chosen.Value, ct);
        }, session: true, CascadeStep.Class);
    }

    // Three independent WebForms sessions. Each worker replays the filter
    // cascade once, then shares class and row work with the others. The bound is
    // deliberately small: every worker is a separate server session, and the
    // archive is a university service, not a CDN. Three still cuts a
    // twenty-class scan to roughly a third of its serial wall time while
    // keeping the request burst modest on the 2-core target.
    private const int AvailabilityWorkers = 3;

    // A cold pass has to replay the cascade on every worker anyway, so starting
    // the helpers beside worker 0 costs no extra wall time for three or more
    // classes. A warm pass already has a prepared client; its helpers wait
    // until a discovered class proves there are enough uncached rows to pay for
    // their own cascade. Ten or more classes always start them because class
    // discovery, not row selection, is then the bottleneck.
    private const int AvailabilityColdEagerClasses = 3;
    private const int AvailabilityEagerClasses = 10;
    private const int AvailabilityHelperRowThreshold = 6;

    // A WebForms session is a server resource. Reusing the prepared client is
    // bounded so a long-idle session cannot silently turn into a login page or
    // an empty grid; the archive's own expiry is not measured. Retry after a
    // failure always opens a fresh client.
    private static readonly TimeSpan AvailabilityReuseWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// One class in the all-classes pass. Discovery is claimed once; the row
    /// list is published before <see cref="Discovered"/> is set, and row
    /// indices are then claimed one at a time across every worker. A long class
    /// can therefore be shared by the other workers instead of becoming one
    /// worker's tail.
    /// </summary>
    private sealed class AvailabilityClass
    {
        public AvailabilityClass(SvuOption option) => Option = option;

        public SvuOption Option { get; }
        public SvuSession[] Rows = Array.Empty<SvuSession>();
        public bool[] Cached = Array.Empty<bool>();
        public int DiscoveryClaimed;
        public int Discovered;
        public int NextRow = -1;
        public int Processed;
    }

    /// <summary>
    /// Shared state for one all-classes pass. The plan owns the helper gate and
    /// the first failure; workers never throw a pass failure at each other, so
    /// every task can stop at a defined point before the pass is rethrown once.
    /// </summary>
    private sealed class AvailabilityPlan : IDisposable
    {
        private readonly TaskCompletionSource _helpers =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _helpersStop;
        private Exception? _failure;

        public AvailabilityPlan(IReadOnlyList<SvuOption> options, CancellationToken cancellationToken)
        {
            Classes = options.Select(option => new AvailabilityClass(option)).ToArray();
            _helpersStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        public AvailabilityClass[] Classes { get; }
        public Exception? Failure => Volatile.Read(ref _failure);
        public Task HelpersEnabled => _helpers.Task;
        public CancellationToken HelperToken => _helpersStop.Token;

        // Total uncached rows discovered by this pass. The threshold uses the
        // total rather than the still-unchecked rows so a class with five rows
        // followed by another class with five rows can still reach it; a warm
        // pass with only cached rows stays at zero and opens no helper.
        public int DiscoveredUncached;

        public void EnableHelpers() => _helpers.TrySetResult();

        public void MarkComplete()
        {
            EnableHelpers();

            // A helper that is still replaying its cascade after the last row
            // was claimed is pure latency and server load. Cancel it so the
            // pass can return without waiting for a cascade nobody needs.
            _helpersStop.Cancel();
        }

        public void Fail(Exception failure)
        {
            Interlocked.CompareExchange(ref _failure, failure, null);

            // A helper may be waiting on the row threshold or replaying its
            // cascade when the pass fails. Releasing and cancelling it here
            // prevents a deadlock and stops pointless postbacks; the helper
            // checks Failure and IsComplete before doing any work.
            EnableHelpers();
            _helpersStop.Cancel();
        }

        public AvailabilityClass? ClaimDiscovery()
        {
            foreach (var item in Classes)
            {
                if (Interlocked.CompareExchange(ref item.DiscoveryClaimed, 1, 0) == 0)
                {
                    return item;
                }
            }

            return null;
        }

        public AvailabilityClass? TryStealRow(out int index)
        {
            foreach (var item in Classes)
            {
                if (Volatile.Read(ref item.Discovered) == 0)
                {
                    continue;
                }

                // A row index belongs to exactly one claimer. Cached rows are
                // claimed too, but the claimer skips their postback.
                int claimed = Interlocked.Increment(ref item.NextRow);
                if (claimed < item.Rows.Length)
                {
                    index = claimed;
                    return item;
                }
            }

            index = -1;
            return null;
        }

        public bool IsComplete()
        {
            foreach (var item in Classes)
            {
                if (Volatile.Read(ref item.Discovered) == 0
                    || Volatile.Read(ref item.Processed) < item.Rows.Length)
                {
                    return false;
                }
            }

            return true;
        }

        public void NoteDiscovered(int uncachedRows)
        {
            Interlocked.Add(ref DiscoveredUncached, uncachedRows);
            if (Volatile.Read(ref DiscoveredUncached) >= AvailabilityHelperRowThreshold)
            {
                EnableHelpers();
            }
        }

        public void Dispose() => _helpersStop.Dispose();
    }

    /// <summary>
    /// The class and row index currently selected on one worker's WebForms
    /// form. A stolen row is mapped by <see cref="SvuSession.CacheKey"/>, never
    /// by the index another worker saw, because a class grid can shift between
    /// two postbacks.
    /// </summary>
    private sealed class WorkerForm
    {
        public string? ClassValue;
        public Dictionary<string, int> RowIndices = new(StringComparer.Ordinal);
    }

    private sealed record FilterChain(string Term, string Program, string Course, string Tutor);

    private FilterChain CaptureFilterChain()
    {
        if (_selectedTerm is not { } term || IsPlaceholder(term)
            || _selectedProgram is not { } program || IsPlaceholder(program)
            || _selectedCourse is not { } course || IsPlaceholder(course)
            || _selectedTutor is not { } tutor || IsPlaceholder(tutor))
        {
            throw new InvalidOperationException("The filter chain is incomplete.");
        }

        return new FilterChain(term.Value, program.Value, course.Value, tutor.Value);
    }

    /// <summary>
    /// Opens a client and replays the already-chosen cascade up to the tutor.
    /// A WebForms client owns one view state, so a worker cannot borrow the
    /// main client's form state; it has to rebuild the chain on its own.
    /// </summary>
    private async Task<SvuDownloadClient> OpenPreparedClientAsync(
        FilterChain chain, CancellationToken cancellationToken)
    {
        var client = _createClient();
        try
        {
            await client.OpenAsync(cancellationToken).ConfigureAwait(false);
            await client.ChooseAsync(SvuDownloadClient.TermControl, chain.Term, cancellationToken).ConfigureAwait(false);
            await client.ChooseAsync(SvuDownloadClient.ProgramControl, chain.Program, cancellationToken).ConfigureAwait(false);
            await client.ChooseAsync(SvuDownloadClient.CourseControl, chain.Course, cancellationToken).ConfigureAwait(false);
            await client.ChooseAsync(SvuDownloadClient.TutorControl, chain.Tutor, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task FetchAllClassesAsync(CancellationToken cancellationToken)
    {
        var classes = Classes.Where(o => o.Value != AllClassesValue && !IsPlaceholder(o)).ToList();
        if (classes.Count == 0)
        {
            PopulateSessions(Array.Empty<SvuSession>(), null);
            return;
        }

        var chain = CaptureFilterChain();

        // Only one pass owns the prepared WebForms session at a time. A
        // superseded pass cancels and releases the gate after its postbacks
        // unwind, so Retry cannot interleave two requests on one view state.
        await _availabilityGate.WaitAsync(cancellationToken);
        try
        {
            var plan = new AvailabilityPlan(classes, cancellationToken);
            bool prepared = CanReuseAvailabilityClient(chain);

            if (classes.Count >= AvailabilityEagerClasses
                || (!prepared && classes.Count >= AvailabilityColdEagerClasses))
            {
                plan.EnableHelpers();
            }

            int workers = Math.Min(AvailabilityWorkers, classes.Count);
            var tasks = new Task[workers];
            for (int worker = 0; worker < workers; worker++)
            {
                int index = worker;
                tasks[worker] = Task.Run(
                    () => RunAvailabilityWorkerAsync(index, plan, chain, cancellationToken),
                    CancellationToken.None);
            }

            bool invalidate = false;
            try
            {
                await Task.WhenAll(tasks);

                if (plan.Failure is { } failure)
                {
                    invalidate = true;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }

                // Merge in class order, then in archive order inside each
                // class. The work itself was claimed out of order, but the list
                // must not reshuffle between passes.
                var merged = new List<SvuSession>();
                foreach (var item in plan.Classes)
                {
                    foreach (var session in item.Rows)
                    {
                        if (session.Files.Count > 0)
                        {
                            merged.Add(session);
                        }
                    }
                }

                // Persist only a complete pass. A failure or cancellation above
                // throws before this point, so a partial set of answers cannot
                // make the next pass look complete.
                _availability?.Save();

                ClearStatusMessage();
                PopulateSessions(merged, null);
            }
            catch (OperationCanceledException)
            {
                // A canceled postback may have reached the server after the
                // response was abandoned. The next pass must not reuse a form
                // whose view state may be half-used.
                invalidate = true;
                throw;
            }
            catch
            {
                invalidate = true;
                throw;
            }
            finally
            {
                plan.Dispose();

                if (invalidate)
                {
                    // A failed or canceled session must not serve the next
                    // pass. Retry opens a fresh client and replays the cascade.
                    DiscardAvailabilityClient();
                }
            }
        }
        finally
        {
            _availabilityGate.Release();
        }
    }

    /// <summary>
    /// Runs one all-classes worker: worker 0 drives the prepared client, the
    /// others open their own client only when the plan has enough work. Every
    /// failure is recorded on the plan so the pass fails as a whole; a genuine
    /// cancellation is rethrown so the caller can treat it as superseded.
    /// </summary>
    private async Task RunAvailabilityWorkerAsync(
        int worker, AvailabilityPlan plan, FilterChain chain, CancellationToken cancellationToken)
    {
        SvuDownloadClient? owned = null;
        try
        {
            SvuDownloadClient client;
            if (worker == 0)
            {
                client = await GetPreparedAvailabilityClientAsync(chain, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // A helper waits until worker 0 has discovered enough uncached
                // rows (or the class count made it eager). Fail and completion
                // both release this gate; the helper token also aborts a
                // cascade that the completed pass no longer needs.
                await plan.HelpersEnabled.WaitAsync(plan.HelperToken).ConfigureAwait(false);
                if (plan.Failure != null || plan.IsComplete())
                {
                    return;
                }

                owned = await OpenPreparedClientAsync(chain, plan.HelperToken).ConfigureAwait(false);
                if (plan.Failure != null || plan.IsComplete())
                {
                    return;
                }

                client = owned;
            }

            await RunAvailabilityLoopAsync(client, plan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (plan.IsComplete() || plan.Failure != null)
        {
            // The pass finished (or failed) while this helper was still
            // opening its client. That cancellation is expected, not a pass
            // failure; the worker that ended the pass reports the result.
            return;
        }
        catch (Exception ex)
        {
            // A per-request timeout is an OperationCanceledException too, but
            // the pass itself was not canceled. Record it as a failure instead
            // of letting an empty list look like a completed pass.
            plan.Fail(ex);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Claims class discovery first, then individual rows. A worker stays on a
    /// class while the class keeps yielding rows and re-selects the class only
    /// when it moves to another one or steals from a class another worker owns.
    /// </summary>
    private async Task RunAvailabilityLoopAsync(
        SvuDownloadClient client, AvailabilityPlan plan, CancellationToken cancellationToken)
    {
        var form = new WorkerForm();

        while (plan.Failure is null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var owned = plan.ClaimDiscovery();
            if (owned is not null)
            {
                await DiscoverClassAsync(owned, client, form, plan, cancellationToken)
                    .ConfigureAwait(false);

                while (plan.Failure is null)
                {
                    int index = Interlocked.Increment(ref owned.NextRow);
                    if (index >= owned.Rows.Length)
                    {
                        break;
                    }

                    await CheckSessionAsync(owned, index, client, form, plan, cancellationToken)
                        .ConfigureAwait(false);
                }

                continue;
            }

            // Every class is already claimed. Take a row instead of waiting for
            // its owner to finish; this is what keeps one long class from
            // becoming the whole pass's tail.
            var stolen = plan.TryStealRow(out int row);
            if (stolen is not null)
            {
                if (!string.Equals(form.ClassValue, stolen.Option.Value, StringComparison.Ordinal))
                {
                    await SelectClassAsync(stolen, client, form, cancellationToken)
                        .ConfigureAwait(false);
                }

                await CheckSessionAsync(stolen, row, client, form, plan, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (plan.IsComplete())
            {
                // Release helpers that are still waiting for the row threshold
                // and abort a cascade that no longer has work. They see the
                // completed plan and exit without another postback.
                plan.MarkComplete();
                return;
            }

            // Another worker owns a class that has not published its rows yet,
            // or a row claim is still in flight. Wait without spinning.
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fetches one class grid and publishes its rows. The grid is fetched on
    /// every pass, so a newly scheduled session is always discovered; the cache
    /// only skips the per-row postback for rows it already knows.
    /// </summary>
    private async Task DiscoverClassAsync(
        AvailabilityClass item,
        SvuDownloadClient client,
        WorkerForm form,
        AvailabilityPlan plan,
        CancellationToken cancellationToken)
    {
        var page = await client.ChooseAsync(
            SvuDownloadClient.ClassControl, item.Option.Value, cancellationToken).ConfigureAwait(false);

        form.ClassValue = item.Option.Value;
        form.RowIndices.Clear();

        var rows = page.HasSessionsGrid ? page.Sessions : new List<SvuSession>();
        var sessions = new SvuSession[rows.Count];
        var cached = new bool[rows.Count];
        int uncached = 0;

        for (int i = 0; i < rows.Count; i++)
        {
            var session = rows[i];
            session.ClassValue = item.Option.Value;
            sessions[i] = session;
            form.RowIndices[session.CacheKey] = session.Index;

            if (_availability is not null
                && _availability.TryGet(session, out var links))
            {
                cached[i] = true;
                if (links.Count > 0)
                {
                    session.Files.AddRange(links);
                }
            }
            else
            {
                uncached++;
            }
        }

        item.Rows = sessions;
        item.Cached = cached;

        // Publish the whole row set before any other worker can claim a row.
        Volatile.Write(ref item.Discovered, 1);
        plan.NoteDiscovered(uncached);
    }

    /// <summary>
    /// Re-selects a class on a worker that stole one of its rows. The fresh
    /// grid is mapped by cache key because the row indices can shift between
    /// two postbacks; a session that disappeared is skipped, not guessed.
    /// </summary>
    private static async Task SelectClassAsync(
        AvailabilityClass item,
        SvuDownloadClient client,
        WorkerForm form,
        CancellationToken cancellationToken)
    {
        var page = await client.ChooseAsync(
            SvuDownloadClient.ClassControl, item.Option.Value, cancellationToken).ConfigureAwait(false);

        form.ClassValue = item.Option.Value;
        form.RowIndices.Clear();
        if (page.HasSessionsGrid)
        {
            foreach (var session in page.Sessions)
            {
                form.RowIndices[session.CacheKey] = session.Index;
            }
        }
    }

    /// <summary>
    /// Answers one claimed session. A cached row costs no postback. An uncached
    /// row selects its class first when this worker is on another class, then
    /// selects the row by the index from the latest grid for that cache key.
    /// </summary>
    private async Task CheckSessionAsync(
        AvailabilityClass item,
        int index,
        SvuDownloadClient client,
        WorkerForm form,
        AvailabilityPlan plan,
        CancellationToken cancellationToken)
    {
        var session = item.Rows[index];
        if (item.Cached[index])
        {
            // DiscoverClassAsync already restored the links from the cache.
            Interlocked.Increment(ref item.Processed);
            return;
        }

        if (!string.Equals(form.ClassValue, item.Option.Value, StringComparison.Ordinal))
        {
            await SelectClassAsync(item, client, form, cancellationToken).ConfigureAwait(false);
        }

        if (!form.RowIndices.TryGetValue(session.CacheKey, out int freshIndex))
        {
            // The archive no longer lists this session. It has no recording to
            // offer and is not a transport failure.
            Interlocked.Increment(ref item.Processed);
            return;
        }

        var selected = await client.SelectRowAsync(freshIndex, cancellationToken).ConfigureAwait(false);
        _availability?.Set(session, selected.FileLinks);

        session.Files.Clear();
        session.Files.AddRange(selected.FileLinks);
        Interlocked.Increment(ref item.Processed);
    }

    /// <summary>
    /// True when the prepared client still belongs to this filter chain and is
    /// inside the reuse window. The pass holds the availability gate, so the
    /// caller is the only one that can replace the client.
    /// </summary>
    private bool CanReuseAvailabilityClient(FilterChain chain)
    {
        lock (_clientGate)
        {
            return IsAvailabilityClientFresh(chain);
        }
    }

    private bool IsAvailabilityClientFresh(FilterChain chain) =>
        _availabilityClient is not null
        && _availabilityChain == chain
        && DateTimeOffset.UtcNow - _availabilityPreparedAt <= AvailabilityReuseWindow;

    /// <summary>
    /// Returns the prepared client for worker 0, replaying the cascade only
    /// when there is no fresh client for this chain. The availability gate is
    /// held by the pass, so a canceled pass has already released the form.
    /// </summary>
    private async Task<SvuDownloadClient> GetPreparedAvailabilityClientAsync(
        FilterChain chain, CancellationToken cancellationToken)
    {
        lock (_clientGate)
        {
            if (_disposed)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (IsAvailabilityClientFresh(chain))
            {
                return _availabilityClient!;
            }
        }

        // The old client belongs to a different chain, is past the reuse
        // window, or came from a failed pass. No worker can still be using it:
        // this pass holds the gate and the previous pass released it.
        DiscardAvailabilityClient();

        var client = await OpenPreparedClientAsync(chain, cancellationToken).ConfigureAwait(false);
        lock (_clientGate)
        {
            if (_disposed)
            {
                client.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }

            _availabilityClient = client;
            _availabilityChain = chain;
            _availabilityPreparedAt = DateTimeOffset.UtcNow;
        }

        return client;
    }

    private void DiscardAvailabilityClient()
    {
        SvuDownloadClient? client;
        lock (_clientGate)
        {
            client = _availabilityClient;
            _availabilityClient = null;
            _availabilityChain = null;
            _availabilityPreparedAt = default;
        }

        client?.Dispose();
    }

    /// <summary>
    /// The archive's grid lists every session, including sessions whose
    /// recording was never uploaded or has since been removed. A file link only
    /// appears after the row is selected, so this pass selects each row and
    /// keeps only sessions with at least one .lrec. A single class stays
    /// sequential because one WebForms client owns one view state; replaying
    /// the whole cascade per worker would cost more requests than it saves for
    /// a short list. The all-classes pass uses independent clients per worker
    /// instead. This pass is deliberately silent: the caller owns the normal
    /// loading spinner, and no per-row progress is pushed to the page.
    /// </summary>
    private async Task PopulateAvailableSessionsAsync(
        IReadOnlyList<SvuSession> sessions, string? classValue, CancellationToken cancellationToken)
    {
        var available = new List<SvuSession>(sessions.Count);
        var client = await GetClientAsync(cancellationToken);

        for (int i = 0; i < sessions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = sessions[i];
            if (classValue != null && string.IsNullOrEmpty(session.ClassValue))
            {
                session.ClassValue = classValue;
            }

            if (_availability is not null
                && _availability.TryGet(session, out var cached))
            {
                if (cached.Count == 0)
                {
                    continue;
                }

                session.Files.Clear();
                session.Files.AddRange(cached);
                available.Add(session);
                continue;
            }

            var selected = await client.SelectRowAsync(session.Index, cancellationToken);
            _availability?.Set(session, selected.FileLinks);
            if (selected.FileLinks.Count == 0)
            {
                continue;
            }

            session.Files.Clear();
            session.Files.AddRange(selected.FileLinks);
            available.Add(session);
        }

        // Persist only after the whole class was checked; see FetchAllClassesAsync.
        _availability?.Save();

        ClearStatusMessage();
        PopulateSessions(available, classValue);
    }

    private void PopulateSessions(IEnumerable<SvuSession> sessions, string? classValue)
    {
        _suppress = true;
        try
        {
            foreach (var row in Sessions)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }

            Sessions.Clear();

            foreach (var session in sessions)
            {
                if (classValue != null && string.IsNullOrEmpty(session.ClassValue))
                {
                    session.ClassValue = classValue;
                }

                var row = new DownloadRow(session);
                if (session.Files.Count > 1)
                {
                    // Shown in the status column until the download starts, so
                    // a bundle is not mistaken for a single recording.
                    row.SetFileCountNote();
                }
                row.PropertyChanged += OnRowPropertyChanged;
                Sessions.Add(row);
            }
        }
        finally
        {
            _suppress = false;
        }

        SessionsLoaded = true;
        ClearStatusMessage();
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowHeader));
        OnSelectionChanged();
    }

    private void ResetSessions()
    {
        _suppress = true;
        try
        {
            foreach (var row in Sessions)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }

            Sessions.Clear();
        }
        finally
        {
            _suppress = false;
        }

        SessionsLoaded = false;
        ClearStatusMessage();
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowHeader));
        OnSelectionChanged();
    }

    private void ClearDownstream(int fromLevel)
    {
        _suppress = true;
        try
        {
            if (fromLevel <= 1)
            {
                Programs.Clear();
                SelectedProgram = null;
            }

            if (fromLevel <= 2)
            {
                Courses.Clear();
                SelectedCourse = null;
            }

            if (fromLevel <= 3)
            {
                Tutors.Clear();
                SelectedTutor = null;
            }

            if (fromLevel <= 4)
            {
                Classes.Clear();
                SelectedClass = null;
            }
        }
        finally
        {
            _suppress = false;
        }
    }

    private void SetOptions(
        ObservableCollection<SvuOption> collection,
        List<SvuOption>? options,
        Func<SvuOption?> current,
        Action<SvuOption?> select)
    {
        _suppress = true;
        try
        {
            var previous = current();
            collection.Clear();
            if (options != null)
            {
                foreach (var option in options)
                {
                    // Drop the server's own blank/"0" placeholder rows: the closed
                    // box shows its own hint, and the open list stays free of empties.
                    if (IsPlaceholder(option))
                    {
                        continue;
                    }

                    collection.Add(option);
                }
            }

            // Keep a pick the user made while this list was loading. If its
            // value is gone from the new list, clear the selection. The setter
            // runs suppressed, so preserving a value never starts a second
            // cascade on top of the one already in flight.
            var keep = previous is null
                ? null
                : collection.FirstOrDefault(option =>
                    string.Equals(option.Value, previous.Value, StringComparison.Ordinal));
            select(keep);
        }
        finally
        {
            _suppress = false;
        }
    }

    private void AppendAllClassesOption()
    {
        if (Classes.Any(o => o.Value == AllClassesValue))
        {
            return;
        }

        // The real classes are already populated; add the combined "all classes"
        // entry so one tutor's full catalogue can be fetched in a single list.
        Classes.Add(new SvuOption(AllClassesValue, Loc.Instance["download.allClasses"]));
    }

    // The WebForms page labels its own "please choose" rows ("Select Program",
    // "Select Course", ...). They usually carry value "0", but a populated
    // postback can give them another sentinel value, so match the label as well.
    private static readonly HashSet<string> PlaceholderLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "select program", "select programme", "select course", "select term",
        "select tutor", "select class", "select session",
        "choose", "choose program", "choose programme", "choose course", "choose term",
        "choose tutor", "choose class", "choose session",
        "\u0627\u062e\u062a\u0631",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0628\u0631\u0646\u0627\u0645\u062c",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0645\u0642\u0631\u0631",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0641\u0635\u0644",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0645\u062f\u0631\u0633",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0645\u062d\u0627\u0636\u0631",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u0634\u0639\u0628\u0629",
        "\u0627\u062e\u062a\u0631 \u0627\u0644\u062c\u0644\u0633\u0629"
    };

    private static bool IsPlaceholder(SvuOption? option)
    {
        if (option is null)
        {
            return true;
        }

        var value = option.Value.Trim();
        if (value.Length == 0 || value == "0" || value == "-1")
        {
            return true;
        }

        var label = option.Label.Trim().TrimEnd('.', '\u2026').Trim();
        return label.Length == 0 || PlaceholderLabels.Contains(label);
    }

    private async Task<bool> RunAsync(Func<CancellationToken, Task> work, bool session, CascadeStep step)
    {
        _cascadeCts?.Cancel();
        _cascadeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cascadeCts = cts;

        // A filter change supersedes any in-flight session-grid request. That
        // request will not own _cascadeCts when it finishes, so its finally
        // cannot clear the spinner; clear it here or it stays on screen and
        // makes RetryAsync return forever.
        if (!session)
        {
            IsLoadingSessions = false;
        }

        if (session)
        {
            IsLoadingSessions = true;
        }

        // Any filter change makes the previous download summary stale. Clear
        // it at every level so it can never become the drawer's loading text.
        ClearStatusMessage();

        HasError = false;
        SetError(null);
        _failedStep = null;

        try
        {
            await work(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection, or the window closed.
            return false;
        }
        catch (Exception ex)
        {
            // A failed request is not an empty result: surface the error instead
            // of the "no recordings" label. Raw transport details stay in the log.
            Log.Write($"download request failed: {ex}");
            _failedStep = step;
            ClearStatusMessage();
            HasError = true;
            SetError("download.error");
            return false;
        }
        finally
        {
            if (ReferenceEquals(_cascadeCts, cts))
            {
                if (session)
                {
                    IsLoadingSessions = false;
                }
            }
        }
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadRow.IsSelected) && !_suppress)
        {
            OnSelectionChanged();
        }
    }

    private void OnLanguageChanged()
    {
        RelabelAll();

        foreach (var row in Sessions)
        {
            row.RefreshLocalization();
        }

        // The status line is key-backed, so it resolves in the new language
        // without rebuilding the sentence. The summary is only shown after a
        // run has ended; while one is running the status belongs to that run.
        OnPropertyChanged(nameof(SelectedCountText));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(ErrorMessage));
    }

    /// <summary>
    /// Rebuilds the finished-download sentence in the active language. The
    /// summary is only shown after a run has ended, and is cleared whenever a
    /// filter change or a new run makes it stale.
    /// </summary>
    private void RefreshDownloadSummary()
    {
        if (!_hasSummary)
        {
            return;
        }

        if (_lastCancelled)
        {
            SetStatusKey("download.cancelledAll");
        }
        else if (_lastFailed > 0)
        {
            SetStatusKey("download.doneSome", _lastDone, _lastFailed);
        }
        else
        {
            SetStatusKey("download.done", _lastDone);
        }
    }

    /// <summary>
    /// Clears the status text and forgets the counts behind it, so a later
    /// language switch cannot bring back a summary the user can no longer see.
    /// </summary>
    private void ClearStatusMessage()
    {
        _hasSummary = false;
        _statusKey = null;
        _statusArgs = null;
        OnPropertyChanged(nameof(StatusMessage));
    }

    private void RelabelAll()
    {
        RelabelColumn(Terms, () => SelectedTerm, value => SelectedTerm = value);
        RelabelColumn(Programs, () => SelectedProgram, value => SelectedProgram = value);
        RelabelColumn(Courses, () => SelectedCourse, value => SelectedCourse = value);
        RelabelColumn(Tutors, () => SelectedTutor, value => SelectedTutor = value);
        RelabelColumn(Classes, () => SelectedClass, value => SelectedClass = value);
    }

    private void RelabelColumn(
        ObservableCollection<SvuOption> collection, Func<SvuOption?> get, Action<SvuOption?> set)
    {
        _suppress = true;
        try
        {
            for (int i = 0; i < collection.Count; i++)
            {
                var option = collection[i];
                if (option.Value == AllClassesValue)
                {
                    collection[i] = option with { Label = Loc.Instance["download.allClasses"] };
                }
            }

            var selected = get();
            if (selected != null && selected.Value == AllClassesValue)
            {
                set(collection.FirstOrDefault(o => o.Value == selected.Value));
            }
        }
        finally
        {
            _suppress = false;
        }
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedCountText));
        RaiseCommandStates();
    }

    private void SetAll(bool selected)
    {
        _suppress = true;
        try
        {
            foreach (var row in Sessions)
            {
                row.IsSelected = selected;
            }
        }
        finally
        {
            _suppress = false;
        }

        OnSelectionChanged();
    }

    private void Cancel()
    {
        _downloadCts?.Cancel();
        SetStatusKey("download.cancelling");
    }

    private async Task DownloadAsync()
    {
        var rows = Sessions.Where(row => row.IsSelected).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        _usedNames.Clear();
        _downloadCts = new CancellationTokenSource();
        var token = _downloadCts.Token;
        var layout = new DownloadLayout(SaveDirectory, rows);

        IsDownloading = true;
        ClearStatusMessage();
        int done = 0;
        int failed = 0;
        bool cancelled = false;

        try
        {
            int fileCount = rows.Sum(row => row.Session.Files.Count);
            Log.Write($"download start: {rows.Count} session(s), {fileCount} file(s), mode={(DownloadInParallel ? "parallel" : "queue")}");

            if (DownloadInParallel)
            {
                (done, failed) = await DownloadParallelAsync(rows, layout, token);
            }
            else
            {
                (done, failed) = await DownloadQueuedAsync(rows, layout, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user; rows already marked.
            cancelled = true;
        }
        finally
        {
            IsDownloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;

            _lastDone = done;
            _lastFailed = failed;
            _lastCancelled = cancelled;
            _hasSummary = true;
            RefreshDownloadSummary();
            Log.Write($"download end: {done} session(s) done, {failed} failed, cancelled={cancelled}");
        }
    }

    private async Task<(int Done, int Failed)> DownloadQueuedAsync(
        List<DownloadRow> rows, DownloadLayout layout, CancellationToken cancellationToken)
    {
        int done = 0;
        int failed = 0;

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MarkDownloading(row);

            try
            {
                var request = PrepareDownload(row, layout);
                if (request is null)
                {
                    MarkFailed(row, "download.error.noLink");
                    failed++;
                    continue;
                }

                var outcome = await StartBundleDownloadAsync(request, cancellationToken).ConfigureAwait(true);
                if (outcome == DownloadOutcome.Completed)
                {
                    done++;
                }
                else if (outcome == DownloadOutcome.Failed)
                {
                    failed++;
                }
                else
                {
                    // The client reports cancellation as an outcome, not an
                    // exception. Unwind the queue so the aggregate summary says
                    // "cancelled" instead of "downloaded 0 sessions".
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                row.Status = DownloadStatus.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                // The exception text is transport or filesystem detail: log it,
                // but show the localized generic reason so it can re-translate.
                Log.Write($"download planning failed: {ex}");
                MarkFailed(row, "download.error.file");
                failed++;
            }
        }

        return (done, failed);
    }

    /// <summary>
    /// Plans every bundle first (naming and folders only; the links are cached
    /// from the availability pass), then streams all selected sessions at once.
    /// Each file has its own response stream and progress updates.
    /// </summary>
    private async Task<(int Done, int Failed)> DownloadParallelAsync(
        List<DownloadRow> rows, DownloadLayout layout, CancellationToken cancellationToken)
    {
        int failed = 0;
        var requests = new List<DownloadRequest>();

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MarkDownloading(row);

            try
            {
                var request = PrepareDownload(row, layout);
                if (request is null)
                {
                    MarkFailed(row, "download.error.noLink");
                    failed++;
                }
                else
                {
                    requests.Add(request);
                }
            }
            catch (OperationCanceledException)
            {
                row.Status = DownloadStatus.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                Log.Write($"download planning failed: {ex}");
                MarkFailed(row, "download.error.file");
                failed++;
            }
        }

        if (requests.Count == 0)
        {
            return (0, failed);
        }

        var outcomes = await Task.WhenAll(requests.Select(request =>
            StartBundleDownloadAsync(request, cancellationToken))).ConfigureAwait(true);

        if (outcomes.Any(outcome => outcome == DownloadOutcome.Cancelled))
        {
            // Every started row is already marked Cancelled. Surface the
            // cancellation so the aggregate summary does not claim success.
            throw new OperationCanceledException(cancellationToken);
        }

        int done = outcomes.Count(outcome => outcome == DownloadOutcome.Completed);
        failed += outcomes.Count(outcome => outcome == DownloadOutcome.Failed);
        return (done, failed);
    }

    /// <summary>
    /// Turns the cached links from the availability pass into concrete
    /// destinations. No postback happens here: the grid's form state is shared,
    /// so re-selecting rows while downloads are starting would race the page.
    /// A lone single-recording session keeps the friendly name at the root; every
    /// other case uses the per-session folder (ADR-010). A session with several
    /// recordings keeps the archive's own file names, with a collision suffix.
    /// </summary>
    private DownloadRequest? PrepareDownload(DownloadRow row, DownloadLayout layout)
    {
        var urls = row.Session.Files;
        if (urls.Count == 0)
        {
            return null;
        }

        if (urls.Count == 1)
        {
            string url = urls[0];
            string fileName = BuildFileName(row.Session, url);
            string destination = Path.Combine(layout.FolderFor(row), fileName);
            var file = new DownloadFile(
                url, destination, Path.GetRelativePath(SaveDirectory, destination), fileName);
            return new DownloadRequest(row, new[] { file }, file.RelativePath);
        }

        string bundleFolder = layout.BundleFolderFor(row);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<DownloadFile>(urls.Count);

        foreach (string url in urls)
        {
            string name = DownloadNames.ServerFileName(url);
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            string candidate = name;
            int suffix = 2;
            while (!used.Add(candidate))
            {
                candidate = $"{stem} ({suffix++}){extension}";
            }

            string destination = Path.Combine(bundleFolder, candidate);
            files.Add(new DownloadFile(
                url, destination, Path.GetRelativePath(SaveDirectory, destination), candidate));
        }

        return new DownloadRequest(
            row, files, Path.GetRelativePath(SaveDirectory, bundleFolder));
    }

    /// <summary>
    /// Streams every file of one session. Progress is aggregated across the
    /// bundle, and one failed file does not discard the files that did arrive:
    /// the row fails with the saved count and the first failed name.
    /// </summary>
    private async Task<DownloadOutcome> StartBundleDownloadAsync(
        DownloadRequest request, CancellationToken cancellationToken)
    {
        var row = request.Row;
        int total = request.Files.Count;
        var fractions = new double[total];
        int failed = 0;
        string firstFailed = "";

        try
        {
            var client = await GetClientAsync(cancellationToken);
            for (int i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = request.Files[i];
                int index = i;

                if (total > 1)
                {
                    row.SetNoteKey("download.fileProgress", index + 1, total);
                }

                var progress = new Progress<DownloadProgress>(report =>
                {
                    // A posted callback can arrive after the file (or the whole
                    // bundle) finished; never let it move a finished row back.
                    if (row.Status != DownloadStatus.Downloading)
                    {
                        return;
                    }

                    fractions[index] = report.Total > 0
                        ? Math.Min(1, (double)report.Received / report.Total)
                        : 0;
                    row.Progress = (index + fractions[index]) / total;

                    if (report.Attempt > 1)
                    {
                        if (total > 1)
                        {
                            row.SetNoteKey("download.fileRetrying", index + 1, total);
                        }
                        else
                        {
                            row.SetNoteKey("download.retrying");
                        }
                    }
                });

                var outcome = await client
                    .DownloadAsync(file.Url, file.Destination, progress, cancellationToken)
                    .ConfigureAwait(true);

                if (outcome == DownloadOutcome.Cancelled)
                {
                    row.Status = DownloadStatus.Cancelled;
                    return DownloadOutcome.Cancelled;
                }

                fractions[index] = 1;
                row.Progress = (double)(index + 1) / total;

                if (outcome == DownloadOutcome.Failed)
                {
                    failed++;
                    if (firstFailed.Length == 0)
                    {
                        firstFailed = file.FileName;
                    }
                }
            }

            if (failed == 0)
            {
                row.Status = DownloadStatus.Done;
                row.Progress = 1;
                if (total > 1)
                {
                    row.SetNoteKey("download.filesSaved", total, request.BundlePath);
                }
                else
                {
                    row.Note = request.Files[0].RelativePath;
                }

                return DownloadOutcome.Completed;
            }

            MarkFailed(row, "download.bundleFailed", total - failed, total, firstFailed);
            return DownloadOutcome.Failed;
        }
        catch (OperationCanceledException)
        {
            row.Status = DownloadStatus.Cancelled;
            return DownloadOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            Log.Write($"recording download failed: {ex}");
            MarkFailed(row, "download.error.file");
            return DownloadOutcome.Failed;
        }
    }

    private static void MarkDownloading(DownloadRow row)
    {
        row.Status = DownloadStatus.Downloading;
        row.Progress = 0;
        row.Note = "";
    }

    private static void MarkFailed(DownloadRow row, string reasonKey, params object[] args)
    {
        row.Status = DownloadStatus.Failed;
        if (string.IsNullOrWhiteSpace(reasonKey))
        {
            reasonKey = "download.status.failed";
            args = Array.Empty<object>();
        }

        row.SetNoteKey(reasonKey, args);
        Log.Write($"download failed for {row.Course} / {row.Order}: {row.Note}");
    }

    private sealed record DownloadFile(
        string Url, string Destination, string RelativePath, string FileName);

    private sealed record DownloadRequest(
        DownloadRow Row, IReadOnlyList<DownloadFile> Files, string BundlePath);

    /// <summary>
    /// The destination shape for one download run (ADR-010). One selected
    /// session with one recording keeps the fast path: the chosen folder and the
    /// friendly file name. Every other case uses
    /// <c>&lt;root&gt;\&lt;course&gt;\&lt;class&gt;\&lt;session&gt;</c>, so the same
    /// class never moves depending on what else was selected and several files in
    /// one session stay together.
    /// </summary>
    private sealed class DownloadLayout
    {
        private readonly string _root;
        private readonly bool _multiple;

        public DownloadLayout(string root, IReadOnlyList<DownloadRow> rows)
        {
            _root = root;
            _multiple = rows.Count > 1;
        }

        /// <summary>
        /// The folder for a single-recording session. Only a lone selected
        /// session keeps the root; a session downloaded alongside others is
        /// nested so its file cannot be confused with another session's file.
        /// </summary>
        public string FolderFor(DownloadRow row) =>
            _multiple ? SessionFolder(row) : _root;

        /// <summary>
        /// The folder for a session with several recordings. It is always
        /// course/class qualified, even for a single selected session, so a bare
        /// folder like "S10" is never ambiguous in the root.
        /// </summary>
        public string BundleFolderFor(DownloadRow row) => SessionFolder(row);

        private string SessionFolder(DownloadRow row)
        {
            string course = DownloadNames.FolderPart(row.Session.Course);
            string klass = DownloadNames.FolderPart(row.Session.Class);
            string order = DownloadNames.FolderPart(row.Session.Order);

            return Path.Combine(
                _root,
                course.Length > 0 ? course : "Sessions",
                klass.Length > 0 ? klass : "Sessions",
                order.Length > 0 ? order : "Session");
        }
    }

    private string BuildFileName(SvuSession session, string url) =>
        DownloadNames.FriendlyFileName(
            session.Order, session.Course, session.Class, session.Term, url, _usedNames);

    private void RaiseCommandStates()
    {
        DownloadCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
    }

    private static string ValueOrEmpty(SvuOption? option) =>
        option == null || IsPlaceholder(option) ? string.Empty : option.Value;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;

        _cascadeCts?.Cancel();
        _cascadeCts?.Dispose();
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();

        SvuDownloadClient? client;
        SvuDownloadClient? availability;
        lock (_clientGate)
        {
            client = _client;
            _client = null;
            availability = _availabilityClient;
            _availabilityClient = null;
            _availabilityChain = null;
            _availabilityPreparedAt = default;
        }

        client?.Dispose();
        availability?.Dispose();
    }
}
