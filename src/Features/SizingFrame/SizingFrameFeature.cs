using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;

namespace CropStage.Features.SizingFrame;

public enum RecordingPhase
{
    Idle,
    Starting,
    Recording,
    Finishing
}

/// <summary>
/// Coordinates the sizing frame: dialog + frame window, state persistence,
/// geometry sync, screenshot capture and screen recording.
/// </summary>
public sealed class SizingFrameFeature : IDisposable
{
    private const int EscHotkeyId = 9998;

    private readonly AppConfig _config;
    private readonly FrameState _state;

    private SizingDialogWindow? _dialog;
    private SizingFrameBorder? _frame;
    private GlobalHotkey? _escHotkey;
    private double _dialogWidthCache;
    private double _dialogHeightCache;
    private bool _visible;
    private bool _disposed;
    private bool _closing;
    private bool _suppressSync;
    private double _preResizeDialogLeft;
    private double _preResizeDialogTop;
    private int _pendingDialogPhysicalLeft;
    private int _pendingDialogPhysicalTop;
    private bool _hasPendingDialogPosition;
    private bool _dialogInsideFrame;
    private RecordingPhase _recordingPhase = RecordingPhase.Idle;
    // Set from the moment a recording has started until its file is finalized.
    private RegionRecorder? _recorder;
    private CpuUsageSampler? _cpuSampler;

    public bool IsVisible => _visible;
    /// <summary>Raised with the path of a saved screenshot or recording.</summary>
    public event EventHandler<string>? CaptureSaved;
    /// <summary>
    /// Raised with a user-facing message when a screenshot or recording fails, an empty save folder
    /// included. A capture of a rect that is not fully on-screen is skipped with only a log line.
    /// </summary>
    public event EventHandler<string>? CaptureFailed;

    public SizingFrameFeature(AppConfig config)
    {
        _config = config;
        _state = new FrameState(config);
    }

    public bool HideWithEsc
    {
        get => _state.HideWithEsc;
        set
        {
            if (_state.HideWithEsc == value) return;
            _state.HideWithEsc = value;
            if (_visible)
            {
                _escHotkey?.Dispose();
                _escHotkey = null;
                if (value) RegisterEscHotkey();
            }
        }
    }

    public ClipboardMode ClipboardMode
    {
        get => _state.ClipboardMode;
        set
        {
            if (_state.ClipboardMode == value) return;
            _state.ClipboardMode = value;
            _dialog?.ApplyClipboardMode(value);
        }
    }

    public CrosshairMode CrosshairMode
    {
        get => _state.CrosshairMode;
        set => _state.CrosshairMode = value;
    }

    public FolderActivationMode FolderActivationMode
    {
        get => _state.FolderActivationMode;
        set => _state.FolderActivationMode = value;
    }

    public CaptureFormat CaptureFormat
    {
        get => _state.CaptureFormat;
        set
        {
            if (_state.CaptureFormat == value) return;
            _state.CaptureFormat = value;
            // Filename's extension follows the format so the dialog reflects what will be written.
            var newExt = ScreenshotCapture.GetExtension(value);
            var stem = Path.GetFileNameWithoutExtension(_state.Filename);
            _state.Filename = stem + newExt;
            if (_dialog != null)
                _dialog.SetFields(_dialog.WidthValue, _dialog.HeightValue, _dialog.FolderValue, _state.Filename);
        }
    }

    public bool Resizable
    {
        get => _state.Resizable;
        set
        {
            if (_state.Resizable == value) return;
            _state.Resizable = value;
            ApplyFrameResizable();
        }
    }

    public bool StartWithWindowsInitialized
    {
        get => _state.StartWithWindowsInitialized;
        set => _state.StartWithWindowsInitialized = value;
    }

    public void Toggle()
    {
        if (_visible)
            Hide();
        else
            Show();
    }

    /// <summary>
    /// Called from a global hotkey (e.g. PrintScreen): opens the dialog if closed,
    /// or triggers a screenshot if already open.
    /// </summary>
    public void TakeScreenshotOrShow()
    {
        if (_visible)
            OnScreenshotRequested(this, EventArgs.Empty);
        else
            Show();
    }

    /// <summary>
    /// Called from the record hotkey: opens the dialog if closed, otherwise starts or stops
    /// recording the frame interior.
    /// </summary>
    public void ToggleRecordingOrShow()
    {
        if (_visible)
            OnRecordRequested(this, EventArgs.Empty);
        else
            Show();
    }

    private void Show()
    {
        EnsureWindows();
        _dialog!.SetFields(_state.Width, _state.Height, _state.Folder, _state.Filename);

        if (_state.Left.HasValue && _state.Top.HasValue)
            PlaceAtSavedPosition(_state.Left.Value, _state.Top.Value);
        else
            PlaceDialogAndFrameCentered();

        ShowWindowsAtCurrentState();
    }

    public void ShowAtRect(int leftPx, int topPx, int widthPx, int heightPx)
    {
        _state.Width = widthPx;
        _state.Height = heightPx;
        _state.Left = leftPx;
        _state.Top = topPx;

        EnsureWindows();
        _dialog!.SetFields(widthPx, heightPx, _state.Folder, _state.Filename);
        PlaceAtSavedPosition(leftPx, topPx);
        ShowWindowsAtCurrentState();
    }

    public void HideIfVisible()
    {
        if (_visible) Hide();
    }

    private void ShowWindowsAtCurrentState()
    {
        var initialMode = _state.FolderActivationMode switch
        {
            FolderActivationMode.DefaultFolder      => DialogMode.DimensionsOnly,
            FolderActivationMode.SpecifyDestination => DialogMode.Regular,
            FolderActivationMode.LastUsed           => _state.LastDialogMode,
            _                                       => DialogMode.Regular,
        };
        _dialog!.SetMode(initialMode);
        _dialog.Show();
        // Forward keyboard messages from the WinForms message pump into WPF's input system.
        // Without this, WPF receives WM_KEYDOWN but never the WM_CHAR that TextInput needs,
        // so letters/digits don't appear in textboxes (only backspace/delete work).
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(_dialog);
        _dialog.Activate();
        ApplyPendingDialogPosition();
        _frame!.Show();
        if (_state.HideWithEsc) RegisterEscHotkey();
        _visible = true;
        Logger.Info($"Frame shown: {_state.Width}x{_state.Height}");
    }

    private void Hide()
    {
        // Hiding ends a recording; the file is still finalized and saved.
        StopRecording();
        // Commit any pending textbox edits before hiding so typed values aren't lost.
        OnCommitRequested(this, EventArgs.Empty);
        SavePosition();
        if (_dialog != null) _state.LastDialogMode = _dialog.Mode;
        _escHotkey?.Dispose();
        _escHotkey = null;
        _dialog?.Hide();
        _frame?.Hide();
        _visible = false;
    }

    private void SavePosition()
    {
        if (_dialog == null || _frame == null) return;
        var (leftPx, topPx) = GetInteriorOriginPx(_state.Height);
        _state.Left = leftPx;
        _state.Top = topPx;
    }

    private void RegisterEscHotkey()
    {
        _escHotkey?.Dispose();
        try
        {
            _escHotkey = new GlobalHotkey(EscHotkeyId, "Escape", () => Hide());
            if (!_escHotkey.IsRegistered)
            {
                Logger.Warn("Could not register Esc hotkey for dismiss");
                _escHotkey.Dispose();
                _escHotkey = null;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Esc hotkey registration failed: {ex.Message}");
            _escHotkey = null;
        }
    }

    private void EnsureWindows()
    {
        if (_dialog != null && _frame != null) return;

        _dialog = new SizingDialogWindow();
        _dialog.SetScreenshotShortcut(_config.ScreenshotShortcut);
        _dialog.SetRecordShortcut(_config.RecordShortcut);
        _frame = new SizingFrameBorder(_config.FrameBorderColor, _config.FrameBorderThickness);

        _dialog.LocationChanged += OnDialogLocationChanged;
        _dialog.CommitRequested += OnCommitRequested;
        _dialog.DimensionsChanged += OnDimensionsChanged;
        _dialog.ScreenshotRequested += OnScreenshotRequested;
        _dialog.RecordRequested += OnRecordRequested;
        _dialog.BrowseRequested += OnBrowseRequested;
        _dialog.ModeChanged += OnModeChanged;
        _dialog.ClipboardModeChanged += (_, _) => _state.ClipboardMode = _dialog.ClipboardMode;
        _dialog.DragStarting += OnDialogDragStarting;
        _dialog.DragEnded += OnDialogDragEnded;
        _dialog.Closing += (s, e) => { if (_closing) return; e.Cancel = true; Hide(); };
        _dialog.ApplyClipboardMode(_state.ClipboardMode);

        _frame.ResizeStarted += OnFrameResizeStarted;
        _frame.FrameResizing += OnFrameResizing;
        _frame.ResizeCompleted += OnFrameResizeCompleted;
        // A recording can still be finishing when Reload Config rebuilds the windows.
        ApplyRecordingPhase();
    }

    private void PlaceDialogAndFrameCentered()
    {
        // Layout: frame on top, dialog directly below, dialog's top-left flush with
        // frame's outer-bottom-left. Frame dimension changes pivot at this corner.
        // Center on primary monitor; compute frame in physical pixels, dialog in
        // primary-monitor DIPs (primary is the initial host, so WPF's DIP scale matches).
        var primary = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var dpi = AppUtilities.GetPrimaryDpiScale();

        var interiorWidthPx = _state.Width;
        var interiorHeightPx = _state.Height;
        var borderTpx = _config.FrameBorderThickness;
        var dialogWidthPx = (int)Math.Round(GetDialogWidth() * dpi);
        var dialogHeightPx = (int)Math.Round(GetDialogHeight() * dpi);

        var frameOuterWidthPx = interiorWidthPx + 2 * borderTpx;
        var frameOuterHeightPx = interiorHeightPx + 2 * borderTpx;
        var compWidthPx = Math.Max(frameOuterWidthPx, dialogWidthPx);
        var compHeightPx = frameOuterHeightPx + dialogHeightPx;

        var compLeftPx = primary.Bounds.Left + Math.Max(0, (primary.Bounds.Width - compWidthPx) / 2);
        var compTopPx = primary.Bounds.Top + Math.Max(0, (primary.Bounds.Height - compHeightPx) / 2);

        var frameOuterLeftPx = compLeftPx + (compWidthPx - frameOuterWidthPx) / 2;
        var dialogLeftPx = frameOuterLeftPx;
        var dialogTopPx = compTopPx + frameOuterHeightPx;
        _dialog!.Left = dialogLeftPx / dpi;
        _dialog.Top = dialogTopPx / dpi;
        _pendingDialogPhysicalLeft = dialogLeftPx;
        _pendingDialogPhysicalTop = dialogTopPx;
        _hasPendingDialogPosition = true;
        _dialogInsideFrame = false;

        var interiorLeftPx = frameOuterLeftPx + borderTpx;
        var interiorTopPx = compTopPx + borderTpx;

        UpdateFrameGeometry(interiorLeftPx, interiorTopPx, interiorWidthPx, interiorHeightPx);
    }

    private void PlaceAtSavedPosition(int savedLeftPx, int savedTopPx)
    {
        var interiorWidthPx = _state.Width;
        var interiorHeightPx = _state.Height;
        var dpi = AppUtilities.GetPrimaryDpiScale();

        if (!IsRectFullyOnScreen(savedLeftPx, savedTopPx, interiorWidthPx, interiorHeightPx))
        {
            PlaceDialogAndFrameCentered();
            return;
        }

        var (dialogW, dialogH) = MeasureDialogFresh();
        var dialogWidthPx = (int)Math.Round(dialogW * dpi);
        var dialogHeightPx = (int)Math.Round(dialogH * dpi);
        var (dialogLeftPx, dialogTopPx, inside) = ComputeDialogPlacement(
            savedLeftPx, savedTopPx, interiorWidthPx, interiorHeightPx, dialogWidthPx, dialogHeightPx);

        // Set WPF Left/Top in DIPs as an initial placement hint, but queue a post-Show
        // SetWindowPos so the dialog lands at the exact physical position regardless of
        // per-monitor DPI mismatches.
        _dialog!.Left = dialogLeftPx / dpi;
        _dialog.Top = dialogTopPx / dpi;
        _pendingDialogPhysicalLeft = dialogLeftPx;
        _pendingDialogPhysicalTop = dialogTopPx;
        _hasPendingDialogPosition = true;
        _dialogInsideFrame = inside;
        UpdateFrameGeometry(savedLeftPx, savedTopPx, interiorWidthPx, interiorHeightPx);
    }

    /// <summary>
    /// Picks where the dialog should sit relative to a frame at <paramref name="interiorLeftPx"/>/
    /// <paramref name="interiorTopPx"/>: outside-below if it fits on-screen, otherwise inside the
    /// frame anchored at the interior bottom-left. Dialog dimensions are passed in (current mode —
    /// placement never switches modes). Used by both <see cref="PlaceAtSavedPosition"/> and the
    /// live resize loop so resize honors the same inside/outside decision as static placement.
    /// </summary>
    private (int dialogLeftPx, int dialogTopPx, bool inside) ComputeDialogPlacement(
        int interiorLeftPx, int interiorTopPx, int interiorWidthPx, int interiorHeightPx,
        int dialogWidthPx, int dialogHeightPx)
    {
        var borderTpx = _config.FrameBorderThickness;
        var outsideLeftPx = interiorLeftPx - borderTpx;
        var outsideTopPx = interiorTopPx + interiorHeightPx + borderTpx;
        if (IsRectFullyOnScreen(outsideLeftPx, outsideTopPx, dialogWidthPx, dialogHeightPx))
            return (outsideLeftPx, outsideTopPx, inside: false);
        return (interiorLeftPx, interiorTopPx + interiorHeightPx - dialogHeightPx, inside: true);
    }

    private void ApplyPendingDialogPosition()
    {
        // WPF's own Left/Top path converts DIPs using the primary-monitor DPI at
        // Show() time, so on a non-primary-DPI monitor the dialog ends up offset
        // from the frame. SetWindowPos with physical pixels bypasses that conversion.
        if (!_hasPendingDialogPosition || _dialog == null) return;
        var hwnd = new WindowInteropHelper(_dialog).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, IntPtr.Zero, _pendingDialogPhysicalLeft, _pendingDialogPhysicalTop,
                0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        _hasPendingDialogPosition = false;
    }

    private (double width, double height) MeasureDialogFresh()
    {
        // Window.Measure() returns stale DesiredSize after the window has been shown
        // and hidden. Measure the Content element (the Border) directly — it correctly
        // reflects collapsed children and has no chrome (WindowStyle=None).
        var content = (UIElement)_dialog!.Content;
        content.InvalidateMeasure();
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return (content.DesiredSize.Width, content.DesiredSize.Height);
    }

    private double GetDialogWidth()
    {
        if (_dialog == null) return 300;
        if (_dialog.ActualWidth > 0) { _dialogWidthCache = _dialog.ActualWidth; return _dialogWidthCache; }
        if (_dialogWidthCache > 0) return _dialogWidthCache;
        _dialog.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = _dialog.DesiredSize.Width;
        if (w > 0) _dialogWidthCache = w;
        return w > 0 ? w : 300;
    }

    private double GetDialogHeight()
    {
        if (_dialog == null) return 200;
        if (_dialog.ActualHeight > 0) { _dialogHeightCache = _dialog.ActualHeight; return _dialogHeightCache; }
        if (_dialogHeightCache > 0) return _dialogHeightCache;
        _dialog.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var h = _dialog.DesiredSize.Height;
        if (h > 0) _dialogHeightCache = h;
        return h > 0 ? h : 200;
    }

    private void OnDialogLocationChanged(object? sender, EventArgs e)
    {
        SyncFrameToDialog();
    }

    /// <summary>
    /// Reports the frame's interior bottom-left corner as the target for the dialog's
    /// drag-start cursor warp. Puts the drag grip inside the frame so dragging downward
    /// uses the full screen height instead of being limited by (dialog height + border).
    /// </summary>
    private void OnDialogDragStarting(object? sender, DragStartingEventArgs e)
    {
        if (_dialog == null) return;
        var (interiorLeftPx, interiorTopPx) = GetInteriorOriginPx(_state.Height);
        // Last pixel inside the interior is (interiorLeft, interiorTop + height - 1).
        // interiorTop + height lands on the border line, one pixel outside.
        e.WarpToScreenX = interiorLeftPx;
        e.WarpToScreenY = interiorTopPx + _state.Height - 1;
    }

    private void OnDialogDragEnded(object? sender, DragEndedEventArgs e)
    {
        if (_dialog == null || _frame == null) return;
        var (interiorLeftPx, interiorTopPx) = GetInteriorOriginPx(_state.Height);
        _state.Left = interiorLeftPx;
        _state.Top = interiorTopPx;
        _suppressSync = true;
        try
        {
            PlaceAtSavedPosition(interiorLeftPx, interiorTopPx);
        }
        finally { _suppressSync = false; }
        ApplyPendingDialogPosition();
        // Now that the dialog is at its final inside/outside position, drop the
        // cursor back onto it at the same offset where the user originally clicked.
        _dialog.WarpCursorIntoDialog(e.ClickOffsetInDialogX, e.ClickOffsetInDialogY);
    }

    private void OnModeChanged(object? sender, EventArgs e)
    {
        // Dialog has resized — re-measure and reposition the frame so its outer-bottom-left
        // still sits flush with the dialog's top-left.
        _dialog?.UpdateLayout();
        _dialogWidthCache = 0;
        _dialogHeightCache = 0;
        SyncFrameToDialog();
    }

    private void SyncFrameToDialog() => SyncFrameToDialog(_state.Width, _state.Height);

    private void SyncFrameToDialog(int widthPx, int heightPx)
    {
        if (_dialog == null || _frame == null || _suppressSync) return;
        var (leftPx, topPx) = GetInteriorOriginPx(heightPx);

        // Clamp interior to the virtual screen so a drag can't push the frame past the
        // visible area — same constraint the area-select overlay enforces on creation.
        // If clamped, pull the dialog back so it stays anchored to the (clamped) interior.
        var vs = SystemInformation.VirtualScreen;
        var maxLeft = Math.Max(vs.Left, vs.Right - widthPx);
        var maxTop = Math.Max(vs.Top, vs.Bottom - heightPx);
        var clampedLeft = Math.Clamp(leftPx, vs.Left, maxLeft);
        var clampedTop = Math.Clamp(topPx, vs.Top, maxTop);
        if (clampedLeft != leftPx || clampedTop != topPx)
        {
            var dpi = AppUtilities.GetDpiScaleForWindow(_dialog);
            int dialogLeftPx, dialogTopPx;
            if (_dialogInsideFrame)
            {
                var dialogHeightPx = (int)Math.Round(_dialog.ActualHeight * dpi);
                dialogLeftPx = clampedLeft;
                dialogTopPx = clampedTop + heightPx - dialogHeightPx;
            }
            else
            {
                var borderTpx = _config.FrameBorderThickness;
                dialogLeftPx = clampedLeft - borderTpx;
                dialogTopPx = clampedTop + heightPx + borderTpx;
            }
            _suppressSync = true;
            try
            {
                _dialog.Left = dialogLeftPx / dpi;
                _dialog.Top = dialogTopPx / dpi;
            }
            finally { _suppressSync = false; }
            // Drag in progress: warp the (hidden) cursor back to the clamped frame
            // interior bottom-left so it stays glued to the dialog. Without this, the
            // user has to back-track the full overshoot before the dialog starts
            // moving again, which feels broken.
            if (_dialog.IsMouseCaptured)
                SetCursorPos(clampedLeft, clampedTop + heightPx - 1);
            leftPx = clampedLeft;
            topPx = clampedTop;
        }

        UpdateFrameGeometry(leftPx, topPx, widthPx, heightPx);
    }

    private void UpdateFrameGeometry(int leftPx, int topPx, int widthPx, int heightPx)
    {
        _frame!.SetInteriorGeometry(leftPx, topPx, widthPx, heightPx);
        var onScreen = IsRectFullyOnScreen(leftPx, topPx, widthPx, heightPx);
        _dialog?.SetFrameOnScreen(onScreen);
        _frame.SetCrossVisible(!onScreen);
    }

    /// <summary>
    /// Returns true if every pixel of the given rect (in physical virtual-screen pixels)
    /// is covered by some monitor. Assumes monitors don't overlap, which is the Windows default.
    /// </summary>
    private static bool IsRectFullyOnScreen(int leftPx, int topPx, int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0) return false;
        var rect = new System.Drawing.Rectangle(leftPx, topPx, widthPx, heightPx);
        long rectArea = (long)widthPx * heightPx;
        long covered = 0;
        foreach (var screen in Screen.AllScreens)
        {
            var intersect = System.Drawing.Rectangle.Intersect(rect, screen.Bounds);
            if (!intersect.IsEmpty)
                covered += (long)intersect.Width * intersect.Height;
        }
        return covered >= rectArea;
    }

    /// <summary>
    /// Computes the interior (top-left) corner of the frame in physical virtual-screen pixels
    /// from the dialog's current position. Branches on <see cref="_dialogInsideFrame"/> so the
    /// frame lines up correctly whether the dialog sits below the frame (default) or inside it
    /// (no-room-below fallback). Uses per-monitor DPI for multi-monitor accuracy.
    /// </summary>
    private (int leftPx, int topPx) GetInteriorOriginPx(int interiorHeightPx)
    {
        var dpi = AppUtilities.GetDpiScaleForWindow(_dialog!);
        var borderTpx = _config.FrameBorderThickness;
        var dialogLeftPx = (int)Math.Round(_dialog!.Left * dpi);
        var dialogTopPx = (int)Math.Round(_dialog.Top * dpi);
        if (_dialogInsideFrame)
        {
            // Dialog's bottom-left is flush with interior's bottom-left.
            var dialogHeightPx = (int)Math.Round(_dialog.ActualHeight * dpi);
            return (dialogLeftPx, dialogTopPx + dialogHeightPx - interiorHeightPx);
        }
        // Dialog's top-left is flush with frame outer's bottom-left.
        return (dialogLeftPx + borderTpx, dialogTopPx - interiorHeightPx - borderTpx);
    }

    private void OnDimensionsChanged(object? sender, EventArgs e)
    {
        if (_dialog == null) return;
        var w = _dialog.WidthValue;
        var h = _dialog.HeightValue;
        // Live frame resize while typing. State (and disk save) updates on LostFocus
        // via OnCommitRequested. Skip transient zero/empty values.
        if (w > 0 && h > 0) SyncFrameToDialog(w, h);
    }

    private void OnCommitRequested(object? sender, EventArgs e)
    {
        if (_dialog == null) return;

        var w = _dialog.WidthValue;
        var h = _dialog.HeightValue;
        var dimsChanged = false;
        if (w > 0 && w != _state.Width) { _state.Width = w; dimsChanged = true; }
        if (h > 0 && h != _state.Height) { _state.Height = h; dimsChanged = true; }

        var folder = _dialog.FolderValue;
        _state.Folder = string.IsNullOrWhiteSpace(folder) ? _config.DefaultScreenshotFolder : folder;

        var filename = _dialog.FilenameValue;
        filename = string.IsNullOrWhiteSpace(filename) ? _config.DefaultScreenshotFilename : filename;
        // Strip directory components and force the current format's extension.
        filename = Path.GetFileName(filename);
        var requiredExt = ScreenshotCapture.GetExtension(_state.CaptureFormat);
        var ext = Path.GetExtension(filename);
        if (!string.Equals(ext, requiredExt, StringComparison.OrdinalIgnoreCase))
            filename = Path.ChangeExtension(filename, requiredExt);
        _state.Filename = filename;

        // Push normalized values back so the UI never shows a blank when a default is in effect.
        _dialog.SetFields(_state.Width, _state.Height, _state.Folder, _state.Filename);

        if (dimsChanged) SyncFrameToDialog();
    }

    private void OnFrameResizeStarted()
    {
        _escHotkey?.Dispose();
        _escHotkey = null;
        if (_dialog != null)
        {
            _preResizeDialogLeft = _dialog.Left;
            _preResizeDialogTop = _dialog.Top;
        }
    }

    private void OnFrameResizing(int outerLeftPx, int outerBottomPx, int interiorWidthPx, int interiorHeightPx)
    {
        if (_dialog == null) return;
        _suppressSync = true;
        try
        {
            _dialog.SetFields(interiorWidthPx, interiorHeightPx, _dialog.FolderValue, _dialog.FilenameValue);
            // Run the same outside-vs-inside cascade as static placement on every resize
            // tick so the dialog flips inside the moment the frame's bottom is too close
            // to the screen edge — instead of being dragged off-screen.
            var dpi = AppUtilities.GetDpiScaleForWindow(_dialog);
            var borderTpx = _config.FrameBorderThickness;
            var interiorLeftPx = outerLeftPx + borderTpx;
            var interiorTopPx = outerBottomPx - interiorHeightPx - borderTpx;
            var dialogWidthPx = (int)Math.Round(_dialog.ActualWidth * dpi);
            var dialogHeightPx = (int)Math.Round(_dialog.ActualHeight * dpi);
            var (dialogLeftPx, dialogTopPx, inside) = ComputeDialogPlacement(
                interiorLeftPx, interiorTopPx, interiorWidthPx, interiorHeightPx,
                dialogWidthPx, dialogHeightPx);
            _dialog.Left = dialogLeftPx / dpi;
            _dialog.Top = dialogTopPx / dpi;
            _dialogInsideFrame = inside;
        }
        finally { _suppressSync = false; }
    }

    private void OnFrameResizeCompleted()
    {
        if (_visible && _state.HideWithEsc) RegisterEscHotkey();

        if (_dialog == null || _frame == null) return;
        var (w, h) = _frame.GetInteriorDimensions();
        bool cancelled = w == _state.Width && h == _state.Height;
        if (cancelled)
        {
            _suppressSync = true;
            try
            {
                _dialog.Left = _preResizeDialogLeft;
                _dialog.Top = _preResizeDialogTop;
                _dialog.SetFields(w, h, _dialog.FolderValue, _dialog.FilenameValue);
            }
            finally { _suppressSync = false; }
        }
        else if (w > 0 && h > 0)
        {
            _suppressSync = true;
            try { _dialog.SetFields(w, h, _dialog.FolderValue, _dialog.FilenameValue); }
            finally { _suppressSync = false; }
            _state.Width = w;
            _state.Height = h;
        }
        // Re-evaluate placement: a resize that pushed the bottom edge near the screen
        // edge needs to flip the dialog inside the frame.
        var (interiorLeftPx, interiorTopPx) = GetInteriorOriginPx(_state.Height);
        _state.Left = interiorLeftPx;
        _state.Top = interiorTopPx;
        _suppressSync = true;
        try
        {
            PlaceAtSavedPosition(interiorLeftPx, interiorTopPx);
        }
        finally { _suppressSync = false; }
        ApplyPendingDialogPosition();
    }

    private void OnBrowseRequested(object? sender, EventArgs e)
    {
        var initial = _state.ResolvedFolder;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select folder for screenshots"
        };
        if (Directory.Exists(initial)) dlg.InitialDirectory = initial;

        // Release the global Esc hotkey so the folder picker can dismiss with Esc.
        _escHotkey?.Dispose();
        _escHotkey = null;
        bool? result;
        try { result = dlg.ShowDialog(); }
        finally { if (_visible && _state.HideWithEsc) RegisterEscHotkey(); }

        if (result == true && _dialog != null)
        {
            var folder = dlg.FolderName;
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                _dialog.SetFields(_dialog.WidthValue, _dialog.HeightValue, folder, _dialog.FilenameValue);
                _state.Folder = folder;
            }
        }
    }

    /// <summary>
    /// Hides the frame and drops cached windows so the next Show() rebuilds them
    /// with current config values (border color/thickness, dialog shortcut label).
    /// Used by the tray's Reload Config action.
    /// </summary>
    public void HideForReload()
    {
        if (_visible) Hide();
        _dialog?.Close();
        _dialog = null;
        _frame?.Close();
        _frame = null;
    }

    /// <summary>
    /// Captures the given rect directly to an image in <paramref name="folder"/>, tagging the
    /// filename with the app/window that dominates the shot, and updates the clipboard using
    /// <paramref name="clipboardMode"/> (the effective mode chosen during area select, which
    /// may differ from the saved tray setting when the user held Shift). No dialog or frame is
    /// shown — used by the quick-save area-select flow.
    /// </summary>
    public void CaptureQuickSave(int leftPx, int topPx, int widthPx, int heightPx, string folder, ClipboardMode clipboardMode)
    {
        if (!IsRectFullyOnScreen(leftPx, topPx, widthPx, heightPx))
        {
            Logger.Info("Quick-save skipped: rect is not fully on-screen");
            return;
        }

        var (resolvedFolder, stem) = QuickSaveTarget(folder, leftPx, topPx, widthPx, heightPx);
        try
        {
            var saved = ScreenshotCapture.Capture(leftPx, topPx, widthPx, heightPx, resolvedFolder, stem, _state.CaptureFormat);
            Logger.Info($"Quick-save screenshot: '{saved}' (clipboard={clipboardMode})");
            CopyToClipboard(saved, clipboardMode, isRecording: false);
            CaptureSaved?.Invoke(this, saved);
        }
        catch (Exception ex)
        {
            Logger.Error($"Quick-save screenshot failed: {ex.Message}");
            CaptureFailed?.Invoke(this, $"Screenshot failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The expanded quick-save folder, and a filename stem of the current time and the label of
    /// the app/window that dominates the rect.
    /// </summary>
    private static (string Folder, string Stem) QuickSaveTarget(
        string folder, int leftPx, int topPx, int widthPx, int heightPx)
    {
        var label = TopWindowFinder.FindDominantLabel(leftPx, topPx, widthPx, heightPx);
        return (AppConfig.ExpandEnvironmentVariables(folder), QuickSaveFilename.BuildStem(label));
    }

    /// <summary>
    /// The frame interior in physical pixels, and the folder and filename stem a capture of it goes
    /// to. The writer adds the extension of what it writes.
    /// </summary>
    private readonly record struct FrameCaptureTarget(int LeftPx, int TopPx, int WidthPx, int HeightPx, string Folder, string Stem);

    /// <summary>
    /// The start every screenshot and recording of the frame interior shares: commits pending
    /// dialog edits, then returns the interior and where its file goes. That is the dialog's folder
    /// and filename stem, or in DimensionsOnly mode (both rows hidden) the quick-save folder and
    /// stem, the same as the Ctrl+Shift+8 capture. Returns false when the frame is partly
    /// off-screen, which is only logged: the frame shows a cross and the capture buttons are disabled.
    /// </summary>
    [MemberNotNullWhen(true, nameof(_dialog), nameof(_frame))]
    private bool TryGetFrameCaptureTarget(string kind, out FrameCaptureTarget target)
    {
        target = default;
        if (_dialog == null || _frame == null) return false;

        // Commit any pending textbox edits so the capture uses current dialog values.
        OnCommitRequested(this, EventArgs.Empty);

        var widthPx = _state.Width;
        var heightPx = _state.Height;
        var (leftPx, topPx) = GetInteriorOriginPx(heightPx);
        if (!IsRectFullyOnScreen(leftPx, topPx, widthPx, heightPx))
        {
            Logger.Info($"{kind} skipped: frame is not fully on-screen");
            return false;
        }

        // The dialog filename carries the image format's extension, which OnCommitRequested forces.
        var (folder, stem) = _dialog.Mode == DialogMode.DimensionsOnly
            ? QuickSaveTarget(_config.QuickSaveFolder, leftPx, topPx, widthPx, heightPx)
            : (_state.ResolvedFolder, Path.GetFileNameWithoutExtension(_state.Filename));
        target = new FrameCaptureTarget(leftPx, topPx, widthPx, heightPx, folder, stem);
        return true;
    }

    private void OnScreenshotRequested(object? sender, EventArgs e)
    {
        if (!TryGetFrameCaptureTarget("Screenshot", out var target))
            return;

        // Borders are outside the interior — when the dialog is positioned outside-below,
        // nothing we own overlaps the captured rect. When it's anchored inside the frame
        // we have to hide it first so the dialog chrome doesn't end up baked into the shot.
        bool hideDialog = _dialogInsideFrame;
        if (hideDialog)
        {
            _dialog.Opacity = 0;
            // Force DWM to repaint the area before BitBlt samples the screen.
            _dialog.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        }
        try
        {
            var saved = ScreenshotCapture.Capture(
                target.LeftPx, target.TopPx, target.WidthPx, target.HeightPx, target.Folder, target.Stem, _state.CaptureFormat);
            Logger.Info($"Screenshot saved: '{saved}'");
            CopyToClipboard(saved, _state.ClipboardMode, isRecording: false);
            CaptureSaved?.Invoke(this, saved);
            _frame.Flash();
        }
        catch (Exception ex)
        {
            Logger.Error($"Screenshot failed: {ex.Message}");
            CaptureFailed?.Invoke(this, $"Screenshot failed: {ex.Message}");
        }
        finally
        {
            if (hideDialog) _dialog.Opacity = 1;
        }
    }

    private void OnRecordRequested(object? sender, EventArgs e)
    {
        switch (_recordingPhase)
        {
            case RecordingPhase.Idle:
                StartRecording();
                break;
            case RecordingPhase.Recording:
                StopRecording();
                break;
        }
    }

    private async void StartRecording()
    {
        if (!TryGetFrameCaptureTarget("Recording", out var target)) return;

        SetRecordingPhase(RecordingPhase.Starting);
        RegionRecorder recorder;
        try
        {
            var path = ScreenshotCapture.PrepareTargetPath(target.Folder, target.Stem, RegionRecorder.Extension);
            recorder = await RegionRecorder.StartAsync(target.LeftPx, target.TopPx, target.WidthPx, target.HeightPx, path);
        }
        catch (Exception ex)
        {
            Logger.Error($"Recording failed to start: {ex}");
            SetRecordingPhase(RecordingPhase.Idle);
            CaptureFailed?.Invoke(this, $"Recording failed to start: {ex.Message}");
            return;
        }

        _recorder = recorder;
        Logger.Info($"Recording started: {recorder.Width}x{recorder.Height} at ({target.LeftPx},{target.TopPx}) → '{recorder.FilePath}'");
        _dialog?.SetCpuUsage(null);
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _cpuSampler = new CpuUsageSampler(percent => dispatcher.BeginInvoke(() => _dialog?.SetCpuUsage(percent)));
        SetRecordingPhase(RecordingPhase.Recording);
        // Hidden while the recorder was starting: Hide() found nothing to stop then.
        if (!_visible) StopRecording();

        try
        {
            await recorder.Completion;
            Logger.Info($"Recording saved: '{recorder.FilePath}'");
            CopyToClipboard(recorder.FilePath, _state.ClipboardMode, isRecording: true);
            CaptureSaved?.Invoke(this, recorder.FilePath);
        }
        catch (Exception ex)
        {
            Logger.Error($"Recording failed: {ex}");
            CaptureFailed?.Invoke(this, $"Recording failed: {ex.Message}");
        }
        finally
        {
            _cpuSampler?.Dispose();
            _cpuSampler = null;
            _recorder = null;
            SetRecordingPhase(RecordingPhase.Idle);
        }
    }

    private void StopRecording()
    {
        if (_recordingPhase != RecordingPhase.Recording || _recorder == null) return;
        SetRecordingPhase(RecordingPhase.Finishing);
        _recorder.Stop();
        Logger.Info("Recording stop requested");
    }

    private void SetRecordingPhase(RecordingPhase phase)
    {
        _recordingPhase = phase;
        ApplyRecordingPhase();
    }

    private void ApplyRecordingPhase()
    {
        _dialog?.SetRecordingPhase(_recordingPhase);
        _frame?.SetRecording(_recordingPhase == RecordingPhase.Recording);
        ApplyFrameResizable();
        // The dialog sits inside the recorded interior when there is no room below the frame.
        // Excluded from capture, it stays on screen for the user but leaves the video.
        if (_dialog != null)
            SetExcludedFromCapture(_dialog, _recordingPhase != RecordingPhase.Idle);
    }

    private void ApplyFrameResizable() =>
        _frame?.SetResizable(_state.Resizable && _recordingPhase == RecordingPhase.Idle);

    private static void SetExcludedFromCapture(Window window, bool excluded)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!SetWindowDisplayAffinity(hwnd, excluded ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE))
            Logger.Warn($"SetWindowDisplayAffinity({(excluded ? "exclude" : "none")}) failed: error {Marshal.GetLastWin32Error()}");
    }

    /// <summary>
    /// Applies the clipboard mode to a saved capture. Image puts a screenshot's pixels on the
    /// clipboard, and for a recording the file itself (paste into a chat, an issue or Explorer);
    /// Path puts the file's path as text.
    /// </summary>
    private static void CopyToClipboard(string savedPath, ClipboardMode mode, bool isRecording)
    {
        try
        {
            switch (mode)
            {
                case ClipboardMode.Image when isRecording:
                    System.Windows.Clipboard.SetFileDropList(new StringCollection { savedPath });
                    break;
                case ClipboardMode.Image:
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(savedPath);
                    bmp.EndInit();
                    bmp.Freeze();
                    System.Windows.Clipboard.SetImage(bmp);
                    break;
                }
                case ClipboardMode.Path:
                    System.Windows.Clipboard.SetText(savedPath);
                    break;
                case ClipboardMode.None:
                    break;
            }
        }
        catch (Exception ex) { Logger.Warn($"Could not copy '{savedPath}' to clipboard ({mode}): {ex.Message}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _escHotkey?.Dispose();
        if (_recorder != null)
        {
            // Exiting mid-recording: let the encoder finalize the MP4 so the file stays playable.
            _recorder.Stop();
            try
            {
                if (!_recorder.Completion.Wait(TimeSpan.FromSeconds(5)))
                    Logger.Warn($"Recording was not finalized within 5 s of exit: '{_recorder.FilePath}'");
            }
            catch (AggregateException ex)
            {
                Logger.Error($"Recording failed while exiting: {ex.InnerException?.Message}");
            }
        }
        _cpuSampler?.Dispose();
        _closing = true;
        _dialog?.Close();
        _frame?.Dispose();
    }

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int X, int Y);
}
