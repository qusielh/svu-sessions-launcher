using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using SvuSessionsLauncher.Helpers;
using SvuSessionsLauncher.Localization;
using SvuSessionsLauncher.Services;

namespace SvuSessionsLauncher.Views;

/// <summary>
/// Screen-share viewer. It is pure WPF: <see cref="ISessionConnection"/> frames
/// arrive as raw BGRA pixels, are copied into a writable bitmap, and are scaled
/// 1x/2x/3x/Max without touching the session transport. Closing it never ends
/// the session; the chat owns that lifecycle.
/// </summary>
public partial class ViewerWindow : Window, INotifyPropertyChanged, IDisposable
{
    /// <summary>Height of our single title bar; also the WindowChrome caption height.</summary>
    private const double TitleBarHeight = 32.0;

    private readonly ISessionConnection? _bridge;
    private readonly DispatcherTimer _micGuard;
    private bool _hasNoFrame = true;
    private bool _shown;
    private bool _audioMuted;
    private bool _micMuted = true;
    private float _audioVolume = 1.0f; // 1.0 = 100%
    private bool _audioReady;
    private int _framePixelWidth;
    private int _framePixelHeight;
    private WriteableBitmap? _bitmap;
    private bool _renderQueued;
    private ViewportFrame? _pendingFrame;
    private readonly object _frameGate = new();
    private bool _allowClose;
    private bool _disposed;
    private double _scale = 1.0;
    private double _zoom = 1.0;
    private double _requestedScale = 1.0;
    private bool _fitToWindow = true;
    private bool _updatingViewport;
    private Task? _fadeTask;

    public ViewerWindow(ISessionConnection? bridge = null)
    {
        _bridge = bridge;
        InitializeComponent();
        WindowActivation.Attach(this);
        WindowSizing.ClampToWorkArea(this, MinWidth, MinHeight);
        SizeChanged += (_, _) =>
        {
            UpdateScaleAvailability();
            UpdateViewportLayout();
        };
        DataContext = this;

        // The microphone is permanently muted. Re-assert it on a timer because
        // Windows or another application can hand the capture device back on.
        _micGuard = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _micGuard.Tick += (_, _) => ApplyMicMute();
        Loaded += (_, _) => ApplyMicMute();
        _micGuard.Start();

        // Set the initial audio UI without firing the change handlers (setting
        // Slider.Value in code would otherwise touch the engine on open).
        _audioMuted = false;
        _audioVolume = 1.0f;
        AudioMuteToggle.IsChecked = false;
        AudioVolumeSlider.Value = 100.0;
        UpdateAudioIcon();
        ApplyMicMute();

        if (_bridge != null)
        {
            _bridge.ViewportReceived += OnViewportReceived;
            _bridge.Exited += OnBridgeExited;
            _bridge.SharingChanged += OnSharingChanged;
        }

        _audioReady = true;

        // The viewer is a WPF surface, so language changes while a share is open
        // must refresh its own chrome rather than wait for a reopen.
        ApplyLanguage();
        Loc.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>
    /// Re-reads every viewer string from <see cref="Loc"/> in the active
    /// language. The caption stays left-to-right so the window buttons keep
    /// their side in Arabic; only the text and tooltips change.
    /// </summary>
    private void ApplyLanguage()
    {
        var loc = Loc.Instance;

        Title = loc["viewer.windowTitle"];
        ViewerTitleText.Text = loc["viewer.windowTitle"];
        WaitingText.Text = loc["viewer.waiting"];

        ScaleResetButton.Content = loc["viewer.reset"];
        ScaleResetButton.ToolTip = loc["viewer.resetTip"];
        ScaleDoubleButton.ToolTip = loc["viewer.doubleTip"];
        ScaleTripleButton.ToolTip = loc["viewer.tripleTip"];
        ScaleMaxButton.Content = loc["viewer.max"];
        ScaleMaxButton.ToolTip = loc["viewer.maxTip"];
        AudioMuteToggle.ToolTip = loc["viewer.audioTip"];

        MinButton.ToolTip = loc["window.minimize"];
        ApplyMaximizedVisualState(WindowState == WindowState.Maximized);
        UpdateMicTooltip();
    }

    private void OnLanguageChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(ApplyLanguage);
            return;
        }

        ApplyLanguage();
    }

    public bool HasNoFrame
    {
        get => _hasNoFrame;
        set
        {
            _hasNoFrame = value;
            OnPropertyChanged();
        }
    }

    private void OnViewportReceived(ViewportFrame frame)
    {
        // Called on the network reader thread. Do not block it: stash the newest frame and ask
        // the UI thread to render once. If frames arrive faster than the UI drains them, older
        // ones are dropped rather than queued — the viewer always shows the latest frame, which
        // is exactly what a live screen share wants, and the reader thread is never throttled by
        // rendering.
        lock (_frameGate)
        {
            _pendingFrame = frame;
            if (_renderQueued)
            {
                return;
            }

            _renderQueued = true;
        }

        Dispatcher.BeginInvoke(new Action(RenderPendingFrame), DispatcherPriority.Render);
    }

    private void RenderPendingFrame()
    {
        ViewportFrame? frame;
        lock (_frameGate)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
            _renderQueued = false;
        }

        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return;
        }

        try
        {
            int width = frame.Width;
            int height = frame.Height;
            int stride = width * 4;
            bool sizeChanged = _framePixelWidth != width || _framePixelHeight != height;

            if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            {
                _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                ViewportImage.Source = _bitmap;
            }

            _bitmap.Lock();
            try
            {
                _bitmap.WritePixels(
                    new Int32Rect(0, 0, width, height),
                    frame.Data,
                    stride,
                    0);
            }
            finally
            {
                _bitmap.Unlock();
            }

            HasNoFrame = false;

            _framePixelWidth = width;
            _framePixelHeight = height;

            // Appear only once screen-sharing actually starts, sized to the shared frame so there
            // are no letterbox bars.
            if (!_shown)
            {
                _shown = true;
                SizeToFrameProvisional();
                Show();
                Dispatcher.BeginInvoke(new Action(SizeToFrameExact), DispatcherPriority.Loaded);
            }
            else if (sizeChanged)
            {
                Dispatcher.BeginInvoke(new Action(() => ApplyScale(_requestedScale)), DispatcherPriority.Loaded);
            }
        }
        catch (Exception)
        {
            // Ignore frame errors; the next frame will retry.
        }
    }

    private void OnBridgeExited(int exitCode)
    {
        Dispatcher.Invoke(CloseForSession);
    }

    /// <summary>
    /// Reacts to the tutor's screen share starting/stopping. We only need the
    /// stop edge: hide the viewer when the broadcast ends (it reappears by
    /// itself when the next frame arrives, i.e. if the tutor shares again). A
    /// start edge needs no action -- frames drive showing the window.
    /// </summary>
    private void OnSharingChanged(bool active)
    {
        Dispatcher.Invoke(() =>
        {
            if (active)
            {
                return;
            }

            if (_shown)
            {
                _shown = false;
                Hide();
            }
        });
    }

    /// <summary>
    /// A best-effort size applied before the window is shown (assumes 1 device
    /// pixel == 1 DIP). The exact size is corrected for DPI and the window
    /// chrome once the window is visible.
    /// </summary>
    private void SizeToFrameProvisional()
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        var maxWidth = work.Width * 0.9;
        var maxHeight = (work.Height - TitleBarHeight) * 0.9;
        var scale = Math.Min(1.0, Math.Min(maxWidth / _framePixelWidth, maxHeight / _framePixelHeight));

        Width = _framePixelWidth * scale;
        Height = (_framePixelHeight * scale) + TitleBarHeight;
    }

    /// <summary>
    /// Sizes the window so the image area matches the shared frame's exact
    /// aspect (and native pixel size where the frame fits), accounting for the
    /// display DPI and the title bar / window border. The viewport uses
    /// <c>Stretch="Uniform"</c>, so matching the aspect removes the black bars.
    /// </summary>
    private void SizeToFrameExact() => ApplyScale(1.0);

    private void ScaleReset_Click(object sender, RoutedEventArgs e)
    {
        ScaleResetButton.IsChecked = true;
        ApplyScale(1.0);
    }

    private void ScaleDouble_Click(object sender, RoutedEventArgs e)
    {
        ScaleDoubleButton.IsChecked = true;
        ApplyScale(2.0);
    }

    private void ScaleTriple_Click(object sender, RoutedEventArgs e)
    {
        ScaleTripleButton.IsChecked = true;
        ApplyScale(3.0);
    }

    private void ScaleMax_Click(object sender, RoutedEventArgs e)
    {
        ScaleMaxButton.IsChecked = true;
        ApplyScale(double.PositiveInfinity);
    }

    /// <summary>
    /// Applies a scale preset. Reset (1x) always fits the whole broadcast inside
    /// the work area at 1x or the largest scale the screen allows, with no
    /// scrollbars. 2x/3x keep the window at the largest comfortable size and
    /// zoom the image inside it, with scrollbars only then for panning. This
    /// keeps those presets useful even when the shared frame is already close
    /// to screen size.
    /// </summary>
    private void ApplyScale(double requestedScale)
    {
        // A scale preset replaces the window geometry outright, so finish any
        // active fade before measuring.
        if (!WindowAnimator.TryCancelForResize(this))
        {
            return;
        }

        var maxScale = GetMaxScale();
        if (maxScale <= 0)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
        var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);
        var (chromeWidth, chromeHeight) = MeasureChrome();

        var fits = double.IsPositiveInfinity(requestedScale) || requestedScale <= maxScale + 0.001;
        var windowScale = fits
            ? (double.IsPositiveInfinity(requestedScale) ? maxScale : Math.Max(0.1, requestedScale))
            : maxScale;

        // Reset means "show the whole broadcast", not "force native pixels".
        // When the frame is larger than the screen, 1x therefore scales the
        // window down to the fit limit and lets the viewport fill it, instead
        // of opening a native-size image inside a smaller window and adding a
        // scrollbar on each axis.
        var fitToWindow = fits || requestedScale <= 1.0 + 0.001;
        var zoom = fitToWindow ? 1.0 : Math.Max(1.0, requestedScale);

        _requestedScale = requestedScale;
        _scale = Math.Max(0.1, windowScale);
        _zoom = zoom;
        _fitToWindow = fitToWindow;

        ViewportScroll.HorizontalScrollBarVisibility = fitToWindow
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        ViewportScroll.VerticalScrollBarVisibility = fitToWindow
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;

        var newWidth = Math.Round(imageWidth * _scale + chromeWidth);
        var newHeight = Math.Round(imageHeight * _scale + TitleBarHeight + chromeHeight);
        var centreX = Left + ActualWidth / 2;
        var centreY = Top + ActualHeight / 2;

        var work = SystemParameters.WorkArea;
        Width = newWidth;
        Height = newHeight;
        Left = Math.Max(work.Left, Math.Min(work.Right - newWidth, centreX - newWidth / 2));
        Top = Math.Max(work.Top, Math.Min(work.Bottom - newHeight, centreY - newHeight / 2));

        UpdateViewportLayout();
        UpdateScaleAvailability();
    }

    /// <summary>
    /// Outer size minus the client grid. Both sides must be measured before the
    /// difference means anything: on the first Loaded callback the window can
    /// already have its provisional width while the content grid is still 0,
    /// which made the whole window look like chrome and collapsed the fit scale.
    /// </summary>
    private (double Width, double Height) MeasureChrome()
    {
        if (Content is not FrameworkElement root)
        {
            return (0, 0);
        }

        return ComputeChrome(ActualWidth, ActualHeight, root.ActualWidth, root.ActualHeight);
    }

    /// <summary>
    /// Chrome arithmetic, separate from the WPF read so the unmeasured case is
    /// testable. A zero content size means layout has not happened yet; treating
    /// the whole provisional window as chrome collapsed the fit scale.
    /// </summary>
    private static (double Width, double Height) ComputeChrome(
        double windowWidth,
        double windowHeight,
        double contentWidth,
        double contentHeight)
    {
        if (windowWidth <= 0 || windowHeight <= 0 || contentWidth <= 0 || contentHeight <= 0)
        {
            return (0, 0);
        }

        return (
            Math.Max(0, windowWidth - contentWidth),
            Math.Max(0, windowHeight - contentHeight));
    }

    /// <summary>
    /// Lays the image out at either the viewport size (fit) or its zoomed pixel
    /// size. The scroll viewer supplies panning and scrollbars when the zoomed
    /// image is larger than the window.
    /// </summary>
    private void UpdateViewportLayout()
    {
        if (_updatingViewport || _framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        var viewportWidth = ViewportScroll.ViewportWidth;
        var viewportHeight = ViewportScroll.ViewportHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            viewportWidth = ViewportScroll.ActualWidth;
            viewportHeight = ViewportScroll.ActualHeight;
        }

        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        _updatingViewport = true;
        try
        {
            if (_fitToWindow)
            {
                ViewportHost.Width = viewportWidth;
                ViewportHost.Height = viewportHeight;
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
                var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);
                ViewportHost.Width = Math.Max(1, imageWidth * _zoom);
                ViewportHost.Height = Math.Max(1, imageHeight * _zoom);
            }

            ViewportImage.Width = double.NaN;
            ViewportImage.Height = double.NaN;
        }
        finally
        {
            _updatingViewport = false;
        }

        Dispatcher.BeginInvoke(new Action(CenterViewport), DispatcherPriority.Loaded);
    }

    private void CenterViewport()
    {
        if (_fitToWindow)
        {
            return;
        }

        var x = Math.Max(0, (ViewportHost.Width - ViewportScroll.ViewportWidth) / 2);
        var y = Math.Max(0, (ViewportHost.Height - ViewportScroll.ViewportHeight) / 2);
        ViewportScroll.ScrollToHorizontalOffset(x);
        ViewportScroll.ScrollToVerticalOffset(y);
    }

    private void ViewportScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitToWindow)
        {
            UpdateViewportLayout();
        }
    }

    private double GetMaxScale()
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0 || Content is not FrameworkElement)
        {
            return 0;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
        var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);

        var (chromeWidth, chromeHeight) = MeasureChrome();
        var work = SystemParameters.WorkArea;
        var maxScale = Math.Min(
            (work.Width * 0.9 - chromeWidth) / imageWidth,
            ((work.Height - TitleBarHeight) * 0.9 - chromeHeight) / imageHeight);

        return Math.Max(0.1, maxScale);
    }

    private void UpdateScaleAvailability()
    {
        var maxScale = GetMaxScale();
        if (maxScale <= 0)
        {
            return;
        }

        // 2x/3x are always usable: when the scaled window would not fit, the
        // view zooms inside the largest window and the scroll viewer pans it.
        ScaleDoubleButton.IsEnabled = true;
        ScaleTripleButton.IsEnabled = true;
    }

    private void AudioMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        _audioMuted = AudioMuteToggle.IsChecked == true;
        UpdateAudioIcon();
        ApplyAudioSettings();
    }

    private void AudioVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_audioReady)
        {
            return;
        }

        _audioVolume = (float)(e.NewValue / 100.0);
        ApplyAudioSettings();
    }

    private void UpdateAudioIcon()
    {
        AudioIcon.Data = (Geometry)FindResource(_audioMuted ? "ViewIcon.VolumeMute" : "ViewIcon.Volume");
        AudioIcon.Stroke = (Brush)FindResource(_audioMuted ? "Brush.Muted" : "Brush.Text");
    }

    private void ApplyAudioSettings()
    {
        if (_bridge is null)
        {
            return;
        }

        // Drive the tutor-audio helper through the connection seam. Both mute
        // and volume are applied so the two controls never fight each other.
        // Fire-and-forget: the UI must not block on audio.
        try
        {
            _ = _bridge.SendVoiceMuteAsync(_audioMuted);
            _ = _bridge.SendVoiceVolumeAsync(_audioVolume);
        }
        catch
        {
            // Ignore if we can't control audio
        }
    }

    /// <summary>
    /// Reflects the microphone state in the title bar. The student client is
    /// **listen-only by construction**: the engine never opens a capture device
    /// and never transmits mic audio (see SessionEngine.OpenVoiceChannel), so
    /// the mic is reported muted as a policy state, not by muting the OS device.
    ///
    /// This is deliberately *not* an OS-level mute: the old launcher shared one
    /// applet for mic + speaker, which is fragile. When/if the microphone is
    /// (re)implemented as a real transmit path, the live state should be sourced
    /// from that path here and the icon bound to it -- this method is the seam.
    /// </summary>
    private void ApplyMicMute()
    {
        // Our own capture state: no transmit path exists yet, so it is always off.
        _micMuted = true;
        MicIcon.Data = (Geometry)FindResource(_micMuted ? "ViewIcon.MicOff" : "ViewIcon.Mic");
        MicIcon.Stroke = (Brush)FindResource(_micMuted ? "Brush.Muted" : "Brush.Danger");
        UpdateMicTooltip();
    }

    private void UpdateMicTooltip()
    {
        MicIcon.ToolTip = Loc.Instance[_micMuted ? "viewer.micMuted" : "viewer.micLive"];
    }

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowAnimator.Minimize(this);

    private void MaxButton_Click(object sender, RoutedEventArgs e) => WindowAnimator.ToggleMaximize(this);

    /// <summary>
    /// Closes the viewer on the launcher's terms -- when the chat/session ends or
    /// the engine exits. This is the only close that is allowed; see
    /// <see cref="OnClosing"/>. Named so the call site makes the intent obvious
    /// (the window has no close button and cannot be closed by hand).
    /// </summary>
    public void CloseForSession()
    {
        _ = FadeOutAndCloseAsync();
    }

    /// <summary>
    /// Dissolves the video surface out with the same transition as the chat and
    /// the window state changes. The screen share is already stopped by the time
    /// the launcher calls this, so there is nothing live to keep visible.
    /// </summary>
    public Task FadeOutAndCloseAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (_fadeTask is not null)
        {
            return _fadeTask;
        }

        _allowClose = true;

        // The viewer is pure WPF, so its own surface can be printed even when
        // the chat covers it during the coordinated close.
        _fadeTask = WindowAnimator.FadeOutAndClose(this, CloseSafely, captureCovered: true);
        return _fadeTask;
    }

    /// <summary>Closes unless WPF is already tearing the window down.</summary>
    private void CloseSafely()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // Already closing.
        }
    }

    // Windows 11 rounds every top-level window's corners; on a video surface that
    // clips the screen share itself, so the shared image appears to have rounded
    // top corners. Ask DWM to leave the viewer square.
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpDoNotRound = 1;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int preference = DwmwcpDoNotRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // Older Windows has no corner preference; nothing to undo.
        }

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        WindowAnimator.Attach(this);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        WindowAnimator.HandleMessage(hwnd, this, msg, wParam, lParam, ref handled);
        return IntPtr.Zero;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        ApplyMaximizedVisualState(WindowState == WindowState.Maximized);
    }

    private void ApplyMaximizedVisualState(bool maximized)
    {
        // While maximized the top edge must be caption, not a resize border:
        // WindowChrome would otherwise report HTTOP for the first 6px and a
        // double-click at y=0 would not restore the window.
        if (WindowChrome.GetWindowChrome(this) is { } chrome)
        {
            chrome.ResizeBorderThickness = maximized ? new Thickness(0) : new Thickness(6);
        }

        MaxIcon.Data = (Geometry)FindResource(maximized ? "ViewIcon.Restore" : "ViewIcon.Max");
        MaxButton.ToolTip = Loc.Instance[maximized ? "window.restore" : "window.maximize"];
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _micGuard.Stop();
        Loc.LanguageChanged -= OnLanguageChanged;

        if (_bridge != null)
        {
            _bridge.ViewportReceived -= OnViewportReceived;
            _bridge.Exited -= OnBridgeExited;
            _bridge.SharingChanged -= OnSharingChanged;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The viewer is not the user's to close. Ignore every user-initiated
        // close (Alt+F4, the window system menu, taskbar "Close window") so a
        // session that is still sharing keeps its viewer on screen; only the
        // launcher's own CloseForSession() is allowed through.
        if (!_allowClose)
        {
            e.Cancel = true;
            return;
        }

        Dispose();
        base.OnClosing(e);
    }
}
