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
/// arrive as raw BGRA pixels, are copied into a writable bitmap, and are shown
/// at 1x, 1.25x, 1.5x, or 2x the broadcast frame's own pixels without touching
/// the session transport. Closing it never ends the session; the chat owns that
/// lifecycle.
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
    private double _scaleFactor = 1.0;
    private double _requestedFactor = 1.0;
    private bool _fitToWindow = true;
    private bool _applyingPreset;
    private double _appliedWindowWidth;
    private double _appliedWindowHeight;
    private Task? _fadeTask;

    public ViewerWindow(ISessionConnection? bridge = null)
    {
        _bridge = bridge;
        InitializeComponent();
        WindowActivation.Attach(this);
        WindowSizing.ClampToWorkArea(this, MinWidth, MinHeight);
        // A DPI change alters how many DIPs a frame pixel occupies. Re-apply
        // the current preset so the image stays an exact multiple of the
        // broadcast's physical pixels on the new monitor. A maximized window
        // keeps its work-area size; only the image host is recomputed.
        DpiChanged += (_, _) =>
        {
            if (!_shown || _framePixelWidth <= 0 || _framePixelHeight <= 0)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdatePresetAvailability();
                if (_fitToWindow || WindowState != WindowState.Normal)
                {
                    UpdateViewportLayout();
                }
                else
                {
                    ApplyScale(_requestedFactor);
                }
            }), DispatcherPriority.Loaded);
        };
        SizeChanged += OnViewerSizeChanged;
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
        Scale125Button.ToolTip = loc["viewer.scale125Tip"];
        Scale150Button.ToolTip = loc["viewer.scale150Tip"];
        Scale200Button.ToolTip = loc["viewer.scale200Tip"];
        ScaleMaxButton.Content = loc["viewer.max"];
        ScaleMaxButton.ToolTip = loc["viewer.maxTip"];
        AudioMuteToggle.ToolTip = loc["viewer.audioTip"];

        MinButton.ToolTip = loc["window.minimize"];
        ApplyMaximizedVisualState(WindowState == WindowState.Maximized);
        UpdateMicTooltip();

        // A disabled preset carries the "does not fit" tooltip, so it must
        // follow a language change too.
        UpdatePresetAvailability();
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

            // Appear only once screen-sharing actually starts, at the broadcast frame's own
            // size. Show() materializes the HWND and the layout, so the exact DPI- and
            // chrome-corrected size can be applied before the first frame is rendered.
            if (!_shown)
            {
                _shown = true;
                SizeToFrameProvisional();
                Show();
                UpdateLayout();
                SizeToFrameExact();
            }
            else if (sizeChanged)
            {
                // The tutor changed the broadcast resolution. Re-evaluate the
                // presets for the new frame; a fixed preset that no longer
                // fits falls back to Max, and fit mode simply refits.
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdatePresetAvailability();
                    if (_fitToWindow)
                    {
                        UpdateViewportLayout();
                    }
                    else
                    {
                        ApplyScale(_requestedFactor);
                    }
                }), DispatcherPriority.Loaded);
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
    /// Native frame size, clamped to the work area, applied before the window
    /// is shown. WPF sizes windows in DIPs, so this assumes one device pixel
    /// equals one DIP; <see cref="SizeToFrameExact"/> corrects for the display
    /// DPI and the measured chrome as soon as the window has a presentation
    /// source. The provisional size deliberately does not shrink the frame to
    /// a percentage of the screen: first appearance and Reset both mean the
    /// broadcast's own pixels.
    /// </summary>
    private void SizeToFrameProvisional()
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(_framePixelWidth, work.Width));
        Height = Math.Max(MinHeight, Math.Min(_framePixelHeight + TitleBarHeight, work.Height));
    }

    /// <summary>
    /// First appearance and Reset both show the broadcast at its own pixel
    /// size (1:1). The image host is laid out in DIPs, so the DPI conversion
    /// keeps one frame pixel on exactly one physical screen pixel.
    /// </summary>
    private void SizeToFrameExact()
    {
        ScaleResetButton.IsChecked = true;
        ApplyScale(1.0);
    }

    private void ScaleReset_Click(object sender, RoutedEventArgs e) => SelectScale(ScaleResetButton, 1.0);

    private void Scale125_Click(object sender, RoutedEventArgs e) => SelectScale(Scale125Button, 1.25);

    private void Scale150_Click(object sender, RoutedEventArgs e) => SelectScale(Scale150Button, 1.5);

    private void Scale200_Click(object sender, RoutedEventArgs e) => SelectScale(Scale200Button, 2.0);

    private void ScaleMax_Click(object sender, RoutedEventArgs e) =>
        SelectScale(ScaleMaxButton, double.PositiveInfinity);

    /// <summary>Marks one preset and applies its frame factor.</summary>
    private void SelectScale(RadioButton button, double factor)
    {
        if (!button.IsEnabled)
        {
            return;
        }

        button.IsChecked = true;
        ApplyScale(factor);
    }

    /// <summary>
    /// Applies a preset against the broadcast frame's pixels. Reset is 1:1,
    /// 1.25x/1.5x/2x multiply both axes exactly, and Max is the largest
    /// uniform scale whose image plus the title bar fits the work area. A
    /// fixed preset that cannot fit is disabled in the UI; if it is reached
    /// anyway, Max takes over. When even 1:1 cannot fit, Reset keeps the
    /// whole frame visible at the largest fitting scale instead of clipping
    /// it or adding scrollbars.
    /// </summary>
    private void ApplyScale(double requestedFactor)
    {
        // A preset replaces the window geometry outright, so finish any
        // active fade before measuring.
        if (!WindowAnimator.TryCancelForResize(this))
        {
            return;
        }

        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        if (double.IsNaN(requestedFactor) || requestedFactor <= 0)
        {
            return;
        }

        // The size change below is ours. Without this guard the SizeChanged
        // handler sees the intermediate layout size, treats it as a manual
        // resize, and clears the preset that was just selected.
        _applyingPreset = true;

        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
        var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);
        var (chromeWidth, chromeHeight) = MeasureChrome();
        var work = SystemParameters.WorkArea;

        _requestedFactor = requestedFactor;
        var factor = ResolveFactor(
            requestedFactor, imageWidth, imageHeight, chromeWidth, chromeHeight, work);

        // Ceiling keeps a fractional DIP size from becoming a one-pixel
        // overflow. The window never exceeds the work area: presets that do
        // not fit are disabled, and Max is computed from this same bound.
        var newWidth = Math.Max(MinWidth, Math.Min(
            Math.Ceiling(imageWidth * factor + chromeWidth), work.Width));
        var newHeight = Math.Max(MinHeight, Math.Min(
            Math.Ceiling(imageHeight * factor + TitleBarHeight + chromeHeight), work.Height));

        _scaleFactor = factor;
        _fitToWindow = false;
        _appliedWindowWidth = newWidth;
        _appliedWindowHeight = newHeight;

        var centreX = Left + ActualWidth / 2;
        var centreY = Top + ActualHeight / 2;
        Width = newWidth;
        Height = newHeight;
        Left = Math.Max(work.Left, Math.Min(work.Right - newWidth, centreX - newWidth / 2));
        Top = Math.Max(work.Top, Math.Min(work.Bottom - newHeight, centreY - newHeight / 2));

        UpdateViewportLayout();
        UpdatePresetAvailability();

        // Release the guard only after the layout caused by this preset has
        // settled. A later user resize is then free to switch to fit mode.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _applyingPreset = false;
            UpdatePresetAvailability();
        }), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The exact factor to lay the image out at. Max is computed from the
    /// available width and height independently, then the smaller one is
    /// used, so the broadcast's pixel ratio is preserved at the closest size
    /// that fits. A fixed preset that does not fit falls back to Max.
    /// </summary>
    private double ResolveFactor(
        double requestedFactor,
        double imageWidth,
        double imageHeight,
        double chromeWidth,
        double chromeHeight,
        Rect work)
    {
        if (double.IsPositiveInfinity(requestedFactor))
        {
            return GetMaxScale(imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        }

        if (Fits(requestedFactor, imageWidth, imageHeight, chromeWidth, chromeHeight, work))
        {
            return requestedFactor;
        }

        if (requestedFactor > 1.0 + 0.001)
        {
            _requestedFactor = double.PositiveInfinity;
            ScaleMaxButton.IsChecked = true;
            return GetMaxScale(imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        }

        // 1:1 plus the title bar is taller than this screen. Keeping the
        // Reset selection and showing the whole frame at the largest fitting
        // scale is the only no-scroll, no-clip option.
        return GetMaxScale(imageWidth, imageHeight, chromeWidth, chromeHeight, work);
    }

    private static bool Fits(
        double factor,
        double imageWidth,
        double imageHeight,
        double chromeWidth,
        double chromeHeight,
        Rect work) =>
        imageWidth * factor + chromeWidth <= work.Width + 0.5
        && imageHeight * factor + TitleBarHeight + chromeHeight <= work.Height + 0.5;

    private static double GetMaxScale(
        double imageWidth,
        double imageHeight,
        double chromeWidth,
        double chromeHeight,
        Rect work)
    {
        if (imageWidth <= 0 || imageHeight <= 0)
        {
            return 1.0;
        }

        var widthScale = (work.Width - chromeWidth) / imageWidth;
        var heightScale = (work.Height - TitleBarHeight - chromeHeight) / imageHeight;
        return Math.Max(0.05, Math.Min(widthScale, heightScale));
    }

    /// <summary>
    /// Enables the fixed presets that fit the work area with the title bar
    /// included. Max and Reset stay available: Max is the largest fitting
    /// scale, and Reset falls back to that same scale when 1:1 cannot fit.
    /// </summary>
    private void UpdatePresetAvailability()
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
        var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);
        var (chromeWidth, chromeHeight) = MeasureChrome();
        var work = SystemParameters.WorkArea;

        UpdatePresetButton(Scale125Button, 1.25, "viewer.scale125Tip",
            imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        UpdatePresetButton(Scale150Button, 1.5, "viewer.scale150Tip",
            imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        UpdatePresetButton(Scale200Button, 2.0, "viewer.scale200Tip",
            imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        ScaleResetButton.IsEnabled = true;
        ScaleMaxButton.IsEnabled = true;
    }

    private void UpdatePresetButton(
        RadioButton button,
        double factor,
        string tipKey,
        double imageWidth,
        double imageHeight,
        double chromeWidth,
        double chromeHeight,
        Rect work)
    {
        bool fits = Fits(factor, imageWidth, imageHeight, chromeWidth, chromeHeight, work);
        button.IsEnabled = fits;
        button.ToolTip = Loc.Instance[fits ? tipKey : "viewer.scaleTooLarge"];
    }

    /// <summary>
    /// A user resize switches to fit mode: the image fills the viewport while
    /// keeping its own pixel ratio, so black bars appear when the window ratio
    /// differs. The presets are cleared because they always refer to the
    /// broadcast, not to the current window. A preset-sized change is ours and
    /// must not switch modes.
    /// </summary>
    private void OnViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        if (_applyingPreset)
        {
            return;
        }

        if (!_fitToWindow
            && Math.Abs(e.NewSize.Width - _appliedWindowWidth) < 1.5
            && Math.Abs(e.NewSize.Height - _appliedWindowHeight) < 1.5)
        {
            return;
        }

        _fitToWindow = true;
        ClearScaleSelection();
        UpdateViewportLayout();
    }

    private void ClearScaleSelection()
    {
        ScaleResetButton.IsChecked = false;
        Scale125Button.IsChecked = false;
        Scale150Button.IsChecked = false;
        Scale200Button.IsChecked = false;
        ScaleMaxButton.IsChecked = false;
    }

    /// <summary>
    /// Outer size minus the client grid. Both sides must be measured before the
    /// difference means anything: on the first reveal the window can already
    /// have its provisional width while the content grid is still 0, which
    /// makes the whole window look like chrome.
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
    /// the whole provisional window as chrome inflates the requested size.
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
    /// Lays the image host out at the broadcast's exact scaled pixel size in
    /// preset mode, or at the viewport size in fit mode. The image uses
    /// <c>Stretch="Uniform"</c>, so fit mode keeps the broadcast ratio and
    /// letterboxes instead of distorting it. No mode ever needs a scrollbar.
    /// </summary>
    private void UpdateViewportLayout()
    {
        if (_framePixelWidth <= 0 || _framePixelHeight <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var imageWidth = _framePixelWidth / (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX);
        var imageHeight = _framePixelHeight / (dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);

        if (_fitToWindow)
        {
            // ActualWidth/Height are the arranged viewport and are already
            // current when SizeChanged fires; ViewportHeight can still carry
            // the previous layout's value at that moment.
            var viewportWidth = ViewportScroll.ActualWidth;
            var viewportHeight = ViewportScroll.ActualHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0)
            {
                viewportWidth = ViewportScroll.ViewportWidth;
                viewportHeight = ViewportScroll.ViewportHeight;
            }

            if (viewportWidth <= 0 || viewportHeight <= 0)
            {
                return;
            }

            ViewportHost.Width = viewportWidth;
            ViewportHost.Height = viewportHeight;
        }
        else
        {
            ViewportHost.Width = Math.Max(1, imageWidth * _scaleFactor);
            ViewportHost.Height = Math.Max(1, imageHeight * _scaleFactor);
        }

        ViewportImage.Width = double.NaN;
        ViewportImage.Height = double.NaN;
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
